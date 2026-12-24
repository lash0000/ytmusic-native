using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using YouTubeMusicNative.Api;

namespace YouTubeMusicNative.Services;

/// <summary>A candidate returned by an addon's /search endpoint.</summary>
internal sealed record AddonTrackCandidate(
    string Id,
    string Title,
    string Artist,
    string? Album,
    double? Duration,
    string? StreamUrl,
    string? Format,
    int? BitDepth,
    int? SampleRate);

/// <summary>Whether an addon candidate is confidently the track the user asked for.</summary>
internal sealed record AddonMatchResult(
    bool Accepted,
    double Score,
    string Reason,
    string TitleKey,
    IReadOnlySet<string> ArtistTokens,
    string EditionKey,
    double? Duration);

/// <summary>
/// Decides whether an addon search result is really the requested song. Matching is deliberately
/// conservative: a wrong song is worse than falling back to YouTube's OPUS.
/// </summary>
internal static class AddonMatcher
{
    private const double MinimumTitleOverlap = 0.85;
    private const double MaximumDurationDifferenceSeconds = 15;

    private static readonly Regex GenericNoise = new(
        @"\b(official(?:\s+(?:music\s+)?video)?|music\s+video|lyric(?:s)?\s+video|lyrics?|visuali[sz]er|audio\s+only|full\s+audio|topic|remaster(?:ed)?|hd|hq|4k|8k|mv|m/v)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex FeaturingTail = new(
        @"\b(feat|ft|featuring)\.?\b.*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex DashSeparator = new(
        @"\s+[-–—]\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PartNumber = new(
        @"\b(?:part|pt\.?|vol\.?)\s*(\d+|one|two|three|four|five|six|seven|eight|nine|ten)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SpedUpPhrase = new(
        @"\b(?:sped|speed)\s*up\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> IgnoredEditionWords = new(StringComparer.Ordinal)
    {
        "ver", "version", "edition", "official", "original", "audio", "video", "lyric", "lyrics",
        "visualizer", "visualiser", "topic", "mv", "hd", "hq", "4k", "8k", "full", "the", "a", "an",
        "and", "with", "feat", "ft", "featuring", "remaster", "remastered", "remastering", "hires",
        "hi", "res", "lossless", "explicit", "clean", "part", "pt", "vol", "volume",
    };

    private static readonly HashSet<string> IgnoredArtistWords = new(StringComparer.Ordinal)
    {
        "the", "and", "feat", "ft", "featuring", "with", "vs",
    };

    public static AddonMatchResult Evaluate(Track track, AddonTrackCandidate candidate)
    {
        var wantedTitle = ParseTitle(track.Title);
        var candidateTitle = ParseTitle(candidate.Title);
        if (wantedTitle.Tokens.Count == 0 || candidateTitle.Tokens.Count == 0)
            return Reject("empty title", wantedTitle, candidateTitle, null);

        if (!wantedTitle.Editions.SetEquals(candidateTitle.Editions))
            return Reject("edition differs", wantedTitle, candidateTitle, candidate.Duration);

        var wantedArtist = ParseArtist(track.Artists);
        var candidateArtist = ParseArtist(candidate.Artist);
        bool artistStrong = wantedArtist.Count > 0 && candidateArtist.Count > 0 && wantedArtist.Overlaps(candidateArtist);
        bool artistMissing = wantedArtist.Count == 0 || candidateArtist.Count == 0;
        if (!artistStrong && !artistMissing)
            return Reject("artist differs", wantedTitle, candidateTitle, candidate.Duration);

        var wantedTitleKey = TitleKey(wantedTitle.Tokens);
        var candidateTitleKey = TitleKey(candidateTitle.Tokens);
        bool titleExact = wantedTitleKey == candidateTitleKey;
        double titleScore;
        if (titleExact)
        {
            titleScore = 1.0;
        }
        else
        {
            double overlap = TokenJaccard(wantedTitle.Tokens, candidateTitle.Tokens);
            if (overlap < MinimumTitleOverlap)
                return Reject($"title differs ({overlap:F2})", wantedTitle, candidateTitle, candidate.Duration);
            titleScore = 0.65 + 0.25 * ((overlap - MinimumTitleOverlap) / (1 - MinimumTitleOverlap));
        }

        var wantedDuration = PlaybackService.ParseDuration(track.Duration);
        bool durationKnown = wantedDuration > 0 && candidate.Duration is > 0;
        double durationScore;
        if (durationKnown)
        {
            double diff = Math.Abs(wantedDuration - candidate.Duration!.Value);
            if (diff > MaximumDurationDifferenceSeconds)
                return Reject($"duration differs ({diff:F0}s)", wantedTitle, candidateTitle, candidate.Duration);
            durationScore = diff <= 5 ? 1.0 : diff <= 10 ? 0.75 : 0.55;
        }
        else
        {
            durationScore = 0.5;
        }

        if (artistMissing && !durationKnown)
            return Reject("no artist or duration to confirm", wantedTitle, candidateTitle, candidate.Duration);

        // A near-title match needs both an artist and a duration confirmation; similar token sets
        // alone are too easy to hit with another song by the same artist.
        if (!titleExact && (!artistStrong || !durationKnown))
            return Reject("near title without confirmation", wantedTitle, candidateTitle, candidate.Duration);

        double artistScore = artistStrong ? 1.0 : 0.35;
        double albumBonus = AlbumMatches(track.Album, candidate.Album) ? 0.04 : 0;
        double score = 0.6 * titleScore + 0.25 * artistScore + 0.15 * durationScore + albumBonus;
        var editionKey = string.Join(",", wantedTitle.Editions.OrderBy(e => e, StringComparer.Ordinal));
        return new AddonMatchResult(
            true,
            score,
            titleExact ? "exact title" : "near title",
            wantedTitleKey,
            candidateArtist,
            editionKey,
            candidate.Duration);
    }

    /// <summary>
    /// True when two accepted candidates are close in score but disagree about the recording, so
    /// picking either would be a guess. Same-song duplicates (same title, artist, edition and a
    /// compatible duration) are not ambiguous.
    /// </summary>
    public static bool IsConflictingNearTie(AddonMatchResult better, AddonMatchResult other, double margin = 0.06)
    {
        if (!better.Accepted || !other.Accepted) return false;
        if (better.Score - other.Score >= margin) return false;
        bool sameTitle = better.TitleKey == other.TitleKey;
        bool sameEdition = better.EditionKey == other.EditionKey;
        bool sameArtist = (better.ArtistTokens.Count == 0 && other.ArtistTokens.Count == 0)
                          || better.ArtistTokens.Overlaps(other.ArtistTokens);
        bool durationCompatible = better.Duration is not > 0 || other.Duration is not > 0
                                  || Math.Abs(better.Duration.Value - other.Duration.Value) <= 10;
        return !(sameTitle && sameEdition && sameArtist && durationCompatible);
    }

    private static AddonMatchResult Reject(string reason, ParsedTitle wantedTitle, ParsedTitle candidateTitle, double? duration)
    {
        return new AddonMatchResult(
            false,
            0,
            reason,
            TitleKey(wantedTitle.Tokens),
            new HashSet<string>(),
            string.Join(",", wantedTitle.Editions.OrderBy(e => e, StringComparer.Ordinal)),
            duration);
    }

    private sealed record ParsedTitle(IReadOnlyList<string> Tokens, HashSet<string> Editions);

    private static ParsedTitle ParseTitle(string? raw)
    {
        var text = raw ?? "";
        var editions = new HashSet<string>(StringComparer.Ordinal);

        // Bracketed content is not part of the base title, but version words inside it matter:
        // "Not Shy (English Ver.)" must not match "Not Shy".
        var withoutBrackets = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '(' or '[' or '{')
            {
                char close = c == '(' ? ')' : c == '[' ? ']' : '}';
                int end = text.IndexOf(close, i + 1);
                if (end < 0)
                {
                    withoutBrackets.Append(c);
                    continue;
                }
                var inner = text.Substring(i + 1, end - i - 1);
                AddEditionTags(inner, editions);
                withoutBrackets.Append(' ');
                i = end;
            }
            else
            {
                withoutBrackets.Append(c);
            }
        }

        // A trailing " - Live"/" - Remix"/" - Official Video" is an edition too.
        var baseText = withoutBrackets.ToString();
        var dashParts = DashSeparator.Split(baseText);
        if (dashParts.Length > 1)
        {
            var kept = new List<string> { dashParts[0] };
            for (int i = 1; i < dashParts.Length; i++)
            {
                var partEditions = new HashSet<string>(StringComparer.Ordinal);
                AddEditionTags(dashParts[i], partEditions);
                if (partEditions.Count > 0)
                {
                    editions.UnionWith(partEditions);
                    continue;
                }
                if (string.IsNullOrWhiteSpace(GenericNoise.Replace(dashParts[i], " ")))
                    continue;
                kept.Add(dashParts[i]);
            }
            baseText = string.Join(" ", kept);
        }

        baseText = FeaturingTail.Replace(baseText, " ");
        baseText = GenericNoise.Replace(baseText, " ");
        var tokens = NormalizeTokens(baseText);
        return new ParsedTitle(tokens, editions);
    }

    private static void AddEditionTags(string text, HashSet<string> editions)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var trimmed = text.Trim();
        if (Regex.IsMatch(trimmed, @"^(feat|ft|featuring)\.?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return;

        // "(Live from Wembley)" is a live edition; "(From Frozen)" is just a soundtrack note.
        trimmed = Regex.Replace(trimmed, @"\bfrom\b.*$", " ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
        trimmed = Regex.Replace(trimmed, @"\boriginal\s+(?:mix|version)\b", " ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
        if (trimmed.Length == 0) return;

        foreach (Match match in PartNumber.Matches(trimmed))
            editions.Add("part" + NormalizeNumberWord(match.Groups[1].Value));

        if (SpedUpPhrase.IsMatch(trimmed))
        {
            editions.Add("spedup");
            trimmed = SpedUpPhrase.Replace(trimmed, " ");
        }

        foreach (var token in NormalizeTokens(trimmed))
        {
            if (IgnoredEditionWords.Contains(token)) continue;
            if (token.All(char.IsDigit)) continue; // years/catalog numbers, not editions
            if (token is "unplugged")
            {
                editions.Add("live");
                editions.Add("acoustic");
                continue;
            }
            if (token is "spedup" or "speedup" or "speed")
            {
                if (token == "speed") continue;
                editions.Add("spedup");
                continue;
            }
            if (token is "mix" or "remix" or "remixes")
            {
                editions.Add("remix");
                continue;
            }
            if (token is "v" or "pt") continue;
            editions.Add(token);
        }
    }

    private static string NormalizeNumberWord(string value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            return number.ToString(CultureInfo.InvariantCulture);
        return value.ToLowerInvariant() switch
        {
            "one" => "1",
            "two" => "2",
            "three" => "3",
            "four" => "4",
            "five" => "5",
            "six" => "6",
            "seven" => "7",
            "eight" => "8",
            "nine" => "9",
            "ten" => "10",
            _ => value.ToLowerInvariant(),
        };
    }

    private static IReadOnlyList<string> NormalizeTokens(string text)
    {
        // "Can't" and "Cant" are the same title; keep apostrophes from splitting the word.
        var normalized = RemoveDiacritics(text.ToLowerInvariant()).Replace("'", "").Replace("’", "").Replace("ʼ", "");
        var sb = new StringBuilder(normalized.Length);
        foreach (var c in normalized)
            sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private static HashSet<string> ParseArtist(string? raw)
    {
        var tokens = NormalizeTokens(raw ?? "")
            .Where(t => t.Length > 1 && !IgnoredArtistWords.Contains(t))
            .ToHashSet(StringComparer.Ordinal);
        if (tokens.Count > 0) return tokens;
        var all = NormalizeTokens(raw ?? "").ToHashSet(StringComparer.Ordinal);
        return all;
    }

    private static string TitleKey(IReadOnlyList<string> tokens) =>
        string.Join(" ", tokens.OrderBy(t => t, StringComparer.Ordinal));

    private static double TokenJaccard(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        var a = left.ToHashSet(StringComparer.Ordinal);
        var b = right.ToHashSet(StringComparer.Ordinal);
        if (a.Count == 0 || b.Count == 0) return 0;
        int intersection = a.Count(b.Contains);
        int union = a.Count + b.Count - intersection;
        return union == 0 ? 0 : (double)intersection / union;
    }

    private static bool AlbumMatches(string? wanted, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(wanted) || string.IsNullOrWhiteSpace(candidate)) return false;
        var a = NormalizeTokens(wanted).Where(t => !IgnoredEditionWords.Contains(t)).ToHashSet(StringComparer.Ordinal);
        var b = NormalizeTokens(candidate).Where(t => !IgnoredEditionWords.Contains(t)).ToHashSet(StringComparer.Ordinal);
        if (a.Count == 0 || b.Count == 0) return false;
        int intersection = a.Count(b.Contains);
        return intersection > 0 && (double)intersection / (a.Count + b.Count - intersection) >= 0.5;
    }

    private static string RemoveDiacritics(string text)
    {
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }
}
