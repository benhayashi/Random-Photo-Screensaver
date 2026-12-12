using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using RPS.Configuration;
using RPS.Database;
using RPS.Media;

namespace RPS
{
    public class FileNodes
    {
        private readonly BackgroundWorker backgroundWorker;
        public readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();

        private bool restartBackgroundWorker = false;
        private bool onExit = false;
        public readonly FileDatabase fileDatabase;

        private readonly AppConfig config;
        private readonly Screensaver screensaver;

        private int nrFolders = 0;
        private int nrFiles = 0;
        private ConcurrentQueue<string> folders = new ConcurrentQueue<string>();

        private bool ignoreHiddenFiles;
        private bool ignoreHiddenFolders;
        private bool excludeSubfolders;
        private List<string> excludedSubfolders = new List<string>();

        private int nrUnprocessedMetadata = -1;
        public long currentSequentialSeedId = -1;
        private bool _initialMediaSignaled = false;
        private int _filesSinceCheckpoint = 0;
        private readonly Stopwatch _checkpointStopwatch = Stopwatch.StartNew();
        private readonly Stopwatch _progressReportStopwatch = Stopwatch.StartNew();

        public bool IsIndexing => backgroundWorker != null && backgroundWorker.IsBusy;
        public int PendingMetadataCount => nrUnprocessedMetadata >= 0 ? nrUnprocessedMetadata : Math.Max(0, fileDatabase.nrMetadataImagesToProcess());

        private object bwSender;
        private DoWorkEventArgs bwEvents;

        public FileNodes(AppConfig config, Screensaver screensaver)
        {
            this.config = config;
            this.screensaver = screensaver;
            this.fileDatabase = new FileDatabase(screensaver.readOnly);

            if (screensaver.action != Screensaver.Actions.Wallpaper)
            {
                resetFoldersQueue();

                backgroundWorker = new BackgroundWorker
                {
                    WorkerReportsProgress = true,
                    WorkerSupportsCancellation = true
                };
                backgroundWorker.DoWork += DoWorkImageFolder;
                backgroundWorker.ProgressChanged += progressChanged;
                backgroundWorker.RunWorkerCompleted += runWorkerCompleted;

                ApplyEffectiveFilter();
                backgroundWorker.RunWorkerAsync();
            }
            else
            {
                ApplyEffectiveFilter();
            }
        }

        public void ApplyEffectiveFilter()
        {
            int monW = Screen.PrimaryScreen?.Bounds.Width ?? 1920;
            int monH = Screen.PrimaryScreen?.Bounds.Height ?? 1080;

            string combined = FilterSqlBuilder.BuildEffectiveFilter(config, monW, monH);

            if (string.IsNullOrWhiteSpace(combined))
                fileDatabase.clearFilter();
            else
                fileDatabase.setFilterSQL(combined);

            showProgress();
        }

        public void resetFoldersQueue()
        {
            nrFiles = 0;
            nrFolders = 0;
            nrUnprocessedMetadata = -1;
            _initialMediaSignaled = false;

            foreach (var w in watchers)
            {
                try { w.Dispose(); } catch { }
            }
            watchers.Clear();

            folders = Utils.stringToConcurrentQueue(config.GetString("folders"));
            purgeNotMatchingParentFolders(folders);
        }

        public void setFilterSQL(string sql)
        {
            config.Set("useFilter", "true");
            config.Set("filter", sql ?? string.Empty);
            ApplyEffectiveFilter();
        }

        public void clearFilter()
        {
            config.Set("useFilter", "false");
            ApplyEffectiveFilter();
        }

        public void resetFilter()
        {
            ApplyEffectiveFilter();
        }

        public bool RefreshFileMetadata(long imageId, string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;

            bool isVideo = config.IsVideoFile(path);
            var meta = MediaMetadataReader.Read(path, isVideo);
            return fileDatabase.addMetadataToDB(
                imageId,
                meta.TabDelimitedMetadata,
                meta.RawWidth,
                meta.RawHeight,
                meta.Orientation,
                meta.DisplayWidth,
                meta.DisplayHeight,
                meta.MediaType,
                meta.IsHdr,
                meta.DurationSeconds);
        }

        public bool addMetadataToDB(long imageId, string meta)
        {
            return fileDatabase.addMetadataToDB(imageId, meta);
        }

        public void CancelBackgroundWorker()
        {
            if (backgroundWorker != null && backgroundWorker.IsBusy)
                backgroundWorker.CancelAsync();
        }

        private bool bwCancelled()
        {
            if (backgroundWorker != null && backgroundWorker.CancellationPending)
            {
                if (bwEvents != null) bwEvents.Cancel = true;
                return true;
            }
            if (_progressReportStopwatch.ElapsedMilliseconds >= 750)
            {
                _progressReportStopwatch.Restart();
                try
                {
                    string snapshot = BuildProgressText();
                    (bwSender as BackgroundWorker)?.ReportProgress(10, snapshot);
                }
                catch { }
            }
            return false;
        }

        public void restartBackgroundWorkerImageFolder()
        {
            if (backgroundWorker == null) return;
            if (backgroundWorker.IsBusy)
            {
                restartBackgroundWorker = true;
                backgroundWorker.CancelAsync();
            }
            else
            {
                restartBackgroundWorker = false;
                resetFoldersQueue();
                backgroundWorker.RunWorkerAsync();
            }
        }

        private void OnFolderCreated(object source, FileSystemEventArgs e)
        {
            folders.Enqueue(e.FullPath);
            showProgress();
        }

        private void OnFolderDeleted(object source, FileSystemEventArgs e)
        {
            fileDatabase.purgeMatchingParentPaths(Utils.addTrailingSlash(e.FullPath));
            showProgress();
        }

        private void OnFolderRenamed(object source, RenamedEventArgs e)
        {
            fileDatabase.renameFolderPaths(Utils.addTrailingSlash(e.OldFullPath), Utils.addTrailingSlash(e.FullPath));
        }

        private void OnFileCreated(object source, FileSystemEventArgs e)
        {
            try
            {
                var fi = new FileInfo(e.FullPath);
                if (fi.Exists) addImage(fi);
            }
            catch { }
            showProgress();
        }

        private void OnFileDeleted(object source, FileSystemEventArgs e)
        {
            deleteFromDB(e.FullPath);
            showProgress();
        }

        private void OnFileRenamed(object source, RenamedEventArgs e)
        {
            updatePath(fileDatabase.getIdFromPath(e.OldFullPath), e.FullPath);
        }

        private void addImage(FileInfo fi)
        {
            try
            {
                if (fi == null || !config.IsAllowedMediaFile(fi.Name)) return;
                if (ignoreHiddenFiles && (fi.Attributes & FileAttributes.Hidden) == FileAttributes.Hidden) return;

                nrFiles++;
                fileDatabase.addFileToDB(fi);

                // If a filter (e.g. Landscape-only) is active and we haven't shown the first image yet,
                // index this file's metadata inline so the slideshow starts immediately without waiting for the full 1TB scan.
                if (!_initialMediaSignaled && IsFilterActive())
                {
                    long id = fileDatabase.getIdFromPath(fi.FullName);
                    if (id > 0)
                    {
                        var meta = MediaMetadataReader.Read(fi.FullName, config.IsVideoFile(fi.FullName));
                        fileDatabase.addMetadataToDB(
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
                        fileDatabase.resetFilter();
                    }
                }

                if (!_initialMediaSignaled && fileDatabase.nrImagesFilter() > 0)
                {
                    _initialMediaSignaled = true;
                    screensaver.ShowFirstImageIfEmpty();
                }

                _filesSinceCheckpoint++;
                if (_filesSinceCheckpoint >= 1000 || (_filesSinceCheckpoint > 0 && _checkpointStopwatch.ElapsedMilliseconds >= 8000))
                {
                    _filesSinceCheckpoint = 0;
                    _checkpointStopwatch.Restart();
                    fileDatabase.TryStorePersistant(timeoutMs: 25);
                }
            }
            catch (Exception e)
            {
                Debug.WriteLine("addImage error: " + e.Message);
            }
        }

        private bool IsFilterActive()
        {
            return config.GetBool("useFilter") ||
                   config.GetBool("idleTvMode") ||
                   !string.Equals(config.GetString("orientationFilter", "all"), "all", StringComparison.OrdinalIgnoreCase);
        }

        private void processFolders()
        {
            ignoreHiddenFiles = config.GetBool("ignoreHiddenFiles", true);
            ignoreHiddenFolders = config.GetBool("ignoreHiddenFolders", true);
            excludedSubfolders = config.GetExcludedSubfoldersList().ToList();
            excludeSubfolders = config.GetBool("excludeAllSubfolders", false);

            while (folders.Count > 0)
            {
                if (bwCancelled()) return;
                if (!folders.TryDequeue(out string folder)) continue;

                if (!Directory.Exists(folder))
                {
                    fileDatabase.purgeMatchingParentPaths(folder);
                    continue;
                }

                nrFolders++;

                if (screensaver.action != Screensaver.Actions.Preview &&
                    screensaver.action != Screensaver.Actions.Config &&
                    config.GetBool("watchFolders", true))
                {
                    try
                    {
                        var fileWatcher = new FileSystemWatcher(folder)
                        {
                            NotifyFilter = NotifyFilters.FileName,
                            IncludeSubdirectories = true,
                            EnableRaisingEvents = true
                        };
                        fileWatcher.Created += OnFileCreated;
                        fileWatcher.Deleted += OnFileDeleted;
                        fileWatcher.Renamed += OnFileRenamed;
                        watchers.Add(fileWatcher);

                        var folderWatcher = new FileSystemWatcher(folder)
                        {
                            NotifyFilter = NotifyFilters.DirectoryName,
                            IncludeSubdirectories = true,
                            EnableRaisingEvents = true
                        };
                        folderWatcher.Created += OnFolderCreated;
                        folderWatcher.Deleted += OnFolderDeleted;
                        folderWatcher.Renamed += OnFolderRenamed;
                        watchers.Add(folderWatcher);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("Watcher init skipped: " + ex.Message);
                    }
                }

                try
                {
                    int i = 0;
                    var dirInfo = new DirectoryInfo(folder);
                    foreach (FileInfo fi in dirInfo.EnumerateFiles())
                    {
                        i++;
                        addImage(fi);
                        if (i % 100 == 0)
                        {
                            System.Threading.Thread.Sleep(1);
                            if (bwCancelled()) return;
                        }
                    }

                    if (!excludeSubfolders)
                    {
                        foreach (DirectoryInfo subDir in dirInfo.EnumerateDirectories())
                        {
                            if (!ignoreHiddenFolders || (subDir.Attributes & FileAttributes.Hidden) != FileAttributes.Hidden)
                            {
                                string leaf = subDir.Name.ToLowerInvariant();
                                if (!excludedSubfolders.Contains(leaf))
                                {
                                    folders.Enqueue(subDir.FullName);
                                }
                            }
                            else
                            {
                                fileDatabase.purgeMatchingParentPaths(subDir.FullName);
                            }
                        }
                    }
                }
                catch (UnauthorizedAccessException) { }
                catch (Exception ex)
                {
                    Debug.WriteLine("processFolders error: " + ex.Message);
                }
            }

            fileDatabase.resetIfChangedFilter();
        }

        private void processMetadata()
        {
            nrUnprocessedMetadata = fileDatabase.nrMetadataImagesToProcess();
            DataRow dr = fileDatabase.nextMetadataLessImage();
            int i = 0;
            while (dr != null)
            {
                if (bwCancelled()) return;
                if (i % 25 == 0) fileDatabase.toggleMetadataTransaction(bwCancelled());

                long id = Convert.ToInt64(dr["id"]);
                string path = Convert.ToString(dr["path"]);
                bool isVideo = config.IsVideoFile(path);

                var meta = MediaMetadataReader.Read(path, isVideo);
                if (bwCancelled()) return;

                fileDatabase.addMetadataToDB(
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

                if (!fileDatabase.readOnly)
                {
                    nrUnprocessedMetadata--;
                    if (i % 10 == 9)
                    {
                        System.Threading.Thread.Sleep(2);
                    }
                    dr = fileDatabase.nextMetadataLessImage();
                    i++;
                }
                else
                {
                    dr = null;
                }
            }

            fileDatabase.toggleMetadataTransaction(true);
            fileDatabase.resetIfChangedFilter();
        }

        public int getNrImagesFilter() => fileDatabase.nrImagesFilter();

        public DataRow getSequentialImage(int offset) => getSequentialImage(currentSequentialSeedId, offset, false);

        public DataRow getSequentialImage(long seedId, int offset, bool readOnly = false)
        {
            string sortByColumn = config.GetString("sortBy", "created");
            var sortDirection = new SortOrder(config.GetString("sortDirection", "asc"));

            DataRow currentImage;
            if (seedId == -1)
            {
                long imageId = config.GetInt("sequentialStartImageId", -1);
                currentImage = imageId > 0
                    ? fileDatabase.getImageById(imageId, (screensaver.monitors.Length - 1) * -1, sortByColumn, sortDirection)
                    : fileDatabase.getFirstImage(sortByColumn, sortDirection);
            }
            else
            {
                currentImage = fileDatabase.getImageById(seedId, offset, sortByColumn, sortDirection);
            }

            if (!readOnly && currentImage != null)
                currentSequentialSeedId = Convert.ToInt64(currentImage["id"]);

            return currentImage;
        }

        public DataRow getImageById(long id, long offset)
        {
            if (offset == 0) return fileDatabase.getImageById(id, 0);
            string sortByColumn = config.GetString("sortBy", "created");
            var sortDirection = new SortOrder(config.GetString("sortDirection", "asc"));
            return fileDatabase.getImageById(id, offset, sortByColumn, sortDirection);
        }

        public DataRow getRandomImage(long offset = 0) => fileDatabase.getRandomImage(offset);
        public string getMetadataById(long id) => fileDatabase.getMetadataById(id);
        public DataTable runSQLByPassFilter(string subQuery) => fileDatabase.runSQLByPassFilter(subQuery);
        public int deleteFromDB(string path) => fileDatabase.deleteFromDB(path);
        public int deleteFromDB(long id) => fileDatabase.deleteFromDB(id);

        public int purgeNotMatchingParentFolders(ConcurrentQueue<string> fQueue)
        {
            return fileDatabase.purgeNotMatchingParentFolders(
                fQueue,
                config.GetBool("excludeAllSubfolders"),
                config.GetExcludedSubfoldersList().ToList());
        }

        public int purgeMediaDatabase() => fileDatabase.purgeMediaDatabase();
        public void updatePath(long id, string path) => fileDatabase.updateFileNodesPath(id, path);

        private void DoWorkImageFolder(object sender, DoWorkEventArgs e)
        {
            // Lower only this worker thread (not the whole process) so playback keeps normal priority.
            var workerThread = System.Threading.Thread.CurrentThread;
            var previousPriority = workerThread.Priority;
            try { workerThread.Priority = System.Threading.ThreadPriority.BelowNormal; } catch { }
            try
            {
                DoWorkImageFolderCore(e);
            }
            finally
            {
                try { workerThread.Priority = previousPriority; } catch { }
            }
        }

        private void DoWorkImageFolderCore(DoWorkEventArgs e)
        {
            bwSender = backgroundWorker;
            bwEvents = e;

            if (!screensaver.readOnly)
            {
                purgeNotMatchingParentFolders(folders);
                processFolders();
                if (!backgroundWorker.CancellationPending)
                {
                    fileDatabase.storePersistant();
                }
                processMetadata();
            }

            if (!backgroundWorker.CancellationPending)
            {
                fileDatabase.purgeMetadata();
                fileDatabase.storePersistant();
            }
            if (!backgroundWorker.CancellationPending &&
                screensaver.action != Screensaver.Actions.Config &&
                screensaver.action != Screensaver.Actions.Preview)
            {
                var wallpaper = new Wallpaper(screensaver);
                if (wallpaper.changeWallpaper())
                {
                    switch (config.GetString("wallpaperSource", "current"))
                    {
                        case "on":
                        case "current":
                            wallpaper.generateWallpaper();
                            break;
                        case "filter":
                            string sql = config.GetString("wallpaperSourceFilterSQL");
                            if (!string.IsNullOrWhiteSpace(sql)) wallpaper.generateWallpaperFromSQL(sql);
                            break;
                    }
                }
            }
        }

        private string BuildProgressText()
        {
            string info = string.Empty;
            long nrFiltered = fileDatabase.nrImagesFilter();
            long nrInDb = fileDatabase.nrImagesInDB();

            if (nrFiltered > 0 || nrInDb > 0)
                info += $"DB {nrInDb:N0} items; ";
            if (config.GetBool("useFilter") || !string.Equals(config.GetString("orientationFilter", "all"), "all", StringComparison.OrdinalIgnoreCase))
                info += nrFiltered == 0 ? "filter: 0 matches; " : $"filtered {nrFiltered:N0}; ";
            if (nrUnprocessedMetadata > 0)
                info += $"Indexing metadata: {nrUnprocessedMetadata:N0} remaining";
            else if (nrFiles > 0 || nrFolders > 0)
                info += $"Scanned {nrFiles:N0} files in {nrFolders:N0} folders";

            if (screensaver.readOnly)
                info += $" (Read Only)";

            return info;
        }

        private string showProgress()
        {
            string info = BuildProgressText();
            screensaver.UpdateIndexProgress(info);
            return info;
        }

        private void progressChanged(object sender, ProgressChangedEventArgs e)
        {
            if (e.UserState is string prebuilt)
            {
                screensaver.UpdateIndexProgress(prebuilt);
            }
            else
            {
                showProgress();
            }
        }

        private void runWorkerCompleted(object sender, RunWorkerCompletedEventArgs e)
        {
            if (e.Cancelled)
            {
                if (restartBackgroundWorker)
                {
                    restartBackgroundWorker = false;
                    resetFoldersQueue();
                    backgroundWorker.RunWorkerAsync();
                }
            }
            else if (e.Error == null)
            {
                if (fileDatabase.nrImagesFilter() == 0)
                {
                    screensaver.showInfoOnMonitors(Monitor.NoImagesFoundMessage(screensaver.readOnly), true);
                }
                else
                {
                    screensaver.ShowFirstImageIfEmpty();
                }
                showProgress();
            }
        }

        public void OnExitCleanUp()
        {
            if (onExit) return;
            onExit = true;
            CancelBackgroundWorker();
            foreach (var w in watchers)
            {
                try { w.Dispose(); } catch { }
            }
            watchers.Clear();

            // Do not block the UI thread if a slow SMB scan holds _dbLock; wait briefly then return cleanly.
            if (fileDatabase.TryStoreAndClose(timeoutMs: 80))
            {
                return;
            }
        }
    }
}
