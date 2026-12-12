using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using ImageMagick;
using ImageMagick.Drawing;

namespace RPS.IdleTv
{
    /// <summary>
    /// Builds a screen-sized "ambient" frame for a photo: a deeply blurred, darkened copy of the photo
    /// fills the screen and the sharp photo sits contained in the centre (Google TV Ambient Mode / Immich Kiosk style).
    /// Optimized so blur and brightness/saturation modulation happen on the small working buffer before bilinear upscaling,
    /// keeping 4K (3840x2160) composition fast enough to hide inside the fade transition.
    /// </summary>
    public static class IdleTvBackdropComposer
    {
        private const int CacheVersion = 2;
        private const int MaxCachedFrames = 48;

        /// <summary>Longest side (px) the blurred backdrop is processed at before smooth bilinear upscale.</summary>
        private const int BackdropWorkingWidth = 256;
        private const double BackdropSigma = 14.0;
        private const int BackdropBrightnessPercent = 64;
        private const int BackdropSaturationPercent = 108;

        public static string GetCachePath(string sourcePath, int width, int height)
        {
            var fi = new FileInfo(sourcePath);
            string key = $"{CacheVersion}|{sourcePath}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}|{width}x{height}";
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant()[..24];
            return Path.Combine(Constants.getLocalAppDataFolder(), Constants.MediaCacheFolder, "idle", hash + ".jpg");
        }

        /// <summary>Returns the path of a cached composed frame, creating it if needed. Safe to call from a background thread.</summary>
        public static string EnsureComposite(string sourcePath, int width, int height)
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                throw new FileNotFoundException("Source media not found.", sourcePath);
            if (width <= 0 || height <= 0)
                throw new ArgumentOutOfRangeException(nameof(width), "Target size must be positive.");

            string cachePath = GetCachePath(sourcePath, width, height);
            if (File.Exists(cachePath))
            {
                try { File.SetLastAccessTimeUtc(cachePath, DateTime.UtcNow); } catch { }
                return cachePath;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            string tmpPath = cachePath + "." + Environment.CurrentManagedThreadId + ".tmp";
            try
            {
                using (var frame = Compose(sourcePath, width, height))
                {
                    frame.Format = MagickFormat.Jpeg;
                    frame.Quality = 92;
                    frame.Write(tmpPath);
                }
                File.Move(tmpPath, cachePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }

            TrimCache(Path.GetDirectoryName(cachePath)!);
            return cachePath;
        }

        /// <summary>Composes the frame in memory (exposed for unit tests).</summary>
        public static MagickImage Compose(string sourcePath, int width, int height)
        {
            var settings = new MagickReadSettings();
            // Hint libjpeg-turbo DCT decoder to downscale huge camera JPEGs close to target display resolution during decode.
            settings.SetDefine(MagickFormat.Jpeg, "size", $"{width}x{height}");

            using var photo = new MagickImage(sourcePath, settings);
            photo.AutoOrient();
            photo.Strip();

            // 1) Resize foreground photo to target screen bounds first so we never clone or filter full 24-60MP Q16-HDRI buffers twice.
            photo.FilterType = FilterType.Triangle;
            photo.Resize(new MagickGeometry((uint)width, (uint)height) { IgnoreAspectRatio = false });

            // 2) Blurred backdrop: box-scale down to 256px (225x fewer pixels than 4K), crop to screen aspect,
            //    Gaussian blur & darken, then smoothly upscale with bilinear (Triangle) filtering.
            var backdrop = (MagickImage)photo.Clone();
            try
            {
                uint workingHeight = (uint)Math.Max(8, (int)Math.Round(BackdropWorkingWidth * (double)height / width));
                backdrop.Scale(new MagickGeometry((uint)BackdropWorkingWidth, workingHeight) { FillArea = true });
                backdrop.Crop((uint)BackdropWorkingWidth, workingHeight, Gravity.Center);
                backdrop.ResetPage();
                backdrop.Blur(0, BackdropSigma);
                backdrop.Modulate(new Percentage(BackdropBrightnessPercent), new Percentage(BackdropSaturationPercent));
                backdrop.FilterType = FilterType.Triangle;
                backdrop.Resize(new MagickGeometry((uint)width, (uint)height) { IgnoreAspectRatio = true });

                // Subtle soft vignette edge behind the sharp photo boundary for crisp separation on large TVs
                if ((int)photo.Width < width || (int)photo.Height < height)
                {
                    int fgX = (width - (int)photo.Width) / 2;
                    int fgY = (height - (int)photo.Height) / 2;
                    var drawables = new Drawables()
                        .FillColor(new MagickColor(0, 0, 0, (ushort)(Quantum.Max * 0.22)))
                        .Rectangle(Math.Max(0, fgX - 6), Math.Max(0, fgY - 6), Math.Min(width, fgX + (int)photo.Width + 6), Math.Min(height, fgY + (int)photo.Height + 6));
                    drawables.Draw(backdrop);
                }

                backdrop.Composite(photo, Gravity.Center, CompositeOperator.Over);
                backdrop.ColorSpace = ColorSpace.sRGB;
                return backdrop;
            }
            catch
            {
                backdrop.Dispose();
                throw;
            }
        }

        private static void TrimCache(string dir)
        {
            try
            {
                var files = new DirectoryInfo(dir).GetFiles("*.jpg");
                if (files.Length <= MaxCachedFrames) return;
                foreach (var old in files.OrderBy(f => f.LastAccessTimeUtc).Take(files.Length - MaxCachedFrames))
                {
                    try { old.Delete(); } catch { }
                }
            }
            catch
            {
            }
        }
    }
}
