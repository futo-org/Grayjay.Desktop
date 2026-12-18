using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Grayjay.ClientServer.States;
using Grayjay.Desktop.POC;
using Grayjay.Engine.Models.Video.Additions;
using Grayjay.Engine.Models.Video.Sources;
using Microsoft.AspNetCore.Http;

namespace Grayjay.ClientServer.Transcoding;

/// <summary>
/// Downloads a split DASH source pair (video+audio) in parallel and remuxes it locally into a VOD
/// HLS stream for AirPlay receivers. Parallel connections are important because YouTube throttles
/// individual connections; sequential transfer can be slower than realtime.
/// </summary>
public static class LocalHls
{
    public sealed class PreparedHls
    {
        public string Token { get; set; } = "";
        public string Directory { get; set; } = "";
        public int Width { get; set; }
        public int Height { get; set; }
        public long Bandwidth { get; set; }
        public string? VideoCodec { get; set; }
        public string? AudioCodec { get; set; }
        public bool IsStreaming { get; set; }
        public bool IsComplete { get; set; }
        public long LastAccessTicks = DateTime.UtcNow.Ticks;
    }

    private sealed class InputSpec
    {
        public string? Url { get; set; }
        public string? FilePath { get; set; }
        public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly string CacheRoot = BuildCacheRoot();
    private static readonly ConcurrentDictionary<string, PreparedHls> Entries = new();
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> BuildLocks = new();
    private static readonly ConcurrentDictionary<string, KeyProgress> ProgressHubs = new();
    private static readonly ConcurrentDictionary<string, StreamingSession> StreamingSessions = new();
    private static readonly ConcurrentDictionary<string, StreamingSource> ActiveSources = new();
    private static readonly HttpClient HttpClient = CreateHttpClient();

    private const int ChunkSize = 2 * 1024 * 1024;
    private const int StreamingChunkSize = 1 * 1024 * 1024;
    private const int MaxWorkers = 10;
    private const int MaxAttempts = 5;
    private const long MaxSourceBytes = 8L * 1024 * 1024 * 1024;
    private const long MinFreeBytes = 512L * 1024 * 1024;
    private const long ProgressiveMinSourceBytes = 64L * 1024 * 1024;
    private const int ProgressiveMinDurationSeconds = 120;
    private const int ProgressiveInitialSegments = 6;

    private static string BuildCacheRoot()
    {
        var user = Environment.UserName ?? "user";
        var safe = new string(user.Select(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '_').ToArray());
        if (string.IsNullOrEmpty(safe)) safe = "user";
        return Path.Combine(Path.GetTempPath(), $"grayjay-airplay-hls-{safe}");
    }

    private static void EnsureCacheRoot()
    {
        if (Directory.Exists(CacheRoot))
        {
            var attrs = File.GetAttributes(CacheRoot);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Refusing to use symlinked cache directory '{CacheRoot}'.");
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(CacheRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
            }
            return;
        }
        Directory.CreateDirectory(CacheRoot);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(CacheRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static async Task<IDisposable> AcquireCacheLockAsync(string key, CancellationToken ct)
    {
        EnsureCacheRoot();
        var lockPath = Path.Combine(CacheRoot, key + ".lock");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException)
            {
                await Task.Delay(250, ct);
            }
        }
    }

    private static long GetAvailableFreeBytes(string path)
    {
        try
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            DriveInfo? best = null;
            int bestLen = -1;
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady) continue;
                    var root = Path.GetFullPath(drive.RootDirectory.FullName).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (full.StartsWith(root, comparison) && root.Length > bestLen)
                    {
                        best = drive;
                        bestLen = root.Length;
                    }
                }
                catch { }
            }
            return best?.AvailableFreeSpace ?? 0;
        }
        catch { return 0; }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 32,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static InputSpec? BuildRemoteSpec(VideoUrlSource source)
    {
        if (string.IsNullOrWhiteSpace(source.Url))
            return null;
        var spec = new InputSpec { Url = source.Url };
        ApplyModifier(source, spec);
        return spec;
    }

    private static InputSpec? BuildRemoteSpec(AudioUrlSource source)
    {
        if (string.IsNullOrWhiteSpace(source.Url))
            return null;
        var spec = new InputSpec { Url = source.Url };
        ApplyModifier(source, spec);
        return spec;
    }

    private static void ApplyModifier(JSSource source, InputSpec spec)
    {
        if (!source.HasRequestModifier)
            return;
        try
        {
            var modifier = source.GetRequestModifier();
            if (modifier == null)
                return;
            // Query without Range so plugins that translate Range into a query parameter leave it
            // alone; the downloader applies its own Range header to the returned URL.
            var request = modifier.ModifyRequest(spec.Url!, new Grayjay.Engine.Models.HttpHeaders());
            if (!string.IsNullOrWhiteSpace(request?.Url))
                spec.Url = request.Url;
            if (request?.Headers != null)
            {
                foreach (var header in request.Headers)
                    spec.Headers[header.Key] = header.Value;
            }
        }
        catch (Exception ex)
        {
            Logger.w(nameof(LocalHls), "Request modifier failed, using source URL directly: " + ex.Message);
        }
    }

    private static string NormalizeIdentityPart(string? value)
        => (value ?? "").Trim().ToLowerInvariant();

    private static int BucketBitrate(int bitrate)
        => bitrate <= 0 ? 0 : (int)Math.Round(bitrate / 50000.0);

    public static string? BuildCacheIdentity(string? contentUrl, IVideoSource? video, IAudioSource? audio, bool videoIsLocal, bool audioIsLocal)
    {
        if (string.IsNullOrWhiteSpace(contentUrl) || video == null)
            return null;
        var videoBitrate = video is VideoUrlSource urlVideo ? urlVideo.Bitrate : 0;
        var videoKey = $"v:{NormalizeIdentityPart(video.Container)}:{NormalizeIdentityPart(video.Codec)}:{video.Width}x{video.Height}:{BucketBitrate(videoBitrate)}";
        var audioKey = audio == null
            ? "a:-"
            : $"a:{NormalizeIdentityPart(audio.Container)}:{NormalizeIdentityPart(audio.Codec)}:{BucketBitrate(audio.Bitrate)}:{NormalizeIdentityPart(audio.Language)}";
        return $"{contentUrl.Trim()}|{videoKey}|{audioKey}|{(videoIsLocal ? 1 : 0)}|{(audioIsLocal ? 1 : 0)}";
    }

    public static async Task<PreparedHls> PrepareAsync(WindowState state, IVideoSource video, IAudioSource? audio, CancellationToken cancellationToken, Action<double>? onProgress = null, string? cacheIdentity = null)
    {
        var videoSpec = video switch
        {
            VideoUrlSource v => BuildRemoteSpec(v),
            LocalVideoSource lv => new InputSpec { FilePath = lv.FilePath },
            _ => null
        };
        if (videoSpec == null || (string.IsNullOrWhiteSpace(videoSpec.Url) && string.IsNullOrWhiteSpace(videoSpec.FilePath)))
            throw new NotSupportedException("AirPlay HLS requires a direct video URL or local video file.");

        var audioSpec = audio switch
        {
            null => null,
            AudioUrlSource a => BuildRemoteSpec(a),
            LocalAudioSource la => new InputSpec { FilePath = la.FilePath },
            _ => throw new NotSupportedException("AirPlay HLS requires a direct audio URL or local audio file.")
        };
        if (audio != null && audioSpec == null)
            throw new NotSupportedException("Could not resolve the audio source for AirPlay casting.");

        var keySource = !string.IsNullOrWhiteSpace(cacheIdentity)
            ? $"{cacheIdentity}\n{video.Container}\n{video.Codec}\n{video.Width}x{video.Height}"
            : $"{DescribeSpec(videoSpec)}\n{DescribeSpec(audioSpec)}\n{video.Container}\n{video.Codec}\n{video.Width}x{video.Height}";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keySource))).Substring(0, 24).ToLowerInvariant();
        var cacheDir = Path.Combine(CacheRoot, key);

        if (Entries.TryGetValue(key, out var cached) && File.Exists(Path.Combine(cacheDir, "index.m3u8")) && File.Exists(Path.Combine(cacheDir, "meta.json")))
            return cached;

        var progressHub = ProgressHubs.GetOrAdd(key, _ => new KeyProgress());
        Action? unsubscribeProgress = onProgress != null ? progressHub.Subscribe(onProgress) : null;
        var gate = BuildLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        try
        {
            await gate.WaitAsync(cancellationToken);
            IDisposable? cacheLock = null;
            try
            {
            if (Entries.TryGetValue(key, out cached) && File.Exists(Path.Combine(cacheDir, "index.m3u8")))
                return cached;

            EnsureCacheRoot();
            CleanupCache();
            cacheLock = await AcquireCacheLockAsync(key, cancellationToken);
            if (Entries.TryGetValue(key, out cached) && File.Exists(Path.Combine(cacheDir, "index.m3u8")))
                return cached;

            var meta = new PreparedHls
            {
                Token = key,
                Directory = cacheDir,
                Width = video.Width,
                Height = video.Height,
                Bandwidth = Math.Max(1_000_000, video is VideoUrlSource vu ? vu.Bitrate : 0) + Math.Max(0, audio?.Bitrate ?? 0),
                VideoCodec = video.Codec,
                AudioCodec = audio?.Codec,
                LastAccessTicks = DateTime.UtcNow.Ticks
            };

            if (File.Exists(Path.Combine(cacheDir, "index.m3u8")) && File.Exists(Path.Combine(cacheDir, "meta.json")))
            {
                try
                {
                    var stored = JsonSerializer.Deserialize<PreparedHls>(File.ReadAllText(Path.Combine(cacheDir, "meta.json")));
                    if (stored != null)
                    {
                        stored.Token = key;
                        stored.Directory = cacheDir;
                        meta = stored;
                    }
                }
                catch { }
                Entries[key] = meta;
                return meta;
            }

            StreamingSession? progressiveSession = null;
            try
            {
                progressiveSession = await TryStartProgressiveAsync(key, cacheDir, video, audio, videoSpec, audioSpec, meta, cacheLock, progressHub, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.w(nameof(LocalHls), "Progressive AirPlay HLS probe failed, using full preparation: " + ex.Message);
            }
            if (progressiveSession != null)
            {
                cacheLock = null; // owned by the streaming session
                try
                {
                    using var cancelRegistration = cancellationToken.Register(() => CancelStreamingSession(progressiveSession));
                    await progressiveSession.ReadyTcs.Task.WaitAsync(cancellationToken);
                    return progressiveSession.Meta;
                }
                catch (OperationCanceledException)
                {
                    CancelStreamingSession(progressiveSession);
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.w(nameof(LocalHls), "Progressive AirPlay HLS startup failed, falling back to full preparation: " + ex.Message);
                    EnsureCacheRoot();
                    cacheLock = await AcquireCacheLockAsync(key, cancellationToken);
                    if (Entries.TryGetValue(key, out cached) && File.Exists(Path.Combine(cacheDir, "index.m3u8")))
                        return cached;
                }
            }

            EnsureCacheRoot();
            var remoteSlots = new List<string>();
            if (string.IsNullOrWhiteSpace(videoSpec.FilePath)) remoteSlots.Add("video");
            if (audioSpec != null && string.IsNullOrWhiteSpace(audioSpec.FilePath)) remoteSlots.Add("audio");
            var progress = new ProgressTracker(progressHub.Report, remoteSlots.ToArray());
            progress.Phase(0.0);
            var staging = Path.Combine(CacheRoot, $"{key}.building-{Guid.NewGuid():N}");
            Directory.CreateDirectory(staging);
            try
            {
                var videoInput = !string.IsNullOrWhiteSpace(videoSpec.FilePath)
                    ? videoSpec.FilePath!
                    : Path.Combine(staging, "video.mp4");
                var audioInput = audioSpec == null
                    ? null
                    : (!string.IsNullOrWhiteSpace(audioSpec.FilePath) ? audioSpec.FilePath! : Path.Combine(staging, "audio.m4a"));

                var downloadTasks = new List<Task>();
                if (string.IsNullOrWhiteSpace(videoSpec.FilePath))
                {
                    downloadTasks.Add(Task.Run(async () =>
                    {
                        Logger.i(nameof(LocalHls), $"Downloading video source for AirPlay HLS ({video.Width}x{video.Height})...");
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        await DownloadToFileAsync(videoSpec, videoInput, cancellationToken, p => progress.Download("video", p));
                        Logger.i(nameof(LocalHls), $"Video source downloaded in {sw.Elapsed.TotalSeconds:F1}s ({new FileInfo(videoInput).Length / 1024 / 1024} MB)");
                    }, cancellationToken));
                }
                if (audioSpec != null && string.IsNullOrWhiteSpace(audioSpec.FilePath))
                {
                    var audioPath = audioInput!;
                    downloadTasks.Add(Task.Run(async () =>
                    {
                        Logger.i(nameof(LocalHls), "Downloading audio source for AirPlay HLS...");
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        await DownloadToFileAsync(audioSpec, audioPath, cancellationToken, p => progress.Download("audio", p));
                        Logger.i(nameof(LocalHls), $"Audio source downloaded in {sw.Elapsed.TotalSeconds:F1}s ({new FileInfo(audioPath).Length / 1024} KB)");
                    }, cancellationToken));
                }
                if (downloadTasks.Count > 0)
                    await Task.WhenAll(downloadTasks);
                progress.Phase(0.9);

                cancellationToken.ThrowIfCancellationRequested();
                var playlist = Path.Combine(staging, "index.m3u8");
                var args = new List<string>
                {
                    "-hide_banner", "-nostdin", "-y",
                    "-i", videoInput
                };
                if (audioInput != null)
                    args.AddRange(new[] { "-i", audioInput });
                args.AddRange(new[] { "-map", "0:v:0" });
                args.AddRange(audioInput != null ? new[] { "-map", "1:a:0" } : new[] { "-map", "0:a?" });
                args.AddRange(new[]
                {
                    "-c", "copy",
                    "-f", "hls",
                    "-hls_time", "6",
                    "-hls_playlist_type", "vod",
                    "-hls_flags", "independent_segments",
                    "-hls_segment_type", "fmp4",
                    "-hls_fmp4_init_filename", "init.mp4",
                    "-hls_segment_filename", Path.Combine(staging, "seg_%05d.m4s"),
                    playlist
                });
                var ffmpegSw = System.Diagnostics.Stopwatch.StartNew();
                var exitCode = await Task.Run(() => FFMPEG.ExecuteSafe(args.ToArray(), print: false), cancellationToken);
                if (exitCode != 0 || !File.Exists(playlist))
                    throw new InvalidOperationException($"Could not prepare the AirPlay HLS stream (ffmpeg exit code {exitCode}).");
                Logger.i(nameof(LocalHls), $"Remuxed to HLS in {ffmpegSw.Elapsed.TotalSeconds:F2}s");
                progress.Phase(0.98);

                // Inputs are no longer needed after remuxing.
                TryDeleteFile(videoInput.StartsWith(staging, StringComparison.Ordinal) ? videoInput : null);
                TryDeleteFile(audioInput != null && audioInput.StartsWith(staging, StringComparison.Ordinal) ? audioInput : null);

                File.WriteAllText(Path.Combine(staging, "meta.json"), JsonSerializer.Serialize(meta));
                File.WriteAllText(Path.Combine(staging, ".ready"), "");
                if (Directory.Exists(cacheDir))
                    Directory.Delete(cacheDir, true);
                Directory.Move(staging, cacheDir);
            }
            catch
            {
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
                throw;
            }

            Entries[key] = meta;
            progress.Phase(1.0);
            return meta;
        }
            finally
            {
                cacheLock?.Dispose();
                gate.Release();
            }
        }
        finally
        {
            unsubscribeProgress?.Invoke();
        }
    }

    private sealed class StreamingSession
    {
        public string Key = "";
        public string Directory = "";
        public PreparedHls Meta = null!;
        public CancellationTokenSource Cts = new();
        public TaskCompletionSource<bool> ReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? RunTask;
        public IDisposable? CacheLock;
        public string SourceToken = "";
        public int CastingPort;
        public bool Ready;
        public Exception? DownloadError;
    }

    private sealed class StreamingSource
    {
        public string Slot { get; }
        public string FilePath { get; }
        public long TotalLength { get; }
        public int ChunkSize { get; }
        public int ChunkCount { get; }
        public Task DownloadTask { get; private set; } = Task.CompletedTask;
        public CancellationToken SessionToken => _sessionToken;

        private readonly TaskCompletionSource<bool>[] _chunks;
        private readonly CancellationToken _sessionToken;

        public StreamingSource(string slot, string filePath, long totalLength, int chunkSize, CancellationToken sessionToken)
        {
            Slot = slot;
            FilePath = filePath;
            TotalLength = totalLength;
            ChunkSize = chunkSize;
            ChunkCount = (int)((totalLength + chunkSize - 1) / chunkSize);
            _chunks = new TaskCompletionSource<bool>[ChunkCount];
            for (int i = 0; i < ChunkCount; i++)
                _chunks[i] = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _sessionToken = sessionToken;
        }

        public void Start(InputSpec spec, string finalUrl, Action<double>? onProgress)
        {
            DownloadTask = Task.Run(() => DownloadLoopAsync(spec, finalUrl, onProgress), _sessionToken);
            _ = DownloadTask.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully)
                    return;
                var ex = t.Exception?.GetBaseException()
                    ?? (t.IsCanceled ? new OperationCanceledException(_sessionToken) : new IOException($"Downloading {Slot} source failed."));
                for (int i = 0; i < _chunks.Length; i++)
                {
                    var tcs = _chunks[i];
                    if (tcs.Task.IsCompleted) continue;
                    if (ex is OperationCanceledException)
                        tcs.TrySetCanceled();
                    else
                        tcs.TrySetException(ex);
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private async Task DownloadLoopAsync(InputSpec spec, string finalUrl, Action<double>? onProgress)
        {
            using (var fs = new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                fs.SetLength(TotalLength);
                await fs.FlushAsync(_sessionToken).ConfigureAwait(false);
            }

            using var gate = new SemaphoreSlim(MaxWorkers);
            long completedBytes = 0;
            var tasks = new List<Task>(ChunkCount);
            for (int i = 0; i < ChunkCount; i++)
            {
                int index = i;
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        await gate.WaitAsync(_sessionToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _chunks[index].TrySetException(ex);
                        throw;
                    }
                    try
                    {
                        long start = (long)index * ChunkSize;
                        long end = Math.Min(start + ChunkSize - 1, TotalLength - 1);
                        await DownloadChunkAsync(spec, finalUrl, start, end, FilePath, _sessionToken).ConfigureAwait(false);
                        _chunks[index].TrySetResult(true);
                        var completed = Interlocked.Add(ref completedBytes, end - start + 1);
                        onProgress?.Invoke(Math.Min(1.0, (double)completed / TotalLength));
                    }
                    catch (Exception ex)
                    {
                        _chunks[index].TrySetException(ex);
                        throw;
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, _sessionToken));
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
            onProgress?.Invoke(1.0);
        }

        public async Task WaitForChunkAsync(int chunkIndex, CancellationToken cancellationToken)
        {
            if (chunkIndex < 0 || chunkIndex >= ChunkCount)
                return;
            await _chunks[chunkIndex].Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static long GetLocalFileLength(string? path)
    {
        try { return !string.IsNullOrEmpty(path) && File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return 0; }
    }

    private static string BuildSourceUrl(int port, string sourceToken, string slot)
        => $"http://127.0.0.1:{port}/internal/AirPlaySource/{sourceToken}/{slot}";

    private static async Task<bool> IsProgressiveMp4Async(InputSpec spec, string finalUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            var (resp, _) = await SendRangeAsync(spec, "bytes=0-65535", cts.Token).ConfigureAwait(false);
            using (resp)
            {
                if (resp.StatusCode != HttpStatusCode.PartialContent && resp.StatusCode != HttpStatusCode.OK)
                    return false;
                await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                var buffer = new byte[65536];
                int total = 0;
                while (total < buffer.Length)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cts.Token).ConfigureAwait(false);
                    if (read <= 0) break;
                    total += read;
                }
                return HasMoovAtFront(buffer, total);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.w(nameof(LocalHls), "Could not inspect MP4 header for progressive streaming: " + ex.Message);
            return false;
        }
    }

    private static bool HasMoovAtFront(byte[] data, int length)
    {
        int pos = 0;
        while (pos + 8 <= length)
        {
            long size = ((uint)data[pos] << 24) | ((uint)data[pos + 1] << 16) | ((uint)data[pos + 2] << 8) | data[pos + 3];
            string type = Encoding.ASCII.GetString(data, pos + 4, 4);
            int header = 8;
            if (size == 1)
            {
                if (pos + 16 > length) return false;
                ulong large = 0;
                for (int i = 0; i < 8; i++)
                    large = (large << 8) | data[pos + 8 + i];
                if (large > int.MaxValue) return false;
                size = (long)large;
                header = 16;
            }
            else if (size == 0)
            {
                return type == "moov";
            }
            if (size < header)
                return false;
            if (type == "moov")
                return true;
            if (type == "mdat" || type == "moof")
                return false;
            long next = (long)pos + size;
            if (next <= pos || next > length)
                return false;
            pos = (int)next;
        }
        return false;
    }

    private static int CountReadyHlsSegments(string cacheDir, string playlistPath)
    {
        try
        {
            if (!File.Exists(playlistPath) || !File.Exists(Path.Combine(cacheDir, "init.mp4")))
                return 0;
            int count = 0;
            foreach (var line in File.ReadLines(playlistPath))
            {
                var trim = line.Trim();
                if (trim.Length == 0 || trim.StartsWith("#"))
                    continue;
                var candidate = Path.Combine(cacheDir, trim);
                if (File.Exists(candidate) && new FileInfo(candidate).Length > 0)
                    count++;
            }
            return count;
        }
        catch
        {
            return 0;
        }
    }

    private static bool PlaylistHasEndList(string playlistPath)
    {
        try { return File.Exists(playlistPath) && File.ReadAllText(playlistPath).Contains("#EXT-X-ENDLIST", StringComparison.Ordinal); }
        catch { return false; }
    }

    private static void TryAppendEndList(string playlistPath)
    {
        try
        {
            if (!File.Exists(playlistPath)) return;
            var content = File.ReadAllText(playlistPath);
            if (content.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal)) return;
            var tmp = playlistPath + ".manual.tmp";
            File.WriteAllText(tmp, content.TrimEnd() + "\n#EXT-X-ENDLIST\n");
            File.Move(tmp, playlistPath, true);
        }
        catch { }
    }

    private static async Task<StreamingSession?> TryStartProgressiveAsync(
        string key, string cacheDir, IVideoSource video, IAudioSource? audio,
        InputSpec videoSpec, InputSpec? audioSpec, PreparedHls meta, IDisposable cacheLock,
        KeyProgress progressHub, CancellationToken cancellationToken)
    {
        bool videoRemote = string.IsNullOrWhiteSpace(videoSpec.FilePath);
        bool audioRemote = audioSpec != null && string.IsNullOrWhiteSpace(audioSpec.FilePath);
        if (!videoRemote && !audioRemote)
            return null;

        ProbeResult videoProbe = videoRemote
            ? await ProbeAsync(videoSpec, cancellationToken).ConfigureAwait(false)
            : new ProbeResult(GetLocalFileLength(videoSpec.FilePath), true, "");
        ProbeResult? audioProbe = audioSpec == null
            ? null
            : (audioRemote
                ? await ProbeAsync(audioSpec, cancellationToken).ConfigureAwait(false)
                : new ProbeResult(GetLocalFileLength(audioSpec.FilePath), true, ""));

        if (videoRemote)
        {
            if (!videoProbe.RangeSupported || videoProbe.TotalLength <= 0)
                return null;
            if (videoProbe.TotalLength > MaxSourceBytes)
                return null;
            if (!await IsProgressiveMp4Async(videoSpec, videoProbe.FinalUrl, cancellationToken).ConfigureAwait(false))
                return null;
        }
        if (audioSpec != null && audioRemote)
        {
            if (audioProbe == null || !audioProbe.RangeSupported || audioProbe.TotalLength <= 0)
                return null;
            if (audioProbe.TotalLength > MaxSourceBytes)
                return null;
            if (!await IsProgressiveMp4Async(audioSpec, audioProbe.FinalUrl, cancellationToken).ConfigureAwait(false))
                return null;
        }

        long totalRemoteBytes = (videoRemote ? videoProbe.TotalLength : 0)
            + (audioRemote ? audioProbe!.TotalLength : 0);
        bool longEnough = video.Duration >= ProgressiveMinDurationSeconds
            || totalRemoteBytes >= ProgressiveMinSourceBytes;
        if (!longEnough)
            return null;

        var available = GetAvailableFreeBytes(CacheRoot);
        if (totalRemoteBytes > 0 && available > 0 && totalRemoteBytes > Math.Max(0, available - MinFreeBytes))
        {
            Logger.w(nameof(LocalHls), $"Not enough free temporary disk space for progressive AirPlay stream ({totalRemoteBytes / (1024.0 * 1024.0):F0} MB needed, {available / (1024.0 * 1024.0):F0} MB available).");
            return null;
        }

        var baseUri = GrayjayCastingServer.Instance.BaseUri;
        if (baseUri == null || baseUri.Port <= 0)
            return null;

        if (Directory.Exists(cacheDir))
            Directory.Delete(cacheDir, true);
        Directory.CreateDirectory(cacheDir);

        meta.IsStreaming = true;
        meta.IsComplete = false;
        meta.LastAccessTicks = DateTime.UtcNow.Ticks;
        var session = new StreamingSession
        {
            Key = key,
            Directory = cacheDir,
            Meta = meta,
            CacheLock = cacheLock,
            SourceToken = Guid.NewGuid().ToString("N"),
            CastingPort = baseUri.Port
        };
        StreamingSessions[key] = session;
        session.RunTask = Task.Run(() => RunProgressiveSessionAsync(
            session, video, audio, videoSpec, audioSpec, videoProbe, audioProbe,
            videoRemote, audioRemote, progressHub));
        Logger.i(nameof(LocalHls), $"Starting progressive AirPlay HLS for token {key} ({totalRemoteBytes / (1024.0 * 1024.0):F0} MB remote source).");
        return session;
    }

    private static async Task RunProgressiveSessionAsync(
        StreamingSession session, IVideoSource video, IAudioSource? audio,
        InputSpec videoSpec, InputSpec? audioSpec, ProbeResult videoProbe, ProbeResult? audioProbe,
        bool videoRemote, bool audioRemote, KeyProgress progressHub)
    {
        var key = session.Key;
        var cacheDir = session.Directory;
        var token = session.Cts.Token;
        var sources = new List<StreamingSource>();
        var downloadTasks = new List<Task>();
        var addedSourceKeys = new List<string>();
        Task<int>? ffmpegTask = null;
        bool ready = false;
        bool canceled = false;
        Exception? error = null;

        try
        {
            Directory.CreateDirectory(cacheDir);
            string? videoInput = null;
            string? audioInput = null;

            if (videoRemote)
            {
                var source = new StreamingSource("video", Path.Combine(cacheDir, "video.mp4"), videoProbe.TotalLength, StreamingChunkSize, token);
                var sourceKey = $"{session.SourceToken}/video";
                ActiveSources[sourceKey] = source;
                addedSourceKeys.Add(sourceKey);
                sources.Add(source);
                source.Start(videoSpec, videoProbe.FinalUrl, null);
                downloadTasks.Add(source.DownloadTask);
                videoInput = BuildSourceUrl(session.CastingPort, session.SourceToken, "video");
            }
            else
            {
                videoInput = videoSpec.FilePath!;
            }

            if (audioSpec != null)
            {
                if (audioRemote)
                {
                    var source = new StreamingSource("audio", Path.Combine(cacheDir, "audio.m4a"), audioProbe!.TotalLength, StreamingChunkSize, token);
                    var sourceKey = $"{session.SourceToken}/audio";
                    ActiveSources[sourceKey] = source;
                    addedSourceKeys.Add(sourceKey);
                    sources.Add(source);
                    source.Start(audioSpec, audioProbe.FinalUrl, null);
                    downloadTasks.Add(source.DownloadTask);
                    audioInput = BuildSourceUrl(session.CastingPort, session.SourceToken, "audio");
                }
                else
                {
                    audioInput = audioSpec.FilePath!;
                }
            }

            if (string.IsNullOrWhiteSpace(videoInput))
                throw new InvalidOperationException("Progressive AirPlay HLS has no video input.");

            var playlist = Path.Combine(cacheDir, "index.m3u8");
            var args = new List<string> { "-hide_banner", "-nostdin", "-y" };
            void AddInput(string path, bool remote)
            {
                if (remote)
                {
                    args.Add("-seekable");
                    args.Add("0");
                }
                args.Add("-i");
                args.Add(path);
            }
            AddInput(videoInput, videoRemote);
            if (audioInput != null)
                AddInput(audioInput, audioRemote);
            args.AddRange(new[] { "-map", "0:v:0" });
            args.AddRange(audioInput != null ? new[] { "-map", "1:a:0" } : new[] { "-map", "0:a?" });
            args.AddRange(new[]
            {
                "-c", "copy",
                "-f", "hls",
                "-hls_time", "6",
                "-hls_playlist_type", "event",
                "-hls_flags", "independent_segments+temp_file+program_date_time",
                "-hls_segment_type", "fmp4",
                "-hls_fmp4_init_filename", "init.mp4",
                "-hls_segment_filename", Path.Combine(cacheDir, "seg_%05d.m4s"),
                playlist
            });

            Logger.i(nameof(LocalHls), $"Remuxing progressively to EVENT HLS ({key})...");
            var ffmpegLog = new ConcurrentQueue<string>();
            ffmpegTask = FFMPEG.ExecuteSafeAsync(args.ToArray(), token, (line, isError) =>
            {
                if (isError && !string.IsNullOrWhiteSpace(line))
                {
                    ffmpegLog.Enqueue(line);
                    while (ffmpegLog.Count > 12)
                        ffmpegLog.TryDequeue(out _);
                }
            });

            if (downloadTasks.Count > 0)
            {
                var downloadsTask = Task.WhenAll(downloadTasks);
                _ = downloadsTask.ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully) return;
                    session.DownloadError = t.Exception?.GetBaseException()
                        ?? (t.IsCanceled ? new OperationCanceledException(token) : new IOException("AirPlay source download failed."));
                    try { session.Cts.Cancel(); } catch { }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            int lastCount = -1;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (session.DownloadError != null)
                    throw session.DownloadError;
                if (ffmpegTask.IsCompleted)
                {
                    var detail = string.Join(" | ", ffmpegLog.TakeLast(5));
                    var exit = ffmpegTask.Status == TaskStatus.RanToCompletion ? ffmpegTask.Result : -1;
                    throw new InvalidOperationException($"ffmpeg exited before initial AirPlay HLS segments were ready (exit {exit}){(detail.Length > 0 ? ": " + detail : "")}.");
                }
                int count = CountReadyHlsSegments(cacheDir, playlist);
                if (count != lastCount)
                {
                    lastCount = count;
                    progressHub.Report(Math.Min(0.9, count / (double)ProgressiveInitialSegments * 0.9));
                }
                if (count >= ProgressiveInitialSegments)
                    break;
                await Task.Delay(100, token).ConfigureAwait(false);
            }

            session.Meta.LastAccessTicks = DateTime.UtcNow.Ticks;
            Entries[key] = session.Meta;
            ready = true;
            session.Ready = true;
            progressHub.Report(0.95);
            session.ReadyTcs.TrySetResult(true);

            int exitCode = await ffmpegTask.ConfigureAwait(false);
            if (exitCode != 0)
            {
                var detail = string.Join(" | ", ffmpegLog.TakeLast(8));
                throw new InvalidOperationException($"ffmpeg exited with code {exitCode}{(detail.Length > 0 ? ": " + detail : "")}.");
            }
            if (downloadTasks.Count > 0)
                await Task.WhenAll(downloadTasks).ConfigureAwait(false);
            if (!File.Exists(playlist) || !PlaylistHasEndList(playlist))
                throw new InvalidOperationException("ffmpeg finished without completing the AirPlay HLS playlist.");

            session.Meta.IsComplete = true;
            session.Meta.LastAccessTicks = DateTime.UtcNow.Ticks;
            foreach (var source in sources)
                TryDeleteFile(source.FilePath);
            var metaPath = Path.Combine(cacheDir, "meta.json");
            var metaTmp = metaPath + ".tmp";
            File.WriteAllText(metaTmp, JsonSerializer.Serialize(session.Meta));
            File.Move(metaTmp, metaPath, true);
            try { File.WriteAllText(Path.Combine(cacheDir, ".ready"), ""); } catch { }
            progressHub.Report(1.0);
            Logger.i(nameof(LocalHls), $"Progressive AirPlay HLS completed for token {key}.");
        }
        catch (OperationCanceledException)
        {
            if (session.DownloadError != null && session.DownloadError is not OperationCanceledException)
            {
                error = session.DownloadError;
            }
            else
            {
                canceled = true;
                if (session.DownloadError != null)
                    error = session.DownloadError;
                if (!ready)
                    Logger.i(nameof(LocalHls), $"Progressive AirPlay HLS canceled for token {key}.");
            }
        }
        catch (Exception ex)
        {
            error = ex;
            Logger.w(nameof(LocalHls), $"Progressive AirPlay HLS failed for token {key}: {ex.Message}");
        }
        finally
        {
            foreach (var activeKey in addedSourceKeys)
                ActiveSources.TryRemove(activeKey, out _);
            foreach (var source in sources)
                TryDeleteFile(source.FilePath);
            if (!ready || canceled || error != null)
            {
                try { session.Cts.Cancel(); } catch { }
            }
            if (ffmpegTask != null && !ffmpegTask.IsCompleted)
            {
                try { session.Cts.Cancel(); } catch { }
                try { await ffmpegTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
            }
            if (!ready || canceled)
            {
                Entries.TryRemove(key, out _);
                try { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, true); } catch { }
            }
            else if (error != null)
            {
                TryAppendEndList(Path.Combine(cacheDir, "index.m3u8"));
            }
            StreamingSessions.TryRemove(key, out _);
            var lockToDispose = session.CacheLock;
            session.CacheLock = null;
            try { lockToDispose?.Dispose(); } catch { }
            if (!ready)
            {
                if (canceled)
                    session.ReadyTcs.TrySetCanceled();
                else
                    session.ReadyTcs.TrySetException(error ?? new InvalidOperationException("Progressive AirPlay HLS failed."));
            }
        }
    }

    private static void CancelStreamingSession(StreamingSession session)
    {
        try { session.Cts.Cancel(); } catch { }
    }

    public static void CancelStreaming(string token)
    {
        if (!StreamingSessions.TryGetValue(token, out var session))
            return;
        CancelStreamingSession(session);
    }

    public static void CancelAllStreaming()
    {
        foreach (var session in StreamingSessions.Values)
            CancelStreamingSession(session);
    }

    public static async Task ServeSourceAsync(HttpContext context, string token, string slot)
    {
        if (!ActiveSources.TryGetValue($"{token}/{slot}", out var source))
        {
            context.Response.StatusCode = 404;
            return;
        }

        long start = 0;
        long end = source.TotalLength - 1;
        bool hasRange = false;
        var rangeHeader = context.Request.Headers.Range.ToString();
        if (!string.IsNullOrWhiteSpace(rangeHeader))
        {
            var match = Regex.Match(rangeHeader, @"bytes=(\d+)-(\d*)");
            if (match.Success)
            {
                hasRange = true;
                if (!long.TryParse(match.Groups[1].Value, out start))
                {
                    context.Response.StatusCode = 416;
                    return;
                }
                if (match.Groups[2].Value.Length > 0 && long.TryParse(match.Groups[2].Value, out var parsedEnd))
                    end = Math.Min(parsedEnd, source.TotalLength - 1);
            }
        }
        if (start < 0 || start >= source.TotalLength)
        {
            context.Response.StatusCode = 416;
            return;
        }
        if (end < start)
            end = source.TotalLength - 1;

        context.Response.StatusCode = hasRange ? 206 : 200;
        context.Response.Headers["Content-Type"] = slot == "audio" ? "audio/mp4" : "video/mp4";
        context.Response.Headers["Accept-Ranges"] = "bytes";
        if (hasRange)
            context.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{source.TotalLength}";
        else
            context.Response.ContentLength = source.TotalLength;
        if (context.Request.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
            return;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, source.SessionToken);
        try
        {
            using var fs = new FileStream(source.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);
            var buffer = new byte[256 * 1024];
            long pos = start;
            while (pos <= end)
            {
                int chunkIndex = (int)(pos / source.ChunkSize);
                await source.WaitForChunkAsync(chunkIndex, linked.Token).ConfigureAwait(false);
                long chunkStart = (long)chunkIndex * source.ChunkSize;
                long chunkEnd = Math.Min(chunkStart + source.ChunkSize, source.TotalLength);
                long readEnd = Math.Min(chunkEnd, end + 1);
                fs.Seek(pos, SeekOrigin.Begin);
                long remaining = readEnd - pos;
                while (remaining > 0)
                {
                    int toRead = (int)Math.Min(buffer.Length, remaining);
                    int read = await fs.ReadAsync(buffer.AsMemory(0, toRead), linked.Token).ConfigureAwait(false);
                    if (read <= 0)
                        throw new IOException("Unexpected end of streaming source file.");
                    await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), linked.Token).ConfigureAwait(false);
                    pos += read;
                    remaining -= read;
                }
                await context.Response.Body.FlushAsync(linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            try { context.Abort(); } catch { }
        }
        catch (Exception ex)
        {
            Logger.w(nameof(LocalHls), $"Streaming source {slot} failed: {ex.Message}");
            try { context.Abort(); } catch { }
        }
    }

    private sealed class KeyProgress
    {
        private readonly object _lock = new();
        private readonly List<Action<double>> _subscribers = new();
        public double Current { get; private set; }

        public Action Subscribe(Action<double> callback)
        {
            double current;
            lock (_lock)
            {
                _subscribers.Add(callback);
                current = Current;
            }
            try { callback(current); } catch { }
            return () =>
            {
                lock (_lock)
                    _subscribers.Remove(callback);
            };
        }

        public void Report(double value)
        {
            Action<double>[] subscribers;
            lock (_lock)
            {
                Current = Math.Clamp(value, 0, 1);
                subscribers = _subscribers.ToArray();
            }
            foreach (var subscriber in subscribers)
            {
                try { subscriber(Current); } catch { }
            }
        }
    }

    private sealed class ProgressTracker
    {
        private readonly Action<double>? _callback;
        private readonly string[] _slots;
        private readonly Dictionary<string, double> _values = new();
        private readonly object _lock = new();
        private double _last = -1;

        public ProgressTracker(Action<double>? callback, params string[] slots)
        {
            _callback = callback;
            _slots = slots;
        }

        public void Download(string slot, double fraction)
        {
            Action<double>? callback = null;
            double overall = 0;
            lock (_lock)
            {
                _values[slot] = Math.Clamp(fraction, 0, 1);
                if (_slots.Length > 0)
                    overall = _slots.Sum(s => _values.TryGetValue(s, out var v) ? v : 0) / _slots.Length * 0.9;
                if (_last < 0 || overall - _last >= 0.005)
                {
                    _last = overall;
                    callback = _callback;
                }
            }
            if (callback != null)
                callback(overall);
        }

        public void Phase(double value)
        {
            Action<double>? callback = null;
            lock (_lock)
            {
                if (_last < 0 || value >= 1 || value - _last >= 0.005)
                {
                    _last = value;
                    callback = _callback;
                }
            }
            if (callback != null)
                callback(value);
        }
    }

    private static string DescribeSpec(InputSpec? spec)
    {
        if (spec == null) return "";
        var sb = new StringBuilder();
        sb.Append(spec.Url ?? "").Append('\n').Append(spec.FilePath ?? "");
        if (!string.IsNullOrWhiteSpace(spec.FilePath))
        {
            try
            {
                var fi = new FileInfo(spec.FilePath);
                if (fi.Exists)
                    sb.Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks);
            }
            catch { }
        }
        foreach (var header in spec.Headers.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append('\n').Append(header.Key.ToLowerInvariant()).Append('=').Append(header.Value);
        return sb.ToString();
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static async Task DownloadToFileAsync(InputSpec spec, string outputPath, CancellationToken cancellationToken, Action<double>? onProgress = null)
    {
        var (totalLength, rangeSupported, finalUrl) = await ProbeAsync(spec, cancellationToken);
        if (totalLength > MaxSourceBytes)
            throw new InvalidOperationException($"Video source is too large for AirPlay casting ({totalLength / (1024.0 * 1024.0 * 1024.0):F1} GB; limit is {MaxSourceBytes / (1024 * 1024 * 1024)} GB).");
        var available = GetAvailableFreeBytes(CacheRoot);
        if (totalLength > 0 && available > 0 && totalLength > Math.Max(0, available - MinFreeBytes))
            throw new InvalidOperationException($"Not enough free temporary disk space to prepare the AirPlay stream ({totalLength / (1024.0 * 1024.0):F0} MB needed, {available / (1024.0 * 1024.0):F0} MB available).");
        if (!rangeSupported || totalLength <= 0)
        {
            await DownloadSequentialAsync(spec, outputPath, cancellationToken, onProgress);
            return;
        }

        using (var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            fs.SetLength(totalLength);

        var chunks = new List<(long Start, long End)>();
        for (long pos = 0; pos < totalLength; pos += ChunkSize)
            chunks.Add((pos, Math.Min(pos + ChunkSize - 1, totalLength - 1)));

        using var gate = new SemaphoreSlim(MaxWorkers);
        long completedBytes = 0;
        var tasks = chunks.Select(async chunk =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                await DownloadChunkAsync(spec, finalUrl, chunk.Start, chunk.End, outputPath, cancellationToken);
                var completed = Interlocked.Add(ref completedBytes, chunk.End - chunk.Start + 1);
                onProgress?.Invoke(totalLength > 0 ? Math.Min(1.0, (double)completed / totalLength) : 1.0);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        await Task.WhenAll(tasks);
        onProgress?.Invoke(1.0);
    }

    private sealed record ProbeResult(long TotalLength, bool RangeSupported, string FinalUrl);

    private static async Task<ProbeResult> ProbeAsync(InputSpec spec, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            var (resp, finalUrl) = await SendRangeAsync(spec, "bytes=0-0", cts.Token);
            using (resp)
            {
                if (resp.StatusCode == HttpStatusCode.PartialContent)
                {
                    var total = ParseTotalLength(resp);
                    if (total > 0)
                        return new ProbeResult(total, true, finalUrl);
                }
                else if (resp.StatusCode == HttpStatusCode.OK)
                {
                    // Server ignores Range: fall back to a sequential download.
                    var length = resp.Content.Headers.ContentLength ?? 0;
                    return new ProbeResult(length, false, finalUrl);
                }
                else if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    var total = ParseTotalLength(resp);
                    if (total > 0)
                        return new ProbeResult(total, true, finalUrl);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.w(nameof(LocalHls), "Range probe failed: " + ex.Message);
        }

        return new ProbeResult(0, false, spec.Url!);
    }

    private static long ParseTotalLength(HttpResponseMessage resp)
    {
        if (resp.Content.Headers.ContentRange?.Length is long length && length > 0)
            return length;
        var raw = resp.Content.Headers.ContentRange?.ToString();
        if (!string.IsNullOrEmpty(raw))
        {
            var match = Regex.Match(raw, @"/(\d+)\s*$");
            if (match.Success && long.TryParse(match.Groups[1].Value, out var parsed) && parsed > 0)
                return parsed;
        }
        var header = resp.Headers.TryGetValues("Content-Range", out var values) ? string.Join(" ", values) : null;
        if (!string.IsNullOrEmpty(header))
        {
            var match = Regex.Match(header, @"/(\d+)\s*$");
            if (match.Success && long.TryParse(match.Groups[1].Value, out var parsed) && parsed > 0)
                return parsed;
        }
        return 0;
    }

    private static async Task DownloadChunkAsync(InputSpec spec, string finalUrl, long start, long end, string outputPath, CancellationToken cancellationToken)
    {
        var expected = (int)(end - start + 1);
        Exception? lastError = null;
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Prefer the redirect target from probing; fall back to the original URL.
                var url = attempt == 1 && !string.IsNullOrEmpty(finalUrl) ? finalUrl : spec.Url!;
                var chunkSpec = new InputSpec { Url = url, Headers = spec.Headers };
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(90));
                var (resp, _) = await SendRangeAsync(chunkSpec, $"bytes={start}-{end}", cts.Token);
                using (resp)
                {
                    if (resp.StatusCode != HttpStatusCode.PartialContent && resp.StatusCode != HttpStatusCode.OK)
                        throw new IOException($"HTTP {(int)resp.StatusCode}");
                    var data = await resp.Content.ReadAsByteArrayAsync(cts.Token);
                    if (data.Length != expected)
                        throw new IOException($"Expected {expected} bytes, got {data.Length}");
                    using var fs = new FileStream(outputPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 4096, useAsync: true);
                    fs.Seek(start, SeekOrigin.Begin);
                    await fs.WriteAsync(data.AsMemory(), cancellationToken);
                    await fs.FlushAsync(cancellationToken);
                }
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                Logger.w(nameof(LocalHls), $"Chunk {start}-{end} attempt {attempt} failed: {ex.Message}");
                if (attempt < MaxAttempts)
                    await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt), cancellationToken);
            }
        }
        throw new IOException($"Failed to download chunk {start}-{end}: {lastError?.Message}", lastError);
    }

    private static async Task CopyToFileWithLimitAsync(HttpContent content, Stream destination, long maxBytes, long? contentLength, Action<double>? onProgress, CancellationToken ct)
    {
        await using var source = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidOperationException($"Source exceeds the maximum allowed size for AirPlay casting ({maxBytes / (1024 * 1024 * 1024)} GB).");
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            if (contentLength is long cl && cl > 0)
                onProgress?.Invoke(Math.Min(1.0, (double)total / cl));
        }
        onProgress?.Invoke(1.0);
    }

    private static async Task DownloadSequentialAsync(InputSpec spec, string outputPath, CancellationToken cancellationToken, Action<double>? onProgress = null)
    {
        var url = spec.Url!;
        var available = GetAvailableFreeBytes(CacheRoot);
        if (available > 0 && available <= MinFreeBytes)
            throw new InvalidOperationException("Not enough free temporary disk space to prepare the AirPlay stream.");
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromMinutes(30));
                var (resp, _) = await SendRangeAsync(new InputSpec { Url = url, Headers = spec.Headers }, null, cts.Token);
                using (resp)
                {
                    if (resp.StatusCode != HttpStatusCode.OK && resp.StatusCode != HttpStatusCode.PartialContent)
                        throw new IOException($"HTTP {(int)resp.StatusCode}");
                    if (resp.Content.Headers.ContentLength is long contentLength && contentLength > MaxSourceBytes)
                        throw new InvalidOperationException($"Source is too large for AirPlay casting (limit is {MaxSourceBytes / (1024 * 1024 * 1024)} GB).");
                    await using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 81920, useAsync: true);
                    await CopyToFileWithLimitAsync(resp.Content, fs, MaxSourceBytes, resp.Content.Headers.ContentLength, onProgress, cts.Token);
                    await fs.FlushAsync(cancellationToken);
                    onProgress?.Invoke(1.0);
                }
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.w(nameof(LocalHls), $"Sequential download attempt {attempt} failed: {ex.Message}");
                if (attempt < MaxAttempts)
                    await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), cancellationToken);
                else
                    throw;
            }
        }
    }

    private static bool IsSensitiveRedirectHeader(string name)
        => name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
           || name.Equals("Cookie2", StringComparison.OrdinalIgnoreCase)
           || name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
           || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase);

    private static bool IsCrossOrigin(Uri from, Uri to)
        => !string.Equals(from.Scheme, to.Scheme, StringComparison.OrdinalIgnoreCase)
           || !string.Equals(from.Host, to.Host, StringComparison.OrdinalIgnoreCase)
           || from.Port != to.Port;

    private static async Task<(HttpResponseMessage Response, string FinalUrl)> SendRangeAsync(InputSpec spec, string? range, CancellationToken cancellationToken)
    {
        var currentUrl = spec.Url!;
        bool crossOrigin = false;
        for (int redirect = 0; redirect < 6; redirect++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUrl);
            foreach (var header in spec.Headers)
            {
                if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Range", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (crossOrigin && IsSensitiveRedirectHeader(header.Key))
                    continue;
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            if (!string.IsNullOrEmpty(range))
                request.Headers.TryAddWithoutValidation("Range", range);
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");

            var resp = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (resp.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Found or HttpStatusCode.RedirectMethod
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var location = resp.Headers.Location;
                resp.Dispose();
                if (location == null)
                    throw new IOException("Redirect without Location header.");
                var nextUrl = location.IsAbsoluteUri ? location.ToString() : new Uri(new Uri(currentUrl), location).ToString();
                try
                {
                    if (Uri.TryCreate(currentUrl, UriKind.Absolute, out var fromUri)
                        && Uri.TryCreate(nextUrl, UriKind.Absolute, out var toUri)
                        && IsCrossOrigin(fromUri, toUri))
                        crossOrigin = true;
                }
                catch { crossOrigin = true; }
                currentUrl = nextUrl;
                continue;
            }
            return (resp, currentUrl);
        }
        throw new IOException("Too many redirects.");
    }

    public static PreparedHls? GetEntry(string token)
    {
        if (!Entries.TryGetValue(token, out var entry))
            return null;
        Interlocked.Exchange(ref entry.LastAccessTicks, DateTime.UtcNow.Ticks);
        return entry;
    }

    public static string? GetMasterPlaylist(HttpContext context, string token, int subtitleIndex, bool subtitleIsLocal)
    {
        if (!Entries.TryGetValue(token, out var entry))
            return null;
        Interlocked.Exchange(ref entry.LastAccessTicks, DateTime.UtcNow.Ticks);
        var dir = entry.Directory;
        if (!File.Exists(Path.Combine(dir, "index.m3u8")))
            return null;

        var baseUri = $"{context.Request.Scheme}://{context.Request.Host.Value}";
        var state = context.GetState();
        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:7");
        sb.AppendLine("#EXT-X-INDEPENDENT-SEGMENTS");
        if (subtitleIndex >= 0)
        {
            var subsUri = $"{baseUri}/details/SubtitleHLS?subtitleIndex={subtitleIndex}&subtitleIsLocal={(subtitleIsLocal ? "true" : "false")}&windowId={Uri.EscapeDataString(state.WindowID)}";
            sb.AppendLine($"#EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID=\"subs\",NAME=\"Subtitles\",DEFAULT=YES,AUTOSELECT=YES,FORCED=NO,URI=\"{subsUri}\"");
        }
        var codecs = string.Join(",", new[] { entry.VideoCodec, entry.AudioCodec }
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c!.Trim()));
        var bandwidth = Math.Max(entry.Bandwidth, 1_000_000);
        var streamInf = new StringBuilder($"#EXT-X-STREAM-INF:BANDWIDTH={bandwidth},AVERAGE-BANDWIDTH={bandwidth}");
        if (entry.Width > 0 && entry.Height > 0)
            streamInf.Append($",RESOLUTION={entry.Width}x{entry.Height}");
        if (!string.IsNullOrEmpty(codecs))
            streamInf.Append($",CODECS=\"{codecs}\"");
        if (subtitleIndex >= 0)
            streamInf.Append(",SUBTITLES=\"subs\"");
        sb.AppendLine(streamInf.ToString());
        sb.AppendLine($"/details/AirPlayHls/{token}/index.m3u8");
        return sb.ToString();
    }

    public static bool TryGetFile(string token, string file, out string path, out string contentType)
    {
        path = "";
        contentType = "application/octet-stream";
        if (string.IsNullOrEmpty(file) || Path.GetFileName(file) != file)
            return false;
        if (!Entries.TryGetValue(token, out var entry))
            return false;
        Interlocked.Exchange(ref entry.LastAccessTicks, DateTime.UtcNow.Ticks);
        var candidate = Path.Combine(entry.Directory, file);
        if (!File.Exists(candidate))
            return false;
        path = candidate;
        if (file.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            contentType = "application/vnd.apple.mpegurl";
        else if (file.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
            contentType = "video/mp2t";
        else if (file.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            contentType = "video/mp4";
        return true;
    }

    private static void CleanupCache()
    {
        try
        {
            if (!Directory.Exists(CacheRoot)) return;
            var now = DateTime.UtcNow;
            var activeDirs = new HashSet<string>(StreamingSessions.Values.Select(s => s.Directory), StringComparer.Ordinal);
            var infos = new List<(DirectoryInfo Dir, DateTime LastUsed, long Size, bool InUse, bool Building)>();
            foreach (var dir in new DirectoryInfo(CacheRoot).GetDirectories())
            {
                var building = dir.Name.Contains(".building-");
                var activeStreaming = activeDirs.Contains(dir.FullName);
                var hasEntry = Entries.TryGetValue(dir.Name, out var entry);
                var lastUsed = dir.LastWriteTimeUtc;
                if (hasEntry && entry != null)
                {
                    var ticks = Interlocked.Read(ref entry.LastAccessTicks);
                    if (ticks > 0)
                        lastUsed = new DateTime(ticks, DateTimeKind.Utc);
                }
                long size = 0;
                try { size = dir.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); } catch { }
                // Never evict a cache directory the current process is serving.
                var inUse = activeStreaming || (hasEntry && (now - lastUsed) < TimeSpan.FromHours(24));
                infos.Add((dir, lastUsed, size, inUse, building));
            }

            foreach (var info in infos)
            {
                if (info.Building)
                {
                    if (now - info.Dir.LastWriteTimeUtc > TimeSpan.FromHours(24))
                        TryDeleteCacheDir(info.Dir);
                    continue;
                }
                if (!info.InUse && now - info.LastUsed > TimeSpan.FromHours(24))
                    TryDeleteCacheDir(info.Dir);
            }

            var remaining = infos
                .Where(i => i.Dir.Exists)
                .Select(i => (i.Dir, i.LastUsed, i.Size, i.InUse, i.Building,
                    ActualSize: GetDirectorySize(i.Dir)))
                .OrderBy(i => i.LastUsed)
                .ToList();
            long total = remaining.Sum(i => i.ActualSize);
            foreach (var info in remaining)
            {
                if (total <= 3L * 1024 * 1024 * 1024)
                    break;
                if (info.InUse || info.Building)
                    continue;
                if (TryDeleteCacheDir(info.Dir))
                    total -= info.ActualSize;
            }
        }
        catch (Exception ex)
        {
            Logger.w(nameof(LocalHls), "Cache cleanup failed: " + ex.Message);
        }
    }

    private static long GetDirectorySize(DirectoryInfo dir)
    {
        try { return dir.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
        catch { return 0; }
    }

    private static bool TryDeleteCacheDir(DirectoryInfo dir)
    {
        try
        {
            dir.Delete(true);
            if (dir.Name != null)
                Entries.TryRemove(dir.Name, out _);
            return true;
        }
        catch { return false; }
    }
}
