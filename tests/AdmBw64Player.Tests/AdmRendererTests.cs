using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

[TestClass]
public class AdmRendererTests {
    static AdmFixture fixture = null!;

    [ClassInitialize]
    public static void CreateFixture(TestContext _) => fixture = new AdmFixture();

    [ClassCleanup]
    public static void DeleteFixture() => fixture.Dispose();

    /// <summary>
    /// Frames near the start of the file, where the object sits at the front left.
    /// </summary>
    const long early = 4096;

    /// <summary>
    /// Frames near the end of the file, where the object has reached the front right.
    /// </summary>
    const long late = AdmFixture.Length - 8192;

    const int block = 4096;

    [TestMethod]
    public void ObjectMetadataPlacesTheSoundBetweenTheSpeakers() {
        using AdmRenderer renderer = new(fixture.Path, OutputLayout.Stereo);
        Assert.IsTrue(renderer.HasObjects);

        float[] left = Energies(renderer, early, block), right = Energies(renderer, late, block);

        Assert.IsTrue(left[0] > 10 * left[1], $"Object at the left rendered as L={left[0]} R={left[1]}");
        Assert.IsTrue(right[1] > 10 * right[0], $"Object at the right rendered as L={right[0]} R={right[1]}");
    }

    [TestMethod]
    public void JumpingToAPositionRendersWhatPlayingThroughRenders() {
        const long position = AdmFixture.Length / 2;
        float[] jumped = [], played = [];
        using (AdmRenderer renderer = new(fixture.Path, OutputLayout.Stereo)) {
            renderer.Render(position, block, ref jumped);
        }
        using (AdmRenderer renderer = new(fixture.Path, OutputLayout.Stereo)) {
            for (long start = 0; start < position; start += 1000) {
                renderer.Render(start, 1000, ref played); // Request sizes unrelated to the render block size
            }
            renderer.Render(position, block, ref played);
        }

        // The limiter and smoothing filters carry state, so the first frames after a jump may differ slightly
        for (int i = block; i < block * 2; i++) {
            Assert.AreEqual(played[i], jumped[i], .01f, $"Sample {i} differs after a jump.");
        }
    }

    [TestMethod]
    public void RequestsPastTheEndAreSilentAndOverlapsKeepTheirAudio() {
        using AdmRenderer renderer = new(fixture.Path, OutputLayout.Stereo);
        float[] target = [];

        renderer.Render(AdmFixture.Length - 100, block, ref target);
        Assert.IsTrue(Energy(target, 1, 2, 0, 100) > 0, "The last frames of the file are missing.");
        Assert.AreEqual(0, Energy(target, 0, 2, 100, block) + Energy(target, 1, 2, 100, block));

        renderer.Render(AdmFixture.Length + 5000, block, ref target);
        Assert.AreEqual(0, Energy(target, 0, 2, 0, block) + Energy(target, 1, 2, 0, block));
    }

    [TestMethod]
    public void SwitchingLayoutMidFileChangesTheRenderedChannels() {
        using AdmRenderer renderer = new(fixture.Path, OutputLayout.Stereo);
        float[] target = [];
        renderer.Render(0, block, ref target);

        renderer.Apply(OutputLayout.Surround51);
        OutputLayout layout = renderer.Render(block, block, ref target);

        Assert.AreEqual(OutputLayout.Surround51, layout);
        float[] energies = [.. Enumerable.Range(0, 6).Select(channel => Energy(target, channel, 6, 0, block))];
        Assert.IsTrue(energies[0] > 10 * energies[1], "The object should still be at the front left.");
        Assert.AreEqual(0, energies[4] + energies[5], "A front object leaked into the surrounds.");
    }

    [TestMethod]
    public void BinauralReachesBothEarsWhereStereoFeedsOneSpeaker() {
        using AdmRenderer renderer = new(fixture.Path, OutputLayout.BinauralHeadphones, BearFile.Required);
        Assert.AreEqual(OutputLayout.BinauralHeadphones, renderer.Layout);

        float[] ears = Energies(renderer, early, block);

        Assert.IsTrue(ears[0] > ears[1], $"The left ear should be louder: L={ears[0]} R={ears[1]}");
        Assert.IsTrue(ears[1] > ears[0] / 100, $"A virtualized source must reach the far ear: L={ears[0]} R={ears[1]}");
    }

    static float[] Energies(AdmRenderer renderer, long start, int frames) {
        float[] target = [];
        int channels = renderer.Render(start, frames, ref target).ChannelCount;
        return [.. Enumerable.Range(0, channels).Select(channel => Energy(target, channel, channels, 0, frames))];
    }

    static float Energy(float[] interleaved, int channel, int channels, int fromFrame, int toFrame) {
        float sum = 0;
        for (int frame = fromFrame; frame < toFrame; frame++) {
            float sample = interleaved[frame * channels + channel];
            sum += sample * sample;
        }
        return sum;
    }
}
