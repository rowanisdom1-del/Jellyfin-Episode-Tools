using System.IO;
using System.Linq;
using Xunit;

namespace Jellyfin.Plugin.EpisodeTools.Tests;

public class MoovComesFirstTests
{
    private static byte[] FullBox(string type, params byte[] body)
    {
        // MP4 box: 4-byte size + 4-byte type + body. The parser reads the size as
        // (header[0]<<24)|(header[1]<<16)|(header[2]<<8)|header[3], so write big-endian.
        var size = 8 + body.Length;
        var result = new byte[size];
        result[0] = (byte)(size >> 24);
        result[1] = (byte)(size >> 16);
        result[2] = (byte)(size >> 8);
        result[3] = (byte)size;
        result[4] = (byte)type[0];
        result[5] = (byte)type[1];
        result[6] = (byte)type[2];
        result[7] = (byte)type[3];
        body.CopyTo(result, 8);
        return result;
    }

    private static readonly byte[] FtypBox = FullBox("ftyp",
        0x69, 0x73, 0x6F, 0x6D, // major brand "isom"
        0x00, 0x00, 0x02, 0x00, // minor version
        0x69, 0x73, 0x6F, 0x6D); // compatible brand "isom"

    private static byte[] HugeBox(string type, int largesize)
    {
        // size == 1 (64-bit size field), type followed by 8-byte largesize (big-endian)
        var result = new byte[16];
        result[0] = 0x00;
        result[1] = 0x00;
        result[2] = 0x00;
        result[3] = 0x01; // size = 1 -> read largesize
        result[4] = (byte)type[0];
        result[5] = (byte)type[1];
        result[6] = (byte)type[2];
        result[7] = (byte)type[3];
        var sizeBytes = BitConverter.GetBytes((ulong)largesize);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(sizeBytes);
        }
        sizeBytes.CopyTo(result, 8);
        return result;
    }

    private static string WriteTempFile(byte[] bytes)
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void Faststart_ReturnsTrue()
    {
        // moov before mdat -> faststart
        var bytes = FtypBox
            .Concat(FullBox("moov", new byte[] { 0x01 }))
            .Concat(FullBox("mdat", new byte[] { 0x02 }))
            .ToArray();
        var path = WriteTempFile(bytes);
        try
        {
            Assert.True(Jellyfin.Plugin.EpisodeTools.EpisodeToolsReportController.MoovComesFirst(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void NonFaststart_ReturnsFalse()
    {
        // mdat before moov -> not faststart
        var bytes = FtypBox
            .Concat(FullBox("mdat", new byte[] { 0x02 }))
            .Concat(FullBox("moov", new byte[] { 0x01 }))
            .ToArray();
        var path = WriteTempFile(bytes);
        try
        {
            Assert.False(Jellyfin.Plugin.EpisodeTools.EpisodeToolsReportController.MoovComesFirst(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TruncatedFile_ReturnsFalse()
    {
        var path = WriteTempFile(new byte[] { 0x00, 0x00, 0x00, 0x04 });
        try
        {
            Assert.False(Jellyfin.Plugin.EpisodeTools.EpisodeToolsReportController.MoovComesFirst(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SixtyFourBitSizeBox_ReturnsTrue()
    {
        // moov with 64-bit size field before mdat -> faststart
        var moovHuge = HugeBox("moov", 16);
        var mdatBox = FullBox("mdat", new byte[] { 0x02 });
        var bytes = FtypBox.Concat(moovHuge).Concat(mdatBox).ToArray();
        var path = WriteTempFile(bytes);
        try
        {
            Assert.True(Jellyfin.Plugin.EpisodeTools.EpisodeToolsReportController.MoovComesFirst(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void NoMoovBox_ReturnsFalse()
    {
        // only ftyp and mdat, no moov -> false
        var bytes = FtypBox.Concat(FullBox("mdat", new byte[] { 0x02 })).ToArray();
        var path = WriteTempFile(bytes);
        try
        {
            Assert.False(Jellyfin.Plugin.EpisodeTools.EpisodeToolsReportController.MoovComesFirst(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
