// Ports tensorfile.cpp of visr_bear (the format is described in bear/tensorfile.py).
using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Text.Json;

namespace AdmBw64Player.Ear;

/// <summary>
/// Reader of the BEAR's data file format: a JSON document in which arrays of numbers are replaced by references
/// to binary data stored in the same file.
/// </summary>
sealed class Tensorfile : IDisposable {
    const int headerLength = 24;

    /// <summary>
    /// The JSON document. Arrays are objects with "_tenf_type": "array", to pass to <see cref="Shape"/> and <see cref="Read"/>.
    /// </summary>
    public JsonElement Metadata => document.RootElement;

    readonly MemoryMappedFile file;
    readonly MemoryMappedViewAccessor view;
    readonly JsonDocument document;
    readonly long length;

    public Tensorfile(string path) {
        length = new FileInfo(path).Length;
        if (length < headerLength) {
            throw new InvalidDataException("Tensorfile: file not long enough.");
        }
        file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        view = file.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
        try {
            Span<byte> header = stackalloc byte[headerLength];
            view.SafeMemoryMappedViewHandle.ReadSpan(0, header);
            if (!header[..4].SequenceEqual("TENF"u8)) {
                throw new InvalidDataException("Tensorfile: magic number not found.");
            }
            if (BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != 0) {
                throw new InvalidDataException("Tensorfile: unknown version number.");
            }
            ulong dataLength = BinaryPrimitives.ReadUInt64LittleEndian(header[8..]);
            ulong metadataLength = BinaryPrimitives.ReadUInt64LittleEndian(header[16..]);
            if (dataLength > (ulong)length || metadataLength > (ulong)length ||
                headerLength + dataLength + metadataLength > (ulong)length) {
                throw new InvalidDataException("Tensorfile: file not long enough.");
            }
            if (metadataLength == 0) {
                throw new InvalidDataException("Tensorfile: no JSON metadata found.");
            }

            byte[] json = new byte[metadataLength];
            view.SafeMemoryMappedViewHandle.ReadSpan(headerLength + dataLength, json.AsSpan());
            try {
                document = JsonDocument.Parse(json);
            } catch (JsonException e) {
                throw new InvalidDataException($"Tensorfile: could not parse JSON metadata: {e.Message}", e);
            }
        } catch {
            view.Dispose();
            file.Dispose();
            throw;
        }
    }

    public void Dispose() {
        document.Dispose();
        view.Dispose();
        file.Dispose();
    }

    /// <summary>
    /// Number of elements along each dimension of an array.
    /// </summary>
    public static int[] Shape(JsonElement array) {
        if (array.ValueKind != JsonValueKind.Object || !array.TryGetProperty("_tenf_type", out JsonElement type) ||
            type.GetString() != "array") {
            throw new InvalidDataException("Tensorfile: expected an array.");
        }
        return [.. array.GetProperty("shape").EnumerateArray().Select(size => size.GetInt32())];
    }

    /// <summary>
    /// Read elements of an array of 32-bit floats, counted in row-major (C) order from <paramref name="first"/>.
    /// </summary>
    public void Read(JsonElement array, long first, Span<float> destination) {
        int[] shape = Shape(array);
        long[] strides = [.. array.GetProperty("strides").EnumerateArray().Select(stride => stride.GetInt64())];
        if (strides.Length != shape.Length) {
            throw new InvalidDataException("Tensorfile: mismatched strides and shape.");
        }
        string dtype = array.GetProperty("dtype").GetString() ?? "";
        if (dtype is not ("<f4" or ">f4")) {
            throw new InvalidDataException($"Tensorfile: expected 32-bit floats, found {dtype}.");
        }
        bool swap = (dtype[0] == '<') != BitConverter.IsLittleEndian;
        long offset = array.GetProperty("base").GetInt64();

        long count = 1, lowest = 0, highest = 0;
        bool packed = true;
        for (int d = shape.Length - 1; d >= 0; d--) {
            packed &= strides[d] == count * sizeof(float);
            count *= shape[d];
            long reach = strides[d] * (shape[d] - 1);
            lowest += Math.Min(reach, 0);
            highest += Math.Max(reach, 0);
        }
        if (first < 0 || first + destination.Length > count) {
            throw new ArgumentOutOfRangeException(nameof(first));
        }
        if (count > 0 && (offset + lowest < 0 || offset + highest + sizeof(float) > length)) {
            throw new InvalidDataException("Tensorfile: array outside of the file.");
        }

        if (packed) {
            view.SafeMemoryMappedViewHandle.ReadSpan((ulong)(offset + first * sizeof(float)), destination);
        } else {
            // Any other layout in the file: find each element from its indices
            for (int i = 0; i < destination.Length; i++) {
                long rest = first + i, position = offset;
                for (int d = shape.Length - 1; d >= 0; d--) {
                    position += rest % shape[d] * strides[d];
                    rest /= shape[d];
                }
                destination[i] = view.ReadSingle(position);
            }
        }
        if (swap) {
            for (int i = 0; i < destination.Length; i++) {
                destination[i] = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReverseEndianness(BitConverter.SingleToInt32Bits(destination[i])));
            }
        }
    }
}
