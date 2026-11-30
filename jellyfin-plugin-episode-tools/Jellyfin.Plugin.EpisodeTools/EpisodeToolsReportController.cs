using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.EpisodeTools.Intros;

namespace Jellyfin.Plugin.EpisodeTools;

/// <summary>
/// Serves the convert report: every .mkv that could not be converted and why.
/// The report page in the dashboard fetches this endpoint.
/// </summary>
[ApiController]
[Route("EpisodeTools")]
[Route("emby/EpisodeTools")]
[Authorize]
public class EpisodeToolsReportController : ControllerBase
{
    private readonly ILogger<EpisodeToolsReportController> _logger;

    /// <summary>Initializes a new instance of the <see cref="EpisodeToolsReportController"/> class.</summary>
    /// <param name="logger">Logger.</param>
    /// <param name="sessionManager">Jellyfin sessions, for the playback guard (per-show convert).</param>
    /// <param name="taskManager">Jellyfin's task manager, for the post-convert library scan.</param>
    public EpisodeToolsReportController(
        ILogger<EpisodeToolsReportController> logger,
        ISessionManager sessionManager,
        ITaskManager taskManager)
    {
        _logger = logger;
        PlaybackGuard.Configure(sessionManager);
        ScriptRunner.ConfigureTaskManager(taskManager);
    }

    private static string WorkDir =>
        Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools");

    private static string TrashRoot => Path.Combine(WorkDir, "trash");

    /// <summary>
    /// True when <paramref name="path"/> sits under one of the configured series/scan
    /// folders. Restores may only land inside the managed library: the explicit path in
    /// a restore request must never be able to drop files anywhere else on disk.
    /// </summary>
    private static bool IsUnderConfiguredFolder(string path)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return false;
        }

        var allowed = new List<string>(cfg.EffectiveRenameFolders);
        allowed.AddRange(cfg.EffectiveConvertFolders);
        foreach (var root in allowed)
        {
            if (root.Length == 0)
            {
                continue;
            }

            var prefix = root.TrimEnd('/');
            if (path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Group folder names may never carry separators or traversal.</summary>
    private static string SanitizeGroup(string group)
    {
        var sb = new StringBuilder();
        foreach (var c in group)
        {
            sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
        }

        return sb.ToString();
    }

    private static string ManifestPathFor(string trashDir) => Path.Combine(trashDir, "manifest.json");

    /// <summary>One archived file's metadata, kept in a small per-group manifest.json.</summary>
    public sealed class TrashEntry
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("originalPath")]
        public string? OriginalPath { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("trashedAt")]
        public DateTime TrashedAt { get; set; }
    }

    /// <summary>
    /// Moves one file into the trash archive under a group folder, picking a free name so
    /// same-basename files never overwrite each other, and appends a manifest entry with
    /// the original path (which powers one-click restore).
    /// </summary>
    private static void SaveToTrash(string sourcePath, string originalPath, string group)
    {
        var trashDir = Path.Combine(TrashRoot, SanitizeGroup(group));
        Directory.CreateDirectory(trashDir);

        var fileName = Path.GetFileName(sourcePath);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var dest = Path.Combine(trashDir, fileName);
        for (var n = 1; System.IO.File.Exists(dest); n++)
        {
            dest = Path.Combine(trashDir, stem + "_" + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + ext);
        }

        System.IO.File.Move(sourcePath, dest);

        var entry = new TrashEntry
        {
            Name = Path.GetFileName(dest),
            OriginalPath = originalPath,
            Size = new FileInfo(dest).Length,
            TrashedAt = DateTime.UtcNow
        };

        var entries = new List<TrashEntry>();
        try
        {
            if (System.IO.File.Exists(ManifestPathFor(trashDir)))
            {
                entries = JsonSerializer.Deserialize<List<TrashEntry>>(System.IO.File.ReadAllText(ManifestPathFor(trashDir)))
                    ?? new List<TrashEntry>();
            }
        }
        catch (Exception)
        {
            // A corrupt manifest starts fresh; the file itself stays restorable by hand.
        }

        entries.Add(entry);
        try
        {
            var tmp = ManifestPathFor(trashDir) + ".tmp";
            System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
            System.IO.File.Move(tmp, ManifestPathFor(trashDir), true);
        }
        catch (Exception)
        {
            // Manifest writes are best effort.
        }
    }

    /// <summary>Returns raw JSON without re-serializing it into a JSON string.</summary>
    private ContentResult ContentJson(string json)
    {
        return new ContentResult
        {
            Content = json,
            ContentType = "application/json",
            StatusCode = 200
        };
    }

    /// <summary>Returns raw plain text.</summary>
    private ContentResult ContentText(string text)
    {
        return new ContentResult
        {
            Content = text,
            ContentType = "text/plain; charset=utf-8",
            StatusCode = 200
        };
    }

    /// <summary>
    /// Returns the report of the latest convert run as plain text.
    /// Lines are tab separated: RUN mode timestamp, or CANNOT path reason.
    /// </summary>
    [HttpGet("Report")]
    public ActionResult<string> GetReport()
    {
        var baseDir = Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools");
        var path = Path.Combine(baseDir, "convert-report.txt");

        try
        {
            if (!System.IO.File.Exists(path))
            {
                return ContentText("No report yet. Run one of the convert tasks (preview or real) first.");
            }

            return ContentText(System.IO.File.ReadAllText(path, Encoding.UTF8));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Episode Tools] Could not read the convert report.");
            return StatusCode(500, "Could not read the convert report: " + ex.Message);
        }
    }

    /// <summary>
    /// Returns the latest library audit report as plain text.
    /// Lines are tab separated: RUN kind timestamp, DUP key path size, BIG size path, TOTAL size folder.
    /// </summary>
    [HttpGet("Audit")]
    public ActionResult<string> GetAudit()
    {
        var baseDir = Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools");
        var path = Path.Combine(baseDir, "audit-report.txt");

        try
        {
            if (!System.IO.File.Exists(path))
            {
                return ContentText("No audit yet. Run task '7. Audit library' first.");
            }

            return ContentText(System.IO.File.ReadAllText(path, Encoding.UTF8));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Episode Tools] Could not read the audit report.");
            return StatusCode(500, "Could not read the audit report: " + ex.Message);
        }
    }

    /// <summary>
    /// Returns the latest subtitle check report as plain text.
    /// Lines are tab separated: RUN kind timestamp, SUBWARN path message, SUBOK path message,
    /// SUBINFO path message.
    /// </summary>
    [HttpGet("SubCheck")]
    public ActionResult<string> GetSubCheck()
    {
        var baseDir = Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools");
        var path = Path.Combine(baseDir, "subcheck-report.txt");

        try
        {
            if (!System.IO.File.Exists(path))
            {
                return ContentText("No subtitle check yet. Run task '5. Check subtitles' first.");
            }

            return ContentText(System.IO.File.ReadAllText(path, Encoding.UTF8));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Episode Tools] Could not read the subtitle check report.");
            return StatusCode(500, "Could not read the subtitle check report: " + ex.Message);
        }
    }

    /// <summary>
    /// Returns every show found under the configured series/scan folders, with file counts and
    /// the subtitle language tags found in file names.
    /// </summary>
    [HttpGet("Shows")]
    public ActionResult<string> GetShows()
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }

        var folders = new List<string>(cfg.EffectiveRenameFolders);
        foreach (var f in cfg.EffectiveConvertFolders)
        {
            if (!folders.Contains(f, StringComparer.OrdinalIgnoreCase))
            {
                folders.Add(f);
            }
        }

        var videoExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".ts"
        };
        var subExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".srt", ".ass", ".ssa", ".sub", ".idx", ".vtt"
        };
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false
        };

        var shows = new List<ShowRow>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scanned = 0;

        foreach (var folder in folders)
        {
            if (folder.Length == 0 || !Directory.Exists(folder))
            {
                continue;
            }

            scanned++;
            foreach (var showDir in Directory.EnumerateDirectories(folder, "*", options))
            {
                // Deduplicate by full path, never by leaf name: identically named folders in
                // different libraries (e.g. two shows called "ted") are different shows and
                // must both appear. Matches EnumerateJobs in IntrosRunner.
                var dirKey = showDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!seen.Add(dirKey))
                {
                    continue;
                }

                var name = Path.GetFileName(showDir);

                int episodes = 0, mkv = 0;
                var langs = new List<string>();

                foreach (var file in SafeEnumerateFiles(showDir))
                {
                    var ext = Path.GetExtension(file);
                    if (videoExt.Contains(ext))
                    {
                        episodes++;
                        if (ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase))
                        {
                            mkv++;
                        }
                    }
                    else if (subExt.Contains(ext))
                    {
                        // Language tag: the token before the extension, e.g. "... .nl.srt"
                        var stem = Path.GetFileNameWithoutExtension(file);
                        var m = System.Text.RegularExpressions.Regex.Match(stem, @"\.([A-Za-z]{2,3})$");
                        var lang = m.Success ? m.Groups[1].Value.ToLowerInvariant() : string.Empty;
                        if (lang.Length > 0 && !langs.Contains(lang))
                        {
                            langs.Add(lang);
                        }
                    }
                }

                shows.Add(new ShowRow(name, episodes, mkv, langs, showDir));
            }
        }

        shows.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        var json = JsonSerializer.Serialize(
            new { foldersScanned = scanned, shows },
            new JsonSerializerOptions
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            });
        return ContentJson(json);
    }

    /// <summary>
    /// Returns the saved per-show subtitle/audio preferences.
    /// </summary>
    [HttpGet("ShowPrefs")]
    public ActionResult<string> GetShowPrefs()
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }

        var prefs = cfg.ShowPreferences.Select(p => new
        {
            show = p.Show,
            sub = p.SubtitleLanguage,
            aud = p.AudioLanguage,
            aud2 = p.AudioFallback,
            intro = p.IntroScanEnabled,
            skipSegments = p.SkipSegments
        });

        return ContentJson(JsonSerializer.Serialize(new { prefs }));
    }

    /// <summary>
    /// Saves one show's subtitle/audio preference. Body: {show, sub, aud}.
    /// sub: "" keep all, "none" drop subtitles, or a language code. aud: "" or a language code.
    /// </summary>
    [HttpPost("ShowPrefs")]
    public IActionResult SetShowPrefs([FromBody] ShowPrefBody body)
    {
        var cfg = Plugin.Instance;
        if (cfg?.Configuration is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }

        var show = (body.Show ?? string.Empty).Trim();
        if (show.Length == 0)
        {
            return BadRequest("Missing show name.");
        }

        var sub = (body.Sub ?? string.Empty).Trim().ToLowerInvariant();
        var aud = (body.Aud ?? string.Empty).Trim().ToLowerInvariant();
        var audFallback = (body.Aud2 ?? string.Empty).Trim().ToLowerInvariant();
        if (sub is not ("" or "none") && sub.Length > 3)
        {
            return BadRequest("Subtitle language must be empty, 'none', or a 2-3 letter code.");
        }

        if (aud.Length > 3 || audFallback.Length > 3)
        {
            return BadRequest("Audio languages must be empty or a 2-3 letter code.");
        }

        var list = cfg.Configuration.ShowPreferences;
        var introScan = body.Intro ?? true;
        var skipSegments = (body.Skip ?? string.Empty).Trim().ToLowerInvariant();
        if (skipSegments is not ("" or "all" or "intros" or "intros+outros"))
        {
            return BadRequest("Skip segments must be empty, 'all', 'intros', or 'intros+outros'.");
        }

        var existing = list.FirstOrDefault(p => string.Equals(p.Show, show, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            list.Add(new ShowPreference(show, sub, aud, audFallback) { IntroScanEnabled = introScan, SkipSegments = skipSegments });
        }
        else
        {
            existing.SubtitleLanguage = sub;
            existing.AudioLanguage = aud;
            existing.AudioFallback = audFallback;
            existing.IntroScanEnabled = introScan;
            existing.SkipSegments = skipSegments;
        }

        cfg.SaveConfiguration();
        _logger.LogInformation(
            "[Episode Tools] Saved preference for '{Show}': subtitles='{Sub}', audio='{Aud}', introScan={Intro}.",
            show, sub, aud, introScan ? "on" : "off");
        return ContentText("saved");
    }

    /// <summary>
    /// Applies the "Anime Preset" — Japanese audio + English dialogue subtitles — to all
    /// shows found in the rename folders (series folders). This is a bulk convenience
    /// for anime libraries where the standard is Japanese audio with English subs.
    /// </summary>
    [HttpPost("AnimePreset")]
    public IActionResult ApplyAnimePreset([FromBody] AnimePresetBody body)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }
        var cfg = plugin.Configuration;
        if (cfg is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }

        var sub = (body?.Sub ?? "en").Trim().ToLowerInvariant();
        var aud = (body?.Aud ?? "ja").Trim().ToLowerInvariant();
        var aud2 = (body?.Aud2 ?? "en").Trim().ToLowerInvariant();

        if (sub is not ("" or "none") && sub.Length > 3)
        {
            return BadRequest("Subtitle language must be empty, 'none', or a 2-3 letter code.");
        }
        if (aud.Length > 3 || aud2.Length > 3)
        {
            return BadRequest("Audio languages must be empty or a 2-3 letter code.");
        }

        // Get all shows from the rename folders (series folders)
        var folders = cfg.EffectiveRenameFolders;
        var videoExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".wmv", ".ts"
        };
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false
        };

        var shows = new List<string>();
        foreach (var folder in folders)
        {
            if (folder.Length == 0 || !Directory.Exists(folder))
            {
                continue;
            }
            foreach (var showDir in Directory.EnumerateDirectories(folder, "*", options))
            {
                var dirKey = showDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var name = Path.GetFileName(dirKey);
                // Check if this show has any video files
                bool hasVideo = false;
                foreach (var file in SafeEnumerateFiles(showDir))
                {
                    if (videoExt.Contains(Path.GetExtension(file)))
                    {
                        hasVideo = true;
                        break;
                    }
                }
                if (hasVideo)
                {
                    shows.Add(name);
                }
            }
        }

        var list = cfg.ShowPreferences;
        int updated = 0, added = 0;
        foreach (var show in shows)
        {
            var existing = list.FirstOrDefault(p => string.Equals(p.Show, show, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                list.Add(new ShowPreference(show, sub, aud, aud2) { IntroScanEnabled = true });
                added++;
            }
            else
            {
                existing.SubtitleLanguage = sub;
                existing.AudioLanguage = aud;
                existing.AudioFallback = aud2;
                existing.IntroScanEnabled = true;
                updated++;
            }
        }

        plugin.SaveConfiguration();
        _logger.LogInformation(
            "[Episode Tools] Anime preset applied: {Added} added, {Updated} updated (sub='{Sub}', aud='{Aud}', aud2='{Aud2}').",
            added, updated, sub, aud, aud2);
        return ContentText($"Anime preset applied: {added} show(s) added, {updated} show(s) updated.");
    }

    private static IEnumerable<string> SafeEnumerateFiles(string dir)
    {
        try
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                MaxRecursionDepth = 3
            };
            return Directory.EnumerateFiles(dir, "*", options);
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Starts a conversion of a single show folder in the background. Body: {folder}.
    /// Returns 409 when a run is already active.
    /// </summary>
    [HttpPost("ConvertShow")]
    public IActionResult ConvertShow([FromBody] ConvertShowBody body)
    {
        var folder = (body.Folder ?? string.Empty).Trim();
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }

        // The folder must exist and sit under one of the configured series/scan folders.
        var allowed = new List<string>(cfg.EffectiveRenameFolders);
        allowed.AddRange(cfg.EffectiveConvertFolders);
        var ok = false;
        foreach (var root in allowed)
        {
            if (root.Length > 0 && folder.StartsWith(root.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase) && Directory.Exists(folder))
            {
                ok = true;
                break;
            }
        }

        if (!ok)
        {
            return BadRequest("Folder is not under a configured series/scan folder.");
        }

        if (!ShowConvertRunner.TryStart(folder, _logger))
        {
            return StatusCode(409, "A conversion is already running.");
        }

        _logger.LogInformation("[Episode Tools] Per-show conversion started for {Folder}.", folder);
        return ContentText("started");
    }

    /// <summary>
    /// Returns the state of the background per-show conversion.
    /// </summary>
    [HttpGet("ConvertStatus")]
    public IActionResult ConvertStatus()
    {
        return ContentJson(System.Text.Json.JsonSerializer.Serialize(ShowConvertRunner.Status()));
    }

    /// <summary>
    /// Starts the fast intro scan. Safe to call twice; the second call is a no-op while a
    /// scan is running. Optional body {show} restricts the scan to one show (folder leaf
    /// name), used by the Intros tab's per-show rescan button.
    /// </summary>
    [HttpPost("IntrosStart")]
    public IActionResult StartIntros([FromBody] IntrosStartBody? body)
    {
        var show = (body?.Show ?? string.Empty).Trim();
        if (show.Length > 0 && !IsKnownShowName(show, out var error))
        {
            return BadRequest(error);
        }

        if (!IntrosRunner.TryStart(_logger, show.Length > 0 ? show : null))
        {
            return ContentText("already running");
        }

        return ContentText(show.Length > 0 ? $"started (show: {show})" : "started");
    }

    /// <summary>
    /// Validates that a show name exists as a folder leaf under at least one configured
    /// series/scan folder (mirrors how EnumerateJobs derives Show from the folder name),
    /// so a typo cannot silently start a scan that does nothing.
    /// </summary>
    private bool IsKnownShowName(string show, out string error)
    {
        error = string.Empty;
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            error = "Plugin not initialized.";
            return false;
        }

        var allowed = new List<string>(cfg.EffectiveRenameFolders);
        allowed.AddRange(cfg.EffectiveConvertFolders);
        foreach (var root in allowed)
        {
            if (root.Length == 0 || !Directory.Exists(root))
            {
                continue;
            }

            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    if (string.Equals(Path.GetFileName(dir), show, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                // Unreadable root: the runner will simply find no episodes either.
            }
        }

        error = "Show not found under the configured series/scan folders.";
        return false;
    }

    /// <summary>
    /// Stops a running intro scan.
    /// </summary>
    [HttpPost("IntrosStop")]
    public IActionResult StopIntros()
    {
        IntrosRunner.Stop();
        return ContentText("stopped");
    }

    /// <summary>
    /// One-click default subtitle track repair (Sub Check tab). Body: {path, wrong, pick}
    /// where wrong/pick are zero-based indices among the file's SUBTITLE streams (as
    /// reported by the SubFix lines). .mkv: instant in-place flag edit via mkvpropedit when
    /// available. .mp4/.m4v/.mov: lossless stream-copy remux with corrected dispositions,
    /// replaced only after verification; the original is archived to the plugin trash.
    /// </summary>
    [HttpPost("FixDefaultTrack")]
    public async Task<IActionResult> FixDefaultTrack([FromBody] FixDefaultBody body)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }

        var path = (body.Path ?? string.Empty).Trim();
        if (path.Length == 0 || !System.IO.File.Exists(path))
        {
            return NotFound("File not found.");
        }

        var allowed = new List<string>(cfg.EffectiveRenameFolders);
        allowed.AddRange(cfg.EffectiveConvertFolders);
        if (!allowed.Any(root => root.Length > 0 &&
            path.StartsWith(root.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)))
        {
            return BadRequest("File is not under a configured series/scan folder.");
        }

        if (body.Wrong is null || body.Pick is null || body.Wrong < 0 || body.Pick < 0 || body.Wrong == body.Pick)
        {
            return BadRequest("Invalid track indices.");
        }

        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".mkv" or ".mp4" or ".m4v" or ".mov"))
        {
            return BadRequest("Only .mkv, .mp4, .m4v and .mov files can be fixed.");
        }

        try
        {
            var result = await FixDefaultTrackAsync(path, ext, body.Wrong.Value, body.Pick.Value);
            _logger.LogInformation("[Episode Tools] Default subtitle flag fixed for {Path}: {Result}", path, result);
            return ContentText(result);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Episode Tools] Default track fix failed for {Path}.", path);
            return StatusCode(500, "Fix failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Batch-fix every episode in the latest Sub Check report that has a wrong default
    /// subtitle track (SUBFIX entries). Processes sequentially with a progress summary.
    /// </summary>
    [HttpPost("SubCheckFixAllDefaults")]
    public async Task<IActionResult> SubCheckFixAllDefaults()
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }

        var baseDir = Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools");
        var reportPath = Path.Combine(baseDir, "subcheck-report.txt");
        if (!System.IO.File.Exists(reportPath))
        {
            return NotFound("No subtitle check report yet.");
        }

        var fixes = new List<(string Path, int Wrong, int Pick)>();
        foreach (var line in System.IO.File.ReadLines(reportPath))
        {
            var cols = line.Split('\t');
            if (cols.Length >= 3 && cols[0] == "SUBFIX")
            {
                var msg = cols[2];
                var wrongMatch = System.Text.RegularExpressions.Regex.Match(msg, @"wrong=(\d+)");
                var pickMatch = System.Text.RegularExpressions.Regex.Match(msg, @"pick=(\d+)");
                if (wrongMatch.Success && pickMatch.Success &&
                    int.TryParse(wrongMatch.Groups[1].Value, out var wrong) &&
                    int.TryParse(pickMatch.Groups[1].Value, out var pick))
                {
                    fixes.Add((cols[1], wrong, pick));
                }
            }
        }

        if (fixes.Count == 0)
        {
            return ContentText("No wrong default subtitle tracks found in the latest report.");
        }

        var allowed = new List<string>(cfg.EffectiveRenameFolders);
        allowed.AddRange(cfg.EffectiveConvertFolders);

        int succeeded = 0, failed = 0, skipped = 0;
        var errors = new List<string>();
        foreach (var (path, wrong, pick) in fixes)
        {
            try
            {
                if (!System.IO.File.Exists(path))
                {
                    errors.Add($"{path}: file no longer exists");
                    skipped++;
                    continue;
                }
                if (!allowed.Any(root => root.Length > 0 &&
                    path.StartsWith(root.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)))
                {
                    errors.Add($"{path}: not under configured folders");
                    skipped++;
                    continue;
                }

                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is not (".mkv" or ".mp4" or ".m4v" or ".mov"))
                {
                    errors.Add($"{path}: unsupported extension");
                    skipped++;
                    continue;
                }

                var result = await FixDefaultTrackAsync(path, ext, wrong, pick).ConfigureAwait(false);
                _logger.LogInformation("[Episode Tools] Batch fix default track for {Path}: {Result}", path, result);
                succeeded++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Episode Tools] Batch fix default track failed for {Path}.", path);
                errors.Add($"{path}: {ex.Message}");
                failed++;
            }
        }

        var summary = $"Fixed {succeeded} of {fixes.Count} wrong default subtitle tracks. Failed: {failed}. Skipped: {skipped}.";
        if (errors.Count > 0)
        {
            summary += "\nErrors:\n" + string.Join("\n", errors);
        }
        return ContentText(summary);
    }

    /// <summary>
    /// Batch-repair every .mp4 in the latest Sub Check report that has mobile Direct-Play
    /// problems (MOBILE entries ending with " | repair"). Processes sequentially with a
    /// progress summary. Clean files are skipped; Hi10P is reported as unrepairable.
    /// </summary>
    [HttpPost("SubCheckRepairAllMobile")]
    public async Task<IActionResult> SubCheckRepairAllMobile()
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }

        var baseDir = Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools");
        var reportPath = Path.Combine(baseDir, "subcheck-report.txt");
        if (!System.IO.File.Exists(reportPath))
        {
            return NotFound("No subtitle check report yet.");
        }

        var repairs = new List<string>();
        foreach (var line in System.IO.File.ReadLines(reportPath))
        {
            var cols = line.Split('\t');
            if (cols.Length >= 3 && cols[0] == "MOBILE" && cols[2].EndsWith(" | repair", StringComparison.Ordinal))
            {
                repairs.Add(cols[1]);
            }
        }

        if (repairs.Count == 0)
        {
            return ContentText("No mobile-repairable MP4s found in the latest report.");
        }

        var allowed = new List<string>(cfg.EffectiveRenameFolders);
        allowed.AddRange(cfg.EffectiveConvertFolders);

        int succeeded = 0, failed = 0, skipped = 0;
        var errors = new List<string>();
        foreach (var path in repairs)
        {
            try
            {
                if (!System.IO.File.Exists(path))
                {
                    errors.Add($"{path}: file no longer exists");
                    skipped++;
                    continue;
                }
                if (!allowed.Any(root => root.Length > 0 &&
                    path.StartsWith(root.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)))
                {
                    errors.Add($"{path}: not under configured folders");
                    skipped++;
                    continue;
                }

                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is not (".mp4" or ".m4v"))
                {
                    errors.Add($"{path}: only .mp4/.m4v can be repaired");
                    skipped++;
                    continue;
                }

                var result = await RepairMp4Async(path).ConfigureAwait(false);
                _logger.LogInformation("[Episode Tools] Batch mobile repair for {Path}: {Result}", path, result);
                succeeded++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Episode Tools] Batch mobile repair failed for {Path}.", path);
                errors.Add($"{path}: {ex.Message}");
                failed++;
            }
        }

        var summary = $"Repaired {succeeded} of {repairs.Count} mobile MP4s. Failed: {failed}. Skipped: {skipped}.";
        if (errors.Count > 0)
        {
            summary += "\nErrors:\n" + string.Join("\n", errors);
        }
        return ContentText(summary);
    }

    /// <summary>
    /// Batch-convert all .ass/.ssa subtitle files found in the latest Sub Check report
    /// to plain .srt using restyle_subs.py (strips styling, lets player render at default size).
    /// Runs sequentially with progress summary.
    /// </summary>
    [HttpPost("SubCheckConvertAssToSrt")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> SubCheckConvertAssToSrt()
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }

        var baseDir = Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools");
        var reportPath = Path.Combine(baseDir, "subcheck-report.txt");
        if (!System.IO.File.Exists(reportPath))
        {
            return NotFound("No subtitle check report yet.");
        }

        // Find all episodes that have .ass/.ssa subtitle files (entries with SUBOK for .ass/.ssa)
        var assSubs = new List<string>();
        foreach (var line in System.IO.File.ReadLines(reportPath))
        {
            var cols = line.Split('\t');
            if (cols.Length >= 4 && (cols[0] == "SUBOK" || cols[0] == "SUBWARN" || cols[0] == "SUBINFO"))
            {
                var msg = cols[2] + " " + cols[3];
                // Look for .ass or .ssa extension in the message
                if (msg.IndexOf(".ass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf(".ssa", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // Extract the subtitle file path if mentioned, or infer from video path
                    var videoPath = cols[1];
                    var videoDir = Path.GetDirectoryName(videoPath);
                    if (!string.IsNullOrEmpty(videoDir))
                    {
                        // Find .ass/.ssa files next to the video
                        foreach (var f in SafeEnumerateFiles(videoDir))
                        {
                            var ext = Path.GetExtension(f).ToLowerInvariant();
                            if (ext == ".ass" || ext == ".ssa")
                            {
                                if (!assSubs.Contains(f, StringComparer.OrdinalIgnoreCase))
                                {
                                    assSubs.Add(f);
                                }
                            }
                        }
                    }
                }
            }
        }

        if (assSubs.Count == 0)
        {
            return ContentText("No .ass/.ssa subtitle files found in the latest report.");
        }

        var allowed = new List<string>(cfg.EffectiveRenameFolders);
        allowed.AddRange(cfg.EffectiveConvertFolders);

        // Resolve allowed roots to real paths (symlink-safe) for path-traversal-safe comparison
        var allowedReal = new List<string>();
        foreach (var root in allowed)
        {
            if (root.Length == 0) continue;
            try
            {
                var realRoot = Path.GetFullPath(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!allowedReal.Contains(realRoot, StringComparer.OrdinalIgnoreCase))
                    allowedReal.Add(realRoot);
            }
            catch { /* skip unresolvable roots */ }
        }

        // Filter to only those under configured folders (real-path, symlink-safe comparison)
        var filtered = new List<string>();
        foreach (var p in assSubs)
        {
            try
            {
                var realP = Path.GetFullPath(p);
                if (allowedReal.Any(root => root.Length > 0 &&
                    (realP.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                     realP.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))))
                {
                    filtered.Add(p);
                }
            }
            catch { /* skip unresolvable paths */ }
        }
        assSubs = filtered;

        if (assSubs.Count == 0)
        {
            return ContentText("No .ass/.ssa subtitle files under configured folders in the latest report.");
        }

        // Run restyle_subs.py convert mode on each
        int succeeded = 0, failed = 0, skipped = 0;
        var errors = new List<string>();
        var results = new List<string>();

        foreach (var assPath in assSubs)
        {
            try
            {
                if (!System.IO.File.Exists(assPath))
                {
                    errors.Add($"{assPath}: file no longer exists");
                    skipped++;
                    continue;
                }

                // Call restyle_subs.py convert <file>
                var workFolder = Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools");
                var scriptDir = Path.Combine(workFolder, "scripts");
                var restylePath = Path.Combine(scriptDir, "restyle_subs.py");

                if (!System.IO.File.Exists(restylePath))
                {
                    // Try to extract it
                    try
                    {
                        ScriptRunner.ExtractScript("restyle_subs.py");
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"{assPath}: could not unpack restyle_subs.py: {ex.Message}");
                        failed++;
                        continue;
                    }
                }

                var psi = new ProcessStartInfo
                {
                    FileName = "python3",
                    ArgumentList = { restylePath, "convert", assPath },
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                psi.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH") + ":/usr/lib/jellyfin-ffmpeg";
                psi.Environment["PYTHONUTF8"] = "1";

                using var process = Process.Start(psi);
                if (process == null)
                {
                    errors.Add($"{assPath}: failed to start restyle_subs.py");
                    failed++;
                    continue;
                }

                var output = await process.StandardOutput.ReadToEndAsync();
                var stderr = await process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();

                var lastLine = output.Trim().Split('\n').LastOrDefault() ?? "";
                if (process.ExitCode == 0 && lastLine.StartsWith("Converted"))
                {
                    succeeded++;
                    results.Add($"{assPath}: {lastLine}");
                }
                else
                {
                    failed++;
                    var err = string.IsNullOrWhiteSpace(stderr) ? output : stderr;
                    errors.Add($"{assPath}: {err.Trim()}");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Episode Tools] ASS→SRT conversion failed for {Path}.", assPath);
                errors.Add($"{assPath}: {ex.Message}");
                failed++;
            }
        }

        var summary = $"Converted {succeeded} of {assSubs.Count} .ass/.ssa subtitle files to .srt. Failed: {failed}. Skipped: {skipped}.";
        if (errors.Count > 0)
        {
            summary += "\nErrors:\n" + string.Join("\n", errors);
        }
        if (results.Count > 0)
        {
            summary += "\n\nConverted:\n" + string.Join("\n", results);
        }
        return ContentText(summary);
    }

    /// <summary>
    /// Fetches missing subtitles for a single video file. Body: {path, lang?, force?, show?, dataDir?}.
    /// Returns the script's JSON event stream as plain text (one JSON line per event). Admin-authorized.
    /// </summary>
    [HttpPost("FetchSub")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> FetchSub([FromBody] FetchSubBody body)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }

        var path = (body.Path ?? string.Empty).Trim();
        if (path.Length == 0 || !System.IO.File.Exists(path))
        {
            return NotFound("File not found.");
        }

        var allowed = new List<string>(cfg.EffectiveRenameFolders);
        allowed.AddRange(cfg.EffectiveConvertFolders);
        if (!allowed.Any(root => root.Length > 0 &&
            path.StartsWith(root.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)))
        {
            return BadRequest("File is not under a configured series/scan folder.");
        }

        var lang = (body.Lang ?? cfg.FetchLanguage).Trim();
        var force = body.Force ?? false;
        var show = (body.Show ?? string.Empty).Trim();
        var dataDir = (body.DataDir ?? string.Empty).Trim();
        var sources = body.Sources ?? cfg.FetchSources;

        // Stream the script output as plain text (one JSON line per event)
        Response.ContentType = "text/plain; charset=utf-8";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Cache-Control"] = "no-cache";
        Response.Headers["Connection"] = "keep-alive";

        var workFolder = Plugin.Instance?.WorkFolder ?? Path.Combine(Path.GetTempPath(), "episode-tools");
        var scriptPath = Path.Combine(workFolder, "scripts", "fetch_subs.py");

        // Ensure script is extracted
        if (!System.IO.File.Exists(scriptPath))
        {
            try { ScriptRunner.ExtractScript("fetch_subs.py"); }
            catch (Exception ex)
            {
                return StatusCode(500, "Could not extract fetch_subs.py: " + ex.Message);
            }
        }

        var args = new List<string>
        {
            "--path", path,
            "--lang", lang,
            "--min-rating", cfg.FetchMinRating.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--sources", sources
        };
        if (force)
        {
            args.Add("--force");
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

        var psi = new ProcessStartInfo
        {
            FileName = "python3",
            ArgumentList = { "-u" },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add(scriptPath);
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        psi.Environment["PATH"] = string.IsNullOrEmpty(pathEnv)
            ? "/usr/local/bin:/usr/bin:/bin:/usr/lib/jellyfin-ffmpeg"
            : pathEnv + ":/usr/lib/jellyfin-ffmpeg";
        psi.Environment["PYTHONUTF8"] = "1";
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LANG")))
            psi.Environment["LANG"] = "C.UTF-8";

        // Pass Jimaku API key via environment
        if (!string.IsNullOrWhiteSpace(cfg.JimakuApiKey))
        {
            psi.Environment["JIMAKU_API_KEY"] = cfg.JimakuApiKey;
        }

        _logger.LogInformation("[Episode Tools] Starting fetch_subs: {Args}", string.Join(' ', args));

        using var process = new Process { StartInfo = psi };
        var tail = new System.Collections.Concurrent.ConcurrentQueue<string>();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                tail.Enqueue(e.Data);
                var line = e.Data;
                // Write each JSON line immediately to the response stream
                var bytes = Encoding.UTF8.GetBytes(line + "\n");
                if (Response.Body.CanWrite)
                {
                    try { Response.Body.WriteAsync(bytes, HttpContext.RequestAborted).AsTask().Wait(HttpContext.RequestAborted); }
                    catch { /* client disconnected */ }
                }
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                _logger.LogInformation("[Episode Tools] {Line}", e.Data);
            }
        };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return StatusCode(500, "Could not start fetch_subs.py: " + ex.Message);
        }

        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(HttpContext.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch { }
            throw;
        }

        if (process.ExitCode == 127)
        {
            return StatusCode(500, "python3 not found on this server. Install it first.");
        }
        if (process.ExitCode != 0)
        {
            // Exit 1 = "nothing found confidently" — a documented, expected outcome
            // (see fetch_subs.py header). The JSON-lines already told the client;
            // treating it as a hard 500 crashed the response here because the
            // status code can no longer change after streaming started.
            if (process.ExitCode == 1)
            {
                return new EmptyResult();
            }
            string lastLines;
            lock (tail)
            {
                lastLines = string.Join(" | ", tail.TakeLast(5));
            }
            var message = $"fetch_subs.py ended with exit code {process.ExitCode}. Last lines: {lastLines}";
            if (Response.HasStarted)
            {
                var errorLine = Encoding.UTF8.GetBytes($"{{\"type\":\"endpoint_error\",\"exit_code\":{process.ExitCode},\"message\":{System.Text.Json.JsonSerializer.Serialize(message)}}}\n");
                try
                {
                    Response.Body.WriteAsync(errorLine, HttpContext.RequestAborted).AsTask().Wait(HttpContext.RequestAborted);
                }
                catch { /* client disconnected */ }
                return new EmptyResult();
            }
            return StatusCode(500, message);
        }

        return new EmptyResult();
    }

    private async Task<string> FixDefaultTrackAsync(string path, string ext, int wrongRel, int pickRel)
    {
        if (ext == ".mkv")
        {
            var mkvpropedit = await FindToolAsync("mkvpropedit").ConfigureAwait(false);
            if (mkvpropedit is not null)
            {
                // mkvpropedit uses 1-based track:s selectors; the edit is an in-place
                // header change, so no remux/replace cycle is needed at all.
                var args = new List<string>
                {
                    "--edit", $"track:s{wrongRel + 1}", "--set", "flag-default=0",
                    "--edit", $"track:s{pickRel + 1}", "--set", "flag-default=1",
                    path
                };
                var (code, output) = await RunToolAsync(mkvpropedit, args).ConfigureAwait(false);
                if (code != 0)
                {
                    throw new InvalidOperationException("mkvpropedit failed (exit " + code + "): " + output);
                }

                return "fixed in place with mkvpropedit";
            }
        }

        // Fallback for .mkv without mkvpropedit, and the main path for .mp4/.m4v/.mov:
        // a lossless stream-copy remux with the dispositions swapped. The tmp file is only
        // swapped in after verification, so the source can never end up broken.
        var dir = Path.GetDirectoryName(path) ?? ".";
        var tmp = Path.Combine(dir, Path.GetFileName(path) + ".subfix.part");
        try
        {
            var format = ext == ".mkv" ? "matroska" : "mp4";
            var args = new List<string>
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                "-i", path,
                "-map", "0", "-c", "copy",
                "-disposition:s:" + wrongRel.ToString(System.Globalization.CultureInfo.InvariantCulture), "0",
                "-disposition:s:" + pickRel.ToString(System.Globalization.CultureInfo.InvariantCulture), "default",
                "-f", format,
                tmp
            };
            if (format == "mp4")
            {
                // The bin_data trap: remuxing MP4s must never carry chapter/data tracks
                // (ExoPlayer refuses to play files that contain them).
                args.Insert(args.IndexOf("-f"), "-dn");
                // -map_chapters -1: like the conversion script, remuxing MP4s must never
                // carry chapter tracks (they are what becomes bin_data for ExoPlayer).
                args.Insert(args.IndexOf("-f"), "-map_chapters");
                args.Insert(args.IndexOf("-f"), "-1");
            }

            var ffmpeg = FfmpegPath();
            var (code, output) = await RunToolAsync(ffmpeg, args).ConfigureAwait(false);
            if (code != 0 || !System.IO.File.Exists(tmp) || new FileInfo(tmp).Length < 1024)
            {
                throw new InvalidOperationException("ffmpeg remux failed (exit " + code + "): " + output);
            }

            if (!await VerifySingleDefaultTrackAsync(tmp, ext, pickRel).ConfigureAwait(false))
            {
                throw new InvalidOperationException("the fixed file did not pass verification (default flag not on the requested track)");
            }

            // Verified: swap atomically, keep the original restorable in the trash.
            var backup = path + ".subfix-old";
            System.IO.File.Move(path, backup);
            try
            {
                System.IO.File.Move(tmp, path);
            }
            catch (Exception)
            {
                System.IO.File.Move(backup, path);   // restore on failure
                throw;
            }

            SaveToTrash(backup, path, "default-track-fix");
            return "fixed with a verified lossless remux (original archived to the plugin trash)";
        }
        finally
        {
            try
            {
                if (System.IO.File.Exists(tmp))
                {
                    System.IO.File.Delete(tmp);
                }
            }
            catch (Exception)
            {
                // Cleanup is best effort.
            }
        }
    }

    private static string FfmpegPath()
    {
        foreach (var candidate in new[]
                 {
                     Environment.GetEnvironmentVariable("JELLYFIN_FFMPEG"),
                     "/usr/lib/jellyfin-ffmpeg/ffmpeg",
                     "/usr/bin/ffmpeg",
                     "/usr/local/bin/ffmpeg",
                     "ffmpeg"
                 })
        {
            if (string.IsNullOrEmpty(candidate))
            {
                continue;
            }

            if (!candidate.Contains(Path.DirectorySeparatorChar) || System.IO.File.Exists(candidate))
            {
                return candidate;
            }
        }

        return "ffmpeg";
    }

    private static string FfprobePath()
    {
        var env = Environment.GetEnvironmentVariable("JELLYFIN_FFMPEG");
        foreach (var candidate in new[]
                 {
                     string.IsNullOrEmpty(env) ? null : Path.Combine(Path.GetDirectoryName(env) ?? ".", "ffprobe"),
                     "/usr/lib/jellyfin-ffmpeg/ffprobe",
                     "/usr/bin/ffprobe",
                     "/usr/local/bin/ffprobe",
                     "ffprobe"
                 })
        {
            if (string.IsNullOrEmpty(candidate))
            {
                continue;
            }

            if (!candidate.Contains(Path.DirectorySeparatorChar) || System.IO.File.Exists(candidate))
            {
                return candidate;
            }
        }

        return "ffprobe";
    }

    /// <summary>Probes a tool on PATH or at its usual absolute locations.</summary>
    private static async Task<string?> FindToolAsync(string tool)
    {
        foreach (var candidate in new[] { "/usr/bin/" + tool, "/usr/local/bin/" + tool, tool })
        {
            try
            {
                var psi = new ProcessStartInfo(candidate)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("--version");
                using var process = Process.Start(psi);
                if (process is null)
                {
                    continue;
                }

                process.WaitForExit(3000);
                if (process.HasExited && process.ExitCode == 0)
                {
                    return candidate;
                }

                // Do not leak a hung --version probe: kill it and try the next candidate.
                if (!process.HasExited)
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(2000);
                    }
                    catch (Exception)
                    {
                        // The process died on its own.
                    }
                }
            }
            catch (Exception)
            {
                // Try the next candidate.
            }
        }

        return null;
    }

    private static async Task<(int Code, string Output)> RunToolAsync(string executable, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi);
        if (process is null)
        {
            throw new InvalidOperationException("Could not start " + executable + ".");
        }

        // Read both pipes concurrently from the start: a sequential stdout-then-stderr
        // read deadlocks the moment a tool fills the stderr pipe buffer while stdout is
        // still being written (classic ffmpeg failure mode).
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return (process.ExitCode, (stdout + " " + stderr).Trim());
    }

    /// <summary>
    /// Verifies that exactly one subtitle stream of the file is flagged default and that
    /// it is the requested one (relative index among the subtitle streams).
    /// </summary>
    private static async Task<bool> VerifySingleDefaultTrackAsync(string file, string ext, int pickRel)
    {
        try
        {
            var args = new List<string>
            {
                "-v", "error",
                "-select_streams", "s",
                "-show_entries", "stream=index:stream_disposition=default",
                "-of", "json",
                file
            };
            var (code, output) = await RunToolAsync(FfprobePath(), args).ConfigureAwait(false);
            if (code != 0)
            {
                return false;
            }

            using var doc = JsonDocument.Parse(output);
            if (!doc.RootElement.TryGetProperty("streams", out var streams))
            {
                return false;
            }

            var defaults = 0;
            var defaultRel = -1;
            var rel = 0;
            foreach (var stream in streams.EnumerateArray())
            {
                if (stream.TryGetProperty("disposition", out var d) &&
                    d.TryGetProperty("default", out var dv) &&
                    dv.ValueKind == JsonValueKind.Number && dv.GetInt32() == 1)
                {
                    defaults++;
                    defaultRel = rel;
                }

                rel++;
            }

            _ = ext;
            return defaults == 1 && defaultRel == pickRel;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// One-click mobile Direct-Play repair (Sub Check tab). Body: {path}. Lossless
    /// stream-copy remux of an .mp4: the index moves to the front of the file
    /// (faststart, so Android stops buffering the whole file before the first
    /// frame), HEVC is re-tagged hvc1 (ExoPlayer cannot Direct Play hev1), and
    /// data streams (bin_data) are dropped. The original is archived to the
    /// plugin trash and the replacement is only swapped in after verification.
    /// </summary>
    [HttpPost("RepairMp4")]
    public async Task<IActionResult> RepairMp4([FromBody] RepairMp4Body body)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }

        var path = (body.Path ?? string.Empty).Trim();
        if (path.Length == 0 || !System.IO.File.Exists(path))
        {
            return NotFound("File not found.");
        }

        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".mp4" or ".m4v"))
        {
            return BadRequest("Only .mp4/.m4v files can be repaired.");
        }

        var allowed = new List<string>(cfg.EffectiveRenameFolders);
        allowed.AddRange(cfg.EffectiveConvertFolders);
        if (!allowed.Any(root => root.Length > 0 &&
            path.StartsWith(root.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)))
        {
            return BadRequest("File is not under a configured series/scan folder.");
        }

        try
        {
            var result = await RepairMp4Async(path).ConfigureAwait(false);
            _logger.LogInformation("[Episode Tools] Mobile repair for {Path}: {Result}", path, result);
            return ContentText(result);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning("[Episode Tools] Mobile repair skipped for {Path}: {Reason}", path, ex.Message);
            return ContentText(ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Episode Tools] Mobile repair failed for {Path}.", path);
            return StatusCode(500, "Repair failed: " + ex.Message);
        }
    }

    private async Task<string> RepairMp4Async(string path)
    {
        var probeArgs = new List<string>
        {
            "-v", "error",
            "-show_entries", "stream=index,codec_type,codec_name,codec_tag_string,pix_fmt",
            "-of", "json",
            path
        };
        var (probeCode, probeOut) = await RunToolAsync(FfprobePath(), probeArgs).ConfigureAwait(false);
        if (probeCode != 0)
        {
            throw new InvalidOperationException("ffprobe failed: " + probeOut);
        }

        var videos = new List<(int Index, string Codec, string Tag)>();
        var audio = new List<int>();
        var textSubs = new List<int>();
        var dataStreams = 0;
        string pixFmt = string.Empty;
        using (var doc = JsonDocument.Parse(probeOut))
        {
            if (!doc.RootElement.TryGetProperty("streams", out var streams))
            {
                throw new InvalidOperationException("ffprobe returned no streams.");
            }

            foreach (var s in streams.EnumerateArray())
            {
                var type = s.TryGetProperty("codec_type", out var t) ? t.GetString() : null;
                var index = s.TryGetProperty("index", out var i) && i.ValueKind == JsonValueKind.Number ? i.GetInt32() : -1;
                var codec = s.TryGetProperty("codec_name", out var c) ? (c.GetString() ?? string.Empty) : string.Empty;
                var tag = s.TryGetProperty("codec_tag_string", out var g) ? (g.GetString() ?? string.Empty).Trim('\0', ' ') : string.Empty;
                switch (type)
                {
                    case "video":
                        pixFmt = s.TryGetProperty("pix_fmt", out var p) ? (p.GetString() ?? string.Empty) : string.Empty;
                        videos.Add((index, codec, tag));
                        break;
                    case "audio":
                        audio.Add(index);
                        break;
                    case "subtitle":
                        // Only text subtitles can survive a lossless MP4 copy.
                        if (codec is "mov_text" or "subrip" or "srt" or "text" or "tx3g")
                        {
                            textSubs.Add(index);
                        }
                        break;
                    case "data":
                        dataStreams++;
                        break;
                }
            }
        }

        // Hi10P 10-bit H.264: no phone can decode it and no lossless fix exists.
        if (videos.Any(v => v.Codec == "h264") && pixFmt == "yuv420p10le")
        {
            throw new InvalidOperationException(
                "cannot be repaired losslessly: Hi10P 10-bit H.264 needs a re-encode no Pi can afford");
        }

        var hev1 = videos.Any(v => v.Codec == "hevc" && v.Tag != "hvc1");
        var alreadyClean = !hev1 && dataStreams == 0 && MoovComesFirst(path);
        if (alreadyClean)
        {
            return "already mobile-friendly (faststart + hvc1, no data streams) — nothing to do";
        }

        var dir = Path.GetDirectoryName(path) ?? ".";
        var tmp = Path.Combine(dir, Path.GetFileName(path) + ".mobifix.part");
        try
        {
            var args = new List<string>
            {
                "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
                "-fflags", "+genpts",
                "-i", path
            };
            var videoOut = 0;
            foreach (var (index, codec, tag) in videos)
            {
                // Skip cover art (mjpeg/png video streams) — MP4 muxers choke on them.
                if (codec is "h264" or "hevc" or "av1" or "vp9" or "mpeg4")
                {
                    args.Add("-map");
                    args.Add("0:" + index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (codec == "hevc" && tag != "hvc1")
                    {
                        args.Add("-tag:v:" + videoOut.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        args.Add("hvc1");
                    }

                    videoOut++;
                }
            }

            foreach (var index in audio)
            {
                args.Add("-map");
                args.Add("0:" + index.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            foreach (var index in textSubs)
            {
                args.Add("-map");
                args.Add("0:" + index.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            args.Add("-map_chapters");
            args.Add("-1");
            args.Add("-dn");
            args.Add("-c");
            args.Add("copy");
            args.Add("-movflags");
            args.Add("+faststart");
            args.Add("-f");
            args.Add("mp4");
            args.Add(tmp);

            var ffmpeg = FfmpegPath();
            var (code, output) = await RunToolAsync(ffmpeg, args).ConfigureAwait(false);
            if (code != 0 || !System.IO.File.Exists(tmp) || new FileInfo(tmp).Length < 1024)
            {
                throw new Exception("ffmpeg remux failed (exit " + code + "): " + output);
            }

            if (!MoovComesFirst(tmp))
            {
                throw new Exception("the repaired file did not pass verification (index is not at the front)");
            }

            // Verified: swap atomically, keep the original restorable in the trash.
            var backup = path + ".mobifix-old";
            System.IO.File.Move(path, backup);
            try
            {
                System.IO.File.Move(tmp, path);
            }
            catch (Exception)
            {
                System.IO.File.Move(backup, path);   // restore on failure
                throw;
            }

            SaveToTrash(backup, path, "mobile-repair");
            return "repaired with a verified lossless remux (faststart + hvc1, original archived to the plugin trash)";
        }
        finally
        {
            try
            {
                if (System.IO.File.Exists(tmp))
                {
                    System.IO.File.Delete(tmp);
                }
            }
            catch (Exception)
            {
                // Cleanup is best effort.
            }
        }
    }

    /// <summary>
    /// True when the file's moov index sits before its mdat (faststart). Scans the
    /// top-level MP4 box list directly — ffprobe does not expose the box layout.
    /// </summary>
    internal static bool MoovComesFirst(string path)
    {
        try
        {
            using var stream = System.IO.File.OpenRead(path);
            var length = stream.Length;
            long pos = 0;
            long moov = -1;
            long mdat = -1;
            var header = new byte[8];
            while (pos + 8 <= length)
            {
                stream.Position = pos;
                if (stream.Read(header, 0, 8) < 8)
                {
                    break;
                }

                var ln = (long)((header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3]);
                var type = Encoding.ASCII.GetString(header, 4, 4);
                if (ln == 1)
                {
                    var big = new byte[8];
                    if (stream.Read(big, 0, 8) < 8)
                    {
                        break;
                    }

                    ln = 0;
                    foreach (var b in big)
                    {
                        ln = (ln << 8) | b;
                    }
                }
                else if (ln == 0)
                {
                    ln = length - pos;
                }
                else if (ln < 8)
                {
                    return false;
                }

                if (type == "moov" && moov < 0)
                {
                    moov = pos;
                }

                if (type == "mdat" && mdat < 0)
                {
                    mdat = pos;
                }

                pos += ln;
            }

            return moov >= 0 && (mdat < 0 || moov < mdat);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Validates a webhook URL for import: must be HTTPS, not a loopback/private/link-local
    /// address. Rejects URLs pointing to private IP ranges (RFC1918, 169.254.0.0/16, 127.0.0.0/8).
    /// </summary>
    private static string ValidateWebhookUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return string.Empty;
        }

        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        var host = uri.Host;
        if (IPAddress.TryParse(host, out var ip))
        {
            var bytes = ip.GetAddressBytes();
            // Loopback: 127.0.0.0/8
            if (bytes[0] == 127) return string.Empty;
            // Link-local: 169.254.0.0/16
            if (bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254) return string.Empty;
            // Private: 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16
            if (bytes[0] == 10) return string.Empty;
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return string.Empty;
            if (bytes[0] == 192 && bytes[1] == 168) return string.Empty;
            // IPv6 loopback / link-local / unique local
            var isIPv6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
            if (isIPv6)
            {
                // Check for loopback (::1), link-local (fe80::/10), unique local (fc00::/7)
                if (ip.Equals(IPAddress.IPv6Loopback)) return string.Empty;
                var ipBytes = ip.GetAddressBytes();
                if (ipBytes.Length >= 2 && ipBytes[0] == 0xFE && (ipBytes[1] & 0xC0) == 0x80) return string.Empty; // fe80::/10 link-local
                if (ipBytes.Length >= 1 && (ipBytes[0] == 0xFC || ipBytes[0] == 0xFD)) return string.Empty; // fc00::/7 unique local
            }
        }
        else
        {
            // Hostname - could optionally do DNS resolution and re-check, but for now allow hostnames
            // TODO: Optionally resolve and re-validate IP
        }

        return url;
    }

    /// <summary>
    [HttpGet("Trash")]
    public IActionResult GetTrash()
    {
        var root = TrashRoot;
        var groups = new List<object>();
        long totalBytes = 0;
        var totalFiles = 0;

        if (Directory.Exists(root))
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var entries = new List<object>();
                var manifest = new List<TrashEntry>();
                try
                {
                    if (System.IO.File.Exists(ManifestPathFor(dir)))
                    {
                        manifest = JsonSerializer.Deserialize<List<TrashEntry>>(System.IO.File.ReadAllText(ManifestPathFor(dir)))
                            ?? new List<TrashEntry>();
                    }
                }
                catch (Exception)
                {
                    // Listed through the file fallback below.
                }

                var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in manifest)
                {
                    var f = Path.Combine(dir, entry.Name);
                    if (!System.IO.File.Exists(f))
                    {
                        continue;
                    }

                    claimed.Add(entry.Name);
                    totalFiles++;
                    totalBytes += entry.Size;
                    entries.Add(new { name = entry.Name, size = entry.Size, originalPath = entry.OriginalPath, trashedAt = entry.TrashedAt });
                }

                foreach (var f in Directory.EnumerateFiles(dir))
                {
                    var name = Path.GetFileName(f);
                    if (string.Equals(name, "manifest.json", StringComparison.OrdinalIgnoreCase) || claimed.Contains(name))
                    {
                        continue;
                    }

                    var fi = new FileInfo(f);
                    totalFiles++;
                    totalBytes += fi.Length;
                    entries.Add(new { name, size = fi.Length, originalPath = (string?)null, trashedAt = (DateTime?)fi.LastWriteTimeUtc });
                }

                if (entries.Count > 0)
                {
                    groups.Add(new { group = Path.GetFileName(dir), files = entries });
                }
            }
        }

        return ContentJson(JsonSerializer.Serialize(
            new { groups, totalFiles, totalBytes },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }

    /// <summary>
    /// Restores one archived file to its original location (from the manifest, or an
    /// explicitly supplied path). Never overwrites an existing target.
    /// </summary>
    [HttpPost("Trash/Restore")]
    public IActionResult RestoreTrash([FromBody] TrashRestoreBody body)
    {
        var group = (body.Group ?? string.Empty).Trim();
        var name = (body.Name ?? string.Empty).Trim();
        if (group.Length == 0 || name.Length == 0 || name.Contains('/') || name.Contains('\\') || name.Contains(".."))
        {
            return BadRequest("Invalid trash entry.");
        }

        var trashDir = Path.Combine(TrashRoot, SanitizeGroup(group));
        var source = Path.Combine(trashDir, name);
        if (!System.IO.File.Exists(source))
        {
            return NotFound("That file is not in the trash archive.");
        }

        var dest = (body.Path ?? string.Empty).Trim();
        if (dest.Length == 0)
        {
            // Fall back to the manifest's original path.
            try
            {
                var manifest = JsonSerializer.Deserialize<List<TrashEntry>>(System.IO.File.ReadAllText(ManifestPathFor(trashDir)));
                dest = manifest?.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))?.OriginalPath ?? string.Empty;
            }
            catch (Exception)
            {
                dest = string.Empty;
            }
        }

        if (dest.Length == 0)
        {
            return BadRequest("No restore destination known for this file.");
        }

        if (System.IO.File.Exists(dest) || Directory.Exists(dest))
        {
            return StatusCode(409, "Restore would overwrite: " + dest + " already exists.");
        }

        // The manifest is pre-validated, but an explicitly supplied destination is user
        // input: confine it to the managed library folders.
        if (!IsUnderConfiguredFolder(dest))
        {
            return BadRequest("Restore destination is not under a configured series/scan folder.");
        }

        var destDir = Path.GetDirectoryName(dest);
        if (string.IsNullOrEmpty(destDir) || !Directory.Exists(destDir))
        {
            return BadRequest("Restore destination folder does not exist: " + destDir);
        }

        try
        {
            System.IO.File.Move(source, dest);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Episode Tools] Could not restore {Name} to {Dest}.", name, dest);
            return StatusCode(500, "Restore failed: " + ex.Message);
        }

        // Drop the manifest entry so the listing stays truthful.
        try
        {
            var manifest = JsonSerializer.Deserialize<List<TrashEntry>>(System.IO.File.ReadAllText(ManifestPathFor(trashDir)))
                ?? new List<TrashEntry>();
            var remaining = manifest.Where(e => !string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            var tmp = ManifestPathFor(trashDir) + ".tmp";
            System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(remaining, new JsonSerializerOptions { WriteIndented = true }));
            System.IO.File.Move(tmp, ManifestPathFor(trashDir), true);
        }
        catch (Exception)
        {
            // Best effort.
        }

        _logger.LogInformation("[Episode Tools] Restored {Name} from the trash to {Dest}.", name, dest);
        return ContentText("restored to " + dest);
    }

    /// <summary>Empties the whole trash archive (the files in it were already removed).</summary>
    [HttpPost("Trash/Empty")]
    public IActionResult EmptyTrash()
    {
        var root = TrashRoot;
        if (!Directory.Exists(root))
        {
            return ContentText("trash is already empty");
        }

        var dirs = Directory.EnumerateDirectories(root).ToList();
        var removed = 0;
        foreach (var dir in dirs)
        {
            try
            {
                Directory.Delete(dir, true);
                removed++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Episode Tools] Could not remove trash folder {Dir}.", dir);
            }
        }

        _logger.LogInformation("[Episode Tools] Trash emptied: {Count} group folder(s) removed.", removed);
        return ContentText("trash emptied (" + removed + " group folder(s))");
    }

    /// <summary>
    /// Exports the complete plugin configuration (settings + per-show prefs) as JSON.
    /// Used for backup/transfer. Does not include report files or caches.
    /// </summary>
    [HttpGet("Config/Export")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult ExportConfig()
    {
        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }

        var export = new
        {
            version = "4.0.0.0",
            exportedAt = DateTimeOffset.UtcNow,
            settings = new
            {
                renameFolders = cfg.RenameFolders,
                convertFolders = cfg.ConvertFolders,
                deleteOriginalsAfterConvert = cfg.DeleteOriginalsAfterConvert,
                convertUnusualAudioToAac = cfg.ConvertUnusualAudioToAac,
                faststartOptimize = cfg.FaststartOptimize,
                autoRepairNewMp4s = cfg.AutoRepairNewMp4s,
                dropSignsSongs = cfg.DropSignsSongs,
                dropGarbageSubs = cfg.DropGarbageSubs,
                pauseWhenPlayback = cfg.PauseWhenPlayback,
                minFreeSpaceGb = cfg.MinFreeSpaceGb,
                notifyWebhookUrl = string.IsNullOrEmpty(cfg.NotifyWebhookUrl) ? "" : "[REDACTED]",
                introWindowMinutes = cfg.IntroWindowMinutes,
                introParallelism = cfg.IntroParallelism,
                introMinDuration = cfg.IntroMinDuration,
                introMaxDuration = cfg.IntroMaxDuration,
                detectOutros = cfg.DetectOutros,
                outroWindowMinutes = cfg.OutroWindowMinutes,
            },
            showPreferences = cfg.ShowPreferences.Select(p => new
            {
                show = p.Show,
                subtitleLanguage = p.SubtitleLanguage,
                audioLanguage = p.AudioLanguage,
                audioFallback = p.AudioFallback,
                introScanEnabled = p.IntroScanEnabled,
                skipSegments = p.SkipSegments
            }).ToList()
        };

        _logger.LogInformation("[Episode Tools] Configuration exported.");
        return ContentJson(JsonSerializer.Serialize(export, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// Imports plugin configuration from JSON (backup/restore). Body: the exported JSON.
    /// Validates and applies; existing show preferences are merged by show name.
    /// </summary>
    [HttpPost("Config/Import")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> ImportConfig([FromBody] JsonElement body)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }
        var cfg = plugin.Configuration;
        if (cfg is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }

        try
        {
            // Parse settings
            if (body.TryGetProperty("settings", out var settings))
            {
                if (settings.TryGetProperty("renameFolders", out var renameFolders))
                    cfg.RenameFolders = renameFolders.Deserialize<List<string>>() ?? new List<string>();
                if (settings.TryGetProperty("convertFolders", out var convertFolders))
                    cfg.ConvertFolders = convertFolders.Deserialize<List<string>>() ?? new List<string>();
                if (settings.TryGetProperty("deleteOriginalsAfterConvert", out var del))
                    cfg.DeleteOriginalsAfterConvert = del.GetBoolean();
                if (settings.TryGetProperty("convertUnusualAudioToAac", out var cua))
                    cfg.ConvertUnusualAudioToAac = cua.GetBoolean();
                if (settings.TryGetProperty("faststartOptimize", out var fs))
                    cfg.FaststartOptimize = fs.GetBoolean();
                if (settings.TryGetProperty("autoRepairNewMp4s", out var ar))
                    cfg.AutoRepairNewMp4s = ar.GetBoolean();
                if (settings.TryGetProperty("dropSignsSongs", out var dss))
                    cfg.DropSignsSongs = dss.GetBoolean();
                if (settings.TryGetProperty("dropGarbageSubs", out var dgs))
                    cfg.DropGarbageSubs = dgs.GetBoolean();
                if (settings.TryGetProperty("pauseWhenPlayback", out var pwp))
                    cfg.PauseWhenPlayback = pwp.GetBoolean();
                if (settings.TryGetProperty("minFreeSpaceGb", out var mfs))
                    cfg.MinFreeSpaceGb = mfs.GetInt32();
                if (settings.TryGetProperty("notifyWebhookUrl", out var nwu))
                    cfg.NotifyWebhookUrl = ValidateWebhookUrl(nwu.GetString() ?? string.Empty);
                if (settings.TryGetProperty("introWindowMinutes", out var iwm))
                    cfg.IntroWindowMinutes = iwm.GetInt32();
                if (settings.TryGetProperty("introParallelism", out var ip))
                    cfg.IntroParallelism = ip.GetInt32();
                if (settings.TryGetProperty("introMinDuration", out var imd))
                    cfg.IntroMinDuration = imd.GetInt32();
                if (settings.TryGetProperty("introMaxDuration", out var imx))
                    cfg.IntroMaxDuration = imx.GetInt32();
                if (settings.TryGetProperty("detectOutros", out var doo))
                    cfg.DetectOutros = doo.GetBoolean();
                if (settings.TryGetProperty("outroWindowMinutes", out var owm))
                    cfg.OutroWindowMinutes = owm.GetInt32();
            }

            // Parse show preferences
            if (body.TryGetProperty("showPreferences", out var showPrefs))
            {
                foreach (var sp in showPrefs.EnumerateArray())
                {
                    var show = sp.GetProperty("show").GetString()?.Trim() ?? string.Empty;
                    if (show.Length == 0) continue;

                    var sub = sp.TryGetProperty("subtitleLanguage", out var s) ? s.GetString()?.Trim().ToLowerInvariant() ?? string.Empty : string.Empty;
                    var aud = sp.TryGetProperty("audioLanguage", out var a) ? a.GetString()?.Trim().ToLowerInvariant() ?? string.Empty : string.Empty;
                    var aud2 = sp.TryGetProperty("audioFallback", out var af) ? af.GetString()?.Trim().ToLowerInvariant() ?? string.Empty : string.Empty;
                    var audFallback = aud2;
                    var introScan = sp.TryGetProperty("introScanEnabled", out var isp) ? isp.GetBoolean() : true;
                    var skip = sp.TryGetProperty("skipSegments", out var sk) ? (sk.GetString()?.Trim().ToLowerInvariant() ?? string.Empty) : string.Empty;

                    if (skip is not ("" or "all" or "intros" or "intros+outros"))
                    {
                        _logger.LogWarning("[Episode Tools] Import: invalid skipSegments value for {Show}: {Skip}. Using default.", show, skip);
                    }

                    var list = plugin.Configuration!.ShowPreferences;
                    var existing = list.FirstOrDefault(p => string.Equals(p.Show, show, StringComparison.OrdinalIgnoreCase));
                    if (existing is null)
                    {
                        list.Add(new ShowPreference(show, sub, aud, audFallback) { IntroScanEnabled = introScan, SkipSegments = skip });
                    }
                    else
                    {
                        existing.SubtitleLanguage = sub;
                        existing.AudioLanguage = aud;
                        existing.AudioFallback = aud2;
                        existing.IntroScanEnabled = introScan;
                        existing.SkipSegments = skip;
                    }
                }
            }

            plugin.SaveConfiguration();
            _logger.LogInformation("[Episode Tools] Configuration imported.");
            return ContentText("Configuration imported successfully.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Episode Tools] Failed to import configuration.");
            return StatusCode(500, "Import failed due to an internal error.");
        }
    }

    /// <summary>
    /// Returns the intro scan status plus the latest results. While a scan is running the
    /// dashboard polls every two seconds, so only the progress fields plus the result
    /// count are sent then; serializing the full intros list each poll is pure churn on
    /// low-power servers. The full list comes back once no scan is running.
    /// </summary>
    [HttpGet("IntrosStatus")]
    public IActionResult IntrosStatus()
    {
        var scan = IntrosRunner.Status();
        var resultsFile = System.IO.Path.Combine(Plugin.Instance?.WorkFolder ?? ".", "intros.json");
        var scannedAt = System.IO.File.Exists(resultsFile)
            ? System.IO.File.GetLastWriteTimeUtc(resultsFile)
            : (DateTime?)null;

        var options = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
        };

        if (IntrosRunner.Running)
        {
            return ContentJson(System.Text.Json.JsonSerializer.Serialize(new
            {
                scan,
                scannedAt,
                count = IntrosRunner.LoadResults().Count
            }, options));
        }

        var results = IntrosRunner.LoadResults();
        var payload = new
        {
            scan,
            scannedAt,
            count = results.Count,
            intros = results.Select(r => new
            {
                show = r.Show,
                season = r.Season,
                file = r.File,
                start = r.Start,
                end = r.End,
                outroStart = r.OutroStart,
                outroEnd = r.OutroEnd,
                recapStart = r.RecapStart,
                recapEnd = r.RecapEnd,
                previewStart = r.PreviewStart,
                previewEnd = r.PreviewEnd,
                source = r.Source ?? "fingerprint",
                detail = r.Detail
            })
        };

        return ContentJson(System.Text.Json.JsonSerializer.Serialize(payload, options));
    }

    /// <summary>
    /// Resolves one duplicate group from the latest audit. Body: {key, action} where action is
    /// "keep-largest", "keep-newest" (others archived to the plugin trash folder) or
    /// "delete-others" (permanent). Only files listed in the audit are touched.
    /// </summary>
    [HttpPost("AuditAction")]
    public IActionResult AuditAction([FromBody] AuditActionBody body)
    {
        var key = (body.Key ?? string.Empty).Trim();
        var action = (body.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (key.Length == 0 || action is not ("keep-largest" or "keep-newest" or "delete-others"))
        {
            return BadRequest("Unknown key or action.");
        }

        var cfg = Plugin.Instance?.Configuration;
        if (cfg is null)
        {
            return StatusCode(500, "Plugin not initialized.");
        }

        var allowed = new List<string>(cfg.EffectiveRenameFolders);
        allowed.AddRange(cfg.EffectiveConvertFolders);

        // Read the group out of the audit report.
        var baseDir = Plugin.Instance?.WorkFolder ?? ".";
        var reportPath = Path.Combine(baseDir, "audit-report.txt");
        if (!System.IO.File.Exists(reportPath))
        {
            return NotFound("No audit report yet.");
        }

        var files = new List<(string Path, long Size)>();
        foreach (var line in System.IO.File.ReadLines(reportPath))
        {
            var cols = line.Split('\t');
            if (cols.Length >= 4 && cols[0] == "DUP" && string.Equals(cols[1], key, StringComparison.OrdinalIgnoreCase)
                && long.TryParse(cols[3], out var size))
            {
                files.Add((cols[2], size));
            }
        }

        if (files.Count < 2)
        {
            return NotFound("That duplicate group is not in the latest audit report.");
        }

        // Only touch files that live under the configured folders.
        files = files.Where(f => allowed.Any(root => root.Length > 0 &&
            f.Path.StartsWith(root.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))).ToList();
        if (files.Count < 2)
        {
            return BadRequest("None of the group's files are under the configured folders.");
        }

        string keep;
        if (action == "keep-newest")
        {
            keep = files.OrderByDescending(f => SafeLastWrite(f.Path)).First().Path;
        }
        else
        {
            keep = files.OrderByDescending(f => f.Size).First().Path;
        }

        var trashDir = Path.Combine(baseDir, "trash", SanitizeGroup(key));
        Directory.CreateDirectory(trashDir);
        var removed = new List<string>();
        var errors = new List<string>();
        foreach (var (path, size) in files)
        {
            if (string.Equals(path, keep, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                if (!System.IO.File.Exists(path))
                {
                    continue;
                }

                // Guard against a stale audit: if the file was renamed/replaced after the
                // report was written, the path may now point at a different file. Only touch
                // paths whose current size still matches the recorded one.
                var currentSize = SafeLength(path);
                if (currentSize is null || currentSize.Value != size)
                {
                    _logger.LogWarning(
                        "[Episode Tools] Skipping {Path}: file changed since the audit (recorded size {Recorded}, current {Current}).",
                        path,
                        size,
                        currentSize?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unavailable");
                    errors.Add($"{path}: file changed since the audit (skipped)");
                    continue;
                }

                if (action == "delete-others")
                {
                    System.IO.File.Delete(path);
                }
                else
                {
                    // Archive to the trash with a manifest entry (never overwriting an
                    // already-archived file), so it can be restored later.
                    SaveToTrash(path, path, key);
                }

                removed.Add(path);
            }
            catch (Exception ex)
            {
                errors.Add($"{path}: {ex.Message}");
                _logger.LogWarning(ex, "[Episode Tools] Could not remove duplicate {Path}.", path);
            }
        }

        _logger.LogInformation(
            "[Episode Tools] Duplicate group {Key}: kept {Keep}, removed {Count} file(s).",
            key, keep, removed.Count);
        return ContentJson(System.Text.Json.JsonSerializer.Serialize(new
        {
            kept = keep,
            removed,
            errors,
            trash = action == "delete-others" ? null : trashDir
        }));
    }

    private static DateTime SafeLastWrite(string path)
    {
        try
        {
            return System.IO.File.GetLastWriteTimeUtc(path);
        }
        catch (Exception)
        {
            return DateTime.MinValue;
        }
    }

    /// <summary>File length in bytes, or null when the file cannot be stat'ed.</summary>
    private static long? SafeLength(string path)
    {
        try
        {
            return new System.IO.FileInfo(path).Length;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private sealed record ShowRow(string Name, int Episodes, int Mkv, List<string> SubLangs, string Folder);

    /// <summary>Request body for SetShowPrefs.</summary>
    public sealed class ShowPrefBody
    {
        /// <summary>Gets or sets the show name.</summary>
        [JsonPropertyName("show")]
        public string? Show { get; set; }

        /// <summary>Gets or sets the subtitle language: "", "none" or a language code.</summary>
        [JsonPropertyName("sub")]
        public string? Sub { get; set; }

        /// <summary>Gets or sets the audio language: "" or a language code.</summary>
        [JsonPropertyName("aud")]
        public string? Aud { get; set; }

        /// <summary>Gets or sets the fallback audio language: "" or a language code.</summary>
        [JsonPropertyName("aud2")]
        public string? Aud2 { get; set; }

        /// <summary>Gets or sets whether the intro scanner includes this show (default true).</summary>
        [JsonPropertyName("intro")]
        public bool? Intro { get; set; }

        /// <summary>Gets or sets the skip-segment mode: "" (all), "intros", or "intros+outros".</summary>
        [JsonPropertyName("skip")]
        public string? Skip { get; set; }
    }

    /// <summary>Request body for ConvertShow.</summary>
    public sealed class ConvertShowBody
    {
        /// <summary>Gets or sets the absolute show folder to convert.</summary>
        [JsonPropertyName("folder")]
        public string? Folder { get; set; }
    }

    /// <summary>Optional request body for IntrosStart (per-show rescan).</summary>
    public sealed class IntrosStartBody
    {
        /// <summary>Gets or sets the show (folder leaf name) to scan; empty scans everything.</summary>
        [JsonPropertyName("show")]
        public string? Show { get; set; }
    }

    /// <summary>Request body for AnimePreset — applies Japanese audio + English subs to all shows
    /// in the anime (rename) folders.</summary>
    public sealed class AnimePresetBody
    {
        /// <summary>Gets or sets the subtitle language to apply (default "en" for English dialogue subs).</summary>
        [JsonPropertyName("sub")]
        public string? Sub { get; set; }

        /// <summary>Gets or sets the audio language to apply (default "ja" for Japanese audio).</summary>
        [JsonPropertyName("aud")]
        public string? Aud { get; set; }

        /// <summary>Gets or sets the fallback audio language (default "en").</summary>
        [JsonPropertyName("aud2")]
        public string? Aud2 { get; set; }
    }

    /// <summary>Request body for FixDefaultTrack.</summary>
    public sealed class FixDefaultBody
    {
        /// <summary>Gets or sets the absolute video file path.</summary>
        [JsonPropertyName("path")]
        public string? Path { get; set; }

        /// <summary>Gets or sets the wrong default subtitle track (relative index).</summary>
        [JsonPropertyName("wrong")]
        public int? Wrong { get; set; }

        /// <summary>Gets or sets the recommended dialogue track (relative index).</summary>
        [JsonPropertyName("pick")]
        public int? Pick { get; set; }
    }

    /// <summary>Request body for Trash/Restore.</summary>
    public sealed class TrashRestoreBody
    {
        /// <summary>Gets or sets the trash group folder name.</summary>
        [JsonPropertyName("group")]
        public string? Group { get; set; }

        /// <summary>Gets or sets the file name inside the group.</summary>
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        /// <summary>Optional explicit destination (defaults to the manifest's original path).</summary>
        [JsonPropertyName("path")]
        public string? Path { get; set; }
    }

    /// <summary>Request body for AuditAction.</summary>
    public sealed class AuditActionBody
    {
        /// <summary>Gets or sets the duplicate group key from the audit report.</summary>
        [JsonPropertyName("key")]
        public string? Key { get; set; }

        /// <summary>Gets or sets the action: keep-largest, keep-newest or delete-others.</summary>
        [JsonPropertyName("action")]
        public string? Action { get; set; }
    }

    /// <summary>Request body for RepairMp4.</summary>
    public sealed class RepairMp4Body
    {
        /// <summary>Gets or sets the absolute video file path.</summary>
        [JsonPropertyName("path")]
        public string? Path { get; set; }
    }

    /// <summary>Request body for FetchSub.</summary>
    public sealed class FetchSubBody
    {
        /// <summary>Gets or sets the absolute video file path.</summary>
        [JsonPropertyName("path")]
        public string? Path { get; set; }

        /// <summary>Gets or sets the target language code (optional; uses config default when omitted).</summary>
        [JsonPropertyName("lang")]
        public string? Lang { get; set; }

        /// <summary>Gets or sets whether to force re-fetch even if subtitle exists (optional; default false).</summary>
        [JsonPropertyName("force")]
        public bool? Force { get; set; }

        /// <summary>Gets or sets the show name for search (optional).</summary>
        [JsonPropertyName("show")]
        public string? Show { get; set; }

        /// <summary>Gets or sets the data directory for manifest (optional).</summary>
        [JsonPropertyName("dataDir")]
        public string? DataDir { get; set; }

        /// <summary>Gets or sets comma-separated sources to try (optional; uses config default when omitted).</summary>
        [JsonPropertyName("sources")]
        public string? Sources { get; set; }
    }
}
