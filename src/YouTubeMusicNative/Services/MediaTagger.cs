using System.Buffers.Binary;
using System.IO;
using System.Text;
using YouTubeMusicNative.Api;

namespace YouTubeMusicNative.Services;

internal sealed record CoverArt(byte[] Data, string MimeType, int Width, int Height);

internal static class MediaTagger
{
    public const int MaxCoverBytes = 8 * 1024 * 1024;

    public static CoverArt? CreateCover(byte[] data)
    {
        if (data.Length < 4) return null;
        if (data.Length >= 24
            && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
            && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
        {
            int width = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16, 4));
            int height = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20, 4));
            return new CoverArt(data, "image/png", width, height);
        }
        if (data[0] == 0xFF && data[1] == 0xD8)
        {
            if (TryReadJpegSize(data, out int width, out int height))
                return new CoverArt(data, "image/jpeg", width, height);
            return new CoverArt(data, "image/jpeg", 0, 0);
        }
        return null;
    }

    public static bool EmbedFlac(string path, Track track, CoverArt? cover, CancellationToken ct = default)
    {
        FileStream? input = null;
        var tagged = path + ".tagged";
        try
        {
            input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> magic = stackalloc byte[4];
            if (input.Read(magic) != 4 || magic[0] != 'f' || magic[1] != 'L' || magic[2] != 'a' || magic[3] != 'C')
                return false;

            var blocks = new List<(int Type, byte[] Data)>();
            var existingComments = new List<string>();
            bool sawLast = false;
            Span<byte> header = stackalloc byte[4];
            while (!sawLast)
            {
                if (input.Read(header) != 4) return false;
                sawLast = (header[0] & 0x80) != 0;
                int type = header[0] & 0x7F;
                int length = (header[1] << 16) | (header[2] << 8) | header[3];
                if (type == 127 || input.Position + length > input.Length) return false;
                var data = new byte[length];
                ReadExactly(input, data);
                if (type == 4) ParseVorbisComments(data, existingComments);
                else if (type == 6) { }
                else blocks.Add((type, data));
            }
            if (blocks.Count == 0 || blocks[0].Type != 0) return false;

            long audioOffset = input.Position;
            var newBlocks = new List<(int Type, byte[] Data)>(blocks.Count + 2);
            newBlocks.AddRange(blocks);
            newBlocks.Add((4, BuildVorbisCommentBlock(track, existingComments)));
            if (cover is not null)
                newBlocks.Add((6, BuildPictureBlock(cover)));

            using (var output = new FileStream(tagged, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                output.Write("fLaC"u8);
                for (int i = 0; i < newBlocks.Count; i++)
                {
                    var (type, data) = newBlocks[i];
                    byte first = (byte)(type & 0x7F);
                    if (i == newBlocks.Count - 1) first |= 0x80;
                    output.WriteByte(first);
                    output.WriteByte((byte)((data.Length >> 16) & 0xFF));
                    output.WriteByte((byte)((data.Length >> 8) & 0xFF));
                    output.WriteByte((byte)(data.Length & 0xFF));
                    output.Write(data, 0, data.Length);
                }
                input.Position = audioOffset;
                var buffer = new byte[128 * 1024];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                }
            }

            input.Dispose();
            input = null;
            File.Move(tagged, path, overwrite: true);
            return true;
        }
        finally
        {
            input?.Dispose();
            try
            {
                if (File.Exists(tagged)) File.Delete(tagged);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static void ParseVorbisComments(byte[] data, List<string> comments)
    {
        if (data.Length < 8) return;
        int pos = 0;
        uint vendorLength = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4;
        if (vendorLength > int.MaxValue || pos + (int)vendorLength + 4 > data.Length) return;
        pos += (int)vendorLength;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
        pos += 4;
        for (uint i = 0; i < count && pos + 4 <= data.Length; i++)
        {
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
            pos += 4;
            if (length > int.MaxValue || pos + (int)length > data.Length) break;
            var comment = Encoding.UTF8.GetString(data, pos, (int)length);
            pos += (int)length;
            int eq = comment.IndexOf('=');
            if (eq > 0) comments.Add(comment);
        }
    }

    private static byte[] BuildVorbisCommentBlock(Track track, List<string> existing)
    {
        var comments = new List<string>();
        foreach (var comment in existing)
        {
            int eq = comment.IndexOf('=');
            if (eq <= 0) continue;
            var key = comment[..eq].Trim();
            if (key.Equals("TITLE", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ARTIST", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ALBUM", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ALBUMARTIST", StringComparison.OrdinalIgnoreCase))
                continue;
            comments.Add(comment);
        }
        void Add(string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            comments.Add($"{key}={value.Trim()}");
        }
        Add("TITLE", track.Title);
        Add("ARTIST", track.Artists);
        Add("ALBUM", track.Album);

        var vendor = Encoding.UTF8.GetBytes("YouTubeMusicNative");
        using var ms = new MemoryStream();
        Span<byte> four = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(four, (uint)vendor.Length);
        ms.Write(four);
        ms.Write(vendor);
        BinaryPrimitives.WriteUInt32LittleEndian(four, (uint)comments.Count);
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

    private static byte[] BuildPictureBlock(CoverArt cover)
    {
        var mime = Encoding.ASCII.GetBytes(cover.MimeType);
        var description = Array.Empty<byte>();
        using var ms = new MemoryStream();
        WriteU32BigEndian(ms, 3);
        WriteU32BigEndian(ms, mime.Length);
        ms.Write(mime);
        WriteU32BigEndian(ms, description.Length);
        ms.Write(description);
        WriteU32BigEndian(ms, Math.Max(0, cover.Width));
        WriteU32BigEndian(ms, Math.Max(0, cover.Height));
        WriteU32BigEndian(ms, 24);
        WriteU32BigEndian(ms, 0);
        WriteU32BigEndian(ms, cover.Data.Length);
        ms.Write(cover.Data);
        return ms.ToArray();
    }

    private static void WriteU32BigEndian(Stream stream, int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)value);
        stream.Write(bytes, 0, 4);
    }

    private static bool TryReadJpegSize(byte[] data, out int width, out int height)
    {
        width = 0;
        height = 0;
        int i = 2;
        while (i + 3 < data.Length)
        {
            if (data[i] != 0xFF)
            {
                i++;
                continue;
            }
            while (i < data.Length && data[i] == 0xFF) i++;
            if (i >= data.Length) break;
            byte marker = data[i++];
            if (marker is 0xD8 or 0xD9 || marker is >= 0xD0 and <= 0xD7) continue;
            if (i + 1 >= data.Length) break;
            int length = (data[i] << 8) | data[i + 1];
            if (length < 2 || i + length > data.Length) break;
            if ((marker is >= 0xC0 and <= 0xC3) || (marker is >= 0xC5 and <= 0xC7)
                || (marker is >= 0xC9 and <= 0xCB) || (marker is >= 0xCD and <= 0xCF))
            {
                if (length >= 7 && i + 6 < data.Length)
                {
                    height = (data[i + 3] << 8) | data[i + 4];
                    width = (data[i + 5] << 8) | data[i + 6];
                    return width > 0 && height > 0;
                }
                break;
            }
            i += length;
        }
        return false;
    }

    private static void ReadExactly(Stream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read <= 0) throw new EndOfStreamException();
            offset += read;
        }
    }
}
