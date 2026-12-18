using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Grayjay.ClientServer.Casting.AirPlay;

/// <summary>RFC 2617 HTTP Digest authentication (no qop), as required by password-protected AirPlay receivers.</summary>
internal sealed class AirPlayDigestAuth
{
    private const string Username = "AirPlay";
    private static readonly Regex ParameterRegex = new(@"(\w+)\s*=\s*""([^""]*)""", RegexOptions.Compiled);

    private readonly string _realm;
    private readonly string _nonce;
    private readonly string _password;

    private AirPlayDigestAuth(string realm, string nonce, string password)
    {
        _realm = realm;
        _nonce = nonce;
        _password = password;
    }

    public static AirPlayDigestAuth? TryParse(string? header, string password)
    {
        if (string.IsNullOrWhiteSpace(header) || !header.TrimStart().StartsWith("Digest ", StringComparison.OrdinalIgnoreCase))
            return null;
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in ParameterRegex.Matches(header))
            parameters[match.Groups[1].Value] = match.Groups[2].Value;
        if (!parameters.TryGetValue("realm", out var realm) || !parameters.TryGetValue("nonce", out var nonce))
            return null;
        return new AirPlayDigestAuth(realm, nonce, password);
    }

    public string Authorization(string method, string uri)
    {
        var ha1 = Md5Hex($"{Username}:{_realm}:{_password}");
        var ha2 = Md5Hex($"{method}:{uri}");
        var response = Md5Hex($"{ha1}:{_nonce}:{ha2}");
        return $"Digest username=\"{Username}\", realm=\"{_realm}\", nonce=\"{_nonce}\", uri=\"{uri}\", response=\"{response}\"";
    }

    private static string Md5Hex(string value)
        => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
