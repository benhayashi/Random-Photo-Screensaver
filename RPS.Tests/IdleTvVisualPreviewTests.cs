using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using ImageMagick;
using RPS.IdleTv;
using RPS.UI;
using Xunit;
using Xunit.Abstractions;

namespace RPS.Tests
{
    /// <summary>
    /// Offscreen "what would the TV show" renders built from the production code paths (IdleTvBackdropComposer + HUD renderer).
    /// Always runs (and asserts timing); additionally writes PNG previews when RPS_ARTIFACT_DIR is set, which lets a human or an
    /// AI reviewer inspect the Idle TV look without needing an interactive desktop.
    /// </summary>
    [Collection("SandboxEnv")]
    public class IdleTvVisualPreviewTests
    {
        private readonly ITestOutputHelper _out;
        public IdleTvVisualPreviewTests(ITestOutputHelper output) => _out = output;

        private static string MakePhoto(string dir, string name, int w, int h)
        {
            string path = Path.Combine(dir, name);
            using var bmp = new Bitmap(w, h);
            using (var g = Graphics.FromImage(bmp))
            {
                using var sky = new System.Drawing.Drawing2D.LinearGradientBrush(
                    new Rectangle(0, 0, w, h), Color.FromArgb(255, 245, 160, 80), Color.FromArgb(255, 40, 70, 140), 90f);
                g.FillRectangle(sky, 0, 0, w, h);
                using var sun = new SolidBrush(Color.FromArgb(255, 255, 235, 170));
                g.FillEllipse(sun, w * 0.55f, h * 0.22f, h * 0.18f, h * 0.18f);
                using var hills = new SolidBrush(Color.FromArgb(255, 20, 35, 60));
                g.FillPolygon(hills, new[] { new Point(0, h), new Point(0, (int)(h * 0.7)), new Point(w / 3, (int)(h * 0.58)), new Point(w * 2 / 3, (int)(h * 0.74)), new Point(w, (int)(h * 0.62)), new Point(w, h) });
                using var f = new Font("Segoe UI", h / 24f, FontStyle.Bold, GraphicsUnit.Pixel);
                g.DrawString("Sample photo " + w + "x" + h, f, Brushes.White, w * 0.04f, h * 0.04f);
            }
            bmp.Save(path, ImageFormat.Jpeg);
            return path;
        }

        [Fact]
        public void RenderIdleTvPreviews_Portrait4K_AndLandscape_WithinBudget()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"rps_idlevis_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            string artifacts = Environment.GetEnvironmentVariable("RPS_ARTIFACT_DIR");
            string prev = Environment.GetEnvironmentVariable(Constants.AppDataOverrideEnvVar);
            try
            {
                Environment.SetEnvironmentVariable(Constants.AppDataOverrideEnvVar, Path.Combine(temp, "appdata"));
                if (!string.IsNullOrWhiteSpace(artifacts)) Directory.CreateDirectory(artifacts);

                string portrait = MakePhoto(temp, "portrait.jpg", 3024, 4032);   // phone photo
                string landscape43 = MakePhoto(temp, "landscape43.jpg", 4000, 3000); // 4:3 camera photo
                string landscape32 = MakePhoto(temp, "landscape32.jpg", 6000, 4000); // 3:2 camera photo

                var state = new IdleTvPanelState
                {
                    Visible = true,
                    TimeText = "7:42 PM",
                    DateText = "Thursday, December 10",
                    WeatherText = "28\u00B0F  \u00B7  Partly cloudy",
                    WeatherIcon = WeatherIconKind.PartlyCloudy,
                    IsDay = true,
                    AlignRight = true,
                    Scrim = true
                };

                foreach (var (w, h, tag) in new[] { (1920, 1080, "1080p"), (3840, 2160, "4k") })
                {
                    using var overlay = new MonitorOverlayForm(new Rectangle(0, 0, w, h), 1.0);
                    overlay.SetIdlePanelProvider(() => state);

                    var sw = Stopwatch.StartNew();
                    string frame = IdleTvBackdropComposer.EnsureComposite(portrait, w, h);
                    sw.Stop();
                    _out.WriteLine($"[{tag}] portrait 3024x4032 -> composed {w}x{h} in {sw.ElapsedMilliseconds} ms");
                    // A frame has to be ready well inside the (>=10 s, default 120 s) photo interval and hidden by the fade-out.
                    Assert.True(sw.ElapsedMilliseconds < 6000, $"Backdrop compose too slow at {tag}: {sw.ElapsedMilliseconds} ms");

                    sw.Restart();
                    using var hud = overlay.RenderHudBitmap(new Size(w, h));
                    sw.Stop();
                    _out.WriteLine($"[{tag}] HUD render {sw.ElapsedMilliseconds} ms");

                    if (!string.IsNullOrWhiteSpace(artifacts))
                    {
                        using var composed = new Bitmap(frame);
                        using var final = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                        using (var g = Graphics.FromImage(final))
                        {
                            g.DrawImage(composed, 0, 0, w, h);
                            g.DrawImage(hud, 0, 0, w, h);
                        }
                        final.Save(Path.Combine(artifacts, $"idle_portrait_{tag}.png"), ImageFormat.Png);
                    }
                }

                // 3:2 should be "cover" (no backdrop needed); 4:3 and portrait use the backdrop under Smart mode.
                Assert.Equal(IdleTvLayout.Cover, IdleTvLayoutPlanner.Plan(IdleTvFillMode.Smart, 6000, 4000, 1920, 1080, false));
                Assert.Equal(IdleTvLayout.ContainWithBackdrop, IdleTvLayoutPlanner.Plan(IdleTvFillMode.Smart, 4000, 3000, 1920, 1080, false));

                if (!string.IsNullOrWhiteSpace(artifacts))
                {
                    string frame43 = IdleTvBackdropComposer.EnsureComposite(landscape43, 1920, 1080);
                    using var composed43 = new Bitmap(frame43);
                    using var overlayLeft = new MonitorOverlayForm(new Rectangle(0, 0, 1920, 1080), 1.0);
                    overlayLeft.SetIdlePanelProvider(() => state with { AlignRight = false, WeatherText = "-3\u00B0C  \u00B7  Light snow", WeatherIcon = WeatherIconKind.Snow, IsDay = false });
                    using var hudLeft = overlayLeft.RenderHudBitmap(new Size(1920, 1080));
                    using var final43 = new Bitmap(1920, 1080, PixelFormat.Format32bppArgb);
                    using (var g = Graphics.FromImage(final43))
                    {
                        g.DrawImage(composed43, 0, 0, 1920, 1080);
                        g.DrawImage(hudLeft, 0, 0, 1920, 1080);
                    }
                    final43.Save(Path.Combine(artifacts, "idle_landscape43_bottomleft_1080p.png"), ImageFormat.Png);

                    // Cover mode (3:2 on 16:9): what mpv does with panscan=1 and a top bias, approximated for the preview.
                    using var src32 = new MagickImage(landscape32);
                    src32.Resize(new MagickGeometry(1920, 1080) { FillArea = true });
                    uint cropY = (uint)Math.Max(0, (int)Math.Round((src32.Height - 1080) * (1 + IdleTvLayoutPlanner.CoverAlignY) / 2.0));
                    src32.Crop(new MagickGeometry(0, (int)cropY, 1920, 1080));
                    src32.ResetPage();
                    src32.Write(Path.Combine(artifacts, "idle_cover_32_1080p_nohud.png"));
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(Constants.AppDataOverrideEnvVar, prev);
                try { Directory.Delete(temp, recursive: true); } catch { }
            }
        }
    }
}
