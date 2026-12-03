using System.Collections.Concurrent;
using System.Net;
using Google.Protobuf;
using Grayjay.ClientServer.Sabr;
using Grayjay.ClientServer.Sabr.Proto;
using Grayjay.Engine.Models.Video.Sources;

namespace Grayjay.Desktop.Tests;

[TestClass]
public class SabrReloadTests
{
    private static readonly UMPFormat Format = new() { Itag = 137, LastModifiedRaw = "1", MimeType = "video/mp4", Codecs = "avc1.64001f" };
    private static readonly byte[] Context = { 10, 3, 10, 1, 120 };
    private sealed class Handler(Func<HttpRequestMessage, byte[]> reply) : HttpMessageHandler
    {
        public ConcurrentQueue<(Uri Url, VideoPlaybackAbrRequest Body)> Requests { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Enqueue((request.RequestUri!, VideoPlaybackAbrRequest.Parser.ParseFrom(await request.Content!.ReadAsByteArrayAsync(token))));
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(reply(request)) };
        }
    }
    private static byte[] Raw(int type, byte[] bytes) => UmpReader.EncodeVarInt(type).Concat(UmpReader.EncodeVarInt(bytes.Length)).Concat(bytes).ToArray();
    private static byte[] Part(int type, IMessage message) => Raw(type, message.ToByteArray());
    private static byte[] Media(int sequence) => Part(UmpPartType.MEDIA_HEADER, new MediaHeader { HeaderId = 1, Itag = 137, Lmt = 1, SequenceNumber = sequence, StartMs = sequence * 5000, DurationMs = 5000, ContentLength = 1 })
        .Concat(Raw(UmpPartType.MEDIA, new byte[] { 1, 42 })).Concat(Raw(UmpPartType.MEDIA_END, new byte[] { 1 })).ToArray();
    private static SabrStreamSpec Updated(Func<string, Task<SabrStreamSpec?>>? reload = null, string video = "test", UMPFormat? format = null, string url = "https://updated.test/media", bool live = false) => new()
    {
        HttpClientFactory = () => new HttpClient(), ServerAbrStreamingUrl = url, UstreamerConfig = new byte[] { 2 }, VideoId = video,
        IsLive = live, VideoFormats = new[] { format ?? Format }, AudioFormats = Array.Empty<UMPFormat>(), ClientVersion = "updated", PoToken = "bmV3", ReloadSource = reload
    };
    private static SabrSession Session(HttpClient client, Func<string, Task<SabrStreamSpec?>>? reload) => new(client, "https://initial.test/media", new byte[] { 1 }, "test", new ClientInfo { ClientVersion = "initial" }, "b2xk", false, 30_000_000, reloadSource: reload);
    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(5000);
        while (!condition()) await Task.Delay(10, timeout.Token);
    }
    [TestMethod]
    public async Task ReloadKeepsBuffersAndPositionButReplacesPlaybackParameters()
    {
        var pending = new TaskCompletionSource<SabrStreamSpec?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var handler = new Handler(_ => Interlocked.Increment(ref calls) == 1
            ? Media(0).Concat(Part(UmpPartType.SABR_CONTEXT_UPDATE, new SabrContextUpdate { Type = 7, Value = ByteString.CopyFromUtf8("old context"), SendByDefault = true }))
                .Concat(Part(UmpPartType.NEXT_REQUEST_POLICY, new NextRequestPolicy { PlaybackCookie = ByteString.CopyFromUtf8("old cookie") })).Concat(Raw(UmpPartType.RELOAD_PLAYER_RESPONSE, Context)).ToArray()
            : Media(1).Concat(Part(UmpPartType.NEXT_REQUEST_POLICY, new NextRequestPolicy { BackoffTimeMs = 60000 })).ToArray());
        using var client = new HttpClient(handler);
        using var session = Session(client, context => { CollectionAssert.AreEqual(Context, Convert.FromBase64String(context)); entered.SetResult(); return pending.Task; });
        session.SetDemand(SabrSession.ROLE_VIDEO, Format, 0);
        session.SetPlaybackPosition(2_000_000);
        session.Start();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var buffer = session.BufferFor(Format);
        Assert.AreEqual(1, buffer.SegmentCount);
        Assert.IsNull(session.FatalError);
        pending.SetResult(Updated());
        await Until(() => buffer.SegmentCount == 2);
        var request = handler.Requests.Last();
        Assert.AreEqual("updated.test", request.Url.Host);
        CollectionAssert.AreEqual(new byte[] { 2 }, request.Body.VideoPlaybackUstreamerConfig.ToByteArray());
        Assert.AreEqual("updated", request.Body.StreamerContext.ClientInfo.ClientVersion);
        Assert.AreEqual("new", request.Body.StreamerContext.PoToken.ToStringUtf8());
        Assert.AreEqual(0, request.Body.StreamerContext.PlaybackCookie.Length);
        Assert.AreEqual(0, request.Body.StreamerContext.SabrContexts.Count);
        Assert.AreEqual(2_000_000, session.PlaybackPositionUs);
        Assert.IsTrue(request.Body.ClientAbrState.PlayerTimeMs >= 5000);
        Assert.AreSame(buffer, session.BufferFor(Format));
    }
    [TestMethod]
    public async Task ASecondReloadWithoutMediaDoesNotLoop()
    {
        int callbacks = 0;
        using var handler = new Handler(_ => Raw(UmpPartType.RELOAD_PLAYER_RESPONSE, Context));
        using var client = new HttpClient(handler);
        Func<string, Task<SabrStreamSpec?>>? reload = null;
        reload = _ => { callbacks++; return Task.FromResult<SabrStreamSpec?>(Updated(reload)); };
        using var session = Session(client, reload);
        session.SetDemand(SabrSession.ROLE_VIDEO, Format, 0); session.Start();
        await Until(() => session.FatalError != null);
        Assert.AreEqual(1, callbacks);
        Assert.AreEqual(2, handler.Requests.Count);
        Assert.IsInstanceOfType<SabrReloadRequiredException>(session.FatalError);
    }
    [TestMethod]
    public async Task MissingCallbackPreservesTheExistingErrorPath()
    {
        using var handler = new Handler(_ => Raw(UmpPartType.RELOAD_PLAYER_RESPONSE, Context));
        using var client = new HttpClient(handler);
        using var session = Session(client, null);
        session.SetDemand(SabrSession.ROLE_VIDEO, Format, 0); session.Start();
        await Until(() => session.FatalError != null);
        Assert.IsInstanceOfType<SabrReloadRequiredException>(session.FatalError);
        Assert.AreEqual(1, handler.Requests.Count);
    }
    [DataTestMethod]
    [DataRow("video")]
    [DataRow("live")]
    [DataRow("url")]
    [DataRow("codec")]
    [DataRow("format")]
    public async Task IncompatibleReloadIsNeverSplicedIntoTheStream(string change)
    {
        using var handler = new Handler(_ => Raw(UmpPartType.RELOAD_PLAYER_RESPONSE, Context));
        using var client = new HttpClient(handler);
        var format = change is "codec" or "format" ? new UMPFormat { Itag = 137, LastModifiedRaw = change == "format" ? "2" : "1", MimeType = "video/mp4", Codecs = "avc1.000000" } : Format;
        using var session = Session(client, _ => Task.FromResult<SabrStreamSpec?>(Updated(video: change == "video" ? "other" : "test", live: change == "live", url: change == "url" ? "file:///tmp/media" : "https://updated.test/media", format: format)));
        session.SetDemand(SabrSession.ROLE_VIDEO, Format, 0); session.Start();
        await Until(() => session.FatalError != null);
        Assert.AreEqual(1, handler.Requests.Count);
        Assert.AreEqual("https://initial.test/media", session.ExportTransferable().StreamingUrl);
        Assert.AreEqual(0, session.BufferFor(Format).SegmentCount);
    }
    [TestMethod]
    public async Task ReleasingDuringReloadIgnoresItsLateResult()
    {
        var pending = new TaskCompletionSource<SabrStreamSpec?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler(_ => Raw(UmpPartType.RELOAD_PLAYER_RESPONSE, Context));
        using var client = new HttpClient(handler);
        using var session = Session(client, _ => { entered.SetResult(); return pending.Task; });
        session.SetDemand(SabrSession.ROLE_VIDEO, Format, 0); session.Start();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.Release(); pending.SetResult(Updated());
        await Task.Delay(100);
        Assert.AreEqual(1, handler.Requests.Count);
        Assert.AreEqual("https://initial.test/media", session.ExportTransferable().StreamingUrl);
        Assert.IsNull(session.FatalError);
    }
}
