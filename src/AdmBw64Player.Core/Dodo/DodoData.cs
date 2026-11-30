namespace AdmBw64Player.Dodo;

/// <summary>
/// How a channel is rendered to headphones, with the numbering of the Dodo "dbmd" chunk.
/// </summary>
public enum BinauralRenderMode {
    /// <summary>No virtual room: a plain left-right pan.</summary>
    Off,
    Near,
    Far,
    Mid
}

/// <summary>
/// The room of one render mode: where positions of the Atmos cube land, and how far away that is.
/// </summary>
/// <param name="FrontMin">Bounds of the room, in the units positions are scaled to.</param>
/// <param name="DistanceScale">Metres per unit of scaled position.</param>
/// <param name="LeftScale">What a cube coordinate is multiplied by, per axis.</param>
/// <param name="MinDistance">Closer than this, a source loses its direction.</param>
readonly record struct DodoRoom(float FrontMin, float FrontMax, float LeftMin, float LeftMax, float UpMin, float UpMax,
    float DistanceScale, float InverseDistanceScale, float LeftScale, float UpScale, float FrontScale, float MinDistance);

/// <summary>
/// The tuning of the headphone virtualizer, read from dodo.json in a folder that is never part of the repository
/// (see <see cref="FilterFiles"/> and <see cref="DodoFile"/>).
/// </summary>
public sealed class DodoData {
    /// <summary>
    /// Bands of the hybrid filterbank: 16 sub-bands of the three lowest QMF bands, then QMF bands 3 to 63.
    /// </summary>
    internal const int Bands = 77;

    /// <summary>
    /// Number of functions of the direction the head filters are a weighted sum of.
    /// </summary>
    internal const int Directions = 36;

    internal const int ReverbLines = 4;

    /// <summary>
    /// Sample rate the tuning is for, in Hz.
    /// </summary>
    public int SampleRate { get; }

    // Head filters: per direction function, a complex gain per band as interleaved real and imaginary parts
    internal float[][] HeadLeft { get; }
    internal float[][] HeadRight { get; }
    // Extra path to each ear around the head, in head diameters, as weights of the direction functions
    internal float[] ResidualDelayLeft { get; }
    internal float[] ResidualDelayRight { get; }
    // The phase of the later ear grows from band to band: per band, 1 takes the next step from PhaseSteps, 0 repeats
    // the last step, 2 keeps the phase of the band before. Steps are radians per sample of delay.
    internal int[] PhaseCodes { get; }
    internal float[] PhaseSteps { get; }
    // Half the distance between the ears in metres: for the delay, its part around the head, the level, and its part around the head
    internal float HeadRadiusDelay { get; }
    internal float HeadRadiusDelayResidual { get; }
    internal float HeadRadiusGain { get; }
    internal float HeadRadiusGainResidual { get; }
    internal float[] Lfe { get; }
    // Cube positions (x right, y front, z up) of the bed loudspeakers L, R, C, LFE, Ls, Rs, Lss, Rss, Lrs, Rrs, Ltm, Rtm
    internal (float X, float Y, float Z)[] BedPositions { get; }

    internal float DistanceFactor { get; }
    internal float LoudnessCorrection { get; }
    internal bool NearIsDry { get; }
    // Indexed by the renderer's own mode numbers: 0 off, 1 near, 2 far, 3 mid
    internal DodoRoom[] Rooms { get; }

    internal int[] AllpassDelays { get; }
    internal float[] AllpassCoefficients { get; }
    internal int ReverbBands { get; }
    internal int[] ReverbDelays { get; }
    internal int ReverbOutputDelay { get; }
    // From line (row) to line (column)
    internal float[] ReverbFeedback { get; }
    // Per line and band, as interleaved real and imaginary parts
    internal float[][] ReverbGains { get; }
    // Per ear and line: the line's output filter times its way to the ear, per band, interleaved real and imaginary parts
    internal float[][][] ReverbOutput { get; }

    // For objects with a size, see DodoSpread. Where the loudspeakers are that such objects are handed to: x from the
    // left, y from the front, z from the floor, all 0 to 1
    internal (float X, float Y, float Z)[] SpreadSpeakers { get; }
    // Pairs of a size asked for and the size that counts, between which the latter is linear
    internal float[] SizeMap { get; }
    // Per wall (left, right, front, back, ceiling), whether each loudspeaker is on it
    internal float[] SpreadWalls { get; }
    // How an object spreads along x, y and z: per position and, inside it, per size, a value for each loudspeaker
    // (x, y) or for the floor and the ceiling (z)
    internal float[] SpreadX { get; }
    internal float[] SpreadY { get; }
    internal float[] SpreadZ { get; }
    // Per loudspeaker, which output of the decorrelator is added to what it is handed (-1 for none) and with which
    // sign; a loudspeaker that gets one has its direct sound lowered for it
    internal (int Output, float Sign)[] SpreadDecorrelation { get; }
    internal float[] SpreadConstants { get; }
    // The decorrelator at the tuning's rate, see DodoDecorrelator: its block, pre-delay and all-pass delays in
    // samples; the poles of its fast and slow followers, high-pass and release; the coefficient of each all-pass
    // stage and lane
    internal int[] DecorrelatorDelays { get; }
    internal float[] DecorrelatorPoles { get; }
    internal float[] DecorrelatorCoefficients { get; }

    // What the output limiter is described by at 48 kHz, see DodoLimiter
    internal float[] Limiter { get; }

    internal float[] QmfPrototype { get; }
    internal float[] HybridFilter8 { get; }
    internal float[] HybridFilter4 { get; }
    internal (int QmfBand, int SubBand, bool Conjugated)[] HybridBands { get; }

    /// <summary>
    /// The file in a filter folder the tuning is read from.
    /// </summary>
    public const string FileName = "dodo.json";

    /// <summary>
    /// Read the tuning from the dodo.json file of a folder.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file is missing; the message names it.</exception>
    /// <exception cref="InvalidDataException">The file does not hold what is expected; the message names it and what is wrong.</exception>
    public static DodoData Load(string folder) => new(Path.Combine(folder, FileName));

    readonly string path;

    DodoData(string path) {
        this.path = path;
        DodoFile file = FilterFiles.ReadJson<DodoFile>(path, DodoFile.CurrentFormat, contents => contents.Format);
        SampleRate = file.SampleRate;
        Check(SampleRate > 0, "sampleRate");

        DodoHeadFile head = file.Head;
        DistanceFactor = head.DistanceFactor;
        LoudnessCorrection = head.LoudnessCorrection;
        NearIsDry = head.NearIsDry;
        (HeadRadiusDelay, HeadRadiusDelayResidual, HeadRadiusGain, HeadRadiusGainResidual) = (head.RadiusDelay, head.RadiusDelayAround, head.RadiusGain, head.RadiusGainAround);
        Check(head.AroundLeft.Length == Directions && head.AroundRight.Length == Directions, $"head.aroundLeft and head.aroundRight need {Directions} values");
        (ResidualDelayLeft, ResidualDelayRight) = (head.AroundLeft, head.AroundRight);
        Check(head.Left.Length == Directions && head.Right.Length == Directions, $"head.left and head.right need {Directions} direction functions");
        HeadLeft = [.. head.Left.Select(gains => Complex(gains, Bands, "head.left"))];
        HeadRight = [.. head.Right.Select(gains => Complex(gains, Bands, "head.right"))];
        Check(head.PhaseCodes.Length <= Bands && head.PhaseCodes.All(code => code is >= 0 and <= 2) &&
            head.PhaseSteps.Length == head.PhaseCodes.Count(code => code == 1), "head.phaseCodes needs codes of 0 to 2, with a step for each 1");
        (PhaseCodes, PhaseSteps) = (head.PhaseCodes, head.PhaseSteps);

        string[] modes = ["off", "near", "far", "mid"];
        Check(file.Rooms.Select(room => room.Mode).SequenceEqual(modes), "rooms needs the modes off, near, far and mid in that order");
        Rooms = [.. file.Rooms.Select(room => new DodoRoom(room.FrontMin, room.FrontMax, room.LeftMin, room.LeftMax, room.UpMin, room.UpMax,
            room.DistanceScale, room.InverseDistanceScale, room.LeftScale, room.UpScale, room.FrontScale, room.MinDistance))];

        DodoReverbFile reverb = file.Reverb;
        Check(reverb.Allpass.All(section => section.Delay >= 1), "reverb.allpass needs delays of a slot or more");
        AllpassDelays = [.. reverb.Allpass.Select(section => section.Delay)];
        AllpassCoefficients = [.. reverb.Allpass.Select(section => section.Coefficient)];
        Check(reverb.Bands is >= 0 and <= Bands, $"reverb.bands needs 0 to {Bands}");
        ReverbBands = reverb.Bands;
        Check(reverb.LineDelays.Length == ReverbLines && reverb.LineDelays.All(delay => delay >= 1) && reverb.OutputDelay >= 0,
            $"reverb.lineDelays needs {ReverbLines} delays of a slot or more, and outputDelay none below 0");
        (ReverbDelays, ReverbOutputDelay) = (reverb.LineDelays, reverb.OutputDelay);
        Check(reverb.Feedback.Length == ReverbLines && reverb.Feedback.All(row => row.Length == ReverbLines), $"reverb.feedback needs {ReverbLines} rows of {ReverbLines}");
        ReverbFeedback = [.. reverb.Feedback.SelectMany(row => row)];
        Check(reverb.LineGains.Length == ReverbLines && reverb.ToLeft.Length == ReverbLines && reverb.ToRight.Length == ReverbLines,
            $"reverb.lineGains, toLeft and toRight need {ReverbLines} lines");
        ReverbGains = [.. reverb.LineGains.Select(gains => Complex(gains, Bands, "reverb.lineGains"))];
        ReverbOutput = [[.. reverb.ToLeft.Select(gains => Complex(gains, Bands, "reverb.toLeft"))], [.. reverb.ToRight.Select(gains => Complex(gains, Bands, "reverb.toRight"))]];

        Check(file.Lfe.Length <= Bands, $"lfe has more than {Bands} bands");
        Lfe = new float[Bands];
        file.Lfe.CopyTo(Lfe, 0);
        Check(file.BedPositions.Length > 0, "bedPositions is empty");
        BedPositions = [.. file.BedPositions.Select(position => Point(position, "bedPositions"))];

        DodoSizeFile size = file.Size;
        SpreadSpeakers = [.. size.Speakers.Select(position => Point(position, "size.speakers"))];
        Check(size.Decorrelation.Length == SpreadSpeakers.Length && size.Decorrelation.All(feed =>
            feed.Output >= -1 && feed.Output < DodoDecorrelator.Outputs && (feed.Output < 0 || Math.Abs(feed.Sign) == 1)),
            "size.decorrelation needs a decorrelator output and a sign of 1 or -1 per loudspeaker");
        SpreadDecorrelation = [.. size.Decorrelation.Select(feed => (feed.Output, feed.Sign))];
        Check(size.Constants.Count == DodoSpread.ConstantNames.Length && DodoSpread.ConstantNames.All(size.Constants.ContainsKey),
            "size.constants needs " + string.Join(", ", DodoSpread.ConstantNames));
        SpreadConstants = [.. DodoSpread.ConstantNames.Select(name => size.Constants[name])];
        Check(size.Map.All(pair => pair.Length == 2), "size.map needs pairs");
        SizeMap = [.. size.Map.SelectMany(pair => pair)];
        Check(size.Walls.Length == 5 && size.Walls.All(wall => wall.Length == SpreadSpeakers.Length), "size.walls needs five walls of a value per loudspeaker");
        SpreadWalls = [.. size.Walls.SelectMany(wall => wall)];
        SpreadX = Flat(size.AlongX, SpreadSpeakers.Length, "size.alongX");
        SpreadY = Flat(size.AlongY, SpreadSpeakers.Length, "size.alongY");
        SpreadZ = Flat(size.Up, 2, "size.up");

        DodoDecorrelatorFile decorrelator = file.Decorrelator;
        Check(decorrelator.Block > 0 && decorrelator.PreDelay > 0 && decorrelator.AllPassDelays.Length == DodoDecorrelator.Outputs &&
            decorrelator.AllPassDelays.All(delay => delay > 0), $"decorrelator needs a block, a pre-delay and {DodoDecorrelator.Outputs} all-pass delays above 0");
        DecorrelatorDelays = [decorrelator.Block, decorrelator.PreDelay, .. decorrelator.AllPassDelays];
        DecorrelatorPoles = [decorrelator.FastPole, decorrelator.SlowPole, decorrelator.HighPassPole, decorrelator.ReleasePole];
        Check(decorrelator.Coefficients.Length == DodoDecorrelator.Outputs && decorrelator.Coefficients.All(stage => stage.Length == DodoDecorrelator.Outputs),
            $"decorrelator.coefficients needs {DodoDecorrelator.Outputs} stages of {DodoDecorrelator.Outputs} lanes");
        DecorrelatorCoefficients = [.. decorrelator.Coefficients.SelectMany(stage => stage)];

        DodoLimiterFile limiter = file.Limiter;
        Check(limiter.Window.Length == DodoLimiter.Delay, $"limiter.window needs {DodoLimiter.Delay} values");
        Limiter = [limiter.SlowBuild, limiter.SlowRecover, limiter.FastRelease, limiter.Knee, .. limiter.Window];

        DodoFilterbankFile filterbank = file.Filterbank;
        Check(filterbank.QmfPrototype.Length == 640 && filterbank.Hybrid8.Length == 13 && filterbank.Hybrid4.Length == 13,
            "filterbank needs a prototype of 640 taps and hybrid filters of 13");
        (QmfPrototype, HybridFilter8, HybridFilter4) = (filterbank.QmfPrototype, filterbank.Hybrid8, filterbank.Hybrid4);
        Check(filterbank.HybridBands.Length == 16, "filterbank.hybridBands needs 16 bands");
        HybridBands = new (int, int, bool)[16];
        bool[] seen = new bool[16];
        for (int i = 0; i < 16; i++) {
            (int qmf, int sub) = (filterbank.HybridBands[i].QmfBand, filterbank.HybridBands[i].SubBand);
            int slot = qmf == 0 ? sub : 8 + (qmf - 1) * 4 + sub;
            Check(qmf is >= 0 and <= 2 && sub >= 0 && sub < (qmf == 0 ? 8 : 4) && !seen[slot], "filterbank.hybridBands needs each hybrid sub-band once");
            seen[slot] = true;
            HybridBands[i] = (qmf, sub, filterbank.HybridBands[i].Conjugated);
        }
    }

    void Check(bool condition, string problem) {
        if (!condition) {
            throw new InvalidDataException($"{path}: {problem}.");
        }
    }

    /// <summary>
    /// Complex gains given as [real, imaginary] pairs, as interleaved real and imaginary parts.
    /// </summary>
    float[] Complex(float[][] pairs, int count, string what) {
        Check(pairs.Length == count && pairs.All(pair => pair.Length == 2), $"{what} needs {count} pairs of a real and an imaginary part");
        return [.. pairs.SelectMany(pair => pair)];
    }

    (float, float, float) Point(float[] position, string what) {
        Check(position.Length == 3, $"{what} needs three coordinates per position");
        return (position[0], position[1], position[2]);
    }

    /// <summary>
    /// A table of rows of rows, as one array: the outer index first.
    /// </summary>
    float[] Flat(float[][][] table, int columns, string what) {
        Check(table.Length > 0 && table.All(rows => rows.Length == table[0].Length && rows.All(row => row.Length == columns)),
            $"{what} needs rows of the same number of rows of {columns} values");
        return [.. table.SelectMany(rows => rows.SelectMany(row => row))];
    }
}
