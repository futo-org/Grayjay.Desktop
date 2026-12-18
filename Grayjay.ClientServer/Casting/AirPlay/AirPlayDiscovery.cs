using System.Net.Sockets;
using FUTO.MDNS;
using Grayjay.Desktop.POC;
using Logger = Grayjay.Desktop.POC.Logger;

namespace Grayjay.ClientServer.Casting.AirPlay;

/// <summary>Discovers AirPlay 2 receivers on the local network via mDNS (_airplay._tcp) and filters to ones supporting video v2.</summary>
public sealed class AirPlayDiscovery : IDisposable
{
    private const string ServiceName = "_airplay._tcp.local";
    private readonly ServiceDiscoverer _discoverer;
    private readonly CancellationTokenSource _cts = new();
    private bool _started;
    private bool _disposed;

    public event Action<List<CastingDeviceInfo>>? Updated;

    public AirPlayDiscovery()
    {
        _discoverer = new ServiceDiscoverer(ServiceName);
        _discoverer.OnServicesUpdated += HandleServicesUpdated;
    }

    public void Start()
    {
        if (_started || _disposed) return;
        _started = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await _discoverer.RunAsync(_cts.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.w(nameof(AirPlayDiscovery), $"mDNS discovery stopped: {ex.Message}");
            }
        });
    }

    private void HandleServicesUpdated(List<DnsService> services)
    {
        try
        {
            Updated?.Invoke(ParseServices(services));
        }
        catch (Exception ex)
        {
            Logger.w(nameof(AirPlayDiscovery), $"Failed to process mDNS update: {ex.Message}");
        }
    }

    public static List<CastingDeviceInfo> ParseServices(List<DnsService> services)
    {
        var result = new List<CastingDeviceInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in services)
        {
            if (string.IsNullOrEmpty(s.Name) || !s.Name.EndsWith(ServiceName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (s.Addresses.Count == 0 || s.Port == 0)
                continue;

            var txt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in s.Texts)
            {
                int idx = t.IndexOf('=');
                if (idx > 0)
                    txt[t[..idx]] = t[(idx + 1)..];
            }

            // Receivers restricted to their owner's Apple devices cannot be paired by a third-party sender.
            if ((txt.TryGetValue("act", out var act) && act.Trim() == "2")
                || (txt.TryGetValue("acl", out var acl) && acl.Trim() == "1"))
                continue;

            // Our video session protocol is AirPlay video v2 (feature bit 49 = high-word bit 17).
            if (!SupportsVideoV2(txt))
                continue;

            var instance = s.Name[..^ServiceName.Length].TrimEnd('.');
            if (instance.Length == 0) instance = s.Target;
            string deviceId = txt.TryGetValue("deviceid", out var did) && did.Length > 0 ? did : instance;
            var id = $"airplay:{deviceId}";
            if (!seen.Add(id)) continue;

            var addresses = s.Addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Select(a => a.ToString()).ToList();
            if (addresses.Count == 0)
                addresses = s.Addresses.Select(a => a.ToString()).ToList();

            result.Add(new CastingDeviceInfo
            {
                Id = id,
                Name = instance,
                Type = CastProtocolType.Airplay,
                Addresses = addresses,
                Port = s.Port,
                TxtRecords = txt,
            });
        }
        return result;
    }

    private static bool SupportsVideoV2(Dictionary<string, string> txt)
    {
        if (!txt.TryGetValue("features", out var features) || string.IsNullOrWhiteSpace(features))
        {
            if (!txt.TryGetValue("ft", out features) || string.IsNullOrWhiteSpace(features))
                return false;
        }
        try
        {
            var parts = features.Split(',');
            ulong low = Convert.ToUInt64(parts[0].Trim().Replace("0x", "").Replace("0X", ""), 16);
            ulong high = parts.Length > 1 ? Convert.ToUInt64(parts[1].Trim().Replace("0x", "").Replace("0X", ""), 16) : 0;
            bool videoV2 = (high & (1UL << 17)) != 0; // bit 49
            return videoV2;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _discoverer.Dispose(); } catch { }
        _cts.Dispose();
    }
}
