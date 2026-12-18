using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Grayjay.Desktop.POC;

namespace Grayjay.ClientServer.Casting.AirPlay;

public enum AirPlayPlaybackState { Unknown, Loading, Playing, Paused, Stopped }

public enum AirPlayRemoteCommand { Play, Pause, PlayPause, Next, Previous, Back }

public sealed class AirPlayProtocolException : Exception
{
    public AirPlayProtocolException(string message) : base(message) { }
}

/// <summary>What this sender tells a receiver about itself in SETUP. The defaults match what receivers are known to accept.</summary>
public sealed class AirPlaySenderIdentity
{
    public string Name { get; init; } = "Grayjay Desktop";
    public string DeviceId { get; init; } = "";
    public string Model { get; init; } = "iPhone14,3";
    public string OsName { get; init; } = "iPhone OS";
    public string OsVersion { get; init; } = "16.5";
    public string OsBuildVersion { get; init; } = "20F66";
    public string SourceVersion { get; init; } = "690.7.1";
    public string UserAgent { get; init; } = "AirPlay/550.10";

    /// <summary>A stable, locally administered MAC address derived from a seed; receivers remember senders by it.</summary>
    public static string DeviceIdFromSeed(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        var mac = hash.AsSpan(0, 6).ToArray();
        mac[0] = (byte)((mac[0] & 0xFC) | 0x02);
        return string.Join(":", mac.Select(b => b.ToString("X2")));
    }

    public static AirPlaySenderIdentity CreateDefault() => new()
    {
        DeviceId = DeviceIdFromSeed("GrayjayDesktop:" + Environment.MachineName)
    };
}

/// <summary>
/// AirPlay video v2 session: pair-verified control connection, base SETUP, event channel, RECORD,
/// a type-130 URL stream, then /command messages that drive playback; the receiver pulls the URL itself.
/// </summary>
public sealed class AirPlaySession : IAsyncDisposable
{
    private const long StreamType = 130;
    private const string UrlStreamClientType = "A6B27562-B43A-4F2D-B75F-82391E250194";
    private const string CommandUserAgent = "AirPlay/870.14.1";
    private const int BaseSetupTimeoutMs = 60000;
    private const int LoadAcceptTimeoutMs = 10000;
    public const string BplistContentType = "application/x-apple-binary-plist";

    private readonly AirPlayConnection _control;
    private readonly AirPlaySenderIdentity _identity;
    private readonly string _host;
    private AirPlayTimingResponder? _timing;
    private readonly object _loadAcceptLock = new();
    private TaskCompletionSource<bool>? _itemAccepted;
    private HapStream? _eventStream;
    private TcpClient? _eventTcp;
    private string _rtspUri = "";
    private long _streamId;
    private readonly string _sessionId = Guid.NewGuid().ToString().ToUpperInvariant();
    private readonly string _commandSessionId = Guid.NewGuid().ToString().ToUpperInvariant();
    private int _messageId;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<Dictionary<string, object?>>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _eventLoopTask;
    private Task? _feedbackTask;
    private Task? _pollTask;
    private volatile bool _closing;
    private string? _currentItemId;
    private int _lastPolledState = -1;
    private long _lastPolledPositionMs = long.MinValue;
    private long _lastPolledDurationMs = long.MinValue;
    private long _lastPolledRateBits = long.MinValue;

    public event Action<AirPlayPlaybackState>? PlaybackStateChanged;
    public event Action<TimeSpan>? TimeChanged;
    public event Action<TimeSpan>? DurationChanged;
    public event Action<double>? RateChanged;
    public event Action<string>? ErrorReceived;
    public event Action? MediaEnded;
    public event Action<Exception?>? Disconnected;
    public event Action<AirPlayRemoteCommand>? RemoteCommandReceived;
    public event Action<double>? VolumeChanged;

    public string? CurrentItemId => _currentItemId;

    private AirPlaySession(AirPlayConnection control, string host, AirPlaySenderIdentity identity)
    {
        _control = control;
        _host = host;
        _identity = identity;
    }

    public static async Task<AirPlaySession> OpenAsync(AirPlayConnection control, string host, AirPlaySenderIdentity identity, CancellationToken ct)
    {
        var session = new AirPlaySession(control, host, identity);
        try
        {
            await session.StartAsync(ct);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public string LocalAddress => _control.LocalAddress;

    private async Task StartAsync(CancellationToken ct)
    {
        var localAddress = _control.LocalAddress;
        var uriHost = localAddress.Contains(':') ? $"[{localAddress}]" : localAddress;
        _rtspUri = $"rtsp://{uriHost}/{Random.Shared.Next(1, int.MaxValue)}";
        _timing = AirPlayTimingResponder.TryCreate(_control.LocalAddress, _control.RemoteAddress);
        var sessionBody = new Dictionary<string, object?>
        {
            ["deviceID"] = _identity.DeviceId,
            ["sessionUUID"] = _sessionId,
            ["timingProtocol"] = _timing != null ? "NTP" : "None",
            ["isMultiSelectAirPlay"] = true,
            ["groupContainsGroupLeader"] = false,
            ["macAddress"] = _identity.DeviceId,
            ["model"] = _identity.Model,
            ["name"] = _identity.Name,
            ["osBuildVersion"] = _identity.OsBuildVersion,
            ["osName"] = _identity.OsName,
            ["osVersion"] = _identity.OsVersion,
            ["senderSupportsRelay"] = false,
            ["sourceVersion"] = _identity.SourceVersion,
            ["statsCollectionEnabled"] = false,
        };
        if (_timing != null)
            sessionBody["timingPort"] = (long)_timing.Port;
        var resp = await _control.RequestAsync("SETUP", _rtspUri, "RTSP/1.0",
            body: BinaryPlist.Encode(sessionBody), contentType: BplistContentType, ct: ct, timeoutMs: BaseSetupTimeoutMs);
        EnsureSuccess(resp, "SETUP");
        var reply = DecodeDict(resp.Body);
        long eventPort = GetLong(reply, "eventPort") ?? 0;
        if (eventPort <= 0 || eventPort > 65535)
            throw new AirPlayProtocolException("SETUP reply had no event port");
        if (_timing != null && GetLong(reply, "timingPort") is long receiverTimingPort && receiverTimingPort > 0 && receiverTimingPort <= 65535)
            _timing.Reach((int)receiverTimingPort);

        TcpClient? eventTcp = null;
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            var candidate = new TcpClient { NoDelay = true };
            try
            {
                await candidate.ConnectAsync(_host, (int)eventPort, ct);
                eventTcp = candidate;
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused && attempt < 5)
            {
                candidate.Dispose();
                await Task.Delay(200, ct);
            }
            catch
            {
                candidate.Dispose();
                throw;
            }
        }
        if (eventTcp == null)
            throw new AirPlayProtocolException("Could not connect to the AirPlay event port");
        _eventTcp = eventTcp;
        var shared = _control.SharedSecret ?? throw new InvalidOperationException("Control connection is not verified");
        var eventSession = new HapCrypto.HapSession(
            HapCrypto.Hkdf(shared, "Events-Salt", "Events-Read-Encryption-Key"),
            HapCrypto.Hkdf(shared, "Events-Salt", "Events-Write-Encryption-Key"));
        _eventStream = new HapStream(_eventTcp.GetStream(), eventSession);
        _eventLoopTask = Task.Run(() => EventLoopAsync(_cts.Token));

        var record = await _control.RequestAsync("RECORD", _rtspUri, "RTSP/1.0", ct: ct);
        EnsureSuccess(record, "RECORD");

        var streamRequest = new Dictionary<string, object?>
        {
            ["streams"] = new List<object?>
            {
                new Dictionary<string, object?>
                {
                    ["type"] = StreamType,
                    ["controlType"] = 1L,
                    ["clientTypeUUID"] = UrlStreamClientType,
                    ["channelID"] = $"{_identity.DeviceId}-RCS-1",
                    ["clientUUID"] = Guid.NewGuid().ToString().ToUpperInvariant(),
                }
            }
        };
        var streamResp = await _control.RequestAsync("SETUP", _rtspUri, "RTSP/1.0",
            body: BinaryPlist.Encode(streamRequest), contentType: BplistContentType, ct: ct);
        EnsureSuccess(streamResp, "SETUP stream");
        var streamReply = DecodeDict(streamResp.Body);
        var firstStream = (streamReply.GetValueOrDefault("streams") as List<object?>)?.FirstOrDefault() as Dictionary<string, object?>;
        _streamId = GetLong(firstStream, "streamID") ?? 0;
        if (_streamId == 0)
            throw new AirPlayProtocolException("Stream SETUP returned no streamID");

        _feedbackTask = Task.Run(() => FeedbackLoopAsync(_cts.Token));
    }

    // ----------------------------- Commands -----------------------------

    public async Task LoadAsync(string url, string mediaType, TimeSpan startPosition, double rate, CancellationToken ct)
    {
        var acceptedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_loadAcceptLock)
            _itemAccepted = acceptedTcs;
        var itemId = Guid.NewGuid().ToString().ToUpperInvariant();
        _currentItemId = itemId;
        _lastPolledState = -1;
        _lastPolledPositionMs = long.MinValue;
        _lastPolledDurationMs = long.MinValue;
        _lastPolledRateBits = long.MinValue;

        try
        {
            await SendCommandAsync(new Dictionary<string, object?>
            {
                ["type"] = "insertPlayQueueItem",
                ["item"] = new Dictionary<string, object?>
                {
                    ["uuid"] = itemId,
                    ["mediaType"] = mediaType,
                    ["Content-Location"] = url,
                    ["Start-Position"] = CmTime(startPosition),
                }
            }, ct);
            await SendCommandAsync(new Dictionary<string, object?>
            {
                ["type"] = "setProperty",
                ["property"] = "isInterestedInDateRange",
                ["value"] = true,
                ["item"] = new Dictionary<string, object?> { ["uuid"] = itemId },
            }, ct);
            await SendCommandAsync(new Dictionary<string, object?>
            {
                ["type"] = "setProperty",
                ["property"] = "actionAtItemEnd",
                ["value"] = 1L,
            }, ct);
            if (rate > 0)
                await SetRateInternalAsync(rate, ct);
            StartPolling();

            try
            {
                using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                acceptCts.CancelAfter(LoadAcceptTimeoutMs);
                await acceptedTcs.Task.WaitAsync(acceptCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("The AirPlay receiver did not accept the media item in time.");
            }
        }
        finally
        {
            lock (_loadAcceptLock)
            {
                if (ReferenceEquals(_itemAccepted, acceptedTcs))
                    _itemAccepted = null;
            }
        }
    }

    private void SignalItemAccepted()
    {
        TaskCompletionSource<bool>? tcs;
        lock (_loadAcceptLock)
        {
            tcs = _itemAccepted;
            _itemAccepted = null;
        }
        tcs?.TrySetResult(true);
    }

    private void FailItemAccepted(Exception error)
    {
        TaskCompletionSource<bool>? tcs;
        lock (_loadAcceptLock)
        {
            tcs = _itemAccepted;
            _itemAccepted = null;
        }
        tcs?.TrySetException(error);
    }

    public async Task<string> QueueNextAsync(string url, string mediaType, int actionAtItemEnd, CancellationToken ct)
    {
        if (_closing) throw new ObjectDisposedException(nameof(AirPlaySession));
        var itemId = Guid.NewGuid().ToString().ToUpperInvariant();
        await SendCommandAsync(new Dictionary<string, object?>
        {
            ["type"] = "insertPlayQueueItem",
            ["item"] = new Dictionary<string, object?>
            {
                ["uuid"] = itemId,
                ["mediaType"] = mediaType,
                ["Content-Location"] = url,
                ["Start-Position"] = CmTime(TimeSpan.Zero),
            }
        }, ct);
        await SendCommandAsync(new Dictionary<string, object?>
        {
            ["type"] = "setProperty",
            ["property"] = "isInterestedInDateRange",
            ["value"] = true,
            ["item"] = new Dictionary<string, object?> { ["uuid"] = itemId },
        }, ct);
        await SendCommandAsync(new Dictionary<string, object?>
        {
            ["type"] = "setProperty",
            ["property"] = "actionAtItemEnd",
            ["value"] = (long)actionAtItemEnd,
        }, ct);
        Logger.i(nameof(AirPlaySession), $"Queued next AirPlay item {itemId} (actionAtItemEnd={actionAtItemEnd})");
        return itemId;
    }

    public Task SetActionAtItemEndAsync(long value, CancellationToken ct) =>
        SendCommandAsync(new Dictionary<string, object?>
        {
            ["type"] = "setProperty",
            ["property"] = "actionAtItemEnd",
            ["value"] = value,
        }, ct);

    public Task SetRateAsync(double rate, CancellationToken ct) => SetRateInternalAsync(rate, ct);

    private Task SetRateInternalAsync(double rate, CancellationToken ct) =>
        SendCommandAsync(new Dictionary<string, object?> { ["type"] = "setRate", ["rate"] = rate }, ct);

    public Task SeekAsync(TimeSpan position, CancellationToken ct) =>
        SendCommandAsync(new Dictionary<string, object?>
        {
            ["type"] = "seek",
            ["time"] = CmTime(position),
            ["toleranceBefore"] = CmTime(TimeSpan.Zero),
            ["toleranceAfter"] = CmTime(TimeSpan.Zero),
            ["item"] = new Dictionary<string, object?> { ["uuid"] = _currentItemId },
        }, ct);

    /// <summary>Asks the receiver which audio/subtitle renditions it currently has selected.</summary>
    public async Task<List<Dictionary<string, object?>>> GetSelectedMediaAsync(CancellationToken ct)
    {
        var reply = await RequestCommandAsync(new Dictionary<string, object?>
        {
            ["type"] = "property",
            ["property"] = "selectedMediaArray",
        }, ct);
        var result = new List<Dictionary<string, object?>>();
        if (reply?.GetValueOrDefault("value") is List<object?> values)
        {
            foreach (var v in values)
                if (v is Dictionary<string, object?> d)
                    result.Add(d);
        }
        return result;
    }

    /// <summary>Selects an HLS subtitle rendition by its persistent id, or clears subtitles when null.</summary>
    public Task SelectSubtitleTrackAsync(long? persistentId, CancellationToken ct)
    {
        var selection = new Dictionary<string, object?>
        {
            ["MediaSelectionGroupMediaType"] = "sbtl",
        };
        if (persistentId.HasValue)
            selection["MediaSelectionOptionsPersistentID"] = persistentId.Value;
        return SendCommandAsync(new Dictionary<string, object?>
        {
            ["type"] = "setProperty",
            ["property"] = "selectedMediaArray",
            ["value"] = new List<object?> { selection },
            ["item"] = new Dictionary<string, object?> { ["uuid"] = _currentItemId },
        }, ct);
    }

    public Task StopAsync(CancellationToken ct) =>
        SendCommandAsync(new Dictionary<string, object?> { ["type"] = "stop" }, ct);

    public async Task<double?> GetVolumeAsync(CancellationToken ct)
    {
        if (_closing) return null;
        var resp = await _control.RequestAsync("GET_PARAMETER", _rtspUri, "RTSP/1.0",
            body: Encoding.UTF8.GetBytes("volume\r\n"), contentType: "text/parameters", ct: ct, timeoutMs: 5000);
        if (resp.Status < 200 || resp.Status >= 300)
            return null;
        var text = Encoding.UTF8.GetString(resp.Body);
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("volume:", StringComparison.OrdinalIgnoreCase)) continue;
            if (!double.TryParse(line["volume:".Length..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var decibels))
                return null;
            return Math.Clamp((decibels + 30.0) / 30.0, 0.0, 1.0);
        }
        return null;
    }

    public async Task<bool> SetVolumeAsync(double volume, CancellationToken ct)
    {
        if (_closing) return false;
        volume = Math.Clamp(volume, 0.0, 1.0);
        var decibels = volume <= 0.0001 ? -144.0 : volume * 30.0 - 30.0;
        var body = Encoding.UTF8.GetBytes($"volume: {decibels.ToString("0.000000", CultureInfo.InvariantCulture)}\r\n");
        var resp = await _control.RequestAsync("SET_PARAMETER", _rtspUri, "RTSP/1.0",
            body: body, contentType: "text/parameters", ct: ct, timeoutMs: 5000);
        return resp.Status >= 200 && resp.Status < 300;
    }

    private async Task SendCommandAsync(Dictionary<string, object?> payload, CancellationToken ct)
    {
        if (_closing) throw new ObjectDisposedException(nameof(AirPlaySession));
        var body = BinaryPlist.Encode(new Dictionary<string, object?>
        {
            ["params"] = new Dictionary<string, object?> { ["data"] = BinaryPlist.Encode(payload) }
        });
        var headers = new Dictionary<string, string>
        {
            ["User-Agent"] = CommandUserAgent,
            ["X-Apple-ProtocolVersion"] = "1",
            ["X-Apple-Session-ID"] = _commandSessionId,
            ["X-Apple-StreamID"] = _streamId.ToString(),
        };
        var resp = await _control.RequestAsync("POST", "/command", "HTTP/1.1", headers, body, BplistContentType, ct);
        EnsureSuccess(resp, payload.GetValueOrDefault("type") as string ?? "command");
    }

    private async Task<Dictionary<string, object?>?> RequestCommandAsync(Dictionary<string, object?> payload, CancellationToken ct)
    {
        int id = Interlocked.Increment(ref _messageId);
        var full = new Dictionary<string, object?>(payload)
        {
            ["kind"] = "request",
            ["messageID"] = (long)id,
        };
        var tcs = new TaskCompletionSource<Dictionary<string, object?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            await SendCommandAsync(full, ct);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(5000);
            using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled());
            return await tcs.Task;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    // ----------------------------- Loops -----------------------------

    private async Task FeedbackLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && !_closing)
        {
            try
            {
                await Task.Delay(2000, token);
                await _control.RequestAsync("POST", "/feedback", "RTSP/1.0", ct: token, timeoutMs: 4000);
            }
            catch (OperationCanceledException) { break; }
            catch (TimeoutException) { }
            catch (Exception ex)
            {
                if (!_closing && !token.IsCancellationRequested)
                    Disconnected?.Invoke(ex);
                return;
            }
        }
    }

    private async Task EventLoopAsync(CancellationToken token)
    {
        var stream = _eventStream;
        if (stream == null) return;
        while (!token.IsCancellationRequested && !_closing)
        {
            WireMessage? msg;
            try
            {
                msg = await stream.ReadMessageAsync(token);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                FailItemAccepted(ex);
                if (!_closing) Disconnected?.Invoke(ex);
                return;
            }
            if (msg == null)
            {
                FailItemAccepted(new IOException("AirPlay event channel closed"));
                if (!_closing) Disconnected?.Invoke(null);
                return;
            }

            var sb = new StringBuilder();
            sb.Append(msg.Protocol).Append(" 200 OK\r\nAudio-Latency: 0\r\n");
            var cseq = msg.Header("CSeq");
            if (cseq.Length > 0) sb.Append("CSeq: ").Append(cseq).Append("\r\n");
            var server = msg.Header("Server");
            if (server.Length > 0) sb.Append("Server: ").Append(server).Append("\r\n");
            sb.Append("\r\n");
            try { await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), token); }
            catch { /* receiver went away; read will fail next */ }

            if (msg.Body.Length == 0) continue;
            try
            {
                var outer = BinaryPlist.Decode(msg.Body) as Dictionary<string, object?>;
                object? innerObj = outer;
                if (outer != null && outer.GetValueOrDefault("params") is Dictionary<string, object?> pr && pr.GetValueOrDefault("data") is byte[] dataBytes)
                    innerObj = BinaryPlist.Decode(dataBytes);
                if (innerObj is Dictionary<string, object?> inner)
                    HandleEvent(inner);
            }
            catch (Exception ex)
            {
                Logger.w(nameof(AirPlaySession), $"Failed to parse event message: {ex.Message}");
            }
        }
    }

    private void HandleEvent(Dictionary<string, object?> inner)
    {
        var kind = inner.GetValueOrDefault("kind") as string;
        if (kind == "response")
        {
            if (inner.GetValueOrDefault("messageID") is long mid && _pending.TryRemove((int)mid, out var tcs))
                tcs.TrySetResult(inner);
            return;
        }
        var type = inner.GetValueOrDefault("type") as string;
        if (type == "error")
        {
            var err = DescribeValue(inner.GetValueOrDefault("error"));
            Logger.w(nameof(AirPlaySession), $"Receiver error: {err}");
            ErrorReceived?.Invoke(err);
            return;
        }
        if (inner.GetValueOrDefault("item") is Dictionary<string, object?> acceptedItem
            && acceptedItem.GetValueOrDefault("uuid") is string acceptedUuid)
        {
            _currentItemId = acceptedUuid;
            SignalItemAccepted();
        }
        // Playback state arrives either as {type:"playbackState", name:"playing"} or
        // {name:"playbackState", params:{playbackState:"playing"}} depending on the receiver.
        if (type == "sendMediaRemoteCommand")
        {
            var value = inner.GetValueOrDefault("value") as string;
            if (value == "dvlc" && inner.GetValueOrDefault("volume") is object volumeObj)
            {
                try
                {
                    var volume = Convert.ToDouble(volumeObj, CultureInfo.InvariantCulture);
                    VolumeChanged?.Invoke(Math.Clamp(volume, 0.0, 1.0));
                }
                catch { }
            }
            else
            {
                AirPlayRemoteCommand? command = value switch
                {
                    "play" => AirPlayRemoteCommand.Play,
                    "paus" => AirPlayRemoteCommand.Pause,
                    "plps" => AirPlayRemoteCommand.PlayPause,
                    "nitm" => AirPlayRemoteCommand.Next,
                    "pitm" => AirPlayRemoteCommand.Previous,
                    "pbal" => AirPlayRemoteCommand.Back,
                    _ => null
                };
                if (command.HasValue)
                    RemoteCommandReceived?.Invoke(command.Value);
            }
            return;
        }
        // Playback state arrives either as {type:"playbackState", name:"playing"} or
        // {name:"playbackState", params:{playbackState:"playing"}} depending on the receiver.
        var stateName = TryGetStateName(inner);
        if (stateName != null)
        {
            var state = MapState(stateName);
            if (state != AirPlayPlaybackState.Unknown)
            {
                SignalItemAccepted();
                PlaybackStateChanged?.Invoke(state);
                var reason = inner.GetValueOrDefault("reason") as string;
                if (state == AirPlayPlaybackState.Stopped && string.Equals(reason, "interrupted", StringComparison.OrdinalIgnoreCase))
                    RemoteCommandReceived?.Invoke(AirPlayRemoteCommand.Back);
            }
            return;
        }
        if (type == "notification")
        {
            var name = inner.GetValueOrDefault("name") as string;
            switch (name)
            {
                case "timeJumped":
                    if (TryParseCmTime(inner.GetValueOrDefault("position"), out var t))
                        TimeChanged?.Invoke(t);
                    break;
                case "currentItemChanged":
                    if (inner.GetValueOrDefault("item") is Dictionary<string, object?> item && item.GetValueOrDefault("uuid") is string uuid)
                    {
                        _currentItemId = uuid;
                        SignalItemAccepted();
                    }
                    break;
                case "itemPlayedToEnd":
                    MediaEnded?.Invoke();
                    break;
                case "rateChanged":
                    if (inner.GetValueOrDefault("rate") is object rateObj)
                    {
                        try { RateChanged?.Invoke(Convert.ToDouble(rateObj, CultureInfo.InvariantCulture)); } catch { }
                    }
                    if (TryParseCmTime(inner.GetValueOrDefault("position"), out var pos))
                        TimeChanged?.Invoke(pos);
                    break;
            }
        }
    }

    private static string? TryGetStateName(Dictionary<string, object?> inner)
    {
        var type = inner.GetValueOrDefault("type") as string;
        var name = inner.GetValueOrDefault("name") as string;
        if (type == "playbackState" && name != null && MapState(name) != AirPlayPlaybackState.Unknown)
            return name;
        if (name == "playbackState")
        {
            if (inner.GetValueOrDefault("params") is Dictionary<string, object?> p && p.GetValueOrDefault("playbackState") is string s)
                return s;
        }
        if (type == null && name != null && MapState(name) != AirPlayPlaybackState.Unknown)
            return name;
        return null;
    }

    private static AirPlayPlaybackState MapState(string? name) => name switch
    {
        "loading" => AirPlayPlaybackState.Loading,
        "playing" => AirPlayPlaybackState.Playing,
        "paused" => AirPlayPlaybackState.Paused,
        "stopped" => AirPlayPlaybackState.Stopped,
        _ => AirPlayPlaybackState.Unknown,
    };

    private void StartPolling()
    {
        if (_pollTask != null) return;
        _pollTask = Task.Run(() => PollLoopAsync(_cts.Token));
    }

    private async Task PollLoopAsync(CancellationToken token)
    {
        int ticks = 4;
        while (!token.IsCancellationRequested && !_closing)
        {
            try
            {
                var reply = await RequestCommandAsync(new Dictionary<string, object?> { ["type"] = "playbackInfo" }, token);
                if (reply != null && reply.GetValueOrDefault("info") is Dictionary<string, object?> info)
                    HandlePlaybackInfo(info);
                if (++ticks >= 5)
                {
                    ticks = 0;
                    try
                    {
                        var volume = await GetVolumeAsync(token);
                        if (volume.HasValue)
                            VolumeChanged?.Invoke(volume.Value);
                    }
                    catch (OperationCanceledException) { break; }
                    catch { }
                }
                await Task.Delay(1000, token);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Logger.v(nameof(AirPlaySession), $"playbackInfo poll failed: {ex.Message}");
                try { await Task.Delay(1000, token); } catch { break; }
            }
        }
    }

    private void HandlePlaybackInfo(Dictionary<string, object?> info)
    {
        if (info.GetValueOrDefault("item") is Dictionary<string, object?> currentItem
            && currentItem.GetValueOrDefault("uuid") is string currentUuid)
            _currentItemId = currentUuid;
        var stateName = info.GetValueOrDefault("playbackState") as string;
        var state = MapState(stateName);
        if (state != AirPlayPlaybackState.Unknown)
        {
            SignalItemAccepted();
            int stateVal = (int)state;
            if (stateVal != _lastPolledState)
            {
                _lastPolledState = stateVal;
                PlaybackStateChanged?.Invoke(state);
            }
        }
        if (TryParseCmTime(info.GetValueOrDefault("position"), out var position))
        {
            long ms = (long)position.TotalMilliseconds;
            if (Math.Abs(ms - _lastPolledPositionMs) > 50)
            {
                _lastPolledPositionMs = ms;
                TimeChanged?.Invoke(position);
            }
        }
        if (TryParseCmTime(info.GetValueOrDefault("duration"), out var duration))
        {
            long ms = (long)duration.TotalMilliseconds;
            if (Math.Abs(ms - _lastPolledDurationMs) > 50)
            {
                _lastPolledDurationMs = ms;
                DurationChanged?.Invoke(duration);
            }
        }
        if (info.GetValueOrDefault("rate") is object rateObj)
        {
            try
            {
                double rate = Convert.ToDouble(rateObj);
                long bits = BitConverter.DoubleToInt64Bits(rate);
                if (bits != _lastPolledRateBits)
                {
                    _lastPolledRateBits = bits;
                    RateChanged?.Invoke(rate);
                }
            }
            catch { }
        }
    }

    // ----------------------------- Helpers -----------------------------

    public static Dictionary<string, object?> CmTime(TimeSpan time) => new()
    {
        ["value"] = (long)time.TotalMilliseconds,
        ["timescale"] = 1000L,
        ["flags"] = 1L,
        ["epoch"] = 0L,
    };

    public static bool TryParseCmTime(object? value, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        if (value is not Dictionary<string, object?> d) return false;
        long flags = GetLong(d, "flags") ?? 0;
        long timescale = GetLong(d, "timescale") ?? 0;
        long val = GetLong(d, "value") ?? 0;
        if ((flags & 1) == 0 || (flags & 0x1C) != 0 || timescale <= 0) return false;
        result = TimeSpan.FromMilliseconds((double)val * 1000.0 / timescale);
        return true;
    }

    private static long? GetLong(Dictionary<string, object?>? d, string key)
    {
        if (d == null || !d.TryGetValue(key, out var v) || v == null) return null;
        try { return Convert.ToInt64(v); } catch { return null; }
    }

    private static Dictionary<string, object?> DecodeDict(byte[] body)
    {
        if (body.Length == 0) return new();
        try { return BinaryPlist.Decode(body) as Dictionary<string, object?> ?? new(); }
        catch { return new(); }
    }

    private static void EnsureSuccess(AirPlayHttpResponse resp, string what)
    {
        if (resp.Status < 200 || resp.Status >= 300)
            throw new AirPlayProtocolException($"{what} failed with HTTP {resp.Status}");
    }

    private static string DescribeValue(object? value)
    {
        if (value is Dictionary<string, object?> d)
            return string.Join(", ", d.Select(kv => $"{kv.Key}={DescribeValue(kv.Value)}"));
        if (value is List<object?> l)
            return "[" + string.Join(", ", l.Select(DescribeValue)) + "]";
        if (value is byte[] b)
            return $"<{b.Length} bytes>";
        return value?.ToString() ?? "null";
    }

    public async ValueTask DisposeAsync()
    {
        if (_closing) return;
        _closing = true;
        FailItemAccepted(new IOException("AirPlay session closed"));
        try
        {
            if (_streamId > 0)
            {
                using var stopCts = new CancellationTokenSource(1500);
                try { await SendCommandAsync(new Dictionary<string, object?> { ["type"] = "stop" }, stopCts.Token); } catch { }
            }
        }
        catch { }
        try { _cts.Cancel(); } catch { }
        foreach (var kv in _pending)
            kv.Value.TrySetCanceled();
        _pending.Clear();
        try { _eventStream?.RawStream.Dispose(); } catch { }
        try { _eventTcp?.Dispose(); } catch { }
        try { _timing?.Dispose(); } catch { }
        try { _control.Dispose(); } catch { }
        try { if (_eventLoopTask != null) await _eventLoopTask; } catch { }
        try { if (_feedbackTask != null) await _feedbackTask; } catch { }
        try { if (_pollTask != null) await _pollTask; } catch { }
    }
}
