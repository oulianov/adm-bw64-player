// Ports panner.cpp and data_file.cpp of visr_bear, and the label reading of its api.cpp.
using System.Text.Json;

namespace AdmBw64Player.Ear;

/// <summary>
/// The contents of a BEAR data file: binaural room impulse responses (BRIRs) of a set of virtual loudspeakers for
/// one or more head orientations ("views"), with the delays, decorrelation filters, gain compensation factors and
/// HOA decoder that go with them, and the calculations the BEAR makes directly on them.
/// </summary>
public sealed class BearData {
    /// <summary>
    /// The only sample rate the data can be used at.
    /// </summary>
    public int SampleRate { get; }

    /// <summary>
    /// The virtual loudspeakers sound is panned over before being made binaural.
    /// </summary>
    public EarLayout Layout { get; }

    /// <summary>
    /// The name the data file gives itself, empty when it has none.
    /// </summary>
    public string Label { get; }

    /// <summary>
    /// Number of head orientations the file has BRIRs for.
    /// </summary>
    public int Views => views.Length;

    internal int Speakers => Layout.Channels.Count;

    internal int BrirLength { get; }

    /// <summary>
    /// Delay of the decorrelation filters in samples, which the direct paths are delayed by to stay aligned.
    /// </summary>
    internal int DecorrelationDelay { get; }

    internal int FrontLoudspeaker { get; }

    internal bool HasGainCompensation => factors != null;

    internal int HoaOrder { get; }

    internal int HoaChannels => hoaIrs.Length / 2;

    /// <summary>
    /// Delay in samples that lines the HOA decoder up with the BRIR paths.
    /// </summary>
    internal double HoaDelay { get; }

    readonly Vec3[] views;
    readonly float[][] brirs;
    readonly float[] delays;
    readonly float[][] decorrelationFilters;
    readonly float[]? factors;
    readonly int factorDelays;
    readonly float[][] hoaIrs;

    /// <param name="views">Direction the head looks in for each view.</param>
    /// <param name="brirs">One response per view, loudspeaker and ear, in that order (the ear changing fastest).</param>
    /// <param name="delays">The delay in samples taken out of each of these responses, in the same order.</param>
    /// <param name="decorrelationFilters">One filter per loudspeaker.</param>
    /// <param name="gainFactors">The "gain_norm_quick" factors, or null: for each whole direct-path delay, view,
    /// pair of gains (direct then diffuse gains of all loudspeakers) and ear, in that order.</param>
    /// <param name="hoaIrs">One decoding filter per HOA channel (in ACN order) and ear, in that order.</param>
    internal BearData(int sampleRate, EarLayout layout, string label, Vec3[] views, float[][] brirs, float[] delays,
        float[][] decorrelationFilters, int decorrelationDelay, int frontLoudspeaker, float[]? gainFactors, float[][] hoaIrs,
        double hoaDelay) {
        SampleRate = sampleRate;
        Layout = layout;
        Label = label;
        this.views = views;
        this.brirs = brirs;
        this.delays = delays;
        this.decorrelationFilters = decorrelationFilters;
        DecorrelationDelay = decorrelationDelay;
        FrontLoudspeaker = frontLoudspeaker;
        factors = gainFactors;
        this.hoaIrs = hoaIrs;
        HoaDelay = hoaDelay;

        int speakers = layout.Channels.Count, perView = speakers * 2;
        Check(views.Length > 0 && speakers > 0, "no views or no loudspeakers");
        Check(brirs.Length == views.Length * perView, "brirs is the wrong size");
        BrirLength = brirs[0].Length;
        Check(brirs.All(brir => brir.Length == BrirLength), "brirs axis 3 is wrong size");
        Check(delays.Length == views.Length * perView, "delays is the wrong size");
        Check(decorrelationFilters.Length == speakers, "decorrelation filters axis 0 is wrong size");
        Check(decorrelationFilters.All(filter => filter.Length == decorrelationFilters[0].Length),
            "decorrelation filters axis 1 is wrong size");
        Check(frontLoudspeaker >= 0 && frontLoudspeaker < speakers, "front_loudspeaker is not a loudspeaker");
        foreach (Vec3 view in views) {
            // The orientation of a view is worked out as a turn to the left or right only
            Check(Math.Abs(view.Normalized.Z) < 1e-6, "expected BRIR rotations around z only");
        }
        if (gainFactors != null) {
            int perDelay = views.Length * perView * perView * 2;
            factorDelays = gainFactors.Length / perDelay;
            Check(factorDelays >= 2 && gainFactors.Length == factorDelays * perDelay, "gain comp factors are the wrong size");
        }

        Check(hoaIrs.Length > 0 && hoaIrs.Length % 2 == 0, "HOA decoder axis 1 is wrong size");
        Check(hoaIrs.All(ir => ir.Length == hoaIrs[0].Length), "HOA decoder axis 2 is wrong size");
        HoaOrder = (int)Math.Round(Math.Sqrt(HoaChannels)) - 1;
        Check((HoaOrder + 1) * (HoaOrder + 1) == HoaChannels && HoaOrder >= 1, "bad number of hoa channels");
    }

    /// <summary>
    /// Read a BEAR data file (.tf). Throws <see cref="InvalidDataException"/> when it is not one this renderer understands.
    /// </summary>
    public static BearData Load(string path) {
        using Tensorfile file = new(path);
        JsonElement root = file.Metadata;
        try {
            if (root.TryGetProperty("bear_data_version", out JsonElement version)) {
                Check(version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out _), "version must be an integer");
                Check(version.GetInt32() <= 0, $"data file version mismatch: expected 0, got {version.GetInt32()}");
            }

            JsonElement brirsArray = root.GetProperty("brirs");
            int[] brirsShape = Tensorfile.Shape(brirsArray);
            Check(brirsShape.Length == 4, "brirs must have 4 dimensions");
            int viewCount = brirsShape[0], speakers = brirsShape[1], brirLength = brirsShape[3];
            Check(brirsShape[2] == 2, "brirs axis 2 is wrong size");

            float[] viewValues = ReadAll(file, root.GetProperty("views"), [viewCount, 3], "views");
            Vec3[] views = new Vec3[viewCount];
            for (int i = 0; i < viewCount; i++) {
                views[i] = new(viewValues[i * 3], viewValues[i * 3 + 1], viewValues[i * 3 + 2]);
            }
            float[][] brirs = ReadRows(file, brirsArray, viewCount * speakers * 2, brirLength);
            float[] delays = ReadAll(file, root.GetProperty("delays"), [viewCount, speakers, 2], "delays");

            JsonElement decorrelationArray = root.GetProperty("decorrelation_filters");
            int[] decorrelationShape = Tensorfile.Shape(decorrelationArray);
            Check(decorrelationShape.Length == 2, "decorrelation_filters must have 2 dimensions");
            Check(decorrelationShape[0] == speakers, "decorrelation filters axis 0 is wrong size");
            float[][] decorrelationFilters = ReadRows(file, decorrelationArray, speakers, decorrelationShape[1]);

            JsonElement layoutValue = root.GetProperty("layout");
            EarLayout layout = layoutValue.ValueKind == JsonValueKind.String ?
                Bs2051.Get(layoutValue.GetString()!).WithoutLfe : LoadLayout(layoutValue);
            // The BEAR sends the gains for the layout straight to the virtual loudspeakers
            Check(layout.Channels.Count == speakers, "layout does not match the number of virtual loudspeakers");

            float[]? factors = null;
            if (root.TryGetProperty("gain_norm_quick", out JsonElement gainNorm)) {
                JsonElement factorsArray = gainNorm.GetProperty("factors");
                int[] shape = Tensorfile.Shape(factorsArray);
                Check(shape.Length == 5, "gain comp factors must have 5 dimensions");
                Check(shape[1] == viewCount, "gain comp factors axis 1 is wrong size");
                Check(shape[2] == speakers * 2, "gain comp factors axis 2 is wrong size");
                Check(shape[3] == speakers * 2, "gain comp factors axis 3 is wrong size");
                Check(shape[4] == 2, "gain comp factors axis 4 is wrong size");
                factors = ReadAll(file, factorsArray, shape, "gain comp factors");
            }

            Check(root.TryGetProperty("hoa", out JsonElement hoa), "HOA decoder not present");
            JsonElement hoaArray = hoa.GetProperty("irs");
            int[] hoaShape = Tensorfile.Shape(hoaArray);
            Check(hoaShape.Length == 3, "HOA decoder must have 3 dimensions");
            Check(hoaShape[1] == 2, "HOA decoder axis 1 is wrong size");
            float[][] hoaIrs = ReadRows(file, hoaArray, hoaShape[0] * 2, hoaShape[2]);
            double hoaDelay = hoa.TryGetProperty("delay", out JsonElement delay) ? delay.GetDouble() : 0;

            string label = "";
            if (root.TryGetProperty("metadata", out JsonElement metadata)) {
                Check(metadata.ValueKind == JsonValueKind.Object, "data file metadata should be object");
                Check(metadata.TryGetProperty("label", out JsonElement labelValue), "expected label");
                Check(labelValue.ValueKind == JsonValueKind.String, "label should be a string");
                label = labelValue.GetString()!;
            }

            return new BearData((int)Math.Round(root.GetProperty("fs").GetDouble()), layout, label, views, brirs, delays,
                decorrelationFilters, (int)root.GetProperty("decorrelation_delay").GetDouble(),
                root.GetProperty("front_loudspeaker").GetInt32(), factors, hoaIrs, hoaDelay);
        } catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or
            IndexOutOfRangeException or ArgumentException) {
            // A missing key or a value of the wrong kind in the JSON
            throw new InvalidDataException($"BEAR data file error: {e.Message}", e);
        }
    }

    /// <summary>
    /// The direction the head looks in for a view.
    /// </summary>
    internal Vec3 View(int view) => views[view];

    internal float[] Brir(int view, int speaker, int ear) => brirs[(view * Speakers + speaker) * 2 + ear];

    /// <summary>
    /// Delay in samples to add to what goes through a BRIR, which is stored with that delay taken out.
    /// </summary>
    internal double Delay(int view, int speaker, int ear) => delays[(view * Speakers + speaker) * 2 + ear];

    internal float[] Decorrelator(int speaker) => decorrelationFilters[speaker];

    internal float[] HoaIr(int channel, int ear) => hoaIrs[channel * 2 + ear];

    /// <summary>
    /// The delays in samples, for the left and right ear, of the path that takes a sound with these gains to its
    /// virtual loudspeakers without decorrelation: the mean of the loudspeakers' delays weighted by the gains,
    /// plus the delay of the decorrelation filters. A silent sound gets the delays of the front loudspeaker.
    /// </summary>
    internal (double Left, double Right) DirectDelays(ReadOnlySpan<double> gains, int view) {
        double sum = 0, left = 0, right = 0;
        for (int i = 0; i < gains.Length; i++) {
            sum += gains[i];
            left += Delay(view, i, 0) * gains[i];
            right += Delay(view, i, 1) * gains[i];
        }
        if (sum > 1e-6) {
            return (left / sum + DecorrelationDelay, right / sum + DecorrelationDelay);
        }
        return (Delay(view, FrontLoudspeaker, 0) + DecorrelationDelay, Delay(view, FrontLoudspeaker, 1) + DecorrelationDelay);
    }

    /// <summary>
    /// What to multiply the gains of an object by so that its level does not depend on how its loudspeakers' BRIRs add up:
    /// the level expected if the BRIRs added as unrelated signals, over the level they really give.
    /// </summary>
    /// <param name="gains">The direct gains of all loudspeakers, then the diffuse gains.</param>
    /// <param name="delayLeft">Left <see cref="DirectDelays"/> of the object.</param>
    internal double CompensationGain(ReadOnlySpan<double> gains, double delayLeft, double delayRight, int view) {
        if (factors == null) {
            return 1;
        }
        int n = Speakers * 2;
        double expected = 0, real = 0;
        for (int ear = 0; ear < 2; ear++) {
            for (int j = 0; j < n; j++) {
                expected += gains[j] * gains[j] * Factor(0, view, j, j, ear);
            }

            // The factors exist for whole delays of the direct path; mix those on each side of the real delay
            double delay = Math.Clamp((ear == 0 ? delayLeft : delayRight) - DecorrelationDelay, 0, factorDelays - 1);
            int whole = Math.Min((int)Math.Floor(delay), factorDelays - 2);
            for (int sample = whole; sample < whole + 2; sample++) {
                double p = 1 - Math.Abs(delay - sample);
                for (int i = 0; i < n; i++) {
                    if (gains[i] == 0) {
                        continue;
                    }
                    double sum = 0;
                    for (int j = 0; j < n; j++) {
                        if (gains[j] != 0) {
                            sum += gains[j] * Factor(sample, view, i, j, ear);
                        }
                    }
                    real += p * gains[i] * sum;
                }
            }
        }
        return Ratio(expected, real);
    }

    /// <summary>
    /// <see cref="CompensationGain"/> for a DirectSpeakers channel, which has no diffuse part and whose level
    /// therefore does not depend on its delay.
    /// </summary>
    internal double CompensationGainDirect(ReadOnlySpan<double> gains, int view) {
        if (factors == null) {
            return 1;
        }
        double expected = 0, real = 0;
        for (int ear = 0; ear < 2; ear++) {
            for (int i = 0; i < gains.Length; i++) {
                if (gains[i] == 0) {
                    continue;
                }
                expected += gains[i] * gains[i] * Factor(0, view, i, i, ear);
                double sum = 0;
                for (int j = 0; j < gains.Length; j++) {
                    if (gains[j] != 0) {
                        sum += gains[j] * Factor(0, view, i, j, ear);
                    }
                }
                real += gains[i] * sum;
            }
        }
        return Ratio(expected, real);
    }

    static double Ratio(double expectedPower, double realPower) {
        // Rounding can leave a silent sound with a power just below zero, which must not become NaN
        double real = Math.Sqrt(Math.Max(realPower, 0));
        return real < 1e-6 ? 1 : Math.Sqrt(Math.Max(expectedPower, 0)) / real;
    }

    double Factor(int delay, int view, int i, int j, int ear) {
        int n = Speakers * 2;
        return factors![(((long)(delay * views.Length + view) * n + i) * n + j) * 2 + ear];
    }

    static void Check(bool condition, string message) {
        if (!condition) {
            throw new InvalidDataException($"BEAR data file error: {message}");
        }
    }

    static float[] ReadAll(Tensorfile file, JsonElement array, int[] expectedShape, string name) {
        int[] shape = Tensorfile.Shape(array);
        Check(shape.Length == expectedShape.Length, $"{name} must have {expectedShape.Length} dimensions");
        long count = 1;
        for (int d = 0; d < shape.Length; d++) {
            Check(shape[d] == expectedShape[d], $"{name} axis {d} is wrong size");
            count *= shape[d];
        }
        float[] values = new float[count];
        file.Read(array, 0, values);
        return values;
    }

    static float[][] ReadRows(Tensorfile file, JsonElement array, int rows, int rowLength) {
        float[][] result = new float[rows][];
        for (int row = 0; row < rows; row++) {
            result[row] = new float[rowLength];
            file.Read(array, (long)row * rowLength, result[row]);
        }
        return result;
    }

    static EarLayout LoadLayout(JsonElement layout) {
        static PolarPosition Position(JsonElement position) => new(position.GetProperty("azimuth").GetDouble(),
            position.GetProperty("elevation").GetDouble(), position.GetProperty("distance").GetDouble());

        List<EarChannel> channels = [];
        foreach (JsonElement channel in layout.GetProperty("channels").EnumerateArray()) {
            JsonElement azimuth = channel.GetProperty("az_range"), elevation = channel.GetProperty("el_range");
            channels.Add(new(channel.GetProperty("name").GetString()!, Position(channel.GetProperty("polar_position")),
                Position(channel.GetProperty("polar_nominal_position")), (azimuth[0].GetDouble(), azimuth[1].GetDouble()),
                (elevation[0].GetDouble(), elevation[1].GetDouble()), channel.GetProperty("is_lfe").GetBoolean()));
        }
        return new(layout.GetProperty("name").GetString()!, channels);
    }
}
