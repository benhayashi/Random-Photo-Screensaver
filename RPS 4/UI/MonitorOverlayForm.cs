using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace RPS.UI
{
    /// <summary>
    /// Owned, click-through overlay forms placed above each Monitor's libmpv surface:
    /// 1. A hardware-composited pure-black FadeCurtainForm (Opacity 0..1) for artifact-free Fade-to-Black.
    /// 2. A transparent 4K-scaled HUD overlay for clock, filename, metadata, and toast messages.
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

        private readonly FadeCurtainForm _curtain;
        private readonly System.Windows.Forms.Timer _animTimer;
        private readonly System.Windows.Forms.Timer _toastTimer;
        private readonly System.Windows.Forms.Timer _clockTimer;
        private readonly Stopwatch _fadeStopwatch = new();

        private double _curtainAlpha = 0.0;
        private double _fadeFrom = 0.0;
        private double _fadeTo = 0.0;
        private int _fadeDurationMs = 600;
        private Action _onFadeComplete;

        private string _filenameText = string.Empty;
        private bool _showFilename;
        private string _metadataText = string.Empty;
        private bool _showMetadata;
        private string _clockType = "none";
        private string _clockFormat = "HH:mm";
        private readonly DateTime _startTime = DateTime.Now;
        private string _toastText = string.Empty;
        private string _indexProgressText = string.Empty;
        private bool _showIndexProgress;
        private double _uiScale = 1.0;

        private static readonly Color KeyColor = Color.FromArgb(1, 1, 1);

        public MonitorOverlayForm(Rectangle bounds, double uiScale = 1.0)
        {
            _uiScale = uiScale > 0 ? uiScale : 1.0;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = bounds;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = KeyColor;
            TransparencyKey = KeyColor;
            DoubleBuffered = true;

            _curtain = new FadeCurtainForm(bounds);

            _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
            _animTimer.Tick += OnAnimationTick;

            _toastTimer = new System.Windows.Forms.Timer { Interval = 3500 };
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer.Stop();
                _toastText = string.Empty;
                Invalidate();
            };

            _clockTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _clockTimer.Tick += (_, _) =>
            {
                if (_clockType != "none") Invalidate();
            };
            _clockTimer.Start();
        }

        public new void Show(IWin32Window owner)
        {
            _curtain.Show(owner);
            base.Show(_curtain);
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

        public void SetUiScale(double scale)
        {
            _uiScale = scale > 0 ? scale : 1.0;
            Invalidate();
        }

        public void FadeOutToBlack(int durationMs, Action onBlackReached)
        {
            StartFade(_curtainAlpha, 1.0, Math.Max(50, durationMs), onBlackReached);
        }

        public void FadeInFromBlack(int durationMs)
        {
            StartFade(_curtainAlpha, 0.0, Math.Max(50, durationMs), null);
        }

        public void SetCurtainBlackImmediate()
        {
            _animTimer.Stop();
            _curtainAlpha = 1.0;
            _curtain.Opacity = 1.0;
        }

        public void ClearCurtainImmediate()
        {
            _animTimer.Stop();
            _curtainAlpha = 0.0;
            _curtain.Opacity = 0.0;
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
                var cb = _onFadeComplete;
                _onFadeComplete = null;
                cb?.Invoke();
            }
        }

        public void SetFilename(string text, bool visible)
        {
            _filenameText = text ?? string.Empty;
            _showFilename = visible;
            Invalidate();
        }

        public void SetMetadata(string text, bool visible)
        {
            _metadataText = text ?? string.Empty;
            _showMetadata = visible;
            Invalidate();
        }

        public void SetClock(string clockType, string clockFormat)
        {
            _clockType = string.IsNullOrWhiteSpace(clockType) ? "none" : clockType;
            _clockFormat = string.IsNullOrWhiteSpace(clockFormat) ? "HH:mm" : clockFormat;
            Invalidate();
        }

        public void SetIndexProgress(string text, bool visible)
        {
            _indexProgressText = text ?? string.Empty;
            _showIndexProgress = visible;
            Invalidate();
        }

        public void ShowToast(string text, bool autoFade = true)
        {
            _toastText = text ?? string.Empty;
            _toastTimer.Stop();
            if (autoFade && !string.IsNullOrEmpty(_toastText))
                _toastTimer.Start();
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(KeyColor);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            float baseFontSize = Math.Max(13f, (ClientSize.Height / 52f) * (float)_uiScale);
            float pad = baseFontSize * 1.1f;

            using var font = new Font("Segoe UI", baseFontSize, FontStyle.Regular, GraphicsUnit.Pixel);
            using var smallFont = new Font("Segoe UI", baseFontSize * 0.85f, FontStyle.Regular, GraphicsUnit.Pixel);
            using var clockFont = new Font("Segoe UI Light", baseFontSize * 2.1f, FontStyle.Regular, GraphicsUnit.Pixel);

            if (_showFilename && !string.IsNullOrEmpty(_filenameText))
            {
                DrawBadge(g, _filenameText, font, pad, ClientSize.Height - pad - baseFontSize * 2.2f);
            }

            if (_showMetadata && !string.IsNullOrEmpty(_metadataText))
            {
                float y = _showFilename ? ClientSize.Height - pad - baseFontSize * 4.6f : ClientSize.Height - pad - baseFontSize * 2.2f;
                DrawBadge(g, _metadataText, smallFont, pad, y);
            }

            if (_clockType != "none")
            {
                string clockText = _clockType == "elapsed"
                    ? (DateTime.Now - _startTime).ToString(@"hh\:mm\:ss")
                    : DateTime.Now.ToString(_clockFormat);
                var sz = g.MeasureString(clockText, clockFont);
                DrawBadge(g, clockText, clockFont, ClientSize.Width - sz.Width - pad * 1.5f, pad);
            }

            if (_showIndexProgress && !string.IsNullOrEmpty(_indexProgressText))
            {
                DrawBadge(g, _indexProgressText, smallFont, pad, pad);
            }

            if (!string.IsNullOrEmpty(_toastText))
            {
                var sz = g.MeasureString(_toastText, font);
                DrawBadge(g, _toastText, font, (ClientSize.Width - sz.Width) / 2f, pad * 1.4f);
            }
        }

        private static void DrawBadge(Graphics g, string text, Font font, float x, float y)
        {
            var size = g.MeasureString(text, font);
            var rect = new RectangleF(x - 10, y - 6, size.Width + 20, size.Height + 12);
            using var bg = new SolidBrush(Color.FromArgb(220, 14, 14, 18));
            using var fg = new SolidBrush(Color.FromArgb(255, 248, 250, 252));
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
            if (disposing)
            {
                _animTimer.Dispose();
                _toastTimer.Dispose();
                _clockTimer.Dispose();
                _curtain?.Close();
                _curtain?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
