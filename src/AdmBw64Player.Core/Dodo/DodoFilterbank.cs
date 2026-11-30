namespace AdmBw64Player.Dodo;

/// <summary>
/// What the analysis and synthesis sides of the filterbank share: a 64-band complex QMF with 64 new samples per time
/// slot, whose three lowest bands are split further into 8, 4 and 4 sub-bands by short filters.
/// </summary>
sealed class FilterbankTables {
    public const int Hop = 64, QmfBands = 64, HybridTaps = 13, HybridDelay = 6, SplitBands = 3, SubBands = 16;
    const int size = 128, windowLength = 640;

    /// <summary>
    /// Delay in samples of a signal that is analysed and synthesised again: the QMF pair, and the hybrid filters.
    /// </summary>
    public const int Latency = windowLength - Hop + 1 + HybridDelay * Hop;

    // The window, indexed from the newest sample of the history: the original multiplies its i-th value by the i-th
    // sample from the oldest one (FUN_000c0800 for the analysis, FUN_000c06e8 for the synthesis: window block j against
    // the history block of age 9 - j). The table is not quite symmetric (the values at 127 and 255 have the sign
    // opposite to those at 511 and 383), so it has to be read backwards rather than shifted by one
    public readonly float[] Window = new float[windowLength];
    public readonly float[] AnalysisPreCos = new float[size], AnalysisPreSin = new float[size];
    public readonly float[] AnalysisPostCos = new float[QmfBands], AnalysisPostSin = new float[QmfBands];
    public readonly float[] SynthesisPreCos = new float[QmfBands], SynthesisPreSin = new float[QmfBands];
    public readonly float[] SynthesisPostCos = new float[size], SynthesisPostSin = new float[size];
    // For each of the 16 sub-bands in output order: its QMF band, whether it is kept conjugated, and its 13 complex taps
    public readonly (int QmfBand, bool Conjugated)[] Split = new (int, bool)[SubBands];
    public readonly float[][] SplitCos = new float[SubBands][], SplitSin = new float[SubBands][];
    readonly float[] twiddleCos = new float[size / 2], twiddleSin = new float[size / 2];
    readonly int[] reversed = new int[size];

    public FilterbankTables(DodoData data) {
        for (int n = 0; n < windowLength; n++) {
            Window[n] = data.QmfPrototype[windowLength - 1 - n];
        }
        for (int n = 0; n < size; n++) {
            (AnalysisPreSin[n], AnalysisPreCos[n]) = MathF.SinCos(MathF.PI * n / size);
            (double sin, double cos) = Math.SinCos(Math.PI * (2 * n - 255) / 256);
            // The scale of the synthesis is put here
            (SynthesisPostSin[n], SynthesisPostCos[n]) = ((float)(sin / QmfBands), (float)(cos / QmfBands));
            int bits = 0;
            for (int bit = 1, value = n; bit < size; bit <<= 1, value >>= 1) {
                bits = (bits << 1) | (value & 1);
            }
            reversed[n] = bits;
        }
        for (int k = 0; k < QmfBands; k++) {
            (double sin, double cos) = Math.SinCos(-Math.PI * (k + .5) / size);
            (AnalysisPostSin[k], AnalysisPostCos[k]) = ((float)sin, (float)cos);
            (sin, cos) = Math.SinCos(-Math.PI * 255 * k / size);
            (SynthesisPreSin[k], SynthesisPreCos[k]) = ((float)sin, (float)cos);
            (sin, cos) = Math.SinCos(2 * Math.PI * k / size);
            (twiddleSin[k], twiddleCos[k]) = ((float)sin, (float)cos);
        }
        for (int i = 0; i < SubBands; i++) {
            (int qmf, int sub, bool conjugated) = data.HybridBands[i];
            int count = qmf == 0 ? 8 : 4;
            float[] prototype = qmf == 0 ? data.HybridFilter8 : data.HybridFilter4;
            Split[i] = (qmf, conjugated);
            SplitCos[i] = new float[HybridTaps];
            SplitSin[i] = new float[HybridTaps];
            for (int n = 0; n < HybridTaps; n++) {
                (double sin, double cos) = Math.SinCos(2 * Math.PI * (sub + .5) * (n - HybridDelay) / count);
                SplitCos[i][n] = (float)(prototype[n] * cos);
                SplitSin[i][n] = (float)(prototype[n] * sin);
            }
        }
    }

    /// <summary>
    /// Replace 128 complex values by the sums of them turned forwards: out[k] = sum of in[n] exp(2 pi i k n / 128).
    /// </summary>
    public void Transform(float[] re, float[] im) {
        for (int n = 0; n < size; n++) {
            int other = reversed[n];
            if (other > n) {
                (re[n], re[other]) = (re[other], re[n]);
                (im[n], im[other]) = (im[other], im[n]);
            }
        }
        for (int half = 1; half < size; half <<= 1) {
            int step = size / 2 / half;
            for (int start = 0; start < size; start += half * 2) {
                for (int j = 0; j < half; j++) {
                    float cos = twiddleCos[j * step], sin = twiddleSin[j * step];
                    int a = start + j, b = a + half;
                    float tr = re[b] * cos - im[b] * sin, ti = re[b] * sin + im[b] * cos;
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                }
            }
        }
    }
}

/// <summary>
/// Splits one channel into the bands of the filterbank, one time slot of 64 samples at a time.
/// </summary>
sealed class FilterbankAnalysis(FilterbankTables tables) {
    const int historyLength = 640;

    // The newest sample first
    readonly float[] history = new float[historyLength];
    readonly float[] re = new float[128], im = new float[128];
    // The last 13 slots of the three lowest QMF bands, the newest first
    readonly float[] lowRe = new float[FilterbankTables.SplitBands * FilterbankTables.HybridTaps];
    readonly float[] lowIm = new float[FilterbankTables.SplitBands * FilterbankTables.HybridTaps];
    // The other QMF bands wait as long as the split takes
    readonly float[] delayRe = new float[FilterbankTables.HybridDelay * FilterbankTables.QmfBands];
    readonly float[] delayIm = new float[FilterbankTables.HybridDelay * FilterbankTables.QmfBands];
    int delayAt;
    int silentSlots = int.MaxValue;

    /// <summary>
    /// Whether nothing but silence is left inside, so that slots of silence need not be processed.
    /// </summary>
    public bool Empty => silentSlots >= historyLength / FilterbankTables.Hop + FilterbankTables.HybridTaps;

    public void Reset() {
        Array.Clear(history);
        Array.Clear(lowRe);
        Array.Clear(lowIm);
        Array.Clear(delayRe);
        Array.Clear(delayIm);
        silentSlots = int.MaxValue;
    }

    /// <summary>
    /// Take 64 new samples (silence when <paramref name="input"/> is empty) and give the bands of this slot as
    /// interleaved real and imaginary parts.
    /// </summary>
    public void Process(ReadOnlySpan<float> input, Span<float> bands) {
        const int hop = FilterbankTables.Hop, qmfBands = FilterbankTables.QmfBands, taps = FilterbankTables.HybridTaps;
        Array.Copy(history, 0, history, hop, historyLength - hop);
        if (input.IsEmpty) {
            Array.Clear(history, 0, hop);
            silentSlots = silentSlots == int.MaxValue ? silentSlots : silentSlots + 1;
        } else {
            for (int i = 0; i < hop; i++) {
                history[hop - 1 - i] = input[i];
            }
            silentSlots = 0;
        }

        // The windowed history folded to 128 values, then one complex turn per band
        float[] window = tables.Window;
        for (int n = 0; n < 128; n++) {
            float sum = history[n] * window[n] + history[n + 128] * window[n + 128] + history[n + 256] * window[n + 256] +
                history[n + 384] * window[n + 384] + history[n + 512] * window[n + 512];
            re[n] = sum * tables.AnalysisPreCos[n];
            im[n] = sum * tables.AnalysisPreSin[n];
        }
        tables.Transform(re, im);
        for (int k = 0; k < qmfBands; k++) {
            float cos = tables.AnalysisPostCos[k], sin = tables.AnalysisPostSin[k];
            (re[k], im[k]) = (re[k] * cos - im[k] * sin, re[k] * sin + im[k] * cos);
        }

        for (int band = 0; band < FilterbankTables.SplitBands; band++) {
            Array.Copy(lowRe, band * taps, lowRe, band * taps + 1, taps - 1);
            Array.Copy(lowIm, band * taps, lowIm, band * taps + 1, taps - 1);
            lowRe[band * taps] = re[band];
            lowIm[band * taps] = im[band];
        }
        for (int i = 0; i < FilterbankTables.SubBands; i++) {
            (int band, bool conjugated) = tables.Split[i];
            float[] cos = tables.SplitCos[i], sin = tables.SplitSin[i];
            float sumRe = 0, sumIm = 0;
            for (int n = 0, at = band * taps; n < taps; n++, at++) {
                sumRe += lowRe[at] * cos[n] - lowIm[at] * sin[n];
                sumIm += lowRe[at] * sin[n] + lowIm[at] * cos[n];
            }
            bands[i * 2] = sumRe;
            bands[i * 2 + 1] = conjugated ? -sumIm : sumIm;
        }

        int delayed = delayAt * qmfBands;
        for (int k = FilterbankTables.SplitBands; k < qmfBands; k++) {
            int target = (FilterbankTables.SubBands + k - FilterbankTables.SplitBands) * 2;
            bands[target] = delayRe[delayed + k];
            bands[target + 1] = delayIm[delayed + k];
            delayRe[delayed + k] = re[k];
            delayIm[delayed + k] = im[k];
        }
        delayAt = (delayAt + 1) % FilterbankTables.HybridDelay;
    }
}

/// <summary>
/// Makes the samples of one output channel from its bands, one time slot of 64 samples at a time.
/// </summary>
sealed class FilterbankSynthesis(FilterbankTables tables) {
    readonly float[] re = new float[128], im = new float[128];
    readonly float[] state = new float[1280];

    public void Reset() => Array.Clear(state);

    /// <summary>
    /// Turn the bands of a slot, as interleaved real and imaginary parts, into 64 samples.
    /// </summary>
    public void Process(ReadOnlySpan<float> bands, Span<float> output) {
        const int qmfBands = FilterbankTables.QmfBands;
        // The sub-bands add up to their QMF band
        re[0] = re[1] = re[2] = im[0] = im[1] = im[2] = 0;
        for (int i = 0; i < FilterbankTables.SubBands; i++) {
            (int band, bool conjugated) = tables.Split[i];
            re[band] += bands[i * 2];
            im[band] += conjugated ? -bands[i * 2 + 1] : bands[i * 2 + 1];
        }
        for (int k = FilterbankTables.SplitBands; k < qmfBands; k++) {
            int source = (FilterbankTables.SubBands + k - FilterbankTables.SplitBands) * 2;
            re[k] = bands[source];
            im[k] = bands[source + 1];
        }
        for (int k = 0; k < qmfBands; k++) {
            float cos = tables.SynthesisPreCos[k], sin = tables.SynthesisPreSin[k];
            (re[k], im[k]) = (re[k] * cos - im[k] * sin, re[k] * sin + im[k] * cos);
        }
        Array.Clear(re, qmfBands, qmfBands);
        Array.Clear(im, qmfBands, qmfBands);
        tables.Transform(re, im);

        Array.Copy(state, 0, state, 128, state.Length - 128);
        for (int n = 0; n < 128; n++) {
            state[n] = re[n] * tables.SynthesisPostCos[n] - im[n] * tables.SynthesisPostSin[n];
        }
        float[] window = tables.Window;
        for (int k = 0; k < FilterbankTables.Hop; k++) {
            float sum = 0;
            for (int j = 0; j < 5; j++) {
                sum += state[256 * j + k] * window[128 * j + k] + state[256 * j + 192 + k] * window[128 * j + 64 + k];
            }
            output[k] = sum;
        }
    }
}
