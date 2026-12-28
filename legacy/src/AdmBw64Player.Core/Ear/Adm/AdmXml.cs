using System.Globalization;
using System.Xml.Linq;

namespace AdmBw64Player.Ear;

/// <summary>
/// Reads the elements of an ADM XML document, following the reference parser (ear.fileio.adm.xml):
/// the same elements, attributes, defaults and checks, for the parts the renderer uses.
/// Elements are found by local name whatever their namespace, and unknown ones are skipped.
/// </summary>
static class AdmXml {
    static readonly CultureInfo invariant = CultureInfo.InvariantCulture;

    /// <summary>
    /// Add every ADM element under <paramref name="root"/> to the document.
    /// </summary>
    public static void Read(AdmDocument adm, XElement root, bool common) {
        foreach (XElement element in root.DescendantsAndSelf()) {
            switch (element.Name.LocalName) {
                case "audioProgramme":
                    adm.Add(adm.Programmes, new AdmProgramme {
                        Id = Required(element, "audioProgrammeID"),
                        Name = (string?)element.Attribute("audioProgrammeName") ?? "",
                        IsCommon = common,
                        ContentRefs = References(element, "audioContentIDRef"),
                    });
                    break;
                case "audioContent":
                    adm.Add(adm.Contents, new AdmContent {
                        Id = Required(element, "audioContentID"),
                        Name = (string?)element.Attribute("audioContentName") ?? "",
                        IsCommon = common,
                        ObjectRefs = References(element, "audioObjectIDRef"),
                    });
                    break;
                case "audioObject":
                    adm.Add(adm.Objects, ReadObject(element, common));
                    break;
                case "audioPackFormat":
                    adm.Add(adm.Packs, new AdmPack {
                        Id = Required(element, "audioPackFormatID"),
                        Name = (string?)element.Attribute("audioPackFormatName") ?? "",
                        IsCommon = common,
                        Type = ReadType(element),
                        ChannelRefs = References(element, "audioChannelFormatIDRef"),
                        PackRefs = References(element, "audioPackFormatIDRef"),
                        Normalization = Single(element, "normalization")?.Value.Trim(),
                        NfcRefDist = Single(element, "nfcRefDist") is XElement nfc ? Number(nfc, nfc.Value) : null,
                        ScreenRef = Single(element, "screenRef") is XElement screen ? Flag(screen) : null,
                    });
                    break;
                case "audioChannelFormat":
                    adm.Add(adm.Channels, ReadChannel(element, common));
                    break;
                case "audioStreamFormat":
                    adm.Add(adm.Streams, new AdmStream {
                        Id = Required(element, "audioStreamFormatID"),
                        Name = (string?)element.Attribute("audioStreamFormatName") ?? "",
                        IsCommon = common,
                        ChannelRef = Single(element, "audioChannelFormatIDRef")?.Value,
                        TrackFormatRefs = References(element, "audioTrackFormatIDRef"),
                    });
                    break;
                case "audioTrackFormat":
                    adm.Add(adm.TrackFormats, new AdmTrackFormat {
                        Id = Required(element, "audioTrackFormatID"),
                        Name = (string?)element.Attribute("audioTrackFormatName") ?? "",
                        IsCommon = common,
                        StreamRef = Single(element, "audioStreamFormatIDRef")?.Value,
                    });
                    break;
                case "audioTrackUID":
                    adm.Add(adm.TrackUids, new AdmTrackUid {
                        Id = Required(element, "UID"),
                        IsCommon = common,
                        TrackFormatRef = Single(element, "audioTrackFormatIDRef")?.Value,
                        ChannelRef = Single(element, "audioChannelFormatIDRef")?.Value,
                        PackRef = Single(element, "audioPackFormatIDRef")?.Value,
                    });
                    break;
            }
        }
    }

    static AdmObject ReadObject(XElement element, bool common) {
        XElement? gain = Single(element, "gain"), mute = Single(element, "mute");
        return new() {
            Id = Required(element, "audioObjectID"),
            Name = (string?)element.Attribute("audioObjectName") ?? "",
            IsCommon = common,
            Start = element.Attribute("start") is XAttribute start ? Time(element, start.Value) : null,
            Duration = element.Attribute("duration") is XAttribute duration ? Time(element, duration.Value) : null,
            Gain = gain == null ? 1 : Gain(gain),
            Mute = mute != null && Flag(mute),
            PackRefs = References(element, "audioPackFormatIDRef"),
            ObjectRefs = References(element, "audioObjectIDRef"),
            ComplementaryRefs = References(element, "audioComplementaryObjectIDRef"),
            TrackUidRefs = [.. References(element, "audioTrackUIDRef").Select(id =>
                id.Equals("ATU_00000000", StringComparison.OrdinalIgnoreCase) ? null : id)],
        };
    }

    static AdmChannel ReadChannel(XElement element, bool common) {
        AdmType type = ReadType(element);
        double? lowPass = null, highPass = null;
        foreach (XElement frequency in Children(element, "frequency")) {
            string kind = Required(frequency, "typeDefinition");
            if (kind != "lowPass" && kind != "highPass") {
                throw Error(frequency, $"the type must be lowPass or highPass, not {kind}");
            }
            if ((kind == "lowPass" ? lowPass : highPass) != null) {
                throw Error(frequency, $"more than one {kind} frequency");
            }
            if (kind == "lowPass") {
                lowPass = Number(frequency, frequency.Value);
            } else {
                highPass = Number(frequency, frequency.Value);
            }
        }

        List<AdmBlock> blocks = [.. Children(element, "audioBlockFormat").Select(block => ReadBlock(block, type))];
        if (blocks.Count == 0) {
            throw Error(element, "no audioBlockFormat");
        }
        // Blocks are used in order of time, with the reference's sort key
        if (blocks.Zip(blocks.Skip(1)).Any(pair => (pair.First.Rtime ?? 0, pair.First.Duration ?? 0)
            .CompareTo((pair.Second.Rtime ?? 0, pair.Second.Duration ?? 0)) > 0)) {
            blocks = [.. blocks.OrderBy(block => block.Rtime ?? 0).ThenBy(block => block.Duration ?? 0)];
        }

        return new() {
            Id = Required(element, "audioChannelFormatID"),
            Name = (string?)element.Attribute("audioChannelFormatName") ?? "",
            IsCommon = common,
            Type = type,
            Blocks = blocks,
            LowPass = lowPass,
            HighPass = highPass,
        };
    }

    static AdmBlock ReadBlock(XElement element, AdmType type) {
        double? rtime = element.Attribute("rtime") is XAttribute start ? Time(element, start.Value) : null;
        double? duration = element.Attribute("duration") is XAttribute length ? Time(element, length.Value) : null;
        if (rtime != null && duration == null) {
            throw Error(element, "rtime and duration must be used together");
        }
        if (duration != null) {
            rtime ??= 0; // The first block of an object often has no rtime
        }
        string id = Required(element, "audioBlockFormatID");

        switch (type) {
            case AdmType.Objects:
                XElement? jump = Single(element, "jumpPosition"), gain = Single(element, "gain");
                (double[] position, bool cartesian) = ReadPosition(element, false, out _, out _, out _);
                bool cartesianFlag = Single(element, "cartesian") is XElement flag && Flag(flag);
                if (cartesianFlag != cartesian) {
                    throw Error(element, "mismatch between the cartesian element and the coordinates of the position");
                }
                if (!cartesian && (Math.Abs(position[0]) > 180 || Math.Abs(position[1]) > 90 || position[2] < 0)) {
                    throw Error(element, "the position is out of range (azimuth -180 to 180, elevation -90 to 90, distance from 0)");
                }
                bool jumps = jump != null && Flag(jump);
                return new() {
                    Id = id,
                    Rtime = rtime,
                    Duration = duration,
                    JumpPosition = jumps,
                    InterpolationLength = jumps && jump!.Attribute("interpolationLength") is XAttribute interpolation ?
                        Number(jump, interpolation.Value) : null,
                    Objects = new() {
                        Position = cartesian ? new(0, 0) : new(position[0], position[1], position[2]),
                        CartesianPosition = cartesian ? new(position[0], position[1], position[2]) : new(0, 1, 0),
                        Cartesian = cartesian,
                        Width = Single(element, "width") is XElement width ? Number(width, width.Value) : 0,
                        Height = Single(element, "height") is XElement height ? Number(height, height.Value) : 0,
                        Depth = Single(element, "depth") is XElement depth ? Number(depth, depth.Value) : 0,
                        Gain = gain == null ? 1 : Gain(gain),
                        Diffuse = Single(element, "diffuse") is XElement diffuse ? Number(diffuse, diffuse.Value) : 0,
                    },
                };
            case AdmType.DirectSpeakers:
                (double[] value, bool cartesianSpeaker) = ReadPosition(element, true, out double?[] min, out double?[] max,
                    out (string? Horizontal, string? Vertical) edgeLock);
                return new() {
                    Id = id,
                    Rtime = rtime,
                    Duration = duration,
                    Speakers = new() {
                        SpeakerLabels = [.. Children(element, "speakerLabel").Select(label => label.Value.Trim())],
                        Polar = cartesianSpeaker ? null : new(value[0], value[1], value[2]) {
                            AzimuthMin = min[0], AzimuthMax = max[0],
                            ElevationMin = min[1], ElevationMax = max[1],
                            DistanceMin = min[2], DistanceMax = max[2],
                            ScreenEdgeLockHorizontal = edgeLock.Horizontal,
                            ScreenEdgeLockVertical = edgeLock.Vertical,
                        },
                        Cartesian = !cartesianSpeaker ? null : new(value[0], value[1], value[2]) {
                            XMin = min[0], XMax = max[0],
                            YMin = min[1], YMax = max[1],
                            ZMin = min[2], ZMax = max[2],
                            ScreenEdgeLockHorizontal = edgeLock.Horizontal,
                            ScreenEdgeLockVertical = edgeLock.Vertical,
                        },
                    },
                };
            case AdmType.Hoa:
                return new() {
                    Id = id,
                    Rtime = rtime,
                    Duration = duration,
                    Order = Single(element, "order") is XElement order ? Integer(order) : null,
                    Degree = Single(element, "degree") is XElement degree ? Integer(degree) : null,
                    Normalization = Single(element, "normalization")?.Value.Trim(),
                    NfcRefDist = Single(element, "nfcRefDist") is XElement nfc ? Number(nfc, nfc.Value) : null,
                    ScreenRef = Single(element, "screenRef") is XElement screen ? Flag(screen) : null,
                    HasEquation = Single(element, "equation") != null,
                };
            default:
                return new() { Id = id, Rtime = rtime, Duration = duration }; // Matrix and Binaural are not rendered
        }
    }

    /// <summary>
    /// Read the position elements of a block: three polar (azimuth, elevation, distance) or Cartesian (X, Y, Z)
    /// values, with the bounds and screen edge locks DirectSpeakers blocks may have.
    /// </summary>
    static (double[] Value, bool Cartesian) ReadPosition(XElement block, bool bounds, out double?[] min, out double?[] max,
        out (string? Horizontal, string? Vertical) edgeLock) {
        string[] polar = ["azimuth", "elevation", "distance"], cartesian = ["X", "Y", "Z"];
        Dictionary<string, double> values = [], minima = [], maxima = [];
        edgeLock = default;
        foreach (XElement position in Children(block, "position")) {
            string coordinate = Required(position, "coordinate"), bound = (string?)position.Attribute("bound") ?? "value";
            Dictionary<string, double> target = bound switch {
                _ when !bounds => values, // Only DirectSpeakers positions have bounds
                "value" => values,
                "min" => minima,
                "max" => maxima,
                _ => throw Error(position, $"unexpected bound {bound}"),
            };
            if (!target.TryAdd(coordinate, Number(position, position.Value))) {
                throw Error(position, $"duplicate {coordinate} coordinates");
            }

            if (bounds && position.Attribute("screenEdgeLock") is XAttribute lockTo) {
                if (bound == "value" && coordinate is "azimuth" or "X" && lockTo.Value is "left" or "right") {
                    edgeLock.Horizontal = lockTo.Value;
                } else if (bound == "value" && coordinate is "elevation" or "Z" && lockTo.Value is "top" or "bottom") {
                    edgeLock.Vertical = lockTo.Value;
                } else {
                    throw Error(position, $"invalid screenEdgeLock {lockTo.Value} for {bound} of {coordinate}");
                }
            }
        }

        // The third coordinate is optional: distance defaults to 1 and Z to 0
        bool isCartesian = values.ContainsKey("X");
        string[] names = isCartesian ? cartesian : polar;
        HashSet<string> found = [.. values.Keys, .. minima.Keys, .. maxima.Keys];
        if (!found.IsSubsetOf(names) || !values.ContainsKey(names[0]) || !values.ContainsKey(names[1]) ||
            (!values.ContainsKey(names[2]) && (minima.ContainsKey(names[2]) || maxima.ContainsKey(names[2])))) {
            throw Error(block, $"found coordinates {{{string.Join(",", found)}}}, but expected azimuth, elevation " +
                "and optionally distance, or X, Y and optionally Z");
        }
        min = [.. names.Select(name => minima.TryGetValue(name, out double value) ? value : (double?)null)];
        max = [.. names.Select(name => maxima.TryGetValue(name, out double value) ? value : (double?)null)];
        return ([values[names[0]], values[names[1]], values.GetValueOrDefault(names[2], isCartesian ? 0 : 1)], isCartesian);
    }

    static AdmType ReadType(XElement element) {
        AdmType? type = null;
        if (element.Attribute("typeDefinition") is XAttribute definition) {
            type = definition.Value switch {
                "DirectSpeakers" => AdmType.DirectSpeakers,
                "Matrix" => AdmType.Matrix,
                "Objects" => AdmType.Objects,
                "HOA" => AdmType.Hoa,
                "Binaural" => AdmType.Binaural,
                _ => throw Error(element, $"unknown typeDefinition {definition.Value}"),
            };
        }
        if (element.Attribute("typeLabel") is XAttribute label) {
            if (!int.TryParse(label.Value, NumberStyles.AllowHexSpecifier, invariant, out int value) ||
                !Enum.IsDefined((AdmType)value)) {
                throw Error(element, $"unknown typeLabel {label.Value}");
            }
            if (type != null && type != (AdmType)value) {
                throw Error(element, $"typeLabel {label.Value} does not match typeDefinition {type}");
            }
            type = (AdmType)value;
        }
        return type ?? throw Error(element, "missing typeDefinition or typeLabel");
    }

    static IEnumerable<XElement> Children(XElement parent, string name) =>
        parent.Elements().Where(child => child.Name.LocalName == name);

    static List<string> References(XElement parent, string name) => [.. Children(parent, name).Select(child => child.Value.Trim())];

    /// <summary>
    /// The only child with this name, or null. Elements that hold one value must not be repeated.
    /// </summary>
    static XElement? Single(XElement parent, string name) {
        XElement? found = null;
        foreach (XElement child in Children(parent, name)) {
            if (found != null) {
                throw Error(parent, $"multiple {name} elements");
            }
            found = child;
        }
        return found;
    }

    static string Required(XElement element, string attribute) =>
        element.Attribute(attribute)?.Value.Trim() ?? throw Error(element, $"missing attribute {attribute}");

    static double Number(XElement element, string text) =>
        double.TryParse(text.Trim(), NumberStyles.Float, invariant, out double value) ? value :
            throw Error(element, $"'{text}' is not a number");

    static int Integer(XElement element) =>
        int.TryParse(element.Value.Trim(), NumberStyles.AllowLeadingSign, invariant, out int value) ? value :
            throw Error(element, $"'{element.Value}' is not a whole number");

    static bool Flag(XElement element) => element.Value.Trim() switch {
        "0" => false,
        "1" => true,
        _ => throw Error(element, $"'{element.Value}' is not 0 or 1"),
    };

    /// <summary>
    /// A gain element as a linear gain; BS.2076-2 allows decibels with gainUnit="dB".
    /// </summary>
    static double Gain(XElement element) {
        double value = Number(element, element.Value);
        return ((string?)element.Attribute("gainUnit") ?? "linear") switch {
            "linear" => value,
            "dB" => Math.Pow(10, value / 20),
            string unit => throw Error(element, $"unknown gainUnit {unit}"),
        };
    }

    /// <summary>
    /// Seconds from an ADM time: hh:mm:ss.zzzzz, or hh:mm:ss.zzzzzSfffff where zzzzz counts samples at the rate fffff.
    /// </summary>
    static double Time(XElement element, string text) {
        string[] parts = text.Trim().Split(':');
        if (parts.Length == 3 && int.TryParse(parts[0], NumberStyles.None, invariant, out int hours) &&
            int.TryParse(parts[1], NumberStyles.None, invariant, out int minutes)) {
            string seconds = parts[2];
            int rate = seconds.IndexOf('S'), dot = seconds.IndexOf('.');
            if (rate < 0 && double.TryParse(seconds, NumberStyles.AllowDecimalPoint, invariant, out double value)) {
                return (hours * 60 + minutes) * 60 + value;
            }
            if (dot > 0 && rate > dot && int.TryParse(seconds[..dot], NumberStyles.None, invariant, out int whole) &&
                long.TryParse(seconds[(dot + 1)..rate], NumberStyles.None, invariant, out long numerator) &&
                long.TryParse(seconds[(rate + 1)..], NumberStyles.None, invariant, out long denominator) && denominator > 0) {
                return (hours * 60 + minutes) * 60 + whole + (double)numerator / denominator;
            }
        }
        throw Error(element, $"cannot parse the time '{text}'");
    }

    /// <summary>
    /// An error that names the element and the ADM element with an ID it belongs to.
    /// </summary>
    static InvalidDataException Error(XElement element, string message) {
        static string? IdOf(XElement e) => e.Attributes().FirstOrDefault(attribute =>
            attribute.Name.LocalName == e.Name.LocalName + "ID" || attribute.Name.LocalName == "UID")?.Value;

        XElement? owner = element.AncestorsAndSelf().FirstOrDefault(e => IdOf(e) != null);
        string where = owner == null ? element.Name.LocalName :
            owner == element ? $"{element.Name.LocalName} {IdOf(owner)}" :
            $"{element.Name.LocalName} of {owner.Name.LocalName} {IdOf(owner)}";
        return new InvalidDataException($"ADM {where}: {message}.");
    }
}
