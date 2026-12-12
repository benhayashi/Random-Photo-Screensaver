using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using RPS.Media;
using RPS.UI;
using RPS.IdleTv;

namespace RPS
{
    public partial class Monitor : Form
    {
        private readonly int id;
        private readonly Screensaver screensaver;
        private readonly bool _isPreview;

        private MpvMediaView _mpvView;
        private MonitorOverlayForm _overlay;
        private PictureBox _previewBox;
        private string _deviceName = string.Empty;
        private Rectangle _targetBounds = Rectangle.Empty;
        private long _showRequestId = 0;

        public string info = "";
        public List<long> history = new List<long>();
        public int historyPointer = -1;
        public long seedImageId;
        public int offset = 0;
        public bool paused = false;
        public bool panoramaPart = false;
        public DataRow currentImage;
        private int resetFilterCount = 0;
        public MetadataTemplate quickMetadata;
        private int _currentRotationDeg = 0;

        #region Win32 Preview Interop
        private const int GWL_STYLE = -16;
        private const int WS_CHILD = 0x40000000;

        [DllImport("user32.dll")]
        private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
        private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out Rectangle lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const int WS_EX_TOOLWINDOW = 0x00000080;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                if (!_isPreview)
                {
                    cp.ExStyle |= WS_EX_TOOLWINDOW;
                }
                return cp;
            }
        }

        private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex)
            => IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));

        private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
            => IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
        #endregion

        public Monitor(int id, Screensaver screensaver, bool isPreview = false)
        {
            this.id = id;
            this.screensaver = screensaver;
            this._isPreview = isPreview;
            InitializeComponent();

            Text = $"Monitor {id + 1} {AppSettings.Name}";

            if (_isPreview)
            {
                _previewBox = new PictureBox
                {
                    Dock = DockStyle.Fill,
                    BackColor = Color.Black,
                    SizeMode = PictureBoxSizeMode.Zoom
                };
                Controls.Add(_previewBox);
            }
            else
            {
                _mpvView = new MpvMediaView();
                _mpvView.FileLoaded += OnMpvFileLoaded;
                _mpvView.DurationDiscovered += OnMpvDurationDiscovered;
                _mpvView.LoadTimedOut += OnMpvLoadFailedOrTimedOut;
                _mpvView.EndFile += OnMpvEndFile;
                Controls.Add(_mpvView);
            }
        }

        public Monitor(Rectangle bounds, int id, Screensaver screensaver)
            : this(id, screensaver, isPreview: false)
        {
            _targetBounds = bounds;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            Bounds = bounds;
            var screen = Screen.AllScreens.FirstOrDefault(s => s.Bounds == bounds);
            _deviceName = screen?.DeviceName ?? string.Empty;
        }

        public Monitor(IntPtr previewHwnd, int id, Screensaver screensaver)
            : this(id, screensaver, isPreview: true)
        {
            SetParent(Handle, previewHwnd);
            long style = GetWindowLongPtr(Handle, GWL_STYLE).ToInt64();
            SetWindowLongPtr(Handle, GWL_STYLE, new IntPtr(style | WS_CHILD));
            GetClientRect(previewHwnd, out Rectangle parentRect);
            Size = parentRect.Size;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys code = keyData & Keys.KeyCode;
            if (!_isPreview && code is Keys.Left or Keys.Right or Keys.Up or Keys.Down)
            {
                screensaver.HandleKeyCommand(keyData);
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void Monitor_Load(object sender, EventArgs e)
        {
            if (!_isPreview)
            {
                if (_targetBounds != Rectangle.Empty)
                {
                    WindowState = FormWindowState.Normal;
                    Bounds = _targetBounds;
                    TopMost = true;
                    SetWindowPos(Handle, HWND_TOPMOST, _targetBounds.X, _targetBounds.Y, _targetBounds.Width, _targetBounds.Height, SWP_SHOWWINDOW);
                }
                StartupProfiler.Mark($"Monitor {id}: Monitor_Load start");
                InitializeMpvAndOverlay();
                StartupProfiler.Mark($"Monitor {id}: InitializeMpvAndOverlay done");
                SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
                SetForegroundWindow(Handle);
                BringToFront();
                Activate();
                Focus();
            }

            if (screensaver.action != Screensaver.Actions.Preview || id == 0)
            {
                defaultShowHide();
                if (id == 0 || !screensaver.appConfig.GetBool("syncScreens", true))
                {
                    nextImage(1, false);
                    setTimerInterval();
                    if (currentImage != null && !_isPreview)
                    {
                        _overlay?.SetCurtainBlackImmediate();
                    }
                    showImage(false);
                    if (currentImage == null || _isPreview)
                    {
                        startTimer();
                    }
                    StartupProfiler.Mark($"Monitor {id}: first image queued");
                }
            }
        }

        private void InitializeMpvAndOverlay()
        {
            var colorInfo = DisplayColorInspector.GetMonitorColorInfo(_deviceName);
            var hdrMode = DisplayColorInspector.ParseHdrMode(screensaver.appConfig.GetString("hdrMode", "auto"));
            double overrideNits = screensaver.appConfig.GetDouble("sdrWhiteNits", 0);
            var (outputHdr, sdrNits) = DisplayColorInspector.ResolveEffectiveHdrOutput(hdrMode, colorInfo, overrideNits);

            string toneMapping = screensaver.appConfig.GetString("hdrToneMapping", "bt.2446a");
            bool hwDecode = screensaver.appConfig.GetBool("hwDecode", true);

            if (!_mpvView.InitializeEngine(outputHdr, sdrNits, toneMapping, hwDecode))
            {
                // Fallback overlay notice if libmpv-2.dll is missing
                Debug.WriteLine("libmpv-2.dll could not be initialized.");
            }

            double uiScale = GetEffectiveOverlayScale();
            _overlay = new MonitorOverlayForm(Bounds, uiScale);
            _overlay.Show(this);

            if (!_mpvView.IsMpvReady)
            {
                _overlay.ShowToast("libmpv-2.dll not found in app directory. Please reinstall or copy libmpv-2.dll.", autoFade: false);
            }
        }

        private double GetEffectiveOverlayScale()
        {
            int manual = screensaver.appConfig.GetInt("uiScalePercent", 0);
            return manual > 0 ? manual / 100.0 : 1.0;
        }

        private void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            if (IsDisposed || _mpvView == null || !_mpvView.IsMpvReady) return;
            try
            {
                BeginInvoke(() =>
                {
                    var colorInfo = DisplayColorInspector.GetMonitorColorInfo(_deviceName);
                    var hdrMode = DisplayColorInspector.ParseHdrMode(screensaver.appConfig.GetString("hdrMode", "auto"));
                    double overrideNits = screensaver.appConfig.GetDouble("sdrWhiteNits", 0);
                    var (outputHdr, sdrNits) = DisplayColorInspector.ResolveEffectiveHdrOutput(hdrMode, colorInfo, overrideNits);
                    _mpvView.ApplyColorProfile(outputHdr, sdrNits, screensaver.appConfig.GetString("hdrToneMapping", "bt.2446a"));
                });
            }
            catch { }
        }

        public void defaultShowHide()
        {
            if (_overlay == null) return;
            screensaver.appConfig.EnsureMonitorDefaults(id);

            _overlay.SetUiScale(GetEffectiveOverlayScale());
            _overlay.SetFilenameOverlayStyle(screensaver.appConfig.GetString("filenameOverlayStyle", "white_shadow"));
            _overlay.SetIdlePanelProvider(screensaver.appConfig.GetBool("idleTvMode") ? screensaver.BuildIdlePanelState : null);
            _overlay.SetClock(
                screensaver.appConfig.GetString("clockM" + (id + 1), "none"),
                screensaver.appConfig.GetString("clockFormatM" + (id + 1), "HH:mm"));

            UpdateOverlayTextState();
        }

        private void UpdateOverlayTextState()
        {
            if (_overlay == null) return;
            string path = imagePath() ?? string.Empty;
            bool showFilename = screensaver.appConfig.GetBool("showFilenameM" + (id + 1));
            bool showMeta = screensaver.appConfig.GetBool("showQuickMetadataM" + (id + 1));

            _overlay.BeginUpdate();
            try
            {
                _overlay.SetFilename(path, showFilename);
                string metaText = quickMetadata != null
                    ? quickMetadata.fillTemplate(screensaver.appConfig.GetString("quickMetadata"))
                    : string.Empty;
                _overlay.SetMetadata(metaText, showMeta);
            }
            finally
            {
                _overlay.EndUpdate();
            }
        }

        public void UpdateIndexProgressOverlay(string infoText)
        {
            if (_overlay == null || IsDisposed) return;
            bool show = screensaver.appConfig.GetBool("showIndexProgressM" + (id + 1));
            try
            {
                BeginInvoke(() => _overlay?.SetIndexProgress(infoText, show));
            }
            catch { }
        }

        public string showInfoOnMonitor(string message, bool highPriority = false, bool fade = true)
        {
            if (_overlay != null && !IsDisposed && !string.IsNullOrEmpty(message))
            {
                string formatted = message.Replace("<br/>", "\n");
                try
                {
                    if (InvokeRequired)
                    {
                        BeginInvoke(() => _overlay?.ShowToast(formatted, fade));
                    }
                    else
                    {
                        _overlay.ShowToast(formatted, fade);
                    }
                }
                catch { }
            }
            return message;
        }

        public void ToggleFilenameOverlay()
        {
            string key = "showFilenameM" + (id + 1);
            bool next = !screensaver.appConfig.GetBool(key);
            screensaver.appConfig.Set(key, next ? "true" : "false");
            UpdateOverlayTextState();
        }

        public void ToggleMetadataOverlay()
        {
            string key = "showQuickMetadataM" + (id + 1);
            bool next = !screensaver.appConfig.GetBool(key);
            screensaver.appConfig.Set(key, next ? "true" : "false");
            UpdateOverlayTextState();
        }

        public void CycleClockOverlay()
        {
            string key = "clockM" + (id + 1);
            string cur = screensaver.appConfig.GetString(key, "none");
            string next = cur switch
            {
                "none" => "current",
                "current" => "elapsed",
                _ => "none"
            };
            screensaver.appConfig.Set(key, next);
            _overlay?.SetClock(next, screensaver.appConfig.GetString("clockFormatM" + (id + 1), "HH:mm"));
        }

        public void IdentifyMonitor()
        {
            _overlay?.ShowToast($"Monitor {id + 1}", autoFade: true);
        }

        public string imagePath()
        {
            return currentImage == null ? null : Convert.ToString(currentImage["path"]);
        }

        public void startTimer()
        {
            if (!paused) timer.Enabled = true;
        }

        public void showImage(bool animated)
        {
            if (currentImage == null) { StartupProfiler.Mark($"Monitor {id}: showImage skipped (currentImage=null)"); return; }
            string sourcePath = imagePath();
            if (string.IsNullOrWhiteSpace(sourcePath)) { StartupProfiler.Mark($"Monitor {id}: showImage skipped (empty path)"); return; }
            StartupProfiler.Mark($"Monitor {id}: showImage({sourcePath})");

            if (_isPreview)
            {
                ShowPreviewImage(sourcePath);
                return;
            }

            if (_mpvView == null || !_mpvView.IsMpvReady) return;

            // Pause the slide countdown while fading out, loading/decoding over SMB, and rendering the new frame;
            // OnMpvFileLoaded restarts the full display interval once the new photo is actually visible.
            timer.Stop();

            long reqId = ++_showRequestId;
            bool isVideo = screensaver.appConfig.IsVideoFile(sourcePath);
            bool fadeToBlack = animated && screensaver.appConfig.GetString("transitionMode", "fade_to_black") != "none";
            int fadeMs = GetFadeHalfMs();

            // Start decoding / transcoding / ambient-backdrop composition NOW, in parallel with the fade-out,
            // so that work is hidden inside the transition instead of adding black-screen latency after it.
            var plan = BuildMediaPlan(sourcePath, isVideo);
            plan.FadeToBlack = fadeToBlack;
            Task<string> prepared = PrepareDisplayPathAsync(plan);

            Action loadAction = () => CompleteMediaLoad(reqId, plan, prepared);

            if (fadeToBlack && _overlay != null)
            {
                _overlay.FadeOutToBlack(fadeMs, loadAction);
            }
            else
            {
                _overlay?.CancelPendingFade();
                loadAction();
            }
        }

        private bool IdleTvActive => !_isPreview && screensaver.appConfig.GetBool("idleTvMode");

        private int GetFadeHalfMs()
        {
            int total = IdleTvActive
                ? screensaver.appConfig.GetInt("idleTvFadeMs", 1800)
                : screensaver.appConfig.GetInt("transitionDurationMs", 600);
            return Math.Clamp(total, 100, 4000) / 2;
        }

        private sealed class MediaPlan
        {
            public string SourcePath;
            public long ImageId;
            public bool IsVideo;
            public bool NeedsTranscode;
            public bool NeedsMetadataLookup;
            public bool Idle;
            public bool FadeToBlack;
            public IdleTvLayout Layout;
            public int ScreenWidth;
            public int ScreenHeight;
        }

        private MediaPlan BuildMediaPlan(string sourcePath, bool isVideo)
        {
            bool needsMeta = currentImage != null &&
                             (quickMetadata == null || quickMetadata.metadata == null || quickMetadata.metadata.Count == 0) &&
                             screensaver.appConfig.GetBool("showQuickMetadataM" + (id + 1));

            var plan = new MediaPlan
            {
                SourcePath = sourcePath,
                ImageId = currentImage != null && currentImage["id"] != DBNull.Value ? Convert.ToInt64(currentImage["id"]) : 0,
                IsVideo = isVideo,
                NeedsTranscode = !isVideo && ImageTranscodeCache.NeedsTranscode(sourcePath, screensaver.appConfig),
                NeedsMetadataLookup = needsMeta,
                ScreenWidth = Math.Max(1, Bounds.Width),
                ScreenHeight = Math.Max(1, Bounds.Height)
            };

            if (IdleTvActive)
            {
                plan.Idle = true;
                int mediaW = 0, mediaH = 0;
                if (currentImage != null && currentImage.Table.Columns.Contains("display_width") && currentImage.Table.Columns.Contains("display_height"))
                {
                    mediaW = currentImage["display_width"] == DBNull.Value ? 0 : Convert.ToInt32(currentImage["display_width"]);
                    mediaH = currentImage["display_height"] == DBNull.Value ? 0 : Convert.ToInt32(currentImage["display_height"]);
                }

                var mode = IdleTvLayoutPlanner.ParseMode(screensaver.appConfig.GetString("idleTvFillMode", "smart"));
                plan.Layout = IdleTvLayoutPlanner.Plan(mode, mediaW, mediaH, plan.ScreenWidth, plan.ScreenHeight, isVideo);
            }

            return plan;
        }

        private void EnsurePlanMetadata(MediaPlan plan, long reqId)
        {
            if (!plan.NeedsMetadataLookup || string.IsNullOrWhiteSpace(plan.SourcePath)) return;
            try
            {
                var info = MediaMetadataReader.Read(plan.SourcePath, plan.IsVideo);
                if (!string.IsNullOrWhiteSpace(info.TabDelimitedMetadata))
                {
                    if (reqId == _showRequestId)
                    {
                        quickMetadata = new MetadataTemplate(info.TabDelimitedMetadata, screensaver.appConfig.GetString("quickMetadata"));
                        if (!IsDisposed && IsHandleCreated)
                        {
                            try { BeginInvoke(UpdateOverlayTextState); } catch { }
                        }
                    }
                    if (plan.ImageId > 0 && screensaver.fileNodes != null && !screensaver.readOnly)
                    {
                        screensaver.fileNodes.fileDatabase.addMetadataToDB(
                            plan.ImageId,
                            info.TabDelimitedMetadata,
                            info.RawWidth,
                            info.RawHeight,
                            info.Orientation,
                            info.DisplayWidth,
                            info.DisplayHeight,
                            info.MediaType,
                            info.IsHdr,
                            info.DurationSeconds);
                    }
                }
            }
            catch { }
        }

        private Task<string> PrepareDisplayPathAsync(MediaPlan plan)
        {
            long reqId = _showRequestId;
            if (plan.NeedsMetadataLookup)
            {
                _ = Task.Run(() => EnsurePlanMetadata(plan, reqId));
            }

            if (plan.Idle && plan.Layout == IdleTvLayout.ContainWithBackdrop && !plan.IsVideo)
            {
                return Task.Run(() =>
                {
                    try
                    {
                        return IdleTvBackdropComposer.EnsureComposite(plan.SourcePath, plan.ScreenWidth, plan.ScreenHeight);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("Idle TV backdrop failed, falling back to contain: " + ex.Message);
                        plan.Layout = IdleTvLayout.Contain;
                        return plan.NeedsTranscode ? TryTranscode(plan) : plan.SourcePath;
                    }
                });
            }

            if (plan.NeedsTranscode)
            {
                return Task.Run(() => TryTranscode(plan));
            }

            return Task.FromResult(plan.SourcePath);
        }

        private string TryTranscode(MediaPlan plan)
        {
            try
            {
                int maxDim = Math.Max(plan.ScreenWidth, plan.ScreenHeight);
                return ImageTranscodeCache.ResolveDisplayPath(plan.SourcePath, screensaver.appConfig, maxDim);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Transcode failed: " + ex.Message);
                return plan.SourcePath;
            }
        }

        private void CompleteMediaLoad(long reqId, MediaPlan plan, Task<string> prepared)
        {
            if (prepared.IsCompletedSuccessfully)
            {
                DispatchToMpv(reqId, plan, prepared.Result);
                return;
            }

            prepared.ContinueWith(t =>
            {
                if (IsDisposed || reqId != _showRequestId) return;
                DispatchToMpv(reqId, plan, t.IsFaulted || t.IsCanceled ? plan.SourcePath : t.Result);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void DispatchToMpv(long reqId, MediaPlan plan, string displayPath)
        {
            if (IsDisposed || reqId != _showRequestId) return;
            StartupProfiler.Mark($"Monitor {id}: DispatchToMpv({displayPath}) ready={_mpvView?.IsMpvReady}");

            string sourcePath = plan.SourcePath;
            bool isVideo = plan.IsVideo;

            bool cover = screensaver.appConfig.GetString("fitTo", "contain") == "cover";
            bool stretch = isVideo
                ? screensaver.appConfig.GetBool("stretchSmallVideos")
                : screensaver.appConfig.GetBool("stretchSmallImages");
            double alignY = 0.0;

            if (plan.Idle)
            {
                // Idle TV owns the fit: ambient frames are pre-sized to the screen, otherwise cover (top-biased) or plain contain.
                cover = plan.Layout == IdleTvLayout.Cover;
                stretch = true;
                alignY = cover && !isVideo ? IdleTvLayoutPlanner.CoverAlignY : 0.0;
            }
            bool mute = screensaver.appConfig.GetBool("videosMute", true);
            bool loop = screensaver.appConfig.GetBool("videosLoop", true);

            double startSec = 0;
            if (isVideo && screensaver.appConfig.GetString("videosPlay", "clip") == "clip")
            {
                double dur = quickMetadata != null && currentImage.Table.Columns.Contains("duration_sec") && currentImage["duration_sec"] != DBNull.Value
                    ? Convert.ToDouble(currentImage["duration_sec"])
                    : 0;
                double intervalSec = timer.Interval / 1000.0;
                if (dur > intervalSec + 2.0)
                {
                    startSec = Random.Shared.NextDouble() * (dur - intervalSec);
                }
            }

            // If Magick.NET transcoded/composed it, AutoOrient already baked rotation in
            int rot = (!string.Equals(displayPath, sourcePath, StringComparison.OrdinalIgnoreCase)) ? 0 : _currentRotationDeg;
            UpdateOverlayTextState();
            _mpvView.LoadMedia(displayPath, isVideo, startSec, mute, loop, cover, stretch, rot, alignY, clearBehindCurtain: plan.FadeToBlack);
        }

        private void OnMpvFileLoaded(object sender, EventArgs e)
        {
            StartupProfiler.Mark($"Monitor {id}: OnMpvFileLoaded");
            _overlay?.FadeInFromBlack(GetFadeHalfMs());
            if (!paused && (id == 0 || !screensaver.appConfig.GetBool("syncScreens", true)))
            {
                setTimerInterval();
                startTimer();
            }
        }

        private void OnMpvDurationDiscovered(object sender, double durationSec)
        {
            if (currentImage == null) return;
            string path = imagePath();
            if (!screensaver.appConfig.IsVideoFile(path)) return;

            if (screensaver.appConfig.GetString("videosPlay", "clip") == "entire" && durationSec > 0)
            {
                int ms = (int)Math.Min(int.MaxValue - 1000, durationSec * 1000.0);
                if (ms > timer.Interval)
                {
                    timer.Stop();
                    timer.Interval = ms;
                    startTimer();
                }
            }
        }

        private void OnMpvLoadFailedOrTimedOut(object sender, EventArgs e)
        {
            string failedPath = imagePath();
            DataRow failedRow = currentImage;
            StartupProfiler.Mark($"Monitor {id}: OnMpvLoadFailedOrTimedOut({failedPath})");
            Debug.WriteLine($"Skipping stalled/unplayable file on monitor {id + 1}: {failedPath}");

            if (failedRow != null)
            {
                long failedId = failedRow["id"] != DBNull.Value ? Convert.ToInt64(failedRow["id"]) : 0;
                if (failedId > 0 && !string.IsNullOrEmpty(failedPath))
                {
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            if (!File.Exists(failedPath))
                            {
                                screensaver.fileNodes?.deleteFromDB(failedId);
                            }
                        }
                        catch { }
                    });
                }
            }

            nextImage(1, false);
            if (currentImage != null)
            {
                showImage(false);
            }
            else
            {
                _overlay?.FadeInFromBlack(150);
                startTimer();
            }
        }

        private void OnMpvEndFile(object sender, int error)
        {
            if (error < 0)
            {
                OnMpvLoadFailedOrTimedOut(sender, EventArgs.Empty);
            }
        }

        private void ShowPreviewImage(string sourcePath)
        {
            if (_previewBox == null || screensaver.appConfig.IsVideoFile(sourcePath)) return;
            Task.Run(() =>
            {
                try
                {
                    return ImageTranscodeCache.NeedsTranscode(sourcePath, screensaver.appConfig)
                        ? ImageTranscodeCache.LoadBitmapForWallpaper(sourcePath)
                        : new Bitmap(sourcePath);
                }
                catch { return null; }
            }).ContinueWith(t =>
            {
                if (IsDisposed || _previewBox == null || t.Result == null) return;
                var old = _previewBox.Image;
                _previewBox.Image = t.Result;
                old?.Dispose();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        public void readMetadataImage()
        {
            if (currentImage == null) return;
            _currentRotationDeg = 0;

            long imgId = Convert.ToInt64(currentImage["id"]);
            string metaStr = screensaver.fileNodes.getMetadataById(imgId);
            quickMetadata = new MetadataTemplate(metaStr, screensaver.appConfig.GetString("quickMetadata"));

            if (screensaver.appConfig.GetBool("exifRotate", true) && !screensaver.appConfig.IsVideoFile(imagePath()))
            {
                if (quickMetadata.metadata.TryGetValue("orientation#", out string orientStr) && int.TryParse(orientStr, out int orient))
                {
                    _currentRotationDeg = orient switch
                    {
                        3 => 180,
                        6 => 90,
                        8 => 270,
                        _ => 0
                    };
                }
            }
        }

        public void rotateImage(int deg)
        {
            _currentRotationDeg = (_currentRotationDeg + deg) % 360;
            showImage(false);

            if (screensaver.appConfig.GetBool("saveExifOnRotation") && currentImage != null)
            {
                string path = imagePath();
                if (!backupImageCheck(screensaver.appConfig.GetBool("backupExifOnRotation"))) return;

                try
                {
                    int[] rotate90 = { 1, 8, 3, 6, 1, 0, 2, 7, 4, 5, 2 };
                    int[] rotate180 = { 1, 3, 1, 2, 4, 2, 5, 7, 5, 6, 8, 6 };
                    int orientation = 1;
                    if (quickMetadata?.metadata.TryGetValue("orientation#", out string oStr) == true)
                        int.TryParse(oStr, out orientation);
                    if (orientation < 1 || orientation > 8) orientation = 1;

                    int i = 0;
                    int newOrientation = orientation;
                    if (deg == 180)
                    {
                        while (i < rotate180.Length - 1 && rotate180[i] != orientation) i++;
                        newOrientation = rotate180[i + 1];
                    }
                    else
                    {
                        while (i < rotate90.Length - 1 && rotate90[i] != orientation) i++;
                        if (deg == 90) i = i > 0 ? i - 1 : 3;
                        else i++;
                        newOrientation = rotate90[i];
                    }

                    long imageId = Convert.ToInt64(currentImage["id"]);
                    MediaMetadataWriter.SetOrientation(path, newOrientation);
                    screensaver.fileNodes.RefreshFileMetadata(imageId, path);
                    readMetadataImage();
                    showImage(false);
                    showInfoOnMonitor("Orientation saved", false, true);
                }
                catch (Exception e)
                {
                    showInfoOnMonitor(e.Message, true);
                }
            }
        }

        public void rateImage(int rating)
        {
            if (!screensaver.appConfig.GetBool("saveExifRating") || currentImage == null)
            {
                showInfoOnMonitor("Ratings not enabled in settings", true);
                return;
            }
            if (!backupImageCheck(screensaver.appConfig.GetBool("backupOnExifRating")))
            {
                showInfoOnMonitor("Backup failed - star rating not set", true);
                return;
            }

            try
            {
                string path = imagePath();
                long imageId = Convert.ToInt64(currentImage["id"]);
                MediaMetadataWriter.SetRating(path, rating);
                screensaver.fileNodes.RefreshFileMetadata(imageId, path);
                readMetadataImage();
                showInfoOnMonitor($"Star rating set to {rating} stars", true);
            }
            catch (Exception e)
            {
                showInfoOnMonitor(e.Message, true);
            }
        }

        public bool backupImageCheck(bool backItUp)
        {
            if (!backItUp || currentImage == null) return true;
            string path = imagePath();
            string bak = path + ".bak";
            if (!File.Exists(bak))
            {
                try { File.Copy(path, bak); }
                catch (Exception e) { showInfoOnMonitor(e.Message, true); return false; }
            }
            return true;
        }

        public void renameFile()
        {
            string path = imagePath();
            if (string.IsNullOrEmpty(path)) return;
            using var dlg = new Form
            {
                Text = "Rename File",
                Width = 460,
                Height = 140,
                StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false
            };
            var tb = new TextBox { Left = 14, Top = 16, Width = 415, Text = Path.GetFileName(path) };
            var ok = new Button { Text = "Rename", Left = 260, Top = 54, Width = 80, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "Cancel", Left = 349, Top = 54, Width = 80, DialogResult = DialogResult.Cancel };
            dlg.Controls.AddRange(new Control[] { tb, ok, cancel });
            dlg.AcceptButton = ok;
            dlg.CancelButton = cancel;

            Cursor.Show();
            var res = dlg.ShowDialog(this);
            Cursor.Hide();

            if (res == DialogResult.OK && !string.IsNullOrWhiteSpace(tb.Text) && tb.Text != Path.GetFileName(path))
            {
                string target = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, tb.Text);
                if (File.Exists(target))
                {
                    MessageBox.Show($"'{target}' already exists!", "File exists", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                else
                {
                    try
                    {
                        File.Move(path, target);
                        screensaver.fileNodes.updatePath(Convert.ToInt64(currentImage["id"]), target);
                        currentImage["path"] = target;
                        UpdateOverlayTextState();
                    }
                    catch (Exception e)
                    {
                        MessageBox.Show(e.Message, "Error renaming file", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                }
            }
        }

        public static string NoImagesFoundMessage(bool readOnly)
        {
            return readOnly
                ? $"{Constants.NoImagesFound}\n{Constants.CloseOtherVersions}\n{Constants.PressSForSetup}"
                : $"{Constants.NoImagesFound}\n{Constants.PressSForSetup}";
        }

        public bool fileExistsOnDisk(DataRow dr)
        {
            if (dr == null) return true;
            string p = Convert.ToString(dr["path"]);
            bool delete = string.IsNullOrEmpty(p) || !File.Exists(p);
            if (!delete && screensaver.appConfig.GetBool("ignoreHiddenFiles", true))
            {
                try
                {
                    if ((File.GetAttributes(p) & FileAttributes.Hidden) == FileAttributes.Hidden)
                        delete = true;
                }
                catch { delete = true; }
            }

            if (delete)
            {
                screensaver.fileNodes.deleteFromDB(Convert.ToInt64(dr["id"]));
                currentImage = null;
                if (++resetFilterCount > 10)
                {
                    resetFilterCount = 0;
                    screensaver.fileNodes.resetFilter();
                }
                if (screensaver.fileNodes.getNrImagesFilter() == 0)
                {
                    screensaver.showInfoOnMonitors(NoImagesFoundMessage(screensaver.readOnly), true);
                }
                return false;
            }
            return true;
        }

        public DataRow offsetImage(int i)
        {
            if (screensaver.GetOrder() == Config.Order.Random)
            {
                offset += i;
                currentImage = screensaver.fileNodes.getImageById(seedImageId, offset);
                readMetadataImage();
                return currentImage;
            }
            return i > 0 ? nextImage(1, false) : previousImage(1, false);
        }

        public void historyAdd(long id)
        {
            history.Add(id);
            int max = screensaver.appConfig.GetInt("maxHistory", 10000);
            if (max > 0)
            {
                while (history.Count > max)
                {
                    historyPointer--;
                    history.RemoveAt(0);
                }
            }
        }

        public void setHistory(List<long> history, int offset)
        {
            this.history = history ?? new List<long>();
            this.historyPointer = this.history.Count;
            this.offset = offset;
        }

        public List<long> historyLastEntries(int count)
        {
            if (count <= 0 || history.Count == 0) return new List<long>();
            int start = Math.Max(0, historyPointer - count + 1);
            int take = Math.Min(count, history.Count - start);
            return take > 0 ? history.GetRange(start, take) : new List<long>();
        }

        public DataRow previousImage(int step, bool panoramaShownPreviously, bool setCurrentImage = true)
        {
            DataRow nextRow = currentImage;
            long nextSeed = seedImageId;
            int nextPtr = historyPointer;

            if (screensaver.GetOrder() == Config.Order.Random)
            {
                nextPtr -= step;
                if (nextPtr < 0)
                {
                    nextPtr = 0;
                    showInfoOnMonitor("You've reached the first image");
                }
                if (history.Count > 0)
                {
                    if (nextPtr >= history.Count) nextPtr = history.Count - 1;
                    long imgId = history[nextPtr];
                    nextRow = screensaver.fileNodes.getImageById(imgId, offset);
                    nextSeed = imgId;
                }
            }
            else if (currentImage != null)
            {
                int nrMon = screensaver.currentMonitor != Screensaver.CM_ALL ? 1 : screensaver.monitors.Length;
                int stepBy = (screensaver.appConfig.GetString("mmImages") == "same" || (setCurrentImage && screensaver.appConfig.GetString("mmImages") == "slide"))
                    ? step * -1
                    : (step + nrMon - 1) * -1;
                nextRow = screensaver.fileNodes.getSequentialImage(Convert.ToInt64(currentImage["id"]), stepBy, !setCurrentImage);
            }

            if (setCurrentImage)
            {
                currentImage = nextRow;
                seedImageId = nextSeed;
                historyPointer = nextPtr;
                readMetadataImage();
            }
            return nextRow;
        }

        public DataRow nextImage(int step, bool panoramaShownPreviously)
        {
            if (id != 0)
            {
                string mm = screensaver.appConfig.GetString("mmImages", "different");
                if (mm == "same")
                {
                    currentImage = screensaver.monitors[0].currentImage;
                    readMetadataImage();
                    return currentImage;
                }
                if (mm == "slide")
                {
                    int extra = screensaver.GetOrder() == Config.Order.Random ? 0 : -1;
                    currentImage = screensaver.monitors[0].previousImage(id + extra, panoramaShownPreviously, false);
                    readMetadataImage();
                    return currentImage;
                }
            }

            if (screensaver.fileNodes == null) return null;

            if (screensaver.GetOrder() == Config.Order.Random)
            {
                historyPointer += step;
                if (historyPointer < history.Count)
                {
                    currentImage = screensaver.fileNodes.getImageById(history[historyPointer], offset);
                    if (currentImage != null) seedImageId = Convert.ToInt64(currentImage["id"]);
                }
                else
                {
                    historyPointer = history.Count;
                    currentImage = screensaver.fileNodes.getRandomImage();
                    if (currentImage != null)
                    {
                        long cid = Convert.ToInt64(currentImage["id"]);
                        historyAdd(cid);
                        seedImageId = cid;
                        if (offset != 0) currentImage = screensaver.fileNodes.getImageById(seedImageId, offset);
                    }
                }
            }
            else
            {
                currentImage = screensaver.fileNodes.getSequentialImage(step);
            }

            if (currentImage != null)
            {
                screensaver.appendDebugFile(id, Convert.ToString(currentImage["path"]));
                readMetadataImage();
            }
            return currentImage;
        }

        public void setTimerInterval()
        {
            if (id == 0 || !screensaver.appConfig.GetBool("syncScreens", true))
            {
                int timeout = Math.Max(1, screensaver.appConfig.GetInt("timeout", 10)) * 1000;
                if (IdleTvActive)
                {
                    // Idle TV: one long, steady interval (no random jitter).
                    timeout = Math.Max(10, screensaver.appConfig.GetInt("idleTvIntervalSeconds", 120)) * 1000;
                }
                else if (screensaver.appConfig.GetBool("variableTimeout"))
                {
                    int tMin = Math.Max(1000, Math.Min(timeout, screensaver.appConfig.GetInt("timeoutMax", 20) * 1000));
                    int tMax = Math.Max(tMin, screensaver.appConfig.GetInt("timeoutMax", 20) * 1000);
                    timeout = Random.Shared.Next(tMin, tMax + 1);
                }
                timer.Interval = timeout;
            }
            if (screensaver.appConfig.GetBool("syncScreens", true) && id == 0 && screensaver.monitors != null)
            {
                foreach (var m in screensaver.monitors)
                {
                    if (m != null) m.timer.Interval = timer.Interval;
                }
            }
        }

        public void timer_Tick(object sender, EventArgs e)
        {
            nextImage(1, false);
            if (currentImage == null || string.IsNullOrEmpty(imagePath()))
            {
                timer.Interval = Math.Min(60000, timer.Interval * 2);
                return;
            }

            setTimerInterval();
            showImage(true);

            if (id == 0 && screensaver.appConfig.GetBool("syncScreens", true) && screensaver.monitors != null)
            {
                for (int i = 1; i < screensaver.monitors.Length; i++)
                {
                    if (screensaver.currentMonitor == Screensaver.CM_ALL || screensaver.currentMonitor == i)
                    {
                        screensaver.monitors[i].timer.Stop();
                        screensaver.monitors[i].nextImage(1, false);
                        screensaver.monitors[i].showImage(true);
                    }
                }
            }
        }

        public void HideImmediate()
        {
            try
            {
                timer.Stop();
                _mpvView?.StopPlayback();
                if (_overlay != null && !_overlay.IsDisposed)
                {
                    _overlay.Hide();
                }
                Hide();
            }
            catch { }
        }

        public void SetMonitorTopMost(bool topMost)
        {
            if (IsDisposed) return;
            TopMost = topMost;
            if (_overlay != null && !_overlay.IsDisposed)
            {
                _overlay.SetOverlayTopMost(topMost);
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (!_isPreview)
            {
                SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
                if (_overlay != null && !_overlay.IsDisposed)
                {
                    _overlay.Dispose();
                }
                _mpvView?.Dispose();
            }
            _previewBox?.Image?.Dispose();
            base.OnFormClosed(e);
        }
    }
}
