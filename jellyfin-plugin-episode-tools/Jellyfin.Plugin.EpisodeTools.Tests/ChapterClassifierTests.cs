using System.Collections.Generic;
using Xunit;

namespace Jellyfin.Plugin.EpisodeTools.Tests;

using ChapterPoint = Jellyfin.Plugin.EpisodeTools.Intros.ChapterPoint;
using ChapterClassifier = Jellyfin.Plugin.EpisodeTools.Intros.ChapterClassifier;

public class ChapterClassifierTests
{
    private static ChapterPoint Cp(double s, double e, string t) =>
        new ChapterPoint { Start = s, End = e, Title = t };

    [Fact]
    public void FindIntro_FindsStandardOp()
    {
        var chapters = new List<ChapterPoint>
        {
            Cp(0, 10, "Recap"),
            Cp(10, 90, "OP"),
            Cp(90, 1200, "Main Episode"),
        };
        var win = ChapterClassifier.FindIntro(chapters, 15, 120, 1200);
        Assert.NotNull(win);
        Assert.Equal(10, win.Start);
        Assert.Equal(90, win.End);
    }

    [Fact]
    public void FindIntro_HandlesNcop()
    {
        var chapters = new List<ChapterPoint>
        {
            Cp(0, 10, "Recap"),
            Cp(10, 95, "NC OP"),
            Cp(95, 1200, "Main"),
        };
        var win = ChapterClassifier.FindIntro(chapters, 15, 120, 1200);
        Assert.NotNull(win);
        Assert.Equal(10, win.Start);
        Assert.Equal(95, win.End);
    }

    [Fact]
    public void FindIntro_HandlesBareOp()
    {
        var chapters = new List<ChapterPoint>
        {
            Cp(0, 10, "Recap"),
            Cp(10, 85, "OP"),
            Cp(85, 1200, "Episode"),
        };
        var win = ChapterClassifier.FindIntro(chapters, 15, 120, 1200);
        Assert.NotNull(win);
        Assert.Equal(10, win.Start);
        Assert.Equal(85, win.End);
    }

    [Fact]
    public void FindIntro_RejectsAtZero()
    {
        // OP at absolute 0 should be rejected (bumper)
        var chapters = new List<ChapterPoint>
        {
            Cp(0, 90, "OP"),
            Cp(90, 1200, "Main"),
        };
        var win = ChapterClassifier.FindIntro(chapters, 15, 120, 1200);
        Assert.Null(win);
    }

    [Fact]
    public void FindIntro_RejectsTooShort()
    {
        // Duration below minDuration (15s) and hard floor (10s)
        var chapters = new List<ChapterPoint>
        {
            Cp(10, 20, "OP"),
            Cp(20, 1200, "Main"),
        };
        var win = ChapterClassifier.FindIntro(chapters, 15, 120, 1200);
        Assert.Null(win);
    }

    [Fact]
    public void FindIntro_RejectsTooLong()
    {
        // Duration > maxDuration
        var chapters = new List<ChapterPoint>
        {
            Cp(10, 200, "OP"),
            Cp(200, 1200, "Main"),
        };
        var win = ChapterClassifier.FindIntro(chapters, 15, 120, 1200);
        Assert.Null(win);
    }

    [Fact]
    public void FindIntro_RejectsMoreThan60PercentOfFile()
    {
        // >60% of file duration should be rejected
        var chapters = new List<ChapterPoint>
        {
            Cp(10, 800, "OP"),
            Cp(800, 1200, "Main"),
        };
        var win = ChapterClassifier.FindIntro(chapters, 15, 900, 1200);
        Assert.Null(win);
    }

    [Fact]
    public void FindOutro_FindsStandardEd()
    {
        var chapters = new List<ChapterPoint>
        {
            Cp(0, 1100, "Main"),
            Cp(1100, 1190, "ED"),
            Cp(1190, 1200, "Next Episode"),
        };
        var win = ChapterClassifier.FindOutro(chapters, 15, 120, 1200);
        Assert.NotNull(win);
        Assert.Equal(1100, win.Start);
        Assert.Equal(1190, win.End);
    }

    [Fact]
    public void FindOutro_HandlesBareEd()
    {
        var chapters = new List<ChapterPoint>
        {
            Cp(0, 1100, "Main"),
            Cp(1100, 1185, "ED"),
            Cp(1185, 1200, "Preview"),
        };
        var win = ChapterClassifier.FindOutro(chapters, 15, 120, 1200);
        Assert.NotNull(win);
        Assert.Equal(1100, win.Start);
        Assert.Equal(1185, win.End);
    }

    [Fact]
    public void FindRecap_FindsRecap()
    {
        var chapters = new List<ChapterPoint>
        {
            Cp(1, 16, "Previously On"), // start > 0.5 to pass bumper check
            Cp(16, 90, "OP"),
            Cp(90, 1200, "Main"),
        };
        var win = ChapterClassifier.FindRecap(chapters, 15, 120, 1200);
        Assert.NotNull(win);
        Assert.Equal(1, win.Start);
        Assert.Equal(16, win.End);
    }

    [Fact]
    public void FindRecap_FindsBareRecap()
    {
        var chapters = new List<ChapterPoint>
        {
            Cp(1, 21, "Recap"),
            Cp(21, 90, "OP"),
            Cp(90, 1200, "Main"),
        };
        var win = ChapterClassifier.FindRecap(chapters, 15, 120, 1200);
        Assert.NotNull(win);
        Assert.Equal(1, win.Start);
        Assert.Equal(21, win.End);
    }

    [Fact]
    public void FindPreview_FindsPreview()
    {
        var chapters = new List<ChapterPoint>
        {
            Cp(0, 500, "Main"),
            Cp(500, 580, "ED"),
            Cp(580, 600, "Next Episode"),
        };
        var win = ChapterClassifier.FindPreview(chapters, 10, 120, 600); // minDuration=10 so 20s preview passes
        Assert.NotNull(win);
        Assert.Equal(580, win.Start);
        Assert.Equal(600, win.End);
    }

    [Fact]
    public void FindPreview_FindsBarePreview()
    {
        var chapters = new List<ChapterPoint>
        {
            Cp(0, 500, "Main"),
            Cp(500, 580, "ED"),
            Cp(580, 600, "Preview"),
        };
        var win = ChapterClassifier.FindPreview(chapters, 10, 120, 600);
        Assert.NotNull(win);
        Assert.Equal(580, win.Start);
        Assert.Equal(600, win.End);
    }

    [Fact]
    public void IsIntro_DoesNotMatchFragments()
    {
        // "props" contains "op" but shouldn't match
        Assert.False(ChapterClassifier.IsIntro("props"));
        Assert.False(ChapterClassifier.IsIntro("copilot"));
        Assert.False(ChapterClassifier.IsIntro("topic"));
    }

    [Fact]
    public void IsOutro_DoesNotMatchPostCredits()
    {
        // "post credits" is a bounder, not an outro
        Assert.False(ChapterClassifier.IsOutro("post credits"));
    }

    [Fact]
    public void IsRecap_DoesNotMatchFragments()
    {
        Assert.False(ChapterClassifier.IsRecap("scrapped"));
    }

    [Fact]
    public void ClassifyStoredChapters_ReturnsNullForEmpty()
    {
        var result = ChapterClassifier.ClassifyStoredChapters(
            new List<(string?, double)>(), 1200, 15, 120, false);
        Assert.Null(result.Intro);
        Assert.Null(result.Outro);
    }
}