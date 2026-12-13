using System.Net;
using Google.Protobuf;
using Grayjay.ClientServer.Sabr;
using Grayjay.ClientServer.Sabr.Proto;
using Grayjay.Engine.Models.Video.Sources;

namespace Grayjay.Desktop.Tests;

[TestClass]
public class SabrSessionTests
{
    private sealed class BackoffListener : ISabrSessionListener
    {
        public System.Collections.Concurrent.ConcurrentQueue<long> Backoffs { get; } = new();
        public void OnLiveMetadata(LiveMetadata metadata) { }
        public void OnFormatInitialization(FormatInitializationMetadata metadata) { }
        public void OnSessionError(Exception error) { }
        public void OnBackoff(long delayMs) => Backoffs.Enqueue(delayMs);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(Uri Uri, HttpMethod Method)> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!, request.Method));
            var response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static SabrSession CreateSession(HttpClient client) => new(client, "https://initial.test/videoplayback",
        Array.Empty<byte>(), "test", new ClientInfo { ClientName = 1 }, null, false, 10_000_000);

    private sealed class SeekAtEndStream(byte[] bytes, Action seek) : MemoryStream(bytes)
    {
        private bool _sought;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = Read(buffer.Span);
            if (read == 0 && !_sought)
            {
                _sought = true;
                seek();
            }
            return ValueTask.FromResult(read);
        }
    }

    private static byte[] Part(int type, IMessage message)
    {
        var payload = message.ToByteArray();
        return UmpReader.EncodeVarInt(type).Concat(UmpReader.EncodeVarInt(payload.Length)).Concat(payload).ToArray();
    }

    private static byte[] Media(int itag, int sequence, long startMs, long durationMs, bool init = false, bool truncated = false)
        => Part(UmpPartType.MEDIA_HEADER, new MediaHeader
        {
            HeaderId = 1, Itag = itag, SequenceNumber = sequence,
            StartMs = startMs, DurationMs = durationMs, IsInitSegment = init,
            ContentLength = truncated ? 2 : 1
        }).Concat(new byte[] { UmpPartType.MEDIA, 2, 1, 42, UmpPartType.MEDIA_END, 1, 1 }).ToArray();

    private static async Task WaitForFailure(SabrSession session)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (session.FatalError == null)
            await Task.Delay(10, timeout.Token);
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AttestationRejectionIsDistinctFromAnHttpBlock(bool attestation)
    {
        using var handler = new Handler(_ => attestation
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Part(UmpPartType.STREAM_PROTECTION_STATUS, new StreamProtectionStatus { Status = 3 })) }
            : new HttpResponseMessage(HttpStatusCode.Forbidden));
        using var client = new HttpClient(handler);
        using var session = CreateSession(client);
        await AwaitFailure(session);
        Assert.AreEqual(attestation, session.FatalError is SabrAttestationException);
        Assert.IsInstanceOfType<SabrBlockedException>(session.FatalError);
    }

    [TestMethod]
    public async Task AbrTimingReportsCumulativeSessionTimeAndThePlaybackRateWireField()
    {
        var states = new List<ClientAbrState>();
        using var handler = new Handler(request =>
        {
            var abr = VideoPlaybackAbrRequest.Parser.ParseFrom(request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult());
            states.Add(abr.ClientAbrState);
            if (states.Count == 3) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            var body = Media(251, states.Count, (states.Count - 1) * 1000, 1000)
                .Concat(Part(UmpPartType.NEXT_REQUEST_POLICY, new NextRequestPolicy { BackoffTimeMs = 100 })).ToArray();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        });
        using var client = new HttpClient(handler);
        using var session = CreateSession(client);
        await AwaitFailure(session);
        Assert.AreEqual(3, states.Count);
        Assert.IsTrue(states.All(state => state.HasElapsedWallTimeMs));
        Assert.IsTrue(states[2].ElapsedWallTimeMs - states[0].ElapsedWallTimeMs >= 180,
            "Field 36 is total session time, not the interval since the previous request");
        Assert.IsTrue(states.All(state => state.PlaybackRate == 1));
        Assert.AreEqual("playback_rate", ClientAbrState.Descriptor.FindFieldByNumber(35).Name);
        Assert.AreEqual("elapsed_wall_time_ms", ClientAbrState.Descriptor.FindFieldByNumber(36).Name);
        Assert.IsNull(ClientAbrState.Descriptor.FindFieldByNumber(285));
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OnlyContinuingTheSameSessionInheritsItsElapsedClock(bool continuing)
    {
        long elapsed = -1;
        using var handler = new Handler(request =>
        {
            elapsed = VideoPlaybackAbrRequest.Parser.ParseFrom(request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult())
                .ClientAbrState.ElapsedWallTimeMs;
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });
        using var client = new HttpClient(handler);
        using var session = CreateSession(client);
        var previous = new SabrSession.Transferable { ElapsedWallTimeMs = 600_000 };
        if (continuing) session.Continue(previous);
        else session.Restore(previous);
        await AwaitFailure(session);
        Assert.AreEqual(continuing, elapsed >= previous.ElapsedWallTimeMs);
    }

    [DataTestMethod]
    [DataRow("init")]
    [DataRow("truncated media")]
    [DataRow("complete media")]
    public async Task QualitySwitchBackoffDoesNotCoverBufferedPlayback(string switchResponse)
    {
        var low = new UMPFormat { Itag = 243, Height = 360 };
        var high = new UMPFormat { Itag = 271, Height = 1440 };
        var listener = new BackoffListener();
        var count = 0;
        var backoffStarted = DateTime.MinValue;
        var backoffEnded = DateTime.MinValue;
        SabrSession? session = null;
        UMPFormat? activeAfterSwitch = null;
        using var handler = new Handler(_ =>
        {
            byte[] body;
            switch (++count)
            {
                case 1:
                    body = Part(UmpPartType.NEXT_REQUEST_POLICY, new NextRequestPolicy { BackoffTimeMs = 100 });
                    break;
                case 2:
                    body = Media(low.Itag, 1, 0, 21_855)
                        .Concat(Part(UmpPartType.SABR_REDIRECT, new SabrRedirect { Url = "https://redirected.test/videoplayback" })).ToArray();
                    break;
                case 3:
                    backoffStarted = DateTime.UtcNow;
                    body = Media(high.Itag, 0, 0, switchResponse == "init" ? 0 : 10_000,
                            init: switchResponse == "init", truncated: switchResponse == "truncated media")
                        .Concat(Part(UmpPartType.NEXT_REQUEST_POLICY, new NextRequestPolicy { BackoffTimeMs = 100 })).ToArray();
                    break;
                default:
                    backoffEnded = DateTime.UtcNow;
                    activeAfterSwitch = session!.ActiveFormat(SabrSession.ROLE_VIDEO);
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        });
        using var client = new HttpClient(handler);
        using var active = CreateSession(client);
        session = active;
        active.MinReadaheadMs = 30_000;
        active.SetListener(listener);
        active.SetDemand(SabrSession.ROLE_VIDEO, new List<UMPFormat> { low, high }, 0);
        active.Start();
        await WaitForFailure(active);
        Assert.AreEqual(1, listener.Backoffs.Count, "Only the initial unbuffered wait needs a loading overlay");
        Assert.AreEqual(switchResponse == "complete media" ? high.Key : low.Key, activeAfterSwitch!.Key,
            "Only completed media can replace the active format");
        Assert.IsTrue((backoffEnded - backoffStarted).TotalMilliseconds >= 80, "The server backoff must still be honored");
    }

    [TestMethod]
    public async Task MediaBearingRedirectDoesNotForceAnotherRequestWhileTheBufferIsFull()
    {
        var format = new UMPFormat { Itag = 243 };
        long nextPositionMs = -1;
        var count = 0;
        using var handler = new Handler(request =>
        {
            if (++count == 1)
            {
                var body = Media(format.Itag, 1, 0, 40_000)
                    .Concat(Part(UmpPartType.SABR_REDIRECT, new SabrRedirect { Url = "https://redirected.test/videoplayback" })).ToArray();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            }
            nextPositionMs = VideoPlaybackAbrRequest.Parser.ParseFrom(request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult()).ClientAbrState.PlayerTimeMs;
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });
        using var client = new HttpClient(handler);
        using var session = CreateSession(client);
        session.SetDemand(SabrSession.ROLE_VIDEO, format, 0);
        session.Start();
        var buffer = session.BufferFor(format);
        var segment = await buffer.AwaitCoveringAsync(0, TimeSpan.FromSeconds(2));
        Assert.IsNotNull(segment);
        Assert.IsTrue(await buffer.AwaitCompleteAsync(segment, TimeSpan.FromSeconds(2)));
        await Task.Delay(100);
        Assert.AreEqual(1, Volatile.Read(ref count), "A redirect with media should preserve normal readahead limits");
        session.SetDemand(SabrSession.ROLE_VIDEO, format, 40_000_000);
        await WaitForFailure(session);
        Assert.AreEqual("redirected.test", handler.Requests[1].Uri.Host);
        Assert.AreEqual(40_000L, nextPositionMs);
    }

    [TestMethod]
    public async Task MediaAheadOfAGapDoesNotHideARealPlaybackStall()
    {
        var listener = new BackoffListener();
        var count = 0;
        using var handler = new Handler(_ => ++count == 1
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Media(243, 10, 60_000, 20_000)
                    .Concat(Part(UmpPartType.NEXT_REQUEST_POLICY, new NextRequestPolicy { BackoffTimeMs = 100 })).ToArray())
            }
            : new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using var client = new HttpClient(handler);
        using var session = CreateSession(client);
        session.MinReadaheadMs = 40_000;
        session.SetListener(listener);
        session.SetDemand(SabrSession.ROLE_VIDEO, new UMPFormat { Itag = 243 }, 0);
        session.Start();
        await WaitForFailure(session);
        Assert.AreEqual(1, listener.Backoffs.Count, "Media at 60s cannot cover playback at 0s");
    }

    private static async Task AwaitFailure(SabrSession session)
    {
        session.SetDemand(SabrSession.ROLE_AUDIO, new UMPFormat { Itag = 251, MimeType = "audio/webm", Codecs = "opus" }, 0);
        session.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (session.FatalError == null)
            await Task.Delay(10, timeout.Token);
    }

    [DataTestMethod]
    [DataRow(401)]
    [DataRow(403)]
    public async Task RejectedCredentialsFailWithoutRepeatingTheSameRequest(int status)
    {
        using var handler = new Handler(_ => new HttpResponseMessage((HttpStatusCode)status));
        using var client = new HttpClient(handler);
        using var session = CreateSession(client);
        await AwaitFailure(session);
        Assert.IsInstanceOfType(session.FatalError, typeof(SabrBlockedException));
        Assert.AreEqual(1, handler.Requests.Count);
    }

    [TestMethod]
    public async Task RejectedAttestationFailsWithoutRepeatingTheSameToken()
    {
        var body = Part(UmpPartType.STREAM_PROTECTION_STATUS, new StreamProtectionStatus { Status = 3 });
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
        using var client = new HttpClient(handler);
        using var session = CreateSession(client);
        await AwaitFailure(session);
        Assert.IsInstanceOfType(session.FatalError, typeof(SabrBlockedException));
        Assert.AreEqual(1, handler.Requests.Count);
    }

    [DataTestMethod]
    [DataRow("redirect")]
    [DataRow("server seek")]
    public async Task ResponseFinishingDuringSeekCannotOverwriteTheNewTarget(string kind)
    {
        const long targetUs = 3_600_000_000;
        var context = ByteString.CopyFromUtf8("context");
        var cookie = ByteString.CopyFromUtf8("cookie");
        var body = kind == "redirect"
            ? Part(UmpPartType.SABR_REDIRECT, new SabrRedirect { Url = "https://redirected.test/videoplayback" })
            : Part(UmpPartType.SABR_SEEK, new SabrSeek { SeekMediaTime = 1000, SeekMediaTimescale = 1000, SeekSource = 17 });
        body = body.Concat(Part(UmpPartType.NEXT_REQUEST_POLICY, new NextRequestPolicy { PlaybackCookie = cookie }))
            .Concat(Part(UmpPartType.SABR_CONTEXT_UPDATE, new SabrContextUpdate { Type = 1, Value = context, SendByDefault = true })).ToArray();
        SabrSession? session = null;
        VideoPlaybackAbrRequest? next = null;
        long playhead = -1;
        var count = 0;
        using var handler = new Handler(request =>
        {
            if (++count == 1)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new SeekAtEndStream(body, () => session!.SeekTo(targetUs)))
                };
            next = VideoPlaybackAbrRequest.Parser.ParseFrom(request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult());
            playhead = session!.PlaybackPositionUs;
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });
        using var client = new HttpClient(handler);
        using var active = CreateSession(client);
        session = active;
        await AwaitFailure(active);
        Assert.AreEqual(2, handler.Requests.Count);
        Assert.IsNotNull(next);
        Assert.AreEqual(targetUs / 1000, next.ClientAbrState.PlayerTimeMs);
        Assert.AreEqual(targetUs, playhead);
        Assert.AreEqual(cookie, next.StreamerContext.PlaybackCookie);
        Assert.AreEqual(context, next.StreamerContext.SabrContexts.Single().Value);
    }

    [TestMethod]
    public async Task UmpRedirectChangesHostAndPreservesPost()
    {
        var payload = new SabrRedirect { Url = "https://redirected.test/videoplayback" }.ToByteArray();
        Assert.IsTrue(payload.Length < 128);
        var body = new byte[] { UmpPartType.SABR_REDIRECT, (byte)payload.Length }.Concat(payload).ToArray();
        var count = 0;
        using var handler = new Handler(_ => ++count == 1
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
            : new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using var client = new HttpClient(handler);
        using var session = CreateSession(client);
        await AwaitFailure(session);
        Assert.AreEqual(2, handler.Requests.Count);
        Assert.AreEqual("redirected.test", handler.Requests[1].Uri.Host);
        Assert.AreEqual(HttpMethod.Post, handler.Requests[1].Method);
    }
    [TestMethod]
    public async Task ConsumedMediaStillCountsAsProgress()
    {
        SabrSession? session = null;
        var format = new UMPFormat { Itag = 251, MimeType = "audio/webm", Codecs = "opus" };
        var count = 0;
        var emptyCounts = new List<int>();
        using var handler = new Handler(_ =>
        {
            emptyCounts.Add((int)typeof(SabrSession).GetField("_emptyResponses",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(session)!);
            if (++count > 10) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            var header = new MediaHeader
            {
                HeaderId = 1, Itag = 251, SequenceNumber = count,
                StartMs = (count - 1) * 1000, DurationMs = 1000, ContentLength = 1
            }.ToByteArray();
            Assert.IsTrue(header.Length < 128);
            var body = new byte[] { UmpPartType.MEDIA_HEADER, (byte)header.Length }.Concat(header)
                .Concat(new byte[] { UmpPartType.MEDIA, 2, 1, 42, UmpPartType.MEDIA_END, 1, 1 }).ToArray();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        });
        using var client = new HttpClient(handler);
        using var active = CreateSession(client);
        session = active;
        active.SetSegmentsChangedListener(() => active.BufferFor(format).EvictBeforeSequence(int.MaxValue));
        await AwaitFailure(active);
        Assert.AreEqual(11, handler.Requests.Count);
        Assert.IsTrue(emptyCounts.All(x => x == 0), "Delivered and consumed media was classified as empty");
    }

    [DataTestMethod]
    [DataRow("duplicate")]
    [DataRow("foreign")]
    [DataRow("truncated")]
    public async Task UnusableMediaDoesNotCountAsProgress(string kind)
    {
        SabrSession? session = null;
        var count = 0;
        var emptyCounts = new List<int>();
        using var handler = new Handler(_ =>
        {
            emptyCounts.Add((int)typeof(SabrSession).GetField("_emptyResponses",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(session)!);
            if (++count > 2) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            var header = new MediaHeader
            {
                HeaderId = 1, Itag = count == 2 && kind == "foreign" ? 140 : 251,
                SequenceNumber = kind == "duplicate" ? 1 : count,
                StartMs = kind == "duplicate" ? 0 : (count - 1) * 1000,
                DurationMs = 1000, ContentLength = count == 2 && kind == "truncated" ? 2 : 1
            }.ToByteArray();
            Assert.IsTrue(header.Length < 128);
            var body = new byte[] { UmpPartType.MEDIA_HEADER, (byte)header.Length }.Concat(header)
                .Concat(new byte[] { UmpPartType.MEDIA, 2, 1, 42, UmpPartType.MEDIA_END, 1, 1 }).ToArray();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        });
        using var client = new HttpClient(handler);
        using var active = CreateSession(client);
        session = active;
        await AwaitFailure(active);
        CollectionAssert.AreEqual(new[] { 0, 0, 1 }, emptyCounts);
    }

}
