using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
#if MACOS
using System.IO.Enumeration;
#endif

namespace TiefseeFilterApp
{
    internal static partial class Program
    {
        // === 扫描、无损去重与筛选 ===
#if MACOS
        private sealed class ScanStartSnapshot
        {
            public int Token;
            public int ActiveLibVersion;
            public string LibId = "";
            public string Folder = "";
            public string LibKind = "";
            public List<string> Roots = new List<string>();
            public List<AccountDescriptor> Accounts = new List<AccountDescriptor>();
            public bool Recursive;
            public bool Dedupe;
        }

        private static bool MatchesActiveScanSnapshotLocked(ScanStartSnapshot snap)
        {
            if (snap == null) return true;
            if (snap.Token != _scanToken || snap.ActiveLibVersion != _activeLibraryVersion) return false;
            if (!string.Equals(snap.LibId ?? "", _currentLibraryId ?? "", StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(snap.Folder ?? "", _currentFolder ?? "", PathComparison)) return false;
            if (!string.Equals(snap.LibKind ?? "", _currentLibraryKind ?? "", StringComparison.OrdinalIgnoreCase)) return false;
            if (snap.Recursive != _currentRecursive || snap.Dedupe != _currentDedupe) return false;
            return SameRoots(snap.Roots, _currentRoots);
        }

        private static void StartScan(string folder, bool recursive, bool enableStealth, bool fastAlphaOnly, bool dedupeOriThumb, bool aiOnly = false, bool allowSnapshot = false, List<string> roots = null, string libraryKind = "", string libraryId = "")
#else
        private static void StartScan(string folder, bool recursive, bool enableStealth, bool fastAlphaOnly, bool dedupeOriThumb, bool aiOnly = false)
#endif
        {
            int token;
            bool sameFolder = false;
            WarmLibrary restore = null, stashed = null;
#if MACOS
            ScanStartSnapshot scanSnap = null;
#endif
            CancelSimIndex(); CancelAnimIndex(); CancelMetaRecheck(); CancelPrmIndex(); // 先让后台的相似图索引 / 动图识别 / 无数据重查 / 读参数停下，扫完再接着做
            _animCount = 0; _animDone = 0; _animTotal = 0; Interlocked.Increment(ref _animVersion); // 换图库：动图张数等识别完再显示
            _prmDone = 0; _prmTotal = 0; Interlocked.Increment(ref _phVer);
#if MACOS
            var effectiveRoots = NormalizeDistinctRoots(roots);
            if (effectiveRoots.Count == 0 && !string.IsNullOrEmpty(folder) && Path.IsPathRooted(folder))
                effectiveRoots.Add(NormDir(folder));
            string effectiveKind = (libraryKind ?? "").Trim();
            if (string.Equals(effectiveKind, "qq", StringComparison.OrdinalIgnoreCase)) effectiveKind = "qq_single";
            if (effectiveKind.Length == 0 && string.Equals(folder, AllQqAccountsKey, StringComparison.Ordinal))
                effectiveKind = "qq_all";
            bool isVirtualKind = string.Equals(effectiveKind, "qq_all", StringComparison.OrdinalIgnoreCase)
                || string.Equals(effectiveKind, "qq_multi", StringComparison.OrdinalIgnoreCase);
            string effectiveFolder = (effectiveRoots.Count == 1 && !isVirtualKind && string.IsNullOrWhiteSpace(folder))
                ? effectiveRoots[0]
                : (string.IsNullOrWhiteSpace(folder) ? (effectiveRoots.Count == 1 && !isVirtualKind ? effectiveRoots[0] : AllQqAccountsKey) : folder.Trim());
            var effectiveAccounts = effectiveRoots.Select(ResolveAccountDescriptorForRoot).ToList();
            string effectiveLibId = ComputeLibraryIdForTarget(effectiveKind, effectiveFolder, effectiveRoots, effectiveAccounts.Select(a => a.Id), libraryId);
            folder = effectiveFolder;
#endif
            lock (_stateLock)
            {
                _scanToken++; token = _scanToken;
                _libraryStateVersion++;
                _activeLibraryVersion++;
                sameFolder = !string.IsNullOrEmpty(_currentFolder) && !string.IsNullOrEmpty(folder) &&
                    string.Equals(TrimDirectoryEnd(_currentFolder.Trim()), TrimDirectoryEnd(folder.Trim()), PathComparison)
#if MACOS
                    && SameRoots(_currentRoots, effectiveRoots)
                    && string.Equals(_currentLibraryId, effectiveLibId, StringComparison.OrdinalIgnoreCase)
#endif
                    ;
                // v3.4：切换图库时把刚才那个图库整理好的结果留在内存里 10 分钟；切回来直接显示，再在后台和文件夹对账
                bool sameAsCurrent = SameLibrarySettings(_currentFolder, _currentRecursive, _currentStealth, _currentFastAlpha, _currentDedupe, _currentAiOnly, folder, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb, aiOnly)
#if MACOS
                    && SameRoots(_currentRoots, effectiveRoots)
                    && string.Equals(_currentLibraryKind, effectiveKind, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(_currentLibraryId, effectiveLibId, StringComparison.OrdinalIgnoreCase)
#endif
                    ;
                var w = _warm;
#if MACOS
                if (!sameFolder && !sameAsCurrent && w != null && SameLibrarySettings(w.Folder, w.Recursive, w.Stealth, w.FastAlpha, w.Dedupe, w.AiOnly, folder, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb, aiOnly)
                    && SameRoots(w.Roots, effectiveRoots) && string.Equals(w.Kind, effectiveKind, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(w.LibraryId, effectiveLibId, StringComparison.OrdinalIgnoreCase)) restore = w;
#else
                if (!sameAsCurrent && w != null && SameLibrarySettings(w.Folder, w.Recursive, w.Stealth, w.FastAlpha, w.Dedupe, w.AiOnly, folder, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb, aiOnly)) restore = w;
#endif
                if (!sameAsCurrent)
                {
                    if (!_scanning && !string.IsNullOrEmpty(_currentFolder) && _records.Count > 0
#if MACOS
                        && _records.Count <= 20000
#endif
                       )
                    {
                        stashed = new WarmLibrary
                        {
                            Folder = _currentFolder, Recursive = _currentRecursive, Stealth = _currentStealth, FastAlpha = _currentFastAlpha, Dedupe = _currentDedupe, AiOnly = _currentAiOnly,
#if MACOS
                            LibraryId = _currentLibraryId, Roots = new List<string>(_currentRoots), Kind = _currentLibraryKind, Accounts = new List<AccountDescriptor>(_currentAccounts),
#endif
                            Records = _records, ById = _recordsById, Known = _knownPaths, ByPath = _recByPath, ByMd5 = _recByMd5, Deduped = _dedupedCount, TotalFiles = _total, SavedAt = DateTime.UtcNow
                        };
                        _warm = stashed;
                    }
                    else if (restore != null) _warm = null;
                }
                _currentFolder = folder; _currentRecursive = recursive;
#if MACOS
                _currentLibraryId = effectiveLibId;
                _currentRoots = effectiveRoots;
                _currentLibraryKind = effectiveKind;
                _currentAccounts = effectiveAccounts;
#endif
                _currentStealth = enableStealth; _currentFastAlpha = fastAlphaOnly; _currentDedupe = dedupeOriThumb; _currentAiOnly = aiOnly;
                _total = 0; _done = 0; _scanError = "";
                ResetRecordIndexLocked();
                if (restore != null)
                {
                    _records = restore.Records; _recordsById = restore.ById; _dedupedCount = restore.Deduped;
                    _knownPaths = restore.Known; _recByPath = restore.ByPath; _recByMd5 = restore.ByMd5;
                    _total = _done = restore.TotalFiles > 0 ? restore.TotalFiles : _knownPaths.Count; // 和正常扫描一样：文件数
                    RecountStatsLocked();
                    _scanning = false;
#if MACOS
                    _reconciling = true;
#endif
                    _dataVersion++;
                }
                else
                {
                    _scanning = true; _reconciling = false; _dedupedCount = 0; _unmatchedAiCount = 0;
#if MACOS
                    _currentLibraryKey = "";
                    _macStatsLibKey = "";
                    _macPhFilteredTotal = 0;
                    _macPhFilteredAi = 0;
                    _macPhFilteredTomato = 0;
                    _macPhFilteredAnim = 0;
                    _macPhFilteredBySrc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    _macPhFilteredGenBySrc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    _macTransientRecords.Clear();
                    InvalidateMacRecordCache();
#endif
                    _records = new List<ImageRecord>();
                    _recordsById = new Dictionary<int, ImageRecord>();
                    _qqCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                }
#if MACOS
                scanSnap = new ScanStartSnapshot
                {
                    Token = token,
                    ActiveLibVersion = _activeLibraryVersion,
                    LibId = _currentLibraryId ?? "",
                    Folder = _currentFolder ?? "",
                    LibKind = _currentLibraryKind ?? "",
                    Roots = new List<string>(_currentRoots),
                    Accounts = new List<AccountDescriptor>(_currentAccounts),
                    Recursive = _currentRecursive,
                    Dedupe = _currentDedupe
                };
#endif
            }
            DateTime dummy;
            foreach (var k in _pendingImages.Keys.ToList()) _pendingImages.TryRemove(k, out dummy); // 切目录时丢弃旧目录的待收录新图（审查 S6）
            foreach (var k in _pendingDeletes.Keys.ToList()) _pendingDeletes.TryRemove(k, out dummy);
#if MACOS
            StopImageWatcher();
#else
            UpdateImageWatcher(folder, recursive, _config.auto_watch_images);
#endif
            if (stashed != null) ScheduleWarmRelease(stashed);
            if (restore != null)
            {
                LogInfo("切回 10 分钟内看过的图库，直接显示 " + restore.Records.Count + " 张，后台核对文件夹：" + folder);
                ScheduleSimIndex(15000);
                ScheduleSameView(0);
                ScheduleAnimIndex(3000); ScheduleMetaRecheck(8000);
                SchedulePrmIndex(6000);
#if MACOS
                ThreadPool.QueueUserWorkItem(delegate { VerifyRestoredLibraryMac(scanSnap, folder, effectiveRoots, effectiveAccounts, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb, aiOnly); });
#else
                ThreadPool.QueueUserWorkItem(delegate { VerifyRestoredLibrary(token, folder, recursive); });
#endif
            }
#if MACOS
            else if (allowSnapshot && !sameFolder)
            {
                new Thread(() => RunSnapshotOrScanMac(scanSnap, folder, effectiveRoots, effectiveAccounts, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb, aiOnly))
                {
                    IsBackground = true,
                    Name = "SnapshotScan"
                }.Start();
            }
            else ThreadPool.QueueUserWorkItem(delegate { RunScanMac(scanSnap, folder, effectiveRoots, effectiveAccounts, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb, aiOnly); });
#else
            else ThreadPool.QueueUserWorkItem(delegate { RunScan(token, folder, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb, aiOnly); });
#endif
        }

        // ---------- 记住上一个图库（v3.4）----------
        private sealed class WarmLibrary
        {
            public string Folder; public bool Recursive, Stealth, FastAlpha, Dedupe, AiOnly;
#if MACOS
            public string LibraryId; public List<string> Roots; public string Kind; public List<AccountDescriptor> Accounts;
#endif
            public List<ImageRecord> Records; public Dictionary<int, ImageRecord> ById; public HashSet<string> Known;
            public Dictionary<string, ImageRecord> ByPath, ByMd5; public int Deduped, TotalFiles; public DateTime SavedAt;
        }
        private static WarmLibrary _warm;              // 在 _stateLock 内访问
        private static System.Threading.Timer _warmTimer;
        private const int WarmKeepMinutes = 10;
        private static int _warmKeepSecondsOverride = 0; // 测试用：--warm-seconds=N

        private static bool SameRoots(IReadOnlyList<string> r1, IReadOnlyList<string> r2)
        {
            int c1 = r1 != null ? r1.Count : 0, c2 = r2 != null ? r2.Count : 0;
            if (c1 != c2) return false;
            for (int i = 0; i < c1; i++)
                if (!string.Equals(TrimDirectoryEnd(r1[i]), TrimDirectoryEnd(r2[i]), PathComparison)) return false;
            return true;
        }

        private static bool SameLibrarySettings(string f1, bool r1, bool s1, bool a1, bool d1, bool ai1, string f2, bool r2, bool s2, bool a2, bool d2, bool ai2)
        {
            if (string.IsNullOrEmpty(f1) || string.IsNullOrEmpty(f2)) return false;
            return string.Equals(TrimDirectoryEnd(f1.Trim()), TrimDirectoryEnd(f2.Trim()), PathComparison) && r1 == r2 && s1 == s2 && a1 == a2 && d1 == d2 && ai1 == ai2;
        }

        /// <summary>10 分钟后还没切回来：放掉记住的图库，内存还给系统。</summary>
        private static void ScheduleWarmRelease(WarmLibrary w)
        {
            var old = _warmTimer;
            _warmTimer = new System.Threading.Timer(delegate
            {
                bool released = false;
                lock (_stateLock) { if (ReferenceEquals(_warm, w)) { _warm = null; released = true; } }
                if (released) { LogInfo("记住的图库 " + (_warmKeepSecondsOverride > 0 ? _warmKeepSecondsOverride + " 秒" : WarmKeepMinutes + " 分钟") + "没切回来，已释放：" + w.Folder); ScheduleCompactingGc(w.Records.Count * 2); }
            }, null, _warmKeepSecondsOverride > 0 ? _warmKeepSecondsOverride * 1000 : WarmKeepMinutes * 60 * 1000, System.Threading.Timeout.Infinite);
            if (old != null) { try { old.Dispose(); } catch { } }
        }

        /// <summary>删除图库时：记住的正好是它（或它的上下级）就一起放掉。</summary>
        private static void DropWarmLibraryUnder(string folder, string libraryId = "")
        {
            lock (_stateLock)
            {
                var w = _warm;
                if (w == null) return;
#if MACOS
                if (!string.IsNullOrEmpty(libraryId) && !string.IsNullOrEmpty(w.LibraryId))
                {
                    if (string.Equals(w.LibraryId, libraryId, StringComparison.OrdinalIgnoreCase)) _warm = null;
                    return;
                }
#endif
                string b = DirectoryPrefix((folder ?? "").Trim());
                string a = DirectoryPrefix((w.Folder ?? "").Trim());
                if (a.StartsWith(b, PathComparison) || b.StartsWith(a, PathComparison)) { _warm = null; return; }
#if MACOS
                if (w.Roots != null && w.Roots.Any(r =>
                {
                    string rp = DirectoryPrefix((r ?? "").Trim());
                    return rp.StartsWith(b, PathComparison) || b.StartsWith(rp, PathComparison);
                })) _warm = null;
#endif
            }
        }

        /// <summary>
        /// 切回记住的图库后：在后台和文件夹对账——新增的图补收、修改过的重新读、已经删掉的移除（交给新图监控的同一套处理，记录 id 不变）；
        /// 顺便按最新的来源档案刷新发送者（不在这个图库时可能导入过新的聊天记录）。
        /// </summary>
#if MACOS
        private static void VerifyRestoredLibraryMac(ScanStartSnapshot scanSnap, string folder, List<string> roots, List<AccountDescriptor> accounts, bool recursive, bool enableStealth, bool fastAlphaOnly, bool dedupeOriThumb, bool aiOnly)
        {
            int token = scanSnap.Token;
            try
            {
                SqliteRefreshSourceArchiveMac();
                UpdateImageWatchers(roots, recursive, _config.auto_watch_images);
                ReconcileRootsMac(scanSnap, folder, roots, accounts, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb, aiOnly, false);
            }
            catch (Exception ex)
            {
                LogError("切回图库后台核对", ex);
                lock (_stateLock) { if (token == _scanToken) _reconciling = false; }
            }
        }
#else
        private static void VerifyRestoredLibrary(int token, string folder, bool recursive)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                List<ImageRecord> snapshot;
                lock (_stateLock) { if (token != _scanToken) return; snapshot = new List<ImageRecord>(_records); }
                ApplySourceArchive(snapshot, true);
                lock (_stateLock) { if (token != _scanToken) return; RecountStatsLocked(); _dataVersion++; }

                bool enumPermissionDenied;
                var files = EnumerateImagesSafe(folder, recursive, out enumPermissionDenied);
                if (enumPermissionDenied)
                {
                    HandleWatchPermissionDenied(folder, "目录枚举无权限");
                    return;
                }
                HashSet<string> known;
                var recInfo = new Dictionary<string, long[]>(PathComparer); // 记录自己的修改时间和大小（别的图库这期间可能重读过同一个文件，比缓存更准）
                lock (_stateLock)
                {
                    if (token != _scanToken) return;
                    known = new HashSet<string>(_knownPaths, PathComparer);
                    foreach (var r in _records) recInfo[r.path] = new long[] { r.mtime, r.size };
                }
                var onDisk = new HashSet<string>(PathComparer);
                DateTime ready = DateTime.UtcNow.AddSeconds(-10);
                int added = 0, changed = 0, removed = 0;
                var mine = new List<string>(); var mineDel = new List<string>();
                lock (_cacheFileLock)
                {
                    var mem = EnsureCacheLoadedLocked();
                    foreach (var fi in files)
                    {
                        onDisk.Add(fi.FullName);
                        if (!known.Contains(fi.FullName)) { _pendingImages[fi.FullName] = ready; mine.Add(fi.FullName); added++; continue; }
                        long[] ri;
                        if (recInfo.TryGetValue(fi.FullName, out ri))
                        {
                            if (ri[0] != fi.LastWriteTimeUtc.Ticks || ri[1] != fi.Length) { _pendingImages[fi.FullName] = ready; mine.Add(fi.FullName); changed++; }
                            continue;
                        }
                        CacheEntry ce; // 去重时被合并掉的副本没有记录：和缓存比
                        if (!mem.TryGetValue(fi.FullName, out ce) || ce.t != fi.LastWriteTimeUtc.Ticks || ce.s != fi.Length) { _pendingImages[fi.FullName] = ready; mine.Add(fi.FullName); changed++; }
                    }
                }
                foreach (string p in known) if (!onDisk.Contains(p)) { _pendingDeletes[p] = ready; mineDel.Add(p); removed++; }
                bool switched;
                lock (_stateLock) { switched = token != _scanToken; }
                if (switched)
                {
                    // 这期间又切走了：只撤掉自己加的，不动新图库的监控事件
                    DateTime d;
                    foreach (string k in mine) _pendingImages.TryRemove(k, out d);
                    foreach (string k in mineDel) _pendingDeletes.TryRemove(k, out d);
                    return;
                }
                if (added + changed + removed > 0) FlushPendingImagesNow();
                LogInfo("切回的图库后台核对完成：补收 " + added + "、重新读 " + changed + "、移除 " + removed + "，耗时 " + sw.ElapsedMilliseconds + " ms");
            }
            catch (Exception ex) { LogError("切回图库后台核对", ex); }
        }
#endif

        private static string _scanError = ""; // 最近一次扫描失败的原因（/api/scan_status 返回，审查 S8）

        /// <summary>
        /// 用 DirectoryInfo.EnumerateFiles 枚举：大小与修改时间直接来自目录列表，不再对每个文件单独查询属性
        /// （实测 14.5 万个文件：4.5 秒 → 0.16 秒）。返回大小 > 0 的图片文件。
        /// </summary>
        private static List<FileInfo> EnumerateImagesSafe(string folder, bool recursive)
        {
            bool ignored;
            return EnumerateImagesSafe(folder, recursive, out ignored);
        }

        private static List<FileInfo> EnumerateImagesSafe(string folder, bool recursive, out bool permissionDenied)
        {
            bool ignoredIncomplete;
            return EnumerateImagesSafe(folder, recursive, out permissionDenied, out ignoredIncomplete);
        }

        private static List<FileInfo> EnumerateImagesSafe(string folder, bool recursive, out bool permissionDenied, out bool incomplete)
        {
            // 先找出所有子文件夹（数量少），再多个文件夹同时列文件（v3.4：固态硬盘上快很多，QQ 图库按月份 / Ori / Thumb 正好分成几十个文件夹）
            int denied = 0, errors = 0;
            var dirs = new List<DirectoryInfo>();
            var stack = new Stack<DirectoryInfo>();
            stack.Push(new DirectoryInfo(folder));
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                if (!IsQqDirectoryWhitelisted(dir.FullName)) continue;
#if MACOS
                if (NativeMethods.IsPathPermissionDenied(dir.FullName))
                {
                    Interlocked.Increment(ref denied);
                    LogWarn("枚举目录无权限 " + dir.FullName);
                    continue;
                }
#endif
                if (!recursive) { dirs.Add(dir); continue; }
                bool dirFailed = false;
                try
                {
                    foreach (var sub in dir.EnumerateDirectories())
                    {
#if MACOS
                        if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (sub.Name.StartsWith(TrashStageDirPrefix, StringComparison.Ordinal)) continue;
#endif
                        if (!sub.Name.Equals(ViewDirName, StringComparison.OrdinalIgnoreCase) && IsQqDirectoryWhitelisted(sub.FullName))
                            stack.Push(sub);
                    }
                }
                catch (UnauthorizedAccessException ex) { dirFailed = true; Interlocked.Increment(ref denied); LogWarn("枚举目录无权限 " + dir.FullName + "：" + ex.Message); }
                catch (Exception ex) { dirFailed = true; Interlocked.Increment(ref errors); LogWarn("枚举目录失败 " + dir.FullName + "：" + ex.Message); }
                if (!dirFailed) dirs.Add(dir);
            }
            var parts = new List<FileInfo>[dirs.Count];
            var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Math.Max(2, Environment.ProcessorCount)) };
            Parallel.For(0, dirs.Count, po, i =>
            {
                var local = new List<FileInfo>();
                try
                {
                    if (!IsQqDirectoryWhitelisted(dirs[i].FullName) || !IsQqFilePathWhitelisted(Path.Combine(dirs[i].FullName, "_")))
                    {
                        parts[i] = local;
                        return;
                    }
#if MACOS
                    if (NativeMethods.IsPathPermissionDenied(dirs[i].FullName))
                    {
                        Interlocked.Increment(ref denied);
                        LogWarn("枚举目录无权限 " + dirs[i].FullName);
                        parts[i] = local;
                        return;
                    }
#endif
                    foreach (var fi in dirs[i].EnumerateFiles())
                    {
#if MACOS
                        if (IsAppleDouble(fi.Name) || (fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
#endif
                        string ext = fi.Extension;
#if MACOS
                        if (!string.IsNullOrEmpty(ext) && ImageExts.Contains(ext) && fi.Length > 0) local.Add(fi);
#else
                        if (!string.IsNullOrEmpty(ext) && ImageExts.Contains(ext) && fi.Length > 0 && !IsTrashed(fi.FullName)) local.Add(fi);
#endif
                    }
                }
                catch (UnauthorizedAccessException ex) { Interlocked.Increment(ref denied); LogWarn("枚举目录无权限 " + dirs[i].FullName + "：" + ex.Message); }
                catch (Exception ex) { Interlocked.Increment(ref errors); LogWarn("枚举目录失败 " + dirs[i].FullName + "：" + ex.Message); }
                parts[i] = local;
            });
            permissionDenied = denied > 0;
            incomplete = denied > 0 || errors > 0;
            int total = 0;
            foreach (var p in parts) total += p.Count;
            var list = new List<FileInfo>(total);
            foreach (var p in parts) list.AddRange(p);
            return list;
        }

#if MACOS
        private sealed class ReconcileTelemetrySnapshotMac
        {
            public long FirstQueryableMs;
            public long StatCount;
            public int FilesOpened;
            public int NoneFilesOpened;
            public int FullReprojectCount;
            public long ReconcileMs;
            public int SkippedDirs;
            public int ReconcileSeq;
        }

        private static ReconcileTelemetrySnapshotMac _macReconcileTelemetry = new ReconcileTelemetrySnapshotMac();
        private static int _macReconcileSeq = 0;

        private static Dictionary<string, object> BuildReconcileTelemetryPayloadLocked()
        {
            var t = _macReconcileTelemetry ?? new ReconcileTelemetrySnapshotMac();
            return new Dictionary<string, object>
            {
                { "first_queryable_ms", t.FirstQueryableMs },
                { "stat_count", t.StatCount },
                { "files_opened", t.FilesOpened },
                { "none_files_opened", t.NoneFilesOpened },
                { "full_reproject_count", t.FullReprojectCount },
                { "reconcile_ms", t.ReconcileMs },
                { "skipped_dirs", t.SkippedDirs },
                { "reconcile_seq", t.ReconcileSeq }
            };
        }

        private readonly struct DiskFileEntry
        {
            public readonly string FullPath;
            public readonly long Ticks;
            public readonly long Size;
            public readonly long StDev;
            public readonly long StIno;
            public DiskFileEntry(string fullPath, long ticks, long size, long stDev = 0, long stIno = 0)
            {
                FullPath = fullPath; Ticks = ticks; Size = size; StDev = stDev; StIno = stIno;
            }
        }

        private static DiskFileEntry MakeDiskFileEntryMac(string fullPath, long fallbackTicks, long fallbackSize)
        {
            if (PosixFs.TryLStat(fullPath, out var st, out _) && st.IsRegularFile)
                return new DiskFileEntry(fullPath, st.MtimeTicks, st.Size, st.Dev, st.Ino);
            return new DiskFileEntry(fullPath, fallbackTicks, fallbackSize, 0, 0);
        }

        private static bool IsAppleDoubleSpan(ReadOnlySpan<char> name)
        {
            return name.Length >= 2 && name[0] == '.' && name[1] == '_';
        }

        private static bool IsImageExtSpan(ReadOnlySpan<char> fileName)
        {
            ReadOnlySpan<char> ext = Path.GetExtension(fileName);
            if (ext.Length < 4 || ext.Length > 5) return false;
            return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".jfif", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".avif", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeTrimmedDirMac(string path)
        {
            string t = TrimDirectoryEnd(path);
            return t.Length == 0 ? "/" : t;
        }

        private static long SafeGetDirMtimeUtcTicksMac(string dirFull)
        {
            try { return new DirectoryInfo(dirFull).LastWriteTimeUtc.Ticks; }
            catch { return 0; }
        }

        private static bool IsQqPicMonthLeafDirMac(string dirFull, out string month)
        {
            month = "";
            if (!ParseMacQqDataPath(dirFull, out _, out _, out string dataKind, out month, out string subpath))
                return false;
            if (!string.Equals(dataKind, "pic", StringComparison.Ordinal) || string.IsNullOrEmpty(month) || month.Length != 7)
                return false;
            string sub = (subpath ?? "").TrimEnd('/');
            return string.Equals(sub, month + "/Ori", StringComparison.OrdinalIgnoreCase)
                || string.Equals(sub, month + "/Thumb", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsEligibleImmutableQqPicLeafDirMac(string dirFull, long dirMtimeTicks, long nowUtcTicks, string currentYearMonth)
        {
            if (dirMtimeTicks <= 0) return false;
            if (!IsQqPicMonthLeafDirMac(dirFull, out string month)) return false;
            if (string.CompareOrdinal(month, currentYearMonth) >= 0) return false;
            return nowUtcTicks - dirMtimeTicks >= TimeSpan.TicksPerHour * 24;
        }

        private static List<DirEnumResultMac> EnumerateTreeSinglePassMac(
            string rootFolder,
            bool recursive,
            EnumerationOptions opts,
            ParallelOptions enumPo,
            int token,
            bool allowDirSnapshotSkip,
            int targetCacheVer,
            long nowUtcTicks,
            string currentYearMonth,
            Dictionary<string, DirSnapshotRowMac> dirSnapshots,
            Dictionary<string, int> dbCountsByDir,
            List<string> failedDirPrefixes,
            out int totalFiles,
            out int skippedDirs,
            out bool enumPermissionDenied,
            out bool enumHadErrors,
            out int fileDenied,
            out int fileIncomplete,
            out long statCount)
        {
            totalFiles = 0;
            skippedDirs = 0;
            enumPermissionDenied = false;
            enumHadErrors = false;
            fileDenied = 0;
            fileIncomplete = 0;
            statCount = 0;
            long localStatCount = 0;
            var results = new List<DirEnumResultMac>();
            if (string.IsNullOrEmpty(rootFolder)) return results;

            var seenDirs = new HashSet<string>(PathComparer);
            var currentLevel = new List<string> { rootFolder };
            seenDirs.Add(NormalizeTrimmedDirMac(rootFolder));

            while (currentLevel.Count > 0)
            {
                if (token != _scanToken) return results;
                var slotResults = new (DirEnumResultMac Result, List<string> SubDirs, bool PermDenied, bool HadError, string FailedPrefix)[currentLevel.Count];

                void ProcessDir(int j)
                {
                    if (token != _scanToken) return;
                    string dirFull = currentLevel[j];
                    if (!IsQqDirectoryWhitelisted(dirFull)) return;
                    string normDir = NormalizeTrimmedDirMac(dirFull);
                    if (NativeMethods.IsPathPermissionDenied(dirFull))
                    {
                        LogWarn("枚举目录无权限 " + dirFull);
                        slotResults[j] = (
                            new DirEnumResultMac { FullPath = dirFull, NormDir = normDir, Completed = false, Denied = true },
                            null, true, false, DirectoryPrefix(dirFull));
                        return;
                    }

                    Interlocked.Increment(ref localStatCount);
                    long dirMtimeTicks = SafeGetDirMtimeUtcTicksMac(dirFull);
                    if (allowDirSnapshotSkip
                        && IsEligibleImmutableQqPicLeafDirMac(dirFull, dirMtimeTicks, nowUtcTicks, currentYearMonth)
                        && dirSnapshots != null && dirSnapshots.TryGetValue(normDir, out var snap)
                        && !snap.HasSubdirs
                        && snap.DirMtime == dirMtimeTicks
                        && dbCountsByDir != null
                        && (dbCountsByDir.TryGetValue(normDir, out int dbCnt) ? dbCnt : 0) == snap.FileCount)
                    {
                        slotResults[j] = (
                            new DirEnumResultMac
                            {
                                FullPath = dirFull,
                                NormDir = normDir,
                                Completed = true,
                                Denied = false,
                                SkippedUnchanged = true,
                                SkippedFileCount = snap.FileCount,
                                DirMtime = dirMtimeTicks,
                                HasSubdirs = false,
                                SnapTargetCacheVer = snap.TargetCacheVer,
                                SnapModelVer = snap.ModelVer,
                                Files = new List<DiskFileEntry>(0)
                            },
                            null, false, false, null);
                        return;
                    }

                    bool canContainImages = IsQqFilePathWhitelisted(Path.Combine(dirFull, "_"));
                    var localFiles = new List<DiskFileEntry>();
                    var subDirs = new List<string>();
                    bool dirCompleted = false;
                    bool dirDenied = false;
                    bool dirError = false;
                    try
                    {
                        var enumerable = new FileSystemEnumerable<(bool IsDir, string Path, DiskFileEntry File)>(
                            dirFull,
                            (ref FileSystemEntry entry) => entry.IsDirectory
                                ? (true, entry.ToFullPath(), default(DiskFileEntry))
                                : (false, null, MakeDiskFileEntryMac(entry.ToFullPath(), entry.LastWriteTimeUtc.Ticks, entry.Length)),
                            opts)
                        {
                            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                            {
                                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                                if (entry.IsDirectory) return !entry.FileName.Equals(ViewDirName, StringComparison.OrdinalIgnoreCase) && !entry.FileName.StartsWith(TrashStageDirPrefix, StringComparison.Ordinal);
                                return canContainImages
                                    && !IsAppleDoubleSpan(entry.FileName)
                                    && IsImageExtSpan(entry.FileName)
                                    && entry.Length > 0;
                            }
                        };
                        foreach (var item in enumerable)
                        {
                            if (item.IsDir)
                            {
                                if (IsQqDirectoryWhitelisted(item.Path))
                                    subDirs.Add(item.Path);
                            }
                            else
                            {
                                Interlocked.Increment(ref localStatCount);
                                localFiles.Add(item.File);
                            }
                        }
                        dirCompleted = true;
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        dirDenied = true;
                        LogWarn("枚举目录无权限 " + dirFull + "：" + ex.Message);
                    }
                    catch (Exception ex)
                    {
                        dirError = true;
                        LogWarn("枚举目录失败 " + dirFull + "：" + ex.Message);
                    }

                    bool hasSubdirs = subDirs.Count > 0;
                    slotResults[j] = (
                        new DirEnumResultMac
                        {
                            FullPath = dirFull,
                            NormDir = normDir,
                            Completed = dirCompleted,
                            Denied = dirDenied,
                            SkippedUnchanged = false,
                            SkippedFileCount = 0,
                            DirMtime = dirMtimeTicks,
                            HasSubdirs = hasSubdirs,
                            Files = dirCompleted ? localFiles : new List<DiskFileEntry>(0)
                        },
                        (dirCompleted && recursive && hasSubdirs) ? subDirs : null,
                        dirDenied,
                        dirError,
                        dirCompleted ? null : DirectoryPrefix(dirFull));
                }

                if (currentLevel.Count == 1)
                    ProcessDir(0);
                else
                    Parallel.For(0, currentLevel.Count, enumPo, ProcessDir);

                if (token != _scanToken) return results;
                var nextLevel = new List<string>();
                for (int j = 0; j < slotResults.Length; j++)
                {
                    var slot = slotResults[j];
                    if (slot.PermDenied)
                    {
                        enumPermissionDenied = true;
                        if (slot.Result != null && slot.Result.Denied) fileDenied++;
                    }
                    if (slot.HadError) enumHadErrors = true;
                    if (!string.IsNullOrEmpty(slot.FailedPrefix)) failedDirPrefixes?.Add(slot.FailedPrefix);
                    var dr = slot.Result;
                    if (dr != null)
                    {
                        if (!dr.Completed) fileIncomplete++;
                        if (dr.SkippedUnchanged)
                        {
                            skippedDirs++;
                            totalFiles += dr.SkippedFileCount;
                        }
                        else
                        {
                            totalFiles += dr.Files.Count;
                        }
                        results.Add(dr);
                    }
                    if (slot.SubDirs != null)
                    {
                        for (int k = 0; k < slot.SubDirs.Count; k++)
                        {
                            string sd = slot.SubDirs[k];
                            string nsd = NormalizeTrimmedDirMac(sd);
                            if (seenDirs.Add(nsd)) nextLevel.Add(sd);
                        }
                    }
                }
                currentLevel = nextLevel;
            }
            statCount = localStatCount;
            return results;
        }

        private static List<(string FullPath, bool IsLeaf)> EnumerateDirsMac(string folder, bool recursive, out bool permissionDenied, out bool hadErrors, List<string> failedDirPrefixes)
        {
            int denied = 0, errors = 0;
            var dirs = new List<(string FullPath, bool IsLeaf)>();
            var stack = new Stack<DirectoryInfo>();
            stack.Push(new DirectoryInfo(folder));
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                if (!IsQqDirectoryWhitelisted(dir.FullName)) continue;
                if (NativeMethods.IsPathPermissionDenied(dir.FullName))
                {
                    Interlocked.Increment(ref denied);
                    failedDirPrefixes?.Add(DirectoryPrefix(dir.FullName));
                    LogWarn("枚举目录无权限 " + dir.FullName);
                    continue;
                }
                bool hasSub = false;
                bool dirFailed = false;
                if (recursive)
                {
                    try
                    {
                        foreach (var sub in dir.EnumerateDirectories())
                        {
                            if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            if (!sub.Name.Equals(ViewDirName, StringComparison.OrdinalIgnoreCase) && IsQqDirectoryWhitelisted(sub.FullName))
                            {
                                hasSub = true;
                                stack.Push(sub);
                            }
                        }
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        dirFailed = true;
                        Interlocked.Increment(ref denied);
                        failedDirPrefixes?.Add(DirectoryPrefix(dir.FullName));
                        LogWarn("枚举目录无权限 " + dir.FullName + "：" + ex.Message);
                    }
                    catch (Exception ex)
                    {
                        dirFailed = true;
                        Interlocked.Increment(ref errors);
                        failedDirPrefixes?.Add(DirectoryPrefix(dir.FullName));
                        LogWarn("枚举目录失败 " + dir.FullName + "：" + ex.Message);
                    }
                }
                if (!dirFailed) dirs.Add((dir.FullName, !recursive || !hasSub));
            }
            permissionDenied = denied > 0;
            hadErrors = errors > 0;
            return dirs;
        }

        private static List<DiskFileEntry> EnumerateSingleDirMac(string dirFull, EnumerationOptions opts, out bool completed, out bool permissionDenied)
        {
            completed = false;
            permissionDenied = false;
            var local = new List<DiskFileEntry>();
            if (!IsQqDirectoryWhitelisted(dirFull) || !IsQqFilePathWhitelisted(Path.Combine(dirFull, "_")))
            {
                completed = true;
                return local;
            }
            if (NativeMethods.IsPathPermissionDenied(dirFull))
            {
                permissionDenied = true;
                LogWarn("枚举目录无权限 " + dirFull);
                return local;
            }
            try
            {
                var enumerable = new FileSystemEnumerable<DiskFileEntry>(
                    dirFull,
                    (ref FileSystemEntry entry) => MakeDiskFileEntryMac(entry.ToFullPath(), entry.LastWriteTimeUtc.Ticks, entry.Length),
                    opts)
                {
                    ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                        !entry.IsDirectory
                        && !IsAppleDoubleSpan(entry.FileName)
                        && IsImageExtSpan(entry.FileName)
                        && (entry.Attributes & FileAttributes.ReparsePoint) == 0
                        && entry.Length > 0
                };
                foreach (var item in enumerable) local.Add(item);
                completed = true;
            }
            catch (UnauthorizedAccessException ex) { permissionDenied = true; LogWarn("枚举目录无权限 " + dirFull + "：" + ex.Message); }
            catch (Exception ex) { LogWarn("枚举目录失败 " + dirFull + "：" + ex.Message); }
            return local;
        }
#endif

        // ---------- 元数据缓存 ----------
        // 常驻内存：首次用到时从 jsonl 读入一次，之后追加 / 压缩都同步更新内存，重扫不再重新解析整个文件。
        // 所有读写都在 _cacheFileLock 内进行；扫描线程拿到的是副本，可无锁并发读取。
        // 2026-12-02（审查 D1 / D3 / P2 / P4）：
        //  · 读到一半出错 → 本次运行禁止压缩（只追加），绝不用不完整的内存覆盖整份缓存；
        //  · 压缩改为写临时文件 + 原子替换，且只在重复行明显多时才做（以前只要 1 个新文件就重写 257MB）；
        //  · 手写解析器载入（原 9~10 秒）。
#if MACOS
        private static void AppendCacheEntries(IEnumerable<CacheEntry> entries)
        {
            SqliteUpsertEntries(entries);
        }
#else
        private static Dictionary<string, CacheEntry> _cacheMem;
        private static bool _cacheLoadIncomplete = false; // 载入不完整：禁止压缩
        private static int _cacheLoadedCount = 0;         // 载入时的条目数（压缩前的安全检查）
        private static long _cacheFileLines = 0;          // 文件里的行数（含被覆盖的旧行），用于判断是否值得压缩

        private static Dictionary<string, CacheEntry> EnsureCacheLoadedLocked()
        {
            if (_cacheMem != null) return _cacheMem;
            var sw = Stopwatch.StartNew();
            int initCap = 1024;
            string loadPath = CachePath;
            // 正式缓存不存在但上次压缩留下了完整的 .tmp（替换前被结束）：用它
            if (!File.Exists(loadPath) && File.Exists(CachePath + ".tmp"))
            {
                try { File.Move(CachePath + ".tmp", CachePath); LogWarn("缓存文件缺失，已用上次压缩留下的临时文件恢复"); } catch (Exception ex) { LogError("用临时文件恢复缓存失败", ex); loadPath = CachePath + ".tmp"; }
            }
            try { if (File.Exists(loadPath)) initCap = Math.Min(262144, Math.Max(1024, (int)(new FileInfo(loadPath).Length / 240))); } catch { }
            var dict = new Dictionary<string, CacheEntry>(initCap, PathComparer);
            int bad = 0, fallback = 0; long lines = 0;
            if (File.Exists(loadPath))
            {
                JavaScriptSerializer jss = null;
                var sb = new StringBuilder(256);
                try
                {
                    using (var fs = new FileStream(loadPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20))
                    using (var reader = new StreamReader(fs, Encoding.UTF8, true, 1 << 20))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (line.Length == 0) continue;
                            lines++;
                            CacheEntry ce = null;
                            try { ce = ParseCacheLineFast(line, sb); } catch { ce = null; }
                            if (ce == null && !string.IsNullOrWhiteSpace(line))
                            {
                                try
                                {
                                    if (jss == null) jss = NewJson();
                                    ce = jss.Deserialize<CacheEntry>(line);
                                    if (ce != null) { fallback++; if (ce.src == null) ce.src = "none"; if (ce.mdl == null) ce.mdl = ""; if (ce.pr == null) ce.pr = ""; if (ce.qq == null) ce.qq = ""; ce.src = string.Intern(ce.src); }
                                }
                                catch { bad++; }
                            }
                            if (ce != null && !string.IsNullOrEmpty(ce.p)) dict[ce.p] = ce;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _cacheLoadIncomplete = true;
                    LogError("读取缓存文件中途出错（已读 " + dict.Count + " 条），本次运行只追加、不压缩，以免覆盖完整缓存", ex);
                    AddDataWarning("cache", "缓存文件没能完整读取（可能被其它程序占用），本次运行部分图片会重新解析；缓存文件本身不会被覆盖。");
                }
            }
            _cacheMem = dict;
            _cacheLoadedCount = dict.Count;
            _cacheFileLines = lines;
            LogInfo("缓存已载入内存：" + dict.Count + " 条（文件 " + lines + " 行" + (fallback > 0 ? "，兜底解析 " + fallback : "") + (bad > 0 ? "，跳过损坏行 " + bad : "") + "），耗时 " + sw.ElapsedMilliseconds + " ms，托管内存 " + (GC.GetTotalMemory(false) >> 20) + " MB");
            return dict;
        }

        /// <summary>返回缓存副本（首次调用时才读文件）。</summary>
        private static Dictionary<string, CacheEntry> LoadCache()
        {
            lock (_cacheFileLock) { return new Dictionary<string, CacheEntry>(EnsureCacheLoadedLocked(), PathComparer); }
        }

        private static void AppendCacheEntries(IEnumerable<CacheEntry> entries)
        {
            var list = entries.Where(ce => ce != null && !string.IsNullOrEmpty(ce.p)).ToList();
            if (list.Count == 0) return;
            lock (_cacheFileLock)
            {
                var mem = EnsureCacheLoadedLocked();
                var sb = new StringBuilder(512);
                try
                {
                    // 上次被强制结束时最后一行可能没写完（没有换行）：先补一个换行，避免新行接在半截行后面一起损坏
                    bool needNewline = !EndsWithNewline(CachePath);
                    using (var fs = new FileStream(CachePath, FileMode.Append, FileAccess.Write, FileShare.Read, 65536))
                    using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
                    {
                        if (needNewline) sw.WriteLine();
                        foreach (var ce in list) sw.WriteLine(SerializeCacheEntry(ce, sb));
                    }
                    _cacheFileLines += list.Count;
                }
                catch (Exception ex) { LogError("追加缓存失败", ex); }
                foreach (var ce in list) mem[ce.p] = ce;
            }
        }

        /// <summary>重复行（被新结果覆盖的旧行）超过 30% 或 5 万行时才压缩。</summary>
        private static void MaybeCompactCacheFile()
        {
            long lines; int count;
            lock (_cacheFileLock) { EnsureCacheLoadedLocked(); lines = _cacheFileLines; count = _cacheMem.Count; }
            long waste = lines - count;
            if (waste > 50000 || waste > count * 0.3) CompactCacheFile();
        }

        /// <summary>把内存中的最新缓存整体重写为 jsonl（去掉被覆盖的旧行）：写临时文件、刷盘、原子替换。返回是否写成功。</summary>
        private static bool CompactCacheFile()
        {
            lock (_cacheFileLock)
            {
                var mem = EnsureCacheLoadedLocked();
                if (_cacheLoadIncomplete) { LogWarn("缓存载入不完整，跳过压缩"); return false; }
                if (mem.Count < _cacheLoadedCount) { LogWarn("内存缓存条数（" + mem.Count + "）少于载入时（" + _cacheLoadedCount + "），拒绝压缩"); return false; }
                string tmp = CachePath + ".tmp";
                var sw0 = Stopwatch.StartNew();
                var sb = new StringBuilder(512);
                try
                {
                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                    {
                        using (var sw = new StreamWriter(fs, new UTF8Encoding(false), 1 << 20))
                        {
                            foreach (var ce in mem.Values) sw.WriteLine(SerializeCacheEntry(ce, sb));
                            sw.Flush();
                            fs.Flush(true);
                        }
                    }
                    ReplaceFileAtomic(tmp, CachePath, false);
                    _cacheFileLines = mem.Count;
                    LogInfo("缓存文件已压缩：" + mem.Count + " 条，耗时 " + sw0.ElapsedMilliseconds + " ms");
                    return true;
                }
                catch (Exception ex) { LogError("压缩缓存文件失败（原缓存文件未改动）", ex); return false; }
            }
        }
#endif

        private static bool EndsWithNewline(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length == 0) return true;
                    fs.Seek(-1, SeekOrigin.End);
                    return fs.ReadByte() == '\n';
                }
            }
            catch { return true; }
        }

        // ---------- 记录构建 ----------
        /// <summary>填好记录的提示词 / 模型及其搜索用小写文本。小写文本与原文相同（全是小写）时共用同一个字符串，省内存（审查 P1）。</summary>
        private static void SetRecordText(ImageRecord r, string source, string model, string prompt)
        {
            r.source = string.Intern(string.IsNullOrEmpty(source) ? "none" : source);
            model = model ?? "";
            r.model = model.Length == 0 ? "" : string.Intern(model);
            r.model_lower = model.Length == 0 ? "" : string.Intern(LowerShared(model));
            r.prompt = prompt ?? "";
            int negStart;
            r.prompt_lower = BuildSearchLower(r.prompt, out negStart);
            r.neg_start = negStart;
        }

        private static string LowerShared(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            for (int i = 0; i < s.Length; i++) { char c = s[i]; if (char.ToLowerInvariant(c) != c) return s.ToLowerInvariant(); }
            return s;
        }

        /// <summary>
        /// 搜索用文本：正向在前；能识别出负向时以 \u0001 分隔接在后面，negStart 为负向起点（审查 S5）。
        /// NAI：第一行以「[UC] 」开头的行之后都是负向（含 [角色N 负向]）；A1111：「Negative prompt:」到「Steps:」之间是负向（参数行算正向）。
        /// ComfyUI：识别脚本按主采样器写出同样的「[UC] 」行；没有时整段都算正向。
        /// </summary>
        private static string BuildSearchLower(string prompt, out int negStart)
        {
            negStart = -1;
            if (string.IsNullOrEmpty(prompt)) return "";
            string pos = prompt, neg = "";
            int uc = FindLineStart(prompt, "[UC] ", 0);
            if (uc >= 0) { pos = prompt.Substring(0, uc); neg = prompt.Substring(uc + 5); }
            else
            {
                const string negMark = "Negative prompt:";
                int ni = FindLineStart(prompt, negMark, 0);
                if (ni >= 0)
                {
                    pos = prompt.Substring(0, ni);
                    string rest = prompt.Substring(ni + negMark.Length);
                    int st = FindLineStart(rest, "Steps: ", 0);
                    if (st >= 0) { neg = rest.Substring(0, st); pos = pos + "\n" + rest.Substring(st); }
                    else neg = rest;
                }
            }
            if (neg.Trim().Length == 0) return LowerShared(pos.Length == prompt.Length ? prompt : pos);
            string combined = LowerShared(pos + "\u0001" + neg);
            negStart = pos.Length + 1;
            return combined;
        }

        private static int FindLineStart(string text, string marker, int from)
        {
            int idx = from;
            while ((idx = text.IndexOf(marker, idx, StringComparison.Ordinal)) >= 0)
            {
                if (idx == 0 || text[idx - 1] == '\n') return idx;
                idx++;
            }
            return -1;
        }

        private static ImageRecord NewRecordFromCache(FileInfo fi, CacheEntry ce, string qq)
        {
            var r = new ImageRecord
            {
                path = string.Equals(ce.p, fi.FullName, StringComparison.Ordinal) ? ce.p : fi.FullName, // 与缓存共用同一个路径字符串
                name = fi.Name, sender_qq = string.IsNullOrEmpty(qq) ? "" : string.Intern(qq),
                origin_tag = string.Intern(GetOriginTag(fi.FullName)), mtime = fi.LastWriteTimeUtc.Ticks, size = fi.Length
            };
            r.md5 = ExtractNtqqMd5Key(r.path);
            string pr = ce.pr ?? "";
            if (ce.lower != null && ReferenceEquals(ce.lowerFor, pr))
            {
                // 这条缓存上次已经整理过搜索文本：直接用（v3.4，33 万张图省约 1 秒）
                r.source = string.Intern(string.IsNullOrEmpty(ce.src) ? "none" : ce.src);
                string model = ce.mdl ?? "";
                r.model = model.Length == 0 ? "" : string.Intern(model);
                r.model_lower = model.Length == 0 ? "" : string.Intern(LowerShared(model));
                r.prompt = pr; r.prompt_lower = ce.lower; r.neg_start = ce.negStart;
            }
            else
            {
                SetRecordText(r, ce.src, ce.mdl, pr);
                ce.lower = r.prompt_lower; ce.negStart = r.neg_start; ce.lowerFor = pr;
            }
            r.display_time = ResolveDisplayTime(r);
            return r;
        }

        private static ImageRecord NewRecordFromMeta(FileInfo fi, MetaResult meta, string qq)
        {
            var r = new ImageRecord
            {
                path = fi.FullName, name = fi.Name, sender_qq = string.IsNullOrEmpty(qq) ? "" : string.Intern(qq),
                origin_tag = string.Intern(GetOriginTag(fi.FullName)), mtime = fi.LastWriteTimeUtc.Ticks, size = fi.Length
            };
            r.md5 = ExtractNtqqMd5Key(r.path);
            SetRecordText(r, meta.Source, meta.Model, meta.Prompt);
            r.display_time = ResolveDisplayTime(r);
            return r;
        }

        private static bool IsPngExtension(string path)
        {
            return !string.IsNullOrEmpty(path) && path.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsStealthExtension(string path)
        {
            return !string.IsNullOrEmpty(path) && (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsCacheHitValues(string path, long cachedTicks, long cachedSize, int cachedVer, int cachedModelVer, string cachedSrc, long ticks, long size, int targetCacheVer)
        {
            if (cachedTicks != ticks || cachedSize != size) return false;
            if (!string.Equals(cachedSrc, "none", StringComparison.Ordinal)) return cachedModelVer >= RequiredModelVerForSource(cachedSrc);
            int effectiveTarget = IsStealthExtension(path) ? targetCacheVer : CacheVerNoStealth;
            return NoneMode(cachedVer) >= effectiveTarget;
        }

        /// <summary>缓存是否可直接使用（文件未变且解析版本够新）。</summary>
        private static bool IsCacheHit(CacheEntry ce, long ticks, long size, int targetCacheVer)
        {
            if (ce == null) return false;
            return IsCacheHitValues(ce.p, ce.t, ce.s, ce.v, ce.mv, ce.src, ticks, size, targetCacheVer);
        }

#if MACOS
        private static ImageRecord NewRecordFromDiskEntry(DiskFileEntry df, MetaResult meta, string qq)
        {
            var r = new ImageRecord
            {
                path = df.FullPath,
                name = Path.GetFileName(df.FullPath) ?? "",
                sender_qq = string.IsNullOrEmpty(qq) ? "" : string.Intern(qq),
                origin_tag = string.Intern(GetOriginTag(df.FullPath)),
                mtime = df.Ticks,
                size = df.Size
            };
            r.md5 = ExtractNtqqMd5Key(r.path);
            SetRecordText(r, meta.Source, meta.Model, meta.Prompt);
            r.display_time = ResolveDisplayTime(r);
            return r;
        }

        private static void RunSnapshotOrScanMac(ScanStartSnapshot scanSnap, string folder, List<string> roots, List<AccountDescriptor> accounts, bool recursive, bool enableStealth, bool fastAlphaOnly, bool dedupeOriThumb, bool aiOnly)
        {
            int token = scanSnap.Token;
            try
            {
                var sw = Stopwatch.StartNew();
                if (!SqliteTryLoadLibrarySnapshotMac(scanSnap, out int resultCount, out int totalFiles, out int deduped, out bool snapshotReprojected))
                {
                    lock (_stateLock) { if (!MatchesActiveScanSnapshotLocked(scanSnap)) return; }
                    RunScanMac(scanSnap, folder, roots, accounts, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb, aiOnly);
                    return;
                }
                long firstQueryableMs = sw.ElapsedMilliseconds;
                lock (_stateLock)
                {
                    if (!MatchesActiveScanSnapshotLocked(scanSnap)) return;
                    _records.Clear();
                    _recordsById.Clear();
                    _dedupedCount = deduped;
                    _total = _done = totalFiles > 0 ? totalFiles : resultCount;
                    _scanning = false; _reconciling = true; _dataVersion++;
                }
                LogInfo(string.Format("快速载入缓存快照 {0}：结果 {1} 张，耗时 {2} ms（first_queryable_ms={2}），开始后台对账",
                    folder, resultCount, firstQueryableMs));
                UpdateImageWatchers(roots, recursive, _config.auto_watch_images);
                ScheduleAnimIndex(500);
                ScheduleTomatoScan(1000);
                ScheduleSameView(0);
                ReconcileRootsMac(scanSnap, folder, roots, accounts, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb, aiOnly, false, firstQueryableMs, snapshotReprojected ? 1 : 0);
            }
            catch (Exception ex)
            {
                LogError("载入缓存快照失败 " + folder, ex);
                lock (_stateLock) { if (!MatchesActiveScanSnapshotLocked(scanSnap)) return; }
                RunScanMac(scanSnap, folder, roots, accounts, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb, aiOnly);
            }
        }

        private static void RunScanMac(ScanStartSnapshot scanSnap, string folder, List<string> roots, List<AccountDescriptor> accounts, bool recursive, bool enableStealth, bool fastAlphaOnly, bool dedupeOriThumb, bool aiOnly)
        {
            int token = scanSnap.Token;
            if (token == _scanToken && _running)
                UpdateImageWatchers(roots, recursive, _config.auto_watch_images);
            ReconcileRootsMac(scanSnap, folder, roots, accounts, recursive, enableStealth, fastAlphaOnly, dedupeOriThumb, aiOnly, true, -1, 0);
        }

        private static void ReconcileRootsMac(ScanStartSnapshot scanSnap, string folder, List<string> roots, List<AccountDescriptor> accounts, bool recursive, bool enableStealth, bool fastAlphaOnly, bool dedupeOriThumb, bool aiOnly, bool isInitialScan, long initialFirstQueryableMs = -1, int initialFullReprojectCount = 0)
        {
            int token = scanSnap.Token;
            var scanWatch = Stopwatch.StartNew();
            var watchTouched = new ConcurrentDictionary<string, (long Mtime, long Size, bool Deleted)>(PathComparer);
            lock (_stateLock)
            {
                if (token != _scanToken) return;
                _activeReconcileWatchTouched = watchTouched;
            }
            try
            {
                if (!isInitialScan)
                {
                    int delayMs;
                    if (int.TryParse(Environment.GetEnvironmentVariable("KOKOMI_TEST_RECONCILE_DELAY_MS"), out delayMs) && delayMs > 0)
                    {
                        int waited = 0;
                        while (waited < delayMs && token == _scanToken && _running)
                        {
                            int step = Math.Min(50, delayMs - waited);
                            Thread.Sleep(step);
                            waited += step;
                        }
                        if (token != _scanToken || !_running) return;
                    }
                }

                int targetCacheVer = GetTargetCacheVer(enableStealth, fastAlphaOnly);
                var toParse = new List<DiskFileEntry>();
                var oldAiHits = new Dictionary<int, CacheEntry>();
                var cachedNoneIndices = new HashSet<int>();
                var deletedPaths = new List<string>();
                var affectedPathsForReproject = new HashSet<string>(PathComparer);
                var scannedRoots = new List<string>();
                bool anyVisibleDelta = false;
                int cacheHits = 0;
                int totalFiles = 0;
                int deniedRoots = 0;
                long statCount = 0;
                int filesOpened = 0;
                int noneFilesOpened = 0;
                int fullReprojectCount = initialFullReprojectCount;
                long enumDirsMs = 0;
                long enumEntriesMs = 0;
                long sqliteDiffMs = 0;
                long deleteStaleMs = 0;
                long parseMs = 0;
                long publishMs = 0;
                var phaseSw = new Stopwatch();

                var opts = new EnumerationOptions
                {
                    IgnoreInaccessible = false,
                    RecurseSubdirectories = false,
                    AttributesToSkip = 0,
                    ReturnSpecialDirectories = false
                };
                var enumPo = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Math.Max(2, Environment.ProcessorCount)) };
                bool allowDirSnapshotSkip = !isInitialScan;
                long nowUtcTicks = DateTime.UtcNow.Ticks;
                string currentYearMonth = DateTime.Now.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
                int skippedDirs = 0;
                var cleanLeafCandidates = new List<(DirEnumResultMac Dir, Dictionary<string, DirSnapshotRowMac> ExistingSnaps)>();
                var skippedSnapshotRefreshCandidates = new List<DirEnumResultMac>();
                var snapshotDeleteSet = new HashSet<string>(PathComparer);
                var dirsMutatedInDb = new HashSet<string>(PathComparer);
                var dirtySnapshotDirs = new ConcurrentDictionary<string, byte>(PathComparer);

                foreach (string root in roots)
                {
                    if (token != _scanToken) return;
                    if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;

                    phaseSw.Restart();
                    SqliteLoadDirStateUnderRootMac(root, recursive, allowDirSnapshotSkip, out var dirSnapshots, out var dbCountsByDir);
                    sqliteDiffMs += phaseSw.ElapsedMilliseconds;

                    var failedDirPrefixes = new List<string>();
                    phaseSw.Restart();
                    var diskList = EnumerateTreeSinglePassMac(
                        root, recursive, opts, enumPo, token,
                        allowDirSnapshotSkip, targetCacheVer, nowUtcTicks, currentYearMonth,
                        dirSnapshots, dbCountsByDir, failedDirPrefixes,
                        out int rootFiles, out int rootSkippedDirs,
                        out bool enumPermissionDenied, out bool enumHadErrors,
                        out int fileDenied, out int fileIncomplete,
                        out long rootStatCount);
                    enumEntriesMs += phaseSw.ElapsedMilliseconds;
                    statCount += rootStatCount;
                    if (token != _scanToken) return;

                    totalFiles += rootFiles;
                    skippedDirs += rootSkippedDirs;

                    bool rootPermissionDenied = enumPermissionDenied || fileDenied > 0;
                    bool rootAnyIncomplete = rootPermissionDenied || enumHadErrors || fileIncomplete > 0;

                    if (rootPermissionDenied)
                    {
                        HandleWatchPermissionDenied(root, "目录枚举无权限");
                        if (rootFiles == 0) deniedRoots++;
                    }
                    if (!(rootFiles == 0 && rootPermissionDenied))
                    {
                        phaseSw.Restart();
                        int prevToParseCount = toParse.Count;
                        int prevDeletedCount = deletedPaths.Count;
                        SqliteDiffRootStreamingMac(root, recursive, diskList, failedDirPrefixes, targetCacheVer,
                            toParse, oldAiHits, deletedPaths, ref anyVisibleDelta, ref cacheHits,
                            cachedNoneIndices, ref statCount);
                        sqliteDiffMs += phaseSw.ElapsedMilliseconds;
                        if (!rootAnyIncomplete)
                            scannedRoots.Add(root);

                        for (int k = prevToParseCount; k < toParse.Count; k++)
                        {
                            string dp = NormalizeTrimmedDirMac(Path.GetDirectoryName(toParse[k].FullPath) ?? "");
                            if (!string.IsNullOrEmpty(dp)) dirsMutatedInDb.Add(dp);
                        }
                        for (int k = prevDeletedCount; k < deletedPaths.Count; k++)
                        {
                            string dp = ComputeDirPathMac(deletedPaths[k]);
                            if (!string.IsNullOrEmpty(dp)) dirsMutatedInDb.Add(dp);
                        }

                        var diskNormDirs = new HashSet<string>(PathComparer);
                        for (int j = 0; j < diskList.Count; j++)
                        {
                            var dr = diskList[j];
                            if (dr == null) continue;
                            if (!string.IsNullOrEmpty(dr.NormDir)) diskNormDirs.Add(dr.NormDir);
                            if (dr.SkippedUnchanged)
                            {
                                if (!dr.HadMembershipDelta && (dr.HadStaleRefresh || dr.SnapModelVer != CurrentModelVer || dr.SnapTargetCacheVer != targetCacheVer))
                                    skippedSnapshotRefreshCandidates.Add(dr);
                                continue;
                            }
                            if (!dr.Completed || dr.Denied) continue;
                            if (IsQqPicMonthLeafDirMac(dr.FullPath, out string leafMonth))
                            {
                                if (!dr.HasSubdirs && string.CompareOrdinal(leafMonth, currentYearMonth) < 0 && dr.DirMtime > 0)
                                    cleanLeafCandidates.Add((dr, dirSnapshots));
                                else if (dirSnapshots.ContainsKey(dr.NormDir))
                                    snapshotDeleteSet.Add(dr.NormDir);
                            }
                            else if (dirSnapshots.ContainsKey(dr.NormDir))
                            {
                                snapshotDeleteSet.Add(dr.NormDir);
                            }
                        }
                        if (dirSnapshots.Count > 0)
                        {
                            List<(string Prefix, string Trimmed)> failedBounds = null;
                            if (failedDirPrefixes.Count > 0)
                            {
                                failedBounds = new List<(string Prefix, string Trimmed)>(failedDirPrefixes.Count);
                                for (int k = 0; k < failedDirPrefixes.Count; k++)
                                {
                                    string fp = failedDirPrefixes[k];
                                    if (!string.IsNullOrEmpty(fp)) failedBounds.Add((fp, NormalizeTrimmedDirMac(fp)));
                                }
                            }
                            foreach (string snapDir in dirSnapshots.Keys)
                            {
                                if (!diskNormDirs.Contains(snapDir) && !IsDirUnderFailedPrefixesMac(snapDir, failedBounds))
                                    snapshotDeleteSet.Add(snapDir);
                            }
                        }
                    }
                }
                long enumMs = enumDirsMs + enumEntriesMs;
                if (token != _scanToken) return;

                if (totalFiles == 0 && deniedRoots > 0 && deniedRoots == roots.Count)
                {
                    lock (_stateLock)
                    {
                        if (token != _scanToken) return;
                        _total = 0; _done = 0;
                        _scanError = PermissionDeniedGuidance();
                        _scanning = false; _reconciling = false; _dataVersion++;
                    }
                    return;
                }

                if (isInitialScan)
                {
                    lock (_stateLock) { if (token != _scanToken) return; _total = totalFiles; }
                }

                int toParseCount = toParse.Count;
                if (token != _scanToken) return;

                if (isInitialScan && cacheHits > 0) Interlocked.Add(ref _done, cacheHits);
                int deletedCount = 0;
                if (deletedPaths.Count > 0)
                {
                    deletedPaths.RemoveAll(dp =>
                    {
                        bool existsNow = File.Exists(dp);
                        if (existsNow)
                        {
                            string existingDir = ComputeDirPathMac(dp);
                            if (!string.IsNullOrEmpty(existingDir)) dirtySnapshotDirs[existingDir] = 1;
                            return true;
                        }
                        return !watchTouched.IsEmpty && watchTouched.TryGetValue(dp, out var tw) && !tw.Deleted;
                    });
                }
                if (deletedPaths.Count > 0)
                {
                    foreach (string dp in deletedPaths) affectedPathsForReproject.Add(dp);
                    phaseSw.Restart();
                    deletedCount = SqliteDeletePaths(deletedPaths);
                    deleteStaleMs += phaseSw.ElapsedMilliseconds;
                }
                deletedPaths = null;

                int pauseBeforeParseMs;
                if (int.TryParse(Environment.GetEnvironmentVariable("KOKOMI_TEST_RECONCILE_PAUSE_BEFORE_PARSE_MS"), out pauseBeforeParseMs) && pauseBeforeParseMs > 0)
                {
                    LogInfo("测试钩子：对账枚举完成，解析前暂停 " + pauseBeforeParseMs + " ms（待解析 " + toParse.Count + " 个）");
                    int waited = 0;
                    while (waited < pauseBeforeParseMs && token == _scanToken && _running)
                    {
                        int step = Math.Min(50, pauseBeforeParseMs - waited);
                        Thread.Sleep(step);
                        waited += step;
                    }
                    if (token != _scanToken || !_running) return;
                }

                var pendingCheckpoint = new List<CacheEntry>();
                var transientReadFailed = new ConcurrentBag<ImageRecord>();
                var vanishedPaths = new ConcurrentBag<string>();
                object ckLock = new object();
                int readFailed = 0;
                int vanishedCount = 0;
                int vanishedVisible = 0;
                int parsedVisibleCount = 0;

                if (toParse.Count >= 500)
                    LogInfo(string.Format("后台对账开始解析 {0}：{1} 个待解析文件（枚举 {2} ms，SQLite 比对 {3} ms）", folder, toParse.Count, enumMs, sqliteDiffMs));

                phaseSw.Restart();
                if (toParse.Count > 0)
                {
                    var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Math.Max(2, Environment.ProcessorCount)) };
                    Parallel.For(0, toParse.Count, po, delegate (int idx)
                    {
                        if (token != _scanToken) return;
                        var df = toParse[idx];
                        Interlocked.Increment(ref filesOpened);
                        bool wasKnownNone = cachedNoneIndices.Contains(idx);
                        var meta = ClassifyMetadata(df.FullPath, enableStealth, fastAlphaOnly);
                        oldAiHits.TryGetValue(idx, out var oldCe);
                        if (wasKnownNone || (oldCe == null && string.Equals(meta.Source, "none", StringComparison.Ordinal)))
                            Interlocked.Increment(ref noneFilesOpened);

                        if (meta.ReadFailed)
                        {
                            string parentDir = Path.GetDirectoryName(df.FullPath);
                            if (!string.IsNullOrEmpty(parentDir))
                                dirtySnapshotDirs[NormalizeTrimmedDirMac(parentDir)] = 1;
                            bool confirmedVanished = !meta.AccessDenied
                                && !string.IsNullOrEmpty(parentDir)
                                && Directory.Exists(parentDir)
                                && !NativeMethods.IsPathPermissionDenied(parentDir)
                                && !File.Exists(df.FullPath);
                            if (confirmedVanished)
                            {
                                vanishedPaths.Add(df.FullPath);
                                Interlocked.Increment(ref vanishedCount);
                                Interlocked.Exchange(ref vanishedVisible, 1);
                            }
                            else
                            {
                                Interlocked.Increment(ref readFailed);
                                if (oldCe == null && !SqliteTryGetEntry(df.FullPath, out _))
                                {
                                    transientReadFailed.Add(NewRecordFromDiskEntry(df, meta, ResolveSenderQq(df.FullPath, meta.Chunks, null)));
                                }
                            }
                            if (isInitialScan) Interlocked.Increment(ref _done);
                            return;
                        }
                        if (meta.Source == "none" && oldCe != null && oldCe.src != "none")
                        {
                            meta.Source = oldCe.src;
                            meta.Prompt = oldCe.pr ?? "";
                            if (string.IsNullOrEmpty(meta.Model))
                                meta.Model = !string.IsNullOrEmpty(oldCe.mdl) ? oldCe.mdl : ExtractOtherAiModel(meta.Prompt);
                        }

                        string qq = ResolveSenderQq(df.FullPath, meta.Chunks, null);
                        if (watchTouched.TryGetValue(df.FullPath, out var tw) &&
                            (tw.Deleted || tw.Mtime > df.Ticks || (tw.Mtime == df.Ticks && tw.Size == df.Size)))
                        {
                            string touchedParent = Path.GetDirectoryName(df.FullPath);
                            if (!string.IsNullOrEmpty(touchedParent))
                                dirtySnapshotDirs[NormalizeTrimmedDirMac(touchedParent)] = 1;
                            if (isInitialScan) Interlocked.Increment(ref _done);
                            return;
                        }
                        Interlocked.Increment(ref parsedVisibleCount);
                        var ce = new CacheEntry
                        {
                            p = df.FullPath, t = df.Ticks, s = df.Size,
                            v = targetCacheVer + MetaAlgoStep, mv = CurrentModelVer, src = meta.Source, mdl = meta.Model, pr = meta.Prompt, qq = qq,
                            stDev = df.StDev, stIno = df.StIno
                        };
                        List<CacheEntry> toFlush = null;
                        lock (ckLock)
                        {
                            pendingCheckpoint.Add(ce);
                            if (pendingCheckpoint.Count >= CheckpointInterval)
                            {
                                toFlush = new List<CacheEntry>(pendingCheckpoint);
                                pendingCheckpoint.Clear();
                            }
                        }
                        if (toFlush != null)
                        {
                            if (!watchTouched.IsEmpty)
                                toFlush.RemoveAll(e => watchTouched.TryGetValue(e.p, out var tw2) && (tw2.Deleted || tw2.Mtime > e.t || (tw2.Mtime == e.t && tw2.Size == e.s)));
                            if (toFlush.Count > 0)
                            {
                                lock (ckLock)
                                {
                                    foreach (var e in toFlush) affectedPathsForReproject.Add(e.p);
                                }
                                SqliteUpsertEntries(toFlush, accounts);
                            }
                        }
                        if (isInitialScan) Interlocked.Increment(ref _done);
                    });
                }

                List<CacheEntry> leftover = null;
                lock (ckLock) { if (pendingCheckpoint.Count > 0) { leftover = new List<CacheEntry>(pendingCheckpoint); pendingCheckpoint.Clear(); } }
                if (leftover != null)
                {
                    if (!watchTouched.IsEmpty)
                        leftover.RemoveAll(e => watchTouched.TryGetValue(e.p, out var tw2) && (tw2.Deleted || tw2.Mtime > e.t || (tw2.Mtime == e.t && tw2.Size == e.s)));
                    if (leftover.Count > 0)
                    {
                        foreach (var e in leftover) affectedPathsForReproject.Add(e.p);
                        SqliteUpsertEntries(leftover, accounts);
                    }
                }
                SqliteEnsureTsvHydratedOnceMac();
                parseMs += phaseSw.ElapsedMilliseconds;
                if (token != _scanToken) return;
#if KOKOMI_HOST_TESTING
                if (int.TryParse(Environment.GetEnvironmentVariable("KOKOMI_TEST_RECONCILE_PAUSE_BEFORE_VANISH_MS"), out int pauseBeforeVanishMs) && pauseBeforeVanishMs > 0)
                {
                    LogInfo("测试钩子：清理消失文件前暂停 " + pauseBeforeVanishMs + " ms（待核对 " + vanishedPaths.Count + " 个）");
                    int waited = 0;
                    while (waited < pauseBeforeVanishMs && token == _scanToken && _running)
                    {
                        int step = Math.Min(100, pauseBeforeVanishMs - waited);
                        Thread.Sleep(step);
                        waited += step;
                    }
                    if (token != _scanToken) return;
                }
#endif
                if (!vanishedPaths.IsEmpty)
                {
                    var confirmedVanished = new List<string>();
                    foreach (string vp in vanishedPaths)
                    {
                        if (!File.Exists(vp) && (!watchTouched.TryGetValue(vp, out var tw3) || tw3.Deleted))
                            confirmedVanished.Add(vp);
                    }
                    if (confirmedVanished.Count > 0)
                    {
                        foreach (string vp in confirmedVanished) affectedPathsForReproject.Add(vp);
                        phaseSw.Restart();
                        int vanishedDeleted = SqliteDeletePaths(confirmedVanished);
                        deleteStaleMs += phaseSw.ElapsedMilliseconds;
                        deletedCount += vanishedDeleted;
                        if (vanishedVisible != 0 || vanishedDeleted > 0) anyVisibleDelta = true;
                        LogInfo("后台对账期间有 " + vanishedCount + " 个文件已移除（清理缓存 " + vanishedDeleted + " 条）");
                    }
                }
                toParse = null; oldAiHits = null;
                if (scannedRoots.Count > 0) SqliteMarkRootsScanned(scannedRoots);

                if (!watchTouched.IsEmpty)
                {
                    foreach (string twPath in watchTouched.Keys)
                    {
                        string td = ComputeDirPathMac(twPath);
                        if (!string.IsNullOrEmpty(td))
                        {
                            dirtySnapshotDirs[td] = 1;
                            snapshotDeleteSet.Add(td);
                        }
                    }
                }
                var snapshotUpserts = new List<(string DirPath, long DirMtime, int TargetCacheVer, int ModelVer, int FileCount, bool HasSubdirs)>();
                for (int i = 0; i < cleanLeafCandidates.Count; i++)
                {
                    var cand = cleanLeafCandidates[i];
                    var dr = cand.Dir;
                    if (dirtySnapshotDirs.ContainsKey(dr.NormDir))
                    {
                        snapshotDeleteSet.Add(dr.NormDir);
                        continue;
                    }
                    long afterMtime = SafeGetDirMtimeUtcTicksMac(dr.FullPath);
                    if (afterMtime != dr.DirMtime || dr.DirMtime <= 0)
                    {
                        snapshotDeleteSet.Add(dr.NormDir);
                        continue;
                    }
                    if (!dirsMutatedInDb.Contains(dr.NormDir)
                        && cand.ExistingSnaps != null
                        && cand.ExistingSnaps.TryGetValue(dr.NormDir, out var existingSnap)
                        && existingSnap.DirMtime == dr.DirMtime
                        && existingSnap.TargetCacheVer == targetCacheVer
                        && existingSnap.ModelVer == CurrentModelVer
                        && existingSnap.FileCount == dr.Files.Count
                        && !existingSnap.HasSubdirs)
                    {
                        continue;
                    }
                    snapshotUpserts.Add((dr.NormDir, dr.DirMtime, targetCacheVer, CurrentModelVer, dr.Files.Count, false));
                }
                for (int i = 0; i < skippedSnapshotRefreshCandidates.Count; i++)
                {
                    var dr = skippedSnapshotRefreshCandidates[i];
                    if (dirtySnapshotDirs.ContainsKey(dr.NormDir))
                    {
                        snapshotDeleteSet.Add(dr.NormDir);
                        continue;
                    }
                    long afterMtime = SafeGetDirMtimeUtcTicksMac(dr.FullPath);
                    if (afterMtime != dr.DirMtime || dr.DirMtime <= 0)
                    {
                        snapshotDeleteSet.Add(dr.NormDir);
                        continue;
                    }
                    snapshotUpserts.Add((dr.NormDir, dr.DirMtime, targetCacheVer, CurrentModelVer, dr.SkippedFileCount, false));
                }
                if (!watchTouched.IsEmpty)
                {
                    foreach (string twPath in watchTouched.Keys)
                    {
                        string td = ComputeDirPathMac(twPath);
                        if (!string.IsNullOrEmpty(td)) snapshotDeleteSet.Add(td);
                    }
                    snapshotUpserts.RemoveAll(u => snapshotDeleteSet.Contains(u.DirPath));
                }
                if (snapshotUpserts.Count > 0 || snapshotDeleteSet.Count > 0)
                {
                    phaseSw.Restart();
                    SqliteSaveDirSnapshotsMac(snapshotUpserts, snapshotDeleteSet.ToList());
                    sqliteDiffMs += phaseSw.ElapsedMilliseconds;
                }

                bool needRebuild = isInitialScan || anyVisibleDelta || parsedVisibleCount > 0 || !transientReadFailed.IsEmpty || deletedCount > 0;
                int resultCount;
                int deduped = 0;
                phaseSw.Restart();
                if (needRebuild)
                {
                    var transList = transientReadFailed.IsEmpty ? new List<ImageRecord>() : transientReadFailed.ToList();
                    if (transList.Count > 0)
                    {
                        var transMd5s = new List<string>();
                        foreach (var tr in transList)
                            if (!string.IsNullOrEmpty(tr.md5) && tr.md5.Length == 32) transMd5s.Add(tr.md5);
                        int transArchGen = 0; bool transSrcFailed = false;
                        var transFetched = transMd5s.Count > 0 ? SqliteQuerySourcesForMd5sMac(transMd5s, out transArchGen, out transSrcFailed) : null;
                        lock (_srcLock)
                        {
                            if (transFetched != null) MergeFetchedSourcesIntoMemLocked(transFetched, transMd5s, transArchGen, false, transSrcFailed);
                            foreach (var tr in transList) HydrateSourceDisplayFieldsLocked(tr);
                        }
                        foreach (var tr in transList)
                        {
                            tr.display_time = ResolveDisplayTime(tr);
                            InitRecordAccount(tr, accounts);
                            tr.id = Interlocked.Increment(ref _nextRecordId);
                        }
                    }
                    lock (_stateLock)
                    {
                        if (!MatchesActiveScanSnapshotLocked(scanSnap)) return;
                        _macTransientRecords.Clear();
                        _macTransientRecords.AddRange(transList);
                    }
#if KOKOMI_HOST_TESTING
                    if (int.TryParse(Environment.GetEnvironmentVariable("KOKOMI_TEST_SCAN_ACTIVATE_ONCE_MS"), out int actDelayMs) && actDelayMs > 0
                        && Interlocked.Exchange(ref _testScanActivateDelayUsed, 1) == 0)
                        Thread.Sleep(actDelayMs);
#endif
                    bool canDeltaReproject = !isInitialScan
                        && !string.IsNullOrEmpty(GetCurrentLibraryKeyMac())
                        && transList.Count == 0
                        && affectedPathsForReproject.Count > 0
                        && affectedPathsForReproject.Count <= 2000;
                    if (canDeltaReproject)
                    {
                        if (!SqliteReprojectDeltaMac(scanSnap, affectedPathsForReproject, out resultCount, out deduped, out bool deltaUsedFull)) return;
                        if (deltaUsedFull) fullReprojectCount++;
                    }
                    else
                    {
                        if (!SqliteRebuildAndActivateLibraryMac(scanSnap, out resultCount, out deduped)) return;
                        fullReprojectCount++;
                    }
                    long firstQueryableFinal = initialFirstQueryableMs >= 0 ? initialFirstQueryableMs : scanWatch.ElapsedMilliseconds;
                    long reconcileMsFinal = scanWatch.ElapsedMilliseconds;
                    lock (_stateLock)
                    {
                        if (!MatchesActiveScanSnapshotLocked(scanSnap)) return;
                        _records.Clear();
                        _recordsById.Clear();
                        _total = _done = totalFiles;
                        _scanning = false; _reconciling = false; _dataVersion++;
                        _macReconcileTelemetry = new ReconcileTelemetrySnapshotMac
                        {
                            FirstQueryableMs = firstQueryableFinal,
                            StatCount = statCount,
                            FilesOpened = filesOpened,
                            NoneFilesOpened = noneFilesOpened,
                            FullReprojectCount = fullReprojectCount,
                            ReconcileMs = reconcileMsFinal,
                            SkippedDirs = skippedDirs,
                            ReconcileSeq = Interlocked.Increment(ref _macReconcileSeq)
                        };
                    }
                }
                else
                {
                    if (string.IsNullOrEmpty(GetCurrentLibraryKeyMac()))
                    {
                        if (!SqliteTryLoadLibrarySnapshotMac(scanSnap, out resultCount, out _, out deduped, out bool lateReprojected)) return;
                        if (lateReprojected) fullReprojectCount++;
                    }
                    else
                        lock (_stateLock) { resultCount = _stats != null && _stats.TryGetValue("all", out int curAll) ? curAll : 0; }
                    long firstQueryableFinal = initialFirstQueryableMs >= 0 ? initialFirstQueryableMs : scanWatch.ElapsedMilliseconds;
                    long reconcileMsFinal = scanWatch.ElapsedMilliseconds;
                    lock (_stateLock)
                    {
                        if (!MatchesActiveScanSnapshotLocked(scanSnap)) return;
                        _total = _done = totalFiles;
                        _reconciling = false;
                        resultCount = _stats != null && _stats.TryGetValue("all", out int curAll2) ? curAll2 : resultCount;
                        _macReconcileTelemetry = new ReconcileTelemetrySnapshotMac
                        {
                            FirstQueryableMs = firstQueryableFinal,
                            StatCount = statCount,
                            FilesOpened = filesOpened,
                            NoneFilesOpened = noneFilesOpened,
                            FullReprojectCount = fullReprojectCount,
                            ReconcileMs = reconcileMsFinal,
                            SkippedDirs = skippedDirs,
                            ReconcileSeq = Interlocked.Increment(ref _macReconcileSeq)
                        };
                    }
                }
                publishMs += phaseSw.ElapsedMilliseconds;

                if (readFailed > 0) LogWarn("扫描时有 " + readFailed + " 个文件暂时读不了（可能正被 QQ 写入），未写入缓存，下次再读");
                long totalMs = scanWatch.ElapsedMilliseconds;
                long firstQMsLog = initialFirstQueryableMs >= 0 ? initialFirstQueryableMs : totalMs;
                double secs = scanWatch.Elapsed.TotalSeconds;
                long liveMb = GC.GetTotalMemory(false) >> 20;
                LogInfo(string.Format("{0} {1}：文件 {2}，缓存命中 {3}，新解析 {4}，移除 {5}，去重合并 {6}，结果 {7} 张，耗时 {8:F1} 秒（其中枚举 {9} ms；totalMs={10} enumDirsMs={11} enumEntriesMs={12} sqliteDiffMs={13} deleteStaleMs={14} parseMs={15} publishMs={16} skippedDirs={17} first_queryable_ms={18} stat_count={19} files_opened={20} none_files_opened={21} full_reproject_count={22} reconcile_ms={23}），回收前托管内存 {24} MB",
                    isInitialScan ? "扫描完成" : "后台对账完成", folder, totalFiles, cacheHits, toParseCount, deletedCount, deduped, resultCount, secs, enumMs,
                    totalMs, enumDirsMs, enumEntriesMs, sqliteDiffMs, deleteStaleMs, parseMs, publishMs, skippedDirs,
                    firstQMsLog, statCount, filesOpened, noneFilesOpened, fullReprojectCount, totalMs, liveMb));
                ScheduleAnimIndex(isInitialScan ? 500 : 300);
                ScheduleTomatoScan(isInitialScan ? 1000 : 500);
                ScheduleMetaRecheck(8000);
                SchedulePrmIndex(isInitialScan ? 8000 : 3000);
                if (toParseCount > 0 || deletedCount > 0) _simGlobalDirty = _simGlobalMust = true;
                ScheduleSameView(0);
                ScheduleSimIndex(15000);
            }
            catch (Exception ex)
            {
                LogError((isInitialScan ? "扫描失败 " : "后台对账失败 ") + folder, ex);
                lock (_stateLock)
                {
                    if (token == _scanToken)
                    {
                        _scanning = false; _reconciling = false;
                        if (isInitialScan) { _scanError = "扫描失败：" + ex.Message; _dataVersion++; }
                    }
                }
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_activeReconcileWatchTouched, watchTouched))
                        _activeReconcileWatchTouched = null;
                }
            }
        }
#else
        private static void RunScan(int token, string folder, bool recursive, bool enableStealth, bool fastAlphaOnly, bool dedupeOriThumb, bool aiOnly)
        {
            var scanWatch = Stopwatch.StartNew();
            try
            {
                // 缓存与目录枚举互不依赖：并行做；映射表和来源档案在去重 / 过滤后按需加载，不常驻整份全量表（2026-12）
                var cacheTask = Task.Factory.StartNew(() => LoadCache());
                bool enumPermissionDenied;
                var fileInfos = EnumerateImagesSafe(folder, recursive, out enumPermissionDenied);
                long enumMs = scanWatch.ElapsedMilliseconds;
                var lap = new StringBuilder();   // 各步骤耗时，写进「扫描完成」日志，方便找慢在哪
                long lapAt = enumMs;
                Action<string> mark = name => { long now = scanWatch.ElapsedMilliseconds; lap.Append(' ').Append(name).Append(' ').Append(now - lapAt); lapAt = now; };
                {
                    // 按修改时间新→旧：先把时间取成数组再排序（以前在比较函数里反复读 FileInfo.LastWriteTimeUtc，65 万个文件要 2 秒）
                    var arr = fileInfos.ToArray();
                    var keys = new long[arr.Length];
                    for (int i = 0; i < arr.Length; i++) keys[i] = -arr[i].LastWriteTimeUtc.Ticks;   // 取负数 = 升序排出来就是新→旧
                    Array.Sort(keys, arr);
                    fileInfos = new List<FileInfo>(arr);
                }
                mark("排序");

                int totalFiles = fileInfos.Count;
                lock (_stateLock) { if (token != _scanToken) return; _total = totalFiles; }

                var cache = cacheTask.Result;
                mark("等缓存");
                int targetCacheVer = GetTargetCacheVer(enableStealth, fastAlphaOnly);
                var results = new ImageRecord[fileInfos.Count];
                var needParse = new bool[fileInfos.Count];

                // 缓存命中的记录构建是纯 CPU 计算、彼此独立：分块并行（65 万个文件单线程要 9 秒多）
                if (fileInfos.Count > 0)
                {
                    Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, fileInfos.Count, 4096), delegate(Tuple<int, int> range)
                    {
                        int hits = 0;
                        for (int i = range.Item1; i < range.Item2; i++)
                        {
                            var fi = fileInfos[i];
                            CacheEntry ce;
                            cache.TryGetValue(fi.FullName, out ce);
                            if (IsCacheHit(ce, fi.LastWriteTimeUtc.Ticks, fi.Length, targetCacheVer))
                            {
                                string qq = ce.qq ?? "";
                                results[i] = NewRecordFromCache(fi, ce, qq);
                                hits++;
                            }
                            else needParse[i] = true;
                        }
                        Interlocked.Add(ref _done, hits);
                    });
                }
                var toParse = new List<int>();
                for (int i = 0; i < needParse.Length; i++) if (needParse[i]) toParse.Add(i);
                mark("建记录");

                var allNewEntries = new ConcurrentBag<CacheEntry>();
                var pendingCheckpoint = new List<CacheEntry>();
                object ckLock = new object();
                int readFailed = 0;

                if (toParse.Count > 0)
                {
                    var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Math.Max(2, Environment.ProcessorCount)) };
                    Parallel.ForEach(toParse, po, delegate(int idx)
                    {
                        if (token != _scanToken) return;
                        var fi = fileInfos[idx];
                        var meta = ClassifyMetadata(fi.FullName, enableStealth, fastAlphaOnly);

                        CacheEntry oldCe;
                        bool hasOld = cache.TryGetValue(fi.FullName, out oldCe) && oldCe.t == fi.LastWriteTimeUtc.Ticks && oldCe.s == fi.Length;
                        if (meta.ReadFailed)
                        {
                            // 读不了（被占用等）：有旧缓存就先用旧结果显示，都不写缓存，下次扫描 / 监控再读（审查 D9）
                            Interlocked.Increment(ref readFailed);
                            if (hasOld) { results[idx] = NewRecordFromCache(fi, oldCe, oldCe.qq); }
                            else results[idx] = NewRecordFromMeta(fi, meta, ResolveSenderQq(fi.FullName, meta.Chunks, null));
                            Interlocked.Increment(ref _done);
                            return;
                        }
                        if (meta.Source == "none" && hasOld && oldCe.src != "none")
                        {
                            meta.Source = oldCe.src;
                            meta.Prompt = oldCe.pr ?? "";
                            if (string.IsNullOrEmpty(meta.Model)) meta.Model = !string.IsNullOrEmpty(oldCe.mdl) ? oldCe.mdl : ExtractOtherAiModel(meta.Prompt);
                        }

                        string qq = ResolveSenderQq(fi.FullName, meta.Chunks, null);
                        results[idx] = NewRecordFromMeta(fi, meta, qq);
                        var ce = new CacheEntry
                        {
                            p = fi.FullName, t = fi.LastWriteTimeUtc.Ticks, s = fi.Length,
                            v = targetCacheVer + MetaAlgoStep, mv = CurrentModelVer, src = meta.Source, mdl = meta.Model, pr = meta.Prompt, qq = qq
                        };
                        allNewEntries.Add(ce);

                        List<CacheEntry> toFlush = null;
                        lock (ckLock)
                        {
                            pendingCheckpoint.Add(ce);
                            if (pendingCheckpoint.Count >= CheckpointInterval) { toFlush = new List<CacheEntry>(pendingCheckpoint); pendingCheckpoint.Clear(); }
                        }
                        if (toFlush != null) AppendCacheEntries(toFlush);
                        Interlocked.Increment(ref _done);
                    });
                }

                List<CacheEntry> leftover = null;
                lock (ckLock) { if (pendingCheckpoint.Count > 0) { leftover = new List<CacheEntry>(pendingCheckpoint); pendingCheckpoint.Clear(); } }
                if (leftover != null) AppendCacheEntries(leftover);
                if (token != _scanToken) return;

                // 新条目已随检查点追加进文件与内存；只有重复行多到一定程度才整体压缩（审查 P4）
                if (allNewEntries.Count > 0) MaybeCompactCacheFile();
                mark("解析新图");

                var known = new HashSet<string>(PathComparer);
                for (int i = 0; i < results.Length; i++) if (results[i] != null) known.Add(results[i].path);

                int deduped = 0;
                List<ImageRecord> finalList;
                if (dedupeOriThumb) finalList = DeduplicateImageRecords(results, out deduped);
                else
                {
                    finalList = new List<ImageRecord>(results.Length);
                    for (int i = 0; i < results.Length; i++) if (results[i] != null) finalList.Add(results[i]);
                }
                if (aiOnly)
                    finalList = finalList.Where(r => r != null && !string.Equals(r.source, "none", StringComparison.Ordinal)).ToList();

                mark("去重");
                ApplyQqMapSubset(folder, finalList);
                mark("映射表");
                ApplySourceArchive(finalList, true); // 首发者 / 昵称 / 群（档案优先于旧映射，仅载入本图库用到的 MD5）
                mark("来源档案");
                var byId = new Dictionary<int, ImageRecord>(finalList.Count);
                foreach (var r in finalList) { r.id = Interlocked.Increment(ref _nextRecordId); byId[r.id] = r; }

                lock (_stateLock)
                {
                    if (token != _scanToken) return;
                    _records = finalList; _recordsById = byId; _dedupedCount = deduped;
                    _knownPaths = known;
                    RebuildRecordIndexLocked();
                    RecountStatsLocked();
                    if (totalFiles == 0 && enumPermissionDenied)
                    {
#if MACOS
                        _scanError = "无权访问这个文件夹：请在「系统设置 → 隐私与安全性 → 完全磁盘访问权限」中允许 Kokomi（若刚更新过应用，请移除旧条目后重新添加或重新开关一次）";
#else
                        _scanError = "无权访问这个文件夹，请检查系统权限设置";
#endif
                    }
                    _scanning = false; _dataVersion++;
                }
                mark("建索引");
                if (readFailed > 0) LogWarn("扫描时有 " + readFailed + " 个文件暂时读不了（可能正被 QQ 写入），未写入缓存，下次再读");
                double secs = scanWatch.Elapsed.TotalSeconds;
                // 扫描时的 65 万个 FileInfo 等临时对象此刻全部成了垃圾：回收一次并压缩大对象堆，把内存还给系统（审查 P1）
                fileInfos = null; results = null; cache = null; known = null;
                long liveMb = GC.GetTotalMemory(false) >> 20;
                ScheduleCompactingGc(totalFiles);
                mark("回收内存");
                LogInfo(string.Format("扫描完成 {0}：文件 {1}，缓存命中 {2}，新解析 {3}，去重合并 {4}，结果 {5} 张，耗时 {6:F1} 秒（其中枚举 {7} ms），回收后托管内存 {8} MB；分步 ms：{9}",
                    folder, totalFiles, totalFiles - toParse.Count, toParse.Count, deduped, finalList.Count, secs, enumMs, liveMb, lap.ToString().Trim()));
                ScheduleAnimIndex(5000);  // 动图识别只读文件头，5 秒后就开始
                SchedulePrmIndex(8000);   // 过滤图要用的参数（尺寸 / 步数 / 种子 / 软件……）
                ScheduleSameView(0);
                ScheduleSimIndex(15000); // 普通索引建好了：15 秒后再在后台静默算相似图指纹，不跟刚打开的页面抢资源
            }
            catch (Exception ex)
            {
                LogError("扫描失败 " + folder, ex);
                lock (_stateLock) { if (token == _scanToken) { _scanning = false; _scanError = "扫描失败：" + ex.Message; _dataVersion++; } }
            }
        }
#endif

        // ---------- 扫描后的内存回收（v3.3）----------
        // 大图库扫描完会留下几百 MB 的临时对象。以前每次扫描完立刻做一次「压缩大对象堆」的完整回收，程序会整个停住 1.5~2 秒，
        // 正好卡在切换图库后网页第一次显示的时候。现在：只有文件数多（≥ 5 万）的扫描才做，延后 20 秒、并且 10 分钟内最多一次。
        private static int _gcScheduled;
        private static DateTime _lastCompactingGc = DateTime.MinValue;

        private static void ScheduleCompactingGc(int fileCount)
        {
            if (fileCount < 50000 && (GC.GetTotalMemory(false) >> 20) < 180) return;
            if ((DateTime.UtcNow - _lastCompactingGc).TotalMinutes < 10 && _lastCompactingGc != DateTime.MinValue) return;
            if (Interlocked.Exchange(ref _gcScheduled, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
#if MACOS
                    Thread.Sleep(5000);
#else
                    Thread.Sleep(10000);
#endif
                    bool busy;
                    lock (_stateLock) { busy = _scanning || _reconciling; }
                    if (busy) return;   // 又开始扫描了：等那次扫描结束再安排
                    var sw = Stopwatch.StartNew();
                    System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
#if MACOS
                    GC.Collect(2, GCCollectionMode.Aggressive, true, true);
#else
                    GC.Collect(2, GCCollectionMode.Forced, true, true);
#endif
                    _lastCompactingGc = DateTime.UtcNow;
                    LogInfo("扫描后回收内存：" + sw.ElapsedMilliseconds + " ms，托管内存 " + (GC.GetTotalMemory(false) >> 20) + " MB");
                }
                catch (Exception ex) { LogError("扫描后回收内存", ex); }
                finally { Interlocked.Exchange(ref _gcScheduled, 0); }
            });
        }

        // ---------- 当前列表的索引（新图监控增量更新用，审查 P3）----------
        private static HashSet<string> _knownPaths = new HashSet<string>(PathComparer); // 本目录扫描到的全部文件（含去重时被合并掉的副本）
        private static Dictionary<string, ImageRecord> _recByPath = new Dictionary<string, ImageRecord>(PathComparer);
        private static Dictionary<string, ImageRecord> _recByMd5 = new Dictionary<string, ImageRecord>(StringComparer.OrdinalIgnoreCase);

        private static void ResetRecordIndexLocked()
        {
            _knownPaths = new HashSet<string>(PathComparer);
            _recByPath = new Dictionary<string, ImageRecord>(PathComparer);
            _recByMd5 = new Dictionary<string, ImageRecord>(StringComparer.OrdinalIgnoreCase);
            _reuseIdByMd5.Clear();
        }

        private static void RebuildRecordIndexLocked()
        {
            var byPath = new Dictionary<string, ImageRecord>(_records.Count, PathComparer);
            var byMd5 = new Dictionary<string, ImageRecord>(_records.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var r in _records)
            {
                byPath[r.path] = r;
                if (!string.IsNullOrEmpty(r.md5) && !byMd5.ContainsKey(r.md5)) byMd5[r.md5] = r;
            }
            _recByPath = byPath; _recByMd5 = byMd5;
        }

        /// <summary>按当前 _records 重算来源统计与 QQ 计数（O(n)，只在扫描结束 / 批量变动后调用）。</summary>
        private static void RecountStatsLocked()
        {
            var stats = NewEmptyStats();
            var qqCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int ntqq = 0;
            foreach (var r in _records)
            {
                stats["all"] = stats["all"] + 1;
                int c;
                stats.TryGetValue(r.source, out c); stats[r.source] = c + 1;
                if (!string.IsNullOrEmpty(r.sender_qq)) { qqCounts.TryGetValue(r.sender_qq, out c); qqCounts[r.sender_qq] = c + 1; }
                if (!string.IsNullOrEmpty(r.origin_tag) || !string.IsNullOrEmpty(r.md5)) ntqq++;
            }
            _isQqLibrary = IsQqLibraryKind(_currentLibraryKind)
                || _currentRoots.Any(IsQqLibraryFolder)
                || IsQqLibraryFolder(_currentFolder)
                || (_records.Count > 0 && ntqq * 10 >= _records.Count * 3);
            int unmatched = 0;
            if (_isQqLibrary)
            {
                foreach (var r in _records)
                    if (IsUnmatchedAiRecord(r)) unmatched++;
            }
            _stats = stats; _qqCounts = qqCounts; _unmatchedAiCount = unmatched;
        }

        // 当前图库是不是 QQ 缓存图（2026-12-03）：路径在 QQ 的 nt_qq 目录下，或三成以上的图在 Ori / Thumb 目录里、文件名是 QQ 的 32 位编码。
        // 不是时网页隐藏 QQ 专属的功能（去重、发送者、群、Ori/Thumb 目录、QQ 收藏、QCE）。
        private static bool _isQqLibrary = true;

        internal static bool IsQqLibraryKind(string kind)
        {
            return string.Equals(kind, "qq_all", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kind, "qq_multi", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kind, "qq_single", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kind, "qq", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsQqLibraryFolder(string folder)
        {
            if (string.IsNullOrEmpty(folder)) return false;
#if MACOS
            if (ParseMacQqPicPath(folder, out _, out _) || ParseMacQqDataPath(folder, out _, out _, out _, out _, out _)) return true;
#endif
            string f = folder.Replace('/', '\\');
            return f.IndexOf("\\nt_qq\\", StringComparison.OrdinalIgnoreCase) >= 0 || f.IndexOf("Tencent Files", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
