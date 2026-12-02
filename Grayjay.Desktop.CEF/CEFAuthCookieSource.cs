using Grayjay.Engine;
using JustCef;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Grayjay.Desktop.CEF;

internal sealed class CEFAuthCookieSource(JustCefProcess process) : IPluginAuthCookieSource
{
    public bool ApplyCookies(PluginConfig config, SourceAuth login, SourceAuth updated,
        IReadOnlyList<PluginAuthCookie> changes, Func<bool> isCurrent)
    {
        var domains = config.GetPlatformAuthentication()?.CookieRefresh?.Keys.ToArray();
        var window = process.Windows.FirstOrDefault();
        if (window == null || domains == null || domains.Length == 0 || !isCurrent()) return false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var snapshot = window.ExecuteDevToolsMethodAsync("Network.getCookies",
                JsonSerializer.Serialize(new { urls = domains.Select(d => "https://" + d.TrimStart('.') + "/").ToArray() }), timeout.Token).GetAwaiter().GetResult();
            if (!snapshot.Success || !isCurrent()) return false;
            var (sets, deletes) = PrepareWrites(snapshot.Data, config, login, updated, changes);
            if (sets.Count != 0)
            {
                if (!isCurrent()) return false;
                var result = window.ExecuteDevToolsMethodAsync("Network.setCookies",
                    new JsonObject { ["cookies"] = sets }.ToJsonString(), timeout.Token).GetAwaiter().GetResult();
                if (!result.Success || !isCurrent()) return false;
            }
            foreach (var deletion in deletes)
            {
                if (!isCurrent()) return false;
                var result = window.ExecuteDevToolsMethodAsync("Network.deleteCookies", deletion.ToJsonString(), timeout.Token).GetAwaiter().GetResult();
                if (!result.Success) return false;
            }
            return isCurrent();
        }
        catch { return false; }
    }

    internal static (JsonArray Sets, List<JsonObject> Deletes) PrepareWrites(byte[] bytes, PluginConfig config,
        SourceAuth login, SourceAuth updated, IReadOnlyList<PluginAuthCookie> changes)
    {
        var sets = new JsonArray();
        var deletes = new List<JsonObject>();
        var rules = config.GetPlatformAuthentication()?.CookieRefresh;
        if (rules == null) return (sets, deletes);
        var browser = ParseCookies(bytes, rules.Keys.ToArray());
        if (browser == null) return (sets, deletes);
        using var data = JsonDocument.Parse(bytes);
        var root = data.RootElement;
        if (root.TryGetProperty("result", out var nested)) root = nested;
        var originals = root.GetProperty("cookies").EnumerateArray().ToArray();
        foreach (var (domain, rule) in rules)
        {
            if (!SameLogin(login, updated, domain, rule.IdentityCookies) || !SameLogin(login, browser, domain, rule.IdentityCookies)) continue;
            foreach (var change in changes.Where(c => c.Domain == domain && c.Path == "/" && rule.Cookies.Contains(c.Name)).GroupBy(c => c.Name).Select(g => g.Last()))
            {
                var previous = originals.Where(c => c.GetProperty("domain").GetString() == domain &&
                    c.GetProperty("path").GetString() == "/" && c.GetProperty("name").GetString() == change.Name &&
                    !c.TryGetProperty("partitionKey", out _) &&
                    !(c.TryGetProperty("partitionKeyOpaque", out var opaque) && opaque.GetBoolean())).ToArray();
                if (previous.Length > 1) continue;
                if (change.Value == null)
                {
                    if (updated.CookieMap[domain].ContainsKey(change.Name) || previous.Length != 1 ||
                        !Flag(previous[0], "httpOnly") || !Flag(previous[0], "secure")) continue;
                    deletes.Add(new JsonObject { ["name"] = change.Name, ["domain"] = domain, ["path"] = "/" });
                    continue;
                }
                if (!change.HttpOnly || !change.Secure ||
                    updated.CookieMap[domain].GetValueOrDefault(change.Name) != change.Value) continue;
                var cookie = new JsonObject { ["name"] = change.Name, ["value"] = change.Value,
                    ["path"] = "/", ["secure"] = true, ["httpOnly"] = true };
                if (domain.StartsWith('.')) cookie["domain"] = domain;
                else cookie["url"] = "https://" + domain + "/";
                if (change.ExpiresUnixSeconds is { } expires) cookie["expires"] = expires;
                if (change.SameSite is "None" or "Lax" or "Strict") cookie["sameSite"] = change.SameSite;
                sets.Add(cookie);
            }
        }
        return (sets, deletes);
    }

    private static bool Flag(JsonElement cookie, string name) => cookie.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    private static bool SameLogin(SourceAuth login, SourceAuth other, string domain, IReadOnlyList<string> identities)
        => identities.Count != 0 && login.CookieMap?.TryGetValue(domain, out var original) == true &&
            other.CookieMap?.TryGetValue(domain, out var current) == true && identities.All(name =>
                original.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value) && current.GetValueOrDefault(name) == value);

    public SourceAuth? ReadCookies(IReadOnlyCollection<string> domains)
    {
        var window = process.Windows.FirstOrDefault();
        if (window == null) return null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var result = window.ExecuteDevToolsMethodAsync("Network.getCookies",
            JsonSerializer.Serialize(new { urls = domains.Select(d => "https://" + d.TrimStart('.') + "/").ToArray() }), timeout.Token).GetAwaiter().GetResult();
        if (!result.Success) return null;
        return ParseCookies(result.Data, domains);
    }

    internal static SourceAuth? ParseCookies(byte[] bytes, IReadOnlyCollection<string> domains)
    {
        if (bytes.Length > 1024 * 1024) return null;
        using var data = JsonDocument.Parse(bytes);
        var root = data.RootElement;
        if (root.TryGetProperty("result", out var nested)) root = nested;
        if (!root.TryGetProperty("cookies", out var cookies)) return null;
        var map = new Dictionary<string, Dictionary<string, string>>();
        var ambiguous = new HashSet<string>();
        foreach (var cookie in cookies.EnumerateArray())
        {
            var domain = cookie.GetProperty("domain").GetString()!;
            if (!domains.Contains(domain) || cookie.GetProperty("path").GetString() != "/" ||
                cookie.TryGetProperty("partitionKey", out _) ||
                (cookie.TryGetProperty("partitionKeyOpaque", out var opaque) && opaque.GetBoolean()) ||
                (cookie.TryGetProperty("expires", out var expiry) && expiry.GetDouble() > 0 &&
                    expiry.GetDouble() <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())) continue;
            if (!map.TryGetValue(domain, out var values)) map[domain] = values = new();
            if (!values.TryAdd(cookie.GetProperty("name").GetString()!, cookie.GetProperty("value").GetString()!)) ambiguous.Add(domain);
        }
        foreach (var domain in ambiguous) map.Remove(domain);
        return new SourceAuth { CookieMap = map, Headers = new() };
    }
}
