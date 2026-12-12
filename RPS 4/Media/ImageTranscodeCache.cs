using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using ImageMagick;
using RPS.Configuration;

namespace RPS.Media
{
    /// <summary>
    /// Decodes HEIC/HEIF, AVIF, JXL, JXR, and Camera RAW files into a cached 16-bit PNG
    /// using Magick.NET-Q16-HDRI with EXIF auto-orientation.
    /// </summary>
    public static class ImageTranscodeCache
    {
        private static readonly HashSet<string> TranscodeExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".heic", ".heif", ".avif", ".jxl", ".jxr", ".svg"
        };

        public static bool NeedsTranscode(string path, AppConfig config)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string ext = Path.GetExtension(path);
            if (string.IsNullOrEmpty(ext)) return false;
            if (TranscodeExtensions.Contains(ext)) return true;
            return config != null && config.GetBool("rawUseConverter") && config.IsRawFile(path);
        }

        public static string ResolveDisplayPath(string sourcePath, AppConfig config, int maxDimension = 0)
        {
            if (!NeedsTranscode(sourcePath, config) || !File.Exists(sourcePath))
                return sourcePath;

            string cacheDir = Path.Combine(Constants.getLocalAppDataFolder(), Constants.MediaCacheFolder);
            Directory.CreateDirectory(cacheDir);

            var fi = new FileInfo(sourcePath);
            string hashKey = $"{sourcePath}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}|{maxDimension}";
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashKey))).ToLowerInvariant()[..24];
            string cachedPath = Path.Combine(cacheDir, hash + ".png");

            if (File.Exists(cachedPath))
            {
                try { File.SetLastAccessTimeUtc(cachedPath, DateTime.UtcNow); } catch { }
                return cachedPath;
            }

            using (var image = new MagickImage(sourcePath))
            {
                image.AutoOrient();
                if (maxDimension > 0 && (image.Width > maxDimension || image.Height > maxDimension))
                {
                    image.Resize(new MagickGeometry((uint)maxDimension, (uint)maxDimension)
                    {
                        IgnoreAspectRatio = false
                    });
                }
                string tmpPath = cachedPath + ".tmp";
                image.Write(tmpPath, MagickFormat.Png);
                File.Move(tmpPath, cachedPath, overwrite: true);
            }

            TrimCacheIfNeeded(cacheDir, maxFiles: 250);
            return cachedPath;
        }

        public static Bitmap LoadBitmapForWallpaper(string path)
        {
            using var image = new MagickImage(path);
            image.AutoOrient();
            using var ms = new MemoryStream();
            image.Write(ms, MagickFormat.Bmp);
            ms.Position = 0;
            using var temp = new Bitmap(ms);
            return new Bitmap(temp);
        }

        private static void TrimCacheIfNeeded(string cacheDir, int maxFiles)
        {
            try
            {
                var files = new DirectoryInfo(cacheDir).GetFiles("*.png");
                if (files.Length <= maxFiles) return;

                foreach (var old in files.OrderBy(f => f.LastAccessTimeUtc).Take(files.Length - maxFiles))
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
