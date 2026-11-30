using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EpisodeTools.Intros;

/// <summary>
/// Serves the intros found by the fast intro scanner as standard media segments, so every
/// Jellyfin client can offer an intro skip button. Runs after the "8. Scan intros" task has
/// stored its results; the built-in "Extract media segments" task copies them into the server.
/// </summary>
public sealed class EpisodeToolsSegmentProvider : IMediaSegmentProvider
{
    private readonly ILibraryManager _libraryManager;
    private readonly IChapterManager _chapterManager;
    private readonly ILogger<EpisodeToolsSegmentProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="EpisodeToolsSegmentProvider"/> class.
    /// </summary>
    public EpisodeToolsSegmentProvider(
        ILibraryManager libraryManager,
        IChapterManager chapterManager,
        ILogger<EpisodeToolsSegmentProvider> logger)
    {
        _libraryManager = libraryManager;
        _chapterManager = chapterManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Episode Tools Intros";

    /// <inheritdoc />
    public ValueTask<bool> Supports(BaseItem item)
    {
        if (item is not Episode episode || string.IsNullOrEmpty(episode.Path) || !File.Exists(episode.Path))
        {
            return ValueTask.FromResult(false);
        }

        // Scanner results, or chapters Jellyfin has already stored for the episode (the
        // provider can classify those itself — see GetMediaSegments).
        if (IntrosRunner.HasAnySegment(episode.Path))
        {
            return ValueTask.FromResult(true);
        }

        return ValueTask.FromResult(HasUsableChapters(episode));
    }

    /// <summary>True when Jellyfin's database already holds two or more chapters for the item.</summary>
    private bool HasUsableChapters(BaseItem item)
    {
        try
        {
            return _chapterManager.GetChapters(item.Id).Count >= 2;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Episode Tools] chapter lookup failed for {Path}.", item.Path);
            return false;
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(
        MediaSegmentGenerationRequest request, CancellationToken cancellationToken)
    {
        var results = new List<MediaSegmentDto>();

        try
        {
            var item = _libraryManager.GetItemById(request.ItemId);
            var path = item?.Path;
            if (string.IsNullOrEmpty(path))
            {
                return Task.FromResult<IReadOnlyList<MediaSegmentDto>>(results);
            }

            // Per-show skip-segment filter: "" or "all" = everything, "intros" = intros only,
            // "intros+outros" = intros + outros. Recap/preview always pass (they are chapter-
            // derived and never need fingerprinting).
            var skipMode = GetSkipModeForPath(path);

            var intro = IntrosRunner.LoadResults().FirstOrDefault(i =>
                string.Equals(i.File, path, StringComparison.OrdinalIgnoreCase));
            if (intro is null)
            {
                // Fallback: Jellyfin may already have probed chapters for this episode
                // during its own metadata refresh. Classify them here so a well-tagged file
                // gets skip buttons even before an "8. Scan intros" run covers it.
                intro = TryChapterFallback(item!);
                if (intro is null)
                {
                    return Task.FromResult<IReadOnlyList<MediaSegmentDto>>(results);
                }
            }

            // Skip when an identical segment from an earlier run is already stored.
            var startTicks = (long)(intro.Start * TimeSpan.TicksPerSecond);
            var endTicks = (long)(intro.End * TimeSpan.TicksPerSecond);

            // Clamp to the file runtime: a mistyped override end must not publish an intro
            // segment that reaches past the end of the video. Drop inverted/zero-length
            // windows instead of emitting a broken segment.
            if (item?.RunTimeTicks is > 0)
            {
                endTicks = Math.Min(endTicks, item.RunTimeTicks.Value - 1);
            }

            if (startTicks < endTicks && (skipMode == "all" || skipMode == "" || skipMode == "intros" || skipMode == "intros+outros"))
            {
                var hasIntro = false;
                foreach (var existing in request.ExistingSegments)
                {
                    if (existing.Type == MediaSegmentType.Intro &&
                        Math.Abs(existing.StartTicks - startTicks) < TimeSpan.TicksPerSecond &&
                        Math.Abs(existing.EndTicks - endTicks) < TimeSpan.TicksPerSecond)
                    {
                        hasIntro = true;
                        break;
                    }
                }

                if (!hasIntro)
                {
                    results.Add(new MediaSegmentDto
                    {
                        Id = StableId(path, "Intro"),
                        ItemId = request.ItemId,
                        Type = MediaSegmentType.Intro,
                        StartTicks = startTicks,
                        EndTicks = endTicks
                    });
                }
            }

            // Outros/credits (F2): published only while the setting is on, so turning it
            // off stops new segments without touching stored ones.
            var detectOutros = (Plugin.Instance?.Configuration?.DetectOutros).GetValueOrDefault(false);
            if (detectOutros && (skipMode == "all" || skipMode == "" || skipMode == "intros+outros") &&
                intro.OutroStart is { } outroStart && intro.OutroEnd is { } outroEnd &&
                outroEnd - outroStart >= 1)
            {
                var outroStartTicks = (long)(outroStart * TimeSpan.TicksPerSecond);
                var outroEndTicks = (long)(outroEnd * TimeSpan.TicksPerSecond);
                if (item?.RunTimeTicks is > 0)
                {
                    outroEndTicks = Math.Min(outroEndTicks, item.RunTimeTicks.Value - 1);
                }

                if (outroStartTicks < outroEndTicks)
                {
                    var hasOutro = false;
                    foreach (var existing in request.ExistingSegments)
                    {
                        if (existing.Type == MediaSegmentType.Outro &&
                            Math.Abs(existing.StartTicks - outroStartTicks) < TimeSpan.TicksPerSecond &&
                            Math.Abs(existing.EndTicks - outroEndTicks) < TimeSpan.TicksPerSecond)
                        {
                            hasOutro = true;
                            break;
                        }
                    }

                    if (!hasOutro)
                    {
                        results.Add(new MediaSegmentDto
                        {
                            Id = StableId(path, "Outro"),
                            ItemId = request.ItemId,
                            Type = MediaSegmentType.Outro,
                            StartTicks = outroStartTicks,
                            EndTicks = outroEndTicks
                        });
                    }
                }
            }

            // Recap/preview chapters: published from scanner results regardless of DetectOutros,
            // since they are chapter-derived and never need fingerprinting.
            if (intro.RecapStart is { } recapStart && intro.RecapEnd is { } recapEnd &&
                recapEnd - recapStart >= 1)
            {
                var recapStartTicks = (long)(recapStart * TimeSpan.TicksPerSecond);
                var recapEndTicks = (long)(recapEnd * TimeSpan.TicksPerSecond);
                if (item?.RunTimeTicks is > 0)
                {
                    recapEndTicks = Math.Min(recapEndTicks, item.RunTimeTicks.Value - 1);
                }

                if (recapStartTicks < recapEndTicks)
                {
                    var hasRecap = false;
                    foreach (var existing in request.ExistingSegments)
                    {
                        if (existing.Type == MediaSegmentType.Recap &&
                            Math.Abs(existing.StartTicks - recapStartTicks) < TimeSpan.TicksPerSecond &&
                            Math.Abs(existing.EndTicks - recapEndTicks) < TimeSpan.TicksPerSecond)
                        {
                            hasRecap = true;
                            break;
                        }
                    }

                    if (!hasRecap)
                    {
                        results.Add(new MediaSegmentDto
                        {
                            Id = StableId(path, "Recap"),
                            ItemId = request.ItemId,
                            Type = MediaSegmentType.Recap,
                            StartTicks = recapStartTicks,
                            EndTicks = recapEndTicks
                        });
                    }
                }
            }

            if (intro.PreviewStart is { } previewStart && intro.PreviewEnd is { } previewEnd &&
                previewEnd - previewStart >= 1)
            {
                var previewStartTicks = (long)(previewStart * TimeSpan.TicksPerSecond);
                var previewEndTicks = (long)(previewEnd * TimeSpan.TicksPerSecond);
                if (item?.RunTimeTicks is > 0)
                {
                    previewEndTicks = Math.Min(previewEndTicks, item.RunTimeTicks.Value - 1);
                }

                if (previewStartTicks < previewEndTicks)
                {
                    var hasPreview = false;
                    foreach (var existing in request.ExistingSegments)
                    {
                        if (existing.Type == MediaSegmentType.Preview &&
                            Math.Abs(existing.StartTicks - previewStartTicks) < TimeSpan.TicksPerSecond &&
                            Math.Abs(existing.EndTicks - previewEndTicks) < TimeSpan.TicksPerSecond)
                        {
                            hasPreview = true;
                            break;
                        }
                    }

                    if (!hasPreview)
                    {
                        results.Add(new MediaSegmentDto
                        {
                            Id = StableId(path, "Preview"),
                            ItemId = request.ItemId,
                            Type = MediaSegmentType.Preview,
                            StartTicks = previewStartTicks,
                            EndTicks = previewEndTicks
                        });
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Episode Tools] Providing intro segments failed.");
        }

        return Task.FromResult<IReadOnlyList<MediaSegmentDto>>(results);
    }

    /// <summary>
    /// Classifies Jellyfin's stored chapters for an item into intro/outro windows. Returns
    /// null when there is nothing usable. Outros are only classified while DetectOutros is
    /// on, mirroring the scanner.
    /// </summary>
    private IntroResult? TryChapterFallback(BaseItem item)
    {
        try
        {
            var cfg = Plugin.Instance?.Configuration;
            if (cfg is null)
            {
                return null;
            }

            var stored = _chapterManager.GetChapters(item.Id);
            if (stored.Count < 2)
            {
                return null;
            }

            var duration = (item.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond;
            var min = Math.Clamp(cfg.IntroMinDuration, 5, 300);
            var max = Math.Clamp(cfg.IntroMaxDuration, min, 600);

            var chapters = new List<(string? Name, double Start)>(stored.Count);
            foreach (var chapter in stored)
            {
                chapters.Add((chapter.Name, ChapterClassifier.TicksToSeconds(chapter.StartPositionTicks)));
            }

            var (winIntro, winOutro) = ChapterClassifier.ClassifyStoredChapters(
                chapters, duration, min, max, cfg.DetectOutros);
            if (winIntro is null && winOutro is null)
            {
                return null;
            }

            _logger.LogDebug(
                "[Episode Tools] Serving {Count} segment(s) for {Path} from embedded chapters (no scan result yet).",
                (winIntro is not null ? 1 : 0) + (winOutro is not null ? 1 : 0),
                item.Path);

            return new IntroResult
            {
                File = item.Path ?? string.Empty,
                Show = string.Empty,
                Season = string.Empty,
                Start = winIntro?.Start ?? 0,
                End = winIntro?.End ?? 0,
                OutroStart = winOutro?.Start,
                OutroEnd = winOutro?.End
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Episode Tools] chapter fallback classification failed for {Path}.", item.Path);
            return null;
        }
    }

    /// <summary>
    /// Returns the per-show skip-segment mode for a file path ("" / "all" / "intros" /
    /// "intros+outros"), derived from the show's folder name matched against ShowPreferences.
    /// </summary>
    private static string GetSkipModeForPath(string path)
    {
        try
        {
            var cfg = Plugin.Instance?.Configuration;
            if (cfg?.ShowPreferences is null)
            {
                return string.Empty;
            }

            var dir = Path.GetDirectoryName(path) ?? string.Empty;
            var show = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (show.Length == 0)
            {
                return string.Empty;
            }

            var pref = cfg.ShowPreferences.FirstOrDefault(p =>
                string.Equals(p.Show, show, StringComparison.OrdinalIgnoreCase));
            return (pref?.SkipSegments ?? string.Empty).Trim().ToLowerInvariant();
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    /// <inheritdoc />
    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    private static Guid StableId(string path, string kind)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("EpisodeTools" + kind + ":" + path.ToUpperInvariant());
        return new Guid(System.Security.Cryptography.MD5.HashData(bytes));
    }
}
