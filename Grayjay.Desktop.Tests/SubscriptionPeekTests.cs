using System.Reflection;
using Grayjay.ClientServer.Constants;
using Grayjay.ClientServer.Database;
using Grayjay.ClientServer.Database.Indexes;
using Grayjay.ClientServer.Settings;
using Grayjay.ClientServer.States;
using Grayjay.ClientServer.Subscriptions;
using Grayjay.ClientServer.Subscriptions.Algorithms;
using Grayjay.ClientServer.Threading;
using Grayjay.Desktop.POC.Port.States;
using Grayjay.Engine;
using Grayjay.Engine.Models.Capabilities;
using Grayjay.Engine.Models.Feed;
using Grayjay.Engine.Pagers;
using static Grayjay.ClientServer.Subscriptions.Algorithms.SubscriptionsTaskFetchAlgorithm;

namespace Grayjay.Desktop.Tests;

[TestClass]
public class SubscriptionPeekTests
{
    private const string Script = """
        const CHANNEL_REGEX = /^https:\/\/example\.com\/([a-z0-9]+)\/channel\/(\d+)$/;
        source.enable = () => {};
        source.isChannelUrl = url => CHANNEL_REGEX.test(url);
        function channelId(index) {
            return new PlatformID("FeedTest", "ch" + index, plugin.config.id);
        }
        source.getChannel = url => {
            const index = url.match(CHANNEL_REGEX)[2];
            return new PlatformChannel({ id: channelId(index), name: "Channel " + index, thumbnail: "", banner: "", subscribers: 1, description: "", url: url, links: {} });
        };
        source.getChannelCapabilities = () => new ResultCapabilities([Type.Feed.Mixed], [Type.Order.Chronological], []);
        function channelVideos(url, count, kind) {
            const match = url.match(CHANNEL_REGEX);
            const index = parseInt(match[2]);
            const videos = [];
            for (let videoIndex = 0; videoIndex < count; videoIndex++) {
                videos.push(new PlatformVideo({
                    id: new PlatformID("FeedTest", index + "-" + kind + videoIndex, plugin.config.id),
                    name: "Channel " + index + " " + kind + "video " + videoIndex,
                    thumbnails: new Thumbnails([]),
                    author: new PlatformAuthorLink(channelId(index), "Channel " + index, url, ""),
                    datetime: 1766275200 - videoIndex * 86400 - index * 3600,
                    url: "https://example.com/" + match[1] + "/" + kind + "video/" + index + "-" + videoIndex,
                    duration: 60,
                    viewCount: 1,
                    isLive: false
                }));
            }
            return videos;
        }
        source.getChannelContents = url => new VideoPager(channelVideos(url, 30, ""), false);
        source.peekChannelContents = (url, type) => channelVideos(url, 3, "peek");
        source.getPeekChannelTypes = () => [Type.Feed.Mixed];
        """;

    private sealed class FixedTasksAlgorithm(List<SubscriptionTask> tasks, ManagedThreadPool? pool)
        : SubscriptionsTaskFetchAlgorithm(false, true, pool!, null!)
    {
        public override List<SubscriptionTask> GetSubscriptionTasks(Dictionary<Subscription, List<string>> subs) => tasks.ToList();
    }

    private static ManagedThreadPool? _pool;

    // Desktop passes a thread pool, which takes a separate code path from the poolless one
    private static SubscriptionFetchAlgorithm.Result RunFeed(List<SubscriptionTask> tasks, bool pooled)
    {
        var pool = pooled ? _pool ??= new ManagedThreadPool(6, "PeekTest") : null;
        return new FixedTasksAlgorithm(tasks, pool).GetSubscriptions(new Dictionary<Subscription, List<string>>());
    }

    private sealed class Feed : IDisposable
    {
        public string Run { get; } = Guid.NewGuid().ToString("N");
        public GrayjayPlugin Plugin { get; }

        public Feed(int subscriptionRateLimit = 0)
        {
            Plugin = new GrayjayPlugin(new PluginConfig { ID = Guid.NewGuid().ToString(), Name = "Peek test", SubscriptionRateLimit = subscriptionRateLimit }, Script);
            Plugin.Initialize();
        }

        public string ChannelUrl(int index) => $"https://example.com/{Run}/channel/{index}";

        public Subscription Subscription(int index) => new Subscription(Plugin.GetChannel(ChannelUrl(index)));

        public SubscriptionTask Task(int index, bool fromCache = false)
            => new SubscriptionTask(Plugin, Subscription(index), ChannelUrl(index), ResultCapabilities.TYPE_MIXED, fromCache);

        public SubscriptionTask PeekTask(int index)
        {
            var task = Task(index, fromCache: true);
            task.FromPeek = true;
            return task;
        }

        public Dictionary<string, int> CountByChannel(IEnumerable<PlatformContent> items)
            => items.GroupBy(item => item.Author.Url).ToDictionary(group => group.Key, group => group.Count());

        public void Dispose() => Plugin.Dispose();
    }

    // XDG_DATA_HOME=~/.local/share would also satisfy a prefix check, so the data directory must sit under the temp directory.
    // The existence check comes first because reading Directories.Base creates the fallback profile directory.
    private static bool IsDataDirectoryIsolated()
    {
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(dataHome))
        {
            return false;
        }
        var fullDataHome = Path.GetFullPath(dataHome);
        if (!fullDataHome.StartsWith(Path.GetFullPath(Path.GetTempPath())) || !Directory.Exists(fullDataHome))
        {
            return false;
        }
        return Path.GetFullPath(Directories.Base) == Path.Combine(fullDataHome, "Grayjay");
    }

    [ClassInitialize]
    public static void OpenDatabase(TestContext context)
    {
        if (!IsDataDirectoryIsolated())
        {
            return;
        }
        // StateCache binds to StateApp.Connection on first use and cannot be rebound, so this connection stays for the rest of the run
        if (StateApp.Connection == null)
        {
            var connection = new DatabaseConnection();
            connection.EnsureTable<DBSubscriptionCacheIndex>(DBSubscriptionCacheIndex.TABLE_NAME);
            typeof(StateApp).GetProperty(nameof(StateApp.Connection))!.SetValue(null, connection);
        }
    }

    private static void RequireIsolatedDataDirectory()
    {
        // The algorithm writes the subscription cache and subscription files into the app data directory
        if (!IsDataDirectoryIsolated())
        {
            Assert.Inconclusive("Run with XDG_DATA_HOME set to a new directory under the temp directory so the app data directory is isolated.");
        }
    }

    private static List<PlatformContent> ReadWholeFeed(IPager<PlatformContent> pager)
    {
        var items = new List<PlatformContent>(pager.GetResults());
        for (int page = 0; page < 200 && pager.HasMorePages(); page++)
        {
            pager.NextPage();
            items.AddRange(pager.GetResults());
        }
        Assert.IsFalse(pager.HasMorePages(), "the feed did not finish paging");
        return items;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(60000)]
    public void PeekedChannelShowsThePeekedItems(bool pooled)
    {
        RequireIsolatedDataDirectory();
        using var feed = new Feed();
        var peekTask = feed.PeekTask(4);
        var tasks = new List<SubscriptionTask> { feed.Task(1), peekTask };

        var result = RunFeed(tasks, pooled);
        var items = ReadWholeFeed(result.Pager);

        Assert.AreEqual(3, items.Count(item => item.Url.Contains($"{feed.Run}/peekvideo/4-")), "peeked items for channel 4");
        Assert.AreNotEqual(DateTime.MinValue, peekTask.Sub.LastPeekVideo);
        Assert.AreEqual(30, feed.CountByChannel(items).GetValueOrDefault(feed.ChannelUrl(1)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PeekTasksFollowThePeekSetting(bool peekEnabled)
    {
        RequireIsolatedDataDirectory();
        using var feed = new Feed(subscriptionRateLimit: 1);
        var enabledClients = (List<GrayjayPlugin>)typeof(StatePlatform).GetField("_enabledClients", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var settings = GrayjaySettings.Instance.Subscriptions;
        var previousPeekSetting = settings.PeekChannelContents;
        lock (enabledClients)
        {
            enabledClients.Add(feed.Plugin);
        }
        settings.PeekChannelContents = peekEnabled;
        try
        {
            // A channel fetched since its last peek is the case that ignored the setting
            var subs = Enumerable.Range(1, 3).ToDictionary(index =>
            {
                var sub = feed.Subscription(index);
                sub.LastVideoUpdate = DateTime.Now;
                return sub;
            }, index => new List<string> { feed.ChannelUrl(index) });

            var tasks = new SmartSubscriptionAlgorithm().GetSubscriptionTasks(subs);

            Assert.AreEqual(1, tasks.Count(task => !task.FromCache), "fetched within the rate limit");
            Assert.AreEqual(peekEnabled ? 2 : 0, tasks.Count(task => task.FromPeek), "peek tasks");
        }
        finally
        {
            settings.PeekChannelContents = previousPeekSetting;
            lock (enabledClients)
            {
                enabledClients.Remove(feed.Plugin);
            }
        }
    }
}
