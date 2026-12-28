// Renders a file in stereo and in each binaural mode (BEAR, Dodo, Apap) without playing it, and prints what the renders are made of:
// energy per frequency band over three 20 s excerpts, and peak level, clipped samples and speed over the whole file.
//   dotnet run --project legacy/tools/RenderProbe -c Release -- file.wav
// Or writes a render as raw 32-bit float samples, to compare it with another renderer's:
//   dotnet run --project legacy/tools/RenderProbe -c Release -- file.wav --raw out.f32 7.1.4 [start seconds] [length seconds] [Bear|Dodo|Apap] [degrees the head is turned to the left]
// Or times reading it, then rendering it, in blocks of 1024 samples, as blood/tools/bench.mjs asks:
//   dotnet run --project legacy/tools/RenderProbe -c Release -- file.wav --time Binaural
using System.Diagnostics;
using System.Numerics;
using AdmBw64Player;
using AdmBw64Player.Apap;
using AdmBw64Player.Dodo;
using AdmBw64Player.Ear;
using Cavern.Format;

const int rate = 48000, n = 16384;
string file = args[0];
if (args.Length > 1 && args[1] == "--raw") {
    WriteRaw(args);
    return;
}
if (args.Length > 1 && args[1] == "--time") {
    TimeBlocks(args);
    return;
}
BearData? bear = Player.FindBearData() is string bearPath ? BearData.Load(bearPath) : null;
DodoData? dodo = Player.FindDodoData() is string dodoFolder ? DodoData.Load(dodoFolder) : null;
ApapData? apap = Player.FindApapData() is string apapFolder ? ApapData.Load(apapFolder) : null;
AdmScene scene = AdmReader.Read(file);
if (dodo != null) {
    Console.WriteLine("render modes per channel: " + string.Join(" ", DodoMetadata.ReadRenderModes(file, scene)));
}
double[] edges = [20, 40, 60, 120, 250, 500, 2000, 20000];
static void Fft(Complex[] a) {
    int n = a.Length;
    for (int i = 1, j = 0; i < n; i++) { int bit = n >> 1; for (; (j & bit) != 0; bit >>= 1) j ^= bit; j ^= bit; if (i < j) (a[i], a[j]) = (a[j], a[i]); }
    for (int len = 2; len <= n; len <<= 1) {
        Complex w = Complex.FromPolarCoordinates(1, -2 * Math.PI / len);
        for (int i = 0; i < n; i += len) { Complex cur = 1; for (int k = 0; k < len / 2; k++) { Complex u = a[i + k], v = a[i + k + len / 2] * cur; a[i + k] = u + v; a[i + k + len / 2] = u - v; cur *= w; } }
    }
}
Console.WriteLine("".PadRight(18) + string.Join("", edges.Skip(1).Select((e, i) => $"{edges[i]}-{e}".Replace("20000", "20k").Replace("2000", "2k").PadLeft(9))) + "   whole file: peak  over  rms   speed");
Dictionary<string, double[]> results = [];
foreach ((string name, OutputLayout layout, RenderMode mode) in new[] { ("Stereo", OutputLayout.Stereo, RenderMode.Bear), ("Binaural BEAR", OutputLayout.BinauralHeadphones, RenderMode.Bear), ("Binaural Dodo", OutputLayout.BinauralHeadphones, RenderMode.Dodo), ("Binaural Apap", OutputLayout.BinauralHeadphones, RenderMode.Apap) }) {
    if (layout.Binaural && (mode == RenderMode.Dodo ? dodo == null : mode == RenderMode.Apap ? apap == null : bear == null)) {
        Console.WriteLine(name.PadRight(18) + "skipped: its data is not on this machine");
        continue;
    }
    using AdmRenderer renderer = new(file, layout, bear, dodo, apap) { Mode = mode };
    float[] target = [];
    double[] bands = new double[edges.Length - 1];
    foreach (long from in new[] { .25, .5, .8 }.Select(part => (long)(part * renderer.Length / rate))) {
        for (long start = from * rate; start + n <= (from + 20) * rate; start += n) {
            renderer.Render(start, n, ref target);
            for (int c = 0; c < 2; c++) {
                Complex[] spec = new Complex[n];
                for (int i = 0; i < n; i++) spec[i] = target[i * 2 + c] * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n));
                Fft(spec);
                for (int k = 1; k < n / 2; k++) { double f = (double)k * rate / n; for (int b = 0; b < bands.Length; b++) if (f >= edges[b] && f < edges[b + 1]) bands[b] += spec[k].Real * spec[k].Real + spec[k].Imaginary * spec[k].Imaginary; }
            }
        }
    }
    float peak = 0; long over = 0; double sum = 0; bool bad = false;
    Stopwatch watch = Stopwatch.StartNew();
    for (long start = 0; start < renderer.Length; start += rate) {
        renderer.Render(start, rate, ref target);
        for (int i = 0; i < rate * 2; i++) { float a = MathF.Abs(target[i]); bad |= !float.IsFinite(a); peak = MathF.Max(peak, a); if (a > 1) over++; sum += a * a; }
    }
    results[name] = bands;
    Console.WriteLine(name.PadRight(18) + string.Join("", bands.Select(v => (10 * Math.Log10(v)).ToString("0.0").PadLeft(9))) + $"   {20 * Math.Log10(peak),6:+0.0;-0.0} dBFS  {over,4}  {10 * Math.Log10(sum / renderer.Length / 2),6:0.0}  {renderer.Length / (double)rate / watch.Elapsed.TotalSeconds:0}x{(bad ? " NOT FINITE" : "")} {renderer.Notice}");
}
foreach (string name in results.Keys.Where(name => name != "Stereo"))
    Console.WriteLine((name.Replace("Binaural ", "") + " - stereo").PadRight(18) + string.Join("", results["Stereo"].Select((v, i) => (10 * Math.Log10(results[name][i] / v)).ToString("+0.0;-0.0").PadLeft(9))));

// Reads the metadata and all samples as the renderer does, and tells how many milliseconds that took.
static void TimeReading(string path) {
    const int block = 1024;
    long started = Stopwatch.GetTimestamp();
    AdmReader.Read(path);
    using RIFFWaveReader reader = new(path);
    reader.ReadHeader();
    float[] interleaved = new float[block * reader.ChannelCount];
    float[][] channels = [.. Enumerable.Range(0, reader.ChannelCount).Select(_ => new float[block])];
    for (long start = 0; start < reader.Length; start += block) {
        int frames = (int)Math.Min(block, reader.Length - start);
        reader.ReadBlock(interleaved, 0, (long)frames * channels.Length);
        for (int channel = 0; channel < channels.Length; channel++) {
            float[] samples = channels[channel];
            for (int frame = 0; frame < frames; frame++) samples[frame] = interleaved[frame * channels.Length + channel];
        }
    }
    Console.Error.WriteLine(FormattableString.Invariant($"{Stopwatch.GetElapsedTime(started).TotalMilliseconds}"));
}

// Tells how long reading the file took, then how many times faster than it plays it was rendered.
static void TimeBlocks(string[] args) {
    TimeReading(args[0]);
    using AdmRenderer renderer = new(args[0], OutputLayout.Presets.Single(preset => preset.Name == args[2]), BearData.Load(Player.FindBearData()!));
    float[] block = [];
    long started = Stopwatch.GetTimestamp();
    for (long start = 0; start < renderer.Length; start += 1024) {
        renderer.Render(start, (int)Math.Min(1024, renderer.Length - start), ref block);
    }
    double speed = renderer.Length / (double)renderer.SampleRate / Stopwatch.GetElapsedTime(started).TotalSeconds;
    Console.Error.WriteLine(FormattableString.Invariant($"{speed}"));
}

static void WriteRaw(string[] args) {
    OutputLayout layout = OutputLayout.Presets.Single(preset => preset.Name == args[3]);
    BearData? bear = Player.FindBearData() is string path ? BearData.Load(path) : null;
    DodoData? dodo = Player.FindDodoData() is string dodoFolder ? DodoData.Load(dodoFolder) : null;
    ApapData? apap = Player.FindApapData() is string apapFolder ? ApapData.Load(apapFolder) : null;
    using AdmRenderer renderer = new(args[0], layout, bear, dodo, apap) { Mode = args.Length > 6 ? Enum.Parse<RenderMode>(args[6]) : RenderMode.Bear };
    double Number(int index, double fallback) => args.Length > index ? double.Parse(args[index], System.Globalization.CultureInfo.InvariantCulture) : fallback;
    double turn = Number(7, 0) * Math.PI / 180;
    renderer.HeadPose = new(default, Math.Cos(turn / 2), 0, 0, -Math.Sin(turn / 2));
    long start = (long)Math.Round(Number(4, 0) * renderer.SampleRate);
    long left = Math.Min((long)Math.Round(Number(5, 1e9) * renderer.SampleRate), renderer.Length - start);
    using FileStream output = File.Create(args[2]);
    float[] block = [];
    for (int frames; left > 0; start += frames, left -= frames) {
        frames = (int)Math.Min(left, 1024);
        renderer.Render(start, frames, ref block);
        output.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(block.AsSpan(0, frames * layout.ChannelCount)));
    }
}
