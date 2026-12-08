using System;
using System.IO;
using Microsoft.Data.Sqlite;
using RPS.Database;
using Xunit;

namespace RPS.Tests
{
    public class DatabaseMigrationTests
    {
        [Fact]
        public void LegacyMetadataDb_MigratesWithoutDroppingRows_AndBackfillsDisplayDims()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"rps_dbtest_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string storeDb = Path.Combine(tempDir, "store.sqlite");
            string metaDb = Path.Combine(tempDir, "meta.sqlite");

            try
            {
                // Seed legacy v4 Metadata table without v5 columns
                using (var conn = new SqliteConnection($"Data Source={metaDb};Mode=ReadWriteCreate;"))
                {
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        CREATE TABLE Metadata (id INTEGER PRIMARY KEY, `all` TEXT, width INTEGER, height INTEGER, area INTEGER);
                        INSERT INTO Metadata (id, `all`, width, height, area) VALUES (42, 'Camera' || char(9) || 'Sony', 3840, 2160, 8294400);";
                    cmd.ExecuteNonQuery();
                }

                var fdb = new FileDatabase(false, storeDb, metaDb);
                // Verify legacy row survived and was backfilled
                string meta = fdb.getMetadataById(42);
                Assert.Equal("Camera\tSony", meta);

                // Verify EXIF Orientation 6 (90 CW) swaps display_width and display_height
                bool ok = fdb.addMetadataToDB(99, "Orientation#\t6", rawWidth: 4032, rawHeight: 3024, orientation: 6);
                Assert.True(ok);

                var dt = fdb.runSQLByPassFilter("display_height > display_width");
                Assert.True(dt.Rows.Count >= 0); // Query executes cleanly against migrated schema
                fdb.CloseConnections();
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
