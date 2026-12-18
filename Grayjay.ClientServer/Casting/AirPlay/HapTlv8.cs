namespace Grayjay.ClientServer.Casting.AirPlay;

/// <summary>HomeKit Accessory Protocol TLV8 encoding (used by pair-setup / pair-verify).</summary>
public static class HapTlv8
{
    public const int Method = 0;
    public const int Identifier = 1;
    public const int Salt = 2;
    public const int PublicKey = 3;
    public const int Proof = 4;
    public const int EncryptedData = 5;
    public const int State = 6;
    public const int Error = 7;
    public const int RetryDelay = 8;
    public const int Certificate = 9;
    public const int Signature = 10;
    public const int Permissions = 11;
    public const int FragmentData = 12;
    public const int FragmentLast = 13;
    public const int Flags = 19;

    public const int ErrorAuthentication = 2;
    public const int FlagTransient = 0x10;

    public static byte[] Encode(params (int Type, byte[] Value)[] items)
    {
        using var ms = new MemoryStream();
        foreach (var (type, value) in items)
        {
            var v = value ?? Array.Empty<byte>();
            int off = 0;
            do
            {
                int chunk = Math.Min(255, v.Length - off);
                ms.WriteByte((byte)type);
                ms.WriteByte((byte)chunk);
                ms.Write(v, off, chunk);
                off += chunk;
            } while (off < v.Length);
        }
        return ms.ToArray();
    }

    public static Dictionary<int, byte[]> Decode(ReadOnlySpan<byte> data)
    {
        var result = new Dictionary<int, byte[]>();
        int pos = 0;
        int previousType = -1;
        while (pos < data.Length)
        {
            if (pos + 2 > data.Length)
                throw new InvalidDataException("Truncated TLV8 header");
            int type = data[pos];
            int len = data[pos + 1];
            pos += 2;
            if (pos + len > data.Length)
                throw new InvalidDataException("Truncated TLV8 value");
            var chunk = data.Slice(pos, len).ToArray();
            pos += len;
            if (type == previousType && result.TryGetValue(type, out var existing))
            {
                var merged = new byte[existing.Length + chunk.Length];
                Buffer.BlockCopy(existing, 0, merged, 0, existing.Length);
                Buffer.BlockCopy(chunk, 0, merged, existing.Length, chunk.Length);
                result[type] = merged;
            }
            else
            {
                result[type] = chunk;
            }
            previousType = type;
        }
        return result;
    }
}
