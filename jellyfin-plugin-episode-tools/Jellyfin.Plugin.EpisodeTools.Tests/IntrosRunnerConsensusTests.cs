using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Jellyfin.Plugin.EpisodeTools.Tests;

using TimeRange = Jellyfin.Plugin.EpisodeTools.Intros.IntrosRunner.TimeRange;
using MatchCluster = Jellyfin.Plugin.EpisodeTools.Intros.IntrosRunner.MatchCluster;
using ConsensusBound = Jellyfin.Plugin.EpisodeTools.Intros.IntrosRunner.ConsensusBound;
using IntrosRunner = Jellyfin.Plugin.EpisodeTools.Intros.IntrosRunner;

public class IntrosRunnerConsensusTests
{
    private static IntrosRunner.Job Job(string path) =>
        new IntrosRunner.Job { Path = path };

    private static (string A, string B, TimeRange ARange, TimeRange BRange) M(
        string a, string b, double aStart, double aEnd, double bStart, double bEnd)
        => (a, b,
            new TimeRange(aStart, aEnd),
            new TimeRange(bStart, bEnd));

    [Fact]
    public void Median_EvenCount_ReturnsAverageOfMiddleTwo()
    {
        var values = new List<double> { 1.0, 2.0, 3.0, 4.0 };
        var median = IntrosRunner.Median(values);
        Assert.Equal(2.5, median);
    }

    [Fact]
    public void Median_OddCount_ReturnsMiddle()
    {
        var values = new List<double> { 1.0, 2.0, 3.0 };
        var median = IntrosRunner.Median(values);
        Assert.Equal(2.0, median);
    }

    [Fact]
    public void Median_EmptyList_ReturnsZero()
    {
        var values = new List<double>();
        var median = IntrosRunner.Median(values);
        Assert.Equal(0.0, median);
    }

    [Fact]
    public void BuildConsensus_SingleCluster_MatchesAllFiles()
    {
        var jobs = new List<IntrosRunner.Job> { Job("a"), Job("b"), Job("c") };
        var matches = new List<(string A, string B, TimeRange ARange, TimeRange BRange)>
        {
            M("a", "b", 10, 90, 10, 90),
            M("a", "c", 10, 90, 10, 90),
            M("b", "c", 10, 90, 10, 90),
        };
        var result = IntrosRunner.BuildConsensus(jobs, matches, null, "test");

        Assert.Equal(3, result.Count);
        Assert.Equal(10, result["a"].Start);
        Assert.Equal(90, result["a"].End);
        Assert.Equal(10, result["b"].Start);
        Assert.Equal(90, result["b"].End);
        Assert.Equal(10, result["c"].Start);
        Assert.Equal(90, result["c"].End);
    }

    [Fact]
    public void BuildConsensus_TwoDisjointClusters_BothKept()
    {
        var jobs = new List<IntrosRunner.Job> { Job("a"), Job("b"), Job("c"), Job("d") };
        var matches = new List<(string A, string B, TimeRange ARange, TimeRange BRange)>
        {
            M("a", "b", 10, 90, 10, 90),
            M("c", "d", 100, 180, 100, 180),
        };
        var result = IntrosRunner.BuildConsensus(jobs, matches, null, "test");
        Assert.Equal(4, result.Count);
        Assert.Equal(10, result["a"].Start);
        Assert.Equal(90, result["a"].End);
        Assert.Equal(100, result["c"].Start);
        Assert.Equal(180, result["c"].End);
    }

    [Fact]
    public void BuildConsensus_DifferentColdOpens_OffsetMatching()
    {
        var jobs = new List<IntrosRunner.Job> { Job("a"), Job("b") };
        var matches = new List<(string A, string B, TimeRange ARange, TimeRange BRange)>
        {
            M("a", "b", 10, 90, 20, 100),
        };
        var result = IntrosRunner.BuildConsensus(jobs, matches, null, "test");

        Assert.Equal(2, result.Count);
        Assert.Equal(10, result["a"].Start);
        Assert.Equal(90, result["a"].End);
        Assert.Equal(20, result["b"].Start);
        Assert.Equal(100, result["b"].End);
    }

    [Fact]
    public void SplitCluster_SeparatesAdjacentRanges()
    {
        var cluster = new IntrosRunner.MatchCluster
        {
            Items = new List<(string A, string B, TimeRange ARange, TimeRange BRange)>
            {
                ("a", "b", new TimeRange(10, 90), new TimeRange(10, 90)),
                ("a", "c", new TimeRange(90, 170), new TimeRange(90, 170)),
            }
        };

        var splits = IntrosRunner.SplitCluster(cluster);
        Assert.Equal(2, splits.Count());
    }

    [Fact]
    public void ClusterRanges_GroupsByDurationTolerance()
    {
        var matches = new List<(string A, string B, TimeRange ARange, TimeRange BRange)>
        {
            M("a", "b", 10, 90, 10, 90),
            M("a", "c", 10, 92, 10, 92),
            M("a", "d", 10, 120, 10, 120),
        };

        var clusters = IntrosRunner.ClusterRanges(matches);
        Assert.Equal(2, clusters.Count);
    }

    [Fact]
    public void MedianRangeForFile_ReturnsMedianOfFileRanges()
    {
        var cluster = new IntrosRunner.MatchCluster
        {
            Items = new List<(string A, string B, TimeRange ARange, TimeRange BRange)>
            {
                ("a", "b", new TimeRange(10, 90), new TimeRange(10, 90)),
                ("a", "c", new TimeRange(12, 92), new TimeRange(12, 92)),
                ("a", "d", new TimeRange(8, 88), new TimeRange(8, 88)),
            },
        };
        var median = IntrosRunner.MedianRangeForFile(cluster, "a");
        Assert.Equal(10, median.Start);
        Assert.Equal(90, median.End);
    }

    [Fact]
    public void BuildConsensus_DemotesChainedRecap()
    {
        var jobs = new List<IntrosRunner.Job> { Job("a"), Job("b") };
        var matches = new List<(string A, string B, TimeRange ARange, TimeRange BRange)>
        {
            M("a", "b", 10, 25, 10, 25),
            M("a", "b", 25, 90, 25, 90),
        };

        var result = IntrosRunner.BuildConsensus(jobs, matches, null, "test");

        Assert.True(result.ContainsKey("a"));
        Assert.Equal(25, result["a"].Start);
        Assert.Equal(90, result["a"].End);
    }

    }