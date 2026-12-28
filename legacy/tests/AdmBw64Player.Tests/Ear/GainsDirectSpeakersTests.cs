using System.Text.Json;
using AdmBw64Player.Ear;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

[TestClass]
public class GainsDirectSpeakersTests {
    static readonly JsonElement fixture = GainsFixture.Load("direct_speakers");

    static double? Optional(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetDouble();

    /// <summary>
    /// The metadata of a fixture case: labels "l", pack "p", low-pass "lp", high-pass "hp", and either a polar
    /// position "pos" with optional bounds "b" (minimum and maximum of azimuth, elevation, distance) or a Cartesian one "c".
    /// </summary>
    static DirectSpeakersTypeMetadata Metadata(JsonElement value) {
        PolarSpeakerPosition? polar = null;
        CartesianSpeakerPosition? cartesian = null;
        if (value.TryGetProperty("c", out JsonElement c)) {
            cartesian = new(c[0].GetDouble(), c[1].GetDouble(), c[2].GetDouble());
        } else {
            JsonElement position = value.GetProperty("pos");
            polar = new(position[0].GetDouble(), position[1].GetDouble(), position[2].GetDouble());
            if (value.TryGetProperty("b", out JsonElement bounds)) {
                polar = polar with {
                    AzimuthMin = Optional(bounds[0]), AzimuthMax = Optional(bounds[1]),
                    ElevationMin = Optional(bounds[2]), ElevationMax = Optional(bounds[3]),
                    DistanceMin = Optional(bounds[4]), DistanceMax = Optional(bounds[5]),
                };
            }
        }
        return new() {
            SpeakerLabels = [.. value.GetProperty("l").EnumerateArray().Select(label => label.GetString()!)],
            Polar = polar,
            Cartesian = cartesian,
            LowPass = value.TryGetProperty("lp", out JsonElement lowPass) ? lowPass.GetDouble() : null,
            HighPass = value.TryGetProperty("hp", out JsonElement highPass) ? highPass.GetDouble() : null,
            AudioPackFormatId = value.TryGetProperty("p", out JsonElement pack) ? pack.GetString() : null,
        };
    }

    /// <summary>
    /// On every BS.2051 layout: every loudspeaker label of every layout, the channels of common definitions packs
    /// (which follow the downmix rules), LFE channels marked by label or frequency, positions with and
    /// without bounds, positions that fall back to panning, and Cartesian positions.
    /// </summary>
    [TestMethod]
    public void GainsMatchTheReferenceOnEveryLayout() {
        JsonElement[] cases = [.. fixture.GetProperty("cases").EnumerateArray()];
        string[] covered = [.. fixture.GetProperty("layouts").EnumerateObject().Select(layout => layout.Name)];
        CollectionAssert.AreEquivalent(Bs2051.Names.ToArray(), covered);

        foreach (JsonProperty layout in fixture.GetProperty("layouts").EnumerateObject()) {
            EarLayout earLayout = Bs2051.Get(layout.Name);
            GainCalculatorDirectSpeakers calculator = new(earLayout);
            double[] gains = new double[earLayout.Channels.Count];
            Assert.AreEqual(cases.Length, layout.Value.GetArrayLength());
            for (int i = 0; i < cases.Length; i++) {
                Array.Fill(gains, 9);
                calculator.Calculate(Metadata(cases[i]), gains);
                GainsFixture.AssertSparse(layout.Value[i], gains, $"{layout.Name}, case {i} {cases[i].GetRawText()}");
            }
        }
    }

    /// <summary>
    /// The fixture must exercise each way a channel can be routed, or the comparison above proves little.
    /// </summary>
    [TestMethod]
    public void FixtureHasPannedAndDownmixedAndSilentChannels() {
        JsonElement[] results = [.. fixture.GetProperty("layouts").EnumerateObject()
            .SelectMany(layout => layout.Value.EnumerateArray())];
        Assert.IsTrue(results.Any(result => result.GetArrayLength() == 0), "silent");
        Assert.IsTrue(results.Any(result => result.GetArrayLength() == 2 && result[1].GetDouble() == 1), "one loudspeaker");
        Assert.IsTrue(results.Any(result => result.GetArrayLength() == 2 && result[1].GetDouble() < 1), "attenuated");
        Assert.IsTrue(results.Any(result => result.GetArrayLength() >= 6), "panned or downmixed to three or more");
    }

    [TestMethod]
    public void PackWithoutSpeakerLabelsIsRefused() {
        GainCalculatorDirectSpeakers calculator = new(Bs2051.Get("0+5+0"));
        Assert.ThrowsException<ArgumentException>(() =>
            calculator.Calculate(new() { AudioPackFormatId = "AP_00010003" }, new double[6]));
    }
}
