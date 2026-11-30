using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EpisodeTools;

/// <summary>
/// Unpacks the embedded scripts and runs them, sending every output line to the Jellyfin log
/// (Dashboard > Logs). A script that ends with an error makes the scheduled task show as failed.
/// </summary>
internal static class ScriptRunner
{
    private const int TailLines = 40;
    private const string SecondsToWaitAfterStop = "30";

    private static ITaskManager? _taskManager;

    /// <summary>
    /// Wired up by the conversion tasks (and the per-show controller) with Jellyfin's
    /// task manager, so a finished apply-mode conversion can queue a library scan.
    /// </summary>
    public static void ConfigureTaskManager(ITaskManager? taskManager)
    {
        if (taskManager is not null)
        {
            _taskManager = taskManager;
        }
    }

    /// <summary>
    /// Runs the rename script. Without <paramref name="apply"/> it only shows what would change.
    /// </summary>
    public static Task RunRenameAsync(ILogger logger, bool apply, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var cfg = GetConfig();
        var args = new List<string>();
        if (apply)
        {
            args.Add("--apply");
        }

        var total = 0;
        foreach (var dir in cfg.EffectiveRenameFolders)
        {
            args.Add(dir);
            total += CountMediaFiles(dir);
        }

        return RunAsync(logger, "python3", "rename_episodes.py", args, total, progress, cancellationToken);
    }

    /// <summary>
    /// Runs the MKV to MP4 script over every configured scan folder. Without <paramref name="apply"/>
    /// it only lists what would be converted. With <paramref name="redo"/> it also re-converts files
    /// whose .mp4 already exists, replacing it after verification. With <paramref name="folderOverride"/>
    /// only that single folder is scanned (per-show conversion from the Shows tab).
    /// </summary>
    public static Task RunConvertAsync(ILogger logger, bool apply, IProgress<double> progress, CancellationToken cancellationToken, bool redo = false, string? folderOverride = null, bool remuxExisting = false, bool repairMp4 = false, bool autoRepairMp4 = false)
    {
        var cfg = GetConfig();
        var args = new List<string>();
        if (apply)
        {
            args.Add("--apply");
            if (redo)
            {
                args.Add("--redo");
                logger.LogWarning("[Episode Tools] Re-convert run: existing .mp4 files will be REPLACED (only after the new file passes verification).");
            }

            if (remuxExisting)
            {
                args.Add("--remux-existing");
                logger.LogInformation("[Episode Tools] Re-muxing existing .mp4 files that have no .mkv source (settings re-applied, subtitles cleaned, replaced after verification).");
            }

            if (repairMp4)
            {
                args.Add("--repair-mp4");
                logger.LogInformation("[Episode Tools] Mobile repair mode: existing .mp4 files are checked for Direct-Play problems (index at the end, hev1 tag, bin_data streams) and repaired losslessly; clean files are skipped instantly.");
            }

            if (autoRepairMp4 || cfg.AutoRepairNewMp4s)
            {
                args.Add("--auto-repair-mp4");
                logger.LogInformation("[Episode Tools] Auto mobile repair: every new .mp4 created by this run is probed after creation and losslessly repaired in place if it would fail Direct Play on mobile (faststart + hvc1). Already-clean output skips instantly.");
            }

            if (cfg.DeleteOriginalsAfterConvert)
            {
                args.Add("--delete-originals");
                logger.LogWarning("[Episode Tools] Settings say: delete each .mkv after its .mp4 has been checked.");
            }
        }

        if (cfg.DropSignsSongs)
        {
            args.Add("--drop-signs-songs");
        }

        if (cfg.DropGarbageSubs)
        {
            args.Add("--drop-garbage-subs");
        }

        var minFree = cfg.MinFreeSpaceGb;
        if (minFree > 0)
        {
            args.Add("--min-free-gb");
            args.Add(minFree.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (cfg.ConvertUnusualAudioToAac)
        {
            args.Add("--audio-to-aac");
            if (apply && cfg.DeleteOriginalsAfterConvert)
            {
                logger.LogWarning("[Episode Tools] Audio such as DTS/TrueHD/FLAC becomes AAC. Together with deleting the .mkv, the original audio is gone for good.");
            }
        }

        if (!cfg.FaststartOptimize)
        {
            args.Add("--no-faststart");
            if (apply)
            {
                logger.LogInformation("[Episode Tools] Settings say: skip the faststart optimization (faster, fewer writes). Jellyfin streams fine without it.");
            }
        }

        // A fresh report for every run; the report page in the dashboard reads it.
        var reportPath = Path.Combine(
            Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools"),
            "convert-report.txt");
        try
        {
            if (File.Exists(reportPath))
            {
                File.Delete(reportPath);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Episode Tools] Could not reset the convert report file.");
        }

        args.Add("--report");
        args.Add(reportPath);

        // Per-show subtitle/audio preferences, read by the script to select and flag tracks.
        var prefsPath = Path.Combine(
            Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools"),
            "show-prefs.txt");
        try
        {
            var prefs = new StringBuilder();
            foreach (var pref in cfg.ShowPreferences ?? new List<ShowPreference>())
            {
                var show = (pref.Show ?? string.Empty).Trim();
                if (show.Length == 0)
                {
                    continue;
                }

                prefs.Append(show.Replace('\t', ' '))
                    .Append('\t').Append((pref.SubtitleLanguage ?? string.Empty).Trim())
                    .Append('\t').Append((pref.AudioLanguage ?? string.Empty).Trim())
                    .Append('\t').Append((pref.AudioFallback ?? string.Empty).Trim())
                    .Append('\n');
            }

            Directory.CreateDirectory(Path.GetDirectoryName(prefsPath)!);
            File.WriteAllText(prefsPath, prefs.ToString(), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Episode Tools] Could not write the show preferences file; conversion will use keep-all behavior.");
        }

        args.Add("--prefs");
        args.Add(prefsPath);

        // Playback guard: when enabled, the script waits between files while this flag
        // file says "paused"; a watchdog in RunAsync keeps the file current.
        string? pauseFlagPath = null;
        if (apply && cfg.PauseWhenPlayback)
        {
            pauseFlagPath = Path.Combine(
                Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools"),
                "pause-flag.txt");
            args.Add("--pause-flag");
            args.Add(pauseFlagPath);
        }

        var total = 0;
        var folders = new List<string>(cfg.EffectiveConvertFolders);
        if (!string.IsNullOrWhiteSpace(folderOverride))
        {
            folders.Clear();
            folders.Add(folderOverride);
        }

        foreach (var dir in folders)
        {
            args.Add(dir);
            total += CountMkvFiles(dir);
        }

        var runType = repairMp4 ? "repair-mp4" : (redo ? "convert-redo" : "convert");
        return RunAsync(
            logger, "bash", "convert_mkv_to_mp4.sh", args, total, progress, cancellationToken,
            notifyApply: apply, pauseFlagPath: pauseFlagPath, runType: runType);
    }

    /// <summary>
    /// Runs the subtitle check script: reports subtitle tracks that look like signs/songs/lyrics,
    /// lyrics-heavy content or broken timing. Changes nothing.
    /// </summary>
    public static Task RunSubCheckAsync(ILogger logger, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var cfg = GetConfig();
        var args = new List<string>();

        var reportPath = Path.Combine(
            Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools"),
            "subcheck-report.txt");
        try
        {
            if (File.Exists(reportPath))
            {
                File.Delete(reportPath);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Episode Tools] Could not reset the subtitle check report file.");
        }

        args.Add("--report");
        args.Add(reportPath);

        var folders = new List<string>(cfg.EffectiveRenameFolders);
        foreach (var dir in cfg.EffectiveConvertFolders)
        {
            if (!folders.Contains(dir, StringComparer.OrdinalIgnoreCase))
            {
                folders.Add(dir);
            }
        }

        // Pass settings that affect subcheck results so the cache key includes them.
        // DropGarbageSubs and DropSignsSongs change which tracks are flagged as problems.
        args.Add("--drop-garbage-subs");
        args.Add(cfg.DropGarbageSubs ? "1" : "0");
        args.Add("--drop-signs-songs");
        args.Add(cfg.DropSignsSongs ? "1" : "0");

        var total = 0;
        foreach (var dir in folders)
        {
            args.Add(dir);
            total += CountVideoFiles(dir);
        }

        return RunAsync(logger, "python3", "subcheck.py", args, total, progress, cancellationToken,
            notifyApply: true, runType: "subcheck");
    }

    /// <summary>
    /// Runs the library audit script: duplicate episodes and the largest files, read-only.
    /// </summary>
    public static Task RunAuditAsync(ILogger logger, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var cfg = GetConfig();
        var args = new List<string>();

        var reportPath = Path.Combine(
            Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools"),
            "audit-report.txt");
        try
        {
            if (File.Exists(reportPath))
            {
                File.Delete(reportPath);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Episode Tools] Could not reset the audit report file.");
        }

        args.Add("--report");
        args.Add(reportPath);

        var folders = new List<string>(cfg.EffectiveRenameFolders);
        foreach (var dir in cfg.EffectiveConvertFolders)
        {
            if (!folders.Contains(dir, StringComparer.OrdinalIgnoreCase))
            {
                folders.Add(dir);
            }
        }

        var total = 0;
        foreach (var dir in folders)
        {
            args.Add(dir);
            total += CountVideoFiles(dir);
        }

        return RunAsync(logger, "python3", "audit.py", args, total, progress, cancellationToken,
            notifyApply: true, runType: "audit");
    }

    /// <summary>
    /// Runs the subtitle fetcher script to download missing subtitles for a video file.
    /// </summary>
    public static Task RunFetchSubsAsync(ILogger logger, string videoPath, string? lang = null, string? show = null,
        bool force = false, string? dataDir = null, string? sources = null,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var cfg = GetConfig();
        var workFolder = Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools");

        // Use config defaults when not explicitly provided
        var fetchLang = lang ?? cfg.FetchLanguage;
        var fetchSources = sources ?? cfg.FetchSources;
        var fetchMinRating = cfg.FetchMinRating;
        var fetchConvertToSrt = cfg.SubFetchConvertToSrt;

        // --force is a store_true flag in fetch_subs.py's argparse — pass the flag itself
        // only when true; a bare "--force false" crashes the parse with unrecognized args.
        var args = new List<string>
        {
            "--path", videoPath,
            "--lang", fetchLang,
            "--min-rating", fetchMinRating.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--sources", fetchSources
        };
        if (force)
        {
            args.Add("--force");
        }
        if (fetchConvertToSrt)
        {
            args.Add("--convert-to-srt");
        }
        if (!string.IsNullOrWhiteSpace(show))
        {
            args.Add("--show");
            args.Add(show);
        }
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            args.Add("--data-dir");
            args.Add(dataDir);
        }
        else
        {
            args.Add("--data-dir");
            args.Add(workFolder);
        }

        return RunAsync(logger, "python3", "fetch_subs.py", args, 1, progress ?? new Progress<double>(), cancellationToken,
            jimakuApiKey: cfg.JimakuApiKey);
    }

    /// <summary>
    /// Counts video files (all extensions the scripts handle) for progress reporting.
    /// </summary>
    private static int CountVideoFiles(string dir)
    {
        if (dir.Length == 0)
        {
            return 0;
        }

        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".ts"
        };

        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MatchCasing = MatchCasing.CaseInsensitive
            };
            return Directory.EnumerateFiles(dir, "*", options).Count(f => extensions.Contains(Path.GetExtension(f)));
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static PluginConfiguration GetConfig()
    {
        return Plugin.Instance?.Configuration ?? new PluginConfiguration();
    }

    private static int CountMkvFiles(string dir)
    {
        if (dir.Length == 0)
        {
            return 0;
        }

        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MatchCasing = MatchCasing.CaseInsensitive
            };
            return Directory.EnumerateFiles(dir, "*.mkv", options).Count();
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// Counts the files the rename script considers (video and subtitle extensions), so the
    /// rename task can show a progress bar too.
    /// </summary>
    private static int CountMediaFiles(string dir)
    {
        if (dir.Length == 0)
        {
            return 0;
        }

        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".ts",
            ".srt", ".ass", ".ssa", ".sub", ".idx", ".vtt"
        };

        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MatchCasing = MatchCasing.CaseInsensitive
            };
            return Directory.EnumerateFiles(dir, "*", options).Count(f => extensions.Contains(Path.GetExtension(f)));
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// Writes the embedded script to disk. The file is replaced in one step, so a script that is
    /// already running keeps working. Re-extracts when the embedded resource content has changed
    /// (detected via SHA256 hash comparison).
    /// </summary>
    public static string ExtractScript(string resourceName)
    {
        var baseDir = Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools");
        var dir = Path.Combine(baseDir, "scripts");
        Directory.CreateDirectory(dir);

        var target = Path.Combine(dir, resourceName);
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var hashFile = target + ".hash";

        // Compute hash of embedded resource
        string embeddedHash;
        using (var stream = typeof(ScriptRunner).Assembly.GetManifestResourceStream(resourceName))
        {
            if (stream is null)
            {
                throw new InvalidOperationException("The script " + resourceName + " is missing inside the plugin.");
            }
            using var sha256 = SHA256.Create();
            embeddedHash = Convert.ToHexString(sha256.ComputeHash(stream));
        }

        // Check if extracted file exists and hash matches
        bool shouldExtract = true;
        if (File.Exists(target) && File.Exists(hashFile))
        {
            var storedHash = File.ReadAllText(hashFile).Trim();
            if (storedHash == embeddedHash)
            {
                shouldExtract = false;
            }
        }

        if (shouldExtract)
        {
            using (var stream = typeof(ScriptRunner).Assembly.GetManifestResourceStream(resourceName))
            {
                if (stream is null)
                {
                    throw new InvalidOperationException("The script " + resourceName + " is missing inside the plugin.");
                }

                using var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.CopyTo(file);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    temp,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }

            File.Move(temp, target, true);
            File.WriteAllText(hashFile, embeddedHash);
        }

        return target;
    }

    private static async Task RunAsync(
        ILogger logger,
        string interpreter,
        string resourceName,
        List<string> scriptArgs,
        int totalFiles,
        IProgress<double> progress,
        CancellationToken cancellationToken,
        bool notifyApply = false,
        string? pauseFlagPath = null,
        string? runType = null,
        string? jimakuApiKey = null)
    {
        var scriptPath = ExtractScript(resourceName);

        // The convert script cleans subtitles through its helper; unpack it next to the
        // script so the bash side can find it (it looks for clean_subs.py beside itself).
        if (resourceName == "convert_mkv_to_mp4.sh")
        {
            try
            {
                ExtractScript("clean_subs.py");
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[Episode Tools] Could not unpack clean_subs.py; subtitles convert without cleaning.");
            }
        }

        // "sh -c" lets us set a umask first, so renamed and converted files stay readable for everybody
        // (Jellyfin may run with a strict umask). "$0" is the interpreter, "$@" the script and its arguments.
        var psi = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("umask 0022; exec \"$0\" \"$@\"");
        psi.ArgumentList.Add(interpreter);
        if (interpreter == "python3")
        {
            psi.ArgumentList.Add("-u");
        }

        psi.ArgumentList.Add(scriptPath);
        foreach (var arg in scriptArgs)
        {
            psi.ArgumentList.Add(arg);
        }

        // Jellyfin ships its own ffmpeg in this folder. It is added last, so a normal ffmpeg wins.
        var path = Environment.GetEnvironmentVariable("PATH");
        psi.Environment["PATH"] = string.IsNullOrEmpty(path)
            ? "/usr/local/bin:/usr/bin:/bin:/usr/lib/jellyfin-ffmpeg"
            : path + ":/usr/lib/jellyfin-ffmpeg";
        psi.Environment["PYTHONUTF8"] = "1";
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LANG")))
        {
            psi.Environment["LANG"] = "C.UTF-8";
        }

        // Pass Jimaku API key via environment variable (not CLI arg) for security
        if (!string.IsNullOrWhiteSpace(jimakuApiKey))
        {
            psi.Environment["JIMAKU_API_KEY"] = jimakuApiKey;
        }

        logger.LogInformation("[Episode Tools] Starting: {Interpreter} {Script} {Args}", interpreter, resourceName, string.Join(' ', scriptArgs));
        progress.Report(0);

        // Playback guard for the convert script: a tiny flag file tells bash to wait
        // between files while someone is watching. It starts before the script so the
        // very first file already sees a current state.
        using var watchdog = string.IsNullOrEmpty(pauseFlagPath)
            ? null
            : PlaybackGuard.StartWatchdog(pauseFlagPath, logger, cancellationToken);

        var tail = new Queue<string>();
        var filesSeen = 0;

        void OnLine(string? line)
        {
            if (line is null)
            {
                return;
            }

            logger.LogInformation("[Episode Tools] {Line}", line);
            lock (tail)
            {
                tail.Enqueue(line);
                while (tail.Count > TailLines)
                {
                    tail.Dequeue();
                }
            }

            if (totalFiles > 0 && line.StartsWith("File:", StringComparison.Ordinal))
            {
                var seen = Interlocked.Increment(ref filesSeen);
                progress.Report(Math.Min(99.0, seen * 100.0 / totalFiles));
            }
        }

        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => OnLine(e.Data);
        process.ErrorDataReceived += (_, e) => OnLine(e.Data);

        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException("Could not start /bin/sh: " + ex.Message, ex);
        }

        process.StandardInput.Close();   // the scripts must never wait for typed input
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await StopGracefullyAsync(process, logger).ConfigureAwait(false);
            throw;
        }

        process.WaitForExit();   // makes sure all output lines have been delivered

        var exitCode = process.ExitCode;

        // Queue a library scan when an apply-mode convert produced new files, so Jellyfin
        // picks them up right away. Done before the exit-code check: partially successful
        // runs (some files failed) still converted something worth scanning for.
        if (notifyApply && resourceName == "convert_mkv_to_mp4.sh")
        {
            TryQueueLibraryRefresh(logger, tail);
        }

        if (exitCode == 127)
        {
            throw new InvalidOperationException(
                "'" + interpreter + "' was not found on this server. Install it first (for example: sudo apt install python3 ffmpeg).");
        }

        if (exitCode != 0)
        {
            string lastLines;
            lock (tail)
            {
                lastLines = string.Join(" | ", tail.Skip(Math.Max(0, tail.Count - 5)));
            }

            throw new InvalidOperationException(
                resourceName + " ended with exit code " + exitCode + ". See Dashboard > Logs for details. Last lines: " + lastLines);
        }

        progress.Report(100);
        logger.LogInformation("[Episode Tools] {Script} finished.", resourceName);

        if (notifyApply)
        {
            _ = Task.Run(() => SendWebhookNotificationAsync(logger, runType, tail));
        }
    }

    /// <summary>
    /// Queues Jellyfin's "Scan Media Library" task when the convert run produced at least
    /// one new MP4, so the new files appear immediately instead of waiting for the next
    /// scheduled scan. Best effort: a missing or busy task is logged and skipped.
    /// </summary>
    private static readonly Regex ConvertedRegex = new(@"(\d+) converted", RegexOptions.Compiled);
    private static readonly Regex SkippedRegex = new(@"(\d+) skipped", RegexOptions.Compiled);
    private static readonly Regex FailedRegex = new(@"(\d+) failed", RegexOptions.Compiled);

    private static void TryQueueLibraryRefresh(ILogger logger, Queue<string> tail)
    {
        var taskManager = _taskManager;
        if (taskManager is null)
        {
            return;
        }

        int converted;
        lock (tail)
        {
            converted = tail
                .Select(line => ConvertedRegex.Match(line))
                .Where(m => m.Success)
                .Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
                .LastOrDefault();
        }

        if (converted <= 0)
        {
            return;
        }

        var refresh = taskManager.ScheduledTasks.FirstOrDefault(t =>
            string.Equals(t.ScheduledTask.Key, "RefreshLibrary", StringComparison.OrdinalIgnoreCase));
        if (refresh is null)
        {
            logger.LogInformation(
                "[Episode Tools] {Count} new file(s) converted, but no 'Scan Media Library' task was found for an automatic refresh.",
                converted);
            return;
        }

        if (refresh.State != TaskState.Idle)
        {
            logger.LogInformation(
                "[Episode Tools] {Count} new file(s) converted; a library scan is already running, skipping the extra refresh.",
                converted);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await taskManager.Execute(refresh, new TaskOptions()).ConfigureAwait(false);
                logger.LogInformation(
                    "[Episode Tools] Library scan finished after converting {Count} new file(s).",
                    converted);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[Episode Tools] The library scan after converting did not finish cleanly.");
            }
        });
    }

    /// <summary>
    /// Posts a run summary to the configured webhook when any run finishes.
    /// Failures are logged but never thrown: notifications are best-effort.
    /// </summary>
    private static async Task SendWebhookNotificationAsync(ILogger logger, string? runType, Queue<string> tail)
    {
        try
        {
            var url = (GetConfig().NotifyWebhookUrl ?? string.Empty).Trim();
            if (url.Length == 0)
            {
                return;
            }

            string tailText;
            lock (tail)
            {
                tailText = string.Join(" | ", tail);
            }

            int converted = 0, skipped = 0, failed = 0;
            var m = ConvertedRegex.Match(tailText);
            if (m.Success)
            {
                converted = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            }
            var skippedMatch = SkippedRegex.Match(tailText);
            if (skippedMatch.Success)
            {
                skipped = int.Parse(skippedMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            }
            var failedMatch = FailedRegex.Match(tailText);
            if (failedMatch.Success)
            {
                failed = int.Parse(failedMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            }

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var payload = JsonSerializer.Serialize(new
            {
                eventName = "run-finished",
                runType = runType ?? "task",
                server = Environment.MachineName,
                timestamp = DateTimeOffset.UtcNow.ToString("o"),
                converted,
                skipped,
                failed
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            await client.PostAsync(url, content).ConfigureAwait(false);
            logger.LogInformation(
                "[Episode Tools] Sent run-finished webhook ({RunType}: {Converted} converted, {Skipped} skipped, {Failed} failed).",
                runType ?? "task", converted, skipped, failed);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Episode Tools] Could not send the run-finished webhook.");
        }
    }

    /// <summary>
    /// Politely asks the script to stop (the convert script then removes its half-finished file),
    /// and ends it by force if it takes too long.
    /// </summary>
    private static async Task StopGracefullyAsync(Process process, ILogger logger)
    {
        logger.LogWarning("[Episode Tools] Task cancelled. Stopping the script...");
        try
        {
            var pid = process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            using (var killer = Process.Start(new ProcessStartInfo
            {
                FileName = "/bin/sh",
                ArgumentList = { "-c", "pkill -TERM -P " + pid + " 2>/dev/null; kill -TERM " + pid + " 2>/dev/null; true" },
                UseShellExecute = false,
                CreateNoWindow = true
            }))
            {
                killer?.WaitForExit(3000);
            }

            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(int.Parse(SecondsToWaitAfterStop, System.Globalization.CultureInfo.InvariantCulture)));
            await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "[Episode Tools] Could not stop the script politely.");
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                }
            }
            catch (Exception)
            {
                // already gone
            }
        }
    }
}
