// Stands in for the FFT wrappers of VISR's rbbl library, which the BEAR's convolvers (rcl::FirFilterMatrix) are built on.
using System.Numerics;
using System.Runtime.InteropServices;

namespace AdmBw64Player.Ear;

/// <summary>
/// Fourier transform of real signals of one power-of-two size, with its tables computed once.
/// A real signal of N samples is transformed as N/2 complex numbers (even samples real, odd samples imaginary),
/// which halves the work. Not thread safe: it owns its work buffers.
/// </summary>
sealed class RealFft {
    /// <summary>
    /// Samples per transform.
    /// </summary>
    public int Size { get; }

    /// <summary>
    /// Frequencies per transform, from 0 to half the sample rate inclusive.
    /// </summary>
    public int Bins => half + 1;

    readonly int half;
    readonly int[] reversed;
    // Rotations of each butterfly stage: the stage that joins blocks of h values keeps its h rotations from index h
    readonly float[] stageCos, stageSin;
    // Rotations by one bin of the full-size transform, to split the half-size result into even and odd samples
    readonly float[] binCos, binSin;
    readonly float[] workRe, workIm;

    public RealFft(int size) {
        if (size < 8 || !BitOperations.IsPow2(size)) {
            throw new ArgumentException("The FFT size must be a power of two, 8 or more.", nameof(size));
        }
        Size = size;
        half = size / 2;
        int bits = BitOperations.Log2((uint)half);
        reversed = new int[half];
        for (int i = 0; i < half; i++) {
            int r = 0;
            for (int b = 0; b < bits; b++) {
                r |= (i >> b & 1) << (bits - 1 - b);
            }
            reversed[i] = r;
        }

        stageCos = new float[half];
        stageSin = new float[half];
        for (int h = 1; h < half; h *= 2) {
            for (int j = 0; j < h; j++) {
                stageCos[h + j] = (float)Math.Cos(Math.PI * j / h);
                stageSin[h + j] = (float)-Math.Sin(Math.PI * j / h);
            }
        }

        binCos = new float[half + 1];
        binSin = new float[half + 1];
        for (int k = 0; k <= half; k++) {
            binCos[k] = (float)Math.Cos(2 * Math.PI * k / size);
            binSin[k] = (float)Math.Sin(2 * Math.PI * k / size);
        }
        workRe = new float[half];
        workIm = new float[half];
    }

    /// <summary>
    /// Transform <see cref="Size"/> samples into <see cref="Bins"/> complex bins.
    /// </summary>
    public void Forward(ReadOnlySpan<float> signal, Span<float> re, Span<float> im) {
        for (int k = 0; k < half; k++) {
            int j = reversed[k];
            workRe[j] = signal[2 * k];
            workIm[j] = signal[2 * k + 1];
        }
        Transform(workRe, workIm);

        // With E and O the spectra of the even and odd samples, bin k of the signal is E + O rotated by k bins
        int mask = half - 1;
        for (int k = 0; k <= half; k++) {
            int a = k & mask, b = half - k & mask;
            float evenRe = (workRe[a] + workRe[b]) * 0.5f, evenIm = (workIm[a] - workIm[b]) * 0.5f;
            float oddRe = (workIm[a] + workIm[b]) * 0.5f, oddIm = (workRe[b] - workRe[a]) * 0.5f;
            re[k] = evenRe + oddRe * binCos[k] + oddIm * binSin[k];
            im[k] = evenIm + oddIm * binCos[k] - oddRe * binSin[k];
        }
    }

    /// <summary>
    /// Transform <see cref="Bins"/> complex bins back into <see cref="Size"/> samples, scaled so that
    /// it undoes <see cref="Forward"/>.
    /// </summary>
    public void Inverse(ReadOnlySpan<float> re, ReadOnlySpan<float> im, Span<float> signal) {
        // The real and imaginary parts go in swapped, which makes the forward transform compute the inverse one
        for (int k = 0; k < half; k++) {
            int mirror = half - k;
            float evenRe = (re[k] + re[mirror]) * 0.5f, evenIm = (im[k] - im[mirror]) * 0.5f;
            float diffRe = (re[k] - re[mirror]) * 0.5f, diffIm = (im[k] + im[mirror]) * 0.5f;
            float oddRe = diffRe * binCos[k] - diffIm * binSin[k], oddIm = diffRe * binSin[k] + diffIm * binCos[k];
            int j = reversed[k];
            workIm[j] = evenRe - oddIm;
            workRe[j] = evenIm + oddRe;
        }
        Transform(workRe, workIm);

        float scale = 1f / half;
        for (int k = 0; k < half; k++) {
            signal[2 * k] = workIm[k] * scale;
            signal[2 * k + 1] = workRe[k] * scale;
        }
    }

    /// <summary>
    /// Add the product of two spectra to a third one.
    /// </summary>
    public static void MultiplyAdd(ReadOnlySpan<float> aRe, ReadOnlySpan<float> aIm, ReadOnlySpan<float> bRe, ReadOnlySpan<float> bIm,
        Span<float> sumRe, Span<float> sumIm) {
        int n = sumRe.Length, i = 0;
        // Slicing everything to one length lets the compiler drop the bounds checks
        aRe = aRe[..n];
        aIm = aIm[..n];
        bRe = bRe[..n];
        bIm = bIm[..n];
        sumIm = sumIm[..n];
        for (; i <= n - Vector<float>.Count; i += Vector<float>.Count) {
            Vector<float> ar = new(aRe[i..]), ai = new(aIm[i..]), br = new(bRe[i..]), bi = new(bIm[i..]);
            (new Vector<float>(sumRe[i..]) + ar * br - ai * bi).CopyTo(sumRe[i..]);
            (new Vector<float>(sumIm[i..]) + ar * bi + ai * br).CopyTo(sumIm[i..]);
        }
        for (; i < n; i++) {
            sumRe[i] += aRe[i] * bRe[i] - aIm[i] * bIm[i];
            sumIm[i] += aRe[i] * bIm[i] + aIm[i] * bRe[i];
        }
    }

    /// <summary>
    /// In-place complex transform of values already in bit-reversed order.
    /// </summary>
    void Transform(float[] re, float[] im) {
        // The first two stages only rotate by quarter turns, so they are done together without multiplying
        for (int i = 0; i < half; i += 4) {
            float aRe = re[i] + re[i + 1], aIm = im[i] + im[i + 1];
            float bRe = re[i] - re[i + 1], bIm = im[i] - im[i + 1];
            float cRe = re[i + 2] + re[i + 3], cIm = im[i + 2] + im[i + 3];
            float dRe = re[i + 2] - re[i + 3], dIm = im[i + 2] - im[i + 3];
            re[i] = aRe + cRe;
            im[i] = aIm + cIm;
            re[i + 2] = aRe - cRe;
            im[i + 2] = aIm - cIm;
            re[i + 1] = bRe + dIm;
            im[i + 1] = bIm - dRe;
            re[i + 3] = bRe - dIm;
            im[i + 3] = bIm + dRe;
        }

        ref float re0 = ref MemoryMarshal.GetArrayDataReference(re);
        ref float im0 = ref MemoryMarshal.GetArrayDataReference(im);
        ref float cos0 = ref MemoryMarshal.GetArrayDataReference(stageCos);
        ref float sin0 = ref MemoryMarshal.GetArrayDataReference(stageSin);
        int width = Vector<float>.Count;
        for (int h = 4; h < half; h *= 2) {
            for (int start = 0; start < half; start += 2 * h) {
                if (h >= width) {
                    for (int j = 0; j < h; j += width) {
                        nuint low = (nuint)(start + j), high = (nuint)(start + h + j), w = (nuint)(h + j);
                        Vector<float> wr = Vector.LoadUnsafe(ref cos0, w), wi = Vector.LoadUnsafe(ref sin0, w);
                        Vector<float> br = Vector.LoadUnsafe(ref re0, high), bi = Vector.LoadUnsafe(ref im0, high);
                        Vector<float> tr = br * wr - bi * wi, ti = br * wi + bi * wr;
                        Vector<float> ar = Vector.LoadUnsafe(ref re0, low), ai = Vector.LoadUnsafe(ref im0, low);
                        (ar + tr).StoreUnsafe(ref re0, low);
                        (ai + ti).StoreUnsafe(ref im0, low);
                        (ar - tr).StoreUnsafe(ref re0, high);
                        (ai - ti).StoreUnsafe(ref im0, high);
                    }
                } else {
                    for (int j = 0; j < h; j++) {
                        int low = start + j, high = low + h;
                        float wr = stageCos[h + j], wi = stageSin[h + j];
                        float tr = re[high] * wr - im[high] * wi, ti = re[high] * wi + im[high] * wr;
                        re[high] = re[low] - tr;
                        im[high] = im[low] - ti;
                        re[low] += tr;
                        im[low] += ti;
                    }
                }
            }
        }
    }
}
