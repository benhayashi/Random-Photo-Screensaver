# AGENTS.md — AI Model & Contributor Handoff Guide

This file provides immediate context for AI coding assistants (Claude, GPT/Codex, Gemini, Cursor, etc.) and engineers working on **Random Photo Screensaver 5 (`modernize` branch)**.

For deep architectural details, SQLite schemas, RPC contracts, and historical design decisions, read **[ARCHITECTURE_AND_HANDOFF.md](ARCHITECTURE_AND_HANDOFF.md)**.

---

## 1. Quick Project Summary

- **What it is**: A modernized Windows 10/11 photo & video slideshow screensaver (`RPS5.exe` + `Random Photo Screensaver.scr` launcher stub).
- **Target Framework**: `net8.0-windows10.0.19041.0` (Windows Forms + `PerMonitorV2` HiDPI + WebView2 + native 64-bit `libmpv-2.dll` Direct3D 11 `gpu-next`).
- **Primary Target Hardware Profile**: Tested and tuned for high-DPI 4K displays (including 75" 4K TVs at **300% Windows scaling / 288 DPI**), Intel / discrete GPUs with D3D11VA hardware video decoding, HDR10/SDR displays, and large local or **SMB network share** media libraries.

---

## 2. Build & Test Commands

> **Note on this Windows host**: If `dotnet` or `git` is not yet in the current shell's `PATH`, `.NET 8 SDK` is installed at `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe` and `MinGit` is in user `PATH`.

```powershell
# Restore, build (expect 0 warnings, 0 errors), and run xUnit test suite
dotnet restore "RPS 4.sln"
dotnet build "RPS 4.sln" -c Release
dotnet test "RPS.Tests/RPS.Tests.csproj" -c Release
```

### Hermetic Sandbox Testing (Do NOT pollute `%LOCALAPPDATA%`)
Always set `RPS_APPDATA_DIR` when running `RPS5.exe` during automated or manual testing so you do not overwrite the host user's live `%LOCALAPPDATA%\Random Photo Screensaver` databases:

```powershell
$env:RPS_APPDATA_DIR = "$PWD\.test-env\appdata"
$env:RPS_LIBMPV_PATH = "$PWD\.test-env\libmpv\libmpv-2.dll"
$env:RPS_DEFAULT_FOLDERS = "$PWD\.test-env\media"
```
Convenience launchers in `.test-env/` (gitignored):
- `.test-env\run-sandbox-config.cmd` — Opens Settings UI (`/c`) in sandbox.
- `.test-env\run-sandbox-screensaver.cmd` — Runs fullscreen slideshow (`/s`) in sandbox.
- `.test-env\run-sandbox.ps1 -Mode Config|Screensaver [-Wait]` — PowerShell launcher.

---

## 3. Critical Architectural Invariants (Read Before Editing)

1. **`PerMonitorV2` Physical Pixel Coordinates (`Config.cs`, `Monitor.cs`)**:
   - The app runs in `HighDpiMode.PerMonitorV2`. `Screen.WorkingArea` and `Form.Bounds` are in **physical pixels**, NOT 96-DPI logical DIPs.
   - Never clamp window sizes to unscaled constants (e.g., `1220x860` physical pixels is tiny at 300% scaling / `288 DPI`). Always scale logical DIP targets by `DeviceDpi / 96.0` via `Config.CalculateWindowBounds`.
   - Do **not** re-add `<dpiAware>` or `<dpiAwareness>` to `App.manifest` (causes `WFAC010` compiler warnings; `.csproj` `<ApplicationHighDpiMode>PerMonitorV2</ApplicationHighDpiMode>` handles it).
2. **Overlay Z-Order & Disposal (`MonitorOverlayForm.cs`)**:
   - Each fullscreen `Monitor` owns a `FadeCurtainForm` (`_curtain`, pure black `Opacity` 0..1, parked at `1×1` when transparent so Windows DWM does not composite an invisible 4K layered surface over `libmpv` during 60fps video playback), which owns `MonitorOverlayForm` (a click-through `WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE` per-pixel alpha HUD backed by a persistent top-down 32-bit `CreateDIBSection` + Win32 `UpdateLayeredWindow`).
   - **Never** call `_curtain.Close()` inside `MonitorOverlayForm.Dispose()` while `Owner == _curtain`; detach `Owner = null` and guard with `_disposed` to prevent WinForms `WM_CLOSE` infinite recursion (`StackOverflowException`).
   - All three HUD elements (Filename, EXIF Quick Metadata, and Database Index Progress) share a unified font size and style (`filenameOverlayStyle` defaults to `"white_shadow"` — crisp white text with a subtle drop shadow and no background box; also supports `white_plain`, `black_plain`, `frosted_dark`, `frosted_light`).
3. **Single-Instance Mutex & Live Indexing Between `/c` and `/s` (`RPS.cs`, `Config.cs`, `FileNodes.cs`)**:
   - Only playback modes (`/s`, `/w`) acquire `Local\RPS_Screensaver_SingleInstance`. Config (`/c`) and Preview (`/p`) intentionally do **not** hold that mutex.
   - In `/c` mode, `Config` runs background indexing via `FileNodes` only while `Screensaver.IsScreensaverPlaybackRunning()` is `false`, and releases/flushes its DB handles (`ReleaseConfigIndexer()`) before spawning `RPS5.exe /s` for **Test Screensaver**. While `/s` is active, `/c` reads live counts from disk via `FileDatabase.QueryDiskIndexSnapshot`.
   - `FileNodes` uses an in-memory SQLite mirror for `store.sqlite` (`DBConnector` `keepInMemory = true`) and must checkpoint via `fileDatabase.storePersistant()` every 250 files / 3 seconds and at the end of `processFolders()` & `processMetadata()` so SMB network share scans persist promptly to disk.
4. **No External Perl `exiftool.exe`**:
   - Legacy 32-bit `vendor/exiftool.exe` (2014 v9.72) was removed. Reading uses `MediaMetadataReader` (`MetadataExtractor` + `Magick.NET` ping fallback); writing EXIF Orientation and Star Ratings uses `MediaMetadataWriter` (lossless JPEG `APP1` EXIF splicing + `Magick.NET` `ExifProfile` fallback).
5. **`Magick.NET` 15 Aspect-Ratio Resize**:
   - In `Magick.NET` 15+, always pass `new MagickGeometry(w, h) { IgnoreAspectRatio = false }` to `MagickImage.Resize(...)` (see `ImageTranscodeCache.cs`) so portrait/landscape images are never stretched square.
6. **WinForms WebView2 Reference Exclusion**:
   - Both `RPS 4.csproj` and `RPS.Tests.csproj` include the `RemoveUnusedWebView2Wpf` MSBuild target to strip `Microsoft.Web.WebView2.Wpf.dll`, preventing `MSB3277` `WindowsBase` assembly conflict warnings.
7. **Idle TV Mode (`IdleTv/`, `IdleTvPanelRenderer.cs`)**:
   - **Opt-in only**: `idleTvMode` defaults to `"false"` and performs **zero network requests** while disabled.
   - When enabled, `MonitorOverlayForm` polls `IdleTvPanelState` once per second via `OnHudTick()`, relying on record value-equality so the 4K ARGB surface only re-renders when displayed text/shift actually changes (~once per minute, plus a 10-minute 3×3 pixel-shift grid for OLED/TV burn-in protection).
   - `IdleTvBackdropComposer` performs Gaussian blur and brightness/saturation modulation on the small `256 px` working buffer *before* bilinear (`FilterType.Triangle`) upscaling so 4K (`3840×2160`) ambient frames compose fast enough to hide inside the fade transition.
   - `IdleTvPanelRenderer.DrawScrim` uses a localized radial corner `PathGradientBrush` (avoiding GDI+ `LinearGradientBrush` tile-wrap seam lines across the image).
8. **`libmpv` Transition Frame Readiness, Instant Arrow Navigation, & 4K Video Pipeline (`MpvMediaView.cs`, `Monitor.cs`, `FileDatabase.cs`, `AppConfig.cs`)**:
   - `libmpv` emits `MPV_EVENT_FILE_LOADED` (`8`) as soon as the demuxer opens (~35–50 ms), **hundreds of milliseconds before** a 24–60 MP JPEG or SMB video frame is decoded and presented on D3D11 (`MPV_EVENT_PLAYBACK_RESTART` = `21` at ~500–1,200 ms). `MpvMediaView` MUST gate `FileLoaded` on generation-matched `MPV_EVENT_COMMAND_REPLY` (`5`) → `MPV_EVENT_FILE_LOADED` (`8`) → `MPV_EVENT_PLAYBACK_RESTART` (`21`) + 40 ms VSync settle (with a `4000 ms` fallback only for audio-less/video-less edge cases, never `<1000 ms`), and `Monitor.showImage` stops `timer` until `OnMpvFileLoaded` restarts the display interval.
   - **Zero UI-thread blocking on navigation**: `Monitor.showInfoOnMonitor` renders `>>` / `<<` synchronously on the UI thread; `Monitor.nextImage` / `previousImage` must never call synchronous `File.Exists` / `File.GetAttributes` over SMB (missing files are pruned asynchronously on `EndFile` errors); `MpvMediaView.LoadMedia` uses async FIFO commands (`CommandAsync(..., "set", ...)`), never synchronous `mpv_set_property_string`; `FileNodes` throttles `ReportProgress` to 750 ms off-UI-thread snapshots; and `FileNodes` maintains `COLLATE NOCASE` + `metainfoindexed` SQLite indexes for 45,000+ file libraries.
   - **Full-framerate 4K/HD MP4 on integrated GPUs**: `BuildColorAndPlaybackOptions` uses `vo=gpu-next`, `gpu-api=d3d11`, `d3d11-flip=yes`, `hwdec=d3d11va` (`hwdec-codecs=all`, `vd-lavc-dr=yes`), `video-sync=audio`, `interpolation=no`, `hdr-compute-peak=no`, `fbo-format=rgba8` on SDR (`rgba16f` on HDR), and hardware bilinear scalers so integrated Intel GPUs sustain 4K 59.94 fps without shader/bandwidth drops.
   - `RPS_SETTINGS_OVERRIDE` in `AppConfig` MUST remain in `_envOverrides` (ephemeral read overlay) and never mutate `_values` (`All`), otherwise `OnExit() -> SaveConfig()` would overwrite the user's saved `settings.sqlite`.
