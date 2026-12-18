using System.Text;
using System.Text.Json;
using Grayjay.Desktop.POC;

namespace Grayjay.ClientServer.Casting.AirPlay;

/// <summary>Persistent store of AirPlay pairings, keyed by device id.</summary>
public sealed class AirPlayCredentialStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, AirPlayCredentials> _credentials = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _path;

    public AirPlayCredentialStore(string? path = null)
    {
        _path = path;
        Load();
    }

    private void Load()
    {
        if (string.IsNullOrEmpty(_path) || !File.Exists(_path)) return;
        try
        {
            var json = File.ReadAllText(_path);
            if (!OperatingSystem.IsWindows())
                TryTightenPermissions(_path);
            var items = JsonSerializer.Deserialize<List<AirPlayCredentials>>(json);
            if (items == null) return;
            foreach (var item in items)
                if (!string.IsNullOrEmpty(item.DeviceKey))
                    _credentials[item.DeviceKey] = item;
        }
        catch (Exception ex)
        {
            Logger.w(nameof(AirPlayCredentialStore), $"Failed to load AirPlay credentials: {ex.Message}");
        }
    }

    private void Persist()
    {
        if (string.IsNullOrEmpty(_path)) return;
        string? tmp = null;
        try
        {
            var items = _credentials.Values.ToList();
            var json = JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true });
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(tmp, json);
            }
            else
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                };
                using var stream = new FileStream(tmp, options);
                var bytes = Encoding.UTF8.GetBytes(json);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, _path, overwrite: true);
            tmp = null;
            if (!OperatingSystem.IsWindows())
                TryTightenPermissions(_path);
        }
        catch (Exception ex)
        {
            Logger.w(nameof(AirPlayCredentialStore), $"Failed to save AirPlay credentials: {ex.Message}");
        }
        finally
        {
            if (tmp != null)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    private static void TryTightenPermissions(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows() && File.Exists(path))
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch { }
    }

    public AirPlayCredentials? Get(string deviceKey)
    {
        lock (_lock)
            return _credentials.TryGetValue(deviceKey, out var creds) ? creds : null;
    }

    public void Save(AirPlayCredentials credentials)
    {
        lock (_lock)
        {
            _credentials[credentials.DeviceKey] = credentials;
            Persist();
        }
    }

    public void Remove(string deviceKey)
    {
        lock (_lock)
        {
            if (_credentials.Remove(deviceKey))
                Persist();
        }
    }
}
