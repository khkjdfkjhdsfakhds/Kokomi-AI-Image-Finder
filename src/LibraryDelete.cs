using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace TiefseeFilterApp
{
    // === 已有图库：扫描过的图库自动加入列表；删除图库时连带删掉它的缓存数据（v2.4，2026-12-03）===
    // 列表仍存在配置 folder_favs 里（v2.1 叫「图库收藏」）。删除 = 从列表去掉 + 删掉只属于这个图库的：
    //   · 索引（tiefsee_filter_cache.jsonl 里路径在该文件夹下的条目，重写缓存文件：写临时文件 + 原子替换）
    //   · 星标（非 NTQQ 文件的「path:」键；NTQQ 的 MD5 键只有别的图库里都没有这张图时才删）
    //   · 缩略图（按 路径|修改时间|大小 算出 thumb_cache 里的文件名）
    // 和列表里其它图库（或正在打开的图库）重叠的部分（例如「全部月份」和其中某个月）一律保留。
    // 不删：原图文件、聊天记录档案（image_sources.tsv / qq_people / qq_groups）、QQ 映射表。正在打开的图库不能删。
    internal static partial class Program
    {
        private sealed class LibraryPurgePlan
        {
            public string Target = "";
            public bool IsCurrent;
            public int TotalUnder;                 // 缓存里在这个文件夹下的条目
            public int Shared;                     // 其中和别的图库重叠、会保留的
            public List<string> SharedWith = new List<string>();
            public List<CacheEntry> Entries = new List<CacheEntry>();   // 要删的缓存条目
            public List<string> StarKeys = new List<string>();          // 要删的星标键
            public List<string> ThumbFiles = new List<string>();        // 存在的缩略图文件
            public long ThumbBytes;
            public bool ThumbEstimated;            // 文件太多、统计超时：按比例估算
            public int ThumbEstimate;
        }

        private static string NormDir(string p)
        {
            string value = (p ?? "").Trim().Trim('"');
            if (value.Length == 0) return "";
            try
            {
                string full = Path.GetFullPath(value);
#if MACOS
                if (Directory.Exists(full)) full = NativeMethods.ResolveExistingPath(full);
#endif
                string trimmed = TrimDirectoryEnd(full);
                return trimmed.Length == 0 ? Path.GetPathRoot(full) : trimmed;
            }
            catch { return TrimDirectoryEnd(value); }
        }

        private static bool PathUnder(string path, string dirPrefix) // dirPrefix 以 \ 结尾
        {
            return path != null && path.StartsWith(dirPrefix, PathComparison);
        }

        /// <summary>
        /// 扫描时自动加入「已有图库」：已在列表里就不加（检查和加入在同一把锁里，两处同时调用也不会重复）；
        /// 已有的 QQ 图库名字还是「QQ 号码 · …」而现在能查到昵称时，顺便补上昵称（用户改过的名字不动）。
        /// </summary>
        private static void AutoAddLibrary(string folder)
        {
            try
            {
                string p = NormDir(folder);
                if (p.Length == 0 || !Directory.Exists(p)) return;
                var fav = BuildFolderFav(p);   // 可能要查昵称，放在锁外
                bool changed = false;
                lock (_stateLock)
                {
                    if (_config.folder_favs == null) _config.folder_favs = new List<FolderFav>();
                    var same = _config.folder_favs.FirstOrDefault(f => f != null && string.Equals(NormDir(f.path), p, PathComparison));
                    if (same != null)
                    {
                        if (same.kind == "qq" && fav.kind == "qq" && same.name != fav.name && same.name.StartsWith("QQ " + same.qq + " · ", StringComparison.Ordinal) && !fav.name.StartsWith("QQ ", StringComparison.Ordinal))
                        { same.name = fav.name; changed = true; }
                    }
                    else if (_config.folder_favs.Count < 100) { _config.folder_favs.Add(fav); changed = true; }
                }
                if (!changed) return;
                SaveConfig();
                LogInfo("已有图库更新：" + fav.name + "（" + p + "）");
            }
            catch (Exception ex) { LogError("自动加入已有图库失败", ex); }
        }

        /// <summary>载入配置时合并重复的图库（v2.4 刚上线时启动瞬间可能加重两条）：同一路径只留一条，优先留名字更完整的。</summary>
        private static void DedupeFolderFavs()
        {
            if (_config.folder_favs == null) { _config.folder_favs = new List<FolderFav>(); return; }
            var res = new List<FolderFav>();
            foreach (var f in _config.folder_favs)
            {
                if (f == null || string.IsNullOrEmpty(f.path)) continue;
                int i = res.FindIndex(x => string.Equals(NormDir(x.path), NormDir(f.path), PathComparison));
                if (i < 0) res.Add(f);
                else if ((f.name ?? "").Length > (res[i].name ?? "").Length && (res[i].name ?? "").StartsWith("QQ ", StringComparison.Ordinal)) res[i] = f;
            }
            _config.folder_favs = res;
        }

        private static LibraryPurgePlan PlanLibraryPurge(string target, int thumbBudgetMs)
        {
            var plan = new LibraryPurgePlan { Target = NormDir(target) };
            string prefix = DirectoryPrefix(plan.Target);
            string cur;
            List<FolderFav> favs;
            lock (_stateLock) { cur = _currentFolder ?? ""; favs = FolderFavsSnapshotLocked(); }
            plan.IsCurrent = cur.Length > 0 && string.Equals(NormDir(cur), plan.Target, PathComparison);
            // 其它还在的图库（含正在打开的）：和它们重叠的数据保留
            var others = new List<KeyValuePair<string, string>>();   // (前缀, 名字)
            foreach (var f in favs)
            {
                string d = NormDir(f.path);
                if (!string.Equals(d, plan.Target, PathComparison)) others.Add(new KeyValuePair<string, string>(DirectoryPrefix(d), f.name));
            }
            if (cur.Length > 0 && !plan.IsCurrent && !others.Any(o => string.Equals(o.Key, DirectoryPrefix(NormDir(cur)), PathComparison)))
                others.Add(new KeyValuePair<string, string>(DirectoryPrefix(NormDir(cur)), "正在打开的图库"));

            var sharedNames = new HashSet<string>();
            var purgeMd5 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var purgePaths = new HashSet<string>(PathComparer);
#if MACOS
            SqlitePlanPurge(plan.Target, others, plan.Entries, purgePaths, purgeMd5, sharedNames, ref plan.TotalUnder, ref plan.Shared);
#else
            lock (_cacheFileLock)
            {
                var mem = EnsureCacheLoadedLocked();
                foreach (var kv in mem)
                {
                    if (!PathUnder(kv.Key, prefix)) continue;
                    plan.TotalUnder++;
                    bool shared = false;
                    foreach (var o in others) if (PathUnder(kv.Key, o.Key)) { shared = true; sharedNames.Add(o.Value); }
                    if (shared) { plan.Shared++; continue; }
                    plan.Entries.Add(kv.Value);
                    purgePaths.Add(kv.Key);
                    string m = ExtractNtqqMd5Key(kv.Key);
                    if (m.Length > 0) purgeMd5.Add(m);
                }
                // 同一张 NTQQ 图（同 MD5）在别处还有：星标保留
                if (purgeMd5.Count > 0)
                    foreach (var key in mem.Keys)
                    {
                        if (purgePaths.Contains(key)) continue;
                        string m = ExtractNtqqMd5Key(key);
                        if (m.Length > 0) purgeMd5.Remove(m);
                        if (purgeMd5.Count == 0) break;
                    }
            }
#endif
            plan.SharedWith = sharedNames.ToList();
            lock (_starLock)
            {
                var stars = EnsureStarsLoadedLocked();
                if (stars != null)
                {
                    foreach (string m in purgeMd5) if (stars.ContainsKey(m)) plan.StarKeys.Add(m);
                    foreach (string p in purgePaths) { string k = StarKeyOf(p); if (stars.ContainsKey(k)) plan.StarKeys.Add(k); }
                }
            }
            if (thumbBudgetMs >= 0) CountPlanThumbs(plan, thumbBudgetMs);
            return plan;
        }

        /// <summary>缩略图：按缓存里记的修改时间 / 大小算文件名（与 GetThumbPath 一致）；budgetMs > 0 时限时统计、按比例估算，0 = 全部。</summary>
        private static void CountPlanThumbs(LibraryPurgePlan plan, int thumbBudgetMs)
        {
            var sw = Stopwatch.StartNew();
            int checkedN = 0;
            foreach (var ce in plan.Entries)
            {
                if (thumbBudgetMs > 0 && sw.ElapsedMilliseconds > thumbBudgetMs) { plan.ThumbEstimated = true; break; }
                checkedN++;
                string tp = GetThumbPath(new ImageRecord { path = ce.p, mtime = ce.t, size = ce.s });
                try { var fi = new FileInfo(tp); if (fi.Exists) { plan.ThumbFiles.Add(tp); plan.ThumbBytes += fi.Length; } } catch { }
            }
            plan.ThumbEstimate = plan.ThumbEstimated && checkedN > 0 ? (int)((long)plan.ThumbFiles.Count * plan.Entries.Count / checkedN) : plan.ThumbFiles.Count;
            if (plan.ThumbEstimated && checkedN > 0) plan.ThumbBytes = plan.ThumbBytes * plan.Entries.Count / checkedN;
        }

        private static Dictionary<string, object> PreviewLibraryDelete(string path)
        {
            var plan = PlanLibraryPurge(path, 4000);
            return new Dictionary<string, object>
            {
                { "ok", true }, { "path", plan.Target }, { "is_current", plan.IsCurrent },
                { "index", plan.Entries.Count }, { "shared", plan.Shared }, { "shared_with", plan.SharedWith },
                { "stars", plan.StarKeys.Count }, { "thumbs", plan.ThumbEstimate }, { "thumb_bytes", plan.ThumbBytes }, { "thumbs_estimated", plan.ThumbEstimated }
            };
        }

        private static string _deletingLibrary;   // 正在删除的图库（这期间不允许扫描它，审查 A5）

        /// <summary>正在删除这个文件夹（或它的上级 / 下级）时返回 true：/api/scan 据此拒绝扫描。</summary>
        private static bool IsLibraryBeingDeleted(string folder)
        {
            string d = _deletingLibrary;
            if (string.IsNullOrEmpty(d)) return false;
            string f = NormDir(folder);
            return string.Equals(f, d, PathComparison) || PathUnder(DirectoryPrefix(f), DirectoryPrefix(d)) || PathUnder(DirectoryPrefix(d), DirectoryPrefix(f));
        }

        /// <summary>
        /// 删除图库（v2.4，v2.9 按审查 A5 / B3 改）：
        /// · 只接受「已有图库」列表里的路径；正在打开的、正在扫描时都不能删，开始修改前在锁里再查一次；
        /// · **星标一律保留**（星标按图片 MD5 / 路径记，以后重新扫描这个文件夹星标还在）；
        /// · 先删索引（重写缓存文件），成功后才从列表去掉、再删缩略图；索引没删成就什么都不动，图库留在列表里可以再删。
        /// </summary>
        private static Dictionary<string, object> DeleteLibrary(string path)
        {
            string target = NormDir(path);
            if (target.Length == 0 || !Path.IsPathRooted(target) || target == Path.GetPathRoot(target)
#if !MACOS
                || target.Length < 3 || target[1] != ':' && !target.StartsWith(@"\\")
#endif
               )
                return new Dictionary<string, object> { { "error", "路径不对：" + path } };
            bool inList;
            lock (_stateLock) { inList = FolderFavsSnapshotLocked().Any(f => string.Equals(NormDir(f.path), target, PathComparison)); }
            if (!inList) return new Dictionary<string, object> { { "error", "「已有图库」里没有这个图库（可能已经删过了），请刷新页面。" } };

            DropWarmLibraryUnder(target);              // 10 分钟内记住的正好是这个图库：一起放掉（v3.4）
            var plan = PlanLibraryPurge(target, -1);   // 先不算缩略图，删完索引再算（以前要先花几十秒统计缩略图，期间切到这个图库会出事）
            var sw = Stopwatch.StartNew();
            lock (_stateLock)
            {
                if (_deletingLibrary != null) return new Dictionary<string, object> { { "error", "另一个图库正在删除，请稍后再试。" } };
                if (_scanning) return new Dictionary<string, object> { { "error", "正在扫描，等扫描结束再删除。" } };
                string cur = _currentFolder ?? "";
                if (cur.Length > 0 && string.Equals(NormDir(cur), target, PathComparison))
                    return new Dictionary<string, object> { { "error", "这是正在打开的图库，先切换到别的图库再删除。" } };
                _deletingLibrary = target;
            }
            try
            {
                // ① 索引：从内存去掉后重写缓存文件；失败就放回内存、什么都不改（图库留在列表里，可以稍后再删）
                int indexRemoved = 0;
                if (plan.Entries.Count > 0)
                {
#if MACOS
                    indexRemoved = SqliteDeletePaths(plan.Entries.Select(ce => ce.p));
#else
                    lock (_cacheFileLock)
                    {
                        var mem = EnsureCacheLoadedLocked();
                        if (_cacheLoadIncomplete)
                            return new Dictionary<string, object> { { "error", "缓存文件这次没能完整读取，为了安全这次不删。重启检索器后再试。" } };
                        foreach (var ce in plan.Entries) if (mem.Remove(ce.p)) indexRemoved++;
                        int oldLoaded = _cacheLoadedCount;
                        _cacheLoadedCount = Math.Min(_cacheLoadedCount, mem.Count);   // 这次是有意变少：放行压缩前的条数检查
                        if (!CompactCacheFile())
                        {
                            foreach (var ce in plan.Entries) mem[ce.p] = ce;
                            _cacheLoadedCount = oldLoaded;
                            return new Dictionary<string, object> { { "error", "缓存文件正被占用，这次没有删除（图库还在列表里，稍后再删一次即可）。" } };
                        }
                    }
#endif
                }
                // ② 从列表去掉
                lock (_stateLock)
                {
                    if (_config.folder_favs != null)
                        _config.folder_favs = _config.folder_favs.Where(f => f != null && !string.Equals(NormDir(f.path), target, PathComparison)).ToList();
                    if (string.Equals(NormDir(_config.last_folder), target, PathComparison)) _config.last_folder = "";
                }
                SaveConfig();
                // ③ 缩略图（可能比较慢，但这时已经不影响别的数据）
                CountPlanThumbs(plan, 0);
                int thumbsRemoved = 0; long thumbBytes = 0;
                foreach (string tp in plan.ThumbFiles)
                {
                    try { var fi = new FileInfo(tp); if (fi.Exists) { long len = fi.Length; fi.Delete(); thumbsRemoved++; thumbBytes += len; } } catch { }
                }
                if (thumbsRemoved > 0 && _thumbCacheBytes >= 0)
                {
                    _thumbCacheBytes = Math.Max(0, _thumbCacheBytes - thumbBytes);
                    _thumbCacheFiles = Math.Max(0, _thumbCacheFiles - thumbsRemoved);
                }
                LogInfo("删除图库：索引 " + indexRemoved + " 条、缩略图 " + thumbsRemoved + " 个（" + (thumbBytes >> 20) + " MB），星标保留，与其它图库共用而保留 " + plan.Shared + " 条，耗时 " + sw.ElapsedMilliseconds + " ms");
                return new Dictionary<string, object>
                {
                    { "ok", true }, { "index", indexRemoved }, { "stars_kept", plan.StarKeys.Count }, { "thumbs", thumbsRemoved }, { "thumb_bytes", thumbBytes },
                    { "shared", plan.Shared }, { "folder_favs", FolderFavsSnapshot() }
                };
            }
            finally { _deletingLibrary = null; }
        }
    }
}
