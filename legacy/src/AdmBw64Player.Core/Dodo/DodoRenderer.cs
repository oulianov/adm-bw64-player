using AdmBw64Player.Ear;

namespace AdmBw64Player.Dodo;

/// <summary>
/// An approximation of Dodo's headphone virtualizer for Atmos: every channel is split into frequency bands, given
/// one gain per band and ear from its direction (and a phase turn for the ear that is farther away), and sent to a
/// small reverb by its distance. An object with a size is partly or wholly handed to loudspeakers around the room,
/// which are rendered the same way. Output channel 0 is the left ear, 1 the right ear.
/// </summary>
public sealed class DodoRenderer : IBlockRenderer {
    // Metres per second, as the renderer has it
    const double speedOfSound = 1 / 0.0029129044;
    // What is left of a sound whose direction is lost because it is at the head
    const double evenGain = 0.707;
    // The renderer's own numbers of the modes, which index the rooms of the tuning
    const int offMode = 0, nearMode = 1, farMode = 2, midMode = 3;
    const int bands = DodoData.Bands, directions = DodoData.Directions, lines = DodoData.ReverbLines, hop = FilterbankTables.Hop;

    sealed class Source(int channel, int mode, bool lfe, IReadOnlyList<ObjectsBlock>? blocks, Vec3 position,
        FilterbankTables tables, Decorrelated? decorrelated = null) {
        public readonly int Channel = channel;
        public readonly int Mode = mode;
        public readonly bool Lfe = lfe;
        public readonly IReadOnlyList<ObjectsBlock>? Blocks = blocks;
        public readonly Vec3 Position = position;
        public readonly FilterbankAnalysis Analysis = new(tables);
        // Per ear, the complex gain of each band as interleaved real and imaginary parts: at the end of the block and of the one before
        public float[][] Gains = [new float[bands * 2], new float[bands * 2]], PreviousGains = [new float[bands * 2], new float[bands * 2]];
        public float Send, PreviousSend;
        public bool Audible, PreviousAudible;
        // For an object that has a size at some time
        public readonly Decorrelated? Decorrelated = decorrelated;
    }

    /// <summary>
    /// The decorrelated versions of an object with a size, each rendered from the loudspeakers it is added to.
    /// </summary>
    sealed class Decorrelated(DodoData data, FilterbankTables tables) {
        const int outputs = DodoDecorrelator.Outputs;
        public readonly DodoDecorrelator Decorrelator = new(data);
        public readonly float[][] Samples = [.. Enumerable.Range(0, outputs).Select(_ => new float[hop])];
        public readonly FilterbankAnalysis[] Analysis = [.. Enumerable.Range(0, outputs).Select(_ => new FilterbankAnalysis(tables))];
        // Per output and ear, as the gains of a source
        public float[][][] Gains = Ears(), PreviousGains = Ears();
        public float[] Sends = new float[outputs], PreviousSends = new float[outputs];
        public bool Sized, Audible, PreviousAudible;

        static float[][][] Ears() => [.. Enumerable.Range(0, outputs).Select(_ => new float[][] { new float[bands * 2], new float[bands * 2] })];
    }

    /// <summary>
    /// The loudspeakers that objects with a size are handed to, as they sound in one mode for the head as it is turned.
    /// </summary>
    sealed class Surround(int speakers) {
        // Per loudspeaker and ear, as the gains of a source
        public readonly float[][][] Gains = [.. Enumerable.Range(0, speakers).Select(_ => new float[][] { new float[bands * 2], new float[bands * 2] })];
        public readonly float[] Sends = new float[speakers];
        // Without a room, the two ears get the same gain in every band
        public readonly float[] Left = new float[speakers], Right = new float[speakers];
        public Rotation Listener;
        public bool Ready;
    }

    public int BlockSize { get; }

    public int OutputChannels => 2;

    /// <summary>
    /// The delay of the filterbank and of the limiter's look-ahead, which every sound goes through.
    /// </summary>
    public int Latency => FilterbankTables.Latency + DodoLimiter.Delay;

    /// <summary>
    /// The listener's head, with the convention of <see cref="BearRenderer.Pose"/>. May be set from any thread;
    /// each block moves to the directions that are right for the pose current when it starts.
    /// </summary>
    public HeadPose Pose {
        get => (HeadPose)pose;
        set => pose = value;
    }

    // Boxed, so that a pose is replaced as a whole when set from another thread
    volatile object pose = new HeadPose(default, 1, 0, 0, 0);

    // The loudspeakers of a 7.1.2 bed by their BS.2051 labels, where the renderer's room has them (x right, y front,
    // z up). Their polar positions would not find them: the ADM's conversion to Cartesian puts M+090 at y = -0.52,
    // nearer the rear loudspeakers than the side ones. M+110, the surround of a 5.1 bed, is the side loudspeaker too.
    static readonly Dictionary<string, Vec3> bedLabels = new(StringComparer.OrdinalIgnoreCase) {
        ["M+030"] = new(-1, 1, 0), ["M-030"] = new(1, 1, 0), ["M+000"] = new(0, 1, 0),
        ["M+090"] = new(-1, 0, 0), ["M-090"] = new(1, 0, 0), ["M+110"] = new(-1, 0, 0), ["M-110"] = new(1, 0, 0),
        ["M+135"] = new(-1, -1, 0), ["M-135"] = new(1, -1, 0), ["U+090"] = new(-1, 0, 1), ["U-090"] = new(1, 0, 1),
    };

    readonly DodoData data;
    readonly int sampleRate;
    readonly FilterbankTables tables;
    readonly List<Source> sources = [];
    // Cartesian positions of polar object blocks, converted once
    readonly Dictionary<ObjectsBlock, Vec3> converted = new(ReferenceEqualityComparer.Instance);
    // Sizes of the object blocks that have one, from 0 to 1
    readonly Dictionary<ObjectsBlock, float> sizes = new(ReferenceEqualityComparer.Instance);
    readonly DodoSpread spread;
    readonly Vec3[] spreadPositions;
    readonly float[] feeds, decorrelatedFeeds;
    // Per mode
    readonly Surround[] surrounds;
    readonly FilterbankSynthesis[] synthesis;
    readonly DodoLimiter limiter;
    // One slot of a channel's samples, kept within full scale as the original does to its inputs
    readonly float[] clamped = new float[hop], silence = new float[hop];
    Rotation listener = Rotation.Identity;
    bool fresh = true;

    readonly float[] slot = new float[bands * 2], reverbIn = new float[bands * 2];
    readonly float[][] mix = [new float[bands * 2], new float[bands * 2]];
    readonly double[] basis = new double[directions], basisLeft = new double[directions], basisRight = new double[directions];
    readonly int reverbBands;
    readonly float[][] allpass;
    readonly int[] allpassAt;
    // Each reverb line keeps its last slots, per band as interleaved real and imaginary parts
    readonly float[][] reverbLines = new float[lines][];
    readonly int reverbLength;
    readonly float[] lineIn = new float[lines * 2];
    int reverbAt;
    // Slots the reverb still rings for after its last input
    readonly int reverbTail;
    int reverbLeft;

    /// <summary>
    /// Prepare to render items of a file. HOA items are left out, as Atmos has none.
    /// </summary>
    /// <param name="items">What to render. Channel numbers refer to the input of <see cref="Process"/>.</param>
    /// <param name="modes">The mode of each channel of the file; channels past its end are rendered as Mid.</param>
    /// <exception cref="NotSupportedException">The sample rate is not that of the tuning, or the block size is
    /// not a multiple of the filterbank's 64 samples.</exception>
    public DodoRenderer(DodoData data, IReadOnlyList<RenderItem> items, IReadOnlyList<BinauralRenderMode> modes, int blockSize, int sampleRate) {
        if (sampleRate != data.SampleRate) {
            throw new NotSupportedException($"The Dodo tuning is for {data.SampleRate} Hz, not {sampleRate} Hz.");
        }
        if (blockSize <= 0 || blockSize % hop != 0) {
            throw new NotSupportedException($"The Dodo renderer needs blocks of a multiple of {hop} samples, not {blockSize}.");
        }
        this.data = data;
        this.sampleRate = sampleRate;
        BlockSize = blockSize;
        tables = new(data);
        synthesis = [new(tables), new(tables)];
        limiter = new(data.Limiter);
        spread = new(data);
        feeds = new float[spread.Speakers];
        decorrelatedFeeds = new float[spread.Speakers];
        spreadPositions = new Vec3[spread.Speakers];
        for (int speaker = 0; speaker < spread.Speakers; speaker++) {
            (float x, float y, float z) = spread.Position(speaker);
            spreadPositions[speaker] = new(x * 2 - 1, 1 - y * 2, z);
        }
        surrounds = [.. data.Rooms.Select(_ => new Surround(spread.Speakers))];

        foreach (RenderItem item in items) {
            switch (item) {
                case ObjectsItem objects:
                    foreach (ObjectsBlock block in objects.Blocks) {
                        ObjectsTypeMetadata placed = block.Metadata;
                        converted[block] = (placed.Cartesian ? placed.CartesianPosition : Conversion.PointPolarToCart(placed.Position)).ToVector();
                        if (placed.Width > 0 || placed.Height > 0 || placed.Depth > 0) {
                            // The renderer knows one size for the three axes: their mean. Angles become sizes first.
                            (double width, double height, double depth) = (placed.Width, placed.Height, placed.Depth);
                            if (!placed.Cartesian) {
                                (_, width, height, depth) = Conversion.ExtentPolarToCart(placed.Position, width, height, depth);
                            }
                            sizes[block] = (float)Math.Clamp((width + height + depth) / 3, 0, 1);
                        }
                    }
                    sources.Add(new(objects.Channel, ModeOf(objects.Channel), false, objects.Blocks, default, tables,
                        objects.Blocks.Any(sizes.ContainsKey) ? new Decorrelated(data, tables) : null));
                    break;
                case DirectSpeakersItem speaker:
                    DirectSpeakersTypeMetadata metadata = speaker.Metadata;
                    bool lfe = DodoMetadata.IsLfe(metadata);
                    Vec3 position = metadata.Cartesian is { } c ? new(c.X, c.Y, c.Z) : metadata.Polar is { } p ?
                        Conversion.PointPolarToCart(new(p.Azimuth, p.Elevation, p.Distance)).ToVector() : new(0, 1, 0);
                    foreach (string label in metadata.SpeakerLabels) {
                        if (bedLabels.TryGetValue(label[(label.LastIndexOf(':') + 1)..], out Vec3 named)) {
                            position = named;
                            break;
                        }
                    }
                    // A bed channel is rendered from where the renderer has its loudspeaker, whatever the file says: the one
                    // its label names, or else the closest one
                    (float X, float Y, float Z) closest = data.BedPositions.MinBy(bed =>
                        (bed.X - position.X) * (bed.X - position.X) + (bed.Y - position.Y) * (bed.Y - position.Y) + (bed.Z - position.Z) * (bed.Z - position.Z));
                    sources.Add(new(speaker.Channel, lfe ? offMode : ModeOf(speaker.Channel), lfe, null, new(closest.X, closest.Y, closest.Z), tables));
                    break;
            }
        }

        int ModeOf(int channel) => (channel >= 0 && channel < modes.Count ? modes[channel] : BinauralRenderMode.Mid) switch {
            BinauralRenderMode.Off => offMode,
            BinauralRenderMode.Near => nearMode,
            BinauralRenderMode.Far => farMode,
            _ => midMode,
        };

        reverbBands = data.ReverbBands;
        allpass = [.. data.AllpassDelays.Select(length => new float[length * bands * 2])];
        allpassAt = new int[allpass.Length];
        reverbLength = Math.Max(data.ReverbDelays.Max(), data.ReverbOutputDelay) + 1;
        for (int line = 0; line < lines; line++) {
            reverbLines[line] = new float[reverbLength * bands * 2];
        }

        // The slowest decay of a trip around the loop says how long until the tail is 120 dB down
        double slowest = double.NegativeInfinity;
        for (int line = 0; line < lines; line++) {
            for (int band = 0; band < reverbBands; band++) {
                double gain = Math.Sqrt(data.ReverbGains[line][band * 2] * data.ReverbGains[line][band * 2] +
                    data.ReverbGains[line][band * 2 + 1] * data.ReverbGains[line][band * 2 + 1]);
                slowest = Math.Max(slowest, Math.Log10(Math.Min(gain, .9999)) / data.ReverbDelays[line]);
            }
        }
        reverbTail = (int)Math.Min(-6 / slowest, 60.0 * sampleRate / hop) + reverbLength + data.AllpassDelays.Sum();
    }

    public void Process(ReadOnlySpan<float[]?> input, long blockStart, float[][] output) {
        Rotation orientation = Rotation.Of(Pose);
        if (fresh) {
            // Nothing came before this block: its gains start where they are at its first sample
            listener = orientation;
            Control(blockStart / (double)sampleRate);
            Advance();
            fresh = false;
        }
        listener = orientation;
        // Each block moves to the gains that apply at its end
        Control((blockStart + BlockSize) / (double)sampleRate);

        int slots = BlockSize / hop;
        for (int s = 0; s < slots; s++) {
            float ramp = (s + 1f) / slots;
            Array.Clear(mix[0]);
            Array.Clear(mix[1]);
            Array.Clear(reverbIn);
            bool reverbFed = false;
            foreach (Source source in sources) {
                float[]? samples = source.Channel >= 0 && source.Channel < input.Length ? input[source.Channel] : null;
                if (samples != null) {
                    for (int i = 0; i < hop; i++) {
                        clamped[i] = Math.Clamp(samples[s * hop + i], -1, 1);
                    }
                }
                if (source.Decorrelated is { } decorrelated) {
                    // The decorrelator keeps running through silence, which ends it
                    bool ran = decorrelated.Decorrelator.Process(samples == null ? silence : clamped, decorrelated.Sized, decorrelated.Samples);
                    for (int version = 0; version < DodoDecorrelator.Outputs; version++) {
                        FilterbankAnalysis analysis = decorrelated.Analysis[version];
                        if (!ran && analysis.Empty) {
                            continue;
                        }
                        analysis.Process(ran ? decorrelated.Samples[version] : default, slot);
                        if (decorrelated.Audible || decorrelated.PreviousAudible) {
                            reverbFed |= Add(decorrelated.PreviousGains[version], decorrelated.Gains[version],
                                decorrelated.PreviousSends[version], decorrelated.Sends[version], ramp);
                        }
                    }
                }
                if (samples == null && source.Analysis.Empty) {
                    continue;
                }
                source.Analysis.Process(samples == null ? default : clamped, slot);
                if (source.Audible || source.PreviousAudible) {
                    reverbFed |= Add(source.PreviousGains, source.Gains, source.PreviousSend, source.Send, ramp);
                }
            }
            if (reverbFed) {
                reverbLeft = reverbTail;
            }
            if (reverbLeft > 0) {
                Reverberate();
                reverbLeft--;
            }
            synthesis[0].Process(mix[0], output[0].AsSpan(s * hop, hop));
            synthesis[1].Process(mix[1], output[1].AsSpan(s * hop, hop));
        }
        limiter.Process(output[0].AsSpan(0, BlockSize), output[1].AsSpan(0, BlockSize));
        Advance();
    }

    /// <summary>
    /// Add the slot just analysed to the ears and the reverb with gains part of the way through the block.
    /// </summary>
    /// <returns>Whether the reverb was fed.</returns>
    bool Add(float[][] fromGains, float[][] toGains, float fromSend, float toSend, float ramp) {
        for (int ear = 0; ear < 2; ear++) {
            float[] from = fromGains[ear], to = toGains[ear], target = mix[ear];
            for (int i = 0; i < bands * 2; i += 2) {
                float re = from[i] + (to[i] - from[i]) * ramp, im = from[i + 1] + (to[i + 1] - from[i + 1]) * ramp;
                target[i] += slot[i] * re - slot[i + 1] * im;
                target[i + 1] += slot[i] * im + slot[i + 1] * re;
            }
        }
        float send = fromSend + (toSend - fromSend) * ramp;
        if (send == 0) {
            return false;
        }
        for (int i = 0; i < reverbBands * 2; i++) {
            reverbIn[i] += slot[i] * send;
        }
        return true;
    }

    public void Reset() {
        fresh = true;
        limiter.Reset();
        foreach (Source source in sources) {
            source.Analysis.Reset();
            if (source.Decorrelated is { } decorrelated) {
                decorrelated.Decorrelator.Reset();
                foreach (FilterbankAnalysis analysis in decorrelated.Analysis) {
                    analysis.Reset();
                }
            }
        }
        synthesis[0].Reset();
        synthesis[1].Reset();
        foreach (float[] section in allpass) {
            Array.Clear(section);
        }
        foreach (float[] line in reverbLines) {
            Array.Clear(line);
        }
        reverbLeft = 0;
    }

    /// <summary>
    /// One slot of the reverb: the sends, summed to one signal, go through allpass filters into four delay lines that
    /// feed each other; what the lines held a few slots ago is filtered and added to the ears.
    /// </summary>
    void Reverberate() {
        const float inputGain = 0.70710677f;
        for (int i = 0; i < reverbBands * 2; i++) {
            reverbIn[i] *= inputGain;
        }
        for (int section = 0; section < allpass.Length; section++) {
            float[] memory = allpass[section];
            float coefficient = data.AllpassCoefficients[section];
            int at = allpassAt[section] * bands * 2;
            for (int i = 0; i < reverbBands * 2; i++) {
                float held = memory[at + i], forward = reverbIn[i] - coefficient * held;
                reverbIn[i] = held + coefficient * forward;
                memory[at + i] = forward;
            }
            allpassAt[section] = (allpassAt[section] + 1) % data.AllpassDelays[section];
        }

        int width = bands * 2, write = reverbAt * width;
        int output = (reverbAt - data.ReverbOutputDelay + reverbLength) % reverbLength * width;
        float[] feedback = data.ReverbFeedback;
        for (int band = 0; band < reverbBands; band++) {
            int i = band * 2;
            for (int line = 0; line < lines; line++) {
                lineIn[line * 2] = reverbIn[i];
                lineIn[line * 2 + 1] = reverbIn[i + 1];
            }
            for (int from = 0; from < lines; from++) {
                int read = (reverbAt - data.ReverbDelays[from] + reverbLength) % reverbLength * width + i;
                float re = reverbLines[from][read], im = reverbLines[from][read + 1];
                for (int line = 0; line < lines; line++) {
                    lineIn[line * 2] += re * feedback[from * lines + line];
                    lineIn[line * 2 + 1] += im * feedback[from * lines + line];
                }
            }
            for (int line = 0; line < lines; line++) {
                float gainRe = data.ReverbGains[line][i], gainIm = data.ReverbGains[line][i + 1];
                float re = lineIn[line * 2], im = lineIn[line * 2 + 1];
                reverbLines[line][write + i] = re * gainRe - im * gainIm;
                reverbLines[line][write + i + 1] = re * gainIm + im * gainRe;
            }
            for (int line = 0; line < lines; line++) {
                float re = reverbLines[line][output + i], im = reverbLines[line][output + i + 1];
                for (int ear = 0; ear < 2; ear++) {
                    float gainRe = data.ReverbOutput[ear][line][i], gainIm = data.ReverbOutput[ear][line][i + 1];
                    mix[ear][i] += re * gainRe - im * gainIm;
                    mix[ear][i + 1] += re * gainIm + im * gainRe;
                }
            }
        }
        reverbAt = (reverbAt + 1) % reverbLength;
    }

    /// <summary>
    /// Compute the gains of every source that apply at a time in seconds, for the current head pose.
    /// </summary>
    void Control(double time) {
        foreach (Source source in sources) {
            Vec3 position = source.Position;
            double gain = 1;
            float size = 0;
            if (source.Blocks != null) {
                TimelinePoint point = ObjectsTimeline.At(source.Blocks, time);
                if (point.To == null) {
                    gain = 0;
                } else if (point.From == null) {
                    position = converted[point.To];
                    gain = point.To.Metadata.Gain;
                    size = sizes.GetValueOrDefault(point.To);
                } else {
                    position = converted[point.From] * (1 - point.Mix) + converted[point.To] * point.Mix;
                    gain = point.From.Metadata.Gain * (1 - point.Mix) + point.To.Metadata.Gain * point.Mix;
                    if (sizes.Count > 0) {
                        size = (float)(sizes.GetValueOrDefault(point.From) * (1 - point.Mix) + sizes.GetValueOrDefault(point.To) * point.Mix);
                    }
                }
            }
            source.Audible = gain != 0;
            source.Send = 0;
            if (source.Decorrelated is { } quiet) {
                // Its gains are filled in below when the object has a size
                quiet.Sized = size > 0;
                quiet.Audible = false;
                foreach (float[][] ears in quiet.Gains) {
                    Array.Clear(ears[0]);
                    Array.Clear(ears[1]);
                }
                Array.Clear(quiet.Sends);
            }
            if (!source.Audible) {
                Array.Clear(source.Gains[0]);
                Array.Clear(source.Gains[1]);
            } else if (source.Lfe) {
                Flat(source, data.Lfe, gain, gain);
            } else {
                DodoRoom room = data.Rooms[source.Mode];
                Vec3 turned = Placed(position, room);
                // An object with a size keeps a part of its sound, and its loudspeakers get the rest
                float kept = 1;
                Surround? surround = null;
                if (size > 0) {
                    kept = spread.Split((float)Math.Clamp(position.X, -1, 1) * .5f + .5f, (float)Math.Clamp(position.Y, -1, 1) * -.5f + .5f,
                        (float)Math.Clamp(position.Z, -1, 1), size, feeds, decorrelatedFeeds);
                    surround = Surrounding(source.Mode);
                    if (source.Decorrelated is { } decorrelated) {
                        Decorrelate(decorrelated, surround, source.Mode, gain);
                    }
                }
                if (source.Mode == offMode) {
                    // A plain pan by how far left the sound is
                    (double toLeft, double toRight) = Math.SinCos((Math.Clamp(-turned.X, -1, 1) * .5 + .5) * (Math.PI / 2));
                    if (surround != null) {
                        (toLeft, toRight) = (toLeft * kept, toRight * kept);
                        for (int speaker = 0; speaker < feeds.Length; speaker++) {
                            toLeft += feeds[speaker] * surround.Left[speaker];
                            toRight += feeds[speaker] * surround.Right[speaker];
                        }
                    }
                    Flat(source, null, gain * toLeft, gain * toRight);
                } else {
                    float[] gainsLeft = source.Gains[0], gainsRight = source.Gains[1];
                    source.Send = Virtualize(gainsLeft, gainsRight, source.Mode, room, turned.Y, -turned.X, turned.Z, gain);
                    if (surround != null) {
                        source.Send *= kept;
                        for (int i = 0; i < bands * 2; i++) {
                            gainsLeft[i] *= kept;
                            gainsRight[i] *= kept;
                        }
                        for (int speaker = 0; speaker < feeds.Length; speaker++) {
                            float feed = (float)(feeds[speaker] * gain);
                            if (feed == 0) {
                                continue;
                            }
                            float[] fromLeft = surround.Gains[speaker][0], fromRight = surround.Gains[speaker][1];
                            for (int i = 0; i < bands * 2; i++) {
                                gainsLeft[i] += feed * fromLeft[i];
                                gainsRight[i] += feed * fromRight[i];
                            }
                            source.Send += feed * surround.Sends[speaker];
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// The gains of each decorrelated version of an object: the sum of those of the loudspeakers it is added to.
    /// </summary>
    void Decorrelate(Decorrelated decorrelated, Surround surround, int mode, double gain) {
        for (int speaker = 0; speaker < decorrelatedFeeds.Length; speaker++) {
            float feed = (float)(decorrelatedFeeds[speaker] * gain);
            if (feed == 0) {
                continue;
            }
            int output = spread.DecorrelatorOutput(speaker);
            float[] toLeft = decorrelated.Gains[output][0], toRight = decorrelated.Gains[output][1];
            if (mode == offMode) {
                for (int band = 0; band < bands; band++) {
                    toLeft[band * 2] += feed * surround.Left[speaker];
                    toRight[band * 2] += feed * surround.Right[speaker];
                }
            } else {
                float[] fromLeft = surround.Gains[speaker][0], fromRight = surround.Gains[speaker][1];
                for (int i = 0; i < bands * 2; i++) {
                    toLeft[i] += feed * fromLeft[i];
                    toRight[i] += feed * fromRight[i];
                }
                decorrelated.Sends[output] += feed * surround.Sends[speaker];
            }
            decorrelated.Audible = true;
        }
    }

    /// <summary>
    /// Where a position of the Atmos cube is for the listener: scaled to the room of a mode, pulled towards the
    /// head until it is inside when it is not, and turned against the head. X is to the right, Y ahead, Z up.
    /// </summary>
    Vec3 Placed(Vec3 position, DodoRoom room) {
        double front = Math.Clamp(position.Y, -1, 1) * room.FrontScale, left = -Math.Clamp(position.X, -1, 1) * room.LeftScale;
        double up = Math.Clamp(position.Z, -1, 1) * room.UpScale;
        double shrink = Math.Min(Math.Min(Inside(front, room.FrontMin, room.FrontMax), Inside(left, room.LeftMin, room.LeftMax)),
            Inside(up, room.UpMin, room.UpMax));
        return listener.Rotate(new Vec3(-left, front, up) * shrink);
    }

    /// <summary>
    /// The loudspeakers for objects with a size in a mode, as they sound for the head as it is now turned.
    /// </summary>
    Surround Surrounding(int mode) {
        Surround surround = surrounds[mode];
        if (surround.Ready && surround.Listener == listener) {
            return surround;
        }
        DodoRoom room = data.Rooms[mode];
        for (int speaker = 0; speaker < spreadPositions.Length; speaker++) {
            Vec3 turned = Placed(spreadPositions[speaker], room);
            if (mode == offMode) {
                (double toLeft, double toRight) = Math.SinCos((Math.Clamp(-turned.X, -1, 1) * .5 + .5) * (Math.PI / 2));
                (surround.Left[speaker], surround.Right[speaker]) = ((float)toLeft, (float)toRight);
            } else {
                surround.Sends[speaker] = Virtualize(surround.Gains[speaker][0], surround.Gains[speaker][1], mode, room, turned.Y, -turned.X, turned.Z, 1);
            }
        }
        surround.Listener = listener;
        surround.Ready = true;
        return surround;
    }

    /// <summary>
    /// The same gain in every band, or that gain times a filter.
    /// </summary>
    static void Flat(Source source, float[]? filter, double left, double right) {
        for (int band = 0; band < bands; band++) {
            float level = filter?[band] ?? 1;
            source.Gains[0][band * 2] = (float)(left * level);
            source.Gains[1][band * 2] = (float)(right * level);
            source.Gains[0][band * 2 + 1] = source.Gains[1][band * 2 + 1] = 0;
        }
    }

    /// <summary>
    /// The gains of a source in the virtual room: per ear and band a weighted sum of the head filters by the
    /// source's direction, a level by how far each ear is, a phase turn for the ear that is farther away, and a
    /// reverb send by the distance.
    /// </summary>
    /// <returns>The reverb send.</returns>
    float Virtualize(float[] gainsLeft, float[] gainsRight, int mode, DodoRoom room, double front, double left, double up, double gain) {
        double distance = Math.Sqrt(front * front + left * left + up * up);
        if (distance > 1e-6) {
            (front, left, up) = (front / distance, left / distance, up / distance);
        } else {
            (front, left, up) = (1, 0, 0);
        }
        // Closer than the minimum distance, the direction fades out and an even sound is left
        double directional = Math.Min(distance / room.MinDistance, 1), clamped = Math.Max(distance, room.MinDistance);

        double metres = mode == nearMode && data.NearIsDry ? 0 : room.DistanceScale * distance * data.DistanceFactor;
        double level = gain * Math.Sqrt(1 / (data.LoudnessCorrection * metres * metres + 1));
        float send = (float)(metres * level);

        // The ear that is farther from the source gets less of it
        (double pathLeft, double pathRight) = Paths(front, left, up, clamped, room, data.HeadRadiusGain, data.HeadRadiusGainResidual);
        double norm = 1 / Math.Sqrt(pathLeft * pathLeft + pathRight * pathRight);
        double toLeft = directional * pathRight * norm * level, toRight = directional * pathLeft * norm * level;
        double even = (1 - directional) * evenGain * level;
        Basis(front, left, up, basis);
        Array.Clear(gainsLeft);
        Array.Clear(gainsRight);
        for (int k = 0; k < directions; k++) {
            float weightLeft = (float)(k == 0 ? even + toLeft : basis[k] * toLeft), weightRight = (float)(k == 0 ? even + toRight : basis[k] * toRight);
            float[] headLeft = data.HeadLeft[k], headRight = data.HeadRight[k];
            for (int i = 0; i < bands * 2; i++) {
                gainsLeft[i] += weightLeft * headLeft[i];
                gainsRight[i] += weightRight * headRight[i];
            }
        }

        // The delay between the ears, as a phase that grows with the band's frequency, on the ear the sound reaches last
        (pathLeft, pathRight) = Paths(front, left, up, clamped, room, data.HeadRadiusDelay, data.HeadRadiusDelayResidual);
        double delay = sampleRate / speedOfSound * directional * Math.Abs(pathLeft - pathRight) * room.DistanceScale;
        float[] late = pathRight <= pathLeft ? gainsLeft : gainsRight;
        double turnRe = 1, turnIm = 0, stepRe = 1, stepIm = 0;
        int step = 0;
        for (int band = 0; band < data.PhaseCodes.Length; band++) {
            int code = data.PhaseCodes[band];
            if (code == 1) {
                (stepIm, stepRe) = Math.SinCos(delay * data.PhaseSteps[step++]);
            }
            if (code != 2) {
                (turnRe, turnIm) = (turnRe * stepRe - turnIm * stepIm, turnIm * stepRe + turnRe * stepIm);
            }
            float re = late[band * 2], im = late[band * 2 + 1];
            late[band * 2] = (float)(re * turnRe - im * turnIm);
            late[band * 2 + 1] = (float)(im * turnRe + re * turnIm);
        }
        return send;
    }

    /// <summary>
    /// How far the source is from each ear, in units of the room: to a point on each side of the head, plus what
    /// going around the head adds.
    /// </summary>
    (double Left, double Right) Paths(double front, double left, double up, double distance, DodoRoom room, double radius, double radiusAround) {
        double pathLeft = 1, pathRight = 1;
        double[] fromLeft = basisLeft, fromRight = basisRight;
        if (radius == 0) {
            if (radiusAround == 0) {
                return (distance, distance);
            }
            Basis(front, left, up, basisLeft);
            fromRight = basisLeft;
        } else {
            double offset = radius * room.InverseDistanceScale / distance, across = front * front + up * up;
            pathLeft = Math.Sqrt(across + (left - offset) * (left - offset));
            pathRight = Math.Sqrt(across + (left + offset) * (left + offset));
            if (radiusAround == 0) {
                return (pathLeft * distance, pathRight * distance);
            }
            Basis(front / pathLeft, (left - offset) / pathLeft, up / pathLeft, basisLeft);
            Basis(front / pathRight, (left + offset) / pathRight, up / pathRight, basisRight);
        }
        double aroundLeft = 0, aroundRight = 0;
        for (int k = 0; k < directions; k++) {
            aroundLeft += fromLeft[k] * data.ResidualDelayLeft[k];
            aroundRight += fromRight[k] * data.ResidualDelayRight[k];
        }
        double around = 2 * radiusAround * room.InverseDistanceScale;
        return (pathLeft * distance + Math.Max(aroundLeft, 0) * around, pathRight * distance + Math.Max(aroundRight, 0) * around);
    }

    /// <summary>
    /// How much a coordinate has to shrink to be within its bounds.
    /// </summary>
    static double Inside(double value, double min, double max) => value > max ? max / value : value < min ? min / value : 1;

    /// <summary>
    /// The 36 functions of a direction (a unit vector: front, left, up) the head filters are weighted by:
    /// the products of its coordinates up to the fifth degree that do not repeat each other on the sphere,
    /// each less its mean over the sphere.
    /// </summary>
    static void Basis(double x, double y, double z, double[] result) {
        double xx = x * x, yy = y * y, xy = x * y, xz = x * z, yz = y * z, x4 = xx * xx, y4 = yy * yy, xxyy = xx * yy;
        result[0] = 1;
        result[1] = x;
        result[2] = y;
        result[3] = z;
        result[4] = xx - 1.0 / 3;
        result[5] = xy;
        result[6] = xz;
        result[7] = yy - 1.0 / 3;
        result[8] = yz;
        result[9] = (xx - 3.0 / 5) * x;
        result[10] = (xx - 1.0 / 5) * y;
        result[11] = (xx - 1.0 / 5) * z;
        result[12] = (yy - 1.0 / 5) * x;
        result[13] = yz * x;
        result[14] = (yy - 3.0 / 5) * y;
        result[15] = (yy - 1.0 / 5) * z;
        result[16] = x4 - 1.0 / 5;
        result[17] = xx * xy;
        result[18] = xx * xz;
        result[19] = xxyy - 1.0 / 15;
        result[20] = xx * yz;
        result[21] = xy * yy;
        result[22] = yy * xz;
        result[23] = y4 - 1.0 / 5;
        result[24] = yy * yz;
        result[25] = (x4 - 3.0 / 7) * x;
        result[26] = (x4 - 3.0 / 35) * y;
        result[27] = (x4 - 3.0 / 35) * z;
        result[28] = (xxyy - 3.0 / 35) * x;
        result[29] = xy * xx * z;
        result[30] = (xxyy - 3.0 / 35) * y;
        result[31] = (xxyy - 1.0 / 35) * z;
        result[32] = (y4 - 3.0 / 35) * x;
        result[33] = xy * yy * z;
        result[34] = (y4 - 3.0 / 7) * y;
        result[35] = (y4 - 3.0 / 35) * z;
    }

    /// <summary>
    /// Make the gains just computed those of the previous block.
    /// </summary>
    void Advance() {
        foreach (Source source in sources) {
            (source.Gains, source.PreviousGains) = (source.PreviousGains, source.Gains);
            source.PreviousSend = source.Send;
            source.PreviousAudible = source.Audible;
            if (source.Decorrelated is { } decorrelated) {
                (decorrelated.Gains, decorrelated.PreviousGains) = (decorrelated.PreviousGains, decorrelated.Gains);
                (decorrelated.Sends, decorrelated.PreviousSends) = (decorrelated.PreviousSends, decorrelated.Sends);
                decorrelated.PreviousAudible = decorrelated.Audible;
            }
        }
    }
}
