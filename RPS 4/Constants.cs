using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

namespace RPS
{
    public static class Constants
    {
        public const int DebugFileLogSize = 10;
        public const string DataFolder = "data";
        public const string RawCacheFolder = "rawCache." + AppSettings.Abbr;
        public const string MediaCacheFolder = "MediaCache";
        public const string ConfigHtmlFile = "config.html";

        public const int reloadFilters = 500;
        public const string DbFileName = "store.sqlite";
        public const string MetadataFileName = "meta.sqlite";
        public const string PersistantConfigFileName = "settings.sqlite";
        public const string WallpaperFileName = AppSettings.Abbr + "background.bmp";
        public const string DownloadFolder = "downloads";
        public const string AppDataOverrideEnvVar = "RPS_APPDATA_DIR";

        public const string NoImagesFound = "No images or videos found in folder(s) or filter didn't return any results.";
        public const string CloseOtherVersions = "(" + AppSettings.Abbr + " is read only - close all instances of " + AppSettings.Abbr + " and restart)";
        public const string PressSForSetup = "Press 'S' key to enter setup";

        public enum Orientation
        {
            Horizontal = 1,
            Mirror_Horizontal = 2,
            Rotate_180 = 3,
            Mirror_Vertical = 4,
            Mirror_Horizontal_Rotate_270_CW = 5,
            Rotate_90_CW = 6,
            Mirror_Horizontal_Rotate_90_CW = 7,
            Rotate_270_CW = 8
        }

        public static readonly DBTableDefinition FileNodesDefinition = new DBTableDefinition(
            "FileNodes",
            new Dictionary<string, ColumnInfo>
            {
                {"id",              new ColumnInfo("INTEGER PRIMARY KEY AUTOINCREMENT", true, true) },
                {"path",            new ColumnInfo("TEXT UNIQUE", new FilterInfo("paths", true, FilterInfo.VarType.text), true, true)},
                {"parentpath",      new ColumnInfo("TEXT", new FilterInfo("parent paths", true, FilterInfo.VarType.text), true)},
                {"filename",        new ColumnInfo("TEXT", new FilterInfo("filenames", true, FilterInfo.VarType.text), true)},
                {"created",         new ColumnInfo("DATETIME", new FilterInfo("created date", true, FilterInfo.VarType.date), true)},
                {"modified",        new ColumnInfo("DATETIME", new FilterInfo("modified date", true, FilterInfo.VarType.date), true)},
                {"size",            new ColumnInfo("INTEGER", new FilterInfo("size", true, FilterInfo.VarType.numeral), true)},
                {"metainfoindexed", new ColumnInfo("INTEGER DEFAULT 0", false, false)}
            }
        );

        public static readonly DBTableDefinition MetadataDefinition = new DBTableDefinition(
            "Metadata",
            new Dictionary<string, ColumnInfo>
            {
                {"id",              new ColumnInfo("INTEGER PRIMARY KEY", false, false) },
                {"all",             new ColumnInfo("TEXT", new FilterInfo("metadata", true, FilterInfo.VarType.text))},
                {"width",           new ColumnInfo("INTEGER", new FilterInfo("raw width", true, FilterInfo.VarType.numeral))},
                {"height",          new ColumnInfo("INTEGER", new FilterInfo("raw height", true, FilterInfo.VarType.numeral))},
                {"area",            new ColumnInfo("INTEGER", new FilterInfo("area", true, FilterInfo.VarType.numeral))},
                {"display_width",   new ColumnInfo("INTEGER", new FilterInfo("display width", true, FilterInfo.VarType.numeral))},
                {"display_height",  new ColumnInfo("INTEGER", new FilterInfo("display height", true, FilterInfo.VarType.numeral))},
                {"aspect_ratio",    new ColumnInfo("REAL", new FilterInfo("aspect ratio", true, FilterInfo.VarType.numeral))},
                {"media_type",      new ColumnInfo("TEXT", new FilterInfo("media type (image/video)", true, FilterInfo.VarType.text))},
                {"is_hdr",          new ColumnInfo("INTEGER", new FilterInfo("HDR (0 or 1)", true, FilterInfo.VarType.numeral))},
                {"duration_sec",    new ColumnInfo("REAL", new FilterInfo("duration (sec)", true, FilterInfo.VarType.numeral))}
            }
        );

        public static Rectangle getDesktopBounds()
        {
            if (Screen.AllScreens.Length == 0) return new Rectangle(0, 0, 1920, 1080);
            Rectangle r = Screen.AllScreens[0].Bounds;
            for (int i = 1; i < Screen.AllScreens.Length; i++)
            {
                r = Rectangle.Union(r, Screen.AllScreens[i].Bounds);
            }
            return r;
        }

        public static Rectangle FitIntoBounds(Rectangle image, Rectangle boundingBox, bool stretchSmall, bool cover)
        {
            Rectangle r = boundingBox;
            if (image.Width <= 0 || image.Height <= 0 || boundingBox.Width <= 0 || boundingBox.Height <= 0)
                return r;

            double rw = (double)boundingBox.Width / image.Width;
            double rh = (double)boundingBox.Height / image.Height;
            if (!stretchSmall && rw > 1 && rh > 1)
            {
                r.Width = image.Width;
                r.Height = image.Height;
            }
            else if (cover)
            {
                double scale = (double)boundingBox.Width / boundingBox.Height < (double)image.Width / image.Height ? rh : rw;
                r.Width = (int)Math.Round(image.Width * scale);
                r.Height = (int)Math.Round(image.Height * scale);
            }
            else
            {
                double scale = rw < rh ? rw : rh;
                r.Width = (int)Math.Round(image.Width * scale);
                r.Height = (int)Math.Round(image.Height * scale);
            }
            r.X = boundingBox.X + (boundingBox.Width - r.Width) / 2;
            r.Y = boundingBox.Y + (boundingBox.Height - r.Height) / 2;
            return r;
        }

        public static string getUpdateFolder()
        {
            return Path.Combine(getLocalAppDataFolder(), DownloadFolder);
        }

        public static string getLocalAppDataFolder()
        {
            string overrideDir = Environment.GetEnvironmentVariable(AppDataOverrideEnvVar);
            if (!string.IsNullOrWhiteSpace(overrideDir))
            {
                return Path.GetFullPath(overrideDir);
            }

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppSettings.Name
            );
        }

        public static string getProgramDataFolder()
        {
            string overrideDir = Environment.GetEnvironmentVariable(AppDataOverrideEnvVar);
            if (!string.IsNullOrWhiteSpace(overrideDir))
            {
                return Path.GetFullPath(overrideDir);
            }

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                AppSettings.Name
            );
        }

        public static string selectProgramAppDataFolder(string filename)
        {
            string fullPath = Path.Combine(getLocalAppDataFolder(), filename);
            if (!File.Exists(fullPath))
            {
                string programDataPath = Path.Combine(getProgramDataFolder(), filename);
                if (File.Exists(programDataPath))
                    return programDataPath;
            }
            return fullPath;
        }

        public static string getDataFolder(string filename)
        {
            string baseDir = AppContext.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDir, DataFolder, filename),
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", DataFolder, filename)),
                Path.Combine(getLocalAppDataFolder(), DataFolder, filename),
                Path.Combine(getProgramDataFolder(), DataFolder, filename),
                Path.Combine(Application.StartupPath, DataFolder, filename)
            };

            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                    return candidate;
            }

            return Path.Combine(baseDir, DataFolder, filename);
        }

        public static string getNiceVersion()
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(5, 0, 0, 0);
            if (ver.Revision == 0)
            {
                return ver.Build == 0
                    ? $"{ver.Major}.{ver.Minor}"
                    : $"{ver.Major}.{ver.Minor}.{ver.Build}";
            }
            return ver.ToString();
        }
    }
}
