using System.IO;
using System.Net.Http;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using YouTubeMusicNative.Api;
using YouTubeMusicNative.Services;

namespace YouTubeMusicNative.ViewModels;

public enum AppPage { Home, Search, Playlist, Artist, Account, NowPlaying }

public sealed partial class MainViewModel : ObservableObject
{
    private readonly InnerTubeClient _api;
    private readonly SettingsStore _store;
    private readonly DispatcherTimer _searchDebounce;
    private readonly List<(AppPage Kind, object Page)> _history = [];
    private int _historyIndex = -1;

    public PlaybackService Playback { get; }
    public HomeViewModel Home { get; }
    public SearchViewModel Search { get; }
    public LibraryViewModel Library { get; }

    /// <summary>Playlists and liked songs kept on this PC (work signed out too).</summary>
    public LocalLibrary Local { get; }

    /// <summary>The saved copy of the YouTube library, shown as "Cached" when signed out or offline.</summary>
    public LibraryCache Cache { get; }
    public QueueViewModel Queue { get; }
    public LoginViewModel Login { get; }
    public LibraryActions Actions { get; }
    public DownloadService Download { get; }
    public UpdateService Updates { get; }

    [ObservableProperty] private object? _currentPage;
    [ObservableProperty] private AppPage _currentPageKind;
    [ObservableProperty] private bool _isQueueOpen;
    [ObservableProperty] private string? _currentPlaylistId;
    [ObservableProperty] private string _searchText = "";

    /// <summary>The modal card shown over the app (add to playlist, new playlist, confirm), or null.</summary>
    [ObservableProperty] private DialogViewModel? _dialog;

    public bool CanGoBack => _historyIndex > 0;
    public bool CanGoForward => _historyIndex < _history.Count - 1;
    public bool IsLoggedIn => _api.IsLoggedIn;

    /// <summary>Launch with Windows (per-user Run key), coming back as it was left.</summary>
    public bool StartWithWindows
    {
        get => StartupRegistration.IsEnabled;
        set
        {
            try
            {
                StartupRegistration.Set(value);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
            {
                Playback.ShowStatus("Couldn't change the startup setting: " + ex.Message);
            }
            OnPropertyChanged();
        }
    }

    /// <summary>Settings: drawing mode, "LessMemory" / "Standard" / "Smooth" (see AppSettings.Performance).</summary>
    public string PerformanceMode => _store.Settings.PerformanceMode;

    public string PerformanceDescription => PerformanceMode switch
    {
        "Smooth" => "Eased scrolling, sliding pages and dialogs, fading highlights, a gliding progress bar and a smoother mini player, drawn by the graphics card at your screen's refresh rate. Uses about 40 MB more memory.",
        "Standard" => "Drawn by the graphics card, without the extra animations. Uses about 40 MB more memory than Less memory.",
        _ => "Drawn by the processor instead of the graphics card, which saves about 40 MB. Simple animations only.",
    };

    [RelayCommand]
    private void SetPerformance(string mode)
    {
        if (mode == PerformanceMode) return;
        _store.Settings.Performance = mode;
        _store.Save();
        Views.Motion.Enabled = mode == "Smooth";
        OnPropertyChanged(nameof(PerformanceMode));
        OnPropertyChanged(nameof(PerformanceDescription));
        Playback.ShowStatus("Fully applies the next time the app starts");
    }

    // ---- lossless addons (settings) -----------------------------------------------------------

    public AddonService Addons => Playback.Addons;

    /// <summary>What the user typed in "Add addon": a https:// URL, or a bare host such as example.com.</summary>
    [ObservableProperty] private string _addonUrl = "";

    [ObservableProperty] private bool _isAddingAddon;

    /// <summary>Fetches the addon's /manifest.json (https), validates search + stream, and stores the addon.</summary>
    [RelayCommand]
    private async Task AddAddon()
    {
        if (IsAddingAddon) return;
        if (string.IsNullOrWhiteSpace(AddonUrl))
        {
            Playback.ShowStatus("Enter an addon URL, for example https://example.com");
            return;
        }
        IsAddingAddon = true;
        Playback.ShowStatus("Checking " + AddonUrl.Trim() + " for manifest.json…");
        try
        {
            var addon = await Playback.Addons.AddAsync(AddonUrl);
            AddonUrl = "";
            Playback.ShowStatus($"{addon.Name} added — songs now upgrade to lossless automatically when it has a match");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or HttpRequestException or TaskCanceledException or UnauthorizedAccessException)
        {
            Playback.ShowStatus(ex.Message);
        }
        finally
        {
            IsAddingAddon = false;
        }
    }

    [RelayCommand]
    private void RemoveAddon(AddonInfo? addon)
    {
        if (addon is null) return;
        Playback.Addons.Remove(addon);
        Playback.ShowStatus($"Removed {addon.Name}");
    }

    /// <summary>The recommendation link in the addons section: how to make and deploy your own addon.</summary>
    [RelayCommand]
    private void OpenAddonGuide()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://github.com/EchoMusicApp/lossless-extension")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            Playback.ShowStatus("Couldn't open the browser: " + ex.Message);
        }
    }

    /// <summary>Re-reads every addon's manifest.json (name, version, settings defaults).</summary>
    [RelayCommand]
    private async Task ReloadAddons()
    {
        if (Addons.Items.Count == 0)
        {
            Playback.ShowStatus("No addons to reload");
            return;
        }
        Playback.ShowStatus("Refreshing addon manifests…");
        try
        {
            int failed = await Playback.Addons.RefreshAsync();
            Playback.ShowStatus(failed == 0 ? "Addon manifests refreshed" : $"{failed} addon(s) could not be reached — see their errors below");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or HttpRequestException or TaskCanceledException)
        {
            Playback.ShowStatus(ex.Message);
        }
    }

    public bool ResumePlaybackOnStart
    {
        get => _store.Settings.ResumePlaybackOnStart;
        set
        {
            _store.Settings.ResumePlaybackOnStart = value;
            _store.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>The mini player, hidden at a screen edge, slides out briefly when the song changes.</summary>
    public bool MiniPeekOnSongChange
    {
        get => _store.Settings.MiniPeekOnSongChange;
        set
        {
            _store.Settings.MiniPeekOnSongChange = value;
            _store.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>Closing the window keeps playing from the tray (settings, on the account page).</summary>
    public bool CloseToTray
    {
        get => _store.Settings.CloseToTray;
        set
        {
            _store.Settings.CloseToTray = value;
            _store.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>Raised when the user asks for the compact always-on-top player.</summary>
    public event Action? MiniPlayerRequested;

    public MainViewModel(InnerTubeClient api, SettingsStore store, PlaybackService playback)
    {
        _api = api;
        _store = store;
        Updates = new UpdateService(store);
        Playback = playback;
        Download = new DownloadService(store, playback, api);
        Home = new HomeViewModel(api, playback, OpenPlaylist, () => Navigate(AppPage.NowPlaying));
        Search = new SearchViewModel(api, playback, store, query =>
        {
            SearchText = query;
            SubmitSearch();
        }, item => OpenPlaylist(item.ToPlaylist()));
        Views.ArtistLinks.OpenArtist = OpenArtist;
        Views.ArtistLinks.OpenAlbum = (id, title, art) => OpenPlaylist(new PlaylistInfo(id, title ?? "Album", "Album", art));
        Local = new LocalLibrary(store.Directory);
        Cache = new LibraryCache(store.Directory);
        Library = new LibraryViewModel(api, Local, Cache, OpenPlaylist);
        Queue = new QueueViewModel(playback);
        Actions = new LibraryActions(api, playback, Local);
        Local.Changed += () =>
        {
            foreach (var page in _history.Select(h => h.Page).OfType<PlaylistViewModel>().Distinct())
                page.ReloadLocal();
        };
        Actions.AddToPlaylistRequested = ShowAddToPlaylist;
        Actions.OpenPlayerRequested = () =>
        {
            RevealRequested?.Invoke();
            if (CurrentPageKind != AppPage.NowPlaying) Navigate(AppPage.NowPlaying);
        };
        Actions.LikeChanged += (track, liked) =>
        {
            foreach (var page in _history.Select(h => h.Page).OfType<PlaylistViewModel>().Distinct())
                page.OnLikeChanged(track, liked);
        };
        Actions.RemovedFromPlaylist += (playlistId, track) =>
        {
            foreach (var page in _history.Select(h => h.Page).OfType<PlaylistViewModel>().Distinct())
                page.OnRemovedFromPlaylist(playlistId, track);
        };
        Actions.RemoveFailed += (playlistId, track) =>
        {
            foreach (var page in _history.Select(h => h.Page).OfType<PlaylistViewModel>().Distinct())
                page.OnRemoveFailed(playlistId, track);
        };
        Login = new LoginViewModel(api, store, playback, OnLoggedInChanged);
        Login.TryRestore();

        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            Search.SearchCommand.Execute(null);
        };

        Connectivity.Instance.Reconnected += ReloadAfterReconnect;

        Navigate(AppPage.Home);
        _ = Library.EnsureLoadedAsync();
        _ = Login.LoadAccountAsync();
        _ = Actions.LoadLikesAsync();

        // Addons saved before manifests carried quality/downloads details get their manifest refreshed once, quietly.
        if (Addons.Items.Any(a => a.NeedsRefresh))
        {
            System.Windows.Application.Current?.Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await Playback.Addons.RefreshAsync(markErrors: false);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or HttpRequestException or TaskCanceledException)
                {
                }
            });
        }
    }

    /// <summary>Back online: load again whatever failed while the connection was down.</summary>
    private void ReloadAfterReconnect()
    {
        if (Home.Error is not null || Home.Sections.Count == 0) Home.RefreshCommand.Execute(null);
        if (IsLoggedIn && !Library.IsLive) Library.RefreshCommand.Execute(null);
        if (IsLoggedIn && Login.Account is null) _ = Login.LoadAccountAsync();
        if (IsLoggedIn) _ = Actions.LoadLikesAsync();
        switch (CurrentPage)
        {
            case PlaylistViewModel { Error: not null } or PlaylistViewModel { Tag: "Cached" } when IsLoggedIn:
                _ = ((PlaylistViewModel)CurrentPage!).LoadAsync();
                break;
            case PlaylistViewModel { Error: not null } playlist:
                _ = playlist.LoadAsync();
                break;
            case ArtistViewModel { Error: not null } artist:
                _ = artist.LoadAsync();
                break;
            case SearchViewModel { Error: not null } search:
                search.SearchCommand.Execute(null);
                break;
        }
    }

    // ---- navigation -------------------------------------------------------------------------

    [RelayCommand]
    private void Navigate(AppPage page)
    {
        object target = page switch
        {
            AppPage.Home => Home,
            AppPage.Search => Search,
            AppPage.Account => Login,
            AppPage.NowPlaying => Queue,
            _ => CurrentPage!,
        };
        Push(page, target);
        if (page == AppPage.Home) _ = Home.EnsureLoadedAsync();
    }

    /// <summary>Shows the Account page and starts the browser sign-in straight away.</summary>
    [RelayCommand]
    private void SignIn()
    {
        Navigate(AppPage.Account);
        if (!Login.IsLoggedIn && !Login.IsWaitingForBrowser) Login.SignInWithBrowserCommand.Execute(null);
    }

    /// <summary>Sidebar "Search": go to the search page and put the cursor in the box.</summary>
    [RelayCommand]
    private void GoToSearch()
    {
        Navigate(AppPage.Search);
        FocusSearchRequested?.Invoke();
    }

    public event Action? FocusSearchRequested;

    /// <summary>A playlist page view model not shown in this window (the mini player's library tab uses it).</summary>
    public PlaylistViewModel CreatePlaylistPage(PlaylistInfo info) => new(_api, Playback, info, Local, Cache);

    public void OpenPlaylist(PlaylistInfo info)
    {
        // Artist cards (home feed, "Fans might also like", search) carry a channel id: open the artist page.
        if (info.BrowseId.StartsWith("UC"))
        {
            OpenArtist(info.BrowseId, info.Title);
            return;
        }
        var vm = CreatePlaylistPage(info);
        Push(AppPage.Playlist, vm);
        _ = vm.LoadAsync();
    }

    /// <summary>The artist's page (from a clicked artist name, an artist card or the search top result).</summary>
    public void OpenArtist(string browseId, string? name)
    {
        RevealRequested?.Invoke(); // clicked in the mini player: bring the full window up to show the page
        if (CurrentPage is ArtistViewModel open && open.BrowseId == browseId) return;
        var vm = new ArtistViewModel(_api, Playback, browseId, name, OpenPlaylist);
        Push(AppPage.Artist, vm);
        _ = vm.LoadAsync();
    }

    /// <summary>A page was opened from the mini player; the app shows the main window for it.</summary>
    public event Action? RevealRequested;

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void GoBack() => Show(--_historyIndex);

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    private void GoForward() => Show(++_historyIndex);

    private void Push(AppPage kind, object page)
    {
        if (_historyIndex >= 0 && ReferenceEquals(_history[_historyIndex].Page, page)) return;
        _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
        _history.Add((kind, page));
        if (_history.Count > 30) _history.RemoveAt(0); // keep a few pages; old playlist VMs get collected
        Show(_history.Count - 1);
    }

    private void Show(int index)
    {
        _historyIndex = index;
        var (kind, page) = _history[index];
        CurrentPageKind = kind;
        CurrentPage = page;
        CurrentPlaylistId = (page as PlaylistViewModel)?.Info.BrowseId;
        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
    }

    partial void OnSearchTextChanged(string value)
    {
        Search.Query = value;
        _searchDebounce.Stop();
        if (string.IsNullOrWhiteSpace(value)) return;
        if (CurrentPageKind != AppPage.Search) Navigate(AppPage.Search);
        _searchDebounce.Start();
    }

    /// <summary>Enter in the search box: search immediately.</summary>
    [RelayCommand]
    private void SubmitSearch()
    {
        _searchDebounce.Stop();
        Navigate(AppPage.Search);
        Search.SearchCommand.Execute(null);
        Search.RememberQuery();
    }

    [RelayCommand]
    private void ToggleNowPlaying()
    {
        if (CurrentPageKind == AppPage.NowPlaying && CanGoBack) GoBack();
        else Navigate(AppPage.NowPlaying);
    }

    /// <summary>
    /// The logo / app name: toggles Now Playing while something is playing (opens it, or goes back to where you were);
    /// with nothing playing it goes Home.
    /// </summary>
    [RelayCommand]
    private void LogoClick()
    {
        if (CurrentPageKind == AppPage.NowPlaying && CanGoBack) GoBack();
        else if (Playback.NowPlaying is not null) Navigate(AppPage.NowPlaying);
        else if (CurrentPageKind != AppPage.Home) Navigate(AppPage.Home);
    }

    [RelayCommand] private void ToggleQueue() => IsQueueOpen = !IsQueueOpen;
    [RelayCommand] private void ShowMiniPlayer() => MiniPlayerRequested?.Invoke();

    private void OnLoggedInChanged()
    {
        Library.Reset();
        Home.Reset();
        Dialog = null;
        OnPropertyChanged(nameof(IsLoggedIn));
        _ = Library.EnsureLoadedAsync();
        _ = Login.LoadAccountAsync();
        _ = Actions.LoadLikesAsync();
        if (_api.IsLoggedIn) Navigate(AppPage.Home);
    }

    // ---- playlists & dialogs ----------------------------------------------------------------

    /// <summary>Settings: forget the saved copy of the YouTube library (local playlists stay).</summary>
    [RelayCommand]
    private void ClearCache()
    {
        Cache.Clear();
        Playback.ShowStatus("Cached library cleared");
    }

    [RelayCommand]
    private void CloseDialog() => Dialog = null;

    [RelayCommand]
    private void CreatePlaylist() => ShowCreatePlaylist(null);

    private void ShowCreatePlaylist(Track? firstSong) =>
        Dialog = new CreatePlaylistDialog(_api, Local, firstSong, () => Dialog = null, (id, title, isLocal) =>
            OnPlaylistCreated(id, title, isLocal, firstSong?.ThumbnailUrl,
                firstSong is null ? $"Created {title}" : $"Created {title} with \"{firstSong.Title}\""));

    /// <summary>The playlist dialog starting with a whole list of songs (an imported file, or a local playlist to upload).</summary>
    private void ShowPlaylistDialog(PlaylistDialogMode mode, IReadOnlyList<Track> songs, string title, string description) =>
        Dialog = new CreatePlaylistDialog(_api, Local, null, () => Dialog = null, (id, created, isLocal) =>
            OnPlaylistCreated(id, created, isLocal, songs.FirstOrDefault()?.ThumbnailUrl,
                (mode == PlaylistDialogMode.Upload ? $"Uploaded {created} to YouTube Music" : $"Imported {created}")
                + $" ({SongCount(songs.Count)})"),
            mode, songs, title, description);

    private void OnPlaylistCreated(string id, string title, bool isLocal, string? art, string message)
    {
        Playback.ShowStatus(message);
        if (isLocal)
        {
            // Your Library lists it already (LocalLibrary.Changed).
            OpenPlaylist(Library.Playlists.FirstOrDefault(p => p.BrowseId == id)
                         ?? new PlaylistInfo(id, title, "Playlist", art) { Source = PlaylistSource.Local });
            return;
        }
        var info = new PlaylistInfo("VL" + id, title, "Playlist", art) { IsOwned = true };
        // YouTube takes a moment to list a new playlist, so show it in the sidebar right away.
        Library.AddRemote(info);
        OpenPlaylist(info);
    }

    private static string SongCount(int count) => count == 1 ? "1 song" : $"{count} songs";

    // ---- Copy / export / import playlists ------------------------------------------------------

    private bool _isTransferring;

    private static PlaylistInfo? InfoOf(object? parameter) => parameter switch
    {
        PlaylistViewModel page => page.Info,
        PlaylistInfo p => p,
        _ => null,
    };

    /// <summary>Every song of a playlist: a local one from this PC, a YouTube one from YouTube (the saved copy when offline).</summary>
    private async Task<IReadOnlyList<Track>> LoadAllSongsAsync(PlaylistInfo info)
    {
        if (LocalLibrary.IsLocalId(info.BrowseId)) return Local.TracksOf(info.BrowseId);
        try
        {
            var tracks = await _api.GetAllPlaylistTracksAsync(info.BrowseId);
            // Album rows carry no art or album name of their own.
            return info.KindLabel != "Album" ? tracks
                : tracks.Select(t => t with { ThumbnailUrl = t.ThumbnailUrl ?? info.ThumbnailUrl, Album = t.Album ?? info.Title }).ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && Cache.TracksOf(info.BrowseId) is not null)
        {
            return Cache.TracksOf(info.BrowseId)!;
        }
    }

    /// <summary>Runs a copy / export with a status message, one at a time; failures end up in the status bar.</summary>
    private async Task TransferAsync(string busyMessage, Func<Task> work)
    {
        if (_isTransferring) return;
        _isTransferring = true;
        Playback.ShowStatus(busyMessage);
        try
        {
            await work();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            Playback.ShowStatus(ex is TaskCanceledException ? "Request timed out." : ex.Message);
        }
        finally
        {
            _isTransferring = false;
        }
    }

    /// <summary>Saves a playlist's songs to a .json file. Parameter: a PlaylistInfo (sidebar) or PlaylistViewModel (page).</summary>
    [RelayCommand]
    private async Task ExportPlaylistAsync(object? parameter)
    {
        if (InfoOf(parameter) is not { } info) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export playlist",
            FileName = PlaylistFile.FileNameFor(info.Title),
            DefaultExt = ".json",
            Filter = "Playlist (*.json)|*.json",
        };
        if (dlg.ShowDialog() != true) return;
        await TransferAsync($"Exporting {info.Title}…", async () =>
        {
            var songs = await LoadAllSongsAsync(info);
            PlaylistFile.Write(dlg.FileName, info.Title, Local.Find(info.BrowseId)?.Description ?? "", songs);
            Playback.ShowStatus($"Exported {info.Title} ({SongCount(songs.Count)})");
        });
    }

    /// <summary>Copies a YouTube playlist (or album) to a new playlist on this PC.</summary>
    [RelayCommand]
    private async Task CopyToLocalAsync(object? parameter)
    {
        if (InfoOf(parameter) is not { } info || LocalLibrary.IsLocalId(info.BrowseId)) return;
        await TransferAsync($"Copying {info.Title} to this PC…", async () =>
        {
            var songs = await LoadAllSongsAsync(info);
            var copy = Local.Create(Local.UniqueTitle(info.Title), "", songs);
            Playback.ShowStatus($"Copied {info.Title} to this PC ({SongCount(copy.Tracks.Count)})");
            OpenPlaylist(Library.Playlists.FirstOrDefault(p => p.BrowseId == copy.Id)
                         ?? new PlaylistInfo(copy.Id, copy.Title, "Playlist", copy.Tracks.FirstOrDefault()?.ThumbnailUrl) { Source = PlaylistSource.Local });
        });
    }

    /// <summary>Downloads every song of an album or playlist, lossless first and OPUS as fallback.</summary>
    [RelayCommand]
    private async Task DownloadPlaylistAsync(object? parameter)
    {
        if (InfoOf(parameter) is not { } info) return;
        if (Download.IsBulkDownloadRunning)
        {
            Playback.ShowStatus("An album download is already running");
            return;
        }
        if (!Download.EnsureFolderConfigured()) return;
        Playback.ShowStatus($"Loading songs from {info.Title}…");
        IReadOnlyList<Track> songs;
        try
        {
            songs = await LoadAllSongsAsync(info);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            Playback.ShowStatus(ex is TaskCanceledException ? "Request timed out." : ex.Message);
            return;
        }
        if (songs.Count == 0)
        {
            Playback.ShowStatus($"Nothing to download in \"{info.Title}\"");
            return;
        }
        await Download.DownloadCollectionAsync(info.Title, songs);
    }

    /// <summary>Makes a YouTube Music playlist from a local one (asks for the title and privacy first).</summary>
    [RelayCommand]
    private void UploadToYouTube(object? parameter)
    {
        if (InfoOf(parameter) is not { } info || !LocalLibrary.IsLocalId(info.BrowseId) || !IsLoggedIn) return;
        ShowPlaylistDialog(PlaylistDialogMode.Upload, Local.TracksOf(info.BrowseId).ToList(), info.Title,
            Local.Find(info.BrowseId)?.Description ?? "");
    }

    /// <summary>Reads an exported .json playlist, then asks where to put it (this PC or YouTube Music).</summary>
    [RelayCommand]
    private void ImportPlaylist()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Import playlist", Filter = "Playlist (*.json)|*.json" };
        if (dlg.ShowDialog() != true) return;
        PlaylistFile file;
        try
        {
            file = PlaylistFile.Read(dlg.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Playback.ShowStatus(ex.Message);
            return;
        }
        ShowPlaylistDialog(PlaylistDialogMode.Import, file.Tracks, file.Title, file.Description);
    }

    private void ShowAddToPlaylist(Track track)
    {
        var dialog = new AddToPlaylistDialog(_api, Local, track, () => Dialog = null, ShowCreatePlaylist, (message, playlist, wasAdded) =>
        {
            Playback.ShowStatus(message);
            if (!wasAdded || playlist.IsLocal) return; // local pages and the library update from LocalLibrary.Changed
            // An open page of that playlist is now stale, and so is its library entry (art, song count).
            foreach (var page in _history.Select(h => h.Page).OfType<PlaylistViewModel>().Distinct())
                if (page.Info.PlaylistId == playlist.PlaylistId) _ = page.LoadAsync();
            Library.OnSongAdded(playlist.PlaylistId, track);
        });
        Dialog = dialog;
        _ = dialog.LoadAsync();
    }

    /// <summary>
    /// Deletes one of the user's playlists (after confirming), or for a saved playlist someone else
    /// owns, removes it from the library. Parameter: a PlaylistInfo (sidebar) or PlaylistViewModel (page).
    /// </summary>
    [RelayCommand]
    private void DeletePlaylist(object? parameter)
    {
        var (info, owned) = parameter switch
        {
            PlaylistViewModel page => (page.Info, page.IsEditable || page.Info.IsOwned),
            PlaylistInfo p => (p, p.IsOwned),
            _ => (null, false),
        };
        if (info is null || info.IsBuiltIn || info.Source == PlaylistSource.Cached) return;

        if (LocalLibrary.IsLocalId(info.BrowseId))
        {
            Dialog = new ConfirmDialog("Delete playlist?",
                $"\"{info.Title}\" will be deleted from this PC. This can't be undone.",
                "Delete", () =>
                {
                    Local.Delete(info.BrowseId);
                    AfterPlaylistRemoved(info, $"Deleted {info.Title}");
                    return Task.CompletedTask;
                }, () => Dialog = null);
            return;
        }

        Dialog = owned
            ? new ConfirmDialog("Delete playlist?",
                $"\"{info.Title}\" will be deleted from YouTube Music for good. This can't be undone.",
                "Delete", async () =>
                {
                    await _api.DeletePlaylistAsync(info.PlaylistId);
                    AfterPlaylistRemoved(info, $"Deleted {info.Title}");
                }, () => Dialog = null)
            : new ConfirmDialog("Remove from your library?",
                $"\"{info.Title}\" will no longer show in Your Library. You can save it again later.",
                "Remove", async () =>
                {
                    await _api.SetPlaylistSavedAsync(info.PlaylistId, saved: false);
                    AfterPlaylistRemoved(info, $"Removed {info.Title} from your library");
                }, () => Dialog = null);
    }

    private void AfterPlaylistRemoved(PlaylistInfo info, string message)
    {
        Playback.ShowStatus(message);
        Library.RemoveRemote(info.BrowseId);
        // Drop the deleted playlist's pages from history so Back can't return to them.
        for (int i = _history.Count - 1; i >= 0; i--)
        {
            if (_history[i].Page is PlaylistViewModel p && p.Info.BrowseId == info.BrowseId)
            {
                _history.RemoveAt(i);
                if (i <= _historyIndex) _historyIndex--;
            }
        }
        if (_history.Count == 0 || _historyIndex < 0) Navigate(AppPage.Home);
        else Show(Math.Min(_historyIndex, _history.Count - 1));
    }

    // ---- transport --------------------------------------------------------------------------

    [RelayCommand] private void PlayPause() => Playback.TogglePause();
    [RelayCommand] private void Next() => Playback.Next();
    [RelayCommand] private void Previous() => Playback.Previous();
    [RelayCommand] private void ToggleShuffle() => Playback.Queue.Shuffle = !Playback.Queue.Shuffle;
    [RelayCommand] private void CycleRepeat() => Playback.Queue.CycleRepeat();
}
