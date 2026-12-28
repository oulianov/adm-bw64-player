using System.Numerics;
using AdmBw64Player.Ear;

namespace AdmBw64Player.Apap;

/// <summary>
/// An approximation of how Apap's spatial mixer renders a bed and objects to headphones, rebuilt from measurements
/// of the unit: every sound is a point source through the head filter of its direction (the three measured
/// directions around it, blended), next to an early room response for its azimuth and a late reverb shared by all
/// sounds. Bed channels come from the virtual loudspeakers a preset places; the LFE is only low-passed.
/// Output channel 0 is the left ear, 1 the right ear.
/// </summary>
public sealed class ApapRenderer : IBlockRenderer {
    // How much of a sound goes to the room, from none (0) to all (1): the unit's default, which the presets keep
    const double roomBlend = 0.5;
    // The unit's default distance curve: no gain change up to the reference distance, then inversely with the
    // distance, within the range of gains it allows
    const double referenceDistance = 1, maxDistance = 1000, minDistanceGain = 0, maxDistanceGain = 10;
    // What the unit plays the LFE louder by, on top of the preset's gain for it (measured: 9.99 dB)
    const double lfeBoost = 3.1583;
    // The LFE low-pass is a second-order Butterworth filter
    const double lfeQ = 0.70710678118654752;
    // An all-pass filter of the reverb send has faded by 120 dB after this many trips around its delay
    const int decorrelatorTrips = 12;

    /// <summary>
    /// What a source is rendered with at one moment: its gains, the early room response of its azimuth, and the
    /// three measured directions that make up its head filter with their weights.
    /// </summary>
    struct State {
        public bool Audible;
        public float Direct, Room;
        public int Early, A, B, C;
        public float WeightA, WeightB, WeightC;

        public readonly bool SameFilter(in State other) => A == other.A && B == other.B && C == other.C &&
            WeightA == other.WeightA && WeightB == other.WeightB && WeightC == other.WeightC;
    }

    /// <summary>
    /// A first-order all-pass filter around a delay (Schroeder's), which blurs a signal in time without colouring it.
    /// </summary>
    sealed class AllPass(int delay) {
        readonly float[] line = new float[delay];
        int at;

        public void Process(Span<float> samples, float coefficient) {
            for (int i = 0; i < samples.Length; i++) {
                float held = line[at], forward = samples[i] - coefficient * held;
                samples[i] = held + coefficient * forward;
                line[at] = forward;
                at = at + 1 == line.Length ? 0 : at + 1;
            }
        }

        public void Reset() {
            Array.Clear(line);
            at = 0;
        }
    }

    sealed class Source(int channel, int fftSize, int partitions, int bins, int headPartitions) {
        public readonly int Channel = channel;
        // An object's blocks; null for a bed channel, which stays at Position
        public IReadOnlyList<ObjectsBlock>? Blocks;
        public Vec3 Position;
        // The virtual loudspeaker of a bed channel the preset places; null for sounds that are moved along with the bed
        public ChannelOverride? Speaker;
        public AllPass[]? Decorrelator;
        // Samples the decorrelator still rings for, and how long it rings after a sound
        public int Ringing, RingTime;

        // The last samples, as many as the FFT takes, and their spectra at each of the last blocks, in a ring
        public readonly float[] Window = new float[fftSize];
        public readonly float[] HistoryRe = new float[partitions * bins], HistoryIm = new float[partitions * bins];
        public readonly bool[] Active = new bool[partitions];
        public int QuietBlocks;

        // Spectra of the pieces of the head filter, left ear then right ear: the one in use and the one before it
        public float[] FilterRe = new float[2 * headPartitions * bins], FilterIm = new float[2 * headPartitions * bins];
        public float[] OldFilterRe = new float[2 * headPartitions * bins], OldFilterIm = new float[2 * headPartitions * bins];
        // What the filter in use was made for
        public State Filter;
        public bool HasFilter;

        // At the end of the current block and of the one before
        public State Now, Before;
        // Whether Now is known: it is not while nothing of the source can be heard
        public bool Primed;
        public int Hint = -1;
    }

    sealed class LfeSource(int channel, int blockSize, int delay) {
        public readonly int Channel = channel;
        public readonly DelayLine Delay = new(blockSize, delay);
        public readonly float[] Filtered = new float[blockSize];
        // State of the low-pass filter
        public double First, Second;
    }

    public int BlockSize { get; }

    public int OutputChannels => 2;

    /// <summary>
    /// The delay of the unit, which every sound goes through: the lead-in of the head filters and the delay behind them.
    /// </summary>
    public int Latency => data.Latency;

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

    readonly ApapData data;
    readonly int sampleRate, bins, partitions, headPartitions, earlyPartitions, windowBlocks;
    readonly RealFft fft;
    readonly List<Source> sources = [];
    readonly List<LfeSource> lfes = [];
    // Where each block of an object is in the room, as a vector from the listener
    readonly Dictionary<ObjectsBlock, Vec3> converted = new(ReferenceEqualityComparer.Instance);
    // Spectra of the pieces of each early room response, left ear then right ear
    readonly float[][] earlyRe, earlyIm;
    readonly FirFilterMatrix late;
    readonly MixBus send;
    readonly float[][] lateOutput;
    // Sums of spectra per ear: sources that did not change, then changed sources as they were and as they are now
    readonly float[][] sumRe = new float[6][], sumIm = new float[6][];
    const int steady = 0, fromOld = 2, toNew = 4;
    readonly float[] time, faded, scratch;
    readonly double lfeB0, lfeB1, lfeA1, lfeA2;
    readonly float lfeGain;
    int head;

    /// <summary>
    /// Prepare to render items of a file. HOA items are left out.
    /// </summary>
    /// <param name="items">What to render. Channel numbers refer to the input of <see cref="Process"/>.</param>
    /// <exception cref="NotSupportedException">The sample rate is not that of the filters.</exception>
    public ApapRenderer(ApapData data, IReadOnlyList<RenderItem> items, int blockSize, int sampleRate) {
        if (sampleRate != data.SampleRate) {
            throw new NotSupportedException($"The Apap filters are for {data.SampleRate} Hz, not {sampleRate} Hz.");
        }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);
        this.data = data;
        this.sampleRate = sampleRate;
        BlockSize = blockSize;

        // Filters are applied in pieces of one block, each on the spectrum of the last two blocks or more
        int size = 8;
        while (size < 2 * blockSize) {
            size *= 2;
        }
        fft = new RealFft(size);
        bins = fft.Bins;
        windowBlocks = (size + blockSize - 1) / blockSize;
        headPartitions = (data.KernelLength + blockSize - 1) / blockSize;
        earlyPartitions = data.Room ? (data.Latency + data.EarlyLength + blockSize - 1) / blockSize : 0;
        partitions = Math.Max(headPartitions, earlyPartitions);
        time = new float[size];
        faded = new float[blockSize];
        scratch = new float[blockSize];
        for (int i = 0; i < sumRe.Length; i++) {
            sumRe[i] = new float[bins];
            sumIm[i] = new float[bins];
        }

        // The room comes out as late as the direct sound does
        earlyRe = new float[data.Room ? data.Early.Length : 0][];
        earlyIm = new float[earlyRe.Length][];
        float[] delayed = new float[earlyPartitions * blockSize];
        for (int i = 0; i < earlyRe.Length; i++) {
            earlyRe[i] = new float[2 * earlyPartitions * bins];
            earlyIm[i] = new float[2 * earlyPartitions * bins];
            for (int ear = 0; ear < 2; ear++) {
                Array.Clear(delayed);
                data.Early[i].AsSpan(ear * data.EarlyLength, data.EarlyLength).CopyTo(delayed.AsSpan(data.Latency));
                for (int p = 0; p < earlyPartitions; p++) {
                    Array.Clear(time);
                    delayed.AsSpan(p * blockSize, blockSize).CopyTo(time);
                    fft.Forward(time, earlyRe[i].AsSpan((ear * earlyPartitions + p) * bins, bins), earlyIm[i].AsSpan((ear * earlyPartitions + p) * bins, bins));
                }
            }
        }
        int lateLength = data.Latency + data.Late[0].Length;
        late = new FirFilterMatrix(1, 2, blockSize, lateLength);
        if (data.Room) {
            float[][] lateFilters = [new float[lateLength], new float[lateLength]];
            for (int ear = 0; ear < 2; ear++) {
                data.Late[ear].CopyTo(lateFilters[ear].AsSpan(data.Latency));
            }
            late.SetRoutes([(0, 0, lateFilters[0]), (0, 1, lateFilters[1])], false);
        }
        send = new MixBus(1, blockSize);
        lateOutput = [new float[blockSize], new float[blockSize]];

        double omega = 2 * Math.PI * data.LfeLowPass / sampleRate, alpha = Math.Sin(omega) / (2 * lfeQ), scale = 1 + alpha;
        lfeB0 = (1 - Math.Cos(omega)) / 2 / scale;
        lfeB1 = (1 - Math.Cos(omega)) / scale;
        lfeA1 = -2 * Math.Cos(omega) / scale;
        lfeA2 = (1 - alpha) / scale;
        lfeGain = (float)((data.Overrides.TryGetValue(ApapLayout.Lfe, out ChannelOverride lfe) ? lfe.Gain : 1) * lfeBoost);

        foreach (RenderItem item in items) {
            switch (item) {
                case ObjectsItem objects:
                    foreach (ObjectsBlock block in objects.Blocks) {
                        // The direction and distance that mean the same place, for positions in the Atmos cube
                        PolarPosition polar = block.Metadata.Cartesian ? Conversion.PointCartToPolar(block.Metadata.CartesianPosition) : block.Metadata.Position;
                        converted[block] = Geometry.Cart(polar.Azimuth, polar.Elevation, polar.Distance);
                    }
                    sources.Add(new(objects.Channel, size, partitions, bins, headPartitions) { Blocks = objects.Blocks });
                    break;
                case DirectSpeakersItem speaker:
                    DirectSpeakersTypeMetadata metadata = speaker.Metadata;
                    if (IsLfe(metadata)) {
                        lfes.Add(new(speaker.Channel, blockSize, data.Latency));
                        break;
                    }
                    Source source = new(speaker.Channel, size, partitions, bins, headPartitions);
                    string name = metadata.SpeakerLabels.Count > 0 ? metadata.SpeakerLabels[0] : "";
                    string role = name[(name.LastIndexOf(':') + 1)..].ToUpperInvariant();
                    int label = ApapLayout.Label(name);
                    if (label != 0 && data.Overrides.TryGetValue(label, out ChannelOverride placed)) {
                        source.Speaker = placed;
                    } else if (role is "U+090" or "U-090") {
                        // The top sides of a 7.1.2 bed have no virtual loudspeaker: they are moved along like an object
                        source.Position = ApapLayout.Direction(role == "U+090" ? -ApapLayout.TopSideAzimuth : ApapLayout.TopSideAzimuth, ApapLayout.TopSideElevation);
                        label = role == "U+090" ? ApapLayout.VerticalHeightLeft : ApapLayout.VerticalHeightRight;
                    } else {
                        PolarPosition polar = metadata.Cartesian is { } c ? Conversion.PointCartToPolar(new(c.X, c.Y, c.Z)) :
                            metadata.Polar is { } p ? new(p.Azimuth, p.Elevation) : new(0, 0);
                        source.Position = Geometry.Cart(polar.Azimuth, polar.Elevation);
                    }
                    // The unit decorrelates the reverb sends of the bed, not those of objects
                    if (data.Room && data.DecorrelationDelays.TryGetValue(label, out int[]? delays)) {
                        source.Decorrelator = [.. delays.Select(delay => new AllPass(delay))];
                        source.RingTime = decorrelatorTrips * delays.Sum();
                    }
                    sources.Add(source);
                    break;
            }
        }
        Reset();
    }

    public void Process(ReadOnlySpan<float[]?> input, long blockStart, float[][] output) {
        Rotation listener = Rotation.Of(Pose);
        double start = blockStart / (double)sampleRate, end = (blockStart + BlockSize) / (double)sampleRate;
        head = (head + partitions - 1) % partitions;
        send.Clear();
        for (int i = 0; i < sumRe.Length; i++) {
            Array.Clear(sumRe[i]);
            Array.Clear(sumIm[i]);
        }

        bool anySteady = false, anyFade = false;
        foreach (Source source in sources) {
            float[]? block = source.Channel >= 0 && source.Channel < input.Length ? input[source.Channel] : null;
            bool sound = block != null && block.AsSpan(0, BlockSize).IndexOfAnyExcept(0f) >= 0;
            if (!Remember(source, block, sound)) {
                // Nothing of it is left to hear but what its decorrelator still holds
                source.Primed = false;
                Send(source, null, 0, 0);
                continue;
            }

            if (source.Primed) {
                source.Before = source.Now;
            } else {
                // Nothing came before this block: it starts from what applies at its first sample
                Update(source, start, listener, ref source.Now);
                if (source.Now.Audible) {
                    BuildFilter(source);
                }
                source.Before = source.Now;
                source.Primed = true;
            }
            // Each block moves to what applies at its end
            Update(source, end, listener, ref source.Now);
            bool newFilter = source.Now.Audible && !(source.HasFilter && source.Filter.SameFilter(source.Now));
            if (newFilter) {
                (source.FilterRe, source.OldFilterRe) = (source.OldFilterRe, source.FilterRe);
                (source.FilterIm, source.OldFilterIm) = (source.OldFilterIm, source.FilterIm);
                BuildFilter(source);
            }

            if (!newFilter && source.Now.Direct == source.Before.Direct && source.Now.Room == source.Before.Room && source.Now.Early == source.Before.Early) {
                if (source.Now.Audible) {
                    Add(steady, source, source.FilterRe, source.FilterIm, source.Now);
                    anySteady = true;
                }
            } else {
                if (source.Before.Audible) {
                    Add(fromOld, source, newFilter ? source.OldFilterRe : source.FilterRe, newFilter ? source.OldFilterIm : source.FilterIm, source.Before);
                }
                if (source.Now.Audible) {
                    Add(toNew, source, source.FilterRe, source.FilterIm, source.Now);
                }
                anyFade = true;
            }
            Send(source, sound ? block : null, source.Before.Room, source.Now.Room);
        }

        late.Process(send.Channels, lateOutput);
        float step = 1f / BlockSize;
        for (int ear = 0; ear < 2; ear++) {
            Span<float> target = output[ear].AsSpan(0, BlockSize);
            if (anySteady) {
                // The start of the transform is wrapped around; its last block is the valid output
                fft.Inverse(sumRe[steady + ear], sumIm[steady + ear], time);
                time.AsSpan(time.Length - BlockSize).CopyTo(target);
            } else {
                target.Clear();
            }
            if (anyFade) {
                fft.Inverse(sumRe[fromOld + ear], sumIm[fromOld + ear], time);
                time.AsSpan(time.Length - BlockSize).CopyTo(faded);
                fft.Inverse(sumRe[toNew + ear], sumIm[toNew + ear], time);
                ReadOnlySpan<float> now = time.AsSpan(time.Length - BlockSize);
                // A linear fade from what the sources were to what they are, complete on the last sample
                for (int n = 0; n < BlockSize; n++) {
                    target[n] += faded[n] + (now[n] - faded[n]) * ((n + 1) * step);
                }
            }
            AddTo(target, lateOutput[ear]);
        }

        foreach (LfeSource lfe in lfes) {
            float[]? block = lfe.Channel >= 0 && lfe.Channel < input.Length ? input[lfe.Channel] : null;
            if (lfe.Delay.Write(LowPass(lfe, block))) {
                lfe.Delay.Read(scratch, data.Latency, data.Latency);
                AddTo(output[0].AsSpan(0, BlockSize), scratch);
                AddTo(output[1].AsSpan(0, BlockSize), scratch);
            }
        }
    }

    public void Reset() {
        foreach (Source source in sources) {
            Array.Clear(source.Window);
            Array.Clear(source.Active);
            source.QuietBlocks = windowBlocks;
            source.Primed = false;
            source.HasFilter = false;
            source.Hint = -1;
            source.Ringing = 0;
            if (source.Decorrelator != null) {
                foreach (AllPass filter in source.Decorrelator) {
                    filter.Reset();
                }
            }
        }
        foreach (LfeSource lfe in lfes) {
            lfe.Delay.Reset();
            lfe.First = lfe.Second = 0;
        }
        late.Reset();
    }

    /// <summary>
    /// Take in a block of a source. False when nothing of the source is left in the blocks the filters reach back to.
    /// </summary>
    bool Remember(Source source, float[]? block, bool sound) {
        source.Active[head] = sound || source.QuietBlocks + 1 < windowBlocks;
        if (sound || source.QuietBlocks < windowBlocks) {
            float[] window = source.Window;
            Array.Copy(window, BlockSize, window, 0, window.Length - BlockSize);
            if (sound) {
                block.AsSpan(0, BlockSize).CopyTo(window.AsSpan(window.Length - BlockSize));
                source.QuietBlocks = 0;
            } else {
                Array.Clear(window, window.Length - BlockSize, BlockSize);
                source.QuietBlocks++;
            }
            if (source.Active[head]) {
                fft.Forward(window, source.HistoryRe.AsSpan(head * bins, bins), source.HistoryIm.AsSpan(head * bins, bins));
            }
        }
        return source.Active.AsSpan().Contains(true);
    }

    /// <summary>
    /// What a source is rendered with at a time in seconds, for a head orientation.
    /// </summary>
    void Update(Source source, double time, Rotation listener, ref State state) {
        double gain = 1;
        Vec3 position = source.Position;
        if (source.Blocks != null) {
            TimelinePoint point = ObjectsTimeline.At(source.Blocks, time);
            if (point.To == null) {
                gain = 0;
            } else if (point.From == null) {
                position = converted[point.To];
                gain = point.To.Metadata.Gain;
            } else {
                position = converted[point.From] * (1 - point.Mix) + converted[point.To] * point.Mix;
                gain = point.From.Metadata.Gain * (1 - point.Mix) + point.To.Metadata.Gain * point.Mix;
            }
        }
        if (gain == 0) {
            state.Audible = false;
            state.Direct = state.Room = 0;
            return;
        }

        Vec3 direction;
        double speakerGain, adjustment, distance;
        if (source.Speaker is ChannelOverride speaker) {
            (direction, speakerGain, adjustment, distance) = (speaker.Direction, speaker.Gain, speaker.DirectToRoom, speaker.Distance);
        } else {
            distance = position.Norm;
            data.Layout.Move(distance > 1e-6 ? position / distance : new Vec3(0, 1, 0), out direction, out speakerGain, out adjustment);
            if (distance < 1) {
                // Closer than the loudspeakers, a sound takes on what applies to sounds at the head
                speakerGain += (1 - distance) * (data.Head.Gain - speakerGain);
                adjustment += (1 - distance) * (data.Head.DirectToRoom - adjustment);
            }
        }

        double direct = Math.Clamp(referenceDistance / Math.Clamp(distance, referenceDistance, maxDistance), minDistanceGain, maxDistanceGain), room = 0;
        if (data.Room) {
            // The blend shares the power between direct sound and room, weighted by the direct-to-room ratio
            double ratio = Math.Pow(10, (data.DirectToRoom + adjustment) / 20);
            double norm = 1 / Math.Sqrt(roomBlend + ratio * ratio * (1 - roomBlend));
            direct *= Math.Sqrt(1 - roomBlend) * ratio * norm;
            room = Math.Sqrt(roomBlend) * norm;
        }
        state.Audible = true;
        state.Direct = (float)(gain * speakerGain * direct * data.DirectNorm);
        state.Room = (float)(gain * speakerGain * room);

        Vec3 turned = listener.Rotate(direction);
        data.Locate(turned, ref source.Hint, out state.A, out state.B, out state.C, out double a, out double b, out double c);
        (state.WeightA, state.WeightB, state.WeightC) = ((float)a, (float)b, (float)c);
        state.Early = data.Room ? data.EarlyIndex(Math.Atan2(turned.X, turned.Y) * (180 / Math.PI)) : 0;
    }

    /// <summary>
    /// Make the head filter of a source's current direction: the filters of the three measured directions around it, blended.
    /// </summary>
    void BuildFilter(Source source) {
        ref State state = ref source.Now;
        float[] a = data.HeadKernels[state.A], b = data.HeadKernels[state.B], c = data.HeadKernels[state.C];
        int length = data.KernelLength;
        for (int ear = 0; ear < 2; ear++) {
            for (int p = 0; p < headPartitions; p++) {
                int from = ear * length + p * BlockSize, count = Math.Min(BlockSize, length - p * BlockSize);
                for (int n = 0; n < count; n++) {
                    time[n] = state.WeightA * a[from + n] + state.WeightB * b[from + n] + state.WeightC * c[from + n];
                }
                Array.Clear(time, count, time.Length - count);
                fft.Forward(time, source.FilterRe.AsSpan((ear * headPartitions + p) * bins, bins), source.FilterIm.AsSpan((ear * headPartitions + p) * bins, bins));
            }
        }
        source.Filter = state;
        source.HasFilter = true;
    }

    /// <summary>
    /// Add what a source gives both ears, direct sound and early room, to one of the sums of spectra: each piece of
    /// each filter applied to the source as it was that many blocks ago.
    /// </summary>
    void Add(int sum, Source source, float[] filterRe, float[] filterIm, in State state) {
        for (int ear = 0; ear < 2; ear++) {
            Span<float> re = sumRe[sum + ear], im = sumIm[sum + ear];
            for (int p = 0; p < headPartitions; p++) {
                int slot = (head + p) % partitions, piece = (ear * headPartitions + p) * bins;
                if (source.Active[slot]) {
                    MultiplyAdd(source.HistoryRe.AsSpan(slot * bins, bins), source.HistoryIm.AsSpan(slot * bins, bins),
                        filterRe.AsSpan(piece, bins), filterIm.AsSpan(piece, bins), state.Direct, re, im);
                }
            }
            if (state.Room == 0) {
                continue;
            }
            for (int p = 0; p < earlyPartitions; p++) {
                int slot = (head + p) % partitions, piece = (ear * earlyPartitions + p) * bins;
                if (source.Active[slot]) {
                    MultiplyAdd(source.HistoryRe.AsSpan(slot * bins, bins), source.HistoryIm.AsSpan(slot * bins, bins),
                        earlyRe[state.Early].AsSpan(piece, bins), earlyIm[state.Early].AsSpan(piece, bins), state.Room, re, im);
                }
            }
        }
    }

    /// <summary>
    /// Send a block of a source to the late reverb, with a gain that moves over the block, through the source's
    /// decorrelator if it has one.
    /// </summary>
    void Send(Source source, float[]? block, float before, float now) {
        if (!data.Room) {
            return;
        }
        float step = (now - before) / BlockSize;
        bool sent = block != null && (before != 0 || now != 0);
        if (source.Decorrelator == null) {
            if (sent) {
                send.Add(0, block, before + step, step);
            }
            return;
        }
        if (!sent && source.Ringing <= 0) {
            return;
        }

        Span<float> samples = scratch;
        if (sent) {
            for (int n = 0; n < BlockSize; n++) {
                samples[n] = block![n] * (before + step * (n + 1));
            }
            source.Ringing = source.RingTime;
        } else {
            samples.Clear();
            source.Ringing -= BlockSize;
        }
        foreach (AllPass filter in source.Decorrelator) {
            filter.Process(samples, (float)data.DecorrelationCoefficient);
        }
        send.Add(0, samples, 1, 0);
    }

    /// <summary>
    /// A block of the LFE, low-passed and at its level. Null when there is nothing to play.
    /// </summary>
    float[]? LowPass(LfeSource lfe, float[]? block) {
        bool sound = block != null && block.AsSpan(0, BlockSize).IndexOfAnyExcept(0f) >= 0;
        if (!sound && Math.Abs(lfe.First) + Math.Abs(lfe.Second) < 1e-30) {
            lfe.First = lfe.Second = 0;
            return null;
        }
        double first = lfe.First, second = lfe.Second;
        for (int n = 0; n < BlockSize; n++) {
            double x = sound ? block![n] : 0, y = lfeB0 * x + first;
            first = lfeB1 * x - lfeA1 * y + second;
            second = lfeB0 * x - lfeA2 * y;
            lfe.Filtered[n] = (float)y * lfeGain;
        }
        (lfe.First, lfe.Second) = (first, second);
        return lfe.Filtered;
    }

    /// <summary>
    /// Whether a bed channel is the LFE: by its low-pass filter or by its label.
    /// </summary>
    static bool IsLfe(DirectSpeakersTypeMetadata metadata) {
        if (metadata.LowPass <= 200 && metadata.HighPass == null) {
            return true;
        }
        foreach (string label in metadata.SpeakerLabels) {
            if (label[(label.LastIndexOf(':') + 1)..].StartsWith("LFE", StringComparison.OrdinalIgnoreCase) || label.EndsWith("_LFE", StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
        }
        return false;
    }

    static void AddTo(Span<float> target, ReadOnlySpan<float> source) {
        int n = target.Length, i = 0;
        source = source[..n];
        for (; i <= n - Vector<float>.Count; i += Vector<float>.Count) {
            (new Vector<float>(target[i..]) + new Vector<float>(source[i..])).CopyTo(target[i..]);
        }
        for (; i < n; i++) {
            target[i] += source[i];
        }
    }

    /// <summary>
    /// Add the product of two spectra, scaled, to a third one.
    /// </summary>
    static void MultiplyAdd(ReadOnlySpan<float> aRe, ReadOnlySpan<float> aIm, ReadOnlySpan<float> bRe, ReadOnlySpan<float> bIm, float gain,
        Span<float> sumRe, Span<float> sumIm) {
        int n = sumRe.Length, i = 0;
        // Slicing everything to one length lets the compiler drop the bounds checks
        aRe = aRe[..n];
        aIm = aIm[..n];
        bRe = bRe[..n];
        bIm = bIm[..n];
        sumIm = sumIm[..n];
        Vector<float> gains = new(gain);
        for (; i <= n - Vector<float>.Count; i += Vector<float>.Count) {
            Vector<float> ar = new Vector<float>(aRe[i..]) * gains, ai = new Vector<float>(aIm[i..]) * gains, br = new(bRe[i..]), bi = new(bIm[i..]);
            (new Vector<float>(sumRe[i..]) + ar * br - ai * bi).CopyTo(sumRe[i..]);
            (new Vector<float>(sumIm[i..]) + ar * bi + ai * br).CopyTo(sumIm[i..]);
        }
        for (; i < n; i++) {
            float ar = aRe[i] * gain, ai = aIm[i] * gain;
            sumRe[i] += ar * bRe[i] - ai * bIm[i];
            sumIm[i] += ar * bIm[i] + ai * bRe[i];
        }
    }
}
