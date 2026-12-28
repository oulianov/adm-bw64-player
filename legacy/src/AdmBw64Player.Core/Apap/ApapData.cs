using AdmBw64Player.Ear;

namespace AdmBw64Player.Apap;

/// <summary>
/// What a preset says about one loudspeaker of the bed: where its virtual loudspeaker is, how loud it is, and how
/// much more direct sound than room it gets.
/// </summary>
/// <param name="Direction">Unit vector towards the virtual loudspeaker, X right, Y front, Z up.</param>
/// <param name="Gain">Linear gain.</param>
/// <param name="DirectToRoom">Added to the preset's direct-to-room ratio, in dB.</param>
/// <param name="Distance">In metres; 0 for what is at the head.</param>
readonly record struct ChannelOverride(Vec3 Direction, double Gain, double DirectToRoom, double Distance);

/// <summary>
/// The filters and the preset of the "Apap" render mode, read from apap.json and its WAVE files in a folder that is
/// never part of the repository (see <see cref="FilterFiles"/> and <see cref="ApapFile"/>): head filters measured on
/// a grid of directions, early room responses per azimuth, one late reverb, and the preset that places the bed's
/// virtual loudspeakers.
/// </summary>
public sealed class ApapData {
    // The delay every sound goes through after its head filter reads between samples with a short low-pass kernel
    // (measured on the unit with a filter set whose delays are all zero): a sinc of this cutoff, as a fraction of half
    // the sample rate, under a Kaiser window. Assumed from a fit of the measured 11 taps, which it meets within 5e-6.
    internal const int DelayKernelHalf = 5;
    const double delayKernelCutoff = 0.9, delayKernelBeta = 7.88, delayKernelWindowHalf = 5.5;

    // The early room response fades out over its last samples while the late reverb fades in (measured: a raised
    // cosine of this length that ends this many samples before the end of the early response)
    const int earlyFadeLength = 101, earlyFadeBeforeEnd = 5;

    /// <summary>
    /// Sample rate the filters are for, in Hz.
    /// </summary>
    public int SampleRate { get; }

    /// <summary>
    /// Samples between a sound going in and coming out: the lead-in of the head filters and the centre of the delay kernel.
    /// </summary>
    internal int Latency { get; }

    /// <summary>
    /// Length of a head filter once the delay kernel is applied.
    /// </summary>
    internal int KernelLength { get; }

    // Per measured direction: the left ear's filter, then the right ear's, with the delay kernel applied
    internal float[][] HeadKernels { get; }
    // What the head filters are scaled by, to undo the level their set was stored with
    internal double DirectNorm { get; }

    // Per azimuth of the early room: the left ear's response, then the right ear's, already faded out
    internal float[][] Early { get; }
    internal int EarlyLength { get; }
    // The late reverb per ear, already faded in
    internal float[][] Late { get; }

    // Loudspeakers of the bed by channel label, and what applies to a sound at the head
    internal IReadOnlyDictionary<int, ChannelOverride> Overrides { get; }
    internal ChannelOverride Head { get; }
    // How a sound that is not a loudspeaker of the bed is moved along with the bed
    internal ApapLayout Layout { get; }
    // Direct-to-room ratio of the preset in dB, and whether it has a room at all
    internal double DirectToRoom { get; }
    internal bool Room { get; }
    internal double LfeLowPass { get; }
    // Per channel label, the delays of the all-pass filters its reverb send goes through; empty without the optional file
    internal IReadOnlyDictionary<int, int[]> DecorrelationDelays { get; }
    internal double DecorrelationCoefficient { get; }

    readonly Vec3[] directions;
    // Three corners per triangle of the measured directions, and the inverse of the matrix of its corners
    readonly int[] triangles;
    readonly double[] inverses;
    // Triangles near each cell of a grid of directions, to find the triangle of a direction without trying them all
    readonly int[][] cells;
    const int cellDegrees = 10, cellsAround = 360 / cellDegrees, cellsUp = 180 / cellDegrees;
    readonly double[] earlyAzimuths;

    /// <summary>
    /// The file in a filter folder the mode is read from; it names the WAVE files of its impulse responses.
    /// </summary>
    public const string FileName = "apap.json";

    /// <summary>
    /// Read the filters and the preset from the apap.json file of a folder and the WAVE files it names.
    /// </summary>
    /// <exception cref="FileNotFoundException">A file is missing; the message names it.</exception>
    /// <exception cref="InvalidDataException">A file is not what it should be; the message names it and what is wrong.</exception>
    public static ApapData Load(string folder) => new(folder);

    ApapData(string folder) {
        string path = Path.Combine(folder, FileName);
        ApapFile file = FilterFiles.ReadJson<ApapFile>(path, ApapFile.CurrentFormat, contents => contents.Format);
        void Check(bool condition, string problem) {
            if (!condition) {
                throw new InvalidDataException($"{path}: {problem}.");
            }
        }
        SampleRate = file.SampleRate;
        Check(SampleRate > 0, "sampleRate needs a rate");
        Room = file.Room;
        DirectToRoom = file.DirectToRoom;
        LfeLowPass = file.LfeLowPass;

        static ChannelOverride Override(ApapSpeakerFile speaker) =>
            new(ApapLayout.Direction(speaker.Azimuth, speaker.Elevation), speaker.Gain, speaker.DirectToRoomAdjustment, speaker.Distance);
        Check(file.Speakers.Select(speaker => speaker.Label).Distinct().Count() == file.Speakers.Length &&
            file.Speakers.All(speaker => speaker.Label != ApapLayout.HeadLabel), "speakers needs each channel label once, and not the head's");
        Dictionary<int, ChannelOverride> overrides = file.Speakers.ToDictionary(speaker => speaker.Label, Override);
        Overrides = overrides;
        Layout = new(overrides);
        Head = file.AtHead is { } atHead ? Override(atHead) : Layout.Head;

        // Head filters
        ApapHeadFiltersFile head = file.HeadFilters;
        int count = head.Directions.Length;
        Check(count > 0 && head.Length > 0 && head.Directions.All(direction => direction.Length == 2) && head.DiffuseFieldPowerRms > 0 && head.ModelingDelay >= 0,
            "headFilters needs a length, a modelling delay, a power and [azimuth, elevation] per filter");
        float[][] headTaps = FilterFiles.ReadWave(Path.Combine(folder, head.File), 2, SampleRate, count * head.Length);
        Latency = head.ModelingDelay + DelayKernelHalf;
        DirectNorm = 1 / head.DiffuseFieldPowerRms;
        KernelLength = head.Length + 2 * DelayKernelHalf;
        double[] delayKernel = DelayKernel();
        HeadKernels = new float[count][];
        directions = new Vec3[count];
        for (int i = 0; i < count; i++) {
            directions[i] = ApapLayout.Direction(head.Directions[i][0], head.Directions[i][1]);
            float[] kernel = HeadKernels[i] = new float[2 * KernelLength];
            for (int ear = 0; ear < 2; ear++) {
                ReadOnlySpan<float> taps = headTaps[ear].AsSpan(i * head.Length, head.Length);
                for (int n = 0; n < KernelLength; n++) {
                    double sum = 0;
                    for (int k = Math.Max(0, n - head.Length + 1); k < delayKernel.Length && k <= n; k++) {
                        sum += delayKernel[k] * taps[n - k];
                    }
                    kernel[ear * KernelLength + n] = (float)sum;
                }
            }
        }
        Check(head.Triangles.Length > 0 && head.Triangles.All(corners => corners.Length == 3 && corners.All(corner => corner >= 0 && corner < count)),
            "headFilters.triangles needs three of its directions per triangle");
        triangles = [.. head.Triangles.SelectMany(corners => corners)];
        inverses = new double[triangles.Length * 3];
        for (int t = 0; t < triangles.Length / 3; t++) {
            Check(ApapLayout.Invert(directions[triangles[t * 3]], directions[triangles[t * 3 + 1]], directions[triangles[t * 3 + 2]], inverses.AsSpan(t * 9, 9)),
                $"headFilters.triangles has a flat triangle ({t})");
        }
        cells = BuildCells();

        // The room: early responses per azimuth that hand over to one late reverb
        ApapEarlyFile early = file.EarlyResponses;
        ApapResponseFile late = file.LateReverb;
        Check(early.Azimuths.Length > 0 && early.Length > earlyFadeLength + earlyFadeBeforeEnd && late.Length >= early.Length,
            "earlyResponses and lateReverb need early responses per azimuth and a late reverb at least as long");
        float[][] earlyTaps = FilterFiles.ReadWave(Path.Combine(folder, early.File), 2, SampleRate, early.Azimuths.Length * early.Length);
        float[][] lateTaps = FilterFiles.ReadWave(Path.Combine(folder, late.File), 2, SampleRate, late.Length);
        EarlyLength = early.Length;
        int fadeStart = early.Length - earlyFadeBeforeEnd - earlyFadeLength;
        float[] keep = new float[late.Length];
        for (int n = 0; n < keep.Length; n++) {
            double cosine = Math.Cos(Math.PI / 2 * Math.Clamp((n - fadeStart) / (double)earlyFadeLength, 0, 1));
            keep[n] = (float)(cosine * cosine);
        }
        Early = new float[early.Azimuths.Length][];
        earlyAzimuths = new double[early.Azimuths.Length];
        for (int i = 0; i < Early.Length; i++) {
            earlyAzimuths[i] = early.Azimuths[i];
            float[] response = Early[i] = new float[2 * early.Length];
            for (int ear = 0; ear < 2; ear++) {
                for (int n = 0; n < early.Length; n++) {
                    response[ear * early.Length + n] = earlyTaps[ear][i * early.Length + n] * keep[n];
                }
            }
        }
        Late = [new float[late.Length], new float[late.Length]];
        for (int ear = 0; ear < 2; ear++) {
            for (int n = 0; n < late.Length; n++) {
                Late[ear][n] = lateTaps[ear][n] * (1 - keep[n]);
            }
        }

        ApapDecorrelationFile decorrelation = file.ReverbSendDecorrelation;
        Check(decorrelation.Delays.Values.All(lengths => lengths.All(length => length >= 1)) && (decorrelation.Delays.Count == 0 || Math.Abs(decorrelation.Coefficient) < 1),
            "reverbSendDecorrelation needs delays of a sample or more and a coefficient under one");
        (DecorrelationCoefficient, DecorrelationDelays) = (decorrelation.Coefficient, decorrelation.Delays);
    }

    /// <summary>
    /// The measured directions around a direction and how much of each makes it up: the corners of the triangle
    /// the direction is in, with weights that add up to one.
    /// </summary>
    /// <param name="direction">A unit vector.</param>
    /// <param name="hint">The triangle found last time for the same source, tried first; updated.</param>
    internal void Locate(Vec3 direction, ref int hint, out int a, out int b, out int c, out double weightA, out double weightB, out double weightC) {
        const double inside = -1e-9;
        int best = -1;
        double bestLowest = double.NegativeInfinity;
        if (hint >= 0 && Lowest(hint, direction) >= inside) {
            best = hint;
        } else {
            double azimuth = Math.Atan2(direction.X, direction.Y) * (180 / Math.PI), elevation = Math.Asin(Math.Clamp(direction.Z, -1, 1)) * (180 / Math.PI);
            int column = Math.Clamp((int)((azimuth + 180) / cellDegrees), 0, cellsAround - 1), row = Math.Clamp((int)((elevation + 90) / cellDegrees), 0, cellsUp - 1);
            foreach (int triangle in cells[row * cellsAround + column]) {
                double lowest = Lowest(triangle, direction);
                if (lowest > bestLowest) {
                    bestLowest = lowest;
                    best = triangle;
                }
            }
            if (bestLowest < inside) {
                // Not in a triangle of its cell, which rounding at a cell's edge can cause: try them all
                for (int triangle = 0; triangle < triangles.Length / 3; triangle++) {
                    double lowest = Lowest(triangle, direction);
                    if (lowest > bestLowest) {
                        bestLowest = lowest;
                        best = triangle;
                    }
                }
            }
        }
        hint = best;

        ReadOnlySpan<double> m = inverses.AsSpan(best * 9, 9);
        weightA = Math.Max(0, m[0] * direction.X + m[1] * direction.Y + m[2] * direction.Z);
        weightB = Math.Max(0, m[3] * direction.X + m[4] * direction.Y + m[5] * direction.Z);
        weightC = Math.Max(0, m[6] * direction.X + m[7] * direction.Y + m[8] * direction.Z);
        double sum = weightA + weightB + weightC;
        weightA /= sum;
        weightB /= sum;
        weightC /= sum;
        a = triangles[best * 3];
        b = triangles[best * 3 + 1];
        c = triangles[best * 3 + 2];
    }

    /// <summary>
    /// The early room response measured closest to an azimuth in degrees, positive to the right.
    /// </summary>
    internal int EarlyIndex(double azimuth) {
        int best = 0;
        double bestDistance = double.PositiveInfinity;
        for (int i = 0; i < earlyAzimuths.Length; i++) {
            double distance = Math.Abs(Math.IEEERemainder(azimuth - earlyAzimuths[i], 360));
            if (distance < bestDistance) {
                bestDistance = distance;
                best = i;
            }
        }
        return best;
    }

    // The smallest of the three amounts of a triangle's corners that make up a direction: negative outside the triangle
    double Lowest(int triangle, Vec3 d) {
        ReadOnlySpan<double> m = inverses.AsSpan(triangle * 9, 9);
        return Math.Min(m[0] * d.X + m[1] * d.Y + m[2] * d.Z, Math.Min(m[3] * d.X + m[4] * d.Y + m[5] * d.Z, m[6] * d.X + m[7] * d.Y + m[8] * d.Z));
    }

    int[][] BuildCells() {
        List<int>[] lists = [.. Enumerable.Range(0, cellsAround * cellsUp).Select(_ => new List<int>())];
        // A cell reaches at most this far from its centre, in degrees, with some margin
        double reach = cellDegrees * Math.Sqrt(2) / 2 + 1;
        for (int t = 0; t < triangles.Length / 3; t++) {
            Vec3 a = directions[triangles[t * 3]], b = directions[triangles[t * 3 + 1]], c = directions[triangles[t * 3 + 2]];
            Vec3 centre = (a + b + c).Normalized;
            double radius = Math.Acos(Math.Clamp(Math.Min(Vec3.Dot(centre, a), Math.Min(Vec3.Dot(centre, b), Vec3.Dot(centre, c))), -1, 1));
            double limit = Math.Cos(Math.Min(Math.PI, radius + reach * Math.PI / 180));
            for (int row = 0; row < cellsUp; row++) {
                for (int column = 0; column < cellsAround; column++) {
                    Vec3 cell = ApapLayout.Direction(-180 + (column + .5) * cellDegrees, -90 + (row + .5) * cellDegrees);
                    if (Vec3.Dot(cell, centre) >= limit) {
                        lists[row * cellsAround + column].Add(t);
                    }
                }
            }
        }
        return [.. lists.Select(list => list.ToArray())];
    }

    static double[] DelayKernel() {
        double[] kernel = new double[2 * DelayKernelHalf + 1];
        for (int i = 0; i < kernel.Length; i++) {
            int n = i - DelayKernelHalf;
            double sinc = n == 0 ? delayKernelCutoff : Math.Sin(Math.PI * delayKernelCutoff * n) / (Math.PI * n);
            double position = n / delayKernelWindowHalf;
            kernel[i] = sinc * Bessel(delayKernelBeta * Math.Sqrt(Math.Max(0, 1 - position * position))) / Bessel(delayKernelBeta);
        }
        return kernel;
    }

    // The modified Bessel function of the first kind and order zero, by its series
    static double Bessel(double x) {
        double sum = 1, term = 1;
        for (int k = 1; k < 64; k++) {
            term *= x / (2 * k) * (x / (2 * k));
            sum += term;
        }
        return sum;
    }
}
