# Random Photo Screensaver 5 (Modernized .NET 8 Edition)

Random Photo Screensaver (RPS 5) is a modernized Windows 10/11 photo & video slideshow screensaver built on **.NET 8**, **Direct3D 11 (`libmpv`)**, **WebView2**, **Magick.NET (HDRI)**, and **Microsoft.Data.Sqlite**.

> **AI / Contributor Handoff**: See **[AGENTS.md](AGENTS.md)** for quick build/sandbox rules and invariants, and **[ARCHITECTURE_AND_HANDOFF.md](ARCHITECTURE_AND_HANDOFF.md)** for the complete technical architecture, SQLite schemas, JSON-RPC contract, and modernization changelog.

## Highlights

- **Hardware-Accelerated D3D11 Playback (`libmpv-2.dll`)**: Smooth native-framerate video & high-resolution photo rendering with D3D11VA hardware decoding, HDR10/HLG/Dolby Vision desktop passthrough, and automatic HDR-to-SDR tone-mapping (`BT.2446a`, `Spline`, `ST.2094-40`, `Hable`).
- **Modern Formats**: Built-in decoding for JPEG, PNG, WebP, GIF, BMP, TIFF, SVG, **HEIC/HEIF**, **AVIF**, **JPEG XL (`.jxl`)**, **JPEG XR**, Camera RAW (`.cr2`, `.cr3`, `.nef`, `.arw`, `.dng`, etc.), and modern video containers (`.mp4`, `.mkv`, `.mov`, `.webm`, `.avi`, `.wmv`, `.m2ts`).
- **4K / 300% HiDPI & Modern Settings UI**: DPI-scaled WebView2 Settings UI (`PerMonitorV2`), debounced auto-save with dedicated **Save** & **Close** controls, live background folder/SMB indexing status, hardware-composited Fade-to-Black transitions, and a per-pixel alpha layered 4K HUD (defaulting to plain black filename text with no inverse background).
- **Opt-In "Idle TV Mode" (Google TV / Immich Kiosk Style)**: Optional ambient TV display mode (off by default) featuring long steady photo intervals, smart screen-fill (top-biased cover when crop is small, or full photo centered over a softly blurred, darkened copy of itself), OLED burn-in pixel shift, and a bottom-corner clock, date, and keyless local weather display (via Open-Meteo).
- **Fast In-Process Metadata & Lossless EXIF Editing**: Rapid indexing via `MetadataExtractor` + `Magick.NET` and `<2 ms` lossless JPEG `APP1` EXIF orientation & star-rating updates (no external Perl `exiftool.exe` dependency).

## Project Structure

- **`RPS 4/` (`RPS5.exe`)**: Core screensaver, WebView2 settings UI (`data/config.html`), SQLite media/metadata index, D3D11 `MpvMediaView`, and per-pixel alpha HUD overlay.
- **`RPS Launcher/` (`RPSLauncher.exe` / `Random Photo Screensaver.scr`)**: Lightweight single-file `.scr` stub for `C:\Windows\System32`.
- **`RPS.Tests/`**: Automated xUnit test suite covering config/database migrations, SQL orientation/aspect filters, HDR/libmpv options, lossless EXIF editing, AVIF transcoding, per-pixel alpha HUD rendering, 4K DPI sizing, live disk index snapshots, and sandboxed `libmpv` playback.
- **`installer/`**: WiX v5 MSI (`Package.wxs`) and Inno Setup EXE (`setup.iss`) definitions.

## Building & Testing Locally

### Prerequisites
- Windows 10 (19041+) or Windows 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Microsoft Edge WebView2 Runtime (preinstalled on Windows 11)
- 64-bit `libmpv-2.dll` (placed next to `RPS5.exe` or referenced via `RPS_LIBMPV_PATH`)

### Build & Run Automated Tests
```powershell
dotnet restore "RPS 4.sln"
dotnet build "RPS 4.sln" -c Release
dotnet test "RPS.Tests/RPS.Tests.csproj" -c Release
```

### Isolated Sandbox Testing
Set `RPS_APPDATA_DIR` and `RPS_LIBMPV_PATH` (or run `.test-env\run-sandbox-config.cmd` / `.test-env\run-sandbox-screensaver.cmd`) to test `RPS5.exe` in a completely isolated environment without modifying `%LOCALAPPDATA%\Random Photo Screensaver`:
```powershell
$env:RPS_APPDATA_DIR = "$PWD\.test-env\appdata"
$env:RPS_LIBMPV_PATH = "$PWD\.test-env\libmpv\libmpv-2.dll"
& ".\RPS 4\bin\Release\net8.0-windows10.0.19041.0\RPS5.exe" /c
```

## License

Copyright (C) 2005-2026 Marijn Kampf & Contributors.
Distributed under the [GNU General Public License v3.0](License.txt).
