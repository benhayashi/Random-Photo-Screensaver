using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;
using RPS.Configuration;
using Xunit;

namespace RPS.Tests
{
    public class ConfigMigrationTests
    {
        [Fact]
        public void NewConfig_HasModernDefaults_FadeToBlackAndModernCodecs()
        {
            var cfg = new AppConfig();

            Assert.Equal("fade_to_black", cfg.GetString("transitionMode"));
            Assert.False(cfg.GetBool("useTransitions"));
            Assert.Equal("#000000", cfg.GetString("backgroundColour"));
            Assert.Equal("auto", cfg.GetString("hdrMode"));
            Assert.Equal("all", cfg.GetString("orientationFilter"));

            Assert.True(cfg.IsAllowedMediaFile(@"C:\photos\IMG_001.HEIC"));
            Assert.True(cfg.IsAllowedMediaFile(@"C:\photos\IMG_002.heif"));
            Assert.True(cfg.IsAllowedMediaFile(@"C:\videos\clip.mkv"));
            Assert.True(cfg.IsAllowedMediaFile(@"C:\videos\clip.mov"));
            Assert.True(cfg.IsAllowedMediaFile(@"C:\videos\clip.wmv"));
            Assert.True(cfg.IsAllowedMediaFile(@"C:\videos\clip.mp4"));
            Assert.False(cfg.IsAllowedMediaFile(@"C:\videos\clip.mp")); // Fix substring bug
        }

        [Fact]
        public void LegacyV4Config_MigratesExtensionsAndDisablesExtraTransitions_PreservingFolders()
        {
            var legacy = new Dictionary<string, string>
            {
                ["folders"] = @"D:\FamilyPhotos",
                ["imageExtensions"] = ".jpg .png",
                ["videoExtensions"] = ".avi .mp4",
                ["useTransitions"] = "true",
                ["backgroundColour"] = "#c9daf8",
                ["timeout"] = "15"
            };

            var cfg = new AppConfig(legacy);

            Assert.Equal(@"D:\FamilyPhotos", cfg.GetString("folders"));
            Assert.Equal("15", cfg.GetString("timeout"));
            Assert.False(cfg.GetBool("useTransitions"));
            Assert.Equal("fade_to_black", cfg.GetString("transitionMode"));
            Assert.Equal("#000000", cfg.GetString("backgroundColour"));
            Assert.True(cfg.IsAllowedMediaFile(@"D:\FamilyPhotos\test.heic"));
            Assert.True(cfg.IsAllowedMediaFile(@"D:\FamilyPhotos\test.mkv"));
        }

        [Fact]
        public void SettingsRepository_RoundTrip_PersistsAndReloads()
        {
            string tempDb = Path.Combine(Path.GetTempPath(), $"rps_test_{Guid.NewGuid():N}.sqlite");
            try
            {
                var repo = new SettingsRepository(tempDb);
                var cfg = new AppConfig();
                cfg.Set("hdrMode", "sdr");
                cfg.Set("orientationFilter", "landscape");
                cfg.Set("uiScalePercent", "175");
                repo.Save(cfg);

                var reloaded = repo.Load();
                Assert.Equal("sdr", reloaded.GetString("hdrMode"));
                Assert.Equal("landscape", reloaded.GetString("orientationFilter"));
                Assert.Equal(175, reloaded.GetInt("uiScalePercent"));
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { if (File.Exists(tempDb)) File.Delete(tempDb); } catch { }
            }
        }
    }
}
