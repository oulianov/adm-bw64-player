using System.Buffers.Binary;
using System.Text;
using System.Xml.Linq;
using AdmBw64Player.Ear;

namespace AdmBw64Player.Dodo;

/// <summary>
/// Reads how each channel of an Atmos master asks to be rendered to headphones.
/// </summary>
public static class DodoMetadata {
    // Segment of the dbmd chunk with one byte per bed channel and object, after a header and the trim settings
    const int supplementalSegment = 10, countOffset = 4, modesOffset = 267;
    // A mode value of the dbmd chunk that leaves the choice to the renderer
    const int notIndicated = 4;

    /// <summary>
    /// One mode per channel of the file. Objects take it from a binauralRenderMode element of their ADM blocks, any
    /// channel from the Dodo "dbmd" chunk when the file has one, and the rest get the default, Mid.
    /// The LFE is always Off.
    /// </summary>
    /// <exception cref="InvalidDataException">The file is not a WAVE file.</exception>
    public static BinauralRenderMode[] ReadRenderModes(string path, AdmScene scene) {
        BinauralRenderMode[] modes = new BinauralRenderMode[scene.Channels];
        Array.Fill(modes, BinauralRenderMode.Mid);
        (byte[]? dbmd, byte[]? axml, byte[]? chna) = ReadChunks(path);
        if (dbmd != null) {
            ReadDbmd(dbmd, modes);
        }
        if (axml != null) {
            ReadAdm(axml, chna, modes);
        }
        foreach (RenderItem item in scene.Items) {
            if (item is DirectSpeakersItem speaker && IsLfe(speaker.Metadata) && speaker.Channel >= 0 && speaker.Channel < modes.Length) {
                modes[speaker.Channel] = BinauralRenderMode.Off;
            }
        }
        return modes;
    }

    /// <summary>
    /// Whether a bed channel is the LFE: by its low-pass filter or by its label.
    /// </summary>
    internal static bool IsLfe(DirectSpeakersTypeMetadata metadata) => metadata.LowPass <= 200 && metadata.HighPass == null ||
        metadata.SpeakerLabels.Any(label => label[(label.LastIndexOf(':') + 1)..].StartsWith("LFE", StringComparison.OrdinalIgnoreCase) ||
            label.EndsWith("_LFE", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The modes of the dbmd chunk: its segments are an ID, a 16-bit length, the content and a checksum.
    /// </summary>
    static void ReadDbmd(ReadOnlySpan<byte> chunk, BinauralRenderMode[] modes) {
        int at = 4; // After the version
        while (at + 3 <= chunk.Length && chunk[at] != 0) {
            int id = chunk[at], length = BinaryPrimitives.ReadUInt16LittleEndian(chunk[(at + 1)..]);
            ReadOnlySpan<byte> segment = chunk[(at + 3)..Math.Min(at + 3 + length, chunk.Length)];
            if (id == supplementalSegment && segment.Length > countOffset) {
                int count = segment[countOffset];
                for (int i = 0; i < count && i < modes.Length && modesOffset + i < segment.Length; i++) {
                    int mode = segment[modesOffset + i] & 7;
                    if (mode < notIndicated) {
                        modes[i] = (BinauralRenderMode)mode;
                    }
                }
            }
            at += 3 + length + 1;
        }
    }

    /// <summary>
    /// The modes written in the ADM document, for the channels whose audioChannelFormat has a binauralRenderMode.
    /// </summary>
    static void ReadAdm(byte[] axml, byte[]? chna, BinauralRenderMode[] modes) {
        Dictionary<string, BinauralRenderMode> byChannelFormat = new(StringComparer.OrdinalIgnoreCase);
        string text;
        using (StreamReader reader = new(new MemoryStream(axml), Encoding.UTF8, true)) {
            text = reader.ReadToEnd();
        }
        if (!text.Contains("binauralRenderMode", StringComparison.OrdinalIgnoreCase)) {
            return;
        }
        try {
            foreach (XElement channel in XDocument.Parse(text).Descendants().Where(element => element.Name.LocalName == "audioChannelFormat")) {
                XElement? mode = channel.Descendants().FirstOrDefault(element =>
                    element.Name.LocalName.Equals("binauralRenderMode", StringComparison.OrdinalIgnoreCase));
                if (mode != null && channel.Attribute("audioChannelFormatID")?.Value is string id && Parse(mode.Value) is { } parsed) {
                    byChannelFormat[id] = parsed;
                }
            }
            if (byChannelFormat.Count == 0) {
                return;
            }
            foreach (AdmTrackUid track in AdmDocument.Load(text, chna).TrackUids) {
                if (track.TrackIndex is int index && index >= 1 && index <= modes.Length &&
                    byChannelFormat.TryGetValue(track.Channel.Id, out BinauralRenderMode mode)) {
                    modes[index - 1] = mode;
                }
            }
        } catch (Exception e) when (e is System.Xml.XmlException or InvalidDataException) {
            // Metadata that cannot be read leaves the modes found so far
        }
    }

    static BinauralRenderMode? Parse(string value) => value.Trim().ToLowerInvariant() switch {
        "off" or "bypass" or "0" => BinauralRenderMode.Off,
        "near" or "1" => BinauralRenderMode.Near,
        "far" or "2" => BinauralRenderMode.Far,
        "mid" or "middle" or "3" => BinauralRenderMode.Mid,
        _ => null,
    };

    /// <summary>
    /// The dbmd, axml and chna chunks of a RIFF, RF64 or BW64 file; the audio data is skipped.
    /// </summary>
    static (byte[]? Dbmd, byte[]? Axml, byte[]? Chna) ReadChunks(string path) {
        using FileStream file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[12];
        string form = file.ReadAtLeast(header, 12, false) == 12 ? Encoding.ASCII.GetString(header[..4]) : "";
        if (form is not ("RIFF" or "RF64" or "BW64") || !header[8..].SequenceEqual("WAVE"u8)) {
            throw new InvalidDataException($"{path} is not a RIFF, RF64 or BW64 WAVE file.");
        }
        // RF64 and BW64 keep the sizes that do not fit in 32 bits in the ds64 chunk
        Dictionary<string, long> largeSizes = [];
        byte[]? dbmd = null, axml = null, chna = null;
        while (file.ReadAtLeast(header[..8], 8, false) == 8) {
            string id = Encoding.ASCII.GetString(header[..4]);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]), start = file.Position;
            if (largeSizes.TryGetValue(id, out long large)) {
                size = large;
            } else if (size == uint.MaxValue) {
                break;
            }
            if (id is "ds64" or "dbmd" or "axml" or "chna" && size <= file.Length - start && size <= Array.MaxLength) {
                byte[] content = new byte[size];
                file.ReadExactly(content);
                switch (id) {
                    case "ds64" when size >= 28:
                        largeSizes["data"] = BinaryPrimitives.ReadInt64LittleEndian(content.AsSpan(8));
                        int entries = BinaryPrimitives.ReadInt32LittleEndian(content.AsSpan(24));
                        for (int entry = 0; entry < entries && 28 + (entry + 1) * 12 <= size; entry++) {
                            largeSizes[Encoding.ASCII.GetString(content, 28 + entry * 12, 4)] =
                                BinaryPrimitives.ReadInt64LittleEndian(content.AsSpan(32 + entry * 12));
                        }
                        break;
                    case "dbmd":
                        dbmd = content;
                        break;
                    case "axml":
                        axml = content;
                        break;
                    case "chna":
                        chna = content;
                        break;
                }
            }
            long next = start + size + (size & 1);
            if (next > file.Length) {
                break;
            }
            file.Position = next;
        }
        return (dbmd, axml, chna);
    }
}
