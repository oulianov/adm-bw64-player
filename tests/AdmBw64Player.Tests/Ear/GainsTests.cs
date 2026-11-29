using System.Text.Json;
using AdmBw64Player.Ear;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

/// <summary>
/// What the tests of the gain calculators share: the fixtures of values dumped from the reference renderer
/// (the EBU ADM Renderer in Python) and how they are compared.
/// </summary>
static class GainsFixture {
    public const double Tolerance = 1e-6;

    /// <summary>
    /// Name of the layout the BEAR pans over: 9+10+3 without LFE plus two lower rear loudspeakers.
    /// </summary>
    public const string Bear = "9+10+3_extra_rear";

    public static JsonElement Load(string name) {
        System.Reflection.Assembly assembly = typeof(GainsFixture).Assembly;
        string resource = assembly.GetManifestResourceNames().Single(resource => resource.EndsWith($"gains_{name}.json"));
        using Stream stream = assembly.GetManifestResourceStream(resource)!;
        using JsonDocument document = JsonDocument.Parse(stream);
        return document.RootElement.Clone();
    }

    public static EarLayout Layout(string name) => name != Bear ? Bs2051.Get(name) : new(Bear, [
        .. Bs2051.Get("9+10+3").WithoutLfe.Channels,
        new("B+135", new(135, -30), new(135, -30), (135, 135), (-30, -15)),
        new("B-135", new(-135, -30), new(-135, -30), (-135, -135), (-30, -15)),
    ]);

    public static double[] Doubles(JsonElement array) => [.. array.EnumerateArray().Select(value => value.GetDouble())];

    /// <summary>
    /// One number that stands for a vector of gains in the fixtures, to keep them small: the gains summed
    /// with a different weight each, so that a change of any gain, or gains in other channels, changes it.
    /// </summary>
    public static double Digest(ReadOnlySpan<double> gains) {
        double sum = 0;
        for (int i = 0; i < gains.Length; i++) {
            sum += (0.5 + (i + 1) * 0.6180339887 % 1.0) * gains[i];
        }
        return sum;
    }

    /// <summary>
    /// Compare gains with a fixture's list of channel, gain, channel, gain... for the channels that are not silent.
    /// </summary>
    public static void AssertSparse(JsonElement expected, ReadOnlySpan<double> actual, string what) {
        double[] full = new double[actual.Length];
        double[] pairs = Doubles(expected);
        for (int i = 0; i < pairs.Length; i += 2) {
            full[(int)pairs[i]] = pairs[i + 1];
        }
        AssertGains(full, actual, what);
    }

    public static void AssertGains(ReadOnlySpan<double> expected, ReadOnlySpan<double> actual, string what) {
        Assert.AreEqual(expected.Length, actual.Length, what);
        for (int i = 0; i < expected.Length; i++) {
            Assert.AreEqual(expected[i], actual[i], Tolerance, $"{what}, channel {i}");
        }
    }
}
