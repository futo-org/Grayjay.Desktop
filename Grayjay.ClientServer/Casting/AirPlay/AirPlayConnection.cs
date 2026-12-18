using System.Net.Sockets;
using System.Text;

namespace Grayjay.ClientServer.Casting.AirPlay;

/// <summary>A parsed HTTP or RTSP message (request or response) on an AirPlay connection.</summary>
public sealed class WireMessage
{
    public bool IsResponse;
    public string Protocol = "RTSP/1.0";
    public string Method = "";
    public string Target = "";
    public int Status;
    public string Reason = "";
    public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Body = Array.Empty<byte>();

    public string Header(string name) => Headers.TryGetValue(name, out var v) ? v : "";
}

public sealed class AirPlayHttpResponse
{
    public int Status;
    public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Body = Array.Empty<byte>();
}

/// <summary>Byte stream with the HAP frame cipher layered on it plus HTTP/RTSP message framing.</summary>
internal sealed class HapStream
{
    private const int MaxHeaderBytes = 64 * 1024;
    private const int MaxBodyBytes = 16 * 1024 * 1024;
    private readonly Stream _stream;
    private readonly HapCrypto.HapSession? _session;
    private byte[] _plain = Array.Empty<byte>();
    private long _receivedBytes;

    public Stream RawStream => _stream;
    public bool HasSession => _session != null;
    public long ReceivedBytes => Interlocked.Read(ref _receivedBytes);
    public int BufferedBytes => _plain.Length;

    public HapStream(Stream stream, HapCrypto.HapSession? session = null)
    {
        _stream = stream;
        _session = session;
    }

    public async Task WriteAsync(byte[] plaintext, CancellationToken ct)
    {
        var bytes = _session?.Encrypt(plaintext) ?? plaintext;
        await _stream.WriteAsync(bytes, 0, bytes.Length, ct);
        await _stream.FlushAsync(ct);
    }

    private async Task<bool> FillAsync(CancellationToken ct)
    {
        var raw = new byte[8192];
        int n = await _stream.ReadAsync(raw, 0, raw.Length, ct);
        if (n <= 0)
            return false;
        Interlocked.Add(ref _receivedBytes, n);
        var chunk = new byte[n];
        Buffer.BlockCopy(raw, 0, chunk, 0, n);
        var decrypted = _session?.Decrypt(chunk) ?? chunk;
        if (decrypted.Length > 0)
        {
            var merged = new byte[_plain.Length + decrypted.Length];
            Buffer.BlockCopy(_plain, 0, merged, 0, _plain.Length);
            Buffer.BlockCopy(decrypted, 0, merged, _plain.Length, decrypted.Length);
            _plain = merged;
        }
        return true;
    }

    /// <summary>Reads one complete message; returns null when the stream was closed cleanly.</summary>
    public async Task<WireMessage?> ReadMessageAsync(CancellationToken ct)
    {
        while (true)
        {
            if (TryExtract(out var message, out int consumed))
            {
                _plain = _plain.AsSpan(consumed).ToArray();
                return message;
            }
            if (!await FillAsync(ct))
                return null;
        }
    }

    private bool TryExtract(out WireMessage? message, out int consumed)
    {
        message = null;
        consumed = 0;
        int headerEnd = IndexOf(_plain, "\r\n\r\n"u8.ToArray());
        if (headerEnd < 0)
        {
            if (_plain.Length > MaxHeaderBytes)
                throw new InvalidDataException("AirPlay message headers exceed the maximum allowed size.");
            return false;
        }
        if (headerEnd > MaxHeaderBytes)
            throw new InvalidDataException("AirPlay message headers exceed the maximum allowed size.");
        var headText = Encoding.Latin1.GetString(_plain, 0, headerEnd);
        var lines = headText.Split("\r\n");
        var startParts = lines[0].Split(' ');
        var msg = new WireMessage();
        bool firstIsResponse = startParts.Length >= 2 && (startParts[0].StartsWith("RTSP/") || startParts[0].StartsWith("HTTP/"));
        if (firstIsResponse)
        {
            msg.IsResponse = true;
            msg.Protocol = startParts[0];
            msg.Status = int.TryParse(startParts[1], out var st) ? st : 0;
            msg.Reason = startParts.Length > 2 ? string.Join(" ", startParts[2..]) : "";
        }
        else
        {
            msg.IsResponse = false;
            msg.Method = startParts.Length > 0 ? startParts[0] : "";
            msg.Target = startParts.Length > 1 ? startParts[1] : "";
            msg.Protocol = startParts.Length > 2 ? startParts[2] : "RTSP/1.0";
        }
        for (int i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            int idx = line.IndexOf(':');
            if (idx <= 0) continue;
            msg.Headers[line[..idx].Trim()] = line[(idx + 1)..].Trim();
        }
        int contentLength = 0;
        if (msg.Headers.TryGetValue("content-length", out var cl))
        {
            if (!int.TryParse(cl, out contentLength) || contentLength < 0 || contentLength > MaxBodyBytes)
                throw new InvalidDataException("Invalid or oversized AirPlay message Content-Length.");
        }
        int total = headerEnd + 4 + contentLength;
        if (_plain.Length < total)
            return false;
        msg.Body = _plain.AsSpan(headerEnd + 4, contentLength).ToArray();
        message = msg;
        consumed = total;
        return true;
    }

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length) return -1;
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }
}

/// <summary>A connection to an AirPlay receiver's control port, with HAP encryption after pair-verify.</summary>
public sealed class AirPlayConnection : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _netStream;
    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private HapStream _stream;
    private int _cseq;
    private int _owedReplies;
    private AirPlayDigestAuth? _digest;
    private string? _digestPassword;
    private readonly string _dacpId = $"{Random.Shared.NextInt64():X}";
    private readonly int _activeRemote = Random.Shared.Next();
    private bool _disposed;

    public string LocalAddress { get; }
    public string RemoteAddress { get; }
    public byte[]? SharedSecret { get; internal set; }
    public string DefaultUserAgent { get; set; } = "AirPlay/550.10";
    public string ClientName { get; set; } = "Grayjay Desktop";

    private AirPlayConnection(TcpClient tcp)
    {
        _tcp = tcp;
        _netStream = tcp.GetStream();
        _stream = new HapStream(_netStream);
        var local = tcp.Client.LocalEndPoint as System.Net.IPEndPoint;
        var remote = tcp.Client.RemoteEndPoint as System.Net.IPEndPoint;
        var localAddr = local?.Address;
        if (localAddr != null && localAddr.IsIPv4MappedToIPv6)
            localAddr = localAddr.MapToIPv4();
        var remoteAddr = remote?.Address;
        if (remoteAddr != null && remoteAddr.IsIPv4MappedToIPv6)
            remoteAddr = remoteAddr.MapToIPv4();
        LocalAddress = localAddr?.ToString() ?? "0.0.0.0";
        RemoteAddress = remoteAddr?.ToString() ?? "";
    }

    public static async Task<AirPlayConnection> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(5000);
            try
            {
                await tcp.ConnectAsync(host, port, connectCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Connecting to {host}:{port} timed out");
            }
            return new AirPlayConnection(tcp);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    internal void EnableEncryption(byte[] writeKey, byte[] readKey)
    {
        _stream = new HapStream(_netStream, new HapCrypto.HapSession(writeKey, readKey));
    }

    public void SetDigestPassword(string? password)
    {
        _digestPassword = password;
        _digest = null;
    }

    public async Task<AirPlayHttpResponse> RequestAsync(
        string method,
        string target,
        string protocol = "RTSP/1.0",
        Dictionary<string, string>? headers = null,
        byte[]? body = null,
        string? contentType = null,
        CancellationToken ct = default,
        int timeoutMs = 15000)
    {
        await _requestLock.WaitAsync(ct);
        try
        {
            if (_disposed) throw new ObjectDisposedException(nameof(AirPlayConnection));

            // A receiver may answer a timed-out request late. Drain it before sending the next
            // request rather than tearing down the session for one transient silence.
            while (_owedReplies > 0)
            {
                try
                {
                    using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    drainCts.CancelAfter(Math.Clamp(timeoutMs, 1000, 5000));
                    var late = await _stream.ReadMessageAsync(drainCts.Token);
                    if (late == null)
                    {
                        MarkBroken();
                        throw new IOException("Connection closed while waiting for a late reply");
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    MarkBroken();
                    throw;
                }
                catch (OperationCanceledException)
                {
                    MarkBroken();
                    throw new IOException("Still no answer to an earlier request");
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException)
                {
                    MarkBroken();
                    throw;
                }
                _owedReplies--;
            }

            for (int attempt = 0; attempt < 2; attempt++)
            {
                var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["CSeq"] = (++_cseq).ToString(),
                    ["DACP-ID"] = _dacpId,
                    ["Active-Remote"] = _activeRemote.ToString(),
                    ["Client-Instance"] = _dacpId,
                    ["User-Agent"] = DefaultUserAgent,
                    ["X-Apple-Client-Name"] = ClientName,
                };
                if (headers != null)
                {
                    foreach (var kv in headers)
                        h[kv.Key] = kv.Value;
                }
                if (contentType != null)
                    h["Content-Type"] = contentType;
                if (_digest != null)
                    h["Authorization"] = _digest.Authorization(method, target);
                h["Content-Length"] = (body?.Length ?? 0).ToString();

                var sb = new StringBuilder();
                sb.Append(method).Append(' ').Append(target).Append(' ').Append(protocol).Append("\r\n");
                foreach (var kv in h)
                    sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
                sb.Append("\r\n");
                var headBytes = Encoding.UTF8.GetBytes(sb.ToString());
                var requestBytes = new byte[headBytes.Length + (body?.Length ?? 0)];
                Buffer.BlockCopy(headBytes, 0, requestBytes, 0, headBytes.Length);
                if (body != null && body.Length > 0)
                    Buffer.BlockCopy(body, 0, requestBytes, headBytes.Length, body.Length);

                var beforeReceived = _stream.ReceivedBytes;
                var beforeBuffered = _stream.BufferedBytes;
                try
                {
                    await _stream.WriteAsync(requestBytes, ct);
                }
                catch
                {
                    MarkBroken();
                    throw;
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeoutMs);
                WireMessage? msg;
                try
                {
                    msg = await _stream.ReadMessageAsync(timeoutCts.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    if (_stream.ReceivedBytes != beforeReceived || _stream.BufferedBytes != beforeBuffered)
                        MarkBroken();
                    else
                        _owedReplies++;
                    throw;
                }
                catch (OperationCanceledException)
                {
                    if (_stream.ReceivedBytes != beforeReceived || _stream.BufferedBytes != beforeBuffered)
                    {
                        // A reply started but did not finish: the stream is out of step.
                        MarkBroken();
                        throw new IOException($"{method} {target} timed out after response started", new TimeoutException());
                    }
                    _owedReplies++;
                    throw new TimeoutException($"{method} {target} timed out");
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException)
                {
                    MarkBroken();
                    throw;
                }
                if (msg == null)
                {
                    MarkBroken();
                    throw new IOException("Connection closed by receiver");
                }
                if (!msg.IsResponse)
                {
                    MarkBroken();
                    throw new IOException($"Expected response but got '{msg.Method} {msg.Target}'");
                }

                var response = new AirPlayHttpResponse { Status = msg.Status, Headers = msg.Headers, Body = msg.Body };
                if (response.Status == 401 && attempt == 0 && !string.IsNullOrEmpty(_digestPassword)
                    && response.Headers.TryGetValue("WWW-Authenticate", out var challengeHeader))
                {
                    var digest = AirPlayDigestAuth.TryParse(challengeHeader, _digestPassword);
                    if (digest != null)
                    {
                        _digest = digest;
                        continue;
                    }
                }
                return response;
            }
            throw new IOException("Authentication retry exhausted");
        }
        finally
        {
            _requestLock.Release();
        }
    }

    private void MarkBroken()
    {
        _disposed = true;
        _owedReplies = 0;
        try { _stream.RawStream.Dispose(); } catch { }
        try { _tcp.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stream.RawStream.Dispose(); } catch { }
        try { _tcp.Dispose(); } catch { }
    }
}
