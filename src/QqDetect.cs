using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TiefseeFilterApp
{
    // === 首次打开的引导：自动找到这台电脑上 QQ 的数据文件夹（Tencent Files）、列出 QQ 号与月份（v2.1，2026-12-03）===
    // QQ（NTQQ）的图片在「数据文件夹\QQ号\nt_qq\nt_data\Pic\yyyy-MM\Ori|Thumb」。数据文件夹可以在 QQ 设置里改到别的盘，
    // 位置没有写在普通配置文件里，但 QQ 自己的日志 %APPDATA%\QQ\log\*.log 会记下「…\Tencent Files\nt_qq\global\…」这样的路径。
    // 查找顺序：QQ 日志 → 文档\Tencent Files（默认位置）→ 旧版 QQ 的 UserDataInfo.ini → 上次用过的图库 → 各个本地磁盘浅层搜索（限时）。
    internal static partial class Program
    {
        private static readonly Regex QqAccountDirRe = new Regex(@"^[1-9]\d{4,11}$", RegexOptions.Compiled);
        private static readonly Regex TencentFilesInTextRe = new Regex(@"([A-Za-z]:(?:\\\\|\\|/)[^""'\r\n<>|*?]*?Tencent Files)(?=\\\\|\\|/|""|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

#if MACOS
        private static string PicDirOf(string root, string qq) { return MacPicDirOf(root, qq); }
#else
        private static string PicDirOf(string root, string qq) { return Path.Combine(root, qq, "nt_qq", "nt_data", "Pic"); }
#endif

#if !MACOS
        /// <summary>数据文件夹里有图片的 QQ 号（文件夹名是 QQ 号，且有 nt_qq\nt_data\Pic）。</summary>
        private static List<string> QqAccountsUnder(string root)
        {
            var res = new List<string>();
            try
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return res;
                foreach (string d in Directory.GetDirectories(root))
                {
                    string name = Path.GetFileName(d);
                    if (QqAccountDirRe.IsMatch(name) && Directory.Exists(PicDirOf(root, name))) res.Add(name);
                }
            }
            catch { }
            return res;
        }
#endif

        /// <summary>把用户选的或日志里找到的路径规范成数据文件夹：可以是 Tencent Files 本身、它下面的 QQ 号 / Pic / 月份文件夹，或它的上一级。</summary>
        private static string NormalizeQqRoot(string path)
        {
#if MACOS
            return NormalizeMacQqRoot(path);
#else
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                string p = Path.GetFullPath(path.Trim().Trim('"')).TrimEnd('\\', '/');
                if (QqAccountsUnder(p).Count > 0) return p;
                int i = p.IndexOf("\\Tencent Files", StringComparison.OrdinalIgnoreCase);
                if (i >= 0)
                {
                    string root = p.Substring(0, i + "\\Tencent Files".Length);
                    if (QqAccountsUnder(root).Count > 0) return root;
                }
                // 选了 QQ 号文件夹：上一级就是数据文件夹
                string parent = Path.GetDirectoryName(p);
                if (QqAccountDirRe.IsMatch(Path.GetFileName(p)) && parent != null && QqAccountsUnder(parent).Count > 0) return parent;
                string inside = Path.Combine(p, "Tencent Files");
                if (QqAccountsUnder(inside).Count > 0) return inside;
            }
            catch { }
            return null;
#endif
        }

        private static Dictionary<string, object> DetectQqData()
        {
            var sw = Stopwatch.StartNew();
            var roots = new List<KeyValuePair<string, string>>();   // (数据文件夹, 怎么找到的)
            var seen = new HashSet<string>(PathComparer);
            Action<string, string> AddRoot = delegate (string root, string how)
            {
                if (root != null && seen.Add(root)) roots.Add(new KeyValuePair<string, string>(root, how));
            };
            Action<string, string> AddCandidate = delegate (string path, string how)
            {
                AddRoot(NormalizeQqRoot(path), how);
            };

#if MACOS
            bool permissionDenied = false;
            AddMacQqRoots(AddRoot, () => permissionDenied = true);
#else
            // ① QQ 自己的日志（最新的 20 个）
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            foreach (string logDir in new[] { Path.Combine(appData, "QQ", "log"), Path.Combine(appData, "QQ", "logs") })
            {
                try
                {
                    if (!Directory.Exists(logDir)) continue;
                    foreach (var fi in new DirectoryInfo(logDir).GetFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc).Take(20))
                    {
                        string text;
                        try
                        {
                            using (var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            using (var sr = new StreamReader(fs, Encoding.UTF8))
                            {
                                char[] buf = new char[Math.Min(fs.Length, 4L * 1024 * 1024)];
                                int n = sr.ReadBlock(buf, 0, buf.Length);
                                text = new string(buf, 0, n);
                            }
                        }
                        catch { continue; }
                        foreach (Match m in TencentFilesInTextRe.Matches(text))
                            AddCandidate(m.Groups[1].Value.Replace("\\\\", "\\").Replace('/', '\\'), "从 QQ 的运行记录里找到");
                        if (roots.Count > 0) break;
                    }
                }
                catch { }
            }
            // ② 默认位置：文档\Tencent Files
            AddCandidate(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Tencent Files"), "QQ 的默认位置");
            // ③ 旧版 QQ 记录的自定义位置
            try
            {
                string ini = Path.Combine(appData, "Tencent", "QQ", "UserDataInfo.ini");
                if (File.Exists(ini))
                    foreach (string line in File.ReadAllLines(ini, Encoding.Default))
                        if (line.StartsWith("UserDataSavePath=", StringComparison.OrdinalIgnoreCase)) AddCandidate(line.Substring(17), "从旧版 QQ 的设置里找到");
            }
            catch { }
#endif
            // ④ 上次用过的图库在 QQ 目录里
            if (!string.IsNullOrEmpty(_config.last_folder)) AddCandidate(_config.last_folder, "上次用过的图库");
            if (_config.last_roots != null)
                foreach (string r in _config.last_roots)
                    if (!string.IsNullOrEmpty(r)) AddCandidate(r, "上次用过的图库");
            foreach (var fav in FolderFavsSnapshot())
            {
                AddCandidate(fav.path, "收藏的图库");
                if (fav.roots != null)
                    foreach (string r in fav.roots)
                        if (!string.IsNullOrEmpty(r)) AddCandidate(r, "收藏的图库");
            }
#if !MACOS
            // ⑤ 都没找到：各个本地磁盘浅层搜索「Tencent Files」（最多 3 层、最多 5 秒）
            if (roots.Count == 0) SearchDrivesForTencentFiles(AddCandidate, 5000);
#endif

            var list = new List<object>();
            var allAccounts = new List<object>();
            var unifiedRoots = new List<string>();
#if MACOS
            var seenRealAccounts = new HashSet<string>(PathComparer);
            foreach (var kv in roots)
            {
                var accounts = new List<object>();
                foreach (Dictionary<string, object> account in DescribeQqAccounts(kv.Key))
                {
                    var acctRoots = account["roots"] as List<string>;
                    string pic = account["pic"] as string ?? "";
                    string identityDir = "";
                    if (acctRoots != null && acctRoots.Count > 0)
                        identityDir = Path.GetDirectoryName(acctRoots[0]) ?? acctRoots[0];
                    else
                        identityDir = pic;
                    string realIdentity = identityDir;
                    try { if (Directory.Exists(identityDir)) realIdentity = TrimDirectoryEnd(NativeMethods.ResolveExistingPath(identityDir)); }
                    catch { realIdentity = TrimDirectoryEnd(identityDir); }
                    if (realIdentity.Length == 0 || seenRealAccounts.Add(realIdentity))
                    {
                        accounts.Add(account);
                        allAccounts.Add(account);
                        if (acctRoots != null && acctRoots.Count > 0)
                        {
                            foreach (string ar in acctRoots)
                            {
                                string nr = NormDir(ar);
                                if (!string.IsNullOrEmpty(nr) && !unifiedRoots.Contains(nr, PathComparer)) unifiedRoots.Add(nr);
                            }
                        }
                        else if (!string.IsNullOrEmpty(pic))
                        {
                            string np = NormDir(pic);
                            if (!string.IsNullOrEmpty(np) && !unifiedRoots.Contains(np, PathComparer)) unifiedRoots.Add(np);
                        }
                    }
                }
                if (accounts.Count > 0)
                    list.Add(new Dictionary<string, object> { { "root", kv.Key }, { "how", kv.Value }, { "accounts", accounts } });
            }
#else
            foreach (var kv in roots)
            {
                var accs = DescribeQqAccounts(kv.Key);
                list.Add(new Dictionary<string, object> { { "root", kv.Key }, { "how", kv.Value }, { "accounts", accs } });
                foreach (Dictionary<string, object> account in accs)
                {
                    allAccounts.Add(account);
                    string pic = account["pic"] as string ?? "";
                    if (!string.IsNullOrEmpty(pic)) unifiedRoots.Add(pic);
                }
            }
#endif
            LogInfo("查找 QQ 数据文件夹：找到 " + roots.Count + " 个，耗时 " + sw.ElapsedMilliseconds + " ms");
            var res = new Dictionary<string, object>
            {
                { "ok", true }, { "roots", list }, { "all_accounts", allAccounts },
#if MACOS
                { "permission_denied", permissionDenied }
#endif
            };
            var unifiedAccountIds = new List<string>();
            if (allAccounts.Count >= 2 && unifiedRoots.Count > 0)
            {
                foreach (object item in allAccounts)
                {
                    var d = item as IDictionary<string, object>;
                    object qObj;
                    if (d != null && d.TryGetValue("qq", out qObj) && qObj != null)
                    {
                        string aid = qObj.ToString();
                        if (!string.IsNullOrEmpty(aid) && !unifiedAccountIds.Contains(aid, StringComparer.OrdinalIgnoreCase))
                            unifiedAccountIds.Add(aid);
                    }
                }
                res["unified"] = new Dictionary<string, object>
                {
                    { "library_id", "qq_all" },
                    { "name", AllQqAccountsKey },
                    { "path", AllQqAccountsKey },
                    { "kind", "qq_all" },
                    { "account_ids", unifiedAccountIds },
                    { "roots", unifiedRoots },
                    { "accounts", allAccounts }
                };
            }
            return res;
        }

        private const string AllQqAccountsKey = "全部 QQ 账号";

        private static string ShortStableId(string input)
        {
            ulong h = 14695981039346656037UL;
            string s = input ?? "";
            for (int i = 0; i < s.Length; i++) { h ^= s[i]; h *= 1099511628211UL; }
            return h.ToString("x16", CultureInfo.InvariantCulture);
        }

        private static List<string> NormalizeDistinctIds(IEnumerable<string> rawIds)
        {
            var res = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (rawIds == null) return res;
            foreach (string id in rawIds)
            {
                string trimmed = (id ?? "").Trim();
                if (trimmed.Length > 0 && seen.Add(trimmed)) res.Add(trimmed);
            }
            return res;
        }

        private static string NormalizeLibraryKindValue(string kind, string folder, IEnumerable<string> accountIds)
        {
            string k = (kind ?? "").Trim().ToLowerInvariant();
            if (k == "qq") return "qq_single";
            if (k == "qq_all" || k == "qq_multi" || k == "qq_single" || k == "folder") return k;
            if (string.Equals((folder ?? "").Trim(), AllQqAccountsKey, StringComparison.Ordinal)) return "qq_all";
            if (!string.IsNullOrEmpty(folder) && IsQqLibraryFolder(folder)) return "qq_single";
            if (accountIds != null)
            {
                int cnt = 0;
                foreach (string a in accountIds) if (!string.IsNullOrEmpty(a)) cnt++;
                if (cnt >= 2) return "qq_multi";
            }
            return "folder";
        }

        private static string ExtractQqAccountIdForPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string qq, month;
            if (ParseQqPicPath(path, out qq, out month) && !string.IsNullOrEmpty(qq)) return qq;
#if MACOS
            if (ParseMacQqDataPath(path, out _, out string macAcct, out _, out _, out _) && !string.IsNullOrEmpty(macAcct))
                return macAcct;
#endif
            return "";
        }

        private static bool IsMonthScopedQqPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string qq, month;
            if (ParseQqPicPath(path, out qq, out month) && !string.IsNullOrEmpty(month)) return true;
#if MACOS
            if (ParseMacQqDataPath(path, out _, out _, out _, out string mMonth, out string subpath) && (!string.IsNullOrEmpty(mMonth) || !string.IsNullOrEmpty(subpath)))
                return true;
#endif
            return false;
        }

        private static string ComputeLibraryIdForTarget(string kind, string folder, IEnumerable<string> roots, IEnumerable<string> accountIds, string preferredId)
        {
            if (!string.IsNullOrWhiteSpace(preferredId)) return preferredId.Trim();
            var normAccts = NormalizeDistinctIds(accountIds);
            var normRoots = NormalizeDistinctRoots(roots);
            string k = NormalizeLibraryKindValue(kind, folder, normAccts);
            if (k == "qq_all") return "qq_all";
            if (k == "qq_multi")
            {
                if (normAccts.Count > 0)
                {
                    var sorted = new List<string>(normAccts);
                    sorted.Sort(StringComparer.OrdinalIgnoreCase);
                    return "qq_multi:" + ShortStableId(string.Join(",", sorted.ToArray()));
                }
                var sortedRoots = new List<string>(normRoots);
                sortedRoots.Sort(PathComparer);
                return "qq_multi:" + ShortStableId(string.Join("|", sortedRoots.ToArray()));
            }
            string refPath = !string.IsNullOrEmpty(folder) ? NormDir(folder) : (normRoots.Count > 0 ? normRoots[0] : "");
            if (k == "qq_single")
            {
                if (IsMonthScopedQqPath(refPath))
                    return "qq_month:" + ShortStableId(refPath);
                string acct = ExtractQqAccountIdForPath(refPath);
                if (string.IsNullOrEmpty(acct) && normAccts.Count == 1) acct = normAccts[0];
                if (!string.IsNullOrEmpty(acct)) return "qq_single:" + acct.ToLowerInvariant();
                return "qq_single:" + ShortStableId(refPath);
            }
            return "folder:" + ShortStableId(refPath);
        }

        private sealed class ResolvedLibraryTarget
        {
            public string LibraryId = "";
            public string Kind = "folder";
            public string Folder = "";
            public List<string> AccountIds = new List<string>();
            public List<string> Roots = new List<string>();
            public FolderFav ExistingFav;
        }

        private static bool IsOfflineOrDeniedRoot(string root)
        {
            if (string.IsNullOrEmpty(root)) return false;
            try
            {
                if (!Directory.Exists(root)) return true;
#if MACOS
                if (NativeMethods.IsPathPermissionDenied(root)) return true;
#endif
                string denial;
                if (!CanReadDirectory(root, out denial)) return true;
            }
            catch { return true; }
            return false;
        }

        private static ResolvedLibraryTarget ResolveLibraryTarget(
            string rawFolder, string rawKind, IEnumerable<string> rawExplicitRoots,
            IEnumerable<string> rawAccountIds, string rawLibraryId, bool recursive)
        {
            string folder = (rawFolder ?? "").Trim();
            string reqLibId = (rawLibraryId ?? "").Trim();
            var explicitRoots = NormalizeDistinctRoots(rawExplicitRoots);
            var reqAccts = NormalizeDistinctIds(rawAccountIds);

            var favs = FolderFavsSnapshot();
            FolderFav matchedFav = null;
            if (reqLibId.Length > 0)
                matchedFav = favs.FirstOrDefault(f => f != null && string.Equals(f.library_id, reqLibId, StringComparison.OrdinalIgnoreCase));
            if (matchedFav == null && (string.Equals(rawKind, "qq_all", StringComparison.OrdinalIgnoreCase) || string.Equals(folder, AllQqAccountsKey, StringComparison.Ordinal)))
                matchedFav = favs.FirstOrDefault(f => f != null && string.Equals(f.kind, "qq_all", StringComparison.OrdinalIgnoreCase));
            if (matchedFav == null && folder.Length > 0)
            {
                string normF = Path.IsPathRooted(folder) ? NormDir(folder) : folder;
                matchedFav = favs.FirstOrDefault(f => f != null && (string.Equals(f.path, folder, PathComparison) || (Path.IsPathRooted(f.path) && string.Equals(NormDir(f.path), normF, PathComparison))));
            }

            string kind = (rawKind ?? "").Trim();
            if (string.Equals(kind, "qq", StringComparison.OrdinalIgnoreCase)) kind = "qq_single";
            if (kind.Length == 0 && matchedFav != null && !string.IsNullOrEmpty(matchedFav.kind)) kind = matchedFav.kind;
            if (kind.Length == 0)
            {
                string hintPath = folder.Length > 0 ? folder : (explicitRoots.Count > 0 ? explicitRoots[0] : "");
                kind = NormalizeLibraryKindValue("", hintPath, reqAccts);
            }
            else kind = NormalizeLibraryKindValue(kind, folder, reqAccts);

            var res = new ResolvedLibraryTarget { Kind = kind, ExistingFav = matchedFav };

            if (kind == "qq_all")
            {
                res.LibraryId = reqLibId.Length > 0 ? reqLibId : (matchedFav != null && !string.IsNullOrEmpty(matchedFav.library_id) ? matchedFav.library_id : "qq_all");
                res.Folder = AllQqAccountsKey;
                if (!recursive && explicitRoots.Count > 0)
                {
                    res.Roots = explicitRoots;
                    res.AccountIds = reqAccts;
                    return res;
                }
                var detectedRoots = new List<string>();
                var detectedAccts = new List<string>();
                CollectDetectedAccountRoots(null, detectedRoots, detectedAccts);
                var prevRoots = new List<string>();
                if (matchedFav != null) prevRoots.AddRange(FolderFavRoots(matchedFav));
                if (_config.last_roots != null && string.Equals(_config.last_library_kind, "qq_all", StringComparison.OrdinalIgnoreCase))
                    prevRoots.AddRange(_config.last_roots);
                foreach (string pr in NormalizeDistinctRoots(prevRoots))
                {
                    if (!detectedRoots.Contains(pr, PathComparer) && IsOfflineOrDeniedRoot(pr))
                    {
                        detectedRoots.Add(pr);
                        string pa = ExtractQqAccountIdForPath(pr);
                        if (!string.IsNullOrEmpty(pa) && !detectedAccts.Contains(pa, StringComparer.OrdinalIgnoreCase))
                            detectedAccts.Add(pa);
                    }
                }
                if (detectedRoots.Count == 0 && explicitRoots.Count > 0) detectedRoots.AddRange(explicitRoots);
                res.Roots = NormalizeDistinctRoots(detectedRoots);
                res.AccountIds = NormalizeDistinctIds(detectedAccts);
                return res;
            }

            if (kind == "qq_multi")
            {
                var targetAccts = new List<string>(reqAccts);
                if (targetAccts.Count == 0 && matchedFav != null && matchedFav.account_ids != null)
                    targetAccts = NormalizeDistinctIds(matchedFav.account_ids);
                if (targetAccts.Count == 0)
                {
                    var seedRoots = explicitRoots.Count > 0 ? explicitRoots : (matchedFav != null ? FolderFavRoots(matchedFav) : new List<string>());
                    foreach (string sr in seedRoots)
                    {
                        string aid = ExtractQqAccountIdForPath(sr);
                        if (!string.IsNullOrEmpty(aid) && !targetAccts.Contains(aid, StringComparer.OrdinalIgnoreCase))
                            targetAccts.Add(aid);
                    }
                }
                res.AccountIds = targetAccts;
                var wantSet = new HashSet<string>(targetAccts, StringComparer.OrdinalIgnoreCase);
                var resolvedRoots = new List<string>();
                if (wantSet.Count > 0) CollectDetectedAccountRoots(wantSet, resolvedRoots, null);
                if (matchedFav != null)
                {
                    foreach (string pr in FolderFavRoots(matchedFav))
                    {
                        string pa = ExtractQqAccountIdForPath(pr);
                        if ((wantSet.Count == 0 || (!string.IsNullOrEmpty(pa) && wantSet.Contains(pa)))
                            && !resolvedRoots.Contains(pr, PathComparer) && IsOfflineOrDeniedRoot(pr))
                            resolvedRoots.Add(pr);
                    }
                }
                if (resolvedRoots.Count == 0 && explicitRoots.Count > 0) resolvedRoots.AddRange(explicitRoots);
                res.Roots = NormalizeDistinctRoots(resolvedRoots);
                res.LibraryId = ComputeLibraryIdForTarget("qq_multi", folder, res.Roots, res.AccountIds, reqLibId.Length > 0 ? reqLibId : (matchedFav != null ? matchedFav.library_id : ""));
                res.Folder = (matchedFav != null && !string.IsNullOrEmpty(matchedFav.path)) ? matchedFav.path : (folder.Length > 0 ? folder : res.LibraryId);
                return res;
            }

            if (kind == "qq_single")
            {
                string basePath = folder.Length > 0 ? NormDir(folder) : (explicitRoots.Count > 0 ? explicitRoots[0] : (matchedFav != null ? NormDir(matchedFav.path) : ""));
                var resolvedRoots = new List<string>();
                if (!recursive)
                {
                    resolvedRoots = explicitRoots.Count > 0 ? explicitRoots : (!string.IsNullOrEmpty(basePath) ? new List<string> { basePath } : new List<string>());
                }
                else if (explicitRoots.Count > 0 && IsMonthScopedQqPath(explicitRoots[0]))
                {
                    resolvedRoots = explicitRoots;
                }
                else if (!string.IsNullOrEmpty(basePath) && IsMonthScopedQqPath(basePath))
                {
                    resolvedRoots = new List<string> { basePath };
                }
                else
                {
                    if (!string.IsNullOrEmpty(basePath)) resolvedRoots = ResolveSingleQqAccountSubRoots(basePath);
                    if (resolvedRoots.Count == 0 && explicitRoots.Count > 0)
                        resolvedRoots = ResolveSingleQqAccountSubRoots(explicitRoots[0]);
                    if (explicitRoots.Count > 0)
                        foreach (string er in explicitRoots)
                            if (!resolvedRoots.Contains(er, PathComparer) && Directory.Exists(er)) resolvedRoots.Add(er);
                    if (matchedFav != null)
                        foreach (string pr in FolderFavRoots(matchedFav))
                            if (!resolvedRoots.Contains(pr, PathComparer) && IsOfflineOrDeniedRoot(pr)) resolvedRoots.Add(pr);
                }
                res.Roots = NormalizeDistinctRoots(resolvedRoots);
                if (res.Roots.Count == 0 && !string.IsNullOrEmpty(basePath) && IsOfflineOrDeniedRoot(basePath))
                    res.Roots.Add(basePath);
                res.Folder = !string.IsNullOrEmpty(basePath) ? basePath : (res.Roots.Count > 0 ? res.Roots[0] : "");
                string acct = ExtractQqAccountIdForPath(res.Folder);
                if (string.IsNullOrEmpty(acct) && res.Roots.Count > 0) acct = ExtractQqAccountIdForPath(res.Roots[0]);
                if (string.IsNullOrEmpty(acct) && reqAccts.Count > 0) acct = reqAccts[0];
                if (!string.IsNullOrEmpty(acct)) res.AccountIds = new List<string> { acct };
                res.LibraryId = ComputeLibraryIdForTarget("qq_single", res.Folder, res.Roots, res.AccountIds, reqLibId.Length > 0 ? reqLibId : (matchedFav != null ? matchedFav.library_id : ""));
                return res;
            }

            string dirFolder = !string.IsNullOrEmpty(folder) ? NormDir(folder) : (explicitRoots.Count > 0 ? explicitRoots[0] : "");
            res.Folder = dirFolder;
            res.Roots = explicitRoots.Count > 0 ? explicitRoots : (!string.IsNullOrEmpty(dirFolder) ? new List<string> { dirFolder } : new List<string>());
            res.LibraryId = ComputeLibraryIdForTarget("folder", res.Folder, res.Roots, null, reqLibId.Length > 0 ? reqLibId : (matchedFav != null ? matchedFav.library_id : ""));
            return res;
        }

        private static void CollectDetectedAccountRoots(HashSet<string> filterAcctIds, List<string> outRoots, List<string> outAcctIds)
        {
            var detected = DetectQqData();
            object rawObj;
            var accounts = detected.TryGetValue("all_accounts", out rawObj) ? rawObj as List<object> : null;
            if (accounts == null) return;
            var seen = new HashSet<string>(PathComparer);
            foreach (var item in accounts)
            {
                var d = item as IDictionary<string, object>;
                if (d == null) continue;
                object qObj;
                string aid = d.TryGetValue("qq", out qObj) && qObj != null ? qObj.ToString() : "";
                if (filterAcctIds != null && (string.IsNullOrEmpty(aid) || !filterAcctIds.Contains(aid))) continue;
                if (outAcctIds != null && !string.IsNullOrEmpty(aid) && !outAcctIds.Contains(aid, StringComparer.OrdinalIgnoreCase))
                    outAcctIds.Add(aid);
                object rootsObj;
                var acctRoots = d.TryGetValue("roots", out rootsObj) ? rootsObj as IEnumerable<string> : null;
                if (acctRoots != null)
                {
                    foreach (string ar in acctRoots)
                    {
                        string nr = NormDir(ar);
                        if (nr.Length > 0 && seen.Add(nr)) outRoots.Add(nr);
                    }
                }
                else
                {
                    object pObj;
                    if (d.TryGetValue("pic", out pObj) && pObj != null)
                    {
                        string pic = NormDir(pObj.ToString());
                        if (pic.Length > 0 && seen.Add(pic)) outRoots.Add(pic);
                    }
                }
            }
        }

        private static List<string> ResolveAccountSubRoots(string root, string qq)
        {
#if MACOS
            return ResolveMacAccountSubRoots(root, qq);
#else
            var res = new List<string>(1);
            string pic = PicDirOf(root, qq);
            if (!string.IsNullOrEmpty(pic) && Directory.Exists(pic)) res.Add(pic);
            return res;
#endif
        }

        private static List<string> ResolveSingleQqAccountSubRoots(string folderOrRoot)
        {
            var res = new List<string>();
#if MACOS
            if (string.IsNullOrWhiteSpace(folderOrRoot)) return res;
            string containerRoot, acctId, dataKind, month, subpath;
            if (ParseMacQqDataPath(NormDir(folderOrRoot), out containerRoot, out acctId, out dataKind, out month, out subpath))
            {
                if (string.IsNullOrEmpty(month) && (dataKind == "account" || dataKind == "nt_data" || (string.IsNullOrEmpty(subpath) && (dataKind == "pic" || dataKind == "file" || dataKind == "dataline"))))
                {
                    var subs = ResolveMacAccountSubRoots(containerRoot, acctId);
                    if (subs.Count > 0) return subs;
                }
            }
#endif
            if (!string.IsNullOrEmpty(folderOrRoot) && Directory.Exists(folderOrRoot))
                res.Add(NormDir(folderOrRoot));
            return res;
        }

        private static List<string> DiscoverAllQqAccountPicRoots()
        {
            var detected = DetectQqData();
            var list = new List<string>();
            var seen = new HashSet<string>(PathComparer);
            object rawObj;
            var accounts = detected.TryGetValue("all_accounts", out rawObj) ? rawObj as List<object> : null;
            if (accounts != null)
            {
                foreach (var item in accounts)
                {
                    var d = item as IDictionary<string, object>;
                    if (d == null) continue;
                    object rootsObj;
                    var acctRoots = d.TryGetValue("roots", out rootsObj) ? rootsObj as IEnumerable<string> : null;
                    if (acctRoots != null)
                    {
                        foreach (string ar in acctRoots)
                        {
                            string nr = NormDir(ar);
                            if (nr.Length > 0 && seen.Add(nr)) list.Add(nr);
                        }
                    }
                    else
                    {
                        object pObj;
                        if (d.TryGetValue("pic", out pObj) && pObj != null)
                        {
                            string pic = NormDir(pObj.ToString());
                            if (pic.Length > 0 && seen.Add(pic)) list.Add(pic);
                        }
                    }
                }
            }
            return list;
        }

#if !MACOS
        private static void SearchDrivesForTencentFiles(Action<string, string> add, int budgetMs)
        {
            var sw = Stopwatch.StartNew();
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Windows", "Program Files", "Program Files (x86)", "ProgramData", "$Recycle.Bin", "System Volume Information", "Recovery", "PerfLogs", "$WinREAgent", "node_modules", ".git" };
            foreach (var drive in DriveInfo.GetDrives())
            {
                try { if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue; } catch { continue; }
                var level = new List<string> { drive.RootDirectory.FullName };
                for (int depth = 0; depth < 3 && level.Count > 0; depth++)
                {
                    var next = new List<string>();
                    foreach (string dir in level)
                    {
                        if (sw.ElapsedMilliseconds > budgetMs) return;
                        string[] subs;
                        try { subs = Directory.GetDirectories(dir); } catch { continue; }
                        foreach (string s in subs)
                        {
                            string name = Path.GetFileName(s);
                            if (skip.Contains(name)) continue;
                            if (name.Equals("Tencent Files", StringComparison.OrdinalIgnoreCase)) { add(s, "在磁盘上找到"); continue; }
                            next.Add(s);
                        }
                    }
                    level = next;
                }
            }
        }
#endif

        private static readonly Regex PicMonthRe = new Regex(@"^\d{4}-\d{2}$", RegexOptions.Compiled);

        private static List<object> DescribeQqAccounts(string root)
        {
            var res = new List<object>();
            foreach (string qq in QqAccountsUnder(root))
            {
                string pic = PicDirOf(root, qq);
                var subRoots = ResolveAccountSubRoots(root, qq);
                var months = new List<string>();
                DateTime last = DateTime.MinValue;
                try
                {
                    if (Directory.Exists(pic))
                        foreach (string d in Directory.GetDirectories(pic))
                            if (PicMonthRe.IsMatch(Path.GetFileName(d))) { months.Add(Path.GetFileName(d)); var t = Directory.GetLastWriteTime(d); if (t > last) last = t; }
                }
                catch { }
                if (last == DateTime.MinValue)
                {
                    foreach (string sr in subRoots)
                    {
                        try { var t = Directory.GetLastWriteTime(sr); if (t > last) last = t; }
                        catch { }
                    }
                }
                months.Sort(StringComparer.Ordinal);
                string nick = QqNickOf(qq);
                res.Add(new Dictionary<string, object>
                {
#if MACOS
                    { "account_label", FriendlyQqAccountLabel(qq, pic, nick) },
#endif
                    { "library_id", "qq_single:" + qq.ToLowerInvariant() },
                    { "qq", qq }, { "nick", nick }, { "pic", pic }, { "roots", subRoots }, { "kind", "qq_single" },
                    { "month_count", months.Count },
                    { "first_month", months.Count > 0 ? months[0] : "" }, { "latest_month", months.Count > 0 ? months[months.Count - 1] : "" },
                    { "last_used", last == DateTime.MinValue ? "" : last.ToString("yyyy-MM-dd") }
                });
            }
            // 最近用过的 QQ 号排前面
            return res.OrderByDescending(o => (string)((Dictionary<string, object>)o)["last_used"], StringComparer.Ordinal).ToList();
        }

        /// <summary>某个 QQ 号的各个月份：文件数（Ori + Thumb）与缓存里已读过的数量（0 = 还没扫描过，第一次会慢一些）。</summary>
        private static Dictionary<string, object> DescribeQqMonths(string pic)
        {
            var months = new List<object>();
            if (string.IsNullOrEmpty(pic) || !Directory.Exists(pic)) return new Dictionary<string, object> { { "error", "找不到这个 QQ 号的图片文件夹：" + pic } };
#if MACOS
            pic = NormDir(pic);
            var indexed = SqliteCountByImmediateSubdir(pic);
#else
            var indexed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            string prefix = DirectoryPrefix(pic);
            lock (_cacheFileLock)
            {
                foreach (var key in EnsureCacheLoadedLocked().Keys)
                {
                    if (!key.StartsWith(prefix, PathComparison)) continue;
                    int slash = key.IndexOf(Path.DirectorySeparatorChar, prefix.Length);
                    if (slash <= prefix.Length) continue;
                    string seg = key.Substring(prefix.Length, slash - prefix.Length);
                    int c; indexed.TryGetValue(seg, out c); indexed[seg] = c + 1;
                }
            }
#endif
            long total = 0;
            try
            {
                foreach (string d in Directory.GetDirectories(pic).OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(d);
                    if (!PicMonthRe.IsMatch(name)) continue;
                    int files = 0;
                    foreach (string sub in new[] { "Ori", "Thumb" })
                    {
                        string sd = Path.Combine(d, sub);
                        try
                        {
                            if (!Directory.Exists(sd)) continue;
#if MACOS
                            files += Directory.EnumerateFiles(sd).Count(f => !IsAppleDouble(Path.GetFileName(f)) && ImageExts.Contains(Path.GetExtension(f)));
#else
                            files += Directory.EnumerateFiles(sd).Count();
#endif
                        }
                        catch { }
                    }
                    int idx; indexed.TryGetValue(name, out idx);
                    total += files;
                    months.Add(new Dictionary<string, object> { { "name", name }, { "path", d }, { "files", files }, { "indexed", idx } });
                }
            }
            catch (Exception ex) { return new Dictionary<string, object> { { "error", "读取月份失败：" + ex.Message } }; }
            return new Dictionary<string, object> { { "ok", true }, { "pic", pic }, { "months", months }, { "total_files", total } };
        }

        // ===== 图库收藏（顶栏路径框右边的下拉）=====
        private static readonly Regex QqPicPathRe = new Regex(@"\\([1-9]\d{4,11})\\nt_qq\\nt_data\\Pic(?:\\(\d{4}-\d{2}))?\\?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>是不是「QQ号\nt_qq\nt_data\Pic」或其下某个月份；是的话给出 QQ 号与月份（全部月份时 month = ""）。</summary>
        private static bool ParseQqPicPath(string path, out string qq, out string month)
        {
#if MACOS
            return ParseMacQqPicPath(path, out qq, out month);
#else
            qq = ""; month = "";
            if (string.IsNullOrEmpty(path)) return false;
            var m = QqPicPathRe.Match(path.Trim());
            if (!m.Success) return false;
            qq = m.Groups[1].Value; month = m.Groups[2].Success ? m.Groups[2].Value : "";
            return true;
#endif
        }

        private static string QqNickOf(string qq)
        {
            try
            {
                long q;
                if (!long.TryParse(qq, out q)) return "";
                // 不等太久：扫描线程正在载入来源档案时（持有锁约 2 秒）先不取昵称，免得接口卡住
                if (!System.Threading.Monitor.TryEnter(_srcLock, 300)) return "";
                try { EnsureDirectoriesLoadedLocked(); PersonInfo p; if (_people != null && _people.TryGetValue(q, out p)) return p.Nick ?? ""; }
                finally { System.Threading.Monitor.Exit(_srcLock); }
            }
            catch { }
            return "";
        }

        private static FolderFav BuildFolderFav(string path)
        {
            string p = (path ?? "").Trim().TrimEnd('\\', '/');
            if (p.Length == 2 && p[1] == ':') p += "\\";
#if MACOS
            if (Path.IsPathRooted(p)) p = NormDir(p);
#endif
            string qq, month;
            if (ParseQqPicPath(p, out qq, out month))
            {
                string nick = QqNickOf(qq);
                var subRoots = string.IsNullOrEmpty(month) ? ResolveSingleQqAccountSubRoots(p) : new List<string> { p };
                var acctList = !string.IsNullOrEmpty(qq) ? new List<string> { qq } : new List<string>();
                string libId = ComputeLibraryIdForTarget("qq_single", p, subRoots, acctList, "");
#if MACOS
                return new FolderFav { library_id = libId, path = p, kind = "qq_single", qq = qq, account_ids = acctList, roots = subRoots, name = MacQqAccountLabel(qq, nick) + " · " + (month.Length > 0 ? month : "全部月份") };
#else
                return new FolderFav { library_id = libId, path = p, kind = "qq_single", qq = qq, account_ids = acctList, roots = subRoots, name = (nick.Length > 0 ? nick + "（" + qq + "）" : "QQ " + qq) + " · " + (month.Length > 0 ? month : "全部月份") };
#endif
            }
#if MACOS
            if (ParseMacQqDataPath(p, out string cRoot, out string macAcct, out string dKind, out string mMonth, out _))
            {
                string nick = QqNickOf(macAcct);
                var subRoots = string.IsNullOrEmpty(mMonth) ? ResolveSingleQqAccountSubRoots(p) : new List<string> { p };
                var acctList = !string.IsNullOrEmpty(macAcct) ? new List<string> { macAcct } : new List<string>();
                string favPath = (dKind == "account" || dKind == "nt_data") && subRoots.Count > 0 ? subRoots[0] : p;
                string libId = ComputeLibraryIdForTarget("qq_single", favPath, subRoots, acctList, "");
                return new FolderFav { library_id = libId, path = favPath, kind = "qq_single", qq = macAcct, account_ids = acctList, roots = subRoots, name = MacQqAccountLabel(macAcct, nick) + " · " + (mMonth.Length > 0 ? mMonth : "全部月份") };
            }
#endif
            string name = Path.GetFileName(p);
            if (string.IsNullOrEmpty(name)) name = p;
            // 名字太普通（Ori / Thumb / 2026-11 这类）时带上上一级
            try
            {
                string parent = Path.GetFileName(Path.GetDirectoryName(p) ?? "");
                if (!string.IsNullOrEmpty(parent) && (PicMonthRe.IsMatch(name) || name.Equals("Ori", StringComparison.OrdinalIgnoreCase) || name.Equals("Thumb", StringComparison.OrdinalIgnoreCase) || name.Length <= 2))
                    name = parent + "\\" + name;
            }
            catch { }
            return new FolderFav { library_id = ComputeLibraryIdForTarget("folder", p, new List<string> { p }, null, ""), path = p, kind = "folder", name = name, roots = new List<string> { p } };
        }

        private static List<string> NormalizeDistinctRoots(IEnumerable<string> rawRoots)
        {
            var res = new List<string>();
            var seen = new HashSet<string>(PathComparer);
            if (rawRoots == null) return res;
            foreach (string r in rawRoots)
            {
                string n = NormDir(r);
                if (n.Length > 0 && seen.Add(n)) res.Add(n);
            }
            return res;
        }

        private static List<string> FolderFavRoots(FolderFav fav)
        {
            if (fav == null) return new List<string>();
            if (fav.roots != null && fav.roots.Count > 0) return NormalizeDistinctRoots(fav.roots);
            if (!string.IsNullOrEmpty(fav.path) && Path.IsPathRooted(fav.path))
                return NormalizeDistinctRoots(new[] { fav.path });
            return new List<string>();
        }

        private static bool IsMultiRootFav(FolderFav fav)
        {
            return fav != null && (string.Equals(fav.kind, "qq_all", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fav.kind, "qq_multi", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fav.path, AllQqAccountsKey, StringComparison.Ordinal));
        }

        private static List<FolderFav> FolderFavsSnapshot()
        {
            lock (_stateLock) { return FolderFavsSnapshotLocked(); }
        }

        /// <summary>新增一个收藏（同一路径/ID已存在时不重复加）；返回新的列表。</summary>
        private static Dictionary<string, object> AddFolderFav(string path, List<string> roots = null, string name = "", string kind = "", List<string> accountIds = null, string libraryId = "")
        {
            List<string> normRoots = NormalizeDistinctRoots(roots);
            List<string> normAccts = NormalizeDistinctIds(accountIds);
            string reqKind = (kind ?? "").Trim().ToLowerInvariant();
            if (reqKind == "qq") reqKind = "qq_single";
            bool isAll = reqKind == "qq_all" || string.Equals((path ?? "").Trim(), AllQqAccountsKey, StringComparison.Ordinal);
            bool isCustomMulti = reqKind == "qq_multi";
            if (isAll || isCustomMulti)
            {
                string favKind = isCustomMulti ? "qq_multi" : "qq_all";
                if (isCustomMulti)
                {
                    if (normAccts.Count < 2 && normRoots.Count < 2)
                        return new Dictionary<string, object> { { "error", "自定义多账号组合至少需要选择 2 个 QQ 账号。" } };
                    if (normAccts.Count > 0 && normRoots.Count == 0)
                        CollectDetectedAccountRoots(new HashSet<string>(normAccts, StringComparer.OrdinalIgnoreCase), normRoots, null);
                }
                else
                {
                    if (normRoots.Count == 0) CollectDetectedAccountRoots(null, normRoots, normAccts);
                    else if (normAccts.Count == 0)
                        foreach (string nr in normRoots) { string a = ExtractQqAccountIdForPath(nr); if (!string.IsNullOrEmpty(a) && !normAccts.Contains(a, StringComparer.OrdinalIgnoreCase)) normAccts.Add(a); }
                }
                normRoots = NormalizeDistinctRoots(normRoots);
                normAccts = NormalizeDistinctIds(normAccts);
                if (normRoots.Count == 0 || !normRoots.Any(Directory.Exists))
                    return new Dictionary<string, object> { { "error", "未找到可用的 QQ 账号图片目录" } };

                string computedId = ComputeLibraryIdForTarget(favKind, path, normRoots, normAccts, libraryId);
                string favName = string.IsNullOrWhiteSpace(name) ? (isCustomMulti ? ("QQ 多账号 · " + normAccts.Count + " 个") : AllQqAccountsKey) : name.Trim();
                if (favName.Length > 60) favName = favName.Substring(0, 60);
                string favPath = isCustomMulti
                    ? (string.IsNullOrWhiteSpace(path) ? computedId : path.Trim())
                    : (string.IsNullOrWhiteSpace(path) ? AllQqAccountsKey : path.Trim());

                var multiFav = new FolderFav
                {
                    library_id = computedId,
                    path = favPath,
                    name = favName,
                    kind = favKind,
                    qq = "",
                    account_ids = normAccts,
                    roots = normRoots
                };
                lock (_stateLock)
                {
                    if (_config.folder_favs == null) _config.folder_favs = new List<FolderFav>();
                    var existing = _config.folder_favs.FirstOrDefault(f => f != null &&
                        (string.Equals(f.library_id, computedId, StringComparison.OrdinalIgnoreCase)
                         || (string.Equals(f.kind, favKind, StringComparison.OrdinalIgnoreCase) && string.Equals(f.path, favPath, PathComparison))));
                    if (existing != null)
                        return new Dictionary<string, object> { { "ok", true }, { "exists", true }, { "added", existing }, { "folder_favs", FolderFavsSnapshotLocked() } };
                    if (_config.folder_favs.Count >= 100)
                        return new Dictionary<string, object> { { "error", "已有图库最多 100 个，请先删掉一些。" } };
                    _config.folder_favs.Add(multiFav);
                    _libraryStateVersion++;
                }
                SaveConfig();
                return new Dictionary<string, object> { { "ok", true }, { "added", multiFav }, { "folder_favs", FolderFavsSnapshot() } };
            }

            string p = (path ?? "").Trim();
            if (p.Length == 0 && normRoots.Count == 1) p = normRoots[0];
            if (p.Length == 0 || !Path.IsPathRooted(p) || p.StartsWith("\\\\") || !Directory.Exists(p))
                return new Dictionary<string, object> { { "error", "这个文件夹不存在：" + p } };
            var fav = BuildFolderFav(p);
            if (!string.IsNullOrWhiteSpace(libraryId)) fav.library_id = libraryId.Trim();
            if (!string.IsNullOrWhiteSpace(name)) fav.name = name.Trim().Length > 60 ? name.Trim().Substring(0, 60) : name.Trim();
            List<FolderFav> list;
            lock (_stateLock)
            {
                if (_config.folder_favs == null) _config.folder_favs = new List<FolderFav>();
                list = _config.folder_favs;
                string favNormPath = NormDir(fav.path);
                var same = list.FirstOrDefault(f => f != null && (
                    string.Equals(f.library_id, fav.library_id, StringComparison.OrdinalIgnoreCase)
                    || string.Equals((f.path ?? "").TrimEnd('\\', '/'), fav.path.TrimEnd('\\', '/'), PathComparison)
                    || (favNormPath.Length > 0 && Path.IsPathRooted(f.path) && string.Equals(NormDir(f.path), favNormPath, PathComparison))));
                if (same != null) return new Dictionary<string, object> { { "ok", true }, { "exists", true }, { "added", same }, { "folder_favs", FolderFavsSnapshotLocked() } };
                if (list.Count >= 100) return new Dictionary<string, object> { { "error", "已有图库最多 100 个，请先删掉一些。" } };
                list.Add(fav);
                _libraryStateVersion++;
            }
            SaveConfig();
            return new Dictionary<string, object> { { "ok", true }, { "added", fav }, { "folder_favs", FolderFavsSnapshot() } };
        }

        private static List<FolderFav> FolderFavsSnapshotLocked()
        {
            if (_config.folder_favs == null) return new List<FolderFav>();
            return _config.folder_favs
                .Where(f => f != null && (!string.IsNullOrEmpty(f.path) || (f.roots != null && f.roots.Count > 0)))
                .Select(delegate(FolderFav f)
                {
                    string k = string.IsNullOrEmpty(f.kind) ? "folder" : (string.Equals(f.kind, "qq", StringComparison.OrdinalIgnoreCase) ? "qq_single" : f.kind);
                    var accts = f.account_ids != null ? new List<string>(f.account_ids) : new List<string>();
                    if (accts.Count == 0 && !string.IsNullOrEmpty(f.qq)) accts.Add(f.qq);
                    var rts = f.roots != null ? new List<string>(f.roots) : new List<string>();
                    string lid = !string.IsNullOrEmpty(f.library_id) ? f.library_id : ComputeLibraryIdForTarget(k, f.path, rts, accts, "");
                    return new FolderFav
                    {
                        library_id = lid,
                        path = f.path ?? "",
                        name = f.name ?? "",
                        kind = k,
                        qq = f.qq ?? "",
                        account_ids = accts,
                        roots = rts
                    };
                })
                .ToList();
        }

        /// <summary>保存整个收藏列表（改名 / 删除 / 排序）：只接受列表里已有的路径或 library_id，名字最长 60 字。</summary>
        private static Dictionary<string, object> SaveFolderFavs(object rawList)
        {
            var arr = rawList as System.Collections.IEnumerable;
            if (arr == null || rawList is string) return new Dictionary<string, object> { { "error", "参数不对" } };
            lock (_stateLock)
            {
                var old = FolderFavsSnapshotLocked();
                var next = new List<FolderFav>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (object item in arr)
                {
                    var d = item as IDictionary<string, object>;
                    if (d == null) continue;
                    string lid = d.ContainsKey("library_id") && d["library_id"] != null ? d["library_id"].ToString() : "";
                    string path = d.ContainsKey("path") && d["path"] != null ? d["path"].ToString() : "";
                    var src = !string.IsNullOrEmpty(lid)
                        ? old.FirstOrDefault(f => string.Equals(f.library_id, lid, StringComparison.OrdinalIgnoreCase))
                        : null;
                    if (src == null && path.Length > 0)
                    {
                        string normPath = Path.IsPathRooted(path) ? NormDir(path) : path;
                        src = old.FirstOrDefault(f => string.Equals(f.path, path, PathComparison)
                            || (normPath.Length > 0 && string.Equals(Path.IsPathRooted(f.path) ? NormDir(f.path) : f.path, normPath, PathComparison)));
                    }
                    if (src == null || !seen.Add(src.library_id)) continue;
                    string name = d.ContainsKey("name") && d["name"] != null ? d["name"].ToString().Trim() : "";
                    if (name.Length == 0) name = src.name;
                    if (name.Length > 60) name = name.Substring(0, 60);
                    next.Add(new FolderFav
                    {
                        library_id = src.library_id,
                        path = src.path,
                        kind = src.kind,
                        qq = src.qq,
                        name = name,
                        account_ids = src.account_ids != null ? new List<string>(src.account_ids) : new List<string>(),
                        roots = src.roots != null ? new List<string>(src.roots) : new List<string>()
                    });
                }
                _config.folder_favs = next;
                _libraryStateVersion++;
            }
            SaveConfig();
            return new Dictionary<string, object> { { "ok", true }, { "folder_favs", FolderFavsSnapshot() } };
        }

        /// <summary>首次打开：没有用过任何图库（没有上次的图库、没有收藏、后台也没在看任何目录）。</summary>
        private static bool IsFirstRun()
        {
            string cur; int rootCount;
            lock (_stateLock) { cur = _currentFolder; rootCount = _currentRoots.Count; }
            return string.IsNullOrEmpty(_config.last_folder)
                && (_config.last_roots == null || _config.last_roots.Count == 0)
                && string.IsNullOrEmpty(cur)
                && rootCount == 0
                && FolderFavsSnapshot().Count == 0;
        }
    }
}
