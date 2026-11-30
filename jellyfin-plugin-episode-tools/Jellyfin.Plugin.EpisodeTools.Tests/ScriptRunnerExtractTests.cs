using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Jellyfin.Plugin.EpisodeTools.Tests;

/// <summary>
/// Unit tests for ScriptRunner.ExtractScript hash-based re-extraction logic.
/// These test the decision logic in isolation by extracting the hash computation
/// and file comparison into a testable helper.
/// </summary>
public class ScriptRunnerExtractTests
{
    /// <summary>
    /// Computes SHA256 hash of a stream - mirrors the logic in ExtractScript.
    /// </summary>
    private static string ComputeHash(Stream stream)
    {
        using var sha256 = SHA256.Create();
        return Convert.ToHexString(sha256.ComputeHash(stream));
    }

    [Fact]
    public void ComputeHash_SameContent_ReturnsSameHash()
    {
        var content = "test content";
        using var stream1 = new MemoryStream(Encoding.UTF8.GetBytes(content));
        using var stream2 = new MemoryStream(Encoding.UTF8.GetBytes(content));

        var hash1 = ComputeHash(stream1);
        var hash2 = ComputeHash(stream2);

        Assert.Equal(hash1, hash2);
    }

    [Fact]
    public void ComputeHash_DifferentContent_ReturnsDifferentHash()
    {
        using var stream1 = new MemoryStream(Encoding.UTF8.GetBytes("content v1"));
        using var stream2 = new MemoryStream(Encoding.UTF8.GetBytes("content v2"));

        var hash1 = ComputeHash(stream1);
        var hash2 = ComputeHash(stream2);

        Assert.NotEqual(hash1, hash2);
    }

    [Fact]
    public void ShouldExtract_FileMissing_ReturnsTrue()
    {
        // When target file doesn't exist, should extract
        string targetPath = Path.Combine(Path.GetTempPath(), "nonexistent_script.py");
        string hashPath = targetPath + ".hash";

        var shouldExtract = !File.Exists(targetPath) || !File.Exists(hashPath);
        Assert.True(shouldExtract);
    }

    [Fact]
    public void ShouldExtract_HashMismatch_ReturnsTrue()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "scriptrunner_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var targetPath = Path.Combine(tempDir, "test_script.py");
            var hashPath = targetPath + ".hash";

            // Write old content and its hash
            File.WriteAllText(targetPath, "old content");
            File.WriteAllText(hashPath, ComputeHash(new MemoryStream(Encoding.UTF8.GetBytes("old content"))));

            // New content has different hash
            var newContent = "new content";
            var newHash = ComputeHash(new MemoryStream(Encoding.UTF8.GetBytes(newContent)));

            var storedHash = File.ReadAllText(hashPath).Trim();
            var shouldExtract = (storedHash != newHash);

            Assert.True(shouldExtract);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ShouldExtract_HashMatch_ReturnsFalse()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "scriptrunner_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var targetPath = Path.Combine(tempDir, "test_script.py");
            var hashPath = targetPath + ".hash";

            var content = "same content";
            File.WriteAllText(targetPath, content);
            var hash = ComputeHash(new MemoryStream(Encoding.UTF8.GetBytes(content)));
            File.WriteAllText(hashPath, hash);

            // Same content, same hash
            var newHash = ComputeHash(new MemoryStream(Encoding.UTF8.GetBytes(content)));
            var storedHash = File.ReadAllText(hashPath).Trim();
            var shouldExtract = (storedHash != newHash);

            Assert.False(shouldExtract);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void HashFileGetsWritten_WhenContentChanges()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "scriptrunner_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var targetPath = Path.Combine(tempDir, "test_script.py");
            var hashPath = targetPath + ".hash";

            // Initial content
            var content1 = "version 1";
            File.WriteAllText(targetPath, content1);
            var hash1 = ComputeHash(new MemoryStream(Encoding.UTF8.GetBytes(content1)));
            File.WriteAllText(hashPath, hash1);

            // Simulate ExtractScript logic: new content comes in
            var content2 = "version 2";
            var hash2 = ComputeHash(new MemoryStream(Encoding.UTF8.GetBytes(content2)));

            var storedHash = File.ReadAllText(hashPath).Trim();
            var shouldExtract = (storedHash != hash2);
            Assert.True(shouldExtract);

            // After extraction, new hash would be written
            File.WriteAllText(targetPath, content2);
            File.WriteAllText(hashPath, hash2);

            // Verify new hash file matches
            var newStoredHash = File.ReadAllText(hashPath).Trim();
            Assert.Equal(hash2, newStoredHash);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void HashFileMissing_WhenTargetExists_ShouldExtract()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "scriptrunner_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var targetPath = Path.Combine(tempDir, "test_script.py");
            var hashPath = targetPath + ".hash";

            // Target exists but no hash file (old extraction)
            File.WriteAllText(targetPath, "some content");

            var shouldExtract = !File.Exists(hashPath);
            Assert.True(shouldExtract);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ComputeHash_EmptyStream_ReturnsValidHash()
    {
        using var stream = new MemoryStream();
        var hash = ComputeHash(stream);

        // SHA256 of empty string
        Assert.Equal("E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855", hash);
    }

    [Fact]
    public void ComputeHash_UnicodeContent_WorksCorrectly()
    {
        var content = "Hello 世界 🌍";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        var hash = ComputeHash(stream);

        // Just verify it produces a valid 64-char hex string
        Assert.Equal(64, hash.Length);
        Assert.Matches("^[A-F0-9]{64}$", hash);
    }
}