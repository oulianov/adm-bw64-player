// Renders a file in stereo and in each binaural mode (BEAR, Dodo, Apap) without playing it, and prints what the renders are made of:
// energy per frequency band over three 20 s excerpts, and peak level, clipped samples and speed over the whole file.
//   dotnet run --project tools/RenderProbe -c Release -- file.wav
using System.Diagnostics;
using System.Numerics;
using AdmBw64Player;
using AdmBw64Player.Apap;
using AdmBw64Player.Dodo;
using AdmBw64Player.Ear;

const int rate = 48000, n = 16384;
string file = args[0];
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
