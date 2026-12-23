namespace YouTubeMusicNative.Services;

/// <summary>
/// Turns the source's expected format and what mpv actually decoded into the audio fidelity shown in the
/// player badge and settings card. Kept as pure logic so it can be reasoned about independently of playback.
/// </summary>
internal static class AudioFidelity
{
    public static AudioFormatInfo Build(
        string? addonName,
        string expectedCodec,
        int? expectedBitDepth,
        int? expectedSampleRate,
        bool fallback,
        string? decodedCodec,
        string? decodedSampleFormat,
        int? decodedSampleRate)
    {
        bool fromAddon = !string.IsNullOrWhiteSpace(addonName);
        var actual = string.IsNullOrWhiteSpace(decodedCodec) ? expectedCodec : decodedCodec!;
        var (codec, lossless) = NormalizeCodec(actual);
        int? bitDepth = null;
        int? sampleRate = null;

        if (lossless)
        {
            bitDepth = expectedBitDepth ?? BitDepthFromSampleFormat(decodedSampleFormat);
            sampleRate = decodedSampleRate is > 0 ? decodedSampleRate : expectedSampleRate;
        }
        else if (decodedSampleRate is > 0)
        {
            sampleRate = decodedSampleRate;
        }

        var hiRes = lossless && ((bitDepth ?? 0) >= 24 || (sampleRate ?? 0) > 48000);
        var specs = new List<string>(2);
        if (lossless)
        {
            if (bitDepth is > 0) specs.Add($"{bitDepth}-bit");
            if (sampleRate is > 0) specs.Add(FormatHz(sampleRate));
        }
        var shortDetail = specs.Count > 0 ? string.Join(" · ", specs) : null;
        var source = fromAddon ? addonName!.Trim() : "YouTube";
        string detail;
        if (lossless)
        {
            detail = specs.Count > 0 ? $"{codec} · {string.Join(" · ", specs)} — Lossless" : $"{codec} — Lossless";
            if (fromAddon) detail += $" · {source}";
        }
        else
        {
            var rate = sampleRate is > 0 ? " · " + FormatHz(sampleRate) : "";
            detail = fallback
                ? $"{codec}{rate} — no addon found a lossless stream for this song"
                : $"{codec}{rate} — lossy audio from YouTube";
        }

        var fidelity = hiRes ? "Hi-Res lossless" : lossless ? "Lossless" : "Lossy";
        return new AudioFormatInfo(codec, shortDetail, detail, lossless, hiRes, source, fidelity);
    }

    internal static (string Codec, bool Lossless) NormalizeCodec(string raw)
    {
        var key = raw.Trim().ToLowerInvariant();
        if (key.StartsWith("flac", StringComparison.Ordinal)) return ("FLAC", true);
        if (key.StartsWith("alac", StringComparison.Ordinal)) return ("ALAC", true);
        if (key.StartsWith("pcm", StringComparison.Ordinal) || key.StartsWith("wav", StringComparison.Ordinal)) return ("PCM", true);
        if (key.StartsWith("opus", StringComparison.Ordinal)) return ("OPUS", false);
        if (key.StartsWith("vorbis", StringComparison.Ordinal) || key.StartsWith("ogg", StringComparison.Ordinal)) return ("VORBIS", false);
        if (key.StartsWith("aac", StringComparison.Ordinal)) return ("AAC", false);
        if (key.StartsWith("mp3", StringComparison.Ordinal)) return ("MP3", false);
        return key.Length == 0 ? ("OPUS", false) : (raw.Trim().ToUpperInvariant(), false);
    }

    internal static int? BitDepthFromSampleFormat(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        "s16" or "s16p" => 16,
        // Decoders hand 24-bit FLAC to the audio chain as 32-bit integers.
        "s32" or "s32p" => 24,
        "s64" or "s64p" => 32,
        _ => null,
    };

    internal static string FormatHz(int? hz)
    {
        if (hz is not > 0) return "";
        var value = hz.Value;
        return value % 1000 == 0 ? $"{value / 1000} kHz" : $"{value / 1000.0:0.#} kHz";
    }
}
