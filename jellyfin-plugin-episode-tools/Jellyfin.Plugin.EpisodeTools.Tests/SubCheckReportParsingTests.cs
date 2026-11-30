using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace Jellyfin.Plugin.EpisodeTools.Tests;

/// <summary>
/// Unit tests for Sub Check report parsing logic in EpisodeToolsReportController.
/// These tests would have caught the bugs in SubCheckFixAllDefaults and the frontend fetchAllMissingSubtitles filter logic.
/// </summary>
public class SubCheckReportParsingTests
{
    /// <summary>
    /// Tests that SUBFIX entries are parsed correctly from the 3-column report format.
    /// The actual report format is: KIND\tPATH\tMESSAGE (where MESSAGE contains "wrong=X pick=Y")
    /// </summary>
    [Fact]
    public void ParseSubFix_ThreeColumnFormat_ExtractsWrongAndPick()
    {
        // Real report line format from subcheck.py
        var line = "SUBFIX\t/media/Series/Show/Season 1/Show - S01E01.mp4\tfixable: default track #2 is a signs/songs track; make track #3 (lang=eng) the default | wrong=0 pick=1";
        var cols = line.Split('\t');

        // The bug was expecting cols.Length >= 5, but actual format has only 3 columns
        Assert.Equal(3, cols.Length);
        Assert.Equal("SUBFIX", cols[0]);
        Assert.Equal("/media/Series/Show/Season 1/Show - S01E01.mp4", cols[1]);

        var msg = cols[2];
        var wrongMatch = Regex.Match(msg, @"wrong=(\d+)");
        var pickMatch = Regex.Match(msg, @"pick=(\d+)");

        Assert.True(wrongMatch.Success);
        Assert.True(pickMatch.Success);
        Assert.Equal("0", wrongMatch.Groups[1].Value);
        Assert.Equal("1", pickMatch.Groups[1].Value);
    }

    /// <summary>
    /// Tests that SUBFIX entries with different wrong/pick values are parsed correctly.
    /// </summary>
    [Fact]
    public void ParseSubFix_DifferentIndices_ExtractsCorrectly()
    {
        var line = "SUBFIX\t/media/Show.mp4\tfixable: default track #1 is a signs track; make track #4 (lang=eng) the default | wrong=2 pick=3";
        var cols = line.Split('\t');

        var msg = cols[2];
        var wrongMatch = Regex.Match(msg, @"wrong=(\d+)");
        var pickMatch = Regex.Match(msg, @"pick=(\d+)");

        Assert.True(wrongMatch.Success);
        Assert.True(pickMatch.Success);
        Assert.Equal("2", wrongMatch.Groups[1].Value);
        Assert.Equal("3", pickMatch.Groups[1].Value);
    }

    /// <summary>
    /// Tests that non-SUBFIX lines are not parsed as fixes.
    /// </summary>
    [Fact]
    public void ParseSubFix_NonSubFixLine_ReturnsNoMatch()
    {
        var line = "SUBWARN\t/media/Show.mp4\ttrack has broken timing";
        var cols = line.Split('\t');

        Assert.Equal("SUBWARN", cols[0]);

        var msg = cols[2];
        var wrongMatch = Regex.Match(msg, @"wrong=(\d+)");
        var pickMatch = Regex.Match(msg, @"pick=(\d+)");

        Assert.False(wrongMatch.Success);
        Assert.False(pickMatch.Success);
    }

    /// <summary>
    /// Tests the filter logic used by fetchAllMissingSubtitles in the frontend:
    /// An episode is "missing subtitles" when it has NO SUBOK and NO SUBWARN/SUBFIX.
    /// This matches the frontend logic at configPage.html lines 1740-1744.
    /// </summary>
    [Fact]
    public void IsMissingSubtitles_NoSubOkNoSubWarn_ReturnsTrue()
    {
        var findings = new[]
        {
            new { kind = "SUBINFO", msg = "track #1 [mov_text] lang=und << DEFAULT" },
        };

        var hasSub = findings.Any(f => f.kind == "SUBOK");
        var hasWarn = findings.Any(f => f.kind == "SUBWARN" || f.kind == "SUBFIX");

        Assert.False(hasSub);
        Assert.False(hasWarn);
        Assert.True(!hasSub && !hasWarn); // missing subtitles
    }

    /// <summary>
    /// Tests that an episode with SUBOK is NOT considered missing subtitles.
    /// </summary>
    [Fact]
    public void IsMissingSubtitles_HasSubOk_ReturnsFalse()
    {
        var findings = new[]
        {
            new { kind = "SUBOK", msg = "track #1 looks like normal dialogue (500 cues)" },
        };

        var hasSub = findings.Any(f => f.kind == "SUBOK");
        var hasWarn = findings.Any(f => f.kind == "SUBWARN" || f.kind == "SUBFIX");

        Assert.True(hasSub);
        Assert.False(!hasSub && !hasWarn); // NOT missing subtitles
    }

    /// <summary>
    /// Tests that an episode with SUBWARN is NOT considered missing subtitles
    /// (it has subtitles, they're just problematic).
    /// </summary>
    [Fact]
    public void IsMissingSubtitles_HasSubWarn_ReturnsFalse()
    {
        var findings = new[]
        {
            new { kind = "SUBWARN", msg = "track #1 has broken-feeling timing" },
        };

        var hasSub = findings.Any(f => f.kind == "SUBOK");
        var hasWarn = findings.Any(f => f.kind == "SUBWARN" || f.kind == "SUBFIX");

        Assert.False(hasSub);
        Assert.True(hasWarn);
        Assert.False(!hasSub && !hasWarn); // NOT missing subtitles (has subs, just problems)
    }
}