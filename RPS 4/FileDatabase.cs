using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using Microsoft.Data.Sqlite;
using RPS.Configuration;
using RPS.Database;

namespace RPS
{
    public readonly struct MediaIndexSnapshot
    {
        public int TotalCount { get; init; }
        public int FilterCount { get; init; }
        public int PendingMetadataCount { get; init; }
        public bool IsIndexing { get; init; }
    }

    public class FileDatabase
    {
        private readonly DBConnector dbConnector;
        private readonly DBConnector metaDataDbConnector;
        private SqliteTransaction metaDataTransaction;
        private int filterOutOfDate = 0;
        private bool useFilter = false;
        public bool readOnly = false;
        private string filterSQL = null;
        private readonly object _dbLock = new object();

        public FileDatabase(bool readOnly)
            : this(
                readOnly,
                Constants.selectProgramAppDataFolder(Constants.DbFileName),
                Constants.selectProgramAppDataFolder(Constants.MetadataFileName))
        {
        }

        public FileDatabase(bool readOnly, string dbPath, string metadataDbPath)
        {
            this.readOnly = readOnly;
            this.dbConnector = new DBConnector(dbPath, Constants.FileNodesDefinition);
            this.metaDataDbConnector = new DBConnector(metadataDbPath, Constants.MetadataDefinition, false);

            using var cmd = dbConnector.connection.CreateCommand();
            cmd.CommandText = "ATTACH DATABASE @mdbPath AS mdb;";
            cmd.Parameters.AddWithValue("@mdbPath", metadataDbPath);
            cmd.ExecuteNonQuery();
        }

        public static MediaIndexSnapshot QueryDiskIndexSnapshot(
            AppConfig config,
            int monitorWidth = 1920,
            int monitorHeight = 1080,
            string storeDbPath = null,
            string metaDbPath = null,
            bool throwOnInvalidFilterSql = false)
        {
            storeDbPath ??= Constants.selectProgramAppDataFolder(Constants.DbFileName);
            metaDbPath ??= Constants.selectProgramAppDataFolder(Constants.MetadataFileName);

            if (string.IsNullOrWhiteSpace(storeDbPath) || !File.Exists(storeDbPath))
            {
                return default;
            }

            try
            {
                using var conn = new SqliteConnection($"Data Source={storeDbPath};Mode=ReadWrite;Pooling=False;Default Timeout=5;");
                conn.Open();

                using var checkCmd = conn.CreateCommand();
                checkCmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='FileNodes' LIMIT 1;";
                if (checkCmd.ExecuteScalar() == null)
                {
                    return default;
                }

                int total = 0;
                int pending = 0;
                using (var countCmd = conn.CreateCommand())
                {
                    countCmd.CommandText = "SELECT COUNT(id), COALESCE(SUM(CASE WHEN metainfoindexed = 0 THEN 1 ELSE 0 END), 0) FROM `FileNodes`;";
                    using var r = countCmd.ExecuteReader();
                    if (r.Read())
                    {
                        total = r.IsDBNull(0) ? 0 : r.GetInt32(0);
                        pending = r.IsDBNull(1) ? 0 : r.GetInt32(1);
                    }
                }

                int filtered = total;
                if (config != null)
                {
                    string combined = FilterSqlBuilder.BuildEffectiveFilter(config, monitorWidth, monitorHeight);

                    if (!string.IsNullOrWhiteSpace(combined))
                    {
                        string normalizedSql = combined.Replace("\\t", "\t").Replace("\\n", "\n");
                        if (!string.IsNullOrWhiteSpace(metaDbPath) && File.Exists(metaDbPath))
                        {
                            using (var attach = conn.CreateCommand())
                            {
                                attach.CommandText = "ATTACH DATABASE @mdbPath AS mdb;";
                                attach.Parameters.AddWithValue("@mdbPath", metaDbPath);
                                attach.ExecuteNonQuery();
                            }

                            using var filterCmd = conn.CreateCommand();
                            filterCmd.CommandText = $"SELECT COUNT(`FileNodes`.id) FROM `FileNodes` LEFT JOIN mdb.Metadata USING (id) WHERE {normalizedSql};";
                            object val = filterCmd.ExecuteScalar();
                            filtered = val != null && val != DBNull.Value ? Convert.ToInt32(val) : 0;
                        }
                        else if (throwOnInvalidFilterSql)
                        {
                            // Validate custom SQL syntax against an in-memory Metadata table stub even before meta.sqlite exists
                            using var tempMeta = conn.CreateCommand();
                            tempMeta.CommandText = $"CREATE TEMP TABLE TempMeta ({Constants.MetadataDefinition.SQLColumnDefs()}); SELECT COUNT(`FileNodes`.id) FROM `FileNodes` LEFT JOIN TempMeta USING (id) WHERE {normalizedSql};";
                            tempMeta.ExecuteScalar();
                            filtered = 0;
                        }
                        else
                        {
                            filtered = 0;
                        }
                    }
                }

                return new MediaIndexSnapshot
                {
                    TotalCount = total,
                    FilterCount = filtered,
                    PendingMetadataCount = pending,
                    IsIndexing = false
                };
            }
            catch
            {
                if (throwOnInvalidFilterSql) throw;
                return default;
            }
        }

        public bool TryStoreAndClose(int timeoutMs = 250)
        {
            if (!System.Threading.Monitor.TryEnter(_dbLock, timeoutMs))
                return false;

            try
            {
                if (!readOnly)
                {
                    dbConnector.saveDBToFile();
                }
                toggleMetadataTransaction(true);
                dbConnector.Close();
                metaDataDbConnector.Close();
                return true;
            }
            finally
            {
                System.Threading.Monitor.Exit(_dbLock);
            }
        }

        public void CloseConnections()
        {
            lock (_dbLock)
            {
                toggleMetadataTransaction(true);
                dbConnector.Close();
                metaDataDbConnector.Close();
            }
        }

        public void setFilterSQL(string sql)
        {
            lock (_dbLock)
            {
                filterSQL = string.IsNullOrWhiteSpace(sql) ? null : sql.Replace("\\t", "\t").Replace("\\n", "\n");
                useFilter = !string.IsNullOrWhiteSpace(filterSQL);
                filterReady(true);
            }
        }

        public void resetFilter()
        {
            lock (_dbLock)
            {
                filterReady(true);
            }
        }

        public void resetIfChangedFilter()
        {
            lock (_dbLock)
            {
                if (filterOutOfDate > 0) filterReady(true);
            }
        }

        public void clearFilter()
        {
            lock (_dbLock)
            {
                filterSQL = null;
                useFilter = false;
            }
        }

        public string filterReady() => filterReady(false);

        private const string FilterProjectionColumns =
            "`FileNodes`.*, " +
            "`Metadata`.width, `Metadata`.height, `Metadata`.area, `Metadata`.orientation, " +
            "`Metadata`.display_width, `Metadata`.display_height, `Metadata`.aspect_ratio, " +
            "`Metadata`.media_type, `Metadata`.is_hdr, `Metadata`.duration_sec";

        public string filterReady(bool force)
        {
            if (!useFilter) return "FileNodes";
            if (useFilter && (filterOutOfDate >= Constants.reloadFilters || force))
            {
                using (var drop = dbConnector.connection.CreateCommand())
                {
                    drop.CommandText = "DROP TABLE IF EXISTS temp.Filter;";
                    drop.ExecuteNonQuery();
                }

                using (var create = dbConnector.connection.CreateCommand())
                {
                    create.CommandText = string.IsNullOrWhiteSpace(filterSQL)
                        ? $"CREATE TEMP TABLE Filter AS SELECT {FilterProjectionColumns} FROM `FileNodes` LEFT JOIN mdb.Metadata AS `Metadata` USING (id); CREATE INDEX IF NOT EXISTS temp.Filter_Id ON Filter(id);"
                        : $"CREATE TEMP TABLE Filter AS SELECT {FilterProjectionColumns} FROM `FileNodes` LEFT JOIN mdb.Metadata AS `Metadata` USING (id) WHERE {filterSQL}; CREATE INDEX IF NOT EXISTS temp.Filter_Id ON Filter(id);";
                    create.ExecuteNonQuery();
                }

                filterOutOfDate = 0;
            }
            return "Filter";
        }

        public DataTable runSQLByPassFilter(string subQuery)
        {
            lock (_dbLock)
            {
                using var cmd = dbConnector.connection.CreateCommand();
                cmd.CommandText = string.IsNullOrWhiteSpace(subQuery)
                    ? "SELECT * FROM `FileNodes` LEFT JOIN mdb.Metadata USING (id);"
                    : $"SELECT * FROM `FileNodes` LEFT JOIN mdb.Metadata USING (id) WHERE {subQuery};";
                using var reader = cmd.ExecuteReader();
                var dt = new DataTable();
                dt.Load(reader);
                return dt;
            }
        }

        public void addFileToDB(FileInfo fi)
        {
            if (readOnly || fi == null) return;

            lock (_dbLock)
            {
                using var selectCmd = dbConnector.connection.CreateCommand();
                selectCmd.CommandText = "SELECT id, created, modified, size FROM `FileNodes` WHERE path = @path COLLATE NOCASE LIMIT 1;";
                selectCmd.Parameters.AddWithValue("@path", fi.FullName);

                using var reader = selectCmd.ExecuteReader();
                var dt = new DataTable();
                dt.Load(reader);

                if (dt.Rows.Count > 0)
                {
                    DateTime existingCreated = Convert.ToDateTime(dt.Rows[0]["created"]);
                    DateTime existingModified = Convert.ToDateTime(dt.Rows[0]["modified"]);
                    long existingSize = Convert.ToInt64(dt.Rows[0]["size"]);

                    if (existingCreated != fi.CreationTime ||
                        existingModified != fi.LastWriteTime ||
                        existingSize != fi.Length)
                    {
                        using var updateCmd = dbConnector.connection.CreateCommand();
                        updateCmd.CommandText = "UPDATE `FileNodes` SET `created` = @created, `filename` = @filename, `modified` = @modified, `size` = @size, `metainfoindexed` = 0 WHERE `id` = @id;";
                        updateCmd.Parameters.AddWithValue("@id", Convert.ToInt64(dt.Rows[0]["id"]));
                        updateCmd.Parameters.AddWithValue("@created", fi.CreationTime);
                        updateCmd.Parameters.AddWithValue("@modified", fi.LastWriteTime);
                        updateCmd.Parameters.AddWithValue("@filename", fi.Name);
                        updateCmd.Parameters.AddWithValue("@size", fi.Length);
                        updateCmd.ExecuteNonQuery();
                        filterOutOfDate++;
                    }
                }
                else
                {
                    using var insertCmd = dbConnector.connection.CreateCommand();
                    insertCmd.CommandText = @"
                        INSERT INTO FileNodes (`path`, `parentpath`, `filename`, `created`, `modified`, `size`)
                        VALUES (@path, @parentpath, @filename, @created, @modified, @size);";
                    insertCmd.Parameters.AddWithValue("@path", fi.FullName);
                    insertCmd.Parameters.AddWithValue("@parentpath", Utils.addTrailingSlash(fi.DirectoryName ?? string.Empty));
                    insertCmd.Parameters.AddWithValue("@filename", fi.Name);
                    insertCmd.Parameters.AddWithValue("@created", fi.CreationTime);
                    insertCmd.Parameters.AddWithValue("@modified", fi.LastWriteTime);
                    insertCmd.Parameters.AddWithValue("@size", fi.Length);
                    insertCmd.ExecuteNonQuery();
                    filterOutOfDate++;
                }
            }
        }

        private static string SanitizeOrderColumn(string col)
        {
            return col?.ToLowerInvariant() switch
            {
                "path" => "path",
                "filename" => "filename",
                "created" => "created",
                "modified" => "modified",
                "size" => "size",
                _ => "created"
            };
        }

        public DataRow getFirstImage(string orderBy, SortOrder direction) => getFirstImage(orderBy, direction, 0);

        public DataRow getFirstImage(string orderBy, SortOrder direction, long offset)
        {
            lock (_dbLock)
            {
                string tableName = filterReady();
                string safeCol = SanitizeOrderColumn(orderBy);
                direction ??= new SortOrder(SortOrder.Direction.ASC);

                using var cmd = dbConnector.connection.CreateCommand();
                cmd.CommandText = $"SELECT * FROM `{tableName}` ORDER BY {safeCol} {direction}, id {direction} LIMIT 1 OFFSET @offset;";
                cmd.Parameters.AddWithValue("@offset", Math.Abs(offset));
                return DBConnector.executeReaderFirstDataRow(cmd);
            }
        }

        public DataRow getImageById(long id, long offset) => getImageById(id, offset, null, null);

        public DataRow getImageById(long id, long offset, string sortByColumn, SortOrder sortByDirection)
        {
            lock (_dbLock)
            {
                string tableName = filterReady();
                if (offset == 0)
                {
                    using var cmd = dbConnector.connection.CreateCommand();
                    cmd.CommandText = $"SELECT * FROM `{tableName}` WHERE id = @id LIMIT 1;";
                    cmd.Parameters.AddWithValue("@id", id);
                    var dr = DBConnector.executeReaderFirstDataRow(cmd);
                    return dr ?? getFirstImage(sortByColumn, sortByDirection);
                }

                string safeCol = SanitizeOrderColumn(sortByColumn ?? "path");
                sortByDirection ??= new SortOrder(SortOrder.Direction.ASC);
                if (sortByDirection.isDESC()) offset *= -1;

                string than = offset < 0 ? "<" : ">";
                var dir = offset < 0 ? new SortOrder(SortOrder.Direction.DESC) : new SortOrder(SortOrder.Direction.ASC);

                string sqlValue = $"(SELECT {safeCol} FROM `{tableName}` WHERE `{tableName}`.id = @id)";
                string sql = $"FROM `{tableName}` WHERE ({safeCol} {than} {sqlValue}) OR ({safeCol} = {sqlValue} AND id {than} @id) ORDER BY {safeCol} {dir}, id {dir}";

                using (var cmd = dbConnector.connection.CreateCommand())
                {
                    cmd.CommandText = $"SELECT * {sql} LIMIT 1 OFFSET @offset;";
                    cmd.Parameters.AddWithValue("@id", id);
                    cmd.Parameters.AddWithValue("@offset", Math.Abs(offset) - 1);
                    var dr = DBConnector.executeReaderFirstDataRow(cmd);
                    if (dr != null) return dr;
                }

                using (var countCmd = dbConnector.connection.CreateCommand())
                {
                    countCmd.CommandText = $"SELECT COUNT(`{tableName}`.id) {sql};";
                    countCmd.Parameters.AddWithValue("@id", id);
                    var countRow = DBConnector.executeReaderFirstDataRow(countCmd);
                    if (countRow != null)
                    {
                        long count = Convert.ToInt64(countRow[0]);
                        if (offset < 0) offset += count + 1;
                        else offset -= count + 1;

                        int total = nrImagesFilter();
                        if (total > 0) offset %= total;
                        return getFirstImage(safeCol, dir, offset);
                    }
                }
                return null;
            }
        }

        public DataRow getRandomImage(long offset)
        {
            lock (_dbLock)
            {
                string tableName = filterReady();
                int count = nrImagesFilter();
                if (count <= 0) return null;

                int skip = Random.Shared.Next(count);
                using var cmd = dbConnector.connection.CreateCommand();
                cmd.CommandText = $"SELECT id FROM `{tableName}` LIMIT 1 OFFSET @skip;";
                cmd.Parameters.AddWithValue("@skip", skip);
                var dr = DBConnector.executeReaderFirstDataRow(cmd);
                if (dr == null) return null;
                return getImageById(Convert.ToInt64(dr["id"]), offset);
            }
        }

        public long getIdFromPath(string path)
        {
            lock (_dbLock)
            {
                using var cmd = dbConnector.connection.CreateCommand();
                cmd.CommandText = "SELECT id FROM `FileNodes` WHERE path = @path LIMIT 1;";
                cmd.Parameters.AddWithValue("@path", path);
                var dr = DBConnector.executeReaderFirstDataRow(cmd);
                return dr == null ? 0 : Convert.ToInt64(dr["id"]);
            }
        }

        public int deleteFromDB(string path)
        {
            long id = getIdFromPath(path);
            return id == 0 ? -1 : deleteFromDB(id);
        }

        public int deleteFromDB(long id)
        {
            if (readOnly) return -1;
            lock (_dbLock)
            {
                int r = 0;
                using (var cmd = dbConnector.connection.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM `FileNodes` WHERE id = @id;";
                    cmd.Parameters.AddWithValue("@id", id);
                    r += cmd.ExecuteNonQuery();
                }
                using (var cmd = metaDataDbConnector.connection.CreateCommand())
                {
                    cmd.Transaction = metaDataTransaction;
                    cmd.CommandText = "DELETE FROM `Metadata` WHERE id = @id;";
                    cmd.Parameters.AddWithValue("@id", id);
                    try { r += cmd.ExecuteNonQuery(); } catch { }
                }
                return r;
            }
        }

        public int purgeMediaDatabase()
        {
            if (readOnly) return -1;
            lock (_dbLock)
            {
                try
                {
                    using (var cmd = dbConnector.connection.CreateCommand())
                    {
                        cmd.CommandText = "DELETE FROM `FileNodes`; VACUUM;";
                        cmd.ExecuteNonQuery();
                    }
                    using (var cmd = metaDataDbConnector.connection.CreateCommand())
                    {
                        cmd.CommandText = "DELETE FROM `Metadata`; VACUUM;";
                        cmd.ExecuteNonQuery();
                    }
                }
                catch (Exception e)
                {
                    Debug.WriteLine("Failed to empty media database: " + e.Message);
                }
                return 0;
            }
        }

        public int purgeMetadata()
        {
            if (readOnly) return -1;
            lock (_dbLock)
            {
                int r = 0;
                try
                {
                    using var cmd = dbConnector.connection.CreateCommand();
                    cmd.CommandText = "SELECT mdb.Metadata.id FROM mdb.Metadata LEFT JOIN `FileNodes` ON mdb.Metadata.id = `FileNodes`.id WHERE `FileNodes`.id IS NULL;";
                    using var reader = cmd.ExecuteReader();
                    var ids = new List<long>();
                    while (reader.Read())
                    {
                        if (!reader.IsDBNull(0)) ids.Add(reader.GetInt64(0));
                    }

                    foreach (long id in ids)
                    {
                        using var del = metaDataDbConnector.connection.CreateCommand();
                        del.Transaction = metaDataTransaction;
                        del.CommandText = "DELETE FROM `Metadata` WHERE id = @id;";
                        del.Parameters.AddWithValue("@id", id);
                        r += del.ExecuteNonQuery();
                        if (r % 200 == 0) toggleMetadataTransaction();
                    }
                    toggleMetadataTransaction();
                }
                catch (Exception e)
                {
                    Debug.WriteLine("purgeMetadata: " + e.Message);
                }
                return r;
            }
        }

        public int purgeNotMatchingParentFolders(ConcurrentQueue<string> folders, bool exactMatchFolders, List<string> excludedSubfolders)
        {
            if (readOnly) return -1;
            lock (_dbLock)
            {
                using var cmd = dbConnector.connection.CreateCommand();
                var folderClauses = new List<string>();
                int idx = 0;
                foreach (string folder in folders)
                {
                    string normalized = Utils.addTrailingSlash(folder);
                    string pName = $"@folder{idx++}";
                    if (exactMatchFolders)
                    {
                        folderClauses.Add($"parentpath != {pName}");
                        cmd.Parameters.AddWithValue(pName, normalized);
                    }
                    else
                    {
                        folderClauses.Add($"NOT (parentpath LIKE {pName} ESCAPE '\\')");
                        cmd.Parameters.AddWithValue(pName, EscapeLike(normalized) + "%");
                    }
                }

                var conditions = new List<string>();
                if (folderClauses.Count > 0)
                    conditions.Add("(" + string.Join(" AND ", folderClauses) + ")");

                if (excludedSubfolders != null && excludedSubfolders.Count > 0)
                {
                    var exclClauses = new List<string>();
                    foreach (string excl in excludedSubfolders)
                    {
                        if (string.IsNullOrWhiteSpace(excl)) continue;
                        string pName = $"@excl{idx++}";
                        exclClauses.Add($"parentpath LIKE {pName} ESCAPE '\\'");
                        cmd.Parameters.AddWithValue(pName, "%\\" + EscapeLike(excl.Trim()) + "\\%");
                    }
                    if (exclClauses.Count > 0)
                        conditions.Add("(" + string.Join(" OR ", exclClauses) + ")");
                }

                if (conditions.Count == 0) return 0;

                cmd.CommandText = $"DELETE FROM `FileNodes` WHERE {string.Join(" OR ", conditions)};";
                try
                {
                    return cmd.ExecuteNonQuery();
                }
                catch
                {
                    return -1;
                }
            }
        }

        public int purgeMatchingParentPaths(string fullpath)
        {
            if (readOnly || string.IsNullOrEmpty(fullpath)) return -1;
            lock (_dbLock)
            {
                using var cmd = dbConnector.connection.CreateCommand();
                cmd.CommandText = "DELETE FROM `FileNodes` WHERE parentpath LIKE @prefix ESCAPE '\\';";
                cmd.Parameters.AddWithValue("@prefix", EscapeLike(fullpath) + "%");
                try { return cmd.ExecuteNonQuery(); } catch { return -1; }
            }
        }

        private static string EscapeLike(string value)
        {
            return (value ?? string.Empty)
                .Replace("\\", "\\\\")
                .Replace("%", "\\%")
                .Replace("_", "\\_");
        }

        public bool TryStorePersistant(int timeoutMs = 25)
        {
            if (readOnly) return true;
            if (!System.Threading.Monitor.TryEnter(_dbLock, timeoutMs))
                return false;

            try
            {
                dbConnector.saveDBToFile();
                return true;
            }
            finally
            {
                System.Threading.Monitor.Exit(_dbLock);
            }
        }

        public void storePersistant()
        {
            if (readOnly) return;
            lock (_dbLock)
            {
                dbConnector.saveDBToFile();
            }
        }

        public string getMetadataById(long id)
        {
            lock (_dbLock)
            {
                using var cmd = metaDataDbConnector.connection.CreateCommand();
                cmd.Transaction = metaDataTransaction;
                cmd.CommandText = "SELECT `all` FROM `Metadata` WHERE id = @id LIMIT 1;";
                cmd.Parameters.AddWithValue("@id", id);
                var dr = DBConnector.executeReaderFirstDataRow(cmd);
                return dr != null && dr.Table.Columns.Contains("all") ? Convert.ToString(dr["all"]) : null;
            }
        }

        public int nrImagesInDB()
        {
            lock (_dbLock)
            {
                using var cmd = dbConnector.connection.CreateCommand();
                cmd.CommandText = "SELECT COUNT(id) FROM `FileNodes`;";
                var dr = DBConnector.executeReaderFirstDataRow(cmd);
                return dr != null ? Convert.ToInt32(dr[0]) : -1;
            }
        }

        public int nrImagesFilter()
        {
            lock (_dbLock)
            {
                string tableName = filterReady();
                using var cmd = dbConnector.connection.CreateCommand();
                cmd.CommandText = $"SELECT COUNT(id) FROM `{tableName}`;";
                var dr = DBConnector.executeReaderFirstDataRow(cmd);
                return dr != null ? Convert.ToInt32(dr[0]) : -1;
            }
        }

        public int nrMetadataImagesToProcess()
        {
            lock (_dbLock)
            {
                using var cmd = dbConnector.connection.CreateCommand();
                cmd.CommandText = "SELECT COUNT(id) FROM `FileNodes` WHERE metainfoindexed = 0;";
                var dr = DBConnector.executeReaderFirstDataRow(cmd);
                return dr != null ? Convert.ToInt32(dr[0]) : -1;
            }
        }

        public DataRow nextMetadataLessImage()
        {
            lock (_dbLock)
            {
                using var cmd = dbConnector.connection.CreateCommand();
                cmd.CommandText = "SELECT * FROM `FileNodes` WHERE metainfoindexed = 0 LIMIT 1;";
                return DBConnector.executeReaderFirstDataRow(cmd);
            }
        }

        public void toggleMetadataTransaction() => toggleMetadataTransaction(false);

        public void toggleMetadataTransaction(bool closeOnly)
        {
            lock (_dbLock)
            {
                try
                {
                    if (!readOnly && metaDataTransaction != null)
                    {
                        metaDataTransaction.Commit();
                        metaDataTransaction.Dispose();
                        metaDataTransaction = null;
                    }
                    if (!closeOnly && !readOnly)
                    {
                        metaDataTransaction = metaDataDbConnector.connection.BeginTransaction();
                    }
                }
                catch (SqliteException se) when (se.SqliteErrorCode == DBConnector.DatabaseIsLocked)
                {
                    readOnly = true;
                }
            }
        }

        public bool updateFileNodesPath(long id, string path)
        {
            if (readOnly) return false;
            lock (_dbLock)
            {
                try
                {
                    using var cmd = dbConnector.connection.CreateCommand();
                    cmd.CommandText = "UPDATE `FileNodes` SET `path` = @path, `filename` = @filename WHERE id = @id;";
                    cmd.Parameters.AddWithValue("@id", id);
                    cmd.Parameters.AddWithValue("@path", path);
                    cmd.Parameters.AddWithValue("@filename", Path.GetFileName(path));
                    cmd.ExecuteNonQuery();
                    filterOutOfDate += 5;
                    return true;
                }
                catch (SqliteException se) when (se.SqliteErrorCode == DBConnector.DatabaseIsLocked)
                {
                    readOnly = true;
                    return false;
                }
            }
        }

        public bool renameFolderPaths(string oldPath, string newPath)
        {
            if (readOnly) return false;
            lock (_dbLock)
            {
                try
                {
                    using var cmd = dbConnector.connection.CreateCommand();
                    cmd.CommandText = "UPDATE `FileNodes` SET `path` = replace(`path`, @oldPath, @newPath), `parentpath` = replace(`parentpath`, @oldPath, @newPath) WHERE `path` LIKE @searchPath ESCAPE '\\';";
                    cmd.Parameters.AddWithValue("@oldPath", oldPath);
                    cmd.Parameters.AddWithValue("@newPath", newPath);
                    cmd.Parameters.AddWithValue("@searchPath", EscapeLike(oldPath) + "%");
                    cmd.ExecuteNonQuery();
                    filterOutOfDate += 5;
                    return true;
                }
                catch (SqliteException se) when (se.SqliteErrorCode == DBConnector.DatabaseIsLocked)
                {
                    readOnly = true;
                    return false;
                }
            }
        }

        public bool addMetadataToDB(
            long id,
            string metadata,
            int rawWidth = 0,
            int rawHeight = 0,
            int orientation = 1,
            int displayWidth = 0,
            int displayHeight = 0,
            string mediaType = "image",
            bool isHdr = false,
            double durationSec = 0)
        {
            if (readOnly) return false;
            lock (_dbLock)
            {
                try
                {
                    if ((rawWidth == 0 || rawHeight == 0) && !string.IsNullOrWhiteSpace(metadata))
                    {
                        var mt = new MetadataTemplate(metadata);
                        if (mt.metadata.TryGetValue("imagewidth", out var wStr)) int.TryParse(wStr, out rawWidth);
                        if (mt.metadata.TryGetValue("imageheight", out var hStr)) int.TryParse(hStr, out rawHeight);
                        if (mt.metadata.TryGetValue("orientation#", out var oStr)) int.TryParse(oStr, out orientation);
                    }

                    if (displayWidth == 0 || displayHeight == 0)
                    {
                        bool swap = orientation is 5 or 6 or 7 or 8;
                        displayWidth = swap ? rawHeight : rawWidth;
                        displayHeight = swap ? rawWidth : rawHeight;
                    }

                    long area = (long)displayWidth * displayHeight;
                    double aspectRatio = displayHeight > 0 ? (double)displayWidth / displayHeight : 0.0;

                    using (var cmd = metaDataDbConnector.connection.CreateCommand())
                    {
                        cmd.Transaction = metaDataTransaction;
                        cmd.CommandText = @"
                            INSERT OR REPLACE INTO `Metadata`
                            (`id`, `all`, `width`, `height`, `area`, `orientation`, `display_width`, `display_height`, `aspect_ratio`, `media_type`, `is_hdr`, `duration_sec`)
                            VALUES
                            (@id, @metadata, @width, @height, @area, @orientation, @displayWidth, @displayHeight, @aspectRatio, @mediaType, @isHdr, @durationSec);";
                        cmd.Parameters.AddWithValue("@id", id);
                        cmd.Parameters.AddWithValue("@metadata", metadata ?? string.Empty);
                        cmd.Parameters.AddWithValue("@width", rawWidth);
                        cmd.Parameters.AddWithValue("@height", rawHeight);
                        cmd.Parameters.AddWithValue("@area", area);
                        cmd.Parameters.AddWithValue("@orientation", orientation);
                        cmd.Parameters.AddWithValue("@displayWidth", displayWidth);
                        cmd.Parameters.AddWithValue("@displayHeight", displayHeight);
                        cmd.Parameters.AddWithValue("@aspectRatio", aspectRatio);
                        cmd.Parameters.AddWithValue("@mediaType", mediaType ?? "image");
                        cmd.Parameters.AddWithValue("@isHdr", isHdr ? 1 : 0);
                        cmd.Parameters.AddWithValue("@durationSec", durationSec);
                        cmd.ExecuteNonQuery();
                    }

                    using (var cmd = dbConnector.connection.CreateCommand())
                    {
                        cmd.CommandText = "UPDATE `FileNodes` SET `metainfoindexed` = 1 WHERE id = @id;";
                        cmd.Parameters.AddWithValue("@id", id);
                        cmd.ExecuteNonQuery();
                    }

                    filterOutOfDate += 5;
                    return true;
                }
                catch (SqliteException se) when (se.SqliteErrorCode == DBConnector.DatabaseIsLocked)
                {
                    readOnly = true;
                    return false;
                }
                catch (FormatException)
                {
                    return true;
                }
            }
        }
    }
}
