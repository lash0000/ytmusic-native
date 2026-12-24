using System.Buffers.Binary;
using System.Text;
using YouTubeMusicNative.Api;
using YouTubeMusicNative.Services;
using Xunit;

namespace YouTubeMusicNative.Tests;

public class MediaTaggerTests
{
    private static readonly byte[] OnePixelPng = Convert.FromHexString(
        "89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C4890000000D49444154789C6360000000020001E221BC330000000049454E44AE426082");

    private static byte[] CreateMinimalFlac(byte[] audio, byte[]? existingComments = null)
    {
        using var ms = new MemoryStream();
        ms.Write("fLaC"u8);
        var streamInfo = new byte[34];
        WriteBlock(ms, 0, streamInfo, last: false);
        if (existingComments is not null) WriteBlock(ms, 4, existingComments, last: false);
        // Mark the previous or streaminfo block as last by rewriting is overkill; use a padding block as last.
        WriteBlock(ms, 1, Array.Empty<byte>(), last: true);
        ms.Write(audio);
        return ms.ToArray();
    }

    private static void WriteBlock(Stream stream, int type, byte[] data, bool last)
    {
        stream.WriteByte((byte)((last ? 0x80 : 0) | (type & 0x7F)));
        stream.WriteByte((byte)((data.Length >> 16) & 0xFF));
        stream.WriteByte((byte)((data.Length >> 8) & 0xFF));
        stream.WriteByte((byte)(data.Length & 0xFF));
        stream.Write(data);
    }

    private static byte[] ExistingComments(params string[] comments)
    {
        using var ms = new MemoryStream();
        var vendor = Encoding.UTF8.GetBytes("Provider");
        Span<byte> four = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(four, (uint)vendor.Length);
        ms.Write(four);
        ms.Write(vendor);
        BinaryPrimitives.WriteUInt32LittleEndian(four, (uint)comments.Length);
        ms.Write(four);
        foreach (var comment in comments)
        {
            var bytes = Encoding.UTF8.GetBytes(comment);
            BinaryPrimitives.WriteUInt32LittleEndian(four, (uint)bytes.Length);
            ms.Write(four);
            ms.Write(bytes);
        }
        return ms.ToArray();
    }

    private static List<(int Type, byte[] Data)> ReadBlocks(byte[] flac, out byte[] audio)
    {
        Assert.Equal("fLaC"u8.ToArray(), flac.Take(4).ToArray());
        var blocks = new List<(int Type, byte[] Data)>();
        int pos = 4;
        bool last = false;
        while (!last)
        {
            byte first = flac[pos];
            last = (first & 0x80) != 0;
            int type = first & 0x7F;
            int len = (flac[pos + 1] << 16) | (flac[pos + 2] << 8) | flac[pos + 3];
            pos += 4;
            blocks.Add((type, flac.AsSpan(pos, len).ToArray()));
            pos += len;
        }
        audio = flac[pos..];
        return blocks;
    }

    private static List<string> ReadComments(byte[] block)
    {
        var comments = new List<string>();
        int pos = 0;
        uint vendorLen = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(0, 4));
        pos += 4 + (int)vendorLen;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(pos, 4));
        pos += 4;
        for (int i = 0; i < count; i++)
        {
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(pos, 4));
            pos += 4;
            comments.Add(Encoding.UTF8.GetString(block.AsSpan(pos, (int)len)));
            pos += (int)len;
        }
        return comments;
    }

    [Fact]
    public void Embeds_tags_and_cover_into_flac_and_preserves_audio()
    {
        var audio = Enumerable.Range(0, 200).Select(i => (byte)i).ToArray();
        var original = CreateMinimalFlac(audio, ExistingComments("TITLE=Old title", "DATE=2023", "ARTIST=Old artist"));
        var path = Path.Combine(Path.GetTempPath(), $"ytm-flac-{Guid.NewGuid():N}.flac");
        File.WriteAllBytes(path, original);
        try
        {
            var cover = MediaTagger.CreateCover(OnePixelPng);
            Assert.NotNull(cover);
            Assert.Equal(1, cover!.Width);
            Assert.Equal(1, cover.Height);
            Assert.Equal("image/png", cover.MimeType);

            var track = new Track("vid", "Alam Mo Ba Girl", "Hev Abi", "Kung Alam Mo Lang", "3:00", null);
            Assert.True(MediaTagger.EmbedFlac(path, track, cover));

            var blocks = ReadBlocks(File.ReadAllBytes(path), out var writtenAudio);
            Assert.Equal(audio, writtenAudio);
            var commentBlock = blocks.Single(b => b.Type == 4).Data;
            var comments = ReadComments(commentBlock);
            Assert.Contains("TITLE=Alam Mo Ba Girl", comments);
            Assert.Contains("ARTIST=Hev Abi", comments);
            Assert.Contains("ALBUM=Kung Alam Mo Lang", comments);
            Assert.Contains("DATE=2023", comments);
            Assert.DoesNotContain("TITLE=Old title", comments);
            Assert.DoesNotContain("ARTIST=Old artist", comments);

            var pictureBlock = blocks.Single(b => b.Type == 6).Data;
            Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(pictureBlock.AsSpan(0, 4)));
            int mimeLen = (int)BinaryPrimitives.ReadUInt32BigEndian(pictureBlock.AsSpan(4, 4));
            Assert.Equal("image/png", Encoding.ASCII.GetString(pictureBlock, 8, mimeLen));
            Assert.Contains(OnePixelPng, pictureBlock);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Embeds_tags_without_cover_when_no_cover_available()
    {
        var audio = new byte[] { 0x10, 0x20, 0x30, 0x40 };
        var path = Path.Combine(Path.GetTempPath(), $"ytm-flac-{Guid.NewGuid():N}.flac");
        File.WriteAllBytes(path, CreateMinimalFlac(audio));
        try
        {
            var track = new Track("vid", "Binibiroksi", "Hev Abi", null, "3:00", null);
            Assert.True(MediaTagger.EmbedFlac(path, track, null));

            var blocks = ReadBlocks(File.ReadAllBytes(path), out var writtenAudio);
            Assert.Equal(audio, writtenAudio);
            Assert.DoesNotContain(blocks, b => b.Type == 6);
            var comments = ReadComments(blocks.Single(b => b.Type == 4).Data);
            Assert.Contains("TITLE=Binibiroksi", comments);
            Assert.Contains("ARTIST=Hev Abi", comments);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Rejects_non_flac_file()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ytm-notflac-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, "RIFF....WAVEfmt "u8.ToArray());
        try
        {
            var track = new Track("vid", "Song", "Artist", null, "3:00", null);
            Assert.False(MediaTagger.EmbedFlac(path, track, null));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Reads_image_dimensions()
    {
        var png = MediaTagger.CreateCover(OnePixelPng);
        Assert.NotNull(png);
        Assert.Equal((1, 1), (png!.Width, png.Height));

        // Tiny JPEG header: SOI, SOF0 segment with height 720 and width 1280.
        byte[] jpeg =
        [
            0xFF, 0xD8,
            0xFF, 0xC0, 0x00, 0x11, 0x08, 0x02, 0xD0, 0x05, 0x00,
            0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
            0xFF, 0xD9,
        ];
        var cover = MediaTagger.CreateCover(jpeg);
        Assert.NotNull(cover);
        Assert.Equal("image/jpeg", cover!.MimeType);
        Assert.Equal(1280, cover.Width);
        Assert.Equal(720, cover.Height);
    }
}
