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
            void AddRoot(string root, string how)
            {
                if (root != null && seen.Add(root)) roots.Add(new KeyValuePair<string, string>(root, how));
            }
            void AddCandidate(string path, string how) => AddRoot(NormalizeQqRoot(path), how);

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
            var seenRealPics = new HashSet<string>(PathComparer);
            foreach (var kv in roots)
            {
                var accounts = new List<object>();
                foreach (Dictionary<string, object> account in DescribeQqAccounts(kv.Key))
                {
                    string pic = account["pic"] as string ?? "";
                    string realPic = pic;
                    try { if (Directory.Exists(pic)) realPic = TrimDirectoryEnd(NativeMethods.ResolveExistingPath(pic)); }
                    catch { realPic = TrimDirectoryEnd(pic); }
                    if (realPic.Length == 0 || seenRealPics.Add(realPic))
                    {
                        accounts.Add(account);
                        allAccounts.Add(account);
                        if (!string.IsNullOrEmpty(pic)) unifiedRoots.Add(NormDir(pic));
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
            if (unifiedRoots.Count >= 2)
            {
                res["unified"] = new Dictionary<string, object>
                {
                    { "name", AllQqAccountsKey },
                    { "path", AllQqAccountsKey },
                    { "kind", "qq_all" },
                    { "roots", unifiedRoots },
                    { "accounts", allAccounts }
                };
            }
            return res;
        }

        private const string AllQqAccountsKey = "全部 QQ 账号";

        private static List<string> DiscoverAllQqAccountPicRoots()
        {
            var detected = DetectQqData();
            var list = new List<string>();
            var seen = new HashSet<string>(PathComparer);
            if (detected.TryGetValue("all_accounts", out var raw) && raw is List<object> accounts)
            {
                foreach (var item in accounts)
                {
                    if (item is IDictionary<string, object> d && d.TryGetValue("pic", out var pObj) && pObj != null)
                    {
                        string pic = NormDir(pObj.ToString());
                        if (pic.Length > 0 && seen.Add(pic)) list.Add(pic);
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
                var months = new List<string>();
                DateTime last = DateTime.MinValue;
                try
                {
                    foreach (string d in Directory.GetDirectories(pic))
                        if (PicMonthRe.IsMatch(Path.GetFileName(d))) { months.Add(Path.GetFileName(d)); var t = Directory.GetLastWriteTime(d); if (t > last) last = t; }
                }
                catch { }
                months.Sort(StringComparer.Ordinal);
                string nick = QqNickOf(qq);
                res.Add(new Dictionary<string, object>
                {
                    #if MACOS
                    { "account_label", FriendlyQqAccountLabel(qq, pic, nick) },
#endif
                    { "qq", qq }, { "nick", nick }, { "pic", pic }, { "month_count", months.Count },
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
            string qq, month;
            if (ParseQqPicPath(p, out qq, out month))
            {
                string nick = QqNickOf(qq);
#if MACOS
                return new FolderFav { path = p, kind = "qq", qq = qq, name = MacQqAccountLabel(qq, nick) + " · " + (month.Length > 0 ? month : "全部月份") };
#else
                return new FolderFav { path = p, kind = "qq", qq = qq, name = (nick.Length > 0 ? nick + "（" + qq + "）" : "QQ " + qq) + " · " + (month.Length > 0 ? month : "全部月份") };
#endif
            }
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
            return new FolderFav { path = p, kind = "folder", name = name };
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
                || (fav.roots != null && fav.roots.Count > 1)
                || string.Equals(fav.path, AllQqAccountsKey, StringComparison.Ordinal));
        }

        private static List<FolderFav> FolderFavsSnapshot()
        {
            lock (_stateLock) { return FolderFavsSnapshotLocked(); }
        }

        /// <summary>新增一个收藏（同一路径已存在时不重复加）；返回新的列表。</summary>
        private static Dictionary<string, object> AddFolderFav(string path, List<string> roots = null, string name = "", string kind = "")
        {
            List<string> normRoots = NormalizeDistinctRoots(roots);
            bool multi = string.Equals(kind, "qq_all", StringComparison.OrdinalIgnoreCase)
                || string.Equals((path ?? "").Trim(), AllQqAccountsKey, StringComparison.Ordinal)
                || normRoots.Count > 1;
            if (multi)
            {
                if (normRoots.Count == 0) normRoots = DiscoverAllQqAccountPicRoots();
                if (normRoots.Count == 0 || !normRoots.Any(Directory.Exists))
                    return new Dictionary<string, object> { { "error", "未找到可用的 QQ 账号图片目录" } };
                string favKind = string.IsNullOrEmpty(kind) ? "qq_all" : kind.Trim();
                string favPath = string.IsNullOrWhiteSpace(path) ? AllQqAccountsKey : path.Trim();
                string favName = string.IsNullOrWhiteSpace(name) ? AllQqAccountsKey : name.Trim();
                if (favName.Length > 60) favName = favName.Substring(0, 60);
                var multiFav = new FolderFav { path = favPath, name = favName, kind = favKind, qq = "", roots = normRoots };
                lock (_stateLock)
                {
                    if (_config.folder_favs == null) _config.folder_favs = new List<FolderFav>();
                    var existing = _config.folder_favs.FirstOrDefault(f => f != null &&
                        (string.Equals(f.kind, favKind, StringComparison.OrdinalIgnoreCase) && string.Equals(f.path, favPath, PathComparison)));
                    if (existing != null)
                        return new Dictionary<string, object> { { "ok", true }, { "exists", true }, { "folder_favs", FolderFavsSnapshotLocked() } };
                    if (_config.folder_favs.Count >= 100)
                        return new Dictionary<string, object> { { "error", "已有图库最多 100 个，请先删掉一些。" } };
                    _config.folder_favs.Add(multiFav);
                }
                SaveConfig();
                return new Dictionary<string, object> { { "ok", true }, { "added", multiFav }, { "folder_favs", FolderFavsSnapshot() } };
            }

            string p = (path ?? "").Trim();
            if (p.Length == 0 && normRoots.Count == 1) p = normRoots[0];
            if (p.Length == 0 || !Path.IsPathRooted(p) || p.StartsWith("\\\\") || !Directory.Exists(p))
                return new Dictionary<string, object> { { "error", "这个文件夹不存在：" + p } };
            var fav = BuildFolderFav(p);
            if (!string.IsNullOrWhiteSpace(name)) fav.name = name.Trim().Length > 60 ? name.Trim().Substring(0, 60) : name.Trim();
            List<FolderFav> list;
            lock (_stateLock)
            {
                if (_config.folder_favs == null) _config.folder_favs = new List<FolderFav>();
                list = _config.folder_favs;
                var same = list.FirstOrDefault(f => f != null && string.Equals((f.path ?? "").TrimEnd('\\', '/'), fav.path.TrimEnd('\\', '/'), PathComparison));
                if (same != null) return new Dictionary<string, object> { { "ok", true }, { "exists", true }, { "folder_favs", FolderFavsSnapshotLocked() } };
                if (list.Count >= 100) return new Dictionary<string, object> { { "error", "已有图库最多 100 个，请先删掉一些。" } };
                list.Add(fav);
            }
            SaveConfig();
            return new Dictionary<string, object> { { "ok", true }, { "added", fav }, { "folder_favs", FolderFavsSnapshot() } };
        }

        private static List<FolderFav> FolderFavsSnapshotLocked()
        {
            if (_config.folder_favs == null) return new List<FolderFav>();
            return _config.folder_favs
                .Where(f => f != null && (!string.IsNullOrEmpty(f.path) || (f.roots != null && f.roots.Count > 0)))
                .Select(f => new FolderFav
                {
                    path = f.path ?? "",
                    name = f.name ?? "",
                    kind = string.IsNullOrEmpty(f.kind) ? "folder" : f.kind,
                    qq = f.qq ?? "",
                    roots = f.roots != null ? new List<string>(f.roots) : new List<string>()
                })
                .ToList();
        }

        /// <summary>保存整个收藏列表（改名 / 删除 / 排序）：只接受列表里已有的路径，名字最长 60 字。</summary>
        private static Dictionary<string, object> SaveFolderFavs(object rawList)
        {
            var arr = rawList as System.Collections.IEnumerable;
            if (arr == null || rawList is string) return new Dictionary<string, object> { { "error", "参数不对" } };
            lock (_stateLock)
            {
                var old = FolderFavsSnapshotLocked();
                var next = new List<FolderFav>();
                var seen = new HashSet<string>(PathComparer);
                foreach (object item in arr)
                {
                    var d = item as IDictionary<string, object>;
                    if (d == null) continue;
                    string path = d.ContainsKey("path") && d["path"] != null ? d["path"].ToString() : "";
                    var src = old.FirstOrDefault(f => string.Equals(f.path, path, PathComparison));
                    if (src == null || !seen.Add(src.path)) continue;
                    string name = d.ContainsKey("name") && d["name"] != null ? d["name"].ToString().Trim() : "";
                    if (name.Length == 0) name = src.name;
                    if (name.Length > 60) name = name.Substring(0, 60);
                    next.Add(new FolderFav { path = src.path, kind = src.kind, qq = src.qq, name = name, roots = src.roots != null ? new List<string>(src.roots) : new List<string>() });
                }
                _config.folder_favs = next;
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
