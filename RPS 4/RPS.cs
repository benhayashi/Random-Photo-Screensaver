using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using RPS.Configuration;
using RPS.IdleTv;

namespace RPS
{
    public class Screensaver : ApplicationContext
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetShortPathName(string longPath, StringBuilder buffer, int bufferSize);

        private int mouseX = -1, mouseY = -1;
        public static readonly int CM_ALL = -1;

        public bool applicationClosing = false;
        public bool clipboardReady = false;
        private readonly IntPtr[] hwnds;
        private Keys previousKey;
        private long _previousKeyTickMs;
        public bool configHidden = false;
        public int currentMonitor = CM_ALL;

        public enum Actions { Config, Preview, Screensaver, Slideshow, Test, Wallpaper }
        public readonly Actions action;
        public readonly AppConfig appConfig;
        private readonly SettingsRepository _settingsRepo;
        public Config config;
        public Monitor[] monitors;
        public Rectangle Desktop;
        public float desktopRatio;
        public FileNodes fileNodes;
        public readonly bool readOnly;
        public readonly Version version;

        private readonly System.Windows.Forms.Timer mouseMoveTimer;
        private static Mutex _instanceMutex;
        private readonly System.Diagnostics.Stopwatch _startupStopwatch = System.Diagnostics.Stopwatch.StartNew();

        private Screensaver(Actions action, bool readOnly, IntPtr[] hwnds)
        {
            this.version = typeof(Screensaver).Assembly.GetName().Version ?? new Version(5, 0, 0, 0);
            this.readOnly = readOnly;
            this.action = action;
            this.hwnds = hwnds;

            _settingsRepo = new SettingsRepository(Constants.selectProgramAppDataFolder(Constants.PersistantConfigFileName));
            appConfig = _settingsRepo.Load();
            StartupProfiler.Mark("Screensaver: Settings loaded");

            if (action == Actions.Config)
            {
                config = new Config(this);
                config.PreviewKeyDown += PreviewKeyDown;
                config.Show();
                StartupProfiler.Mark("Screensaver: Config.Show() done");
            }
            else if (action == Actions.Wallpaper)
            {
                initForScreensaverAndWallpaper();
                var wallpaper = new Wallpaper(this);
                wallpaper.generateWallpaper();
                OnExit();
            }
            else
            {
                mouseMoveTimer = new System.Windows.Forms.Timer { Interval = 1500 };
                mouseMoveTimer.Tick += mouseMoveTimer_Tick;

                initForScreensaverAndWallpaper();
                StartupProfiler.Mark("Screensaver: initForScreensaverAndWallpaper() done");
                EnsureIdleTvServices();
                initializeMonitors();
                StartupProfiler.Mark("Screensaver: initializeMonitors() done");
            }
        }

        public Config.Order GetOrder()
        {
            string val = appConfig.GetString("order", "1");
            return (val == "1" || string.Equals(val, "random", StringComparison.OrdinalIgnoreCase))
                ? Config.Order.Random
                : Config.Order.Sequential;
        }

        public Config.Order ChangeOrder()
        {
            var next = GetOrder() == Config.Order.Random ? Config.Order.Sequential : Config.Order.Random;
            appConfig.Set("order", next == Config.Order.Random ? "1" : "0");
            return next;
        }

        public void SaveConfig()
        {
            if (fileNodes != null)
            {
                appConfig.Set("sequentialStartImageId", fileNodes.currentSequentialSeedId.ToString());
            }
            if (monitors != null && action != Actions.Config && action != Actions.Preview)
            {
                int keep = appConfig.GetInt("rememberLast", 10);
                for (int i = 0; i < monitors.Length; i++)
                {
                    if (monitors[i] == null) continue;
                    int monOffset = monitors[i].offset;
                    appConfig.Set("historyM" + i, JsonSerializer.Serialize(monitors[i].historyLastEntries(keep)));
                    appConfig.Set("historyOffsetM" + i, monOffset.ToString());
                }
            }
            if (!readOnly)
            {
                _settingsRepo.Save(appConfig);
            }
        }

        public void appendDebugFile(int monitor, string log)
        {
            if (!appConfig.GetBool("debugLog")) return;
            string path = Constants.selectProgramAppDataFolder($"debug_{DateTime.Now:yyyyMMdd}.txt");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, $"{DateTime.Now:yyyyMMddHHmmss}\t{monitor + 1}\t{log}{Environment.NewLine}");
            }
            catch { }
        }

        public int getNrMonitors()
        {
            return (action == Actions.Test || action == Actions.Preview) && hwnds != null
                ? hwnds.Length
                : Screen.AllScreens.Length;
        }

        public void initForScreensaverAndWallpaper()
        {
            int nrMonitors = getNrMonitors();
            for (int i = 0; i < nrMonitors; i++)
                appConfig.EnsureMonitorDefaults(i);

            fileNodes = new FileNodes(appConfig, this);
            Desktop = Constants.getDesktopBounds();
            desktopRatio = Desktop.Height > 0 ? (float)Desktop.Width / Desktop.Height : 16f / 9f;
        }

        public void initializeMonitors()
        {
            if (action == Actions.Test || action == Actions.Preview)
            {
                int start = action == Actions.Preview ? 1 : 0;
                if (action != Actions.Preview) monitors = new Monitor[hwnds.Length];

                for (int i = start; i < hwnds.Length; i++)
                {
                    monitors[i] = new Monitor(hwnds[i], i, this);
                    monitors[i].FormClosed += OnFormClosed;
                    monitors[i].PreviewKeyDown += PreviewKeyDown;
                    monitors[i].Show();
                }
            }
            else
            {
                monitors = new Monitor[Screen.AllScreens.Length];
                for (int i = 0; i < Screen.AllScreens.Length; i++)
                {
                    monitors[i] = new Monitor(Screen.AllScreens[i].Bounds, i, this);
                    monitors[i].PreviewKeyDown += PreviewKeyDown;
                    monitors[i].FormClosed += OnFormClosed;
                    monitors[i].Show();
                }
            }

            if (action != Actions.Preview && monitors != null)
            {
                for (int i = 0; i < monitors.Length; i++)
                {
                    string hKey = "historyM" + i;
                    string oKey = "historyOffsetM" + i;
                    if (appConfig.ContainsKey(hKey) && appConfig.ContainsKey(oKey))
                    {
                        try
                        {
                            var hist = JsonSerializer.Deserialize<List<long>>(appConfig.GetString(hKey));
                            monitors[i].setHistory(hist, appConfig.GetInt(oKey, 0));
                        }
                        catch { }
                    }
                }
            }
        }

        public void UpdateIndexProgress(string info)
        {
            if (monitors == null) return;
            foreach (var m in monitors) m?.UpdateIndexProgressOverlay(info);
        }

        private void CleanUpOnException(object sender, UnhandledExceptionEventArgs args)
        {
            fileNodes?.OnExitCleanUp();
        }

        private IdleTvWeatherService _weather;
        private System.Windows.Forms.Timer _weatherTimer;

        /// <summary>Snapshot of the Idle TV corner panel for the current moment (time/date from the clock, weather from the last refresh).</summary>
        public IdleTvPanelState BuildIdlePanelState()
        {
            return IdleTvPanelBuilder.Build(appConfig, _weather?.Latest, DateTime.Now);
        }

        /// <summary>
        /// Starts the background weather refresh when Idle TV + weather are enabled. Idempotent, and a complete no-op
        /// (no network access at all) while Idle TV mode is off.
        /// </summary>
        public void EnsureIdleTvServices()
        {
            bool wanted = appConfig.GetBool("idleTvMode") && appConfig.GetBool("idleTvShowWeather", true);
            if (!wanted)
            {
                _weatherTimer?.Stop();
                return;
            }

            _weather ??= new IdleTvWeatherService(appConfig);
            if (_weatherTimer == null)
            {
                _weatherTimer = new System.Windows.Forms.Timer { Interval = (int)IdleTvWeatherService.RefreshInterval.TotalMilliseconds };
                _weatherTimer.Tick += async (_, _) => await _weather.RefreshAsync();
            }

            if (!_weatherTimer.Enabled)
            {
                _weatherTimer.Start();
                _ = _weather.RefreshAsync();
            }
        }

        public void RefreshIdleTvWeather()
        {
            if (_weather != null && _weatherTimer != null && _weatherTimer.Enabled)
                _ = _weather.RefreshAsync();
        }

        public const string SingleInstanceMutexName = @"Local\RPS_Screensaver_SingleInstance";

        public static bool IsScreensaverPlaybackRunning()
        {
            if (Mutex.TryOpenExisting(SingleInstanceMutexName, out var existing))
            {
                existing.Dispose();
                return true;
            }
            return false;
        }

        private static bool TryAcquireSingleInstance(Actions action)
        {
            if (action == Actions.Preview || action == Actions.Config) return false;
            _instanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
            return !createdNew;
        }

        public void EnsureConfigIndexerStarted()
        {
            if (action != Actions.Config || applicationClosing) return;
            if (IsScreensaverPlaybackRunning()) return;
            if (fileNodes == null)
            {
                fileNodes = new FileNodes(appConfig, this);
            }
        }

        public void ReleaseConfigIndexer()
        {
            if (action != Actions.Config || fileNodes == null) return;
            var existing = fileNodes;
            fileNodes = null;
            existing.OnExitCleanUp();
        }

        public static void SetAsCurrentScreensaver(string path) => setAsCurrentScreensaver(path);

        public void ShowFirstImageIfEmpty()
        {
            if (monitors == null) return;
            foreach (var m in monitors)
            {
                if (m == null || m.IsDisposed || m.currentImage != null) continue;
                try
                {
                    m.BeginInvoke(() =>
                    {
                        if (m.IsDisposed || m.currentImage != null) return;
                        m.nextImage(1, false);
                        if (m.currentImage != null)
                        {
                            m.setTimerInterval();
                            m.showImage(false);
                            m.startTimer();
                        }
                    });
                }
                catch { }
            }
        }

        private static void setAsCurrentScreensaver(string path)
        {
            if (!File.Exists(path)) return;
            var buffer = new StringBuilder(512);
            GetShortPathName(path, buffer, buffer.Capacity);
            Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "SCRNSAVE.EXE", buffer.ToString());
            Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "ScreenSaveActive", "1");
        }

        private void DoWorkDeleteFile(object sender, DoWorkEventArgs e)
        {
            var args = (object[])e.Argument;
            int monitorId = Convert.ToInt32(args[0]);
            string filename = Convert.ToString(args[1]);
            if (string.IsNullOrEmpty(filename) || !File.Exists(filename)) return;

            try
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                    filename,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                    Microsoft.VisualBasic.FileIO.UICancelOption.DoNothing);
                fileNodes.deleteFromDB(filename);
                if (monitorId >= 0 && monitorId < monitors.Length)
                    monitors[monitorId]?.showInfoOnMonitor($"Deleted {Path.GetFileName(filename)}");
            }
            catch (Exception ex)
            {
                if (monitorId >= 0 && monitorId < monitors.Length)
                    monitors[monitorId]?.showInfoOnMonitor("Delete failed: " + ex.Message, true);
            }
        }

        public void showInfoOnMonitors(string info, bool highPriority = false, bool fade = false)
        {
            if (monitors == null) return;
            for (int i = 0; i < monitors.Length; i++)
            {
                if (currentMonitor == CM_ALL || currentMonitor == i)
                    monitors[i]?.showInfoOnMonitor(info, highPriority, fade);
            }
        }

        public void pauseAll(bool showInfo)
        {
            if (monitors == null) return;
            foreach (var m in monitors)
            {
                if (m == null) continue;
                m.timer.Enabled = false;
                if (showInfo) m.showInfoOnMonitor("Paused");
            }
        }

        public void resumeAll(bool showInfo)
        {
            if (monitors == null) return;
            foreach (var m in monitors)
            {
                if (m == null) continue;
                m.startTimer();
                if (showInfo) m.showInfoOnMonitor("Resumed");
            }
        }

        public void startTimers()
        {
            if (monitors == null) return;
            foreach (var m in monitors) m?.startTimer();
        }

        public void stopTimers()
        {
            if (monitors == null) return;
            foreach (var m in monitors) if (m != null) m.timer.Enabled = false;
        }

        public void actionNext(int step)
        {
            stopTimers();
            for (int i = 0; i < monitors.Length; i++)
            {
                if (currentMonitor == CM_ALL || currentMonitor == i)
                {
                    monitors[i].timer.Stop();
                    monitors[i].showInfoOnMonitor(step > 1 ? $">> x{step}" : ">>");
                    monitors[i].nextImage(step, false);
                    monitors[i].showImage(appConfig.GetBool("useTransitionsOnInput"));
                }
            }
        }

        public void actionPrevious(int step)
        {
            stopTimers();
            for (int i = 0; i < monitors.Length; i++)
            {
                if (currentMonitor == CM_ALL || currentMonitor == i)
                {
                    monitors[i].timer.Stop();
                    monitors[i].showInfoOnMonitor(step > 1 ? $"<< x{step}" : "<<");
                    monitors[i].previousImage(step, false);
                    monitors[i].showImage(appConfig.GetBool("useTransitionsOnInput"));
                }
            }
        }

        private static int getStep(Keys keyData)
        {
            if ((keyData & Keys.Shift) == Keys.Shift) return 5;
            if ((keyData & Keys.Control) == Keys.Control) return 25;
            if ((keyData & Keys.Alt) == Keys.Alt) return 100;
            return 1;
        }

        public void HandleKeyCommand(Keys keyData)
        {
            var args = new PreviewKeyDownEventArgs(keyData);
            PreviewKeyDown(this, args);
        }

        public void PreviewKeyDown(object sender, PreviewKeyDownEventArgs e)
        {
            long nowMs = Environment.TickCount64;
            if (sender != this && previousKey == e.KeyCode && (nowMs - _previousKeyTickMs) < 40)
            {
                previousKey = Keys.None;
                return;
            }
            _previousKeyTickMs = nowMs;

            if (config != null && config.Visible && config.WindowState != FormWindowState.Minimized)
            {
                if (e.KeyCode == Keys.Escape)
                {
                    if (action == Actions.Config) config.Close();
                    else { configHidden = true; config.Hide(); }
                }
                previousKey = e.KeyCode;
                return;
            }

            Keys keyCode = e.KeyCode;
            if (e.Control && keyCode >= Keys.D0 && keyCode <= Keys.D5)
            {
                stopTimers();
                int rating = keyCode - Keys.D0;
                for (int i = 0; i < monitors.Length; i++)
                    if (currentMonitor == CM_ALL || currentMonitor == i)
                        monitors[i].rateImage(rating);
                fileNodes.resetFilter();
                startTimers();
                previousKey = e.KeyCode;
                return;
            }

            switch (keyCode)
            {
                case Keys.Escape:
                    if (!configHidden) OnExit();
                    configHidden = false;
                    break;
                case Keys.C:
                    var sb = new StringBuilder();
                    if (!e.Control && clipboardReady) sb.Append(Clipboard.GetText());
                    for (int i = 0; i < monitors.Length; i++)
                    {
                        if ((currentMonitor == CM_ALL || currentMonitor == i) && monitors[i].imagePath() != null)
                        {
                            sb.AppendLine(monitors[i].imagePath());
                            if (e.Control && monitors[i].quickMetadata != null)
                            {
                                sb.AppendLine(monitors[i].quickMetadata.getAsString());
                                monitors[i].showInfoOnMonitor("Metadata copied to clipboard");
                            }
                            else monitors[i].showInfoOnMonitor("Path copied to clipboard");
                        }
                    }
                    if (sb.Length > 0) { Clipboard.SetText(sb.ToString()); clipboardReady = true; }
                    break;
                case Keys.E:
                    for (int i = 0; i < monitors.Length; i++)
                    {
                        if ((currentMonitor == CM_ALL || currentMonitor == i) && monitors[i].imagePath() != null)
                        {
                            if (e.Control)
                            {
                                string editor = appConfig.GetString("externalEditor");
                                if (!File.Exists(editor))
                                    monitors[i].showInfoOnMonitor($"External editor '{editor}' not found.", true, true);
                                else if (Utils.LaunchExternal(editor, $"\"{monitors[i].imagePath()}\""))
                                    monitors[i].showInfoOnMonitor("Opened in external editor", false, true);
                            }
                            else if (Utils.LaunchExternal("explorer.exe", $"/e,/select,\"{monitors[i].imagePath()}\""))
                            {
                                monitors[i].showInfoOnMonitor("Opened in Explorer", false, true);
                            }
                        }
                    }
                    if (appConfig.GetBool("closeAfterImageLocate")) OnExit();
                    break;
                case Keys.F:
                case Keys.NumPad7:
                    for (int i = 0; i < monitors.Length; i++)
                        if (currentMonitor == CM_ALL || currentMonitor == i) monitors[i].ToggleFilenameOverlay();
                    break;
                case Keys.I:
                    for (int i = 0; i < monitors.Length; i++)
                        if (currentMonitor == CM_ALL || currentMonitor == i) monitors[i].IdentifyMonitor();
                    break;
                case Keys.M:
                case Keys.N:
                    for (int i = 0; i < monitors.Length; i++)
                        if (currentMonitor == CM_ALL || currentMonitor == i) monitors[i].ToggleMetadataOverlay();
                    break;
                case Keys.P:
                    for (int i = 0; i < monitors.Length; i++)
                    {
                        if (currentMonitor == CM_ALL || currentMonitor == i)
                        {
                            monitors[i].paused = !monitors[i].paused;
                            monitors[i].timer.Enabled = !monitors[i].paused;
                            monitors[i].showInfoOnMonitor(monitors[i].paused ? "Paused" : "Playing");
                        }
                    }
                    break;
                case Keys.R:
                case Keys.NumPad1:
                    var order = ChangeOrder();
                    if (order == Config.Order.Sequential)
                    {
                        int m = currentMonitor == CM_ALL ? 0 : currentMonitor;
                        if (monitors[m].currentImage != null)
                            fileNodes.currentSequentialSeedId = Convert.ToInt64(monitors[m].currentImage["id"]);
                    }
                    showInfoOnMonitors(order == Config.Order.Random ? "Random" : "Sequential");
                    break;
                case Keys.S:
                    if (action != Actions.Config)
                    {
                        if (config == null || config.IsDisposed)
                        {
                            config = new Config(this);
                            config.PreviewKeyDown += PreviewKeyDown;
                        }
                        if (config.Visible) config.Hide();
                        else { config.Show(); config.Activate(); config.WindowState = FormWindowState.Normal; }
                    }
                    break;
                case Keys.T:
                case Keys.NumPad5:
                    for (int i = 0; i < monitors.Length; i++)
                        if (currentMonitor == CM_ALL || currentMonitor == i) monitors[i].CycleClockOverlay();
                    break;
                case Keys.W:
                    var paths = new string[monitors.Length];
                    for (int i = 0; i < monitors.Length; i++)
                    {
                        paths[i] = monitors[i].imagePath();
                        if (currentMonitor == CM_ALL || currentMonitor == i) monitors[i].showInfoOnMonitor("Setting as wallpaper");
                    }
                    new Wallpaper(this).generateWallpaper(currentMonitor, paths);
                    break;
                case Keys.D0:
                    currentMonitor = CM_ALL;
                    foreach (var m in monitors) m.IdentifyMonitor();
                    break;
                case Keys.D1: case Keys.D2: case Keys.D3: case Keys.D4: case Keys.D5:
                case Keys.D6: case Keys.D7: case Keys.D8: case Keys.D9:
                    int monId = e.KeyValue - 49;
                    if (monId < monitors.Length) { currentMonitor = monId; monitors[monId].IdentifyMonitor(); }
                    break;
                case Keys.NumPad4: case Keys.Left:
                    actionPrevious(getStep(e.KeyData));
                    break;
                case Keys.NumPad6: case Keys.Right:
                    actionNext(getStep(e.KeyData));
                    break;
                case Keys.NumPad2: case Keys.Down:
                    stopTimers();
                    for (int i = 0; i < monitors.Length; i++)
                        if (currentMonitor == CM_ALL || currentMonitor == i)
                        {
                            monitors[i].timer.Stop();
                            monitors[i].showInfoOnMonitor(">>");
                            monitors[i].offsetImage(getStep(e.KeyData));
                            monitors[i].showImage(appConfig.GetBool("useTransitionsOnInput"));
                        }
                    break;
                case Keys.NumPad8: case Keys.Up:
                    stopTimers();
                    for (int i = 0; i < monitors.Length; i++)
                        if (currentMonitor == CM_ALL || currentMonitor == i)
                        {
                            monitors[i].timer.Stop();
                            monitors[i].showInfoOnMonitor("<<");
                            monitors[i].offsetImage(-getStep(e.KeyData));
                            monitors[i].showImage(appConfig.GetBool("useTransitionsOnInput"));
                        }
                    break;
                case Keys.F2:
                    for (int i = 0; i < monitors.Length; i++)
                        if (currentMonitor == CM_ALL || currentMonitor == i) monitors[i].renameFile();
                    break;
                case Keys.OemOpenBrackets:
                case Keys.OemCloseBrackets:
                case Keys.Oemplus:
                    stopTimers();
                    int deg = keyCode == Keys.OemOpenBrackets ? 270 : keyCode == Keys.OemCloseBrackets ? 90 : 180;
                    for (int i = 0; i < monitors.Length; i++)
                        if (currentMonitor == CM_ALL || currentMonitor == i) monitors[i].rotateImage(deg);
                    fileNodes.resetFilter();
                    startTimers();
                    break;
                case Keys.Delete:
                    if (appConfig.GetBool("deleteKey", true))
                    {
                        pauseAll(false);
                        for (int i = 0; i < monitors.Length; i++)
                        {
                            if (currentMonitor == CM_ALL || currentMonitor == i)
                            {
                                string filename = monitors[i].imagePath();
                                if (!string.IsNullOrEmpty(filename) && File.Exists(filename))
                                {
                                    bool confirm = true;
                                    if (appConfig.GetBool("deleteKeyConfirmation", true))
                                    {
                                        foreach (var m in monitors) m?.SetMonitorTopMost(false);
                                        Cursor.Show();
                                        confirm = MessageBox.Show(monitors[i], $"Delete '{Path.GetFileName(filename)}' to Recycle Bin?", "Confirm Delete", MessageBoxButtons.YesNo, MessageBoxIcon.Exclamation) == DialogResult.Yes;
                                        Cursor.Hide();
                                        foreach (var m in monitors) m?.SetMonitorTopMost(true);
                                    }
                                    if (confirm)
                                    {
                                        var bgw = new BackgroundWorker();
                                        bgw.DoWork += DoWorkDeleteFile;
                                        bgw.RunWorkerAsync(new object[] { i, filename });
                                    }
                                }
                            }
                        }
                        resumeAll(false);
                    }
                    break;
                default:
                    if (!e.Alt && !e.Control && !e.Shift && !appConfig.GetBool("onlyEscapeExits"))
                        OnExit();
                    break;
            }
            previousKey = e.KeyCode;
        }

        public void OnExit()
        {
            if (applicationClosing) return;
            applicationClosing = true;
            Cursor.Show();
            if (monitors != null)
            {
                foreach (var m in monitors) m?.HideImmediate();
            }
            _weatherTimer?.Stop();
            _weatherTimer?.Dispose();
            SaveConfig();
            fileNodes?.OnExitCleanUp();
            _instanceMutex?.Dispose();
            if (action != Actions.Config)
            {
                // Avoid 2-5s libmpv/libavformat SMB teardown stalls on Form.Close() during screensaver exit.
                Environment.Exit(0);
            }
            Application.Exit();
        }

        private void OnFormClosed(object sender, EventArgs e) => OnExit();

        private class MouseMessageFilter : IMessageFilter
        {
            public static event MouseEventHandler MouseMove = delegate { };
            public static event MouseEventHandler MouseClick = delegate { };
            private const int WM_MOUSEMOVE = 0x0200;
            private const int WM_LBUTTONUP = 0x0202;
            private const int WM_RBUTTONUP = 0x0205;

            public bool PreFilterMessage(ref Message m)
            {
                if (m.Msg == WM_MOUSEMOVE)
                    MouseMove(null, new MouseEventArgs(MouseButtons.None, 0, Control.MousePosition.X, Control.MousePosition.Y, 0));
                else if (m.Msg == WM_LBUTTONUP || m.Msg == WM_RBUTTONUP)
                    MouseClick(null, new MouseEventArgs(m.Msg == WM_LBUTTONUP ? MouseButtons.Left : MouseButtons.Right, 1, Control.MousePosition.X, Control.MousePosition.Y, 0));
                return false;
            }
        }

        private void MouseClick(object sender, MouseEventArgs e)
        {
            if (config != null && config.Visible) return;
            if (appConfig.GetBool("browseMouse"))
            {
                if (e.Button == MouseButtons.Left) actionNext(1);
                else if (e.Button == MouseButtons.Right) actionPrevious(1);
            }
            else if (!appConfig.GetBool("ignoreMouseClick"))
            {
                OnExit();
            }
        }

        public void resetMouseMove() { mouseX = -1; mouseY = -1; }

        public void MouseMove(object sender, MouseEventArgs e)
        {
            if (config != null && config.Visible) { resetMouseMove(); return; }
            if (_startupStopwatch.ElapsedMilliseconds < 600) { mouseX = e.X; mouseY = e.Y; return; }

            if (mouseX != -1 && mouseY != -1 && (mouseX != e.X || mouseY != e.Y))
            {
                Cursor.Show();
                mouseMoveTimer?.Stop();
                mouseMoveTimer?.Start();
            }
            if (mouseX == -1) mouseX = e.X;
            if (mouseY == -1) mouseY = e.Y;

            string sens = appConfig.GetString("mouseSensitivity", "medium");
            if (sens == "none") { mouseX = e.X; mouseY = e.Y; return; }

            int threshold = sens == "high" ? 0 : sens == "low" ? 50 : 10;
            if (Math.Abs(e.X - mouseX) > threshold || Math.Abs(e.Y - mouseY) > threshold)
                OnExit();

            mouseX = e.X;
            mouseY = e.Y;
        }

        private void mouseMoveTimer_Tick(object sender, EventArgs e)
        {
            Cursor.Hide();
            if (mouseMoveTimer != null) mouseMoveTimer.Enabled = false;
        }

        [STAThread]
        public static void Main(string[] args)
        {
            StartupProfiler.Mark("Main: Start");
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            Actions action = Actions.Screensaver;
            IntPtr[] hwnds = null;

            if (args.Length > 0)
            {
                string arg1 = args[0].ToLowerInvariant().Trim();
                if (arg1.Length >= 2)
                {
                    switch (arg1[1])
                    {
                        case 'a':
                            setAsCurrentScreensaver(string.Join(" ", args, 1, args.Length - 1).Trim());
                            return;
                        case 'c':
                            action = Actions.Config;
                            break;
                        case 't':
                        case 'p':
                            action = arg1[1] == 't' ? Actions.Test : Actions.Preview;
                            var ptrList = new List<IntPtr>();
                            if (arg1.Length > 3 && long.TryParse(arg1.Substring(3).Trim(), out long inlineHwnd))
                                ptrList.Add(new IntPtr(inlineHwnd));
                            for (int i = 1; i < args.Length; i++)
                                if (long.TryParse(args[i], out long h)) ptrList.Add(new IntPtr(h));
                            hwnds = ptrList.ToArray();
                            break;
                        case 'o':
                            string val = arg1.Trim('-', '/', '\\');
                            string setting = string.Equals(val, "on", StringComparison.OrdinalIgnoreCase) ? "1" : "0";
                            Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "ScreenSaveActive", setting);
                            return;
                        case 'w':
                            action = Actions.Wallpaper;
                            break;
                        case 'x':
                            if (args.Length > 1) Wallpaper.setWallpaper(args[1].Trim('-', '/', '\\'));
                            return;
                    }
                }
            }

            bool readOnly = TryAcquireSingleInstance(action);
            var screensaver = new Screensaver(action, readOnly, hwnds);
            AppDomain.CurrentDomain.UnhandledException += screensaver.CleanUpOnException;

            if (action == Actions.Wallpaper) return;

            if (action == Actions.Preview && hwnds != null && hwnds.Length > 0)
            {
                screensaver.monitors = new Monitor[hwnds.Length];
                screensaver.monitors[0] = new Monitor(hwnds[0], 0, screensaver);
                screensaver.monitors[0].FormClosed += screensaver.OnFormClosed;
                Application.Run(screensaver.monitors[0]);
                return;
            }

            if (action != Actions.Config)
            {
                Cursor.Hide();
                Application.AddMessageFilter(new MouseMessageFilter());
                MouseMessageFilter.MouseMove += screensaver.MouseMove;
                MouseMessageFilter.MouseClick += screensaver.MouseClick;
            }

            Application.Run(screensaver);
        }
    }
}
