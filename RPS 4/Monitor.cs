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

namespace RPS
{
    public partial class Monitor : Form
    {
        private static readonly Random rnd = new Random();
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
                }
                InitializeMpvAndOverlay();
                SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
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
                    showImage(false);
                    startTimer();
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
            _overlay.SetClock(
                screensaver.appConfig.GetString("clock" + (id + 1), "none"),
                screensaver.appConfig.GetString("clockFormat" + (id + 1), "HH:mm"));

            UpdateOverlayTextState();
        }

        private void UpdateOverlayTextState()
        {
            if (_overlay == null) return;
            string path = imagePath() ?? string.Empty;
            bool showFilename = screensaver.appConfig.GetBool("showFilenameM" + (id + 1));
            bool showMeta = screensaver.appConfig.GetBool("showQuickMetadataM" + (id + 1));

            _overlay.SetFilename(path, showFilename);
            string metaText = quickMetadata != null
                ? quickMetadata.fillTemplate(screensaver.appConfig.GetString("quickMetadata"))
                : string.Empty;
            _overlay.SetMetadata(metaText, showMeta);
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
                try { BeginInvoke(() => _overlay?.ShowToast(message.Replace("<br/>", "\n"), fade)); } catch { }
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
            if (currentImage == null) return;
            string sourcePath = imagePath();
            if (string.IsNullOrWhiteSpace(sourcePath)) return;

            if (_isPreview)
            {
                ShowPreviewImage(sourcePath);
                return;
            }

            if (_mpvView == null || !_mpvView.IsMpvReady) return;

            long reqId = ++_showRequestId;
            bool isVideo = screensaver.appConfig.IsVideoFile(sourcePath);
            bool fadeToBlack = animated && screensaver.appConfig.GetString("transitionMode", "fade_to_black") != "none";
            int fadeMs = Math.Clamp(screensaver.appConfig.GetInt("transitionDurationMs", 600), 100, 3000) / 2;

            Action loadAction = () => BeginAsyncMediaLoad(reqId, sourcePath, isVideo);

            if (fadeToBlack && _overlay != null)
            {
                _overlay.FadeOutToBlack(fadeMs, loadAction);
            }
            else
            {
                loadAction();
            }
        }

        private void BeginAsyncMediaLoad(long reqId, string sourcePath, bool isVideo)
        {
            Task.Run(() =>
            {
                string displayPath = sourcePath;
                if (!isVideo && ImageTranscodeCache.NeedsTranscode(sourcePath, screensaver.appConfig))
                {
                    try
                    {
                        int maxDim = Math.Max(Bounds.Width, Bounds.Height);
                        displayPath = ImageTranscodeCache.ResolveDisplayPath(sourcePath, screensaver.appConfig, maxDim);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("Transcode failed: " + ex.Message);
                    }
                }
                return displayPath;
            }).ContinueWith(t =>
            {
                if (IsDisposed || reqId != _showRequestId) return;

                string displayPath = t.IsFaulted ? sourcePath : t.Result;
                bool cover = screensaver.appConfig.GetString("fitTo", "contain") == "cover";
                bool stretch = isVideo
                    ? screensaver.appConfig.GetBool("stretchSmallVideos")
                    : screensaver.appConfig.GetBool("stretchSmallImages");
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
                        startSec = rnd.NextDouble() * (dur - intervalSec);
                    }
                }

                // If Magick.NET transcoded it, AutoOrient already baked rotation in
                int rot = (!string.Equals(displayPath, sourcePath, StringComparison.OrdinalIgnoreCase)) ? 0 : _currentRotationDeg;
                UpdateOverlayTextState();
                _mpvView.LoadMedia(displayPath, isVideo, startSec, mute, loop, cover, stretch, rot);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void OnMpvFileLoaded(object sender, EventArgs e)
        {
            int fadeMs = Math.Clamp(screensaver.appConfig.GetInt("transitionDurationMs", 600), 100, 3000) / 2;
            _overlay?.FadeInFromBlack(fadeMs);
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
            Debug.WriteLine($"Skipping stalled/unplayable file on monitor {id + 1}: {imagePath()}");
            _overlay?.FadeInFromBlack(150);
            nextImage(1, false);
            showImage(false);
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

                    screensaver.fileNodes.exifToolCommand($"{path}\n-P\n-overwrite_original\n-n\n-Orientation={newOrientation}");
                    string meta = screensaver.fileNodes.exifToolGetMetadata(path + Constants.ExifToolMetadataOptions, Convert.ToInt64(currentImage["id"]));
                    screensaver.fileNodes.addMetadataToDB(Convert.ToInt64(currentImage["id"]), meta);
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
                int ratingPercent = rating switch { 1 => 1, 2 => 25, 3 => 50, 4 => 75, 5 => 99, _ => 0 };
                string path = imagePath();
                screensaver.fileNodes.exifToolCommand($"{path}\n-P\n-overwrite_original\n-n\n-RatingPercent={ratingPercent}\n-Rating={rating}");
                string meta = screensaver.fileNodes.exifToolGetMetadata(path + Constants.ExifToolMetadataOptions, Convert.ToInt64(currentImage["id"]));
                screensaver.fileNodes.addMetadataToDB(Convert.ToInt64(currentImage["id"]), meta);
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

            if (nextRow != null && !fileExistsOnDisk(nextRow))
                return previousImage(1, panoramaShownPreviously, setCurrentImage);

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

            if (currentImage != null && !fileExistsOnDisk(currentImage))
                return nextImage(step, panoramaShownPreviously);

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
                if (screensaver.appConfig.GetBool("variableTimeout"))
                {
                    int tMin = Math.Max(1000, Math.Min(timeout, screensaver.appConfig.GetInt("timeoutMax", 20) * 1000));
                    int tMax = Math.Max(tMin, screensaver.appConfig.GetInt("timeoutMax", 20) * 1000);
                    timeout = rnd.Next(tMin, tMax + 1);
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

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (!_isPreview)
            {
                SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
                _overlay?.Close();
                _overlay?.Dispose();
                _mpvView?.Dispose();
            }
            _previewBox?.Image?.Dispose();
            base.OnFormClosed(e);
        }
    }
}
