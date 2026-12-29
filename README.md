# SideHos

A Windows side panel that permanently reserves a strip on the right edge of a display for stacked video playback, plus a companion Firefox extension that hands videos from the current page over to the panel so the browser tab can be closed.

SideHos registers a real Windows **AppBar** with the shell. Maximized windows shrink to fit the remaining work area instead of overlapping the panel. Like ShowMo, closing or minimizing SideHos hides it in the notification area, releases the reserved space, and keeps favorites checking and recording in the background. Double-clicking the tray icon or launching SideHos again restores and focuses the panel; choose **Close app** from the tray menu to quit. The panel itself cannot be moved or resized.

```
+----------------------------------------------+---------------+
|  Other apps maximize in this work area       |   SideHos     |
|                                              |  +---------+  |
|                                              |  | video 1 |  |
|                                              |  +---------+  |
|                                              |  | video 2 |  |
|                                              |  +---------+  |
+----------------------------------------------+---------------+
```

## Features

- **Reserved desktop strip** – right edge of the primary display or any chosen display, width configurable from 260 to 960 DIP (clamped to leave at least 520 DIP for other windows when the display allows it).
- **Locked panel** – moving, resizing, minimizing, or hiding the window is blocked or immediately reverted.
- **Stream player and sidebar** – the main view keeps only the scrolling video list and an **Add a stream** input at the bottom. Video cards fill edge to edge with clipped corners (object-cover) and show hover controls: a top-left title that opens the stream page, a favorite heart and close button at the top right, mute at the bottom right, and Record / Stop for live HLS streams (recorded at the default quality through the favorites pipeline). Clicking a card body opens the borderless **Maximized view** that fills the desktop area next to the panel at the highest available quality; clicking another card switches the same maximized window.
- **Independent streaming** – SideHos fetches media itself through a local proxy, so the source tab can be closed. HLS master/variant playlists, HLS media playlists, and DASH manifests are rewritten so every child request continues through the proxy.
- **One stream per resolution** — for adaptive HLS the extension parses every `#EXT-X-STREAM-INF` variant, keeps the highest-bitrate variant for each resolution, and lists each resolution as its own playable stream with its dimensions and resolution in the title. Resolvers that expose per-quality playlists directly (Streamate encodings, Flirt4Free `hls` entries, FC2Live playlists) also return every resolution. Single-variant and media playlists stay one stream.
- **Right-click sending** – in Firefox, right-click a link and choose **Send link to SideHos**, or right-click a page or tab and choose **Send tab to SideHos**. The extension resolves the stream and adds it without opening the popup: direct media links are sent as-is, supported room links go through the site resolver, and other page links are scanned for embedded playlists or video sources. A notification reports the result.
- **Resolution matched to the sidebar** – when SideHos receives an HLS master playlist or DASH manifest, it picks the variant that fits the sidebar's video frame instead of the largest one: the smallest variant at or above the sidebar video height in physical pixels (higher bandwidth breaks ties), or the largest variant when all are smaller. For resolvers that return separate per-quality URLs, the extension uses the sidebar size reported by `GET /api/panel-size` to choose the same way. Explicit per-resolution items picked in the popup are honored.
- **Playlist-first livestream discovery** — for live streams the extension finds `.m3u8` playlists in page source/JSON and network traffic, verifies them with ShowMo-style `#EXTM3U` probes, parses master/media playlists, expands master variants into per-resolution streams, hides segment files behind those streams, and marks live streams with a **LIVE** badge.
- **ShowMo-style site resolvers** — on room pages for Chaturbate, Stripchat, Cam4, CamSoda, BongaCams, Dreamcam, Flirt4Free, MyFreeCams, Streamate, XloveCam, and FC2Live, the extension runs dedicated room resolvers ported from ShowMo to find the room's canonical HLS stream instead of offering page previews and cached playlist templates. A resolved room offers only that stream; an offline or private room shows a clear status message and hides unrelated preview candidates. If the resolver errors or cannot confirm the room (`not-found`/`unavailable`), the popup warns and falls back to streams detected on the page/network instead of hiding them. Stripchat's resolver also ignores stale SPA state from a previous room, can derive the model id from observed StripChat HLS traffic when the room page is blocked, queries each listing category once (limit 50, since the endpoint rejects 100 and ignores offsets), and canonicalises low-latency/variant CDN playlist URLs to the standard master. Health-check playlists such as `edge-hls.<host>/ping.m3u8` are filtered out instead of being offered as streams.
- **Stripchat MOUFLON segment takeover** — Stripchat media playlists carry non-standard `#EXT-X-MOUFLON` tags and encrypted segment URIs. The local proxy drops those tags, decrypts each `URI:`/`FILE:` token using the playlist's `PSCH` key (ported from ShowMo), and rewrites the real segment URLs through the proxy so LibVLC can play them without the browser.
- **Whole streams only** — HLS/DASH playlists and complete direct video files are what get listed and sent to SideHos. Segment/chunk traffic (`.ts`, `.m4s`, `seg-123.mp4`, `init.mp4`, small XHR/fetch media responses, and so on) is never presented as a video, even when no playlist was captured. If a page only exposes fragments, the popup says so instead of offering chunks.
- **Header and cookie takeover** – cookies, `Referer`, `Origin`, `User-Agent`, `Authorization`, and captured `X-*` headers from Firefox are replayed upstream. Sensitive headers are only sent to the original host, its subdomains, or its parent domain — never to an unrelated redirect host.
- **Honest limits** – DRM-protected streams (Widevine, PlayReady, FairPlay) and browser-only `blob:`/MediaSource streams are detected and explained instead of silently failing.
- **Favorites and settings sidebar (ported from ShowMo)** – one sidebar combines the window card (panel width and display controls), global recording settings (polling frequency, default quality, recording directory) and the favorite rooms list. Paste a public room URL for Chaturbate, Stripchat, Cam4, CamSoda, BongaCams, Flirt4Free, MyFreeCams, Streamate, XloveCam, Dreamcam, or FC2Live. SideHos checks favorites on the selected interval (2 minutes by default), shows a REC badge while recording, and records enabled rooms when they are online. Changing quality stops the active recording so the next check starts at the new height; removing a room or turning it off stops its recording. Output defaults to `~/Videos/SideHos`; the default quality is 720p.
- **ShowMo-style background running, focus, and tray icons** – SideHos starts in the tray, keeps polling and recording while hidden, releases the appbar strip when minimized or closed to the tray, and restores/focuses the panel when the tray icon is clicked or another launch signals the running instance (instead of showing a message box). Idle uses ShowMo's theme-aware tray dot; active recordings swap the tray, taskbar, and window icon to ShowMo's `Recording-1` … `Recording-9` / `Recording-9plus` icons.
- **FFmpeg remux** – recordings download HLS segments locally and remux to MP4 with `ffmpeg` (`SIDEHOS_FFMPEG`/`SHOWMO_FFMPEG` or `PATH`). If FFmpeg is missing, the favorites sheet offers **Install with WinGet** (`Gyan.FFmpeg`).
- **Single instance** – launching a second copy while SideHos is in the tray restores and focuses the running panel.
- **Pause on play** – optional behavior (on by default) that pauses the other videos when one starts. Turn it off to play several videos at once.
- **Manual URLs and drag-and-drop** – paste a direct video, HLS (`.m3u8`), or DASH (`.mpd`) URL directly in the panel, or drag a link anywhere onto the panel or the maximized view. Supported room links are resolved automatically; direct video, HLS, and DASH links are added as streams.

## Requirements

- Windows 10/11 x64
- [.NET 11 SDK](https://dotnet.microsoft.com/) with the Windows Desktop workload (`net11.0-windows`); the Windows App SDK and its build tools are restored from NuGet
- Firefox 142 or newer for the extension
- Optional: FFmpeg on `PATH` for automatic recording (the app can install it with WinGet, or set `SIDEHOS_FFMPEG` / `SHOWMO_FFMPEG` to `ffmpeg.exe`)
- Optional: Node.js / `npx` for extension linting and packaging

## Repository layout

```
SideHos.slnx                     Solution file
src/
  SideHos.Core/                  Models, settings, validation, stream proxy and manifest rewriters (no UI deps)
  SideHos.App/                   WinUI 3 panel, AppBar integration, LibVLC playback, local Kestrel bridge
extension/                       Manifest V3 Firefox extension (popup, context menus, sender.js, and site-resolvers.js ported from ShowMo)
tests/
  SideHos.Core.Tests/            xUnit tests for Core (validation, settings, proxy, rewriters, sessions)
  extension/                     Node test for extension playlist parsing, probing, pruning and whole-stream filtering
scripts/
  generate-icons.ps1             Regenerates app and extension icons from code
.vscode/
  tasks.json                     VS Code tasks to build the Windows app and the extension
```

## Build and run

```powershell
# Restore, build, and run the desktop app
dotnet build SideHos.slnx
dotnet run --project src\SideHos.App\SideHos.App.csproj

# Unit tests
dotnet test tests\SideHos.Core.Tests\SideHos.Core.Tests.csproj

# Release publish (framework-dependent, requires .NET 11 Desktop Runtime on the target machine)
dotnet publish src\SideHos.App\SideHos.App.csproj -c Release -r win-x64 --self-contained false -o publish\SideHos

# Or a self-contained publish (larger because it bundles the .NET runtime and LibVLC)
dotnet publish src\SideHos.App\SideHos.App.csproj -c Release -r win-x64 --self-contained true -o publish\SideHos-selfcontained
```

The published `SideHos.exe` includes LibVLC via the `VideoLAN.LibVLC.Windows` NuGet package; no separate VLC install is needed.

## Install the Firefox extension

The extension is unsigned, so load it as a temporary add-on for testing:

1. Open `about:debugging#/runtime/this-firefox` in Firefox.
2. Click **Load Temporary Add-on…** and pick `extension/manifest.json`.
3. When Firefox asks for permissions, allow access so the extension can inspect media requests and cookies for the video hosts. The SideHos icon appears in the toolbar.

Temporary add-ons are removed when Firefox closes. For a permanent local install, sign the extension yourself with [web-ext](https://extensionworkshop.com/documentation/develop/web-ext-command-reference/) / AMO, or use Firefox Developer Edition / Nightly with `xpinstall.signatures.required = false`.

Packaging and linting:

```powershell
npx --yes web-ext lint --source-dir extension
npx --yes web-ext build --source-dir extension --artifacts-dir dist
```

## VS Code build tasks

`.vscode/tasks.json` covers both builds. Open **Terminal → Run Task…** and pick:

- **Build: Windows app (Debug)** – builds `SideHos.slnx` (the default build task, also on `Ctrl+Shift+B`).
- **Build: Windows app (Release publish)** – publishes a framework-dependent win-x64 app to `publish/SideHos`.
- **Build: Windows app (Release self-contained)** – publishes a self-contained win-x64 app to `publish/SideHos-selfcontained`.
- **Build: Extension** – packages `extension/` into a Firefox add-on zip in `dist/` with `web-ext` (needs Node.js / `npx`).
- **Build: All** – runs the Debug app build and the extension build together.

## Using SideHos

1. Start the SideHos desktop app. The panel appears on the right edge of the selected display with a header (settings cog on the left, close button on the right).
2. Open a page with a video in Firefox, start playback, then click the SideHos toolbar button. The popup lists:
   - **Supported streams** found via network requests (`webRequest`), the page's `<video>`/`<source>` elements, the Resource Timing buffer, `.m3u8` playlists embedded in the page source, and — on supported cam-site room pages — the site-specific ShowMo resolver (for example, a Stripchat room resolves to its canonical edge master playlist even if the tab only loaded a `blob:` player). Only whole streams are shown: for live HLS it lists the verified master/media playlist (with a **LIVE** badge) rather than variant playlists or segment files, and direct files are listed only when the browser loaded them as media or the page embedded them in a `<video>` element.
   - On supported room pages, if the room is offline or private, the popup explains that instead of listing preview loops. If the resolver fails or cannot confirm the room, it falls back to the ordinary detected streams and shows a warning notice.
   - **Can't be sent** entries for DRM-protected players and browser-only `blob:`/MediaSource players, with an explanation.
   - If the page so far only exposed chunks/segments and no playlist or complete file, the popup shows **Only stream fragments found** and asks you to start playback and refresh.
3. Press **Add** on one video or **Add all**. The popup reports added, duplicate ("already in SideHos"), and rejected counts. Once added, the Firefox tab can be closed.

   You can also skip the popup: right-click a link and choose **Send link to SideHos**, or right-click a page or tab and choose **Send tab to SideHos**. The extension picks the stream automatically and SideHos uses the resolution that fits the sidebar video size. A notification shows the result.
4. Playback happens in the SideHos panel. Hover a video card to show its controls: click the title to open the stream page in a new browser tab, use the heart to add or remove a favorite, close the card, mute/unmute, or use **Record / Stop** for live HLS streams. Pre-recorded videos also show seek and play/pause controls. Click the video body to open it in the borderless **Maximized view** at the highest available quality; click another card to load it into the same maximized window, and click the same card again to close the maximized player.
5. Open the gear button in the header for the combined **Favorites & settings** sidebar:
   - **Display settings** – panel width slider and display picker.
   - **Recording settings** – polling frequency (default 2 minutes), default quality (default 720p) and recording directory (default `~/Videos/SideHos`; choose **Choose folder…** to pick another folder).
   - **Favorite rooms** – add favorites with the heart on a stream card. Saving a favorite does not turn on recording; each row has an opt-in recording switch, a quality picker (**Auto** = highest available, or pick 1080p/720p/480p; new favorites start at the default quality), a **REC** badge while recording, and a remove button. **Check now** runs a check immediately. Recording stops when a room goes offline or when you turn it off, change quality, or remove it. If FFmpeg is missing, use **Install with WinGet**.
   - Live favorites appear automatically in the **Favorites** section at the bottom of the main view, even when their recording switch is off. Close a favorite feed card or press its heart to remove the favorite.
6. Press `Alt+F4`, the header close button, or minimize SideHos from the taskbar to hide it to the notification area, release the reserved desktop strip, and keep favorites running. Streams that are not recording pause while hidden; streams and favorites that are recording keep recording at the global or favorite-specified quality. Click the tray icon to restore and focus the panel; paused streams resume. Right-click the tray icon and choose **Close app** to quit.

You can also add a stream by hand in the **Add a stream** input. It sits just below the last open stream and is shorter than the video cards. Direct files, `.m3u8`, and `.mpd` URLs are recognized by their URL extension; extension-less URLs fall back to `auto`, which LibVLC probes. Press `Enter` to add. Press `Esc` to close the sidebar when it is open.

## Settings

Settings are stored as JSON at `%APPDATA%\SideHos\settings.json`:

```json
{
  "panelWidthDip": 420,
  "displayId": "\\\\.\\DISPLAY1",
  "pauseOthersOnPlay": true
}
```

- `panelWidthDip` — 260 to 960, also clamped to `displayWidthDip - 520` so other windows keep usable space.
- `displayId` — GDI device name (e.g. `\\.\DISPLAY1`), or `null` to follow the primary display.
- `pauseOthersOnPlay` — default `true`.

If a saved display disappears, SideHos falls back to the primary display.

Favorites and recording settings are stored at `%APPDATA%\SideHos\favorites.json`:

```json
{
  "pollIntervalSeconds": 120,
  "defaultQuality": 720,
  "outputPath": "C:\\Users\\you\\Videos\\SideHos",
  "rooms": [
    { "url": "https://chaturbate.com/example/", "quality": 720, "enabled": false }
  ]
}
```

`quality` is `0` for Auto (highest available), or `1080`, `720`, `480`. `enabled` is opt-in automatic recording: new favorites save with `false` and still show a live feed when online. `defaultQuality` sets the quality for new favorite rooms and Record/Stop cards and defaults to `720`. Poll interval choices are 30, 60, 120, or 300 seconds.

## Architecture

### Desktop app (`src/SideHos.App`)

- **WinUI 3 UI** – the panel, video cards, hover controls, and settings sidebar use standard WinUI 3 controls (`Window`, `Grid`, `StackPanel`, `ScrollViewer`, `Button`, `TextBox`, `ComboBox`, `Slider`, `ToggleSwitch`, `ListView`, `Border`, and `FontIcon`) with thin styles and the Fluent dark theme. Each video surface is a `LibVLCSharp.Platforms.Windows.VideoView` (`SwapChainPanel`), cropped with `MediaPlayer.CropGeometry` to fill its frame (object-cover) inside a rounded `Border` that clips it to the card corners. Hover controls and error overlays are normal inline controls, so no overlay windows are needed. The borderless `MaximizedWindow` owns a separate highest-quality player, reuses the same window when the card selection changes, and closes when the active card is clicked again.
- **`AppBarService`** – registers an `ABE_RIGHT` appbar via `SHAppBarMessage(ABM_NEW / ABM_QUERYPOS / ABM_SETPOS / ABM_REMOVE)` and re-queries when the shell sends `ABN_POSCHANGED`.
- **`MainWindow`** – owns the appbar, keeps the window pinned to the reserved rectangle (intercepts `WM_WINDOWPOSCHANGING` and move/size/maximize `WM_SYSCOMMAND`s), reacts to DPI and display changes, and positions `MaximizedWindow` in the work area next to the panel (`GetMaximizedAreaPixels`). Closing or minimizing hides to the tray and releases the appbar; `RestoreFromTray` re-reserves the strip, shows the window, calls `Activate` + `SetForegroundWindow`, and refreshes the theme-aware tray icon on `WM_SETTINGCHANGE`/`WM_THEMECHANGED`. Window/taskbar icon switches between `ShowMo-Idle.ico`, `ShowMo-Recording-N.ico`, and `ShowMo-Recording-9plus.ico` from the active recording count (favorite rooms plus Record/Stop cards).
- **`TrayIconService`** – WinForms `NotifyIcon` with **Open SideHos** and **Close app** menu items, left-click restore, ShowMo's theme-aware `ShowMo-Tray-Light.ico` / `ShowMo-Tray-Dark.ico` idle icon, and recording-count icons while recordings are active.
- **`App`** – single-instance mutex plus ShowMo-style `Local\SideHos.Activate` event; a second launch signals the running app to restore from the tray and focus instead of showing a dialog.
- **`DisplayService`** – enumerates monitors and computes scale with `GetScaleFactorForMonitor` (falling back to `GetDpiForMonitor`, then 1.0) so width stays consistent in DIPs at any display scaling.
- **`PlaybackService`** – initializes native LibVLC once and creates one `LibVLC` instance per WinUI video surface from the `VideoView` swap-chain options.
- **`VideoItemViewModel`** – one `MediaPlayer` and `LibVLC` per video view, attached when the card's `VideoView` initializes and released when it unloads. LibVLC plays a local proxy URL; all player events are marshalled to the WinUI `DispatcherQueue`. Closing a card stops and disposes the player and revokes its proxy session.
- **`MainViewModel` / `FavoriteRoomViewModel`** – queue, sidebar state, settings persistence, add-URL flow, playback coordination (pause-others and pause-all), favorite-heart add/remove per card, card Record/Stop (direct HLS recording at the default quality), and favorites tracking: poll timer, online checks, live favorite feed cards in the main view (shown even when auto-recording is off), opt-in auto-record start/stop on online/offline/enabled/quality changes, thumbnails, recording directory dropdown, FFmpeg detection and WinGet install, tray pause that keeps recording streams playing, and `ActiveRecordings` for the tray/taskbar icon.
- **`LocalApiServer`** – embedded Kestrel bound only to `127.0.0.1` on ports `47831–47835` (first free port wins).

### Core (`src/SideHos.Core`)

- **`VideoRequestValidator`** – validates and normalizes incoming requests, rejects non-HTTP(S) and browser-only schemes, resolves stream kind, sanitizes titles/headers.
- **`SettingsStore` / `AppSettings`** – JSON persistence and width clamping.
- **`FavoritesSettingsStore` / `FavoritesSettings`** – JSON persistence for `favorites.json` (poll interval, default quality, output folder, favorite rooms with quality and enabled flag), with normalization and deduplication.
- **`SiteResolver` / `MediaPlaylistParser`** – C# ports of ShowMo's URL parser, 11 site resolvers, master-playlist variant parser/selector, media-playlist parser (including Stripchat MOUFLON `URI:`/`FILE:` decoding and `EXT-X-MAP`), room checks, and thumbnail lookup.
- **`RecordingEngine`** – ShowMo-style HLS recorder: polls the selected variant's media playlist, downloads new segments and init files, writes a local manifest, decrypts MOUFLON URIs, then joins fragmented MP4 or lets FFmpeg's HLS demuxer remux segments to a faststart MP4. Supports per-room stop, stop-all, FFmpeg lookup via environment/PATH, and partial-recording fallback messages.
- **`StreamSessionRegistry` / `StreamSession`** – per-video random token, captured headers, and the sidebar target height in physical pixels.
- **`ProxyUrlBuilder`** – builds and parses `http://127.0.0.1:{port}/proxy/{token}/{absolute original URL}`.
- **`StreamProxy`** – fetches upstream with `HttpClient` (`AllowAutoRedirect = false` so headers can be re-scoped on every hop, manual redirect handling, cookies disabled, Range passthrough, HEAD support, decompression). When a session has a sidebar target height, HLS master playlists are reduced with `HlsPlaylistRewriter.SelectVariantForHeight` and DASH manifests with `DashManifestRewriter.SelectVideoHeight` before the URLs are rewritten through the proxy.
- **`HlsPlaylistRewriter`** — rewrites URIs and `#EXT-X-KEY` / `#EXT-X-MAP` / `#EXT-X-MEDIA` / `#EXT-X-I-FRAME-STREAM-INF` attributes in playlists to proxy URLs. It also removes non-standard `#EXT-X-MOUFLON` tags and replaces Stripchat placeholder segment lines with the decrypted segment URIs resolved by `MouflonPlaylistDecoder`.
- **`MouflonPlaylistDecoder`** — port of ShowMo's `HlsPlaylist.cpp` key table and SHA-256/base64 XOR decryption for `#EXT-X-MOUFLON:PSCH`, `URI:`, and `FILE:` tokens.
- **`DashManifestRewriter`** – rewrites `BaseURL`, `SegmentURL`, `SegmentTemplate` (`initialization`, `media`, `index`), `SourceURL`, and `xlink:href` in MPD manifests.

### Firefox extension (`extension/`)

- **`background.js`** (Manifest V3 event page) – registers the **Send link to SideHos** and **Send tab to SideHos** context menu entries (recreated on install and browser startup), opens the menu's tab/link through the shared sender pipeline, uses the notification API for feedback, and lists `webRequest` observers for `main_frame`, `media`, `xmlhttprequest`, `object`, and `other`. It collects candidate HLS/DASH/video URLs, response content types/sizes, request type (`media` vs XHR/fetch), HTTP status, and request headers per tab; stores them in `storage.session` so they survive event page suspension; resets a tab's candidates when its page URL changes through client-side (SPA) navigation (`tabs.onUpdated`) so the new room's captured traffic survives without leaking the old room's traffic; ignores segment-like filenames (`seg-123.mp4`, `init-stream0.mp4`, `chunk_00001.mp4`, `.ts`/`.m4s`, MPEG-TS content types, and so on); and prunes HLS variants under a captured parent directory as a fallback for unparsed playlists.
- **`sender.js`** — shared pipeline loaded by both the popup and the background event page: probes the five bridge ports, runs site resolvers, merges resolver/network/DOM/resource/page-source candidates, canonicalises StripChat CDN playlist URLs, filters chunks and segment files, resolves and probes HLS playlists (masters can be kept unexpanded for auto-send so SideHos picks the variant itself), picks the stream that fits the sidebar (`pickStreamForSidebar` / `selectVariantForHeight`), reads `GET /api/panel-size`, and builds API payloads with cookies and allow-listed headers. It has no popup DOM code.
- **`site-resolvers.js`** — loads before the popup script and ports ShowMo's `SiteClient.cpp` room URL parsing, room-name extraction, JSON marker extraction, and all dedicated site resolvers (Chaturbate, Stripchat, Cam4, CamSoda, BongaCams, Dreamcam, Flirt4Free, MyFreeCams, Streamate, XloveCam, FC2Live), including Stripchat's `__PRELOADED_STATE__` parsing, stale-room-state rejection, listing-API fallback across `girls`/`couples`/`trans`/`men`, observed-HLS model-id recovery when the room page is blocked, offline/private statuses, canonical master URL construction, and StripChat CDN URL canonicalisation. Returns a single resolved stream or a status (`offline`, `private`, `unavailable`, `not-found`, `error`) with detail for the popup.
- **`content.js`** — injected on demand by the popup; reports `<video>` sources, titles, posters, duration, dimensions, DRM (`mediaKeys`) and MediaSource (`blob:`) usage, media-looking Resource Timing entries (with `initiatorType` and transfer size so direct media loads can be told apart from fetch/XHR fragments), `.m3u8` URLs embedded in page HTML/JSON (with ShowMo-style `\/`, `\u002F`, `\u0026`, `&amp;` unescaping, ignoring `{placeholder}` URL templates and `ping`/health-check playlists), and Stripchat `__PRELOADED_STATE__` room state (model id, username, live/public status, HLS host, poster) when its username matches the current URL (so client-side navigation does not report the previous room).
- **`popup.js` / `popup.html` / `popup.css`** — popup UI over `sender.js`: runs the site resolver when the active tab is a supported room page (passing captured network candidates as a fallback source), merges resolver/network/DOM/resource/page-source candidates, and filters out chunks first: a direct file is kept when it has whole-file evidence (DOM `<video>`/`<source>`, a `media`/`object`/`main_frame` network load, a Resource Timing `video`/`audio` entry, or a non-script 206 range response); otherwise segment extensions, segment-like/numeric filenames, segment content types, and small or unknown-size XHR/fetch media responses are hidden and counted. It then resolves HLS playlists: it fetches each candidate playlist with cookies, verifies `#EXTM3U`, parses master playlists (`#EXT-X-STREAM-INF` resolution/bandwidth attributes, `#EXT-X-MEDIA`, `#EXT-X-I-FRAME-STREAM-INF`) and media playlists (`#EXTINF`, `#EXT-X-MAP`, live without `#EXT-X-ENDLIST`), probes each master variant to confirm live/segment details, replaces the master with one playable variant item per distinct resolution (highest bitrate wins when a resolution repeats; resolved items higher first), hides captured variant duplicates and parsed or segment-like segment files, and keeps unexpanded media playlists as single streams. Page-source URLs only appear when the probe succeeds. It then enriches each item with cookies from the `cookies` API (falling back to the captured `Cookie` header), filters replayed headers to an allow-list, and posts in batches of 20. Only the surviving whole streams are ever rendered or posted. The popup marks items already in the queue as **In SideHos**, disables **Add all** when nothing is eligible, and reports per-item rejection errors inline.

### Local API

All JSON endpoints are on `http://127.0.0.1:{port}` (default `47831`). Browser requests with an `Origin` header are only accepted when the origin starts with `moz-extension://`; other origins get `403`. Requests with no `Origin` (native tools, the app itself) are allowed. `OPTIONS` preflights return `204` with CORS headers.

#### `GET /api/health`

```json
{ "app": "SideHos", "version": "1.0.0", "ok": true, "port": 47831 }
```

#### `GET /api/panel-size`

```json
{ "panelWidthDip": 420, "videoHeightDip": 204, "videoHeightPixels": 306, "scale": 1.5 }
```

Estimates the sidebar's 16:9 video frame so the extension can fit auto-sent streams to the panel. Each video card also reports its exact surface height to its own player.

#### `GET /api/videos`

```json
[
  {
    "id": "1ad088a1515f",
    "title": "Local HLS test stream",
    "url": "http://127.0.0.1:8765/hls/master.m3u8",
    "kind": "hls",
    "pageUrl": "https://www.example.com/watch/1",
    "isPlaying": true,
    "isPaused": false,
    "hasError": false
  }
]
```

#### `POST /api/videos`

Request body:

```json
{
  "videos": [
    {
      "url": "https://cdn.example.com/hls/master.m3u8",
      "kind": "hls",
      "title": "Example stream",
      "pageUrl": "https://www.example.com/watch/1",
      "referer": "https://www.example.com/watch/1",
      "origin": "https://www.example.com",
      "userAgent": "Mozilla/5.0 ...",
      "cookies": "sid=abc123; theme=dark",
      "authorization": null,
      "poster": "https://cdn.example.com/poster.jpg",
      "durationSeconds": 3600,
      "isLive": false,
      "autoplay": true,
      "headers": { "X-Playback-Token": "xyz" }
    }
  ]
}
```

- `kind` is one of `auto`, `file`, `hls`, `dash`. `title`, `kind`, and most header fields are optional; `url` is required.
- `isLive` is an optional hint. Live streams hide the progress bar in the panel; pre-recorded videos keep it.
- Limits (see `VideoRequestValidator`): at most 20 videos per request, URL length 16384, at most 24 extra headers (the popup sends at most 16), header values up to 8192 characters (cookies up to 16384), title length 180.
- Non-HTTP(S) URLs (`blob:`, `data:`, `javascript:`, `file:`, …) are rejected with a clear error.

Response (results preserve request order):

```json
{
  "accepted": 1,
  "duplicates": 0,
  "rejected": 0,
  "results": [
    { "url": "https://cdn.example.com/hls/master.m3u8", "status": "added", "id": "1ad088a1515f", "title": "Example stream" }
  ]
}
```

`status` is `added`, `duplicate`, or `rejected`; rejected entries include `error`. Invalid JSON or a batch-level validation failure (for example more than 20 videos or an empty list) returns `400` with `{ "error": "..." }`.

#### `GET|HEAD /proxy/{token}/{absolute URL}`

Consumed by LibVLC, not by the extension. Any request carrying an `Origin` header is rejected with `403`. Unknown or removed tokens return `404`. Tokens are random per video and revoked when the video card is closed.

## Limitations and notes

- **Supported-site resolvers track live site APIs.** The Chaturbate, Stripchat, Cam4, CamSoda, BongaCams, Dreamcam, Flirt4Free, MyFreeCams, Streamate, XloveCam, and FC2Live resolvers call the same public room endpoints and follow the same response parsing as ShowMo. Those endpoints are undocumented and can change at any time. A failed resolver request falls back to generic page/network detection with a warning; an explicit offline, private, or unavailable response hides unrelated preview streams and tells you why. Only public live rooms are playable; private/group shows and members-only feeds are not.
- **Stripchat segment decryption depends on its current MOUFLON key table.** `MouflonPlaylistDecoder` carries ShowMo's `PSCH` key map; if Stripchat rotates to a key that is not in that table, decryption falls back to the default key and segments may fail to load until the table is updated. Master/variant playlists without MOUFLON tags are unaffected.
- **DRM streams cannot be taken over.** Widevine, PlayReady, and FairPlay decryption happens inside the browser's CDM; SideHos detects `mediaKeys` usage and lists the video as unsupported.
- **Browser-only `blob:`/MediaSource streams with no network URL are unsupported.** If the page also loads an HLS/DASH manifest (common for MSE players), that manifest usually appears in the supported list and can be sent instead.
- **Signed or expiring URLs** (for example URLs with short-lived tokens) may stop working after they expire. Re-add them from Firefox to refresh the URL and headers.
- **Sign-in and cookies** are a snapshot taken when the video is added. Cookies are read for the media URL's host and stored in the local app's memory only (the queue is not persisted across app restarts). If a site rotates tokens per segment or binds sessions to browser fingerprints beyond headers/cookies, playback may fail or expire.
- **HLS playlist probing needs a readable playlist.** For a master playlist the extension fetches one variant (the captured one if available) to learn whether the stream is live and which segment paths belong to it. If a site blocks extension fetches with anti-bot checks or a required Referer, network-captured playlists are still listed by URL, but variant/segment pruning falls back to filename and directory heuristics; refresh after playback starts if the expected stream is missing.
- **Chunk-only captures are not offered as videos.** If the popup opens after a live stream is already playing and no playlist or whole-file request was captured, only fragments may be visible; the popup shows **Only stream fragments found** instead of listing them. Refresh after the page loads its playlist. Conversely, a short or unknown-size whole MP4 pulled through `fetch`/XHR (rather than `<video src>` or a media-element load) is treated as a probable fragment and hidden; large script-fetched files are kept.
- **Master playlists are expanded per resolution.** For adaptive HLS the extension sends one variant playlist per available resolution to SideHos, so each resolution is a separate card in the panel and in the popup. If a site only exposes a single variant or a media playlist, that playlist is sent as the one stream.
- **Custom headers** are limited to `X-*` headers captured by the extension, in addition to the dedicated cookies/referer/origin/user-agent/authorization fields.
- **One panel per user session** – a mutex prevents a second instance; a second launch signals the running panel to restore from the tray and focus, then exits.
- **Automatic recording depends on FFmpeg and site APIs.** Files are written only when `ffmpeg` is available (WinGet install, `PATH`, or `SIDEHOS_FFMPEG`/`SHOWMO_FFMPEG`). Encrypted HLS streams are not recorded. If remuxing fails, the downloaded HLS segments remain in the room folder. Changing quality stops an active recording, and the next check starts a new file at the selected height (Auto records the highest resolution). The card Record/Stop button records a direct HLS stream with the same pipeline at the default quality (720p by default) and stops when **Stop** is pressed or the card is closed.
- **Windows only** (AppBar API, WinUI 3, LibVLC `SwapChainPanel` view, WinForms tray icon) and **Firefox only** (Manifest V3 with `moz-extension://` CORS allow-list).
- **Panel lifetime** – videos are kept in memory only. Closing or minimizing hides SideHos to the tray and keeps favorites recording; quitting with **Close app** releases the appbar and stops recordings, and clears the video queue and stream sessions. Favorite rooms, default quality, output folder, and interval persist in `favorites.json`.

## Security notes

- The bridge and proxy listen only on `127.0.0.1`.
- The JSON API rejects non-`moz-extension://` `Origin` headers; the proxy rejects any non-empty `Origin` so web pages cannot use it as an open CORS proxy.
- Each video gets a random 192-bit proxy token; closing the card revokes it.
- Upstream credentials (cookies, authorization, API keys) are attached only to requests whose host matches the original media host, its subdomains, or its parent domain. Redirects to unrelated hosts drop those headers.
- Request bodies are limited to 1 MiB and batches to 20 videos.
- Cookies are sent from Firefox to the local app over loopback only and are never written to `settings.json`.

## Verification

- `dotnet build SideHos.slnx` – builds the WinUI 3 app on Windows with the .NET 11 SDK. In this Linux environment the packages restored and the app's C# compiled against the real WinUI 3 and LibVLCSharp.WinUI assemblies using temporary XAML stubs (the WinUI XAML compiler itself is a Windows executable), and the XAML was checked statically for parse errors, handlers, bindings, and resources; the full Windows build and runtime UI were not run here.
- `dotnet test tests\SideHos.Core.Tests\SideHos.Core.Tests.csproj` — 206 passing tests. The favorites addition covers room URL parsing for all 11 sites, master-playlist variant parsing/selection, MOUFLON media-playlist parsing, and `favorites.json` persistence/normalization; existing tests cover settings persistence and clamping, URL validation, time formatting, proxy URL building/parsing, HLS/DASH rewriting, MOUFLON decryption and proxy playlist rewriting, stream proxy behavior (headers, ranges, redirects, header scoping), and session registry.
- `node tests\extension\extension-logic.test.mjs` — playlist parsing, probe/enrichment, variant/segment pruning, page-source extraction, whole-stream/chunk filtering (DOM, media-load, XHR/fetch and Resource Timing evidence), Stripchat `__PRELOADED_STATE__` extraction and master URL construction, stale SPA state rejection, observed-HLS fallback, CDN URL canonicalisation, offline/private resolver statuses, authoritative resolver candidate suppression with error/not-found fallback, and background segment classification tests (no dependencies; uses Node's `vm` with stubbed browser APIs).
- Live Stripchat checks: in real Twilight with the extension loaded, `content.js` extracted `__PRELOADED_STATE__` and the resolver returned the canonical edge master playlist (both with inline scan state and by fetching the room page), and the master playlist returned HTTP 200 from the extension context. The popup pipeline reduced 80 preview candidates to one `LIVE` master, and SideHos's `StreamProxy` plus LibVLC played live Stripchat streams for 5+ seconds with decrypted MOUFLON variant, init, and media segments fetched successfully through the proxy. Adding the canonical Stripchat master through the real SideHos API reported `isPlaying=true` with no error for 6+ seconds.
- Regression checks for the reported Stripchat room-page failures: `ping.m3u8` health-check candidates are filtered out, leading unread counts such as `(7)` are stripped from the fallback title, the Stripchat listing fallback uses the accepted `limit=50` page size, stale state from SPA room-to-room navigation is ignored, background captures are scoped to the current SPA page URL, low-latency/variant URLs canonicalise to the standard master, and inconclusive resolver results fall back to captured streams. Verified in real Twilight that `Premium_destruction` resolves to its canonical master and shows one stream in the popup, and that SPA navigation from `Premium_destruction` to `Creamykat` reports the current room's state and keeps only `Creamykat`'s captured traffic; both rooms' canonical masters load without error in the SideHos app.
- `npx --yes web-ext lint --source-dir extension` – 0 errors, 0 warnings, 0 notices.
- Manual runtime checks on Windows (150% DPI, 2240×1400 display): appbar reservation and release, locked window against move/resize/minimize/hide, width and pause-others settings persistence, add-URL validation and duplicate handling, per-card play/pause/seek/close, pause-all, simultaneous playback with pause-others disabled, end-to-end HLS/MP4/DASH playback through the proxy with header/cookie forwarding, rejected `blob:` requests, and error-state handling for a 404 stream.
