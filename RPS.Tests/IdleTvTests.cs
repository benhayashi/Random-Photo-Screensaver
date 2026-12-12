using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ImageMagick;
using Microsoft.Data.Sqlite;
using RPS.Configuration;
using RPS.Database;
using RPS.IdleTv;
using RPS.UI;
using Xunit;

namespace RPS.Tests
{
    public class IdleTvLayoutPlannerTests
    {
        [Fact]
        public void Smart_FillsScreenWhenLittleIsCropped_AndUsesBackdropOtherwise()
        {
            // 3:2 camera photo on a 16:9 TV: ~16% crop -> fill the screen.
            Assert.Equal(IdleTvLayout.Cover, IdleTvLayoutPlanner.Plan(IdleTvFillMode.Smart, 6000, 4000, 3840, 2160, isVideo: false));
            // 16:9 photo on 16:9 TV: no crop.
            Assert.Equal(IdleTvLayout.Cover, IdleTvLayoutPlanner.Plan(IdleTvFillMode.Smart, 3840, 2160, 3840, 2160, isVideo: false));
            // 4:3 photo (~25% crop) and portrait phone photos: keep the whole subject over a blurred backdrop.
            Assert.Equal(IdleTvLayout.ContainWithBackdrop, IdleTvLayoutPlanner.Plan(IdleTvFillMode.Smart, 4000, 3000, 3840, 2160, isVideo: false));
            Assert.Equal(IdleTvLayout.ContainWithBackdrop, IdleTvLayoutPlanner.Plan(IdleTvFillMode.Smart, 3024, 4032, 3840, 2160, isVideo: false));
            // Unknown dimensions (metadata not indexed yet): safest choice is the backdrop.
            Assert.Equal(IdleTvLayout.ContainWithBackdrop, IdleTvLayoutPlanner.Plan(IdleTvFillMode.Smart, 0, 0, 3840, 2160, isVideo: false));
        }

        [Fact]
        public void ExplicitModes_AreHonoured_AndVideosNeverUseBackdrop()
        {
            Assert.Equal(IdleTvLayout.Cover, IdleTvLayoutPlanner.Plan(IdleTvFillMode.Cover, 3024, 4032, 3840, 2160, false));
            Assert.Equal(IdleTvLayout.Contain, IdleTvLayoutPlanner.Plan(IdleTvFillMode.Contain, 6000, 4000, 3840, 2160, false));
            Assert.Equal(IdleTvLayout.ContainWithBackdrop, IdleTvLayoutPlanner.Plan(IdleTvFillMode.Blur, 6000, 4000, 3840, 2160, false));
            Assert.Equal(IdleTvLayout.Contain, IdleTvLayoutPlanner.Plan(IdleTvFillMode.Blur, 1920, 1080, 3840, 2160, isVideo: true));
            Assert.Equal(IdleTvLayout.Contain, IdleTvLayoutPlanner.Plan(IdleTvFillMode.Smart, 3024, 4032, 3840, 2160, isVideo: true));
        }

        [Fact]
        public void CropLoss_AndParseMode_Behave()
        {
            Assert.Equal(0.0, IdleTvLayoutPlanner.CropLoss(1920, 1080, 3840, 2160), 6);
            Assert.InRange(IdleTvLayoutPlanner.CropLoss(4000, 3000, 3840, 2160), 0.249, 0.251);
            Assert.Equal(1.0, IdleTvLayoutPlanner.CropLoss(0, 0, 3840, 2160));

            Assert.Equal(IdleTvFillMode.Smart, IdleTvLayoutPlanner.ParseMode(null));
            Assert.Equal(IdleTvFillMode.Smart, IdleTvLayoutPlanner.ParseMode("garbage"));
            Assert.Equal(IdleTvFillMode.Blur, IdleTvLayoutPlanner.ParseMode(" BLUR "));
            Assert.Equal(IdleTvFillMode.Cover, IdleTvLayoutPlanner.ParseMode("cover"));
            Assert.Equal(IdleTvFillMode.Contain, IdleTvLayoutPlanner.ParseMode("contain"));
        }
    }

    public class OpenMeteoClientTests
    {
        [Fact]
        public void ParseCurrent_ReadsTemperatureCodeAndDaylight()
        {
            var now = new DateTime(2026, 12, 10, 20, 0, 0, DateTimeKind.Utc);
            var snap = OpenMeteoClient.ParseCurrent(
                "{\"current\":{\"time\":\"2026-12-10T20:00\",\"interval\":900,\"temperature_2m\":4.5,\"weather_code\":71,\"is_day\":0}}", now);
            Assert.Equal(4.5, snap.TemperatureC);
            Assert.Equal(71, snap.WeatherCode);
            Assert.False(snap.IsDay);
            Assert.Equal(now, snap.FetchedUtc);
            Assert.Throws<FormatException>(() => OpenMeteoClient.ParseCurrent("{}", now));
        }

        [Fact]
        public void ParseGeocode_AndIpLocation_AndCoordinates()
        {
            var geo = OpenMeteoClient.ParseGeocode(
                "{\"results\":[{\"name\":\"Boston\",\"latitude\":42.3584,\"longitude\":-71.0598,\"admin1\":\"Massachusetts\",\"country_code\":\"US\"}]}");
            Assert.NotNull(geo);
            Assert.Equal("Boston, Massachusetts, US", geo.Label);
            Assert.Equal(42.3584, geo.Latitude, 4);
            Assert.Null(OpenMeteoClient.ParseGeocode("{}"));
            Assert.Null(OpenMeteoClient.ParseGeocode("{\"results\":[]}"));

            var ip = OpenMeteoClient.ParseIpLocation(
                "{\"success\":true,\"city\":\"Newton\",\"region\":\"Massachusetts\",\"country_code\":\"US\",\"latitude\":42.337,\"longitude\":-71.209}");
            Assert.NotNull(ip);
            Assert.Equal("Newton, Massachusetts, US", ip.Label);
            Assert.Null(OpenMeteoClient.ParseIpLocation("{\"success\":false}"));

            Assert.True(OpenMeteoClient.TryParseCoordinates("42.36, -71.06", out var coords));
            Assert.Equal(-71.06, coords.Longitude, 2);
            Assert.False(OpenMeteoClient.TryParseCoordinates("Boston", out _));
            Assert.False(OpenMeteoClient.TryParseCoordinates("95, 10", out _));
        }

        [Fact]
        public void DescribeAndFormat_MapWeatherCodesAndUnits()
        {
            Assert.Equal(WeatherIconKind.Clear, OpenMeteoClient.Describe(0).Icon);
            Assert.Equal(WeatherIconKind.PartlyCloudy, OpenMeteoClient.Describe(2).Icon);
            Assert.Equal(WeatherIconKind.Fog, OpenMeteoClient.Describe(45).Icon);
            Assert.Equal(WeatherIconKind.Rain, OpenMeteoClient.Describe(63).Icon);
            Assert.Equal(WeatherIconKind.Snow, OpenMeteoClient.Describe(75).Icon);
            Assert.Equal(WeatherIconKind.Thunder, OpenMeteoClient.Describe(95).Icon);
            Assert.Equal("Light snow", OpenMeteoClient.Describe(71).Description);
            Assert.Equal(WeatherIconKind.Cloudy, OpenMeteoClient.Describe(1234).Icon);

            Assert.Equal("72\u00B0F", OpenMeteoClient.FormatTemperature(22.2, "f"));
            Assert.Equal("22\u00B0C", OpenMeteoClient.FormatTemperature(22.2, "c"));
            Assert.Equal("-5\u00B0C", OpenMeteoClient.FormatTemperature(-4.6, "c"));
        }
    }

    internal sealed class StubHttpHandler : HttpMessageHandler
    {
        public readonly List<string> Urls = new();
        public Func<string, string> Responder = _ => null;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri.ToString();
            Urls.Add(url);
            string body = Responder(url);
            if (body == null) throw new HttpRequestException("offline");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    public class IdleTvWeatherServiceTests
    {
        private const string ForecastJson = "{\"current\":{\"temperature_2m\":4.5,\"weather_code\":71,\"is_day\":0}}";
        private const string GeocodeJson = "{\"results\":[{\"name\":\"Boston\",\"latitude\":42.3584,\"longitude\":-71.0598,\"admin1\":\"Massachusetts\",\"country_code\":\"US\"}]}";
        private const string IpJson = "{\"success\":true,\"city\":\"Newton\",\"region\":\"Massachusetts\",\"country_code\":\"US\",\"latitude\":42.337,\"longitude\":-71.209}";

        private static string Route(string url) =>
            url.Contains("geocoding-api") ? GeocodeJson :
            url.Contains("ipwho.is") ? IpJson :
            url.StartsWith("https://api.open-meteo.com") ? ForecastJson : null;

        [Fact]
        public async Task Refresh_GeocodesCityOnce_CachesLocation_AndExpiresStaleWeather()
        {
            var cfg = new AppConfig();
            cfg.Set("idleTvLocationQuery", "Boston");
            var handler = new StubHttpHandler { Responder = Route };
            DateTime now = new DateTime(2026, 12, 10, 20, 0, 0, DateTimeKind.Utc);
            var service = new IdleTvWeatherService(cfg, new HttpClient(handler), () => now);

            var first = await service.RefreshAsync();
            Assert.True(first.Ok, first.Error);
            Assert.Equal("Boston, Massachusetts, US", first.LocationLabel);
            Assert.Equal(71, first.Snapshot.WeatherCode);
            Assert.Equal("42.3584", cfg.GetString("idleTvLat"));
            Assert.Equal("Boston", cfg.GetString("idleTvResolvedFor"));
            Assert.NotNull(service.Latest);

            Assert.Single(handler.Urls.FindAll(u => u.Contains("geocoding-api")));

            var second = await service.RefreshAsync();
            Assert.True(second.Ok, second.Error);
            Assert.Single(handler.Urls.FindAll(u => u.Contains("geocoding-api"))); // location came from the cache
            Assert.Equal(2, handler.Urls.FindAll(u => u.StartsWith("https://api.open-meteo.com")).Count);

            now = now.AddHours(4);
            Assert.Null(service.Latest); // too old to show
        }

        [Fact]
        public async Task Refresh_WithNoQuery_UsesIpLocation_AndDirectCoordinatesSkipTheNetworkLookup()
        {
            var ipCfg = new AppConfig();
            var ipHandler = new StubHttpHandler { Responder = Route };
            var ipResult = await new IdleTvWeatherService(ipCfg, new HttpClient(ipHandler)).RefreshAsync();
            Assert.True(ipResult.Ok, ipResult.Error);
            Assert.Contains(ipHandler.Urls, u => u.Contains("ipwho.is"));
            Assert.Equal("Newton, Massachusetts, US", ipResult.LocationLabel);

            var coordCfg = new AppConfig();
            coordCfg.Set("idleTvLocationQuery", "42.36, -71.06");
            var coordHandler = new StubHttpHandler { Responder = Route };
            var coordResult = await new IdleTvWeatherService(coordCfg, new HttpClient(coordHandler)).RefreshAsync();
            Assert.True(coordResult.Ok, coordResult.Error);
            Assert.DoesNotContain(coordHandler.Urls, u => u.Contains("geocoding-api") || u.Contains("ipwho.is"));
        }

        [Fact]
        public async Task Refresh_WhenOffline_FailsGracefully_WithoutThrowing()
        {
            var cfg = new AppConfig();
            cfg.Set("idleTvLocationQuery", "Boston");
            var service = new IdleTvWeatherService(cfg, new HttpClient(new StubHttpHandler { Responder = _ => null }));

            var result = await service.RefreshAsync();
            Assert.False(result.Ok);
            Assert.False(string.IsNullOrWhiteSpace(result.Error));
            Assert.Null(service.Latest);
        }
    }

    public class IdleTvPanelTests
    {
        [Fact]
        public void IdleTv_IsOffByDefault_AndPanelIsHidden()
        {
            var cfg = new AppConfig();
            Assert.False(cfg.GetBool("idleTvMode"));
            Assert.False(IdleTvPanelBuilder.Build(cfg, null, DateTime.Now).Visible);
        }

        [Fact]
        public void Builder_ComposesTimeDateAndWeather_WhenEnabled()
        {
            var cfg = new AppConfig();
            cfg.Set("idleTvMode", "true");
            cfg.Set("idleTvClockFormat", "12");
            cfg.Set("idleTvTempUnit", "c");
            var weather = new WeatherSnapshot(4.5, 71, false, DateTime.UtcNow);
            var now = new DateTime(2026, 12, 10, 19, 42, 0);

            var state = IdleTvPanelBuilder.Build(cfg, weather, now);
            Assert.True(state.Visible);
            Assert.Equal("7:42 PM", state.TimeText);
            Assert.Contains("December 10", state.DateText);
            Assert.Contains("5\u00B0C", state.WeatherText);
            Assert.Contains("Light snow", state.WeatherText);
            Assert.Equal(WeatherIconKind.Snow, state.WeatherIcon);
            Assert.False(state.IsDay);
            Assert.True(state.AlignRight);

            cfg.Set("idleTvClockFormat", "24");
            cfg.Set("idleTvCorner", "bottom_left");
            cfg.Set("idleTvShowWeather", "false");
            cfg.Set("idleTvShowDate", "false");
            var minimal = IdleTvPanelBuilder.Build(cfg, weather, now);
            Assert.Equal("19:42", minimal.TimeText);
            Assert.Null(minimal.DateText);
            Assert.Null(minimal.WeatherText);
            Assert.False(minimal.AlignRight);

            cfg.Set("idleTvShowClock", "false");
            Assert.False(IdleTvPanelBuilder.Build(cfg, weather, now).Visible); // nothing left to show
        }

        [Fact]
        public void Builder_StateEquality_LetsHudSkipRedundantRepaints()
        {
            var cfg = new AppConfig();
            cfg.Set("idleTvMode", "true");
            var weather = new WeatherSnapshot(10, 0, true, DateTime.UtcNow);
            var a = IdleTvPanelBuilder.Build(cfg, weather, new DateTime(2026, 12, 10, 9, 15, 5));
            var b = IdleTvPanelBuilder.Build(cfg, weather, new DateTime(2026, 12, 10, 9, 15, 44)); // same minute
            var c = IdleTvPanelBuilder.Build(cfg, weather, new DateTime(2026, 12, 10, 9, 16, 1));
            Assert.Equal(a, b);
            Assert.NotEqual(a, c);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Hud_DrawsPanelInChosenBottomCorner_AndLeavesTopTransparent(bool alignRight)
        {
            using var overlay = new MonitorOverlayForm(new Rectangle(0, 0, 1280, 720), 1.0);
            overlay.SetIdlePanelProvider(() => new IdleTvPanelState
            {
                Visible = true,
                TimeText = "7:42 PM",
                DateText = "Thursday, December 10",
                WeatherText = "22\u00B0F  \u00B7  Light snow",
                WeatherIcon = WeatherIconKind.Snow,
                IsDay = true,
                AlignRight = alignRight,
                Scrim = true
            });

            using Bitmap bmp = overlay.RenderHudBitmap(new Size(1280, 720));

            int whiteInCorner = CountWhitePixels(bmp, alignRight ? 760 : 0, 440, alignRight ? 1280 : 520, 720);
            int whiteInOppositeCorner = CountWhitePixels(bmp, alignRight ? 0 : 760, 440, alignRight ? 520 : 1280, 720);
            int opaqueInTop = CountOpaquePixels(bmp, 0, 0, 1280, 300);

            Assert.True(whiteInCorner > 400, $"Expected white time/weather text in the chosen corner, found {whiteInCorner} px.");
            Assert.Equal(0, whiteInOppositeCorner);
            Assert.Equal(0, opaqueInTop); // scrim only covers the lower part of the screen
        }

        private static int CountWhitePixels(Bitmap bmp, int x0, int y0, int x1, int y1)
        {
            int n = 0;
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    var c = bmp.GetPixel(x, y);
                    if (c.A > 200 && c.R > 235 && c.G > 235 && c.B > 235) n++;
                }
            return n;
        }

        private static int CountOpaquePixels(Bitmap bmp, int x0, int y0, int x1, int y1)
        {
            int n = 0;
            for (int y = y0; y < y1; y += 2)
                for (int x = x0; x < x1; x += 2)
                    if (bmp.GetPixel(x, y).A > 0) n++;
            return n;
        }
    }

    [Collection("SandboxEnv")]
    public class IdleTvBackdropComposerTests
    {
        [Fact]
        public void Compose_PortraitPhoto_ProducesScreenSizedFrameWithBlurredColourBackdrop()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"rps_idle_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            string prev = Environment.GetEnvironmentVariable(Constants.AppDataOverrideEnvVar);
            try
            {
                Environment.SetEnvironmentVariable(Constants.AppDataOverrideEnvVar, Path.Combine(temp, "appdata"));
                string photo = Path.Combine(temp, "portrait_red.jpg");
                using (var img = new MagickImage(MagickColors.Red, 600, 1000)) img.Write(photo);

                string frame = IdleTvBackdropComposer.EnsureComposite(photo, 1280, 720);
                Assert.True(File.Exists(frame));
                Assert.StartsWith(Path.Combine(temp, "appdata"), frame, StringComparison.OrdinalIgnoreCase);

                var info = new MagickImageInfo(frame);
                Assert.Equal(1280u, info.Width);
                Assert.Equal(720u, info.Height);

                using var bmp = new Bitmap(frame);
                Color edge = bmp.GetPixel(12, 360);     // far left: only the blurred backdrop reaches here
                Color center = bmp.GetPixel(640, 360);  // centre: the sharp photo
                Assert.True(edge.R > 90 && edge.G < 70 && edge.B < 70, $"Backdrop should be a darkened red, was {edge}.");
                Assert.True(edge.R < center.R, $"Backdrop ({edge}) should be darker than the photo ({center}).");
                Assert.True(center.R > 200 && center.G < 60 && center.B < 60, $"Centre should be the bright red photo, was {center}.");

                // Cached: second call returns the same file without recomposing.
                DateTime stamp = File.GetLastWriteTimeUtc(frame);
                Assert.Equal(frame, IdleTvBackdropComposer.EnsureComposite(photo, 1280, 720));
                Assert.Equal(stamp, File.GetLastWriteTimeUtc(frame));
            }
            finally
            {
                Environment.SetEnvironmentVariable(Constants.AppDataOverrideEnvVar, prev);
                try { Directory.Delete(temp, recursive: true); } catch { }
            }
        }
    }

    public class IdleTvFilterTests
    {
        [Fact]
        public void EffectiveFilter_IsPhotosOnly_OnlyInIdleTvMode_UnlessVideosIncluded()
        {
            var cfg = new AppConfig();
            Assert.Null(FilterSqlBuilder.BuildEffectiveFilter(cfg, 3840, 2160));

            cfg.Set("idleTvMode", "true");
            string idle = FilterSqlBuilder.BuildEffectiveFilter(cfg, 3840, 2160);
            Assert.Contains("media_type", idle);

            cfg.Set("orientationFilter", "landscape");
            string withOrientation = FilterSqlBuilder.BuildEffectiveFilter(cfg, 3840, 2160);
            Assert.Contains("media_type", withOrientation);
            Assert.Contains("display_width", withOrientation);

            cfg.Set("orientationFilter", "all");
            cfg.Set("idleTvIncludeVideos", "true");
            Assert.Null(FilterSqlBuilder.BuildEffectiveFilter(cfg, 3840, 2160));
        }

        [Fact]
        public void DiskSnapshot_ExcludesVideos_InIdleTvMode()
        {
            string temp = Path.Combine(Path.GetTempPath(), $"rps_idlefilter_{Guid.NewGuid():N}");
            string media = Path.Combine(temp, "media");
            string db = Path.Combine(temp, "db");
            Directory.CreateDirectory(media);
            Directory.CreateDirectory(db);
            string storeDb = Path.Combine(db, Constants.DbFileName);
            string metaDb = Path.Combine(db, Constants.MetadataFileName);

            try
            {
                string photo = Path.Combine(media, "a.jpg");
                string photo2 = Path.Combine(media, "b.jpg");
                string video = Path.Combine(media, "c.mp4");
                File.WriteAllBytes(photo, new byte[] { 1 });
                File.WriteAllBytes(photo2, new byte[] { 2 });
                File.WriteAllBytes(video, new byte[] { 3 });

                var fdb = new FileDatabase(false, storeDb, metaDb);
                foreach (string f in new[] { photo, photo2, video })
                {
                    fdb.addFileToDB(new FileInfo(f));
                    long id = fdb.getIdFromPath(f);
                    fdb.addMetadataToDB(id, "x", 1920, 1080, 1, 1920, 1080, f.EndsWith(".mp4") ? "video" : "image", false, 0);
                }
                fdb.storePersistant();
                fdb.CloseConnections();

                var cfg = new AppConfig();
                var normal = FileDatabase.QueryDiskIndexSnapshot(cfg, 3840, 2160, storeDb, metaDb);
                Assert.Equal(3, normal.TotalCount);
                Assert.Equal(3, normal.FilterCount);

                cfg.Set("idleTvMode", "true");
                var idle = FileDatabase.QueryDiskIndexSnapshot(cfg, 3840, 2160, storeDb, metaDb);
                Assert.Equal(3, idle.TotalCount);
                Assert.Equal(2, idle.FilterCount);

                cfg.Set("idleTvIncludeVideos", "true");
                Assert.Equal(3, FileDatabase.QueryDiskIndexSnapshot(cfg, 3840, 2160, storeDb, metaDb).FilterCount);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(temp, recursive: true); } catch { }
            }
        }
    }
}
