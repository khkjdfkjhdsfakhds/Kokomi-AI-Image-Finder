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
    // === 检查更新（v3.2，2026-12-03，清单 E1）===
    // 启动约 30 秒后（之后每 24 小时）读一次 GitHub 上发布仓库的最新版本：
    //   https://api.github.com/repos/kokomichanchan/Kokomi-AI-Image-Finder/releases/latest
    // 只是一个公开的 GET 请求，不带任何用户信息（User-Agent 是固定的程序名）；配置 auto_check_update = false 可以关掉。
    // 有新版本时网页顶部提示；用户点「下载并安装」才下载安装包（只认这个仓库 Releases 里名字符合「Kokomi-AI-Image-Finder-Setup-v版本号.exe」或「扣扣米原图检索器_安装升级_v版本号.exe」的文件），
    // 核对大小（GitHub 提供 sha256 时也核对），然后以 --dir=本程序目录 --auto 运行安装包：安装包会关掉本程序、换上新版、再启动。
    internal static partial class Program
    {
#if MACOS
        private const string UpdateRepo = "khkjdfkjhdsfakhds/Kokomi-AI-Image-Finder";
        private static readonly Regex UpdateAssetRe = new Regex(
            @"^Kokomi-AI-Image-Finder-(?:macos-(?:arm64|universal)-v\d+(?:\.\d+){1,2}|v\d+(?:\.\d+){1,2}-macos-(?:arm64|universal))\.(?:zip|dmg)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
#else
        private const string UpdateRepo = "kokomichanchan/Kokomi-AI-Image-Finder";
        // GitHub 可能改掉附件名里的中文，所以 Releases 里用英文名「Kokomi-AI-Image-Finder-Setup-v版本号.exe」（2026-12-03 v1.0 起），中文名也照样认
        private static readonly Regex UpdateAssetRe = new Regex(@"^(扣扣米原图检索器_安装升级_|Kokomi-AI-Image-Finder-Setup-)v\d+(\.\d+){1,2}\.exe$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
#endif
        private const string UpdatePage = "https://github.com/" + UpdateRepo + "/releases";
        private const string GitHubUpdateFeed = "https://api.github.com/repos/" + UpdateRepo + "/releases/latest";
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
            req.Accept = "application/vnd.github+json";
            req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
            return req;
        }

        private static Dictionary<string, object> CheckUpdateNow()
        {
            string current = KokomiBuild.BuildInfo.AppVersion;
            var res = new Dictionary<string, object> { { "current", current }, { "checked_at", DateTime.Now.ToString("yyyy-MM-dd HH:mm") }, { "page", UpdatePage } };
            string json;
            try
            {
                string feed = GitHubUpdateFeed;
#if MACOS
                feed = LocalDevReleaseFeed?.AbsoluteUri ?? feed;
#endif
                var req = NewGitHubRequest(feed, 10000);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    json = sr.ReadToEnd();
            }
            catch (WebException ex)
            {
                using (var hr = ex.Response as HttpWebResponse)
                {
                    if (hr != null && hr.StatusCode == HttpStatusCode.NotFound) { res["ok"] = true; res["newer"] = false; res["none"] = true; res["msg"] = "还没有发布过版本"; }
                    else { res["ok"] = false; res["error"] = "连不上 GitHub（" + ex.Message + "）"; }
                }
                lock (_updLock) { _updInfo = res; }
                LogInfo("检查更新：" + (res.ContainsKey("error") ? res["error"] : res["msg"]));
                return res;
            }
            var d = NewJson().DeserializeObject(json) as IDictionary<string, object>;
            if (d == null) { res["ok"] = false; res["error"] = "GitHub 返回的内容看不懂"; lock (_updLock) { _updInfo = res; } return res; }
            string tag = JStr(d, "tag_name"), latest = tag.TrimStart('v', 'V');
            bool newer = latest.Length > 0 && CompareVersions(latest, current) > 0;
            string notes = JStr(d, "body");
            if (notes.Length > 3000) notes = notes.Substring(0, 3000) + "…";
            res["ok"] = true; res["latest"] = latest; res["newer"] = newer; res["name"] = JStr(d, "name"); res["notes"] = notes;
            res["url"] = JStr(d, "html_url"); res["published"] = JStr(d, "published_at");
            var assets = JGet(d, "assets") as System.Collections.IList;
            if (assets != null)
                foreach (object o in assets)
                {
                    var a = o as IDictionary<string, object>;
                    if (a == null || !UpdateAssetRe.IsMatch(JStr(a, "name"))) continue;
                    long size; long.TryParse(ToInvariantString(JGet(a, "size")), out size);
                    res["asset_name"] = JStr(a, "name"); res["asset_url"] = JStr(a, "browser_download_url"); res["asset_size"] = size;
                    res["digest"] = JStr(a, "digest");   // GitHub 新增的「sha256:…」，旧的发布没有
                    break;
                }
            lock (_updLock) { _updInfo = res; }
            LogInfo("检查更新：最新 v" + latest + "，当前 v" + current + (newer ? "（有新版本）" : ""));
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
                { "info", info }, { "busy", _updBusy == 1 }, { "progress", _updProgress }, { "page", UpdatePage }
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
            string url = info.ContainsKey("asset_url") ? (info["asset_url"] as string ?? "") : "", name = info.ContainsKey("asset_name") ? (info["asset_name"] as string ?? "") : "";
#if MACOS
            if (UpdateAssetRe.IsMatch(name) && Uri.TryCreate(url, UriKind.Absolute, out Uri download) &&
                download.Scheme == "https" && download.Host == "github.com" &&
                download.AbsolutePath.StartsWith("/" + UpdateRepo + "/releases/download/", StringComparison.Ordinal))
                return new Dictionary<string, object> { { "ok", true }, { "url", url }, { "page", UpdatePage } };
            return new Dictionary<string, object> { { "ok", true }, { "url", UpdatePage }, { "page", UpdatePage } };
#else
            if (url.Length == 0 || !UpdateAssetRe.IsMatch(name)) return new Dictionary<string, object> { { "error", "这个版本没有附带安装包，请到发布页手动下载。" }, { "page", UpdatePage } };
            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u) || u.Scheme != "https" || !(u.Host == "github.com" || u.Host.EndsWith(".githubusercontent.com")))
                return new Dictionary<string, object> { { "error", "下载地址不对，已拒绝。" } };
            if (Interlocked.CompareExchange(ref _updBusy, 1, 0) != 0) return new Dictionary<string, object> { { "error", "正在下载，请稍等。" } };
            long expectSize = info.ContainsKey("asset_size") ? Convert.ToInt64(info["asset_size"]) : 0;
            string digest = info.ContainsKey("digest") ? (info["digest"] as string ?? "") : "";
            _updProgress = "正在下载新版安装包…";
            var th = new Thread(() =>
            {
                try
                {
                    string dir = Path.Combine(Path.GetTempPath(), "KokomiUpdate");
                    Directory.CreateDirectory(dir);
                    string part = Path.Combine(dir, name + ".part"), file = Path.Combine(dir, name);
                    var req = NewGitHubRequest(url, 30000);
                    req.Accept = "application/octet-stream";
                    long got = 0;
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var rs = resp.GetResponseStream())
                    using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write))
                    {
                        long total = resp.ContentLength > 0 ? resp.ContentLength : expectSize;
                        var buf = new byte[65536];
                        int n;
                        while ((n = rs.Read(buf, 0, buf.Length)) > 0)
                        {
                            fs.Write(buf, 0, n); got += n;
                            if (got > 300L * 1024 * 1024) throw new IOException("文件大得不正常");
                            if (total > 0) _updProgress = "正在下载新版安装包… " + (got * 100 / total) + "%";
                        }
                    }
                    if (expectSize > 0 && got != expectSize) throw new IOException("下载不完整（" + got + " / " + expectSize + " 字节）");
                    if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    {
                        string hex;
                        using (var sha = SHA256.Create()) using (var fs = File.OpenRead(part)) hex = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                        if (!string.Equals(hex, digest.Substring(7).Trim(), StringComparison.OrdinalIgnoreCase)) throw new IOException("校验码对不上，文件可能被改过，已删除");
                    }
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
    }
}
