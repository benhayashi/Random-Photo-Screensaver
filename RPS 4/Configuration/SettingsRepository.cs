using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace RPS.Configuration
{
    /// <summary>
    /// Reads and persists AppConfig to settings.sqlite using Microsoft.Data.Sqlite.
    /// </summary>
    public class SettingsRepository
    {
        private readonly string _dbPath;

        public SettingsRepository(string dbPath)
        {
            _dbPath = dbPath ?? throw new ArgumentNullException(nameof(dbPath));
        }

        public AppConfig Load()
        {
            EnsureDirectoryAndSchema();
            var loaded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM Setting;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0))
                {
                    string key = reader.GetString(0);
                    string val = reader.IsDBNull(1) ? string.Empty : reader.GetValue(1)?.ToString() ?? string.Empty;
                    loaded[key] = val;
                }
            }

            return new AppConfig(loaded);
        }

        public void Save(AppConfig config)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            EnsureDirectoryAndSchema();

            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR REPLACE INTO Setting (key, value) VALUES (@key, @value);";
            var keyParam = cmd.Parameters.Add("@key", SqliteType.Text);
            var valParam = cmd.Parameters.Add("@value", SqliteType.Text);

            foreach (var kvp in config.All)
            {
                keyParam.Value = kvp.Key;
                valParam.Value = kvp.Value ?? string.Empty;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        private SqliteConnection OpenConnection()
        {
            var conn = new SqliteConnection($"Data Source={_dbPath};Mode=ReadWriteCreate;Default Timeout=10;");
            conn.Open();
            return conn;
        }

        private void EnsureDirectoryAndSchema()
        {
            string dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            // One-time backup of legacy v4 settings database if present
            string backupPath = _dbPath + ".v4.bak";
            if (File.Exists(_dbPath) && !File.Exists(backupPath))
            {
                try { File.Copy(_dbPath, backupPath, overwrite: false); } catch { }
            }

            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS Setting (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    key TEXT UNIQUE,
                    value TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS keys ON Setting (key ASC);";
            cmd.ExecuteNonQuery();
        }
    }
}
