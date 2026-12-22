using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
#if MACOS
using Microsoft.Win32.SafeHandles;
#endif

namespace TiefseeFilterApp
{
    // === 用新的识别方法在后台重查「无数据」的图（v1.47 / macOS v2.0）===
    // 识别方法改进以后，以前判成「无数据」的图有的其实读得出来；但这种图动辄几十万张，放进扫描里重读要等好几分钟。
    // 所以扫描照旧直接用缓存，图库能用了以后再在后台从新到旧慢慢重查：
    // · macOS 端以 SQLite file + file_analysis(recheck_algo_ver, recheck_mode) 为权威状态：
    //   1) 跳过 trash_file 中 active/purging/staged 的物理文件；
    //   2) 通过 O_RDONLY|O_NOFOLLOW + fstat(fd) 绑定同一文件描述符，全程从该 fd 读取，绝不按路径二次打开；
    //   3) verified_none 与 metadata_found 两种提交均以 row_rev + (st_dev, st_ino, mtime, size) 做 CAS 保护；
    //   4) 临时读取失败 / 权限拒绝绝不写入已核验标记，留待后续重试。
    internal static partial class Program
    {
        private static readonly object _rcRunLock = new object();
        private static int _rcToken, _rcDone, _rcTotal, _rcFound;
        private static volatile bool _rcRunning;

        private static void CancelMetaRecheck() { Interlocked.Increment(ref _rcToken); }

        /// <summary>扫描完 / 切回图库后调用：等 delayMs 再开始（排在相似图索引等前面，认出来的图才能赶上后面那些索引）。</summary>
        private static void ScheduleMetaRecheck(int delayMs)
        {
#if MACOS
            int envDelay;
            if (int.TryParse(Environment.GetEnvironmentVariable("KOKOMI_TEST_RECHECK_DELAY_MS"), out envDelay) && envDelay >= 0)
                delayMs = envDelay;
#endif
            int my = Interlocked.Increment(ref _rcToken);
            var th = new Thread(delegate ()
            {
                try
                {
                    int waited = 0;
                    while (waited < delayMs && my == _rcToken && _running)
                    {
                        int step = Math.Min(100, delayMs - waited);
                        Thread.Sleep(step);
                        waited += step;
                    }
                    if (my != _rcToken || !_running) return;
#if MACOS
                    RunMetaRecheckMac(my);
#else
                    RunMetaRecheck(my);
#endif
                }
                catch (Exception ex) { LogError("重查无数据的图", ex); _rcRunning = false; }
            }) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "MetaRecheck" };
            th.Start();
        }

#if MACOS
        private enum MetaRecheckOutcomeKind
        {
            VerifiedNone = 0,
            MetadataFound = 1,
            ModelVerBumped = 2
        }

        private sealed class MetaRecheckCandidateMac
        {
            public long FileId;
            public string Path = "";
            public long StDev;
            public long StIno;
            public long Mtime;
            public long Size;
            public long RowRev;
            public string Source = "none";
            public string Model = "";
            public string Prompt = "";
            public int CacheVer;
            public int ModelVer;
            public string QqMediaKey = "";
        }

        private sealed class MetaRecheckResultMac
        {
            public MetaRecheckCandidateMac Cand;
            public MetaRecheckOutcomeKind Kind;
            public MetaResult Meta;
            public int RequiredMode;
            public int NewCacheVer;
            public long ObservedDev;
            public long ObservedIno;
        }

        private static void RunMetaRecheckMac(int my)
        {
            lock (_rcRunLock)
            {
                string libKey, curFolder, libKind;
                bool recursive, stealth, fast, dedupe;
                List<string> roots;
                List<AccountDescriptor> accounts;
                lock (_stateLock)
                {
                    if (my != _rcToken || !_running || _scanning || _reconciling || string.IsNullOrEmpty(_currentLibraryKey))
                        return;
                    libKey = _currentLibraryKey;
                    curFolder = _currentFolder ?? "";
                    libKind = _currentLibraryKind ?? "";
                    recursive = _currentRecursive;
                    stealth = _currentStealth;
                    fast = _currentFastAlpha;
                    dedupe = _currentDedupe;
                    roots = new List<string>(_currentRoots);
                    accounts = new List<AccountDescriptor>(_currentAccounts);
                }
                if (!stealth) return;

                int targetMode = GetTargetCacheVer(stealth, fast);
                var todo = SqliteQueryMetaRecheckCandidatesMac(libKey, targetMode);
                if (todo == null || todo.Count == 0) return;

                _rcTotal = todo.Count;
                _rcDone = 0;
                _rcFound = 0;
                _rcRunning = true;
                var sw = Stopwatch.StartNew();
                bool stopped = false;
                string gateBase = Environment.GetEnvironmentVariable("KOKOMI_TEST_RECHECK_GATE_FILE");
                bool gateUsed = false;
                LogInfo("重查「无数据」的图：共 " + todo.Count + " 个文件，在后台慢慢查");
                try
                {
                    const int Batch = 200;
                    var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(3, Environment.ProcessorCount / 4)) };
                    for (int i = 0; i < todo.Count; i += Batch)
                    {
                        bool busy;
                        string activeLib;
                        lock (_stateLock) { busy = _scanning || _reconciling; activeLib = _currentLibraryKey; }
                        if (my != _rcToken || !_running || busy || !string.Equals(activeLib, libKey, StringComparison.Ordinal))
                        {
                            stopped = true;
                            break;
                        }
                        int end = Math.Min(todo.Count, i + Batch);
                        var batchResults = new List<MetaRecheckResultMac>();
                        int deniedCount = 0;

                        Parallel.For(i, end, po, delegate (int k)
                        {
                            if (my != _rcToken || !_running) return;
                            var c = todo[k];
                            SafeFileHandle handle;
                            PosixFileIdentity st;
                            int errno;
                            if (!PosixFs.TryOpenNoFollowAndFStat(c.Path, out handle, out st, out errno))
                            {
                                if (errno == PosixFs.EACCES || errno == PosixFs.EPERM)
                                {
                                    if (Interlocked.Increment(ref deniedCount) <= 3)
                                        LogWarn("重查无数据时无权限读取（保留重试）：" + c.Path);
                                }
                                return;
                            }
                            bool ownedByStream = false;
                            try
                            {
                                if (!st.IsRegularFile || st.MtimeTicks != c.Mtime || st.Size != c.Size)
                                    return;
                                if (c.StIno != 0 && (st.Dev != c.StDev || st.Ino != c.StIno))
                                    return;

                                MetaResult meta;
                                using (var fs = new FileStream(handle, FileAccess.Read, 65536))
                                {
                                    ownedByStream = true;
                                    meta = ClassifyMetadataFromStream(fs, c.Path, true, fast);
                                }
                                if (meta == null || meta.ReadFailed)
                                {
                                    if (meta != null && meta.AccessDenied && Interlocked.Increment(ref deniedCount) <= 3)
                                        LogWarn("重查无数据时读取受限（保留重试）：" + c.Path);
                                    return;
                                }

                                int reqMode = IsStealthExtension(c.Path) ? targetMode : CacheVerNoStealth;
                                int newCacheVer = reqMode + MetaAlgoStep;
                                MetaRecheckOutcomeKind kind;
                                if (string.Equals(c.Source, "none", StringComparison.Ordinal))
                                {
                                    if (string.Equals(meta.Source, "none", StringComparison.Ordinal))
                                        kind = MetaRecheckOutcomeKind.VerifiedNone;
                                    else
                                        kind = MetaRecheckOutcomeKind.MetadataFound;
                                }
                                else
                                {
                                    // \uXXXX recheck for an existing AI row with model_ver < CurrentModelVer
                                    if (!string.Equals(meta.Source, "none", StringComparison.Ordinal) &&
                                        (meta.Source != c.Source || (meta.Prompt ?? "") != (c.Prompt ?? "") || (meta.Model ?? "") != (c.Model ?? "")))
                                        kind = MetaRecheckOutcomeKind.MetadataFound;
                                    else
                                        kind = MetaRecheckOutcomeKind.ModelVerBumped;
                                }

                                var res = new MetaRecheckResultMac
                                {
                                    Cand = c,
                                    Kind = kind,
                                    Meta = meta,
                                    RequiredMode = reqMode,
                                    NewCacheVer = newCacheVer,
                                    ObservedDev = st.Dev,
                                    ObservedIno = st.Ino
                                };
                                lock (batchResults) batchResults.Add(res);
                            }
                            catch (UnauthorizedAccessException)
                            {
                                if (Interlocked.Increment(ref deniedCount) <= 3)
                                    LogWarn("重查无数据时无权限读取（保留重试）：" + c.Path);
                            }
                            catch (Exception)
                            {
                                // 临时读取错误：不写入已核验标记，留待重试
                            }
                            finally
                            {
                                if (!ownedByStream && handle != null)
                                {
                                    try { handle.Dispose(); } catch { }
                                }
                            }
                        });

                        if (!string.IsNullOrEmpty(gateBase) && !gateUsed && batchResults.Count > 0)
                        {
                            gateUsed = true;
                            try { File.WriteAllText(gateBase + ".ready", "ready", new UTF8Encoding(false)); } catch { }
                            string goPath = gateBase + ".go";
                            int waitedGate = 0;
                            while (waitedGate < 15000 && my == _rcToken && _running && !File.Exists(goPath))
                            {
                                Thread.Sleep(25);
                                waitedGate += 25;
                            }
                        }

                        if (my != _rcToken || !_running)
                        {
                            stopped = true;
                            break;
                        }

                        if (batchResults.Count > 0)
                        {
                            int foundCommitted = SqliteCommitMetaRecheckBatchMac(
                                libKey, roots, accounts, recursive, dedupe, curFolder, libKind, batchResults);
                            if (foundCommitted > 0)
                            {
                                Interlocked.Add(ref _rcFound, foundCommitted);
                                _simGlobalDirty = _simGlobalMust = true;
                                ScheduleSameView(200);
                                SchedulePrmIndex(2000);
                            }
                        }
                        Interlocked.Add(ref _rcDone, end - i);
                        Thread.Sleep(15);
                    }
                    LogInfo("重查「无数据」的图：查了 " + _rcDone + " 个文件，新认出 " + _rcFound + " 个，用时 " + sw.Elapsed.TotalSeconds.ToString("F0") + " 秒" + (stopped ? "（中途停下，之后接着查）" : ""));
                    if (!stopped && _rcFound > 0)
                    {
                        lock (_stateLock)
                        {
                            _lastSyncNotice = "重新检查了以前「无数据」的图，补上了 " + _rcFound + " 个文件的生成参数";
                            _syncNoticeSeq++;
                        }
                    }
                }
                finally
                {
                    _rcRunning = false;
                }
            }
        }
#else
        private sealed class RecheckLib { public string folder = ""; public bool recursive = true; public long upto; public bool done; } // upto：修改时间不早于它的都查过了（ticks）
        private sealed class RecheckState { public int version; public List<RecheckLib> libs = new List<RecheckLib>(); }

        private static string MetaRecheckPath { get { return Path.Combine(DataDir, "meta_recheck.json"); } }

        private static RecheckState LoadRecheckState()
        {
            RecheckState st = null;
            try { if (File.Exists(MetaRecheckPath)) st = NewJson().Deserialize<RecheckState>(File.ReadAllText(MetaRecheckPath, Encoding.UTF8)); } catch { }
            return st != null && st.version == MetaRecheckVer && st.libs != null ? st : new RecheckState { version = MetaRecheckVer };
        }

        private static void RunMetaRecheck(int my)
        {
            lock (_rcRunLock)
            {
                string folder; bool recursive, stealth, fast; List<string> paths;
                lock (_stateLock)
                {
                    if (my != _rcToken || _scanning || string.IsNullOrEmpty(_currentFolder)) return;
                    folder = _currentFolder.TrimEnd('\\'); recursive = _currentRecursive; stealth = _currentStealth; fast = _currentFastAlpha;
                    paths = _knownPaths.ToList();
                }
                if (!stealth) return; // 关掉了隐写识别：等打开后再说
                var st = LoadRecheckState();
                // 上级图库（例如「全部月份」）查完了，里面的某个月就不用再查
                if (st.libs.Any(l => l.done && (string.Equals(l.folder, folder, StringComparison.OrdinalIgnoreCase) && (l.recursive || !recursive) || l.recursive && (folder + "\\").StartsWith(l.folder + "\\", StringComparison.OrdinalIgnoreCase)))) return;
                var lib = st.libs.FirstOrDefault(l => string.Equals(l.folder, folder, StringComparison.OrdinalIgnoreCase) && l.recursive == recursive);
                if (lib == null) { lib = new RecheckLib { folder = folder, recursive = recursive, upto = long.MaxValue }; st.libs.Add(lib); }

                int ver = GetTargetCacheVer(stealth, fast) + MetaAlgoStep;
                var todo = new List<CacheEntry>();
                lock (_cacheFileLock)
                {
                    var mem = EnsureCacheLoadedLocked();
                    foreach (string p in paths)
                    {
                        CacheEntry ce;
                        if (!mem.TryGetValue(p, out ce) || ce.t >= lib.upto || p.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) continue;
                        if (ce.src == "none") { if (ce.v < CacheVerNoStealth + MetaAlgoStep) todo.Add(ce); }
                        else if (ce.mv < CurrentModelVer && (ce.pr ?? "").IndexOf("\\u", StringComparison.Ordinal) >= 0) todo.Add(ce); // 中文写成 \uXXXX 这种的也重读
                    }
                }
                if (todo.Count == 0) { lib.done = true; SaveRecheckState(st); return; }
                todo.Sort((a, b) => b.t.CompareTo(a.t));
                _rcTotal = todo.Count; _rcDone = 0; _rcFound = 0; _rcRunning = true;
                var sw = Stopwatch.StartNew(); long lastSave = 0;
                LogInfo("重查「无数据」的图：共 " + todo.Count + " 个文件，在后台慢慢查");
                try
                {
                    const int Batch = 600; bool stopped = false;
                    var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(3, Environment.ProcessorCount / 4)) };
                    for (int i = 0; i < todo.Count; i += Batch)
                    {
                        bool scanning; lock (_stateLock) { scanning = _scanning; }
                        if (my != _rcToken || !_running || scanning) { stopped = true; break; }
                        int end = Math.Min(todo.Count, i + Batch);
                        var found = new List<CacheEntry>();
                        Parallel.For(i, end, po, delegate (int k)
                        {
                            var ce = todo[k];
                            try
                            {
                                var fi = new FileInfo(ce.p);
                                if (!fi.Exists || fi.LastWriteTimeUtc.Ticks != ce.t || fi.Length != ce.s) return; // 变了 / 没了：扫描和新图监控会处理
                                var meta = ClassifyMetadata(ce.p, true, fast);
                                if (meta.ReadFailed || meta.Source == "none" || (meta.Source == ce.src && meta.Prompt == (ce.pr ?? "") && meta.Model == (ce.mdl ?? ""))) return;
                                var ne = new CacheEntry { p = ce.p, t = ce.t, s = ce.s, v = ver, mv = CurrentModelVer, src = meta.Source, mdl = meta.Model, pr = meta.Prompt, qq = ce.qq };
                                lock (found) found.Add(ne);
                            }
                            catch (Exception) { } // 单张读不了：跳过
                        });
                        Interlocked.Add(ref _rcDone, end - i);
                        if (found.Count > 0)
                        {
                            AppendCacheEntries(found);
                            DateTime ready = DateTime.UtcNow.AddSeconds(-10);
                            foreach (var ne in found) _pendingImages[ne.p] = ready;
                            _rcFound += found.Count;
                            FlushPendingImagesNow();
                            _simGlobalDirty = _simGlobalMust = true;
                        }
                        // 同一时间戳的文件可能跨两批：记到下一批第一张的时间之后，宁可多查几张
                        lib.upto = end < todo.Count ? todo[end].t + 1 : 0;
                        if (sw.ElapsedMilliseconds - lastSave > 15000) { lastSave = sw.ElapsedMilliseconds; SaveRecheckState(st); }
                        Thread.Sleep(15); // 给前台读图留点余地
                    }
                    if (!stopped) lib.done = true;
                    SaveRecheckState(st);
                    LogInfo("重查「无数据」的图：查了 " + _rcDone + " 个文件，新认出 " + _rcFound + " 个，用时 " + sw.Elapsed.TotalSeconds.ToString("F0") + " 秒" + (stopped ? "（中途停下，之后接着查）" : ""));
                    if (!stopped && _rcFound > 0) lock (_stateLock) { _lastSyncNotice = "重新检查了以前「无数据」的图，补上了 " + _rcFound + " 个文件的生成参数"; }
                }
                finally { _rcRunning = false; }
            }
        }

        private static void SaveRecheckState(RecheckState st)
        {
            try { WriteTextAtomic(MetaRecheckPath, NewJson().Serialize(st), false); } catch (Exception ex) { LogWarn("保存重查进度失败：" + ex.Message); }
        }
#endif
    }
}
