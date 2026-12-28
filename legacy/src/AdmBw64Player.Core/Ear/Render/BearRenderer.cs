// Ports the signal flow of visr_bear: top.cpp, dsp.cpp, control.cpp, per_ear_delay.cpp, select_brir.cpp,
// brir_interpolation_controller.cpp, listener_adaptation.cpp, gain_calc_objects.cpp, direct_diffuse_split.cpp,
// direct_delay_calc.cpp, gain_norm.cpp, static_delay_calc.cpp, direct_speakers_gain_calc.cpp,
// direct_speakers_delay_calc.cpp, direct_speakers_gain_norm.cpp and gain_calc_hoa.cpp.
namespace AdmBw64Player.Ear;

/// <summary>
/// The BEAR (Binaural EBU ADM Renderer): renders to headphones by panning sounds over virtual loudspeakers and
/// filtering each loudspeaker with the binaural room impulse responses (BRIRs) of a data file, following the head.
/// Output channel 0 is the left ear, 1 the right ear.
/// </summary>
public sealed class BearRenderer : IBlockRenderer {
    /// <summary>
    /// A channel panned over the virtual loudspeakers through a delay of its own for each ear.
    /// Gains and delays are kept for the end of the previous block and of the current one, to move between them.
    /// </summary>
    class Panned(int channel, int speakers, DelayLine delay) {
        public readonly int Channel = channel;
        public readonly DelayLine Delay = delay;
        public float[] Gains = new float[speakers], PreviousGains = new float[speakers];
        public double DelayLeft, DelayRight, PreviousDelayLeft, PreviousDelayRight;
    }

    sealed class ObjectInput(int channel, int speakers, DelayLine delay, ObjectsGains timeline) : Panned(channel, speakers, delay) {
        public readonly ObjectsGains Timeline = timeline;
        public float[] Diffuse = new float[speakers], PreviousDiffuse = new float[speakers];
    }

    sealed class SpeakerInput(int channel, int speakers, DelayLine delay, DirectSpeakersTypeMetadata metadata)
        : Panned(channel, speakers, delay) {
        public readonly DirectSpeakersTypeMetadata Metadata = metadata;
        // Gains before compensation, which only change with the head
        public readonly double[] Raw = new double[speakers];
        public bool RawValid;
    }

    sealed class HoaChannel(int channel, int acn, double scale, int decoderChannels) {
        public readonly int Channel = channel, Acn = acn;
        public readonly double Scale = scale;
        public float[] Gains = new float[decoderChannels], PreviousGains = new float[decoderChannels];
    }

    /// <summary>
    /// What VISR's delay with third-order Lagrange interpolation adds to every delay asked of it, in samples.
    /// </summary>
    internal const double InterpolatorDelay = 1.5;

    public int BlockSize { get; }

    public int OutputChannels => 2;

    /// <summary>
    /// The delay of a sound from the front: its way to the ears, and the lead-in of the impulse responses before their onset.
    /// </summary>
    public int Latency { get; }

    /// <summary>
    /// The listener's head. May be set from any thread at any time; each block is rendered with the pose
    /// that is current when the block starts, moving smoothly from the pose of the block before.
    /// </summary>
    public HeadPose Pose {
        get => (HeadPose)pose;
        set => pose = value;
    }

    // Boxed, so that a pose is replaced as a whole when set from another thread
    volatile object pose = new HeadPose(default, 1, 0, 0, 0);

    readonly BearData data;
    readonly int sampleRate, speakers;
    readonly GainCalculatorObjects objectsCalculator;
    readonly GainCalculatorDirectSpeakers speakersCalculator;
    // Objects in Cartesian coordinates, converted once: the head can only be turned around polar positions
    readonly Dictionary<ObjectsBlock, ObjectsTypeMetadata> polar = new(ReferenceEqualityComparer.Instance);
    readonly List<Panned> panned = [];
    readonly List<HoaChannel> hoaChannels = [];

    readonly Vec3[] views;
    readonly Rotation[] viewRotations;
    readonly (int Input, int Output, float[] Filter)[][] viewRoutes;
    int view, previousView;
    // Orientation of the head once the turn of the selected view is taken out, which is what is left to apply to positions
    Rotation listener = Rotation.Identity;
    Rotation hoaListener = Rotation.Identity;
    bool fresh = true;

    readonly MixBus brirBus, diffuseBus;
    readonly FirFilterMatrix brirs, decorrelators;
    readonly DelayLine[] staticDelays;
    double[] staticDelay, previousStaticDelay;
    readonly float[][] decorrelated;
    readonly float[] left, right;
    readonly double[] gains, total;

    readonly ShRotation? hoaRotation;
    readonly MixBus? hoaBus;
    readonly FirFilterMatrix? hoaIrs;
    readonly DelayLine[]? hoaDelays;
    readonly float[][]? hoaDecoded;

    /// <summary>
    /// Prepare to render items of a file. Throws <see cref="NotSupportedException"/> when the sample rate is not
    /// that of the data file, or for metadata the BEAR does not render (screen edge lock of DirectSpeakers).
    /// </summary>
    /// <param name="items">What to render. Channel numbers refer to the input of <see cref="Process"/>.</param>
    public BearRenderer(BearData data, IReadOnlyList<RenderItem> items, int blockSize, int sampleRate) {
        if (sampleRate != data.SampleRate) {
            throw new NotSupportedException($"The BEAR data is for {data.SampleRate} Hz, not {sampleRate} Hz.");
        }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);
        this.data = data;
        this.sampleRate = sampleRate;
        BlockSize = blockSize;
        speakers = data.Speakers;
        objectsCalculator = new(data.Layout);
        speakersCalculator = new(data.Layout);

        views = new Vec3[data.Views];
        viewRotations = new Rotation[data.Views];
        viewRoutes = new (int, int, float[])[data.Views][];
        double longest = 0;
        for (int v = 0; v < data.Views; v++) {
            views[v] = data.View(v).Normalized;
            // The turn of the head for this view, which is around the vertical axis
            viewRotations[v] = Rotation.AroundZ(-Math.Atan2(views[v].X, views[v].Y));
            viewRoutes[v] = new (int, int, float[])[speakers * 2];
            for (int s = 0; s < speakers; s++) {
                for (int ear = 0; ear < 2; ear++) {
                    viewRoutes[v][s * 2 + ear] = (s * 2 + ear, ear, data.Brir(v, s, ear));
                    longest = Math.Max(longest, data.Delay(v, s, ear));
                }
            }
        }
        int maxStaticDelay = (int)Math.Ceiling(longest + InterpolatorDelay);

        double[] frontOnly = new double[speakers];
        frontOnly[data.FrontLoudspeaker] = 1;
        (double frontLeft, double frontRight) = data.DirectDelays(frontOnly, 0);
        float[] frontBrir = data.Brir(0, data.FrontLoudspeaker, 0);
        float onsetLevel = .1f * frontBrir.Max(MathF.Abs);
        Latency = (int)Math.Round((frontLeft + frontRight) / 2 + InterpolatorDelay + Array.FindIndex(frontBrir, sample => MathF.Abs(sample) >= onsetLevel));
        int maxDirectDelay = maxStaticDelay + data.DecorrelationDelay;

        Action<ObjectsBlock, double[], double[]> calculateObject = CalculateObject;
        foreach (RenderItem item in items) {
            switch (item) {
                case ObjectsItem objects:
                    foreach (ObjectsBlock block in objects.Blocks) {
                        if (block.Metadata.Cartesian) {
                            polar[block] = Conversion.ToPolar(block.Metadata);
                        }
                    }
                    panned.Add(new ObjectInput(objects.Channel, speakers, new(blockSize, maxDirectDelay),
                        new(objects.Blocks, speakers, calculateObject)));
                    break;
                case DirectSpeakersItem speaker:
                    panned.Add(new SpeakerInput(speaker.Channel, speakers, new(blockSize, maxDirectDelay), Clean(speaker.Metadata)));
                    break;
                case HoaItem hoa:
                    AddHoa(hoa);
                    break;
                default:
                    throw new NotSupportedException($"The BEAR does not render {item.GetType().Name}.");
            }
        }

        brirBus = new(speakers * 2, blockSize);
        brirs = new(speakers * 2, 2, blockSize, data.BrirLength);
        diffuseBus = new(speakers, blockSize);
        decorrelators = new(speakers, speakers, blockSize, data.Decorrelator(0).Length);
        decorrelators.SetRoutes([.. Enumerable.Range(0, speakers).Select(s => (s, s, data.Decorrelator(s)))], false);
        decorrelated = new float[speakers][];
        staticDelays = new DelayLine[speakers];
        for (int s = 0; s < speakers; s++) {
            decorrelated[s] = new float[blockSize];
            staticDelays[s] = new(blockSize, maxStaticDelay);
        }
        staticDelay = new double[speakers * 2];
        previousStaticDelay = new double[speakers * 2];
        left = new float[blockSize];
        right = new float[blockSize];
        gains = new double[speakers * 2];
        total = new double[speakers];

        if (hoaChannels.Count > 0) {
            int decoderChannels = data.HoaChannels;
            hoaRotation = new(data.HoaOrder);
            hoaBus = new(decoderChannels, blockSize);
            hoaIrs = new(decoderChannels, 2, blockSize, data.HoaIr(0, 0).Length);
            hoaIrs.SetRoutes([.. Enumerable.Range(0, decoderChannels * 2).Select(i => (i / 2, i % 2, data.HoaIr(i / 2, i % 2)))], false);
            int maxHoaDelay = (int)Math.Ceiling(data.HoaDelay + InterpolatorDelay);
            hoaDelays = [new(blockSize, maxHoaDelay), new(blockSize, maxHoaDelay)];
            hoaDecoded = [new float[blockSize], new float[blockSize]];
        }
    }

    public void Process(ReadOnlySpan<float[]?> input, long blockStart, float[][] output) {
        Listen(Pose);
        if (fresh) {
            // Nothing came before this block: its gains and delays start where they are at its first sample
            Control(blockStart / (double)sampleRate);
            Advance();
            brirs.SetRoutes(viewRoutes[view], false);
            fresh = false;
        } else if (view != previousView) {
            brirs.SetRoutes(viewRoutes[view], true);
        }
        // Like the BEAR, each block moves to the gains that apply at its end
        Control((blockStart + BlockSize) / (double)sampleRate);

        brirBus.Clear();
        diffuseBus.Clear();
        float ramp = 1f / BlockSize;
        foreach (Panned source in panned) {
            float[]? samples = source.Channel >= 0 && source.Channel < input.Length ? input[source.Channel] : null;
            if (source.Delay.Write(samples)) {
                source.Delay.Read(left, source.PreviousDelayLeft, source.DelayLeft);
                source.Delay.Read(right, source.PreviousDelayRight, source.DelayRight);
                for (int s = 0; s < speakers; s++) {
                    float from = source.PreviousGains[s], to = source.Gains[s];
                    if (from != 0 || to != 0) {
                        float step = (to - from) * ramp;
                        brirBus.Add(s * 2, left, from + step, step);
                        brirBus.Add(s * 2 + 1, right, from + step, step);
                    }
                }
            }
            if (samples != null && source is ObjectInput diffuse) {
                for (int s = 0; s < speakers; s++) {
                    float from = diffuse.PreviousDiffuse[s], to = diffuse.Diffuse[s];
                    if (from != 0 || to != 0) {
                        float step = (to - from) * ramp;
                        diffuseBus.Add(s, samples, from + step, step);
                    }
                }
            }
        }

        // The diffuse parts are decorrelated per loudspeaker, then delayed like that loudspeaker's BRIRs expect
        decorrelators.Process(diffuseBus.Channels, decorrelated);
        for (int s = 0; s < speakers; s++) {
            if (staticDelays[s].Write(decorrelated[s])) {
                staticDelays[s].Read(left, previousStaticDelay[s * 2], staticDelay[s * 2]);
                brirBus.Add(s * 2, left, 1, 0);
                staticDelays[s].Read(right, previousStaticDelay[s * 2 + 1], staticDelay[s * 2 + 1]);
                brirBus.Add(s * 2 + 1, right, 1, 0);
            }
        }
        brirs.Process(brirBus.Channels, output);

        if (hoaBus != null) {
            hoaBus.Clear();
            foreach (HoaChannel channel in hoaChannels) {
                float[]? samples = channel.Channel >= 0 && channel.Channel < input.Length ? input[channel.Channel] : null;
                if (samples == null) {
                    continue;
                }
                for (int j = 0; j < channel.Gains.Length; j++) {
                    float from = channel.PreviousGains[j], to = channel.Gains[j];
                    if (from != 0 || to != 0) {
                        float step = (to - from) * ramp;
                        hoaBus.Add(j, samples, from + step, step);
                    }
                }
            }
            hoaIrs!.Process(hoaBus.Channels, hoaDecoded!);
            double hoaDelay = data.HoaDelay + InterpolatorDelay;
            for (int ear = 0; ear < 2; ear++) {
                if (hoaDelays![ear].Write(hoaDecoded![ear])) {
                    hoaDelays[ear].Read(left, hoaDelay, hoaDelay);
                    Span<float> target = output[ear].AsSpan(0, BlockSize);
                    for (int i = 0; i < target.Length; i++) {
                        target[i] += left[i];
                    }
                }
            }
        }

        Advance();
    }

    public void Reset() {
        fresh = true;
        foreach (Panned source in panned) {
            source.Delay.Reset();
        }
        foreach (DelayLine delay in staticDelays) {
            delay.Reset();
        }
        decorrelators.Reset();
        brirs.Reset();
        hoaIrs?.Reset();
        if (hoaDelays != null) {
            hoaDelays[0].Reset();
            hoaDelays[1].Reset();
        }
    }

    /// <summary>
    /// Take a new head pose into account: pick the view whose BRIRs were measured closest to where the head looks,
    /// and keep the turn between that view and the head to apply to the positions of sounds.
    /// </summary>
    void Listen(HeadPose head) {
        Rotation orientation = Rotation.Of(head);
        Vec3 look = orientation.Inverse.Rotate(new(0, 1, 0));
        view = 0;
        for (int v = 1; v < views.Length; v++) {
            if (Vec3.Dot(views[v], look) > Vec3.Dot(views[view], look)) {
                view = v;
            }
        }

        Rotation residual = viewRotations[view] * orientation;
        if (!residual.Near(listener)) {
            listener = residual;
            foreach (Panned source in panned) {
                if (source is ObjectInput objects) {
                    objects.Timeline.Invalidate();
                } else {
                    ((SpeakerInput)source).RawValid = false;
                }
            }
        }
        // The HOA decoder has a single view, so all of the head's turn is applied to the sound field
        if (hoaRotation != null && orientation != hoaListener) {
            hoaListener = orientation;
            hoaRotation.Set(orientation);
        }
    }

    /// <summary>
    /// Compute the gains and delays that apply at a time in seconds, for the current head pose.
    /// </summary>
    void Control(double time) {
        Span<double> direct = gains.AsSpan(0, speakers), diffuse = gains.AsSpan(speakers);
        foreach (Panned source in panned) {
            double compensation;
            (double Left, double Right) delays;
            if (source is ObjectInput objects) {
                objects.Timeline.At(time, direct, diffuse);
                for (int s = 0; s < speakers; s++) {
                    total[s] = direct[s] + diffuse[s];
                }
                delays = data.DirectDelays(total, view);
                compensation = data.CompensationGain(gains, delays.Left, delays.Right, view);
                for (int s = 0; s < speakers; s++) {
                    objects.Diffuse[s] = (float)(compensation * diffuse[s]);
                }
            } else {
                SpeakerInput speaker = (SpeakerInput)source;
                if (!speaker.RawValid) {
                    speakersCalculator.Calculate(Turn(speaker.Metadata), speaker.Raw);
                    speaker.RawValid = true;
                }
                speaker.Raw.CopyTo(direct);
                delays = data.DirectDelays(direct, view);
                compensation = data.CompensationGainDirect(direct, view);
            }
            for (int s = 0; s < speakers; s++) {
                source.Gains[s] = (float)(compensation * direct[s]);
            }
            source.DelayLeft = delays.Left + InterpolatorDelay;
            source.DelayRight = delays.Right + InterpolatorDelay;
        }

        for (int s = 0; s < speakers; s++) {
            staticDelay[s * 2] = data.Delay(view, s, 0) + InterpolatorDelay;
            staticDelay[s * 2 + 1] = data.Delay(view, s, 1) + InterpolatorDelay;
        }

        foreach (HoaChannel channel in hoaChannels) {
            for (int j = 0; j < channel.Gains.Length; j++) {
                channel.Gains[j] = (float)(hoaRotation!.Matrix[j, channel.Acn] * channel.Scale);
            }
        }
    }

    /// <summary>
    /// Make the gains and delays just computed those of the previous block.
    /// </summary>
    void Advance() {
        foreach (Panned source in panned) {
            (source.Gains, source.PreviousGains) = (source.PreviousGains, source.Gains);
            source.PreviousDelayLeft = source.DelayLeft;
            source.PreviousDelayRight = source.DelayRight;
            if (source is ObjectInput objects) {
                (objects.Diffuse, objects.PreviousDiffuse) = (objects.PreviousDiffuse, objects.Diffuse);
            }
        }
        (staticDelay, previousStaticDelay) = (previousStaticDelay, staticDelay);
        foreach (HoaChannel channel in hoaChannels) {
            (channel.Gains, channel.PreviousGains) = (channel.PreviousGains, channel.Gains);
        }
        previousView = view;
    }

    /// <summary>
    /// The gains of a block of an object as the listener hears it (adapt_otm): its position turned against the head.
    /// </summary>
    void CalculateObject(ObjectsBlock block, double[] direct, double[] diffuse) {
        ObjectsTypeMetadata metadata = polar.GetValueOrDefault(block, block.Metadata);
        if (listener != Rotation.Identity) {
            metadata = metadata with { Position = PolarPosition.FromCartesian(listener.Rotate(metadata.Position.ToCartesian())) };
        }
        objectsCalculator.Calculate(metadata, direct, diffuse);
    }

    /// <summary>
    /// A DirectSpeakers channel as the BEAR pans it (adapt_dstm): by its position alone, as with the head turned
    /// it is no longer the loudspeaker its labels and bounds describe.
    /// </summary>
    static DirectSpeakersTypeMetadata Clean(DirectSpeakersTypeMetadata metadata) {
        if ((metadata.Cartesian?.ScreenEdgeLockHorizontal ?? metadata.Cartesian?.ScreenEdgeLockVertical ??
            metadata.Polar?.ScreenEdgeLockHorizontal ?? metadata.Polar?.ScreenEdgeLockVertical) != null) {
            throw new NotSupportedException("The BEAR does not render DirectSpeakers with screenEdgeLock.");
        }
        return metadata with {
            SpeakerLabels = [],
            AudioPackFormatId = null,
            Cartesian = metadata.Cartesian is { } c ? new(c.X, c.Y, c.Z) : null,
            Polar = metadata.Cartesian != null ? null : metadata.Polar is { } p ? new(p.Azimuth, p.Elevation, p.Distance) : new(),
        };
    }

    /// <summary>
    /// A cleaned DirectSpeakers channel with its position turned against the head.
    /// </summary>
    DirectSpeakersTypeMetadata Turn(DirectSpeakersTypeMetadata metadata) {
        if (listener == Rotation.Identity) {
            return metadata;
        }
        if (metadata.Cartesian is { } c) {
            Vec3 turned = listener.Rotate(new(c.X, c.Y, c.Z));
            return metadata with { Cartesian = new(turned.X, turned.Y, turned.Z) };
        }
        Vec3 position = listener.Rotate(Geometry.Cart(metadata.Polar!.Azimuth, metadata.Polar.Elevation, metadata.Polar.Distance));
        return metadata with { Polar = new(Geometry.Azimuth(position), Geometry.Elevation(position), position.Norm) };
    }

    void AddHoa(HoaItem hoa) {
        HoaTypeMetadata metadata = hoa.Metadata;
        if (hoa.Channels.Count != metadata.Orders.Count || hoa.Channels.Count != metadata.Degrees.Count) {
            throw new ArgumentException("The number of HOA channels must match the orders and degrees.");
        }
        for (int i = 0; i < hoa.Channels.Count; i++) {
            int order = metadata.Orders[i], degree = metadata.Degrees[i], acn = order * order + order + degree;
            double scale = ShRotation.ToSn3d(metadata.Normalization, order, degree);
            // Orders above what the data file decodes are left out
            if (acn < data.HoaChannels) {
                hoaChannels.Add(new(hoa.Channels[i], acn, scale, data.HoaChannels));
            }
        }
    }
}
