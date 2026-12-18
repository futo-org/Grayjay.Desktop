using System.Buffers.Binary;
using System.Collections;
using System.Text;

namespace Grayjay.ClientServer.Casting.AirPlay;

/// <summary>Minimal binary property list (bplist00) encoder/decoder for the AirPlay wire protocol.</summary>
public static class BinaryPlist
{
    private sealed class Node
    {
        public byte[]? Primitive;
        public bool IsDict;
        public bool IsArray;
        public readonly List<int> Refs = new();
        public int Count;
    }

    // ----------------------------- Encode -----------------------------

    public static byte[] Encode(object? value)
    {
        var nodes = new List<Node>();
        int top = AddNode(value, nodes);
        int refSize = nodes.Count <= 0xFF ? 1 : nodes.Count <= 0xFFFF ? 2 : 4;
        using var ms = new MemoryStream();
        var magic = Encoding.ASCII.GetBytes("bplist00");
        ms.Write(magic, 0, magic.Length);
        var offsets = new int[nodes.Count];
        for (int i = 0; i < nodes.Count; i++)
        {
            offsets[i] = (int)ms.Position;
            WriteNode(ms, nodes[i], refSize);
        }
        int offsetTableOffset = (int)ms.Position;
        int offsetSize = offsetTableOffset <= 0xFF ? 1 : offsetTableOffset <= 0xFFFF ? 2 : offsetTableOffset <= 0xFFFFFF ? 3 : 4;
        foreach (var off in offsets)
            WriteUInt(ms, (ulong)off, offsetSize);
        ms.Write(new byte[6], 0, 6);
        ms.WriteByte((byte)offsetSize);
        ms.WriteByte((byte)refSize);
        WriteUInt(ms, (ulong)nodes.Count, 8);
        WriteUInt(ms, (ulong)top, 8);
        WriteUInt(ms, (ulong)offsetTableOffset, 8);
        return ms.ToArray();
    }

    private static int AddNode(object? value, List<Node> nodes)
    {
        switch (value)
        {
            case null:
                return AddPrim(nodes, new byte[] { 0x00 });
            case bool b:
                return AddPrim(nodes, new byte[] { b ? (byte)0x09 : (byte)0x08 });
            case string s:
                return AddPrim(nodes, EncodeString(s));
            case byte[] bytes:
                return AddPrim(nodes, EncodeData(bytes));
            case sbyte or byte or short or ushort or int or uint or long:
                return AddPrim(nodes, EncodeInt(Convert.ToInt64(value)));
            case ulong ul:
                return AddPrim(nodes, EncodeInt(unchecked((long)ul)));
            case float or double or decimal:
                return AddPrim(nodes, EncodeReal(Convert.ToDouble(value)));
            case DateTime dt:
                {
                    var b = new byte[9];
                    b[0] = 0x33;
                    BinaryPrimitives.WriteDoubleBigEndian(b.AsSpan(1), (dt.ToUniversalTime() - new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds);
                    return AddPrim(nodes, b);
                }
            case IDictionary dict:
                {
                    var node = new Node { IsDict = true, Count = dict.Count };
                    int idx = nodes.Count;
                    nodes.Add(node);
                    var keys = new List<int>(dict.Count);
                    var vals = new List<int>(dict.Count);
                    foreach (DictionaryEntry entry in dict)
                    {
                        keys.Add(AddNode(entry.Key?.ToString() ?? "", nodes));
                        vals.Add(AddNode(entry.Value, nodes));
                    }
                    node.Refs.AddRange(keys);
                    node.Refs.AddRange(vals);
                    return idx;
                }
            case IEnumerable e:
                {
                    var items = new List<int>();
                    foreach (var item in e)
                        items.Add(AddNode(item, nodes));
                    var node = new Node { IsArray = true, Count = items.Count };
                    node.Refs.AddRange(items);
                    int idx = nodes.Count;
                    nodes.Add(node);
                    return idx;
                }
            default:
                return AddPrim(nodes, EncodeString(value.ToString() ?? ""));
        }
    }

    private static int AddPrim(List<Node> nodes, byte[] primitive)
    {
        nodes.Add(new Node { Primitive = primitive });
        return nodes.Count - 1;
    }

    private static byte[] EncodeInt(long v)
    {
        if (v >= 0)
        {
            if (v <= 0xFF)
                return new byte[] { 0x10, (byte)v };
            if (v <= 0xFFFF)
            {
                var b = new byte[3];
                b[0] = 0x11;
                BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(1), (ushort)v);
                return b;
            }
            if (v <= 0xFFFFFFFF)
            {
                var b = new byte[5];
                b[0] = 0x12;
                BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(1), (uint)v);
                return b;
            }
        }
        var bb = new byte[9];
        bb[0] = 0x13;
        BinaryPrimitives.WriteInt64BigEndian(bb.AsSpan(1), v);
        return bb;
    }

    private static byte[] EncodeReal(double v)
    {
        var b = new byte[9];
        b[0] = 0x23;
        BinaryPrimitives.WriteDoubleBigEndian(b.AsSpan(1), v);
        return b;
    }

    private static byte[] EncodeString(string s)
    {
        bool ascii = true;
        foreach (char c in s)
            if (c > 0x7F) { ascii = false; break; }
        using var ms = new MemoryStream();
        if (ascii)
        {
            WriteHeader(ms, 0x50, s.Length);
            ms.Write(Encoding.ASCII.GetBytes(s));
        }
        else
        {
            WriteHeader(ms, 0x60, s.Length);
            ms.Write(Encoding.BigEndianUnicode.GetBytes(s));
        }
        return ms.ToArray();
    }

    private static byte[] EncodeData(byte[] data)
    {
        using var ms = new MemoryStream();
        WriteHeader(ms, 0x40, data.Length);
        ms.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    private static void WriteHeader(Stream ms, int markerBase, int count)
    {
        if (count < 15)
        {
            ms.WriteByte((byte)(markerBase | count));
        }
        else
        {
            ms.WriteByte((byte)(markerBase | 0x0F));
            var len = EncodeInt(count);
            ms.Write(len, 0, len.Length);
        }
    }

    private static void WriteNode(Stream ms, Node node, int refSize)
    {
        if (node.Primitive != null)
        {
            ms.Write(node.Primitive, 0, node.Primitive.Length);
            return;
        }
        if (node.IsArray)
        {
            WriteHeader(ms, 0xA0, node.Count);
            foreach (var r in node.Refs)
                WriteUInt(ms, (ulong)r, refSize);
            return;
        }
        if (node.IsDict)
        {
            WriteHeader(ms, 0xD0, node.Count);
            foreach (var r in node.Refs)
                WriteUInt(ms, (ulong)r, refSize);
        }
    }

    private static void WriteUInt(Stream ms, ulong value, int size)
    {
        for (int i = size - 1; i >= 0; i--)
            ms.WriteByte((byte)(value >> (8 * i)));
    }

    // ----------------------------- Decode -----------------------------

    private sealed class Decoder
    {
        private const int MaxDepth = 32;
        private const long MaxCollectionItems = 1_000_000;
        public readonly byte[] Data;
        public readonly int RefSize;
        public readonly long OffsetsOffset;
        public readonly int OffsetSize;
        public readonly long NumObjects;

        public Decoder(byte[] data, int offsetSize, int refSize, long offsetsOffset, long numObjects)
        {
            Data = data;
            OffsetSize = offsetSize;
            RefSize = refSize;
            OffsetsOffset = offsetsOffset;
            NumObjects = numObjects;
        }

        public object? ReadObject(long offset) => ReadObject(offset, 0);

        private object? ReadObject(long offset, int depth)
        {
            if (depth > MaxDepth)
                throw new InvalidDataException("bplist nesting exceeds the maximum allowed depth");
            if (offset < 0 || offset >= Data.Length)
                throw new InvalidDataException("bplist object offset out of range");
            int pos = (int)offset;
            byte marker = Data[pos];
            int type = marker >> 4;
            int info = marker & 0x0F;
            switch (type)
            {
                case 0x0:
                    return info switch { 0x0 => null, 0x8 => false, 0x9 => true, 0xF => null, _ => null };
                case 0x1:
                    {
                        if (info > 3)
                            throw new InvalidDataException($"Unsupported bplist int size {info}");
                        int size = 1 << info;
                        ulong v = ReadUInt(Data, pos + 1, size);
                        if (size == 8 && (v >> 63) != 0)
                            return unchecked((long)v);
                        return (long)v;
                    }
                case 0x2:
                    {
                        if (info == 2)
                        {
                            EnsureRange(pos + 1, 4);
                            return (double)BinaryPrimitives.ReadSingleBigEndian(Data.AsSpan(pos + 1, 4));
                        }
                        if (info == 3)
                        {
                            EnsureRange(pos + 1, 8);
                            return BinaryPrimitives.ReadDoubleBigEndian(Data.AsSpan(pos + 1, 8));
                        }
                        throw new InvalidDataException($"Unsupported bplist real size {info}");
                    }
                case 0x3:
                    {
                        if (info != 3) throw new InvalidDataException($"Unsupported bplist date size {info}");
                        EnsureRange(pos + 1, 8);
                        double sec = BinaryPrimitives.ReadDoubleBigEndian(Data.AsSpan(pos + 1, 8));
                        return new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(sec);
                    }
                case 0x4:
                    {
                        var (len, dataPos) = ReadLength(pos, info);
                        EnsureRange(dataPos, len);
                        var outBytes = new byte[len];
                        Array.Copy(Data, dataPos, outBytes, 0, len);
                        return outBytes;
                    }
                case 0x5:
                    {
                        var (len, dataPos) = ReadLength(pos, info);
                        EnsureRange(dataPos, len);
                        return Encoding.Latin1.GetString(Data, dataPos, (int)len);
                    }
                case 0x6:
                    {
                        var (len, dataPos) = ReadLength(pos, info);
                        if (len > int.MaxValue / 2)
                            throw new InvalidDataException("bplist string length out of range");
                        EnsureRange(dataPos, len * 2);
                        return Encoding.BigEndianUnicode.GetString(Data, dataPos, (int)(len * 2));
                    }
                case 0x8:
                    {
                        int size = info + 1;
                        return (long)ReadUInt(Data, pos + 1, size);
                    }
                case 0xA:
                case 0xC:
                    {
                        var (count, refPos) = ReadLength(pos, info);
                        if (count < 0 || count > MaxCollectionItems)
                            throw new InvalidDataException("bplist array length out of range");
                        EnsureRange(refPos, checked(count * RefSize));
                        var list = new List<object?>((int)Math.Min(count, 4096));
                        for (long i = 0; i < count; i++)
                        {
                            long refIdx = (long)ReadUInt(Data, refPos + (long)i * RefSize, RefSize);
                            list.Add(ReadObject(ReadOffset(refIdx), depth + 1));
                        }
                        return list;
                    }
                case 0xD:
                    {
                        var (count, refPos) = ReadLength(pos, info);
                        if (count < 0 || count > MaxCollectionItems)
                            throw new InvalidDataException("bplist dictionary length out of range");
                        EnsureRange(refPos, checked(count * 2 * RefSize));
                        var dict = new Dictionary<string, object?>((int)Math.Min(count, 4096));
                        for (long i = 0; i < count; i++)
                        {
                            long keyRef = (long)ReadUInt(Data, refPos + (long)i * RefSize, RefSize);
                            long valRef = (long)ReadUInt(Data, refPos + (long)(count + i) * RefSize, RefSize);
                            var key = ReadObject(ReadOffset(keyRef), depth + 1);
                            var val = ReadObject(ReadOffset(valRef), depth + 1);
                            dict[key?.ToString() ?? ""] = val;
                        }
                        return dict;
                    }
                default:
                    throw new InvalidDataException($"Unsupported bplist object type 0x{type:X}");
            }
        }

        private void EnsureRange(long offset, long length)
        {
            if (offset < 0 || length < 0 || offset > Data.Length - length)
                throw new InvalidDataException("bplist object exceeds the data bounds");
        }

        private long ReadOffset(long objectIndex)
        {
            if (objectIndex < 0 || objectIndex >= NumObjects)
                throw new InvalidDataException("bplist object reference out of range");
            return (long)ReadUInt(Data, OffsetsOffset + objectIndex * OffsetSize, OffsetSize);
        }

        private (long length, int dataPos) ReadLength(int pos, int info)
        {
            if (info < 15)
                return (info, pos + 1);
            if (pos + 1 >= Data.Length)
                throw new InvalidDataException("Truncated bplist length");
            byte marker = Data[pos + 1];
            if ((marker >> 4) != 1)
                throw new InvalidDataException("Unsupported bplist length marker");
            int size = 1 << (marker & 0x0F);
            if (size > 8)
                throw new InvalidDataException("bplist length integer is too large");
            var len = (long)ReadUInt(Data, pos + 2, size);
            if (len < 0)
                throw new InvalidDataException("Negative bplist length");
            return (len, pos + 2 + size);
        }
    }

    private static ulong ReadUInt(byte[] data, long offset, int size)
    {
        if (offset < 0 || size <= 0 || size > 8 || offset > data.Length - size)
            throw new InvalidDataException("bplist integer read exceeds the data bounds");
        ulong v = 0;
        for (int i = 0; i < size; i++)
            v = (v << 8) | data[offset + i];
        return v;
    }

    private const int MaxPlistBytes = 16 * 1024 * 1024;

    public static object? Decode(byte[] data)
    {
        if (data == null || data.Length < 40)
            throw new InvalidDataException("Not a binary plist");
        if (data.Length > MaxPlistBytes)
            throw new InvalidDataException("Binary plist is too large");
        if (Encoding.ASCII.GetString(data, 0, 6) != "bplist")
            throw new InvalidDataException("Not a binary plist");
        int trailerPos = data.Length - 32;
        int offsetSize = data[trailerPos + 6];
        int refSize = data[trailerPos + 7];
        long numObjects = (long)ReadUInt(data, trailerPos + 8, 8);
        long topObject = (long)ReadUInt(data, trailerPos + 16, 8);
        long offsetTableOffset = (long)ReadUInt(data, trailerPos + 24, 8);
        if (offsetSize < 1 || offsetSize > 4 || refSize < 1 || refSize > 8 || numObjects <= 0 || topObject < 0 || topObject >= numObjects)
            throw new InvalidDataException("Invalid bplist trailer");
        if (offsetTableOffset < 0 || offsetTableOffset >= trailerPos || numObjects > (trailerPos - offsetTableOffset) / offsetSize)
            throw new InvalidDataException("Invalid bplist offset table");
        var decoder = new Decoder(data, offsetSize, refSize, offsetTableOffset, numObjects);
        long topOffset = (long)ReadUInt(data, offsetTableOffset + topObject * offsetSize, offsetSize);
        return decoder.ReadObject(topOffset);
    }
}
