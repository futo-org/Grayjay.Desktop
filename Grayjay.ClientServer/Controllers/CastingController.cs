using Grayjay.ClientServer.Casting;
using Grayjay.ClientServer.Casting.AirPlay;
using Grayjay.ClientServer.Exceptions;
using Grayjay.ClientServer.Models;
using Grayjay.ClientServer.Proxy;
using Grayjay.ClientServer.Sabr.Cast;
using Grayjay.ClientServer.Settings;
using Grayjay.Engine.Models.Detail;
using Grayjay.Engine.Models.Video;
using Grayjay.Engine.Models.Video.Sources;
using Grayjay.ClientServer.States;
using Grayjay.ClientServer.Transcoding;
using Grayjay.Desktop.POC;
using Grayjay.Desktop.POC.Port.States;
using Microsoft.AspNetCore.Mvc;

namespace Grayjay.ClientServer.Controllers
{
    public class CastingSecretRequest
    {
        public string Secret { get; set; } = "";
    }

    public class ActiveCastingDeviceSnapshot
    {
        public CastingDeviceInfo? Device { get; set; }
        public int State { get; set; }
        public bool IsPlaying { get; set; }
        public double Time { get; set; }
        public double Duration { get; set; }
        public double Volume { get; set; } = 1.0;
        public double Speed { get; set; } = 1.0;
    }

    [Route("[controller]/[action]")]
    public class CastingController : ControllerBase
    {
        private static readonly object _prepareNextLock = new();
        private static CancellationTokenSource? _prepareNextCts;
        private static string? _prepareNextUrl;
        private static string? _prepareNextToken;
        private static string? _prepareNextTokenUrl;

        public static void CancelPrepareNext()
        {
            CancellationTokenSource? cts;
            string? tokenToCancel;
            lock (_prepareNextLock)
            {
                cts = _prepareNextCts;
                _prepareNextCts = null;
                _prepareNextUrl = null;
                tokenToCancel = _prepareNextToken;
                _prepareNextToken = null;
                _prepareNextTokenUrl = null;
            }
            try { cts?.Cancel(); } catch { }
            if (tokenToCancel != null)
                LocalHls.CancelStreaming(tokenToCancel);
        }

        public static void CancelPrepareNextIfNotFor(string? targetUrl)
        {
            CancellationTokenSource? cts = null;
            string? tokenToCancel = null;
            lock (_prepareNextLock)
            {
                bool matchesTarget = !string.IsNullOrEmpty(targetUrl);
                if (_prepareNextCts != null
                    && !(matchesTarget && string.Equals(_prepareNextUrl, targetUrl, StringComparison.Ordinal)))
                {
                    cts = _prepareNextCts;
                    _prepareNextCts = null;
                    _prepareNextUrl = null;
                }
                if (_prepareNextToken != null)
                {
                    if (matchesTarget && string.Equals(_prepareNextTokenUrl, targetUrl, StringComparison.Ordinal))
                    {
                        // The prepared stream is now being consumed by the foreground load.
                        _prepareNextToken = null;
                        _prepareNextTokenUrl = null;
                    }
                    else
                    {
                        tokenToCancel = _prepareNextToken;
                        _prepareNextToken = null;
                        _prepareNextTokenUrl = null;
                    }
                }
            }
            try { cts?.Cancel(); } catch { }
            if (tokenToCancel != null)
                LocalHls.CancelStreaming(tokenToCancel);
        }

        [HttpGet]
        public List<CastingDeviceInfo> DiscoveredDevices()
        {
            return StateCasting.Instance.DiscoveredDevices.Select(v => v.DeviceInfo).ToList();
        }

        [HttpGet]
        public List<CastingDeviceInfo> PinnedDevices()
        {
            return StateCasting.Instance.PinnedDevices.ToList();
        }

        [HttpPost]
        public ActionResult<Guid> AddPinnedDevice([FromBody] CastingDeviceInfo castingDeviceInfo)
        {
            StateCasting.Instance.AddPinnedDevice(castingDeviceInfo);
            return Ok();
        }

        [HttpPost]
        public ActionResult RemovePinnedDevice([FromBody] CastingDeviceInfo castingDeviceInfo)
        {
            StateCasting.Instance.RemovePinnedDevice(castingDeviceInfo);
            return Ok();
        }

        [HttpGet]
        public async Task<IActionResult> Connect(string id)
        {
            var instance = GrayjayCastingServer.Instance; //TODO: Make a nicer way to ensure the instance gets created

            CastingDevice? castingDevice = StateCasting.Instance.DiscoveredDevices.FirstOrDefault(x => x.DeviceInfo.Id == id);
            if (castingDevice == null)
            {
                var pinnedDeviceInfo = StateCasting.Instance.PinnedDevices.FirstOrDefault(x => x.Id == id);
                if (pinnedDeviceInfo != null)
                    castingDevice = StateCasting.Instance.CreateDevice(pinnedDeviceInfo);
            }

            if (castingDevice != null)
                StateCasting.Instance.Connect(castingDevice);
            else
                StateCasting.Instance.Disconnect();

            return Ok();
        }

        [HttpPost]
        public ActionResult EnterPin([FromBody] CastingSecretRequest request)
        {
            if (string.IsNullOrWhiteSpace(request?.Secret))
                return BadRequest("Missing PIN.");
            return StateCasting.Instance.SubmitPin(request.Secret) ? Ok() : BadRequest("No AirPlay device is waiting for a PIN.");
        }

        [HttpPost]
        public ActionResult EnterPassword([FromBody] CastingSecretRequest request)
        {
            if (string.IsNullOrWhiteSpace(request?.Secret))
                return BadRequest("Missing password.");
            return StateCasting.Instance.SubmitPassword(request.Secret) ? Ok() : BadRequest("No AirPlay device is waiting for a password.");
        }

        [HttpGet]
        public ActionResult ActiveDeviceSnapshot()
        {
            var device = StateCasting.Instance.ActiveDevice;
            if (device == null)
                return Ok(new ActiveCastingDeviceSnapshot());
            return Ok(new ActiveCastingDeviceSnapshot
            {
                Device = device.DeviceInfo,
                State = (int)device.ConnectionState.State,
                IsPlaying = device.PlaybackState.IsPlaying,
                Time = device.PlaybackState.Time.TotalSeconds,
                Duration = device.PlaybackState.Duration.TotalSeconds,
                Volume = device.PlaybackState.Volume,
                Speed = device.PlaybackState.Speed > 0 ? device.PlaybackState.Speed : 1.0
            });
        }

        [HttpGet]
        public ActionResult PrepareNext(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return BadRequest("Missing video url.");
            var activeDevice = StateCasting.Instance.ActiveDevice;
            if (activeDevice == null || activeDevice.DeviceInfo.Type != CastProtocolType.Airplay)
                return Ok();
            var state = this.State();
            var currentUrl = state.DetailsState.VideoLoaded?.Url ?? "";
            if (!string.IsNullOrEmpty(currentUrl) && string.Equals(currentUrl, url, StringComparison.Ordinal))
                return Ok();

            string? oldTokenToCancel = null;
            lock (_prepareNextLock)
            {
                if (_prepareNextUrl == url && _prepareNextCts != null && !_prepareNextCts.IsCancellationRequested)
                    return Ok();
                if (_prepareNextToken != null && string.Equals(_prepareNextTokenUrl, url, StringComparison.Ordinal))
                    return Ok();
                try { _prepareNextCts?.Cancel(); } catch { }
                if (_prepareNextToken != null)
                {
                    oldTokenToCancel = _prepareNextToken;
                    _prepareNextToken = null;
                    _prepareNextTokenUrl = null;
                }
                var cts = new CancellationTokenSource();
                _prepareNextCts = cts;
                _prepareNextUrl = url;
                _ = Task.Run(() => PrepareNextAsync(url, currentUrl, state, activeDevice, cts));
            }
            if (oldTokenToCancel != null)
                LocalHls.CancelStreaming(oldTokenToCancel);
            return Ok();
        }

        private static bool IsAirPlayMp4Container(string? container, string expected)
            => string.Equals(container, expected, StringComparison.OrdinalIgnoreCase);

        private static bool IsAirPlaySupportedVideoCodec(string? codec)
            => string.IsNullOrWhiteSpace(codec)
                || codec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase)
                || codec.StartsWith("hvc1", StringComparison.OrdinalIgnoreCase)
                || codec.StartsWith("hev1", StringComparison.OrdinalIgnoreCase);

        private static bool IsAirPlaySupportedAudioCodec(string? codec)
            => string.IsNullOrWhiteSpace(codec)
                || codec.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase)
                || codec.StartsWith("ac-3", StringComparison.OrdinalIgnoreCase)
                || codec.StartsWith("ec-3", StringComparison.OrdinalIgnoreCase);

        private static bool IsAirPlayDirectSource(IVideoSource? video, IAudioSource? audio)
            => video != null
                && (video is VideoUrlSource || video is LocalVideoSource)
                && (audio == null || audio is AudioUrlSource || audio is LocalAudioSource)
                && IsAirPlayMp4Container(video.Container, "video/mp4")
                && (audio == null || IsAirPlayMp4Container(audio.Container, "audio/mp4"))
                && IsAirPlaySupportedVideoCodec(video.Codec)
                && (audio == null || IsAirPlaySupportedAudioCodec(audio.Codec));

        private static async Task PrepareNextAsync(string url, string currentUrl, WindowState state, CastingDevice activeDevice, CancellationTokenSource cts)
        {
            var cancellationToken = cts.Token;
            try
            {
                var content = await Task.Run(() => StatePlatform.GetContentDetails(url));
                cancellationToken.ThrowIfCancellationRequested();
                if (content is not PlatformVideoDetails details || details.Video == null)
                    return;
                var videoSources = details.Video.VideoSources?.Cast<IVideoSource>().ToList() ?? new List<IVideoSource>();
                if (videoSources.Count == 0)
                    return;
                var audioSources = details.Video is UnMuxedVideoDescriptor unmuxed
                    ? unmuxed.AudioSources?.Cast<IAudioSource>().ToList()
                    : null;
                var (videoIndex, audioIndex) = DetailsController.SelectAutoSourcePair(
                    videoSources,
                    audioSources,
                    StateWidevine.IsPlaybackAvailable,
                    GrayjaySettings.Instance.Playback.GetPreferredQualityPixelCount(),
                    GrayjaySettings.Instance.Playback.GetPrimaryLanguage());
                if (videoIndex < 0 || videoIndex >= videoSources.Count)
                    return;
                var video = videoSources[videoIndex];
                var audio = audioIndex >= 0 && details.Video is UnMuxedVideoDescriptor audioDescriptor
                    ? audioDescriptor.AudioSources?.ElementAtOrDefault(audioIndex)
                    : null;
                if (!IsAirPlayDirectSource(video, audio))
                    return;

                var cacheIdentity = LocalHls.BuildCacheIdentity(url, video, audio, false, false);
                var prepared = await LocalHls.PrepareAsync(state, video, audio, cancellationToken, null, cacheIdentity);
                cancellationToken.ThrowIfCancellationRequested();

                if (!ReferenceEquals(StateCasting.Instance.ActiveDevice, activeDevice)
                    || activeDevice is not AirPlayCastingDevice airplay
                    || activeDevice.ConnectionState.State != CastConnectionState.Connected)
                {
                    LocalHls.CancelStreaming(prepared.Token);
                    return;
                }
                var loadedUrlNow = state.DetailsState.VideoLoaded?.Url ?? "";
                if (!string.Equals(loadedUrlNow, currentUrl, StringComparison.Ordinal)
                    || string.Equals(loadedUrlNow, url, StringComparison.Ordinal))
                {
                    LocalHls.CancelStreaming(prepared.Token);
                    Logger.i(nameof(CastingController), $"Skipping queued next AirPlay video '{url}' because the active video changed");
                    return;
                }

                var mediaAddress = activeDevice.MediaAddress;
                var castBase = $"http://{mediaAddress.ToUrlAddress()}:{GrayjayCastingServer.Instance.BaseUri!.Port}";
                var hlsUrl = $"{castBase}/details/AirPlayHlsMaster?token={Uri.EscapeDataString(prepared.Token)}"
                    + $"&subtitleIndex=-1&subtitleIsLocal=false&windowId={Uri.EscapeDataString(state.WindowID)}";
                var queuedId = await airplay.QueueNextAsync(hlsUrl, "application/vnd.apple.mpegurl", 0, cancellationToken);
                lock (_prepareNextLock)
                {
                    if (ReferenceEquals(_prepareNextCts, cts))
                    {
                        _prepareNextToken = prepared.Token;
                        _prepareNextTokenUrl = url;
                    }
                }
                Logger.i(nameof(CastingController), $"Prepared next AirPlay video '{url}' (token {prepared.Token}, queued={queuedId != null})");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.w(nameof(CastingController), $"Failed to prepare next AirPlay video '{url}': {ex.Message}", ex);
            }
            finally
            {
                lock (_prepareNextLock)
                {
                    if (ReferenceEquals(_prepareNextCts, cts))
                    {
                        _prepareNextCts = null;
                        _prepareNextUrl = null;
                    }
                }
                try { cts.Dispose(); } catch { }
            }
        }

        [HttpGet]
        public IActionResult Disconnect()
        {
            UmpCasting.Stop();
            CancelPrepareNext();
            LocalHls.CancelAllStreaming();
            StateCasting.Instance.Disconnect();
            return Ok();
        }

        [HttpGet]
        public async Task<ActionResult> MediaSeek(double time, CancellationToken cancellationToken)
        {
            Task? task = StateCasting.Instance.ActiveDevice?.MediaSeekAsync(TimeSpan.FromSeconds(time), cancellationToken);
            if (task != null)
                await task;
            return Ok();
        }

        [HttpGet]
        public async Task<ActionResult> MediaStop(CancellationToken cancellationToken)
        {
            UmpCasting.Stop();
            Task? task = StateCasting.Instance.ActiveDevice?.MediaStopAsync(cancellationToken);
            if (task != null)
                await task;
            return Ok();
        }

        [HttpGet]
        public async Task<ActionResult> MediaPause(CancellationToken cancellationToken)
        {
            Task? task = StateCasting.Instance.ActiveDevice?.MediaPauseAsync(cancellationToken);
            if (task != null)
                await task;
            return Ok();
        }

        [HttpGet]
        public async Task<ActionResult> MediaResume(CancellationToken cancellationToken)
        {
            Task? task = StateCasting.Instance.ActiveDevice?.MediaResumeAsync(cancellationToken);
            if (task != null)
                await task;
            return Ok();
        }

        [HttpGet]
        public async Task<ActionResult> MediaLoad(string streamType, double resumePosition, double duration, int videoIndex, int audioIndex, int subtitleIndex, string? title, string thumbnailUrl, bool videoIsLocal = false, bool audioIsLocal = false, bool subtitleIsLocal = false, double? speed = null, CancellationToken cancellationToken = default, string? tag = null, int videoQualityHeight = -1)
        {
            var activeDevice = StateCasting.Instance.ActiveDevice;
            if (activeDevice == null)
                return BadRequest("No active device.");

            this.State().DetailsState.VideoQualityHeight = videoQualityHeight > 0 ? videoQualityHeight : null;

            (var castVideo, _, _) = DetailsController.GetSources(this.State(), videoIndex, audioIndex, subtitleIndex, videoIsLocal, audioIsLocal, subtitleIsLocal);
            if (castVideo is UMPSource umpSource)
            {
                var ump = await UmpCasting.PrepareAsync(this.State(), umpSource, activeDevice, resumePosition, subtitleIndex, subtitleIsLocal, this.State().DetailsState.UmpCastHeight, title, thumbnailUrl);
                Logger.i(nameof(CastingController), $"Started UMP casting '{ump.Url}'.");
                await UmpCasting.LoadAsync(activeDevice, ump, title, thumbnailUrl, speed, cancellationToken);
                return Ok();
            }

            UmpCasting.Stop();
            await LoadSourceAsync(this.State(), activeDevice, streamType, resumePosition, duration,
                new SourceSelection(videoIndex, audioIndex, subtitleIndex, videoIsLocal, audioIsLocal, subtitleIsLocal),
                title, thumbnailUrl, speed, cancellationToken, tag);
            return Ok();
        }

        [HttpGet]
        public async Task<ActionResult<bool>> ChangeSubtitle(int subtitleIndex, bool subtitleIsLocal = false)
        {
            var device = StateCasting.Instance.ActiveDevice;
            if (device == null || device.ConnectionState.State != CastConnectionState.Connected)
                return BadRequest("No connected device.");
            return await ChangeSubtitleAsync(this.State(), device, subtitleIndex, subtitleIsLocal);
        }

        public static async Task<bool> ChangeSubtitleAsync(WindowState state, CastingDevice device, int subtitleIndex, bool subtitleIsLocal)
        {
            if (!device.SupportsExternalSubtitles) return false;
            if (subtitleIndex < 0) return await device.DisableSubtitlesAsync();
            var (_, _, subtitle) = DetailsController.GetSources(state, -1, -1, subtitleIndex, false, false, subtitleIsLocal);
            if (subtitle == null) return false;
            var settings = new ProxySettings(false, device.DeviceInfo.Type != CastProtocolType.FCast,
                proxyAddress: device.MediaAddress, exposeLocalAsAny: true);
            var url = DetailsController.BuildSubtitleUrl(state, subtitleIndex, subtitleIsLocal, settings);
            return await device.AddSubtitleUrlAsync(url, subtitle.Name);
        }

        public readonly record struct SourceSelection(int VideoIndex, int AudioIndex, int SubtitleIndex, bool VideoIsLocal, bool AudioIsLocal, bool SubtitleIsLocal);

        public static async Task LoadSourceAsync(WindowState state, CastingDevice activeDevice, string streamType, double resumePosition, double duration,
            SourceSelection selection, string? title, string thumbnailUrl, double? speed = null, CancellationToken cancellationToken = default, string? tag = null)
        {
            CancelPrepareNextIfNotFor(state.DetailsState.VideoLoaded?.Url);
            if (activeDevice.ConnectionState.State == CastConnectionState.Disconnected)
            {
                StateCasting.Instance.Connect(activeDevice);
                var wait = System.Diagnostics.Stopwatch.StartNew();
                while (activeDevice.ConnectionState.State == CastConnectionState.Connecting && wait.Elapsed < TimeSpan.FromSeconds(10))
                    await Task.Delay(50, cancellationToken);
                if (activeDevice.ConnectionState.State != CastConnectionState.Connected)
                    throw new DialogException(new ExceptionModel()
                    {
                        Title = "Could not reconnect casting device",
                        Message = $"Could not reconnect to {activeDevice.DeviceInfo.Name}.",
                        CanRetry = true
                    });
            }
            var (videoIndex, audioIndex, subtitleIndex, videoIsLocal, audioIsLocal, subtitleIsLocal) = selection;
            var shouldProxy = activeDevice.DeviceInfo.Type != CastProtocolType.FCast;
            var mediaAddress = activeDevice.MediaAddress;
            var settings = new ProxySettings(false, shouldProxy, proxyAddress: mediaAddress, exposeLocalAsAny: true);
            var (video, audio, subtitle) = DetailsController.GetSources(state, videoIndex, audioIndex, subtitleIndex, videoIsLocal, audioIsLocal, subtitleIsLocal);
            // Checked here because the progressive path below remuxes sources without going through GenerateSourceProxy.
            if (DetailsController.AnyWidevine(video, audio))
                throw DetailsController.CreateCastDrmException();
            var progressive = (video is LocalVideoSource || video is VideoUrlSource)
                && (video.Container == "video/mp4" || video.Container == "video/webm");
            var castBase = $"http://{mediaAddress.ToUrlAddress()}:{GrayjayCastingServer.Instance.BaseUri!.Port}";

            if (activeDevice.DeviceInfo.Type == CastProtocolType.Airplay
                && (video is VideoUrlSource || video is LocalVideoSource)
                && (audio == null || audio is AudioUrlSource || audio is LocalAudioSource))
            {
                static bool IsMp4Container(string? container, string expected)
                    => string.Equals(container, expected, StringComparison.OrdinalIgnoreCase);
                static bool IsSupportedVideoCodec(string? codec)
                    => string.IsNullOrWhiteSpace(codec)
                        || codec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase)
                        || codec.StartsWith("hvc1", StringComparison.OrdinalIgnoreCase)
                        || codec.StartsWith("hev1", StringComparison.OrdinalIgnoreCase);
                static bool IsSupportedAudioCodec(string? codec)
                    => string.IsNullOrWhiteSpace(codec)
                        || codec.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase)
                        || codec.StartsWith("ac-3", StringComparison.OrdinalIgnoreCase)
                        || codec.StartsWith("ec-3", StringComparison.OrdinalIgnoreCase);

                if (!IsMp4Container(video.Container, "video/mp4")
                    || (audio != null && !IsMp4Container(audio.Container, "audio/mp4"))
                    || !IsSupportedVideoCodec(video.Codec)
                    || (audio != null && !IsSupportedAudioCodec(audio.Codec)))
                {
                    throw new DialogException(new ExceptionModel()
                    {
                        Title = "AirPlay cannot cast this source",
                        Message = "AirPlay needs a combined MP4 stream with H.264/HEVC video and AAC audio. Please choose the video and audio sources in the Video Sources menu that use video/mp4 and audio/mp4 (for YouTube: the 'VisionOS ... video/mp4' and AAC audio entries).",
                        CanRetry = false
                    });
                }

                try
                {
                    try
                    {
                        var cacheIdentity = LocalHls.BuildCacheIdentity(state.DetailsState.VideoLoaded?.Url, video, audio, videoIsLocal, audioIsLocal);
                        var prepared = await LocalHls.PrepareAsync(state, video, audio, cancellationToken,
                            progress => StateCasting.Instance.ReportCastPreparationProgress(progress), cacheIdentity);
                        var url = $"{castBase}/details/AirPlayHlsMaster?token={Uri.EscapeDataString(prepared.Token)}"
                            + $"&subtitleIndex={(subtitle != null ? subtitleIndex : -1)}"
                            + $"&subtitleIsLocal={(subtitleIsLocal ? "true" : "false")}"
                            + $"&windowId={Uri.EscapeDataString(state.WindowID)}";
                        Logger.i(nameof(CastingController), $"Prepared AirPlay HLS stream for '{title}' at {url}");
                        cancellationToken.ThrowIfCancellationRequested();
                        await activeDevice.MediaLoadAsync(streamType, "application/vnd.apple.mpegurl", url,
                            TimeSpan.FromSeconds(resumePosition), TimeSpan.FromSeconds(duration), title, thumbnailUrl, speed, cancellationToken);
                        return;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Logger.w(nameof(CastingController), "AirPlay HLS preparation/playback failed", ex);
                        throw new DialogException(new ExceptionModel()
                        {
                            Title = ex is TimeoutException ? "AirPlay receiver did not start playback" : "Could not prepare video for AirPlay",
                            Message = ex.Message,
                            CanRetry = true
                        });
                    }
                }
                finally
                {
                    StateCasting.Instance.ReportCastPreparationProgress(null);
                }
            }

            async Task Load(DetailsController.SourceDescriptor descriptor)
            {
                if (activeDevice.DeviceInfo.Type == CastProtocolType.Airplay && descriptor.Type.Contains("dash", StringComparison.OrdinalIgnoreCase))
                    throw new DialogException(new ExceptionModel()
                    {
                        Title = "AirPlay cannot cast this source",
                        Message = "This source is a DASH stream with separate video and audio. AirPlay receivers only play HLS or direct video URLs.",
                        CanRetry = false
                    });
                var url = descriptor.Url.StartsWith("/") ? castBase + descriptor.Url : descriptor.Url;
                cancellationToken.ThrowIfCancellationRequested();
                Logger.i(nameof(CastingController), $"Started casting '{url}' with content type '{descriptor.Type}'.");
                try
                {
                    await activeDevice.MediaLoadAsync(streamType, descriptor.Type, url, TimeSpan.FromSeconds(resumePosition), TimeSpan.FromSeconds(duration), title, thumbnailUrl, speed, cancellationToken);
                }
                catch (TimeoutException ex) when (activeDevice.DeviceInfo.Type == CastProtocolType.Airplay)
                {
                    throw new DialogException(new ExceptionModel()
                    {
                        Title = "AirPlay receiver did not start playback",
                        Message = ex.Message,
                        CanRetry = true
                    });
                }
            }

            var subtitleUrl = subtitle != null ? DetailsController.BuildSubtitleUrl(state, subtitleIndex, subtitleIsLocal, settings) : null;
            async Task<DetailsController.SourceDescriptor> Prepare(int captions)
            {
                var missingIndex = video is not IStreamMetaDataSource { MetaData: not null }
                    || (audio != null && audio is not IStreamMetaDataSource { MetaData: not null });
                var allLocal = video is LocalVideoSource && (audio == null || audio is LocalAudioSource);
                if (progressive && missingIndex && (audio != null || captions >= 0) && !allLocal)
                {
                    string VideoInput() => video is LocalVideoSource local ? local.FilePath
                        : DetailsController.DirectVideoUrlSource((VideoUrlSource)video!, videoIndex, false, new ProxySettings(true, true)).Url;
                    string? AudioInput() => audio switch {
                        LocalAudioSource local => local.FilePath,
                        AudioUrlSource remote => DetailsController.DirectAudioUrlSource(remote, audioIndex, false, new ProxySettings(true, true)).Url,
                        null => null,
                        _ => throw new NotSupportedException("Cannot combine progressive video with a non-progressive audio source.")
                    };
                    var key = video is LocalVideoSource lv ? state.LocalMedia.RegisterFile(lv.FilePath, lv.Container) : ((VideoUrlSource)video!).Url;
                    key += "\n" + (audio is LocalAudioSource la ? state.LocalMedia.RegisterFile(la.FilePath, la.Container) : (audio as AudioUrlSource)?.Url);
                    var manifest = await Transcoding.LocalDash.GenerateUnindexedAsync(state.LocalMedia, key, () => (VideoInput(), AudioInput()),
                        castBase, state.WindowID, captions >= 0 ? subtitleUrl : null, subtitle?.Format, subtitle?.Name, subtitle?.Language);
                    var id = state.LocalMedia.RegisterManifest(manifest);
                    return new DetailsController.SourceDescriptor($"/Details/LocalDash?id={id}&windowId={Uri.EscapeDataString(state.WindowID)}", "application/dash+xml");
                }
                return await DetailsController.GenerateSourceProxy(state, videoIndex, audioIndex, captions, videoIsLocal, audioIsLocal, captions >= 0 && subtitleIsLocal, settings, tag, forceReady: true);
            }
            if (subtitle != null && activeDevice.SupportsExternalSubtitles)
            {
                await Load(await Prepare(-1));
                if (await activeDevice.AddSubtitleUrlAsync(subtitleUrl!, subtitle.Name)) return;
                Logger.w(nameof(CastingController), "Receiver rejected external subtitles; falling back to manifest subtitles.");
            }
            await Load(await Prepare(subtitleIndex));
        }

        [HttpGet]
        public ActionResult<UmpCasting.QualityOptions?> UmpCastQualities()
        {
            return Ok(UmpCasting.GetQualityOptions());
        }

        [HttpGet]
        public async Task<ActionResult> SetUmpCastQuality(int height)
        {
            this.State().DetailsState.UmpCastHeight = height;
            await UmpCasting.ChangeQualityAsync(height);
            return Ok();
        }

        [HttpGet]
        public async Task<ActionResult> ChangeVolume(double volume, CancellationToken cancellationToken)
        {
            Task? task = StateCasting.Instance.ActiveDevice?.ChangeVolumeAsync(volume, cancellationToken);
            if (task != null)
                await task;
            return Ok();
        }

        [HttpGet]
        public async Task<ActionResult> ChangeSpeed(double speed, CancellationToken cancellationToken)
        {
            Task? task = StateCasting.Instance.ActiveDevice?.ChangeSpeedAsync(speed, cancellationToken);
            if (task != null)
                await task;
            return Ok();
        }
    }
}
