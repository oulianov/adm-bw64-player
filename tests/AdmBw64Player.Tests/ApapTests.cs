using System.Buffers.Binary;
using System.Diagnostics;
using AdmBw64Player.Apap;
using AdmBw64Player.Ear;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AdmBw64Player.Tests;

/// <summary>
/// The Apap headphone renderer, with the filters and presets of the local folder that a clean clone does not have,
/// and against captures of the real unit when those are there too.
/// </summary>
[TestClass]
public class ApapTests {
    const int rate = 48000, block = 1024;

    // The loudspeakers of a 7.1.4 bed in the order the captures name them, with the labels the ADM reader gives them
    static readonly (string Capture, string Label)[] bed = [
        ("00_L", "M+030"), ("01_R", "M-030"), ("02_C", "M+000"), ("03_LFE", "LFE1"), ("04_Ls", "M+110"), ("05_Rs", "M-110"),
        ("06_Rls", "M+135"), ("07_Rrs", "M-135"), ("08_Vhl", "U+045"), ("09_Vhr", "U-045"), ("10_Ltr", "U+135"), ("11_Rtr", "U-135"),
    ];

    static ApapData? data;
    static string? captures;

    [ClassInitialize]
    public static void LoadData(TestContext _) {
        for (DirectoryInfo? folder = new(AppContext.BaseDirectory); folder != null; folder = folder.Parent) {
            string filters = Path.Combine(folder.FullName, "local", "filters");
            if (File.Exists(Path.Combine(filters, ApapData.FileName))) {
                data = ApapData.Load(filters);
                // The captures that go with the preset the filters were exported from: Logic's when its copy is there
                string sources = Path.Combine(folder.FullName, "local", "apap");
                string made = Path.Combine(sources, "oracle", Directory.Exists(Path.Combine(sources, "logic")) ? "logic-general" : "system-general");
                captures = File.Exists(Path.Combine(made, "results.json")) ? made : null;
                return;
            }
        }
    }

    static ApapData Data {
        get {
            if (data == null) {
                Assert.Inconclusive("The Apap filters are not in local/filters.");
            }
            return data!;
        }
    }

    static string Captures {
        get {
            _ = Data;
            if (captures == null) {
                Assert.Inconclusive("There are no captures of the real unit in local/apap/oracle.");
            }
            return captures!;
        }
    }

    /// <summary>
    /// An object at an azimuth to the right and an elevation in degrees, as the unit counts them.
    /// </summary>
    static ObjectsItem Object(int channel, double azimuth, double elevation, double distance = 1) => new(channel,
        [new ObjectsBlock(new ObjectsTypeMetadata { Position = new(-azimuth, elevation, distance) })]);

    static DirectSpeakersItem Speaker(int channel, string label) =>
        new(channel, new DirectSpeakersTypeMetadata { SpeakerLabels = [label], LowPass = label.StartsWith("LFE") ? 120 : null });

    /// <summary>
    /// Render whole blocks covering <paramref name="frames"/> frames from a position, without resetting first.
    /// </summary>
    static float[][] Render(ApapRenderer renderer, float[]?[] input, int frames, long start = 0) {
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
            output[0].CopyTo(result[0], b * block);
            output[1].CopyTo(result[1], b * block);
        }
        return result;
    }

    static float[][] ImpulseResponse(RenderItem item, int frames = 16384) {
        ApapRenderer renderer = new(Data, [item], block, rate);
        return Render(renderer, [[1f]], frames);
    }

    static double Energy(ReadOnlySpan<float> samples) {
        double sum = 0;
        foreach (float sample in samples) {
            sum += (double)sample * sample;
        }
        return sum;
    }

    static double Decibels(double ratio) => 10 * Math.Log10(Math.Max(ratio, 1e-30));

    /// <summary>
    /// How much of a tone of a frequency a response lets through.
    /// </summary>
    static double GainAt(ReadOnlySpan<float> response, double frequency) {
        double re = 0, im = 0;
        for (int n = 0; n < response.Length; n++) {
            (double sin, double cos) = Math.SinCos(2 * Math.PI * frequency * n / rate);
            re += response[n] * cos;
            im -= response[n] * sin;
        }
        return Math.Sqrt(re * re + im * im);
    }

    static int Peak(ReadOnlySpan<float> samples) {
        int peak = 0;
        for (int n = 0; n < samples.Length; n++) {
            if (Math.Abs(samples[n]) > Math.Abs(samples[peak])) {
                peak = n;
            }
        }
        return peak;
    }

    static float[] Noise(int frames, int seed, double rms = .1) {
        Random random = new(seed);
        float[] noise = new float[frames];
        // Uniform noise between -a and a has an RMS of a / sqrt(3)
        double amplitude = rms * Math.Sqrt(3);
        for (int i = 0; i < frames; i++) {
            noise[i] = (float)((random.NextDouble() * 2 - 1) * amplitude);
        }
        return noise;
    }

    [TestMethod]
    public void ASourceAtTheLeftIsLouderAndEarlierInTheLeftEar() {
        float[][] response = ImpulseResponse(Object(0, -90, 0));
        int direct = Data.Latency + Data.KernelLength;
        double left = Energy(response[0].AsSpan(0, direct)), right = Energy(response[1].AsSpan(0, direct));
        Assert.IsTrue(Decibels(left / right) > 6, $"The left ear is only {Decibels(left / right):0.0} dB louder.");
        // The far ear's filter starts with a long quiet lead-in, so the arrival is taken at its peak
        int arrivalLeft = Peak(response[0].AsSpan(0, direct)), arrivalRight = Peak(response[1].AsSpan(0, direct));
        Assert.IsTrue(arrivalLeft + 10 < arrivalRight, $"The sound peaks at {arrivalLeft} in the left ear, at {arrivalRight} in the right ear.");

        // And the other way around on the other side
        float[][] mirrored = ImpulseResponse(Object(0, 90, 0));
        Assert.IsTrue(Energy(mirrored[1].AsSpan(0, direct)) > 4 * Energy(mirrored[0].AsSpan(0, direct)));
    }

    [TestMethod]
    public void BassIsAtFullLevelInTheDirectSound() {
        float[][] response = ImpulseResponse(Object(0, 0, 0));
        int direct = Data.Latency + Data.KernelLength;
        for (int ear = 0; ear < 2; ear++) {
            ReadOnlySpan<float> sound = response[ear].AsSpan(0, direct);
            double bass = 20 * Math.Log10(GainAt(sound, 40)), middle = 20 * Math.Log10(GainAt(sound, 500));
            Assert.AreEqual(middle, bass, 1.5, $"Ear {ear}: 40 Hz is at {bass:0.0} dB, 500 Hz at {middle:0.0} dB.");
            Assert.IsTrue(bass > -9, $"Ear {ear}: 40 Hz is at {bass:0.0} dB.");
        }
    }

    [TestMethod]
    public void TheLfeIsLowPassedTheSameInBothEarsWithoutRoom() {
        float[][] lfe = ImpulseResponse(Speaker(0, "LFE1"));
        CollectionAssert.AreEqual(lfe[0], lfe[1]);
        Assert.IsTrue(Energy(lfe[0]) > 0);
        double low = GainAt(lfe[0], 50), high = GainAt(lfe[0], 2000);
        Assert.IsTrue(low > 1, $"50 Hz comes out at {low:0.00}.");
        Assert.IsTrue(20 * Math.Log10(high / low) < -40, $"2 kHz is only {20 * Math.Log10(high / low):0.0} dB under 50 Hz.");

        // A loudspeaker rings on in the room; the LFE is over when its filter is
        const int after = 4800;
        float[][] front = ImpulseResponse(Speaker(0, "M+000"));
        Assert.IsTrue(Decibels(Energy(front[0].AsSpan(after)) / Energy(front[0])) > -60);
        Assert.IsTrue(Decibels(Energy(lfe[0].AsSpan(after)) / Energy(lfe[0])) < -120);
    }

    [TestMethod]
    public void DistanceTakesFromTheDirectSoundOnly() {
        float[][] near = ImpulseResponse(Object(0, 30, 0, 1)), far = ImpulseResponse(Object(0, 30, 0, 4));
        int direct = Data.Latency + Data.KernelLength, tail = 4000;
        // The room starts under the direct sound, far below it
        double directChange = Decibels(Energy(far[1].AsSpan(0, direct)) / Energy(near[1].AsSpan(0, direct)));
        Assert.AreEqual(-12.04, directChange, .3, "Four times the distance should take 12 dB from the direct sound.");
        double roomChange = Decibels(Energy(far[1].AsSpan(tail)) / Energy(near[1].AsSpan(tail)));
        Assert.AreEqual(0, roomChange, .01, "The room should not change with the distance.");
    }

    [TestMethod]
    public void RenderingAfterAResetMatchesPlayingThrough() {
        RenderItem[] items = [Object(0, 40, 20), Speaker(1, "M+030"), Speaker(2, "LFE1"), Speaker(3, "U-135")];
        // A burst, silence for long enough that every tail has died, then sound again
        const int burst = 8 * block, gap = 40 * block, total = burst + gap + 16 * block;
        float[]?[] input = new float[]?[4];
        for (int channel = 0; channel < input.Length; channel++) {
            float[] noise = Noise(total, 10 + channel);
            Array.Clear(noise, burst, gap);
            input[channel] = noise;
        }

        ApapRenderer through = new(Data, items, block, rate);
        float[][] whole = Render(through, input, total);
        ApapRenderer seeking = new(Data, items, block, rate);
        Render(seeking, input, 5 * block);
        seeking.Reset();
        float[][] part = Render(seeking, input, 16 * block, burst + gap);
        for (int ear = 0; ear < 2; ear++) {
            Assert.IsTrue(Energy(part[ear]) > 0);
            for (int n = 0; n < part[ear].Length; n++) {
                Assert.AreEqual(whole[ear][burst + gap + n], part[ear][n], 2e-6f, $"Ear {ear}, sample {n}.");
            }
        }
    }

    [TestMethod]
    public void AMutedInputIsASilentInput() {
        RenderItem[] items = [Object(0, -60, 10), Speaker(1, "M-110"), Speaker(2, "LFE1")];
        const int total = 12 * block;
        float[]?[] muted = [Noise(total, 1), null, null], silent = [muted[0], new float[total], new float[total]];
        float[][] a = Render(new ApapRenderer(Data, items, block, rate), muted, total);
        float[][] b = Render(new ApapRenderer(Data, items, block, rate), silent, total);
        CollectionAssert.AreEqual(a[0], b[0]);
        CollectionAssert.AreEqual(a[1], b[1]);
        Assert.IsTrue(Energy(a[0]) > 0);

        // A channel muted while it sounds dies away like one that goes silent
        float[] sound = Noise(total, 2);
        float[] cut = (float[])sound.Clone();
        Array.Clear(cut, 4 * block, total - 4 * block);
        ApapRenderer first = new(Data, items, block, rate), second = new(Data, items, block, rate);
        float[][] start = Render(first, [null, sound, sound], 4 * block), startSilent = Render(second, [null, cut, cut], 4 * block);
        float[][] rest = Render(first, [null, null, null], 8 * block, 4 * block), restSilent = Render(second, [null, cut, cut], 8 * block, 4 * block);
        CollectionAssert.AreEqual(start[0], startSilent[0]);
        CollectionAssert.AreEqual(rest[0], restSilent[0]);
        CollectionAssert.AreEqual(rest[1], restSilent[1]);
        Assert.IsTrue(Energy(rest[0]) > 0);
    }

    [TestMethod]
    public void AMovingObjectDoesNotClick() {
        // From the left to the right through the front in two seconds, in steps of 20 ms that the renderer moves between
        const int total = 2 * rate;
        List<ObjectsBlock> blocks = [];
        for (int i = 0; i < 100; i++) {
            blocks.Add(new ObjectsBlock(new ObjectsTypeMetadata { Position = new(90 - 180 * (i + 1) / 100.0, 0) }, i * .02, .02));
        }
        float[] tone = new float[total];
        for (int n = 0; n < total; n++) {
            tone[n] = (float)(.5 * Math.Sin(2 * Math.PI * 250 * n / rate));
        }
        float[][] moving = Render(new ApapRenderer(Data, [new ObjectsItem(0, blocks)], block, rate), [tone], total);
        float[][] still = Render(new ApapRenderer(Data, [Object(0, -90, 0)], block, rate), [tone], total);

        // A click is a jump: a second difference far above what the tone itself has. Looked at once the onset has rung out.
        for (int ear = 0; ear < 2; ear++) {
            double Roughest(float[] signal) {
                double roughest = 0;
                for (int n = rate / 2; n < total - 1; n++) {
                    roughest = Math.Max(roughest, Math.Abs(signal[n + 1] - 2 * signal[n] + signal[n - 1]));
                }
                return roughest;
            }
            // The still object is at the left, where the left ear is as loud as either ear gets during the move
            double reference = Math.Max(Roughest(still[0]), Roughest(still[1])), moved = Roughest(moving[ear]);
            Assert.IsTrue(moved < 3 * reference, $"Ear {ear}: the moving object's roughest step is {moved:g3}, a still one's {reference:g3}.");
            Assert.IsTrue(Energy(moving[ear].AsSpan(rate / 2)) > 0);
        }
        // It did move: with noise, whose level does not depend on how a tone happens to add up in the room, the
        // left ear is the louder one at first and the right ear in the end
        float[][] noise = Render(new ApapRenderer(Data, [new ObjectsItem(0, blocks)], block, rate), [Noise(total, 3)], total);
        double early = Energy(noise[0].AsSpan(rate / 4, rate / 4)) / Energy(noise[1].AsSpan(rate / 4, rate / 4));
        double late = Energy(noise[0].AsSpan(7 * rate / 4, rate / 4)) / Energy(noise[1].AsSpan(7 * rate / 4, rate / 4));
        Assert.IsTrue(Decibels(early) > 3 && Decibels(late) < -3, $"Left over right goes from {Decibels(early):0.0} dB to {Decibels(late):0.0} dB.");
    }

    [TestMethod]
    public void TurningTheHeadTurnsTheSoundTheOtherWay() {
        // With the head turned a quarter to the left, what is in front of the room is at the right ear
        ApapRenderer renderer = new(Data, [Object(0, 0, 0), Speaker(1, "M+000")], block, rate) {
            Pose = new HeadPose(default, Math.Cos(Math.PI / 4), 0, 0, -Math.Sin(Math.PI / 4))
        };
        int direct = Data.Latency + Data.KernelLength;
        foreach (float[]?[] input in new float[]?[][] { [[1f], null], [null, [1f]] }) {
            renderer.Reset();
            float[][] response = Render(renderer, input, block);
            double left = Energy(response[0].AsSpan(0, direct)), right = Energy(response[1].AsSpan(0, direct));
            Assert.IsTrue(Decibels(right / left) > 6, $"The right ear is only {Decibels(right / left):0.0} dB louder.");
        }
    }

    [TestMethod]
    [DataRow(256, DisplayName = "Blocks of 256 samples")]
    [DataRow(100, DisplayName = "Blocks of 100 samples, shorter than a head filter")]
    public void TheBlockSizeDoesNotChangeTheSound(int size) {
        RenderItem[] items = [Object(0, 70, 25, 2), Speaker(1, "M+135"), Speaker(2, "LFE1"), Speaker(3, "U+090")];
        const int total = 12000;
        float[][] input = [.. Enumerable.Range(0, 4).Select(channel => Noise(total, 20 + channel))];
        float[][] expected = Render(new ApapRenderer(Data, items, block, rate), input, total);

        ApapRenderer renderer = new(Data, items, size, rate);
        Assert.AreEqual(size, renderer.BlockSize);
        float[][] output = [new float[size], new float[size]];
        float[]?[] slice = [.. input.Select(_ => new float[size])];
        for (int start = 0; start + size <= total; start += size) {
            for (int channel = 0; channel < input.Length; channel++) {
                Array.Copy(input[channel], start, slice[channel]!, 0, size);
            }
            renderer.Process(slice, start, output);
            for (int ear = 0; ear < 2; ear++) {
                for (int n = 0; n < size; n++) {
                    Assert.AreEqual(expected[ear][start + n], output[ear][n], 2e-5f, $"Ear {ear}, sample {start + n}.");
                }
            }
        }
    }

    [TestMethod]
    public void RendersFourteenChannelsMuchFasterThanRealTime() {
        List<RenderItem> items = [.. bed.Take(10).Select((speaker, channel) => (RenderItem)Speaker(channel, speaker.Label))];
        for (int i = 0; i < 4; i++) {
            // Objects that move all the time, which is the costly case
            List<ObjectsBlock> blocks = [];
            for (int step = 0; step < 500; step++) {
                blocks.Add(new ObjectsBlock(new ObjectsTypeMetadata { Position = new(i * 90 + step * 3.7, 20 * Math.Sin(step * .1)) }, step * .02, .02));
            }
            items.Add(new ObjectsItem(10 + i, blocks));
        }
        const int total = 10 * rate;
        float[]?[] input = [.. Enumerable.Range(0, 14).Select(channel => Noise(total, 30 + channel))];
        ApapRenderer renderer = new(Data, items, block, rate);
        Render(renderer, input, 4 * block);
        renderer.Reset();

        // Blocks are handed over as they would be by the player, so that only the renderer is timed and nothing else allocates
        float[][] output = [new float[block], new float[block]];
        float[]?[] slice = [.. Enumerable.Range(0, 14).Select(_ => new float[block])];
        Stopwatch watch = new();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        watch.Start();
        for (int start = 0; start + block <= total; start += block) {
            for (int channel = 0; channel < 14; channel++) {
                Array.Copy(input[channel]!, start, slice[channel]!, 0, block);
            }
            renderer.Process(slice, start, output);
        }
        double speed = total / (double)rate / watch.Elapsed.TotalSeconds;
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Console.WriteLine($"14 channels: {speed:0} times real time, {allocated} bytes allocated");
        // Measured at 25 to 30 times; the bar is low so that a busy machine does not fail the test
        Assert.IsTrue(speed > 5, $"Only {speed:0.0} times real time.");
        Assert.AreEqual(0, allocated, "Rendering allocated memory.");
    }

    [TestMethod]
    public void MissingFilesAreNamed() {
        string empty = Path.Combine(Path.GetTempPath(), "apap-data-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try {
            FileNotFoundException e = Assert.ThrowsException<FileNotFoundException>(() => ApapData.Load(empty));
            StringAssert.Contains(e.Message, ApapData.FileName);
        } finally {
            Directory.Delete(empty, true);
        }
        Assert.ThrowsException<NotSupportedException>(() => new ApapRenderer(Data, [], block, 44100));
    }

    [TestMethod]
    public void TheModeRendersAFileOnItsOwnDataAndGivesWayWithoutIt() {
        ApapData apap = Data;
        using AdmFixture fixture = new();
        // The Apap mode needs neither the BEAR's data nor Dodo's
        using AdmRenderer renderer = new(fixture.Path, OutputLayout.BinauralHeadphones, null, null, apap) { Mode = RenderMode.Apap };
        Assert.AreEqual(OutputLayout.BinauralHeadphones, renderer.Layout);
        Assert.IsNull(renderer.Notice);
        float[] target = [];
        renderer.Render(0, AdmFixture.SampleRate, ref target);
        double left = 0, right = 0;
        for (int frame = 0; frame < AdmFixture.SampleRate / 4; frame++) {
            left += target[frame * 2] * target[frame * 2];
            right += target[frame * 2 + 1] * target[frame * 2 + 1];
        }
        // The fixture's object starts at the left
        Assert.IsTrue(left > 2 * right && right > 0, $"Left {left:g3}, right {right:g3}.");

        // The other modes still take over when asked, and the mode is refused with a notice when its data is missing
        renderer.Mode = RenderMode.Bear;
        Assert.AreEqual(OutputLayout.Stereo, renderer.Layout);
        using AdmRenderer without = new(fixture.Path, OutputLayout.BinauralHeadphones) { Mode = RenderMode.Apap };
        Assert.AreEqual(OutputLayout.Stereo, without.Layout);
        Assert.IsNotNull(without.Notice);
    }

    static float[][] ReadCapture(string name) {
        byte[] bytes = File.ReadAllBytes(Path.Combine(Captures, name + ".wav"));
        int at = 12;
        while (at + 8 <= bytes.Length) {
            int size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at + 4));
            if (bytes.AsSpan(at, 4).SequenceEqual("data"u8)) {
                // 32-bit float, two channels
                int frames = size / 8;
                float[][] samples = [new float[frames], new float[frames]];
                for (int n = 0; n < frames; n++) {
                    samples[0][n] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(at + 8 + n * 8));
                    samples[1][n] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(at + 12 + n * 8));
                }
                return samples;
            }
            at += 8 + size + (size & 1);
        }
        throw new InvalidDataException(name + " has no samples.");
    }

    /// <summary>
    /// How a render differs from a capture of the real unit over the capture's length: the difference of their levels
    /// in dB, and the level of the error under the capture in dB.
    /// </summary>
    static (double Level, double Error) Compare(float[][] rendered, float[][] captured) {
        double signal = 0, mine = 0, error = 0;
        for (int ear = 0; ear < 2; ear++) {
            for (int n = 0; n < captured[ear].Length; n++) {
                double theirs = captured[ear][n], ours = n < rendered[ear].Length ? rendered[ear][n] : 0;
                signal += theirs * theirs;
                mine += ours * ours;
                error += (theirs - ours) * (theirs - ours);
            }
        }
        return (Decibels(mine / signal), Decibels(error / signal));
    }

    static string PositionName(double azimuth, double elevation, double distance) {
        static string Angle(double angle) => (angle < 0 ? "m" : "p") + Math.Abs(angle).ToString("000");
        return FormattableString.Invariant($"object_az{Angle(azimuth)}_el{Angle(elevation)}_d{distance:0.00}_default");
    }

    [TestMethod]
    public void ObjectsMatchTheRealUnit() {
        _ = Captures;
        double worst = double.NegativeInfinity, worstLevel = 0;
        List<(double, double, double)> positions = [];
        foreach (double elevation in new[] { 0.0, 30, 60, -30 }) {
            foreach (double azimuth in new[] { 0.0, 30, -30, 90, -90, 110, -110, 150, -150, 180 }) {
                positions.Add((azimuth, elevation, 1));
            }
        }
        positions.Add((0, 90, 1));
        foreach (double distance in new[] { .25, .5, 2, 5 }) {
            positions.Add((0, 0, distance));
            positions.Add((30, 0, distance));
        }
        foreach ((double azimuth, double elevation, double distance) in positions) {
            float[][] captured = ReadCapture(PositionName(azimuth, elevation, distance));
            (double level, double error) = Compare(ImpulseResponse(Object(0, azimuth, elevation, distance)), captured);
            Console.WriteLine($"object az {azimuth,4} el {elevation,3} distance {distance,4}: level {level:0.000} dB, error {error:0.0} dB");
            if (error > worst) {
                (worst, worstLevel) = (error, level);
            }
            Assert.IsTrue(error < -60, $"Azimuth {azimuth}, elevation {elevation}, distance {distance}: the error is {error:0.0} dB under the unit's response.");
            Assert.AreEqual(0, level, .01, $"Azimuth {azimuth}, elevation {elevation}, distance {distance}: level.");
        }
        Console.WriteLine($"worst object: error {worst:0.0} dB, level {worstLevel:0.000} dB");
    }

    [TestMethod]
    public void BedChannelsMatchTheRealUnit() {
        _ = Captures;
        foreach ((string capture, string label) in bed) {
            float[][] captured = ReadCapture($"bed714_{capture}_default");
            (double level, double error) = Compare(ImpulseResponse(Speaker(0, label)), captured);
            Console.WriteLine($"bed {capture,-7}: level {level:0.000} dB, error {error:0.0} dB");
            // The LFE's low-pass is the unit's to within its own rounding; the others need the decorrelation delays of the local folder
            double allowed = label.StartsWith("LFE") ? -60 : Data.DecorrelationDelays.Count > 0 ? -60 : -15;
            Assert.IsTrue(error < allowed, $"{capture}: the error is {error:0.0} dB under the unit's response.");
            Assert.AreEqual(0, level, .02, $"{capture}: level.");
        }
    }

    [TestMethod]
    public void TheBedOfAnAtmosMasterMatchesTheRealUnit() {
        // A 7.1.2 bed as the ADM reader hands it over, against the unit fed a 7.1.2 input: its top sides have no
        // virtual loudspeaker of their own in the preset
        (string Capture, string Label)[] atmos = [
            ("00_L", "M+030"), ("01_R", "M-030"), ("02_C", "M+000"), ("03_LFE", "LFE1"), ("04_Ls", "M+090"), ("05_Rs", "M-090"),
            ("06_Rls", "M+135"), ("07_Rrs", "M-135"), ("08_Ltm", "U+090"), ("09_Rtm", "U-090"),
        ];
        _ = Captures;
        foreach ((string capture, string label) in atmos) {
            float[][] captured = ReadCapture($"bed712_{capture}_default");
            (double level, double error) = Compare(ImpulseResponse(Speaker(0, "urn:itu:bs:2051:0:speaker:" + label)), captured);
            Console.WriteLine($"7.1.2 bed {capture,-7}: level {level:0.000} dB, error {error:0.0} dB");
            Assert.IsTrue(error < (Data.DecorrelationDelays.Count > 0 ? -60 : -15), $"{capture}: the error is {error:0.0} dB under the unit's response.");
        }
    }

    [TestMethod]
    public void SourcesAddUpLikeInTheRealUnit() {
        float[][] captured = ReadCapture("together_bed_L_and_object_azm110");
        ApapRenderer renderer = new(Data, [Speaker(0, "M+030"), Object(1, -110, 0)], block, rate);
        (double level, double error) = Compare(Render(renderer, [[1f], [1f]], 16384), captured);
        Console.WriteLine($"bed L and an object together: level {level:0.000} dB, error {error:0.0} dB");
        Assert.IsTrue(error < (Data.DecorrelationDelays.Count > 0 ? -60 : -15), $"The error is {error:0.0} dB under the unit's response.");
    }

    [TestMethod]
    public void NoiseComesOutAtTheLevelOfTheRealUnit() {
        // The captures were made with the unit's own noise, so levels are compared, not samples
        foreach ((string name, double azimuth) in new[] { ("noise_object_front", 0.0), ("noise_object_az_m90", -90) }) {
            float[][] captured = ReadCapture(name);
            int frames = captured[0].Length;
            float[][] rendered = Render(new ApapRenderer(Data, [Object(0, azimuth, 0)], block, rate), [Noise(frames, 5)], frames);
            for (int ear = 0; ear < 2; ear++) {
                // From one second in, when the room has filled
                double difference = Decibels(Energy(rendered[ear].AsSpan(rate, frames - rate)) / Energy(captured[ear].AsSpan(rate, frames - rate)));
                Console.WriteLine($"{name} ear {ear}: {difference:0.00} dB");
                Assert.AreEqual(0, difference, .3, $"{name}, ear {ear}.");
            }
        }
    }

    [TestMethod]
    public void AMovingObjectFollowsTheRealUnit() {
        // The unit was given a new azimuth every 512 samples, from the left to the right in two seconds, with its own
        // noise: the level of each ear is compared over time. The unit fades to each new direction faster than this
        // renderer, which only matters within a block.
        float[][] captured = ReadCapture("moving_az_m90_to_p90_2s_noise_default");
        const int move = 2 * rate, step = 512;
        List<ObjectsBlock> blocks = [new ObjectsBlock(new ObjectsTypeMetadata { Position = new(90, 0) }, 0, 0)];
        for (int i = 1; i * step <= move; i++) {
            blocks.Add(new ObjectsBlock(new ObjectsTypeMetadata { Position = new(90 - 180.0 * i * step / move, 0) }, (i - 1) * step / (double)rate, step / (double)rate));
        }
        // The last azimuth the unit was given is held
        int last = move / step;
        blocks.Add(new ObjectsBlock(new ObjectsTypeMetadata { Position = new(90 - 180.0 * last * step / move, 0) }, last * step / (double)rate, 10));
        int frames = captured[0].Length;
        float[][] rendered = Render(new ApapRenderer(Data, [new ObjectsItem(0, blocks)], block, rate), [Noise(frames, 6)], frames);
        const int window = rate / 5;
        double worst = 0;
        for (int from = window; from + window <= frames; from += window) {
            for (int ear = 0; ear < 2; ear++) {
                double difference = Decibels(Energy(rendered[ear].AsSpan(from, window)) / Energy(captured[ear].AsSpan(from, window)));
                worst = Math.Max(worst, Math.Abs(difference));
            }
        }
        Console.WriteLine($"moving object: level per ear over 200 ms within {worst:0.00} dB of the unit");
        Assert.IsTrue(worst < 1.5, $"The level is {worst:0.00} dB off the unit's at some point of the move.");
    }
}
