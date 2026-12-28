using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace AdmBw64Player.Ear;

/// <summary>
/// Reads what to render from an ADM BW64, RF64 or WAVE file: the items its axml and chna chunks describe,
/// or one loudspeaker channel per file channel for a plain multichannel WAVE.
/// </summary>
public static class AdmReader {
    /// <summary>
    /// Read the scene of a file from its chunk list. The audio data is skipped, not read.
    /// </summary>
    /// <exception cref="InvalidDataException">The file or its ADM metadata is malformed.</exception>
    /// <exception cref="NotSupportedException">A file without ADM metadata has a channel layout that is not known.</exception>
    public static AdmScene Read(string path) {
        using FileStream file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[12];
        string form = file.ReadAtLeast(header, 12, false) == 12 ? Encoding.ASCII.GetString(header[..4]) : "";
        if (form is not ("RIFF" or "RF64" or "BW64") || !header[8..].SequenceEqual("WAVE"u8)) {
            throw new InvalidDataException($"{path} is not a RIFF, RF64 or BW64 WAVE file.");
        }

        // RF64 and BW64 keep the sizes that do not fit in 32 bits in the ds64 chunk
        long? dataSize = null;
        Dictionary<string, long> largeSizes = [];
        byte[]? format = null, axml = null, chna = null;
        while (file.ReadAtLeast(header[..8], 8, false) == 8) {
            string id = Encoding.ASCII.GetString(header[..4]);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]), start = file.Position;
            if (form != "RIFF" && id == "data" && dataSize != null) {
                size = dataSize.Value;
            } else if (largeSizes.TryGetValue(id, out long large)) {
                size = large;
            } else if (size == uint.MaxValue) {
                break; // A size nobody gives: nothing can be found after this chunk
            }

            if (id is "ds64" or "fmt " or "axml" or "chna") {
                if (size > file.Length - start || size > Array.MaxLength) {
                    throw new InvalidDataException($"The {id.Trim()} chunk of {path} is cut short.");
                }
                byte[] content = new byte[size];
                file.ReadExactly(content);
                switch (id) {
                    case "ds64" when size >= 28:
                        dataSize = BinaryPrimitives.ReadInt64LittleEndian(content.AsSpan(8));
                        int entries = BinaryPrimitives.ReadInt32LittleEndian(content.AsSpan(24));
                        for (int entry = 0; entry < entries && 28 + (entry + 1) * 12 <= size; entry++) {
                            largeSizes[Encoding.ASCII.GetString(content, 28 + entry * 12, 4)] =
                                BinaryPrimitives.ReadInt64LittleEndian(content.AsSpan(32 + entry * 12));
                        }
                        break;
                    case "fmt ":
                        format = content;
                        break;
                    case "axml":
                        axml = content;
                        break;
                    case "chna":
                        chna = content;
                        break;
                }
            }
            long next = start + size + (size & 1); // Chunks are padded to an even size
            if (next > file.Length) {
                break;
            }
            file.Position = next;
        }

        if (format == null || format.Length < 16) {
            throw new InvalidDataException($"{path} has no usable fmt chunk.");
        }
        int channels = BinaryPrimitives.ReadUInt16LittleEndian(format.AsSpan(2));
        int sampleRate = BinaryPrimitives.ReadInt32LittleEndian(format.AsSpan(4));
        const int extensible = 0xFFFE;
        uint channelMask = BinaryPrimitives.ReadUInt16LittleEndian(format) == extensible && format.Length >= 40 ?
            BinaryPrimitives.ReadUInt32LittleEndian(format.AsSpan(20)) : 0;

        string? document = null;
        if (axml != null) {
            // The XML is UTF-8 unless a byte order mark says otherwise
            using StreamReader reader = new(new MemoryStream(axml), Encoding.UTF8, true);
            document = reader.ReadToEnd();
        }
        return Parse(document, chna, channels, sampleRate, channelMask);
    }

    /// <summary>
    /// Make the scene from the contents of a file's chunks.
    /// </summary>
    /// <param name="axml">The ADM XML document of the axml chunk, or null.</param>
    /// <param name="chna">The contents of the chna chunk, or null.</param>
    /// <param name="channels">Number of channels in the file.</param>
    /// <param name="sampleRate">Sample rate of the file in Hz.</param>
    /// <param name="channelMask">dwChannelMask of a WAVE_FORMAT_EXTENSIBLE file, used when there is no ADM metadata;
    /// 0 for the usual layout of the channel count.</param>
    /// <exception cref="InvalidDataException">The ADM metadata is malformed.</exception>
    /// <exception cref="NotSupportedException">There is no ADM metadata and the channel layout is not known.</exception>
    public static AdmScene Parse(string? axml, byte[]? chna, int channels, int sampleRate, uint channelMask = 0) {
        AdmDocument adm = AdmDocument.Load(axml, chna);
        // No tracks means no ADM audio: a plain WAVE, or one whose axml chunk holds other metadata
        if (adm.TrackUids.Count == 0) {
            return PlainWave(adm, channels, sampleRate, channelMask);
        }
        (List<RenderItem> items, string[] names) = AdmSelection.Select(adm, channels);
        return new(channels, sampleRate, items, names);
    }

    /// <summary>
    /// One DirectSpeakers item per channel of a WAVE file without ADM metadata, from its channel mask.
    /// </summary>
    static AdmScene PlainWave(AdmDocument commonDefinitions, int channels, int sampleRate, uint mask) {
        const uint frontLeft = 0x1, frontRight = 0x2, frontCentre = 0x4, lfe = 0x8, backLeft = 0x10, backRight = 0x20,
            frontLeftOfCentre = 0x40, frontRightOfCentre = 0x80, backCentre = 0x100, sideLeft = 0x200, sideRight = 0x400,
            topCentre = 0x800, topFrontLeft = 0x1000, topFrontCentre = 0x2000, topFrontRight = 0x4000,
            topBackLeft = 0x8000, topBackCentre = 0x10000, topBackRight = 0x20000;
        if (mask == 0) {
            mask = channels switch {
                1 => frontCentre,
                2 => 0x3,
                3 => 0x7,
                4 => 0x33, // Quadraphonic
                5 => 0x37,
                6 => 0x3F, // 5.1
                7 => 0x70F, // 6.1
                8 => 0x63F, // 7.1
                10 => 0x2D03F, // 5.1.4
                12 => 0x2D63F, // 7.1.4
                _ => throw new NotSupportedException($"There is no usual loudspeaker layout for {channels} channels without a channel mask."),
            };
        }
        if (BitOperations.PopCount(mask) != channels || mask > 0x3FFFF) {
            throw new NotSupportedException($"The channel mask 0x{mask:X} is not a known layout for {channels} channels.");
        }

        // What a surround or height pair is called depends on which other pairs the layout has
        bool sides = (mask & (sideLeft | sideRight)) != 0, backs = (mask & (backLeft | backRight)) != 0, sevenBased = sides && backs;
        List<string> labels = [];
        for (uint bit = 1; bit <= topBackRight; bit <<= 1) {
            if ((mask & bit) != 0) {
                labels.Add(bit switch {
                    frontLeft => "M+030",
                    frontRight => "M-030",
                    frontCentre => "M+000",
                    lfe => "LFE1",
                    backLeft => sevenBased ? "M+135" : "M+110",
                    backRight => sevenBased ? "M-135" : "M-110",
                    frontLeftOfCentre => "M+SC",
                    frontRightOfCentre => "M-SC",
                    backCentre => "M+180",
                    sideLeft => sevenBased ? "M+090" : "M+110",
                    sideRight => sevenBased ? "M-090" : "M-110",
                    topCentre => "T+000",
                    topFrontLeft => sevenBased ? "U+045" : "U+030",
                    topFrontCentre => "U+000",
                    topFrontRight => sevenBased ? "U-045" : "U-030",
                    topBackLeft => sevenBased ? "U+135" : "U+110",
                    topBackCentre => "U+180",
                    _ => sevenBased ? "U-135" : "U-110",
                });
            }
        }

        // Positions, the LFE's low-pass and the pack come from the common definitions, which know these labels
        static string Label(AdmChannel channel) {
            string label = channel.Blocks[0].Speakers!.SpeakerLabels[0];
            label = label[(label.LastIndexOf(':') + 1)..];
            return label == "LFE" ? "LFE1" : label;
        }
        List<AdmChannel> speakers = [.. commonDefinitions.Channels.Where(channel => channel.Type == AdmType.DirectSpeakers)];
        string? pack = commonDefinitions.Packs.FirstOrDefault(candidate => candidate.Type == AdmType.DirectSpeakers &&
            candidate.Packs.Count == 0 && candidate.Channels.Select(Label).ToHashSet().SetEquals(labels))?.Id;

        List<RenderItem> items = [];
        string[] names = new string[channels];
        for (int i = 0; i < channels; i++) {
            AdmChannel channel = speakers.First(candidate => Label(candidate) == labels[i]);
            items.Add(new DirectSpeakersItem(i, channel.Blocks[0].Speakers! with {
                SpeakerLabels = [labels[i]],
                LowPass = channel.LowPass,
                AudioPackFormatId = pack,
            }));
            names[i] = channel.Name;
        }
        return new(channels, sampleRate, items, names);
    }
}
