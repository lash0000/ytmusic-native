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

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var bytes = await ReadLimitedAsync(stream, timeout.Token).ConfigureAwait(false);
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
    /// Asks each enabled addon in turn; the first one that finds the song and returns a stream wins.
    /// Returns null when no addon could provide it (playback falls back to YouTube's OPUS).
    /// </summary>
    public async Task<AddonStreamResult?> ResolveAsync(Track track, CancellationToken ct)
    {
        var addons = Items.Where(a => a.IsEnabled).ToList();
        foreach (var addon in addons)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await ResolveFromAddonAsync(addon, track, ct).ConfigureAwait(false);
                if (result is not null) return result;
                AppLog.Write($"addon {addon.Name}: no match for {track.VideoId}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or JsonException
                                           or FormatException or UriFormatException or InvalidOperationException)
            {
                AppLog.Write($"addon {addon.Name}: {ex.Message}");
            }
        }
        return null;
    }

    private async Task<AddonStreamResult?> ResolveFromAddonAsync(AddonInfo addon, Track track, CancellationToken ct)
    {
        var baseUrl = addon.Url;
        var searchParams = new Dictionary<string, string>(addon.Defaults, StringComparer.OrdinalIgnoreCase)
        {
            ["q"] = $"{track.Title} {track.Artists}".Trim(),
        };
        var searchUrl = BuildEndpoint(baseUrl + "/search", searchParams);
        using var searchDoc = await SendJsonAsync(searchUrl, ct).ConfigureAwait(false);
        var best = PickBestCandidate(ReadSearchCandidates(searchDoc.RootElement), track);
        if (best is null) return null;

        if (!string.IsNullOrWhiteSpace(best.StreamUrl))
            return BuildStreamResult(addon, baseUrl, best.StreamUrl!, best.Format, best.BitDepth, best.SampleRate, null);

        if (string.IsNullOrWhiteSpace(best.Id)) return null;
        var streamUrl = BuildEndpoint(baseUrl + "/stream/" + Uri.EscapeDataString(best.Id!), addon.Defaults);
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

        string? format = null;
        foreach (var name in FormatKeys)
        {
            var value = GetText(root, name);
            if (string.IsNullOrWhiteSpace(value)) continue;
            format = value;
            break;
        }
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
        return new AddonStreamResult(url, NormalizeFormat(format, url), bitDepth, sampleRate, headers, addon.Name);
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

    private static string NormalizeFormat(string? format, string url)
    {
        if (!string.IsNullOrWhiteSpace(format))
        {
            var f = format.Trim().ToLowerInvariant();
            if (f.Contains("flac")) return "flac";
            if (f.Contains("opus")) return "opus";
            if (f.Contains("alac")) return "alac";
            if (f.Contains("aac") || f.Contains("m4a")) return "aac";
            if (f.Contains("wav") || f.Contains("pcm")) return "wav";
            if (f.Contains("vorbis") || f.Contains("ogg")) return "vorbis";
            if (f.Contains("mp3")) return "mp3";
        }
        var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : url;
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".flac" => "flac",
            ".opus" or ".ogg" or ".oga" or ".webm" => "opus",
            ".mp3" => "mp3",
            ".m4a" or ".aac" => "aac",
            ".wav" => "wav",
            _ => "flac",
        };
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
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var bytes = await ReadLimitedAsync(stream, timeout.Token).ConfigureAwait(false);
        if (bytes.Length == 0) throw new FormatException("Addon returned an empty response");
        return JsonDocument.Parse(bytes);
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes) throw new FormatException("Addon response is too large");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    // ---- search matching ------------------------------------------------------------------------------

    private sealed record SearchCandidate(
        string Id, string Title, string Artist, double? Duration, string? StreamUrl, string? Format, int? BitDepth, int? SampleRate);

    private static List<SearchCandidate> ReadSearchCandidates(JsonElement root)
    {
        var list = new List<SearchCandidate>();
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
            list.Add(new SearchCandidate(
                id,
                title,
                GetArtist(item),
                GetDuration(item),
                GetText(item, "streamURL", "streamUrl", "stream_url", "url"),
                GetText(item, FormatKeys),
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

    private static SearchCandidate? PickBestCandidate(List<SearchCandidate> candidates, Track track)
    {
        SearchCandidate? best = null;
        double bestScore = 0;
        foreach (var candidate in candidates)
        {
            var score = ScoreCandidate(candidate, track);
            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }
        return bestScore >= 0.5 ? best : null;
    }

    private static double ScoreCandidate(SearchCandidate candidate, Track track)
    {
        var wantedTitle = NormalizeTitle(track.Title);
        var candidateTitle = NormalizeTitle(candidate.Title);
        if (wantedTitle.Length == 0 || candidateTitle.Length == 0) return 0;

        double titleScore;
        if (wantedTitle == candidateTitle) titleScore = 1.0;
        else if (wantedTitle.Contains(candidateTitle) || candidateTitle.Contains(wantedTitle)) titleScore = 0.82;
        else titleScore = TokenJaccard(wantedTitle, candidateTitle) * 0.9;
        if (titleScore < 0.45) return 0;

        var score = titleScore;
        var wantedArtist = NormalizeTitle(track.Artists);
        var candidateArtist = NormalizeTitle(candidate.Artist);
        if (wantedArtist.Length > 0 && candidateArtist.Length > 0)
            score += SharesToken(wantedArtist, candidateArtist) ? 0.12 : -0.12;

        var wantedDuration = PlaybackService.ParseDuration(track.Duration);
        if (wantedDuration > 0 && candidate.Duration is > 0)
        {
            var diff = Math.Abs(wantedDuration - candidate.Duration.Value);
            score += diff <= 3 ? 0.15 : diff <= 10 ? 0.05 : diff > 25 ? -0.35 : 0;
        }
        return score;
    }

    private static string NormalizeTitle(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var s = text.ToLowerInvariant();
        s = Regex.Replace(s, @"[\(\[\{].*?[\)\]\}]", " ");
        s = Regex.Replace(s, @"\b(feat|ft|featuring)\.?\b.*$", " ");
        var chars = s.Select(c => char.IsLetterOrDigit(c) ? c : ' ');
        return Regex.Replace(new string(chars.ToArray()), @"\s+", " ").Trim();
    }

    private static HashSet<string> Tokens(string normalized) =>
        normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

    private static bool SharesToken(string a, string b)
    {
        var left = Tokens(a);
        left.IntersectWith(Tokens(b));
        return left.Count > 0;
    }

    private static double TokenJaccard(string a, string b)
    {
        var left = Tokens(a);
        var right = Tokens(b);
        if (left.Count == 0 || right.Count == 0) return 0;
        int intersection = left.Count(right.Contains);
        int union = left.Count + right.Count - intersection;
        return union == 0 ? 0 : (double)intersection / union;
    }
}
