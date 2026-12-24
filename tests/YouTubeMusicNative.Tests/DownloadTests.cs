using YouTubeMusicNative.Api;
using YouTubeMusicNative.Services;
using Xunit;

namespace YouTubeMusicNative.Tests;

public class DownloadTests
{
    private static Track Track(string title, string artist, string videoId = "vid") =>
        new(videoId, title, artist, null, "3:00", null);

    [Fact]
    public void Builds_artist_title_filename()
    {
        var name = DownloadNaming.BuildBaseName(Track("Eyes Can't Lie", "RAPROJECT SIX"));
        Assert.Equal("RAPROJECT SIX - Eyes Can't Lie", name);
    }

    [Fact]
    public void Sanitizes_invalid_characters_and_trailing_dots()
    {
        var name = DownloadNaming.BuildBaseName(Track("What? A/B: \"Song\"... ", "A<rtist>|Name"));
        Assert.DoesNotContain('<', name);
        Assert.DoesNotContain('>', name);
        Assert.DoesNotContain('|', name);
        Assert.DoesNotContain(':', name);
        Assert.DoesNotContain('?', name);
        Assert.DoesNotContain('/', name);
        Assert.DoesNotContain('"', name);
        Assert.False(name.EndsWith('.'));
        Assert.False(name.EndsWith(' '));
    }

    [Fact]
    public void Falls_back_to_video_id_when_title_and_artist_are_empty()
    {
        var name = DownloadNaming.BuildBaseName(Track("   ", "", "dQw4w9WgXcQ"));
        Assert.Equal("dQw4w9WgXcQ", name);
    }

    [Fact]
    public void Limits_long_names()
    {
        var name = DownloadNaming.BuildBaseName(Track(new string('a', 300), new string('b', 300)));
        Assert.True(name.Length <= 150);
    }

    [Fact]
    public void Names_reserved_windows_device_names_safely()
    {
        var name = DownloadNaming.BuildBaseName(Track("CON", "Artist"));
        Assert.StartsWith("Artist - ", name);
        var standalone = DownloadNaming.BuildBaseName(Track("NUL", ""));
        Assert.Equal("_NUL", standalone);
    }

    [Fact]
    public void Adds_suffix_for_collisions()
    {
        var existing = new HashSet<string> { "Artist - Song.flac", "Artist - Song (2).flac" };
        var name = DownloadNaming.UniqueFileName("Artist - Song", ".flac", existing.Contains);
        Assert.Equal("Artist - Song (3).flac", name);
    }

    [Fact]
    public void Keeps_first_name_when_no_collision()
    {
        var name = DownloadNaming.UniqueFileName("Artist - Song", "webm", _ => false);
        Assert.Equal("Artist - Song.webm", name);
    }

    [Theory]
    [InlineData("flac", ".flac")]
    [InlineData("flac-24", ".flac")]
    [InlineData("alac", ".m4a")]
    [InlineData("wav", ".wav")]
    [InlineData("pcm", ".wav")]
    [InlineData("opus", null)]
    [InlineData("mp3", null)]
    [InlineData("aac", null)]
    [InlineData("", null)]
    public void Maps_lossless_formats_to_extensions(string format, string? expected)
    {
        Assert.Equal(expected, DownloadFormats.ExtensionForLossless(format));
    }

    [Theory]
    [InlineData("opus", true)]
    [InlineData("webm", true)]
    [InlineData("mp3", true)]
    [InlineData("aac", true)]
    [InlineData("flac", false)]
    [InlineData("alac", false)]
    [InlineData("wav", false)]
    [InlineData("", false)]
    [InlineData("mystery", false)]
    public void Detects_known_lossy_formats(string format, bool expected)
    {
        Assert.Equal(expected, DownloadFormats.IsKnownLossy(format));
    }

    [Fact]
    public void Detects_flac_and_wav_headers()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ytm-download-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var flac = Path.Combine(folder, "a.bin");
            File.WriteAllBytes(flac, "fLaCxxxx"u8.ToArray());
            Assert.Equal(".flac", DownloadFormats.DetectLosslessExtension(flac));

            var wav = Path.Combine(folder, "b.bin");
            File.WriteAllBytes(wav, "RIFF\x24\x00\x00\x00WAVEfmt "u8.ToArray());
            Assert.Equal(".wav", DownloadFormats.DetectLosslessExtension(wav));

            var garbage = Path.Combine(folder, "c.bin");
            File.WriteAllBytes(garbage, "not audio"u8.ToArray());
            Assert.Null(DownloadFormats.DetectLosslessExtension(garbage));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
