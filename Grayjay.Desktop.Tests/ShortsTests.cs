using System.Reflection;
using Grayjay.ClientServer.Pagers;
using Grayjay.ClientServer.Pooling;
using Grayjay.Desktop.POC.Port.States;
using Grayjay.Engine;
using Grayjay.Engine.Models.Feed;
using Grayjay.Engine.Pagers;

namespace Grayjay.Desktop.Tests;

[TestClass]
public class ShortsTests
{
    private const string VideoScript = """
        source.enable = () => {};
        function short(url) {
            return new PlatformVideo({
                id: new PlatformID("ShortsTest", url, plugin.config.id),
                name: url,
                thumbnails: new Thumbnails([]),
                author: new PlatformAuthorLink(new PlatformID("ShortsTest", "channel", plugin.config.id), "Channel", "https://example.com/channel", ""),
                datetime: 1766275200,
                url: url,
                duration: 30,
                viewCount: 1,
                isLive: false
            });
        }
        """;

    // Reports Shorts the way the YouTube plugin does: only when the app defines the type.
    private const string ChannelScript = VideoScript + """
        source.isChannelUrl = url => url.startsWith("https://example.com/" + plugin.config.id);
        source.getChannelCapabilities = () => new ResultCapabilities(Type.Feed.Shorts ? [Type.Feed.Videos, Type.Feed.Shorts] : [Type.Feed.Videos], [], []);
        source.getChannelContents = (url, type, order) => new VideoPager([short(url + "/" + type + "/" + order)], false);
        """;

    private const string MixedOnlyChannelScript = VideoScript + """
        source.isChannelUrl = url => url.startsWith("https://example.com/" + plugin.config.id);
        source.getChannelCapabilities = () => new ResultCapabilities([Type.Feed.Mixed], [], []);
        """;

    private const string FeedScript = VideoScript + """
        class ShortsPager extends VideoPager {
            constructor(page) {
                super([short("https://example.com/short/" + page)], page < 3, { page });
            }
            nextPage() {
                return new ShortsPager(this.context.page + 1);
            }
        }
        source.getShorts = () => new ShortsPager(1);
        """;

    private const string FailingFeedScript = VideoScript + """
        source.getShorts = () => { throw new ScriptException("Shorts are down"); };
        """;

    // The enabled clients are swapped, so the plugins installed on this machine stay out of the test.
    private sealed class EnabledPlugins : IDisposable
    {
        private readonly List<GrayjayPlugin> _enabledClients = (List<GrayjayPlugin>)typeof(StatePlatform)
            .GetField("_enabledClients", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        private readonly object _clientsLock = typeof(StatePlatform)
            .GetField("_clientsLock", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        private readonly List<GrayjayPlugin> _previous;

        public GrayjayPlugin[] Plugins { get; }

        public EnabledPlugins(params string[] scripts)
        {
            Plugins = scripts.Select(CreatePlugin).ToArray();
            lock (_clientsLock)
            {
                _previous = _enabledClients.ToList();
                _enabledClients.Clear();
                _enabledClients.AddRange(Plugins);
            }
        }

        public void Dispose()
        {
            lock (_clientsLock)
            {
                _enabledClients.Clear();
                _enabledClients.AddRange(_previous);
            }
            foreach (var plugin in Plugins)
            {
                plugin.Disable();
                plugin.Dispose();
            }
        }
    }

    private static void SetSetting(GrayjayPlugin plugin, string name, bool value)
        => plugin.Descriptor.Settings[name] = value.ToString();

    [TestMethod]
    [Timeout(30000)]
    public void SettingIsOnUnlessThePluginOrUserTurnsItOff()
    {
        using var plugin = CreatePlugin(FeedScript);
        Assert.IsTrue(StatePlatform.HasShortsFeed(plugin), "plugin without the setting");

        plugin.Config.Settings.Add(new PluginSetting { Variable = StatePlatform.SETTING_SHORTS_FEED, Type = "Boolean", Default = "false" });
        Assert.IsFalse(StatePlatform.HasShortsFeed(plugin), "default");
        SetSetting(plugin, StatePlatform.SETTING_SHORTS_FEED, true);
        Assert.IsTrue(StatePlatform.HasShortsFeed(plugin), "chosen");
        plugin.Disable();
    }

    [TestMethod]
    [Timeout(30000)]
    public void FeedSkipsPluginsThatAreTurnedOffOrReturnTheirHome()
    {
        const string homeScript = VideoScript + """
            source.getHome = () => new VideoPager([short("https://example.com/home")], false);
            source.getShorts = source.getHome;
            """;
        using var enabled = new EnabledPlugins(homeScript, FeedScript);
        Assert.AreEqual("https://example.com/short/1", StatePlatform.GetShorts().GetResults().Single().Url);

        SetSetting(enabled.Plugins[1], StatePlatform.SETTING_SHORTS_FEED, false);
        Assert.IsFalse(enabled.Plugins.Any(StatePlatform.HasShortsFeed));
        Assert.AreEqual(0, StatePlatform.GetShorts().GetResults().Length);
    }

    [TestMethod]
    [Timeout(30000)]
    public void FeedStartsWithTheReadyPagersAndAddsTheOthersLater()
    {
        static AdhocPager<string> Pager(string name) => new(page => page <= 3 ? [name + (page + 1)] : [], [name + 1]);
        var slow = new TaskCompletionSource<IPager<string>?>();
        var pager = new ReadyDistributionPager<string>([
            slow.Task,
            Task.FromResult<IPager<string>?>(Pager("a")),
            Task.FromException<IPager<string>?>(new InvalidOperationException("Down")),
            Task.FromResult<IPager<string>?>(null),
            Task.FromResult<IPager<string>?>(Pager("b"))]);

        List<string> Take(int count) => Enumerable.Range(0, count).Select(_ =>
        {
            var item = pager.GetResults().Single();
            pager.NextPage();
            return item;
        }).ToList();
        CollectionAssert.AreEqual(new[] { "a1", "b1", "a2" }, Take(3));
        slow.SetResult(Pager("slow"));
        CollectionAssert.AreEqual(new[] { "b2", "slow1", "a3", "b3", "slow2" }, Take(5));
    }

    [TestMethod]
    [Timeout(30000)]
    public void FeedEndsWithTheLastItem()
    {
        using var enabled = new EnabledPlugins(FeedScript);
        var pager = StatePlatform.GetShorts();
        for (int page = 1; page < 3; page++)
        {
            Assert.IsTrue(pager.HasMorePages(), "page " + page);
            pager.NextPage();
        }
        Assert.AreEqual("https://example.com/short/3", pager.GetResults().Single().Url);
        Assert.IsFalse(pager.HasMorePages());
    }

    [TestMethod]
    [Timeout(30000)]
    public void FeedRetriesAPageThatFailed()
    {
        var pager = new ReadyDistributionPager<string>([Task.FromResult<IPager<string>?>(new FailingPager(2))]);
        pager.NextPage();
        Assert.AreEqual("next", pager.GetResults().Single());

        pager = new ReadyDistributionPager<string>([Task.FromResult<IPager<string>?>(new FailingPager(int.MaxValue))]);
        pager.NextPage();
        Assert.AreEqual(0, pager.GetResults().Length);
        Assert.IsFalse(pager.HasMorePages());
    }

    private sealed class FailingPager(int failures) : IPager<string>
    {
        private string _item = "first";
        public string ID { get; set; } = "";
        public string[] GetResults() => [_item];
        public bool HasMorePages() => true;
        public void NextPage()
        {
            if (failures-- > 0)
                throw new InvalidOperationException("Down");
            _item = "next";
        }
    }

    private static GrayjayPlugin CreatePlugin(string script)
    {
        var plugin = new GrayjayPlugin(new PluginConfig { ID = Guid.NewGuid().ToString(), Name = "Shorts test" }, script);
        typeof(StatePlatform).GetMethod("InitializeClient", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [plugin]);
        return plugin;
    }

    private static string ChannelUrl(GrayjayPlugin plugin) => "https://example.com/" + plugin.Config.ID;

    [TestMethod]
    [Timeout(30000)]
    public void MainAndPooledClientsReportShorts()
    {
        using var plugin = CreatePlugin(ChannelScript);
        var pooled = new PlatformClientPool(plugin).GetClient(1);

        Assert.AreNotSame(plugin, pooled);
        Assert.IsTrue(plugin.GetChannelCapabilities().HasType(StatePlatform.TYPE_SHORTS), "main client");
        Assert.IsTrue(pooled.GetChannelCapabilities().HasType(StatePlatform.TYPE_SHORTS), "pooled client");
        plugin.Disable();
    }

    [TestMethod]
    [Timeout(30000)]
    public void ChannelShortsAreRequestedFromThePlugin()
    {
        using var enabled = new EnabledPlugins(ChannelScript, MixedOnlyChannelScript);
        var url = ChannelUrl(enabled.Plugins[0]);

        Assert.IsTrue(StatePlatform.CanGetChannelShorts(url));
        Assert.IsFalse(StatePlatform.CanGetChannelShorts(ChannelUrl(enabled.Plugins[1])), "plugin without Shorts");
        Assert.IsFalse(StatePlatform.CanGetChannelShorts("https://example.com/unknown"), "no plugin");

        PlatformContent content = StatePlatform.GetChannelShorts(url).GetResults().Single();
        Assert.AreEqual(url + "/SHORTS/CHRONOLOGICAL", content.Url);
        Assert.AreEqual(enabled.Plugins[0].Config.ID, content.ID.PluginID);
    }

    [TestMethod]
    [Timeout(30000)]
    public void FeedSkipsPluginsWithoutShortsAndSurvivesAFailingOne()
    {
        using var enabled = new EnabledPlugins(FailingFeedScript, MixedOnlyChannelScript, FeedScript);

        var pager = StatePlatform.GetShorts();
        var items = pager.GetResults().ToList();
        while (pager.HasMorePages())
        {
            pager.NextPage();
            items.AddRange(pager.GetResults());
        }

        CollectionAssert.AreEqual(Enumerable.Range(1, 3).Select(page => "https://example.com/short/" + page).ToList(), items.Select(item => item.Url).ToList());
        Assert.IsTrue(items.All(item => item.ID.PluginID == enabled.Plugins[2].Config.ID));
    }

    [TestMethod]
    [Timeout(30000)]
    public void RelatedShortsComeOnlyFromThePluginOfTheShort()
    {
        const string script = VideoScript + """
            source.isContentDetailsUrl = url => url.startsWith("https://example.com/" + plugin.config.id);
            source.getShorts = url => new VideoPager([short((url ?? "feed") + "/related")], false);
            """;
        using var enabled = new EnabledPlugins(script, script);
        var url = ChannelUrl(enabled.Plugins[1]) + "/it's a \"short\"";

        Assert.AreEqual(url + "/related", StatePlatform.GetShorts(url).GetResults().Single().Url);
        Assert.AreEqual("feed/related", StatePlatform.GetShorts().GetResults().First().Url);
    }

    [TestMethod]
    [Timeout(30000)]
    public void OnlyVideosThePluginMarksAsShortsGetTheMetadata()
    {
        using var enabled = new EnabledPlugins(VideoScript + """
            source.isChannelUrl = url => true;
            source.getPeekChannelTypes = () => [Type.Feed.Videos];
            source.peekChannelContents = (url, type) => [true, false, undefined].map(isShort => new PlatformVideo({ ...short(url), isShort }));
            """);

        var videos = StatePlatform.PeekChannelContents(enabled.Plugins[0], "https://example.com/channel", "VIDEOS")
            .Cast<PlatformVideo>().Select(StatePlatform.AddShortMetadata).ToList();

        CollectionAssert.AreEqual(new[] { true, false, false }, videos.Select(x => x.Metadata.ContainsKey("isShort")).ToList());
        Assert.IsFalse(StatePlatform.AddShortMetadata(new PlatformVideo()).Metadata.ContainsKey("isShort"), "video that didn't come from a plugin");

        // Loaded feeds outlive the plugin when it's updated or disabled.
        enabled.Plugins[0].Disable();
        CollectionAssert.AreEqual(new[] { true, false, false }, videos.Select(x => StatePlatform.AddShortMetadata(x).Metadata.ContainsKey("isShort")).ToList());
    }

    [TestMethod]
    [Timeout(30000)]
    [DataRow("this", DisplayName = "pager that returns itself")]
    [DataRow("new AuthorlessPager(this.page)", DisplayName = "pager that returns a new one")]
    public void FeedItemsCanLackAnAuthor(string next)
    {
        using var enabled = new EnabledPlugins(VideoScript + $$"""
            class AuthorlessPager extends VideoPager {
                constructor(page) {
                    super([], false, {});
                    this.load(page);
                }
                load(page) {
                    const video = short("https://example.com/short/" + page);
                    video.author = undefined;
                    this.page = page;
                    this.results = [video];
                    this.hasMore = page < 3;
                }
                nextPage() {
                    this.load(this.page + 1);
                    return {{next}};
                }
            }
            source.getShorts = () => new AuthorlessPager(1);
            """);

        var pager = StatePlatform.GetShorts();
        var items = pager.GetResults().ToList();
        while (pager.HasMorePages())
        {
            pager.NextPage();
            items.AddRange(pager.GetResults());
        }

        CollectionAssert.AreEqual(Enumerable.Range(1, 3).Select(page => "https://example.com/short/" + page).ToList(), items.Select(item => item.Url).ToList());
        Assert.IsTrue(items.All(item => item.Author == null));
    }

    [TestMethod]
    [Timeout(30000)]
    [DataRow(MixedOnlyChannelScript, DisplayName = "plugin without Shorts")]
    [DataRow("source.enable = () => {}; source.getShorts = () => null;", DisplayName = "null")]
    [DataRow("source.enable = () => {}; source.getShorts = () => {};", DisplayName = "undefined")]
    public void FeedIsEmptyWithoutSupportAndThrowsWhenEveryPluginFails(string emptyScript)
    {
        using (new EnabledPlugins(emptyScript))
        {
            var pager = StatePlatform.GetShorts();
            Assert.AreEqual(0, pager.GetResults().Length);
            Assert.IsFalse(pager.HasMorePages());
        }

        using (new EnabledPlugins(FailingFeedScript, emptyScript))
        {
            var error = Assert.ThrowsException<Grayjay.Engine.Exceptions.ScriptException>(() => StatePlatform.GetShorts());
            StringAssert.Contains(error.Message, "Shorts are down");
        }
    }
}
