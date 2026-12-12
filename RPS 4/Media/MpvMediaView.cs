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
        private Task _eventTask;
        private readonly System.Windows.Forms.Timer _loadWatchdog;
        private readonly System.Windows.Forms.Timer _renderFallbackTimer;
        private readonly System.Windows.Forms.Timer _presentSettleTimer;
        private bool _disposed;
        private long _loadGeneration;
        private long _ackedCommandGen;
        private long _fileLoadedGen;
        private double _pendingDuration;
        private string _lastMute;
        private string _lastLoop;
        private string _lastPanscan;
        private string _lastAlignY;
        private string _lastUnscaled;
        private string _lastRotate;
        private string _lastStart;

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

            // Allow up to 12s for spinning NAS / SMB network shares before skipping a stalled file.
            _loadWatchdog = new System.Windows.Forms.Timer { Interval = 12000 };
            _loadWatchdog.Tick += (_, _) =>
            {
                _loadWatchdog.Stop();
                _renderFallbackTimer.Stop();
                _presentSettleTimer.Stop();
                LoadTimedOut?.Invoke(this, EventArgs.Empty);
            };

            // Fallback only for files without a video stream (where MPV_EVENT_PLAYBACK_RESTART might not fire).
            // Must be long enough (4000ms) never to beat large 24-60MP JPEG decoding over SMB network shares.
            _renderFallbackTimer = new System.Windows.Forms.Timer { Interval = 4000 };
            _renderFallbackTimer.Tick += (_, _) =>
            {
                _renderFallbackTimer.Stop();
                long gen = Interlocked.Read(ref _loadGeneration);
                if (Interlocked.Read(ref _fileLoadedGen) == gen)
                {
                    Interlocked.Exchange(ref _fileLoadedGen, 0);
                    CompleteFileLoaded();
                }
            };

            // Wait ~2.5 VSync frames (40ms) after MPV_EVENT_PLAYBACK_RESTART so D3D11 gpu-next has flipped the new swapchain buffer.
            _presentSettleTimer = new System.Windows.Forms.Timer { Interval = 40 };
            _presentSettleTimer.Tick += (_, _) =>
            {
                _presentSettleTimer.Stop();
                CompleteFileLoaded();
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
                ["d3d11-flip"] = "yes",
                ["hwdec"] = hwDecode ? "d3d11va" : "no",
                ["hwdec-codecs"] = "all",
                ["vd-lavc-dr"] = "yes",
                ["vd-lavc-threads"] = "0",
                // Native cadence without 4K temporal FBO resampling/blending so Intel iGPUs lock full 60fps on 4K/HD MP4.
                ["video-sync"] = "audio",
                ["interpolation"] = "no",
                ["scale"] = "bilinear",
                ["cscale"] = "bilinear",
                ["dscale"] = "bilinear",
                ["correct-downscaling"] = "no",
                ["linear-downscaling"] = "no",
                ["sigmoid-upscaling"] = "no",
                ["dither"] = "no",
                ["hdr-compute-peak"] = "no",
                ["cache"] = "yes",
                ["demuxer-max-bytes"] = "64MiB",
                ["demuxer-readahead-secs"] = "5",
                ["keep-open"] = "yes",
                ["image-display-duration"] = "inf",
                ["osc"] = "no",
                ["osd-level"] = "0",
                ["input-default-bindings"] = "no",
                ["input-vo-keyboard"] = "no",
                ["hr-seek"] = "no",
                ["demuxer-lavf-o"] = "fflags=+genpts",
                // Startup/latency trims for a kiosk-style player: no Lua scripts, no youtube-dl hook, no cover-art audio display.
                ["load-scripts"] = "no",
                ["ytdl"] = "no",
                ["audio-display"] = "no"
            };

            if (effectiveHdr)
            {
                opts["fbo-format"] = "rgba16f";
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
                // Halve 4K intermediate FBO memory bandwidth on integrated GPUs when outputting to an 8-bit SDR desktop.
                opts["fbo-format"] = "rgba8";
                opts["target-colorspace-hint"] = "no";
                opts["target-prim"] = "bt.709";
                opts["target-trc"] = "srgb";
                opts["tone-mapping"] = string.IsNullOrWhiteSpace(toneMapping) ? "bt.2446a" : toneMapping;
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
                    LibMpvInterop.CommandAsync(_mpv, 0, "set", key, val);
                }
            }
        }

        private void SetPropIfChanged(string name, string value, ref string cached)
        {
            if (string.Equals(cached, value, StringComparison.Ordinal)) return;
            cached = value;
            // Use async FIFO command queue instead of synchronous mpv_set_property_string so the UI thread never blocks on mpv's demuxer lock.
            LibMpvInterop.CommandAsync(_mpv, 0, "set", name, value);
        }

        public void LoadMedia(
            string path,
            bool isVideo,
            double startSeconds,
            bool mute,
            bool loop,
            bool cover,
            bool stretchSmall,
            int rotationDegrees = 0,
            double alignY = 0.0,
            bool clearBehindCurtain = false)
        {
            if (_mpv == IntPtr.Zero || string.IsNullOrWhiteSpace(path)) return;

            long gen = Interlocked.Increment(ref _loadGeneration);
            Interlocked.Exchange(ref _fileLoadedGen, 0);
            _pendingDuration = 0;
            _renderFallbackTimer.Stop();
            _presentSettleTimer.Stop();
            _loadWatchdog.Stop();
            _loadWatchdog.Start();

            if (clearBehindCurtain)
            {
                // Curtain is 100% opaque black: clear the previous frame so it can never flash back.
                LibMpvInterop.CommandAsync(_mpv, 0, "stop");
            }

            SetPropIfChanged("mute", mute ? "yes" : "no", ref _lastMute);
            SetPropIfChanged("loop-file", (isVideo && loop) ? "inf" : "no", ref _lastLoop);
            SetPropIfChanged("panscan", cover ? "1.0" : "0.0", ref _lastPanscan);
            SetPropIfChanged("video-align-y", Math.Clamp(alignY, -1.0, 1.0).ToString("F2", CultureInfo.InvariantCulture), ref _lastAlignY);
            SetPropIfChanged("video-unscaled", (!cover && !stretchSmall) ? "downscale-only" : "no", ref _lastUnscaled);
            SetPropIfChanged("video-rotate", ((rotationDegrees % 360 + 360) % 360).ToString(CultureInfo.InvariantCulture), ref _lastRotate);
            SetPropIfChanged("start", (isVideo && startSeconds > 0.1) ? startSeconds.ToString("F2", CultureInfo.InvariantCulture) : "none", ref _lastStart);
            LibMpvInterop.CommandAsync(_mpv, 0, "set", "pause", "no");

            LibMpvInterop.CommandAsync(_mpv, (ulong)gen, "loadfile", path, "replace");
        }

        public void SetPaused(bool paused)
        {
            if (_mpv == IntPtr.Zero) return;
            LibMpvInterop.CommandAsync(_mpv, 0, "set", "pause", paused ? "yes" : "no");
        }

        public string GetPropertyString(string name)
        {
            if (_mpv == IntPtr.Zero || string.IsNullOrWhiteSpace(name)) return null;
            IntPtr ptr = LibMpvInterop.mpv_get_property_string(_mpv, name);
            if (ptr == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringUTF8(ptr);
            }
            finally
            {
                LibMpvInterop.mpv_free(ptr);
            }
        }

        public double? GetPropertyDouble(string name)
        {
            if (_mpv == IntPtr.Zero || string.IsNullOrWhiteSpace(name)) return null;
            return LibMpvInterop.mpv_get_property(_mpv, name, LibMpvInterop.MpvFormatDouble, out double val) == 0 ? val : null;
        }

        public void StopPlayback()
        {
            _loadWatchdog.Stop();
            _renderFallbackTimer.Stop();
            _presentSettleTimer.Stop();
            if (_mpv == IntPtr.Zero) return;
            LibMpvInterop.CommandAsync(_mpv, 0, "stop");
        }

        private void CompleteFileLoaded()
        {
            _loadWatchdog.Stop();
            _renderFallbackTimer.Stop();
            _presentSettleTimer.Stop();
            FileLoaded?.Invoke(this, EventArgs.Empty);
            if (_pendingDuration > 0)
            {
                DurationDiscovered?.Invoke(this, _pendingDuration);
            }
        }

        private void StartEventLoop()
        {
            _eventCts = new CancellationTokenSource();
            var token = _eventCts.Token;

            _eventTask = Task.Run(() =>
            {
                while (!token.IsCancellationRequested && _mpv != IntPtr.Zero)
                {
                    IntPtr evPtr = LibMpvInterop.mpv_wait_event(_mpv, 0.25);
                    if (evPtr == IntPtr.Zero) continue;

                    var ev = Marshal.PtrToStructure<LibMpvInterop.MpvEvent>(evPtr);
                    if (ev.event_id == LibMpvInterop.MpvEventNone) continue;
                    if (ev.event_id == LibMpvInterop.MpvEventShutdown) break;

                    if (ev.event_id == LibMpvInterop.MpvEventCommandReply && ev.reply_userdata > 0)
                    {
                        long replyGen = (long)ev.reply_userdata;
                        if (ev.error < 0 && replyGen == Interlocked.Read(ref _loadGeneration))
                        {
                            int err = ev.error;
                            BeginInvokeIfAlive(() =>
                            {
                                _loadWatchdog.Stop();
                                _renderFallbackTimer.Stop();
                                _presentSettleTimer.Stop();
                                EndFile?.Invoke(this, err);
                            });
                        }
                        else
                        {
                            Interlocked.Exchange(ref _ackedCommandGen, replyGen);
                        }
                    }
                    else if (ev.event_id == LibMpvInterop.MpvEventFileLoaded)
                    {
                        long latestGen = Interlocked.Read(ref _loadGeneration);
                        long ackedGen = Interlocked.Read(ref _ackedCommandGen);
                        if (ackedGen != latestGen) continue;

                        double duration = 0;
                        if (LibMpvInterop.mpv_get_property(_mpv, "duration", LibMpvInterop.MpvFormatDouble, out double d) == 0)
                            duration = d;

                        _pendingDuration = duration;
                        Interlocked.Exchange(ref _fileLoadedGen, ackedGen);
                        BeginInvokeIfAlive(() =>
                        {
                            if (Interlocked.Read(ref _fileLoadedGen) == Interlocked.Read(ref _loadGeneration))
                            {
                                _renderFallbackTimer.Stop();
                                _renderFallbackTimer.Start();
                            }
                        });
                    }
                    else if (ev.event_id == LibMpvInterop.MpvEventPlaybackRestart)
                    {
                        long latestGen = Interlocked.Read(ref _loadGeneration);
                        if (Interlocked.CompareExchange(ref _fileLoadedGen, 0, latestGen) == latestGen)
                        {
                            BeginInvokeIfAlive(() =>
                            {
                                if (Interlocked.Read(ref _loadGeneration) != latestGen) return;
                                _renderFallbackTimer.Stop();
                                _presentSettleTimer.Stop();
                                _presentSettleTimer.Start();
                            });
                        }
                    }
                    else if (ev.event_id == LibMpvInterop.MpvEventEndFile)
                    {
                        int error = ev.error;
                        if (error < 0 && Interlocked.Read(ref _ackedCommandGen) == Interlocked.Read(ref _loadGeneration))
                        {
                            Interlocked.Exchange(ref _fileLoadedGen, 0);
                            BeginInvokeIfAlive(() =>
                            {
                                _loadWatchdog.Stop();
                                _renderFallbackTimer.Stop();
                                _presentSettleTimer.Stop();
                                EndFile?.Invoke(this, error);
                            });
                        }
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
                _renderFallbackTimer.Stop();
                _renderFallbackTimer.Dispose();
                _presentSettleTimer.Stop();
                _presentSettleTimer.Dispose();

                try { _eventCts?.Cancel(); } catch { }
                if (_mpv != IntPtr.Zero)
                {
                    LibMpvInterop.mpv_wakeup(_mpv);
                    try { _eventTask?.Wait(250); } catch { }
                    LibMpvInterop.mpv_terminate_destroy(_mpv);
                    _mpv = IntPtr.Zero;
                }
                _eventCts?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
