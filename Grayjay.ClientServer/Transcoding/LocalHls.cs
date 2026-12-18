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
    private static readonly HttpClient HttpClient = CreateHttpClient();

    private const int ChunkSize = 2 * 1024 * 1024;
    private const int MaxWorkers = 10;
    private const int MaxAttempts = 5;
    private const long MaxSourceBytes = 8L * 1024 * 1024 * 1024;
    private const long MinFreeBytes = 512L * 1024 * 1024;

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
            if (Entries.TryGetValue(key, out cached) && File.Exists(Path.Combine(cacheDir, "index.m3u8")) && File.Exists(Path.Combine(cacheDir, "meta.json")))
                return cached;

            EnsureCacheRoot();
            CleanupCache();
            cacheLock = await AcquireCacheLockAsync(key, cancellationToken);
            if (Entries.TryGetValue(key, out cached) && File.Exists(Path.Combine(cacheDir, "index.m3u8")) && File.Exists(Path.Combine(cacheDir, "meta.json")))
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
        var streamInf = new StringBuilder($"#EXT-X-STREAM-INF:BANDWIDTH={Math.Max(entry.Bandwidth, 1_000_000)}");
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
            var infos = new List<(DirectoryInfo Dir, DateTime LastUsed, long Size, bool InUse, bool Building)>();
            foreach (var dir in new DirectoryInfo(CacheRoot).GetDirectories())
            {
                var building = dir.Name.Contains(".building-");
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
                var inUse = hasEntry && (now - lastUsed) < TimeSpan.FromHours(24);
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
