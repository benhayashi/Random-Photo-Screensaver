using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using Microsoft.Data.Sqlite;
using RPS.Database;

namespace RPS
{
    public class SortOrder
    {
        public enum Direction { ASC, DESC };
        public Direction direction;

        public SortOrder(Direction direction)
        {
            this.direction = direction;
        }

        public SortOrder(string direction)
        {
            if (string.Equals(direction, "DESC", StringComparison.OrdinalIgnoreCase))
                this.direction = Direction.DESC;
            else
                this.direction = Direction.ASC;
        }

        public bool isASC() => direction == Direction.ASC;
        public bool isDESC() => direction == Direction.DESC;
        public void setASC() => direction = Direction.ASC;
        public void setDESC() => direction = Direction.DESC;

        public SortOrder toggle()
        {
            return direction == Direction.ASC ? new SortOrder(Direction.DESC) : new SortOrder(Direction.ASC);
        }

        public override string ToString() => direction == Direction.DESC ? "DESC" : "ASC";
    }

    public class DBConnector
    {
        public const int DatabaseIsLocked = 5;

        private readonly string _filename;
        private readonly DBTableDefinition _tableDefinition;
        public SqliteConnection connection;
        private readonly bool _keepInMemory;

        public DBConnector(string filename, DBTableDefinition tableDefinition)
            : this(filename, tableDefinition, true) { }

        public DBConnector(string filename, DBTableDefinition tableDefinition, bool keepInMemory)
        {
            _filename = filename;
            _tableDefinition = tableDefinition;
            _keepInMemory = keepInMemory;

            if (_keepInMemory)
            {
                connection = new SqliteConnection("Data Source=:memory:;Default Timeout=10;");
                connection.Open();
                loadDBFromFile();
            }
            else
            {
                connection = openCreateFileDB(filename);
            }
        }

        protected SqliteConnection openCreateFileDB(string filename = null)
        {
            filename ??= _filename;
            string dir = Path.GetDirectoryName(filename);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            DatabaseMigrations.BackupLegacyOnce(filename);

            var filePersists = new SqliteConnection($"Data Source={filename};Mode=ReadWriteCreate;Default Timeout=10;");
            filePersists.Open();

            using (var wal = filePersists.CreateCommand())
            {
                wal.CommandText = "PRAGMA journal_mode=WAL;";
                try { wal.ExecuteNonQuery(); } catch { }
            }

            if (string.Equals(_tableDefinition.tablename, "FileNodes", StringComparison.OrdinalIgnoreCase))
            {
                DatabaseMigrations.EnsureFileNodesSchema(filePersists);
            }
            else if (string.Equals(_tableDefinition.tablename, "Metadata", StringComparison.OrdinalIgnoreCase))
            {
                DatabaseMigrations.EnsureMetadataSchema(filePersists);
            }
            else
            {
                using var cmd = filePersists.CreateCommand();
                cmd.CommandText = $"CREATE TABLE IF NOT EXISTS `{_tableDefinition.tablename}` ({_tableDefinition.SQLColumnDefs()});";
                cmd.ExecuteNonQuery();
            }

            return filePersists;
        }

        protected void loadDBFromFile()
        {
            if (_keepInMemory)
            {
                using var filePersists = openCreateFileDB(_filename);
                filePersists.BackupDatabase(connection);
            }
        }

        public void saveDBToFile()
        {
            if (_keepInMemory)
            {
                using var filePersists = openCreateFileDB(_filename);
                connection.BackupDatabase(filePersists);
            }
        }

        public SqliteDataReader ExecuteReader(string query)
        {
            using var sqlCommand = new SqliteCommand(query, connection);
            return sqlCommand.ExecuteReader();
        }

        public SqliteCommand ExecuteNonQuery(string query)
        {
            var sqlCommand = new SqliteCommand(query, connection);
            sqlCommand.ExecuteNonQuery();
            return sqlCommand;
        }

        public void Close()
        {
            connection?.Close();
            connection?.Dispose();
        }

        public static DataRow executeReaderFirstDataRow(SqliteCommand command)
        {
            try
            {
                using var reader = command.ExecuteReader();
                var dt = new DataTable();
                dt.Load(reader);
                if (dt.Rows.Count >= 1)
                    return dt.Rows[0];
            }
            catch (Exception e)
            {
                Debug.WriteLine("executeReaderFirstDataRow Error: " + e.Message);
            }
            return null;
        }
    }
}
