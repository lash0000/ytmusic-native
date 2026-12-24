using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using YouTubeMusicNative.Api;

namespace YouTubeMusicNative.Services;

/// <summary>
/// Lossless addons: https:// base URLs serving a BitChord / ReChord style addon on the web.
/// Adding one requires GET &lt;base&gt;/manifest.json (id, name, resources with "search" and "stream", settings).
/// Songs resolve with GET &lt;base&gt;/search?q=… and GET &lt;base&gt;/stream/{id}; the manifest's settings defaults
/// (for example quality=lossless) are sent along, so the addon chooses the lossless quality while the app
/// upgrades each song from YouTube's OPUS automatically.
/// </summary>
public sealed class AddonService : ObservableObject
{
    private const int RequestTimeoutSeconds = 7;
    private const int ManifestTimeoutSeconds = 10;
    private const int MaxResponseBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly string[] FormatKeys = ["format", "codec", "container", "fileCodec", "type"];
    private static readonly string[] BitDepthKeys = ["bitDepth", "bits", "bitsPerSample", "bit_depth", "bitdepth"];
    private static readonly string[] SampleRateKeys = ["sampleRate", "sample_rate", "sampleRateHz", "samplerate", "rate"];
    private static readonly Regex BitDepthLabel = new(@"(\d{1,2})\s*-?\s*bit\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly SettingsStore _store;
    private readonly HttpClient _http;

    public ObservableCollection<AddonInfo> Items { get; } = [];

    /// <summary>True when at least one addon is switched on; playback then tries to upgrade each song to lossless.</summary>
    public bool HasEnabledAddons => Items.Any(a => a.IsEnabled);

    public AddonService(SettingsStore store)
    {
        _store = store;
        _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(6),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        foreach (var record in store.Settings.Addons ?? [])
        {
            string url;
            try
            {
                url = NormalizeUrl(record.Url);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            var info = new AddonInfo(url, record);
            info.PropertyChanged += OnItemPropertyChanged;
            Items.Add(info);
        }
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AddonInfo.IsEnabled)) SaveState();
    }

    private void SaveState()
    {
        _store.Settings.Addons = Items.Select(a => new AddonRecord
        {
            Url = a.Url,
            Id = a.Id,
            Name = a.Name,
            Version = a.Version,
            Description = a.Description,
            Defaults = a.Defaults.Count == 0 ? null : new Dictionary<string, string>(a.Defaults),
            AllowDownloads = a.AllowDownloads,
            MaxBitDepth = a.MaxBitDepth,
            Enabled = a.IsEnabled,
        }).ToList();
        try
        {
            _store.Save();
        }
        catch (IOException)
        {
            // A settings write failure must not break playback or the addon list.
        }
    }

    /// <summary>
    /// Normalizes what the user typed to an https base URL: "youtube.com" becomes "https://youtube.com";
    /// http:// is upgraded to https://; a pasted …/manifest.json is trimmed back to its folder.
    /// </summary>
    public static string NormalizeUrl(string? input)
    {
        var text = (input ?? "").Trim();
        if (text.Length == 0) throw new InvalidDataException("Enter an addon URL, for example https://example.com");
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            text = "https://" + text[7..];
        else if (!text.Contains("://", StringComparison.Ordinal))
            text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(uri.Host))
            throw new InvalidDataException("Addons must use an https:// URL");

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/manifest.json".Length].TrimEnd('/');
        var builder = new UriBuilder(uri) { Path = path, Query = "", Fragment = "" };
        return builder.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    /// <summary>
    /// Fetches and validates &lt;url&gt;/manifest.json, then adds (or refreshes) the addon and saves it.
    /// Throws InvalidDataException with a readable reason when the URL is not an addon.
    /// </summary>
    public async Task<AddonInfo> AddAsync(string? input, CancellationToken ct = default)
    {
        var url = NormalizeUrl(input);
        FetchedManifest manifest;
        try
        {
            manifest = await FetchManifestAsync(url, ct);
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new InvalidDataException("Timed out reading " + url + "/manifest.json");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new InvalidDataException("Couldn't read " + url + "/manifest.json: " + ex.Message);
        }

        var existing = Items.FirstOrDefault(a => string.Equals(a.Url, url, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.Apply(manifest);
            existing.IsEnabled = true;
            SaveState();
            return existing;
        }

        var info = new AddonInfo(url, new AddonRecord { Url = url, Enabled = true });
        info.Apply(manifest);
        info.PropertyChanged += OnItemPropertyChanged;
        Items.Add(info);
        SaveState();
        return info;
    }

    /// <summary>
    /// Re-reads every addon's manifest.json to pick up name/version/settings/quality/download info.
    /// Returns how many failed. <paramref name="markErrors"/> is off for the silent startup refresh of old records.
    /// </summary>
    public async Task<int> RefreshAsync(bool markErrors = true, CancellationToken ct = default)
    {
        int failed = 0;
        foreach (var addon in Items.ToList())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var manifest = await FetchManifestAsync(addon.Url, ct);
                addon.Apply(manifest);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                if (markErrors) addon.Error = "Timed out reading " + addon.ManifestUrl;
                failed++;
            }
            catch (Exception ex) when (ex is InvalidDataException or HttpRequestException or IOException)
            {
                if (markErrors) addon.Error = ex.Message;
                failed++;
            }
        }
        SaveState();
        return failed;
    }

    public void Remove(AddonInfo addon)
    {
        addon.PropertyChanged -= OnItemPropertyChanged;
        Items.Remove(addon);
        SaveState();
    }

    private async Task<FetchedManifest> FetchManifestAsync(string baseUrl, CancellationToken ct)
    {
        var manifestUrl = baseUrl + "/manifest.json";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(ManifestTimeoutSeconds));
        using var request = new HttpRequestMessage(HttpMethod.Get, manifestUrl);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidDataException("No manifest.json found at " + manifestUrl);
        if (!response.IsSuccessStatusCode)
            throw new InvalidDataException($"manifest.json request failed: HTTP {(int)response.StatusCode} {response.ReasonPhrase}");

        var bytes = await BoundedHttp.ReadBytesAsync(response.Content, MaxResponseBytes, timeout.Token).ConfigureAwait(false);
        if (bytes.Length == 0) throw new InvalidDataException("manifest.json is empty");

        AddonManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<AddonManifest>(Encoding.UTF8.GetString(bytes), JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("manifest.json is not valid JSON: " + ex.Message);
        }
        if (manifest is null) throw new InvalidDataException("manifest.json is empty");

        var id = manifest.Id?.Trim();
        var name = manifest.Name?.Trim();
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException("manifest.json is missing an id or name");

        var resources = (manifest.Resources ?? [])
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim().ToLowerInvariant())
            .ToList();
        if (!resources.Contains("search") || !resources.Contains("stream"))
            throw new InvalidDataException("manifest.json must list \"search\" and \"stream\" in resources");

        // The addon's declared settings decide how it is asked (e.g. quality=lossless). Send their defaults.
        var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var setting in manifest.Settings ?? [])
        {
            if (string.IsNullOrWhiteSpace(setting.Key)) continue;
            var value = SettingText(setting.Default);
            if (value is null)
            {
                var first = setting.Options?.FirstOrDefault(o => SettingText(o.Value) is not null);
                if (first is not null) value = SettingText(first.Value);
            }
            if (!string.IsNullOrEmpty(value)) defaults[setting.Key.Trim()] = value;
        }

        return new FetchedManifest(id, name, manifest.Version?.Trim() ?? "",
            string.IsNullOrWhiteSpace(manifest.Description) ? null : manifest.Description.Trim(),
            defaults, ParseAllowDownloads(manifest.AllowDownloads), DetectMaxBitDepth(manifest));
    }

    private static string? SettingText(JsonElement? value) => value?.ValueKind switch
    {
        JsonValueKind.String => value.Value.GetString(),
        JsonValueKind.Number => value.Value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null,
    };

    /// <summary>Manifest "allowDownloads": 1/true means "Allow Downloads", anything else "No Downloads".</summary>
    private static bool ParseAllowDownloads(JsonElement? value)
    {
        if (value is not { } element) return false;
        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => element.TryGetDouble(out var number) && number > 0,
            JsonValueKind.String => element.GetString()?.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on",
            _ => false,
        };
    }

    /// <summary>
    /// The highest lossless bit depth the manifest advertises in its setting labels:
    /// "FLAC 24-bit (Hi-Res Lossless Audio)" → 24; a plain "Lossless" without a number → 16.
    /// </summary>
    private static int DetectMaxBitDepth(AddonManifest manifest)
    {
        int best = 0;
        bool hiResWord = false;

        void Consider(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (Match match in BitDepthLabel.Matches(text))
            {
                if (int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bits) && bits is >= 8 and <= 64)
                    best = Math.Max(best, bits);
            }
            var lower = text.ToLowerInvariant();
            if (lower.Contains("hi-res") || lower.Contains("hires") || lower.Contains("hi res")) hiResWord = true;
        }

        foreach (var setting in manifest.Settings ?? [])
        {
            if (setting.Default?.ValueKind == JsonValueKind.String) Consider(setting.Default.Value.GetString());
            foreach (var option in setting.Options ?? []) Consider(option.Label);
        }
        if (best > 0) return best;
        return hiResWord ? 24 : 16;
    }

    // ---- resolving a song ---------------------------------------------------------------------------

    /// <summary>
    /// Asks every enabled addon in parallel, keeps only candidates that confidently match
    /// <paramref name="track"/>, then resolves the best one's stream URL. A weak or ambiguous match
    /// is ignored so playback falls back to YouTube instead of playing the wrong song.
    /// </summary>
    public async Task<AddonStreamResult?> ResolveAsync(Track track, CancellationToken ct, bool downloadsOnly = false)
    {
        var addons = Items.Where(a => a.IsEnabled && (!downloadsOnly || a.AllowDownloads)).ToList();
        if (addons.Count == 0) return null;

        var searches = addons.Select((addon, index) => SearchAddonAsync(addon, index, track, ct)).ToList();
        var results = await Task.WhenAll(searches).ConfigureAwait(false);
        var matches = results.SelectMany(r => r)
            .OrderByDescending(m => m.Match.Score)
            .ThenBy(m => m.AddonIndex)
            .ThenBy(m => m.CandidateIndex)
            .ToList();
        if (matches.Count == 0)
        {
            AppLog.Write($"addon: no confident match for {track.VideoId} \"{track.Title}\" — {track.Artists}");
            return null;
        }

        var top = matches[0];
        foreach (var other in matches.Skip(1))
        {
            if (top.Match.Score - other.Match.Score >= 0.06) break;
            if (AddonMatcher.IsConflictingNearTie(top.Match, other.Match))
            {
                AppLog.Write($"addon {top.Addon.Name}: ambiguous match for {track.VideoId} \"{track.Title}\" " +
                    $"(top \"{top.Candidate.Title}\" / {top.Candidate.Artist} vs \"{other.Candidate.Title}\" / {other.Candidate.Artist})");
                return null;
            }
        }

        foreach (var match in matches)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await ResolveStreamAsync(match.Addon, match.BaseUrl, match.Candidate, ct).ConfigureAwait(false);
                if (result is not null)
                {
                    AppLog.Write($"addon {match.Addon.Name}: matched {track.VideoId} \"{track.Title}\" — {track.Artists} " +
                        $"with \"{match.Candidate.Title}\" — {match.Candidate.Artist} ({match.Match.Reason}, score {match.Match.Score:F2})");
                    return result;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or JsonException
                                           or FormatException or UriFormatException or InvalidOperationException or InvalidDataException)
            {
                AppLog.Write($"addon {match.Addon.Name}: stream failed for \"{match.Candidate.Title}\": {ex.Message}");
            }
        }
        return null;
    }

    private sealed record RankedCandidate(
        AddonInfo Addon,
        int AddonIndex,
        string BaseUrl,
        AddonTrackCandidate Candidate,
        int CandidateIndex,
        AddonMatchResult Match);

    /// <summary>Same confident matching as playback, but only addons whose manifest allows downloads.</summary>
    public Task<AddonStreamResult?> ResolveForDownloadAsync(Track track, CancellationToken ct) =>
        ResolveAsync(track, ct, downloadsOnly: true);

    private async Task<List<RankedCandidate>> SearchAddonAsync(AddonInfo addon, int addonIndex, Track track, CancellationToken ct)
    {
        var found = new List<RankedCandidate>();
        try
        {
            var baseUrl = addon.Url;
            var searchParams = new Dictionary<string, string>(addon.Defaults, StringComparer.OrdinalIgnoreCase)
            {
                ["q"] = $"{track.Title} {track.Artists}".Trim(),
            };
            var searchUrl = BuildEndpoint(baseUrl + "/search", searchParams);
            using var searchDoc = await SendJsonAsync(searchUrl, ct).ConfigureAwait(false);
            var candidates = ReadSearchCandidates(searchDoc.RootElement);
            AddonTrackCandidate? bestRejected = null;
            AddonMatchResult? bestRejectedResult = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                var match = AddonMatcher.Evaluate(track, candidates[i]);
                if (match.Accepted)
                {
                    found.Add(new RankedCandidate(addon, addonIndex, baseUrl, candidates[i], i, match));
                    continue;
                }
                bestRejected ??= candidates[i];
                bestRejectedResult ??= match;
            }
            if (found.Count == 0)
            {
                var detail = bestRejected is null
                    ? "no candidates"
                    : $"best rejected \"{bestRejected.Title}\" — {bestRejected.Artist} ({bestRejectedResult!.Reason})";
                AppLog.Write($"addon {addon.Name}: {detail} for {track.VideoId} \"{track.Title}\" — {track.Artists}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or JsonException
                                       or FormatException or UriFormatException or InvalidOperationException or InvalidDataException)
        {
            AppLog.Write($"addon {addon.Name}: {ex.Message}");
        }
        return found;
    }

    private async Task<AddonStreamResult?> ResolveStreamAsync(
        AddonInfo addon, string baseUrl, AddonTrackCandidate candidate, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(candidate.StreamUrl))
            return BuildStreamResult(addon, baseUrl, candidate.StreamUrl!, candidate.Format, candidate.BitDepth, candidate.SampleRate, null);

        if (string.IsNullOrWhiteSpace(candidate.Id)) return null;
        var streamUrl = BuildEndpoint(baseUrl + "/stream/" + Uri.EscapeDataString(candidate.Id), addon.Defaults);
        using var streamDoc = await SendJsonAsync(streamUrl, ct).ConfigureAwait(false);
        return ParseStreamDocument(addon, baseUrl, streamDoc.RootElement);
    }

    private static string BuildEndpoint(string endpoint, IEnumerable<KeyValuePair<string, string>> parameters)
    {
        var sb = new StringBuilder(endpoint);
        char separator = '?';
        foreach (var (key, value) in parameters)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            sb.Append(separator).Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value ?? ""));
            separator = '&';
        }
        return sb.ToString();
    }

    private static AddonStreamResult? ParseStreamDocument(AddonInfo addon, string baseUrl, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (TryGetProperty(root, "encrypted", out var encrypted) && encrypted.ValueKind == JsonValueKind.True) return null;
        var rawUrl = GetText(root, "url");
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;

        var format = GetFormatText(root);
        var bitDepth = ParsePositiveIntProperty(root, BitDepthKeys);
        var sampleRate = NormalizeSampleRate(ParsePositiveIntProperty(root, SampleRateKeys));
        var headers = ReadHeaders(root);
        return BuildStreamResult(addon, baseUrl, rawUrl, format, bitDepth, sampleRate, headers);
    }

    private static AddonStreamResult? BuildStreamResult(
        AddonInfo addon, string baseUrl, string rawUrl, string? format, int? bitDepth, int? sampleRate,
        IReadOnlyDictionary<string, string>? headers)
    {
        var text = rawUrl.Trim();
        if (text.Length == 0) return null;
        string url;
        if (Uri.TryCreate(text, UriKind.Absolute, out var absolute)
            && (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps))
        {
            url = absolute.AbsoluteUri;
        }
        else if (Uri.TryCreate(new Uri(baseUrl + "/"), text, out var relative)
                 && (relative.Scheme == Uri.UriSchemeHttp || relative.Scheme == Uri.UriSchemeHttps))
        {
            url = relative.AbsoluteUri;
        }
        else
        {
            return null;
        }
        return new AddonStreamResult(url, InferFormat(format, url), bitDepth, sampleRate, headers, addon.Name);
    }

    private static Dictionary<string, string>? ReadHeaders(JsonElement root)
    {
        if (!TryGetProperty(root, "headers", out var headersElement) || headersElement.ValueKind != JsonValueKind.Object) return null;
        Dictionary<string, string>? headers = null;
        foreach (var prop in headersElement.EnumerateObject())
        {
            var value = ElementText(prop.Value);
            if (string.IsNullOrWhiteSpace(value)) continue;
            headers ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            headers[prop.Name] = value.Replace("\r", "").Replace("\n", "").Trim();
        }
        return headers;
    }

    /// <summary>
    /// A format for an addon that did not name one, from the codec/container label or the
    /// URL's extension. Returns null when nothing identifies the container (instead of
    /// guessing), so the caller can fall back to what mpv actually decodes.
    /// </summary>
    internal static string? InferFormat(string? format, string url)
    {
        return NormalizeFormatLabel(format) ?? FormatFromUrl(url);
    }

    private static string? NormalizeFormatLabel(string? format)
    {
        if (string.IsNullOrWhiteSpace(format)) return null;
        var f = format.Trim().ToLowerInvariant();
        if (f.Contains("flac")) return "flac";
        if (f.Contains("opus")) return "opus";
        if (f.Contains("alac")) return "alac";
        if (f.Contains("aac") || f.Contains("m4a") || f.Contains("mp4")) return "aac";
        if (f.Contains("wav") || f.Contains("pcm")) return "wav";
        if (f.Contains("vorbis") || f.Contains("ogg")) return "vorbis";
        if (f.Contains("mp3") || f.Contains("mpeg")) return "mp3";
        if (f.Contains("webm")) return "opus";
        return null;
    }

    private static string? FormatFromUrl(string url)
    {
        var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : url;
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".flac" => "flac",
            ".opus" or ".ogg" or ".oga" or ".webm" => "opus",
            ".mp3" => "mp3",
            ".m4a" or ".aac" or ".mp4" => "aac",
            ".wav" => "wav",
            ".alac" => "alac",
            _ => null,
        };
    }

    /// <summary>The first non-empty string among the format keys; non-string metadata is ignored.</summary>
    private static string? GetFormatText(JsonElement obj)
    {
        foreach (var name in FormatKeys)
        {
            if (!TryGetProperty(obj, name, out var value) || value.ValueKind != JsonValueKind.String) continue;
            var text = value.GetString();
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        return null;
    }

    private async Task<JsonDocument> SendJsonAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new FormatException("Addon endpoint is not an https address");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(RequestTimeoutSeconds));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{uri.AbsolutePath} returned HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
        var bytes = await BoundedHttp.ReadBytesAsync(response.Content, MaxResponseBytes, timeout.Token).ConfigureAwait(false);
        if (bytes.Length == 0) throw new FormatException("Addon returned an empty response");
        return JsonDocument.Parse(bytes);
    }

    // ---- search matching ------------------------------------------------------------------------------

    private static List<AddonTrackCandidate> ReadSearchCandidates(JsonElement root)
    {
        var list = new List<AddonTrackCandidate>();
        JsonElement? array = null;
        if (root.ValueKind == JsonValueKind.Array) array = root;
        else if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "tracks", "results", "items", "data" })
            {
                if (TryGetProperty(root, name, out var found) && found.ValueKind == JsonValueKind.Array)
                {
                    array = found;
                    break;
                }
            }
        }
        if (array is null) return list;

        foreach (var item in array.Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = GetText(item, "id", "trackId", "track_id");
            var title = GetText(item, "title", "name");
            if (id.Length == 0 && title.Length == 0) continue;
            var album = GetText(item, "album", "albumName", "album_name");
            list.Add(new AddonTrackCandidate(
                id,
                title,
                GetArtist(item),
                string.IsNullOrWhiteSpace(album) ? null : album,
                GetDuration(item),
                GetText(item, "streamURL", "streamUrl", "stream_url", "url"),
                GetFormatText(item),
                ParsePositiveIntProperty(item, BitDepthKeys),
                NormalizeSampleRate(ParsePositiveIntProperty(item, SampleRateKeys))));
        }
        return list;
    }

    private static string GetText(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
            if (TryGetProperty(obj, name, out var value) && ElementText(value) is { } text)
                return text;
        return "";
    }

    private static string GetArtist(JsonElement obj)
    {
        foreach (var name in new[] { "artist", "artists", "artistName", "albumArtist" })
        {
            if (!TryGetProperty(obj, name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? "";
            if (value.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var item in value.EnumerateArray())
                {
                    var text = item.ValueKind == JsonValueKind.String ? item.GetString()
                        : item.ValueKind == JsonValueKind.Object ? GetText(item, "name", "title") : null;
                    if (!string.IsNullOrWhiteSpace(text)) names.Add(text.Trim());
                }
                if (names.Count > 0) return string.Join(", ", names);
            }
        }
        return "";
    }

    private static double? GetDuration(JsonElement obj)
    {
        foreach (var name in new[] { "duration", "durationSec", "durationSeconds", "length" })
        {
            if (!TryGetProperty(obj, name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d)) return d > 0 ? d : null;
            if (value.ValueKind == JsonValueKind.String)
            {
                var parsed = ParseDurationSeconds(value.GetString());
                return parsed > 0 ? parsed : null;
            }
        }
        return null;
    }

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value)) return true;
            foreach (var prop in obj.EnumerateObject())
            {
                if (!string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? ElementText(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null,
    };

    private static int? ParsePositiveIntProperty(JsonElement obj, string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGetProperty(obj, name, out var value)) continue;
            var text = ElementText(value);
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0)
                return (int)Math.Min(int.MaxValue, Math.Round(d));
        }
        return null;
    }

    private static int? NormalizeSampleRate(int? rate)
    {
        if (rate is not > 0) return rate;
        // Some publishers state kHz in the Hz field.
        return rate < 1000 ? rate * 1000 : rate;
    }

    private static double ParseDurationSeconds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var direct)) return direct;
        double total = 0;
        foreach (var part in text.Split(':'))
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return 0;
            total = total * 60 + n;
        }
        return total;
    }

}
