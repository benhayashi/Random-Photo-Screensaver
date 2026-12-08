using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace RPS.UI
{
    /// <summary>
    /// Owned, click-through transparent overlay form placed above each Monitor's libmpv surface.
    /// Handles smooth 60fps Fade-to-Black transitions and 4K-scaled HUD overlays (clock, filename, metadata, toast).
    /// </summary>
    public sealed class MonitorOverlayForm : Form
    {
        private readonly System.Windows.Forms.Timer _animTimer;
        private readonly System.Windows.Forms.Timer _toastTimer;
        private readonly System.Windows.Forms.Timer _clockTimer;
        private readonly Stopwatch _fadeStopwatch = new();

        private double _curtainAlpha = 0.0; // 0 = transparent, 1 = solid black
        private double _fadeFrom = 0.0;
        private double _fadeTo = 0.0;
        private int _fadeDurationMs = 300;
        private Action _onFadeComplete;

        private string _filenameText = string.Empty;
        private bool _showFilename;
        private string _metadataText = string.Empty;
        private bool _showMetadata;
        private string _clockType = "none";
        private string _clockFormat = "HH:mm";
        private DateTime _startTime = DateTime.Now;
        private string _toastText = string.Empty;
        private string _indexProgressText = string.Empty;
        private bool _showIndexProgress;
        private double _uiScale = 1.0;

        public MonitorOverlayForm(Rectangle bounds, double uiScale = 1.0)
        {
            _uiScale = uiScale > 0 ? uiScale : 1.0;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = bounds;
            ShowInTaskbar = false;
            TopMost = false;
            BackColor = Color.Magenta;
            TransparencyKey = Color.Magenta;
            DoubleBuffered = true;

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
            Invalidate();
        }

        public void ClearCurtainImmediate()
        {
            _animTimer.Stop();
            _curtainAlpha = 0.0;
            Invalidate();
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
            // Smoothstep easing
            double eased = t * t * (3.0 - 2.0 * t);
            _curtainAlpha = _fadeFrom + (_fadeTo - _fadeFrom) * eased;
            Invalidate();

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
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // 1. Fade-to-Black curtain
            if (_curtainAlpha > 0.005)
            {
                int alpha = Math.Clamp((int)Math.Round(_curtainAlpha * 255), 0, 255);
                using var blackBrush = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0));
                g.FillRectangle(blackBrush, ClientRectangle);
            }

            // 2. 4K-proportional HUD typography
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
            using var bg = new SolidBrush(Color.FromArgb(165, 12, 12, 14));
            using var fg = new SolidBrush(Color.FromArgb(245, 255, 255, 255));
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
            }
            base.Dispose(disposing);
        }
    }
}
