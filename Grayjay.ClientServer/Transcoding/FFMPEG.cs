using Grayjay.Desktop.POC;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Grayjay.ClientServer.Transcoding
{
    public static class FFMPEG
    {
        private static Regex _ffmpegVersionRegex = new Regex("ffmpeg version (.*?) Copyright");

        private static bool _isFFMPEGAvailable = false;
        private static string _ffmpegCommand = null;
        private static readonly object _availabilityLock = new();

        public static bool IsFFMPEGAvailable()
        {
            if (_isFFMPEGAvailable)
                return true;
            lock (_availabilityLock)
            {
                if (_isFFMPEGAvailable)
                    return true;
                Logger.i(nameof(FFMPEG), "Determining FFMPEG command");

                string fileName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
                var candidates = new List<string>();

                // Prefer a bundled/local executable when it is actually runnable. Repository checkouts
                // may contain an unhydrated git-lfs pointer named "ffmpeg", which must not shadow the
                // system binary on PATH.
                if (File.Exists(fileName))
                    candidates.Add(Path.GetFullPath(fileName));

                if (OperatingSystem.IsLinux())
                {
                    var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
                    foreach (var dir in pathEnv.Split(':', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var candidate = Path.Combine(dir, fileName);
                        if (File.Exists(candidate) && !candidates.Contains(candidate))
                            candidates.Add(candidate);
                    }
                    foreach (var fallback in new[] { "/usr/bin/ffmpeg", "/usr/sbin/ffmpeg", "/usr/local/bin/ffmpeg" })
                    {
                        if (File.Exists(fallback) && !candidates.Contains(fallback))
                            candidates.Add(fallback);
                    }
                }
                else
                    candidates.Add(fileName);

                foreach (var candidate in candidates)
                {
                    _ffmpegCommand = candidate;
                    Logger.i(nameof(FFMPEG), "Verifying FFMPEG: " + _ffmpegCommand);
                    var version = TryFFMPEGVersion();
                    if (!string.IsNullOrEmpty(version))
                    {
                        Logger.i(nameof(FFMPEG), "FFMPEG Version found: " + version);
                        _isFFMPEGAvailable = true;
                        return true;
                    }
                }

                _isFFMPEGAvailable = false;
                return false;
            }
        }
        private static string TryFFMPEGVersion()
        {
            try
            {
                Logger.i(nameof(FFMPEG), "FFMPEG Command: " + _ffmpegCommand);
                using var p = new Process();
                p.StartInfo.FileName = _ffmpegCommand;
                p.StartInfo.Arguments = "-version";
                p.StartInfo.UseShellExecute = false;
                p.StartInfo.RedirectStandardInput = true;
                p.StartInfo.RedirectStandardOutput = true;
                p.StartInfo.RedirectStandardError = true;
                p.StartInfo.CreateNoWindow = true;
                p.StartInfo.WindowStyle = ProcessWindowStyle.Hidden;
                p.Start();
                var stdoutTask = p.StandardOutput.ReadToEndAsync();
                var stderrTask = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(10000))
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    return null;
                }
                var output = stdoutTask.GetAwaiter().GetResult();
                stderrTask.GetAwaiter().GetResult();
                if (p.ExitCode != 0)
                    return null;
                var match = _ffmpegVersionRegex.Match(output);
                return match.Success ? match.Groups[1].Value : null;
            }
            catch (Exception ex)
            {
                Logger.w(nameof(FFMPEG), "FFMPEG verification failed for '" + _ffmpegCommand + "': " + ex.Message);
                return null;
            }
        }

        public static int Execute(string command, bool print = true)
        {
            var process = ExecuteProcess(command, print);
            process.WaitForExit();
            return process.ExitCode;
        }
        public static int ExecuteSafe(string[] args, bool print = true, Action<string, bool> onLog = null)
        {
            using var process = ExecuteProcessSafe(args, print, onLog);
            process.WaitForExit();
            return process.ExitCode;
        }

        public static async Task<int> ExecuteSafeAsync(string[] args, CancellationToken cancellationToken, Action<string, bool> onLog = null)
        {
            using var process = ExecuteProcessSafe(args, print: false, onLog: onLog);
            using var registration = cancellationToken.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch { }
            });
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                return process.ExitCode;
            }
            catch
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch { }
                return -1;
            }
        }
        /// <summary>Runs FFmpeg with the input files streamed in order to stdin (read it with <c>-i pipe:0</c>).</summary>
        /// <returns>The FFmpeg exit code, or -1 when FFmpeg stopped reading early but still exited with 0.</returns>
        public static int ExecuteSafeWithInputFiles(string[] args, IReadOnlyList<FileInfo> inputFiles)
        {
            using var process = ExecuteProcessSafe(args, true);
            bool inputClosedEarly = false;
            try
            {
                Stream input = process.StandardInput.BaseStream;
                byte[] buffer = new byte[81920];
                foreach (FileInfo inputFile in inputFiles)
                {
                    using FileStream source = inputFile.OpenRead();
                    int bytesRead;
                    while (!inputClosedEarly && (bytesRead = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        try
                        {
                            input.Write(buffer, 0, bytesRead);
                        }
                        catch (IOException)
                        {
                            //FFmpeg closed its stdin, its exit code tells why
                            inputClosedEarly = true;
                        }
                    }
                    if (inputClosedEarly)
                    {
                        break;
                    }
                }
            }
            finally
            {
                try
                {
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    inputClosedEarly = true;
                }
                process.WaitForExit();
            }

            if (inputClosedEarly && process.ExitCode == 0)
            {
                Logger.w(nameof(FFMPEG), "FFmpeg exited before reading all input");
                return -1;
            }
            return process.ExitCode;
        }
        public static bool ExecuteWithTimeout(string command, TimeSpan max, bool print = true)
        {
            var process = ExecuteProcess(command, print);

            Task delay = Task.Delay(max);
            int index = Task.WaitAny(Task.Run(() => process.WaitForExit()), delay);
            if (index == 1)
            {
                process.Kill();
                return false;
            }
            return true;
        }

        private static Process ExecuteProcessSafe(string[] args, bool print = true, Action<string, bool> onLog = null)
        {
            if (!IsFFMPEGAvailable())
                throw new InvalidOperationException("Ffmpeg not present");
            Process process = new Process();
            process.StartInfo.FileName = _ffmpegCommand;
            foreach (var arg in args)
                process.StartInfo.ArgumentList.Add(arg);
            if (print)
            {
                process.StartInfo.UseShellExecute = false;
                process.StartInfo.RedirectStandardInput = true;
                process.StartInfo.RedirectStandardOutput = true;
                process.StartInfo.RedirectStandardError = true;
                if (onLog == null)
                {
                    process.OutputDataReceived += (sender, args) => Logger.i(nameof(FFMPEG), args.Data);
                    process.ErrorDataReceived += (sender, args) => Logger.i(nameof(FFMPEG), args.Data);
                }
                else
                {
                    process.OutputDataReceived += (sender, args) =>
                    {
                        Logger.i(nameof(FFMPEG), args.Data);
                        onLog(args.Data, false);
                    };
                    process.ErrorDataReceived += (sender, args) =>
                    {
                        Logger.i(nameof(FFMPEG), args.Data);
                        onLog(args.Data, true);
                    };
                }
            }
            else
            {
                process.StartInfo.UseShellExecute = true;
                process.StartInfo.WindowStyle = ProcessWindowStyle.Hidden;
                if (onLog != null)
                {
                    //Redirection requires UseShellExecute to be off
                    process.StartInfo.UseShellExecute = false;
                    process.StartInfo.CreateNoWindow = true;
                    process.StartInfo.RedirectStandardOutput = true;
                    process.StartInfo.RedirectStandardError = true;
                    process.OutputDataReceived += (sender, args) => onLog(args.Data, false);
                    process.ErrorDataReceived += (sender, args) => onLog(args.Data, true);
                }
            }
            process.Start();
            if (print || onLog != null)
            {
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            return process;
        }
        private static Process ExecuteProcess(string command, bool print = true, Action<string, bool> onLog = null)
        {
            if (!IsFFMPEGAvailable())
                throw new InvalidOperationException("Ffmpeg not present");
            Process process = new Process();
            process.StartInfo.FileName = _ffmpegCommand;
            process.StartInfo.Arguments = command;
            if (print)
            {
                process.StartInfo.UseShellExecute = false;
                process.StartInfo.RedirectStandardInput = true;
                process.StartInfo.RedirectStandardOutput = true;
                process.StartInfo.RedirectStandardError = true;
                if (onLog == null)
                {
                    process.OutputDataReceived += (sender, args) => Logger.i(nameof(FFMPEG), args.Data);
                    process.ErrorDataReceived += (sender, args) => Logger.i(nameof(FFMPEG), args.Data);
                }
                else
                {
                    process.OutputDataReceived += (sender, args) =>
                    {
                        Logger.i(nameof(FFMPEG), args.Data);
                        onLog(args.Data, false);
                    };
                    process.ErrorDataReceived += (sender, args) =>
                    {
                        Logger.i(nameof(FFMPEG), args.Data);
                        onLog(args.Data, true);
                    };
                }
            }
            else
            {
                process.StartInfo.UseShellExecute = true;
                process.StartInfo.WindowStyle = ProcessWindowStyle.Hidden;
                if (onLog != null)
                {
                    process.StartInfo.RedirectStandardOutput = true;
                    process.StartInfo.RedirectStandardError = true;
                    process.OutputDataReceived += (sender, args) => onLog(args.Data, false);
                    process.ErrorDataReceived += (sender, args) => onLog(args.Data, true);
                }
            }
            process.Start();
            if (print || onLog != null)
            {
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            return process;
        }




    }

    public class FFMPEGSession
    {

    }
}
