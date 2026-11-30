namespace AdmBw64Player.Dodo;

/// <summary>
/// The output stage of the headphone render: a limiter that sees one sub-block of 32 samples ahead, then a hard
/// clip at full scale. Both ears share one gain. The gain drops at once when a peak is coming and is brought in
/// smoothly over the sub-block before it; it comes back in two stages, a quick one for the last decibel and a half
/// and a slow one for anything deeper, so long loud passages are turned down steadily instead of pumping.
/// </summary>
sealed class DodoLimiter {
    /// <summary>
    /// Samples the output is late by: the look-ahead.
    /// </summary>
    public const int Delay = 32;

    /// <summary>
    /// Numbers the limiter is described by: three smoothing factors, the knee, and a crossfade window of one sub-block.
    /// </summary>
    public const int TableLength = 4 + Delay;

    const float threshold = 1;

    readonly float slowBuild, slowRecover, fastRelease, knee;
    readonly float[] window = new float[Delay];
    readonly float[][] held = [new float[Delay], new float[Delay]];
    // Targets of the last three sub-blocks: the quick recovery waits for all of them
    readonly float[] recent = [1, 1, 1];
    int recentAt;
    float previousPeak, gain = 1, slow = 1, fast = 1;

    /// <param name="table">Slow build-up, slow recovery and fast release factors per sub-block, the knee, then the window.</param>
    public DodoLimiter(float[] table) {
        if (table.Length != TableLength || table.Take(4).Any(value => value is not (> 0 and < 1))) {
            throw new InvalidDataException("The limiter table needs three smoothing factors and a knee between 0 and 1, then its window.");
        }
        (slowBuild, slowRecover, fastRelease, knee) = (table[0], table[1], table[2], table[3]);
        table.AsSpan(4).CopyTo(window);
    }

    public void Reset() {
        Array.Clear(held[0]);
        Array.Clear(held[1]);
        Array.Fill(recent, 1);
        (recentAt, previousPeak, gain, slow, fast) = (0, 0, 1, 1, 1);
    }

    /// <summary>
    /// Limit both ears together, in place. The length must be a multiple of the delay.
    /// </summary>
    public void Process(Span<float> left, Span<float> right) {
        for (int at = 0; at < left.Length; at += Delay) {
            Span<float> newLeft = left.Slice(at, Delay), newRight = right.Slice(at, Delay);
            float peak = 0;
            for (int i = 0; i < Delay; i++) {
                peak = MathF.Max(peak, MathF.Max(MathF.Abs(newLeft[i]), MathF.Abs(newRight[i])));
            }
            // The samples about to come out are the previous sub-block: the gain has to suit both it and the new one
            float loudest = MathF.Max(peak, previousPeak);
            previousPeak = peak;
            float previousGain = gain;

            float level = slow * loudest;
            float target = threshold < level ? 1 / level * threshold : 1;
            float lowestRecent = MathF.Min(MathF.Min(target, recent[0]), MathF.Min(recent[1], recent[2]));
            recent[recentAt] = target;
            recentAt = (recentAt + 1) % recent.Length;

            float needed = target * slow, follower;
            if (needed < gain) {
                fast = target;
                gain = needed;
                follower = target;
            } else {
                fast = fast * fastRelease + (lowestRecent - lowestRecent * fastRelease);
                float recovered = slow * fast;
                if (gain < recovered) {
                    gain = MathF.Min(needed, recovered);
                }
                follower = fast;
            }
            // The slow gain takes over whatever the quick one does beyond the knee, and lets go slowly
            slow = follower < knee ? slow * slowBuild + slow * follower / knee * (1 - slowBuild) : 1 - slowRecover + slow * slowRecover;

            Span<float> heldLeft = held[0], heldRight = held[1];
            for (int i = 0; i < Delay; i++) {
                float mix = gain * window[i] + previousGain * window[Delay - 1 - i];
                float outLeft = heldLeft[i] * mix, outRight = heldRight[i] * mix;
                heldLeft[i] = newLeft[i];
                heldRight[i] = newRight[i];
                newLeft[i] = Math.Clamp(outLeft, -1, 1);
                newRight[i] = Math.Clamp(outRight, -1, 1);
            }
        }
    }
}
