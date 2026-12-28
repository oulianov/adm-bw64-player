using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AdmBw64Player;

/// <summary>
/// The files the Dodo and Apap render modes read their filters from, in a folder that is never part of this
/// project (local/filters in a checkout): JSON for parameters and tables, and WAVE files of 32-bit float samples for
/// impulse responses. Both are plain formats any platform reads; legacy/tools/FilterExport writes them from the originals.
/// </summary>
static class FilterFiles {
    /// <summary>
    /// How the JSON files are read and written: property names in camel case, and nothing the reader does not know.
    /// </summary>
    internal static readonly JsonSerializerOptions Json = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>
    /// Read a JSON file of a format, checking that the file says it is of that format.
    /// </summary>
    /// <exception cref="FileNotFoundException">The file is missing; the message names it.</exception>
    /// <exception cref="InvalidDataException">The file is not of the format; the message names it.</exception>
    internal static T ReadJson<T>(string path, string format, Func<T, string> formatOf) {
        if (!File.Exists(path)) {
            throw new FileNotFoundException($"The filter file {path} is missing.", path);
        }
        T contents;
        try {
            contents = JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Json) ?? throw new InvalidDataException($"{path} is empty.");
        } catch (JsonException e) {
            throw new InvalidDataException($"{path} is not in the form expected. {e.Message}", e);
        }
        return formatOf(contents) == format ? contents : throw new InvalidDataException($"{path} is not of the format {format}.");
    }

    /// <summary>
    /// Read a WAVE file of 32-bit float samples.
    /// </summary>
    /// <returns>Per channel, its samples.</returns>
    /// <exception cref="FileNotFoundException">The file is missing; the message names it.</exception>
    /// <exception cref="InvalidDataException">The file is not a WAVE file of these channels, rate and samples; the message names it.</exception>
    internal static float[][] ReadWave(string path, int channels, int sampleRate, int frames) {
        if (!File.Exists(path)) {
            throw new FileNotFoundException($"The filter file {path} is missing.", path);
        }
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length < 12 || !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8)) {
            throw new InvalidDataException($"{path} is not a WAVE file.");
        }
        bool format = false;
        for (int at = 12; at + 8 <= bytes.Length;) {
            ReadOnlySpan<byte> id = bytes.AsSpan(at, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at + 4));
            if (size < 0 || at + 8 + (long)size > bytes.Length) {
                break;
            }
            ReadOnlySpan<byte> chunk = bytes.AsSpan(at + 8, size);
            if (id.SequenceEqual("fmt "u8) && chunk.Length >= 16) {
                // IEEE float, or the extensible form of it
                int tag = BinaryPrimitives.ReadUInt16LittleEndian(chunk);
                if (tag == 0xfffe && chunk.Length >= 26) {
                    tag = BinaryPrimitives.ReadUInt16LittleEndian(chunk[24..]);
                }
                format = tag == 3 && BinaryPrimitives.ReadUInt16LittleEndian(chunk[2..]) == channels &&
                    BinaryPrimitives.ReadInt32LittleEndian(chunk[4..]) == sampleRate && BinaryPrimitives.ReadUInt16LittleEndian(chunk[14..]) == 32;
                if (!format) {
                    throw new InvalidDataException($"{path} is not of {channels} channels of 32-bit float samples at {sampleRate} Hz.");
                }
            } else if (id.SequenceEqual("data"u8) && format) {
                if (chunk.Length != frames * channels * sizeof(float)) {
                    throw new InvalidDataException($"{path} holds {chunk.Length / (channels * sizeof(float))} frames instead of {frames}.");
                }
                float[][] result = [.. Enumerable.Range(0, channels).Select(_ => new float[frames])];
                for (int frame = 0; frame < frames; frame++) {
                    for (int channel = 0; channel < channels; channel++) {
                        result[channel][frame] = BinaryPrimitives.ReadSingleLittleEndian(chunk[((frame * channels + channel) * sizeof(float))..]);
                    }
                }
                return result;
            }
            at += 8 + size + (size & 1);
        }
        throw new InvalidDataException($"{path} has no samples after its format.");
    }
}
