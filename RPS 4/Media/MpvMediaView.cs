using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RPS.Media
{
    /// <summary>
    /// Hardware-accelerated D3D11 libmpv video &amp; photo host control with native-framerate playback,
    /// HDR-to-SDR tone mapping, HDR desktop passthrough, and an async freeze-prevention watchdog.
    /// </summary>
    public sealed class MpvMediaView : UserControl
    {
        private IntPtr _mpv = IntPtr.Zero;
        private CancellationTokenSource _eventCts;
        private readonly System.Windows.Forms.Timer _loadWatchdog;
        private bool _disposed;
        private long _loadGeneration;

        public event EventHandler FileLoaded;
        public event EventHandler<int> EndFile;
        public event EventHandler<double> DurationDiscovered;
        public event EventHandler LoadTimedOut;

        public bool IsMpvReady => _mpv != IntPtr.Zero;

        protected override bool IsInputKey(Keys keyData)
        {
            Keys code = keyData & Keys.KeyCode;
            if (code is Keys.Left or Keys.Right or Keys.Up or Keys.Down)
                return true;
            return base.IsInputKey(keyData);
        }

        public MpvMediaView()
        {
            BackColor = Color.Black;
            Dock = DockStyle.Fill;
            SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);

            _loadWatchdog = new System.Windows.Forms.Timer { Interval = 5000 };
            _loadWatchdog.Tick += (_, _) =>
            {
                _loadWatchdog.Stop();
                LoadTimedOut?.Invoke(this, EventArgs.Empty);
            };
        }

        /// <summary>
        /// Computes the exact libmpv options for the target monitor's HDR/SDR mode.
        /// Exposed as a pure static method for unit testing.
        /// </summary>
        public static Dictionary<string, string> BuildColorAndPlaybackOptions(
            bool effectiveHdr,
            double sdrWhiteNits,
            string toneMapping = "bt.2446a",
            bool hwDecode = true)
        {
            var opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["vo"] = "gpu-next",
                ["gpu-api"] = "d3d11",
                ["hwdec"] = hwDecode ? "auto-safe" : "no",
                ["video-sync"] = "audio",
                ["keep-open"] = "yes",
                ["image-display-duration"] = "inf",
                ["osc"] = "no",
                ["osd-level"] = "0",
                ["input-default-bindings"] = "no",
                ["input-vo-keyboard"] = "no",
                ["hr-seek"] = "no",
                ["demuxer-lavf-o"] = "fflags=+genpts"
            };

            if (effectiveHdr)
            {
                opts["target-colorspace-hint"] = "yes";
                opts["target-prim"] = "auto";
                opts["target-trc"] = "auto";
                opts["tone-mapping"] = string.IsNullOrWhiteSpace(toneMapping) ? "bt.2446a" : toneMapping;
                // Map SDR content onto HDR desktop using Windows SDR brightness level
                opts["sdr-adjust-gamma"] = "auto";
                opts["target-peak"] = Math.Clamp(sdrWhiteNits, 80.0, 1000.0).ToString("F0", CultureInfo.InvariantCulture);
            }
            else
            {
                opts["target-colorspace-hint"] = "no";
                opts["target-prim"] = "bt.709";
                opts["target-trc"] = "srgb";
                opts["tone-mapping"] = string.IsNullOrWhiteSpace(toneMapping) ? "bt.2446a" : toneMapping;
                opts["hdr-compute-peak"] = "yes";
                opts["gamut-mapping-mode"] = "perceptual";
            }

            return opts;
        }

        public bool InitializeEngine(bool effectiveHdr, double sdrWhiteNits, string toneMapping, bool hwDecode)
        {
            if (_mpv != IntPtr.Zero) return true;
            if (!LibMpvInterop.IsAvailable()) return false;
            if (!IsHandleCreated) CreateHandle();

            IntPtr ctx = LibMpvInterop.mpv_create();
            if (ctx == IntPtr.Zero) return false;

            long wid = Handle.ToInt64();
            LibMpvInterop.mpv_set_option(ctx, "wid", LibMpvInterop.MpvFormatInt64, ref wid);

            foreach (var kvp in BuildColorAndPlaybackOptions(effectiveHdr, sdrWhiteNits, toneMapping, hwDecode))
            {
                LibMpvInterop.mpv_set_option_string(ctx, kvp.Key, kvp.Value);
            }

            if (LibMpvInterop.mpv_initialize(ctx) < 0)
            {
                LibMpvInterop.mpv_terminate_destroy(ctx);
                return false;
            }

            _mpv = ctx;
            StartEventLoop();
            return true;
        }

        public void ApplyColorProfile(bool effectiveHdr, double sdrWhiteNits, string toneMapping)
        {
            if (_mpv == IntPtr.Zero) return;
            var opts = BuildColorAndPlaybackOptions(effectiveHdr, sdrWhiteNits, toneMapping, hwDecode: true);
            foreach (var key in new[] { "target-colorspace-hint", "target-prim", "target-trc", "tone-mapping", "target-peak", "hdr-compute-peak", "gamut-mapping-mode" })
            {
                if (opts.TryGetValue(key, out var val))
                {
                    LibMpvInterop.mpv_set_property_string(_mpv, key, val);
                }
            }
        }

        public void LoadMedia(
            string path,
            bool isVideo,
            double startSeconds,
            bool mute,
            bool loop,
            bool cover,
            bool stretchSmall,
            int rotationDegrees = 0)
        {
            if (_mpv == IntPtr.Zero || string.IsNullOrWhiteSpace(path)) return;

            long gen = Interlocked.Increment(ref _loadGeneration);
            _loadWatchdog.Stop();
            _loadWatchdog.Start();

            LibMpvInterop.mpv_set_property_string(_mpv, "mute", mute ? "yes" : "no");
            LibMpvInterop.mpv_set_property_string(_mpv, "loop-file", (isVideo && loop) ? "inf" : "no");
            LibMpvInterop.mpv_set_property_string(_mpv, "panscan", cover ? "1.0" : "0.0");
            LibMpvInterop.mpv_set_property_string(_mpv, "video-unscaled", (!cover && !stretchSmall) ? "downscale-only" : "no");
            LibMpvInterop.mpv_set_property_string(_mpv, "video-rotate", ((rotationDegrees % 360 + 360) % 360).ToString(CultureInfo.InvariantCulture));
            LibMpvInterop.mpv_set_property_string(_mpv, "start", (isVideo && startSeconds > 0.1) ? startSeconds.ToString("F2", CultureInfo.InvariantCulture) : "none");
            LibMpvInterop.mpv_set_property_string(_mpv, "pause", "no");

            LibMpvInterop.CommandAsync(_mpv, (ulong)gen, "loadfile", path, "replace");
        }

        public void SetPaused(bool paused)
        {
            if (_mpv == IntPtr.Zero) return;
            LibMpvInterop.mpv_set_property_string(_mpv, "pause", paused ? "yes" : "no");
        }

        public void StopPlayback()
        {
            _loadWatchdog.Stop();
            if (_mpv == IntPtr.Zero) return;
            LibMpvInterop.CommandAsync(_mpv, 0, "stop");
        }

        private void StartEventLoop()
        {
            _eventCts = new CancellationTokenSource();
            var token = _eventCts.Token;

            Task.Run(() =>
            {
                while (!token.IsCancellationRequested && _mpv != IntPtr.Zero)
                {
                    IntPtr evPtr = LibMpvInterop.mpv_wait_event(_mpv, 0.25);
                    if (evPtr == IntPtr.Zero) continue;

                    var ev = Marshal.PtrToStructure<LibMpvInterop.MpvEvent>(evPtr);
                    if (ev.event_id == LibMpvInterop.MpvEventNone) continue;
                    if (ev.event_id == LibMpvInterop.MpvEventShutdown) break;

                    if (ev.event_id == LibMpvInterop.MpvEventFileLoaded)
                    {
                        double duration = 0;
                        if (LibMpvInterop.mpv_get_property(_mpv, "duration", LibMpvInterop.MpvFormatDouble, out double d) == 0)
                            duration = d;

                        BeginInvokeIfAlive(() =>
                        {
                            _loadWatchdog.Stop();
                            FileLoaded?.Invoke(this, EventArgs.Empty);
                            if (duration > 0) DurationDiscovered?.Invoke(this, duration);
                        });
                    }
                    else if (ev.event_id == LibMpvInterop.MpvEventEndFile)
                    {
                        int error = ev.error;
                        BeginInvokeIfAlive(() =>
                        {
                            _loadWatchdog.Stop();
                            EndFile?.Invoke(this, error);
                        });
                    }
                }
            }, token);
        }

        private void BeginInvokeIfAlive(Action action)
        {
            if (_disposed || IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(action); } catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                _loadWatchdog.Stop();
                _loadWatchdog.Dispose();

                try { _eventCts?.Cancel(); } catch { }
                if (_mpv != IntPtr.Zero)
                {
                    LibMpvInterop.mpv_wakeup(_mpv);
                    LibMpvInterop.mpv_terminate_destroy(_mpv);
                    _mpv = IntPtr.Zero;
                }
                _eventCts?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
