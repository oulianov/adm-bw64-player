using System.Text.Json;
using AdmBw64Player.Ear;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

[TestClass]
public class GainsObjectsTests {
    static readonly JsonElement fixture = GainsFixture.Load("objects");

    /// <summary>
    /// The metadata of a fixture case: Cartesian flag, azimuth elevation distance or X Y Z,
    /// width, height, depth, gain, diffuse.
    /// </summary>
    static ObjectsTypeMetadata Metadata(double[] values) => new() {
        Cartesian = values[0] != 0,
        Position = new(values[1], values[2], values[3]),
        CartesianPosition = new(values[1], values[2], values[3]),
        Width = values[4],
        Height = values[5],
        Depth = values[6],
        Gain = values[7],
        Diffuse = values[8],
    };

    /// <summary>
    /// Points, objects nearer and further than the loudspeakers, objects with a size, and Cartesian objects,
    /// with gains and diffuseness. The fixture has whole gain vectors for two layouts and digests for the others.
    /// </summary>
    [TestMethod]
    public void DirectAndDiffuseGainsMatchTheReference() {
        double[][] cases = [.. fixture.GetProperty("cases").EnumerateArray().Select(GainsFixture.Doubles)];
        foreach (JsonProperty layout in fixture.GetProperty("layouts").EnumerateObject()) {
            EarLayout earLayout = GainsFixture.Layout(layout.Name);
            GainCalculatorObjects calculator = new(earLayout);
            double[] direct = new double[earLayout.Channels.Count], diffuse = new double[earLayout.Channels.Count];
            Assert.AreEqual(cases.Length, layout.Value.GetArrayLength());
            for (int i = 0; i < cases.Length; i++) {
                // Start from values that must be overwritten
                Array.Fill(direct, 9);
                Array.Fill(diffuse, 9);
                calculator.Calculate(Metadata(cases[i]), direct, diffuse);

                string what = $"{layout.Name}, case {i} ({string.Join(' ', cases[i])})";
                JsonElement expected = layout.Value[i];
                if (expected[0].ValueKind == JsonValueKind.Array) {
                    GainsFixture.AssertGains(GainsFixture.Doubles(expected[0]), direct, what + " direct");
                    GainsFixture.AssertGains(GainsFixture.Doubles(expected[1]), diffuse, what + " diffuse");
                } else {
                    Assert.AreEqual(expected[0].GetDouble(), GainsFixture.Digest(direct), GainsFixture.Tolerance,
                        what + " direct");
                    Assert.AreEqual(expected[1].GetDouble(), GainsFixture.Digest(diffuse), GainsFixture.Tolerance,
                        what + " diffuse");
                }
            }
        }
    }

    [TestMethod]
    public void LfeChannelsStaySilent() {
        EarLayout layout = Bs2051.Get("9+10+3");
        GainCalculatorObjects calculator = new(layout);
        double[] direct = new double[layout.Channels.Count], diffuse = new double[layout.Channels.Count];
        Array.Fill(direct, 9);
        Array.Fill(diffuse, 9);

        // An object at an LFE loudspeaker's position, big enough to reach every loudspeaker
        calculator.Calculate(new() { Position = new(45, -30), Width = 360, Height = 360, Diffuse = 0.5 }, direct, diffuse);
        for (int i = 0; i < layout.Channels.Count; i++) {
            Assert.AreEqual(layout.Channels[i].IsLfe, direct[i] == 0, layout.Channels[i].Name);
            Assert.AreEqual(layout.Channels[i].IsLfe, diffuse[i] == 0, layout.Channels[i].Name);
        }
    }
}
