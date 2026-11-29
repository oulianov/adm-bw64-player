// Ports the mixing of VISR's rcl::GainMatrix (rbbl::GainFader) and rcl::Add, and of libear's LinearInterpMatrix
// (ear/dsp/gain_interpolator.hpp).
using System.Numerics;

namespace AdmBw64Player.Ear;

/// <summary>
/// A set of channels that signals are mixed into for one block, with gains that move linearly over the block so
/// that gain changes do not click. It keeps track of the channels nothing was mixed into, so that the stages
/// that follow can skip them.
/// </summary>
sealed class MixBus {
    /// <summary>
    /// The mix of each channel for the current block, null for the channels that received nothing.
    /// </summary>
    public float[]?[] Channels { get; }

    readonly float[][] buffers;

    public MixBus(int channels, int blockSize) {
        Channels = new float[channels][];
        buffers = new float[channels][];
        for (int i = 0; i < channels; i++) {
            buffers[i] = new float[blockSize];
        }
    }

    /// <summary>
    /// Start a new block with all channels silent.
    /// </summary>
    public void Clear() => Array.Clear(Channels);

    /// <summary>
    /// Add a signal to a channel, sample i scaled by first + i * step.
    /// The two libraries differ in where a ramp from an old gain starts: VISR reaches the new gain on the last sample
    /// of the block (first = old + step), libear one sample after it (first = old).
    /// </summary>
    public void Add(int channel, ReadOnlySpan<float> source, float first, float step) {
        Span<float> target = buffers[channel];
        if (Channels[channel] == null) {
            target.Clear();
            Channels[channel] = buffers[channel];
        }

        int n = target.Length, i = 0, width = Vector<float>.Count;
        source = source[..n];
        if (step == 0) {
            Vector<float> gain = new(first);
            for (; i <= n - width; i += width) {
                (new Vector<float>(target[i..]) + new Vector<float>(source[i..]) * gain).CopyTo(target[i..]);
            }
            for (; i < n; i++) {
                target[i] += source[i] * first;
            }
            return;
        }

        Span<float> offsets = stackalloc float[width];
        for (int j = 0; j < width; j++) {
            offsets[j] = j;
        }
        Vector<float> offset = new(offsets), steps = new(step), firsts = new(first);
        for (; i <= n - width; i += width) {
            // Computed from the sample number each time, so rounding does not build up along the block
            Vector<float> gain = firsts + (offset + new Vector<float>(i)) * steps;
            (new Vector<float>(target[i..]) + new Vector<float>(source[i..]) * gain).CopyTo(target[i..]);
        }
        for (; i < n; i++) {
            target[i] += source[i] * (first + i * step);
        }
    }
}
