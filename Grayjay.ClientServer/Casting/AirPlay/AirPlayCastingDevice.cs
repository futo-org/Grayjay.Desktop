using System.Net;
using Grayjay.Desktop.POC;

namespace Grayjay.ClientServer.Casting.AirPlay;

/// <summary>An AirPlay 2 (video v2) receiver exposed as a Grayjay casting device.</summary>
public sealed class AirPlayCastingDevice : CastingDevice
{
    private readonly AirPlayCredentialStore _credentials;
    private readonly AirPlaySenderIdentity _identity = AirPlaySenderIdentity.CreateDefault();
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly object _stateLock = new();
    private AirPlayConnection? _connection;
    private AirPlaySession? _session;
    private CancellationTokenSource? _connectCts;
    private TaskCompletionSource<string>? _pinTcs;
    private IPEndPoint? _localEndPoint;
    private volatile bool _stopped;
    private bool _disposed;
    private double _lastRate = 1.0;
    private string? _host;
    private int _port;
    private bool _hasLoaded;
    private string? _lastContentId;
    private string? _lastMediaType;
    private string? _lastStreamType;
    private string? _lastTitle;
    private string? _lastThumbnailUrl;
    private double? _lastSpeed;
    private bool _ended;
    private string? _queuedToken;
    private string? _queuedContentId;
    private string? _queuedItemId;
    private bool _queuedTransitioned;

    /// <summary>Raised when a PIN is shown on the TV; argument is true when a previous PIN was rejected and a new one is shown.</summary>
    public event Action<bool>? PinRequested;
    /// <summary>Raised when a password-protected receiver needs its password; argument is true after a rejected attempt.</summary>
    public event Action<bool>? PasswordRequested;
    /// <summary>Raised when the pairing prompt is no longer needed (paired, cancelled or disconnected).</summary>
    public event Action? PinCompleted;
    /// <summary>Remote control commands arriving from the receiver (PlayPause, Play, Pause, Next, Previous, Back).</summary>
    public event Action<string>? RemoteCommandReceived;

    public AirPlayCastingDevice(CastingDeviceInfo info, AirPlayCredentialStore credentials) : base()
    {
        DeviceInfo = info;
        _credentials = credentials;
    }

        public override bool CanSetSpeed => true;
    public override bool IsSabrSupported => false;
    public override bool SupportsExternalSubtitles => false;
    public override IPEndPoint? LocalEndPoint => _localEndPoint;

    public override Task<bool> AddSubtitleUrlAsync(string url, string? name) => Task.FromResult(false);
    public override Task<bool> AddSubtitleAsync(byte[] data, string contentType, string? name) => Task.FromResult(false);
    public override Task<bool> DisableSubtitlesAsync() => Task.FromResult(false);

    public bool IsAwaitingPin => _pinTcs != null;

    /// <summary>True once this device has loaded media, so an idle receiver disconnect should keep it selected.</summary>
    public bool HasCastedMedia => _lastContentId != null;

    public bool SubmitPin(string pin) => SubmitSecret(pin.Trim());

    public bool SubmitPassword(string password) => SubmitSecret(password);

    private bool SubmitSecret(string secret)
    {
        TaskCompletionSource<string>? tcs;
        lock (_stateLock)
        {
            tcs = _pinTcs;
            if (tcs == null) return false;
            _pinTcs = null;
        }
        return tcs.TrySetResult(secret);
    }

    public override bool CanSetVolume => true;

    public override void Start()
    {
        CancellationToken token;
        lock (_stateLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(AirPlayCastingDevice));
            if (_connectCts != null) return;
            _stopped = false;
            _connectCts = new CancellationTokenSource();
            token = _connectCts.Token;
        }
        ConnectionState.SetState(CastConnectionState.Connecting);
        _ = Task.Run(() => ConnectAsync(token));
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        try
        {
            await _operationLock.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            var host = DeviceInfo.IPAddresses.FirstOrDefault()?.ToString();
            int port = DeviceInfo.Port;
            if (string.IsNullOrEmpty(host) || port <= 0)
            {
                Logger.w(nameof(AirPlayCastingDevice), $"AirPlay device {DeviceInfo.Name} has no address");
                ConnectionState.SetState(CastConnectionState.Disconnected);
                return;
            }
            _host = host;
            _port = port;
            try
            {
                var (connection, session) = await EstablishAsync(host, port, ct);
                bool accepted;
                lock (_stateLock)
                {
                    accepted = !_stopped && !_disposed && !ct.IsCancellationRequested;
                    if (accepted)
                    {
                        _connection = connection;
                        _session = session;
                    }
                }
                if (!accepted)
                {
                    await session.DisposeAsync();
                    connection.Dispose();
                    return;
                }
                AttachSession(session);
                if (IPAddress.TryParse(connection.LocalAddress, out var localIp))
                    _localEndPoint = new IPEndPoint(localIp, 0);
                Logger.i(nameof(AirPlayCastingDevice), $"Connected to {DeviceInfo.Name} via AirPlay (local {connection.LocalAddress})");
                ConnectionState.SetState(CastConnectionState.Connected);
            }
            catch (OperationCanceledException)
            {
                if (!_stopped) ConnectionState.SetState(CastConnectionState.Disconnected);
            }
            catch (Exception ex)
            {
                Logger.e(nameof(AirPlayCastingDevice), $"AirPlay connection to {DeviceInfo.Name} failed: {ex.Message}", ex);
                if (!_stopped) ConnectionState.SetState(CastConnectionState.Disconnected);
            }
        }
        finally
        {
            _operationLock.Release();
        }
    }

    /// <summary>Pairs (transiently, with a PIN or with a password) and opens a fresh AirPlay session.</summary>
    private async Task<(AirPlayConnection Connection, AirPlaySession Session)> EstablishAsync(string host, int port, CancellationToken ct)
    {
        bool removedStaleCredentials = false;
        while (true)
        {
            var credentials = _credentials.Get(DeviceInfo.Id);
            AirPlayConnection? connection = null;
            bool usedStoredCredentials = false;
            if (credentials != null)
            {
                try
                {
                    connection = await AirPlayPairing.ConnectVerifiedAsync(host, port, credentials, ct);
                    usedStoredCredentials = true;
                }
                catch (AirPlayPairingException ex) when (ex.CredentialsRejected)
                {
                    Logger.i(nameof(AirPlayCastingDevice), $"Receiver rejected stored pairing for {DeviceInfo.Name}, pairing again");
                    _credentials.Remove(DeviceInfo.Id);
                    credentials = null;
                }
            }
            if (connection == null)
            {
                if (IsAccessRestricted(DeviceInfo))
                    throw new AirPlayPairingException("This AirPlay receiver only allows its owner's Apple devices.");
                if (RequiresPassword(DeviceInfo))
                {
                    credentials = await PairWithPasswordAsync(host, port, ct);
                    connection = await AirPlayPairing.ConnectVerifiedAsync(host, port, credentials, ct);
                }
                else
                {
                    try
                    {
                        connection = await AirPlayPairing.ConnectTransientVerifiedAsync(host, port, ct);
                    }
                    catch (AirPlayPairingException ex)
                    {
                        Logger.i(nameof(AirPlayCastingDevice), $"Receiver refused transient pairing ({ex.Message}), using PIN pairing");
                        try
                        {
                            credentials = await PairAsync(host, port, ct);
                            connection = await AirPlayPairing.ConnectVerifiedAsync(host, port, credentials, ct);
                        }
                        catch
                        {
                            try { connection?.Dispose(); } catch { }
                            throw;
                        }
                    }
                }
            }
            try
            {
                var session = await AirPlaySession.OpenAsync(connection, host, _identity, ct);
                return (connection, session);
            }
            catch (AirPlayProtocolException ex) when (usedStoredCredentials && !removedStaleCredentials
                && (ex.Message.Contains("401") || ex.Message.Contains("403") || ex.Message.Contains("470")))
            {
                try { connection.Dispose(); } catch { }
                _credentials.Remove(DeviceInfo.Id);
                removedStaleCredentials = true;
                Logger.i(nameof(AirPlayCastingDevice), "Receiver rejected stored AirPlay credentials during SETUP, pairing again");
            }
            catch
            {
                try { connection.Dispose(); } catch { }
                throw;
            }
        }
    }

    private static bool IsAccessRestricted(CastingDeviceInfo info)
    {
        var txt = info.TxtRecords;
        if (txt == null) return false;
        if (txt.TryGetValue("act", out var act) && act.Trim() == "2") return true;
        if (txt.TryGetValue("acl", out var acl) && acl.Trim() == "1") return true;
        return false;
    }

    private static bool RequiresPassword(CastingDeviceInfo info)
    {
        var txt = info.TxtRecords;
        if (txt == null) return false;
        if (txt.TryGetValue("pw", out var pw) && pw.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var key in new[] { "flags", "sf" })
        {
            if (txt.TryGetValue(key, out var raw) && TryParseTxtFlags(raw, out var flags) && (flags & 0x80) != 0)
                return true;
        }
        return false;
    }

    private static bool TryParseTxtFlags(string value, out long flags)
    {
        flags = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        value = value.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(value[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out flags);
        return long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out flags);
    }

    private async Task<AirPlayCredentials> PairWithPasswordAsync(string host, int port, CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            attempt++;
            using var pairing = await AirPlayPairing.StartPasswordPairingAsync(host, port, ct);
            if (_stopped || ct.IsCancellationRequested) throw new OperationCanceledException(ct);

            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_stateLock)
            {
                if (_stopped || _disposed) throw new OperationCanceledException(ct);
                _pinTcs = tcs;
            }
            PasswordRequested?.Invoke(attempt > 1);
            string password;
            using (ct.Register(() => { lock (_stateLock) { if (ReferenceEquals(_pinTcs, tcs)) _pinTcs = null; } tcs.TrySetCanceled(); }))
            {
                password = await tcs.Task;
            }
            try
            {
                var credentials = await pairing.FinishAsync(DeviceInfo.Id, password, ct);
                credentials.Password = password;
                _credentials.Save(credentials);
                PinCompleted?.Invoke();
                return credentials;
            }
            catch (AirPlayPairingException ex) when (ex.PinRejected && attempt < 5 && !ct.IsCancellationRequested)
            {
                Logger.i(nameof(AirPlayCastingDevice), "AirPlay password rejected, requesting it again");
            }
        }
    }

    private void AttachSession(AirPlaySession session)
    {
        session.PlaybackStateChanged += state => { if (ReferenceEquals(_session, session)) OnSessionPlaybackState(state); };
        session.TimeChanged += time => { if (ReferenceEquals(_session, session)) OnSessionTime(time); };
        session.DurationChanged += duration => { if (ReferenceEquals(_session, session)) OnSessionDuration(duration); };
        session.RateChanged += rate => { if (ReferenceEquals(_session, session)) OnSessionRate(rate); };
        session.MediaEnded += () => { if (ReferenceEquals(_session, session)) OnSessionMediaEnded(); };
        session.ErrorReceived += msg => Logger.w(nameof(AirPlayCastingDevice), $"AirPlay receiver error: {msg}");
        session.VolumeChanged += volume => { if (ReferenceEquals(_session, session)) OnSessionVolume(volume); };
        session.RemoteCommandReceived += command => { if (ReferenceEquals(_session, session)) RemoteCommandReceived?.Invoke(command.ToString()); };
        session.Disconnected += ex => OnSessionDisconnected(session, ex);
    }

    /// <summary>
    /// The receiver ignores a new play queue item on a session that already played one, so a new
    /// load (a different video, or the same video with different subtitles) gets a fresh session.
    /// </summary>
    private async Task<AirPlaySession> SwapSessionLockedAsync(string host, int port, CancellationToken ct)
    {
        ClearQueuedNext();
        AirPlaySession? old;
        AirPlayConnection? oldConnection;
        lock (_stateLock)
        {
            old = _session;
            oldConnection = _connection;
            _session = null;
            _connection = null;
        }
        if (old != null)
        {
            try { await old.DisposeAsync(); } catch { }
        }
        try { oldConnection?.Dispose(); } catch { }
        _localEndPoint = null;

        ConnectionState.SetState(CastConnectionState.Connecting);
        AirPlayConnection connection;
        AirPlaySession session;
        try
        {
            (connection, session) = await EstablishAsync(host, port, ct);
        }
        catch
        {
            ResetConnectingOnFailure();
            throw;
        }
        bool accepted;
        lock (_stateLock)
        {
            accepted = !_stopped && !_disposed && !ct.IsCancellationRequested;
            if (accepted)
            {
                _connection = connection;
                _session = session;
            }
        }
        if (!accepted)
        {
            await session.DisposeAsync();
            connection.Dispose();
            throw new OperationCanceledException(ct);
        }
        AttachSession(session);
        if (IPAddress.TryParse(connection.LocalAddress, out var localIp))
            _localEndPoint = new IPEndPoint(localIp, 0);
        ConnectionState.SetState(CastConnectionState.Connected);
        Logger.i(nameof(AirPlayCastingDevice), $"AirPlay session re-established for {DeviceInfo.Name} (local {connection.LocalAddress})");
        return session;
    }

    private async Task<AirPlayCredentials> PairAsync(string host, int port, CancellationToken ct)
    {
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            attempt++;
            using var pairing = await AirPlayPairing.StartPinPairingAsync(host, port, ct);
            if (_stopped || ct.IsCancellationRequested) throw new OperationCanceledException(ct);

            // Receiver shows a PIN; ask the UI for it.
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_stateLock)
            {
                if (_stopped || _disposed)
                    throw new OperationCanceledException(ct);
                _pinTcs = tcs;
            }
            PinRequested?.Invoke(attempt > 1);
            string pin;
            using (ct.Register(() => { lock (_stateLock) { if (ReferenceEquals(_pinTcs, tcs)) _pinTcs = null; } tcs.TrySetCanceled(); }))
            {
                pin = await tcs.Task;
            }
            try
            {
                var credentials = await pairing.FinishAsync(DeviceInfo.Id, pin, ct);
                _credentials.Save(credentials);
                PinCompleted?.Invoke();
                return credentials;
            }
            catch (AirPlayPairingException ex) when (ex.PinRejected && attempt < 5 && !ct.IsCancellationRequested)
            {
                Logger.i(nameof(AirPlayCastingDevice), "AirPlay PIN rejected, requesting a new one");
                // Loop restarts and calls /pair-pin-start again: the TV shows a fresh PIN.
            }
        }
    }

    private void OnSessionPlaybackState(AirPlayPlaybackState state)
    {
        Logger.i(nameof(AirPlayCastingDevice), $"AirPlay playback state: {state}");
        if (_queuedToken != null && _ended && (state == AirPlayPlaybackState.Loading || state == AirPlayPlaybackState.Playing))
        {
            _queuedTransitioned = true;
            _ended = false;
        }
        switch (state)
        {
            case AirPlayPlaybackState.Playing:
                PlaybackState.SetIsPlaying(true);
                break;
            case AirPlayPlaybackState.Loading:
            case AirPlayPlaybackState.Paused:
            case AirPlayPlaybackState.Stopped:
                PlaybackState.SetIsPlaying(false);
                break;
        }
    }

    private void OnSessionTime(TimeSpan time)
    {
        if (_ended && PlaybackState.Duration > TimeSpan.Zero && time < PlaybackState.Duration - TimeSpan.FromSeconds(2))
        {
            _ended = false;
            if (_queuedToken != null)
                _queuedTransitioned = true;
        }
        PlaybackState.SetTime(time);
    }
    private void OnSessionDuration(TimeSpan duration) => PlaybackState.SetDuration(duration);
    private void OnSessionRate(double rate)
    {
        _lastRate = rate;
        Logger.v(nameof(AirPlayCastingDevice), $"AirPlay rate: {rate}");
        PlaybackState.SetSpeed(rate);
        if (rate <= 0 && PlaybackState.IsPlaying)
            PlaybackState.SetIsPlaying(false);
    }
    private void OnSessionVolume(double volume)
    {
        volume = Math.Clamp(volume, 0.0, 1.0);
        if (Math.Abs(PlaybackState.Volume - volume) > 0.001)
            PlaybackState.SetVolume(volume);
    }
    private void OnSessionMediaEnded()
    {
        Logger.i(nameof(AirPlayCastingDevice), "AirPlay media ended");
        _ended = true;
        if (PlaybackState.Duration > TimeSpan.Zero)
            PlaybackState.SetTime(PlaybackState.Duration);
        PlaybackState.SetIsPlaying(false);
        PlaybackState.MediaItemDidEnd();
    }

    private void OnSessionDisconnected(AirPlaySession session, Exception? error)
    {
        if (_stopped) return;
        AirPlayConnection? connection;
        lock (_stateLock)
        {
            if (!ReferenceEquals(_session, session)) return;
            _session = null;
            connection = _connection;
            _connection = null;
            _hasLoaded = false;
            _localEndPoint = null;
            ClearQueuedNext();
            try { _connectCts?.Dispose(); } catch { }
            _connectCts = null;
        }
        Logger.i(nameof(AirPlayCastingDevice), error != null ? $"AirPlay session lost: {error.Message}" : "AirPlay session closed by receiver");
        ConnectionState.SetState(CastConnectionState.Disconnected);
        _ = Task.Run(async () =>
        {
            try { await session.DisposeAsync(); } catch { }
            try { connection?.Dispose(); } catch { }
        });
    }

    private async Task<AirPlaySession> EnsureSessionLockedAsync(CancellationToken cancellationToken)
    {
        var session = _session;
        if (session != null && ConnectionState.State == CastConnectionState.Connected)
            return session;
        if (_disposed || _stopped)
            throw new ObjectDisposedException(nameof(AirPlayCastingDevice));
        var latestHost = DeviceInfo.IPAddresses.FirstOrDefault()?.ToString();
        if (!string.IsNullOrEmpty(latestHost))
            _host = latestHost;
        if (DeviceInfo.Port > 0)
            _port = DeviceInfo.Port;
        if (string.IsNullOrEmpty(_host) || _port <= 0)
            throw new InvalidOperationException("The AirPlay casting device is not connected.");

        Logger.i(nameof(AirPlayCastingDevice), $"Reconnecting to {DeviceInfo.Name} at {_host}:{_port} for AirPlay playback");
        ConnectionState.SetState(CastConnectionState.Connecting);
        AirPlayConnection connection;
        AirPlaySession newSession;
        try
        {
            (connection, newSession) = await EstablishAsync(_host, _port, cancellationToken);
        }
        catch
        {
            ResetConnectingOnFailure();
            throw;
        }
        bool accepted;
        lock (_stateLock)
        {
            accepted = !_stopped && !_disposed && !cancellationToken.IsCancellationRequested;
            if (accepted)
            {
                _connection = connection;
                _session = newSession;
                _hasLoaded = false;
            }
        }
        if (!accepted)
        {
            await newSession.DisposeAsync();
            connection.Dispose();
            throw new OperationCanceledException(cancellationToken);
        }
        AttachSession(newSession);
        if (IPAddress.TryParse(connection.LocalAddress, out var localIp))
            _localEndPoint = new IPEndPoint(localIp, 0);
        ConnectionState.SetState(CastConnectionState.Connected);
        Logger.i(nameof(AirPlayCastingDevice), $"Reconnected to {DeviceInfo.Name} via AirPlay (local {connection.LocalAddress})");
        return newSession;
    }

    private void ResetConnectingOnFailure()
    {
        if (!_stopped && !_disposed && ConnectionState.State == CastConnectionState.Connecting)
            ConnectionState.SetState(CastConnectionState.Disconnected);
    }

    private AirPlaySession RequireSession()
    {
        var session = _session;
        if (session == null || ConnectionState.State != CastConnectionState.Connected)
            throw new InvalidOperationException("The AirPlay casting device is not connected.");
        return session;
    }

    public override async Task MediaLoadAsync(string streamType, string contentType, string contentId, TimeSpan resumePosition, TimeSpan duration, string? title, string thumbnailUrl, double? speed = null, CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            var session = await EnsureSessionLockedAsync(cancellationToken);
            var type = contentType ?? "";
            if (type.Contains("dash", StringComparison.OrdinalIgnoreCase))
                throw new AirPlayProtocolException("AirPlay receivers cannot play DASH streams. Choose a source with HLS or a direct video URL.");
            var mediaType = type.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ? "streaming" : "file";
            int subtitleIndex = ParseSubtitleIndex(contentId);
            var incomingToken = ParseHlsToken(contentId);
            if (_queuedToken != null && session != null && ConnectionState.State == CastConnectionState.Connected
                && incomingToken != null && string.Equals(incomingToken, _queuedToken, StringComparison.OrdinalIgnoreCase))
            {
                bool started = session.CurrentItemId == _queuedItemId || _queuedTransitioned;
                if (!started && _ended && _queuedItemId != null)
                {
                    var deadline = Environment.TickCount64 + 5000;
                    while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
                    {
                        if (!ReferenceEquals(_session, session))
                            break;
                        if (session.CurrentItemId == _queuedItemId || _queuedTransitioned)
                        {
                            started = true;
                            break;
                        }
                        await Task.Delay(100, cancellationToken);
                    }
                }
                if (started && ReferenceEquals(_session, session))
                {
                    Logger.i(nameof(AirPlayCastingDevice), $"Adopting queued AirPlay item for next video (token {incomingToken})");
                    ClearQueuedNext();
                    _ended = false;
                    _lastContentId = contentId;
                    _lastMediaType = mediaType;
                    _lastStreamType = streamType;
                    _lastTitle = title;
                    _lastThumbnailUrl = thumbnailUrl;
                    _lastSpeed = speed;
                    _hasLoaded = true;
                    if (speed.HasValue)
                        _lastRate = speed.Value;
                    try { await session.SetActionAtItemEndAsync(1, cancellationToken); } catch { }
                    if (mediaType == "streaming")
                        _ = Task.Run(() => SyncSubtitleSelectionAsync(session, contentId, subtitleIndex >= 0));
                    return;
                }
                ClearQueuedNext();
            }
            else if (_queuedToken != null)
            {
                ClearQueuedNext();
            }
            if (_hasLoaded && _host != null && _port > 0)
                session = await SwapSessionLockedAsync(_host, _port, cancellationToken);
            _ended = false;
            _lastContentId = contentId;
            _lastMediaType = mediaType;
            _lastStreamType = streamType;
            _lastTitle = title;
            _lastThumbnailUrl = thumbnailUrl;
            _lastSpeed = speed;
            _hasLoaded = true;
            await session.LoadAsync(contentId, mediaType, resumePosition, speed ?? 1.0, cancellationToken);
            if (speed.HasValue)
                _lastRate = speed.Value;
            if (mediaType == "streaming")
                _ = Task.Run(() => SyncSubtitleSelectionAsync(session, contentId, subtitleIndex >= 0));
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public async Task<string?> QueueNextAsync(string contentId, string contentType, int actionAtItemEnd, CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            var session = _session;
            if (session == null || ConnectionState.State != CastConnectionState.Connected)
                return null;
            var token = ParseHlsToken(contentId);
            if (string.IsNullOrEmpty(token))
                return null;
            if (_queuedToken != null)
                return string.Equals(_queuedToken, token, StringComparison.OrdinalIgnoreCase) ? _queuedItemId : null;
            var mediaType = contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ? "streaming" : "file";
            var itemId = await session.QueueNextAsync(contentId, mediaType, actionAtItemEnd, cancellationToken);
            if (!string.IsNullOrEmpty(itemId))
            {
                _queuedToken = token;
                _queuedContentId = contentId;
                _queuedItemId = itemId;
                _queuedTransitioned = false;
            }
            return itemId;
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public override async Task MediaPauseAsync(CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            if (_session == null || ConnectionState.State != CastConnectionState.Connected)
                return;
            await _session.SetRateAsync(0.0, cancellationToken);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public override async Task MediaResumeAsync(CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            var disconnected = ConnectionState.State != CastConnectionState.Connected || _session == null;
            var atEnd = _ended
                || (PlaybackState.Duration > TimeSpan.Zero && PlaybackState.Time >= PlaybackState.Duration - TimeSpan.FromSeconds(1));
            if ((atEnd || disconnected) && !string.IsNullOrEmpty(_lastContentId) && !string.IsNullOrEmpty(_lastMediaType) && _host != null && _port > 0)
            {
                var position = atEnd ? TimeSpan.Zero : PlaybackState.Time;
                Logger.i(nameof(AirPlayCastingDevice), disconnected
                    ? $"AirPlay session was disconnected; reconnecting and resuming at {position.TotalSeconds:F1}s"
                    : "AirPlay media ended; reloading from the beginning");
                await LoadAtLockedAsync(_lastContentId, _lastMediaType, position, cancellationToken);
                return;
            }
            await RequireSession().SetRateAsync(1.0, cancellationToken);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public override async Task MediaSeekAsync(TimeSpan time, CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            var disconnected = ConnectionState.State != CastConnectionState.Connected || _session == null;
            if ((_ended || disconnected) && !string.IsNullOrEmpty(_lastContentId) && !string.IsNullOrEmpty(_lastMediaType) && _host != null && _port > 0)
            {
                // After itemPlayedToEnd (or an idle session drop) the receiver may ignore scrub
                // commands on the finished/missing item; reload it at the requested position.
                Logger.i(nameof(AirPlayCastingDevice), $"AirPlay reload at {time.TotalSeconds:F1}s (ended={_ended}, disconnected={disconnected})");
                await LoadAtLockedAsync(_lastContentId, _lastMediaType, time, cancellationToken);
                return;
            }
            await RequireSession().SeekAsync(time, cancellationToken);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private async Task LoadAtLockedAsync(string contentId, string mediaType, TimeSpan position, CancellationToken cancellationToken)
    {
        ClearQueuedNext();
        var session = await EnsureSessionLockedAsync(cancellationToken);
        if (_hasLoaded)
            session = await SwapSessionLockedAsync(_host!, _port, cancellationToken);
        _ended = false;
        var rate = _lastRate > 0 ? _lastRate : 1.0;
        _hasLoaded = true;
        await session.LoadAsync(contentId, mediaType, position, rate, cancellationToken);
        if (mediaType == "streaming")
        {
            int subtitleIndex = ParseSubtitleIndex(contentId);
            _ = Task.Run(() => SyncSubtitleSelectionAsync(session, contentId, subtitleIndex >= 0));
        }
    }

    public override async Task ChangeVolumeAsync(double volume, CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            volume = Math.Clamp(volume, 0.0, 1.0);
            var session = _session;
            if (session == null || ConnectionState.State != CastConnectionState.Connected)
            {
                PlaybackState.SetVolume(volume);
                return;
            }
            bool accepted = false;
            try { accepted = await session.SetVolumeAsync(volume, cancellationToken); }
            catch (Exception ex) { Logger.v(nameof(AirPlayCastingDevice), $"AirPlay set volume failed: {ex.Message}"); }
            double? actual = null;
            try { actual = await session.GetVolumeAsync(cancellationToken); }
            catch { }
            PlaybackState.SetVolume(actual ?? (accepted ? volume : PlaybackState.Volume));
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public override async Task MediaStopAsync(CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            if (_session == null || ConnectionState.State != CastConnectionState.Connected)
                return;
            await _session.StopAsync(cancellationToken);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public override async Task ChangeSpeedAsync(double speed, CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            _lastRate = speed;
            if (_session == null || ConnectionState.State != CastConnectionState.Connected)
                return;
            await _session.SetRateAsync(speed, cancellationToken);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private void ClearQueuedNext()
    {
        _queuedToken = null;
        _queuedContentId = null;
        _queuedItemId = null;
        _queuedTransitioned = false;
    }

    private static string? ParseHlsToken(string url)
    {
        try
        {
            int q = url.IndexOf('?');
            if (q < 0) return null;
            foreach (var part in url[(q + 1)..].Split('&'))
            {
                var kv = part.Split('=', 2);
                if (kv.Length == 2 && kv[0].Equals("token", StringComparison.OrdinalIgnoreCase))
                    return Uri.UnescapeDataString(kv[1]);
            }
        }
        catch { }
        return null;
    }

    private static int ParseSubtitleIndex(string url)
    {
        try
        {
            int q = url.IndexOf('?');
            if (q < 0) return -1;
            foreach (var part in url[(q + 1)..].Split('&'))
            {
                var kv = part.Split('=', 2);
                if (kv.Length == 2 && kv[0].Equals("subtitleIndex", StringComparison.OrdinalIgnoreCase))
                    return int.TryParse(kv[1], out var idx) ? idx : -1;
            }
        }
        catch { }
        return -1;
    }

    private static bool IsSubtitleTrack(Dictionary<string, object?> track) =>
        track.GetValueOrDefault("MediaSelectionGroupMediaType") is string t && t == "sbtl";

    private static string DescribeTrack(Dictionary<string, object?> track) =>
        string.Join(",", track.Select(kv => $"{kv.Key}={kv.Value}"));

    /// <summary>Fetches the HLS master and counts EXT-X-MEDIA audio/subtitle renditions to find the subtitle's persistent id.</summary>
    private static async Task<long?> ResolveSubtitlePersistentIdAsync(string masterUrl, CancellationToken ct)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var text = await client.GetStringAsync(masterUrl, ct);
            int nextIndex = 0;
            var renditionIndices = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            long? ourSubtitle = null;
            long? firstSubtitle = null;
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim();
                if (!line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal)) continue;
                var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var body = line["#EXT-X-MEDIA:".Length..];
                var parts = new List<string>();
                var cur = new System.Text.StringBuilder();
                bool inQuotes = false;
                foreach (char ch in body)
                {
                    if (ch == '"') inQuotes = !inQuotes;
                    if (ch == ',' && !inQuotes) { parts.Add(cur.ToString()); cur.Clear(); }
                    else cur.Append(ch);
                }
                if (cur.Length > 0) parts.Add(cur.ToString());
                foreach (var p in parts)
                {
                    int eq = p.IndexOf('=');
                    if (eq > 0) attrs[p[..eq].Trim()] = p[(eq + 1)..].Trim().Trim('"');
                }
                var mediaType = (attrs.GetValueOrDefault("TYPE") ?? "").ToUpperInvariant();
                string kind;
                if (mediaType == "AUDIO") kind = "audio";
                else if (mediaType == "SUBTITLES" || mediaType == "CLOSED-CAPTIONS") kind = "subtitle";
                else continue;

                // Receivers number every distinct audio/subtitle rendition in master order,
                // counting the same rendition repeated across groups only once. The raw TYPE is
                // part of the key: CLOSED-CAPTIONS and SUBTITLES with the same language/name
                // are still two different renditions.
                var dedupeKey = mediaType + "|" + (attrs.GetValueOrDefault("LANGUAGE") ?? "") + "|" +
                    (attrs.GetValueOrDefault("NAME") ?? "");
                if (!renditionIndices.TryGetValue(dedupeKey, out var index))
                {
                    index = nextIndex++;
                    renditionIndices[dedupeKey] = index;
                }
                var uri = attrs.GetValueOrDefault("URI") ?? "";
                if (kind == "subtitle")
                {
                    firstSubtitle ??= index;
                    if (ourSubtitle == null && uri.Contains("/details/SubtitleHLS", StringComparison.OrdinalIgnoreCase))
                        ourSubtitle = index;
                }
            }
            return ourSubtitle ?? firstSubtitle;
        }
        catch (Exception ex)
        {
            Logger.v(nameof(AirPlayCastingDevice), $"Failed to resolve subtitle track id: {ex.Message}");
        }
        return null;
    }

    private async Task SyncSubtitleSelectionAsync(AirPlaySession session, string masterUrl, bool wantSubtitles)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = cts.Token;
            long? persistentId = wantSubtitles ? await ResolveSubtitlePersistentIdAsync(masterUrl, ct) : null;
            if (wantSubtitles && !persistentId.HasValue)
            {
                Logger.w(nameof(AirPlayCastingDevice), $"Could not find an AirPlay subtitle rendition in {masterUrl}");
                return;
            }
            await Task.Delay(1200, ct);
            if (_stopped || _session != session) return;

            List<Dictionary<string, object?>> tracks = new();
            for (int i = 0; i < 8; i++)
            {
                tracks = await session.GetSelectedMediaAsync(ct);
                if (tracks.Any(IsSubtitleTrack) || wantSubtitles) break;
                await Task.Delay(500, ct);
                if (_stopped || _session != session) return;
            }
            Logger.i(nameof(AirPlayCastingDevice), $"AirPlay selected media: [{string.Join(" | ", tracks.Select(DescribeTrack))}]");

            if (wantSubtitles)
            {
                Logger.i(nameof(AirPlayCastingDevice), $"Selecting AirPlay subtitle track persistentId={persistentId}");
                await session.SelectSubtitleTrackAsync(persistentId, ct);
                await Task.Delay(1000, ct);
                if (!_stopped && _session == session)
                {
                    var after = await session.GetSelectedMediaAsync(ct);
                    Logger.i(nameof(AirPlayCastingDevice), $"AirPlay selected media after subtitle select: [{string.Join(" | ", after.Select(DescribeTrack))}]");
                }
            }
            else if (tracks.Any(IsSubtitleTrack))
            {
                Logger.i(nameof(AirPlayCastingDevice), "Clearing AirPlay subtitle track selection");
                await session.SelectSubtitleTrackAsync(null, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.v(nameof(AirPlayCastingDevice), $"Subtitle selection failed: {ex.Message}");
        }
    }

    public override void Stop()
    {
        AirPlaySession? session;
        AirPlayConnection? connection;
        lock (_stateLock)
        {
            _stopped = true;
            _hasLoaded = false;
            _ended = false;
            ClearQueuedNext();
            try { _connectCts?.Cancel(); } catch { }
            _connectCts?.Dispose();
            _connectCts = null;
            _pinTcs?.TrySetCanceled();
            _pinTcs = null;
            session = _session;
            _session = null;
            connection = _connection;
            _connection = null;
            _localEndPoint = null;
        }
        if (session != null)
        {
            try { Task.Run(async () => await session.DisposeAsync()).Wait(1500); } catch { }
        }
        try { connection?.Dispose(); } catch { }
        if (ConnectionState.State != CastConnectionState.Disconnected)
            ConnectionState.SetState(CastConnectionState.Disconnected);
    }

    public override void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { Stop(); } catch { }
    }
}
