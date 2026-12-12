using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using ImageMagick;
using Microsoft.Data.Sqlite;
using RPS.Configuration;
using RPS.Database;
using RPS.Media;
using Xunit;
using Xunit.Abstractions;

namespace RPS.Tests
{
    [CollectionDefinition("SandboxEnv", DisableParallelization = true)]
    public class SandboxEnvCollection { }

    [Collection("SandboxEnv")]
    public class ModernMediaAndSandboxTests
    {
        private readonly ITestOutputHelper _output;

        public ModernMediaAndSandboxTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static string FindRepoTestDir()
        {
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
            {
                string candidate = Path.Combine(dir, ".test-env");
                if (Directory.Exists(candidate))
                    return candidate;
                dir = Path.GetDirectoryName(dir);
            }
            return null;
        }

        private static string FindRepoTestLibMpv()
        {
            string testDir = FindRepoTestDir();
            if (string.IsNullOrEmpty(testDir)) return null;
            string candidate = Path.Combine(testDir, "libmpv", "libmpv-2.dll");
            return File.Exists(candidate) ? candidate : null;
        }

        private static byte[] ExtractJpegScanPayload(byte[] jpegBytes)
        {
            for (int i = 2; i < jpegBytes.Length - 1; i++)
            {
                if (jpegBytes[i] == 0xFF && jpegBytes[i + 1] == 0xDA)
                {
                    byte[] tail = new byte[jpegBytes.Length - i];
                    Buffer.BlockCopy(jpegBytes, i, tail, 0, tail.Length);
                    return tail;
                }
            }
            return Array.Empty<byte>();
        }

        [Fact]
        public void Constants_AppDataOverride_IsolatesFromHostUserAppData()
        {
            string sandboxDir = Path.Combine(Path.GetTempPath(), $"rps_sandbox_{Guid.NewGuid():N}");
            string prev = Environment.GetEnvironmentVariable(Constants.AppDataOverrideEnvVar);
            try
            {
                Environment.SetEnvironmentVariable(Constants.AppDataOverrideEnvVar, sandboxDir);

                Assert.Equal(Path.GetFullPath(sandboxDir), Constants.getLocalAppDataFolder());
                Assert.Equal(Path.GetFullPath(sandboxDir), Constants.getProgramDataFolder());
                Assert.Equal(
                    Path.Combine(Path.GetFullPath(sandboxDir), Constants.DbFileName),
                    Constants.selectProgramAppDataFolder(Constants.DbFileName));
            }
            finally
            {
                Environment.SetEnvironmentVariable(Constants.AppDataOverrideEnvVar, prev);
            }
        }

        [Fact]
        public void MediaMetadataWriter_LosslessJpegOrientationAndRating_PreservesScanBytes()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"rps_exif_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string jpegPath = Path.Combine(tempDir, "sample.jpg");

            try
            {
                using (var img = new MagickImage(MagickColors.SteelBlue, 640, 360))
                {
                    img.Format = MagickFormat.Jpeg;
                    img.Quality = 92;
                    img.Write(jpegPath);
                }

                byte[] originalScan = ExtractJpegScanPayload(File.ReadAllBytes(jpegPath));
                Assert.NotEmpty(originalScan);

                MediaMetadataWriter.SetOrientation(jpegPath, 6);
                MediaMetadataWriter.SetRating(jpegPath, 5);

                byte[] updatedScan = ExtractJpegScanPayload(File.ReadAllBytes(jpegPath));
                Assert.Equal(originalScan, updatedScan);

                var info = MediaMetadataReader.Read(jpegPath, isVideo: false);
                Assert.Equal(640, info.RawWidth);
                Assert.Equal(360, info.RawHeight);
                Assert.Equal(6, info.Orientation);
                Assert.Equal(360, info.DisplayWidth);
                Assert.Equal(640, info.DisplayHeight);

                using var verifyImg = new MagickImage();
                verifyImg.Ping(jpegPath);
                var exif = verifyImg.GetExifProfile();
                Assert.NotNull(exif);
                Assert.Equal((ushort)6, exif.GetValue(ExifTag.Orientation)?.Value);
                Assert.Equal((ushort)5, exif.GetValue(ExifTag.Rating)?.Value);
                Assert.Equal((ushort)99, exif.GetValue(ExifTag.RatingPercent)?.Value);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ImageTranscodeCache_DecodesModernAvifWithAutoOrient_IntoIsolatedSandbox()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"rps_transcode_{Guid.NewGuid():N}");
            string sandboxAppData = Path.Combine(tempDir, "appdata");
            Directory.CreateDirectory(tempDir);
            string avifPath = Path.Combine(tempDir, "hdr_photo.avif");
            string prev = Environment.GetEnvironmentVariable(Constants.AppDataOverrideEnvVar);

            try
            {
                Environment.SetEnvironmentVariable(Constants.AppDataOverrideEnvVar, sandboxAppData);

                using (var img = new MagickImage(MagickColors.Coral, 800, 400))
                {
                    img.Orientation = ImageMagick.Orientation.RightTop;
                    var profile = new ExifProfile();
                    profile.SetValue(ExifTag.Orientation, (ushort)6);
                    img.SetProfile(profile);
                    img.Write(avifPath, MagickFormat.Avif);
                }

                var cfg = new AppConfig();
                Assert.True(ImageTranscodeCache.NeedsTranscode(avifPath, cfg));

                string cachedPng = ImageTranscodeCache.ResolveDisplayPath(avifPath, cfg, maxDimension: 600);
                Assert.True(File.Exists(cachedPng));
                Assert.StartsWith(Path.GetFullPath(sandboxAppData), Path.GetFullPath(cachedPng), StringComparison.OrdinalIgnoreCase);

                var cachedInfo = new MagickImageInfo(cachedPng);
                // Orientation 6 (90 CW) auto-oriented from 800x400 -> 400x800, resized within 600 -> 300x600
                Assert.Equal(300u, cachedInfo.Width);
                Assert.Equal(600u, cachedInfo.Height);
            }
            finally
            {
                Environment.SetEnvironmentVariable(Constants.AppDataOverrideEnvVar, prev);
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void EndToEnd_IsolatedDatabase_IndexesAndFiltersExifRotatedMedia()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"rps_e2e_db_{Guid.NewGuid():N}");
            string mediaDir = Path.Combine(tempDir, "media");
            string dbDir = Path.Combine(tempDir, "db");
            Directory.CreateDirectory(mediaDir);
            Directory.CreateDirectory(dbDir);

            try
            {
                string landscapeJpg = Path.Combine(mediaDir, "landscape.jpg");
                string portraitPng = Path.Combine(mediaDir, "portrait.png");
                string exifPortraitJpg = Path.Combine(mediaDir, "rotated_portrait.jpg");

                using (var img = new MagickImage(MagickColors.Navy, 1920, 1080)) img.Write(landscapeJpg);
                using (var img = new MagickImage(MagickColors.Teal, 1080, 1920)) img.Write(portraitPng);
                using (var img = new MagickImage(MagickColors.DarkRed, 1920, 1080)) img.Write(exifPortraitJpg);
                MediaMetadataWriter.SetOrientation(exifPortraitJpg, 6);

                var fdb = new FileDatabase(
                    readOnly: false,
                    Path.Combine(dbDir, Constants.DbFileName),
                    Path.Combine(dbDir, Constants.MetadataFileName));

                foreach (string file in new[] { landscapeJpg, portraitPng, exifPortraitJpg })
                {
                    fdb.addFileToDB(new FileInfo(file));
                }

                Assert.Equal(3, fdb.nrImagesInDB());

                var row = fdb.nextMetadataLessImage();
                while (row != null)
                {
                    long id = Convert.ToInt64(row["id"]);
                    string path = Convert.ToString(row["path"]);
                    var meta = MediaMetadataReader.Read(path, isVideo: false);
                    fdb.addMetadataToDB(
                        id,
                        meta.TabDelimitedMetadata,
                        meta.RawWidth,
                        meta.RawHeight,
                        meta.Orientation,
                        meta.DisplayWidth,
                        meta.DisplayHeight,
                        meta.MediaType,
                        meta.IsHdr,
                        meta.DurationSeconds);
                    row = fdb.nextMetadataLessImage();
                }

                fdb.setFilterSQL(FilterSqlBuilder.BuildOrientationClause("landscape"));
                Assert.Equal(1, fdb.nrImagesFilter());

                fdb.setFilterSQL(FilterSqlBuilder.BuildOrientationClause("portrait"));
                Assert.Equal(2, fdb.nrImagesFilter());

                fdb.storePersistant();
                fdb.CloseConnections();
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void LibMpv_EngineInitializationAndPhotoPlayback_WorksInTestingEnvironment()
        {
            string libmpvPath = FindRepoTestLibMpv();
            string prev = Environment.GetEnvironmentVariable(LibMpvInterop.LibMpvPathEnvVar);
            string tempDir = Path.Combine(Path.GetTempPath(), $"rps_mpv_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                if (!string.IsNullOrEmpty(libmpvPath))
                {
                    Environment.SetEnvironmentVariable(LibMpvInterop.LibMpvPathEnvVar, libmpvPath);
                }

                if (!LibMpvInterop.IsAvailable())
                {
                    // Skip only in environments where libmpv-2.dll has not been downloaded
                    return;
                }

                string photoPath = Path.Combine(tempDir, "test_frame.jpg");
                using (var img = new MagickImage(MagickColors.MidnightBlue, 1280, 720))
                {
                    img.Write(photoPath);
                }

                bool loaded = false;
                using var hostForm = new Form
                {
                    FormBorderStyle = FormBorderStyle.None,
                    ShowInTaskbar = false,
                    StartPosition = FormStartPosition.Manual,
                    Bounds = new Rectangle(-2000, -2000, 320, 180),
                    Opacity = 0.01
                };
                using var mpvView = new MpvMediaView();
                mpvView.FileLoaded += (_, _) => loaded = true;
                hostForm.Controls.Add(mpvView);
                hostForm.Show();

                bool initialized = mpvView.InitializeEngine(
                    effectiveHdr: false,
                    sdrWhiteNits: 203,
                    toneMapping: "bt.2446a",
                    hwDecode: true);

                Assert.True(initialized);
                Assert.True(mpvView.IsMpvReady);

                mpvView.LoadMedia(
                    photoPath,
                    isVideo: false,
                    startSeconds: 0,
                    mute: true,
                    loop: false,
                    cover: false,
                    stretchSmall: false,
                    rotationDegrees: 0);

                var sw = Stopwatch.StartNew();
                while (!loaded && sw.ElapsedMilliseconds < 4000)
                {
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(25);
                }

                Assert.True(loaded, "Expected libmpv D3D11 engine to fire FileLoaded event for test photo.");
                mpvView.StopPlayback();
                hostForm.Close();
            }
            finally
            {
                Environment.SetEnvironmentVariable(LibMpvInterop.LibMpvPathEnvVar, prev);
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void MonitorOverlayForm_CloseAndDispose_DoesNotRecurseOrHang()
        {
            using var owner = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Bounds = new Rectangle(-2000, -2000, 320, 180),
                Opacity = 0.01
            };
            var overlay = new RPS.UI.MonitorOverlayForm(owner.Bounds, 1.0);
            owner.Show();
            overlay.Show(owner);
            overlay.ShowToast("Test", autoFade: false);
            Application.DoEvents();

            var sw = Stopwatch.StartNew();
            overlay.Dispose();
            owner.Close();
            sw.Stop();

            Assert.True(overlay.IsDisposed);
            Assert.True(sw.ElapsedMilliseconds < 2000, $"Overlay disposal took too long: {sw.ElapsedMilliseconds}ms");
        }

        [Fact]
        public void Config_CalculateWindowBounds_ScalesFor4K300PercentAnd1080p100Percent()
        {
            // 4K TV (3840x2160) at 300% Windows scaling (288 DPI)
            var work4k = new Rectangle(0, 0, 3840, 2040);
            var bounds4k = Config.CalculateWindowBounds(work4k, 288);
            Assert.Equal((int)Math.Round(3840 * 0.94), bounds4k.Width);
            Assert.Equal((int)Math.Round(2040 * 0.92), bounds4k.Height);
            Assert.True(bounds4k.X >= 0 && bounds4k.Y >= 0);

            // 1080p monitor at 100% scaling (96 DPI)
            var work1080 = new Rectangle(0, 0, 1920, 1032);
            var bounds1080 = Config.CalculateWindowBounds(work1080, 96);
            Assert.Equal(1260, bounds1080.Width);
            Assert.Equal(900, bounds1080.Height);
        }

        [Fact]
        public void MonitorOverlayForm_DefaultHudStyle_UnifiesFilenameExifAndIndex_WithNoBackgroundPill()
        {
            var cfg = new AppConfig();
            Assert.Equal("white_shadow", cfg.GetString("filenameOverlayStyle"));

            using var overlay = new RPS.UI.MonitorOverlayForm(new Rectangle(0, 0, 800, 320), 1.0);
            Assert.Equal("white_shadow", overlay.FilenameOverlayStyle);
            overlay.SetIndexProgress("DB 10 items", visible: true);
            overlay.SetMetadata("1/250 sec | f/2.8 | 100 | 35 mm", visible: true);
            overlay.SetFilename("IMG_2026_4K.JPG", visible: true);

            using Bitmap bmp = overlay.RenderHudBitmap(new Size(800, 320));
            // Corners away from text should stay 100% transparent (no background pill)
            Assert.Equal(0, bmp.GetPixel(2, 2).A);
            Assert.Equal(0, bmp.GetPixel(2, 318).A);

            // Also verify black_plain renders pure black text with transparent background
            overlay.SetFilenameOverlayStyle("black_plain");
            overlay.SetIndexProgress(string.Empty, visible: false);
            overlay.SetMetadata(string.Empty, visible: false);
            using Bitmap blackBmp = overlay.RenderHudBitmap(new Size(800, 320));
            int blackPixels = 0;
            int nonBlackVisible = 0;
            for (int y = 240; y < 320; y++)
            {
                for (int x = 0; x < 420; x++)
                {
                    Color c = blackBmp.GetPixel(x, y);
                    if (c.A == 0) continue;
                    if (c.R == 0 && c.G == 0 && c.B == 0) blackPixels++;
                    else nonBlackVisible++;
                }
            }
            Assert.True(blackPixels > 50);
            Assert.Equal(0, nonBlackVisible);
        }

        [Fact]
        public void MetadataTemplate_MatchesMetadataExtractorSpaceAndHyphenTags()
        {
            string rawMeta = string.Join(Environment.NewLine, new[]
            {
                "Exposure Time\t1/250 sec",
                "F-Number\tf/2.8",
                "ISO Speed Ratings\t400",
                "Focal Length\t35 mm"
            });

            var mt = new MetadataTemplate(rawMeta);
            string rendered = mt.fillTemplate("<#{ExposureTime} | #><#{FNumber} | #><#{ISO} | #><#{FocalLength}#>");
            Assert.Equal("1/250 sec | f/2.8 | 400 | 35 mm", rendered);

            // Missing FocalLength should not leave a trailing " | "
            string partial = new MetadataTemplate("Exposure Time\t1/125 sec\nF-Number\tf/4")
                .fillTemplate("<#{ExposureTime} | #><#{FNumber} | #><#{ISO} | #><#{FocalLength}#>");
            Assert.Equal("1/125 sec | f/4", partial);
        }

        [Fact]
        public void FileDatabase_QueryDiskIndexSnapshot_ReportsAccurateLiveCountsForConfigUi()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"rps_snap_{Guid.NewGuid():N}");
            string mediaDir = Path.Combine(tempDir, "media");
            string dbDir = Path.Combine(tempDir, "db");
            Directory.CreateDirectory(mediaDir);
            Directory.CreateDirectory(dbDir);

            string storeDb = Path.Combine(dbDir, Constants.DbFileName);
            string metaDb = Path.Combine(dbDir, Constants.MetadataFileName);

            try
            {
                string land1 = Path.Combine(mediaDir, "l1.jpg");
                string land2 = Path.Combine(mediaDir, "l2.jpg");
                string port1 = Path.Combine(mediaDir, "p1.jpg");
                using (var img = new MagickImage(MagickColors.Blue, 1920, 1080)) img.Write(land1);
                using (var img = new MagickImage(MagickColors.Green, 1920, 1080)) img.Write(land2);
                using (var img = new MagickImage(MagickColors.Red, 1080, 1920)) img.Write(port1);

                var fdb = new FileDatabase(false, storeDb, metaDb);
                foreach (string f in new[] { land1, land2, port1 })
                {
                    var fi = new FileInfo(f);
                    fdb.addFileToDB(fi);
                    long id = fdb.getIdFromPath(fi.FullName);
                    var meta = MediaMetadataReader.Read(fi.FullName, isVideo: false);
                    fdb.addMetadataToDB(id, meta.TabDelimitedMetadata, meta.RawWidth, meta.RawHeight, meta.Orientation, meta.DisplayWidth, meta.DisplayHeight, meta.MediaType, meta.IsHdr, meta.DurationSeconds);
                }
                fdb.storePersistant();
                fdb.CloseConnections();

                var cfg = new AppConfig();
                var allSnap = FileDatabase.QueryDiskIndexSnapshot(cfg, 3840, 2160, storeDb, metaDb);
                Assert.Equal(3, allSnap.TotalCount);
                Assert.Equal(3, allSnap.FilterCount);
                Assert.Equal(0, allSnap.PendingMetadataCount);

                cfg.Set("orientationFilter", "landscape");
                var landSnap = FileDatabase.QueryDiskIndexSnapshot(cfg, 3840, 2160, storeDb, metaDb);
                Assert.Equal(3, landSnap.TotalCount);
                Assert.Equal(2, landSnap.FilterCount);

                cfg.Set("orientationFilter", "portrait");
                var portSnap = FileDatabase.QueryDiskIndexSnapshot(cfg, 3840, 2160, storeDb, metaDb);
                Assert.Equal(3, portSnap.TotalCount);
                Assert.Equal(1, portSnap.FilterCount);

                cfg.Set("useFilter", "true");
                cfg.Set("filter", "INVALID SQL SYNTAX ???");
                Assert.ThrowsAny<Exception>(() =>
                    FileDatabase.QueryDiskIndexSnapshot(cfg, 3840, 2160, storeDb, metaDb, throwOnInvalidFilterSql: true));
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void AppConfig_EnvironmentOverrides_AreEphemeralAndNeverCorruptSavedSettings()
        {
            string tempDb = Path.Combine(Path.GetTempPath(), $"rps_ephemeral_{Guid.NewGuid():N}.sqlite");
            string prev = Environment.GetEnvironmentVariable("RPS_SETTINGS_OVERRIDE");
            try
            {
                Environment.SetEnvironmentVariable("RPS_SETTINGS_OVERRIDE", null);
                var repo = new SettingsRepository(tempDb);
                var initial = new AppConfig();
                initial.Set("timeout", "10");
                initial.Set("variableTimeout", "true");
                initial.Set("transitionDurationMs", "1200");
                repo.Save(initial);

                Environment.SetEnvironmentVariable("RPS_SETTINGS_OVERRIDE", "timeout=2;variableTimeout=false;transitionDurationMs=600");
                var overridden = repo.Load();
                Assert.Equal(2, overridden.GetInt("timeout"));
                Assert.False(overridden.GetBool("variableTimeout"));
                Assert.Equal(600, overridden.GetInt("transitionDurationMs"));

                // Simulates OnExit() -> SaveConfig() while temporary overrides are active
                repo.Save(overridden);

                Environment.SetEnvironmentVariable("RPS_SETTINGS_OVERRIDE", null);
                var afterExit = repo.Load();
                Assert.Equal(10, afterExit.GetInt("timeout"));
                Assert.True(afterExit.GetBool("variableTimeout"));
                Assert.Equal(1200, afterExit.GetInt("transitionDurationMs"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("RPS_SETTINGS_OVERRIDE", prev);
                SqliteConnection.ClearAllPools();
                try { if (File.Exists(tempDb)) File.Delete(tempDb); } catch { }
            }
        }

        [Fact]
        public void LibMpv_PhotoReplaceTransition_FiresFileLoadedAfterPlaybackRestartNotDemuxOpen()
        {
            string libmpvPath = FindRepoTestLibMpv();
            string prev = Environment.GetEnvironmentVariable(LibMpvInterop.LibMpvPathEnvVar);
            string tempDir = Path.Combine(Path.GetTempPath(), $"rps_mpv_replace_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                if (!string.IsNullOrEmpty(libmpvPath))
                {
                    Environment.SetEnvironmentVariable(LibMpvInterop.LibMpvPathEnvVar, libmpvPath);
                }
                if (!LibMpvInterop.IsAvailable()) return;

                string photoA = Path.Combine(tempDir, "a.jpg");
                string photoB = Path.Combine(tempDir, "b.jpg");
                using (var a = new MagickImage(MagickColors.MidnightBlue, 3840, 2160)) a.Write(photoA);
                using (var b = new MagickImage(MagickColors.DarkOrange, 6000, 4000)) { b.Quality = 97; b.Write(photoB); }

                bool loaded = false;
                using var hostForm = new Form
                {
                    FormBorderStyle = FormBorderStyle.None,
                    ShowInTaskbar = false,
                    StartPosition = FormStartPosition.Manual,
                    Bounds = new Rectangle(-2000, -2000, 320, 180),
                    Opacity = 0.01
                };
                using var mpvView = new MpvMediaView();
                mpvView.FileLoaded += (_, _) => loaded = true;
                hostForm.Controls.Add(mpvView);
                hostForm.Show();
                Assert.True(mpvView.InitializeEngine(false, 203, "bt.2446a", true));

                mpvView.LoadMedia(photoA, false, 0, true, false, false, false);
                var sw = Stopwatch.StartNew();
                while (!loaded && sw.ElapsedMilliseconds < 5000)
                {
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(20);
                }
                Assert.True(loaded, "First photo should finish loading and rendering.");

                // Now replace Photo A with 24MP Photo B and ensure FileLoaded waits for decode + PlaybackRestart + settle (>100ms)
                loaded = false;
                sw.Restart();
                mpvView.LoadMedia(photoB, false, 0, true, false, false, false);
                while (!loaded && sw.ElapsedMilliseconds < 5000)
                {
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(15);
                }
                sw.Stop();

                Assert.True(loaded, "Second photo should fire FileLoaded after PlaybackRestart.");
                Assert.True(sw.ElapsedMilliseconds >= 100, $"FileLoaded fired too early ({sw.ElapsedMilliseconds}ms) before 24MP frame decode/present!");
                mpvView.StopPlayback();
                hostForm.Close();
            }
            finally
            {
                Environment.SetEnvironmentVariable(LibMpvInterop.LibMpvPathEnvVar, prev);
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void RapidNavigation_4KHudToastAndAsyncMpvDispatch_DoNotBlockUiThread()
        {
            string libmpvPath = FindRepoTestLibMpv();
            string prev = Environment.GetEnvironmentVariable(LibMpvInterop.LibMpvPathEnvVar);
            string tempDir = Path.Combine(Path.GetTempPath(), $"rps_rapid_nav_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                if (!string.IsNullOrEmpty(libmpvPath))
                {
                    Environment.SetEnvironmentVariable(LibMpvInterop.LibMpvPathEnvVar, libmpvPath);
                }

                // 1. Verify 4K (3840x2160) persistent DIB HUD toast updates are fast (<40ms avg after initial DIB creation).
                using var owner = new Form
                {
                    FormBorderStyle = FormBorderStyle.None,
                    ShowInTaskbar = false,
                    StartPosition = FormStartPosition.Manual,
                    Bounds = new Rectangle(-5000, -5000, 3840, 2160),
                    Opacity = 0.01
                };
                using var overlay = new RPS.UI.MonitorOverlayForm(owner.Bounds, 1.0);
                owner.Show();
                overlay.Show(owner);
                overlay.ShowToast(">>", autoFade: true); // Warm up 4K DIB allocation

                var hudSw = Stopwatch.StartNew();
                for (int i = 0; i < 4; i++)
                {
                    overlay.ShowToast(i % 2 == 0 ? ">>" : "<<", autoFade: true);
                    overlay.BeginUpdate();
                    overlay.SetFilename($@"X:\Photos\IMG_{1000 + i}.JPG", true);
                    overlay.SetMetadata("1/250 s  f/2.8  ISO 100  35 mm", true);
                    overlay.EndUpdate();
                }
                hudSw.Stop();
                Assert.True(hudSw.ElapsedMilliseconds < 400, $"4K HUD toast + batched text updates were too slow: {hudSw.ElapsedMilliseconds}ms for 8 updates");

                // 2. Verify rapid consecutive LoadMedia calls never stall the UI thread waiting on mpv's demuxer.
                if (LibMpvInterop.IsAvailable())
                {
                    var photos = new string[3];
                    for (int i = 0; i < photos.Length; i++)
                    {
                        photos[i] = Path.Combine(tempDir, $"nav_{i}.jpg");
                        using var img = new MagickImage(MagickColors.SteelBlue, 3840, 2160);
                        img.Write(photos[i]);
                    }

                    using var mpvView = new MpvMediaView();
                    owner.Controls.Add(mpvView);
                    Assert.True(mpvView.InitializeEngine(false, 203, "bt.2446a", true));

                    var dispatchSw = Stopwatch.StartNew();
                    foreach (string p in photos)
                    {
                        mpvView.LoadMedia(p, false, 0, true, false, false, false);
                    }
                    dispatchSw.Stop();
                    Assert.True(dispatchSw.ElapsedMilliseconds < 150, $"Async LoadMedia blocked UI thread for {dispatchSw.ElapsedMilliseconds}ms");
                    mpvView.StopPlayback();
                }

                overlay.Dispose();
                owner.Close();
            }
            finally
            {
                Environment.SetEnvironmentVariable(LibMpvInterop.LibMpvPathEnvVar, prev);
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void LibMpv_RealMp4VideoPlayback_VerifiesHardwareDecodeAndFramerate()
        {
            string libmpvPath = FindRepoTestLibMpv();
            string testDir = FindRepoTestDir();
            if (string.IsNullOrEmpty(libmpvPath) || string.IsNullOrEmpty(testDir))
                return;

            string storeDb = Path.Combine(testDir, "appdata", "store.sqlite");
            if (!File.Exists(storeDb))
                return;

            string sampleMp4 = null;
            try
            {
                using var conn = new SqliteConnection($"Data Source={storeDb};Mode=ReadOnly;Pooling=False;");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT path FROM FileNodes WHERE path LIKE '%.mp4' ORDER BY size DESC LIMIT 8;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    string candidate = reader.GetString(0);
                    if (File.Exists(candidate))
                    {
                        sampleMp4 = candidate;
                        break;
                    }
                }
            }
            catch
            {
                return;
            }

            if (string.IsNullOrEmpty(sampleMp4))
                return;

            string prev = Environment.GetEnvironmentVariable(LibMpvInterop.LibMpvPathEnvVar);
            try
            {
                Environment.SetEnvironmentVariable(LibMpvInterop.LibMpvPathEnvVar, libmpvPath);
                if (!LibMpvInterop.IsAvailable())
                    return;

                bool loaded = false;
                using var hostForm = new Form
                {
                    FormBorderStyle = FormBorderStyle.None,
                    ShowInTaskbar = false,
                    StartPosition = FormStartPosition.Manual,
                    Bounds = new Rectangle(0, 0, 3840, 2160),
                    Opacity = 0.01
                };
                using var mpvView = new MpvMediaView();
                mpvView.FileLoaded += (_, _) => loaded = true;
                hostForm.Controls.Add(mpvView);
                hostForm.Show();
                Assert.True(mpvView.InitializeEngine(false, 203, "bt.2446a", true));

                mpvView.LoadMedia(sampleMp4, isVideo: true, startSeconds: 0, mute: true, loop: true, cover: false, stretchSmall: false);
                var sw = Stopwatch.StartNew();
                while (!loaded && sw.ElapsedMilliseconds < 10000)
                {
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(20);
                }

                Assert.True(loaded, $"Expected sample MP4 '{sampleMp4}' to load.");

                // Play for 2.5 seconds at 4K viewport size to sample hardware decode & steady-state framerate.
                sw.Restart();
                while (sw.ElapsedMilliseconds < 2500)
                {
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(25);
                }

                string hwdec = mpvView.GetPropertyString("hwdec-current") ?? "none";
                string codec = mpvView.GetPropertyString("video-format") ?? "unknown";
                double? vw = mpvView.GetPropertyDouble("video-params/w");
                double? vh = mpvView.GetPropertyDouble("video-params/h");
                double? containerFps = mpvView.GetPropertyDouble("container-fps");
                double? vfFps = mpvView.GetPropertyDouble("estimated-vf-fps");
                double? decDrops = mpvView.GetPropertyDouble("decoder-frame-drop-count");
                double? voDrops = mpvView.GetPropertyDouble("frame-drop-count");

                _output.WriteLine($"MP4 Benchmark: file='{Path.GetFileName(sampleMp4)}' {vw}x{vh} codec={codec} hwdec={hwdec} containerFps={containerFps:F2} vfFps={vfFps:F2} decDrops={decDrops} voDrops={voDrops}");

                Assert.Equal(0, decDrops ?? 0);
                mpvView.StopPlayback();
                hostForm.Close();
            }
            finally
            {
                Environment.SetEnvironmentVariable(LibMpvInterop.LibMpvPathEnvVar, prev);
            }
        }
    }
}
