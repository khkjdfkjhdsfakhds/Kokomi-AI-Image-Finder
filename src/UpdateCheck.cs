using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TiefseeFilterApp
{
    // 自动和手动检查都使用本 fork 的 GitHub Releases。
    internal static partial class Program
    {
        private const string UpdateRepo = "khkjdfkjhdsfakhds/Kokomi-AI-Image-Finder";
#if MACOS
        private static readonly Regex UpdateAssetRe = new Regex(
            @"^Kokomi-AI-Image-Finder-(?:macos-(?:arm64|universal)-v\d+(?:\.\d+){1,2}|v\d+(?:\.\d+){1,2}-macos-(?:arm64|universal))\.(?:zip|dmg)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
#else
        // GitHub 可能改掉附件名里的中文，所以 Releases 里用英文名「Kokomi-AI-Image-Finder-Setup-v版本号.exe」（2026-12-03 v1.0 起），中文名也照样认
        private static readonly Regex UpdateAssetRe = new Regex(@"^(扣扣米原图检索器_安装升级_|Kokomi-AI-Image-Finder-Setup-)v\d+(\.\d+){1,2}\.exe$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
#endif
        private const string UpdatePage = "https://github.com/" + UpdateRepo + "/releases";
        private const string GitHubUpdateFeed = "https://api.github.com/repos/" + UpdateRepo + "/releases/latest";
        internal static bool _updNoGithubForTest;   // 测试用：命令行 --update-no-github，当作 GitHub 连不上（查版本和下载都跳过 GitHub）
        private static readonly Regex Sha256InNotesRe = new Regex(@"(?<![0-9A-Fa-f])[0-9A-Fa-f]{64}(?![0-9A-Fa-f])", RegexOptions.Compiled);
#if MACOS
        private static Uri LocalDevReleaseFeed
        {
            get
            {
                if (_devMode && Uri.TryCreate(Environment.GetEnvironmentVariable("KOKOMI_DEV_UPDATE_FEED"), UriKind.Absolute, out Uri url) &&
                    url.Scheme == "http" && url.IsLoopback) return url;
                return null;
            }
        }
#endif
        private static readonly object _updLock = new object();
        private static Dictionary<string, object> _updInfo;       // 最近一次检查的结果
#if !MACOS
        private static int _updBusy;                               // 1 = 正在下载 / 安装
        private static string _updProgress = "";
#endif

        private static void StartUpdateChecker()
        {
            var th = new Thread(() =>
            {
                try
                {
#if MACOS
                    Thread.Sleep(LocalDevReleaseFeed != null ? 150 : 30000);
#else
                    Thread.Sleep(30000);   // 等启动时载入图库那一阵忙完
#endif
                    while (_running)
                    {
                        if (_config.auto_check_update) { try { CheckUpdateNow(); } catch (Exception ex) { LogError("检查更新", ex); } }
                        for (int i = 0; i < 24 * 60 && _running; i++) Thread.Sleep(60000);
                    }
                }
                catch (Exception ex) { LogError("检查更新线程", ex); }
            }) { IsBackground = true, Name = "UpdateCheck", Priority = ThreadPriority.BelowNormal };
            th.Start();
        }

        /// <summary>比较版本号「3.1」「3.10」「4.0.1」：a 比 b 新返回 1。</summary>
        private static int CompareVersions(string a, string b)
        {
            var pa = (a ?? "").Trim().TrimStart('v', 'V').Split('.');
            var pb = (b ?? "").Trim().TrimStart('v', 'V').Split('.');
            for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                int x = 0, y = 0;
                if (i < pa.Length) int.TryParse(pa[i], out x);
                if (i < pb.Length) int.TryParse(pb[i], out y);
                if (x != y) return x > y ? 1 : -1;
            }
            return 0;
        }

        private static HttpWebRequest NewGitHubRequest(string url, int timeoutMs)
        {
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch { }   // TLS 1.2（.NET 4.x 默认可能没开）
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "KokomiImageFinder-UpdateCheck";
            req.Accept = url.IndexOf("api.github.com", StringComparison.OrdinalIgnoreCase) >= 0 ? "application/vnd.github+json" : "application/json";
            req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
            return req;
        }

#if !MACOS
        private static bool IsUpdateHostAllowed(string host)
        {
            host = (host ?? "").ToLowerInvariant();
            return host == "github.com" || host.EndsWith(".githubusercontent.com");
        }

        private static bool IsGitHubHost(string host)
        {
            host = (host ?? "").ToLowerInvariant();
            return host == "github.com" || host.EndsWith(".github.com") || host.EndsWith(".githubusercontent.com");
        }
#endif

        private static Dictionary<string, object> FetchLatestRelease(string current, out string err)
        {
            err = "";
            string api = GitHubUpdateFeed;
#if MACOS
            api = LocalDevReleaseFeed?.AbsoluteUri ?? api;
#endif
            var res = new Dictionary<string, object> { { "current", current }, { "checked_at", DateTime.Now.ToString("yyyy-MM-dd HH:mm") }, { "source", "github" }, { "page", UpdatePage } };
            if (_updNoGithubForTest) { err = "测试：当作连不上"; return null; }
            string json;
            try
            {
                var req = NewGitHubRequest(api, 10000);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    json = sr.ReadToEnd();
            }
            catch (WebException ex)
            {
                using (var hr = ex.Response as HttpWebResponse)
                {
                    if (hr != null && hr.StatusCode == HttpStatusCode.NotFound) { res["ok"] = true; res["newer"] = false; res["none"] = true; res["msg"] = "还没有发布过版本"; return res; }
                }
                err = ex.Message; return null;
            }
            catch (Exception ex) { err = ex.Message; return null; }
            var d = NewJson().DeserializeObject(json) as IDictionary<string, object>;
            if (d == null || JStr(d, "tag_name").Length == 0)
            {
                err = "返回的内容看不懂"; return null;
            }
            string tag = JStr(d, "tag_name"), latest = tag.TrimStart('v', 'V');
            bool newer = latest.Length > 0 && CompareVersions(latest, current) > 0;
            string body = JStr(d, "body"), notes = body;
            if (notes.Length > 3000) notes = notes.Substring(0, 3000) + "…";
            res["ok"] = true; res["latest"] = latest; res["newer"] = newer; res["name"] = JStr(d, "name"); res["notes"] = notes;
            res["url"] = JStr(d, "html_url");
            res["published"] = JStr(d, "published_at");
            var assets = JGet(d, "assets") as System.Collections.IList;
            if (assets != null)
                foreach (object o in assets)
                {
                    var a = o as IDictionary<string, object>;
                    if (a == null || !UpdateAssetRe.IsMatch(JStr(a, "name"))) continue;
                    long size; long.TryParse(ToInvariantString(JGet(a, "size")), out size);
                    string name = JStr(a, "name");
                    res["asset_name"] = name; res["asset_url"] = JStr(a, "browser_download_url"); res["asset_size"] = size;
                    res["digest"] = JStr(a, "digest");
                    break;
                }
            if (!(res.ContainsKey("digest") && ((string)res["digest"]).Length > 0))
            {
                var m = Sha256InNotesRe.Match(body ?? "");   // 发布说明里都写了「SHA-256：`…`」
                if (m.Success) res["digest"] = "sha256:" + m.Value.ToLowerInvariant();
            }
            return res;
        }

        private static Dictionary<string, object> CheckUpdateNow()
        {
            string current = KokomiBuild.BuildInfo.AppVersion;
            string ghErr;
            var res = FetchLatestRelease(current, out ghErr);
            if (res == null)
            {
                res = new Dictionary<string, object>
                {
                    { "current", current }, { "checked_at", DateTime.Now.ToString("yyyy-MM-dd HH:mm") },
                    { "page", UpdatePage }, { "ok", false }, { "error", "连不上 GitHub（" + ghErr + "）" }
                };
                lock (_updLock) { _updInfo = res; }
                LogInfo("检查更新：" + res["error"]);
                return res;
            }
            lock (_updLock) { _updInfo = res; }
            if (res.ContainsKey("none")) LogInfo("检查更新：" + res["msg"]);
            else LogInfo("检查更新：最新 v" + res["latest"] + "，当前 v" + current + ((bool)res["newer"] ? "（有新版本）" : ""));
            return res;
        }

        private static Dictionary<string, object> GetUpdateStatus()
        {
            Dictionary<string, object> info;
            lock (_updLock) { info = _updInfo; }
            return new Dictionary<string, object>
            {
                { "current", KokomiBuild.BuildInfo.AppVersion }, { "auto_check", _config.auto_check_update }, { "skip_version", _config.skip_update_version ?? "" },
#if MACOS
                { "info", info }, { "busy", false }, { "progress", "" }, { "page", UpdatePage }
#else
                { "info", info }, { "busy", _updBusy == 1 }, { "progress", _updProgress }, { "page", info != null && info.ContainsKey("page") ? info["page"] : UpdatePage }
#endif
            };
        }

        private static Dictionary<string, object> SaveUpdateSettings(Dictionary<string, object> body)
        {
            if (body.ContainsKey("auto_check")) _config.auto_check_update = GetBodyBool(body, "auto_check", true);
            if (body.ContainsKey("skip_version")) _config.skip_update_version = GetBodyStr(body, "skip_version", "").Trim();
            SaveConfig();
            return GetUpdateStatus();
        }

        /// <summary>下载新版安装包、核对，然后运行它升级本程序（安装包会关掉本程序、换新版、再启动）。</summary>
        private static Dictionary<string, object> StartUpdateInstall()
        {
            Dictionary<string, object> info;
            lock (_updLock) { info = _updInfo; }
            if (info == null || !(info.ContainsKey("newer") && info["newer"] is bool && (bool)info["newer"])) return new Dictionary<string, object> { { "error", "没有可以安装的新版本，请先检查更新。" } };
#if MACOS
            string url = info.ContainsKey("asset_url") ? (info["asset_url"] as string ?? "") : "", name = info.ContainsKey("asset_name") ? (info["asset_name"] as string ?? "") : "";
            if (UpdateAssetRe.IsMatch(name) && Uri.TryCreate(url, UriKind.Absolute, out Uri download) &&
                download.Scheme == "https" && download.Host == "github.com" &&
                download.AbsolutePath.StartsWith("/" + UpdateRepo + "/releases/download/", StringComparison.Ordinal))
                return new Dictionary<string, object> { { "ok", true }, { "url", url }, { "page", UpdatePage } };
            return new Dictionary<string, object> { { "ok", true }, { "url", UpdatePage }, { "page", UpdatePage } };
#else
            string page = info.ContainsKey("page") ? (info["page"] as string ?? UpdatePage) : UpdatePage;
            string name = info.ContainsKey("asset_name") ? (info["asset_name"] as string ?? "") : "";
            var urls = new List<string>();
            foreach (string k in new[] { "asset_url" })
            {
                string u0 = info.ContainsKey(k) ? (info[k] as string ?? "") : "";
                Uri uu;
                if (u0.Length == 0 || !Uri.TryCreate(u0, UriKind.Absolute, out uu) || uu.Scheme != "https" || uu.Host != "github.com" || !uu.AbsolutePath.StartsWith("/" + UpdateRepo + "/releases/download/", StringComparison.Ordinal)) continue;
                if (_updNoGithubForTest && IsGitHubHost(uu.Host)) continue;
                urls.Add(u0);
            }
            if (urls.Count == 0 || !UpdateAssetRe.IsMatch(name)) return new Dictionary<string, object> { { "error", "这个版本没有附带安装包，请到发布页手动下载。" }, { "page", page } };
            long expectSize = info.ContainsKey("asset_size") ? Convert.ToInt64(info["asset_size"]) : 0;
            string digest = info.ContainsKey("digest") ? (info["digest"] as string ?? "") : "";
            bool hasDigest = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && digest.Length == 7 + 64;
            if (!hasDigest && expectSize <= 0) return new Dictionary<string, object> { { "error", "这个版本没有校验码，没法确认下载的文件完整无误，请到发布页手动下载。" }, { "page", page } };
            if (Interlocked.CompareExchange(ref _updBusy, 1, 0) != 0) return new Dictionary<string, object> { { "error", "正在下载，请稍等。" } };
            _updProgress = "正在下载新版安装包…";
            var th = new Thread(() =>
            {
                try
                {
                    string dir = Path.Combine(Path.GetTempPath(), "KokomiUpdate");
                    Directory.CreateDirectory(dir);
                    string part = Path.Combine(dir, name + ".part"), file = Path.Combine(dir, name);
                    long got = 0; string fails = "";
                    for (int ui = 0; ui < urls.Count; ui++)
                    {
                        string url = urls[ui];
                        const string where = "GitHub";
                        _updProgress = (ui == 0 ? "" : "上一个地址失败，") + "正在从 " + where + " 下载新版安装包…";
                        try
                        {
                            got = DownloadUpdateFile(url, part, expectSize, where);
                            if (expectSize > 0 && got != expectSize) throw new IOException("下载不完整（" + got + " / " + expectSize + " 字节）");
                            if (hasDigest)
                            {
                                string hex;
                                using (var sha = SHA256.Create()) using (var fs = File.OpenRead(part)) hex = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                                if (!string.Equals(hex, digest.Substring(7).Trim(), StringComparison.OrdinalIgnoreCase)) throw new IOException("校验码对不上，文件可能被改过，已删除");
                            }
                            fails = ""; break;
                        }
                        catch (Exception ex)
                        {
                            fails += (fails.Length > 0 ? "；" : "") + where + "：" + ex.Message;
                            LogWarn("下载新版安装包：" + where + " 失败（" + ex.Message + "）" + (ui + 1 < urls.Count ? "，换下一个地址" : ""));
                            try { if (File.Exists(part)) File.Delete(part); } catch { }
                        }
                    }
                    if (fails.Length > 0) throw new IOException(fails);
                    if (File.Exists(file)) File.Delete(file);
                    File.Move(part, file);
                    // 不在默认端口运行（隔离测试的副本、或默认端口被占换过端口）：安装完不自动启动，免得安装包为了腾端口去关别处的检索器
                    _updProgress = "下载完成，正在启动安装包（检索器会自动关闭并换成新版）…";
                    LogInfo("检查更新：已下载 " + name + "（" + got + " 字节），启动安装包升级");
                    Process.Start(new ProcessStartInfo(file, "--dir=\"" + AppDir.TrimEnd('\\') + "\" --auto" + (Port != DefaultPort ? " --no-launch" : "")) { UseShellExecute = true, WorkingDirectory = dir });
                }
                catch (Exception ex)
                {
                    _updProgress = "更新失败：" + ex.Message;
                    LogError("下载 / 运行新版安装包", ex);
                    try { foreach (string f in Directory.GetFiles(Path.Combine(Path.GetTempPath(), "KokomiUpdate"), "*.part")) File.Delete(f); } catch { }
                    Interlocked.Exchange(ref _updBusy, 0);
                }
            }) { IsBackground = true, Name = "UpdateInstall" };
            th.Start();
            return new Dictionary<string, object> { { "ok", true }, { "progress", _updProgress } };
#endif
        }

#if !MACOS
        /// <summary>把一个地址下载到 part 文件，返回字节数。</summary>
        private static long DownloadUpdateFile(string url, string part, long expectSize, string where)
        {
            var req = NewGitHubRequest(url, 30000);
            req.Accept = "application/octet-stream";
            long got = 0;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var rs = resp.GetResponseStream())
            using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write))
            {
                string ctype = resp.ContentType ?? "";
                if (ctype.StartsWith("text/html", StringComparison.OrdinalIgnoreCase)) throw new IOException("拿到的是网页而不是安装包（可能要求登录）");
                long total = resp.ContentLength > 0 ? resp.ContentLength : expectSize;
                var buf = new byte[65536];
                int n;
                while ((n = rs.Read(buf, 0, buf.Length)) > 0)
                {
                    fs.Write(buf, 0, n); got += n;
                    if (got > 300L * 1024 * 1024) throw new IOException("文件大得不正常");
                    if (total > 0) _updProgress = "正在从 " + where + " 下载新版安装包… " + (got * 100 / total) + "%";
                }
            }
            return got;
        }
#endif
    }
}
