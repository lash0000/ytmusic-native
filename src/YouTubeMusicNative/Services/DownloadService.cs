using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using YouTubeMusicNative.Api;

namespace YouTubeMusicNative.Services;

internal static class DownloadNaming
{
    private const int MaxBaseNameLength = 150;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static string Sanitize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            bool invalidChar = c < 32 || Array.IndexOf(invalid, c) >= 0;
            sb.Append(invalidChar ? ' ' : c);
        }
        var collapsed = Regex.Replace(sb.ToString(), @"\s+", " ").Trim().TrimEnd('.', ' ');
        if (collapsed.Length > MaxBaseNameLength)
            collapsed = collapsed[..MaxBaseNameLength].Trim().TrimEnd('.', ' ');
        if (collapsed.Length == 0) return "";
        var stem = collapsed.Split('.')[0];
        if (ReservedNames.Contains(stem)) collapsed = "_" + collapsed;
        return collapsed;
    }

    public static string BuildBaseName(Track track)
    {
        var artist = Sanitize(track.Artists);
        var title = Sanitize(track.Title);
        var baseName = artist.Length > 0 && title.Length > 0 ? $"{artist} - {title}"
            : title.Length > 0 ? title
            : artist;
        if (baseName.Length == 0) baseName = Sanitize(track.VideoId);
        if (baseName.Length == 0) baseName = "download";
        if (baseName.Length > MaxBaseNameLength)
            baseName = baseName[..MaxBaseNameLength].Trim().TrimEnd('.', ' ');
        return baseName;
    }

    public static string EnsureExtension(string? extension)
    {
        var ext = (extension ?? "").Trim().ToLowerInvariant();
        if (ext.Length == 0) return ".bin";
        if (ext[0] != '.') ext = "." + ext;
        foreach (var c in ext.Skip(1))
            if (c < 32 || c > 127 || Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0) return ".bin";
        return ext;
    }

    public static string UniqueFileName(string baseName, string extension, Func<string, bool> exists)
    {
        var ext = EnsureExtension(extension);
        var first = baseName + ext;
        if (!exists(first)) return first;
        for (int i = 2; i < 10000; i++)
        {
            var candidate = $"{baseName} ({i}){ext}";
            if (!exists(candidate)) return candidate;
        }
        return $"{baseName} ({Guid.NewGuid():N}){ext}";
    }
}

internal static class DownloadFormats
{
    public static string? ExtensionForLossless(string? format)
    {
        var text = (format ?? "").Trim().ToLowerInvariant();
        if (text.Length == 0) return null;
        if (text.Contains("flac")) return ".flac";
        if (text.Contains("alac")) return ".m4a";
        if (text.Contains("wav") || text.Contains("pcm")) return ".wav";
        return null;
    }

    public static bool IsKnownLossy(string? format)
    {
        if (ExtensionForLossless(format) is not null) return false;
        var text = (format ?? "").Trim().ToLowerInvariant();
        if (text.Length == 0) return false;
        return text.Contains("opus") || text.Contains("vorbis") || text.Contains("ogg")
            || text.Contains("mp3") || text.Contains("mpeg") || text.Contains("aac")
            || text.Contains("m4a") || text.Contains("mp4") || text.Contains("webm");
    }

    public static string? ExtensionFromContentType(string? mediaType)
    {
        var type = (mediaType ?? "").Trim().ToLowerInvariant();
        if (type.Length == 0) return null;
        if (type.Contains("flac")) return ".flac";
        if (type.Contains("wav") || type.Contains("wave")) return ".wav";
        if (type.Contains("alac")) return ".m4a";
        if (type.Contains("opus") || type.Contains("ogg") || type.Contains("mpeg") || type.Contains("mp3")
            || type.Contains("aac") || type.Contains("mp4") || type.Contains("webm") || type.Contains("vorbis"))
            return null;
        return null;
    }

    public static string? DetectLosslessExtension(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var header = new byte[12];
            int read = stream.Read(header, 0, header.Length);
            if (read >= 4 && header[0] == 'f' && header[1] == 'L' && header[2] == 'a' && header[3] == 'C')
                return ".flac";
            if (read >= 12 && header[0] == 'R' && header[1] == 'I' && header[2] == 'F' && header[3] == 'F'
                && header[8] == 'W' && header[9] == 'A' && header[10] == 'V' && header[11] == 'E')
                return ".wav";
            if (read >= 12 && header[0] == 'F' && header[1] == 'O' && header[2] == 'R' && header[3] == 'M'
                && ((header[8] == 'A' && header[9] == 'I' && header[10] == 'F' && header[11] == 'F')
                    || (header[8] == 'A' && header[9] == 'I' && header[10] == 'F' && header[11] == 'C')))
                return ".aiff";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }
}

internal static class MediaTools
{
    public static string? FindFfmpeg()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(bundled)) return bundled;
        var deps = Path.Combine(AppContext.BaseDirectory, "deps", "ffmpeg.exe");
        if (File.Exists(deps)) return deps;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator))
        {
            var trimmed = dir.Trim().Trim('"');
            if (trimmed.Length == 0) continue;
            var candidate = Path.Combine(trimmed, "ffmpeg.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}

public sealed partial class DownloadService : ObservableObject, IDisposable
{
    private static readonly object PlacementLock = new();
    private static readonly Regex PercentPattern = new(@"(\d+(?:\.\d+)?)%", RegexOptions.Compiled);
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".opus", ".webm", ".ogg", ".oga", ".m4a", ".mp3", ".aac", ".flac", ".wav", ".mkv", ".mka",
    };

    public static DownloadService Instance { get; private set; } = null!;

    private readonly SettingsStore _store;
    private readonly InnerTubeClient _api;
    private readonly AddonService _addons;
    private readonly PlaybackService _playback;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<string> _activeIds = new(StringComparer.Ordinal);
    private readonly object _activeLock = new();
    private readonly Dictionary<string, CoverArt?> _coverCache = new(StringComparer.Ordinal);
    private readonly object _coverLock = new();

    private int _jobs;
    private int _bulkRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFolder), nameof(FolderDisplay), nameof(FolderButtonText))]
    private string? _downloadsFolder;

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private string _activityText = "";
    [ObservableProperty] private string _activityPercent = "";
    [ObservableProperty] private double _activityProgress;
    [ObservableProperty] private int _activeVersion;

    public bool HasFolder => !string.IsNullOrWhiteSpace(DownloadsFolder);
    public string FolderDisplay => HasFolder ? DownloadsFolder! : "No folder selected — choose where downloaded songs are saved.";
    public string FolderButtonText => HasFolder ? "Change" : "Choose folder";
    public bool IsBulkDownloadRunning => Volatile.Read(ref _bulkRunning) != 0;

    public DownloadService(SettingsStore store, PlaybackService playback, InnerTubeClient api)
    {
        _store = store;
        _playback = playback;
        _api = api;
        _addons = playback.Addons;
        Instance = this;
        DownloadsFolder = string.IsNullOrWhiteSpace(store.Settings.DownloadsFolder) ? null : store.Settings.DownloadsFolder.Trim();
        _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(45),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public bool IsDownloading(string? videoId)
    {
        if (string.IsNullOrEmpty(videoId)) return false;
        lock (_activeLock) return _activeIds.Contains(videoId);
    }

    [RelayCommand]
    private void ChooseFolder() => EnsureFolderConfigured();

    [RelayCommand]
    private void OpenFolder()
    {
        if (!HasFolder || !Directory.Exists(DownloadsFolder)) return;
        try
        {
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            psi.ArgumentList.Add(DownloadsFolder!);
            Process.Start(psi);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            _playback.ShowStatus("Couldn't open the downloads folder: " + ex.Message);
        }
    }

    public bool EnsureFolderConfigured()
    {
        if (HasFolder && Directory.Exists(DownloadsFolder)) return true;
        if (HasFolder) _playback.ShowStatus("Download folder no longer exists — choose another folder.");
        var dlg = new OpenFolderDialog
        {
            Title = "Choose where to save downloads",
            Multiselect = false,
        };
        if (HasFolder && Directory.Exists(DownloadsFolder)) dlg.InitialDirectory = DownloadsFolder;
        if (dlg.ShowDialog() != true) return false;
        var path = dlg.FolderName?.Trim();
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            _playback.ShowStatus("That folder doesn't exist.");
            return false;
        }
        DownloadsFolder = path;
        _store.Settings.DownloadsFolder = path;
        _store.Save();
        _playback.ShowStatus($"Downloads will be saved to {path}");
        return true;
    }

    [RelayCommand]
    private async Task DownloadAsync(object? item)
    {
        if (AsTrack(item) is not { } track) return;
        if (!EnsureFolderConfigured()) return;
        if (!TryBeginTrack(track))
        {
            _playback.ShowStatus($"Already downloading \"{track.Title}\"");
            return;
        }
        BeginJob($"Downloading \"{track.Title}\"…");
        DownloadOutcome outcome;
        try
        {
            outcome = await DownloadTrackCoreAsync(track, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            outcome = new DownloadOutcome(DownloadKind.Failed, null, "Cancelled");
        }
        catch (Exception ex)
        {
            AppLog.Write($"download {track.VideoId}: {ex}");
            outcome = new DownloadOutcome(DownloadKind.Failed, null, ex.Message);
        }
        finally
        {
            EndTrack(track);
            EndJob();
        }
        ReportOutcome(track, outcome);
    }

    public async Task DownloadCollectionAsync(string title, IReadOnlyList<Track> tracks)
    {
        if (tracks.Count == 0)
        {
            _playback.ShowStatus($"Nothing to download in \"{title}\"");
            return;
        }
        if (Interlocked.CompareExchange(ref _bulkRunning, 1, 0) != 0)
        {
            _playback.ShowStatus("An album download is already running");
            return;
        }
        if (!EnsureFolderConfigured())
        {
            Interlocked.Exchange(ref _bulkRunning, 0);
            return;
        }

        BeginJob($"Preparing \"{title}\"…");
        int savedLossless = 0, savedOpus = 0, failed = 0, skipped = 0;
        try
        {
            for (int i = 0; i < tracks.Count; i++)
            {
                var track = tracks[i];
                if (!TryBeginTrack(track))
                {
                    skipped++;
                    continue;
                }
                OnUi(() =>
                {
                    ActivityText = $"Downloading \"{title}\" — {i + 1} of {tracks.Count}: {track.Title}…";
                    ActivityPercent = "";
                    ActivityProgress = 0;
                });
                DownloadOutcome outcome;
                try
                {
                    outcome = await DownloadTrackCoreAsync(track, CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    outcome = new DownloadOutcome(DownloadKind.Failed, null, "Cancelled");
                }
                catch (Exception ex)
                {
                    AppLog.Write($"download {track.VideoId}: {ex}");
                    outcome = new DownloadOutcome(DownloadKind.Failed, null, ex.Message);
                }
                finally
                {
                    EndTrack(track);
                }
                switch (outcome.Kind)
                {
                    case DownloadKind.Lossless: savedLossless++; break;
                    case DownloadKind.Opus: savedOpus++; break;
                    default: failed++; break;
                }
            }
        }
        finally
        {
            EndJob();
            Interlocked.Exchange(ref _bulkRunning, 0);
        }

        var saved = savedLossless + savedOpus;
        var parts = new List<string>();
        if (saved > 0)
        {
            if (savedLossless > 0 && savedOpus > 0) parts.Add($"{saved} saved ({savedLossless} lossless, {savedOpus} OPUS)");
            else if (savedLossless > 0) parts.Add($"{saved} saved (lossless)");
            else parts.Add($"{saved} saved (OPUS)");
        }
        if (skipped > 0) parts.Add($"{skipped} already downloading");
        if (failed > 0) parts.Add($"{failed} failed");
        _playback.ShowStatus(parts.Count > 0
            ? $"\"{title}\": {string.Join(" · ", parts)}"
            : $"Nothing downloaded from \"{title}\"");
    }

    private static Track? AsTrack(object? item) => item switch
    {
        Track t => t,
        MediaItem { Kind: ItemKind.Song, VideoId: not null } m => m.ToTrack(),
        _ => null,
    };

    private bool TryBeginTrack(Track track)
    {
        lock (_activeLock)
        {
            if (!_activeIds.Add(track.VideoId)) return false;
        }
        OnUi(() => ActiveVersion++);
        return true;
    }

    private void EndTrack(Track track)
    {
        lock (_activeLock) _activeIds.Remove(track.VideoId);
        OnUi(() => ActiveVersion++);
    }

    private void BeginJob(string text)
    {
        OnUi(() =>
        {
            _jobs++;
            IsActive = true;
            ActivityText = text;
            ActivityPercent = "";
            ActivityProgress = 0;
            ActiveVersion++;
        });
    }

    private void EndJob()
    {
        OnUi(() =>
        {
            _jobs--;
            if (_jobs <= 0)
            {
                _jobs = 0;
                IsActive = false;
                ActivityText = "";
                ActivityPercent = "";
                ActivityProgress = 0;
            }
            ActiveVersion++;
        });
    }

    private void SetProgress(double? fraction)
    {
        OnUi(() =>
        {
            if (fraction is >= 0)
            {
                double clamped = Math.Clamp(fraction.Value, 0, 1);
                ActivityProgress = clamped;
                ActivityPercent = $"{clamped * 100:0}%";
            }
            else
            {
                ActivityProgress = 0;
                ActivityPercent = "";
            }
        });
    }

    private static void OnUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    private void ReportOutcome(Track track, DownloadOutcome outcome)
    {
        switch (outcome.Kind)
        {
            case DownloadKind.Lossless:
                _playback.ShowStatus($"Saved \"{outcome.FileName}\" (lossless)");
                break;
            case DownloadKind.Opus:
                _playback.ShowStatus($"Saved \"{outcome.FileName}\" (OPUS fallback)");
                break;
            default:
                _playback.ShowStatus($"Couldn't download \"{track.Title}\": {outcome.Error}");
                break;
        }
    }

    private enum DownloadKind { Lossless, Opus, Failed }

    private sealed record DownloadOutcome(DownloadKind Kind, string? FileName, string? Error);

    private async Task<DownloadOutcome> DownloadTrackCoreAsync(Track track, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var folder = DownloadsFolder;
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return new DownloadOutcome(DownloadKind.Failed, null, "Download folder is missing");

            AddonStreamResult? stream = null;
            try
            {
                using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
                resolveCts.CancelAfter(TimeSpan.FromSeconds(30));
                stream = await _addons.ResolveForDownloadAsync(track, resolveCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || _lifetime.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException
                                           or JsonException or InvalidDataException or TaskCanceledException)
            {
                AppLog.Write($"download {track.VideoId}: lossless lookup failed: {ex.Message}");
            }

            if (stream is not null)
            {
                var lossless = await TryDownloadLosslessAsync(track, stream, folder, ct);
                if (lossless is not null) return lossless;
            }
            else
            {
                AppLog.Write($"download {track.VideoId}: no lossless addon stream, falling back to OPUS");
            }

            return await TryDownloadOpusAsync(track, folder, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<DownloadOutcome?> TryDownloadLosslessAsync(
        Track track, AddonStreamResult stream, string folder, CancellationToken ct)
    {
        string? extension = DownloadFormats.ExtensionForLossless(stream.Format);
        bool formatKnown = !string.IsNullOrWhiteSpace(stream.Format);
        if (formatKnown && extension is null)
        {
            if (DownloadFormats.IsKnownLossy(stream.Format))
                AppLog.Write($"download {track.VideoId}: addon {stream.AddonName} returned lossy format \"{stream.Format}\"; falling back to OPUS");
            else
                AppLog.Write($"download {track.VideoId}: addon {stream.AddonName} returned unrecognized format \"{stream.Format}\"; falling back to OPUS");
            return null;
        }

        var temp = Path.Combine(folder, $".ytm-{Guid.NewGuid():N}.part");
        try
        {
            string? contentTypeExtension = null;
            const int maxAttempts = 2;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    contentTypeExtension = await FetchStreamToFileAsync(track, stream, temp, formatKnown, ct);
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || _lifetime.IsCancellationRequested)
                {
                    throw;
                }
                catch (InvalidDataException ex)
                {
                    AppLog.Write($"download {track.VideoId}: lossless stream failed: {ex.Message}");
                    return null;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                {
                    DeleteFile(temp);
                    AppLog.Write($"download {track.VideoId}: lossless stream attempt {attempt} failed: {ex.Message}");
                    if (attempt == maxAttempts) return null;
                    await Task.Delay(800, ct);
                }
            }

            var info = new FileInfo(temp);
            if (!info.Exists || info.Length == 0)
            {
                AppLog.Write($"download {track.VideoId}: lossless stream was empty; falling back");
                return null;
            }
            var detected = DownloadFormats.DetectLosslessExtension(temp);
            extension ??= detected ?? contentTypeExtension;
            if (extension is null)
            {
                AppLog.Write($"download {track.VideoId}: downloaded file was not recognized as lossless; falling back");
                return null;
            }
            if (extension == ".flac")
            {
                var cover = await FetchCoverAsync(track, ct);
                try
                {
                    if (MediaTagger.EmbedFlac(temp, track, cover, ct))
                        AppLog.Write($"download {track.VideoId}: tagged FLAC with title/artist/album" + (cover is null ? "" : " and cover art"));
                    else
                        AppLog.Write($"download {track.VideoId}: could not rewrite FLAC metadata");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || _lifetime.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    AppLog.Write($"download {track.VideoId}: FLAC tagging failed: {ex.Message}");
                }
            }
            string fileName;
            try
            {
                fileName = PlaceFile(temp, folder, track, extension);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"Couldn't save to \"{folder}\": {ex.Message}", ex);
            }
            AppLog.Write($"download {track.VideoId}: saved lossless \"{fileName}\" from {stream.AddonName}");
            return new DownloadOutcome(DownloadKind.Lossless, fileName, null);
        }
        finally
        {
            DeleteFile(temp);
        }
    }

    private async Task<string?> FetchStreamToFileAsync(
        Track track, AddonStreamResult stream, string temp, bool formatKnown, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, stream.Url);
        if (stream.Headers is not null)
        {
            foreach (var (key, value) in stream.Headers)
                request.Headers.TryAddWithoutValidation(key, value);
        }
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            if ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
                throw new HttpRequestException($"returned HTTP {(int)response.StatusCode} from {stream.AddonName}");
            throw new InvalidDataException($"returned HTTP {(int)response.StatusCode} from {stream.AddonName}");
        }
        var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
        if (mediaType is "application/json" or "text/html" or "text/plain" or "application/xml")
            throw new InvalidDataException($"returned {mediaType}");
        string? contentTypeExtension = null;
        if (!formatKnown)
        {
            contentTypeExtension = DownloadFormats.ExtensionFromContentType(mediaType);
            if (contentTypeExtension is null && DownloadFormats.IsKnownLossy(mediaType))
                throw new InvalidDataException($"content-type is {mediaType}");
        }

        long? total = response.Content.Headers.ContentLength;
        await using (var source = await response.Content.ReadAsStreamAsync(ct))
        await using (var destination = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
        {
            var buffer = new byte[64 * 1024];
            long done = 0;
            long lastReport = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total is > 0)
                {
                    long now = Environment.TickCount64;
                    if (now - lastReport >= 100)
                    {
                        lastReport = now;
                        SetProgress((double)done / total.Value);
                    }
                }
            }
            if (total is > 0) SetProgress(1);
        }
        return contentTypeExtension;
    }

    private async Task<DownloadOutcome> TryDownloadOpusAsync(Track track, string folder, CancellationToken ct)
    {
        var ytdlp = UpdateService.YtdlpPath(_store);
        if (!File.Exists(ytdlp))
            return new DownloadOutcome(DownloadKind.Failed, null, "yt-dlp.exe is missing");

        var tempDir = Path.Combine(folder, $".ytm-ytdl-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            var psi = new ProcessStartInfo(ytdlp)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
                WorkingDirectory = tempDir,
            };
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--newline");
            psi.ArgumentList.Add("--no-color");
            psi.ArgumentList.Add("--no-part");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("bestaudio[acodec=opus]/bestaudio/best");
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(Path.Combine(tempDir, "audio.%(ext)s"));
            var ffmpeg = MediaTools.FindFfmpeg();
            if (ffmpeg is not null)
            {
                psi.ArgumentList.Add("--ffmpeg-location");
                psi.ArgumentList.Add(ffmpeg);
                psi.ArgumentList.Add("--extract-audio");
                psi.ArgumentList.Add("--audio-format");
                psi.ArgumentList.Add("opus");
                psi.ArgumentList.Add("--embed-thumbnail");
                psi.ArgumentList.Add("--convert-thumbnails");
                psi.ArgumentList.Add("jpg");
                psi.ArgumentList.Add("--embed-metadata");
                AddParseMetadata(psi, "title", track.Title);
                AddParseMetadata(psi, "artist", track.Artists);
                AddParseMetadata(psi, "album", track.Album);
            }
            else
            {
                AppLog.Write($"download {track.VideoId}: ffmpeg not found; OPUS fallback stays WebM without cover art");
            }
            if (_api.IsLoggedIn && File.Exists(_store.YtdlCookiesPath))
            {
                psi.ArgumentList.Add("--cookies");
                psi.ArgumentList.Add(_store.YtdlCookiesPath);
            }
            var jsRuntime = PlaybackService.FindJsRuntime();
            if (!string.IsNullOrWhiteSpace(jsRuntime))
            {
                psi.ArgumentList.Add("--js-runtimes");
                psi.ArgumentList.Add(jsRuntime);
            }
            psi.ArgumentList.Add("https://music.youtube.com/watch?v=" + track.VideoId);

            using var process = new Process { StartInfo = psi };
            var stderr = new StringBuilder();
            var stderrLock = new object();
            long lastProgressTick = 0;

            void HandleLine(string? line, bool isError)
            {
                if (line is null) return;
                if (isError)
                {
                    lock (stderrLock)
                    {
                        if (stderr.Length < 4000) stderr.AppendLine(line.Trim());
                    }
                    return;
                }
                var match = PercentPattern.Match(line);
                if (match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
                {
                    long now = Environment.TickCount64;
                    if (now - Interlocked.Read(ref lastProgressTick) >= 150)
                    {
                        Interlocked.Exchange(ref lastProgressTick, now);
                        SetProgress(percent / 100.0);
                    }
                }
            }

            process.OutputDataReceived += (_, e) => HandleLine(e.Data, false);
            process.ErrorDataReceived += (_, e) => HandleLine(e.Data, true);
            if (!process.Start())
                return new DownloadOutcome(DownloadKind.Failed, null, "Couldn't start yt-dlp");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var killOnCancel = ct.Register(() => TryKill(process));
            using var killOnDispose = _lifetime.Token.Register(() => TryKill(process));
            try
            {
                await process.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                throw;
            }
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                string error;
                lock (stderrLock) error = SummarizeError(stderr.ToString());
                if (error.Length == 0) error = $"yt-dlp failed (exit code {process.ExitCode})";
                AppLog.Write($"download {track.VideoId}: yt-dlp failed: {error}");
                return new DownloadOutcome(DownloadKind.Failed, null, error);
            }
            SetProgress(1);

            var file = Directory.EnumerateFiles(tempDir, "audio.*")
                .FirstOrDefault(f => AudioExtensions.Contains(Path.GetExtension(f))
                                     && !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                                     && !f.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase)
                                     && new FileInfo(f).Length > 0);
            if (file is null)
            {
                AppLog.Write($"download {track.VideoId}: yt-dlp finished without an audio file");
                return new DownloadOutcome(DownloadKind.Failed, null, "yt-dlp finished without an audio file");
            }
            var ext = Path.GetExtension(file);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".webm";
            string fileName;
            try
            {
                fileName = PlaceFile(file, folder, track, ext);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new DownloadOutcome(DownloadKind.Failed, null, $"Couldn't save to \"{folder}\": {ex.Message}");
            }
            AppLog.Write($"download {track.VideoId}: saved OPUS fallback \"{fileName}\"");
            return new DownloadOutcome(DownloadKind.Opus, fileName, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _lifetime.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            AppLog.Write($"download {track.VideoId}: yt-dlp failed: {ex.Message}");
            return new DownloadOutcome(DownloadKind.Failed, null, ex.Message);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    private static void AddParseMetadata(ProcessStartInfo psi, string field, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var literal = value.Trim().Replace("\\", "\\\\").Replace(":", "\\:");
        psi.ArgumentList.Add("--parse-metadata");
        psi.ArgumentList.Add($"{literal}:%({field})s");
    }

    private async Task<CoverArt?> FetchCoverAsync(Track track, CancellationToken ct)
    {
        var key = string.IsNullOrWhiteSpace(track.ThumbnailUrl) ? "id:" + track.VideoId : track.ThumbnailUrl!;
        lock (_coverLock)
        {
            if (_coverCache.TryGetValue(key, out var cached)) return cached;
        }

        foreach (var url in CoverUrlCandidates(track))
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("Accept", "image/jpeg, image/png;q=0.9, */*;q=0.1");
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode) continue;
                if (response.Content.Headers.ContentLength is > MediaTagger.MaxCoverBytes) continue;
                var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
                if (mediaType.Length > 0 && !mediaType.StartsWith("image/", StringComparison.Ordinal)
                    && mediaType != "application/octet-stream")
                    continue;

                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var ms = new MemoryStream();
                var buffer = new byte[32 * 1024];
                int read;
                while ((read = await stream.ReadAsync(buffer, ct)) > 0)
                {
                    if (ms.Length + read > MediaTagger.MaxCoverBytes)
                    {
                        ms.SetLength(0);
                        break;
                    }
                    ms.Write(buffer, 0, read);
                }
                if (ms.Length == 0) continue;
                var cover = MediaTagger.CreateCover(ms.ToArray());
                if (cover is null) continue;
                lock (_coverLock) _coverCache[key] = cover;
                return cover;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || _lifetime.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
            }
        }

        lock (_coverLock) _coverCache[key] = null;
        AppLog.Write($"download {track.VideoId}: no cover art found");
        return null;
    }

    private static List<string> CoverUrlCandidates(Track track)
    {
        var urls = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            var trimmed = url.Trim();
            if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
            if (seen.Add(trimmed)) urls.Add(trimmed);
        }

        if (!string.IsNullOrWhiteSpace(track.ThumbnailUrl))
        {
            var thumb = track.ThumbnailUrl!;
            if (thumb.Contains("ytimg.com", StringComparison.OrdinalIgnoreCase)
                || thumb.Contains("img.youtube.com", StringComparison.OrdinalIgnoreCase))
            {
                var upgraded = thumb.Replace("/mqdefault.", "/maxresdefault.")
                    .Replace("/hqdefault.", "/maxresdefault.")
                    .Replace("/sddefault.", "/maxresdefault.")
                    .Replace("/default.", "/maxresdefault.");
                Add(upgraded);
            }
            Add(thumb);
        }
        if (!string.IsNullOrWhiteSpace(track.VideoId))
        {
            Add($"https://i.ytimg.com/vi/{track.VideoId}/maxresdefault.jpg");
            Add($"https://i.ytimg.com/vi/{track.VideoId}/hqdefault.jpg");
            Add($"https://i.ytimg.com/vi/{track.VideoId}/mqdefault.jpg");
        }
        return urls;
    }

    private static string PlaceFile(string tempPath, string folder, Track track, string extension)
    {
        var baseName = DownloadNaming.BuildBaseName(track);
        lock (PlacementLock)
        {
            var fileName = DownloadNaming.UniqueFileName(baseName, extension, name => File.Exists(Path.Combine(folder, name)));
            File.Move(tempPath, Path.Combine(folder, fileName));
            return fileName;
        }
    }

    private static string SummarizeError(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return "";
        var lines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var useful = lines.Where(l => !l.StartsWith("WARNING:", StringComparison.OrdinalIgnoreCase)).ToList();
        if (useful.Count == 0) useful = lines.ToList();
        var text = string.Join(" ", useful.TakeLast(2));
        if (text.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase)) text = text[6..].Trim();
        return text.Length > 300 ? text[..300] : text;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }
    }

    private static void DeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _http.Dispose();
        _lifetime.Dispose();
    }
}
