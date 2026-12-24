using YouTubeMusicNative.Api;
using YouTubeMusicNative.Services;
using Xunit;

namespace YouTubeMusicNative.Tests;

public class AddonMatcherTests
{
    private static Track Track(string title, string artist, string album = "", string? duration = "3:00") =>
        new("yt", title, artist, album, duration, null);

    private static AddonTrackCandidate Candidate(
        string title, string artist, double? duration = 180, string? album = null) =>
        new("addon", title, artist, album, duration, null, "flac", null, null);

    [Fact]
    public void Accepts_exact_title_artist_and_duration()
    {
        var match = AddonMatcher.Evaluate(
            Track("Repeat", "Al James", "Repeat", "3:00"),
            Candidate("Repeat", "Al James, Rjay Ty, Lexus", 180, "Repeat"));

        Assert.True(match.Accepted, match.Reason);
    }

    [Fact]
    public void Rejects_exact_title_with_different_artist()
    {
        var match = AddonMatcher.Evaluate(
            Track("Eyes Can't Lie", "RAPROJECT SIX", "", "3:05"),
            Candidate("Eyes Can't Lie", "Youssef Lulev", 185));

        Assert.False(match.Accepted);
        Assert.Equal("artist differs", match.Reason);
    }

    [Fact]
    public void Rejects_same_artist_with_similar_title_words()
    {
        var match = AddonMatcher.Evaluate(
            Track("Back To You", "Artist", "", "3:00"),
            Candidate("Back To Me", "Artist", 180));

        Assert.False(match.Accepted);
        Assert.StartsWith("title differs", match.Reason);
    }

    [Fact]
    public void Accepts_exact_match_when_candidate_has_no_duration()
    {
        var match = AddonMatcher.Evaluate(
            Track("Repeat", "Al James", "Repeat", "3:00"),
            Candidate("Repeat", "Al James", null, "Repeat"));

        Assert.True(match.Accepted, match.Reason);
    }

    [Fact]
    public void Rejects_candidate_with_no_artist_or_duration()
    {
        var match = AddonMatcher.Evaluate(
            Track("Repeat", "Al James", "", "3:00"),
            Candidate("Repeat", "", null));

        Assert.False(match.Accepted);
        Assert.Equal("no artist or duration to confirm", match.Reason);
    }

    [Fact]
    public void Rejects_duration_mismatch()
    {
        var match = AddonMatcher.Evaluate(
            Track("Repeat", "Al James", "", "3:00"),
            Candidate("Repeat", "Al James", 205));

        Assert.False(match.Accepted);
        Assert.StartsWith("duration differs", match.Reason);
    }

    [Theory]
    [InlineData("Not Shy", "Not Shy (English Ver.)")]
    [InlineData("Not Shy", "Not Shy (Live)")]
    [InlineData("Not Shy", "Not Shy - Remix")]
    [InlineData("Not Shy (English Ver.)", "Not Shy")]
    [InlineData("Not Shy - Live", "Not Shy")]
    public void Rejects_conflicting_editions(string wantedTitle, string candidateTitle)
    {
        var match = AddonMatcher.Evaluate(
            Track(wantedTitle, "ITZY", "", "2:57"),
            Candidate(candidateTitle, "ITZY", 177));

        Assert.False(match.Accepted);
        Assert.Equal("edition differs", match.Reason);
    }

    [Theory]
    [InlineData("Not Shy (English Ver.)")]
    [InlineData("Not Shy - Live")]
    public void Accepts_matching_editions(string title)
    {
        var match = AddonMatcher.Evaluate(
            Track(title, "ITZY", "", "2:57"),
            Candidate(title, "ITZY", 177));

        Assert.True(match.Accepted, match.Reason);
    }

    [Fact]
    public void Ignores_generic_suffixes_like_official_audio()
    {
        var match = AddonMatcher.Evaluate(
            Track("Repeat", "Al James", "", "3:00"),
            Candidate("Repeat (Official Audio)", "Al James", 180));

        Assert.True(match.Accepted, match.Reason);
    }

    [Fact]
    public void Matches_equivalent_part_spelling_and_ignores_soundtrack_notes()
    {
        var part = AddonMatcher.Evaluate(
            Track("Long Song (Part 1)", "Artist", "", "3:00"),
            Candidate("Long Song (Pt. 1)", "Artist", 180));
        Assert.True(part.Accepted, part.Reason);

        var soundtrack = AddonMatcher.Evaluate(
            Track("Frozen Song", "Artist", "", "3:00"),
            Candidate("Frozen Song (From \"Frozen\")", "Artist", 180));
        Assert.True(soundtrack.Accepted, soundtrack.Reason);
    }

    [Fact]
    public void Conflicting_near_tie_is_ambiguous_but_duplicates_are_not()
    {
        var wanted = Track("Repeat", "Dreycruz, Bert Symoun", "", "3:00");
        var first = AddonMatcher.Evaluate(wanted, Candidate("Repeat", "Dreycruz", 180));
        var second = AddonMatcher.Evaluate(wanted, Candidate("Repeat", "Bert Symoun", 180));
        Assert.True(first.Accepted, first.Reason);
        Assert.True(second.Accepted, second.Reason);
        Assert.True(AddonMatcher.IsConflictingNearTie(first, second));

        var duplicate = AddonMatcher.Evaluate(wanted, Candidate("Repeat", "Dreycruz", 180));
        Assert.False(AddonMatcher.IsConflictingNearTie(first, duplicate));
    }

    [Fact]
    public void Accepts_real_addon_shape_for_missing_duration_source()
    {
        var match = AddonMatcher.Evaluate(
            Track("Sinungaling", "Samsara 304", "Sinungaling", "3:12"),
            Candidate("Sinungaling", "Samsara 304", 192, "Sinungaling"));

        Assert.True(match.Accepted, match.Reason);
    }
}
