using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace RPS.Database
{
    /// <summary>
    /// Non-destructive SQLite schema creation and migration for store.sqlite and meta.sqlite.
    /// Preserves existing RPS 4 data while adding v5 orientation, display dimension, and HDR columns.
    /// </summary>
    public static class DatabaseMigrations
    {
        public static void BackupLegacyOnce(string dbPath)
        {
            if (string.IsNullOrEmpty(dbPath) || !File.Exists(dbPath)) return;
            string backupPath = dbPath + ".v4.bak";
            if (!File.Exists(backupPath))
            {
                try { File.Copy(dbPath, backupPath, overwrite: false); } catch { }
            }
        }

        public static void EnsureFileNodesSchema(SqliteConnection conn)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS FileNodes (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    path TEXT UNIQUE,
                    parentpath TEXT,
                    filename TEXT,
                    created DATETIME,
                    modified DATETIME,
                    size INTEGER,
                    metainfoindexed INTEGER DEFAULT 0
                );
                CREATE UNIQUE INDEX IF NOT EXISTS FileNodes_Path ON FileNodes(path);
                CREATE INDEX IF NOT EXISTS FileNodes_Path_NoCase ON FileNodes(path COLLATE NOCASE);
                CREATE INDEX IF NOT EXISTS FileNodes_MetaIndexed ON FileNodes(metainfoindexed);
                CREATE INDEX IF NOT EXISTS FileNodes_Parentpath ON FileNodes(parentpath);
                CREATE INDEX IF NOT EXISTS FileNodes_Filename ON FileNodes(filename);
                CREATE INDEX IF NOT EXISTS FileNodes_Size ON FileNodes(size);
                CREATE INDEX IF NOT EXISTS FileNodes_Created ON FileNodes(created);
                CREATE INDEX IF NOT EXISTS FileNodes_Modified ON FileNodes(modified);";
            cmd.ExecuteNonQuery();
        }

        public static void EnsureMetadataSchema(SqliteConnection conn)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    CREATE TABLE IF NOT EXISTS Metadata (
                        id INTEGER NOT NULL PRIMARY KEY,
                        `all` TEXT,
                        width INTEGER DEFAULT 0,
                        height INTEGER DEFAULT 0,
                        area INTEGER DEFAULT 0,
                        orientation INTEGER DEFAULT 1,
                        display_width INTEGER DEFAULT 0,
                        display_height INTEGER DEFAULT 0,
                        aspect_ratio REAL DEFAULT 0,
                        media_type TEXT DEFAULT 'image',
                        is_hdr INTEGER DEFAULT 0,
                        duration_sec REAL DEFAULT 0
                    );";
                cmd.ExecuteNonQuery();
            }

            var existingColumns = GetColumnNames(conn, "Metadata");
            var additions = new (string Name, string Definition)[]
            {
                ("orientation", "INTEGER DEFAULT 1"),
                ("display_width", "INTEGER DEFAULT 0"),
                ("display_height", "INTEGER DEFAULT 0"),
                ("aspect_ratio", "REAL DEFAULT 0"),
                ("media_type", "TEXT DEFAULT 'image'"),
                ("is_hdr", "INTEGER DEFAULT 0"),
                ("duration_sec", "REAL DEFAULT 0")
            };

            foreach (var (name, def) in additions)
            {
                if (!existingColumns.Contains(name))
                {
                    using var alter = conn.CreateCommand();
                    alter.CommandText = $"ALTER TABLE Metadata ADD COLUMN `{name}` {def};";
                    alter.ExecuteNonQuery();
                }
            }

            // Backfill display dimensions for legacy RPS 4 rows where width/height exist but display_width is 0
            using (var backfill = conn.CreateCommand())
            {
                backfill.CommandText = @"
                    UPDATE Metadata
                    SET display_width = COALESCE(width, 0),
                        display_height = COALESCE(height, 0),
                        aspect_ratio = CASE WHEN COALESCE(height, 0) > 0 THEN CAST(width AS REAL) / height ELSE 0 END
                    WHERE COALESCE(display_width, 0) = 0 AND COALESCE(width, 0) > 0 AND COALESCE(height, 0) > 0;";
                backfill.ExecuteNonQuery();
            }

            using (var idx = conn.CreateCommand())
            {
                idx.CommandText = @"
                    CREATE INDEX IF NOT EXISTS Metadata_AspectRatio ON Metadata(aspect_ratio);
                    CREATE INDEX IF NOT EXISTS Metadata_DisplayDims ON Metadata(display_width, display_height);";
                idx.ExecuteNonQuery();
            }
        }

        private static HashSet<string> GetColumnNames(SqliteConnection conn, string tableName)
        {
            var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info(`{tableName}`);";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(1))
                {
                    cols.Add(reader.GetString(1));
                }
            }
            return cols;
        }
    }
}
