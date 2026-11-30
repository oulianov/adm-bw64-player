using System.Diagnostics;
using AdmBw64Player.Dodo;
using AdmBw64Player.Ear;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

/// <summary>
/// The Dodo headphone renderer, with the configuration files of the local folder that a clean clone does not have.
/// </summary>
[TestClass]
public class DodoTests {
    const int rate = 48000, block = 1024;

    static DodoData? data;

    [ClassInitialize]
    public static void LoadData(TestContext _) {
        for (DirectoryInfo? folder = new(AppContext.BaseDirectory); folder != null; folder = folder.Parent) {
            string candidate = Path.Combine(folder.FullName, "local", "filters");
            if (File.Exists(Path.Combine(candidate, DodoData.FileName))) {
                data = DodoData.Load(candidate);
                return;
            }
        }
    }

    static DodoData Data {
        get {
            if (data == null) {
                Assert.Inconclusive("The Dodo filters are not in local/filters.");
            }
            return data!;
        }
    }

    static ObjectsItem Object(int channel, double x, double y, double z, double gain = 1, double size = 0) => new(channel,
        [new ObjectsBlock(new ObjectsTypeMetadata { Cartesian = true, CartesianPosition = new(x, y, z), Gain = gain, Width = size, Height = size, Depth = size })]);

    static DirectSpeakersItem Lfe(int channel) => new(channel, new DirectSpeakersTypeMetadata { SpeakerLabels = ["LFE1"], LowPass = 120 });

    /// <summary>
    /// Render whole blocks covering <paramref name="frames"/> frames from a position, without resetting first.
    /// </summary>
    static float[][] Render(DodoRenderer renderer, float[]?[] input, int frames, long start = 0) {
        int blocks = (frames + block - 1) / block;
        float[][] result = [new float[blocks * block], new float[blocks * block]], output = [new float[block], new float[block]];
        float[]?[] slice = new float[]?[input.Length];
        for (int b = 0; b < blocks; b++) {
            for (int channel = 0; channel < input.Length; channel++) {
                if (input[channel] is float[] samples) {
                    slice[channel] = new float[block];
                    long from = start + (long)b * block;
                    if (from < samples.Length) {
                        Array.Copy(samples, from, slice[channel]!, 0, Math.Min(block, samples.Length - from));
                    }
                } else {
                    slice[channel] = null;
                }
            }
            renderer.Process(slice, start + (long)b * block, output);
            Array.Copy(output[0], 0, result[0], b * block, block);
            Array.Copy(output[1], 0, result[1], b * block, block);
        }
        return result;
    }

    static float[] Tone(double frequency, int frames, double amplitude = 1) {
        float[] result = new float[frames];
        for (int i = 0; i < frames; i++) {
            result[i] = (float)(amplitude * Math.Sin(2 * Math.PI * frequency * i / rate));
        }
        return result;
    }

    static float[] Noise(int frames, int seed, double amplitude = 1, int from = 0, int until = int.MaxValue) {
        Random random = new(seed);
        float[] result = new float[frames];
        for (int i = from; i < Math.Min(frames, until); i++) {
            result[i] = (float)(amplitude * (random.NextDouble() * 2 - 1));
        }
        return result;
    }

    static double Rms(float[] samples, int from, int until) {
        double sum = 0;
        for (int i = from; i < until; i++) {
            sum += (double)samples[i] * samples[i];
        }
        return Math.Sqrt(sum / (until - from));
    }

    static double Decibels(double ratio) => 20 * Math.Log10(ratio);

    [TestMethod]
    public void AnalysisThenSynthesisGivesTheSignalBackAtTheStatedLatency() {
        FilterbankTables tables = new(Data);
        FilterbankAnalysis analysis = new(tables);
        FilterbankSynthesis synthesis = new(tables);
        float[] input = Noise(64 * 200, 1), output = new float[input.Length], bands = new float[DodoData.Bands * 2];
        for (int at = 0; at < input.Length; at += 64) {
            analysis.Process(input.AsSpan(at, 64), bands);
            synthesis.Process(bands, output.AsSpan(at, 64));
        }

        double error = 0;
        for (int i = 0; i < input.Length - FilterbankTables.Latency; i++) {
            error = Math.Max(error, Math.Abs(output[i + FilterbankTables.Latency] - input[i]));
        }
        Assert.IsTrue(error < .01, $"The filterbank changes the signal by up to {error}.");
    }

    [TestMethod]
    public void AnImpulseComesOutAfterTheLatency() {
        DodoRenderer renderer = new(Data, [Object(0, 0, 1, 0)], [BinauralRenderMode.Off], block, rate);
        float[] impulse = new float[block * 4];
        impulse[100] = 1;
        float[][] output = Render(renderer, [impulse], impulse.Length);
        int peak = Array.IndexOf(output[0], output[0].Max());
        Assert.AreEqual(100 + renderer.Latency, peak);
    }

    [TestMethod]
    public void ALowToneIsEquallyLoudInBothEarsFromAnyDirection() {
        const int frames = rate * 2;
        float[] tone = Tone(60, frames);
        double reference = Rms(tone, rate, frames);
        foreach ((double x, double y, double z) in new[] { (0.0, 1.0, 0.0), (-1.0, 0.0, 0.0), (1.0, -1.0, 0.0), (-.5, .5, 1.0) }) {
            DodoRenderer renderer = new(Data, [Object(0, x, y, z)], [BinauralRenderMode.Mid], block, rate);
            float[][] output = Render(renderer, [tone], frames);
            double left = Rms(output[0], rate, frames), right = Rms(output[1], rate, frames);
            Assert.IsTrue(Math.Abs(Decibels(left / right)) < 1.5, $"Ears differ by {Decibels(left / right):F2} dB at ({x}, {y}, {z}).");
            // A single source is 3 dB down in each ear, like a sound panned to the centre, and the room takes
            // some more of a steady low tone, as it does in the original (about 2.5 dB at this distance)
            double level = Decibels(left / reference);
            Assert.IsTrue(level is > -7 and < -1, $"The level is {level:F2} dB at ({x}, {y}, {z}).");
        }
    }

    [TestMethod]
    public void ASourceAtTheLeftIsLouderAndEarlierInTheLeftEar() {
        const int frames = rate;
        // Noise below 1.5 kHz, where the time difference between the ears is rendered
        float[] noise = Noise(frames, 2);
        double state = 0;
        for (int i = 0; i < frames; i++) {
            noise[i] = (float)(state += (noise[i] - state) * .1);
        }
        DodoRenderer renderer = new(Data, [Object(0, -1, 0, 0)], [BinauralRenderMode.Near], block, rate);
        float[][] output = Render(renderer, [noise], frames);
        Assert.IsTrue(Rms(output[0], 4096, frames) > Rms(output[1], 4096, frames) * 1.1);

        // The lag of the right ear behind the left one that makes them most alike
        int best = 0;
        double bestSum = double.MinValue;
        for (int lag = -60; lag <= 60; lag++) {
            double sum = 0;
            for (int i = 4096; i < frames - 100; i++) {
                sum += output[0][i] * output[1][i + lag];
            }
            if (sum > bestSum) {
                (best, bestSum) = (lag, sum);
            }
        }
        Assert.IsTrue(best is >= 10 and <= 45, $"The right ear lags by {best} samples.");
    }

    /// <summary>
    /// How much of a noise burst's energy comes out after the burst has ended, as a share of what came out during it.
    /// </summary>
    static double TailShare(BinauralRenderMode mode) {
        const int burst = 8192, frames = rate;
        DodoRenderer renderer = new(Data, [Object(0, -.5, 1, 0)], [mode], block, rate);
        float[][] output = Render(renderer, [Noise(frames, 3, 1, 0, burst)], frames);
        int end = burst + renderer.Latency + 2048;
        double tail = Rms(output[0], end, frames) * Math.Sqrt(frames - end), direct = Rms(output[0], 0, end) * Math.Sqrt(end);
        return tail / direct;
    }

    [TestMethod]
    public void NearHasLessReverbTailThanFar() {
        double near = TailShare(BinauralRenderMode.Near), mid = TailShare(BinauralRenderMode.Mid), far = TailShare(BinauralRenderMode.Far);
        Assert.IsTrue(far > 1e-3, $"Far has no tail ({far}).");
        Assert.IsTrue(near < mid && mid < far, $"Tails: near {near}, mid {mid}, far {far}.");
    }

    [TestMethod]
    public void OffIsAPlainPanWithoutTail() {
        Assert.AreEqual(0, TailShare(BinauralRenderMode.Off), 1e-4);

        const int frames = rate / 2;
        float[] noise = Noise(frames, 4);
        DodoRenderer renderer = new(Data, [Object(0, -1, 1, 0)], [BinauralRenderMode.Off], block, rate);
        float[][] output = Render(renderer, [noise], frames);
        // All the way to the left: the left ear has the input, delayed, and the right ear nothing
        double error = 0;
        for (int i = 0; i < frames - renderer.Latency; i++) {
            error = Math.Max(error, Math.Abs(output[0][i + renderer.Latency] - noise[i]));
        }
        Assert.IsTrue(error < .01, $"The left ear differs from the input by {error}.");
        Assert.IsTrue(Rms(output[1], 0, frames) < 1e-3);

        renderer = new(Data, [Object(0, 0, 1, 0)], [BinauralRenderMode.Off], block, rate);
        output = Render(renderer, [noise], frames);
        Assert.AreEqual(Math.Sqrt(.5), Rms(output[0], 4096, frames) / Rms(noise, 4096 - renderer.Latency, frames - renderer.Latency), .01);
        Assert.AreEqual(Rms(output[0], 4096, frames), Rms(output[1], 4096, frames), 1e-4);
    }

    [TestMethod]
    public void TheLfeIsEqualInBothEarsAndOnlyLow() {
        const int frames = rate;
        // The mode asked for is ignored: the LFE is never virtualized
        DodoRenderer renderer = new(Data, [Lfe(0)], [BinauralRenderMode.Far], block, rate);
        float[][] low = Render(renderer, [Tone(40, frames)], frames);
        renderer.Reset();
        float[][] high = Render(renderer, [Tone(1000, frames)], frames);
        for (int i = 0; i < frames; i++) {
            Assert.AreEqual(low[0][i], low[1][i]);
        }
        double lowLevel = Rms(low[0], rate / 2, frames), highLevel = Rms(high[0], rate / 2, frames);
        Assert.IsTrue(lowLevel > .5, $"40 Hz comes out at {lowLevel}.");
        Assert.IsTrue(highLevel < lowLevel / 100, $"1 kHz comes out at {highLevel}, 40 Hz at {lowLevel}.");
    }

    [TestMethod]
    public void RenderingAfterResetMatchesPlayingThrough() {
        // Silence, then noise: by the time the noise starts, nothing of what came before is left
        const int frames = block * 40, start = block * 20;
        float[] noise = Noise(frames, 5, 1, start + 300);
        ObjectsItem moving = new(0, [
            new ObjectsBlock(new ObjectsTypeMetadata { Cartesian = true, CartesianPosition = new(-1, 1, 0) }, 0, .4),
            new ObjectsBlock(new ObjectsTypeMetadata { Cartesian = true, CartesianPosition = new(1, 0, .5), Gain = .5 }, .4, 2),
        ]);
        DodoRenderer renderer = new(Data, [moving], [BinauralRenderMode.Far], block, rate);
        float[][] through = Render(renderer, [noise], frames);
        renderer.Reset();
        float[][] jumped = Render(renderer, [noise], frames - start, start);
        for (int ear = 0; ear < 2; ear++) {
            // The first block differs: playing through, it is still moving to its gains
            for (int i = block; i < frames - start; i++) {
                Assert.AreEqual(through[ear][start + i], jumped[ear][i], 1e-5, $"Ear {ear}, frame {i}.");
            }
        }
        Assert.IsTrue(Rms(jumped[0], block, frames - start) > .01);
    }

    [TestMethod]
    public void AMutedChannelIsTheSameAsSilence() {
        const int frames = block * 8;
        RenderItem[] items = [Object(0, -1, 1, 0), Object(1, 1, 1, 0)];
        BinauralRenderMode[] modes = [BinauralRenderMode.Mid, BinauralRenderMode.Mid];
        float[] noise = Noise(frames, 6);
        float[][] muted = Render(new DodoRenderer(Data, items, modes, block, rate), [noise, null], frames);
        float[][] silent = Render(new DodoRenderer(Data, items, modes, block, rate), [noise, new float[frames]], frames);
        CollectionAssert.AreEqual(silent[0], muted[0]);
        CollectionAssert.AreEqual(silent[1], muted[1]);

        // Muting in the middle lets what is inside the filters ring out as silence would
        float[] half = Noise(frames, 7, 1, 0, block * 3);
        DodoRenderer renderer = new(Data, items, modes, block, rate);
        float[][] first = Render(renderer, [noise, half], block * 3);
        float[][] rest = Render(renderer, [noise, null], frames - block * 3, block * 3);
        silent = Render(new DodoRenderer(Data, items, modes, block, rate), [noise, half], frames);
        for (int i = 0; i < frames - block * 3; i++) {
            Assert.AreEqual(silent[0][block * 3 + i], rest[0][i], 1e-6);
        }
        Assert.AreEqual(silent[0][block], first[0][block]);
    }

    [TestMethod]
    public void LoudNoiseOnManyChannelsStaysFiniteAndBounded() {
        const int channels = 14, frames = rate * 2;
        RenderItem[] items = new RenderItem[channels];
        BinauralRenderMode[] modes = new BinauralRenderMode[channels];
        float[]?[] input = new float[]?[channels];
        for (int channel = 0; channel < channels; channel++) {
            double angle = 2 * Math.PI * channel / channels;
            items[channel] = channel == 3 ? Lfe(channel) : Object(channel, Math.Sin(angle), Math.Cos(angle), channel % 3 * .5);
            modes[channel] = (BinauralRenderMode)(channel % 4);
            input[channel] = Noise(frames, 10 + channel, 4);
        }
        float[][] output = Render(new DodoRenderer(Data, items, modes, block, rate), input, frames);
        foreach (float[] ear in output) {
            Assert.IsTrue(ear.All(float.IsFinite));
            // The limiter and the clip after it keep whatever comes in within full scale, without silencing it
            Assert.IsTrue(ear.Max(MathF.Abs) <= 1, $"The output reaches {ear.Max(MathF.Abs)}.");
            Assert.IsTrue(Rms(ear, rate, frames) > .2);
        }
    }

    [TestMethod]
    public void TheLimiterTurnsLoudPassagesDownSmoothlyInsteadOfClippingThem() {
        // Four sources playing the same full-scale tone add up to well over full scale in each ear.
        // Flat tops would show as many samples stuck at full scale.
        RenderItem[] items = [.. Enumerable.Range(0, 4).Select(channel => Object(channel, 0, 1, 0))];
        BinauralRenderMode[] modes = [.. Enumerable.Repeat(BinauralRenderMode.Off, 4)];
        float[] tone = Tone(1000, rate);
        float[][] output = Render(new DodoRenderer(Data, items, modes, block, rate), [tone, tone, tone, tone], rate);
        float[] settled = output[0][(rate / 2)..];
        Assert.IsTrue(settled.Max(MathF.Abs) is > .95f and <= 1, $"The limited tone peaks at {settled.Max(MathF.Abs)}.");
        // A tone held at full scale is near it only around its crests; clipped, it would sit there most of the time
        Assert.IsTrue(settled.Count(sample => MathF.Abs(sample) > .999f) < settled.Length / 10, "The tone is clipped, not limited.");

        // And it leaves alone what is below full scale, apart from the delay
        float[][] quiet = Render(new DodoRenderer(Data, [Object(0, 0, 1, 0)], [BinauralRenderMode.Off], block, rate), [Tone(1000, rate, .5)], rate);
        Assert.AreEqual(.5 * Math.Sqrt(.5), quiet[0][(rate / 2)..].Max(MathF.Abs), .01);
    }

    [TestMethod]
    public void AnInputAboveFullScaleIsClippedOnTheWayIn() {
        // As in the original, which takes inputs no louder than full scale
        float[][] output = Render(new DodoRenderer(Data, [Object(0, 0, 1, 0)], [BinauralRenderMode.Off], block, rate), [Tone(1000, rate, 4)], rate);
        Assert.AreEqual(Math.Sqrt(.5), output[0][(rate / 2)..].Max(MathF.Abs), .01);
    }

    [TestMethod]
    public void TheLimiterFollowsTheOriginalsGainLaw() {
        // A tone at 2.83 times full scale in both ears, as a centred source at four times full scale gives
        DodoLimiter limiter = new(Data.Limiter);
        float[] left = Tone(1000, rate, 2.83), right = Tone(1000, rate, 2.83);
        limiter.Process(left, right);
        // It never lets a sample past full scale, and uses all of it once it has settled
        Assert.IsTrue(left.Max(MathF.Abs) <= 1.0001f, $"Peak {left.Max(MathF.Abs)}.");
        Assert.AreEqual(1, left[(rate / 2)..].Max(MathF.Abs), .01, "A steady tone should be held at full scale.");
        // After the tone the gain comes back: a quiet tone a second later passes unchanged
        float[] silenceLeft = new float[rate], silenceRight = new float[rate];
        limiter.Process(silenceLeft, silenceRight);
        float[] quietLeft = Tone(1000, rate / 10 / 32 * 32, .5), quietRight = Tone(1000, rate / 10 / 32 * 32, .5);
        limiter.Process(quietLeft, quietRight);
        Assert.AreEqual(.5, quietLeft.Max(MathF.Abs), .005);
    }

    /// <summary>
    /// Against renders of the original engine, made on this machine with the harness in local/dodo/work: an impulse
    /// on one object over a silent 7.1.2 bed, in blocks of 512, at the start or after four blocks. Objects with a size
    /// are partly decorrelated.
    /// </summary>
    [DataTestMethod]
    [DataRow("front_near", 0.0, 1.0, 0.0, 0.0, BinauralRenderMode.Near, 0)]
    [DataRow("left_mid", -1.0, 0.0, 0.0, 0.0, BinauralRenderMode.Mid, 0)]
    [DataRow("tl_far", -1.0, 1.0, 1.0, 0.0, BinauralRenderMode.Far, 0)]
    [DataRow("sz_front_m2_s0.5", 0.0, 1.0, 0.0, 0.5, BinauralRenderMode.Mid, 2048)]
    [DataRow("sz_fl_m3_s1", -0.5, 1.0, 0.0, 1.0, BinauralRenderMode.Far, 2048)]
    [DataRow("sz_upleft_m0_s0.25", -1.0, 0.0, 1.0, 0.25, BinauralRenderMode.Off, 2048)]
    public void AnImpulseComesOutAsFromTheOriginal(string capture, double x, double y, double z, double size, BinauralRenderMode mode, int at) {
        const int bed = 10;
        List<RenderItem> items = [];
        BinauralRenderMode[] modes = new BinauralRenderMode[bed + 1];
        for (int channel = 0; channel < bed; channel++) {
            items.Add(channel == 3 ? Lfe(channel) : Object(channel, 0, 1, 0));
            modes[channel] = channel == 3 ? BinauralRenderMode.Off : BinauralRenderMode.Mid;
        }
        items.Add(Object(bed, x, y, z, size: size));
        modes[bed] = mode;
        CompareImpulse(capture, items, modes, bed, at);
    }

    /// <summary>
    /// A channel of a 7.1.2 bed written as BS.2051 loudspeakers with polar positions, as ADM files and the common
    /// definitions have it, comes out of the loudspeaker of the original it names: the side surrounds at 90 degrees
    /// from the side ones, though the ADM's conversion to Cartesian puts them nearer the rear ones.
    /// </summary>
    [DataTestMethod]
    [DataRow("bed_lss", 4)]
    [DataRow("bed_rss", 5)]
    [DataRow("bed_lrs", 6)]
    [DataRow("bed_lts", 8)]
    public void ABedChannelComesOutAsFromTheOriginalsLoudspeaker(string capture, int fed) {
        (string Label, double Azimuth, double Elevation)[] bed = [("M+030", 30, 0), ("M-030", -30, 0), ("M+000", 0, 0), ("LFE", 0, -30),
            ("M+090", 90, 0), ("M-090", -90, 0), ("M+135", 135, 0), ("M-135", -135, 0), ("U+090", 90, 30), ("U-090", -90, 30)];
        List<RenderItem> items = [.. bed.Select((speaker, channel) => new DirectSpeakersItem(channel, new DirectSpeakersTypeMetadata {
            SpeakerLabels = ["urn:itu:bs:2051:0:speaker:" + speaker.Label], Polar = new(speaker.Azimuth, speaker.Elevation),
            LowPass = speaker.Label == "LFE" ? 120 : null })), Object(bed.Length, 0, 1, 0)];
        BinauralRenderMode[] modes = [.. bed.Select(speaker => speaker.Label == "LFE" ? BinauralRenderMode.Off : BinauralRenderMode.Mid), BinauralRenderMode.Mid];
        CompareImpulse(capture, items, modes, fed, 0);
    }

    /// <summary>
    /// Render an impulse of 0.5 on channel <paramref name="fed"/> at sample <paramref name="at"/>, in blocks of 512 as the
    /// harness does, and check it against the original's capture.
    /// </summary>
    static void CompareImpulse(string capture, List<RenderItem> items, BinauralRenderMode[] modes, int fed, int at) {
        DodoData tables = Data;
        string? path = null;
        for (DirectoryInfo? folder = new(AppContext.BaseDirectory); folder != null && path == null; folder = folder.Parent) {
            string candidate = Path.Combine(folder.FullName, "local", "dodo", "reference", capture + ".f32");
            path = File.Exists(candidate) ? candidate : null;
        }
        if (path == null) {
            Assert.Inconclusive($"No capture of the original for {capture} in local/dodo/reference.");
        }
        byte[] bytes = File.ReadAllBytes(path!);
        float[] reference = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, reference, 0, bytes.Length);

        const int frame = 512;
        DodoRenderer renderer = new(tables, items, modes, frame, rate);
        float[]?[] input = new float[]?[modes.Length];
        float[][] output = [new float[frame], new float[frame]];
        double difference = 0, power = 0;
        for (int b = 0; b < reference.Length / 2 / frame; b++) {
            input[fed] = new float[frame];
            input[fed]![at % frame] = b == at / frame ? .5f : 0;
            renderer.Process(input, (long)b * frame, output);
            for (int i = 0; i < frame; i++) {
                for (int ear = 0; ear < 2; ear++) {
                    double expected = reference[(b * frame + i) * 2 + ear];
                    difference += (expected - output[ear][i]) * (expected - output[ear][i]);
                    power += expected * expected;
                }
            }
        }
        Assert.IsTrue(power > 0, "The capture is silent.");
        // 60 dB down: bands that leak into each other, which per-band head filters stop cancelling, show up as some 30 dB
        Assert.IsTrue(difference < power / 1e6, $"The render is {Decibels(Math.Sqrt(difference / power)):F1} dB away from the original's.");
    }

    [TestMethod]
    public void FourteenChannelsRenderFasterThanRealTime() {
        const int channels = 14, seconds = 20;
        RenderItem[] items = new RenderItem[channels];
        BinauralRenderMode[] modes = new BinauralRenderMode[channels];
        float[][] input = new float[channels][];
        for (int channel = 0; channel < channels; channel++) {
            double angle = 2 * Math.PI * channel / channels;
            items[channel] = Object(channel, Math.Sin(angle), Math.Cos(angle), 0);
            modes[channel] = BinauralRenderMode.Far;
            input[channel] = Noise(block, 30 + channel, .1);
        }
        DodoRenderer renderer = new(Data, items, modes, block, rate);
        float[][] output = [new float[block], new float[block]];
        renderer.Process(input, 0, output);

        Stopwatch watch = new();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        watch.Start();
        for (int b = 1; b < seconds * rate / block; b++) {
            renderer.Process(input, (long)b * block, output);
        }
        watch.Stop();
        Assert.AreEqual(0, GC.GetAllocatedBytesForCurrentThread() - allocated, "Process allocates.");
        Console.WriteLine($"{seconds} s of {channels} channels rendered in {watch.Elapsed.TotalSeconds:F2} s.");
        Assert.IsTrue(watch.Elapsed.TotalSeconds < seconds / 4.0, $"{seconds} s took {watch.Elapsed.TotalSeconds:F1} s.");
    }

    [TestMethod]
    public void BlockSizesAndSampleRatesTheFilterbankCannotDoAreRefused() {
        Assert.ThrowsException<NotSupportedException>(() => new DodoRenderer(Data, [], [], 1000, rate));
        Assert.ThrowsException<NotSupportedException>(() => new DodoRenderer(Data, [], [], block, 44100));
    }

    [TestMethod]
    public void AMissingTableIsNamed() {
        string empty = Path.Combine(Path.GetTempPath(), $"admbw64-player-dodo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(empty);
        try {
            FileNotFoundException error = Assert.ThrowsException<FileNotFoundException>(() => DodoData.Load(empty));
            StringAssert.Contains(error.Message, DodoData.FileName);
        } finally {
            Directory.Delete(empty);
        }
    }

    [TestMethod]
    public void RenderModesComeFromTheDbmdChunkAndTheLfeIsOff() {
        // A WAVE file with nothing but a dbmd chunk: version, the segment with one mode byte per channel, an end marker
        byte[] segment = new byte[267 + 4];
        segment[4] = 4;
        segment[267] = 0x81; // Near
        segment[268] = 0x82; // Far
        segment[269] = 0x84; // Not indicated
        segment[270] = 0x82; // Far, on the LFE
        using MemoryStream chunk = new();
        using (BinaryWriter writer = new(chunk, System.Text.Encoding.ASCII, true)) {
            writer.Write("RIFF"u8);
            writer.Write(4 + 8 + 4 + 3 + segment.Length + 2);
            writer.Write("WAVE"u8);
            writer.Write("dbmd"u8);
            writer.Write(4 + 3 + segment.Length + 2);
            writer.Write(0x01000006);
            writer.Write((byte)10);
            writer.Write((ushort)segment.Length);
            writer.Write(segment);
            writer.Write((byte)0); // Checksum, which is not checked
            writer.Write((byte)0);
        }
        string path = Path.Combine(Path.GetTempPath(), $"admbw64-player-dbmd-{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(path, chunk.ToArray());
        try {
            AdmScene scene = new(4, rate, [Object(0, 0, 1, 0), Object(1, 0, 1, 0), Object(2, 0, 1, 0), Lfe(3)], ["a", "b", "c", "d"]);
            CollectionAssert.AreEqual(
                new[] { BinauralRenderMode.Near, BinauralRenderMode.Far, BinauralRenderMode.Mid, BinauralRenderMode.Off },
                DodoMetadata.ReadRenderModes(path, scene));
        } finally {
            File.Delete(path);
        }
    }
}
