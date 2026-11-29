using System.Buffers.Binary;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace AdmBw64Player.Ear;

/// <summary>
/// The typeDefinition of a pack or channel format, with the values typeLabel uses.
/// </summary>
enum AdmType {
    DirectSpeakers = 1,
    Matrix = 2,
    Objects = 3,
    Hoa = 4,
    Binaural = 5
}

/// <summary>
/// A top-level ADM element. References are kept as IDs until <see cref="AdmDocument.Resolve"/> runs.
/// </summary>
abstract class AdmElement {
    public required string Id { get; init; }

    public string Name { get; init; } = "";

    /// <summary>
    /// Whether the element comes from the BS.2094 common definitions instead of the file.
    /// </summary>
    public bool IsCommon { get; init; }

    /// <summary>
    /// The element's XML name, for error messages.
    /// </summary>
    public abstract string Kind { get; }

    public override string ToString() => $"{Kind} {Id}";
}

sealed class AdmProgramme : AdmElement {
    public override string Kind => "audioProgramme";

    public List<string> ContentRefs { get; init; } = [];

    public List<AdmContent> Contents { get; } = [];
}

sealed class AdmContent : AdmElement {
    public override string Kind => "audioContent";

    public List<string> ObjectRefs { get; init; } = [];

    public List<AdmObject> Objects { get; } = [];
}

sealed class AdmObject : AdmElement {
    public override string Kind => "audioObject";

    public double? Start { get; init; }

    public double? Duration { get; init; }

    /// <summary>
    /// Linear gain of the object itself (BS.2076-2).
    /// </summary>
    public double Gain { get; init; } = 1;

    public bool Mute { get; init; }

    public List<string> PackRefs { get; init; } = [];

    public List<string> ObjectRefs { get; init; } = [];

    public List<string> ComplementaryRefs { get; init; } = [];

    /// <summary>
    /// Null entries are silent tracks (ATU_00000000).
    /// </summary>
    public List<string?> TrackUidRefs { get; init; } = [];

    public List<AdmPack> Packs { get; } = [];

    public List<AdmObject> Objects { get; } = [];

    public List<AdmObject> Complementary { get; } = [];

    public List<AdmTrackUid?> TrackUids { get; } = [];
}

sealed class AdmPack : AdmElement {
    public override string Kind => "audioPackFormat";

    public required AdmType Type { get; init; }

    public List<string> ChannelRefs { get; init; } = [];

    public List<string> PackRefs { get; init; } = [];

    public string? Normalization { get; init; }

    public double? NfcRefDist { get; init; }

    public bool? ScreenRef { get; init; }

    public List<AdmChannel> Channels { get; } = [];

    public List<AdmPack> Packs { get; } = [];
}

sealed class AdmChannel : AdmElement {
    public override string Kind => "audioChannelFormat";

    public required AdmType Type { get; init; }

    public required List<AdmBlock> Blocks { get; init; }

    public double? LowPass { get; init; }

    public double? HighPass { get; init; }
}

/// <summary>
/// An audioBlockFormat. Only the members of the channel's type are set.
/// </summary>
sealed class AdmBlock {
    public required string Id { get; init; }

    /// <summary>
    /// Seconds from the start of the audioObject.
    /// </summary>
    public double? Rtime { get; set; }

    public double? Duration { get; set; }

    public ObjectsTypeMetadata? Objects { get; init; }

    public bool JumpPosition { get; init; }

    /// <summary>
    /// The interpolationLength of jumpPosition, when it has one.
    /// </summary>
    public double? InterpolationLength { get; set; }

    /// <summary>
    /// Labels and position of a DirectSpeakers block; frequency and pack come from the channel and its use.
    /// </summary>
    public DirectSpeakersTypeMetadata? Speakers { get; init; }

    public int? Order { get; init; }

    public int? Degree { get; init; }

    public string? Normalization { get; init; }

    public double? NfcRefDist { get; init; }

    public bool? ScreenRef { get; init; }

    public bool HasEquation { get; init; }
}

sealed class AdmStream : AdmElement {
    public override string Kind => "audioStreamFormat";

    public string? ChannelRef { get; init; }

    public List<string> TrackFormatRefs { get; init; } = [];

    public AdmChannel? Channel { get; set; }
}

sealed class AdmTrackFormat : AdmElement {
    public override string Kind => "audioTrackFormat";

    public string? StreamRef { get; init; }

    public AdmStream? Stream { get; set; }
}

sealed class AdmTrackUid : AdmElement {
    public override string Kind => "audioTrackUID";

    public string? TrackFormatRef { get; set; }

    /// <summary>
    /// A direct reference to the channel format, which BS.2076-2 allows in place of the track format.
    /// </summary>
    public string? ChannelRef { get; set; }

    public string? PackRef { get; set; }

    /// <summary>
    /// One-based number of the track in the file, from the chna chunk.
    /// </summary>
    public int? TrackIndex { get; set; }

    public AdmTrackFormat? TrackFormat { get; set; }

    public AdmPack? Pack { get; set; }

    AdmChannel? channel;

    /// <summary>
    /// The channel format the track carries, directly or through its track and stream formats.
    /// </summary>
    public AdmChannel Channel {
        get {
            if (channel != null) {
                return channel;
            }
            if (TrackFormat == null) {
                throw new InvalidDataException($"{this} is not linked to an audioTrackFormat or audioChannelFormat.");
            }
            if (TrackFormat.Stream == null) {
                throw new InvalidDataException($"{TrackFormat} is not linked to an audioStreamFormat.");
            }
            return TrackFormat.Stream.Channel ?? throw new InvalidDataException(
                $"{TrackFormat.Stream} has no audioChannelFormat reference; coded formats are not supported.");
        }
        set => channel = value;
    }
}

/// <summary>
/// An ADM document merged with the common definitions and the chna chunk, as the reference renderer builds it
/// (ear.fileio.adm): elements by type in document order, with references resolved.
/// </summary>
sealed class AdmDocument {
    public List<AdmProgramme> Programmes { get; } = [];

    public List<AdmContent> Contents { get; } = [];

    public List<AdmObject> Objects { get; } = [];

    public List<AdmPack> Packs { get; } = [];

    public List<AdmChannel> Channels { get; } = [];

    public List<AdmStream> Streams { get; } = [];

    public List<AdmTrackFormat> TrackFormats { get; } = [];

    public List<AdmTrackUid> TrackUids { get; } = [];

    // IDs are compared without regard to case, like the reference does
    readonly Dictionary<string, AdmElement> byId = new(StringComparer.OrdinalIgnoreCase);

    // Parsed once: every file needs the common definitions, and the tree is only read
    static readonly Lazy<XElement> commonDefinitions = new(() => {
        System.Reflection.Assembly assembly = typeof(AdmDocument).Assembly;
        string name = assembly.GetManifestResourceNames().Single(n => n.EndsWith("2094_common_definitions.xml"));
        using Stream stream = assembly.GetManifestResourceStream(name)!;
        return XDocument.Load(stream).Root!;
    });

    /// <summary>
    /// Build the document from the contents of the axml and chna chunks, either of which may be missing.
    /// </summary>
    public static AdmDocument Load(string? axml, byte[]? chna) {
        AdmDocument adm = new();
        AdmXml.Read(adm, commonDefinitions.Value, true);
        if (axml != null) {
            XElement root;
            try {
                root = XDocument.Parse(axml.Trim('\0', ' ', '\r', '\n', '\t', '﻿'), LoadOptions.SetLineInfo).Root!;
            } catch (XmlException e) {
                throw new InvalidDataException($"The axml chunk is not well-formed XML: {e.Message}", e);
            }
            AdmXml.Read(adm, root, false);
        }
        if (chna != null) {
            adm.ApplyChna(chna);
        } else {
            adm.GuessTrackIndices();
        }
        adm.Resolve();
        return adm;
    }

    /// <summary>
    /// Add an element. One from the file replaces a common definition with the same ID, as in the reference.
    /// </summary>
    public void Add<T>(List<T> list, T element) where T : AdmElement {
        if (byId.TryGetValue(element.Id, out AdmElement? existing)) {
            if (!existing.IsCommon || element.IsCommon || existing is not T) {
                throw new InvalidDataException($"Duplicate ADM elements with ID {element.Id}.");
            }
            list[list.IndexOf((T)existing)] = element;
        } else {
            list.Add(element);
        }
        byId[element.Id] = element;
    }

    T Find<T>(string id, AdmElement from) where T : AdmElement => byId.GetValueOrDefault(id.Trim()) as T ??
        throw new InvalidDataException($"{from} refers to {id.Trim()}, which is not defined.");

    /// <summary>
    /// Take track numbers, and the format references the XML does not have, from the chna chunk
    /// (load_chna_chunk in the reference).
    /// </summary>
    void ApplyChna(byte[] chna) {
        const int rowSize = 40;
        if (chna.Length < 4) {
            throw new InvalidDataException("The chna chunk is too short.");
        }
        int rows = BinaryPrimitives.ReadUInt16LittleEndian(chna.AsSpan(2));
        if (chna.Length < 4 + rows * rowSize) {
            throw new InvalidDataException($"The chna chunk announces {rows} track UIDs but is too short to hold them.");
        }

        for (int row = 0; row < rows; row++) {
            ReadOnlySpan<byte> data = chna.AsSpan(4 + row * rowSize, rowSize);
            int trackIndex = BinaryPrimitives.ReadUInt16LittleEndian(data);
            string uid = ChnaText(data.Slice(2, 12)), format = ChnaText(data.Slice(14, 14)), pack = ChnaText(data.Slice(28, 11));
            if (trackIndex == 0 && uid.Length == 0) {
                continue; // Writers that reserve rows leave the unused ones zeroed
            }

            if (byId.GetValueOrDefault(uid) is not AdmTrackUid track) {
                track = new() { Id = uid };
                Add(TrackUids, track);
            }
            if (track.TrackIndex is int known && known != trackIndex) {
                throw new InvalidDataException($"{track} is on both track {known} and track {trackIndex} in the chna chunk.");
            }
            track.TrackIndex = trackIndex;

            // BS.2076-2 lets the chna chunk point at the channel format instead of a track format
            if (format.StartsWith("AC_", StringComparison.OrdinalIgnoreCase)) {
                CheckChna(track, "audioChannelFormatIDRef", track.ChannelRef, format);
                if (track.TrackFormatRef == null) {
                    track.ChannelRef = format;
                }
            } else if (format.Length != 0) {
                CheckChna(track, "audioTrackFormatIDRef", track.TrackFormatRef, format);
                if (track.ChannelRef == null) {
                    track.TrackFormatRef = format;
                }
            }
            if (pack.Length != 0) {
                CheckChna(track, "audioPackFormatIDRef", track.PackRef, pack);
                track.PackRef = pack;
            }
        }
    }

    static string ChnaText(ReadOnlySpan<byte> field) {
        int end = field.IndexOf((byte)0);
        return Encoding.ASCII.GetString(end < 0 ? field : field[..end]).Trim();
    }

    static void CheckChna(AdmTrackUid track, string what, string? inXml, string inChna) {
        if (inXml != null && !inXml.Trim().Equals(inChna, StringComparison.OrdinalIgnoreCase)) {
            throw new InvalidDataException($"{track}: {what} is {inChna} in the chna chunk but {inXml.Trim()} in the axml chunk.");
        }
    }

    /// <summary>
    /// Without a chna chunk, the number in the track UID is the best guess (guess_track_indices in the reference).
    /// </summary>
    void GuessTrackIndices() {
        foreach (AdmTrackUid track in TrackUids) {
            if (track.Id.Length != 12 || !track.Id.StartsWith("ATU_", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(track.Id.AsSpan(4), System.Globalization.NumberStyles.AllowHexSpecifier, null, out int index)) {
                throw new InvalidDataException($"{track}: cannot tell the track number without a chna chunk.");
            }
            track.TrackIndex = index;
        }
    }

    /// <summary>
    /// Turn ID references into object references (lazy_lookup_references in the reference).
    /// </summary>
    void Resolve() {
        foreach (AdmProgramme programme in Programmes) {
            // Cavern's exports list a content for channels even when they have none and leave it out; a content
            // that is not there has nothing to play, so unlike other dangling references it is skipped
            programme.Contents.AddRange(programme.ContentRefs.Where(id => byId.ContainsKey(id.Trim()))
                .Select(id => Find<AdmContent>(id, programme)));
        }
        foreach (AdmContent content in Contents) {
            content.Objects.AddRange(content.ObjectRefs.Select(id => Find<AdmObject>(id, content)));
        }
        foreach (AdmObject audioObject in Objects) {
            audioObject.Packs.AddRange(audioObject.PackRefs.Select(id => Find<AdmPack>(id, audioObject)));
            audioObject.Objects.AddRange(audioObject.ObjectRefs.Select(id => Find<AdmObject>(id, audioObject)));
            audioObject.Complementary.AddRange(audioObject.ComplementaryRefs.Select(id => Find<AdmObject>(id, audioObject)));
            audioObject.TrackUids.AddRange(audioObject.TrackUidRefs.Select(id => id == null ? null : Find<AdmTrackUid>(id, audioObject)));
        }
        foreach (AdmPack pack in Packs) {
            pack.Channels.AddRange(pack.ChannelRefs.Select(id => Find<AdmChannel>(id, pack)));
            pack.Packs.AddRange(pack.PackRefs.Select(id => Find<AdmPack>(id, pack)));
        }
        // Track and stream formats may point at each other from either side
        foreach (AdmStream stream in Streams) {
            if (stream.ChannelRef != null) {
                stream.Channel = Find<AdmChannel>(stream.ChannelRef, stream);
            }
            foreach (string id in stream.TrackFormatRefs) {
                Link(Find<AdmTrackFormat>(id, stream), stream);
            }
        }
        foreach (AdmTrackFormat trackFormat in TrackFormats) {
            if (trackFormat.StreamRef != null) {
                Link(trackFormat, Find<AdmStream>(trackFormat.StreamRef, trackFormat));
            }
        }
        foreach (AdmTrackUid track in TrackUids) {
            if (track.Id.Equals("ATU_00000000", StringComparison.OrdinalIgnoreCase)) {
                throw new InvalidDataException("audioTrackUID ATU_00000000 is reserved for silent tracks but is defined in the file.");
            }
            if (track.TrackFormatRef != null) {
                track.TrackFormat = Find<AdmTrackFormat>(track.TrackFormatRef, track);
            }
            if (track.ChannelRef != null) {
                track.Channel = Find<AdmChannel>(track.ChannelRef, track);
            }
            if (track.PackRef != null) {
                track.Pack = Find<AdmPack>(track.PackRef, track);
            }
        }
    }

    static void Link(AdmTrackFormat trackFormat, AdmStream stream) {
        if (trackFormat.Stream != null && trackFormat.Stream != stream) {
            throw new InvalidDataException($"{trackFormat} is linked to more than one audioStreamFormat.");
        }
        trackFormat.Stream = stream;
    }
}
