<p align="center">
  <img src="assets/logo-animated.svg" alt="YouTube Music Native logo" width="128">
</p>

# YouTube Music Native

A fast, lightweight **native** YouTube Music player for Windows. It doesn't embed a browser and doesn't wrap Electron. The UI is
plain WPF, song data comes straight from YouTube Music's own API, and playback is audio-only through
[libmpv](https://mpv.io) + [yt-dlp](https://github.com/yt-dlp/yt-dlp). A browser tab with YouTube Music open
easily takes 500 MB–1 GB of RAM. This app plays the same music in a fraction of that.

![Home](docs/screenshots/home.png)

| Playlist (hover a cover to play, click the playing one to pause) | Now Playing |
| --- | --- |
| ![Playlist](docs/screenshots/playlist.png) | ![Now Playing](docs/screenshots/now-playing.png) |

| Search | Mini player with its Up next / Search / Library drawer |
| --- | --- |
| ![Search](docs/screenshots/search.png) | ![Mini player](docs/screenshots/mini-player.png) |

| Settings: pick *Less memory*, *Standard* or *Smooth* |
| --- |
| ![Settings](docs/screenshots/settings.png) |

## Install

Download **`YouTubeMusicNative-<version>-setup.exe`** from the
[latest release](https://github.com/mybugga/youtube-music-native/releases/latest) and run it.

- The first page asks who it's for:
  - **Only for me** (the default, no admin prompt) installs into `%LocalAppData%\Programs\YouTubeMusicNative`.
  - **All users** installs into `Program Files` for everyone on the PC. It asks for admin rights, and so do its
    updates.
- Either way it adds a Start menu entry (and optionally a desktop icon), and can be uninstalled from
  *Settings → Apps*. Settings and sign-in stay separate for each Windows user.
- Nothing else is needed: the .NET runtime, libmpv, yt-dlp and Deno are all included.
- **Updates itself.** The app checks GitHub for new releases every few hours, downloads them in the
  background and installs them quietly the next time it closes or starts. When one is ready, an
  **Update** button also shows up in the title bar to install it right away. Both behaviours can be turned
  off under *Account & settings*. The bundled yt-dlp is kept current too.
- If you'd rather not install anything, there is also a portable `.zip` on each release. The portable copy doesn't
  update itself.

> If your firewall only allows listed programs, allow `YouTubeMusicNative.exe`, `yt-dlp.exe` and
> `deno.exe` in the install folder.

## Features

- **Home** feed (personalised when signed in), live search as you type, recent searches
- Playlist and album pages with an art-tinted header, Play and Shuffle. Hover a song's cover to play it. On
  the current song, the same button pauses and resumes.
- **Artist pages** like YouTube Music's: banner, Shuffle and Mix, top songs, albums, singles and related artists.
  Artist and album names are links everywhere, and searching an artist shows a top-result card.
- **Now Playing** view: big art (click it to play / pause), up-next list, background tinted from the album art
  (click the player bar)
- Right-click any song (rows, cards, the queue, the player) to play next, add to queue or a playlist, start a radio,
  copy the link, or open it in the big player
- Queue with autoplay radio, shuffle, and repeat off / all / one
- **Move playlists around**: copy a YouTube Music playlist or album to this PC, upload a local playlist to your
  YouTube Music account, or export any playlist to a `.json` file and import it again (on this PC or to YouTube)
- **Mini player**: compact, always on top, with play / pause on the cover plus shuffle and repeat. It has a drawer
  for Up next, Search and Library that hides itself when you move away, and keeps the playing song at the top of
  Up next. Drag it to a screen edge and it tucks away to a small cover tab: click the tab to play / pause, drag it
  to bring the player back out.
- **Performance** setting with three choices:
  - *Less memory* draws with the processor and saves about 40 MB.
  - *Standard* draws with the graphics card.
  - *Smooth* (the default) adds eased scrolling, sliding pages and dialogs, fading highlights, a gliding progress bar and smoother
    mini player motion, at your screen's refresh rate.
- Your library: like songs, create and delete playlists, add songs to playlists and remove them
- **No account needed**: signed out, likes and playlists are kept on this PC (tagged *Local*). Signed in, when you
  create a playlist you choose YouTube Music or this PC.
- Your YouTube playlists are cached, so after signing out (or while YouTube can't be reached) they stay listed and
  playable, tagged *Cached*. **Settings → Clear cache** removes them.
- **Lossless addons**: paste the https:// address of a BitChord / ReChord style addon (one serving a
  `manifest.json`) under *Account & settings → Lossless addons*. Songs still default to **OPUS** from YouTube and
  are upgraded to **FLAC** automatically when the addon has a match; a badge in the player shows what is actually
  playing (OPUS or FLAC with bit depth / sample rate).
- Picks up where you left off: the last queue, song and position come back on launch
- Media keys and the Windows media overlay, tray icon, close to tray
- Shortcuts: `Space` play/pause, `Ctrl+←/→` previous/next, `Ctrl+F` search, `Ctrl+L` queue, `Alt+←` back,
  `Esc` closes Now Playing

### Signing in

Click the settings (gear) button in the title bar and pick a way to sign in:

- **Sign in with your browser** (Firefox, LibreWolf, Waterfox, Floorp, Zen). Google sign-in opens there, and the app
  picks up the session by itself as soon as you're signed in. It refreshes the session on every start.
- **Sign in with Google**: a small sign-in window, for Chrome or Edge users (those browsers encrypt their cookies).
- **Paste a cookie or import cookies.txt**, for advanced users.

Cookies are stored encrypted (DPAPI, your Windows account only) in `%LocalAppData%\YouTubeMusicNative`.

### Lossless addons

Songs default to **OPUS** from YouTube. You don't pick a quality: add an addon once (*Account & settings →
Lossless addons*) and the app asks it for every song, upgrading playback to lossless **FLAC** automatically when
it has a match, and falling back to OPUS when it doesn't. The addon's own manifest decides the quality (for
example `quality=lossless`), so the addon does the work.

**Adding an addon** requires an `https://` URL (a bare host like `example.com` becomes `https://example.com`;
`http://` is upgraded, and a pasted `…/manifest.json` is trimmed back to its folder). Adding only succeeds when
the URL answers `GET <base>/manifest.json` with an id, a name, `search` and `stream` in `resources` — the same
addon protocol as BitChord / ReChord, for example a
[lossless-extension](https://github.com/EchoMusicApp/lossless-extension) deployment:

```json
{
  "id": "com.echomusic.lossless",
  "name": "Lossless",
  "version": "1.0.0",
  "resources": ["search", "stream"],
  "allowDownloads": 0,
  "settings": [
    {
      "key": "quality",
      "type": "select",
      "default": "lossless",
      "options": [
        { "label": "Lossless", "value": "lossless" },
        { "label": "High", "value": "high" },
        { "label": "Low", "value": "low" }
      ]
    }
  ]
}
```

How the app resolves a song:

1. `GET <base>/search?q=<title artist>&<manifest settings defaults>` → picks the best title / artist / duration
   match from `tracks`.
2. `GET <base>/stream/<id>?<manifest settings defaults>` (or a track's `streamURL`) → plays the returned `url`
   directly with mpv, skipping yt-dlp.
3. Any failure or no match falls back to OPUS from YouTube without interrupting playback.

The manifest's `settings` defaults (e.g. `quality=lossless`) are sent as query parameters on both requests, so
the addon chooses the lossless tier/quality itself. Multiple addons can be added, switched on/off or removed;
enabled ones are tried in order. Their base URLs and last manifests are saved, and the Reload button re-reads
`manifest.json` for each one. Each addon row shows the name with the lossless depth it advertises (e.g.
*Lossless (FLAC up to 24-bit)*, from the manifest quality labels), **Allow Downloads** / **No Downloads** from
`allowDownloads`, and its base URL.

In the player, the badge next to the song (bottom bar, mini player and Now Playing view) shows what is really
playing: a neutral **OPUS** pill (default from YouTube, or when no addon matched) or a green **FLAC 16-bit ·
44.1 kHz** / gold **FLAC 24-bit · 96 kHz** pill. Hover it to see the addon that supplied the stream.

## Keeping it light

- Audio only (`video=no`), with a small mpv demuxer cache (3 MiB ahead, 1 MiB behind)
- *Performance → Less memory* draws with the processor, which skips the graphics driver's ~40 MB per-process cost
- Thumbnails are fetched and decoded at display size, in a bounded cache
- Virtualized lists, and a workstation non-concurrent GC
- Minimizing, closing to the tray or switching to the mini player releases memory: the main UI tree is dropped
  (tray / mini player), the heap is compacted and the working set is trimmed

## Building from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
.\scripts\fetch-deps.ps1                      # libmpv-2.dll, yt-dlp.exe and deno.exe into src/YouTubeMusicNative/deps
dotnet run --project src/YouTubeMusicNative
```

Playback problems? `%LocalAppData%\YouTubeMusicNative\mpv.log` has the mpv and yt-dlp messages from the current session.

## Releasing

Push a version tag and GitHub Actions does the rest:

```powershell
git tag v1.2.0
git push origin v1.2.0
```

[`release.yml`](.github/workflows/release.yml) builds a self-contained publish, the
[Inno Setup](https://jrsoftware.org/isinfo.php) installer ([`installer/`](installer/YouTubeMusicNative.iss)) and the
portable zip. It then publishes them as a GitHub release, and installed copies pick that release up automatically.
To build the same thing locally (with Inno Setup 6 installed), run `.\scripts\build-release.ps1 -Version 1.2.0`.
The output goes to `dist\`.

## Disclaimer

This is an unofficial client. It is not affiliated with, endorsed by, or sponsored by YouTube or Google.
"YouTube" and "YouTube Music" are trademarks of Google LLC. Use it in line with YouTube's Terms of Service.
