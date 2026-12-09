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

        private ExifTool.Wrapper exifToolMain;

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

                purgeNotMatchingParentFolders(folders);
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

            string orientationClause = FilterSqlBuilder.BuildOrientationClause(
                config.GetString("orientationFilter", "all"),
                config.GetDouble("minAspectRatio", 0),
                config.GetDouble("maxAspectRatio", 0),
                monW,
                monH);

            string combined = FilterSqlBuilder.CombineWhereClauses(
                orientationClause,
                config.GetBool("useFilter"),
                config.GetString("filter"));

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

        public void exifToolMainStarted()
        {
            if (exifToolMain == null)
            {
                exifToolMain = new ExifTool.Wrapper(config.GetString("exifTool", @".\vendor\exiftool.exe"));
                exifToolMain.Starter();
            }
        }

        public string exifToolCommand(string command)
        {
            exifToolMainStarted();
            return exifToolMain.SendCommand(command);
        }

        public string exifToolGetMetadata(string command, long imageId)
        {
            exifToolMainStarted();
            return exifToolMain.SendCommand(command);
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
            try { (bwSender as BackgroundWorker)?.ReportProgress(10); } catch { }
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
            addImage(e.FullPath);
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

        private void addImage(string filename)
        {
            try
            {
                var fi = new FileInfo(filename);
                if (!fi.Exists) return;
                if (!config.IsAllowedMediaFile(filename)) return;
                if (ignoreHiddenFiles && (fi.Attributes & FileAttributes.Hidden) == FileAttributes.Hidden) return;

                nrFiles++;
                fileDatabase.addFileToDB(fi);
            }
            catch (Exception e)
            {
                Debug.WriteLine("addImage error: " + e.Message);
            }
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

                if (screensaver.action != Screensaver.Actions.Preview && config.GetBool("watchFolders", true))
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
                    foreach (string filename in Directory.EnumerateFiles(folder))
                    {
                        i++;
                        addImage(filename);
                        if ((i % 25 == 0) && bwCancelled()) return;
                    }

                    if (!excludeSubfolders)
                    {
                        foreach (string subfolder in Directory.EnumerateDirectories(folder))
                        {
                            var fa = File.GetAttributes(subfolder);
                            if (!ignoreHiddenFolders || (fa & FileAttributes.Hidden) != FileAttributes.Hidden)
                            {
                                string leaf = Path.GetFileName(subfolder).ToLowerInvariant();
                                if (!excludedSubfolders.Contains(leaf))
                                {
                                    folders.Enqueue(subfolder);
                                }
                            }
                            else
                            {
                                fileDatabase.purgeMatchingParentPaths(subfolder);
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
                if (i % 50 == 0) fileDatabase.toggleMetadataTransaction(bwCancelled());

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
            try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            bwSender = sender;
            bwEvents = e;

            if (!screensaver.readOnly)
            {
                processFolders();
                processMetadata();
            }

            if (!backgroundWorker.CancellationPending) fileDatabase.purgeMetadata();
            if (!backgroundWorker.CancellationPending)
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

        private string showProgress()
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

            screensaver.UpdateIndexProgress(info);
            return info;
        }

        private void progressChanged(object sender, ProgressChangedEventArgs e) => showProgress();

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
            exifToolMain?.Dispose();
            fileDatabase.storePersistant();
            fileDatabase.CloseConnections();
        }
    }
}
