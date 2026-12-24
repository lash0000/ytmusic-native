# Official download button support (single song + whole album/playlist)

## Goal

Let users download songs from the app with one click, always preferring lossless audio and falling back to YouTube OPUS only when a lossless download is unavailable. Users can download the current song from the player bars/menus, a single track from track menus, or an entire album/playlist from the album/playlist "…" menu. No Flacora/.fext integration is required.

## Decisions already made

- Lossless source: the existing configured lossless addons (`AddonService`), using the same matcher and stream resolution as playback. Respect manifest `allowDownloads`; addons with `AllowDownloads == false` are skipped for downloads.
- OPUS fallback: bundled `yt-dlp` (same cookies/JS runtime setup as playback), preferring `bestaudio[acodec=opus]`.
- Download location: one user-selected folder (any drive, including drive roots); no default path is pre-filled.
- File output: flat folder, `Artist - Title.ext`, sanitized; collisions get ` (2)`, ` (3)`, etc. This also applies to album/playlist downloads (no per-album subfolders).
  - Lossless extension follows the addon stream format (`.flac`, `.alac`/`.m4a`, `.wav`).
  - OPUS fallback saves YouTube's Opus `.webm` container (app has no ffmpeg to remux).
- Button placement: bottom Now Playing bar, Mini Player, full Now Playing screen, track context menus, and the album/playlist "…" more menu (plus sidebar playlist context menu for consistency).

## Implementation plan

1. **Settings: Downloads row**
   - Add `string? DownloadsFolder { get; set; }` to `AppSettings` in `src/YouTubeMusicNative/Services/SettingsStore.cs` and persist through `_store.Save()`.
   - In `src/YouTubeMusicNative/Views/LoginView.xaml`, add a new elevated settings card/row **immediately after the Audio fidelity card and before the "Keep playing in the tray when closed" row** (as marked in Image 1):
     - Title: `Downloads`.
     - Unset state: subtitle `No folder selected — choose where downloaded songs are saved.` with a `Choose folder` button. Do not prefill a default folder.
     - Set state: subtitle shows the chosen path (trimmed/ellipsis, tooltip full path) with `Change` and an optional folder icon to open it in Explorer.
   - Add folder-selection command(s) on `DownloadService`/`MainViewModel` using WPF `Microsoft.Win32.OpenFolderDialog`:
     - Allow any existing folder/drive root. On cancel, leave the current setting unchanged.
     - Validate the chosen folder exists; persist it. If writing there later fails (e.g. `C:\` root permissions), show a clear status error and let the user pick another folder.
     - If a download is requested while no folder is set, open the folder picker first and continue only if the user selects one.

2. **Download service (single-track core)**
   - Add `DownloadService` under `src/YouTubeMusicNative/Services/` (observable; created/owned by `MainViewModel`, exposed as `Download` plus a static `Instance` like `LibraryActions` for context-menu bindings).
   - Constructor dependencies: `SettingsStore`, `PlaybackService` (for `ShowStatus` and `Addons`). Share the JS-runtime/cookies lookup currently private in `PlaybackService` (`FindJsRuntime`, ytdl cookies path) via a small shared helper or internal static method; reuse `UpdateService.YtdlpPath(store)`.
   - Commands accept `object? item` and convert `Track` or song `MediaItem` to `Track` (same pattern as `LibraryActions.AsTrack`).
   - Guard duplicate downloads per `VideoId`; track in-progress state so buttons/menus can disable or show an active state and status messages can report progress.
   - Cancel active downloads / delete temp files on app exit (`IDisposable`, owned by `MainViewModel` or `PlaybackService` cleanup path).

3. **Lossless attempt first**
   - Add a download-specific addon resolution path in `AddonService` that filters enabled addons to `AllowDownloads == true` (e.g. optional parameter/overload of `ResolveAsync`; do not change playback behavior).
   - Resolve with the existing matcher (confident match only, no wrong-song regression) under a bounded timeout (~14s like playback).
   - Accept only a lossless stream:
     - Use `AudioFidelity.NormalizeCodec(result.Format)` and require `Lossless`; handle `FLAC`, `ALAC`, `PCM/WAV`.
     - If format metadata is unknown, inspect the first bytes of the downloaded temp file for lossless signatures where possible (`fLaC`, `RIFF....WAVE`); if still not proven lossless or if the addon returned a lossy format, discard and go to OPUS fallback.
   - Download bytes with an `HttpClient` (redirects on, connect timeout, streaming `ResponseHeadersRead`):
     - Apply headers from `AddonStreamResult.Headers` to the request.
     - Reject non-success statuses and obvious error bodies (`application/json`, `text/html`).
     - Write to a unique `.part`/temp file in the destination folder (so final move is on the same volume), report throttled progress bytes/length to `Playback.ShowStatus`, then move to the final sanitized collision-free filename.
     - On any failure, delete the temp file, log via `AppLog`, and continue to OPUS fallback.

4. **OPUS fallback**
   - Run `yt-dlp.exe` from `UpdateService.YtdlpPath(store)` with `ProcessStartInfo.ArgumentList` and redirected stdout/stderr, working in a temp file/subfolder in the destination:
     - `--no-playlist`, `--newline`, no color.
     - `-f "bestaudio[acodec=opus]/bestaudio/best"`.
     - `-o` temp template using the sanitized `Artist - Title.%(ext)s`.
     - `--cookies <YtdlCookiesPath>` when the file exists.
     - `--js-runtimes <runtime>` when a runtime is found (same `deno:<path>` / `node` value used for mpv).
     - Optional progress template mapping percentage to status messages.
   - Parse exit code; locate the downloaded audio file in temp; verify it exists and is non-empty; move to final destination using the same collision-safe naming; extension from the actual downloaded file (expected `.webm` with Opus).
   - Report clear status on success (`Saved "Artist - Title.flac" (lossless)` / `Saved "Artist - Title.webm" (OPUS)`) and on failure with the useful yt-dlp error, logging details.

5. **Naming helper (pure + testable)**
   - Extract filename logic into an internal helper:
     - Build base name from `track.Artists` + `" - "` + `track.Title`; remove invalid Windows filename chars/control chars, collapse whitespace, trim trailing dots/spaces, limit length; fall back to `track.VideoId` if empty.
     - Append extension; choose ` (2)`, ` (3)` before extension while a file exists; do not overwrite existing downloads.
     - Serialize file placement with a small lock to avoid races between concurrent downloads with the same name.

6. **Single-song download buttons and menus**
   - Now Playing bar (`src/YouTubeMusicNative/Views/NowPlayingBar.xaml`): add download icon button (`&#xE896;`) next to the Like/heart button, bound to `Download.DownloadCommand` with `Playback.NowPlaying`; tooltip `Download song`. Show disabled/active state while that `VideoId` is downloading.
   - Mini Player (`src/YouTubeMusicNative/MiniPlayerWindow.xaml`): mirror the download button next to Like in the right controls row.
   - Full Now Playing view (`src/YouTubeMusicNative/Views/NowPlayingView.xaml`): add a matching download button near the track title/fidelity badge.
   - Context menus in `src/YouTubeMusicNative/App.xaml`: add `Download` item (`Tag="&#xE896;"`) to `TrackMenu`, `NowPlayingMenu`, inline `QueueRow` menu, and `SongCardMenu`, bound to `{x:Static svc:DownloadService.Instance}` with `CommandParameter="{Binding}"`. Works for rows/cards without playing them.

7. **Whole album / playlist download**
   - Album and playlist pages share the same `PlaylistView.xaml` "…" more menu (`src/YouTubeMusicNative/Views/PlaylistView.xaml:69-84`). Add a `Download album` / `Download playlist` menu item there (label based on `PlaylistViewModel.Info.KindLabel`; icon `&#xE896;`), passing the current page/`PlaylistInfo` the same way `CopyToLocalCommand` / `ExportPlaylistCommand` do.
   - Add the same `Download album` / `Download playlist` item to the sidebar playlist context menu in `src/YouTubeMusicNative/Views/LibraryPanel.xaml:102-137` so whole playlists/albums can be downloaded from the sidebar too.
   - Add a `DownloadPlaylistCommand` in `MainViewModel` (reuse `InfoOf(parameter)` and `LoadAllSongsAsync(info)` so all pages/tracks are loaded; albums get cover/album metadata; local/cached playlists work):
     1. Require/select the Downloads folder first (same no-default-folder flow); abort if canceled.
     2. If the album/playlist has no songs, show `Nothing to download in "<title>"`.
     3. Run one bulk download at a time (guard just like `_isTransferring`); if one is already running show a status message instead of starting another.
     4. Download songs **sequentially in album/playlist order** through the same single-track lossless-then-OPUS core:
        - Skip tracks already downloading (`VideoId` guard).
        - Per-track failures do not stop the album; log the failure and continue.
        - Update status per track: `Downloading "<album>" — 3/7: <title>…`, plus throttled per-file percentage; after each track briefly/continuously reflect totals.
        - End with a summary status: `Downloaded 7 of 7 songs to "<folder>" (5 lossless, 2 OPUS)` or `Downloaded 6 of 7 songs (1 failed)`.
     5. Keep the UI responsive while the album downloads; playback controls remain usable; existing duplicate/collision naming rules apply across the whole album (e.g. two tracks with the same title get ` (2)`).
   - Do not change the currently playing queue when downloading an album/playlist.

8. **Tests and validation**
   - Extend `tests/YouTubeMusicNative.Tests` with unit tests for:
     - Filename sanitization: invalid chars, trailing dots/spaces, long names, empty/whitespace title fallback to video id, `Artist - Title` format.
     - Collision naming: existing `.flac` -> ` (2).flac`, multiple collisions, different extensions, collision behavior across multiple tracks from the same album.
     - Lossless acceptance/extension mapping: FLAC/ALAC/WAV accepted, OPUS/MP3/AAC rejected as lossless and routed to fallback.
     - Addon download filter: disabled addons and `AllowDownloads == false` addons are skipped.
   - Run `dotnet build YouTubeMusicNative.sln -c Release` and `dotnet test tests\YouTubeMusicNative.Tests\YouTubeMusicNative.Tests.csproj`.
   - Manual checks:
     - Settings row appears between Audio fidelity and Keep playing in the tray; starts with no folder selected; choosing a non-C folder and a drive root works and persists after restart.
     - Clicking download with lossless addon enabled + allowDownloads gives a lossless file with correct extension and `Artist - Title` name; status shows lossless source.
     - With addon disabled/denied/no confident match or forced lossless failure, download falls back to OPUS `.webm` and reports OPUS.
     - Existing file is not overwritten; ` (2)` file is created.
     - Buttons in bar/mini/full player and all context menus start the right song's download without changing playback; duplicate clicks are ignored while active.
     - Album page `…` menu -> `Download album` downloads all songs in order with progress, falls back per song, continues after a simulated failure, and reports the summary; sidebar playlist menu works the same and does not change the playing queue.

## Out of scope

- Flacora/.fext provider binaries, resolvers, browser/ffmpeg helpers.
- ffmpeg remuxing of OPUS `.webm` to `.opus`.
- Download history/manager screen, per-download cancel UI, resumable downloads, or parallel album downloads.
