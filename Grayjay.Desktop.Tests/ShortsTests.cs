using System.Reflection;
using Grayjay.ClientServer.Pooling;
using Grayjay.Desktop.POC.Port.States;
using Grayjay.Engine;
using Grayjay.Engine.Models.Feed;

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
    public void FeedIsEmptyWithoutSupportAndThrowsWhenEveryPluginFails()
    {
        using (new EnabledPlugins(MixedOnlyChannelScript))
        {
            var pager = StatePlatform.GetShorts();
            Assert.AreEqual(0, pager.GetResults().Length);
            Assert.IsFalse(pager.HasMorePages());
        }

        using (new EnabledPlugins(FailingFeedScript, MixedOnlyChannelScript))
        {
            var error = Assert.ThrowsException<Grayjay.Engine.Exceptions.ScriptException>(() => StatePlatform.GetShorts());
            StringAssert.Contains(error.Message, "Shorts are down");
        }
    }
}
