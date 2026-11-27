namespace AdmBw64Player;

/// <summary>
/// The waveform of the most recently processed audio: the lowest and highest sample of every channel
/// for each bucket of <see cref="BucketSize"/> samples, addressed by position in the file.
/// Only a fixed number of buckets is kept, and positions that were never processed read as missing.
/// A position that is processed again, after a seek for example, shows the newer audio only.
/// </summary>
public sealed class PeakHistory {
    /// <summary>
    /// Samples summarized by one bucket.
    /// </summary>
    public const int BucketSize = 256;

    public int Channels { get; }

    /// <summary>
    /// Bucket held by each slot, or -1.
    /// </summary>
    readonly long[] held;

    /// <summary>
    /// Lowest and highest sample per slot and channel.
    /// </summary>
    readonly float[] lows, highs;

    /// <summary>
    /// The bucket being filled by consecutive writes, and the sample the next consecutive write starts at.
    /// </summary>
    long open = -1, next = -1;

    /// <param name="channels">Number of channels recorded</param>
    /// <param name="buckets">Number of buckets remembered</param>
    public PeakHistory(int channels, int buckets = 4096) {
        Channels = channels;
        held = new long[buckets];
        Array.Fill(held, -1);
        lows = new float[buckets * channels];
        highs = new float[buckets * channels];
    }

    /// <summary>
    /// Record interleaved frames that start at the sample <paramref name="start"/>.
    /// </summary>
    public void Add(long start, ReadOnlySpan<float> interleaved) {
        lock (held) {
            int frames = interleaved.Length / Channels;
            Continue(start, frames);
            for (int frame = 0; frame < frames; frame++) {
                int slot = Claim(start + frame);
                if (slot < 0) {
                    continue;
                }
                for (int channel = 0; channel < Channels; channel++) {
                    Record(slot * Channels + channel, interleaved[frame * Channels + channel]);
                }
            }
        }
    }

    /// <summary>
    /// Record the first <paramref name="frames"/> samples of each channel, starting at the sample <paramref name="start"/>.
    /// </summary>
    public void Add(long start, float[][] channels, int frames) {
        lock (held) {
            Continue(start, frames);
            for (int frame = 0; frame < frames; frame++) {
                int slot = Claim(start + frame);
                if (slot < 0) {
                    continue;
                }
                for (int channel = 0; channel < Channels; channel++) {
                    Record(slot * Channels + channel, channels[channel][frame]);
                }
            }
        }
    }

    /// <summary>
    /// Get the peaks of consecutive buckets, starting with the bucket <paramref name="first"/>, as many as fit
    /// in the targets. Entries are ordered by bucket, then by channel, and are NaN where nothing was recorded.
    /// </summary>
    public void Read(long first, Span<float> low, Span<float> high) {
        lock (held) {
            int count = low.Length / Channels;
            for (int i = 0; i < count; i++) {
                long bucket = first + i;
                int slot = (int)(bucket % held.Length);
                bool recorded = bucket >= 0 && held[slot] == bucket;
                for (int channel = 0; channel < Channels; channel++) {
                    low[i * Channels + channel] = recorded ? lows[slot * Channels + channel] : float.NaN;
                    high[i * Channels + channel] = recorded ? highs[slot * Channels + channel] : float.NaN;
                }
            }
        }
    }

    /// <summary>
    /// Note where a write starts and ends. One that does not continue the previous write starts its buckets over.
    /// </summary>
    void Continue(long start, int frames) {
        if (start != next) {
            open = -1;
        }
        next = start + frames;
    }

    /// <summary>
    /// Get the slot of the bucket a sample falls in. Entering a bucket starts it over,
    /// so only consecutive writes into the same bucket add up.
    /// </summary>
    int Claim(long sample) {
        if (sample < 0) {
            return -1;
        }
        long bucket = sample / BucketSize;
        int slot = (int)(bucket % held.Length);
        if (bucket != open) {
            open = bucket;
            held[slot] = bucket;
            Array.Fill(lows, float.PositiveInfinity, slot * Channels, Channels);
            Array.Fill(highs, float.NegativeInfinity, slot * Channels, Channels);
        }
        return slot;
    }

    void Record(int index, float sample) {
        if (sample < lows[index]) {
            lows[index] = sample;
        }
        if (sample > highs[index]) {
            highs[index] = sample;
        }
    }
}
