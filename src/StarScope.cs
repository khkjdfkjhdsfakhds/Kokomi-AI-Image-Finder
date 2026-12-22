using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TiefseeFilterApp
{
    // === 只看星标的范围（v1.46/v2.0）：默认看「已有图库」里全部图库的星标图，也能只看当前图库或某一个图库 ===
    // · macOS 上通过 SQLite 直接按各已保存图库的稳定 library_id 与 FolderFavRoots（支持 qq_all / qq_multi / qq_single / folder 3 重叠图库）
    //   独立计算成员与最佳代表，绝不从单一 SimEntry.Lib 反推图库归属。
    // · 当前图库里有的（同一 file_id / 同一 MD5 / 同一路径）一律复用当前图库的记录；其它图库的做成临时记录（带 lib 标签，支持看大图/看提示词/取消星标）。
    internal static partial class Program
    {
        private static string StarScopeRoot(string path) { return DirectoryPrefix(path); }

        /// <summary>范围就是当前图库（"current"，或者选的图库 library_id / path 正好是现在打开的这个）：直接用当前图库的记录。</summary>
        private static bool IsCurrentStarScope(string scope)
        {
            if (string.IsNullOrEmpty(scope) || string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.Equals(scope, "current", StringComparison.OrdinalIgnoreCase)) return true;
            string cur, curLibId;
            lock (_stateLock) { cur = _currentFolder ?? ""; curLibId = _currentLibraryId ?? ""; }
            if (curLibId.Length > 0 && string.Equals(scope, curLibId, StringComparison.OrdinalIgnoreCase)) return true;
            if (cur.Length > 0)
            {
                if (string.Equals(scope, cur, PathComparison)) return true;
                if (Path.IsPathRooted(scope) && Path.IsPathRooted(cur) && string.Equals(StarScopeRoot(scope), StarScopeRoot(cur), PathComparison)) return true;
            }
            // 也检查是否命中与当前 library_id 相同的收藏图库
            var favs = FolderFavsSnapshot();
            for (int i = 0; i < favs.Count; i++)
            {
                var f = favs[i];
                if (f == null) continue;
                bool matchScope = (!string.IsNullOrEmpty(f.library_id) && string.Equals(scope, f.library_id, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(f.path) && string.Equals(scope, f.path, PathComparison))
                    || (Path.IsPathRooted(scope) && Path.IsPathRooted(f.path) && string.Equals(StarScopeRoot(scope), StarScopeRoot(f.path), PathComparison));
                if (matchScope && IsFavCurrentLibrary(f, cur, curLibId)) return true;
            }
            return false;
        }

        private static bool IsFavCurrentLibrary(FolderFav f, string curFolder, string curLibId)
        {
            if (f == null) return false;
            if (!string.IsNullOrEmpty(curLibId) && !string.IsNullOrEmpty(f.library_id)
                && string.Equals(f.library_id, curLibId, StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrEmpty(curFolder) && !string.IsNullOrEmpty(f.path))
            {
                if (string.Equals(f.path, curFolder, PathComparison)) return true;
                if (Path.IsPathRooted(f.path) && Path.IsPathRooted(curFolder)
                    && string.Equals(StarScopeRoot(f.path), StarScopeRoot(curFolder), PathComparison)) return true;
            }
            return false;
        }

        private static string StarKeyOfSimEntry(SimEntry e)
        {
            return e.Key.StartsWith("m:", StringComparison.Ordinal) ? e.Key.Substring(2) : "path:" + PathKey(e.Path);
        }

        /// <summary>
        /// 范围是「全部图库」或某个别的图库时，「只看星标」的候选：打了星标（含这次运行里刚取消、还要留在原位的）的图。
        /// 之后照常走其它筛选条件和「是不是星标」的判断。
        /// </summary>
        private static List<ImageRecord> StarredAcrossLibraries(string scope, List<ImageRecord> current)
        {
#if MACOS
            return StarredAcrossLibrariesMac(scope);
#else
            var starKeys = GetStarTimesSnapshot(true);
            var res = new List<ImageRecord>();
            var seen = new HashSet<ImageRecord>();
            string root = scope == "all" ? null : StarScopeRoot(scope);
            foreach (var r in current)
                if (starKeys.ContainsKey(StarKeyOf(r)) && (root == null || r.path.StartsWith(root, PathComparison)) && seen.Add(r)) res.Add(r);
            Dictionary<string, ImageRecord> byPath, byMd5;
            lock (_stateLock) { byPath = _recByPath; byMd5 = _recByMd5; }
            foreach (var e in SimGlobalForStars())
            {
                if (e.Removed || !starKeys.ContainsKey(StarKeyOfSimEntry(e))) continue;
                if (root != null && !e.Path.StartsWith(root, PathComparison) && !e.HashPath.StartsWith(root, PathComparison)) continue;
                ImageRecord rec = null;
                lock (_stateLock)
                {
                    if (e.Key.StartsWith("m:", StringComparison.Ordinal) && byMd5 != null) byMd5.TryGetValue(e.Key.Substring(2), out rec);
                    if (rec == null && byPath != null) byPath.TryGetValue(e.Path, out rec);
                }
                if (rec == null)
                {
                    if (ResolveSimEntryPath(e) == null) continue;
                    rec = GetOrCreateForeignRecord(e);
                }
                if (rec != null && seen.Add(rec)) res.Add(rec);
            }
            return res;
#endif
        }

        /// <summary>/api/star_scopes：星标按钮旁的下拉用——全部图库 / 当前图库 / 每个图库各有多少张星标图（文件不在或已入回收站的不算）。</summary>
        private static Dictionary<string, object> GetStarScopes()
        {
#if MACOS
            return GetStarScopesMac();
#else
            var starKeys = GetStarKeysSnapshot();
            var favs = FolderFavsSnapshot();
            string cur, curLibId; List<ImageRecord> recs;
            lock (_stateLock) { cur = _currentFolder ?? ""; curLibId = _currentLibraryId ?? ""; recs = _records; }
            var allKeys = new HashSet<string>(PathComparer);
            int curCount = 0;
            if (recs != null)
                foreach (var r in recs) { string k = StarKeyOf(r); if (starKeys.Contains(k)) { curCount++; allKeys.Add(k); } }
            var roots = new List<string>();
            foreach (var f in favs) roots.Add(f == null || string.IsNullOrEmpty(f.path) ? null : StarScopeRoot(f.path));
            var perLib = new int[roots.Count];
            if (starKeys.Count > 0)
                foreach (var e in SimGlobalForStars())
                {
                    if (e.Removed) continue;
                    string sk = StarKeyOfSimEntry(e);
                    if (!starKeys.Contains(sk)) continue;
                    if (ResolveSimEntryPath(e) == null) continue;
                    allKeys.Add(sk);
                    for (int i = 0; i < roots.Count; i++)
                        if (roots[i] != null && (e.Path.StartsWith(roots[i], PathComparison) || e.HashPath.StartsWith(roots[i], PathComparison))) perLib[i]++;
                }
            var libs = new List<object>();
            for (int i = 0; i < favs.Count; i++)
            {
                var f = favs[i];
                if (f == null || string.IsNullOrEmpty(f.path)) continue;
                bool isCur = IsFavCurrentLibrary(f, cur, curLibId);
                libs.Add(new Dictionary<string, object>
                {
                    { "library_id", f.library_id ?? "" },
                    { "path", f.path },
                    { "name", string.IsNullOrEmpty(f.name) ? f.path : f.name },
                    { "kind", f.kind ?? "" },
                    { "count", isCur ? curCount : perLib[i] },
                    { "current", isCur }
                });
            }
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "all", allKeys.Count },
                { "current", curCount },
                { "current_path", cur },
                { "current_library_id", curLibId },
                { "libs", libs }
            };
#endif
        }
    }
}
