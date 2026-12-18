using System.Net;
using System.Text.Json;
using Grayjay.ClientServer.Casting;
using Grayjay.ClientServer.Casting.AirPlay;
using Grayjay.ClientServer.Store;
using Grayjay.ClientServer.Sabr.Cast;

namespace Grayjay.ClientServer.States;

using Logger = Desktop.POC.Logger;

public class StateCasting : IDisposable
{
    private readonly FCast.SenderSDK.CastContext _context = new();
    private readonly HashSet<CastingDevice> _ownedDevices = new();
    private readonly AirPlayCredentialStore _airplayCredentials;
    private readonly AirPlayDiscovery _airplayDiscovery;
    private readonly StringStore _lastCastTarget = new StringStore("lastCastTarget");
    private Action<string>? _airplayRemoteCommandHandler;
    private bool _started;
    private bool _disposed;
    private static readonly Lazy<bool> SdkLogging = new(() =>
    {
        FCast.SenderSDK.FcastSenderSdkMethods.InitCustomLogger(new CastLogger());
        return true;
    });
    protected readonly object _castingDeviceLock = new object();
    protected readonly Dictionary<string, CastingDevice> _castingDevices = new Dictionary<string, CastingDevice>();

    //TODO: Add index for id ?
    protected readonly ManagedStore<CastingDeviceInfo> _pinnedDevices = new ManagedStore<CastingDeviceInfo>("pinnedDevices")
        .WithUnique(v => v.Id)
        .WithBackup();

    public List<CastingDeviceInfo> PinnedDevices => _pinnedDevices.GetObjects()
        .Where(dev => dev.Type is CastProtocolType.Chromecast or CastProtocolType.FCast or CastProtocolType.Airplay)
        .ToList();
    public List<CastingDevice> DiscoveredDevices
    {
        get
        {
            lock (_castingDeviceLock)
            {
                return _castingDevices.Values.ToList();
            }
        }
    }

    protected CastingDevice? _activeDevice;
    public CastingDevice? ActiveDevice
    {
        get
        {
            lock (_castingDeviceLock)
            {
                return _activeDevice;
            }
        }
    }

    public virtual event Action<CastingDevice?>? ActiveDeviceChanged;
    public event Action<bool>? IsPlayingChanged;
    public event Action<TimeSpan>? DurationChanged;
    public event Action<TimeSpan>? TimeChanged;
    public event Action<double>? VolumeChanged;
    public event Action<double>? SpeedChanged;
    public event Action<CastConnectionState>? StateChanged;
    protected readonly Debouncer _broadcastDevicesDebouncer;
    private Action<CastConnectionState>? _activeStateHandler;

    private List<CastingDeviceInfo> _lastUpdate = new List<CastingDeviceInfo>();

    public StateCasting()
    {
        try
        {
            _pinnedDevices.Load();
        }
        catch (Exception e)
        {
            Logger.i(nameof(StateCasting), $"Failed to load pinned devices '{e.Message}': {e.StackTrace}");
        }

        _broadcastDevicesDebouncer = new Debouncer(TimeSpan.FromSeconds(1), BroadcastDiscoveredDevices);

        try
        {
            _airplayCredentials = new AirPlayCredentialStore(Path.Combine(StateApp.GetAppDirectory().FullName, "airplayCredentials.json"));
        }
        catch (Exception e)
        {
            Logger.w(nameof(StateCasting), "Failed to initialize AirPlay credential store", e);
            _airplayCredentials = new AirPlayCredentialStore();
        }
        _airplayDiscovery = new AirPlayDiscovery();
        _airplayDiscovery.Updated += HandleAirPlayDevicesUpdated;

        try
        {
            _lastCastTarget.Load();
            RestoreLastCastTarget();
        }
        catch (Exception e)
        {
            Logger.w(nameof(StateCasting), "Failed to restore last cast target", e);
        }

        GrayjayServer.Instance.WebSocket.OnNewClient += (c) =>
        {
            BroadcastDiscoveredDevices(true);
        };
    }

    private async void BroadcastDiscoveredDevices() => BroadcastDiscoveredDevices(false);
    private async void BroadcastDiscoveredDevices(bool force = false)
    {
        try
        {
            lock (_castingDeviceLock)
                if (_disposed) return;
            var current = DiscoveredDevices.Select(v => v.DeviceInfo).ToList();
            if (force || HasUpdatedChanged(current))
            {
                _lastUpdate = current;
                await GrayjayServer.Instance.WebSocket.Broadcast(current, "discoveredDevicesUpdated");
            }
        }
        catch (Exception e)
        {
            Logger.i(nameof(StateCasting), $"Broadcast discovered devices failed '{e.Message}': {e.StackTrace}");
        }
    }
    private bool HasUpdatedChanged(List<CastingDeviceInfo> current)
        => current.Count != _lastUpdate.Count || current.Any(info => !Equals(_lastUpdate.FirstOrDefault(previous => previous.Id == info.Id), info));





    public void AddPinnedDevice(CastingDeviceInfo castingDeviceInfo)
    {
        _pinnedDevices.Save(castingDeviceInfo);
    }

    public void RemovePinnedDevice(CastingDeviceInfo castingDeviceInfo)
    {
        _pinnedDevices.Delete(castingDeviceInfo);
    }



    protected void BindEvents(CastingDevice castingDevice)
    {
        castingDevice.PlaybackState.IsPlayingChanged += HandleIsPlayingChanged;
        castingDevice.PlaybackState.DurationChanged += HandleDurationChanged;
        castingDevice.PlaybackState.TimeChanged += HandleTimeChanged;
        castingDevice.PlaybackState.VolumeChanged += HandleVolumeChanged;
        castingDevice.PlaybackState.SpeedChanged += HandleSpeedChanged;
        castingDevice.PlaybackState.MediaItemEnded += HandleMediaItemEnded;
        _activeStateHandler = state => HandleStateChanged(castingDevice, state);
        castingDevice.ConnectionState.StateChanged += _activeStateHandler;
        if (castingDevice is AirPlayCastingDevice airplay)
        {
            _airplayRemoteCommandHandler = command => HandleAirPlayRemoteCommand(castingDevice, command);
            airplay.RemoteCommandReceived += _airplayRemoteCommandHandler;
        }
    }

    protected void UnbindEvents(CastingDevice castingDevice)
    {
        castingDevice.PlaybackState.IsPlayingChanged -= HandleIsPlayingChanged;
        castingDevice.PlaybackState.DurationChanged -= HandleDurationChanged;
        castingDevice.PlaybackState.TimeChanged -= HandleTimeChanged;
        castingDevice.PlaybackState.VolumeChanged -= HandleVolumeChanged;
        castingDevice.PlaybackState.SpeedChanged -= HandleSpeedChanged;
        castingDevice.PlaybackState.MediaItemEnded -= HandleMediaItemEnded;
        castingDevice.ConnectionState.StateChanged -= _activeStateHandler;
        _activeStateHandler = null;
        if (castingDevice is AirPlayCastingDevice airplay && _airplayRemoteCommandHandler != null)
            airplay.RemoteCommandReceived -= _airplayRemoteCommandHandler;
        _airplayRemoteCommandHandler = null;
    }

    private async void HandleAirPlayRemoteCommand(CastingDevice device, string command)
    {
        if (!ReferenceEquals(ActiveDevice, device)) return;
        try
        {
            await GrayjayServer.Instance.WebSocket.Broadcast(command, "activeDeviceRemoteCommand");
        }
        catch (Exception e)
        {
            Logger.w(nameof(StateCasting), "Failed to broadcast remote command", e);
        }
    }

    public void ReportCastPreparationProgress(double? progress)
    {
        _ = BroadcastCastPreparationProgress(progress);
    }

    private async Task BroadcastCastPreparationProgress(double? progress)
    {
        try
        {
            await GrayjayServer.Instance.WebSocket.Broadcast(progress, "activeDevicePreparationProgress");
        }
        catch (Exception e)
        {
            Logger.w(nameof(StateCasting), "Failed to broadcast cast preparation progress", e);
        }
    }

    private async void HandleIsPlayingChanged(bool isPlaying)
    {
        IsPlayingChanged?.Invoke(isPlaying);

        try
        {
            await GrayjayServer.Instance.WebSocket.Broadcast(isPlaying, "activeDeviceIsPlayingChanged");
        }
        catch (Exception e)
        {
            Logger.e(nameof(StateCasting), "Failed to notify active device IsPlayingChanged.", e);
        }
    }

    private async void HandleDurationChanged(TimeSpan duration)
    {
        DurationChanged?.Invoke(duration);

        try
        {
            await GrayjayServer.Instance.WebSocket.Broadcast(duration.TotalSeconds, "activeDeviceDurationChanged");
        }
        catch (Exception e)
        {
            Logger.e(nameof(StateCasting), "Failed to notify active device DurationChanged.", e);
        }
    }

    private async void HandleTimeChanged(TimeSpan time)
    {
        TimeChanged?.Invoke(time);

        try
        {
            await GrayjayServer.Instance.WebSocket.Broadcast(time.TotalSeconds, "activeDeviceTimeChanged");
        }
        catch (Exception e)
        {
            Logger.e(nameof(StateCasting), "Failed to notify active device TimeChanged.", e);
        }
    }

    private async void HandleVolumeChanged(double volume)
    {
        VolumeChanged?.Invoke(volume);

        try
        {
            await GrayjayServer.Instance.WebSocket.Broadcast(volume, "activeDeviceVolumeChanged");
        }
        catch (Exception e)
        {
            Logger.e(nameof(StateCasting), "Failed to notify active device VolumeChanged.", e);
        }
    }

    private async void HandleSpeedChanged(double speed)
    {
        SpeedChanged?.Invoke(speed);

        try
        {
            await GrayjayServer.Instance.WebSocket.Broadcast(speed, "activeDeviceSpeedChanged");
        }
        catch (Exception e)
        {
            Logger.e(nameof(StateCasting), "Failed to notify active device SpeedChanged.", e);
        }
    }

    private async void HandleMediaItemEnded()
    {
        try
        {
            await GrayjayServer.Instance.WebSocket.Broadcast(null, "activeDeviceMediaItemEnded");
        }
        catch (Exception e)
        {
            Logger.e(nameof(StateCasting), "Failed to notify active device MediaItemEnded.", e);
        }
    }

    private async void HandleStateChanged(CastingDevice device, CastConnectionState state)
    {
        lock (_castingDeviceLock)
        {
            if (_activeDevice != device || _disposed) return;
            // An AirPlay receiver drops idle sessions after playback ends. Keep the selected
            // casting target so the next video (or replay) reconnects and casts instead of
            // silently falling back to local playback. An explicit Disconnect still clears it.
            var keepForReconnect = state == CastConnectionState.Disconnected
                && device is AirPlayCastingDevice airplay && airplay.HasCastedMedia;
            if (state == CastConnectionState.Disconnected && !keepForReconnect)
                DisconnectInternal(clearPersistedTarget: false);
        }
        if (state == CastConnectionState.Connected)
            SaveLastCastTarget(device);
        StateChanged?.Invoke(state);

        try
        {
            await GrayjayServer.Instance.WebSocket.Broadcast(state, "activeDeviceStateChanged");
        }
        catch (Exception e)
        {
            Logger.e(nameof(StateCasting), "Failed to notify active device StateChanged.", e);
        }
    }



    private static object _lockObject = new object();
    private static StateCasting? _instance = null;
    public static StateCasting Instance
    {
        get
        {
            lock (_lockObject)
            {
                _instance ??= new StateCasting();
                return _instance;
            }
        }
    }

    public void Connect(CastingDevice castingDevice)
    {
        if (ActiveDevice == castingDevice && castingDevice.ConnectionState.State != CastConnectionState.Disconnected)
            return;

        try
        {
            _ = _pinnedDevices.SaveAsync(castingDevice.DeviceInfo);
        }
        catch (Exception e)
        {
            Logger.w(nameof(StateCasting), "Failed to save pinned device.", e);
        }

        lock (_castingDeviceLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var oldActiveDevice = ActiveDevice;
            if (oldActiveDevice != null)
                UnbindEvents(oldActiveDevice);

            BindEvents(castingDevice);
            _ownedDevices.Add(castingDevice);
            _activeDevice = castingDevice;
            oldActiveDevice?.Stop();
            _ = BroadcastPinRequiredClear();
            _ = BroadcastPasswordRequiredClear();
            try { castingDevice.Start(); }
            catch
            {
                DisconnectInternal(clearPersistedTarget: false);
                throw;
            }
            if (_activeDevice != castingDevice) return;
        }

        ActiveDeviceChanged?.Invoke(castingDevice);

        Task.Run(async () =>
        {
            try
            {
                await GrayjayServer.Instance.WebSocket.Broadcast(castingDevice.DeviceInfo, "activeDeviceChanged");
            }
            catch (Exception e)
            {
                Logger.e(nameof(StateCasting), "Failed to notify active device changed.", e);
            }
        });
    }

    public void Disconnect() => DisconnectInternal(clearPersistedTarget: true);

    private void DisconnectInternal(bool clearPersistedTarget)
    {
        lock (_castingDeviceLock)
        {
            var oldActiveDevice = ActiveDevice;
            if (oldActiveDevice != null)
                UnbindEvents(oldActiveDevice);

            _activeDevice = null;
            oldActiveDevice?.Stop();
        }

        if (clearPersistedTarget)
            SaveLastCastTarget(null);
        Grayjay.ClientServer.Controllers.CastingController.CancelPrepareNext();

        UmpCasting.Stop();
        _ = BroadcastPinRequiredClear();
        _ = BroadcastPasswordRequiredClear();
        ActiveDeviceChanged?.Invoke(null);

        Task.Run(async () =>
        {
            try
            {
                await GrayjayServer.Instance.WebSocket.Broadcast(null, "activeDeviceChanged");
            }
            catch (Exception e)
            {
                Logger.e(nameof(StateCasting), "Failed to notify active device changed.", e);
            }
        });
    }

    private void SaveLastCastTarget(CastingDevice? device)
    {
        try
        {
            _lastCastTarget.Save(device == null ? "" : JsonSerializer.Serialize(device.DeviceInfo));
        }
        catch (Exception e)
        {
            Logger.w(nameof(StateCasting), "Failed to save last cast target", e);
        }
    }

    private void RestoreLastCastTarget()
    {
        var json = _lastCastTarget.GetCopy();
        if (string.IsNullOrWhiteSpace(json))
            return;
        var info = JsonSerializer.Deserialize<CastingDeviceInfo>(json);
        if (info == null || string.IsNullOrWhiteSpace(info.Id) || info.Addresses == null || info.Addresses.Count == 0 || info.Port <= 0)
            return;
        var device = CreateDevice(info);
        lock (_castingDeviceLock)
        {
            if (_disposed)
            {
                device.Dispose();
                return;
            }
            if (info.Type == CastProtocolType.Airplay)
                _castingDevices[info.Id] = device;
            _activeDevice = device;
            BindEvents(device);
        }
        Logger.i(nameof(StateCasting), $"Restored last cast target {info.Name} ({info.Type})");
    }

    private String FormatDeviceInfo(FCast.SenderSDK.DeviceInfo devInfo) {
        return $"{{ name = {devInfo.Name}, protocol = {devInfo.Protocol}, addresses = [{String.Join(", ", devInfo.Addresses.Select(addr => FCast.SenderSDK.FcastSenderSdkMethods.UrlFormatIpAddr(addr)))}], port = {devInfo.Port} }}";
    }

    public void Start()
    {
        lock (_castingDeviceLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) return;
            if (!Grayjay.ClientServer.Settings.GrayjaySettings.Instance.Casting.Enabled) return;
            _ = SdkLogging.Value;
            var handler = new DiscoveryEventHandler();
            handler.OnAvailable += UpdateDiscoveredDevice;
            handler.OnChanged += UpdateDiscoveredDevice;
            handler.OnRemoved += name =>
            {
                lock (_castingDeviceLock)
                {
                    if (_disposed) return;
                    _castingDevices.Remove(name);
                }
                _broadcastDevicesDebouncer.Call();
            };
            _context.StartDiscovery(handler);
            _airplayDiscovery.Start();
            _started = true;
        }
    }

    private void HandleAirPlayDevicesUpdated(List<CastingDeviceInfo> devices)
    {
        try
        {
            lock (_castingDeviceLock)
            {
                if (_disposed) return;
                var ids = new HashSet<string>(devices.Select(d => d.Id), StringComparer.OrdinalIgnoreCase);
                foreach (var stale in _castingDevices
                    .Where(kv => kv.Value.DeviceInfo.Type == CastProtocolType.Airplay && !ids.Contains(kv.Key))
                    .Select(kv => kv.Key).ToList())
                {
                    if (_castingDevices.TryGetValue(stale, out var dev))
                    {
                        // Keep the selected target alive while it is briefly missing from mDNS
                        // (e.g. the TV going to standby). Its refreshed endpoint will arrive
                        // when it re-advertises, and lazy reconnect uses the updated address.
                        if (ReferenceEquals(dev, _activeDevice))
                            continue;
                        Logger.d(nameof(StateCasting), $"AirPlay device removed: {dev.DeviceInfo.Name}");
                        _castingDevices.Remove(stale);
                        _ownedDevices.Remove(dev);
                        dev.Dispose();
                    }
                }
                foreach (var info in devices)
                {
                    if (_castingDevices.TryGetValue(info.Id, out var existing))
                    {
                        existing.DeviceInfo = info;
                        if (_activeDevice is AirPlayCastingDevice activeAir && activeAir.DeviceInfo.Id == info.Id)
                            activeAir.DeviceInfo = info;
                    }
                    else
                    {
                        Logger.d(nameof(StateCasting), $"AirPlay device discovered: {info.Name} ({string.Join(", ", info.Addresses)}:{info.Port})");
                        var device = CreateAirPlayDevice(info);
                        _castingDevices[info.Id] = device;
                        _ownedDevices.Add(device);
                    }
                }
            }
            _broadcastDevicesDebouncer.Call();
        }
        catch (Exception e)
        {
            Logger.w(nameof(StateCasting), "Failed to update AirPlay devices", e);
        }
    }

    private AirPlayCastingDevice CreateAirPlayDevice(CastingDeviceInfo info)
    {
        var device = new AirPlayCastingDevice(info, _airplayCredentials);
        device.PinRequested += retry => _ = BroadcastPinRequired(device, retry);
        device.PasswordRequested += retry => _ = BroadcastPasswordRequired(device, retry);
        device.PinCompleted += () =>
        {
            _ = BroadcastPinRequiredClear();
            _ = BroadcastPasswordRequiredClear();
        };
        return device;
    }

    private async Task BroadcastPinRequired(AirPlayCastingDevice device, bool retry)
    {
        try
        {
            await GrayjayServer.Instance.WebSocket.Broadcast(new { name = device.DeviceInfo.Name, retry }, "activeDevicePinRequired");
        }
        catch (Exception e)
        {
            Logger.w(nameof(StateCasting), "Failed to broadcast AirPlay PIN request", e);
        }
    }

    private async Task BroadcastPinRequiredClear()
    {
        try
        {
            await GrayjayServer.Instance.WebSocket.Broadcast((object?)null, "activeDevicePinRequired");
        }
        catch { }
    }

    private async Task BroadcastPasswordRequired(AirPlayCastingDevice device, bool retry)
    {
        try
        {
            await GrayjayServer.Instance.WebSocket.Broadcast(new { name = device.DeviceInfo.Name, retry }, "activeDevicePasswordRequired");
        }
        catch (Exception e)
        {
            Logger.w(nameof(StateCasting), "Failed to broadcast AirPlay password request", e);
        }
    }

    private async Task BroadcastPasswordRequiredClear()
    {
        try
        {
            await GrayjayServer.Instance.WebSocket.Broadcast((object?)null, "activeDevicePasswordRequired");
        }
        catch { }
    }

    public bool SubmitPin(string pin)
    {
        if (ActiveDevice is AirPlayCastingDevice airplay)
            return airplay.SubmitPin(pin);
        return false;
    }

    public bool SubmitPassword(string password)
    {
        if (ActiveDevice is AirPlayCastingDevice airplay)
            return airplay.SubmitPassword(password);
        return false;
    }

    private void UpdateDiscoveredDevice(FCast.SenderSDK.DeviceInfo info)
    {
        lock (_castingDeviceLock)
        {
            if (_disposed) return;
            Logger.d(nameof(StateCasting), $"Device discovered: {FormatDeviceInfo(info)}");
            if (_castingDevices.TryGetValue(info.Name, out var existing))
                existing.UpdateInfo(info);
            else
            {
                var device = new CastingDevice(_context.CreateDeviceFromInfo(info), CastingDeviceInfo.FromRsInfo(info));
                _castingDevices[info.Name] = device;
                _ownedDevices.Add(device);
            }
        }
        _broadcastDevicesDebouncer.Call();
    }

    public void Dispose()
    {
        CastingDevice[] devices;
        lock (_castingDeviceLock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_activeDevice != null) UnbindEvents(_activeDevice);
            _activeDevice = null;
            devices = _ownedDevices.ToArray();
            _ownedDevices.Clear();
            _castingDevices.Clear();
        }
        try { _airplayDiscovery.Dispose(); } catch { }
        try
        {
            foreach (var device in devices) device.Dispose();
        }
        finally { _context.Dispose(); }
    }

    private FCast.SenderSDK.IpAddr IPAddressToRsIpAddr(IPAddress a) {
        byte[] bytes = a.GetAddressBytes();
        if (bytes.Length == 4)
        {
            return new FCast.SenderSDK.IpAddr.V4(bytes[0], bytes[1], bytes[2], bytes[3]);
        }
        else if (bytes.Length == 16)
        {
            return new FCast.SenderSDK.IpAddr.V6(bytes[0], bytes[1], bytes[2], bytes[3], bytes[4], bytes[5], bytes[6], bytes[7], bytes[8], bytes[9], bytes[10], bytes[11], bytes[12], bytes[13], bytes[14], bytes[15], (uint)a.ScopeId);
        }
        else
        {
            throw new Exception($"Ip address of length {bytes.Length} is invalid");
        }
    }

    public CastingDevice CreateDevice(CastingDeviceInfo info) {
        if (info.Type == CastProtocolType.Airplay)
        {
            lock (_castingDeviceLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var airplayDevice = CreateAirPlayDevice(info);
                _ownedDevices.Add(airplayDevice);
                return airplayDevice;
            }
        }
        FCast.SenderSDK.ProtocolType protoType = info.Type switch
        {
            CastProtocolType.Chromecast => FCast.SenderSDK.ProtocolType.Chromecast,
            CastProtocolType.FCast => FCast.SenderSDK.ProtocolType.FCast,
            _ => throw new Exception($"Invalid cast protocol type {info.Type}")
        };

        FCast.SenderSDK.DeviceInfo rsDeviceInfo = new FCast.SenderSDK.DeviceInfo(
            info.Name,
            protoType,
            info.IPAddresses.Select(a => IPAddressToRsIpAddr(a)).ToArray(),
            checked((ushort)info.Port),
            info.TxtRecords ?? new Dictionary<string, string>()
        );

        lock (_castingDeviceLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var device = new CastingDevice(_context.CreateDeviceFromInfo(rsDeviceInfo), info);
            _ownedDevices.Add(device);
            return device;
        }
    }



}

class DiscoveryEventHandler : FCast.SenderSDK.DeviceDiscovererEventHandler
{
    public event Action<FCast.SenderSDK.DeviceInfo>? OnAvailable;
    public event Action<FCast.SenderSDK.DeviceInfo>? OnChanged;
    public event Action<string>? OnRemoved;

    public void DeviceAvailable(FCast.SenderSDK.DeviceInfo deviceInfo) => OnAvailable?.Invoke(deviceInfo);

    public void DeviceChanged(FCast.SenderSDK.DeviceInfo deviceInfo) => OnChanged?.Invoke(deviceInfo);

    public void DeviceRemoved(string deviceName) => OnRemoved?.Invoke(deviceName);
}

class CastLogger: FCast.SenderSDK.LogHandler {
    public void Log(FCast.SenderSDK.LogLevel level, String tag, String message) {
        Logger.l(
            level switch {
                FCast.SenderSDK.LogLevel.Error => Desktop.POC.LogLevel.Error,
                FCast.SenderSDK.LogLevel.Warn => Desktop.POC.LogLevel.Warning,
                FCast.SenderSDK.LogLevel.Info => Desktop.POC.LogLevel.Info,
                FCast.SenderSDK.LogLevel.Debug => Desktop.POC.LogLevel.Verbose,
                _ => Desktop.POC.LogLevel.Debug,
            },
            tag,
            message
        );
    }
}
