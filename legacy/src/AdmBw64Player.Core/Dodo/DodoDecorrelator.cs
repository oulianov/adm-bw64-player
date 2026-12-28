namespace AdmBw64Player.Dodo;

/// <summary>
/// The decorrelator that Dodo's headphone renderer runs on each object with a size: four versions of the object's
/// sound that differ in phase, for the loudspeakers the object is handed to. The input goes through a short delay and
/// four all-pass stages in series, on four lanes whose coefficients differ in sign. A transient is held back by a gain
/// that follows the input's level above 3 kHz, and the all-passes' tail is cut when the level drops.
/// All arithmetic is single precision, one rounding per operation, as in the original.
/// </summary>
sealed class DodoDecorrelator {
    public const int Outputs = 4;
    // A block with no sample above this is silent
    const float silence = 1.1920929e-7f;
    // Silent blocks in a row that are still processed as usual; the next is faded out and the state cleared
    const int silentBlocks = 15;
    // How far the fast level may rise above the slow one, and the slow above the fast, before a gain comes down
    const float margin = 1.1f;
    // Added to every level so that none is zero
    const float floor = 1e-8f;
    // The original takes an object's size once per period of this many blocks, and decides by it whether to run
    const int periodBlocks = 16;

    readonly int block, period;
    readonly float[] preDelay;
    int preAt;
    readonly int[] lengths = new int[Outputs];
    // Per all-pass stage, its delay line with the four lanes of each sample side by side
    readonly float[][] lines = new float[Outputs][];
    readonly int[] lineAt = new int[Outputs];
    // Per stage, the coefficient of each lane
    readonly float[] coefficients;
    readonly float fastPole, slowPole, highPassPole, release;
    float fast, slow, highPass, attackGain = 1, decayGain = 1;
    // Cleared and not used since: the next block is faded in
    bool fresh = true;
    int silent;
    // Samples into the current period, whether the object has a size in it, and whether it had in the two before
    int position;
    bool sized, sizedBefore, sizedTwoBefore;
    readonly float[] lanes = new float[Outputs];

    public DodoDecorrelator(DodoData data) {
        int[] delays = data.DecorrelatorDelays;
        block = delays[0];
        period = periodBlocks * block;
        preDelay = new float[delays[1]];
        for (int stage = 0; stage < Outputs; stage++) {
            lengths[stage] = delays[2 + stage];
            lines[stage] = new float[lengths[stage] * Outputs];
        }
        coefficients = data.DecorrelatorCoefficients;
        (fastPole, slowPole, highPassPole, release) = (data.DecorrelatorPoles[0], data.DecorrelatorPoles[1], data.DecorrelatorPoles[2], data.DecorrelatorPoles[3]);
    }

    /// <summary>
    /// Decorrelate consecutive samples of an object, a whole number of blocks that do not cross a period.
    /// </summary>
    /// <param name="hasSize">The object has a size; only read at the start of a period.</param>
    /// <param name="outputs">Receive the four versions, or silence when the decorrelator does not run.</param>
    /// <returns>Whether the decorrelator ran: the object has a size or had one in either of the two periods before.</returns>
    public bool Process(ReadOnlySpan<float> samples, bool hasSize, float[][] outputs) {
        if (samples.Length % block != 0 || position % period + samples.Length > period) {
            throw new ArgumentException($"The decorrelator takes whole blocks of {block} samples within a period of {period}.", nameof(samples));
        }
        if (position == 0) {
            sized = hasSize;
        }
        position += samples.Length;
        bool last = position == period, ran = sized || sizedBefore || sizedTwoBefore;
        if (ran) {
            for (int start = 0; start < samples.Length; start += block) {
                Block(samples.Slice(start, block), outputs, start);
            }
            if (last) {
                // A fade-in still pending is dropped at the end of a period
                fresh = false;
            }
        } else {
            foreach (float[] output in outputs) {
                Array.Clear(output, 0, samples.Length);
            }
        }
        if (last) {
            if (!sized) {
                Clear();
            }
            (sizedTwoBefore, sizedBefore) = (sizedBefore, sized);
            position = 0;
        }
        return ran;
    }

    public void Reset() {
        fresh = false;
        Clear();
        (silent, position, sized, sizedBefore, sizedTwoBefore) = (0, 0, false, false, false);
    }

    /// <summary>
    /// Forget what was played and fade the next block in. The count of silent blocks is kept.
    /// </summary>
    void Clear() {
        if (fresh) {
            return;
        }
        foreach (float[] line in lines) {
            Array.Clear(line);
        }
        Array.Clear(lineAt);
        Array.Clear(preDelay);
        preAt = 0;
        (fast, slow, highPass, attackGain, decayGain) = (0, 0, 0, 1, 1);
        fresh = true;
    }

    void Block(ReadOnlySpan<float> input, float[][] outputs, int at) {
        bool audible = false;
        foreach (float sample in input) {
            audible |= Math.Abs(sample) > silence;
        }
        if (audible) {
            silent = 0;
        } else if (silent > silentBlocks) {
            foreach (float[] output in outputs) {
                Array.Clear(output, at, block);
            }
            return;
        } else {
            silent++;
        }

        bool fadeIn = fresh;
        fresh = false;
        for (int i = 0; i < block; i++) {
            float sample = fadeIn ? (float)i / block * input[i] : input[i];
            (float attack, float decay) = Duck(sample);
            float delayed = preDelay[preAt];
            preDelay[preAt] = sample;
            preAt = (preAt + 1) % preDelay.Length;
            for (int lane = 0; lane < Outputs; lane++) {
                lanes[lane] = delayed * attack;
            }
            for (int stage = 0; stage < Outputs; stage++) {
                float[] line = lines[stage];
                int cell = lineAt[stage] * Outputs;
                for (int lane = 0; lane < Outputs; lane++) {
                    float k = coefficients[stage * Outputs + lane], old = line[cell + lane];
                    float stored = k * old + lanes[lane];
                    lanes[lane] = old - k * stored;
                    line[cell + lane] = stored;
                }
                lineAt[stage] = (lineAt[stage] + 1) % lengths[stage];
            }
            for (int lane = 0; lane < Outputs; lane++) {
                outputs[lane][at + i] = lanes[lane] * decay;
            }
        }

        if (silent == silentBlocks + 1) {
            // The last silent block that is processed: faded out, and the state cleared after it
            for (int lane = 0; lane < Outputs; lane++) {
                for (int i = 0; i < block; i++) {
                    outputs[lane][at + i] *= (float)(block - i) / block;
                }
            }
            Clear();
        }
    }

    /// <summary>
    /// The gains before and after the all-passes for one sample. Both creep back to one; the level above 3 kHz,
    /// followed fast and slowly, pushes the first down when it rises and the second when it falls.
    /// </summary>
    (float Attack, float Decay) Duck(float sample) {
        attackGain = (attackGain - 1) * release + 1;
        decayGain = (decayGain - 1) * release + 1;
        float high = highPassPole * (sample + highPass);
        highPass = high - sample;
        float level = Math.Abs(high) + floor;
        fast = (1 - fastPole) * level + fastPole * fast;
        slow = (1 - slowPole) * level + slowPole * slow;
        float fastLevel = fast != 0 ? fast : floor, slowLevel = slow != 0 ? slow : floor;
        if (slowLevel * margin < fastLevel * attackGain) {
            attackGain = slowLevel * margin / fastLevel;
        }
        float limit = fastLevel * margin / slowLevel;
        if (limit < decayGain) {
            decayGain = limit;
        }
        return (attackGain, decayGain);
    }
}
