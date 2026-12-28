using Cavern.Format;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

/// <summary>
/// Runs the real mpv-cavern build against the render server, capturing what would reach the device.
/// Inconclusive until legacy/scripts/build-mpv.sh has produced the binary.
/// </summary>
[TestClass]
public class MpvPlaybackTests {
    static AdmFixture fixture = null!;

    [ClassInitialize]
    public static void CreateFixture(TestContext _) => fixture = new AdmFixture();

    [ClassCleanup]
    public static void DeleteFixture() => fixture.Dispose();

    [TestMethod, Timeout(60000)]
    public void MpvPlaysTheWholeFileRenderedToTheLayout() {
        (float[] samples, int channels) = Capture(OutputLayout.Surround51);

        Assert.AreEqual(6, channels);
        int frames = samples.Length / channels;
        Assert.AreEqual(AdmFixture.Length, frames, 2048, "The capture should be as long as the file.");
        Assert.IsTrue(Energy(samples, 0, channels, 4096, 8192) > 10 * Energy(samples, 1, channels, 4096, 8192),
            "The object starts at the front left.");
        Assert.IsTrue(Energy(samples, 1, channels, frames - 8192, frames - 4096) > 10 * Energy(samples, 0, channels, frames - 8192, frames - 4096),
            "The object ends at the front right.");
    }

    [TestMethod, Timeout(60000)]
    public void StartingMidFileRendersThatPartOfTheFile() {
        (float[] samples, int channels) = Capture(OutputLayout.Stereo, "--start=1.5");

        int frames = samples.Length / channels;
        Assert.AreEqual(AdmFixture.Length - AdmFixture.SampleRate * 3 / 2, frames, 2048, "Only the last half second should be captured.");
        Assert.IsTrue(Energy(samples, 1, channels, 0, 8192) > 2 * Energy(samples, 0, channels, 0, 8192),
            "Three quarters in, the object is already on the right.");
    }

    /// <summary>
    /// Play the fixture to the end with mpv writing its audio output to a file, and return that audio.
    /// </summary>
    static (float[] samples, int channels) Capture(OutputLayout layout, params string[] mpvArguments) {
        string? mpv = MpvPlayer.FindExecutable();
        if (mpv == null) {
            Assert.Inconclusive("mpv-cavern is not built. Run legacy/scripts/build-mpv.sh first.");
        }

        string capture = Path.Combine(Path.GetTempPath(), $"admbw64-player-capture-{Guid.NewGuid():N}.wav");
        try {
            List<string> warnings = [];
            using (AdmRenderer renderer = new(fixture.Path, layout))
            using (RenderPipeServer server = new() { Renderer = renderer }) {
                using ManualResetEventSlim ended = new();
                using (MpvPlayer player = new(mpv, server.Endpoint, [
                    "--ao=pcm", "--ao-pcm-file=" + capture, "--audio-format=float", .. mpvArguments])) {
                    player.Warned += warnings.Add;
                    player.FileEnded += _ => ended.Set();
                    player.Exited += ended.Set;
                    player.Command("loadfile", fixture.Path);
                    Assert.IsTrue(ended.Wait(30000), "mpv did not finish the file. " + string.Join(" | ", warnings));
                } // Quitting mpv finalizes the capture
            }

            Assert.IsTrue(File.Exists(capture), "mpv played nothing. " + string.Join(" | ", warnings));
            using AudioReader reader = AudioReader.Open(capture);
            reader.ReadHeader();
            float[] samples = new float[reader.Length * reader.ChannelCount];
            reader.ReadBlock(samples, 0, samples.LongLength);
            return (samples, reader.ChannelCount);
        } finally {
            File.Delete(capture);
        }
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
