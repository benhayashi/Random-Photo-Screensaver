using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using RPS.IdleTv;

namespace RPS.UI
{
    /// <summary>
    /// Owned, click-through overlay forms placed above each Monitor's libmpv surface:
    /// 1. A hardware-composited pure-black FadeCurtainForm (Opacity 0..1) for artifact-free Fade-to-Black.
    /// 2. A per-pixel alpha layered HUD window (UpdateLayeredWindow) for crisp 4K anti-aliased text
    ///    (defaulting to plain black filename text with no inverse background pill).
    /// </summary>
    public sealed class MonitorOverlayForm : Form
    {
        private sealed class FadeCurtainForm : Form
        {
            public FadeCurtainForm(Rectangle bounds)
            {
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                Bounds = bounds;
                ShowInTaskbar = false;
                TopMost = true;
                BackColor = Color.Black;
                Opacity = 0.0;
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    const int WS_EX_TRANSPARENT = 0x00000020;
                    const int WS_EX_TOOLWINDOW = 0x00000080;
                    const int WS_EX_NOACTIVATE = 0x08000000;
                    cp.ExStyle |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                    return cp;
                }
            }

            protected override bool ShowWithoutActivation => true;
        }

        #region Win32 Layered Window Interop
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int ULW_ALPHA = 0x00000002;
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Point
        {
            public int X;
            public int Y;
            public Win32Point(int x, int y) { X = x; Y = y; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Size
        {
            public int Width;
            public int Height;
            public Win32Size(int w, int h) { Width = w; Height = h; }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
        }

        [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool UpdateLayeredWindow(
            IntPtr hwnd,
            IntPtr hdcDst,
            ref Win32Point pptDst,
            ref Win32Size psize,
            IntPtr hdcSrc,
            ref Win32Point pptSrc,
            uint crKey,
            ref BLENDFUNCTION pblend,
            uint dwFlags);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);
        #endregion

        private readonly Rectangle _fullBounds;
        private readonly FadeCurtainForm _curtain;
        private readonly System.Windows.Forms.Timer _animTimer;
        private readonly System.Windows.Forms.Timer _toastTimer;
        private readonly System.Windows.Forms.Timer _clockTimer;
        private readonly Stopwatch _fadeStopwatch = new();

        private IntPtr _dibDc = IntPtr.Zero;
        private IntPtr _dibBitmap = IntPtr.Zero;
        private IntPtr _dibOldBitmap = IntPtr.Zero;
        private IntPtr _dibBits = IntPtr.Zero;
        private Size _dibSize = Size.Empty;
        private int _updateDepth = 0;
        private bool _refreshDirty = false;

        private double _curtainAlpha = 0.0;
        private double _fadeFrom = 0.0;
        private double _fadeTo = 0.0;
        private int _fadeDurationMs = 600;
        private Action _onFadeComplete;

        private string _filenameText = string.Empty;
        private bool _showFilename;
        private string _filenameStyle = "white_shadow";
        private string _metadataText = string.Empty;
        private bool _showMetadata;
        private string _clockType = "none";
        private string _clockFormat = "HH:mm";
        private readonly DateTime _startTime = DateTime.Now;
        private string _toastText = string.Empty;
        private string _indexProgressText = string.Empty;
        private bool _showIndexProgress;
        private double _uiScale = 1.0;
        private bool _disposed;
        private bool _surfaceWasNonEmpty = true;
        private Func<IdleTvPanelState> _idlePanelProvider;
        private IdleTvPanelState _idlePanel = IdleTvPanelState.Hidden;
        private string _lastClockText = string.Empty;

        public string FilenameOverlayStyle => _filenameStyle;

        public MonitorOverlayForm(Rectangle bounds, double uiScale = 1.0)
        {
            _fullBounds = bounds;
            _uiScale = uiScale > 0 ? uiScale : 1.0;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = bounds;
            ShowInTaskbar = false;
            TopMost = true;

            // Keep curtain parked at 1x1 when transparent so Windows DWM does not alpha-composite
            // an invisible 4K layered surface over libmpv during 60fps video playback.
            _curtain = new FadeCurtainForm(new Rectangle(bounds.X, bounds.Y, 1, 1));

            _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
            _animTimer.Tick += OnAnimationTick;

            _toastTimer = new System.Windows.Forms.Timer { Interval = 3500 };
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer.Stop();
                _toastText = string.Empty;
                RefreshLayeredSurface();
            };

            _clockTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _clockTimer.Tick += (_, _) => OnHudTick();
            _clockTimer.Start();
        }

        public new void Show(IWin32Window owner)
        {
            _curtain.Show(owner);
            base.Show(_curtain);
            RefreshLayeredSurface();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        public void SetOverlayTopMost(bool topMost)
        {
            if (_disposed || IsDisposed) return;
            TopMost = topMost;
            if (_curtain != null && !_curtain.IsDisposed)
            {
                _curtain.TopMost = topMost;
            }
        }

        public void SetUiScale(double scale)
        {
            _uiScale = scale > 0 ? scale : 1.0;
            RefreshLayeredSurface();
        }

        /// <summary>
        /// Installs (or clears, with null) the Idle TV panel provider. The provider is polled once per second, but the
        /// 4K layered surface is only re-rendered when the panel state actually changes (about once a minute).
        /// </summary>
        public void SetIdlePanelProvider(Func<IdleTvPanelState> provider)
        {
            _idlePanelProvider = provider;
            _idlePanel = provider?.Invoke() ?? IdleTvPanelState.Hidden;
            RefreshLayeredSurface();
        }

        private void OnHudTick()
        {
            bool dirty = false;

            if (_idlePanelProvider != null)
            {
                var next = _idlePanelProvider() ?? IdleTvPanelState.Hidden;
                if (!Equals(next, _idlePanel))
                {
                    _idlePanel = next;
                    dirty = true;
                }
            }
            else if (_idlePanel.Visible)
            {
                _idlePanel = IdleTvPanelState.Hidden;
                dirty = true;
            }

            if (_clockType != "none" && GetClockText() != _lastClockText)
            {
                dirty = true;
            }

            if (dirty) RefreshLayeredSurface();
        }

        private string GetClockText()
        {
            if (_clockType == "elapsed")
                return (DateTime.Now - _startTime).ToString(@"hh\:mm\:ss");

            try { return DateTime.Now.ToString(_clockFormat); }
            catch (FormatException) { return DateTime.Now.ToString("HH:mm"); }
        }

        public void SetFilenameOverlayStyle(string style)
        {
            string normalized = string.IsNullOrWhiteSpace(style) ? "white_shadow" : style.Trim().ToLowerInvariant();
            if (_filenameStyle == normalized) return;
            _filenameStyle = normalized;
            RefreshLayeredSurface();
        }

        public void BeginUpdate()
        {
            _updateDepth++;
        }

        public void EndUpdate()
        {
            if (_updateDepth > 0) _updateDepth--;
            if (_updateDepth == 0 && _refreshDirty)
            {
                _refreshDirty = false;
                RefreshLayeredSurface();
            }
        }

        private void EnsureCurtainExpanded(bool expanded)
        {
            if (_curtain == null || _curtain.IsDisposed) return;
            Rectangle target = expanded
                ? _fullBounds
                : new Rectangle(_fullBounds.X, _fullBounds.Y, 1, 1);
            if (_curtain.Bounds != target)
            {
                _curtain.Bounds = target;
            }
        }

        public void CancelPendingFade()
        {
            _animTimer.Stop();
            _onFadeComplete = null;
        }

        public void FadeOutToBlack(int durationMs, Action onBlackReached)
        {
            EnsureCurtainExpanded(true);
            StartFade(_curtainAlpha, 1.0, Math.Max(50, durationMs), onBlackReached);
        }

        public void FadeInFromBlack(int durationMs)
        {
            if (_curtainAlpha <= 0.005)
            {
                ClearCurtainImmediate();
                return;
            }
            EnsureCurtainExpanded(true);
            StartFade(_curtainAlpha, 0.0, Math.Max(50, durationMs), () => EnsureCurtainExpanded(false));
        }

        public void SetCurtainBlackImmediate()
        {
            _animTimer.Stop();
            _onFadeComplete = null;
            EnsureCurtainExpanded(true);
            _curtainAlpha = 1.0;
            _curtain.Opacity = 1.0;
        }

        public void ClearCurtainImmediate()
        {
            _animTimer.Stop();
            _onFadeComplete = null;
            _curtainAlpha = 0.0;
            _curtain.Opacity = 0.0;
            EnsureCurtainExpanded(false);
        }

        private void StartFade(double from, double to, int durationMs, Action onComplete)
        {
            _fadeFrom = from;
            _fadeTo = to;
            _fadeDurationMs = durationMs;
            _onFadeComplete = onComplete;
            _fadeStopwatch.Restart();
            _animTimer.Start();
        }

        private void OnAnimationTick(object sender, EventArgs e)
        {
            double t = Math.Min(1.0, _fadeStopwatch.Elapsed.TotalMilliseconds / _fadeDurationMs);
            double eased = t * t * (3.0 - 2.0 * t);
            _curtainAlpha = _fadeFrom + (_fadeTo - _fadeFrom) * eased;
            _curtain.Opacity = Math.Clamp(_curtainAlpha, 0.0, 1.0);

            if (t >= 1.0)
            {
                _animTimer.Stop();
                if (_curtainAlpha <= 0.005)
                {
                    EnsureCurtainExpanded(false);
                }
                var cb = _onFadeComplete;
                _onFadeComplete = null;
                cb?.Invoke();
            }
        }

        public void SetFilename(string text, bool visible)
        {
            string next = text ?? string.Empty;
            if (_filenameText == next && _showFilename == visible) return;
            _filenameText = next;
            _showFilename = visible;
            RefreshLayeredSurface();
        }

        public void SetMetadata(string text, bool visible)
        {
            string next = text ?? string.Empty;
            if (_metadataText == next && _showMetadata == visible) return;
            _metadataText = next;
            _showMetadata = visible;
            RefreshLayeredSurface();
        }

        public void SetClock(string clockType, string clockFormat)
        {
            _clockType = string.IsNullOrWhiteSpace(clockType) ? "none" : clockType;
            _clockFormat = string.IsNullOrWhiteSpace(clockFormat) ? "HH:mm" : clockFormat;
            RefreshLayeredSurface();
        }

        public void SetIndexProgress(string text, bool visible)
        {
            string next = text ?? string.Empty;
            if (_indexProgressText == next && _showIndexProgress == visible) return;
            _indexProgressText = next;
            _showIndexProgress = visible;
            RefreshLayeredSurface();
        }

        public void ShowToast(string text, bool autoFade = true)
        {
            _toastText = text ?? string.Empty;
            _toastTimer.Stop();
            if (autoFade && !string.IsNullOrEmpty(_toastText))
                _toastTimer.Start();
            RefreshLayeredSurface();
        }

        /// <summary>
        /// Renders the HUD elements onto a 32-bit ARGB bitmap for per-pixel alpha layered compositing
        /// (also directly testable in unit tests without needing screen capture).
        /// </summary>
        public Bitmap RenderHudBitmap(Size surfaceSize)
        {
            int w = Math.Max(1, surfaceSize.Width);
            int h = Math.Max(1, surfaceSize.Height);
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.Transparent);
            DrawHudContent(g, w, h);
            return bmp;
        }

        private void DrawHudContent(Graphics g, int w, int h)
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            IdleTvPanelRenderer.Draw(g, new Size(w, h), _idlePanel, _uiScale);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            float baseFontSize = Math.Max(13f, (h / 52f) * (float)_uiScale);
            float pad = baseFontSize * 1.1f;

            using var font = new Font("Segoe UI", baseFontSize, FontStyle.Regular, GraphicsUnit.Pixel);
            using var clockFont = new Font("Segoe UI Light", baseFontSize * 2.1f, FontStyle.Regular, GraphicsUnit.Pixel);

            if (_showFilename && !string.IsNullOrEmpty(_filenameText))
            {
                DrawStyledOverlayItem(g, _filenameText, font, pad, h - pad - baseFontSize * 2.1f, _filenameStyle);
            }

            if (_showMetadata && !string.IsNullOrEmpty(_metadataText))
            {
                float y = _showFilename ? h - pad - baseFontSize * 4.1f : h - pad - baseFontSize * 2.1f;
                DrawStyledOverlayItem(g, _metadataText, font, pad, y, _filenameStyle);
            }

            if (_clockType != "none")
            {
                string clockText = GetClockText();
                _lastClockText = clockText;
                var sz = g.MeasureString(clockText, clockFont);
                DrawStyledOverlayItem(g, clockText, clockFont, w - sz.Width - pad * 1.5f, pad, _filenameStyle);
            }

            if (_showIndexProgress && !string.IsNullOrEmpty(_indexProgressText))
            {
                DrawStyledOverlayItem(g, _indexProgressText, font, pad, pad, _filenameStyle);
            }

            if (!string.IsNullOrEmpty(_toastText))
            {
                var sz = g.MeasureString(_toastText, font);
                DrawBadge(g, _toastText, font, (w - sz.Width) / 2f, pad * 1.4f);
            }
        }

        private bool HasVisibleHudContent()
        {
            return _idlePanel.Visible
                || (_showFilename && !string.IsNullOrEmpty(_filenameText))
                || (_showMetadata && !string.IsNullOrEmpty(_metadataText))
                || _clockType != "none"
                || (_showIndexProgress && !string.IsNullOrEmpty(_indexProgressText))
                || !string.IsNullOrEmpty(_toastText);
        }

        private unsafe bool EnsureDibSurface(IntPtr screenDc, int w, int h)
        {
            if (_dibDc != IntPtr.Zero && _dibBitmap != IntPtr.Zero && _dibBits != IntPtr.Zero && _dibSize.Width == w && _dibSize.Height == h)
            {
                NativeMemory.Clear((void*)_dibBits, (nuint)((long)w * h * 4));
                return true;
            }

            ReleaseDibSurface();

            _dibDc = CreateCompatibleDC(screenDc);
            if (_dibDc == IntPtr.Zero) return false;

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h, // top-down DIB matches GDI+ scan0 origin
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };

            _dibBitmap = CreateDIBSection(screenDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
            if (_dibBitmap == IntPtr.Zero || _dibBits == IntPtr.Zero)
            {
                ReleaseDibSurface();
                return false;
            }

            _dibOldBitmap = SelectObject(_dibDc, _dibBitmap);
            _dibSize = new Size(w, h);
            NativeMemory.Clear((void*)_dibBits, (nuint)((long)w * h * 4));
            return true;
        }

        private void ReleaseDibSurface()
        {
            if (_dibOldBitmap != IntPtr.Zero && _dibDc != IntPtr.Zero)
            {
                SelectObject(_dibDc, _dibOldBitmap);
                _dibOldBitmap = IntPtr.Zero;
            }
            if (_dibBitmap != IntPtr.Zero)
            {
                DeleteObject(_dibBitmap);
                _dibBitmap = IntPtr.Zero;
            }
            if (_dibDc != IntPtr.Zero)
            {
                DeleteDC(_dibDc);
                _dibDc = IntPtr.Zero;
            }
            _dibBits = IntPtr.Zero;
            _dibSize = Size.Empty;
        }

        private void RefreshLayeredSurface()
        {
            if (_updateDepth > 0)
            {
                _refreshDirty = true;
                return;
            }
            if (_disposed || IsDisposed || !IsHandleCreated || !Visible) return;
            if (Bounds.Width <= 0 || Bounds.Height <= 0) return;

            bool hasContent = HasVisibleHudContent();
            if (!hasContent && !_surfaceWasNonEmpty) return;
            _surfaceWasNonEmpty = hasContent;

            IntPtr screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return;

            try
            {
                int targetW = hasContent ? Bounds.Width : 1;
                int targetH = hasContent ? Bounds.Height : 1;

                if (!EnsureDibSurface(screenDc, targetW, targetH))
                    return;

                if (hasContent)
                {
                    using var viewBmp = new Bitmap(targetW, targetH, targetW * 4, PixelFormat.Format32bppPArgb, _dibBits);
                    using var g = Graphics.FromImage(viewBmp);
                    DrawHudContent(g, targetW, targetH);
                }

                var topPos = new Win32Point(Bounds.Left, Bounds.Top);
                var size = new Win32Size(targetW, targetH);
                var pointSource = new Win32Point(0, 0);
                var blend = new BLENDFUNCTION
                {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = AC_SRC_ALPHA
                };

                UpdateLayeredWindow(Handle, screenDc, ref topPos, ref size, _dibDc, ref pointSource, 0, ref blend, ULW_ALPHA);
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private static void DrawStyledOverlayItem(Graphics g, string text, Font font, float x, float y, string style)
        {
            switch (style)
            {
                case "white_plain":
                    using (var fg = new SolidBrush(Color.FromArgb(255, 255, 255, 255)))
                        g.DrawString(text, font, fg, x, y);
                    break;
                case "black_plain":
                    using (var fg = new SolidBrush(Color.FromArgb(255, 0, 0, 0)))
                        g.DrawString(text, font, fg, x, y);
                    break;
                case "frosted_dark":
                case "white_on_dark":
                    DrawCustomBadge(g, text, font, x, y, Color.FromArgb(175, 14, 14, 18), Color.FromArgb(255, 248, 250, 252));
                    break;
                case "frosted_light":
                case "black_on_light":
                    DrawCustomBadge(g, text, font, x, y, Color.FromArgb(205, 245, 247, 250), Color.FromArgb(255, 15, 23, 42));
                    break;
                case "white_shadow":
                default:
                    // Crisp white text with subtle dark drop-shadow and no background box: blends cleanly on any photo.
                    float d = Math.Max(1.2f, font.Size * 0.065f);
                    using (var shadow = new SolidBrush(Color.FromArgb(165, 0, 0, 0)))
                    using (var fg = new SolidBrush(Color.FromArgb(255, 255, 255, 255)))
                    {
                        g.DrawString(text, font, shadow, x + d, y + d);
                        g.DrawString(text, font, fg, x, y);
                    }
                    break;
            }
        }

        private static void DrawBadge(Graphics g, string text, Font font, float x, float y)
        {
            DrawCustomBadge(g, text, font, x, y, Color.FromArgb(220, 14, 14, 18), Color.FromArgb(255, 248, 250, 252));
        }

        private static void DrawCustomBadge(Graphics g, string text, Font font, float x, float y, Color bgColor, Color fgColor)
        {
            var size = g.MeasureString(text, font);
            var rect = new RectangleF(x - 10, y - 6, size.Width + 20, size.Height + 12);
            using var bg = new SolidBrush(bgColor);
            using var fg = new SolidBrush(fgColor);
            using var path = CreateRoundedRect(rect, 8f);
            g.FillPath(bg, path);
            g.DrawString(text, font, fg, x, y);
        }

        private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
        {
            var path = new GraphicsPath();
            float d = radius * 2;
            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void Dispose(bool disposing)
        {
            if (_disposed) return;
            _disposed = true;

            if (disposing)
            {
                _animTimer.Stop();
                _animTimer.Dispose();
                _toastTimer.Stop();
                _toastTimer.Dispose();
                _clockTimer.Stop();
                _clockTimer.Dispose();
                ReleaseDibSurface();

                if (Owner == _curtain)
                {
                    Owner = null;
                }
                if (_curtain != null && !_curtain.IsDisposed)
                {
                    _curtain.Dispose();
                }
            }
            base.Dispose(disposing);
        }
    }
}
