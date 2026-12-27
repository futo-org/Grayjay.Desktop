using Grayjay.ClientServer.Constants;
using Grayjay.ClientServer.Controllers;
using Grayjay.ClientServer.Database;
using Grayjay.ClientServer.Database.Indexes;
using Grayjay.ClientServer.Models.History;
using Grayjay.ClientServer.States;
using Grayjay.ClientServer.WebSockets;
using Grayjay.ClientServer;
using Grayjay.Desktop.POC.Port.States;
using Grayjay.Engine.Models.Detail;
using Grayjay.Engine.Models.Feed;
using Grayjay.Engine.Models.General;
using Grayjay.Engine.Pagers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using PlatformID = Grayjay.Engine.Models.General.PlatformID;

namespace Grayjay.Desktop.Tests;

[TestClass]
public class ShortsHistoryTests
{
    [TestMethod]
    [DataRow(2999, 60, false)]
    [DataRow(3000, 60, true)]
    [DataRow(1399, 2, false, DisplayName = "under 70% of a very short one")]
    [DataRow(1400, 2, true, DisplayName = "70% of a very short one")]
    [DataRow(2999, 0, false, DisplayName = "unknown duration")]
    [DataRow(3000, 0, true, DisplayName = "unknown duration, watched")]
    public void ShortIsWatchedAfterThreeSecondsOrMostOfIt(long playedMs, long duration, bool expected)
        => Assert.AreEqual(expected, StateHistory.IsShortWatched(playedMs, duration));

    // The history is in the app's database, so these need a data directory under the temp directory. On Windows, build the tests
    // to one that has a file named Portable. On Linux, set XDG_DATA_HOME to one.
    private static void RequireIsolatedHistory()
    {
        var temp = Path.GetFullPath(Path.GetTempPath());
        var dataDirectory = OperatingSystem.IsWindows() && File.Exists(Path.Combine(AppContext.BaseDirectory, "Portable"))
            ? AppContext.BaseDirectory
            : OperatingSystem.IsLinux() ? Environment.GetEnvironmentVariable("XDG_DATA_HOME") : null;
        if (string.IsNullOrEmpty(dataDirectory) || !Directory.Exists(dataDirectory)
            || !Path.GetFullPath(dataDirectory).StartsWith(temp) || !Path.GetFullPath(Directories.Base).StartsWith(temp))
        {
            Assert.Inconclusive("Run with an isolated data directory under the temp directory.");
        }

        if (StateApp.Connection == null)
            typeof(StateApp).GetProperty(nameof(StateApp.Connection))!.SetValue(null, new DatabaseConnection());
        StateApp.Connection!.EnsureTable<DBHistoryIndex>(DBHistoryIndex.TABLE_NAME);
    }

    private sealed class Player
    {
        private readonly DetailsController _controller;
        private readonly DetailsController.DetailsState _state;

        public string Url { get; } = "https://example.com/" + Guid.NewGuid();
        public PlatformVideoDetails Video { get; }

        public Player(bool isShort)
        {
            var context = new DefaultHttpContext();
            context.Request.Headers["WindowID"] = Guid.NewGuid().ToString();
            _controller = new DetailsController { ControllerContext = new ControllerContext { HttpContext = context } };
            _state = context.GetState().DetailsState;
            Video = new PlatformVideoDetails
            {
                Url = Url,
                Name = "Video",
                Duration = 20,
                ID = new PlatformID(),
                Author = new PlatformAuthorLink { ID = new PlatformID(), Name = "Channel", Url = "https://example.com/channel" }
            };
            Open(isShort);
        }

        // What a load leaves behind.
        public void Open(bool isShort)
        {
            _state.VideoLoaded = Video;
            _state.IsShort = isShort;
            _state.VideoHistoryIndex = isShort ? null! : StateHistory.GetHistoryByVideo(Video, true);
            _state._lastWatchPositionChange = DateTime.MinValue;
        }

        public void Progress(params long[] positions)
        {
            foreach (var position in positions)
            {
                // Reports come a bit over a second apart.
                if (_state._lastWatchPositionChange != DateTime.MinValue)
                    _state._lastWatchPositionChange = DateTime.Now.AddMilliseconds(-1100);
                _controller.WatchProgress(Url, position);
            }
        }

        public HistoryVideo[] Saved()
        {
            var pager = StateHistory.GetHistoryPager();
            var items = pager.GetResults().ToList();
            while (pager.HasMorePages())
            {
                pager.NextPage();
                items.AddRange(pager.GetResults());
            }
            return items.Where(x => x.Video.Url == Url).ToArray();
        }
    }

    [TestMethod]
    public void SkippedShortIsNotSaved()
    {
        RequireIsolatedHistory();
        var player = new Player(isShort: true);

        player.Progress(1000, 2000);
        Assert.AreEqual(0, player.Saved().Length);

        player.Open(isShort: true);
        player.Progress(1000, 15000);
        Assert.AreEqual(0, player.Saved().Length, "seeking ahead isn't watching");
    }

    [TestMethod]
    public void WatchedShortIsSavedOnceWithItsFurthestPosition()
    {
        RequireIsolatedHistory();
        var player = new Player(isShort: true);

        player.Progress(1000, 2100, 3200, 4300, 19000, 200, 1300);

        var saved = player.Saved().Single();
        Assert.AreEqual(19, saved.Position, "looping doesn't lower it");
        Assert.AreEqual("True", saved.Video.Metadata["isShort"].ToString(), "it survives saving and loading");
        Assert.AreEqual(19, StateHistory.GetHistoryPosition(player.Url));
    }

    [TestMethod]
    public void ShortInTheHistoryOnlyChangesWhenItIsWatchedAgain()
    {
        RequireIsolatedHistory();
        var player = new Player(isShort: true);
        player.Progress(1000, 2100, 3200, 4300, 10000);
        var before = player.Saved().Single();

        player.Open(isShort: true);
        player.Progress(1000, 2100);
        Assert.AreEqual(before.Date, player.Saved().Single().Date, "skipped");

        player.Progress(3200, 4300);
        var after = player.Saved().Single();
        Assert.IsTrue(after.Date > before.Date, "watched");
        Assert.AreEqual(10, after.Position);
    }

    [TestMethod]
    [DataRow(true, 19000, true)]
    [DataRow(false, 5000, false)]
    public void FeedItemWithoutDurationGetsItFromTheHistory(bool isShort, long position, bool watched)
    {
        RequireIsolatedHistory();
        var player = new Player(isShort);
        player.Progress(1000, 2100, 3200, 4300, position);

        var item = StateHistory.AddVideoMetadata(new PlatformVideo { Url = player.Url });

        Assert.AreEqual(20, item.Duration);
        Assert.AreEqual(position / 1000, item.Metadata["position"]);
        Assert.AreEqual(watched, item.Metadata["watched"]);
        Assert.AreEqual(0, StateHistory.AddVideoMetadata(new PlatformVideo { Url = player.Url + "/other" }).Duration, "not in the history");
    }

    private sealed class RecordingWebSocket : WebSocket
    {
        public BlockingCollection<string> Sent { get; } = new();

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Sent.Add(Encoding.UTF8.GetString(buffer));
            return Task.CompletedTask;
        }

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    // Subscriptions first shows the cache, and then what this message has.
    [TestMethod]
    [Timeout(30000)]
    public void SubscriptionsUpdateHasTheWatchProgress()
    {
        RequireIsolatedHistory();
        var player = new Player(isShort: true);
        player.Progress(1000, 2100, 3200, 4300, 19000);

        var previousServer = GrayjayServer.Instance;
        var server = new GrayjayServer();
        try
        {
            using var socket = new RecordingWebSocket();
            server.WebSocket._clients["test"] = new WebSocketClient(socket);
            var feed = StateSubscriptions.GetGlobalFeed();
            feed.SetFeed(new AdhocPager<PlatformContent>(_ => [],
                [new PlatformVideo { Url = player.Url, Name = "Video", ID = new PlatformID() }, new PlatformContentPlaceholder("")]));

            // The lock keeps the feed from finishing before its pager is created.
            lock (feed.LockObject)
                StateSubscriptions.GetGlobalSubscriptionFeedLazy(false);

            string? message;
            do
                Assert.IsTrue(socket.Sent.TryTake(out message, 10000), "no update");
            while (!message!.Contains("PagerUpdated"));
            var results = JsonDocument.Parse(message).RootElement.GetProperty("payload").GetProperty("results");
            Assert.AreEqual(2, results.GetArrayLength(), "placeholders stay");
            Assert.AreEqual(20, results[0].GetProperty("duration").GetInt64());
            Assert.AreEqual(19, results[0].GetProperty("metadata").GetProperty("position").GetInt64());
            Assert.IsTrue(results[0].GetProperty("metadata").GetProperty("watched").GetBoolean());
        }
        finally
        {
            StateSubscriptions.GetGlobalFeed().Feed = null;
            typeof(GrayjayServer).GetProperty(nameof(GrayjayServer.Instance))!.SetValue(null, previousServer);
        }
    }

    [TestMethod]
    public void NormalVideoIsSavedRightAwayAndCanGoBack()
    {
        RequireIsolatedHistory();
        var player = new Player(isShort: false);
        Assert.AreEqual(1, player.Saved().Length);

        player.Progress(1000, 15000, 5000);

        var saved = player.Saved().Single();
        Assert.AreEqual(5, saved.Position);
        Assert.IsFalse(saved.Video.Metadata.ContainsKey("isShort"));
    }
}
