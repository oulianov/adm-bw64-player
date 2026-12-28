// Ports the behaviour of one channel of VISR's rcl::DelayVector with "lagrangeOrder3" interpolation,
// and covers libear's DelayBuffer (src/dsp/delay_buffer_impl.cpp) as its whole-sample case.
using System.Numerics;

namespace AdmBw64Player.Ear;

/// <summary>
/// Delays one signal by a number of samples that need not be whole and may move during a block.
/// Between samples the signal is read with third-order Lagrange interpolation, as VISR does.
/// A block is written once and may be read several times with different delays.
/// </summary>
sealed class DelayLine {
    /// <summary>
    /// The shortest delay that can be read: the interpolation needs one sample after the point it reads.
    /// </summary>
    public const double MinDelay = 1;

    readonly int blockSize, history;
    // The samples before the current block, oldest first, then the current block
    readonly float[] buffer;
    // How many samples at the end of the buffer are known to be silent, to skip work on silent lines
    int quiet;

    /// <param name="maxDelay">The longest delay that will be read, in samples.</param>
    public DelayLine(int blockSize, int maxDelay) {
        this.blockSize = blockSize;
        history = maxDelay + 3;
        buffer = new float[history + blockSize];
        quiet = buffer.Length;
    }

    /// <summary>
    /// Append a block, or silence when <paramref name="input"/> is null.
    /// Returns false when the line now holds nothing but silence, so that reading it can be skipped.
    /// </summary>
    public bool Write(float[]? input) {
        bool sound = input != null && input.AsSpan(0, blockSize).IndexOfAnyExcept(0f) >= 0;
        if (!sound && quiet >= buffer.Length) {
            return false;
        }
        Array.Copy(buffer, blockSize, buffer, 0, history);
        if (sound) {
            input.AsSpan(0, blockSize).CopyTo(buffer.AsSpan(history));
            quiet = 0;
        } else {
            Array.Clear(buffer, history, blockSize);
            quiet += blockSize;
        }
        return quiet < buffer.Length;
    }

    /// <summary>
    /// Read the last written block delayed. The delay moves linearly from <paramref name="from"/>, where the previous
    /// block ended, to reach <paramref name="to"/> on the last sample.
    /// </summary>
    public void Read(Span<float> output, double from, double to) {
        from = Math.Clamp(from, MinDelay, history - 3);
        to = Math.Clamp(to, MinDelay, history - 3);
        if (from != to) {
            double step = (to - from) / blockSize;
            for (int i = 0; i < blockSize; i++) {
                double delay = from + step * (i + 1);
                int whole = (int)delay;
                Weights((float)(delay - whole), out float after, out float at, out float before, out float before2);
                int position = history + i - whole;
                output[i] = after * buffer[position + 1] + at * buffer[position] + before * buffer[position - 1] +
                    before2 * buffer[position - 2];
            }
            return;
        }

        int start = history - (int)to;
        float fraction = (float)(to - (int)to);
        if (fraction == 0) {
            buffer.AsSpan(start, blockSize).CopyTo(output);
            return;
        }
        Weights(fraction, out float w0, out float w1, out float w2, out float w3);
        ReadOnlySpan<float> x = buffer.AsSpan(start - 2, blockSize + 3);
        int n = 0, width = Vector<float>.Count;
        for (; n <= blockSize - width; n += width) {
            (new Vector<float>(x[(n + 3)..]) * w0 + new Vector<float>(x[(n + 2)..]) * w1 + new Vector<float>(x[(n + 1)..]) * w2 +
                new Vector<float>(x[n..]) * w3).CopyTo(output[n..]);
        }
        for (; n < blockSize; n++) {
            output[n] = w0 * x[n + 3] + w1 * x[n + 2] + w2 * x[n + 1] + w3 * x[n];
        }
    }

    /// <summary>
    /// Forget everything written.
    /// </summary>
    public void Reset() {
        Array.Clear(buffer);
        quiet = buffer.Length;
    }

    /// <summary>
    /// Weights of the four samples around a point that is <paramref name="fraction"/> of a sample older than a sample:
    /// the cubic through the samples one newer, at, one older and two older than that sample, evaluated at the point.
    /// </summary>
    static void Weights(float fraction, out float after, out float at, out float before, out float before2) {
        float a = fraction + 1, b = fraction - 1, c = fraction - 2;
        after = -fraction * b * c / 6;
        at = a * b * c / 2;
        before = -a * fraction * c / 2;
        before2 = a * fraction * b / 6;
    }
}
