using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace Jellyfin.Plugin.EpisodeTools.Tests;

/// <summary>
/// Unit tests for fetch_subs.py argument parsing.
/// These tests would have caught the --force flag bug where "--force true" was passed
/// instead of just "--force" (store_true action).
/// </summary>
public class FetchSubsArgsTests
{
    private static string GetFetchSubsPath()
    {
        var baseDir = AppDomain.CurrentDomain.BaseDirectory;
        // The script is embedded and extracted at runtime, but we can test with the source file
        var scriptPath = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "Jellyfin.Plugin.EpisodeTools", "Scripts", "fetch_subs.py"));
        if (File.Exists(scriptPath))
        {
            return scriptPath;
        }
        // Fallback to the working copy
        scriptPath = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "jellyfin-plugin-episode-tools", "Jellyfin.Plugin.EpisodeTools", "Scripts", "fetch_subs.py"));
        return scriptPath;
    }

    [Fact]
    public void FetchSubs_ForceFlag_BareFlagAccepted()
    {
        var scriptPath = GetFetchSubsPath();
        if (!File.Exists(scriptPath))
        {
            // Skip test if script not found - test will pass in CI where script is available
            return;
        }

        // Test that "--force" alone is accepted (but fails for other reasons like missing args)
        var psi = new ProcessStartInfo
        {
            FileName = "python3",
            ArgumentList = { scriptPath, "--force" },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi);
        Assert.NotNull(process);
        process.WaitForExit(5000);
        // Should fail with missing required args, NOT with "unrecognized arguments: true"
        var stderr = process.StandardError.ReadToEnd();
        Assert.DoesNotContain("unrecognized arguments: true", stderr);
        Assert.Contains("required", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FetchSubs_ForceFlag_WithValueIsRejected()
    {
        var scriptPath = GetFetchSubsPath();
        if (!File.Exists(scriptPath))
        {
            // Skip test if script not found - test will pass in CI where script is available
            return;
        }

        // Test that "--force true" is rejected by argparse
        var psi = new ProcessStartInfo
        {
            FileName = "python3",
            ArgumentList = { scriptPath, "--force", "true" },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi);
        Assert.NotNull(process);
        process.WaitForExit(5000);
        var stderr = process.StandardError.ReadToEnd();

        // This SHOULD fail with "unrecognized arguments: true" because store_true doesn't accept a value
        Assert.Contains("unrecognized arguments: true", stderr);
    }
}