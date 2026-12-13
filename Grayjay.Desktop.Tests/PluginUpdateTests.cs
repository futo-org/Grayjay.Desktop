using System.Text.Json;
using Grayjay.Engine;
using Grayjay.Engine.Setting;

namespace Grayjay.Desktop.Tests;

[TestClass]
public class PluginUpdateTests
{
    private const string OldScript = "source.enable = function() {};";
    private const string NewScript = "source.enable = function() { return 2; };";
    private static readonly SignatureProvider.KeyPair Key = SignatureProvider.GenerateKeyPair();

    private static PluginConfig Config(int version, string script) => new()
    {
        ID = "update-test", Version = version,
        AllowUrls = new() { "example.com" }, Packages = new() { "Http" },
        PackagesOptional = new() { "DOMParser" },
        ScriptPublicKey = Key.PublicKey, ScriptSignature = SignatureProvider.Sign(script, Key.PrivateKey)
    };

    [TestMethod]
    public void SignedUpdateWithTheSamePermissionsCanBeInstalledAutomatically()
    {
        Assert.IsTrue(Config(1, OldScript).IsLowRiskUpdate(OldScript, Config(2, NewScript), NewScript));
    }

    [TestMethod]
    public void AnUpdateCanRemovePermissionsWithoutRequiringReview()
    {
        var old = Config(1, OldScript);
        old.AllowAllHttpHeaderAccess = true;
        old.DeveloperSubmitUrl = "https://example.com/submit";
        var update = Config(2, NewScript);
        update.AllowUrls.Clear();
        update.Packages.Clear();
        update.PackagesOptional.Clear();
        Assert.IsTrue(old.IsLowRiskUpdate(OldScript, update, NewScript));
    }

    [DataTestMethod]
    [DataRow("headers")]
    [DataRow("domain")]
    [DataRow("package")]
    [DataRow("optional package")]
    [DataRow("submit endpoint")]
    [DataRow("plugin ID")]
    [DataRow("author key")]
    [DataRow("old script")]
    [DataRow("new script")]
    [DataRow("unsigned old")]
    [DataRow("unsigned new")]
    [DataRow("malformed signature")]
    [DataRow("malformed key")]
    [DataRow("same version")]
    [DataRow("downgrade")]
    public void UpdatesRequiringReviewAreNeverInstalledAutomatically(string change)
    {
        var old = Config(1, OldScript);
        var update = Config(2, NewScript);
        var oldScript = OldScript;
        var newScript = NewScript;
        switch (change)
        {
            case "headers": update.AllowAllHttpHeaderAccess = true; break;
            case "domain": update.AllowUrls.Add("other.example"); break;
            case "package": update.Packages.Add("Browser"); break;
            case "optional package": update.PackagesOptional.Add("Browser"); break;
            case "submit endpoint": update.DeveloperSubmitUrl = "https://example.com/submit"; break;
            case "plugin ID": update.ID = "different"; break;
            case "author key": update.ScriptPublicKey = SignatureProvider.GenerateKeyPair().PublicKey; break;
            case "old script": oldScript += "tampered"; break;
            case "new script": newScript += "tampered"; break;
            case "unsigned old": old.ScriptSignature = ""; break;
            case "unsigned new": update.ScriptSignature = ""; break;
            case "malformed signature": update.ScriptSignature = "invalid base64!"; break;
            case "malformed key": old.ScriptPublicKey = update.ScriptPublicKey = "invalid key!"; break;
            case "same version": update.Version = old.Version; break;
            case "downgrade": update.Version = 0; break;
        }
        Assert.IsFalse(old.IsLowRiskUpdate(oldScript, update, newScript), change);
    }

    [TestMethod]
    public void ExistingPluginSettingsEnableAutomaticUpdatesByDefault()
    {
        var settings = JsonSerializer.Deserialize<PluginAppSettings>("{\"CheckForUpdate\":true}")!;
        Assert.IsTrue(settings.AutomaticUpdate);
        Assert.IsTrue(settings.GetSettingsObject().Fields.Any(field => field.Property == "automaticUpdate"));
    }

    [TestMethod]
    public void PluginUpdateOptOutSurvivesSavingSettings()
    {
        var settings = new PluginAppSettings { CheckForUpdate = false, AutomaticUpdate = false };
        var saved = JsonSerializer.Deserialize<PluginAppSettings>(JsonSerializer.Serialize(settings))!;
        Assert.IsFalse(saved.CheckForUpdate);
        Assert.IsFalse(saved.AutomaticUpdate);
    }
}
