using AdmBw64Player.Ear;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

[TestClass]
public class DspTests {
    const int block = 64;

    [TestMethod]
    public void TheFilterMatrixConvolvesAndSumsItsRoutes() {
        Random random = new(3);
        float[] Noise(int length) => [.. Enumerable.Range(0, length).Select(_ => (float)(random.NextDouble() * 2 - 1))];
        // Filters shorter than, as long as and several times longer than a block
        float[] shortFilter = Noise(5), blockFilter = Noise(block), longFilter = Noise(3 * block + 17);
        float[][] input = [Noise(block * 8), Noise(block * 8)];

        FirFilterMatrix matrix = new(2, 2, block, longFilter.Length);
        matrix.SetRoutes([(0, 0, shortFilter), (1, 0, longFilter), (1, 1, blockFilter)], false);
        float[][] output = Run(matrix, input);

        float[][] expected = [Add(Convolve(input[0], shortFilter), Convolve(input[1], longFilter)), Convolve(input[1], blockFilter)];
        for (int channel = 0; channel < 2; channel++) {
            for (int i = 0; i < output[channel].Length; i++) {
                Assert.AreEqual(expected[channel][i], output[channel][i], 1e-3f, $"Output {channel}, sample {i}.");
            }
        }
    }

    [TestMethod]
    public void ASilentInputGivesTheSameAsAMissingOne() {
        float[] filter = [.5f, .25f, -.125f];
        float[] sound = [.. Enumerable.Range(0, block * 4).Select(i => MathF.Sin(i * .1f))];
        FirFilterMatrix withNull = new(2, 1, block, filter.Length), withZeros = new(2, 1, block, filter.Length);
        withNull.SetRoutes([(0, 0, filter), (1, 0, filter)], false);
        withZeros.SetRoutes([(0, 0, filter), (1, 0, filter)], false);

        float[][] a = [new float[block]], b = [new float[block]];
        for (int start = 0; start < sound.Length; start += block) {
            float[] chunk = sound[start..(start + block)];
            withNull.Process([chunk, null], a);
            withZeros.Process([chunk, new float[block]], b);
            CollectionAssert.AreEqual(b[0], a[0]);
        }
    }

    [TestMethod]
    public void ChangingFiltersWithACrossfadeMovesFromOneOutputToTheOtherWithinABlock() {
        float[][] one = [[.. Enumerable.Repeat(1f, block)]];
        FirFilterMatrix matrix = new(1, 1, block, 1);
        matrix.SetRoutes([(0, 0, [1f])], false);
        float[][] output = [new float[block]];
        matrix.Process(one, output);
        Assert.AreEqual(1, output[0][block - 1], 1e-5f);

        matrix.SetRoutes([(0, 0, [.25f])], true);
        matrix.Process(one, output);
        for (int i = 1; i < block; i++) {
            Assert.IsTrue(output[0][i] < output[0][i - 1], $"The fade should fall steadily, at sample {i}.");
            Assert.IsTrue(output[0][i - 1] - output[0][i] < 2 * .75f / block, $"The fade jumps at sample {i}.");
        }
        Assert.AreEqual(.25f, output[0][block - 1], 1e-5f);

        matrix.Process(one, output);
        Assert.AreEqual(.25f, output[0][0], 1e-5f, "After the fade only the new filter is heard.");
    }

    [TestMethod]
    public void ResettingForgetsWhatWasPlayed() {
        float[] filter = [.. Enumerable.Repeat(1f, block * 2)];
        FirFilterMatrix matrix = new(1, 1, block, filter.Length);
        matrix.SetRoutes([(0, 0, filter)], false);
        float[][] output = [new float[block]];
        matrix.Process([[.. Enumerable.Repeat(1f, block)]], output);
        matrix.Reset();
        matrix.Process([null], output);
        Assert.IsTrue(output[0].All(sample => sample == 0), "The tail of the block before the reset is still heard.");
    }

    [TestMethod]
    public void TheDelayLineDelaysByWholeAndFractionalSamples() {
        float[] signal = [.. Enumerable.Range(0, block * 4).Select(i => MathF.Sin(i * .05f))];
        DelayLine whole = new(block, 20), fractional = new(block, 20);
        float[] wholeOut = new float[block], fractionalOut = new float[block];
        for (int start = 0; start < signal.Length; start += block) {
            float[] chunk = signal[start..(start + block)];
            whole.Write(chunk);
            whole.Read(wholeOut, 7, 7);
            fractional.Write(chunk);
            fractional.Read(fractionalOut, 7.5, 7.5);
            for (int i = 0; i < block; i++) {
                int at = start + i;
                Assert.AreEqual(at >= 7 ? signal[at - 7] : 0, wholeOut[i], 0f, $"Whole delay, sample {at}.");
                if (at >= 10) { // Past the edge where the interpolation sees the silence before the signal
                    Assert.AreEqual(MathF.Sin((at - 7.5f) * .05f), fractionalOut[i], 1e-5f, $"Fractional delay, sample {at}.");
                }
            }
        }
    }

    [TestMethod]
    public void ADelayThatMovesReachesItsNewValueAtTheEndOfTheBlock() {
        // On a ramp, the output is the ramp read earlier by the delay, so it shows the delay sample by sample
        float[] ramp = [.. Enumerable.Range(0, block * 2).Select(i => (float)i)];
        DelayLine line = new(block, 20);
        float[] output = new float[block];
        line.Write(ramp[..block]);
        line.Read(output, 4, 4);
        line.Write(ramp[block..]);
        line.Read(output, 4, 12);
        for (int i = 0; i < block; i++) {
            float delay = block + i - output[i];
            Assert.AreEqual(4 + 8f * (i + 1) / block, delay, 1e-3f, $"Delay at sample {i}.");
        }
    }

    static float[][] Run(FirFilterMatrix matrix, float[][] input) {
        float[][] output = [.. input.Select(channel => new float[channel.Length])];
        float[][] blockOut = [.. input.Select(_ => new float[block])];
        for (int start = 0; start < input[0].Length; start += block) {
            matrix.Process([.. input.Select(channel => channel[start..(start + block)])], blockOut);
            for (int channel = 0; channel < blockOut.Length; channel++) {
                blockOut[channel].CopyTo(output[channel], start);
            }
        }
        return output;
    }

    static float[] Convolve(float[] signal, float[] filter) {
        float[] result = new float[signal.Length];
        for (int i = 0; i < signal.Length; i++) {
            double sum = 0;
            for (int j = 0; j < filter.Length && j <= i; j++) {
                sum += signal[i - j] * filter[j];
            }
            result[i] = (float)sum;
        }
        return result;
    }

    static float[] Add(float[] a, float[] b) => [.. a.Zip(b, (x, y) => x + y)];
}
