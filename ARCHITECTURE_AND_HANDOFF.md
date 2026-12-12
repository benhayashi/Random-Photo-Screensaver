# Random Photo Screensaver 5 — Architecture & Multi-LLM Handoff Reference

This document records the architecture, data flow, runtime behavior, and engineering history of **Random Photo Screensaver 5 (RPS 5)** on the `modernize` branch. It is written so any engineer or AI model (Claude, GPT, Gemini, etc.) can evaluate, maintain, or extend the codebase with full context.

---

## 1. Project Overview & Modernization Lineage

- **Origin**: Forked from Marijn Kampf's GPLv3 *Random Photo Screensaver 4* (originally targeting `.NET Framework 4.7.2`, WinForms `WebBrowser` / Internet Explorer 8 Trident engine, jQuery 1.11.1, `System.Data.SQLite` 1.0.94, and a bundled 2014 32-bit Perl `exiftool.exe` v9.72).
- **Modernized Architecture (RPS 5, `modernize` branch)**:
  - **Runtime**: `.NET 8` (`net8.0-windows10.0.19041.0`), `PerMonitorV2` HiDPI WinForms.
  - **Media Engine**: Native 64-bit **`libmpv-2.dll`** (`vo=gpu-next`, `gpu-api=d3d11`, `d3d11-flip=yes`, `hwdec=d3d11va`, `hwdec-codecs=all`) hosted in `MpvMediaView` for hardware-accelerated native-framerate 4K 60fps video and 4K+ photo playback, HDR10/HLG/Dolby Vision passthrough, and HDR-to-SDR tone-mapping (`BT.2446a`, `Spline`, `ST.2094-40`, `Hable`).
  - **Modern Image & RAW Transcoding**: **`Magick.NET-Q16-HDRI-AnyCPU` (`15.1.2`)** in `ImageTranscodeCache` decodes `.heic`, `.heif`, `.avif`, `.jxl`, `.jxr`, `.svg`, and Camera RAW formats (`.cr2`, `.cr3`, `.nef`, `.arw`, `.dng`, etc.) into an LRU-trimmed PNG `MediaCache`.
  - **In-Process Metadata Read/Write**:
    - `MediaMetadataReader` (**`MetadataExtractor` `2.10.0`** + `MagickImageInfo` header ping fallback) extracts dimensions, EXIF/QuickTime rotation, HDR transfer tags, video duration, and tab-delimited EXIF tags in-process.
    - `MediaMetadataWriter` updates EXIF `Orientation` (`0x0112`), `Rating` (`0x4746`), and `RatingPercent` (`0x4749`) in `<2 ms` using **lossless JPEG `APP1` EXIF segment splicing** (preserving compressed DCT scan bytes, ICC profiles, XMP, and UltraHDR gain maps) with `Magick.NET` `ExifProfile` fallback for non-JPEG images.
  - **Settings UI**: **`Microsoft.Web.WebView2` (`1.0.4370.26`)** serving dependency-free vanilla HTML/CSS/JS (`RPS 4/data/config.html`, `css/config.css`, `js/config.js`) mapped to virtual host `https://app.rps/`.
  - **Persistence**: **`Microsoft.Data.Sqlite` (`10.0.5`)** in WAL mode across three SQLite databases (`settings.sqlite`, `store.sqlite`, `meta.sqlite`) with non-destructive v4 → v5 schema & config migrations.

---

## 2. Repository & Component Map

```text
random-photo-screensaver/
├── AGENTS.md                         # Quick-start rules & invariants for AI coding agents
├── ARCHITECTURE_AND_HANDOFF.md       # Complete technical reference & engineering changelog (this file)
├── readme.md                         # User & developer overview
├── RPS 4.sln                         # Visual Studio / dotnet solution (RPS 4, RPS Launcher, RPS.Tests)
├── .github/workflows/build.yml       # CI pipeline: restore, build, xUnit tests, publish, libmpv bundle, WiX v5 MSI, Inno Setup EXE
├── installer/
│   ├── Package.wxs                   # WiX v5 per-machine MSI installer definition
│   └── setup.iss                     # Inno Setup x64 EXE installer script
├── RPS Launcher/
│   └── RPS Launcher/
│       ├── Program.cs                # Lightweight single-file .scr stub placed in System32; looks up installFolder in Registry and spawns RPS5.exe
│       └── RPS Launcher.csproj       # Builds RPSLauncher.exe and copies to "Random Photo Screensaver.scr"
├── RPS 4/                            # Main application project (outputs RPS5.exe / RPS5.dll)
│   ├── RPS.cs                        # Entry point (Main) & Screensaver ApplicationContext (/s, /c, /p, /t, /w, /a, /o, /x), keyboard/mouse hooks, mutex
│   ├── Config.cs                     # DPI-aware WebView2 Settings Form, JSON-RPC handler, 300ms debounced auto-save, background index coordinator
│   ├── Monitor.cs                    # Per-display borderless fullscreen (or child /p preview) Form hosting MpvMediaView & MonitorOverlayForm
│   ├── FileNodes.cs                  # Background folder/SMB crawler, metadata indexer, periodic SQLite disk checkpointer, sequential/random selector
│   ├── FileDatabase.cs               # Thread-safe SQLite data layer (in-memory store.sqlite mirror + attached disk meta.sqlite + QueryDiskIndexSnapshot)
│   ├── DBConnector.cs                # SQLite connection wrapper, WAL initialization, and SQLite BackupDatabase memory<->disk sync
│   ├── DBTableDefinition.cs          # Declarative column definitions for FileNodes and Metadata tables
│   ├── Metadata.cs                   # Legacy-compatible <# {Tag} #> quickMetadata string template parser/formatter
│   ├── Wallpaper.cs                  # Multi-monitor desktop wallpaper compositor
│   ├── Constants.cs                  # Paths, table definitions, FitIntoBounds math, and RPS_APPDATA_DIR sandbox override
│   ├── AppSettings.cs                # Application constants (Name, Abbr, GitHub releases API URL)
│   ├── StartupProfiler.cs            # Opt-in millisecond startup phase logger (active only when RPS_PROFILE_LOG env var is set)
│   ├── Utils.cs                      # String/queue helpers, SHA-256 verification, ShellExecute helper
│   ├── Configuration/
│   │   ├── AppConfig.cs              # Strongly-typed settings dictionary, v5 defaults, v4->v5 migration, extension sets, RPS_DEFAULT_FOLDERS hook
│   │   └── SettingsRepository.cs     # Single-connection WAL reader/writer for settings.sqlite (with one-time .v4.bak backup)
│   ├── Database/
│   │   ├── DatabaseMigrations.cs     # Non-destructive ALTER TABLE migrations & display dimension backfill for store.sqlite and meta.sqlite
│   │   └── FilterSqlBuilder.cs       # Unified BuildEffectiveFilter: orientation, custom SQL, and Idle TV images-only filtering
│   ├── IdleTv/
│   │   ├── IdleTvLayoutPlanner.cs    # Aspect-ratio crop-loss planner (Smart <=20% crop -> top-biased Cover, else blurred backdrop)
│   │   ├── IdleTvBackdropComposer.cs # Fast cached 4K ambient frame composer (256px blur/modulate + bilinear upscale + sharp center photo)
│   │   ├── OpenMeteoClient.cs        # Keyless Open-Meteo weather/geocoding & ipwho.is IP location client + WMO code descriptions
│   │   ├── IdleTvWeatherService.cs   # 15-min background weather refresher with cached geocoding/IP coordinates & 3h staleness expiry
│   │   └── IdleTvPanelState.cs       # Value-equatable HUD state record + 10-min 3x3 burn-in drift builder
│   ├── Media/
│   │   ├── LibMpvInterop.cs          # P/Invoke bindings for libmpv-2.dll + NativeLibrary.SetDllImportResolver supporting RPS_LIBMPV_PATH
│   │   ├── MpvMediaView.cs           # WinForms UserControl embedding libmpv D3D11 gpu-next surface, event loop, and 5s load watchdog
│   │   ├── DisplayColorInspector.cs  # Win32 DXGI IDXGIOutput6 + QueryDisplayConfig inspector for per-monitor HDR state & SDR white nits
│   │   ├── ImageTranscodeCache.cs    # Magick.NET-Q16-HDRI decoder caching HEIC/AVIF/JXL/RAW as auto-oriented PNGs
│   │   ├── MediaMetadataReader.cs    # In-process MetadataExtractor + MagickImageInfo reader computing orientation-swapped DisplayWidth/DisplayHeight
│   │   └── MediaMetadataWriter.cs    # In-process lossless JPEG APP1 EXIF splicer + Magick.NET ExifProfile writer for Orientation & Star Rating
│   ├── UI/
│   │   ├── MonitorOverlayForm.cs     # FadeCurtainForm (pure black Opacity 0..1) + dirty-checked per-pixel alpha UpdateLayeredWindow 4K HUD
│   │   └── IdleTvPanelRenderer.cs    # Corner clock, date, vector weather icons, and radial corner scrim renderer
│   └── data/
│       ├── config.html               # Modern dark/light Settings UI markup (including Idle TV Mode tab)
│       ├── css/config.css            # Responsive CSS Variables layout (including @media (max-height: 820px) rules for 4K @ 300% scaling)
│       └── js/config.js              # WebView2 JSON-RPC client, lazy folder tree, auto-save status, weather test, 1.5s live index polling
└── RPS.Tests/                        # xUnit automated test suite (40 tests)
    ├── ConfigMigrationTests.cs       # v5 defaults, v4->v5 config migration, SettingsRepository persistence round-trip
    ├── DatabaseMigrationTests.cs     # v4->v5 Metadata table migration & orientation dimension swap
    ├── FilterSqlBuilderTests.cs      # Orientation and custom SQL filter generation
    ├── HdrAndMpvOptionsTests.cs      # Auto/SDR/HDR output resolution & libmpv gpu-next/d3d11 option generation
    ├── IdleTvTests.cs                # Idle TV off-by-default, Smart crop planner, Open-Meteo/IP parsing & caching, corner HUD, backdrop, filter
    ├── IdleTvVisualPreviewTests.cs   # Offscreen 1080p & 4K end-to-end ambient backdrop + HUD composer benchmark & PNG artifact generator
    └── ModernMediaAndSandboxTests.cs # Sandbox isolation, lossless JPEG EXIF, AVIF transcoding, HUD plain-black alpha rendering, live libmpv playback, DPI bounds, disk index snapshots
```

---

## 3. Data Storage, SQLite Schemas, & Concurrency

By default, runtime files live in `%LOCALAPPDATA%\Random Photo Screensaver` (falling back to `%PROGRAMDATA%\Random Photo Screensaver` if pre-populated there, or overridden completely when `RPS_APPDATA_DIR` is set):

1. **`settings.sqlite`** (`Setting` table: `id INTEGER PRIMARY KEY, key TEXT UNIQUE, value TEXT`):
   - Managed by `SettingsRepository`. Uses WAL mode and single-connection load/save.
2. **`store.sqlite`** (`FileNodes` table: `id, path UNIQUE, parentpath, filename, created, modified, size, metainfoindexed`):
   - `FileDatabase` opens an in-memory SQLite database (`:memory:`), restores `store.sqlite` via `BackupDatabase` on startup, and checkpoints back to `store.sqlite` on disk via `storePersistant()`:
     - Every **250 files** or **3 seconds** during folder scanning (ensuring slow SMB network share scans appear on disk promptly),
     - Immediately upon completing `processFolders()`,
     - Immediately upon completing `processMetadata()`, and
     - On `OnExitCleanUp()`.
3. **`meta.sqlite`** (`Metadata` table: `id PRIMARY KEY, all TEXT, width, height, area, orientation, display_width, display_height, aspect_ratio, media_type, is_hdr, duration_sec`):
   - Opened directly on disk in WAL mode and `ATTACH`ed as `mdb` onto `FileDatabase`'s connection so filter queries can `LEFT JOIN mdb.Metadata USING (id)`.
   - `display_width` and `display_height` swap `width` and `height` whenever EXIF/video `orientation` is `5, 6, 7, or 8` (90°/270°), allowing SQL orientation filters (`display_width > display_height`) to accurately classify rotated phone photos and videos.

### Cross-Process Coordination (`/c` Config vs `/s` Screensaver)
- Playback modes (`/s`, `/w`) create the named mutex `Local\RPS_Screensaver_SingleInstance`.
- Config mode (`/c`) does **not** hold that mutex so clicking **Test Screensaver** spawns `/s` with full read/write capability.
- While `/c` is open:
  - If `/s` is **not** running (`!Screensaver.IsScreensaverPlaybackRunning()`), `/c` starts its own background `FileNodes` indexer (`EnsureConfigIndexerStarted()`) so adding local or SMB network folders immediately indexes them and updates the sidebar `X / Y media ready` pill every 1.5 seconds.
  - When the user clicks **Test Screensaver**, `/c` flushes pending settings, cleanly stops and flushes its `FileNodes` indexer (`ReleaseConfigIndexer()`), and then starts `RPS5.exe /s` with zero SQLite lock contention.
  - While `/s` is running (and immediately after `/s` exits), `/c` reads live counts directly from `store.sqlite` + `meta.sqlite` on disk via `FileDatabase.QueryDiskIndexSnapshot(...)`.

---

## 4. Display, HiDPI (4K @ 300%), HUD Overlay, & HDR Pipeline

1. **4K / 300% Scaling (`PerMonitorV2`)**:
   - `Config.CalculateWindowBounds(Rectangle workingArea, int deviceDpi)` scales a logical `1260×900` DIP target by `deviceDpi / 96.0` and clamps to `94% × 92%` of the monitor's `WorkingArea` (e.g., `3610×1877` physical pixels on a 4K TV at 300% scaling), avoiding tiny unscaled windows and unnecessary scrollbars.
   - `config.css` includes `@media (max-height: 820px)` compact rules tailored for 4K @ 300% (`1280×720` CSS px viewport).
2. **Fullscreen Playback & Z-Order (`Monitor` + `MonitorOverlayForm`)**:
   - `Monitor` uses `FormBorderStyle.None`, `ShowInTaskbar = false`, `WS_EX_TOOLWINDOW` in `CreateParams` (preventing extra Windows 11 taskbar entries), `SetWindowPos(HWND_TOPMOST, ..., SWP_SHOWWINDOW)`, and a `600 ms` mouse-move startup grace period.
   - `MonitorOverlayForm` layers two click-through tool windows above `MpvMediaView`:
     - `FadeCurtainForm`: Pure black (`#000000`) `Opacity` animated smoothly (`smoothstep`) between `0.0` and `1.0` for hardware-composited Fade-to-Black transitions without airspace tearing, shrinking to `1×1` whenever transparent so Windows DWM skips full-screen 4K alpha composition during active 60fps video playback.
     - `MonitorOverlayForm`: Per-pixel alpha layered window (`WS_EX_LAYERED` + persistent top-down 32-bit `CreateDIBSection` + Win32 `UpdateLayeredWindow` with `BeginUpdate`/`EndUpdate` batching).
   - **Unified HUD Overlay Default**: Filename, EXIF Quick Metadata, and Database Index Progress all render at the same `baseFontSize` and `filenameOverlayStyle` (default `"white_shadow"` — crisp white text with subtle drop shadow and no background pill; configurable as `white_shadow`, `white_plain`, `black_plain`, `frosted_dark`, `frosted_light`).
3. **HDR / SDR Color Management & 4K 60fps Video Pipeline (`DisplayColorInspector` + `MpvMediaView`)**:
   - Queries `IDXGIOutput6::GetDesc1` (`DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020`) for per-monitor Windows HDR state and `DisplayConfigGetDeviceInfo` (`DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL`) for the Windows SDR brightness slider in nits.
   - Configures `libmpv` `gpu-next` + `d3d11` (`d3d11-flip=yes`, `hwdec=d3d11va`, `hwdec-codecs=all`, `vd-lavc-dr=yes`, `video-sync=audio`, `interpolation=no`, `hdr-compute-peak=no`, hardware bilinear scalers) either for HDR desktop passthrough (`fbo-format=rgba16f`, `target-colorspace-hint=yes`, `target-peak=<nits>`) or low-bandwidth tone-mapped SDR output (`fbo-format=rgba8`, `target-prim=bt.709`, `target-trc=srgb`).

---

## 5. WebView2 Settings Persistence & JSON-RPC Actions

`Config.cs` maps `RPS 4/data` to `https://app.rps/` and communicates via `window.chrome.webview.postMessage`:

- **Settings Persistence Model**:
  - **Debounced Auto-Save (300 ms)**: Every `setSetting` change schedules `_autoSaveTimer` (300 ms debounce so continuous range/color sliders never thrash SQLite) and updates `#saveStatusBadge` (`Saving changes…` → `✓ Saved at HH:mm:ss (auto-save on)`).
  - **Explicit `Save` Button (`saveSettings` RPC)**: Immediately flushes to `settings.sqlite`, flashes `Saved ✓`, and keeps the Settings window open.
  - **Explicit `Close` Button (`closeWindow` RPC) & `FormClosing`**: Always flushes any pending debounced changes synchronously before closing/exiting.
- **Supported RPC Actions**:
  `init`, `getIndexStatus`, `setSetting`, `addFolder`, `browseFile`, `getDrives`, `getFolderChildren`, `applyFilter`, `resetWallpaper`, `openExternal`, `openAppData`, `checkUpdates`, `idleTvWeatherPreview`, `setAsDefaultScreensaver`, `testScreensaver`, `saveSettings`, `closeWindow` (alias `saveAndClose`).

---

## 5b. Opt-In "Idle TV Mode" Architecture (Google TV / Immich Kiosk Style)

- **Opt-In Guarantee**: Controlled by `idleTvMode` (default `"false"`). When disabled, slideshow behavior is unchanged and `EnsureIdleTvServices()` makes **zero network calls**.
- **Long-Interval Steady Timing & Photos-Only Default**:
  - Uses `idleTvIntervalSeconds` (default `120` s, fixed cadence without random jitter) and `idleTvFadeMs` (default `1800` ms).
  - `FilterSqlBuilder.BuildEffectiveFilter` excludes videos by default while `idleTvMode=true` unless `idleTvIncludeVideos=true`.
- **Screen Fill & Subject Preservation (`IdleTvLayoutPlanner` + `IdleTvBackdropComposer`)**:
  - `smart` (default): Fills the screen via `libmpv` `panscan=1.0` with a mild top bias (`video-align-y=-0.35` to keep heads/faces in frame) whenever $\le 20\%$ of the photo would be cropped (e.g., 16:9 or 3:2 photos on a 16:9 TV). When $> 20\%$ would be lost (4:3 camera photos, square, or portrait phone photos), composes the full uncropped sharp photo over a deeply blurred, darkened (`64%` brightness, `108%` saturation) full-screen copy of itself cached under `MediaCache/idle/`.
  - Explicit modes also available: `blur` (always blurred backdrop), `cover` (always top-biased fill), `contain` (black bars).
  - Media preparation (`PrepareDisplayPathAsync`) runs **in parallel with the fade-out curtain** so transcoding/backdrop composition is hidden inside the transition.
- **Corner Clock, Date & Keyless Local Weather (`IdleTvPanelRenderer` + `IdleTvWeatherService`)**:
  - Renders large light time (`Segoe UI Light`), date, and vector weather icon + temperature + condition in `bottom_right` (default) or `bottom_left` over a localized radial corner scrim (`PathGradientBrush`), drifting across a subtle 3×3 pixel grid every 10 minutes for OLED/TV burn-in protection.
  - Uses keyless **Open-Meteo** (`api.open-meteo.com` + `geocoding-api.open-meteo.com`) every 15 minutes (expiring stale readings after 3 hours). Supports manual city name, direct `"lat, lon"` coordinates (skipping geocoding), or automatic IP geolocation (`ipwho.is`, cached for 7 days in `settings.sqlite`).

---

## 6. Summary of Recent Engineering & Modernization Changes

1. **Security & Package Modernization (0 Advisories, 0 Warnings)**:
   - Upgraded `Magick.NET-Q16-HDRI-AnyCPU` `14.2.0` → `15.1.2` (eliminating 150+ ImageMagick CVEs and updating `ImageTranscodeCache` for `Magick.NET` 15 `MagickGeometry` aspect-ratio preservation).
   - Upgraded `Microsoft.Web.WebView2` `1.0.2903.40` → `1.0.4370.26` (plus MSBuild target removing unused `Microsoft.Web.WebView2.Wpf.dll` to resolve `MSB3277` `WindowsBase` conflicts).
   - Upgraded `MetadataExtractor` `2.8.1` → `2.10.0`, `Microsoft.Data.Sqlite` `8.0.11` → `10.0.5`, `Microsoft.NET.Test.Sdk` → `18.13.0`, `xunit` → `2.9.3`, `xunit.runner.visualstudio` → `3.1.5`.
   - Removed legacy 2014 `vendor/exiftool.exe` (v9.72 Perl binary), `ExifToolWrapper.cs`, root `packages/` binaries, unused `MessageBoxManager.cs` / `jsonFolder.cs`, legacy T4 `.tt` files, `<dpiAware>` manifest duplicates (`WFAC010`), and unused IE8/jQuery 1.11 assets in `RPS 4/data/`.
2. **Performance & Stability Fixes**:
   - Fixed a `StackOverflowException` freeze on screensaver exit caused by `MonitorOverlayForm.Dispose()` calling `_curtain.Close()` while owned by `_curtain`.
   - Consolidated `SettingsRepository` to single-connection startup, moved `purgeNotMatchingParentFolders` off the UI thread, lazy-loaded the folder tree in `config.js`, bypassed `Task.Run` hops for non-transcoded images, and replaced $O(N \log N)$ `ORDER BY RANDOM()` with $O(1)$ `LIMIT 1 OFFSET @skip` (~22–44% faster startup).
   - Fixed primary monitor clock key mismatch (`clock1` → `clockM1`), added `WS_EX_TOOLWINDOW` + `SetWindowPos(HWND_TOPMOST)` on `Monitor`, fixed 4K @ 300% `Config` window sizing, switched the HUD overlay to per-pixel alpha `UpdateLayeredWindow` with plain black filename text by default, added debounced auto-save + separate `Save`/`Close` buttons, and enabled live media index counts & background SMB indexing in Config mode.
   - Added runtime playback optimizations: dirty-checked `MonitorOverlayForm.OnHudTick()` (re-rendering the 4K HUD bitmap ~once per minute instead of every second), worker-thread-only `ThreadPriority.BelowNormal` in `FileNodes` (keeping UI/libmpv at normal process priority), parallel media preparation during fade-out, and `libmpv` kiosk startup trims (`load-scripts=no`, `ytdl=no`, `audio-display=no`).
   - Fixed Fade-to-Black premature reveal on 4K/SMB photos: `libmpv` fires `MPV_EVENT_FILE_LOADED` (`8`) at ~35–50 ms (demuxer header open), whereas decoding & presenting a 24–60 MP JPEG or SMB frame on D3D11 completes at `MPV_EVENT_PLAYBACK_RESTART` (`21`) (~500–1,200 ms). `MpvMediaView` now gates `FileLoaded` on generation-matched `COMMAND_REPLY` (`5`) → `FILE_LOADED` (`8`) → `PLAYBACK_RESTART` (`21`) + 35 ms VSync settle (with a 4,000 ms audio-only fallback and 12,000 ms NAS spin-up watchdog), and `Monitor` stops the slide timer during transitions so the full display interval begins at `OnMpvFileLoaded`.
   - Fixed SMB exit freeze & hidden `Delete` confirmation: `OnExit()` hides all monitors/overlays immediately via `HideImmediate()` and exits playback processes immediately via `Environment.Exit(0)`, `FileNodes.OnExitCleanUp()` uses non-blocking `FileDatabase.TryStoreAndClose(80ms)` instead of stalling on `_dbLock`, `Keys.Delete` drops `TopMost` while showing its owned confirmation dialog, and `RPS_SETTINGS_OVERRIDE` is kept in an ephemeral read layer so automated runs never overwrite saved `settings.sqlite` values.
   - Eliminated arrow-key navigation latency and 4K/HD MP4 frame drops on large (45,000+ file) SMB libraries and integrated Intel 4K GPUs:
     - Added `FileNodes_Path_NoCase` (`COLLATE NOCASE`) and `FileNodes_MetaIndexed` SQLite indexes, projected lightweight metadata columns into indexed `temp.Filter` (avoiding copying 50+ MB EXIF `all` blobs), synchronized `meta.sqlite` transactions under `_dbLock`, and throttled `FileNodes` background progress reporting to 750 ms off-UI-thread snapshots.
     - Switched `Monitor.showInfoOnMonitor` to synchronous UI-thread toast painting over a zero-copy persistent `CreateDIBSection`, removed synchronous SMB `File.Exists`/`File.GetAttributes` calls from `nextImage`/`previousImage` (pruning missing files asynchronously on `libmpv` `EndFile` errors), and converted `MpvMediaView.LoadMedia` property updates to non-blocking async FIFO `CommandAsync(..., "set", ...)` calls.
     - Tuned `MpvMediaView` (`d3d11-flip=yes`, `hwdec=d3d11va`, `hwdec-codecs=all`, `vd-lavc-dr=yes`, `video-sync=audio`, `interpolation=no`, `hdr-compute-peak=no`, `fbo-format=rgba8` on SDR, bilinear GPU scalers) and parked `FadeCurtainForm` at `1×1` while transparent, achieving full `59.94 fps` (`0` decoder drops) on `3840×2160` H.264 MP4 over SMB.
3. **Opt-In Idle TV Mode**:
   - Added `RPS.IdleTv` (`IdleTvLayoutPlanner`, `IdleTvBackdropComposer`, `OpenMeteoClient`, `IdleTvWeatherService`, `IdleTvPanelState`), `IdleTvPanelRenderer`, the **Idle TV Mode** tab in Settings (with live **Test weather & location** button), and 18 dedicated unit & visual/timing tests.

---

## 7. Environment Variables Reference

| Variable | Purpose |
|---|---|
| `RPS_APPDATA_DIR` | Redirects all SQLite DBs (`settings.sqlite`, `store.sqlite`, `meta.sqlite`), `WebView2` profile, `MediaCache`, and debug logs into an isolated sandbox directory. |
| `RPS_LIBMPV_PATH` | Explicit file or directory path to 64-bit `libmpv-2.dll` (resolved via `NativeLibrary.SetDllImportResolver`). |
| `RPS_DEFAULT_FOLDERS` | Overrides initial default media folders when `settings.sqlite` is first created in a fresh sandbox. |
| `RPS_SETTINGS_OVERRIDE` | Semicolon-delimited `key=value;key2=value2` overrides applied on top of loaded settings (ideal for sandbox scenario testing). |
| `RPS_PROFILE_LOG` | Optional file path; when set, `StartupProfiler.Mark(...)` appends millisecond startup timestamps. |
| `RPS_ARTIFACT_DIR` | Optional directory path; when set during `dotnet test`, `IdleTvVisualPreviewTests` writes full 1080p & 4K offscreen Idle TV PNG renders. |
