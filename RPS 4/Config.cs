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
using RPS.Media;

namespace RPS
{
    public partial class Config : Form
    {
        public enum Order { Random = 1, Sequential = 0 }

        private readonly Screensaver screensaver;
        private readonly Dictionary<string, string> _trackChanges = new(StringComparer.OrdinalIgnoreCase);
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
            ClampWindowToScreen();
            _ = InitializeWebViewAsync();
        }

        private void ClampWindowToScreen()
        {
            var area = Screen.FromControl(this).WorkingArea;
            int w = Math.Min(1220, (int)(area.Width * 0.85));
            int h = Math.Min(860, (int)(area.Height * 0.88));
            Size = new Size(Math.Max(760, w), Math.Max(560, h));
        }

        private async Task InitializeWebViewAsync()
        {
            try
            {
                string userDataDir = Path.Combine(Constants.getLocalAppDataFolder(), "WebView2");
                Directory.CreateDirectory(userDataDir);
                var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
                await webView.EnsureCoreWebView2Async(env);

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
                    "setAsDefaultScreensaver" => HandleSetAsDefaultScreensaver(),
                    "testScreensaver" => HandleTestScreensaver(),
                    "saveAndClose" => HandleSaveAndClose(),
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
            int total = screensaver.fileNodes?.fileDatabase.nrImagesInDB() ?? 0;
            int filtered = screensaver.fileNodes?.fileDatabase.nrImagesFilter() ?? 0;

            return new
            {
                version = Constants.getNiceVersion(),
                readOnly = screensaver.readOnly,
                screenCount = Screen.AllScreens.Length,
                monitors = DisplayColorInspector.GetAllMonitorColorInfo(),
                config = screensaver.appConfig.All,
                totalCount = total,
                filterCount = filtered
            };
        }

        private object HandleSetSetting(JsonElement payload)
        {
            string key = payload.GetProperty("key").GetString();
            string value = payload.TryGetProperty("value", out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()) : string.Empty;

            screensaver.appConfig.Set(key, value);

            if (string.Equals(key, "uiScalePercent", StringComparison.OrdinalIgnoreCase))
            {
                ApplyUiScale(screensaver.appConfig.GetInt("uiScalePercent", 0));
            }
            else if (string.Equals(key, "hdrMode", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(key, "hdrToneMapping", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(key, "sdrWhiteNits", StringComparison.OrdinalIgnoreCase))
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

            return new
            {
                ok = true,
                totalCount = screensaver.fileNodes?.fileDatabase.nrImagesInDB() ?? 0,
                filterCount = screensaver.fileNodes?.fileDatabase.nrImagesFilter() ?? 0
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
                }
            }
            return new { folders = screensaver.appConfig.GetString("folders") };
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
                screensaver.fileNodes?.ApplyEffectiveFilter();
                return new
                {
                    ok = true,
                    totalCount = screensaver.fileNodes?.fileDatabase.nrImagesInDB() ?? 0,
                    filterCount = screensaver.fileNodes?.fileDatabase.nrImagesFilter() ?? 0
                };
            }
            catch (Exception ex)
            {
                screensaver.appConfig.Set("useFilter", "false");
                screensaver.fileNodes?.ApplyEffectiveFilter();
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
            screensaver.SaveConfig();
            string sysScr = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "Random Photo Screensaver.scr");
            string localScr = Path.Combine(AppContext.BaseDirectory, "Random Photo Screensaver.scr");
            string target = File.Exists(sysScr) ? sysScr : (File.Exists(localScr) ? localScr : Environment.ProcessPath);

            if (string.IsNullOrEmpty(target) || !File.Exists(target))
                return new { ok = false, error = "Screensaver executable not found." };

            Screensaver.SetAsCurrentScreensaver(target);
            return new { ok = true, path = target };
        }

        private object HandleTestScreensaver()
        {
            screensaver.SaveConfig();
            string exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
                return new { ok = false, error = "RPS5.exe not found." };

            Process.Start(new ProcessStartInfo(exe, "/s") { UseShellExecute = true });
            return new { ok = true };
        }

        private object HandleSaveAndClose()
        {
            screensaver.SaveConfig();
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
            return new { ok = true };
        }

        public void Config_FormClosing(object sender, FormClosingEventArgs e)
        {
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
