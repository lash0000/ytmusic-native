using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace YouTubeMusicNative.Services;

/// <summary>A track resolved by an addon to a lossless stream URL that mpv can play.</summary>
public sealed record AddonStreamResult(
    string Url,
    string? Format,
    int? BitDepth,
    int? SampleRate,
    IReadOnlyDictionary<string, string>? Headers,
    string AddonName);

/// <summary>Saved addon in settings: its normalized https base URL plus the last manifest it answered.</summary>
public sealed class AddonRecord
{
    public string Url { get; set; } = "";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Defaults from the manifest's "settings" (e.g. quality=lossless), sent as query parameters.</summary>
    public Dictionary<string, string>? Defaults { get; set; }
    /// <summary>Manifest "allowDownloads": true when downloads are allowed, false for "No Downloads".</summary>
    public bool AllowDownloads { get; set; }
    /// <summary>Highest lossless bit depth the manifest advertises (24 for Hi-Res / "FLAC 24-bit", otherwise 16). 0 = saved by an older build.</summary>
    public int MaxBitDepth { get; set; }
    public bool Enabled { get; set; } = true;
}

/// <summary>What an addon's /manifest.json declares (the BitChord / ReChord addon protocol).</summary>
internal sealed class AddonManifest
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Version { get; set; }
    public string? Description { get; set; }
    public List<string>? Resources { get; set; }
    public JsonElement? AllowDownloads { get; set; }
    public List<AddonSetting>? Settings { get; set; }
}

internal sealed class AddonSetting
{
    public string? Key { get; set; }
    public string? Type { get; set; }
    public JsonElement? Default { get; set; }
    public List<AddonSettingOption>? Options { get; set; }
}

internal sealed class AddonSettingOption
{
    public string? Label { get; set; }
    public JsonElement? Value { get; set; }
}

internal sealed record FetchedManifest(
    string Id,
    string Name,
    string Version,
    string? Description,
    Dictionary<string, string> Defaults,
    bool AllowDownloads,
    int MaxBitDepth);

/// <summary>One addon in the settings list (its base URL, manifest info and on/off state).</summary>
public sealed partial class AddonInfo : ObservableObject
{
    public AddonInfo(string url, AddonRecord record)
    {
        Url = url;
        Id = record.Id;
        _name = string.IsNullOrWhiteSpace(record.Name) ? HostOf(url) : record.Name;
        _version = record.Version ?? "";
        _description = record.Description;
        _isEnabled = record.Enabled;
        _allowDownloads = record.AllowDownloads;
        _maxBitDepth = record.MaxBitDepth > 0 ? record.MaxBitDepth : 16;
        NeedsRefresh = record.MaxBitDepth <= 0;
        Defaults = record.Defaults is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(record.Defaults, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The normalized addon base URL, e.g. https://my-addon.example (https, no trailing slash).</summary>
    public string Url { get; }

    public string Id { get; private set; }

    /// <summary>Where the manifest is required to live. Shown in settings so the addon URL is unambiguous.</summary>
    public string ManifestUrl => Url + "/manifest.json";

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(DisplayName))] private string _name;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(VersionText))] private string _version;
    [ObservableProperty] private string? _description;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(DownloadsText))] private bool _allowDownloads;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(DisplayName))] private int _maxBitDepth = 16;

    internal Dictionary<string, string> Defaults { get; private set; }

    /// <summary>Saved before manifests carried quality/download details: refresh its manifest once at startup.</summary>
    internal bool NeedsRefresh { get; private set; }

    public string VersionText => Version.Length == 0 ? "" : Version.StartsWith('v') || Version.StartsWith('V') ? Version : "v" + Version;

    /// <summary>e.g. "Lossless (FLAC up to 24-bit)" — the addon name plus the bit depth its manifest advertises.</summary>
    public string DisplayName => $"{Name} (FLAC up to {(MaxBitDepth > 0 ? MaxBitDepth : 16)}-bit)";

    /// <summary>"Allow Downloads" or "No Downloads", from the manifest's allowDownloads field.</summary>
    public string DownloadsText => AllowDownloads ? "Allow Downloads" : "No Downloads";

    internal void Apply(FetchedManifest manifest)
    {
        Id = manifest.Id;
        Name = manifest.Name;
        Version = manifest.Version;
        Description = manifest.Description;
        AllowDownloads = manifest.AllowDownloads;
        MaxBitDepth = manifest.MaxBitDepth;
        NeedsRefresh = false;
        Defaults = new Dictionary<string, string>(manifest.Defaults, StringComparer.OrdinalIgnoreCase);
        Error = null;
    }

    private static string HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host) ? uri.Host : url;
}
