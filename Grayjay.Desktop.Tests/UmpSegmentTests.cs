using Grayjay.ClientServer.Controllers;
using Grayjay.ClientServer.Sabr;
using Grayjay.Engine.Models.Video.Sources;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Grayjay.Desktop.Tests;

[TestClass]
public class UmpSegmentTests
{
    private static SabrSegment Completed(UMPFormat format, int sequence, long startUs, long durationUs)
    {
        var segment = new SabrSegment(format.Key, sequence, false, startUs, durationUs, 1);
        segment.Append(new byte[] { (byte)sequence }, 0, 1);
        segment.MarkComplete();
        return segment;
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RoundedBoundaryDoesNotReturnThePreviousSegmentWhenTheNextSequenceIsRequested(bool alternateReady)
    {
        var low = new UMPFormat { Itag = 243, MimeType = "video/webm" };
        var high = new UMPFormat { Itag = 271, MimeType = "video/webm" };
        var playback = UmpPlaybackRegistry.Create("segment-test", new UMPSource
        {
            Url = "https://unused.test/videoplayback", UstreamerConfig = "", VideoId = "test",
            VideoFormats = new[] { low, high }, AudioFormats = Array.Empty<UMPFormat>()
        });
        try
        {
            playback.AcceptableFor(SabrSession.ROLE_VIDEO).AddRange(new[] { low, high });
            var buffer = playback.Session.BufferFor(low);
            buffer.Announce(Completed(low, 4, 15_000_000, 5_354_000));
            if (alternateReady)
                playback.Session.BufferFor(high).Announce(Completed(high, 5, 20_354_000, 5_000_000));
            var controller = new UmpController
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var pending = controller.Segment(playback.Id, "video", 20_353, 0, 5, UmpPlayback.KeyOf(low), timeout.Token);
            if (!alternateReady)
            {
                Assert.IsFalse(pending.IsCompleted, "The consumed segment must not be returned again");
                buffer.Announce(Completed(low, 5, 20_354_000, 5_000_000));
            }
            var response = await pending;
            Assert.IsInstanceOfType(response, typeof(FileContentResult));
            Assert.AreEqual("5", controller.Response.Headers["X-Seq"].ToString());
            Assert.AreEqual(UmpPlayback.KeyOf(alternateReady ? high : low), controller.Response.Headers["X-Key"].ToString());
        }
        finally
        {
            UmpPlaybackRegistry.Release(playback.Id);
        }
    }
}
