// Ports the EAR Production Suite's loudspeaker monitoring: monitoring_audio_processor.cpp and the gain matrices of
// scene_gains_calculator.cpp (used by monitoring_backend.cpp), with libear's dsp/gain_interpolator.hpp and
// dsp/delay_buffer.hpp.
namespace AdmBw64Player.Ear;

/// <summary>
/// Renders to a loudspeaker layout the way the EAR does: every channel of the file is given gains to the
/// loudspeakers, and objects also diffuse gains, whose mix goes through one decorrelation filter per loudspeaker.
/// The output channels are those of the layout, in its order.
/// </summary>
public sealed class LoudspeakerRenderer : IBlockRenderer {
    sealed class Source(int channel, int outputs) {
        public readonly int Channel = channel;
        public ObjectsGains? Timeline;
        // Gains at the end of the previous block and of the current one; the same arrays when they never change
        public float[] Direct = new float[outputs], PreviousDirect = new float[outputs];
        public float[]? Diffuse, PreviousDiffuse;
    }

    public int BlockSize { get; }

    public int OutputChannels { get; }

    public int Latency => Decorrelators.CompensationDelay;

    readonly int sampleRate;
    readonly GainCalculatorObjects objectsCalculator;
    readonly List<Source> sources = [];
    readonly MixBus directBus, diffuseBus;
    readonly DelayLine[] directDelays;
    readonly FirFilterMatrix decorrelators;
    readonly float[][] decorrelated;
    readonly double[] direct, diffuse;
    bool fresh = true;

    /// <summary>
    /// Prepare to render items of a file to a layout.
    /// </summary>
    /// <param name="items">What to render. Channel numbers refer to the input of <see cref="Process"/>.</param>
    public LoudspeakerRenderer(EarLayout layout, IReadOnlyList<RenderItem> items, int blockSize, int sampleRate) {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        BlockSize = blockSize;
        this.sampleRate = sampleRate;
        int outputs = OutputChannels = layout.Channels.Count;
        objectsCalculator = new(layout);
        direct = new double[outputs];
        diffuse = new double[outputs];

        Action<ObjectsBlock, double[], double[]> calculateObject =
            (block, blockDirect, blockDiffuse) => objectsCalculator.Calculate(block.Metadata, blockDirect, blockDiffuse);
        GainCalculatorDirectSpeakers speakersCalculator = new(layout);
        GainCalculatorHoa? hoaCalculator = null; // Designing its decoder takes a while, and few files need it
        foreach (RenderItem item in items) {
            switch (item) {
                case ObjectsItem objects:
                    sources.Add(new(objects.Channel, outputs) {
                        Timeline = new(objects.Blocks, outputs, calculateObject),
                        Diffuse = new float[outputs],
                        PreviousDiffuse = new float[outputs],
                    });
                    break;
                case DirectSpeakersItem speaker:
                    speakersCalculator.Calculate(speaker.Metadata, direct);
                    sources.Add(Fixed(speaker.Channel, direct));
                    break;
                case HoaItem hoa:
                    // The suite puts the decoding matrix in the direct gains, one column per HOA channel
                    double[,] decoder = (hoaCalculator ??= new(layout)).Calculate(hoa.Metadata);
                    for (int i = 0; i < hoa.Channels.Count; i++) {
                        for (int o = 0; o < outputs; o++) {
                            direct[o] = decoder[o, i];
                        }
                        sources.Add(Fixed(hoa.Channels[i], direct));
                    }
                    break;
                default:
                    throw new NotSupportedException($"The loudspeaker renderer does not render {item.GetType().Name}.");
            }
        }

        directBus = new(outputs, blockSize);
        diffuseBus = new(outputs, blockSize);
        float[][] filters = Decorrelators.Design(layout);
        decorrelators = new(outputs, outputs, blockSize, filters.Max(filter => filter.Length));
        decorrelators.SetRoutes([.. Enumerable.Range(0, outputs).Select(o => (o, o, filters[o]))], false);
        decorrelated = new float[outputs][];
        directDelays = new DelayLine[outputs];
        for (int o = 0; o < outputs; o++) {
            decorrelated[o] = new float[blockSize];
            directDelays[o] = new(blockSize, Decorrelators.CompensationDelay);
        }
    }

    public void Process(ReadOnlySpan<float[]?> input, long blockStart, float[][] output) {
        if (fresh) {
            // Nothing came before this block: its gains start where they are at its first sample
            Control(blockStart / (double)sampleRate);
            Advance();
            fresh = false;
        }
        Control((blockStart + BlockSize) / (double)sampleRate);

        directBus.Clear();
        diffuseBus.Clear();
        float ramp = 1f / BlockSize;
        foreach (Source source in sources) {
            float[]? samples = source.Channel >= 0 && source.Channel < input.Length ? input[source.Channel] : null;
            if (samples == null) {
                continue;
            }
            for (int o = 0; o < OutputChannels; o++) {
                float from = source.PreviousDirect[o], to = source.Direct[o];
                if (from != 0 || to != 0) {
                    directBus.Add(o, samples, from, (to - from) * ramp);
                }
                if (source.Diffuse != null) {
                    from = source.PreviousDiffuse![o];
                    to = source.Diffuse[o];
                    if (from != 0 || to != 0) {
                        diffuseBus.Add(o, samples, from, (to - from) * ramp);
                    }
                }
            }
        }

        // The direct sound waits for as long as the decorrelation filters delay the diffuse sound
        decorrelators.Process(diffuseBus.Channels, decorrelated);
        for (int o = 0; o < OutputChannels; o++) {
            Span<float> target = output[o].AsSpan(0, BlockSize);
            if (directDelays[o].Write(directBus.Channels[o])) {
                directDelays[o].Read(target, Decorrelators.CompensationDelay, Decorrelators.CompensationDelay);
            } else {
                target.Clear();
            }
            float[] decorrelatedBlock = decorrelated[o];
            for (int i = 0; i < target.Length; i++) {
                target[i] += decorrelatedBlock[i];
            }
        }
        Advance();
    }

    public void Reset() {
        fresh = true;
        decorrelators.Reset();
        foreach (DelayLine delay in directDelays) {
            delay.Reset();
        }
    }

    /// <summary>
    /// Compute the gains of the objects at a time in seconds.
    /// </summary>
    void Control(double time) {
        foreach (Source source in sources) {
            if (source.Timeline == null) {
                continue;
            }
            source.Timeline.At(time, direct, diffuse);
            for (int o = 0; o < direct.Length; o++) {
                source.Direct[o] = (float)direct[o];
                source.Diffuse![o] = (float)diffuse[o];
            }
        }
    }

    /// <summary>
    /// Make the gains just computed those of the previous block.
    /// </summary>
    void Advance() {
        foreach (Source source in sources) {
            if (source.Timeline != null) {
                (source.Direct, source.PreviousDirect) = (source.PreviousDirect, source.Direct);
                (source.Diffuse, source.PreviousDiffuse) = (source.PreviousDiffuse, source.Diffuse);
            }
        }
    }

    /// <summary>
    /// A channel whose gains never change.
    /// </summary>
    Source Fixed(int channel, double[] gains) {
        Source source = new(channel, OutputChannels);
        for (int o = 0; o < gains.Length; o++) {
            source.Direct[o] = (float)gains[o];
        }
        source.PreviousDirect = source.Direct;
        return source;
    }
}
