# SluPlayer architecture

SluPlayer is a light Windows video player (5KPlayer-like) with a downloader for links the user pastes.

| Layer | Technology |
|---|---|
| UI | .NET 10 WPF (C#), dark theme, Korean UI |
| Playback | libmpv (`libmpv-2.dll`, mpv 0.41): FFmpeg decoding, `gpu-next` renderer on Direct3D 11, hardware decoding (`hwdec=auto-safe` → d3d11va / nvdec) |
| Downloads | `yt-dlp.exe` (+ `deno.exe` JS runtime for YouTube, `ffmpeg.exe` for merging/conversion) run as subprocesses |
| YouTube / X sign-in | WebView2, only while a sign-in window is open |

## Windows

- **Main window = the player.** Without media the video area shows an idle panel: icon, one line, [열기] [다운로드] (plus [YouTube 로그인] or [X 로그인] when an online video failed for lack of that sign-in). Controls float over the video in two overlay windows (title bar, control bar). Everything else is in the right-click menu (`PlayerMenu`).
- **Download and settings windows** are `PageWindow`s: non-modal, one instance each, created on first open; closing only hides them. They host `OnlineView` and `SettingsView` (`UserControl`s built with `IShell`). `IPage.OnNavigatedTo()` runs each time the window is shown; views that are `IDisposable` are disposed at app exit.
- **Dialogs** (`DialogWindow` base): `OpenUrlDialog`, `LoginDialog`.

## Source layout (`src/SluPlayer`)

```
Program.cs               entry point: everything that needs no WPF (setup and update switches, single instance, crash logging)
Warmup.cs                the slow, independent parts of a start on their own threads
App.xaml(.cs)            theme resources, main window, exit
AppPaths.cs              every file-system location (portable mode: portable.txt next to the exe)
Core/
  Mpv/                   raw libmpv interop: MpvNative (P/Invoke), MpvTypes, MpvNodeConverter, MpvClient (handle + event thread)
  Player/                PlayerEngine (UI-thread facade: observable state + commands), MpvOptionBuilder (every mpv option),
                         PlayerModels, MediaFormats
  Interop/               Win32 P/Invoke, GpuInfo (DXGI adapter selection for hybrid GPUs)
  Formatters.cs          time/bytes formatting
Services/                Log, Settings/ (AppSettings + SettingsService), HistoryService (resume positions), SingleInstance,
                         AppLifetime (exit prompt + shutdown handlers), ToolLocator, FileAssociations, YtDlpCookies, YtDlpErrors
  Downloads/             DownloadManager (queue, persistence in downloads.json), DownloadItem, DownloadOptions (+ yt-dlp
                         arguments), YtDlpService (+ Protocol, Models), YtDlpUpdater, LoginSite + WebViewCookieExport +
                         NetscapeCookies (sign-in cookies), UrlTools, ChildProcessJob (kill-on-close job object for yt-dlp/ffmpeg/deno)
ViewModels/              OnlineViewModel (+ Online/*), SettingsViewModel
UI/
  MainWindow*.cs         the player window: video, overlays (.Overlay), input and remote commands (.Input),
                         window state, fullscreen, taskbar buttons (.Window)
  PageWindow.cs          window that hosts the download or the settings view
  IShell.cs              what views and dialogs may ask of the main window
  Controls/              VideoHost (HwndHost child window mpv renders into), SeekBar (custom-drawn)
  Overlay/               transparent non-activating windows over the video (ControlBarWindow, TopBarWindow)
  Menus/PlayerMenu.cs    right-click and control-bar menus
  Views/                 OnlineView, SettingsView, PlaylistPanel, AudioView, IdleView (Online/, Player/, Settings/ hold helpers)
  Dialogs/               DialogWindow + DialogStyles.xaml, OpenUrlDialog, LoginDialog (WebView2)
  Toasts.cs              short notifications inside SluPlayer windows
Themes/                  Colors.xaml, Icons.xaml, Controls.xaml (merged in that order by App.xaml)
```

## Key design decisions

### Startup stays light
- Startup does only what the first frame needs: settings, single instance, main window, the mpv core. No yt-dlp/ffmpeg process, no network, no folder scans, no WebView2. The position timer stops while idle.
- **Order of a start** (measured: window 527 → 292 ms, first frame of a 1080p file 722 → 417 ms against 1.5.0): `Program.Main` settles the single instance before WPF is loaded, so opening a file while SluPlayer runs costs 65 ms instead of 256. Then run side by side: `SettingsService`/`HistoryService.Load`, WPF's connection to its render thread (it waits for the Direct3D 9 driver; `Warmup.Rendering` does that waiting on a thread of its own and keeps the connection until the UI thread has one), libmpv + adapter list + a throw-away Direct3D 11 device (loads the driver mpv needs; after WPF's, drivers load one at a time), the frame generation runtime and RTX Video Super Resolution when they are on and a file is given. mpv is created and opens the file from `VideoHost.BuildWindowCore`, while `Window.Show()` is still running; the overlay bars and the taskbar buttons follow. `media-controls` is switched on with the first file: later mpv would not tell Windows that file's title any more. The idle panel (`IdleView`) is only built when it is shown.
- WPF renders in software (`RenderMode.SoftwareOnly`): the interface is small and still, mpv draws the video itself, and every start saves a Direct3D 9 device (90 ms, 20–50 MB). Scrolling and resizing up to 1440p measured the same.
- The code is ReadyToRun-compiled; `TieredPGO` is off and `System.Runtime.TieredCompilation.CallCountThreshold` is 3000, so .NET does not recompile 2,500 warm methods in the first seconds of playback (CPU in the 5 s after the first frame: a quarter).
- The download window, its view model and `DownloadManager` are created when the window first opens. `DownloadManager` then restores `downloads.json` (unfinished items come back paused) and `YtDlpUpdater.CheckOnceAsync` runs the engine housekeeping and, at most once a day, the yt-dlp update check.
- The theme dictionaries hold only resources that something uses: they are parsed at startup.

### Video embedding and the airspace problem
- mpv renders into a child HWND (`VideoHost`, passed as `wid`): mpv's own D3D11 flip-model swapchain, zero-copy hardware decoding, proper frame pacing.
- WPF cannot draw over a child HWND. Player controls are therefore separate top-level windows (`OverlayWindow`: owned by the main window, `AllowsTransparency`, `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`), positioned in physical pixels over the video and faded in/out.
- Text feedback (volume, seek, track changes) uses mpv's OSD (`show-text`), drawn on the GPU with the video.
- **Input:** mpv's child window is disabled (`EnableWindow(FALSE)`) and `VideoHost` answers `WM_NCHITTEST` with `HTTRANSPARENT`, so mouse input reaches the WPF window. All mouse and keyboard handling is ordinary WPF code in `MainWindow.Input.cs`.
- **Overlay controls are not focusable** (`Focusable=False`); otherwise a click would activate the overlay window and take keyboard focus from the main window.
- There is exactly one `VideoHost`, never re-parented (that would destroy the HWND). `MainWindow.SyncVideoHost()` moves it over the video surface, or over the cover-art slot of `AudioView` for music with album art. It is never hidden, only shrunk to 0×0: mpv calls `ShowWindow(SW_SHOW)` on an invisible window at the next video reconfig, which would activate SluPlayer.

### Threading
- `MpvClient` owns one event thread (`mpv_wait_event`); callbacks run on it.
- `PlayerEngine` marshals everything to the UI thread with `Dispatcher.BeginInvoke`. **Never use `Dispatcher.Invoke` from mpv callbacks**: it can deadlock shutdown.
- `time-pos` is coalesced: the event thread stores the latest value and a 100 ms `DispatcherTimer` publishes `Position`.
- UI commands use the async mpv API (`CommandAsync`, `SetPropertyAsync`), so the UI never blocks on the core. **Synchronous reads (`GetProperty*`) belong on the event thread:** they wait until mpv's core is free, which takes 0.1 s and more while a file opens (audio device, decoder, video output). `VideoInfo` is read there and handed over; the few reads left on the UI thread happen during steady playback only (the frame generation watchdog, once a second) or after rare commands (shuffle).
- Between two files mpv reports an empty track list. `ApplyTracks` keeps the old one for up to 300 ms, so the picture area does not collapse at every change of file.
- Shutdown: `PlayerEngine.ShutdownAsync()` stops the event loop (`mpv_wakeup` + join), then calls `mpv_terminate_destroy` on a worker thread while the UI keeps pumping messages.

### Self-update
- `AppUpdater`, thread pool only. 8 s after the start one HEAD request to `/releases/latest` gives the newest version (no API). `files.txt` (written by `publish.ps1` into the app folder and as the release asset `SluPlayer-<v>-files.txt`: SHA-256, size, path) of both versions tells which files differ; those are read out of the release zip with HTTP range requests (interrupted downloads continue at the next start), verified, and staged in `<LocalDir>\update`, or in `<app>\update.new` when the app is not in the user's profile (moves are instant only on one drive, and files keep the access rights of the folder they were written to). `App.OnExit` → `InstallAtExit` checks that the stage is still complete and tries the new version in a folder of its own (`update.old\trial`: hard links to the files it will have; `SluPlayer.exe --check` loads WPF and libmpv and exits with 0). Only then does it rename the old files into `<app>\update.old` and move the new ones in, `SluPlayer.exe` last. Any failure undoes all of it, and an interrupted install is finished at the next exit. A version whose files do not verify, vanish (antivirus) or do not start is left alone for a day (`failed.txt`). `tools\` and `framegen\` go in as a whole or stay as they are, so a blocked file neither stops the rest nor mixes two versions of a tool; files of theirs that are missing locally are not fetched again. Nothing is installed while Windows shuts down. The process then ends itself at once, because the single-file runtime loads its parts from `SluPlayer.exe` by path. The next start deletes `update.old`. `install.manifest` and the "installed apps" version follow. Works for installed and zip copies; a folder without `files.txt` (development) is left alone. `Uninstall.exe` and the file associations only change with a setup run. Test builds: `-p:DefineConstants=UPDATE_TEST` plus the environment variable `SLUPLAYER_UPDATE_TEST=<url>` point it at a local server.

### Playback
- **Resume:** an `on_load` hook looks up `HistoryService` and sets `file-local-options/start` with `hr-seek=no`: playback continues at the keyframe before the position, because an exact seek first decodes (and filters) everything in between without showing it. When that keyframe is more than 15 s early, an exact seek follows. With sound in a file of its own the start stays exact (mpv would be silent up to the position). Positions live in `history.json` (mpv's watch-later files are not used); it is written every 30 s, at the end of a file, when another one opens and at exit.
- **Seeking:** a single key press is exact; steps that follow each other within 120 ms (key held down, wheel) go to the keyframe before each target, because exact seeks that take longer than the next step never show a picture; 150 ms after the last one an exact seek goes to the target. The seek bar previews with keyframes while dragging and ends with one exact seek.
- **Late video start:** some recordings (go2rtc dashcam clips) start their video up to ~1.5 s after their audio; mpv starts at the first video frame and drops the audio before it. When a local file's first restart lands ≥ 0.25 s in (no start position), the engine reopens it (`playlist-play-index current`) with the `vf` entry `@slugap` = ffmpeg `fps=source_fps:start_time=0`, which fills the gap with copies of the first frame, and drops the filter once playback is past it. Seeks can't do this (the demuxer aligns the audio to the video keyframe), so a later seek into the gap (Home, replay, loop-file) reopens the file the same way.
- **Upscaling (RTX 업스케일):** NVIDIA RTX Video Super Resolution through mpv's `d3d11vpp` filter (`vf` entry `@sluup`, `scaling-mode=nvidia`, `scale` = screen size / video size, 1.2–2: the driver's network scales by up to 2 and stretches the rest with a plain scaler that scored worse than mpv's, so mpv does the rest). Offered only when the rendering adapter is an NVIDIA RTX card (`GpuInfo.RenderAdapter`); elsewhere the menu item and the filter are left out, and a driver that refuses the mode (mpv logs "Failed to enable") turns it off for the session. The filter is added in an `on_preloaded` hook, so it is in place before the first frame, and checked again once the video decodes (SDR 4:2:0 only, at least ~480×360: the driver ignores smaller input, and the filter alone would only replace mpv's better scaler). The engine owns mpv's `vf` list: every `on_load` resets it, and every change sends the whole list (gap fill, frame generation, upscale, always in that order).
- **Equalizer (이퀄라이저):** ten octave bands (ffmpeg `equalizer`, 31 Hz to 16 kHz, ±12 dB) in one `af` entry `@slueq`: `aresample=48000` first (a band above half the sample rate makes the equalizer output silence, and an `aformat` rate list there failed to configure when the rate changed between files), then the bands, then `alimiter` (limit 1, no auto level) so boosted bands don't clip. The engine owns the `af` list. A gain change while sound plays goes to the running filter with `af-command slueq g <dB> equalizer@b<n>` (rebuilding the chain would interrupt the sound); the list catches up in `on_load`, or at once when the command fails because no audio chain runs. Settings page: switch, presets, ten vertical sliders (`Slider.Vertical`).
- **Frame generation (프레임 생성):** RIFE on the GPU (ncnn, Vulkan) inside mpv's `vapoursynth` filter (`vf` entry `@slufg`, script `Assets\FrameGen\framegen.vpy`, runtime in `<app>\framegen`: Python embeddable, VapourSynth, the RIFE plugin and one model; `FrameGenRuntime` points mpv at it with `VSSCRIPT_PATH` before mpv is created and starts VSScript itself before the first filter, because a filter that fails to start makes mpv drop the video). The factor brings the frame rate to about 60 fps without passing the screen's refresh rate (24 → 72, 30 → 60, 16 → 64); sources above 31 fps, HDR and interlaced video are left alone. Source frames pass through untouched and only the frames in between are generated; nothing is generated across a cut. mpv rebuilds the script on every seek, so the script loads RIFE in a background thread and repeats frames until it is ready (about 0.6 s later): opening and seeking stay instant. **That thread has to end before VapourSynth takes the script's core apart** (`vs.register_on_destroy`): it crashed the player about once in a hundred quick file changes otherwise. `FrameGenRuntime.HoldDevice` keeps the Vulkan device open between the scripts with a filter of our own (`rife-v4-empty`, a model without layers): a seek takes 0.07 s instead of 0.2. Load = pixels generated per second: more than `FrameGenBudget` is never tried, and a watchdog on mpv's `frame-drop-count` lowers the factor when the GPU does not keep up (remembered until the mode is switched on again). A script that cannot start RIFE writes the reason to `framegen-error.txt`; the engine then turns the mode off for the session.
- **Opening:** `Open`/`OpenMany` scan folders off the UI thread and apply requests in order (`_openQueue`). Lists of more than 16 local files go to mpv as one `loadlist` of a temporary `.m3u8` (`LoadEntries`); one async `loadfile` per entry would overflow mpv's 1000-slot client event queue for big folders. Opening a file unpauses (keep-open leaves the player paused at the end of the last file).
- **Stop:** cancels pending opens, appends and sibling scans without waiting for disk I/O. The playlist stays available; an ongoing restoration of its natural order when shuffle is disabled is allowed to finish.
- **Folder auto-playlist:** once a single local file has loaded, its sibling media files are scanned off the UI thread and inserted around it in natural sort order (`loadlist … insert-at 0` / `append`), unless the user opened or queued something else meanwhile.
- **Window auto-fit:** sized on the first frame of a file (`PlayerEngine.MediaReady`; `video-params` is read again for it, because property notifications trail mpv's events).
- **Minimized:** frame generation and upscaling leave the filter list until the window is back.
- **Online streams:** mpv's built-in `ytdl_hook` runs the bundled `yt-dlp.exe` (`script-opts ytdl_hook-ytdl_path`, `ytdl-raw-options js-runtimes=deno:...`), up to 1080p.

### GPU
- `vo=gpu-next`, `gpu-api=d3d11`, `hwdec` from the settings (`auto-safe` by default). `MpvOptionBuilder.EffectiveHwdec` maps NVDEC to `nvdec-copy` (Direct3D 11 has no CUDA interop) and D3D11VA to `d3d11va,d3d11va-copy`.
- On hybrid systems (iGPU + dGPU), `GpuInfo.PreferredAdapterName` asks DXGI 1.6 for the high-performance adapter and passes it as `d3d11-adapter`.
- `target-colorspace-hint=auto`: HDR output on an HDR desktop, tone mapping on SDR.
- A shader cache in `%LOCALAPPDATA%\SluPlayer\shader-cache` speeds up later starts.

### Settings
- `AppSettings` holds only what the settings window and the download window offer, plus state the app remembers itself (window bounds, volume, mute, loop, shuffle, playlist panel, last yt-dlp check). Fixed behaviour is written as constants where it is used, mostly in `MpvOptionBuilder`. Add a setting only together with its UI.
- Unknown properties in `settings.json` (settings removed in later versions) are ignored on load and dropped on the next save.

### Sign-ins (YouTube, X) and cookies
- `LoginSite` describes each sign-in: sign-in page, the cookies that make a session, its cookie file and its WebView2 profile. `LoginDialog` (one window per site) exports the site's own cookies: youtube.com to `%LOCALAPPDATA%\SluPlayer\cookies\youtube-cookies.txt` (profile `webview2`), x.com to `cookies\x-cookies.txt` (profile `webview2-x`). On X, pages that open a window (Google/Apple sign-in) get a real pop-up with the same profile, since those providers report back to their opener.
- Those files are the only cookie source (`YtDlpCookies`): every yt-dlp run gets a private merged copy (`CookieLease`; yt-dlp rewrites its cookie file at exit and only sends each cookie to its own site) and mpv gets its own copy through `ytdl-raw-options`. Sign-out deletes one site's file and clears its WebView2 profile.
- `LoginSite.For(url)` picks the sign-in a failed link needs (X for x.com/twitter.com, YouTube otherwise); the login buttons of the idle panel, the analysis message and failed downloads open that one. X's guest answers (sensitive, protected, no video) are worded by whether the X sign-in exists (`YtDlpErrors.XMessage`).
- `LoginDialog.LoginChanged` keeps the download window, the settings window and failed downloads (`RetryLoginFailures`, per site) in step, wherever the sign-in started.

### Downloads
- **Videos in any page:** every link goes to yt-dlp first (site extractors, then its generic reader, which only sees the page's HTML). When that fails for a site without a sign-in of ours (`OnlineViewModel.CanSearchPage`), `PageVideoFinder` opens the page in an invisible WebView2 (InPrivate, muted, no downloads/permissions/pop-ups), starts its player and lets `PageMediaCollector` watch the responses: HLS/DASH manifests, files requested by a media element (`Sec-Fetch-Dest: video`; segments fetched by scripts have another destination) and known players in frames. Parts listed in an HLS manifest are not videos of their own. After 6 s without a result it follows the player address the page declares (schema.org `contentUrl`/`embedUrl`, `og:video`). Short clips that end before another video starts are pre-roll advertisements: played at 16x, waited for, then dropped. What is found goes back through yt-dlp with the page's referer, origin, user agent and cookies (`PageSource`; the cookies stay in memory, never in `downloads.json`) and gets the page's title. `PageBrowserDialog` is the visible variant for pages that need a click or a sign-in. DRM streams are reported as such; nothing tries to get around them.
- A download that follows its analysis within half an hour gets that answer on standard input (`VideoAnswer`, `--load-info-json -`) instead of extracting the video again: 0.6 s to the first data instead of 3.3 s on YouTube. yt-dlp falls back to the link by itself when an address has expired. Not for live streams, playlists, posts with several videos and videos found in a page.
- `DownloadManager` (singleton, UI thread) runs up to two yt-dlp processes, parses their `--progress-template` output, and saves the list to `downloads.json`.
- Partial-file cleanup runs off the UI thread. Pending cleanup blocks only matching videos/file stems in the same output folder; retries remain queued while other downloads can start. Cleanup snapshots candidate files once and rechecks ownership and file metadata before deletion.
- Video downloads use the selected MP4/MKV container for both merged and progressive streams (`--merge-output-format` + `--remux-video`). Remuxing copies the encoded streams; an already-matching container skips that step.
- yt-dlp, ffmpeg and deno run in a kill-on-close job object (`ChildProcessJob`), so they never outlive SluPlayer. On exit `AppLifetime` asks before closing while downloads run; running items are paused, saved and come back paused on the next start.

## Conventions
- **UI text is Korean and terse.** Labels and buttons 1–3 words ("열기", "다시 시도"); tooltips are name + shortcut ("재생 (Space)"); status, toasts and OSD are short noun phrases ("다운로드 완료", "속도 1.5x"); errors give a short cause and an optional action ("YouTube 로그인 필요"). No 해요체; a confirmation question may use one short 합쇼체 sentence. No hints, tips or descriptions.
- **Use the theme keys** from `Themes/*.xaml`: `Brush.*`, `Font.*`, `FontSize.*`, `Icon.*`, `Btn.*`, `Toggle.Overlay`, `Slider.*`, `Radio.Chip`, `CheckBox.Switch`, `Card`, `Text.Secondary`. Some keys are looked up from C# by name (`FindResource("Icon.Play")`, `PlayerMenu`, `PageWindow`, `Toasts`, `OnlineConverters`): search the C# code too before removing a key. Don't hard-code colours, except on the video overlays (white on dark).
- **Views** are `UserControl`s constructed with `IShell`. They may implement `IPage.OnNavigatedTo()` and `IDisposable`.
- **Settings** are `SettingsService.Current` (also `IShell.Settings`). Call `IShell.SaveSettings()` after changing them; it is debounced.
- **Logging:** `Services.Log.Info/Warn/Error`. The log file is `%LOCALAPPDATA%\SluPlayer\logs\sluplayer.log`.
- No `Dispatcher.Invoke` from background threads (use `BeginInvoke`/`InvokeAsync`). No blocking I/O on the UI thread.

## Build and run (developer machine)
- .NET SDK 10 is installed per-user. Set `DOTNET_ROOT=%LOCALAPPDATA%\Microsoft\dotnet` and run `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe build src\SluPlayer\SluPlayer.csproj`.
- Build output goes outside the repository: `%LOCALAPPDATA%\SluPlayerDev\artifacts\bin\SluPlayer\debug_win-x64\`.
- Native engine and tools are copied from `%LOCALAPPDATA%\SluPlayerDev\vendor` (`build\fetch-vendor.ps1`).
- **Remote control of a running instance** (tests, scripts): `SluPlayer.exe --key=Ctrl+Right`, `--fullscreen`, `--windowed`, `--player`, `--page=download|settings` (`online` = `download`), `--controls`, `--menu`, `--seek=12.5`, `--upscale` and `--framegen` (toggles), `--eq=on|off|<10 gains>`, `--analyze=<url>`, `--browse`, `--take` (download window), `--dump-state=<file.json>`, `--quit`. Add `--noactivate` so SluPlayer never takes the focus (windows appear without activation, prompts are skipped). Files given on the command line open in the running instance (forwarded with absolute paths; forwards that arrive while the first instance is still starting are queued, not lost).
- **Release:** `build\publish.ps1 [-Installer]` (see README): self-contained single-file exe + native DLLs, `tools\`, `licenses\`, zip and per-user installer in `dist\`. Every build is self-contained (`SelfContained=true` in the csproj), so no exe ever asks to install .NET.
- **Isolated test copies:** put an empty `portable.txt` next to the exe. Data then lives in `<exe>\data`, and single-instance is scoped to that folder.
