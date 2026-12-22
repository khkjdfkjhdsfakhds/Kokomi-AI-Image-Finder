using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 找相似图：在「已有图库」里的全部图片中找（发行 v1.0 之后，用户要求默认按全部已导入图库找）===
    // · 内存里只有当前图库的记录，所以全部图库的候选来自元数据缓存（所有扫描过的图片都在里面），
    //   只取路径在「已有图库」列表里某个文件夹下的；同一张图（NTQQ 同一 MD5 / 同一路径）只留一份：
    //   显示用「有元数据 > 文件更大」的那份，算指纹用最小的那份。列表按需重建（图库列表变了 / 扫描或收录新图后）。
    // · 指纹在后台分两段算：先当前图库（SimIndex.cs），算完再接着算其它图库里还没算的（最新的先）。
    // · 结果里不在当前图库的图做成临时记录（和拖入查看的图一样，id 照常递增，不进图库），可以照常看大图、看提示词。
    internal static partial class Program
    {
        private sealed class SimEntry
        {
            public string Key, Path, HashPath;
#if MACOS
            public long FileId, HashFileId;
            public long StDev, StIno;
            public long Mtime, Size, HashMtime;
            public string Source = "none", Model = "", Family = "";
            public string QqMediaKey = "", ContentMd5 = "";
            public bool HasMeta, HasPrompt, HasTomatoMeta, IsTomato;
            public int TomatoDir;
            public string TomatoSrcPath = "";
            public ulong PromptKey;
            public bool SameChecked;
#else
            public CacheEntry Ce;
            public bool SameChecked;
#endif
            public long HashSize;
            public ulong P, D; public bool Has, Failed, Removed; public int Lib;
        }
        private static readonly object _simGlobalLock = new object();
        private static List<SimEntry> _simGlobal;
        private static Dictionary<string, SimEntry> _simGlobalByKey;
        private static List<string> _simGlobalLibNames = new List<string>();
        private static string _simGlobalRootsSig = "";
        private static volatile bool _simGlobalDirty = true;
        private static volatile bool _simGlobalMust; // 删图 / 还原 / 移动 / 重查 / 混淆图参数变了：看星标 / 同图也必须等新的列表
        private static int _simAllDone, _simAllTotal;

        private static readonly object _foreignLock = new object();
        private static readonly Dictionary<int, ImageRecord> _foreignRecords = new Dictionary<int, ImageRecord>();
        private static readonly Dictionary<string, int> _foreignByPath = new Dictionary<string, int>(PathComparer);
        private static readonly Dictionary<int, string> _foreignLib = new Dictionary<int, string>();
        private static readonly List<int> _foreignOrder = new List<int>();

        private static ImageRecord GetForeignRecord(int id) { lock (_foreignLock) { ImageRecord r; return _foreignRecords.TryGetValue(id, out r) ? r : null; } }
        private static string ForeignLibName(int id) { lock (_foreignLock) { string n; return _foreignLib.TryGetValue(id, out n) ? n : null; } }

        /// <summary>在不原地修改 SimEntry.Path 的前提下解析当前仍存在的磁盘路径。</summary>
        private static string ResolveSimEntryPath(SimEntry e)
        {
            if (e == null) return null;
            if (!string.IsNullOrEmpty(e.Path) && File.Exists(e.Path)) return e.Path;
            if (!string.IsNullOrEmpty(e.HashPath) && !string.Equals(e.HashPath, e.Path, PathComparison) && File.Exists(e.HashPath))
                return e.HashPath;
            return null;
        }

        private static List<SimEntry> SimGlobalForStars()
        {
            var g = _simGlobal;
            if (g != null && !_simGlobalMust)
            {
                var roots = new List<string>();
                foreach (var f in FolderFavsSnapshot())
                {
                    if (f == null) continue;
                    foreach (string r in FolderFavRoots(f)) roots.Add(DirectoryPrefix(r));
                }
                if (PathKey(string.Join("|", roots.ToArray())) == _simGlobalRootsSig) return g;
            }
            return GetSimGlobal(false);
        }

        /// <summary>全部图库的候选列表（同一张图一份）。需要时重建：第一次用、图库列表变了、扫描 / 收录新图之后。</summary>
        private static List<SimEntry> GetSimGlobal(bool force)
        {
            lock (_simGlobalLock)
            {
                var favs = FolderFavsSnapshot();
                var roots = new List<string>(); var names = new List<string>();
                var isVirtual = new List<bool>();
                var seenRootKeys = new HashSet<string>(PathComparer);
                foreach (var f in favs)
                {
                    if (f == null) continue;
                    string fName = string.IsNullOrEmpty(f.name) ? f.path : f.name;
                    bool virt = IsMultiRootFav(f);
                    foreach (string r in FolderFavRoots(f))
                    {
                        string pref = DirectoryPrefix(r);
                        roots.Add(pref);
                        names.Add(fName);
                        isVirtual.Add(virt);
                        seenRootKeys.Add(pref);
                    }
                }
#if MACOS
                // 确保当前已打开的图库即使不在收藏里也纳入全局候选
                List<string> curFallbackRoots = null;
                string curFallbackName = "";
                lock (_stateLock)
                {
                    if (_currentRoots.Count > 0) curFallbackRoots = new List<string>(_currentRoots);
                    else if (!string.IsNullOrEmpty(_currentFolder) && Path.IsPathRooted(_currentFolder)) curFallbackRoots = new List<string> { _currentFolder };
                    curFallbackName = !string.IsNullOrEmpty(_currentFolder) ? (Path.GetFileName(TrimDirectoryEnd(_currentFolder)) ?? _currentFolder) : "";
                }
                if (curFallbackRoots != null)
                {
                    foreach (string cr in NormalizeDistinctRoots(curFallbackRoots))
                    {
                        string pref = DirectoryPrefix(cr);
                        if (seenRootKeys.Add(pref))
                        {
                            roots.Add(pref);
                            names.Add(string.IsNullOrEmpty(curFallbackName) ? cr : curFallbackName);
                            isVirtual.Add(false);
                        }
                    }
                }
#endif
                string sig = PathKey(string.Join("|", roots.ToArray()));
                if (_simGlobal != null && !force && !_simGlobalDirty && !_simGlobalMust && sig == _simGlobalRootsSig) return _simGlobal;

                var byKey = new Dictionary<string, SimEntry>(StringComparer.Ordinal);
#if MACOS
                SqliteForEachGlobalCandidate(cand =>
                {
                    // 优先绑定非虚拟图库作为展示标签（仅用于回退标签，重叠图库成员关系始终由 FolderFavRoots 独立判定）
                    int li = -1;
                    for (int i = 0; i < roots.Count; i++)
                    {
                        if (!cand.Path.StartsWith(roots[i], PathComparison)) continue;
                        if (li < 0 || (isVirtual[li] && !isVirtual[i])) li = i;
                        if (!isVirtual[li]) break;
                    }
                    if (li < 0) return;
                    string key = !string.IsNullOrEmpty(cand.QqMediaKey)
                        ? "m:" + cand.QqMediaKey.ToLowerInvariant()
                        : "p:" + PathKey(cand.Path) + "|" + cand.Mtime + "|" + cand.Size;
                    bool newMeta = !string.IsNullOrEmpty(cand.Source) && cand.Source != "none";
                    SimEntry e;
                    if (!byKey.TryGetValue(key, out e))
                    {
                        byKey[key] = new SimEntry
                        {
                            Key = key, FileId = cand.FileId, HashFileId = cand.FileId,
                            StDev = cand.StDev, StIno = cand.StIno,
                            Path = cand.Path, Mtime = cand.Mtime, Size = cand.Size,
                            Source = cand.Source, Model = cand.Model, Family = cand.Family,
                            QqMediaKey = cand.QqMediaKey, ContentMd5 = cand.ContentMd5,
                            HasMeta = newMeta, HasPrompt = cand.HasPrompt, PromptKey = cand.PromptKey,
                            HasTomatoMeta = cand.HasTomatoMeta, IsTomato = cand.IsTomato,
                            TomatoDir = cand.TomatoDir, TomatoSrcPath = cand.TomatoSrcPath,
                            HashPath = cand.Path, HashMtime = cand.Mtime, HashSize = cand.Size, Lib = li,
                            Has = cand.SimState == 1, Failed = cand.SimState == 0, P = cand.SimP, D = cand.SimD
                        };
                        return;
                    }
                    if (cand.Size < e.HashSize) { e.HashPath = cand.Path; e.HashMtime = cand.Mtime; e.HashSize = cand.Size; e.HashFileId = cand.FileId; }
                    if (cand.SimState == 1 && !e.Has) { e.Has = true; e.Failed = false; e.P = cand.SimP; e.D = cand.SimD; }
                    else if (cand.SimState == 0 && !e.Has) { e.Failed = true; }
                    if ((newMeta && !e.HasMeta) || (newMeta == e.HasMeta && (cand.HasPrompt != e.HasPrompt ? cand.HasPrompt : cand.Size > e.Size)))
                    {
                        e.FileId = cand.FileId; e.StDev = cand.StDev; e.StIno = cand.StIno;
                        e.Path = cand.Path; e.Mtime = cand.Mtime; e.Size = cand.Size;
                        e.Source = cand.Source; e.Model = cand.Model; e.Family = cand.Family;
                        e.QqMediaKey = cand.QqMediaKey; e.ContentMd5 = cand.ContentMd5;
                        e.HasMeta = newMeta; e.HasPrompt = cand.HasPrompt; e.PromptKey = cand.PromptKey;
                        e.HasTomatoMeta = cand.HasTomatoMeta; e.IsTomato = cand.IsTomato;
                        e.TomatoDir = cand.TomatoDir; e.TomatoSrcPath = cand.TomatoSrcPath;
                        e.Lib = li;
                    }
                });
#else
                lock (_cacheFileLock)
                {
                    var mem = EnsureCacheLoadedLocked();
                    foreach (var kv in mem)
                    {
                        string p = kv.Key; CacheEntry ce = kv.Value;
                        int li = -1;
                        for (int i = 0; i < roots.Count; i++) if (p.StartsWith(roots[i], PathComparison)) { li = i; break; }
                        if (li < 0 || IsTrashed(p)) continue;
                        string m = ExtractNtqqMd5Key(p);
                        string key = !string.IsNullOrEmpty(m) ? "m:" + m.ToLowerInvariant() : "p:" + PathKey(p) + "|" + ce.t + "|" + ce.s;
                        SimEntry e;
                        if (!byKey.TryGetValue(key, out e)) { byKey[key] = new SimEntry { Key = key, Path = p, Ce = ce, HashPath = p, HashSize = ce.s, Lib = li }; continue; }
                        if (ce.s < e.HashSize) { e.HashPath = p; e.HashSize = ce.s; }
                        bool curMeta = e.Ce.src != "none", newMeta = ce.src != "none";
                        if ((newMeta && !curMeta) || (newMeta == curMeta && ce.s > e.Ce.s)) { e.Path = p; e.Ce = ce; e.Lib = li; }
                    }
                }
#endif
                int done = 0;
                lock (_simLock)
                {
                    foreach (var e in byKey.Values)
                    {
                        if (e.Has || e.Failed) done++;
                    }
#if !MACOS
                    bool needTsv = done < byKey.Count;
                    if (needTsv)
                    {
                        EnsureSimIndexLoadedLocked();
                        foreach (var e in byKey.Values)
                        {
                            if (e.Has || e.Failed) continue;
                            SimHashVal h;
                            if (_simIndex.TryGetValue(e.Key, out h)) { if (h.Ok) { e.P = h.P; e.D = h.D; e.Has = true; } else e.Failed = true; done++; }
                        }
                    }
#endif
                    _simGlobal = new List<SimEntry>(byKey.Values);
                    _simGlobalByKey = byKey;
                }
                _simGlobalLibNames = names; _simGlobalRootsSig = sig; _simGlobalDirty = false; _simGlobalMust = false;
                _simAllTotal = _simGlobal.Count; _simAllDone = done;
                return _simGlobal;
            }
        }

        /// <summary>SimRemember 调用（持有 _simLock）：新算出的指纹同步到全部图库列表里。</summary>
        private static void SimGlobalUpdateLocked(string key, bool ok, ulong p, ulong d)
        {
            var map = _simGlobalByKey;
            SimEntry e;
            if (map == null || !map.TryGetValue(key, out e)) return;
            bool was = e.Has || e.Failed;
            if (ok) { e.P = p; e.D = d; e.Has = true; e.Failed = false; } else e.Failed = true;
            if (!was) Interlocked.Increment(ref _simAllDone);
        }

        private static ImageRecord GetOrCreateForeignRecord(SimEntry e, string explicitLibName = null)
        {
            string resolvedPath = ResolveSimEntryPath(e);
            if (string.IsNullOrEmpty(resolvedPath)) return null;
            string lib = explicitLibName;
            if (lib == null)
            {
#if MACOS
                lib = ResolveForeignLibraryLabelMac(resolvedPath);
#else
                lib = e.Lib >= 0 && e.Lib < _simGlobalLibNames.Count ? _simGlobalLibNames[e.Lib] : "";
#endif
            }
            lock (_foreignLock)
            {
                int id; ImageRecord r;
                if (_foreignByPath.TryGetValue(resolvedPath, out id) && _foreignRecords.TryGetValue(id, out r))
                {
#if MACOS
                    bool fresh = r.mtime == e.Mtime && r.size == e.Size
                        && string.Equals(r.source, e.Source, StringComparison.Ordinal)
                        && r.tomatoMeta == e.HasTomatoMeta
                        && r._isTomato == e.IsTomato;
#else
                    bool fresh = e.Ce == null || (r.mtime == e.Ce.t && r.size == e.Ce.s && string.Equals(r.source, e.Ce.src, StringComparison.Ordinal));
#endif
                    if (fresh)
                    {
                        if (!string.IsNullOrEmpty(lib)) _foreignLib[id] = lib;
                        return r;
                    }
                }
            }
            var fi = new FileInfo(resolvedPath);
            if (!fi.Exists) return null;
#if MACOS
            var rec = SqliteLoadRecordByPathOrFileIdMac(e.FileId, resolvedPath);
            if (rec == null)
            {
                CacheEntry ce;
                if (!SqliteTryGetEntry(resolvedPath, out ce)) ce = new CacheEntry { p = resolvedPath, t = e.Mtime, s = e.Size };
                rec = NewRecordFromCache(fi, ce, ce.qq ?? "");
            }
#else
            var rec = NewRecordFromCache(fi, e.Ce, e.Ce.qq ?? "");
#endif
            rec.id = Interlocked.Increment(ref _nextRecordId);
            rec.simP = e.P; rec.simD = e.D; rec.simHashed = e.Has;
            lock (_foreignLock)
            {
                _foreignRecords[rec.id] = rec; _foreignByPath[resolvedPath] = rec.id; _foreignLib[rec.id] = lib ?? ""; _foreignOrder.Add(rec.id);
                while (_foreignOrder.Count > 3000)
                {
                    int old = _foreignOrder[0]; _foreignOrder.RemoveAt(0);
                    ImageRecord or;
                    if (_foreignRecords.TryGetValue(old, out or)) { _foreignRecords.Remove(old); _foreignLib.Remove(old); int cur; if (_foreignByPath.TryGetValue(or.path, out cur) && cur == old) _foreignByPath.Remove(or.path); }
                }
            }
            return rec;
        }

#if MACOS
        private static ImageRecord GetOrCreateForeignRecordForPathMac(long fileId, string path, string explicitLibName)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            string lib = explicitLibName ?? ResolveForeignLibraryLabelMac(path);
            var rec = SqliteLoadRecordByPathOrFileIdMac(fileId, path);
            if (rec == null) return null;
            lock (_foreignLock)
            {
                if (_foreignByPath.TryGetValue(path, out int existingId) && _foreignRecords.TryGetValue(existingId, out var existing))
                {
                    if (existing.mtime == rec.mtime && existing.size == rec.size
                        && string.Equals(existing.source, rec.source, StringComparison.Ordinal)
                        && existing.tomatoMeta == rec.tomatoMeta
                        && existing._isTomato == rec._isTomato)
                    {
                        if (!string.IsNullOrEmpty(lib)) _foreignLib[existingId] = lib;
                        return existing;
                    }
                }
            }
            rec.id = Interlocked.Increment(ref _nextRecordId);
            lock (_foreignLock)
            {
                _foreignRecords[rec.id] = rec;
                _foreignByPath[path] = rec.id;
                _foreignLib[rec.id] = lib ?? "";
                _foreignOrder.Add(rec.id);
                while (_foreignOrder.Count > 3000)
                {
                    int old = _foreignOrder[0]; _foreignOrder.RemoveAt(0);
                    if (_foreignRecords.TryGetValue(old, out var or))
                    {
                        _foreignRecords.Remove(old);
                        _foreignLib.Remove(old);
                        if (_foreignByPath.TryGetValue(or.path, out int cur) && cur == old) _foreignByPath.Remove(or.path);
                    }
                }
            }
            return rec;
        }
#endif

        private sealed class SimHit { public ImageRecord Rec; public int Dp, Dd; public bool IsTarget; }

        /// <summary>
        /// 找相似图。allLibs = true：在「已有图库」的全部图片里找；false：只在当前图库里找。
        /// thresholdPct：相似度下限（百分比）；rot / flip：也找旋转 / 翻转过的。
        /// 返回按相似度排好的结果（目标图在结果里时排第一并标为本图）；hashed / total = 范围里已有指纹的 / 全部；
        /// removed = 这次顺手去掉的无效索引（文件已经不在了）。
        /// </summary>
        private static List<SimHit> FindSimilarHits(ImageRecord target, int thresholdPct, bool rot, bool flip, bool allLibs, out int hashed, out int total, out int removed)
        {
            var hits = new List<SimHit>();
            hashed = 0; total = 0; removed = 0;
            if (target == null) return hits;
            var q = BuildSimQuery(target, thresholdPct, rot, flip);
            if (q == null) return hits;
            if (!allLibs)
            {
                foreach (var kv in FindSimilarRecords(target, q, out hashed, out total))
                    hits.Add(new SimHit { Rec = kv.Key, Dp = kv.Value, IsTarget = (kv.Key.id == target.id) });
                return hits;
            }
            var g = GetSimGlobal(false);
            string targetKey = target.origin_tag == "drop" ? null : SimKey(target);
            var raw = new List<KeyValuePair<SimEntry, int>>();
            var dds = new Dictionary<SimEntry, int>();
            foreach (var e in g)
            {
                if (e.Removed) continue;
                total++;
                if (!e.Has) { if (e.Failed) hashed++; continue; }
                hashed++;
                int dd = 0;
                int dp = e.Key == targetKey ? 0 : q.Distance(e.P, e.D, out dd);
                if (dp < 0) continue;
                raw.Add(new KeyValuePair<SimEntry, int>(e, dp)); dds[e] = dd;
            }
            raw.Sort((a, b) =>
            {
                bool ta = a.Key.Key == targetKey, tb = b.Key.Key == targetKey;
                if (ta != tb) return ta ? -1 : 1;
                int c = a.Value.CompareTo(b.Value);
                if (c != 0) return c;
                c = dds[a.Key].CompareTo(dds[b.Key]);
#if MACOS
                return c != 0 ? c : b.Key.Mtime.CompareTo(a.Key.Mtime);
#else
                return c != 0 ? c : b.Key.Ce.t.CompareTo(a.Key.Ce.t);
#endif
            });
            // 当前图库里有的用当前图库的记录（同一 MD5 用去重后留下的那份），其余做成临时记录；文件已经不在的去掉索引
#if MACOS
            bool targetSeen = false;
            const int ResolveBatchSize = 2500;
            for (int batchStart = 0; batchStart < raw.Count && hits.Count < 2000; batchStart += ResolveBatchSize)
            {
                int batchEnd = Math.Min(raw.Count, batchStart + ResolveBatchSize);
                var candKeys = new List<(long FileId, string Md5)>(batchEnd - batchStart);
                for (int ci = batchStart; ci < batchEnd; ci++)
                    candKeys.Add((raw[ci].Key.FileId, ExtractNtqqMd5Key(raw[ci].Key.Path)));
                var curLibMap = SqliteResolveCurrentLibIdsForFilesMac(candKeys);
                for (int ri = batchStart; ri < batchEnd; ri++)
                {
                    if (hits.Count >= 2000) break;
                    var kv = raw[ri];
                    var e = kv.Key;
                    bool isT = targetKey != null && e.Key == targetKey;
                    if (!isT && ResolveSimEntryPath(e) == null)
                    {
                        SimRemoveInvalid(e.Key); removed++; continue;
                    }
                    ImageRecord rec = null;
                    if (curLibMap.TryGetValue(ri - batchStart, out int curLibId) && curLibId > 0)
                    {
                        rec = GetLibraryRecordByIdMac(curLibId);
                        if (rec != null && e.Has) { rec.simP = e.P; rec.simD = e.D; rec.simHashed = true; }
                    }
                    if (rec == null) rec = GetOrCreateForeignRecord(e);
                    if (rec == null) continue;
                    isT = isT || rec.id == target.id;
                    if (isT) targetSeen = true;
                    hits.Add(new SimHit { Rec = rec, Dp = kv.Value, Dd = dds[e], IsTarget = isT });
                }
            }
#else
            Dictionary<string, ImageRecord> byPath, byMd5;
            lock (_stateLock) { byPath = _recByPath; byMd5 = _recByMd5; }
            bool targetSeen = false;
            foreach (var kv in raw)
            {
                if (hits.Count >= 2000) break;
                var e = kv.Key;
                bool isT = targetKey != null && e.Key == targetKey;
                if (!isT && ResolveSimEntryPath(e) == null)
                {
                    SimRemoveInvalid(e.Key); removed++; continue;
                }
                ImageRecord rec = null;
                lock (_stateLock)
                {
                    if (e.Key.StartsWith("m:") && byMd5 != null) byMd5.TryGetValue(e.Key.Substring(2), out rec);
                    if (rec == null && byPath != null) byPath.TryGetValue(e.Path, out rec);
                }
                if (rec == null) rec = GetOrCreateForeignRecord(e);
                if (rec == null) continue;
                isT = isT || ReferenceEquals(rec, target);
                if (isT) targetSeen = true;
                hits.Add(new SimHit { Rec = rec, Dp = kv.Value, Dd = dds[e], IsTarget = isT });
            }
#endif
            // 目标图是当前图库的图、但还不在全部图库列表里（刚收录还没重建）：放到第一位
            if (!targetSeen && target.origin_tag != "drop" && GetRecordById(target.id) != null)
                hits.Insert(0, new SimHit { Rec = target, Dp = 0, IsTarget = true });
            if (removed > 0) LogInfo("找相似图时去掉了 " + removed + " 条无效索引（文件已经不在了）");
            return hits;
        }

        /// <summary>后台第二段：当前图库算完以后，接着给其它图库里还没算过的图算指纹（最新的先）。</summary>
        private static void RunSimIndexOtherLibraries(int my)
        {
            var g = GetSimGlobal(true);
            int totalCount = g.Count;
            var todo = new List<SimEntry>();
            foreach (var e in g) if (!e.Has && !e.Failed && !e.Removed) todo.Add(e);
            if (todo.Count > 0)
            {
#if MACOS
                todo.Sort((a, b) => b.Mtime.CompareTo(a.Mtime));
                LogInfo("相似图索引：当前图库算完了，接着在后台算其它图库里的 " + todo.Count + " 张");
                RunHashWorkers(my, todo.Count, i => todo[i].HashPath, i => todo[i].Key, (i, ok, p, d) =>
                {
                    var te = todo[i];
                    SqliteRecordSimHashMac(te.HashFileId, te.HashPath, te.HashMtime, te.HashSize, ExtractNtqqMd5Key(te.Path), ok, p, d);
                });
#else
                todo.Sort((a, b) => b.Ce.t.CompareTo(a.Ce.t));
                LogInfo("相似图索引：当前图库算完了，接着在后台算其它图库里的 " + todo.Count + " 张");
                RunHashWorkers(my, todo.Count, i => todo[i].HashPath, i => todo[i].Key, null);
#endif
            }
        }
    }
}
