using System.Security.Cryptography;
using System.Text;

namespace Grayjay.ClientServer.Casting.AirPlay;

/// <summary>Stored HomeKit long-term pairing between this sender and one AirPlay receiver.</summary>
public class AirPlayCredentials
{
    public string DeviceKey { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientSeedHex { get; set; } = "";
    public string ClientPublicHex { get; set; } = "";
    public string ReceiverId { get; set; } = "";
    public string ReceiverPublicHex { get; set; } = "";
    public string? Password { get; set; }
}

public sealed class AirPlayPairingException : Exception
{
    public bool CredentialsRejected { get; init; }
    public bool PinRejected { get; init; }
    public AirPlayPairingException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>HAP pair-setup (PIN) and pair-verify for AirPlay receivers.</summary>
public static class AirPlayPairing
{
    private const string OctetStream = "application/octet-stream";
    private static Dictionary<string, string> PairingHeaders => new() { ["X-Apple-HKP"] = "3" };

    private static byte[] HexParse(string hex) => Convert.FromHexString(hex);
    private static string HexFormat(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    private static byte[] Concat(params byte[][] parts)
    {
        int total = parts.Sum(p => p.Length);
        var result = new byte[total];
        int off = 0;
        foreach (var p in parts)
        {
            Buffer.BlockCopy(p, 0, result, off, p.Length);
            off += p.Length;
        }
        return result;
    }

    private static Dictionary<int, byte[]> ParseTlv(AirPlayHttpResponse resp, bool pairSetup)
    {
        var tlv = resp.Body.Length > 0 ? HapTlv8.Decode(resp.Body) : new Dictionary<int, byte[]>();
        if (tlv.TryGetValue(HapTlv8.Error, out var err) && err.Length > 0)
        {
            bool auth = err[0] == HapTlv8.ErrorAuthentication;
            throw new AirPlayPairingException($"Pairing error {err[0]}")
            {
                PinRejected = auth && pairSetup,
                CredentialsRejected = auth && !pairSetup
            };
        }
        if (resp.Status < 200 || resp.Status >= 300)
        {
            bool authStatus = resp.Status is 401 or 403 or 470;
            throw new AirPlayPairingException($"Pairing request failed with HTTP {resp.Status}")
            {
                PinRejected = pairSetup && (resp.Status is 401 or 403),
                CredentialsRejected = !pairSetup && authStatus
            };
        }
        return tlv;
    }

    private static byte[] RequireTlv(Dictionary<int, byte[]> tlv, int type, string name)
    {
        if (!tlv.TryGetValue(type, out var value) || value.Length == 0)
            throw new AirPlayPairingException($"Receiver sent no {name}");
        return value;
    }

    /// <summary>A PIN pairing in progress: the receiver is showing a code on screen, waiting for FinishAsync.</summary>
    public sealed class PinPairingSession : IDisposable
    {
        private readonly AirPlayConnection _conn;
        private readonly byte[] _salt;
        private readonly byte[] _serverPublic;
        private bool _finished;

        internal PinPairingSession(AirPlayConnection conn, byte[] salt, byte[] serverPublic)
        {
            _conn = conn;
            _salt = salt;
            _serverPublic = serverPublic;
        }

        public async Task<AirPlayCredentials> FinishAsync(string deviceKey, string pin, CancellationToken ct)
        {
            if (_finished) throw new InvalidOperationException("Pairing already finished");
            _finished = true;
            var srp = new HapCrypto.SrpClient6a("Pair-Setup", pin);
            var proof = srp.Respond(_salt, _serverPublic);
            var m4Resp = await _conn.RequestAsync("POST", "/pair-setup", "HTTP/1.1", PairingHeaders,
                HapTlv8.Encode((HapTlv8.State, new byte[] { 3 }), (HapTlv8.PublicKey, srp.PublicA), (HapTlv8.Proof, proof)),
                OctetStream, ct);
            var m4 = ParseTlv(m4Resp, pairSetup: true);
            if (m4.TryGetValue(HapTlv8.Proof, out var serverProof) && serverProof.Length > 0)
            {
                if (!srp.VerifyServer(serverProof))
                    throw new AirPlayPairingException("Receiver's SRP proof does not match");
            }

            var secret = srp.SessionKey;
            var key = HapCrypto.Hkdf(secret, "Pair-Setup-Encrypt-Salt", "Pair-Setup-Encrypt-Info");

            var seed = new byte[32];
            RandomNumberGenerator.Fill(seed);
            var senderId = Guid.NewGuid().ToString();
            var senderIdBytes = Encoding.UTF8.GetBytes(senderId);
            var senderPub = HapCrypto.Ed25519PublicKey(seed);
            var senderX = HapCrypto.Hkdf(secret, "Pair-Setup-Controller-Sign-Salt", "Pair-Setup-Controller-Sign-Info");
            var senderSig = HapCrypto.Ed25519Sign(seed, Concat(senderX, senderIdBytes, senderPub));
            var m5Plain = HapTlv8.Encode(
                (HapTlv8.Identifier, senderIdBytes),
                (HapTlv8.PublicKey, senderPub),
                (HapTlv8.Signature, senderSig));
            var m6Resp = await _conn.RequestAsync("POST", "/pair-setup", "HTTP/1.1", PairingHeaders,
                HapTlv8.Encode((HapTlv8.State, new byte[] { 5 }), (HapTlv8.EncryptedData, HapCrypto.Seal(key, HapCrypto.LabelNonce("PS-Msg05"), m5Plain))),
                OctetStream, ct);
            var m6 = ParseTlv(m6Resp, pairSetup: true);
            var receiverEncrypted = RequireTlv(m6, HapTlv8.EncryptedData, "encrypted data");
            byte[] receiverPlain;
            try
            {
                receiverPlain = HapCrypto.Open(key, HapCrypto.LabelNonce("PS-Msg06"), receiverEncrypted);
            }
            catch (Exception ex)
            {
                throw new AirPlayPairingException("Could not decrypt receiver pairing data", ex);
            }
            var receiver = HapTlv8.Decode(receiverPlain);
            var receiverIdBytes = RequireTlv(receiver, HapTlv8.Identifier, "identifier");
            var receiverPub = RequireTlv(receiver, HapTlv8.PublicKey, "public key");
            var receiverSig = RequireTlv(receiver, HapTlv8.Signature, "signature");
            var receiverX = HapCrypto.Hkdf(secret, "Pair-Setup-Accessory-Sign-Salt", "Pair-Setup-Accessory-Sign-Info");
            if (!HapCrypto.Ed25519Verify(receiverPub, Concat(receiverX, receiverIdBytes, receiverPub), receiverSig))
                throw new AirPlayPairingException("Receiver's signature does not match");

            return new AirPlayCredentials
            {
                DeviceKey = deviceKey,
                ClientId = senderId,
                ClientSeedHex = HexFormat(seed),
                ClientPublicHex = HexFormat(senderPub),
                ReceiverId = Encoding.UTF8.GetString(receiverIdBytes),
                ReceiverPublicHex = HexFormat(receiverPub),
            };
        }

        public void Dispose() => _conn.Dispose();
    }

    /// <summary>
    /// Starts PIN pair-setup: asks the receiver to show a code (/pair-pin-start) and sends the SRP start.
    /// The receiver displays a 4-digit PIN that the user must enter to finish the pairing.
    /// </summary>
    public static Task<PinPairingSession> StartPinPairingAsync(string host, int port, CancellationToken ct)
        => StartPairingAsync(host, port, showPin: true, ct);

    public static Task<PinPairingSession> StartPasswordPairingAsync(string host, int port, CancellationToken ct)
        => StartPairingAsync(host, port, showPin: false, ct);

    private static async Task<PinPairingSession> StartPairingAsync(string host, int port, bool showPin, CancellationToken ct)
    {
        var conn = await AirPlayConnection.ConnectAsync(host, port, ct);
        try
        {
            if (showPin)
                await conn.RequestAsync("POST", "/pair-pin-start", "HTTP/1.1", PairingHeaders, Array.Empty<byte>(), OctetStream, ct);
            var m2Resp = await conn.RequestAsync("POST", "/pair-setup", "HTTP/1.1", PairingHeaders,
                HapTlv8.Encode((HapTlv8.Method, new byte[] { 0 }), (HapTlv8.State, new byte[] { 1 })),
                OctetStream, ct);
            var m2 = ParseTlv(m2Resp, pairSetup: true);
            var salt = RequireTlv(m2, HapTlv8.Salt, "salt");
            var serverPublic = RequireTlv(m2, HapTlv8.PublicKey, "public key");
            return new PinPairingSession(conn, salt, serverPublic);
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Transient pair-setup: an ephemeral pairing that lasts one connection and needs no code on screen.
    /// The receiver must allow it (its status flags do not require a PIN).
    /// </summary>
    public static async Task<AirPlayConnection> ConnectTransientVerifiedAsync(string host, int port, CancellationToken ct)
    {
        var conn = await AirPlayConnection.ConnectAsync(host, port, ct);
        try
        {
            var shared = await TransientPairAsync(conn, ct);
            conn.EnableEncryption(
                HapCrypto.Hkdf(shared, "Control-Salt", "Control-Write-Encryption-Key"),
                HapCrypto.Hkdf(shared, "Control-Salt", "Control-Read-Encryption-Key"));
            conn.SharedSecret = shared;
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private static async Task<byte[]> TransientPairAsync(AirPlayConnection conn, CancellationToken ct)
    {
        var headers = new Dictionary<string, string> { ["X-Apple-HKP"] = "4" };
        await conn.RequestAsync("POST", "/pair-pin-start", "HTTP/1.1", headers, Array.Empty<byte>(), OctetStream, ct);
        var m2Resp = await conn.RequestAsync("POST", "/pair-setup", "HTTP/1.1", headers,
            HapTlv8.Encode((HapTlv8.Method, new byte[] { 0 }), (HapTlv8.State, new byte[] { 1 }), (HapTlv8.Flags, new byte[] { HapTlv8.FlagTransient })),
            OctetStream, ct);
        var m2 = ParseTlv(m2Resp, pairSetup: true);
        var salt = RequireTlv(m2, HapTlv8.Salt, "salt");
        var serverPublic = RequireTlv(m2, HapTlv8.PublicKey, "public key");
        var srp = new HapCrypto.SrpClient6a("Pair-Setup", "3939");
        var proof = srp.Respond(salt, serverPublic);
        var m4Resp = await conn.RequestAsync("POST", "/pair-setup", "HTTP/1.1", headers,
            HapTlv8.Encode((HapTlv8.State, new byte[] { 3 }), (HapTlv8.PublicKey, srp.PublicA), (HapTlv8.Proof, proof)),
            OctetStream, ct);
        var m4 = ParseTlv(m4Resp, pairSetup: true);
        if (m4.TryGetValue(HapTlv8.Proof, out var serverProof) && serverProof.Length > 0)
        {
            if (!srp.VerifyServer(serverProof))
                throw new AirPlayPairingException("Receiver's SRP proof does not match");
        }
        return srp.SessionKey;
    }

    /// <summary>Verifies the stored pairing on a new connection, derives channel keys and returns the encrypted connection.</summary>
    public static async Task<AirPlayConnection> ConnectVerifiedAsync(string host, int port, AirPlayCredentials credentials, CancellationToken ct)
    {
        var conn = await AirPlayConnection.ConnectAsync(host, port, ct);
        try
        {
            conn.SetDigestPassword(credentials.Password);
            var shared = await PairVerifyAsync(conn, credentials, ct);
            conn.EnableEncryption(
                HapCrypto.Hkdf(shared, "Control-Salt", "Control-Write-Encryption-Key"),
                HapCrypto.Hkdf(shared, "Control-Salt", "Control-Read-Encryption-Key"));
            conn.SharedSecret = shared;
            return conn;
        }
        catch (AirPlayPairingException ex) when (!ex.CredentialsRejected)
        {
            conn.Dispose();
            throw new AirPlayPairingException(ex.Message, ex) { CredentialsRejected = true };
        }
        catch (InvalidDataException ex)
        {
            conn.Dispose();
            throw new AirPlayPairingException("Receiver sent an invalid pair-verify response", ex) { CredentialsRejected = true };
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private static async Task<byte[]> PairVerifyAsync(AirPlayConnection conn, AirPlayCredentials credentials, CancellationToken ct)
    {
        var (ephemeralPriv, ephemeralPub) = HapCrypto.X25519Generate();
        var m2Resp = await conn.RequestAsync("POST", "/pair-verify", "HTTP/1.1", PairingHeaders,
            HapTlv8.Encode((HapTlv8.State, new byte[] { 1 }), (HapTlv8.PublicKey, ephemeralPub)),
            OctetStream, ct);
        var m2 = ParseTlv(m2Resp, pairSetup: false);
        var receiverPublic = RequireTlv(m2, HapTlv8.PublicKey, "public key");
        var receiverEncrypted = RequireTlv(m2, HapTlv8.EncryptedData, "encrypted data");

        var shared = HapCrypto.X25519Shared(ephemeralPriv, receiverPublic);
        var key = HapCrypto.Hkdf(shared, "Pair-Verify-Encrypt-Salt", "Pair-Verify-Encrypt-Info");
        byte[] receiverPlain;
        try
        {
            receiverPlain = HapCrypto.Open(key, HapCrypto.LabelNonce("PV-Msg02"), receiverEncrypted);
        }
        catch (Exception ex)
        {
            throw new AirPlayPairingException("Could not decrypt receiver pair-verify data", ex) { CredentialsRejected = true };
        }
        var receiverData = HapTlv8.Decode(receiverPlain);
        var receiverIdBytes = RequireTlv(receiverData, HapTlv8.Identifier, "identifier");
        var receiverSignature = RequireTlv(receiverData, HapTlv8.Signature, "signature");
        if (Encoding.UTF8.GetString(receiverIdBytes) != credentials.ReceiverId)
            throw new AirPlayPairingException("Receiver is not the one these credentials are for") { CredentialsRejected = true };

        var receiverLtpk = HexParse(credentials.ReceiverPublicHex);
        if (!HapCrypto.Ed25519Verify(receiverLtpk, Concat(receiverPublic, receiverIdBytes, ephemeralPub), receiverSignature))
            throw new AirPlayPairingException("Receiver's pair-verify signature does not match") { CredentialsRejected = true };

        var seed = HexParse(credentials.ClientSeedHex);
        var clientIdBytes = Encoding.UTF8.GetBytes(credentials.ClientId);
        var clientSignature = HapCrypto.Ed25519Sign(seed, Concat(ephemeralPub, clientIdBytes, receiverPublic));
        var m3Plain = HapTlv8.Encode((HapTlv8.Identifier, clientIdBytes), (HapTlv8.Signature, clientSignature));
        var m4Resp = await conn.RequestAsync("POST", "/pair-verify", "HTTP/1.1", PairingHeaders,
            HapTlv8.Encode((HapTlv8.State, new byte[] { 3 }), (HapTlv8.EncryptedData, HapCrypto.Seal(key, HapCrypto.LabelNonce("PV-Msg03"), m3Plain))),
            OctetStream, ct);
        ParseTlv(m4Resp, pairSetup: false);
        return shared;
    }
}
