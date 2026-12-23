namespace YouTubeMusicNative.Services;

/// <summary>What is actually playing right now (mpv's decoded codec, corrected with addon metadata), for the OPUS / FLAC badge.</summary>
public sealed record AudioFormatInfo(
    string Codec,
    string? DetailShort,
    string Detail,
    bool IsLossless,
    bool IsHiRes,
    string Source,
    string Fidelity);
