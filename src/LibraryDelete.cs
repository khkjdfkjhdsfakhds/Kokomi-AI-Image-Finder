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
            public string LibraryId = "";
            public bool IsCurrent;
            public bool IsVirtual;
            public int Version;
            public int ProjectionCount;
            public int TotalUnder;                 // 缓存里在这个文件夹下的条目
            public int Shared;                     // 其中和别的图库重叠、会保留的
            public List<string> SharedWith = new List<string>();
            public List<CacheEntry> Entries = new List<CacheEntry>();   // 要删的缓存条目
            public List<string> StarKeys = new List<string>();          // 要删的星标键
            public List<string> ThumbFiles = new List<string>();        // 存在的缩略图文件
            public List<string> ClearScannedRoots = new List<string>(); // 删后需清掉的根目录已扫标记（macOS SQLite）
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
        private static void AutoAddLibrary(string folder, ResolvedLibraryTarget resolved = null)
        {
            try
            {
                string p = NormDir(folder);
                if (p.Length == 0 || !Directory.Exists(p)) return;
                var fav = BuildFolderFav(p);   // 可能要查昵称，放在锁外
                if (resolved != null)
                {
                    if (!string.IsNullOrEmpty(resolved.LibraryId)) fav.library_id = resolved.LibraryId;
                    if (!string.IsNullOrEmpty(resolved.Kind)) fav.kind = resolved.Kind;
                    if (resolved.AccountIds != null && resolved.AccountIds.Count > 0) fav.account_ids = new List<string>(resolved.AccountIds);
                    if (resolved.Roots != null && resolved.Roots.Count > 0) fav.roots = NormalizeDistinctRoots(resolved.Roots);
                }
                bool changed = false;
                lock (_stateLock)
                {
                    if (_config.folder_favs == null) _config.folder_favs = new List<FolderFav>();
                    var same = _config.folder_favs.FirstOrDefault(f => f != null &&
                        ((!string.IsNullOrEmpty(fav.library_id) && string.Equals(f.library_id, fav.library_id, StringComparison.OrdinalIgnoreCase))
                         || string.Equals(NormDir(f.path), p, PathComparison)));
                    if (same != null)
                    {
                        if (string.Equals(same.kind, "qq", StringComparison.OrdinalIgnoreCase)) { same.kind = "qq_single"; changed = true; }
                        if (string.IsNullOrEmpty(same.library_id) && !string.IsNullOrEmpty(fav.library_id)) { same.library_id = fav.library_id; changed = true; }
                        if (same.kind == "qq_single" && fav.kind == "qq_single" && same.name != fav.name && same.name.StartsWith("QQ " + same.qq + " · ", StringComparison.Ordinal) && !fav.name.StartsWith("QQ ", StringComparison.Ordinal))
                        { same.name = fav.name; changed = true; }
                        if ((same.account_ids == null || same.account_ids.Count == 0) && fav.account_ids != null && fav.account_ids.Count > 0)
                        { same.account_ids = new List<string>(fav.account_ids); changed = true; }
                        var oldRoots = NormalizeDistinctRoots(same.roots);
                        var newRoots = NormalizeDistinctRoots(fav.roots);
                        if (newRoots.Count > 0 && !oldRoots.SequenceEqual(newRoots, PathComparer))
                        { same.roots = newRoots; changed = true; }
                        if (changed) _libraryStateVersion++;
                    }
                    else if (_config.folder_favs.Count < 100)
                    {
                        _config.folder_favs.Add(fav);
                        _libraryStateVersion++;
                        changed = true;
                    }
                }
                if (!changed) return;
                SaveConfig();
                LogInfo("已有图库更新：" + fav.name + "（" + p + "）");
            }
            catch (Exception ex) { LogError("自动加入已有图库失败", ex); }
        }

        private static void AutoAddMultiRootLibrary(string folder, List<string> roots, string kind, List<string> accountIds = null, string libraryId = "")
        {
            try
            {
                var normRoots = NormalizeDistinctRoots(roots);
                if (normRoots.Count == 0) return;
                string favKind = string.IsNullOrWhiteSpace(kind) ? "qq_all" : kind.Trim().ToLowerInvariant();
                if (favKind == "qq") favKind = "qq_single";
                string favPath = string.IsNullOrWhiteSpace(folder) ? AllQqAccountsKey : folder.Trim();
                var normAccts = NormalizeDistinctIds(accountIds);
                if (normAccts.Count == 0)
                    foreach (string nr in normRoots)
                    {
                        string aid = ExtractQqAccountIdForPath(nr);
                        if (!string.IsNullOrEmpty(aid) && !normAccts.Contains(aid, StringComparer.OrdinalIgnoreCase)) normAccts.Add(aid);
                    }
                string libId = ComputeLibraryIdForTarget(favKind, favPath, normRoots, normAccts, libraryId);
                bool changed = false;
                lock (_stateLock)
                {
                    if (_config.folder_favs == null) _config.folder_favs = new List<FolderFav>();
                    var same = _config.folder_favs.FirstOrDefault(f => f != null &&
                        (string.Equals(f.library_id, libId, StringComparison.OrdinalIgnoreCase)
                         || (string.Equals(favKind, "qq_all", StringComparison.OrdinalIgnoreCase) && string.Equals(f.kind, "qq_all", StringComparison.OrdinalIgnoreCase))
                         || string.Equals(f.path, favPath, PathComparison)));
                    if (same != null)
                    {
                        if (string.IsNullOrEmpty(same.library_id)) { same.library_id = libId; changed = true; }
                        var oldRoots = NormalizeDistinctRoots(same.roots);
                        if (!oldRoots.SequenceEqual(normRoots, PathComparer) || !string.Equals(same.kind, favKind, StringComparison.OrdinalIgnoreCase))
                        {
                            same.roots = normRoots;
                            same.kind = favKind;
                            changed = true;
                        }
                        var oldAccts = NormalizeDistinctIds(same.account_ids);
                        if (!oldAccts.SequenceEqual(normAccts, StringComparer.OrdinalIgnoreCase))
                        {
                            same.account_ids = normAccts;
                            changed = true;
                        }
                        if (changed) _libraryStateVersion++;
                    }
                    else if (_config.folder_favs.Count < 100)
                    {
                        _config.folder_favs.Add(new FolderFav
                        {
                            library_id = libId,
                            path = favPath,
                            name = favKind == "qq_multi" ? ("QQ 多账号 · " + normAccts.Count + " 个") : favPath,
                            kind = favKind,
                            qq = "",
                            account_ids = normAccts,
                            roots = normRoots
                        });
                        _libraryStateVersion++;
                        changed = true;
                    }
                }
                if (!changed) return;
                SaveConfig();
                LogInfo("已有图库更新：" + favPath + "（" + normRoots.Count + " 个目录）");
            }
            catch (Exception ex) { LogError("自动加入合并图库失败", ex); }
        }

        /// <summary>载入配置时迁移并合并重复的图库：legacy "qq" -> "qq_single"，并补齐确定性 library_id。</summary>
        private static void DedupeFolderFavs()
        {
            if (_config.folder_favs == null) { _config.folder_favs = new List<FolderFav>(); return; }
            var res = new List<FolderFav>();
            foreach (var f in _config.folder_favs)
            {
                if (f == null) continue;
                if (f.roots == null) f.roots = new List<string>();
                if (f.account_ids == null) f.account_ids = new List<string>();
                if (string.Equals(f.kind, "qq", StringComparison.OrdinalIgnoreCase)) f.kind = "qq_single";
                else if (string.IsNullOrEmpty(f.kind)) f.kind = NormalizeLibraryKindValue("", f.path, f.account_ids);
                if (IsMultiRootFav(f))
                {
                    if (string.IsNullOrEmpty(f.path)) f.path = string.Equals(f.kind, "qq_multi", StringComparison.OrdinalIgnoreCase) ? f.library_id : AllQqAccountsKey;
                    if (string.IsNullOrEmpty(f.name)) f.name = f.path;
                    f.roots = NormalizeDistinctRoots(f.roots);
                    f.account_ids = NormalizeDistinctIds(f.account_ids);
                    if (f.account_ids.Count == 0)
                        foreach (string nr in f.roots)
                        {
                            string aid = ExtractQqAccountIdForPath(nr);
                            if (!string.IsNullOrEmpty(aid) && !f.account_ids.Contains(aid, StringComparer.OrdinalIgnoreCase)) f.account_ids.Add(aid);
                        }
                    if (string.IsNullOrEmpty(f.library_id))
                        f.library_id = ComputeLibraryIdForTarget(f.kind, f.path, f.roots, f.account_ids, "");
                    if (string.IsNullOrEmpty(f.path)) f.path = f.library_id;
                    int mi = res.FindIndex(x => string.Equals(x.library_id, f.library_id, StringComparison.OrdinalIgnoreCase)
                        || (IsMultiRootFav(x) && string.Equals(x.path, f.path, PathComparison)));
                    if (mi < 0) res.Add(f);
                    else if (f.roots.Count > res[mi].roots.Count) res[mi] = f;
                    continue;
                }
                if (string.IsNullOrEmpty(f.path)) continue;
                if (string.Equals(f.kind, "qq_single", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(f.qq)) f.qq = ExtractQqAccountIdForPath(f.path);
                    if (f.account_ids.Count == 0 && !string.IsNullOrEmpty(f.qq)) f.account_ids.Add(f.qq);
                }
                f.account_ids = NormalizeDistinctIds(f.account_ids);
                if (f.roots.Count == 0 && Path.IsPathRooted(f.path)) f.roots.Add(NormDir(f.path));
                else f.roots = NormalizeDistinctRoots(f.roots);
                if (string.IsNullOrEmpty(f.library_id))
                    f.library_id = ComputeLibraryIdForTarget(f.kind, f.path, f.roots, f.account_ids, "");
                int i = res.FindIndex(x => !IsMultiRootFav(x) && (string.Equals(x.library_id, f.library_id, StringComparison.OrdinalIgnoreCase) || string.Equals(NormDir(x.path), NormDir(f.path), PathComparison)));
                if (i < 0) res.Add(f);
                else if ((f.name ?? "").Length > (res[i].name ?? "").Length && (res[i].name ?? "").StartsWith("QQ ", StringComparison.Ordinal)) res[i] = f;
            }
            _config.folder_favs = res;
        }

        private static bool MatchesTargetFav(FolderFav fav, string rawTarget, string normTarget, string libraryId = "")
        {
            if (fav == null) return false;
            if (!string.IsNullOrEmpty(libraryId) && !string.IsNullOrEmpty(fav.library_id))
                return string.Equals(fav.library_id, libraryId, StringComparison.OrdinalIgnoreCase);
            if (IsMultiRootFav(fav))
                return string.Equals((fav.path ?? "").Trim(), (rawTarget ?? "").Trim(), PathComparison)
                    || (!string.IsNullOrEmpty(fav.library_id) && string.Equals(fav.library_id, rawTarget, StringComparison.OrdinalIgnoreCase));
            return string.Equals(NormDir(fav.path), normTarget, PathComparison);
        }

        private static bool IsTargetCurrentLibraryLocked(FolderFav targetFav, string normTarget, string rawTarget, string libraryId)
        {
            if (!string.IsNullOrEmpty(_currentLibraryId) && !string.IsNullOrEmpty(libraryId))
                return string.Equals(_currentLibraryId, libraryId, StringComparison.OrdinalIgnoreCase);
            string cur = _currentFolder ?? "";
            if (cur.Length == 0) return false;
            if (targetFav != null && !string.IsNullOrEmpty(targetFav.library_id) && !string.IsNullOrEmpty(_currentLibraryId))
                return string.Equals(_currentLibraryId, targetFav.library_id, StringComparison.OrdinalIgnoreCase);
            if (targetFav != null && IsMultiRootFav(targetFav))
                return string.Equals(cur, targetFav.path, PathComparison);
            return string.Equals(NormDir(cur), normTarget, PathComparison);
        }

        private static LibraryPurgePlan PlanLibraryPurge(string target, int thumbBudgetMs, string libraryId = "")
        {
            string rawTarget = (target ?? "").Trim();
            string normTarget = Path.IsPathRooted(rawTarget) ? NormDir(rawTarget) : rawTarget;
            string reqLibId = (libraryId ?? "").Trim();
            string cur;
            string curLibId;
            List<string> curRoots;
            List<FolderFav> favs;
            int snapVer;
            lock (_stateLock)
            {
                snapVer = _libraryStateVersion;
                cur = _currentFolder ?? "";
                curLibId = _currentLibraryId ?? "";
                curRoots = new List<string>(_currentRoots);
                favs = FolderFavsSnapshotLocked();
            }
            var targetFav = favs.FirstOrDefault(f => MatchesTargetFav(f, rawTarget, normTarget, reqLibId));
            string resolvedLibId = targetFav != null ? targetFav.library_id : reqLibId;
            var targetRoots = targetFav != null ? FolderFavRoots(targetFav) : (Path.IsPathRooted(normTarget) ? new List<string> { normTarget } : new List<string>());
            bool isVirtual = targetFav != null && (string.Equals(targetFav.kind, "qq_all", StringComparison.OrdinalIgnoreCase)
                || string.Equals(targetFav.kind, "qq_multi", StringComparison.OrdinalIgnoreCase));
            var plan = new LibraryPurgePlan
            {
                Target = targetFav != null ? targetFav.path : normTarget,
                LibraryId = resolvedLibId,
                IsVirtual = isVirtual,
                Version = snapVer
            };
            plan.IsCurrent = (curLibId.Length > 0 && resolvedLibId.Length > 0 && string.Equals(curLibId, resolvedLibId, StringComparison.OrdinalIgnoreCase))
                || (cur.Length > 0 && ((targetFav != null && IsMultiRootFav(targetFav) && string.Equals(cur, targetFav.path, PathComparison))
                    || string.Equals(NormDir(cur), normTarget, PathComparison)));

            if (isVirtual)
            {
#if MACOS
                int projCnt, underlyingCnt;
                SqlitePlanVirtualPurge(resolvedLibId, targetRoots, out projCnt, out underlyingCnt);
                plan.ProjectionCount = projCnt;
                plan.Shared = underlyingCnt;
                plan.TotalUnder = underlyingCnt;
#endif
                return plan;
            }

            // 其它还在的实体/单库图库以及用户保存的 qq_multi 组合（含正在打开的）：和它们重叠的物理缓存条目保留（虚拟 qq_all 不阻塞实体删除）
            var others = new List<KeyValuePair<string, string>>();   // (前缀, 名字)
            foreach (var f in favs)
            {
                if (MatchesTargetFav(f, rawTarget, normTarget, resolvedLibId)) continue;
                if (string.Equals(f.kind, "qq_all", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(f.path, AllQqAccountsKey, StringComparison.Ordinal))
                    continue;
                var fRoots = FolderFavRoots(f);
                if (fRoots.Count == 0 && string.Equals(f.kind, "qq_multi", StringComparison.OrdinalIgnoreCase) &&
                    f.account_ids != null && f.account_ids.Count > 0)
                {
                    var wantAccts = new HashSet<string>(f.account_ids, StringComparer.OrdinalIgnoreCase);
                    CollectDetectedAccountRoots(wantAccts, fRoots, null);
                    fRoots = NormalizeDistinctRoots(fRoots);
                }
                foreach (string r in fRoots)
                    others.Add(new KeyValuePair<string, string>(DirectoryPrefix(r), f.name));
            }
            if (!plan.IsCurrent)
            {
                if (curRoots.Count > 0)
                {
                    foreach (string cr in curRoots)
                    {
                        string cp = DirectoryPrefix(NormDir(cr));
                        if (!others.Any(o => string.Equals(o.Key, cp, PathComparison)))
                            others.Add(new KeyValuePair<string, string>(cp, "正在打开的图库"));
                    }
                }
                else if (cur.Length > 0 && Path.IsPathRooted(cur) && !others.Any(o => string.Equals(o.Key, DirectoryPrefix(NormDir(cur)), PathComparison)))
                    others.Add(new KeyValuePair<string, string>(DirectoryPrefix(NormDir(cur)), "正在打开的图库"));
            }

            foreach (string tr in targetRoots)
            {
                string trPrefix = DirectoryPrefix(tr);
                if (!others.Any(o => string.Equals(trPrefix, o.Key, PathComparison) || PathUnder(trPrefix, o.Key)))
                    plan.ClearScannedRoots.Add(tr);
            }

            var sharedNames = new HashSet<string>();
            var purgeMd5 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var purgePaths = new HashSet<string>(PathComparer);
#if MACOS
            SqlitePlanPurge(targetRoots, others, plan.Entries, purgePaths, purgeMd5, sharedNames, ref plan.TotalUnder, ref plan.Shared);
#else
            string prefix = DirectoryPrefix(plan.Target);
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
                        if (purgePaths.Count == 0) break;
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

        private static Dictionary<string, object> PreviewLibraryDelete(string path, string libraryId = "")
        {
            var plan = PlanLibraryPurge(path, 4000, libraryId);
            return new Dictionary<string, object>
            {
                { "ok", true }, { "path", plan.Target }, { "library_id", plan.LibraryId }, { "virtual", plan.IsVirtual }, { "is_current", plan.IsCurrent },
                { "index", plan.IsVirtual ? plan.ProjectionCount : plan.Entries.Count }, { "shared", plan.Shared }, { "shared_with", plan.SharedWith },
                { "stars", plan.StarKeys.Count }, { "thumbs", plan.ThumbEstimate }, { "thumb_bytes", plan.ThumbBytes }, { "thumbs_estimated", plan.ThumbEstimated }
            };
        }

        private static string _deletingLibrary;   // 正在删除的图库标识（ID 或规范路径，在 _stateLock 下访问）
        private static List<string> _deletingLibraryRoots = new List<string>();

        /// <summary>正在删除这个文件夹 / library_id（或物理删库涵盖其上下级）时返回 true：/api/scan 据此拒绝扫描。</summary>
        private static bool IsLibraryBeingDeleted(string folderOrLibId)
        {
            string d;
            List<string> delRoots;
            lock (_stateLock)
            {
                d = _deletingLibrary;
                delRoots = _deletingLibraryRoots != null ? new List<string>(_deletingLibraryRoots) : new List<string>();
            }
            if (string.IsNullOrEmpty(d)) return false;
            if (string.Equals(folderOrLibId, d, StringComparison.OrdinalIgnoreCase)) return true;
            if (!Path.IsPathRooted(folderOrLibId ?? "")) return false;
            string f = NormDir(folderOrLibId);
            if (delRoots.Count > 0)
            {
                foreach (string r in delRoots)
                {
                    if (string.IsNullOrEmpty(r) || !Path.IsPathRooted(r)) continue;
                    string nr = NormDir(r);
                    if (string.Equals(f, nr, PathComparison) || PathUnder(DirectoryPrefix(f), DirectoryPrefix(nr)) || PathUnder(DirectoryPrefix(nr), DirectoryPrefix(f)))
                        return true;
                }
                return false;
            }
            if (!Path.IsPathRooted(d)) return false;
            return string.Equals(f, d, PathComparison) || PathUnder(DirectoryPrefix(f), DirectoryPrefix(d)) || PathUnder(DirectoryPrefix(d), DirectoryPrefix(f));
        }

        /// <summary>
        /// 删除图库（v2.4/v3.0）：
        /// · 持锁校验 _libraryStateVersion 与当前打开图库，避免计划与删除之间并发切换造成误删；
        /// · 虚拟多账号图库（qq_all / qq_multi）仅清理自身的 library_image 投影与收藏条目，不碰底层共享的 file/file_analysis/root_scanned/缩略图。
        /// </summary>
        private static Dictionary<string, object> DeleteLibrary(string path, string libraryId = "")
        {
            string rawTarget = (path ?? "").Trim();
            string target = Path.IsPathRooted(rawTarget) ? NormDir(rawTarget) : rawTarget;
            string reqLibId = (libraryId ?? "").Trim();

            FolderFav targetFav = null;
            LibraryPurgePlan plan = null;
            bool lockAcquired = false;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                plan = PlanLibraryPurge(rawTarget, -1, reqLibId);
                lock (_stateLock)
                {
                    if (_deletingLibrary != null) return new Dictionary<string, object> { { "error", "另一个图库正在删除，请稍后再试。" } };
                    if (_scanning) return new Dictionary<string, object> { { "error", "正在扫描，等扫描结束再删除。" } };
                    targetFav = FolderFavsSnapshotLocked().FirstOrDefault(f => MatchesTargetFav(f, rawTarget, target, reqLibId));
                    if (targetFav == null)
                        return new Dictionary<string, object> { { "error", "「已有图库」里没有这个图库（可能已经删过了），请刷新页面。" } };
                    bool isMulti = IsMultiRootFav(targetFav);
                    if (!isMulti && (target.Length == 0 || !Path.IsPathRooted(target) || target == Path.GetPathRoot(target)
#if !MACOS
                        || target.Length < 3 || target[1] != ':' && !target.StartsWith(@"\\")
#endif
                       ))
                        return new Dictionary<string, object> { { "error", "路径不对：" + path } };

                    if (IsTargetCurrentLibraryLocked(targetFav, target, rawTarget, targetFav.library_id))
                        return new Dictionary<string, object> { { "error", "这是正在打开的图库，先切换到别的图库再删除。" } };
                    if (_libraryStateVersion != plan.Version) continue; // 并发变动：释放锁后重新评估共享与激活状态

                    _deletingLibrary = !string.IsNullOrEmpty(targetFav.library_id) ? targetFav.library_id : target;
                    _deletingLibraryRoots = plan.IsVirtual ? new List<string>() : FolderFavRoots(targetFav);
                    _libraryStateVersion++;
                    lockAcquired = true;
                    break;
                }
            }
            if (!lockAcquired)
                return new Dictionary<string, object> { { "error", "图库状态正在变化，请稍后再试。" } };

            var sw = Stopwatch.StartNew();
            try
            {
                DropWarmLibraryUnder(targetFav.path, targetFav.library_id);
                int indexRemoved = 0;
                if (plan.IsVirtual)
                {
#if MACOS
                    if (!SqliteDeleteVirtualProjection(targetFav.library_id, out indexRemoved))
                        return new Dictionary<string, object> { { "error", "缓存数据库正被占用或写入失败，这次没有删除（图库还在列表里，稍后再删一次即可）。" } };
#else
                    // 虚拟多账号图库在 Windows 端不维护独立物理投影，仅清理收藏配置条目
                    indexRemoved = 0;
#endif
                }
                else
                {
#if MACOS
                    if (!SqliteTryDeletePaths(plan.Entries.Select(ce => ce.p), out indexRemoved, plan.ClearScannedRoots))
                        return new Dictionary<string, object> { { "error", "缓存数据库正被占用或写入失败，这次没有删除（图库还在列表里，稍后再删一次即可）。" } };
#else
                    if (plan.Entries.Count > 0)
                    {
                        lock (_cacheFileLock)
                        {
                            var mem = EnsureCacheLoadedLocked();
                            if (_cacheLoadIncomplete)
                                return new Dictionary<string, object> { { "error", "缓存文件这次没能完整读取，为了安全这次不删。重启检索器后再试。" } };
                            foreach (var ce in plan.Entries) if (mem.Remove(ce.p)) indexRemoved++;
                            int oldLoaded = _cacheLoadedCount;
                            _cacheLoadedCount = Math.Min(_cacheLoadedCount, mem.Count);
                            if (!CompactCacheFile())
                            {
                                foreach (var ce in plan.Entries) mem[ce.p] = ce;
                                _cacheLoadedCount = oldLoaded;
                                return new Dictionary<string, object> { { "error", "缓存文件正被占用，这次没有删除（图库还在列表里，稍后再删一次即可）。" } };
                            }
                        }
                    }
#endif
                }
                // ② 从列表去掉
                bool favIsMulti = IsMultiRootFav(targetFav);
                lock (_stateLock)
                {
                    if (_config.folder_favs != null)
                        _config.folder_favs = _config.folder_favs.Where(f => !MatchesTargetFav(f, rawTarget, target, targetFav.library_id)).ToList();
                    bool clearLast = (!string.IsNullOrEmpty(_config.last_library_id) && !string.IsNullOrEmpty(targetFav.library_id) && string.Equals(_config.last_library_id, targetFav.library_id, StringComparison.OrdinalIgnoreCase))
                        || (favIsMulti && string.Equals(_config.last_folder, targetFav.path, PathComparison))
                        || string.Equals(NormDir(_config.last_folder), target, PathComparison);
                    if (clearLast)
                    {
                        _config.last_folder = "";
                        _config.last_library_id = "";
                        _config.last_library_kind = "";
                        _config.last_account_ids = new List<string>();
                        _config.last_roots = new List<string>();
                    }
                    _libraryStateVersion++;
                }
                SaveConfig();
                int thumbsRemoved = 0; long thumbBytes = 0;
                if (!plan.IsVirtual)
                {
                    CountPlanThumbs(plan, 0);
                    foreach (string tp in plan.ThumbFiles)
                    {
                        try { var fi = new FileInfo(tp); if (fi.Exists) { long len = fi.Length; fi.Delete(); thumbsRemoved++; thumbBytes += len; } } catch { }
                    }
                    if (thumbsRemoved > 0 && _thumbCacheBytes >= 0)
                    {
                        _thumbCacheBytes = Math.Max(0, _thumbCacheBytes - thumbBytes);
                        _thumbCacheFiles = Math.Max(0, _thumbCacheFiles - thumbsRemoved);
                    }
                }
                LogInfo("删除图库（" + (plan.IsVirtual ? "虚拟投影" : "实体缓存") + "）：索引 " + indexRemoved + " 条、缩略图 " + thumbsRemoved + " 个（" + (thumbBytes >> 20) + " MB），保留共享 " + plan.Shared + " 条，耗时 " + sw.ElapsedMilliseconds + " ms");
                return new Dictionary<string, object>
                {
                    { "ok", true }, { "virtual", plan.IsVirtual }, { "library_id", targetFav.library_id }, { "index", indexRemoved },
                    { "stars_kept", plan.StarKeys.Count }, { "thumbs", thumbsRemoved }, { "thumb_bytes", thumbBytes },
                    { "shared", plan.Shared }, { "folder_favs", FolderFavsSnapshot() }
                };
            }
            finally
            {
                lock (_stateLock)
                {
                    _deletingLibrary = null;
                    _deletingLibraryRoots = new List<string>();
                    _libraryStateVersion++;
                }
            }
        }
    }
}
