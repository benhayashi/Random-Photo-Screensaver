using System;
using System.IO;
using ImageMagick;

namespace RPS.Media
{
    /// <summary>
    /// Fast, in-process EXIF metadata writer replacing the legacy 32-bit exiftool.exe wrapper.
    /// Uses lossless JPEG APP1 EXIF segment splicing for JPEGs (zero pixel recompression)
    /// and Magick.NET ExifProfile updates for other image formats.
    /// </summary>
    public static class MediaMetadataWriter
    {
        private static ReadOnlySpan<byte> ExifApp1Prefix => "Exif\0\0"u8;

        public static void SetOrientation(string path, int orientation)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new FileNotFoundException("Media file not found.", path);
            if (orientation < 1 || orientation > 8)
                throw new ArgumentOutOfRangeException(nameof(orientation), "EXIF orientation must be between 1 and 8.");

            UpdateExifProfile(path, profile =>
            {
                profile.SetValue(ExifTag.Orientation, (ushort)orientation);
            });
        }

        public static void SetRating(string path, int rating)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new FileNotFoundException("Media file not found.", path);

            int clamped = Math.Clamp(rating, 0, 5);
            ushort ratingPercent = clamped switch
            {
                1 => 1,
                2 => 25,
                3 => 50,
                4 => 75,
                5 => 99,
                _ => 0
            };

            UpdateExifProfile(path, profile =>
            {
                profile.SetValue(ExifTag.Rating, (ushort)clamped);
                profile.SetValue(ExifTag.RatingPercent, ratingPercent);
            });
        }

        private static void UpdateExifProfile(string path, Action<IExifProfile> mutate)
        {
            IExifProfile profile;
            using (var pingImage = new MagickImage())
            {
                pingImage.Ping(path);
                profile = pingImage.GetExifProfile() ?? new ExifProfile();
            }

            mutate(profile);

            string ext = Path.GetExtension(path);
            if (string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                byte[] exifBytes = profile.ToByteArray() ?? Array.Empty<byte>();
                if (exifBytes.Length > 0 && TryWriteJpegExifLossless(path, exifBytes))
                {
                    return;
                }
            }

            string tmpPath = path + ".rpsmeta.tmp";
            try
            {
                using (var image = new MagickImage(path))
                {
                    image.SetProfile(profile);
                    image.Write(tmpPath);
                }
                File.Move(tmpPath, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
        }

        private static bool TryWriteJpegExifLossless(string path, byte[] rawExif)
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
                return false;

            byte[] app1Payload;
            if (rawExif.AsSpan().StartsWith(ExifApp1Prefix))
            {
                app1Payload = rawExif;
            }
            else
            {
                app1Payload = new byte[ExifApp1Prefix.Length + rawExif.Length];
                ExifApp1Prefix.CopyTo(app1Payload);
                rawExif.CopyTo(app1Payload.AsSpan(ExifApp1Prefix.Length));
            }

            int newSegLen = app1Payload.Length + 2;
            if (newSegLen > 0xFFFF)
                return false;

            using var outStream = new MemoryStream(data.Length + newSegLen);
            // Write SOI
            outStream.WriteByte(0xFF);
            outStream.WriteByte(0xD8);

            bool insertedExif = false;
            int pos = 2;

            while (pos < data.Length)
            {
                if (data[pos] != 0xFF)
                    return false;

                int markerStart = pos;
                while (pos < data.Length && data[pos] == 0xFF)
                    pos++;

                if (pos >= data.Length)
                    return false;

                byte marker = data[pos++];

                // SOS (Start of Scan) or EOI: write new EXIF before scan if not yet emitted, then copy remainder verbatim
                if (marker == 0xDA || marker == 0xD9)
                {
                    if (!insertedExif)
                    {
                        WriteApp1Segment(outStream, app1Payload, newSegLen);
                        insertedExif = true;
                    }
                    outStream.Write(data, markerStart, data.Length - markerStart);
                    break;
                }

                // Standalone markers without payload length
                if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    outStream.Write(data, markerStart, pos - markerStart);
                    continue;
                }

                if (pos + 2 > data.Length)
                    return false;

                int segLen = (data[pos] << 8) | data[pos + 1];
                if (segLen < 2 || pos + segLen > data.Length)
                    return false;

                int segTotalBytes = (pos - markerStart) + segLen;
                bool isExistingExifApp1 =
                    marker == 0xE1 &&
                    segLen >= 2 + ExifApp1Prefix.Length &&
                    data.AsSpan(pos + 2, ExifApp1Prefix.Length).SequenceEqual(ExifApp1Prefix);

                if (isExistingExifApp1)
                {
                    if (!insertedExif)
                    {
                        WriteApp1Segment(outStream, app1Payload, newSegLen);
                        insertedExif = true;
                    }
                }
                else
                {
                    // Keep APP0 (JFIF) ahead of APP1 EXIF; otherwise insert EXIF before other segments
                    if (!insertedExif && marker != 0xE0)
                    {
                        WriteApp1Segment(outStream, app1Payload, newSegLen);
                        insertedExif = true;
                    }
                    outStream.Write(data, markerStart, segTotalBytes);
                }

                pos += segLen;
            }

            if (!insertedExif)
                return false;

            string tmpPath = path + ".rpsexif.tmp";
            try
            {
                File.WriteAllBytes(tmpPath, outStream.ToArray());
                File.Move(tmpPath, path, overwrite: true);
                return true;
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
        }

        private static void WriteApp1Segment(Stream stream, byte[] payload, int segLen)
        {
            stream.WriteByte(0xFF);
            stream.WriteByte(0xE1);
            stream.WriteByte((byte)((segLen >> 8) & 0xFF));
            stream.WriteByte((byte)(segLen & 0xFF));
            stream.Write(payload, 0, payload.Length);
        }
    }
}
