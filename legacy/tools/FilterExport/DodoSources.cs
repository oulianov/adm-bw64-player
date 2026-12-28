using System.Buffers.Binary;
using System.Globalization;
using AdmBw64Player.Dodo;

namespace AdmBw64Player.FilterExport;

/// <summary>
/// Reads the Dodo headphone virtualizer's tuning from what was taken out of Logic Pro's engine (local/dodo/tables):
/// the tuning as the engine's own reader decodes it into memory, with the address it was at so that its pointers can
/// be followed, and text tables dumped from the engine with Ghidra.
/// </summary>
sealed class DodoSources {
    const int bands = 77, directions = 36, lines = 4;
    // The tuning stores every per-band table in groups of four bands
    const int groupBands = 4;

    readonly string tables, blockPath;
    readonly byte[] block;
    readonly ulong blockAddress;

    public static DodoFile Read(string tables) => new DodoSources(tables).File();

    DodoSources(string tables) {
        this.tables = tables;
        blockPath = Path.Combine(tables, "tuning_decoded.bin");
        if (!System.IO.File.Exists(blockPath)) {
            throw new FileNotFoundException($"The Dodo tuning file {blockPath} is missing.", blockPath);
        }
        byte[] file = System.IO.File.ReadAllBytes(blockPath);
        const int header = 40;
        if (file.Length < header) {
            throw new InvalidDataException($"{blockPath} is too short to be the decoded tuning.");
        }
        blockAddress = BinaryPrimitives.ReadUInt64LittleEndian(file);
        block = file[header..];
        if (BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(8)) > (ulong)block.Length) {
            throw new InvalidDataException($"{blockPath} is cut short.");
        }
        reverbAt = Address(BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(16)));
        headAt = Address(BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(24)));
    }

    readonly int reverbAt, headAt;

    DodoFile File() {
        int head = headAt, reverb = reverbAt;
        if (Int(head + 8) != 0) {
            throw new InvalidDataException($"{blockPath} turns on the warp of positions, which is not implemented.");
        }
        string[] modes = ["off", "near", "far", "mid"];
        DodoRoomFile[] rooms = new DodoRoomFile[modes.Length];
        for (int mode = 0; mode < rooms.Length; mode++) {
            int at = head + 0x10 + mode * 0x30;
            rooms[mode] = new() {
                Mode = modes[mode], FrontMin = Float(at), FrontMax = Float(at + 4), LeftMin = Float(at + 8), LeftMax = Float(at + 12),
                UpMin = Float(at + 16), UpMax = Float(at + 20), DistanceScale = Float(at + 24), InverseDistanceScale = Float(at + 28),
                LeftScale = Float(at + 32), UpScale = Float(at + 36), FrontScale = Float(at + 40), MinDistance = Float(at + 44),
            };
        }
        int phaseBands = Int(head + 0x124);
        if (Int(head + 0x154) != directions || phaseBands is < 0 or > bands || Int(head + 0x120) != 0 || Float(head + 0x13c) != 0) {
            throw new InvalidDataException($"{blockPath} holds head filters of a kind that is not implemented.");
        }
        int[] phaseCodes = new int[phaseBands];
        for (int band = 0; band < phaseBands; band++) {
            phaseCodes[band] = Int(Pointer(head + 0x128) + band * 4);
        }
        DodoHeadFile headFile = new() {
            DistanceFactor = Float(head),
            LoudnessCorrection = Float(head + 4),
            NearIsDry = Int(head + 0x15c) != 0,
            RadiusDelay = Float(head + 0x140),
            RadiusDelayAround = Float(head + 0x144),
            RadiusGain = Float(head + 0x148),
            RadiusGainAround = Float(head + 0x14c),
            AroundLeft = Floats(Pointer(head + 0x100), directions),
            AroundRight = Floats(Pointer(head + 0x108), directions),
            PhaseCodes = phaseCodes,
            PhaseSteps = Floats(Pointer(head + 0x130), phaseCodes.Count(code => code == 1)),
            Left = HeadFilters(Pointer(head + 0x110)),
            Right = HeadFilters(Pointer(head + 0x118)),
        };

        int sections = Int(reverb);
        if (sections < 0 || Float(reverb + 0x1c) >= .5f || Int(reverb + 0x5c) != 0) {
            throw new InvalidDataException($"{blockPath} holds a reverb of a kind that is not implemented.");
        }
        int gains = Pointer(reverb + 0x40), outputs = Pointer(reverb + 0x50), toEars = Pointer(reverb + 0x20);
        float[][][] lineGains = new float[lines][][], toLeft = new float[lines][][], toRight = new float[lines][][];
        for (int line = 0; line < lines; line++) {
            lineGains[line] = new float[bands][];
            toLeft[line] = new float[bands][];
            toRight[line] = new float[bands][];
            for (int band = 0; band < bands; band++) {
                int group = band / groupBands, within = band % groupBands;
                // Per group and line: four real parts, then four imaginary parts
                int gain = gains + ((group * lines + line) * 2 * groupBands + within) * 4;
                lineGains[line][band] = [Float(gain), Float(gain + groupBands * 4)];
                float filter = Float(outputs + ((group * lines + line) * groupBands + within) * 4);
                for (int ear = 0; ear < 2; ear++) {
                    // Per group and line: left real, left imaginary, right real, right imaginary, four bands each
                    int way = toEars + (((group * lines + line) * 2 + ear) * 2 * groupBands + within) * 4;
                    (ear == 0 ? toLeft : toRight)[line][band] = [Float(way) * filter, Float(way + groupBands * 4) * filter];
                }
            }
        }
        DodoReverbFile reverbFile = new() {
            Allpass = [.. Enumerable.Range(0, sections).Select(section => new DodoAllpassFile {
                Delay = Int(Pointer(reverb + 8) + section * 4), Coefficient = Float(Pointer(reverb + 0x10) + section * 4) })],
            Bands = Math.Min(Int(reverb + 0x7c), bands),
            LineDelays = [.. Enumerable.Range(0, lines).Select(line => Int(Pointer(reverb + 0x30) + line * 4))],
            OutputDelay = Int(reverb + 0x38),
            Feedback = [.. Enumerable.Range(0, lines).Select(from => Floats(Pointer(reverb + 0x48) + from * lines * 4, lines))],
            LineGains = lineGains,
            ToLeft = toLeft,
            ToRight = toRight,
        };

        // The LFE has a filter for the lowest bands only, the same for both ears
        float[] lfe = new float[bands];
        Text("lfe_response.txt", -1).CopyTo(lfe, 0);
        // Three rows of the same length: x from left to right, y from front to back, z; no entry for the first loudspeaker, front left
        double[] bed = Doubles("bed_positions.txt", -1);
        if (bed.Length == 0 || bed.Length % 3 != 0) {
            throw new InvalidDataException($"{Path.Combine(tables, "bed_positions.txt")} does not hold three rows of positions.");
        }
        int speakers = bed.Length / 3;
        float[][] bedPositions = [[-1, 1, 0], .. Enumerable.Range(0, speakers).Select(speaker => new float[] {
            (float)(bed[speaker] * 2 - 1), (float)(1 - bed[speakers + speaker] * 2), (float)bed[speakers * 2 + speaker] })];

        float[] spreadSpeakers = Text("size_speakers.txt", -1);
        int count = spreadSpeakers.Length / 3;
        float[] decorrelated = Text("size_decorrelated.txt", count * 2);
        float[] constants = Text("size_constants.txt", DodoSpread.ConstantNames.Length);
        float[] delays = Text("size_decorr_delays.txt", -1), poles = Text("size_decorr_poles.txt", -1), coefficients = Text("size_decorr_coefficients.txt", 16);
        float[] map = Text("size_map.txt", -1), walls = Text("size_wall_factors.txt", 5 * count);
        float[] limiter = Text("limiter.txt", DodoLimiter.TableLength);
        float[] hybridBands = Text("hybrid_bands.txt", 16 * 3);
        int sizes = (int)constants[Array.IndexOf(DodoSpread.ConstantNames, "sizeSteps")];

        return new DodoFile {
            Format = DodoFile.CurrentFormat,
            SampleRate = Int(head + 0x158),
            Head = headFile,
            Rooms = rooms,
            Reverb = reverbFile,
            Lfe = lfe,
            BedPositions = bedPositions,
            Size = new() {
                Speakers = Rows(spreadSpeakers, 3),
                Decorrelation = [.. Enumerable.Range(0, count).Select(k => new DodoSizeFeedFile { Output = (int)decorrelated[k * 2], Sign = decorrelated[k * 2 + 1] })],
                Constants = DodoSpread.ConstantNames.Select((name, i) => (name, constants[i])).ToDictionary(),
                Map = Rows(map, 2),
                Walls = Rows(walls, count),
                AlongX = [.. Rows(Text("size_axis_x.txt", -1), count).Chunk(sizes)],
                AlongY = [.. Rows(Text("size_axis_y.txt", -1), count).Chunk(sizes)],
                Up = [.. Rows(Text("size_axis_z.txt", -1), 2).Chunk(sizes)],
            },
            // The first row is for the tuning's rate
            Decorrelator = new() {
                Block = (int)delays[0], PreDelay = (int)delays[1], AllPassDelays = [.. delays[2..6].Select(delay => (int)delay)],
                FastPole = poles[0], SlowPole = poles[1], HighPassPole = poles[2], ReleasePole = poles[3],
                Coefficients = Rows(coefficients, 4),
            },
            Limiter = new() { SlowBuild = limiter[0], SlowRecover = limiter[1], FastRelease = limiter[2], Knee = limiter[3], Window = limiter[4..] },
            Filterbank = new() {
                QmfPrototype = Text("qmf_prototype.txt", 640),
                Hybrid8 = Text("hybrid_filter_8.txt", 13),
                Hybrid4 = Text("hybrid_filter_4.txt", 13),
                HybridBands = [.. Enumerable.Range(0, 16).Select(i => new DodoHybridBandFile {
                    QmfBand = (int)hybridBands[i * 3], SubBand = (int)hybridBands[i * 3 + 1], Conjugated = hybridBands[i * 3 + 2] != 0 })],
            },
        };
    }

    static float[][] Rows(float[] values, int width) => values.Length % width == 0 ? [.. values.Chunk(width)] :
        throw new InvalidDataException($"A table of {values.Length} values does not split into rows of {width}.");

    int Address(ulong pointer) => pointer >= blockAddress && pointer - blockAddress < (ulong)block.Length ? (int)(pointer - blockAddress) :
        throw new InvalidDataException($"{blockPath} points outside itself.");

    int Pointer(int at) => Address(BinaryPrimitives.ReadUInt64LittleEndian(Span(at, 8)));

    int Int(int at) => BinaryPrimitives.ReadInt32LittleEndian(Span(at, 4));

    float Float(int at) => BinaryPrimitives.ReadSingleLittleEndian(Span(at, 4));

    ReadOnlySpan<byte> Span(int at, int length) => at >= 0 && at + length <= block.Length ? block.AsSpan(at, length) :
        throw new InvalidDataException($"{blockPath} is cut short.");

    float[] Floats(int at, int count) => [.. Enumerable.Range(0, count).Select(i => Float(at + i * 4))];

    /// <summary>
    /// The complex gain of each direction function in each band. Stored per group of four bands and direction
    /// function as four real parts, then four imaginary parts.
    /// </summary>
    float[][][] HeadFilters(int at) => [.. Enumerable.Range(0, directions).Select(direction => Enumerable.Range(0, bands).Select(band => {
        int from = at + ((band / groupBands * directions + direction) * 2 * groupBands + band % groupBands) * 4;
        return new[] { Float(from), Float(from + groupBands * 4) };
    }).ToArray())];

    /// <summary>
    /// The numbers of a text table, separated by white space, read as the player read them: in double precision,
    /// then rounded to single. A negative count accepts any number of them.
    /// </summary>
    float[] Text(string name, int count) => [.. Doubles(name, count).Select(value => (float)value)];

    double[] Doubles(string name, int count) {
        string path = Path.Combine(tables, name);
        if (!System.IO.File.Exists(path)) {
            throw new FileNotFoundException($"The Dodo table {path} is missing.", path);
        }
        string[] parts = System.IO.File.ReadAllText(path).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        double[] result = new double[parts.Length];
        for (int i = 0; i < parts.Length; i++) {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out result[i])) {
                throw new InvalidDataException($"{path} holds \"{parts[i]}\", which is not a number.");
            }
        }
        return count < 0 || result.Length == count ? result : throw new InvalidDataException($"{path} holds {result.Length} values instead of {count}.");
    }
}
