using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using RPS.Database;
using RPS.IdleTv;
using RPS.Media;

namespace RPS
{
    public partial class Config : Form
    {
        public enum Order { Random = 1, Sequential = 0 }

        private readonly Screensaver screensaver;
        private readonly Dictionary<string, string> _trackChanges = new(StringComparer.OrdinalIgnoreCase);
        private readonly System.Windows.Forms.Timer _autoSaveTimer;
        private readonly System.Windows.Forms.Timer _rescanTimer;
        private bool _hasUnsavedChanges;
        private bool _pendingHiddenPurge;
        private string _lastSavedAt = string.Empty;
        private static readonly HashSet<string> WatchedKeysSet = new(StringComparer.OrdinalIgnoreCase)
        {
            "folders", "excludedSubfolders", "excludeAllSubfolders",
            "ignoreHiddenFiles", "ignoreHiddenFolders",
            "imageExtensions", "videoExtensions", "rawExtensions", "rawUseConverter"
        };
        private static readonly string[] WatchedKeys =
        {
            "folders", "excludedSubfolders", "excludeAllSubfolders",
            "ignoreHiddenFiles", "ignoreHiddenFolders",
            "imageExtensions", "videoExtensions", "rawExtensions", "rawUseConverter"
        };

        public Config(Screensaver screensaver)
        {
            this.screensaver = screensaver;
            InitializeComponent();

            _autoSaveTimer = new System.Windows.Forms.Timer { Interval = 300 };
            _autoSaveTimer.Tick += (_, _) => FlushPendingSave();

            _rescanTimer = new System.Windows.Forms.Timer { Interval = 650 };
            _rescanTimer.Tick += (_, _) => TriggerConfigBackgroundRescan();

            FormClosed += (_, _) =>
            {
                _autoSaveTimer.Dispose();
                _rescanTimer.Dispose();
            };

            Load += (_, _) => ClampWindowToScreen();
            ClampWindowToScreen();
            _ = InitializeWebViewAsync();
        }

        private void ScheduleAutoSave()
        {
            _hasUnsavedChanges = true;
            _autoSaveTimer.Stop();
            _autoSaveTimer.Start();
        }

        public void FlushPendingSave(bool forceWrite = false)
        {
            _autoSaveTimer.Stop();
            if (!_hasUnsavedChanges && !forceWrite) return;
            _hasUnsavedChanges = false;
            screensaver.SaveConfig();
            _lastSavedAt = DateTime.Now.ToString("HH:mm:ss");
        }

        private void ScheduleConfigRescan(bool hiddenPolicyChanged = false)
        {
            if (screensaver.action != Screensaver.Actions.Config) return;
            if (hiddenPolicyChanged) _pendingHiddenPurge = true;
            _rescanTimer.Stop();
            _rescanTimer.Start();
        }

        private void TriggerConfigBackgroundRescan()
        {
            _rescanTimer.Stop();
            if (screensaver.action != Screensaver.Actions.Config || IsDisposed) return;
            if (Screensaver.IsScreensaverPlaybackRunning()) return;

            bool hadFileNodes = screensaver.fileNodes != null;
            screensaver.EnsureConfigIndexerStarted();
            if (screensaver.fileNodes == null) return;

            if (_pendingHiddenPurge)
            {
                _pendingHiddenPurge = false;
                screensaver.fileNodes.purgeMediaDatabase();
            }

            if (hadFileNodes)
            {
                screensaver.fileNodes.restartBackgroundWorkerImageFolder();
            }
        }

        private MediaIndexSnapshot ReadCurrentIndexSnapshot(bool throwOnInvalidFilterSql = false)
        {
            bool playbackRunning = Screensaver.IsScreensaverPlaybackRunning();
            if (screensaver.fileNodes != null && !playbackRunning)
            {
                if (throwOnInvalidFilterSql)
                {
                    screensaver.fileNodes.ApplyEffectiveFilter();
                }
                int total = Math.Max(0, screensaver.fileNodes.fileDatabase.nrImagesInDB());
                int filtered = Math.Max(0, screensaver.fileNodes.fileDatabase.nrImagesFilter());
                return new MediaIndexSnapshot
                {
                    TotalCount = total,
                    FilterCount = filtered,
                    PendingMetadataCount = screensaver.fileNodes.IsIndexing ? screensaver.fileNodes.PendingMetadataCount : 0,
                    IsIndexing = screensaver.fileNodes.IsIndexing
                };
            }

            int monW = Screen.PrimaryScreen?.Bounds.Width ?? 1920;
            int monH = Screen.PrimaryScreen?.Bounds.Height ?? 1080;
            var disk = FileDatabase.QueryDiskIndexSnapshot(
                screensaver.appConfig,
                monW,
                monH,
                throwOnInvalidFilterSql: throwOnInvalidFilterSql);

            return new MediaIndexSnapshot
            {
                TotalCount = disk.TotalCount,
                FilterCount = disk.FilterCount,
                PendingMetadataCount = disk.PendingMetadataCount,
                IsIndexing = playbackRunning && disk.PendingMetadataCount > 0
            };
        }

        public static Rectangle CalculateWindowBounds(Rectangle workingArea, int deviceDpi)
        {
            double dpiScale = Math.Max(1.0, (deviceDpi > 0 ? deviceDpi : 96) / 96.0);
            int targetW = (int)Math.Round(1260 * dpiScale);
            int targetH = (int)Math.Round(900 * dpiScale);

            int maxW = Math.Max(320, (int)Math.Round(workingArea.Width * 0.94));
            int maxH = Math.Max(240, (int)Math.Round(workingArea.Height * 0.92));

            int minW = Math.Min(maxW, (int)Math.Round(760 * dpiScale));
            int minH = Math.Min(maxH, (int)Math.Round(560 * dpiScale));

            int w = Math.Clamp(targetW, minW, maxW);
            int h = Math.Clamp(targetH, minH, maxH);

            int x = workingArea.Left + Math.Max(0, (workingArea.Width - w) / 2);
            int y = workingArea.Top + Math.Max(0, (workingArea.Height - h) / 2);
            return new Rectangle(x, y, w, h);
        }

        private void ClampWindowToScreen()
        {
            var area = Screen.FromControl(this).WorkingArea;
            var bounds = CalculateWindowBounds(area, DeviceDpi);
            double dpiScale = Math.Max(1.0, (DeviceDpi > 0 ? DeviceDpi : 96) / 96.0);
            MinimumSize = new Size(
                Math.Min(bounds.Width, (int)Math.Round(760 * dpiScale)),
                Math.Min(bounds.Height, (int)Math.Round(560 * dpiScale)));
            Bounds = bounds;
        }

        private async Task InitializeWebViewAsync()
        {
            try
            {
                StartupProfiler.Mark("Config: InitializeWebViewAsync start");
                string userDataDir = Path.Combine(Constants.getLocalAppDataFolder(), "WebView2");
                Directory.CreateDirectory(userDataDir);
                var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
                StartupProfiler.Mark("Config: CoreWebView2Environment.CreateAsync done");
                await webView.EnsureCoreWebView2Async(env);
                StartupProfiler.Mark("Config: EnsureCoreWebView2Async done");

                string dataDir = Path.GetDirectoryName(Constants.getDataFolder(Constants.ConfigHtmlFile))
                    ?? Path.Combine(AppContext.BaseDirectory, Constants.DataFolder);

                webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "app.rps",
                    dataDir,
                    CoreWebView2HostResourceAccessKind.Allow);

                webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
                ApplyUiScale(screensaver.appConfig.GetInt("uiScalePercent", 0));
                webView.Source = new Uri("https://app.rps/config.html");
                StartupProfiler.Mark("Config: WebView2 Source set");
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "WebView2 Runtime is required for the settings UI.\n\n" + ex.Message,
                    AppSettings.Name,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        private void ApplyUiScale(int scalePercent)
        {
            if (webView == null) return;
            webView.ZoomFactor = scalePercent > 0 ? Math.Clamp(scalePercent, 75, 300) / 100.0 : 1.0;
        }

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            _ = HandleRpcAsync(e.WebMessageAsJson);
        }

        private async Task HandleRpcAsync(string rawJson)
        {
            string reqId = null;
            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                var root = doc.RootElement;
                reqId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                string action = root.TryGetProperty("action", out var actEl) ? actEl.GetString() : string.Empty;
                root.TryGetProperty("payload", out var payload);

                object result = action switch
                {
                    "init" => GetInitialPayload(),
                    "getIndexStatus" => GetIndexStatusPayload(),
                    "setSetting" => HandleSetSetting(payload),
                    "addFolder" => HandleAddFolder(),
                    "browseFile" => HandleBrowseFile(payload),
                    "getDrives" => GetDrivesTree(),
                    "getFolderChildren" => GetFolderChildren(payload.GetProperty("path").GetString()),
                    "applyFilter" => HandleApplyFilter(payload),
                    "resetWallpaper" => new { ok = ResetWallpaper() },
                    "openExternal" => new { ok = Utils.LaunchExternal(payload.GetProperty("url").GetString()) },
                    "openAppData" => new { ok = OpenAppData() },
                    "checkUpdates" => await CheckGitHubUpdatesAsync(),
                    "idleTvWeatherPreview" => await HandleIdleTvWeatherPreviewAsync(),
                    "setAsDefaultScreensaver" => HandleSetAsDefaultScreensaver(),
                    "testScreensaver" => HandleTestScreensaver(),
                    "saveSettings" => HandleSaveSettings(),
                    "closeWindow" => HandleCloseWindow(),
                    "saveAndClose" => HandleCloseWindow(),
                    _ => new { error = $"Unknown action: {action}" }
                };

                SendResponse(reqId, result);
            }
            catch (Exception ex)
            {
                SendResponse(reqId, new { error = ex.Message });
            }
        }

        private void SendResponse(string reqId, object result)
        {
            if (webView?.CoreWebView2 == null) return;
            string json = JsonSerializer.Serialize(new { id = reqId, result });
            webView.CoreWebView2.PostWebMessageAsJson(json);
        }

        private object GetInitialPayload()
        {
            StartupProfiler.Mark("Config: RPC init start");
            var snap = ReadCurrentIndexSnapshot();
            var monitors = DisplayColorInspector.GetAllMonitorColorInfo();
            StartupProfiler.Mark("Config: RPC init done");

            if (screensaver.action == Screensaver.Actions.Config && !IsDisposed)
            {
                BeginInvoke(() => screensaver.EnsureConfigIndexerStarted());
            }

            return new
            {
                version = Constants.getNiceVersion(),
                readOnly = screensaver.readOnly,
                screenCount = Screen.AllScreens.Length,
                monitors,
                config = screensaver.appConfig.All,
                totalCount = snap.TotalCount,
                filterCount = snap.FilterCount,
                pendingMetadataCount = snap.PendingMetadataCount,
                isIndexing = snap.IsIndexing,
                hasUnsavedChanges = _hasUnsavedChanges,
                savedAt = _lastSavedAt
            };
        }

        private object GetIndexStatusPayload()
        {
            var snap = ReadCurrentIndexSnapshot();
            return new
            {
                ok = true,
                totalCount = snap.TotalCount,
                filterCount = snap.FilterCount,
                pendingMetadataCount = snap.PendingMetadataCount,
                isIndexing = snap.IsIndexing,
                playbackRunning = Screensaver.IsScreensaverPlaybackRunning(),
                hasUnsavedChanges = _hasUnsavedChanges,
                savedAt = _lastSavedAt
            };
        }

        private object HandleSetSetting(JsonElement payload)
        {
            string key = payload.GetProperty("key").GetString();
            string value = payload.TryGetProperty("value", out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()) : string.Empty;

            string prevValue = screensaver.appConfig.GetString(key);
            screensaver.appConfig.Set(key, value);
            ScheduleAutoSave();

            if (string.Equals(key, "uiScalePercent", StringComparison.OrdinalIgnoreCase))
            {
                ApplyUiScale(screensaver.appConfig.GetInt("uiScalePercent", 0));
            }
            else if (string.Equals(key, "hdrMode", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(key, "hdrToneMapping", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(key, "sdrWhiteNits", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(key, "filenameOverlayStyle", StringComparison.OrdinalIgnoreCase))
            {
                if (screensaver.monitors != null)
                {
                    foreach (var m in screensaver.monitors) m?.defaultShowHide();
                }
            }
            else if (string.Equals(key, "orientationFilter", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(key, "minAspectRatio", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(key, "maxAspectRatio", StringComparison.OrdinalIgnoreCase))
            {
                screensaver.fileNodes?.ApplyEffectiveFilter();
            }

            if (key.StartsWith("idleTv", StringComparison.OrdinalIgnoreCase) && !string.Equals(prevValue, value, StringComparison.Ordinal))
            {
                ApplyIdleTvSettingChange(key);
            }

            if (WatchedKeysSet.Contains(key) && !string.Equals(prevValue, value, StringComparison.Ordinal))
            {
                bool hiddenChanged =
                    string.Equals(key, "ignoreHiddenFiles", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "ignoreHiddenFolders", StringComparison.OrdinalIgnoreCase);
                ScheduleConfigRescan(hiddenChanged);
            }

            var snap = ReadCurrentIndexSnapshot();
            return new
            {
                ok = true,
                totalCount = snap.TotalCount,
                filterCount = snap.FilterCount,
                pendingMetadataCount = snap.PendingMetadataCount,
                isIndexing = snap.IsIndexing,
                hasUnsavedChanges = _hasUnsavedChanges,
                savedAt = _lastSavedAt
            };
        }

        private void ApplyIdleTvSettingChange(string key)
        {
            // Eligible-media filter depends on these two keys (Idle TV defaults to photos only).
            if (string.Equals(key, "idleTvMode", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "idleTvIncludeVideos", StringComparison.OrdinalIgnoreCase))
            {
                screensaver.fileNodes?.ApplyEffectiveFilter();
            }

            // Resolved-location cache is keyed on the query text, so editing the location simply triggers a re-resolve.
            screensaver.EnsureIdleTvServices();
            if (string.Equals(key, "idleTvLocationQuery", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "idleTvShowWeather", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "idleTvMode", StringComparison.OrdinalIgnoreCase))
            {
                screensaver.RefreshIdleTvWeather();
            }

            if (screensaver.monitors != null)
            {
                bool relayout =
                    string.Equals(key, "idleTvMode", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "idleTvFillMode", StringComparison.OrdinalIgnoreCase);
                bool retimer =
                    relayout ||
                    string.Equals(key, "idleTvIntervalSeconds", StringComparison.OrdinalIgnoreCase);

                foreach (var m in screensaver.monitors)
                {
                    if (m == null) continue;
                    m.defaultShowHide();
                    if (retimer) m.setTimerInterval();
                    if (relayout) m.showImage(false);
                }
            }
        }

        private async Task<object> HandleIdleTvWeatherPreviewAsync()
        {
            // Uses the settings as currently entered (they are applied to appConfig on every change).
            var service = new IdleTvWeatherService(screensaver.appConfig);
            var result = await service.RefreshAsync();
            ScheduleAutoSave(); // persists the resolved latitude/longitude so the screensaver does not have to geocode again

            if (!result.Ok)
                return new { ok = false, error = result.Error };

            var (_, description) = OpenMeteoClient.Describe(result.Snapshot.WeatherCode);
            return new
            {
                ok = true,
                label = result.LocationLabel,
                temperature = OpenMeteoClient.FormatTemperature(result.Snapshot.TemperatureC, screensaver.appConfig.GetString("idleTvTempUnit", "auto")),
                description
            };
        }

        private object HandleAddFolder()
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = "Select a photo or video folder",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = false
            };

            if (dialog.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
            {
                var list = screensaver.appConfig.GetFoldersList().ToList();
                if (!list.Contains(dialog.SelectedPath, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(dialog.SelectedPath);
                    screensaver.appConfig.Set("folders", string.Join(Environment.NewLine, list));
                    FlushPendingSave(forceWrite: true);
                    ScheduleConfigRescan();
                }
            }
            var snap = ReadCurrentIndexSnapshot();
            return new
            {
                folders = screensaver.appConfig.GetString("folders"),
                totalCount = snap.TotalCount,
                filterCount = snap.FilterCount,
                isIndexing = snap.IsIndexing,
                savedAt = _lastSavedAt
            };
        }

        private object HandleBrowseFile(JsonElement payload)
        {
            string filter = payload.TryGetProperty("filter", out var f) ? f.GetString() : "All files (*.*)|*.*";
            using var dialog = new OpenFileDialog { Filter = filter };
            return new { path = dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : null };
        }

        private object GetDrivesTree()
        {
            var drives = new List<object>();
            foreach (var di in DriveInfo.GetDrives())
            {
                string label = di.IsReady && !string.IsNullOrWhiteSpace(di.VolumeLabel)
                    ? $"{di.VolumeLabel} ({di.Name.TrimEnd('\\')})"
                    : $"Local Disk ({di.Name.TrimEnd('\\')})";
                drives.Add(new
                {
                    path = di.Name,
                    title = label,
                    ready = di.IsReady
                });
            }
            return drives;
        }

        private object GetFolderChildren(string path)
        {
            var list = new List<object>();
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return list;

            try
            {
                foreach (string dir in Directory.EnumerateDirectories(path).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var info = new DirectoryInfo(dir);
                        if ((info.Attributes & FileAttributes.Hidden) == FileAttributes.Hidden) continue;
                        if ((info.Attributes & FileAttributes.System) == FileAttributes.System) continue;

                        bool hasChildren = false;
                        try { hasChildren = Directory.EnumerateDirectories(dir).Any(); } catch { }

                        list.Add(new
                        {
                            path = info.FullName,
                            title = info.Name,
                            hasChildren
                        });
                    }
                    catch { }
                }
            }
            catch { }
            return list;
        }

        private object HandleApplyFilter(JsonElement payload)
        {
            if (payload.TryGetProperty("orientationFilter", out var of))
                screensaver.appConfig.Set("orientationFilter", of.GetString());
            if (payload.TryGetProperty("minAspectRatio", out var minR))
                screensaver.appConfig.Set("minAspectRatio", minR.ToString());
            if (payload.TryGetProperty("maxAspectRatio", out var maxR))
                screensaver.appConfig.Set("maxAspectRatio", maxR.ToString());
            if (payload.TryGetProperty("useFilter", out var uf))
                screensaver.appConfig.Set("useFilter", uf.GetBoolean() ? "true" : "false");
            if (payload.TryGetProperty("filterSql", out var fs))
                screensaver.appConfig.Set("filter", fs.GetString());

            try
            {
                var snap = ReadCurrentIndexSnapshot(throwOnInvalidFilterSql: true);
                FlushPendingSave(forceWrite: true);
                return new
                {
                    ok = true,
                    totalCount = snap.TotalCount,
                    filterCount = snap.FilterCount,
                    pendingMetadataCount = snap.PendingMetadataCount,
                    isIndexing = snap.IsIndexing,
                    savedAt = _lastSavedAt
                };
            }
            catch (Exception ex)
            {
                screensaver.appConfig.Set("useFilter", "false");
                screensaver.fileNodes?.ApplyEffectiveFilter();
                FlushPendingSave(forceWrite: true);
                return new { ok = false, error = ex.Message };
            }
        }

        private bool ResetWallpaper()
        {
            new Wallpaper(screensaver).resetDefaultWallpaper();
            return true;
        }

        private bool OpenAppData()
        {
            string dir = Constants.getLocalAppDataFolder();
            Directory.CreateDirectory(dir);
            return Utils.LaunchExternal("explorer.exe", $"\"{dir}\"");
        }

        private async Task<object> CheckGitHubUpdatesAsync()
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd($"RandomPhotoScreensaver/{Constants.getNiceVersion()}");
                string json = await http.GetStringAsync(AppSettings.UpdateCheckUrl);
                using var doc = JsonDocument.Parse(json);
                string tag = doc.RootElement.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
                string htmlUrl = doc.RootElement.TryGetProperty("html_url", out var u) ? u.GetString() : null;
                Version latest = Version.TryParse(tag?.TrimStart('v', 'V'), out var v) ? v : null;
                bool isNewer = latest != null && screensaver.version.CompareTo(latest) < 0;
                return new { ok = true, latestVersion = tag, url = htmlUrl, isNewer };
            }
            catch (Exception ex)
            {
                return new { ok = false, error = ex.Message };
            }
        }

        private object HandleSetAsDefaultScreensaver()
        {
            FlushPendingSave(forceWrite: true);
            string sysScr = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "Random Photo Screensaver.scr");
            string localScr = Path.Combine(AppContext.BaseDirectory, "Random Photo Screensaver.scr");
            string target = File.Exists(sysScr) ? sysScr : (File.Exists(localScr) ? localScr : Environment.ProcessPath);

            if (string.IsNullOrEmpty(target) || !File.Exists(target))
                return new { ok = false, error = "Screensaver executable not found." };

            Screensaver.SetAsCurrentScreensaver(target);
            return new { ok = true, path = target, savedAt = _lastSavedAt };
        }

        private object HandleTestScreensaver()
        {
            _rescanTimer.Stop();
            FlushPendingSave(forceWrite: true);
            screensaver.ReleaseConfigIndexer();

            string exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
                return new { ok = false, error = "RPS5.exe not found." };

            Process.Start(new ProcessStartInfo(exe, "/s") { UseShellExecute = true });
            return new { ok = true, savedAt = _lastSavedAt };
        }

        private object HandleSaveSettings()
        {
            FlushPendingSave(forceWrite: true);
            var snap = ReadCurrentIndexSnapshot();
            return new
            {
                ok = true,
                savedAt = _lastSavedAt,
                hasUnsavedChanges = false,
                totalCount = snap.TotalCount,
                filterCount = snap.FilterCount,
                isIndexing = snap.IsIndexing
            };
        }

        private object HandleCloseWindow()
        {
            _rescanTimer.Stop();
            FlushPendingSave(forceWrite: true);
            BeginInvoke(() =>
            {
                if (screensaver.action == Screensaver.Actions.Config)
                {
                    screensaver.OnExit();
                }
                else
                {
                    Hide();
                }
            });
            return new { ok = true, savedAt = _lastSavedAt };
        }

        public void Config_FormClosing(object sender, FormClosingEventArgs e)
        {
            _rescanTimer.Stop();
            FlushPendingSave();
            if (screensaver.action == Screensaver.Actions.Config)
            {
                screensaver.OnExit();
            }
            else if (!screensaver.applicationClosing)
            {
                Hide();
                e.Cancel = true;
            }
        }

        private void Config_VisibleChanged(object sender, EventArgs e)
        {
            if (Visible && screensaver.action != Screensaver.Actions.Config)
            {
                foreach (string k in WatchedKeys)
                    _trackChanges[k] = screensaver.appConfig.GetString(k);
                Cursor.Show();
            }
            else if (!Visible && screensaver.action != Screensaver.Actions.Config)
            {
                bool changed = WatchedKeys.Any(k => !string.Equals(_trackChanges.GetValueOrDefault(k), screensaver.appConfig.GetString(k), StringComparison.Ordinal));
                if (changed && screensaver.fileNodes != null)
                {
                    if (!string.Equals(_trackChanges.GetValueOrDefault("ignoreHiddenFiles"), screensaver.appConfig.GetString("ignoreHiddenFiles")) ||
                        !string.Equals(_trackChanges.GetValueOrDefault("ignoreHiddenFolders"), screensaver.appConfig.GetString("ignoreHiddenFolders")))
                    {
                        screensaver.fileNodes.purgeMediaDatabase();
                    }
                    screensaver.fileNodes.restartBackgroundWorkerImageFolder();
                }
                Cursor.Hide();
            }
        }
    }
}
