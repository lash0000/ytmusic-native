using System.IO;
using System.Net.Http;

namespace YouTubeMusicNative.Services;

/// <summary>
/// Reads HTTP response bodies with a hard size limit so a hostile or broken server, or an oversized
/// page, can't exhaust memory or hang parsing.
/// </summary>
internal static class BoundedHttp
{
    public static async Task<byte[]> ReadBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        var declared = content.Headers.ContentLength;
        if (declared is > 0 && declared > maxBytes)
            throw new InvalidDataException("Response is too large");
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await ReadBytesAsync(stream, maxBytes, ct).ConfigureAwait(false);
    }

    public static async Task<byte[]> ReadBytesAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new InvalidDataException("Response is too large");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
