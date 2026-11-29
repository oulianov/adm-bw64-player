using System.Text.Json;
using AdmBw64Player.Ear;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

[TestClass]
public class GainsDecorrelatorsTests {
    static readonly JsonElement fixture = GainsFixture.Load("decorrelators");

    /// <summary>
    /// One number that stands for a whole filter in the fixture: its taps summed with a different weight each.
    /// </summary>
    static double Digest(ReadOnlySpan<double> taps) {
        double sum = 0;
        for (int i = 0; i < taps.Length; i++) {
            sum += taps[i] * Math.Sin(0.1 * i + 1);
        }
        return sum;
    }

    [TestMethod]
    public void BasicFiltersMatchTheReference() {
        foreach (JsonElement expected in fixture.GetProperty("basic").EnumerateArray()) {
            int id = expected.GetProperty("id").GetInt32(), size = expected.GetProperty("size").GetInt32();
            double[] taps = Decorrelators.DesignBasic(id, size);
            string what = $"filter {id} of {size} taps";
            Assert.AreEqual(size, taps.Length, what);
            Assert.AreEqual(expected.GetProperty("digest").GetDouble(), Digest(taps), 1e-8, what);
            GainsFixture.AssertGains(GainsFixture.Doubles(expected.GetProperty("head")), taps.AsSpan(0, 6), what + " start");
            GainsFixture.AssertGains(GainsFixture.Doubles(expected.GetProperty("tail")), taps.AsSpan(size - 6), what + " end");
            if (expected.GetProperty("taps").ValueKind == JsonValueKind.Array) {
                GainsFixture.AssertGains(GainsFixture.Doubles(expected.GetProperty("taps")), taps, what);
            }
        }
    }

    [TestMethod]
    public void LayoutFiltersMatchTheReference() {
        foreach (JsonProperty layout in fixture.GetProperty("layouts").EnumerateObject()) {
            float[][] filters = Decorrelators.Design(Bs2051.Get(layout.Name));
            Assert.AreEqual(layout.Value.GetArrayLength(), filters.Length, layout.Name);
            for (int channel = 0; channel < filters.Length; channel++) {
                double[] taps = Array.ConvertAll(filters[channel], tap => (double)tap);
                JsonElement expected = layout.Value[channel];
                string what = $"{layout.Name} channel {channel}";
                Assert.AreEqual(512, taps.Length, what);
                Assert.AreEqual(expected[0].GetDouble(), Digest(taps), GainsFixture.Tolerance, what);
                GainsFixture.AssertGains(GainsFixture.Doubles(expected[1]), taps.AsSpan(0, 3), what + " start");
                GainsFixture.AssertGains(GainsFixture.Doubles(expected[2]), taps.AsSpan(509), what + " end");
            }
        }
    }

    /// <summary>
    /// The filters only change the phase: at every frequency their response has a magnitude of 1.
    /// </summary>
    [TestMethod]
    public void FiltersAreAllPass() {
        double[] taps = Decorrelators.DesignBasic(5, 512);
        for (int bin = 0; bin <= 256; bin += 8) {
            double real = 0, imaginary = 0;
            for (int i = 0; i < taps.Length; i++) {
                real += taps[i] * Math.Cos(2 * Math.PI * bin * i / taps.Length);
                imaginary -= taps[i] * Math.Sin(2 * Math.PI * bin * i / taps.Length);
            }
            Assert.AreEqual(1, Math.Sqrt(real * real + imaginary * imaginary), 1e-9, $"bin {bin}");
        }
    }
}
