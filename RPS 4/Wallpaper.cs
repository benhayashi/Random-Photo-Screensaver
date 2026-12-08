using System;
using System.Data;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;
using RPS.Media;

namespace RPS
{
    public class Wallpaper
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, string pvParam, uint fWinIni);

        private const uint SPI_SETDESKWALLPAPER = 20;
        private const uint SPIF_UPDATEINIFILE = 0x01;
        private const uint SPIF_SENDWININICHANGE = 0x02;

        private readonly Screensaver screensaver;

        public Wallpaper(Screensaver screensaver)
        {
            this.screensaver = screensaver;
        }

        public void resetDefaultWallpaper()
        {
            SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, "", SPIF_UPDATEINIFILE | SPIF_SENDWININICHANGE);
        }

        public bool changeWallpaper()
        {
            switch (screensaver.appConfig.GetString("wallpaperChange", "never"))
            {
                case "never":
                    return false;
                case "daily":
                    if (DateTime.TryParse(screensaver.appConfig.GetString("wallpaperLastChange"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var last)
                        && last.Date == DateTime.Today)
                        return false;
                    break;
            }
            return true;
        }

        public void generateWallpaperFromSQL(string sql)
        {
            string[] paths = new string[Screen.AllScreens.Length];
            DataTable dt = screensaver.fileNodes.runSQLByPassFilter(sql + " ORDER BY RANDOM() LIMIT 10");
            int m = 0, i = 0;
            while (dt.Rows.Count > i && m < Screen.AllScreens.Length && paths[m] == null)
            {
                string candidate = Convert.ToString(dt.Rows[i]["path"]);
                if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate) && !screensaver.appConfig.IsVideoFile(candidate))
                {
                    paths[m++] = candidate;
                }
                i++;
            }
            generateWallpaper(paths);
        }

        public void generateWallpaper()
        {
            string[] paths = new string[Screen.AllScreens.Length];
            for (int i = 0; i < Screen.AllScreens.Length; i++)
            {
                int attempts = 0;
                while (paths[i] == null && attempts++ < 10)
                {
                    DataRow dr = screensaver.fileNodes.getRandomImage(0);
                    if (dr == null) break;
                    string candidate = Convert.ToString(dr["path"]);
                    if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate) && !screensaver.appConfig.IsVideoFile(candidate))
                    {
                        paths[i] = candidate;
                    }
                }
            }
            generateWallpaper(paths);
        }

        public void generateWallpaper(string[] paths) => generateWallpaper(Screensaver.CM_ALL, paths);

        public void generateWallpaper(long monitor, string[] paths)
        {
            string wallpaperPath = Constants.selectProgramAppDataFolder(Constants.WallpaperFileName);
            Rectangle r = Constants.getDesktopBounds();
            using var wallpaper = new Bitmap(Math.Max(1, r.Width), Math.Max(1, r.Height));
            using var g = Graphics.FromImage(wallpaper);
            GraphicsUnit units = GraphicsUnit.Pixel;

            if (monitor != Screensaver.CM_ALL && File.Exists(wallpaperPath))
            {
                try
                {
                    using var old = Image.FromFile(wallpaperPath);
                    g.DrawImage(old, old.GetBounds(ref units));
                }
                catch { }
            }

            Color bgColor;
            try
            {
                bgColor = ColorTranslator.FromHtml(screensaver.appConfig.GetString("wallpaperBackgroundColour", "#000000"));
            }
            catch
            {
                bgColor = Color.Black;
            }
            using var fill = new SolidBrush(bgColor);

            for (int i = 0; i < Screen.AllScreens.Length; i++)
            {
                if ((monitor != Screensaver.CM_ALL && monitor != i) || string.IsNullOrEmpty(paths[i]))
                    continue;

                Image image = null;
                try
                {
                    image = ImageTranscodeCache.NeedsTranscode(paths[i], screensaver.appConfig)
                        ? ImageTranscodeCache.LoadBitmapForWallpaper(paths[i])
                        : Image.FromFile(paths[i]);
                }
                catch
                {
                    try { image = ImageTranscodeCache.LoadBitmapForWallpaper(paths[i]); } catch { }
                }

                if (image == null) continue;

                using (image)
                {
                    Rectangle bounds = Screen.AllScreens[i].Bounds;
                    if (bounds.X < 0) bounds.X += r.Width;
                    if (bounds.Y < 0) bounds.Y += r.Height;

                    g.FillRectangle(fill, bounds);
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;

                    bool cover = screensaver.appConfig.GetString("wallpaperFitTo", "contain") == "cover";
                    bool stretch = screensaver.appConfig.GetBool("wallpaperStretchSmall");
                    Rectangle destRect = Constants.FitIntoBounds(new Rectangle(0, 0, image.Width, image.Height), bounds, stretch, cover);
                    g.DrawImage(image, destRect, 0, 0, image.Width, image.Height, GraphicsUnit.Pixel);

                    if (screensaver.appConfig.GetBool("wallpaperFilenames"))
                    {
                        float fontPx = Math.Max(14f, bounds.Height / 60f);
                        using var font = new Font("Segoe UI", fontPx, FontStyle.Regular, GraphicsUnit.Pixel);
                        g.DrawString(paths[i], font, Brushes.Black, bounds.Left + 17, bounds.Top + 17);
                        g.DrawString(paths[i], font, Brushes.White, bounds.Left + 16, bounds.Top + 16);
                    }
                }
            }

            string dir = Path.GetDirectoryName(wallpaperPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            wallpaper.Save(wallpaperPath, ImageFormat.Bmp);
            screensaver.appConfig.Set("wallpaperLastChange", DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            setWallpaper(wallpaperPath);
        }

        public static void setWallpaper(string wallpaperPath)
        {
            if (File.Exists(wallpaperPath))
            {
                Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "TileWallpaper", "1");
                Registry.SetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "WallpaperStyle", "0");
                SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, wallpaperPath, SPIF_UPDATEINIFILE | SPIF_SENDWININICHANGE);
            }
        }
    }
}
