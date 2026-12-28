using Cavern.Format;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

/// <summary>
/// Playing the original mix in place of the render, and the waveforms recorded of both.
/// </summary>
[TestClass]
public class ComparisonTests {
    static AdmFixture fixture = null!;

    [ClassInitialize]
    public static void CreateFixture(TestContext _) => fixture = new AdmFixture();

    [ClassCleanup]
    public static void DeleteFixture() => fixture.Dispose();

    const int block = 4096;

    /// <summary>
    /// A stereo original whose left is a constant .25 and whose right is a constant -.5, one second long.
    /// </summary>
    static OriginalTrack ConstantOriginal() {
        float[] samples = new float[AdmFixture.SampleRate * 2];
        for (int i = 0; i < samples.Length; i += 2) {
            samples[i] = .25f;
            samples[i + 1] = -.5f;
        }
        return new OriginalTrack(samples);
    }

    [TestMethod]
    public void TheOriginalPlaysOnTheFrontPairOfTheSameLayout() {
        using AdmRenderer renderer = new(fixture.Path, OutputLayout.Surround51) { Original = ConstantOriginal() };
        float[] target = [];

        OutputLayout layout = renderer.Render(1000, block, ref target);

        Assert.AreEqual(OutputLayout.Surround51, layout, "Switching must not change the layout, or playback would be interrupted.");
        for (int frame = 0; frame < block; frame++) {
            CollectionAssert.AreEqual(new[] { .25f, -.5f, 0, 0, 0, 0 }, target[(frame * 6)..(frame * 6 + 6)]);
        }
    }

    [TestMethod]
    public void TheOriginalIsSilentOutsideItsOwnLength() {
        using AdmRenderer renderer = new(fixture.Path, OutputLayout.Stereo) { Original = ConstantOriginal() };
        float[] target = [];

        renderer.Render(AdmFixture.SampleRate - 100, block, ref target);

        Assert.AreEqual(.25f, target[99 * 2]);
        Assert.AreEqual(0, target[100 * 2], "The original ended one second in.");
        Assert.AreEqual(0, target[^1]);
    }

    [TestMethod]
    public void SwitchingBackContinuesTheRenderWhereTheOriginalWas() {
        const long late = AdmFixture.Length - 8192;
        using AdmRenderer renderer = new(fixture.Path, OutputLayout.Stereo);
        float[] target = [];
        renderer.Render(0, block, ref target);

        renderer.Original = ConstantOriginal();
        renderer.Render(late - block, block, ref target);
        renderer.Original = null;
        renderer.Render(late, block, ref target);

        float left = 0, right = 0;
        for (int frame = 0; frame < block; frame++) {
            left += target[frame * 2] * target[frame * 2];
            right += target[frame * 2 + 1] * target[frame * 2 + 1];
        }
        Assert.IsTrue(right > 10 * left, $"Late in the file the object is on the right, got L={left} R={right}");
    }

    [TestMethod]
    public void SoloPlaysOneChannelOfTheFileUntilItIsReleased() {
        // Early in this file, channel 1 is an object at the front left and channel 2 one at the front right
        using AdmFixture twoObjects = new(true);
        using AdmRenderer renderer = new(twoObjects.Path, OutputLayout.Stereo);
        Assert.AreEqual(2, renderer.SourceChannels);
        float[] target = [];

        // Requests that do not line up with the render blocks, so a part is always rendered ahead
        renderer.Render(4000, 1000, ref target);
        (float left, float right) = Energies(target, 1000);
        Assert.IsTrue(left > 0 && right > left / 2, $"Both objects should play at first, got L={left} R={right}");

        renderer.Solo = [0];
        renderer.Render(5000, 1000, ref target);
        (left, right) = Energies(target, 1000);
        // The left object is a twentieth of the way to the right by now, so a little of it is in the right speaker
        Assert.IsTrue(left > 10 * right, $"Only the left object should play, from the very next frame, got L={left} R={right}");

        renderer.Solo = [1];
        renderer.Render(6000, 1000, ref target);
        (left, right) = Energies(target, 1000);
        Assert.IsTrue(right > 20 * left, $"Only the right object should play, got L={left} R={right}");

        renderer.Solo = [0, 1];
        renderer.Render(7000, 1000, ref target);
        (left, right) = Energies(target, 1000);
        Assert.IsTrue(left > 0 && right > left / 2, $"Both selected objects should play, got L={left} R={right}");

        renderer.Solo = [1];
        renderer.Solo = [];
        renderer.Render(8000, 1000, ref target);
        (left, right) = Energies(target, 1000);
        Assert.IsTrue(left > 0 && right > left / 2, $"Everything should play again, got L={left} R={right}");
        Assert.AreEqual(.5f, ReadHigh(renderer.SourcePeaks, 6144, 0), .01f, "A muted channel still shows in the source waveform.");
    }

    [TestMethod]
    public void MutedChannelsAreSilentEvenWhenSoloed() {
        using AdmFixture twoObjects = new(true);
        using AdmRenderer renderer = new(twoObjects.Path, OutputLayout.Stereo);
        float[] target = [];
        renderer.Render(4000, 1000, ref target);

        renderer.Muted = [1];
        renderer.Render(5000, 1000, ref target);
        (float left, float right) = Energies(target, 1000);
        Assert.IsTrue(left > 10 * right, $"With the right object muted only the left one plays, got L={left} R={right}");

        renderer.Solo = [0, 1];
        renderer.Render(6000, 1000, ref target);
        (left, right) = Energies(target, 1000);
        Assert.IsTrue(left > 10 * right, $"Soloing a muted channel does not make it play, got L={left} R={right}");

        renderer.Muted = [0, 1];
        renderer.Render(7000, 1000, ref target);
        (left, right) = Energies(target, 1000);
        Assert.AreEqual(0, left + right, "Everything is muted.");

        renderer.Muted = [];
        renderer.Solo = [];
        renderer.Render(8000, 1000, ref target);
        (left, right) = Energies(target, 1000);
        Assert.IsTrue(left > 0 && right > left / 2, $"Everything should play again, got L={left} R={right}");
    }

    [TestMethod]
    public void MutingOneSideOfTheOriginalLeavesTheOther() {
        using AdmRenderer renderer = new(fixture.Path, OutputLayout.Stereo) { Original = ConstantOriginal(), Muted = [0] };
        float[] target = [];

        renderer.Render(1000, block, ref target);

        Assert.AreEqual(0, target[0], "The left channel is muted.");
        Assert.AreEqual(-.5f, target[1]);
    }

    [TestMethod]
    public void SoloPlaysOneSideOfTheOriginal() {
        using AdmRenderer renderer = new(fixture.Path, OutputLayout.Stereo) { Original = ConstantOriginal(), Solo = [1] };
        float[] target = [];

        renderer.Render(1000, block, ref target);

        Assert.AreEqual(0, target[0], "The left channel is not the one playing.");
        Assert.AreEqual(-.5f, target[1]);
    }

    static (float left, float right) Energies(float[] stereo, int frames) {
        float left = 0, right = 0;
        for (int frame = 0; frame < frames; frame++) {
            left += stereo[frame * 2] * stereo[frame * 2];
            right += stereo[frame * 2 + 1] * stereo[frame * 2 + 1];
        }
        return (left, right);
    }

    static float ReadHigh(PeakHistory peaks, long sample, int channel) => Read(peaks, sample, 1).high[channel];

    [TestMethod]
    public void WaveformsFollowWhatIsPlayed() {
        using AdmRenderer renderer = new(fixture.Path, OutputLayout.Stereo);
        float[] target = [];
        const long start = 8 * PeakHistory.BucketSize;
        renderer.Render(start, block, ref target);

        (float[] low, float[] high) = Read(renderer.SourcePeaks, start, 4);
        Assert.AreEqual(1, renderer.SourcePeaks.Channels, "The fixture has one object channel.");
        Assert.AreEqual(.5f, high[0], .01f, "The source is a tone of half scale.");
        Assert.AreEqual(-.5f, low[0], .01f);

        (_, high) = Read(renderer.OutputPeaks, start, 4);
        Assert.IsTrue(high[0] > 3 * high[1], $"Early in the file the object is mostly in the left output, got L={high[0]} R={high[1]}");

        renderer.Original = ConstantOriginal();
        renderer.Render(start, block, ref target);
        (low, high) = Read(renderer.SourcePeaks, start, 4);
        Assert.AreEqual(2, renderer.SourcePeaks.Channels, "While the original plays, the source is its stereo pair.");
        Assert.AreEqual(.25f, high[0]);
        Assert.AreEqual(-.5f, low[1]);
        (low, high) = Read(renderer.OutputPeaks, start, 4);
        Assert.AreEqual(.25f, high[0], "The output waveform now shows the original.");
        Assert.AreEqual(-.5f, low[1]);
    }

    [TestMethod]
    public void WaveformBucketsMergePartialWritesAndForgetOldPositions() {
        PeakHistory peaks = new(1, 8);
        float[] low = new float[3], high = new float[3];

        // Two writes that meet in the middle of bucket 1
        peaks.Add(PeakHistory.BucketSize, [.1f, .2f]);
        peaks.Add(PeakHistory.BucketSize + 2, [-.3f, .05f]);
        peaks.Read(0, low, high);
        Assert.IsTrue(float.IsNaN(high[0]), "Nothing was played in bucket 0.");
        Assert.AreEqual(.2f, high[1]);
        Assert.AreEqual(-.3f, low[1]);
        Assert.IsTrue(float.IsNaN(high[2]));

        // Far later audio reuses the storage of bucket 1, which must then read as missing rather than as that audio
        peaks.Add(9L * PeakHistory.BucketSize, [.9f]);
        peaks.Read(0, low, high);
        Assert.IsTrue(float.IsNaN(high[1]));
    }

    [TestMethod, Timeout(60000)]
    public void MpvDecodesAnOriginalToTheFilesSampleRate() {
        string? mpv = MpvPlayer.FindExecutable();
        if (mpv == null) {
            Assert.Inconclusive("mpv-cavern is not built. Run legacy/scripts/build-mpv.sh first.");
        }

        // One second at 44.1 kHz: a tone on the left, silence on the right
        const int rate = 44100;
        float[] source = new float[rate * 2];
        for (int i = 0; i < rate; i++) {
            source[i * 2] = .5f * MathF.Sin(2 * MathF.PI * 440 * i / rate);
        }
        string path = Path.Combine(Path.GetTempPath(), $"admbw64-player-original-test-{Guid.NewGuid():N}.wav");
        try {
            RIFFWaveWriter.Write(path, source, 2, rate, BitDepth.Int16);

            OriginalTrack track = OriginalTrack.Decode(mpv, path, AdmFixture.SampleRate);

            Assert.AreEqual(AdmFixture.SampleRate, track.Length, 64, "One second, resampled to the file's rate.");
            ReadOnlySpan<float> stereo = track.Slice(0, (int)track.Length, out _);
            float left = 0, right = 0;
            for (int i = 0; i < stereo.Length; i += 2) {
                left += stereo[i] * stereo[i];
                right += stereo[i + 1] * stereo[i + 1];
            }
            Assert.AreEqual(.125f * AdmFixture.SampleRate, left, .01f * AdmFixture.SampleRate, "A half-scale tone keeps its level.");
            Assert.IsTrue(right < left / 1000, "The channels must not be mixed together.");
        } finally {
            File.Delete(path);
        }
    }

    static (float[] low, float[] high) Read(PeakHistory peaks, long startSample, int buckets) {
        float[] low = new float[buckets * peaks.Channels], high = new float[buckets * peaks.Channels];
        peaks.Read(startSample / PeakHistory.BucketSize, low, high);
        return (low, high);
    }
}
