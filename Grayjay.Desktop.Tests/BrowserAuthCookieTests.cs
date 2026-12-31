using System.Text.Json;
using Grayjay.Desktop.CEF;
using Grayjay.Engine;

namespace Grayjay.Desktop.Tests;

[TestClass]
public class BrowserAuthCookieTests
{
    private const string Domain = ".example.com";
    private static PluginConfig Config() => new() { Authentication = new() { CookieRefresh = new()
    {
        [Domain] = new() { IdentityCookies = new() { "SID" }, Cookies = new() { "session", "deleted" } }
    } } };
    private static SourceAuth Auth(string session) => new() { Headers = new(), CookieMap = new()
    {
        [Domain] = new() { ["SID"] = "identity", ["session"] = session }
    } };
    private static object Cookie(string name, string value, string domain = Domain, string path = "/",
        bool secure = true, bool httpOnly = true, double expires = -1) => new { name, value, domain, path, secure, httpOnly, expires };
    private static byte[] Snapshot(params object[] cookies) => JsonSerializer.SerializeToUtf8Bytes(new { cookies });
    private static PluginAuthCookie Change() => new(Domain, "session", "new", Secure: true, HttpOnly: true,
        ExpiresUnixSeconds: 2_000_000_000, SameSite: "None");

    [TestMethod]
    public void ReadRequiresExactUnpartitionedUnambiguousScope()
    {
        var bytes = Snapshot(Cookie("SID", "identity", secure: false), Cookie("session", "root"),
            Cookie("session", "narrow", path: "/account"), Cookie("host", "private", domain: "accounts.example.com"),
            Cookie("expired", "private", expires: 1),
            new { domain = Domain, path = "/", name = "partitioned", value = "private", partitionKey = new { topLevelSite = "https://other.example" } },
            new { domain = Domain, path = "/", name = "opaque", value = "private", partitionKeyOpaque = true });
        var result = CEFAuthCookieSource.ParseCookies(bytes, new[] { Domain })!;
        Assert.AreEqual(2, result.CookieMap[Domain].Count);
        Assert.AreEqual("identity", result.CookieMap[Domain]["SID"]);
        var ambiguous = CEFAuthCookieSource.ParseCookies(Snapshot(Cookie("SID", "identity"), Cookie("session", "one"), Cookie("session", "two")), new[] { Domain })!;
        Assert.IsFalse(ambiguous.CookieMap.ContainsKey(Domain));
    }

    [TestMethod]
    public void PublishPreservesPrivateCookieAttributes()
    {
        var writes = CEFAuthCookieSource.PrepareWrites(Snapshot(Cookie("SID", "identity")), Config(), Auth("old"), Auth("new"), new[] { Change() });
        Assert.AreEqual(1, writes.Sets.Count);
        var cookie = writes.Sets[0]!;
        Assert.IsTrue(cookie["secure"]!.GetValue<bool>());
        Assert.IsTrue(cookie["httpOnly"]!.GetValue<bool>());
        Assert.AreEqual(2_000_000_000d, cookie["expires"]!.GetValue<double>());
        Assert.AreEqual("None", cookie["sameSite"]!.GetValue<string>());
        Assert.AreEqual(Domain, cookie["domain"]!.GetValue<string>());
        Assert.AreEqual("/", cookie["path"]!.GetValue<string>());
    }

    [TestMethod]
    public void SignedOutDifferentOrAmbiguousBrowserReceivesNothing()
    {
        foreach (var bytes in new[] { Snapshot(), Snapshot(Cookie("SID", "")), Snapshot(Cookie("SID", "other")),
            Snapshot(Cookie("SID", "identity"), Cookie("SID", "other")) })
        {
            var writes = CEFAuthCookieSource.PrepareWrites(bytes, Config(), Auth("old"), Auth("new"), new[] { Change() });
            Assert.AreEqual(0, writes.Sets.Count + writes.Deletes.Count);
        }
    }

    [TestMethod]
    public void PublicationRequiresApprovedCommittedSecureHttpOnlyValue()
    {
        foreach (var change in new[] { Change() with { Secure = false }, Change() with { HttpOnly = false },
            Change() with { Value = "uncommitted" }, Change() with { Domain = "accounts.example.com" },
            Change() with { Path = "/account" }, Change() with { Name = "SID" }, Change() with { Name = "unapproved" } })
        {
            var writes = CEFAuthCookieSource.PrepareWrites(Snapshot(Cookie("SID", "identity")), Config(), Auth("old"), Auth("new"), new[] { change });
            Assert.AreEqual(0, writes.Sets.Count + writes.Deletes.Count);
        }
    }

    [TestMethod]
    public void PublicationRejectsChangedCommittedIdentity()
    {
        var updated = Auth("new");
        updated.CookieMap[Domain]["SID"] = "other";
        var writes = CEFAuthCookieSource.PrepareWrites(Snapshot(Cookie("SID", "identity")), Config(), Auth("old"), updated, new[] { Change() });
        Assert.AreEqual(0, writes.Sets.Count + writes.Deletes.Count);
    }

    [TestMethod]
    public void DeletionRequiresCommittedAbsenceAndExistingPrivateCookie()
    {
        var deletion = new PluginAuthCookie(Domain, "deleted", null);
        var valid = Snapshot(Cookie("SID", "identity"), Cookie("deleted", "old"));
        Assert.AreEqual(1, CEFAuthCookieSource.PrepareWrites(valid, Config(), Auth("old"), Auth("new"), new[] { deletion }).Deletes.Count);
        foreach (var bytes in new[] { Snapshot(Cookie("SID", "identity")),
            Snapshot(Cookie("SID", "identity"), Cookie("deleted", "old", secure: false)),
            Snapshot(Cookie("SID", "identity"), Cookie("deleted", "old", httpOnly: false)),
            Snapshot(Cookie("SID", "identity"), Cookie("deleted", "old", path: "/account")) })
            Assert.AreEqual(0, CEFAuthCookieSource.PrepareWrites(bytes, Config(), Auth("old"), Auth("new"), new[] { deletion }).Deletes.Count);
        var retained = Auth("new");
        retained.CookieMap[Domain]["deleted"] = "retained";
        Assert.AreEqual(0, CEFAuthCookieSource.PrepareWrites(valid, Config(), Auth("old"), retained, new[] { deletion }).Deletes.Count);
    }
    [TestMethod]
    public void HostOnlyPublicationOmitsDomainAttributeForHostPrefixedCredentials()
    {
        const string host = "accounts.example.com";
        var config = new PluginConfig { Authentication = new() { CookieRefresh = new() { [host] = new() { IdentityCookies = new() { "identity" }, Cookies = new() { "__Host-GAPS" } } } } };
        var login = new SourceAuth { Headers = new(), CookieMap = new() { [host] = new() { ["identity"] = "account" } } };
        var updated = new SourceAuth { Headers = new(), CookieMap = new() { [host] = new() { ["identity"] = "account", ["__Host-GAPS"] = "private-proof" } } };
        var writes = CEFAuthCookieSource.PrepareWrites(Snapshot(Cookie("identity", "account", domain: host)), config, login, updated,
            new[] { new PluginAuthCookie(host, "__Host-GAPS", "private-proof", Secure: true, HttpOnly: true) });
        Assert.AreEqual(1, writes.Sets.Count);
        Assert.AreEqual("https://accounts.example.com/", writes.Sets[0]!["url"]!.GetValue<string>());
        Assert.IsNull(writes.Sets[0]!["domain"]);
    }

}
