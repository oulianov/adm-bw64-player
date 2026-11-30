namespace AdmBw64Player.Dodo;

// The contents of dodo.json, see FilterFiles. Complex gains are [real, imaginary] pairs, one per band of the
// 77-band filterbank. Positions in the Atmos cube are [x to the right, y to the front, z up], each -1 to 1 (z 0 to 1);
// positions in the room of objects with a size are [x from the left, y from the front, z from the floor], each 0 to 1.

sealed class DodoFile {
    public const string CurrentFormat = "admbw64-player/dodo/1";

    public required string Format { get; init; }
    public required int SampleRate { get; init; }
    public required DodoHeadFile Head { get; init; }
    // In the order of the renderer's own mode numbers: off, near, far, mid
    public required DodoRoomFile[] Rooms { get; init; }
    public required DodoReverbFile Reverb { get; init; }
    // Gain of the LFE per band, the same for both ears
    public required float[] Lfe { get; init; }
    // Cube positions of the bed loudspeakers L, R, C, LFE, Ls, Rs, Lss, Rss, Lrs, Rrs, Ltm, Rtm
    public required float[][] BedPositions { get; init; }
    public required DodoSizeFile Size { get; init; }
    public required DodoDecorrelatorFile Decorrelator { get; init; }
    public required DodoLimiterFile Limiter { get; init; }
    public required DodoFilterbankFile Filterbank { get; init; }
}

sealed class DodoHeadFile {
    public required float DistanceFactor { get; init; }
    public required float LoudnessCorrection { get; init; }
    // The near mode has no distance (no level loss, no reverb)
    public required bool NearIsDry { get; init; }
    // Half the distance between the ears in metres: for the delay, its part around the head, the level, and its part around the head
    public required float RadiusDelay { get; init; }
    public required float RadiusDelayAround { get; init; }
    public required float RadiusGain { get; init; }
    public required float RadiusGainAround { get; init; }
    // Extra path to each ear around the head, in head diameters, as weights of the 36 direction functions
    public required float[] AroundLeft { get; init; }
    public required float[] AroundRight { get; init; }
    // Per band: 1 takes the next of the steps (radians per sample of delay), 0 repeats the last step, 2 keeps the phase of the band before
    public required int[] PhaseCodes { get; init; }
    public required float[] PhaseSteps { get; init; }
    // Per direction function, the complex gain of each band
    public required float[][][] Left { get; init; }
    public required float[][][] Right { get; init; }
}

sealed class DodoRoomFile {
    public required string Mode { get; init; }
    // Bounds of the room in scaled units
    public required float FrontMin { get; init; }
    public required float FrontMax { get; init; }
    public required float LeftMin { get; init; }
    public required float LeftMax { get; init; }
    public required float UpMin { get; init; }
    public required float UpMax { get; init; }
    // Metres per scaled unit, and its inverse
    public required float DistanceScale { get; init; }
    public required float InverseDistanceScale { get; init; }
    // What a cube coordinate is multiplied by, per axis
    public required float LeftScale { get; init; }
    public required float UpScale { get; init; }
    public required float FrontScale { get; init; }
    // Closer than this, a source loses its direction
    public required float MinDistance { get; init; }
}

sealed class DodoReverbFile {
    // The all-pass filters the reverb's input goes through, delays in slots of the filterbank
    public required DodoAllpassFile[] Allpass { get; init; }
    // Bands the reverb works in, from the lowest
    public required int Bands { get; init; }
    // Delay of each of the four lines, and where the output is read, in slots
    public required int[] LineDelays { get; init; }
    public required int OutputDelay { get; init; }
    // From line (row) to line (column)
    public required float[][] Feedback { get; init; }
    // Per line, the complex gain of each band around the loop
    public required float[][][] LineGains { get; init; }
    // Per line, its output filter times its way to each ear
    public required float[][][] ToLeft { get; init; }
    public required float[][][] ToRight { get; init; }
}

sealed class DodoAllpassFile {
    public required int Delay { get; init; }
    public required float Coefficient { get; init; }
}

sealed class DodoSizeFile {
    // Room positions of the loudspeakers objects with a size are handed to
    public required float[][] Speakers { get; init; }
    // Per loudspeaker, the decorrelator output added to it (-1 for none) and its sign
    public required DodoSizeFeedFile[] Decorrelation { get; init; }
    // Named constants of the spread, see DodoSpread.ConstantNames
    public required Dictionary<string, float> Constants { get; init; }
    // Pairs of a size asked for and the size that counts, between which the latter is linear
    public required float[][] Map { get; init; }
    // Per wall (left, right, front, back, ceiling), how much each loudspeaker is on it
    public required float[][] Walls { get; init; }
    // How an object spreads along x and y: per position, per size, a value for each loudspeaker
    public required float[][][] AlongX { get; init; }
    public required float[][][] AlongY { get; init; }
    // And along z: per height, per size, a value for the floor and one for the ceiling
    public required float[][][] Up { get; init; }
}

sealed class DodoSizeFeedFile {
    public required int Output { get; init; }
    public required float Sign { get; init; }
}

sealed class DodoDecorrelatorFile {
    // Lengths in samples
    public required int Block { get; init; }
    public required int PreDelay { get; init; }
    public required int[] AllPassDelays { get; init; }
    public required float FastPole { get; init; }
    public required float SlowPole { get; init; }
    public required float HighPassPole { get; init; }
    public required float ReleasePole { get; init; }
    // Per all-pass stage, the coefficient of each of the four lanes
    public required float[][] Coefficients { get; init; }
}

sealed class DodoLimiterFile {
    public required float SlowBuild { get; init; }
    public required float SlowRecover { get; init; }
    public required float FastRelease { get; init; }
    public required float Knee { get; init; }
    // The crossfade of a gain change over a sub-block
    public required float[] Window { get; init; }
}

sealed class DodoFilterbankFile {
    public required float[] QmfPrototype { get; init; }
    public required float[] Hybrid8 { get; init; }
    public required float[] Hybrid4 { get; init; }
    // Where each of the 16 hybrid bands comes from
    public required DodoHybridBandFile[] HybridBands { get; init; }
}

sealed class DodoHybridBandFile {
    public required int QmfBand { get; init; }
    public required int SubBand { get; init; }
    public required bool Conjugated { get; init; }
}
