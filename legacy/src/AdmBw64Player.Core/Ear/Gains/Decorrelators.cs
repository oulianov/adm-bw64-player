// Port of libear src/decorrelate.cpp and include/ear/decorrelate.hpp.
namespace AdmBw64Player.Ear;

/// <summary>
/// Designs the filters that make the diffuse part of objects sound different in every loudspeaker.
/// </summary>
public static class Decorrelators {
    /// <summary>
    /// The delay in samples of the decorrelation filters, which the direct path needs to match: (512 - 1) / 2.
    /// </summary>
    public const int CompensationDelay = (filterLength - 1) / 2;

    const int filterLength = 512;

    /// <summary>
    /// The Mersenne Twister with the parameters and seeding of std::mt19937, so that filters are
    /// the same as the reference renderer's.
    /// </summary>
    sealed class Mt19937 {
        readonly uint[] state = new uint[624];
        int index = 624;

        public Mt19937(uint seed) {
            state[0] = seed;
            for (uint i = 1; i < state.Length; i++) {
                state[i] = 1812433253 * (state[i - 1] ^ (state[i - 1] >> 30)) + i;
            }
        }

        public uint Next() {
            if (index == state.Length) {
                for (int i = 0; i < state.Length; i++) {
                    uint y = (state[i] & 0x80000000) | (state[(i + 1) % state.Length] & 0x7fffffff);
                    state[i] = state[(i + 397) % state.Length] ^ (y >> 1) ^ ((y & 1) * 0x9908b0df);
                }
                index = 0;
            }
            uint x = state[index++];
            x ^= x >> 11;
            x ^= (x << 7) & 0x9d2c5680;
            x ^= (x << 15) & 0xefc60000;
            return x ^ (x >> 18);
        }
    }

    /// <summary>
    /// Design an all-pass filter with a random phase at every frequency.
    /// </summary>
    /// <param name="decorrelatorId">Seed of the random phases, to get different filters.</param>
    /// <param name="size">Length of the filter.</param>
    public static double[] DesignBasic(int decorrelatorId, int size) {
        // The spectrum has a magnitude of 1 everywhere, a phase of 0 at 0 Hz and at half the sample rate,
        // and the mirrored phases above that which make the filter real
        Mt19937 random = new((uint)decorrelatorId);
        double[] real = new double[size], imaginary = new double[size];
        real[0] = real[size / 2] = 1;
        for (int i = 1; i < size / 2; i++) {
            (imaginary[i], real[i]) = Math.SinCos(2 * Math.PI * (random.Next() / 4294967296.0));
        }
        for (int i = 0; i < size / 2; i++) {
            real[size / 2 + i] = real[size / 2 - i];
            imaginary[size / 2 + i] = -imaginary[size / 2 - i];
        }

        // Inverse Fourier transform, summed directly as the filters are short and designed once
        double[] cos = new double[size], sin = new double[size];
        for (int i = 0; i < size; i++) {
            (sin[i], cos[i]) = Math.SinCos(2 * Math.PI * i / size);
        }
        double[] filter = new double[size];
        for (int t = 0; t < size; t++) {
            double sum = 0;
            for (int k = 0; k < size; k++) {
                // The real part of the spectrum at k times exp(2 pi j k t / size)
                int turn = (int)((long)k * t % size);
                sum += real[k] * cos[turn] - imaginary[k] * sin[turn];
            }
            filter[t] = sum / size;
        }
        return filter;
    }

    /// <summary>
    /// Design one 512-tap filter per channel of the layout. The seed of a channel's filter is the place
    /// of its name among the sorted channel names.
    /// </summary>
    public static float[][] Design(EarLayout layout) {
        List<string> sorted = [.. layout.ChannelNames];
        sorted.Sort(StringComparer.Ordinal);
        return [.. layout.Channels.Select(channel =>
            Array.ConvertAll(DesignBasic(sorted.IndexOf(channel.Name), filterLength), tap => (float)tap))];
    }
}
