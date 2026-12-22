using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace TiefseeFilterApp
{
    internal static partial class Program
    {
        // === 自动监控新图 ===
        // 2026-12-02（审查 S6 / D9 / P3 / F2）：
        //  · 缓冲区 64KB + 订阅 Error：事件溢出（QQ 一次拉一大批图）时对整个目录做一次增量核对，不再静默丢图；
        //  · 处理删除 / 改名：被清理掉的图从列表移除，若它是去重后的代表，同一张图的其它副本自动顶上；
        //  · 收录时先查缓存；读不了的文件（正在写入）稍后重试，不写进缓存，不把已收录的 AI 记录覆盖成「无数据」；
        //  · 列表索引增量更新（以前每来一张图都在全局锁里把 33 万条索引重建一遍）；图片升级为更优副本时保留原 id，勾选不会失效。
        private static readonly ConcurrentDictionary<string, DateTime> _pendingDeletes = new ConcurrentDictionary<string, DateTime>(PathComparer);
        private static readonly ConcurrentDictionary<string, int> _watchRetries = new ConcurrentDictionary<string, int>(PathComparer);
        private static readonly ConcurrentDictionary<string, int> _watcherOverflows = new ConcurrentDictionary<string, int>(PathComparer);
        private static readonly Dictionary<string, int> _reuseIdByPath = new Dictionary<string, int>(PathComparer); // 在 _stateLock 内访问
        private static readonly Dictionary<string, int> _reuseIdByMd5 = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // 在 _stateLock 内访问
        private static int _watchVersion = 0;      // 监控造成的数据变化次数（前端据此显示「有 N 张新图」而不是直接重排）
        private static int _watchAddedTotal = 0;   // 监控累计新增的图片数
        private const int MaxWatchRetries = 6;
        private static readonly ConcurrentDictionary<string, DateTime> _watchDeniedRoots = new ConcurrentDictionary<string, DateTime>(PathComparer);
        private static readonly TimeSpan WatchDeniedCooldown = TimeSpan.FromSeconds(60);
#if MACOS
        private static readonly Dictionary<string, FileSystemWatcher> _ntDataWatchers = new Dictionary<string, FileSystemWatcher>(PathComparer);
        private static readonly ConcurrentDictionary<string, byte> _pendingNewSubRoots = new ConcurrentDictionary<string, byte>(PathComparer);
        private static DateTime _nextNtDataProbeUtc = DateTime.MinValue;
        private static readonly ConcurrentDictionary<string, (string Root, bool Deleted, DateTime At)> _pendingSubtreeReconciles = new ConcurrentDictionary<string, (string Root, bool Deleted, DateTime At)>(PathComparer);
        private static readonly object _watchDebounceLock = new object();
        private static System.Threading.Timer _watchDebounceTimer;
        private static volatile ConcurrentDictionary<string, (long Mtime, long Size, bool Deleted)> _activeReconcileWatchTouched;
        private static readonly HashSet<string> WatcherNoiseExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".tmp", ".temp", ".crdownload", ".part", ".swp", ".swx", ".swpx", ".download", ".partial", ".bak"
        };
        private static readonly HashSet<string> WatcherNoiseNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".DS_Store", "Thumbs.db", "desktop.ini", ".localized"
        };
#endif

        private static string PermissionDeniedGuidance()
        {
#if MACOS
            return "无权访问这个文件夹：请在「系统设置 → 隐私与安全性 → 完全磁盘访问权限」中允许 Kokomi（若刚更新过应用，请移除旧条目后重新添加或重新开关一次）";
#else
            return "无权访问这个文件夹，请检查系统权限设置";
#endif
        }

        private static bool CanReadDirectory(string dir, out string denialReason)
        {
            denialReason = "";
            if (string.IsNullOrEmpty(dir)) return false;
#if MACOS
            if (NativeMethods.IsPathPermissionDenied(dir))
            {
                denialReason = "目录无访问权限：" + dir;
                return false;
            }
#endif
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(dir)) break;
                return true;
            }
            catch (UnauthorizedAccessException ex) { denialReason = ex.Message; return false; }
            catch { return true; }
        }

        private static bool HasInaccessibleDirectoryOrAncestor(string filePath, string ownerRoot, out string denialReason)
        {
            denialReason = "";
            string parent = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(parent)) return false;
            string rootNorm = TrimDirectoryEnd(ownerRoot ?? "");
            string cur = TrimDirectoryEnd(parent);
            while (!string.IsNullOrEmpty(cur))
            {
#if MACOS
                if (NativeMethods.IsPathPermissionDenied(cur))
                {
                    denialReason = "目录无访问权限：" + cur;
                    return true;
                }
#endif
                if (Directory.Exists(cur) && !CanReadDirectory(cur, out denialReason))
                    return true;
                if (rootNorm.Length > 0 && string.Equals(cur, rootNorm, PathComparison))
                    break;
                string next = TrimDirectoryEnd(Path.GetDirectoryName(cur) ?? "");
                if (string.IsNullOrEmpty(next) || string.Equals(next, cur, PathComparison))
                    break;
                if (rootNorm.Length > 0 && next.Length < rootNorm.Length)
                    break;
                cur = next;
            }
            return false;
        }

        private static void ClearPendingWatchForFolder(string folder)
        {
            if (string.IsNullOrEmpty(folder)) return;
            string prefix = DirectoryPrefix(folder);
            string trimmed = TrimDirectoryEnd(folder);
            DateTime dummy;
            int dummyOv;
            foreach (var k in _pendingImages.Keys.ToList())
                if (k.StartsWith(prefix, PathComparison) || string.Equals(TrimDirectoryEnd(k), trimmed, PathComparison))
                    _pendingImages.TryRemove(k, out dummy);
            foreach (var k in _pendingDeletes.Keys.ToList())
                if (k.StartsWith(prefix, PathComparison) || string.Equals(TrimDirectoryEnd(k), trimmed, PathComparison))
                    _pendingDeletes.TryRemove(k, out dummy);
#if MACOS
            foreach (var k in _pendingSubtreeReconciles.Keys.ToList())
                if (k.StartsWith(prefix, PathComparison) || string.Equals(TrimDirectoryEnd(k), trimmed, PathComparison))
                    _pendingSubtreeReconciles.TryRemove(k, out _);
#endif
            _watcherOverflows.TryRemove(trimmed, out dummyOv);
        }

        private static bool IsActiveRootLocked(string norm)
        {
            if (string.IsNullOrEmpty(norm)) return false;
            if (string.Equals(TrimDirectoryEnd(_currentFolder), norm, PathComparison)) return true;
            return _currentRoots.Any(r => string.Equals(TrimDirectoryEnd(r), norm, PathComparison));
        }

        private static void HandleWatchPermissionDenied(string folder, string detail)
        {
            if (string.IsNullOrEmpty(folder)) return;
            string norm = TrimDirectoryEnd(folder);
            bool firstNotice = !_watchDeniedRoots.ContainsKey(norm);
            _watchDeniedRoots[norm] = DateTime.UtcNow.Add(WatchDeniedCooldown);
            ClearPendingWatchForFolder(folder);
            lock (_watcherLock)
            {
                FileSystemWatcher w;
                if (_imgWatchers.TryGetValue(norm, out w))
                {
                    try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
                    _imgWatchers.Remove(norm);
                }
            }
            lock (_stateLock)
            {
                if (IsActiveRootLocked(norm) && string.IsNullOrEmpty(_scanError))
                {
                    _scanError = PermissionDeniedGuidance();
                    _dataVersion++;
                }
            }
            if (firstNotice)
                LogWarn("监控目录无权限，已暂停监控 " + folder + (string.IsNullOrEmpty(detail) ? "" : "：" + detail));
        }

        private static void StartRootWatcherLocked(string folder, bool recursive)
        {
            string norm = TrimDirectoryEnd(folder);
            FileSystemWatcher prev;
            if (_imgWatchers.TryGetValue(norm, out prev))
            {
                try { prev.EnableRaisingEvents = false; prev.Dispose(); } catch { }
                _imgWatchers.Remove(norm);
            }
            try
            {
                var w = new FileSystemWatcher(folder);
                w.IncludeSubdirectories = recursive;
                w.InternalBufferSize = 64 * 1024;
                w.NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size;
#if MACOS
                if (recursive) w.NotifyFilter |= NotifyFilters.DirectoryName | NotifyFilters.Attributes;
#endif
                w.Created += OnImageFileEvent;
                w.Changed += OnImageFileEvent;
                w.Renamed += OnImageFileRenamed;
                w.Deleted += OnImageFileDeleted;
                w.Error += OnImageWatcherError;
                w.EnableRaisingEvents = true;
                _imgWatchers[norm] = w;
            }
            catch (UnauthorizedAccessException ex) { HandleWatchPermissionDenied(folder, ex.Message); }
            catch (Exception ex) { LogError("启动新图监控失败 " + folder, ex); }
        }

        private static void UpdateImageWatcher(string folder, bool recursive, bool enabled)
        {
            UpdateImageWatchers(string.IsNullOrEmpty(folder) ? new string[0] : new[] { folder }, recursive, enabled);
        }

        private static void UpdateImageWatchers(IReadOnlyList<string> roots, bool recursive, bool enabled)
        {
            var normRoots = NormalizeDistinctRoots(roots);
            DateTime ignoredDenied;
            foreach (string r in normRoots) _watchDeniedRoots.TryRemove(TrimDirectoryEnd(r), out ignoredDenied);
            if (!enabled || normRoots.Count == 0)
            {
                StopImageWatcher();
                return;
            }
            StopImageWatcher();
            foreach (string folder in normRoots)
            {
                if (!Directory.Exists(folder)) continue;
                string denial;
                if (!CanReadDirectory(folder, out denial))
                {
                    HandleWatchPermissionDenied(folder, denial);
                    continue;
                }
                lock (_watcherLock) { StartRootWatcherLocked(folder, recursive); }
            }
#if MACOS
            if (recursive)
            {
                lock (_watcherLock) { StartNtDataParentWatchersLocked(normRoots); }
            }
#endif
        }

#if MACOS
        private static void StartNtDataParentWatchersLocked(IReadOnlyList<string> roots)
        {
            if (roots == null) return;
            foreach (string r in roots)
            {
                if (!TryGetMacQqNtDataParent(r, out string ntDataDir, out _)) continue;
                if (string.IsNullOrEmpty(ntDataDir) || _ntDataWatchers.ContainsKey(ntDataDir) || !Directory.Exists(ntDataDir)) continue;
                if (!CanReadDirectory(ntDataDir, out _)) continue;
                try
                {
                    var w = new FileSystemWatcher(ntDataDir);
                    w.IncludeSubdirectories = false;
                    w.InternalBufferSize = 16 * 1024;
                    w.NotifyFilter = NotifyFilters.DirectoryName;
                    w.Created += OnNtDataDirEvent;
                    w.Renamed += OnNtDataDirRenamed;
                    w.EnableRaisingEvents = true;
                    _ntDataWatchers[ntDataDir] = w;
                }
                catch { }
            }
        }

        private static void OnNtDataDirEvent(object sender, FileSystemEventArgs e)
        {
            MaybeEnqueueDiscoveredQqSubRoot(e.FullPath);
        }

        private static void OnNtDataDirRenamed(object sender, RenamedEventArgs e)
        {
            MaybeEnqueueDiscoveredQqSubRoot(e.FullPath);
        }

        private static void MaybeEnqueueDiscoveredQqSubRoot(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath)) return;
            string name = Path.GetFileName(fullPath);
            if (!(string.Equals(name, "Pic", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "File", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "dataline", StringComparison.OrdinalIgnoreCase)))
                return;
            try
            {
                if (Directory.Exists(fullPath))
                {
                    string nr = NormDir(fullPath);
                    if (nr.Length > 0) _pendingNewSubRoots[nr] = 1;
                }
            }
            catch { }
        }

        private static void ProbeTrackedNtDataNewSubRoots(IReadOnlyList<string> roots)
        {
            if (roots == null || roots.Count == 0) return;
            var ntDirs = new HashSet<string>(PathComparer);
            var existing = new HashSet<string>(PathComparer);
            for (int i = 0; i < roots.Count; i++)
            {
                string nr = NormDir(roots[i]);
                if (nr.Length > 0) existing.Add(nr);
                if (TryGetMacQqNtDataParent(roots[i], out string ntDataDir, out _) && !string.IsNullOrEmpty(ntDataDir))
                    ntDirs.Add(ntDataDir);
            }
            if (ntDirs.Count == 0) return;
            foreach (string ntDataDir in ntDirs)
            {
                foreach (string subName in new[] { "Pic", "File", "dataline" })
                {
                    string cand = NormDir(Path.Combine(ntDataDir, subName));
                    if (cand.Length == 0 || existing.Contains(cand)) continue;
                    try
                    {
                        if (Directory.Exists(cand) && CanReadDirectory(cand, out _))
                            _pendingNewSubRoots[cand] = 1;
                    }
                    catch { }
                }
            }
        }
#endif

        private static void StopImageWatcher() { lock (_watcherLock) { StopImageWatcherInternal(); } }
        private static void StopImageWatcherInternal()
        {
            foreach (var w in _imgWatchers.Values)
            {
                try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
            }
            _imgWatchers.Clear();
#if MACOS
            foreach (var w in _ntDataWatchers.Values)
            {
                try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
            }
            _ntDataWatchers.Clear();
            _pendingNewSubRoots.Clear();
            _pendingSubtreeReconciles.Clear();
            lock (_watchDebounceLock)
            {
                if (_watchDebounceTimer != null)
                {
                    try { _watchDebounceTimer.Dispose(); } catch { }
                    _watchDebounceTimer = null;
                }
            }
#endif
        }
        private static void OnImageFileEvent(object sender, FileSystemEventArgs e)
        {
            EnqueueWatchPath(e.FullPath);
#if MACOS
            if (e.ChangeType == WatcherChangeTypes.Created) ReconcileDirectoryEvent(sender, e.FullPath, false);
            else if (e.ChangeType == WatcherChangeTypes.Changed && !IsWatchableImagePath(e.FullPath) && !IsTempOrNoiseFilePathMac(e.FullPath) && Directory.Exists(e.FullPath))
            {
                string denial;
                if (!CanReadDirectory(e.FullPath, out denial))
                {
                    string watchRoot = (sender as FileSystemWatcher)?.Path;
                    if (string.IsNullOrEmpty(watchRoot)) lock (_stateLock) { watchRoot = _currentRoots.FirstOrDefault() ?? _currentFolder; }
                    HandleWatchPermissionDenied(watchRoot, denial);
                }
            }
#endif
        }

        private static void OnImageFileRenamed(object sender, RenamedEventArgs e)
        {
            EnqueueDeletePath(e.OldFullPath); EnqueueWatchPath(e.FullPath);
#if MACOS
            ReconcileDirectoryEvent(sender, e.OldFullPath, true);
            ReconcileDirectoryEvent(sender, e.FullPath, false);
#endif
        }

        private static void OnImageFileDeleted(object sender, FileSystemEventArgs e)
        {
            EnqueueDeletePath(e.FullPath);
#if MACOS
            ReconcileDirectoryEvent(sender, e.FullPath, true);
#endif
        }

#if MACOS
        private static bool IsTempOrNoiseFilePathMac(string path)
        {
            if (string.IsNullOrEmpty(path)) return true;
            string name = Path.GetFileName(path);
            if (string.IsNullOrEmpty(name)) return true;
            if (IsAppleDouble(name) || WatcherNoiseNames.Contains(name)) return true;
            if (name.EndsWith("~", StringComparison.Ordinal)) return true;
            string ext = Path.GetExtension(name);
            return !string.IsNullOrEmpty(ext) && WatcherNoiseExts.Contains(ext);
        }

        // FSEvents can report a directory rename/removal without child file events.
        // Filter out single-file temp/system noise and route real directory changes to targeted subtree reconcile.
        private static void ReconcileDirectoryEvent(object sender, string path, bool deleted)
        {
            if (sender is FileSystemWatcher watcher && watcher.IncludeSubdirectories &&
                !string.IsNullOrEmpty(path) &&
                path.IndexOf(ViewDirName, StringComparison.OrdinalIgnoreCase) < 0 &&
                !IsTrashStagingPath(path) &&
                !IsTempOrNoiseFilePathMac(path) &&
                !IsWatchableImagePath(path) &&
                IsQqDirectoryWhitelisted(path) &&
                (deleted || Directory.Exists(path)))
            {
                string normRoot = TrimDirectoryEnd(watcher.Path);
                string normSub = NormalizeTrimmedDirMac(path);
                if (normRoot.Length > 0 && normSub.Length > 0 && !string.Equals(normSub, normRoot, PathComparison))
                {
                    _pendingSubtreeReconciles[normSub] = (normRoot, deleted, DateTime.UtcNow);
                    ScheduleWatchDebounceMac(550);
                }
            }
        }

        private static void ScheduleWatchDebounceMac(int delayMs)
        {
            if (!_running || !_config.auto_watch_images) return;
            lock (_watchDebounceLock)
            {
                if (_watchDebounceTimer == null)
                {
                    _watchDebounceTimer = new System.Threading.Timer(delegate
                    {
                        if (!_running || !_config.auto_watch_images) return;
                        if (HasPendingWatchWork() && Interlocked.CompareExchange(ref _imgFlushRunning, 1, 0) == 0)
                        {
                            ThreadPool.QueueUserWorkItem(delegate
                            {
                                try { FlushPendingImages(); }
                                catch (Exception ex) { LogError("收录新图失败", ex); }
                                finally { Interlocked.Exchange(ref _imgFlushRunning, 0); }
                            });
                        }
                    }, null, delayMs, System.Threading.Timeout.Infinite);
                }
                else
                {
                    _watchDebounceTimer.Change(delayMs, System.Threading.Timeout.Infinite);
                }
            }
        }

        private static void RecordReconcileWatchTouchedMac(IEnumerable<CacheEntry> upserts, IEnumerable<string> deletes)
        {
            var touched = _activeReconcileWatchTouched;
            if (touched == null) return;
            if (upserts != null)
            {
                foreach (var ce in upserts)
                    if (ce != null && !string.IsNullOrEmpty(ce.p)) touched[ce.p] = (ce.t, ce.s, false);
            }
            if (deletes != null)
            {
                foreach (string dp in deletes)
                    if (!string.IsNullOrEmpty(dp)) touched[dp] = (0, 0, true);
            }
        }
#endif

        private static void OnImageWatcherError(object sender, ErrorEventArgs e)
        {
            Exception ex = e.GetException();
            var fsw = sender as FileSystemWatcher;
            string watchRoot = fsw != null ? fsw.Path : null;
            if (string.IsNullOrEmpty(watchRoot)) lock (_stateLock) { watchRoot = _currentRoots.FirstOrDefault() ?? _currentFolder; }
            string denial;
            if (ex is UnauthorizedAccessException || (!string.IsNullOrEmpty(watchRoot) && !CanReadDirectory(watchRoot, out denial)))
            {
                HandleWatchPermissionDenied(watchRoot, ex != null ? ex.Message : "");
                return;
            }
            LogWarn("新图监控事件溢出或出错，稍后对整个目录做一次核对：" + (ex != null ? ex.Message : ""));
            if (!string.IsNullOrEmpty(watchRoot)) _watcherOverflows[TrimDirectoryEnd(watchRoot)] = 1;
        }

        private static bool IsWatchableImagePath(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath) || fullPath.IndexOf(ViewDirName, StringComparison.OrdinalIgnoreCase) >= 0) return false;
#if MACOS
            if (IsTrashStagingPath(fullPath)) return false;
            if (IsAppleDouble(Path.GetFileName(fullPath))) return false;
#endif
            if (!IsQqFilePathWhitelisted(fullPath)) return false;
            string ext = Path.GetExtension(fullPath);
            return !string.IsNullOrEmpty(ext) && ImageExts.Contains(ext);
        }

        private static void EnqueueWatchPath(string fullPath)
        {
            if (IsWatchableImagePath(fullPath))
            {
                _pendingImages[fullPath] = DateTime.UtcNow;
#if MACOS
                ScheduleWatchDebounceMac(950);
#endif
            }
        }

        private static void EnqueueDeletePath(string fullPath)
        {
            if (IsWatchableImagePath(fullPath))
            {
                _pendingDeletes[fullPath] = DateTime.UtcNow;
#if MACOS
                ScheduleWatchDebounceMac(950);
#endif
            }
        }

        private static bool HasPendingWatchWork()
        {
            if (!_pendingImages.IsEmpty || !_pendingDeletes.IsEmpty || !_watcherOverflows.IsEmpty) return true;
#if MACOS
            if (!_pendingNewSubRoots.IsEmpty || !_pendingSubtreeReconciles.IsEmpty) return true;
#endif
            List<string> roots; bool scanning; bool recursiveNow;
            lock (_stateLock)
            {
                scanning = _scanning;
                recursiveNow = _currentRecursive;
                roots = _currentRoots.Count > 0
                    ? new List<string>(_currentRoots)
                    : (string.IsNullOrEmpty(_currentFolder) ? new List<string>() : new List<string> { _currentFolder });
            }
            if (scanning || roots.Count == 0) return false;
#if MACOS
            if (recursiveNow && DateTime.UtcNow >= _nextNtDataProbeUtc)
            {
                _nextNtDataProbeUtc = DateTime.UtcNow.AddSeconds(1.0);
                ProbeTrackedNtDataNewSubRoots(roots);
                if (!_pendingNewSubRoots.IsEmpty) return true;
            }
#endif
            foreach (string root in roots)
            {
                if (string.IsNullOrEmpty(root) || !Path.IsPathRooted(root)) continue;
                string norm = TrimDirectoryEnd(root);
                DateTime resumeAt;
                if (_watchDeniedRoots.TryGetValue(norm, out resumeAt))
                {
                    if (DateTime.UtcNow >= resumeAt) return true;
                    continue;
                }
                bool hasWatcher;
                lock (_watcherLock) { hasWatcher = _imgWatchers.ContainsKey(norm); }
                if (hasWatcher)
                {
                    string denial;
                    if (!CanReadDirectory(root, out denial)) return true;
                }
            }
            return false;
        }

        /// <summary>事件溢出后：枚举目录，与本目录已知文件比对，补上漏掉的新图与删除（枚举 14.5 万个文件约 0.2 秒）。</summary>
        private static bool ReconcileWatchedFolder(string folder, bool recursive)
        {
            var sw = Stopwatch.StartNew();
            bool permissionDenied, incomplete;
            var files = EnumerateImagesSafe(folder, recursive, out permissionDenied, out incomplete);
            if (permissionDenied)
            {
                HandleWatchPermissionDenied(folder, "目录枚举无权限");
                return false;
            }
            if (incomplete)
            {
                LogWarn("新图监控核对目录枚举未完整，跳过删除推断：" + folder);
                return false;
            }
            HashSet<string> known;
#if MACOS
            known = SqliteGetPathSetForFolder(folder, recursive);
#else
            lock (_stateLock) { known = new HashSet<string>(_knownPaths, PathComparer); }
#endif
            var onDisk = new HashSet<string>(PathComparer);
            DateTime ready = DateTime.UtcNow.AddSeconds(-10);
            int added = 0, removed = 0;
            foreach (var fi in files)
            {
                onDisk.Add(fi.FullName);
                if (!known.Contains(fi.FullName)) { _pendingImages[fi.FullName] = ready; added++; }
            }
            foreach (string p in known) if (!onDisk.Contains(p)) { _pendingDeletes[p] = ready; removed++; }
            LogInfo("新图监控核对目录完成：补收 " + added + " 个、移除 " + removed + " 个，耗时 " + sw.ElapsedMilliseconds + " ms");
            return true;
        }

        private static readonly object _flushLock = new object();
        private static void FlushPendingImages() { lock (_flushLock) { FlushPendingImagesCore(false); } }
        /// <summary>立即处理待收录 / 待移除的文件（撤销移动等操作后调用，不受「自动监控新图」开关影响）。</summary>
        private static void FlushPendingImagesNow(List<string> forceReadyPaths = null, List<string> forceDeletePaths = null) { lock (_flushLock) { FlushPendingImagesCore(true, forceReadyPaths, forceDeletePaths); } }

        private struct PendingResolvedItem
        {
            public FileInfo Fi;
            public CacheEntry OldCache;
            public MetaResult Meta;
            public bool CacheHit;
#if MACOS
            public long StDev;
            public long StIno;
#endif
        }

        private static string FindOwningRoot(string fullPath, IReadOnlyList<string> roots)
        {
            if (string.IsNullOrEmpty(fullPath) || roots == null) return null;
            for (int i = 0; i < roots.Count; i++)
            {
                string r = roots[i];
                if (!string.IsNullOrEmpty(r) && fullPath.StartsWith(DirectoryPrefix(r), PathComparison))
                    return r;
            }
            return null;
        }

        private static void FlushPendingImagesCore(bool immediate, List<string> forceReadyPaths = null, List<string> forceDeletePaths = null)
        {
            bool isScanningNow, isReconcilingNow, enableStealth, fastAlpha, dedupe, recursive, aiOnly;
            int activeToken;
            string folder;
            List<string> roots;
            List<AccountDescriptor> accounts;
            lock (_stateLock)
            {
                isScanningNow = _scanning; isReconcilingNow = _reconciling;
                activeToken = _scanToken;
                folder = _currentFolder;
                roots = _currentRoots.Count > 0 ? new List<string>(_currentRoots) : (string.IsNullOrEmpty(folder) || !Path.IsPathRooted(folder) ? new List<string>() : new List<string> { folder });
                accounts = new List<AccountDescriptor>(_currentAccounts);
                enableStealth = _currentStealth; fastAlpha = _currentFastAlpha; dedupe = _currentDedupe; recursive = _currentRecursive; aiOnly = _currentAiOnly;
            }
#if MACOS
            if (isScanningNow || string.IsNullOrEmpty(_currentLibraryKey) || roots.Count == 0) return;
#else
            if (isScanningNow || (!immediate && isReconcilingNow) || roots.Count == 0) return;
#endif

#if MACOS
            if (recursive && !isReconcilingNow)
            {
                ProbeTrackedNtDataNewSubRoots(roots);
                if (!_pendingNewSubRoots.IsEmpty)
                {
                    var adopted = new List<string>();
                    foreach (string cand in _pendingNewSubRoots.Keys.ToList())
                    {
                        byte ignored;
                        if (!_pendingNewSubRoots.TryRemove(cand, out ignored)) continue;
                        string nr = NormDir(cand);
                        if (nr.Length == 0 || roots.Contains(nr, PathComparer) || !Directory.Exists(nr)) continue;
                        string subDenial;
                        if (!CanReadDirectory(nr, out subDenial))
                        {
                            HandleWatchPermissionDenied(nr, subDenial);
                            continue;
                        }
                        adopted.Add(nr);
                    }
                    if (adopted.Count > 0)
                    {
                        lock (_stateLock)
                        {
                            if (_scanning || activeToken != _scanToken) return;
                            foreach (string nr in adopted)
                            {
                                if (!_currentRoots.Contains(nr, PathComparer)) _currentRoots.Add(nr);
                                if (!roots.Contains(nr, PathComparer)) roots.Add(nr);
                                var desc = ResolveAccountDescriptorForRoot(nr);
                                if (desc != null && !string.IsNullOrEmpty(desc.Id) && !_currentAccounts.Any(a => string.Equals(a.Root, desc.Root, PathComparison)))
                                    _currentAccounts.Add(desc);
                            }
                            accounts = new List<AccountDescriptor>(_currentAccounts);
                            if (_config.last_roots != null && (_config.last_roots.Count > 0 || !string.IsNullOrEmpty(_currentLibraryKind)))
                                _config.last_roots = new List<string>(_currentRoots);
                            _dataVersion++;
                        }
                        SqliteMarkRootsScannedMac(adopted);
                        foreach (string nr in adopted)
                        {
                            if (_config.auto_watch_images)
                                lock (_watcherLock) { StartRootWatcherLocked(nr, recursive); }
                            _watcherOverflows[TrimDirectoryEnd(nr)] = 1;
                        }
                        LogInfo("发现并接入新的 QQ 子目录：" + string.Join(", ", adopted.ToArray()));
                    }
                }
            }
#endif

            var readableRoots = new List<string>();
            bool anyActiveDenied = false;
            foreach (string root in roots)
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                string normRoot = TrimDirectoryEnd(root);
                DateTime resumeAt;
                if (_watchDeniedRoots.TryGetValue(normRoot, out resumeAt))
                {
                    if (DateTime.UtcNow < resumeAt)
                    {
                        ClearPendingWatchForFolder(root);
                        anyActiveDenied = true;
                        continue;
                    }
                    string retryDenial;
                    if (!CanReadDirectory(root, out retryDenial))
                    {
                        _watchDeniedRoots[normRoot] = DateTime.UtcNow.Add(WatchDeniedCooldown);
                        ClearPendingWatchForFolder(root);
                        anyActiveDenied = true;
                        continue;
                    }
                    _watchDeniedRoots.TryRemove(normRoot, out resumeAt);
                    if (_config.auto_watch_images)
                        lock (_watcherLock) { StartRootWatcherLocked(root, recursive); }
                    _watcherOverflows[normRoot] = 1;
                }
                else
                {
                    string rootDenial;
                    if (!CanReadDirectory(root, out rootDenial))
                    {
                        HandleWatchPermissionDenied(root, rootDenial);
                        anyActiveDenied = true;
                        continue;
                    }
                }
                readableRoots.Add(root);
            }
            if (!anyActiveDenied)
            {
                lock (_stateLock)
                {
                    if (_scanToken == activeToken && _scanError == PermissionDeniedGuidance())
                    {
                        _scanError = "";
                        _dataVersion++;
                    }
                }
            }
            if (readableRoots.Count == 0) return;

            if (!isReconcilingNow)
            {
                for (int i = readableRoots.Count - 1; i >= 0; i--)
                {
                    string root = readableRoots[i];
                    string normRoot = TrimDirectoryEnd(root);
                    int ignoredOverflow;
                    if (_watcherOverflows.TryRemove(normRoot, out ignoredOverflow))
                    {
                        bool reconciled = false;
                        try { reconciled = ReconcileWatchedFolder(root, recursive); }
                        catch (UnauthorizedAccessException ex) { HandleWatchPermissionDenied(root, ex.Message); readableRoots.RemoveAt(i); continue; }
                        catch (Exception ex) { LogError("新图监控核对目录失败", ex); continue; }
                        if (!reconciled) readableRoots.RemoveAt(i);
                    }
                }
            }
            if (readableRoots.Count == 0) return;

#if MACOS
            if (!_pendingSubtreeReconciles.IsEmpty)
            {
                DateTime subCutoff = DateTime.UtcNow.AddSeconds(-0.5);
                var dueSubtrees = new List<(string Subtree, string Root, bool Deleted)>();
                foreach (var kv in _pendingSubtreeReconciles)
                {
                    if (kv.Value.At <= subCutoff && _pendingSubtreeReconciles.TryRemove(kv.Key, out var entry))
                        dueSubtrees.Add((kv.Key, entry.Root, entry.Deleted));
                }
                if (dueSubtrees.Count > 0)
                {
                    DateTime clearCutoff = DateTime.UtcNow;
                    // Coalesce child subtrees when a parent subtree in the same state is already queued
                    dueSubtrees.Sort((a, b) => a.Subtree.Length.CompareTo(b.Subtree.Length));
                    var handledSubtrees = new List<(string Prefix, bool Deleted)>();
                    foreach (var st in dueSubtrees)
                    {
                        bool covered = false;
                        for (int hi = 0; hi < handledSubtrees.Count; hi++)
                        {
                            if (handledSubtrees[hi].Deleted == st.Deleted && st.Subtree.StartsWith(handledSubtrees[hi].Prefix, PathComparison))
                            {
                                covered = true;
                                break;
                            }
                        }
                        if (covered) continue;
                        string ownerRoot = FindOwningRoot(st.Subtree, readableRoots);
                        if (ownerRoot == null) continue;
                        if (ReconcileSubtreeMac(ownerRoot, st.Subtree, st.Deleted, readableRoots, accounts, recursive, enableStealth, fastAlpha, dedupe, activeToken))
                            handledSubtrees.Add((DirectoryPrefix(st.Subtree), st.Deleted));
                    }
                    if (handledSubtrees.Count > 0)
                    {
                        foreach (var kv in _pendingImages)
                        {
                            if (kv.Value > clearCutoff) continue;
                            for (int hi = 0; hi < handledSubtrees.Count; hi++)
                                if (kv.Key.StartsWith(handledSubtrees[hi].Prefix, PathComparison)) { _pendingImages.TryRemove(kv.Key, out _); break; }
                        }
                        foreach (var kv in _pendingDeletes)
                        {
                            if (kv.Value > clearCutoff) continue;
                            for (int hi = 0; hi < handledSubtrees.Count; hi++)
                                if (kv.Key.StartsWith(handledSubtrees[hi].Prefix, PathComparison)) { _pendingDeletes.TryRemove(kv.Key, out _); break; }
                        }
                    }
                }
            }
            var deferredSubtreePrefixes = new List<string>();
            foreach (var k in _pendingSubtreeReconciles.Keys)
            {
                string dp = DirectoryPrefix(k);
                if (dp.Length > 1) deferredSubtreePrefixes.Add(dp);
            }
#endif

#if MACOS
            DateTime cutoff = DateTime.UtcNow.AddSeconds(-0.85);
            DateTime delCutoff = DateTime.UtcNow.AddSeconds(-0.85);
#else
            DateTime cutoff = DateTime.UtcNow.AddSeconds(-1.8);
            DateTime delCutoff = DateTime.UtcNow.AddSeconds(-1.0);
#endif
            var ready = new List<string>();
            var readySet = new HashSet<string>(PathComparer);
            if (forceReadyPaths != null)
            {
                foreach (string fp in forceReadyPaths)
                {
                    if (string.IsNullOrEmpty(fp) || !IsWatchableImagePath(fp)) continue;
                    DateTime ignored;
                    _pendingImages.TryRemove(fp, out ignored);
                    _pendingDeletes.TryRemove(fp, out ignored);
                    if (readySet.Add(fp)) ready.Add(fp);
                }
            }
            foreach (var kv in _pendingImages)
            {
#if MACOS
                if (deferredSubtreePrefixes.Count > 0 && deferredSubtreePrefixes.Any(p => kv.Key.StartsWith(p, PathComparison))) continue;
#endif
                if (kv.Value <= cutoff) { DateTime removed; if (_pendingImages.TryRemove(kv.Key, out removed) && readySet.Add(kv.Key)) ready.Add(kv.Key); }
            }
            var deletes = new List<string>();
            var deleteSet = new HashSet<string>(PathComparer);
            if (forceDeletePaths != null)
            {
                foreach (string dp in forceDeletePaths)
                {
                    if (string.IsNullOrEmpty(dp) || !IsWatchableImagePath(dp)) continue;
                    DateTime ignored;
                    _pendingDeletes.TryRemove(dp, out ignored);
                    _pendingImages.TryRemove(dp, out ignored);
                    if (!readySet.Contains(dp) && deleteSet.Add(dp)) deletes.Add(dp);
                }
            }
            foreach (var kv in _pendingDeletes)
            {
#if MACOS
                if (deferredSubtreePrefixes.Count > 0 && deferredSubtreePrefixes.Any(p => kv.Key.StartsWith(p, PathComparison))) continue;
#endif
                if (kv.Value <= delCutoff) { DateTime removed; if (_pendingDeletes.TryRemove(kv.Key, out removed) && !readySet.Contains(kv.Key) && deleteSet.Add(kv.Key)) deletes.Add(kv.Key); }
            }
            if (ready.Count == 0 && deletes.Count == 0) return;

            var readyInfos = new List<FileInfo>();
            var deniedDuringReady = new HashSet<string>(PathComparer);
            foreach (string fp in ready)
            {
                string ownerRoot = FindOwningRoot(fp, readableRoots);
                if (ownerRoot == null) continue; // 旧目录或无权限目录的事件
#if !MACOS
                if (IsTrashed(fp)) continue; // 在回收站里（ImageTrash.cs）
#endif
                if (deniedDuringReady.Contains(ownerRoot)) continue;
                try
                {
                    var fi = new FileInfo(fp);
                    if (!fi.Exists)
                    {
                        string parentDenial;
                        if (HasInaccessibleDirectoryOrAncestor(fp, ownerRoot, out parentDenial))
                        {
                            HandleWatchPermissionDenied(ownerRoot, parentDenial);
                            deniedDuringReady.Add(ownerRoot);
                            continue;
                        }
                        deletes.Add(fp);
                        continue;
                    }
#if MACOS
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
#endif
                    if (fi.Length > 0) readyInfos.Add(fi);
                }
                catch (UnauthorizedAccessException ex) { HandleWatchPermissionDenied(ownerRoot, ex.Message); deniedDuringReady.Add(ownerRoot); }
                catch { }
            }
            if (deniedDuringReady.Count > 0)
            {
                readableRoots.RemoveAll(r => deniedDuringReady.Contains(r));
                readyInfos.RemoveAll(fi => { var o = FindOwningRoot(fi.FullName, deniedDuringReady.ToList()); return o != null; });
            }

            var deniedDuringDelete = new HashSet<string>(PathComparer);
            for (int i = deletes.Count - 1; i >= 0; i--)
            {
                string dp = deletes[i];
                string ownerRoot = FindOwningRoot(dp, readableRoots);
                if (ownerRoot == null) { deletes.RemoveAt(i); continue; }
                if (File.Exists(dp)) continue;
                string parentDenial;
                if (HasInaccessibleDirectoryOrAncestor(dp, ownerRoot, out parentDenial))
                {
                    HandleWatchPermissionDenied(ownerRoot, parentDenial);
                    deniedDuringDelete.Add(ownerRoot);
                    readableRoots.Remove(ownerRoot);
                    deletes.RemoveAt(i);
                }
            }
            if (deniedDuringDelete.Count > 0)
            {
                var deniedList = deniedDuringDelete.ToList();
                deletes.RemoveAll(dp => FindOwningRoot(dp, deniedList) != null);
                readyInfos.RemoveAll(fi => FindOwningRoot(fi.FullName, deniedList) != null);
            }

            int cacheVer = GetTargetCacheVer(enableStealth, fastAlpha);
#if MACOS
            var knownInCache = new HashSet<string>(PathComparer);
#endif
            var resolved = new List<PendingResolvedItem>();
            foreach (var fi in readyInfos)
            {
                try
                {
                    long ticks = fi.LastWriteTimeUtc.Ticks, size = fi.Length;
                    CacheEntry old;
#if MACOS
                    long stDev = 0, stIno = 0;
                    if (PosixFs.TryLStat(fi.FullName, out var stId, out _))
                    {
                        if (stId.IsSymlink) continue;
                        if (stId.IsRegularFile)
                        {
                            stDev = stId.Dev;
                            stIno = stId.Ino;
                            ticks = stId.MtimeTicks;
                            size = stId.Size;
                        }
                    }
                    if (SqliteTryGetEntry(fi.FullName, out old)) knownInCache.Add(fi.FullName);
                    bool identitySwapped = old != null && old.stIno != 0 && stIno != 0 && (old.stDev != stDev || old.stIno != stIno);
#else
                    lock (_cacheFileLock) { EnsureCacheLoadedLocked().TryGetValue(fi.FullName, out old); }
                    bool identitySwapped = false;
#endif
                    if (!identitySwapped && IsCacheHit(old, ticks, size, cacheVer))
                    {
#if MACOS
                        resolved.Add(new PendingResolvedItem { Fi = fi, OldCache = old, CacheHit = true, StDev = stDev, StIno = stIno });
#else
                        resolved.Add(new PendingResolvedItem { Fi = fi, OldCache = old, CacheHit = true });
#endif
                        continue;
                    }
                    var meta = ClassifyMetadata(fi.FullName, enableStealth, fastAlpha);
                    if (meta.ReadFailed)
                    {
                        if (meta.AccessDenied)
                        {
                            int dummyRetry; _watchRetries.TryRemove(fi.FullName, out dummyRetry);
                            LogWarn("文件无读取权限，跳过监控收录：" + fi.FullName);
                            continue;
                        }
                        int n = _watchRetries.AddOrUpdate(fi.FullName, 1, delegate(string k, int v) { return v + 1; });
                        if (n <= MaxWatchRetries) { _pendingImages[fi.FullName] = DateTime.UtcNow; continue; } // 正在写入：稍后再读
                        // 多次读不了：先按「无数据」显示，但不写缓存，下次扫描再读
                        int dummyRetry2; _watchRetries.TryRemove(fi.FullName, out dummyRetry2);
#if MACOS
                        resolved.Add(new PendingResolvedItem { Fi = fi, OldCache = old, Meta = meta, CacheHit = false, StDev = stDev, StIno = stIno });
#else
                        resolved.Add(new PendingResolvedItem { Fi = fi, OldCache = old, Meta = meta, CacheHit = false });
#endif
                        continue;
                    }
                    int dummy; _watchRetries.TryRemove(fi.FullName, out dummy);
                    // 与扫描路径相同的保护：同一文件已解析出 AI 来源而这次读成「无数据」时保留旧结果
                    if (!identitySwapped && meta.Source == "none" && old != null && old.t == ticks && old.s == size && old.src != "none")
                    {
                        meta.Source = old.src; meta.Prompt = old.pr ?? "";
                        if (string.IsNullOrEmpty(meta.Model)) meta.Model = old.mdl ?? "";
                    }
#if MACOS
                    resolved.Add(new PendingResolvedItem { Fi = fi, OldCache = old, Meta = meta, CacheHit = false, StDev = stDev, StIno = stIno });
#else
                    resolved.Add(new PendingResolvedItem { Fi = fi, OldCache = old, Meta = meta, CacheHit = false });
#endif
                }
                catch (Exception ex) { LogError("收录新图失败 " + fi.FullName, ex); }
            }

            if (resolved.Count == 0 && deletes.Count == 0) return;
            var qqMap = resolved.Count > 0 ? LoadQqMapForKeys(readableRoots, BuildWantKeysForPaths(resolved.Select(x => x.Fi.FullName))) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var newRecs = new List<ImageRecord>();
            var newCache = new List<CacheEntry>();
            foreach (var item in resolved)
            {
                var fi = item.Fi;
                ImageRecord nr;
                if (item.CacheHit)
                {
                    string q = item.OldCache.qq ?? "";
                    if (qqMap.Count > 0) { string mapped = ResolveSenderQq(fi.FullName, new Dictionary<string, string>(), qqMap); if (!string.IsNullOrEmpty(mapped)) q = mapped; }
                    nr = NewRecordFromCache(fi, item.OldCache, q);
#if MACOS
                    if (!string.Equals(q, item.OldCache.qq ?? "", StringComparison.Ordinal))
                        newCache.Add(new CacheEntry { p = fi.FullName, t = fi.LastWriteTimeUtc.Ticks, s = fi.Length, v = item.OldCache.v, mv = item.OldCache.mv, src = item.OldCache.src, mdl = item.OldCache.mdl, pr = item.OldCache.pr, qq = q, stDev = item.StDev, stIno = item.StIno });
#endif
                }
                else
                {
                    var meta = item.Meta;
                    string qq = ResolveSenderQq(fi.FullName, meta.Chunks, qqMap);
                    nr = NewRecordFromMeta(fi, meta, qq);
                    if (!meta.ReadFailed)
#if MACOS
                        newCache.Add(new CacheEntry { p = fi.FullName, t = fi.LastWriteTimeUtc.Ticks, s = fi.Length, v = cacheVer + MetaAlgoStep, mv = CurrentModelVer, src = meta.Source, mdl = meta.Model, pr = meta.Prompt, qq = qq, stDev = item.StDev, stIno = item.StIno });
#else
                        newCache.Add(new CacheEntry { p = fi.FullName, t = fi.LastWriteTimeUtc.Ticks, s = fi.Length, v = cacheVer + MetaAlgoStep, mv = CurrentModelVer, src = meta.Source, mdl = meta.Model, pr = meta.Prompt, qq = qq });
#endif
                }
                InitRecordAccount(nr, accounts);
                newRecs.Add(nr);
            }
#if MACOS
            var confirmedDeletes = new List<string>();
            foreach (string p in deletes)
            {
                if (!File.Exists(p)) confirmedDeletes.Add(p);
            }
            var transientFails = new List<ImageRecord>();
            foreach (var item in resolved)
            {
                if (!item.CacheHit && item.Meta.ReadFailed && !knownInCache.Contains(item.Fi.FullName))
                {
                    string q = ResolveSenderQq(item.Fi.FullName, item.Meta.Chunks, qqMap);
                    var tr = NewRecordFromMeta(item.Fi, item.Meta, q);
                    InitRecordAccount(tr, accounts);
                    transientFails.Add(tr);
                }
            }
            lock (_stateLock)
            {
                if (_scanning || activeToken != _scanToken) return;
                if (_macTransientRecords.Count > 0 && (newCache.Count > 0 || confirmedDeletes.Count > 0))
                {
                    var handledPaths = new HashSet<string>(PathComparer);
                    foreach (var ce in newCache) handledPaths.Add(ce.p);
                    foreach (string dp in confirmedDeletes) handledPaths.Add(dp);
                    _macTransientRecords.RemoveAll(x => handledPaths.Contains(x.path));
                }
                foreach (var tr in transientFails)
                {
                    if (!_macTransientRecords.Any(x => string.Equals(x.path, tr.path, PathComparison)))
                    {
                        tr.id = Interlocked.Increment(ref _nextRecordId);
                        _macTransientRecords.Add(tr);
                    }
                }
            }
            RecordReconcileWatchTouchedMac(newCache, confirmedDeletes);
            SqliteApplyWatcherChangesMac(newCache, confirmedDeletes, readableRoots, accounts, recursive, dedupe,
                out int addedCount, out int upgradedCount, out int removedCount, out List<long> upsertedFileIds);
            lock (_stateLock)
            {
                if (_scanning || activeToken != _scanToken) return;
                NotifyWatcherDeltaLocked(addedCount, upgradedCount, removedCount, upsertedFileIds);
            }
            return;
#else
            if (newCache.Count > 0) AppendCacheEntries(newCache);
            var archiveTargets = aiOnly ? newRecs.Where(r => !string.Equals(r.source, "none", StringComparison.Ordinal)).ToList() : newRecs;
            if (archiveTargets.Count > 0) ApplySourceArchive(archiveTargets);
            var missingDeletes = new List<string>();
            foreach (string p in deletes)
            {
                if (!File.Exists(p) || IsTrashed(p)) missingDeletes.Add(p); // 删除后又被写回来了，交给新增流程（锁外检查磁盘）
            }
            // Keep all paths here so the watcher can promote a hidden duplicate after deletion.
            var reevaluate = new List<string>();
            lock (_stateLock)
            {
                if (_scanning || activeToken != _scanToken) return;
                int addedCount = 0, upgradedCount = 0, removedCount = 0;

                // 1) 删除 / 改名走的旧路径
                foreach (string p in missingDeletes)
                {
                    _knownPaths.Remove(p);
                    ImageRecord rec;
                    if (!_recByPath.TryGetValue(p, out rec)) continue;
                    RemoveRecordLocked(rec);
                    removedCount++;
                    if (dedupe && !string.IsNullOrEmpty(rec.md5)) { reevaluate.Add(rec.md5); _reuseIdByMd5[rec.md5] = rec.id; } // 同一张图的其它副本顶上来时沿用这个 id
                }

                // 2) 新增 / 更新
                foreach (var nr in newRecs)
                {
                    bool wasKnown = !_knownPaths.Add(nr.path);
                    ImageRecord old;
                    if (aiOnly && string.Equals(nr.source, "none", StringComparison.Ordinal))
                    {
                        if (_recByPath.TryGetValue(nr.path, out old))
                        {
                            RemoveRecordLocked(old);
                            removedCount++;
                        }
                        ImageRecord rep;
                        if (dedupe && !string.IsNullOrEmpty(nr.md5) && _recByMd5.TryGetValue(nr.md5, out rep))
                        {
                            if (MergeRecordAccounts(rep, nr)) upgradedCount++;
                        }
                        continue;
                    }
                    if (_recByPath.TryGetValue(nr.path, out old))
                    {
                        MergeRecordAccounts(nr, old);
                        if (old.mtime == nr.mtime && old.size == nr.size &&
                            string.Equals(old.source, nr.source, StringComparison.Ordinal) &&
                            string.Equals(old.model, nr.model, StringComparison.Ordinal) &&
                            string.Equals(old.prompt, nr.prompt, StringComparison.Ordinal) &&
                            string.Equals(old.sender_qq, nr.sender_qq, StringComparison.Ordinal) &&
                            RecordAccountIds(old).SequenceEqual(RecordAccountIds(nr), StringComparer.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        ReplaceRecordLocked(old, nr);
                        upgradedCount++;
                        continue;
                    }
                    if (dedupe && !string.IsNullOrEmpty(nr.md5) && _recByMd5.TryGetValue(nr.md5, out old))
                    {
                        if (!wasKnown) _dedupedCount++;
                        if (IsBetterImageRecord(nr, old))
                        {
                            if (string.IsNullOrEmpty(nr.sender_qq) && !string.IsNullOrEmpty(old.sender_qq)) { nr.sender_qq = old.sender_qq; nr.sender_name = old.sender_name; nr.group_id = old.group_id; nr.source_kind = old.source_kind; }
                            if (nr.chat_time == 0 && old.chat_time > 0) { nr.chat_time = old.chat_time; nr.display_time = ResolveDisplayTime(nr); }
                            MergeRecordAccounts(nr, old);
                            ReplaceRecordLocked(old, nr);
                            upgradedCount++;
                        }
                        else
                        {
                            if (MergeRecordAccounts(old, nr)) upgradedCount++;
                            if (string.IsNullOrEmpty(old.sender_qq) && !string.IsNullOrEmpty(nr.sender_qq))
                            {
                                bool wasUnmatched = IsUnmatchedAiRecord(old);
                                old.sender_qq = nr.sender_qq;
                                AdjustQqCountLocked(nr.sender_qq, 1);
                                if (wasUnmatched && !IsUnmatchedAiRecord(old)) _unmatchedAiCount = Math.Max(0, _unmatchedAiCount - 1);
                            }
                            if (old.chat_time == 0 && nr.chat_time > 0) { old.chat_time = nr.chat_time; old.display_time = ResolveDisplayTime(old); }
                        }
                        continue;
                    }
                    int reuse;
                    if (_reuseIdByPath.TryGetValue(nr.path, out reuse) && !_recordsById.ContainsKey(reuse)) { nr.id = reuse; _reuseIdByPath.Remove(nr.path); }
                    else if (dedupe && !string.IsNullOrEmpty(nr.md5) && _reuseIdByMd5.TryGetValue(nr.md5, out reuse) && !_recordsById.ContainsKey(reuse)) { nr.id = reuse; _reuseIdByMd5.Remove(nr.md5); }
                    else nr.id = Interlocked.Increment(ref _nextRecordId);
                    _recordsById[nr.id] = nr;
                    _recByPath[nr.path] = nr;
                    if (!string.IsNullOrEmpty(nr.md5)) _recByMd5[nr.md5] = nr;
                    AdjustStatsLocked(nr, 1);
                    addedCount++;
                }
                if (addedCount == 0 && upgradedCount == 0 && removedCount == 0) return;

                _watchAddedTotal += addedCount;
                _watchVersion++;
                var parts = new List<string>();
                if (addedCount > 0) parts.Add("自动收录了 " + addedCount + " 张新图");
                if (upgradedCount > 0) parts.Add(upgradedCount + " 张换成了更优版本");
                if (removedCount > 0) parts.Add(removedCount + " 张已从磁盘删除");
                _lastSyncNotice = string.Join("，", parts.ToArray());
                SyncRecordsListLocked();
                _dataVersion++;
                if (addedCount > 0 || upgradedCount > 0) ScheduleSimIndex(8000); // 新收录的图也补上相似图指纹
                if (addedCount > 0 || upgradedCount > 0 || removedCount > 0) { _simGlobalDirty = _simGlobalMust = true; ScheduleSameView(500); ScheduleAnimIndex(4000); SchedulePrmIndex(6000); } // 新图也识别是不是动图，并重算动图张数
            }

            // 被删除的代表图：同一张图的其它副本（Ori / Thumb）重新参与收录
            if (reevaluate.Count > 0)
            {
                var want = new HashSet<string>(reevaluate, PathComparer);
                List<string> known;
                lock (_stateLock) { known = _knownPaths.ToList(); }
                foreach (string p in known) { string m = ExtractNtqqMd5Key(p); if (m.Length > 0 && want.Contains(m)) _pendingImages[p] = DateTime.UtcNow.AddSeconds(-10); }
            }
#endif
        }

#if MACOS
        private static void NotifyWatcherDeltaLocked(int addedCount, int upgradedCount, int removedCount, List<long> upsertedFileIds)
        {
            if (addedCount == 0 && upgradedCount == 0 && removedCount == 0) return;
            _watchAddedTotal += addedCount;
            _watchVersion++;
            var parts = new List<string>();
            if (addedCount > 0) parts.Add("自动收录了 " + addedCount + " 张新图");
            if (upgradedCount > 0) parts.Add(upgradedCount + " 张换成了更优版本");
            if (removedCount > 0) parts.Add(removedCount + " 张已从磁盘删除");
            _lastSyncNotice = string.Join("，", parts.ToArray());
            _dataVersion++;
            if (addedCount > 0 || upgradedCount > 0)
            {
                ScheduleIncrementalSimIndexMac(upsertedFileIds, 800);
                ScheduleTomatoScan(1000);
            }
            _simGlobalDirty = _simGlobalMust = true;
            ScheduleSameView(500);
            if (upsertedFileIds != null && upsertedFileIds.Count > 0) ScheduleIncrementalAnimIndexMac(upsertedFileIds, 300);
            else ScheduleAnimIndex(500);
            SchedulePrmIndex(6000);
        }

        private static bool ReconcileSubtreeMac(
            string ownerRoot,
            string subtreePath,
            bool isDeleteEvent,
            IReadOnlyList<string> roots,
            IReadOnlyList<AccountDescriptor> accounts,
            bool recursive,
            bool enableStealth,
            bool fastAlpha,
            bool dedupe,
            int activeToken)
        {
            if (string.IsNullOrEmpty(ownerRoot) || string.IsNullOrEmpty(subtreePath) || !IsQqDirectoryWhitelisted(subtreePath))
                return false;

            var totalSw = Stopwatch.StartNew();
            if (HasInaccessibleDirectoryOrAncestor(Path.Combine(subtreePath, "_"), ownerRoot, out string parentDenial))
            {
                HandleWatchPermissionDenied(ownerRoot, parentDenial);
                return false;
            }

            if (!Directory.Exists(subtreePath))
            {
                var phaseSw = Stopwatch.StartNew();
                var stalePaths = SqliteGetPathsUnderSubtreeMac(subtreePath, recursive);
                long delDiffMs = phaseSw.ElapsedMilliseconds;
                if (stalePaths.Count == 0) return false;

                string parentDir = Path.GetDirectoryName(subtreePath);
                if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir) && !CanReadDirectory(parentDir, out string pDenial))
                {
                    HandleWatchPermissionDenied(ownerRoot, pDenial);
                    return false;
                }
                lock (_stateLock) { if (_scanning || activeToken != _scanToken) return false; }

                phaseSw.Restart();
                RecordReconcileWatchTouchedMac(null, stalePaths);
                SqliteApplyWatcherChangesMac(new List<CacheEntry>(), stalePaths, roots, accounts, recursive, dedupe,
                    out int addedCount, out int upgradedCount, out int removedCount, out List<long> upsertedFileIds);
                long publishMs = phaseSw.ElapsedMilliseconds;

                lock (_stateLock)
                {
                    if (_scanning || activeToken != _scanToken) return true;
                    NotifyWatcherDeltaLocked(addedCount, upgradedCount, removedCount, upsertedFileIds);
                }
                LogInfo(string.Format("局部对账完成 {0}：文件 0，新收录 {1}，更新 {2}，移除 {3}，耗时 {4} ms（enumDirsMs=0 enumEntriesMs=0 sqliteDiffMs={5} deleteStaleMs=0 parseMs=0 publishMs={6}）",
                    subtreePath, addedCount, upgradedCount, removedCount, totalSw.ElapsedMilliseconds, delDiffMs, publishMs));
                return true;
            }

            if (!CanReadDirectory(subtreePath, out string subDenial))
            {
                HandleWatchPermissionDenied(ownerRoot, subDenial);
                return false;
            }
            if (!recursive && !string.Equals(NormalizeTrimmedDirMac(Path.GetDirectoryName(subtreePath) ?? ""), NormalizeTrimmedDirMac(ownerRoot), PathComparison))
                return false;

            var sw = Stopwatch.StartNew();
            var failedDirPrefixes = new List<string>();
            var dirs = EnumerateDirsMac(subtreePath, recursive, out bool enumPermissionDenied, out bool enumHadErrors, failedDirPrefixes);
            long enumDirsMs = sw.ElapsedMilliseconds;

            sw.Restart();
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = false,
                RecurseSubdirectories = false,
                AttributesToSkip = 0,
                ReturnSpecialDirectories = false
            };
            var diskDirs = new DirEnumResultMac[dirs.Count];
            if (dirs.Count > 0)
            {
                var enumPo = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Math.Max(2, Environment.ProcessorCount)) };
                System.Threading.Tasks.Parallel.For(0, dirs.Count, enumPo, j =>
                {
                    string dirFull = dirs[j].FullPath;
                    var files = EnumerateSingleDirMac(dirFull, opts, out bool dirCompleted, out bool dirDenied);
                    diskDirs[j] = new DirEnumResultMac
                    {
                        FullPath = dirFull,
                        NormDir = NormalizeTrimmedDirMac(dirFull),
                        Completed = dirCompleted,
                        Denied = dirDenied,
                        Files = files
                    };
                });
            }
            int totalFiles = 0, fileDenied = 0;
            var diskList = new List<DirEnumResultMac>(diskDirs.Length);
            for (int j = 0; j < diskDirs.Length; j++)
            {
                var dr = diskDirs[j];
                if (!dr.Completed) failedDirPrefixes.Add(DirectoryPrefix(dr.FullPath));
                if (dr.Denied) fileDenied++;
                totalFiles += dr.Files.Count;
                diskList.Add(dr);
            }
            long enumEntriesMs = sw.ElapsedMilliseconds;

            if (enumPermissionDenied || fileDenied > 0)
            {
                HandleWatchPermissionDenied(ownerRoot, "局部目录枚举无权限");
                return false;
            }

            int cacheVer = GetTargetCacheVer(enableStealth, fastAlpha);
            var toParse = new List<DiskFileEntry>();
            var oldAiHits = new Dictionary<int, CacheEntry>();
            var deletedPaths = new List<string>();
            bool anyVisibleDelta = false;
            int cacheHits = 0;

            sw.Restart();
            SqliteDiffRootStreamingMac(subtreePath, recursive, diskList, failedDirPrefixes, cacheVer,
                toParse, oldAiHits, deletedPaths, ref anyVisibleDelta, ref cacheHits);
            long sqliteDiffMs = sw.ElapsedMilliseconds;

            if (toParse.Count == 0 && deletedPaths.Count == 0)
            {
                if (totalFiles == 0 && !SqliteHasIndexedDirectoryPrefixMac(subtreePath)) return false;
                return true;
            }

            sw.Restart();
            var parsedItems = new ConcurrentBag<(DiskFileEntry Df, MetaResult Meta)>();
            var vanished = new ConcurrentBag<string>();
            if (toParse.Count > 0)
            {
                var parsePo = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Math.Max(2, Environment.ProcessorCount)) };
                System.Threading.Tasks.Parallel.For(0, toParse.Count, parsePo, idx =>
                {
                    var df = toParse[idx];
                    var meta = ClassifyMetadata(df.FullPath, enableStealth, fastAlpha);
                    oldAiHits.TryGetValue(idx, out var oldCe);
                    if (meta.ReadFailed)
                    {
                        if (meta.AccessDenied)
                        {
                            LogWarn("文件无读取权限，跳过局部对账收录：" + df.FullPath);
                            return;
                        }
                        string pdir = Path.GetDirectoryName(df.FullPath);
                        if (!string.IsNullOrEmpty(pdir) && Directory.Exists(pdir) && !NativeMethods.IsPathPermissionDenied(pdir) && !File.Exists(df.FullPath))
                            vanished.Add(df.FullPath);
                        else
                            _pendingImages[df.FullPath] = DateTime.UtcNow;
                        return;
                    }
                    if (meta.Source == "none" && oldCe != null && oldCe.src != "none")
                    {
                        meta.Source = oldCe.src;
                        meta.Prompt = oldCe.pr ?? "";
                        if (string.IsNullOrEmpty(meta.Model)) meta.Model = oldCe.mdl ?? "";
                    }
                    parsedItems.Add((df, meta));
                });
            }
            long parseMs = sw.ElapsedMilliseconds;

            var confirmedDeletes = new List<string>();
            foreach (string p in deletedPaths)
            {
                if (!File.Exists(p)) confirmedDeletes.Add(p);
            }
            foreach (string p in vanished)
            {
                if (!File.Exists(p)) confirmedDeletes.Add(p);
            }

            var parsedList = parsedItems.ToList();
            var qqMap = parsedList.Count > 0
                ? LoadQqMapForKeys(roots, BuildWantKeysForPaths(parsedList.Select(x => x.Df.FullPath)))
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var newCache = new List<CacheEntry>(parsedList.Count);
            foreach (var item in parsedList)
            {
                string qq = ResolveSenderQq(item.Df.FullPath, item.Meta.Chunks, qqMap);
                newCache.Add(new CacheEntry
                {
                    p = item.Df.FullPath,
                    t = item.Df.Ticks,
                    s = item.Df.Size,
                    v = cacheVer + MetaAlgoStep,
                    mv = CurrentModelVer,
                    src = item.Meta.Source,
                    mdl = item.Meta.Model,
                    pr = item.Meta.Prompt,
                    qq = qq,
                    stDev = item.Df.StDev,
                    stIno = item.Df.StIno
                });
            }

            if (newCache.Count == 0 && confirmedDeletes.Count == 0) return true;
            lock (_stateLock) { if (_scanning || activeToken != _scanToken) return false; }

            sw.Restart();
            RecordReconcileWatchTouchedMac(newCache, confirmedDeletes);
            SqliteApplyWatcherChangesMac(newCache, confirmedDeletes, roots, accounts, recursive, dedupe,
                out int addC, out int upgC, out int remC, out List<long> upsertedIds);
            long pubMs = sw.ElapsedMilliseconds;

            lock (_stateLock)
            {
                if (_scanning || activeToken != _scanToken) return true;
                NotifyWatcherDeltaLocked(addC, upgC, remC, upsertedIds);
            }
            LogInfo(string.Format("局部对账完成 {0}：文件 {1}，新收录 {2}，更新 {3}，移除 {4}，耗时 {5} ms（enumDirsMs={6} enumEntriesMs={7} sqliteDiffMs={8} deleteStaleMs=0 parseMs={9} publishMs={10}）",
                subtreePath, totalFiles, addC, upgC, remC, totalSw.ElapsedMilliseconds,
                enumDirsMs, enumEntriesMs, sqliteDiffMs, parseMs, pubMs));
            return true;
        }
#endif

        // ---------- 增量维护列表（调用方持有 _stateLock） ----------
        // 只改 _recordsById / 路径 / MD5 索引与计数（都是 O(1)），一批改完后用 SyncRecordsListLocked 一次性重建 _records（O(n) 一次）。
        // 以前每张图都在列表里 IndexOf / Remove / Insert(0)，QQ 一次拉一千张原图或清理一万张缓存时会在全局锁里卡很久。
        // _records 的顺序没有含义（查询时都会重新排序），所以直接取 _recordsById.Values。
        private static void SyncRecordsListLocked()
        {
            _records = new List<ImageRecord>(_recordsById.Values);
        }

        private static void RemoveRecordLocked(ImageRecord rec)
        {
            _recordsById.Remove(rec.id);
            _recByPath.Remove(rec.path);
            ImageRecord m;
            if (!string.IsNullOrEmpty(rec.md5) && _recByMd5.TryGetValue(rec.md5, out m) && ReferenceEquals(m, rec)) _recByMd5.Remove(rec.md5);
            AdjustStatsLocked(rec, -1);
        }

        /// <summary>用 nr 顶替 old（同一路径更新，或同一张图换成更优副本）：沿用 old 的 id，前端的勾选 / 选中不会失效。</summary>
        private static void ReplaceRecordLocked(ImageRecord old, ImageRecord nr)
        {
            nr.id = old.id;
            _recordsById[nr.id] = nr;
            if (!string.Equals(old.path, nr.path, PathComparison)) _recByPath.Remove(old.path);
            _recByPath[nr.path] = nr;
            if (!string.IsNullOrEmpty(old.md5)) { ImageRecord m; if (_recByMd5.TryGetValue(old.md5, out m) && ReferenceEquals(m, old)) _recByMd5.Remove(old.md5); }
            if (!string.IsNullOrEmpty(nr.md5)) _recByMd5[nr.md5] = nr;
            AdjustStatsLocked(old, -1);
            AdjustStatsLocked(nr, 1);
        }

        private static void AdjustStatsLocked(ImageRecord r, int delta)
        {
            var stats = new Dictionary<string, int>(_stats);
            int c;
            stats.TryGetValue("all", out c); stats["all"] = Math.Max(0, c + delta);
            stats.TryGetValue(r.source ?? "none", out c); stats[r.source ?? "none"] = Math.Max(0, c + delta);
            _stats = stats; // 换新对象：/api/scan_status 序列化时拿到的是不会再被修改的字典
            if (IsUnmatchedAiRecord(r)) _unmatchedAiCount = Math.Max(0, _unmatchedAiCount + delta);
            if (!string.IsNullOrEmpty(r.sender_qq)) AdjustQqCountLocked(r.sender_qq, delta);
        }

        private static void AdjustQqCountLocked(string qq, int delta)
        {
            int c;
            _qqCounts.TryGetValue(qq, out c);
            c += delta;
            if (c <= 0) _qqCounts.Remove(qq); else _qqCounts[qq] = c;
        }
    }
}
