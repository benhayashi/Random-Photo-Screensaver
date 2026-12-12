using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace RPS.Configuration
{
    /// <summary>
    /// Strongly-typed configuration model backed by a key-value dictionary
    /// compatible with RPS 4 settings.sqlite persistence.
    /// </summary>
    public class AppConfig
    {
        public const string CurrentSchemaVersion = "5.0";

        public static readonly string[] DefaultImageExtensions =
        {
            ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp",
            ".heic", ".heif", ".avif", ".jxl", ".tif", ".tiff", ".jxr", ".svg"
        };

        public static readonly string[] DefaultVideoExtensions =
        {
            ".mp4", ".mkv", ".mov", ".wmv", ".avi", ".webm",
            ".m4v", ".mpeg", ".mpg", ".ts", ".m2ts", ".3gp"
        };

        public static readonly string[] DefaultRawExtensions =
        {
            ".arw", ".bay", ".bmq", ".cr2", ".cr3", ".crw", ".cs1", ".dc2",
            ".dcr", ".dng", ".fff", ".k25", ".kdc", ".mos", ".mrw", ".nef",
            ".nrw", ".orf", ".pef", ".raf", ".rdc", ".rw2", ".sr2", ".srf",
            ".srw", ".x3f"
        };

        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _envOverrides = new(StringComparer.OrdinalIgnoreCase);

        public AppConfig()
        {
            ApplyDefaults();
        }

        public AppConfig(IDictionary<string, string> loadedValues)
        {
            ApplyDefaults();
            if (loadedValues != null)
            {
                foreach (var kvp in loadedValues)
                {
                    if (!string.IsNullOrEmpty(kvp.Key))
                    {
                        _values[kvp.Key] = kvp.Value ?? string.Empty;
                    }
                }
                MigrateFromLegacyIfNeeded(loadedValues);
            }
        }

        public void ApplyDefaults()
        {
            string defaultFolders = Environment.GetEnvironmentVariable("RPS_DEFAULT_FOLDERS");
            if (string.IsNullOrWhiteSpace(defaultFolders))
            {
                defaultFolders = string.Join(Environment.NewLine, new[]
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                    Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
                }.Where(p => !string.IsNullOrWhiteSpace(p)));
            }

            string defaultRawCache = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppSettings.Name,
                "rawCache.RPS");

            _values["schemaVersion"] = CurrentSchemaVersion;
            _values["folders"] = defaultFolders;
            _values["excludedSubfolders"] = string.Empty;
            _values["excludeAllSubfolders"] = "false";
            _values["watchFolders"] = "true";
            _values["ignoreHiddenFiles"] = "true";
            _values["ignoreHiddenFolders"] = "true";

            // Slideshow & Fade-to-Black defaults
            _values["timeout"] = "10";
            _values["timeoutMax"] = "20";
            _values["variableTimeout"] = "true";
            _values["syncScreens"] = "true";
            _values["order"] = "1"; // 1 = Random, 0 = Sequential
            _values["sortBy"] = "created";
            _values["sortDirection"] = "asc";
            _values["backgroundImage"] = "false";
            _values["imageShadow"] = "false";
            _values["backgroundColour"] = "#000000";
            _values["transitionMode"] = "fade_to_black";
            _values["transitionDurationMs"] = "1200";
            _values["useTransitions"] = "false"; // Additional transitions disabled by default
            _values["useTransitionsOnInput"] = "false";
            _values["rememberLast"] = "10";
            _values["maxHistory"] = "10000";
            _values["debugLog"] = "false";

            // Filters & Orientation
            _values["useFilter"] = "false";
            _values["filter"] = string.Empty;
            _values["filters"] = string.Empty;
            _values["filterNrLines"] = "0";
            _values["orientationFilter"] = "all"; // all | landscape | portrait | square | match_monitor | custom_ratio
            _values["minAspectRatio"] = "0";
            _values["maxAspectRatio"] = "0";

            // Media & Codecs
            _values["fitTo"] = "contain";
            _values["stretchSmallImages"] = "false";
            _values["exifRotate"] = "true";
            _values["stretchSmallVideos"] = "false";
            _values["showControls"] = "false";
            _values["videosLoop"] = "true";
            _values["videosMute"] = "true";
            _values["videosPlay"] = "clip"; // clip | entire
            _values["maxVideoClipSeconds"] = "30";
            _values["hwDecode"] = "true";
            _values["imageExtensions"] = string.Join(" ", DefaultImageExtensions);
            _values["videoExtensions"] = string.Join(" ", DefaultVideoExtensions);
            _values["rawExtensions"] = string.Join(" ", DefaultRawExtensions);
            _values["rawUseConverter"] = "true"; // Built-in Magick.NET decoder
            _values["rawFolder"] = defaultRawCache;
            _values["rawSubfolder"] = "rawCache.rps";
            _values["rawLocation"] = "separate";
            _values["rawCacheSize"] = "monitor";

            // Display, 4K Scaling & HDR/SDR System Options
            _values["hdrMode"] = "auto"; // auto | sdr | hdr
            _values["hdrToneMapping"] = "bt.2446a"; // bt.2446a | spline | st2094-40 | hable
            _values["sdrWhiteNits"] = "0"; // 0 = auto from Windows SDR brightness slider
            _values["uiScalePercent"] = "0"; // 0 = auto PerMonitorV2
            _values["uiTheme"] = "dark"; // dark | light

            // Multi-monitor & Wallpaper
            _values["mmImages"] = "different"; // different | same | slide
            _values["stretchPanoramas"] = "false";
            _values["stretchPanoramaTolerance"] = "25";
            _values["wallpaperChange"] = "never";
            _values["wallpaperStretchSmall"] = "false";
            _values["wallpaperFitTo"] = "contain";
            _values["wallpaperBackgroundImage"] = "true";
            _values["wallpaperBackgroundColour"] = "#000000";
            _values["wallpaperFilenames"] = "false";
            _values["wallpaperSource"] = "current";
            _values["wallpaperSourceFilterValue"] = string.Empty;
            _values["wallpaperSourceFilterSQL"] = string.Empty;
            _values["wallpaperLastChange"] = DateTime.MinValue.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            // Metadata & HUD
            _values["filenameOverlayStyle"] = "white_shadow"; // white_shadow | white_plain | black_plain | frosted_dark | frosted_light

            // Idle TV mode (OFF by default; opt-in ambient photo display with clock + weather)
            _values["idleTvMode"] = "false";
            _values["idleTvIntervalSeconds"] = "120";
            _values["idleTvFillMode"] = "smart"; // smart | blur | cover | contain
            _values["idleTvIncludeVideos"] = "false";
            _values["idleTvFadeMs"] = "1800";
            _values["idleTvShowClock"] = "true";
            _values["idleTvClockFormat"] = "auto"; // auto | 12 | 24
            _values["idleTvShowDate"] = "true";
            _values["idleTvCorner"] = "bottom_right"; // bottom_right | bottom_left
            _values["idleTvScrim"] = "true";
            _values["idleTvShowWeather"] = "true";
            _values["idleTvLocationQuery"] = string.Empty; // city name or "lat,lon"; empty = approximate location from IP
            _values["idleTvTempUnit"] = "auto"; // auto | c | f
            _values["quickMetadata"] = "<#{ExposureTime} | #><#{FNumber} | #><#{ISO} | #><#{FocalLength}#>";
            _values["saveExifOnRotation"] = "true";
            _values["backupExifOnRotation"] = "true";
            _values["saveExifRating"] = "true";
            _values["backupOnExifRating"] = "true";

            // Input & Updates
            _values["mouseSensitivity"] = "medium";
            _values["ignoreMouseClick"] = "false";
            _values["browseMouse"] = "false";
            _values["onlyEscapeExits"] = "false";
            _values["closeAfterImageLocate"] = "false";
            _values["externalEditor"] = string.Empty;
            _values["deleteKey"] = "true";
            _values["deleteKeyConfirmation"] = "true";
            _values["checkUpdates"] = "notify";
            _values["ignoreUpdate"] = "false";
            _values["ignoreVersion"] = string.Empty;
            _values["sequentialStartImageId"] = "-1";
            _values["randomStartImages"] = string.Empty;
        }

        /// <summary>
        /// Upgrades legacy RPS 4 settings in-place without losing user folders, filters, or monitor settings.
        /// </summary>
        private void MigrateFromLegacyIfNeeded(IDictionary<string, string> loaded)
        {
            if (loaded.TryGetValue("schemaVersion", out var ver) && ver == CurrentSchemaVersion)
                return;

            // Merge modern image extensions into existing list
            var imgExts = ParseExtensionList(GetString("imageExtensions"));
            foreach (var ext in DefaultImageExtensions)
                imgExts.Add(ext);
            _values["imageExtensions"] = string.Join(" ", imgExts.OrderBy(e => e));

            // Merge modern video extensions into existing list
            var vidExts = ParseExtensionList(GetString("videoExtensions"));
            foreach (var ext in DefaultVideoExtensions)
                vidExts.Add(ext);
            _values["videoExtensions"] = string.Join(" ", vidExts.OrderBy(e => e));

            // Disable legacy IE/jQuery additional transitions by default on v4->v5 upgrade
            _values["useTransitions"] = "false";
            _values["transitionMode"] = "fade_to_black";
            if (!loaded.ContainsKey("backgroundColour") ||
                string.Equals(loaded["backgroundColour"], "#c9daf8", StringComparison.OrdinalIgnoreCase))
            {
                _values["backgroundColour"] = "#000000";
            }

            _values["schemaVersion"] = CurrentSchemaVersion;
        }

        public static HashSet<string> ParseExtensionList(string raw)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(raw)) return set;

            foreach (var token in raw.Split(new[] { ' ', ',', ';', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var normalized = token.Trim().ToLowerInvariant();
                if (!normalized.StartsWith('.'))
                    normalized = "." + normalized;
                set.Add(normalized);
            }
            return set;
        }

        public IReadOnlyDictionary<string, string> All => _values;

        /// <summary>
        /// Applies ephemeral <c>RPS_SETTINGS_OVERRIDE</c> ("key=value;key2=value2") on top of loaded settings for reads,
        /// without mutating <see cref="All"/> so temporary test overrides are never written back to settings.sqlite on exit.
        /// </summary>
        public void ApplyEnvironmentOverrides()
        {
            _envOverrides.Clear();
            string raw = Environment.GetEnvironmentVariable("RPS_SETTINGS_OVERRIDE");
            if (string.IsNullOrWhiteSpace(raw)) return;

            foreach (string pair in raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                string key = pair.Substring(0, eq).Trim();
                if (key.Length == 0) continue;
                _envOverrides[key] = pair.Substring(eq + 1).Trim();
            }
        }

        public bool ContainsKey(string key) => _envOverrides.ContainsKey(key) || _values.ContainsKey(key);

        public string GetString(string key, string fallback = "")
        {
            if (_envOverrides.TryGetValue(key, out var ov) && ov != null) return ov;
            return _values.TryGetValue(key, out var val) && val != null ? val : fallback;
        }

        public void Set(string key, object value)
        {
            if (string.IsNullOrEmpty(key)) return;
            _envOverrides.Remove(key);
            _values[key] = value?.ToString() ?? string.Empty;
        }

        public bool GetBool(string key, bool fallback = false)
        {
            string raw = GetString(key, null);
            if (string.IsNullOrWhiteSpace(raw))
                return fallback;

            return raw.Trim().ToLowerInvariant() switch
            {
                "true" or "1" or "yes" or "checked" => true,
                "false" or "0" or "no" => false,
                _ => fallback
            };
        }

        public int GetInt(string key, int fallback = 0)
        {
            string raw = GetString(key, null);
            if (!string.IsNullOrEmpty(raw) &&
                int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
            return fallback;
        }

        public double GetDouble(string key, double fallback = 0.0)
        {
            string raw = GetString(key, null);
            if (!string.IsNullOrEmpty(raw) &&
                double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
            return fallback;
        }

        public HashSet<string> GetImageExtensions() => ParseExtensionList(GetString("imageExtensions"));
        public HashSet<string> GetVideoExtensions() => ParseExtensionList(GetString("videoExtensions"));
        public HashSet<string> GetRawExtensions() => ParseExtensionList(GetString("rawExtensions"));

        public bool IsVideoFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var ext = Path.GetExtension(path);
            return !string.IsNullOrEmpty(ext) && GetVideoExtensions().Contains(ext);
        }

        public bool IsRawFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var ext = Path.GetExtension(path);
            return !string.IsNullOrEmpty(ext) && GetRawExtensions().Contains(ext);
        }

        public bool IsAllowedMediaFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var ext = Path.GetExtension(path);
            if (string.IsNullOrEmpty(ext)) return false;
            if (GetImageExtensions().Contains(ext)) return true;
            if (GetVideoExtensions().Contains(ext)) return true;
            if (GetBool("rawUseConverter") && GetRawExtensions().Contains(ext)) return true;
            return false;
        }

        public IReadOnlyList<string> GetFoldersList()
        {
            return GetString("folders")
                .Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public IReadOnlyList<string> GetExcludedSubfoldersList()
        {
            return GetString("excludedSubfolders")
                .Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim().ToLowerInvariant())
                .Where(s => s.Length > 0)
                .Distinct()
                .ToList();
        }

        public void EnsureMonitorDefaults(int monitorIndex)
        {
            string suffix = "M" + (monitorIndex + 1);
            if (!_values.ContainsKey("showFilename" + suffix)) _values["showFilename" + suffix] = "false";
            if (!_values.ContainsKey("showQuickMetadata" + suffix)) _values["showQuickMetadata" + suffix] = "false";
            if (!_values.ContainsKey("showIndexProgress" + suffix)) _values["showIndexProgress" + suffix] = "false";
            if (!_values.ContainsKey("clock" + suffix)) _values["clock" + suffix] = "none";
            if (!_values.ContainsKey("clockFormat" + suffix)) _values["clockFormat" + suffix] = "HH:mm";
        }
    }
}
