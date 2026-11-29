using System.Text.Json;

using AdmBw64Player.Ear;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

/// <summary>
/// The BEAR's data file, which scripts/fetch-bear-data.sh downloads. Tests that need it are inconclusive without it.
/// </summary>
static class BearFile {
    static readonly Lazy<BearData?> data = new(() => {
        for (DirectoryInfo? folder = new(AppContext.BaseDirectory); folder != null; folder = folder.Parent) {
            string path = Path.Combine(folder.FullName, "build", "bear", "default_small.tf");
            if (File.Exists(path)) {
                return BearData.Load(path);
            }
        }
        return null;
    });

    /// <summary>
    /// The data, or null when it was not downloaded.
    /// </summary>
    public static BearData? Optional => data.Value;

    public static BearData Required {
        get {
            if (data.Value == null) {
                Assert.Inconclusive("The BEAR data file is missing. Run scripts/fetch-bear-data.sh.");
            }
            return data.Value!;
        }
    }
}

[TestClass]
public class RenderTests {
    const int block = 1024, rate = 48000;

    static JsonElement Fixture(string name) {
        System.Reflection.Assembly assembly = typeof(RenderTests).Assembly;
        string resource = assembly.GetManifestResourceNames().Single(resource => resource.EndsWith($"render_{name}.json"));
        using Stream stream = assembly.GetManifestResourceStream(resource)!;
        using JsonDocument document = JsonDocument.Parse(stream);
        return document.RootElement.Clone();
    }

    static DirectSpeakersItem Speaker(int channel, string label, double azimuth, double elevation = 0) =>
        new(channel, new() { SpeakerLabels = [label], Polar = new(azimuth, elevation) });

    static ObjectsItem Object(int channel, double azimuth, double diffuse = 0) =>
        new(channel, [new(new() { Position = new(azimuth, 0), Diffuse = diffuse })]);

    static float[] Noise(int length, int seed) {
        Random random = new(seed);
        return [.. Enumerable.Range(0, length).Select(_ => (float)(random.NextDouble() - .5))];
    }

    /// <summary>
    /// Render channels of a file block by block from its start.
    /// </summary>
    static float[][] Render(IBlockRenderer renderer, float[]?[] input, int blocks, int firstBlock = 0) {
        float[][] output = [.. Enumerable.Range(0, renderer.OutputChannels).Select(_ => new float[blocks * block])];
        float[][] blockOut = [.. output.Select(_ => new float[block])];
        for (int b = 0; b < blocks; b++) {
            int start = (firstBlock + b) * block;
            float[]?[] blockIn = [.. input.Select(channel => channel == null ? null : start < channel.Length ?
                channel[start..Math.Min(channel.Length, start + block)].Concat(new float[block]).Take(block).ToArray() : new float[block])];
            renderer.Process(blockIn, start, blockOut);
            for (int channel = 0; channel < output.Length; channel++) {
                blockOut[channel].CopyTo(output[channel], b * block);
            }
        }
        return output;
    }

    static double Energy(float[] samples) => samples.Sum(sample => (double)sample * sample);

    [TestMethod]
    public void GainCompensationMatchesTheBearsFormulas() {
        BearData data = BearFile.Required;
        JsonElement fixture = Fixture("bear_compensation");
        int speakers = data.Layout.Channels.Count;

        foreach (JsonElement test in fixture.GetProperty("objects").EnumerateArray()) {
            double[] gains = new double[speakers * 2];
            foreach (JsonProperty gain in test.GetProperty("gains").EnumerateObject()) {
                gains[int.Parse(gain.Name)] = gain.Value.GetDouble();
            }
            double actual = data.CompensationGain(gains, test.GetProperty("delayLeft").GetDouble(), test.GetProperty("delayRight").GetDouble(), 0);
            Assert.AreEqual(test.GetProperty("expected").GetDouble(), actual, 1e-6, test.GetRawText());
        }
        foreach (JsonElement test in fixture.GetProperty("directSpeakers").EnumerateArray()) {
            double[] gains = new double[speakers];
            foreach (JsonProperty gain in test.GetProperty("gains").EnumerateObject()) {
                gains[int.Parse(gain.Name)] = gain.Value.GetDouble();
            }
            Assert.AreEqual(test.GetProperty("expected").GetDouble(), data.CompensationGainDirect(gains, 0), 1e-6, test.GetRawText());
        }
    }

    [TestMethod]
    public void AnImpulseOnALoudspeakerComesOutAsItsTwoRoomResponses() {
        BearData data = BearFile.Required;
        JsonElement fixture = Fixture("bear_impulse");
        BearRenderer renderer = new(data, [Speaker(0, "M+030", 30)], block, rate);
        float[] impulse = new float[block];
        impulse[0] = 1;
        float[][] output = Render(renderer, [impulse], 5);

        int start = fixture.GetProperty("start").GetInt32();
        for (int ear = 0; ear < 2; ear++) {
            JsonElement expected = fixture.GetProperty("samples")[ear];
            for (int i = 0; i < expected.GetArrayLength(); i++) {
                Assert.AreEqual(expected[i].GetDouble(), output[ear][start + i], 2e-5, $"Ear {ear}, sample {start + i}.");
            }
            Assert.AreEqual(fixture.GetProperty("energy")[ear].GetDouble(), Energy(output[ear]), 1e-4, $"Energy at ear {ear}.");
        }
    }

    [TestMethod]
    public void ASourceToTheLeftIsLouderInTheLeftEarAndTheReverseOnTheRight() {
        BearData data = BearFile.Required;
        float[] noise = Noise(block * 6, 1);
        float[][] left = Render(new BearRenderer(data, [Object(0, 60)], block, rate), [noise], 6);
        float[][] right = Render(new BearRenderer(data, [Object(0, -60)], block, rate), [noise], 6);
        Assert.IsTrue(Energy(left[0]) > 2 * Energy(left[1]), "A source at the left should be louder in the left ear.");
        Assert.IsTrue(Energy(right[1]) > 2 * Energy(right[0]), "A source at the right should be louder in the right ear.");
    }

    [TestMethod]
    public void TurningTheHeadTowardsASourceMakesItFrontal() {
        BearData data = BearFile.Required;
        float[] noise = Noise(block * 6, 2);
        // The head turned 30 degrees to the left: positions seen from it are turned 30 degrees to the right
        double half = -15 * Math.PI / 180;
        BearRenderer turned = new(data, [Object(0, 30)], block, rate) {
            Pose = new(default, Math.Cos(half), 0, 0, Math.Sin(half))
        };
        float[][] actual = Render(turned, [noise], 6);
        float[][] frontal = Render(new BearRenderer(data, [Object(0, 0)], block, rate), [noise], 6);
        float[][] unturned = Render(new BearRenderer(data, [Object(0, 30)], block, rate), [noise], 6);

        for (int ear = 0; ear < 2; ear++) {
            double difference = Energy([.. actual[ear].Zip(frontal[ear], (a, b) => a - b)]);
            Assert.IsTrue(difference < 1e-6 * Energy(frontal[ear]), $"Ear {ear} does not hear the source in front.");
            Assert.IsTrue(Energy([.. unturned[ear].Zip(frontal[ear], (a, b) => a - b)]) > .01 * Energy(frontal[ear]),
                "The test would pass without any head turn.");
        }
    }

    [TestMethod]
    public void StartingOverFromAPositionGivesWhatPlayingThroughGives() {
        BearData data = BearFile.Required;
        float[]?[] input = [Noise(block * 10, 3), Noise(block * 10, 4)];
        // An object that moves during the file, so the gains depend on the position rendered
        ObjectsItem moving = new(1, [
            new(new() { Position = new(40, 0) }, 0, .1),
            new(new() { Position = new(-40, 10) }, .1, .1)
        ]);
        BearRenderer renderer = new(data, [Speaker(0, "M-030", -30), moving], block, rate);
        float[][] through = Render(renderer, input, 10);
        renderer.Reset();
        float[][] restarted = Render(renderer, input, 6, firstBlock: 4);

        // The room responses are three blocks long: after that, nothing depends on what was played before
        for (int ear = 0; ear < 2; ear++) {
            for (int i = 4 * block; i < 6 * block; i++) {
                Assert.AreEqual(through[ear][4 * block + i], restarted[ear][i], 1e-5f, $"Ear {ear}, sample {i} after the restart.");
            }
        }
    }

    [TestMethod]
    public void AMutedChannelIsSilentAndCostsNothingToTheOthers() {
        BearData data = BearFile.Required;
        float[] noise = Noise(block * 4, 5);
        IReadOnlyList<RenderItem> items = [Speaker(0, "M+030", 30), Speaker(1, "M-030", -30)];
        float[][] muted = Render(new BearRenderer(data, items, block, rate), [noise, null], 4);
        float[][] zeroed = Render(new BearRenderer(data, items, block, rate), [noise, new float[block * 4]], 4);
        float[][] alone = Render(new BearRenderer(data, [items[0]], block, rate), [noise], 4);
        for (int ear = 0; ear < 2; ear++) {
            CollectionAssert.AreEqual(zeroed[ear], muted[ear]);
            CollectionAssert.AreEqual(alone[ear], muted[ear]);
        }
    }

    [TestMethod]
    public void AmbisonicsFromTheLeftIsLouderInTheLeftEar() {
        BearData data = BearFile.Required;
        // A first-order plane wave from the left in ACN/SN3D: W and Y carry it, Z and X are silent
        float[] noise = Noise(block * 6, 6);
        HoaItem hoa = new([0, 1, 2, 3], new() { Orders = [0, 1, 1, 1], Degrees = [0, -1, 0, 1] });
        float[][] output = Render(new BearRenderer(data, [hoa], block, rate), [noise, noise, null, null], 6);
        Assert.IsTrue(Energy(output[0]) > 2 * Energy(output[1]), $"Left {Energy(output[0])}, right {Energy(output[1])}.");

        // With the head turned to face it, both ears hear about the same
        double half = -45 * Math.PI / 180;
        BearRenderer facing = new(data, [hoa], block, rate) { Pose = new(default, Math.Cos(half), 0, 0, Math.Sin(half)) };
        float[][] faced = Render(facing, [noise, noise, null, null], 6);
        Assert.IsTrue(Energy(faced[0]) < 1.5 * Energy(faced[1]) && Energy(faced[1]) < 1.5 * Energy(faced[0]),
            $"Facing the wave: left {Energy(faced[0])}, right {Energy(faced[1])}.");
    }

    [TestMethod]
    public void SphericalHarmonicsRotationMatchesAFitOfRotatedDirections() {
        foreach (JsonElement test in Fixture("sh_rotation").EnumerateArray()) {
            double[] q = [.. test.GetProperty("quaternion").EnumerateArray().Select(value => value.GetDouble())];
            ShRotation rotation = new(3);
            rotation.Set(Rotation.Of(new(default, q[0], q[1], q[2], q[3])));
            for (int row = 0; row < 16; row++) {
                for (int column = 0; column < 16; column++) {
                    Assert.AreEqual(test.GetProperty("matrix")[row][column].GetDouble(), rotation.Matrix[row, column], 1e-6,
                        $"Row {row}, column {column} for {test.GetProperty("quaternion").GetRawText()}.");
                }
            }
        }
    }

    [TestMethod]
    public void ABedChannelGoesToItsLoudspeakerOnlyDelayedLikeTheDiffusePath() {
        EarLayout layout = Bs2051.Get("0+5+0");
        LoudspeakerRenderer renderer = new(layout, [Speaker(0, "M-110", -110)], block, rate);
        float[] noise = Noise(block * 3, 7);
        float[][] output = Render(renderer, [noise], 3);

        int speaker = layout.IndexOf("M-110");
        for (int channel = 0; channel < output.Length; channel++) {
            if (channel != speaker) {
                Assert.AreEqual(0, Energy(output[channel]), $"{layout.Channels[channel].Name} should be silent.");
            }
        }
        Assert.AreEqual(Decorrelators.CompensationDelay, renderer.Latency);
        for (int i = renderer.Latency; i < output[speaker].Length; i++) {
            Assert.AreEqual(noise[i - renderer.Latency], output[speaker][i], 1e-6f, $"Sample {i}.");
        }
    }

    [TestMethod]
    public void TheLfeGoesToTheSubwooferOrNowhere() {
        DirectSpeakersItem lfe = new(0, new() { SpeakerLabels = ["LFE1"], Polar = new(0, -30), LowPass = 120 });
        float[] noise = Noise(block * 2, 8);
        EarLayout surround = Bs2051.Get("0+5+0");
        float[][] output = Render(new LoudspeakerRenderer(surround, [lfe], block, rate), [noise], 2);
        for (int channel = 0; channel < output.Length; channel++) {
            Assert.AreEqual(surround.Channels[channel].IsLfe, Energy(output[channel]) > 0, surround.Channels[channel].Name);
        }
        float[][] stereo = Render(new LoudspeakerRenderer(Bs2051.Get("0+2+0"), [lfe], block, rate), [noise], 2);
        Assert.AreEqual(0, Energy(stereo[0]) + Energy(stereo[1]), "Stereo has no subwoofer: the LFE is dropped, as the EAR does.");
    }

    [TestMethod]
    public void ADiffuseObjectIsSpreadInTimeAtTheSameLevel() {
        float[] noise = Noise(block * 4, 9);
        float[][] direct = Render(new LoudspeakerRenderer(Bs2051.Get("0+5+0"), [Object(0, 0)], block, rate), [noise], 5);
        float[][] diffuse = Render(new LoudspeakerRenderer(Bs2051.Get("0+5+0"), [Object(0, 0, diffuse: 1)], block, rate), [noise], 5);
        int centre = Bs2051.Get("0+5+0").IndexOf("M+000");

        Assert.AreEqual(Energy(direct[centre]), Energy(diffuse[centre]), .05 * Energy(direct[centre]),
            "The decorrelation filter should pass every frequency at full level.");
        double difference = Energy([.. direct[centre].Zip(diffuse[centre], (a, b) => a - b)]);
        Assert.IsTrue(difference > .5 * Energy(direct[centre]), "The diffuse path should not be a copy of the direct one.");
    }

    [TestMethod]
    public void AnObjectMovesBetweenItsBlocksWithoutASteppedGain() {
        // From the left loudspeaker to the right one and staying there, on a constant signal so the output is the gain itself.
        // Block times fall on render blocks, as gains are only evaluated there.
        double two = 2.0 * block / rate;
        ObjectsItem moving = new(0, [
            new(new() { Position = new(30, 0) }, 0, two),
            new(new() { Position = new(-30, 0) }, two, 2 * two),
            new(new() { Position = new(-30, 0) }, 3 * two, 2 * two) { InterpolationLength = 0 }
        ]);
        LoudspeakerRenderer renderer = new(Bs2051.Get("0+2+0"), [moving], block, rate);
        float[] one = [.. Enumerable.Repeat(1f, block * 8)];
        float[][] output = Render(renderer, [one], 8);

        int latency = renderer.Latency, arrival = latency + 6 * block;
        Assert.AreEqual(1, output[0][latency + 100], 1e-4f, "It starts fully at the left.");
        Assert.AreEqual(0, output[1][latency + 100], 1e-4f);
        Assert.AreEqual(.5f, output[1][latency + 4 * block], .01f, "Half way through the move it is half way.");
        Assert.AreEqual(0, output[0][arrival], 1e-4f, "It ends fully at the right.");
        Assert.AreEqual(1, output[1][arrival], 1e-4f);
        for (int i = latency + 1; i < output[0].Length; i++) {
            Assert.IsTrue(MathF.Abs(output[0][i] - output[0][i - 1]) < 1e-3f, $"The left gain steps at sample {i}.");
            Assert.IsTrue(output[1][i] >= output[1][i - 1] - 1e-6f, $"The right gain goes back at sample {i}.");
        }
    }
}
