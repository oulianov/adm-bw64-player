using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using AdmBw64Player.Apap;

namespace AdmBw64Player.FilterExport;

/// <summary>
/// Reads what the Apap render mode needs from copies of the system's and Logic's files (local/apap): the system's
/// general headphone preset in "Presets", which names the filter files of "IRs"; Logic's preset of the same name in
/// "logic" when it is there, which places the bed; and the measured decorrelation of the reverb send.
/// </summary>
static class ApapSources {
    const string presetName = "aumx-3dem-appl-headphone-general-multichannel.aupreset";

    /// <summary>
    /// The contents of apap.json, and the impulse responses of its three WAVE files: per ear, the responses one
    /// after the other.
    /// </summary>
    public sealed record Filters(ApapFile File, float[][] Head, float[][] Early, float[][] Late);

    public static Filters Read(string folder, string headName, string earlyName, string lateName) {
        string systemPath = Path.Combine(folder, "Presets", presetName), logicPath = Path.Combine(folder, "logic", presetName);
        Dictionary<string, object> system = ReadPreset(systemPath);
        Dictionary<string, object> placing = File.Exists(logicPath) ? ReadPreset(logicPath) : system;
        string placingPath = ReferenceEquals(placing, system) ? systemPath : logicPath;

        Dictionary<string, object> properties = GlobalProperties(system, systemPath);
        Dictionary<string, object> placingProperties = GlobalProperties(placing, placingPath);
        double lfeLowPass = PropertyList.Number(placingProperties, "LFELowPassFrequency") ?? PropertyList.Number(placingProperties, "3108") ??
            PropertyList.Number(properties, "3108") ?? throw new InvalidDataException($"{systemPath} has no LFE low-pass frequency (3108).");

        List<ApapSpeakerFile> speakers = [];
        ApapSpeakerFile? atHead = null;
        if (!placing.TryGetValue("AUSMChannelOverrides", out object? list) || list is not List<object> entries) {
            throw new InvalidDataException($"{placingPath} has no channel overrides.");
        }
        foreach (object entry in entries) {
            Dictionary<string, object> values = PropertyList.Dictionary(entry, $"A channel override of {placingPath}");
            double Value(string key) => PropertyList.Number(values, key) ?? throw new InvalidDataException($"A channel override of {placingPath} has no {key}.");
            ApapSpeakerFile speaker = new() {
                Label = (int)Value("ChannelLabel"), Azimuth = Value("Azimuth"), Elevation = Value("Elevation"), Gain = Value("Gain"),
                DirectToRoomAdjustment = Value("DRRAdjustment"), Distance = Value("Distance"),
            };
            if (speaker.Label == ApapLayout.HeadLabel) {
                atHead = speaker;
            } else {
                // A label given twice: the last one counts
                speakers.RemoveAll(other => other.Label == speaker.Label);
                speakers.Add(speaker);
            }
        }

        // The head filters: the preset's type 1 is the general set
        double type = PropertyList.Number(properties, "3114") ?? 1;
        if (type != 1) {
            throw new InvalidDataException($"{systemPath} asks for head filters of type {type}; only the general set (1) is supported.");
        }
        FilterFile head = new(Path.Combine(folder, "IRs", "HRIR_General.ir"));
        FilterFile early = new(FilterPath(folder, properties, "3260", systemPath));
        FilterFile late = new(FilterPath(folder, properties, "3262", systemPath));
        if (early.SampleRate != head.SampleRate || late.SampleRate != head.SampleRate) {
            throw new InvalidDataException($"{early.Path} and {late.Path} are not for the sample rate of {head.Path}.");
        }
        if (head.Channels != 2 || head.Azimuth < 0 || head.Elevation < 0 || head.Triangles == null) {
            throw new InvalidDataException($"{head.Path} is not a set of head filters on a triangulated grid of directions.");
        }
        if (PropertyList.Number(head.UserData, "DelayBakedInCoeffs") != 1 || head.Delays.Any(delay => delay != 0)) {
            throw new InvalidDataException($"{head.Path} keeps the delay to each ear apart from its filters, which is not supported.");
        }
        if (early.Channels != 2 || early.Azimuth < 0 || late.Channels != 2 || late.Count != 1) {
            throw new InvalidDataException($"{early.Path} and {late.Path} are not early room responses per azimuth and one late reverb.");
        }

        (double coefficient, Dictionary<int, int[]> delays) = ReadDecorrelation(Path.Combine(folder, "decorrelation.json"));
        ApapFile file = new() {
            Format = ApapFile.CurrentFormat,
            SampleRate = head.SampleRate,
            HeadFilters = new() {
                File = headName,
                Length = head.Length,
                ModelingDelay = (int)(PropertyList.Number(head.UserData, "ModelingDelay") ?? 0),
                DiffuseFieldPowerRms = PropertyList.Number(head.UserData, "DiffuseFieldPowerRMS") ?? 1,
                Directions = [.. head.Coordinates.Select(coordinates => new[] { coordinates[head.Azimuth], coordinates[head.Elevation] })],
                Triangles = [.. head.Triangles.Chunk(3)],
            },
            EarlyResponses = new() { File = earlyName, Length = early.Length, Azimuths = [.. early.Coordinates.Select(coordinates => coordinates[early.Azimuth])] },
            LateReverb = new() { File = lateName, Length = late.Length },
            Room = PropertyList.Number(properties, "3267") == 1,
            DirectToRoom = PropertyList.Number(properties, "3265") ?? throw new InvalidDataException($"{systemPath} has no direct-to-room ratio (3265)."),
            LfeLowPass = lfeLowPass,
            Speakers = [.. speakers],
            AtHead = atHead,
            ReverbSendDecorrelation = new() { Coefficient = coefficient, Delays = delays },
        };
        return new(file, head.Ears(), early.Ears(), late.Ears());
    }

    static Dictionary<string, object> ReadPreset(string path) {
        if (!File.Exists(path)) {
            throw new FileNotFoundException($"The preset {path} is missing.", path);
        }
        try {
            return PropertyList.Dictionary(PropertyList.Read(File.ReadAllBytes(path)), "The preset");
        } catch (Exception e) when (e is InvalidDataException or FormatException) {
            throw new InvalidDataException($"{path} is not a preset. {e.Message}", e);
        }
    }

    static Dictionary<string, object> GlobalProperties(Dictionary<string, object> preset, string path) =>
        preset.TryGetValue("GlobalProperties", out object? value) && value is List<object> { Count: > 0 } list && list[0] is Dictionary<string, object> properties ?
            properties : throw new InvalidDataException($"{path} has no global properties.");

    // A preset names its filter files where the system keeps them; the file of that name in the folder is used
    static string FilterPath(string folder, Dictionary<string, object> properties, string key, string presetPath) {
        if (!properties.TryGetValue(key, out object? value) || value is not string { Length: > 0 } named) {
            throw new InvalidDataException($"{presetPath} names no filter file ({key}).");
        }
        return Path.Combine(folder, "IRs", named[(named.LastIndexOfAny(['/', '\\']) + 1)..]);
    }

    // Measured from the captures of the unit; without the file the bed's reverb send is not decorrelated
    static (double, Dictionary<int, int[]>) ReadDecorrelation(string path) {
        Dictionary<int, int[]> delays = [];
        if (!File.Exists(path)) {
            return (0, delays);
        }
        try {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path));
            double coefficient = document.RootElement.GetProperty("coefficient").GetDouble();
            foreach (JsonProperty channel in document.RootElement.GetProperty("delays").EnumerateObject()) {
                delays[int.Parse(channel.Name, CultureInfo.InvariantCulture)] = [.. channel.Value.EnumerateArray().Select(length => length.GetInt32())];
            }
            return (coefficient, delays);
        } catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or InvalidOperationException) {
            throw new InvalidDataException($"{path} is not a table of decorrelation delays. {e.Message}", e);
        }
    }

    /// <summary>
    /// One filter file: a property list that describes it, then for each coordinate its coordinates and, per channel,
    /// the filter as 16-bit samples followed by a delay.
    /// </summary>
    sealed class FilterFile {
        public readonly string Path;
        public readonly int SampleRate, Length, Channels, Count;
        // Index among the coordinates of the azimuth and of the elevation, -1 when the file has none
        public readonly int Azimuth = -1, Elevation = -1;
        public readonly float[][] Coordinates;
        // Per coordinate, the channels' filters one after the other
        public readonly float[][] Taps;
        public readonly float[] Delays;
        public readonly Dictionary<string, object> UserData;
        public readonly int[]? Triangles;

        public FilterFile(string path) {
            Path = path;
            if (!File.Exists(path)) {
                throw new FileNotFoundException($"The filter file {path} is missing.", path);
            }
            byte[] bytes = File.ReadAllBytes(path);
            Dictionary<string, object> header;
            int at;
            try {
                int headerLength = bytes.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(bytes) : -1;
                if (headerLength <= 0 || headerLength > bytes.Length - 4) {
                    throw new InvalidDataException("Its header length is wrong.");
                }
                header = PropertyList.Dictionary(PropertyList.Read(bytes.AsSpan(4, headerLength)), "The header");
                at = 4 + headerLength;
            } catch (InvalidDataException e) {
                throw new InvalidDataException($"{path} is not a filter file. {e.Message}", e);
            }

            double Value(string key) => PropertyList.Number(header, key) ?? throw new InvalidDataException($"{path} has no {key}.");
            SampleRate = (int)Value("SampleRate");
            Length = (int)Value("FilterLength");
            Channels = (int)Value("NumChannels");
            Count = (int)Value("TotalNumCoordinates");
            float scale = (float)Value("FilterScaleFactor");
            if (header.GetValueOrDefault("CoefficientFormat") as string != "int16" || header.GetValueOrDefault("DelayFormat") as string != "float32" ||
                header.GetValueOrDefault("Dimensions") is not List<object> dimensions || Length <= 0 || Channels <= 0 || Count <= 0) {
                throw new InvalidDataException($"{path} is not in the supported form (16-bit filters, 32-bit float delays).");
            }
            for (int d = 0; d < dimensions.Count; d++) {
                string? name = (dimensions[d] as Dictionary<string, object>)?.GetValueOrDefault("Name") as string;
                if (name == "Azimuth") {
                    Azimuth = d;
                } else if (name == "Elevation") {
                    Elevation = d;
                }
            }
            UserData = header.GetValueOrDefault("UserData") as Dictionary<string, object> ?? [];

            long record = 4L * dimensions.Count + (long)Channels * (2L * Length + 4);
            if (bytes.Length - at < record * Count) {
                throw new InvalidDataException($"{path} is cut short: it should hold {Count} filters.");
            }
            Coordinates = new float[Count][];
            Taps = new float[Count][];
            Delays = new float[Count * Channels];
            for (int i = 0; i < Count; i++) {
                Coordinates[i] = new float[dimensions.Count];
                for (int d = 0; d < dimensions.Count; d++, at += 4) {
                    Coordinates[i][d] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(at));
                }
                float[] taps = Taps[i] = new float[Channels * Length];
                for (int channel = 0; channel < Channels; channel++) {
                    for (int n = 0; n < Length; n++, at += 2) {
                        taps[channel * Length + n] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(at)) * scale;
                    }
                    Delays[i * Channels + channel] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(at));
                    at += 4;
                }
            }

            // Triangles over the coordinates, as big-endian triples of their numbers
            if (header.GetValueOrDefault("TriangulationData") is Dictionary<string, object> triangulation &&
                triangulation.GetValueOrDefault("TriVertices") is List<object> { Count: > 0 } lists && lists[0] is byte[] corners && corners.Length % 12 == 0) {
                Triangles = new int[corners.Length / 4];
                for (int i = 0; i < Triangles.Length; i++) {
                    Triangles[i] = BinaryPrimitives.ReadInt32BigEndian(corners.AsSpan(i * 4));
                    if (Triangles[i] < 0) {
                        throw new InvalidDataException($"{path} has a bad triangle of directions.");
                    }
                }
            }
        }

        /// <summary>
        /// Per channel, the filters of every coordinate one after the other.
        /// </summary>
        public float[][] Ears() {
            float[][] result = [.. Enumerable.Range(0, Channels).Select(_ => new float[Count * Length])];
            for (int i = 0; i < Count; i++) {
                for (int channel = 0; channel < Channels; channel++) {
                    Taps[i].AsSpan(channel * Length, Length).CopyTo(result[channel].AsSpan(i * Length));
                }
            }
            return result;
        }
    }
}
