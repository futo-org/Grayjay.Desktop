using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Grayjay.ClientServer.Casting.AirPlay;

/// <summary>HomeKit Accessory Protocol crypto primitives: HKDF, ChaCha20-Poly1305, X25519, Ed25519, SRP-6a and the HAP frame session.</summary>
public static class HapCrypto
{
    /// <summary>HKDF-SHA512 (RFC 5869) with UTF-8 salt/info, as used by AirPlay/HAP for deriving 32-byte keys.</summary>
    public static byte[] Hkdf(byte[] ikm, string salt, string info, int length = 32)
    {
        var hkdf = new HkdfBytesGenerator(new Sha512Digest());
        hkdf.Init(new HkdfParameters(ikm, Encoding.UTF8.GetBytes(salt), Encoding.UTF8.GetBytes(info)));
        var okm = new byte[length];
        hkdf.GenerateBytes(okm, 0, length);
        return okm;
    }

    /// <summary>12-byte ChaCha20 nonce made of a 4-zero prefix and an 8-byte UTF-8 label.</summary>
    public static byte[] LabelNonce(string label)
    {
        var nonce = new byte[12];
        var b = Encoding.ASCII.GetBytes(label);
        Buffer.BlockCopy(b, 0, nonce, 4, Math.Min(8, b.Length));
        return nonce;
    }

    public static byte[] Seal(byte[] key, byte[] nonce, byte[] plaintext, byte[]? aad = null)
    {
        var cipher = new Org.BouncyCastle.Crypto.Modes.ChaCha20Poly1305();
        var aadBytes = aad ?? Array.Empty<byte>();
        cipher.Init(true, new AeadParameters(new KeyParameter(key), 128, nonce, aadBytes));
        var outBuf = new byte[cipher.GetOutputSize(plaintext.Length)];
        int len = cipher.ProcessBytes(plaintext, 0, plaintext.Length, outBuf, 0);
        len += cipher.DoFinal(outBuf, len);
        if (len != outBuf.Length) Array.Resize(ref outBuf, len);
        return outBuf;
    }

    public static byte[] Open(byte[] key, byte[] nonce, byte[] ciphertext, byte[]? aad = null)
    {
        var cipher = new Org.BouncyCastle.Crypto.Modes.ChaCha20Poly1305();
        var aadBytes = aad ?? Array.Empty<byte>();
        cipher.Init(false, new AeadParameters(new KeyParameter(key), 128, nonce, aadBytes));
        var outBuf = new byte[cipher.GetOutputSize(ciphertext.Length)];
        int len = cipher.ProcessBytes(ciphertext, 0, ciphertext.Length, outBuf, 0);
        len += cipher.DoFinal(outBuf, len);
        if (len != outBuf.Length) Array.Resize(ref outBuf, len);
        return outBuf;
    }

    // ------------------------- Ed25519 -------------------------

    public static byte[] Ed25519PublicKey(byte[] seed32)
    {
        var priv = new Ed25519PrivateKeyParameters(seed32, 0);
        return priv.GeneratePublicKey().GetEncoded();
    }

    public static byte[] Ed25519Sign(byte[] seed32, byte[] message)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(seed32, 0));
        signer.BlockUpdate(message, 0, message.Length);
        return signer.GenerateSignature();
    }

    public static bool Ed25519Verify(byte[] publicKey32, byte[] message, byte[] signature)
    {
        try
        {
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(publicKey32, 0));
            verifier.BlockUpdate(message, 0, message.Length);
            return verifier.VerifySignature(signature);
        }
        catch
        {
            return false;
        }
    }

    // ------------------------- X25519 -------------------------

    public static (byte[] PrivateKey, byte[] PublicKey) X25519Generate()
    {
        var priv = new byte[32];
        RandomNumberGenerator.Fill(priv);
        var key = new X25519PrivateKeyParameters(priv, 0);
        return (priv, key.GeneratePublicKey().GetEncoded());
    }

    public static byte[] X25519Shared(byte[] privateKey32, byte[] peerPublicKey32)
    {
        var priv = new X25519PrivateKeyParameters(privateKey32, 0);
        var agreement = new X25519Agreement();
        agreement.Init(priv);
        var shared = new byte[agreement.AgreementSize];
        agreement.CalculateAgreement(new X25519PublicKeyParameters(peerPublicKey32, 0), shared, 0);
        return shared;
    }

    // ------------------------- SRP-6a -------------------------

    /// <summary>SRP-6a client compatible with HomeKit pair-setup (SHA-512, 3072-bit group). Mirrors the srptools arithmetic pyatv uses.</summary>
    public sealed class SrpClient6a
    {
        private const string PrimeHex = "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3BE39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200CBBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF";
        private const string GeneratorHex = "5";

        private readonly BigInteger _n;
        private readonly BigInteger _g;
        private readonly byte[] _nBytes;
        private readonly string _username;
        private readonly string _password;
        private readonly BigInteger _a;
        private readonly BigInteger _clientPublic;
        private BigInteger _serverPublic;
        private byte[] _salt = Array.Empty<byte>();
        public byte[] SessionKey { get; private set; } = Array.Empty<byte>();
        public byte[] Proof { get; private set; } = Array.Empty<byte>();
        public byte[] ExpectedServerProof { get; private set; } = Array.Empty<byte>();

        public byte[] PublicA => UnsignedToBytes(_clientPublic);

        public SrpClient6a(string username, string password)
        {
            _n = BigInteger.Parse("0" + PrimeHex, System.Globalization.NumberStyles.HexNumber);
            _g = BigInteger.Parse(GeneratorHex, System.Globalization.NumberStyles.HexNumber);
            _nBytes = UnsignedToBytes(_n);
            _username = username;
            _password = password;
            var rand = new byte[64];
            RandomNumberGenerator.Fill(rand);
            _a = new BigInteger(rand, isUnsigned: true, isBigEndian: true);
            _clientPublic = BigInteger.ModPow(_g, _a, _n);
        }

        private static byte[] UnsignedToBytes(BigInteger v)
        {
            if (v.IsZero)
                return new byte[] { 0 };
            var raw = v.ToByteArray(isUnsigned: true, isBigEndian: true);
            int i = 0;
            while (i < raw.Length - 1 && raw[i] == 0) i++;
            if (i > 0)
                raw = raw.AsSpan(i).ToArray();
            return raw;
        }

        private byte[] Pad(BigInteger v)
        {
            var raw = UnsignedToBytes(v);
            if (raw.Length >= _nBytes.Length)
                return raw;
            var padded = new byte[_nBytes.Length];
            Buffer.BlockCopy(raw, 0, padded, _nBytes.Length - raw.Length, raw.Length);
            return padded;
        }

        private static byte[] Hash(params object[] args)
        {
            using var ms = new MemoryStream();
            foreach (var arg in args)
            {
                switch (arg)
                {
                    case BigInteger bi:
                        ms.Write(UnsignedToBytes(bi));
                        break;
                    case byte[] b:
                        ms.Write(b, 0, b.Length);
                        break;
                    case string s:
                        var sb = Encoding.UTF8.GetBytes(s);
                        ms.Write(sb, 0, sb.Length);
                        break;
                }
            }
            return SHA512.HashData(ms.ToArray());
        }

        private static BigInteger HashInt(params object[] args)
        {
            return new BigInteger(Hash(args), isUnsigned: true, isBigEndian: true);
        }

        /// <summary>Runs the SRP client exchange given the device's M2 (salt + server public B). Returns the client proof M1.</summary>
        public byte[] Respond(byte[] salt, byte[] serverPublicBytes)
        {
            _salt = salt;
            _serverPublic = new BigInteger(serverPublicBytes, isUnsigned: true, isBigEndian: true);
            if (_serverPublic % _n == 0)
                throw new InvalidOperationException("Invalid SRP server public key");

            var k = HashInt(_n, Pad(_g));
            var innerHash = Hash(_username, ":", _password);
            var x = HashInt(_salt, innerHash);
            var u = HashInt(Pad(_clientPublic), Pad(_serverPublic));

            var verifier = BigInteger.ModPow(_g, x, _n);
            var srpBase = ((_serverPublic - (k * verifier)) % _n + _n) % _n;
            var s = BigInteger.ModPow(srpBase, _a + (u * x), _n);
            SessionKey = Hash(s);

            var hN = HashInt(_n);
            var hG = HashInt(_g);
            var hXor = UnsignedToBytes(hN ^ hG);
            var hI = HashInt(_username);
            Proof = Hash(hXor, hI, _salt, _clientPublic, _serverPublic, SessionKey);
            ExpectedServerProof = Hash(_clientPublic, Proof, SessionKey);
            return Proof;
        }

        public bool VerifyServer(byte[] serverProof)
        {
            if (serverProof.Length != ExpectedServerProof.Length)
                return false;
            return CryptographicOperations.FixedTimeEquals(serverProof, ExpectedServerProof);
        }
    }

    // ------------------------- HAP session framing -------------------------

    /// <summary>HAP session encryption: 2-byte little-endian length prefix + ChaCha20-Poly1305 (AAD = prefix), 1024-byte frames, 8-byte LE counter nonces padded to 12.</summary>
    public sealed class HapSession
    {
        private const int FrameLength = 1024;
        private const int AuthTagLength = 16;
        private readonly byte[] _outKey;
        private readonly byte[] _inKey;
        private readonly object _outLock = new();
        private readonly object _inLock = new();
        private ulong _outCounter;
        private ulong _inCounter;
        private byte[] _inBuffer = Array.Empty<byte>();

        public HapSession(byte[] outputKey, byte[] inputKey)
        {
            _outKey = outputKey;
            _inKey = inputKey;
        }

        private static byte[] Nonce(ulong counter)
        {
            var nonce = new byte[12];
            BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4), counter);
            return nonce;
        }

        public byte[] Encrypt(byte[] plaintext)
        {
            lock (_outLock)
            {
                if (plaintext.Length == 0)
                    return Array.Empty<byte>();
                using var ms = new MemoryStream();
                int off = 0;
                while (off < plaintext.Length)
                {
                    int len = Math.Min(FrameLength, plaintext.Length - off);
                    var frame = new byte[len];
                    Buffer.BlockCopy(plaintext, off, frame, 0, len);
                    var aad = new byte[2];
                    BinaryPrimitives.WriteUInt16LittleEndian(aad, (ushort)len);
                    var sealedFrame = Seal(_outKey, Nonce(_outCounter++), frame, aad);
                    ms.Write(aad, 0, 2);
                    ms.Write(sealedFrame, 0, sealedFrame.Length);
                    off += len;
                }
                return ms.ToArray();
            }
        }

        public byte[] Decrypt(byte[] data)
        {
            lock (_inLock)
            {
                var buf = new byte[_inBuffer.Length + data.Length];
                Buffer.BlockCopy(_inBuffer, 0, buf, 0, _inBuffer.Length);
                Buffer.BlockCopy(data, 0, buf, _inBuffer.Length, data.Length);
                int pos = 0;
                using var ms = new MemoryStream();
                while (buf.Length - pos >= 2)
                {
                    int len = buf[pos] | (buf[pos + 1] << 8);
                    if (len < 1 || len > FrameLength)
                        throw new InvalidDataException($"Invalid HAP frame length {len}");
                    int blockLen = len + AuthTagLength;
                    if (buf.Length - pos < 2 + blockLen)
                        break;
                    var aad = new byte[2];
                    Buffer.BlockCopy(buf, pos, aad, 0, 2);
                    var block = new byte[blockLen];
                    Buffer.BlockCopy(buf, pos + 2, block, 0, blockLen);
                    var plain = Open(_inKey, Nonce(_inCounter++), block, aad);
                    ms.Write(plain, 0, plain.Length);
                    pos += 2 + blockLen;
                }
                _inBuffer = pos >= buf.Length ? Array.Empty<byte>() : buf.AsSpan(pos).ToArray();
                return ms.ToArray();
            }
        }
    }
}
