using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.QuickTime;

namespace RPS.Media
{
    public sealed class ExtractedMediaInfo
    {
        public int RawWidth { get; set; }
        public int RawHeight { get; set; }
        public int Orientation { get; set; } = 1;
        public int DisplayWidth { get; set; }
        public int DisplayHeight { get; set; }
        public string MediaType { get; set; } = "image";
        public bool IsHdr { get; set; }
        public double DurationSeconds { get; set; }
        public string TabDelimitedMetadata { get; set; } = string.Empty;
    }

    /// <summary>
    /// Fast in-process metadata extractor using MetadataExtractor for photos and videos,
    /// computing EXIF/rotation-corrected display dimensions for accurate Portrait/Landscape filtering.
    /// </summary>
    public static class MediaMetadataReader
    {
        public static ExtractedMediaInfo Read(string path, bool isVideo)
        {
            var info = new ExtractedMediaInfo
            {
                MediaType = isVideo ? "video" : "image"
            };

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return info;

            var sb = new StringBuilder();
            int videoRotation = 0;

            try
            {
                var directories = ImageMetadataReader.ReadMetadata(path);
                foreach (var dir in directories)
                {
                    foreach (var tag in dir.Tags)
                    {
                        if (!string.IsNullOrWhiteSpace(tag.Name) && !string.IsNullOrWhiteSpace(tag.Description))
                        {
                            sb.Append(tag.Name).Append('\t').AppendLine(tag.Description);
                        }
                    }

                    if (dir is ExifIfd0Directory ifd0 && ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out int orient))
                    {
                        info.Orientation = orient;
                    }

                    if (info.RawWidth == 0 || info.RawHeight == 0)
                    {
                        TryExtractDimensions(dir, out int w, out int h);
                        if (w > 0 && h > 0)
                        {
                            info.RawWidth = w;
                            info.RawHeight = h;
                        }
                    }

                    if (dir is QuickTimeTrackHeaderDirectory qtTrack)
                    {
                        if (qtTrack.TryGetInt32(QuickTimeTrackHeaderDirectory.TagRotation, out int rot))
                            videoRotation = rot;
                    }

                    if (dir is QuickTimeMovieHeaderDirectory qtMovie)
                    {
                        if (qtMovie.TryGetDouble(QuickTimeMovieHeaderDirectory.TagDuration, out double dur) && dur > 0)
                            info.DurationSeconds = dur;
                    }

                    // Detect HDR transfer characteristics in ICC/CICP/QuickTime tags
                    foreach (var tag in dir.Tags)
                    {
                        string desc = tag.Description ?? string.Empty;
                        if (desc.Contains("SMPTE ST 2084", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("BT.2020", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("HLG", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("Dolby Vision", StringComparison.OrdinalIgnoreCase) ||
                            desc.Contains("PQ", StringComparison.OrdinalIgnoreCase))
                        {
                            info.IsHdr = true;
                        }
                    }
                }
            }
            catch
            {
                // Fallback for formats MetadataExtractor doesn't parse (e.g. MKV/WMV/AVI)
            }

            // Fallback to Magick.NET ping (header-only) for HEIC/AVIF/JXL/RAW if dimensions still 0
            if (!isVideo && (info.RawWidth == 0 || info.RawHeight == 0))
            {
                try
                {
                    var magickInfo = new ImageMagick.MagickImageInfo(path);
                    info.RawWidth = (int)magickInfo.Width;
                    info.RawHeight = (int)magickInfo.Height;
                }
                catch
                {
                }
            }

            if (info.Orientation == 1 && (videoRotation == 90 || videoRotation == 270))
            {
                info.Orientation = videoRotation == 90 ? 6 : 8;
            }

            bool swap = info.Orientation is 5 or 6 or 7 or 8;
            info.DisplayWidth = swap ? info.RawHeight : info.RawWidth;
            info.DisplayHeight = swap ? info.RawWidth : info.RawHeight;

            sb.Append("ImageWidth").Append('\t').AppendLine(info.RawWidth.ToString());
            sb.Append("ImageHeight").Append('\t').AppendLine(info.RawHeight.ToString());
            sb.Append("Orientation#").Append('\t').AppendLine(info.Orientation.ToString());
            info.TabDelimitedMetadata = sb.ToString();

            return info;
        }

        private static void TryExtractDimensions(MetadataExtractor.Directory dir, out int width, out int height)
        {
            width = 0;
            height = 0;
            foreach (var tag in dir.Tags)
            {
                string name = tag.Name?.ToLowerInvariant() ?? string.Empty;
                if (width == 0 && (name == "image width" || name == "exif image width" || name == "width"))
                {
                    var m = Regex.Match(tag.Description ?? string.Empty, @"\d+");
                    if (m.Success) int.TryParse(m.Value, out width);
                }
                else if (height == 0 && (name == "image height" || name == "exif image height" || name == "height"))
                {
                    var m = Regex.Match(tag.Description ?? string.Empty, @"\d+");
                    if (m.Success) int.TryParse(m.Value, out height);
                }
            }
        }
    }
}
