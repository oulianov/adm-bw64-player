using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace AdmBw64Player.FilterExport;

/// <summary>
/// Reads property lists in their binary ("bplist00") and XML forms, the two forms presets and filter file headers
/// come in. Dictionaries are read as <see cref="Dictionary{TKey, TValue}"/> of string to object, arrays as
/// <see cref="List{T}"/> of object, numbers as long or double, data as byte arrays.
/// </summary>
static class PropertyList {
    /// <exception cref="InvalidDataException">The bytes are not a property list this reader understands.</exception>
    public static object Read(ReadOnlySpan<byte> bytes) {
        if (bytes.Length >= 8 && bytes[..6].SequenceEqual("bplist"u8)) {
            return new BinaryReader(bytes.ToArray()).Root();
        }
        try {
            using MemoryStream stream = new(bytes.ToArray());
            // Presets name a DTD that must not be fetched
            using XmlReader reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            XElement? root = XDocument.Load(reader).Root?.Elements().FirstOrDefault();
            return root == null ? throw new InvalidDataException("The property list is empty.") : FromXml(root);
        } catch (XmlException e) {
            throw new InvalidDataException("Not a property list: " + e.Message, e);
        }
    }

    public static Dictionary<string, object> Dictionary(object? value, string what) =>
        value as Dictionary<string, object> ?? throw new InvalidDataException($"{what} is not a dictionary.");

    /// <summary>
    /// A number of a dictionary, whichever way it was stored. Null when the key is missing or not a number.
    /// </summary>
    public static double? Number(Dictionary<string, object> dictionary, string key) =>
        dictionary.TryGetValue(key, out object? value) ? value switch {
            long whole => whole,
            double real => real,
            bool flag => flag ? 1 : 0,
            _ => null
        } : null;

    static object FromXml(XElement element) {
        switch (element.Name.LocalName) {
            case "dict":
                Dictionary<string, object> dictionary = [];
                string? key = null;
                foreach (XElement child in element.Elements()) {
                    if (child.Name.LocalName == "key") {
                        key = child.Value;
                    } else if (key != null) {
                        dictionary[key] = FromXml(child);
                        key = null;
                    }
                }
                return dictionary;
            case "array":
                return element.Elements().Select(FromXml).ToList();
            case "string":
            case "date":
                return element.Value;
            case "integer":
                return long.Parse(element.Value.Trim(), CultureInfo.InvariantCulture);
            case "real":
                return double.Parse(element.Value.Trim(), CultureInfo.InvariantCulture);
            case "true":
                return true;
            case "false":
                return false;
            case "data":
                return Convert.FromBase64String(element.Value);
            default:
                throw new InvalidDataException($"Unknown property list element <{element.Name.LocalName}>.");
        }
    }

    /// <summary>
    /// The binary form: objects anywhere in the file, found through a table of offsets that the 32-byte trailer describes.
    /// </summary>
    sealed class BinaryReader {
        readonly byte[] bytes;
        readonly int offsetSize, referenceSize, tableOffset;
        readonly long count, top;

        public BinaryReader(byte[] bytes) {
            this.bytes = bytes;
            if (bytes.Length < 40) {
                throw new InvalidDataException("The binary property list is cut short.");
            }
            ReadOnlySpan<byte> trailer = bytes.AsSpan(bytes.Length - 32);
            offsetSize = trailer[6];
            referenceSize = trailer[7];
            count = BinaryPrimitives.ReadInt64BigEndian(trailer[8..]);
            top = BinaryPrimitives.ReadInt64BigEndian(trailer[16..]);
            long table = BinaryPrimitives.ReadInt64BigEndian(trailer[24..]);
            if (offsetSize is < 1 or > 8 || referenceSize is < 1 or > 8 || count < 1 || top < 0 || top >= count || table < 8 ||
                table + count * offsetSize > bytes.Length - 32) {
                throw new InvalidDataException("The binary property list has a bad trailer.");
            }
            tableOffset = (int)table;
        }

        public object Root() => Object(top, 0);

        long Unsigned(int at, int size) {
            if (at < 0 || size < 0 || at + size > bytes.Length) {
                throw new InvalidDataException("The binary property list points outside itself.");
            }
            long value = 0;
            for (int i = 0; i < size; i++) {
                value = value << 8 | bytes[at + i];
            }
            return value;
        }

        ReadOnlySpan<byte> Slice(int at, long length) => at >= 0 && length >= 0 && at + length <= bytes.Length ? bytes.AsSpan(at, (int)length) :
            throw new InvalidDataException("The binary property list points outside itself.");

        object Object(long index, int depth) {
            if (index < 0 || index >= count || depth > 64) {
                throw new InvalidDataException("The binary property list has a bad object reference.");
            }
            int at = (int)Unsigned(tableOffset + (int)index * offsetSize, offsetSize);
            int marker = (int)Unsigned(at, 1), kind = marker >> 4, low = marker & 15;
            at++;
            switch (kind) {
                case 0:
                    return low == 9;
                case 1:
                    return Unsigned(at, 1 << low);
                case 2:
                    return low == 2 ? BinaryPrimitives.ReadSingleBigEndian(Slice(at, 4)) : BinaryPrimitives.ReadDoubleBigEndian(Slice(at, 8));
                case 3:
                    return BinaryPrimitives.ReadDoubleBigEndian(Slice(at, 8));
            }

            // The other kinds have a length, which is an integer object of its own when it does not fit the marker
            long length = low;
            if (low == 15) {
                int size = 1 << ((int)Unsigned(at, 1) & 15);
                length = Unsigned(at + 1, size);
                at += 1 + size;
            }
            switch (kind) {
                case 4:
                    return Slice(at, length).ToArray();
                case 5:
                    return Encoding.ASCII.GetString(Slice(at, length));
                case 6:
                    return Encoding.BigEndianUnicode.GetString(Slice(at, length * 2));
                case 8:
                    return Unsigned(at, low + 1);
                case 10:
                case 12:
                    List<object> list = new((int)Math.Min(length, 4096));
                    for (long i = 0; i < length; i++) {
                        list.Add(Object(Unsigned(at + (int)i * referenceSize, referenceSize), depth + 1));
                    }
                    return list;
                case 13:
                    Dictionary<string, object> dictionary = [];
                    for (long i = 0; i < length; i++) {
                        object key = Object(Unsigned(at + (int)i * referenceSize, referenceSize), depth + 1);
                        dictionary[Convert.ToString(key, CultureInfo.InvariantCulture) ?? ""] =
                            Object(Unsigned(at + (int)(length + i) * referenceSize, referenceSize), depth + 1);
                    }
                    return dictionary;
                default:
                    throw new InvalidDataException($"Unknown object kind {kind} in the binary property list.");
            }
        }
    }
}
