using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TiefseeFilterApp
{
    // === QCE 集成（2026-12）：只需提供 QCE 目录 ===
    // · 识别版本：Framework 版（napiLoader.bat + napiloader.dll，把 QCE 注入你平时用的 QQ）/ Shell 版（launcher*.bat，单独登录一个无界面 QQ）
    // · 开关与状态：通过「QQ 进程是否加载了 NapCat 模块」区分带 QCE 的 QQ 和普通 QQ；Framework 版启动前会先退出普通 QQ，避免同号两个电脑端互相挤下线
    // · 一键更新：调用 QCE 自己的接口，按群只导出「上次之后的新消息」到导出目录，完成后立即同步进来源档案
    internal static partial class Program
    {
        private sealed class QceInfo
        {
            public bool Exists;
            public string Dir = "";
            public string Edition = "unknown"; // framework / shell / unknown
            public string QceVersion = "", NapcatVersion = "", Launcher = "", QqPath = "";
            public readonly List<string> Accounts = new List<string>();
        }

        private sealed class QqProcState
        {
            public readonly List<int> Injected = new List<int>(); // 加载了 NapCat 的 QQ（= QCE 在运行）
            public readonly List<int> Plain = new List<int>();    // 普通 QQ
        }

        private sealed class QceJob
        {
            public bool Running, StartedQce;
            public volatile bool Cancel;
#if MACOS
            public bool ClosedQq;
#endif
            public string Phase = "", Current = "", Message = "", CurrentTaskId = "";
            public int Total, Done, Failed, Messages;
            public long StartedAt, FinishedAt;
            public List<object> Results = new List<object>();
        }

        private static readonly object _qceJobLock = new object();
        private static QceJob _qceJob = new QceJob();
#if !MACOS
        private static readonly Dictionary<int, KeyValuePair<bool, DateTime>> _qqInjectCache = new Dictionary<int, KeyValuePair<bool, DateTime>>();
#endif
        private static readonly Regex QceReadmeVerRe = new Regex(@"QCE\s*版本\s*[:：]\s*v?([\w\.\-]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NapcatReadmeVerRe = new Regex(@"NapCat\s*版本\s*[:：]\s*(v?[\w\.\-]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NapcatAccountCfgRe = new Regex(@"^napcat_(\d{5,12})\.json$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // ---------- 识别 ----------
        private static QceInfo DetectQce(string dir)
        {
            var info = new QceInfo();
            dir = (dir ?? "").Trim().TrimEnd('\\', '/');
#if MACOS
            dir = LocalMacQcePath(dir);
#endif
            if (dir.Length == 0 || !Directory.Exists(dir)) return info;
            info.Exists = true; info.Dir = dir;
#if MACOS
            Func<string, string> f = n => LocalMacQcePath(Path.Combine(dir, n));
            string launcher = f("launcher-user.sh");
            if (launcher == Path.Combine(dir, "launcher-user.sh") && File.Exists(launcher))
            { info.Edition = "macos"; info.Launcher = launcher; }
#else
            Func<string, string> f = n => Path.Combine(dir, n);
            if (File.Exists(f("napiLoader.bat")) && (File.Exists(f("napiloader.dll")) || File.Exists(f("napimain.exe"))))
            { info.Edition = "framework"; info.Launcher = f("napiLoader.bat"); }
            else
            {
                foreach (string n in new[] { "launcher-user.bat", "launcher.bat", "napcat.bat", "NapCatWinBootMain.exe" })
                    if (File.Exists(f(n))) { info.Edition = "shell"; info.Launcher = f(n); break; }
            }
#endif
            try
            {
                string readme = File.Exists(f("README.txt")) ? File.ReadAllText(f("README.txt"), Encoding.UTF8) : (File.Exists(f("README.md")) ? File.ReadAllText(f("README.md"), Encoding.UTF8) : "");
                var m1 = QceReadmeVerRe.Match(readme); if (m1.Success) info.QceVersion = m1.Groups[1].Value;
                var m2 = NapcatReadmeVerRe.Match(readme); if (m2.Success) info.NapcatVersion = m2.Groups[1].Value;
                string pkg = f(Path.Combine("plugins", "napcat-plugin-qce", "package.json"));
#if MACOS
                if (!File.Exists(pkg)) pkg = f(Path.Combine("plugins", "qq-chat-exporter", "package.json"));
#endif
                if (info.QceVersion.Length == 0 && File.Exists(pkg))
                {
                    var p = NewJson().DeserializeObject(File.ReadAllText(pkg, Encoding.UTF8)) as IDictionary<string, object>;
                    info.QceVersion = JStr(p, "version");
                }
            }
            catch { }
            try
            {
                string cfg = f("config");
                if (Directory.Exists(cfg))
                {
                    foreach (var fi in new DirectoryInfo(cfg).GetFiles("napcat_*.json").OrderByDescending(x => x.LastWriteTimeUtc))
                    {
                        var m = NapcatAccountCfgRe.Match(fi.Name);
                        if (m.Success) info.Accounts.Add(m.Groups[1].Value);
                    }
                    string qqPathFile = f(Path.Combine("config", "qq_path.txt"));
                    if (File.Exists(qqPathFile)) info.QqPath = (File.ReadAllText(qqPathFile, Encoding.Default) ?? "").Trim().Trim('"');
                }
            }
            catch { }
#if MACOS
            info.QqPath = ResolveMacQqPath(info.QqPath);
#endif
            return info;
        }

#if !MACOS
        /// <summary>没设置过 QCE 目录时自动推测：旧配置里的启动文件所在目录（及上一级）、正在运行的 QCE 相关进程所在目录。</summary>
        private static string GuessQceDir()
        {
            var cands = new List<string>();
            try
            {
                if (!string.IsNullOrEmpty(_config.qce_launcher_path))
                {
                    string d = Path.GetDirectoryName(_config.qce_launcher_path);
                    if (!string.IsNullOrEmpty(d)) { cands.Add(d); string up = Path.GetDirectoryName(d); if (!string.IsNullOrEmpty(up)) cands.Add(up); }
                }
            }
            catch { }
            foreach (var t in NativeMethods.GetProcessTable())
            {
                string n = t.Item3;
                if (!(n.Equals("qce-server.exe", StringComparison.OrdinalIgnoreCase) || n.Equals("napimain.exe", StringComparison.OrdinalIgnoreCase) || n.Equals("NapCatWinBootMain.exe", StringComparison.OrdinalIgnoreCase))) continue;
                try { using (var p = Process.GetProcessById(t.Item1)) { string d = Path.GetDirectoryName(p.MainModule.FileName); cands.Add(d); cands.Add(Path.GetDirectoryName(d)); } } catch { }
            }
            foreach (string d in cands) if (!string.IsNullOrEmpty(d) && DetectQce(d).Edition != "unknown") return d;
            return "";
        }

        // ---------- QQ 进程：带 QCE 的 / 普通的 ----------
        private static QqProcState ScanQqProcesses()
        {
            var st = new QqProcState();
            var table = NativeMethods.GetProcessTable();
            var exeOf = new Dictionary<int, string>();
            var parentOf = new Dictionary<int, int>();
            foreach (var t in table) { exeOf[t.Item1] = t.Item3; parentOf[t.Item1] = t.Item2; }
            Func<int, bool> isQq = pid => { string e; return exeOf.TryGetValue(pid, out e) && e.Equals("QQ.exe", StringComparison.OrdinalIgnoreCase); };
            var roots = new List<int>();
            foreach (var t in table) if (isQq(t.Item1) && !isQq(t.Item2)) roots.Add(t.Item1);

            // 辅助信号：qce-server.exe、以及占用 QCE 端口（40653/40654）的进程，其祖先 QQ 一定是带 QCE 的
            var injectedBySignal = new HashSet<int>();
            var signalPids = new List<int>();
            foreach (var t in table) if (t.Item3.Equals("qce-server.exe", StringComparison.OrdinalIgnoreCase)) signalPids.Add(t.Item1);
            try { signalPids.AddRange(NativeMethods.GetTcpOwnerPids(QcePort)); signalPids.AddRange(NativeMethods.GetTcpOwnerPids(QcePort + 1)); } catch { }
            foreach (int sp in signalPids)
            {
                int cur = sp, guard = 0;
                while (exeOf.ContainsKey(cur) && guard++ < 16) { if (roots.Contains(cur)) { injectedBySignal.Add(cur); break; } int pp; if (!parentOf.TryGetValue(cur, out pp) || pp == cur) break; cur = pp; }
            }

            lock (_qqInjectCache)
            {
                foreach (int dead in _qqInjectCache.Keys.Where(k => !exeOf.ContainsKey(k)).ToList()) _qqInjectCache.Remove(dead);
                foreach (int pid in roots)
                {
                    bool inj = injectedBySignal.Contains(pid);
                    if (!inj)
                    {
                        KeyValuePair<bool, DateTime> c;
                        // 已确认注入的结果长期缓存；未注入的结果 15 秒后复查（刚启动时注入可能稍晚完成）
                        if (_qqInjectCache.TryGetValue(pid, out c) && (c.Key || (DateTime.UtcNow - c.Value).TotalSeconds < 15)) inj = c.Key;
                        else { inj = QqProcessHasNapcat(pid); _qqInjectCache[pid] = new KeyValuePair<bool, DateTime>(inj, DateTime.UtcNow); }
                    }
                    (inj ? st.Injected : st.Plain).Add(pid);
                }
            }
            return st;
        }

        private static bool QqProcessHasNapcat(int pid)
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                    foreach (ProcessModule m in p.Modules)
                    {
                        string n = m.ModuleName ?? "";
                        if (n.Equals("napiloader.dll", StringComparison.OrdinalIgnoreCase) || n.IndexOf("napcat", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                    }
            }
            catch { }
            return false;
        }

        /// <summary>结束若干进程及其全部子进程（子进程先结束）。只沿「子进程启动时间晚于父进程」的关系向下找，避免 PID 复用误伤。</summary>
        private static void KillProcessTrees(IEnumerable<int> roots)
        {
            var table = NativeMethods.GetProcessTable();
            var children = new Dictionary<int, List<int>>();
            foreach (var t in table) { List<int> l; if (!children.TryGetValue(t.Item2, out l)) children[t.Item2] = l = new List<int>(); l.Add(t.Item1); }
            Func<int, DateTime> started = pid => { try { using (var p = Process.GetProcessById(pid)) return p.StartTime; } catch { return DateTime.MaxValue; } };
            var order = new List<int>();
            var seen = new HashSet<int> { Process.GetCurrentProcess().Id };
            var stack = new Stack<int>(roots);
            while (stack.Count > 0)
            {
                int pid = stack.Pop();
                if (!seen.Add(pid)) continue;
                order.Add(pid);
                List<int> l; DateTime ps = started(pid);
                if (children.TryGetValue(pid, out l)) foreach (int c in l) if (started(c) >= ps) stack.Push(c);
            }
            order.Reverse();
            foreach (int pid in order) { try { using (var p = Process.GetProcessById(pid)) { p.Kill(); p.WaitForExit(3000); } } catch { } }
        }

#endif
        // ---------- QCE 接口 ----------
        private static Dictionary<string, object> QceApiCall(string method, string path, object body, int timeoutMs)
        {
#if MACOS
            return MacQceApiCall(method, path, body, timeoutMs);
#else
            return SendQceRequest(method, path, body, timeoutMs, QcePort, TryReadQceToken());
#endif
        }

        private static Dictionary<string, object> SendQceRequest(string method, string path, object body, int timeoutMs, int port, string token)
        {
            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + path);
#if MACOS
            req.AllowAutoRedirect = false;
#endif
            req.Method = method; req.Proxy = null; req.KeepAlive = false;
            req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs; req.Accept = "application/json";
            if (token.Length > 0) { req.Headers["Authorization"] = "Bearer " + token; req.Headers["X-Access-Token"] = token; }
            if (body != null)
            {
                byte[] b = Encoding.UTF8.GetBytes(NewJson().Serialize(body));
                req.ContentType = "application/json"; req.ContentLength = b.Length;
                using (var s = req.GetRequestStream()) s.Write(b, 0, b.Length);
            }
            HttpWebResponse resp = null;
            try { resp = (HttpWebResponse)req.GetResponse(); }
            catch (WebException wex) { resp = wex.Response as HttpWebResponse; if (resp == null) throw; }
            using (resp)
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                string txt = sr.ReadToEnd();
                Dictionary<string, object> d = null;
                try { d = NewJson().DeserializeObject(txt) as Dictionary<string, object>; } catch { }
                if (d == null) d = new Dictionary<string, object> { { "success", false }, { "raw", txt.Length > 300 ? txt.Substring(0, 300) : txt } };
#if MACOS
                if ((int)resp.StatusCode < 200 || (int)resp.StatusCode >= 300) d["success"] = false;
#endif
                d["__http"] = (int)resp.StatusCode;
                return d;
            }
        }

        private static bool QceOk(Dictionary<string, object> r) { object v; return r != null && r.TryGetValue("success", out v) && v is bool && (bool)v; }
        private static string QceErr(Dictionary<string, object> r)
        {
            if (r == null) return "无响应";
#if MACOS
            string status = ToInvariantString(JGet(r, "__http"));
            if (status == "401" || status == "403") return "QCE 访问令牌无效，或 QCE 未允许本机访问。";
            return status.Length > 0 ? "QCE 请求失败（HTTP " + status + "）" : "QCE 请求失败。";
#else
            string msg = JStr(JGet(r, "error") as IDictionary<string, object>, "message");
            if (msg.Length == 0) msg = JStr(r, "message");
            object http; if (msg.Length == 0 && r.TryGetValue("__http", out http)) msg = "HTTP " + http;
            if (ToInvariantString(JGet(r, "__http")) == "401" || ToInvariantString(JGet(r, "__http")) == "403") msg += "（QCE 密钥不对或已失效：请在 QCE 网页重新登录一次）";
            return msg;
#endif
        }

        private static void FindQceAccount(object node, int depth, ref string uin, ref string nick)
        {
            var d = node as IDictionary<string, object>;
            if (d == null || depth > 3) return;
            foreach (var kv in d)
            {
                string k = kv.Key.ToLowerInvariant();
                if (uin.Length == 0 && (k == "uin" || k == "selfuin" || k == "account") && PureQqRe.IsMatch(ToInvariantString(kv.Value))) uin = ToInvariantString(kv.Value);
                else if (nick.Length == 0 && (k == "nick" || k == "nickname")) nick = ToInvariantString(kv.Value);
                else if (kv.Value is IDictionary<string, object>) FindQceAccount(kv.Value, depth + 1, ref uin, ref nick);
            }
        }

#if !MACOS
        private static bool IsQcePortOpen(int timeoutMs) => IsTcpPortOpen(QcePort, timeoutMs);
#endif
        private static bool TryProbeQceAccount(int timeoutMs, out bool online, out string selfUin, out string selfNick)
        {
            online = false; selfUin = ""; selfNick = "";
            if (!IsQcePortOpen(200)) return false;
            try
            {
                var response = QceApiCall("GET", "/api/system/info", null, timeoutMs);
                if (!QceOk(response)) return false;
#if MACOS
                online = MacQceOnline(response);
#else
                online = true;
#endif
                FindQceAccount(JGet(response, "data"), 0, ref selfUin, ref selfNick);
                return online;
            }
            catch { return false; }
        }

        private static bool QceApiReady(int timeoutMs)
        {
            return TryProbeQceAccount(timeoutMs, out _, out _, out _);
        }

        // ---------- 状态 ----------
        private static Dictionary<string, object> GetQceStatus()
        {
            var info = DetectQce(_config.qce_dir);
            var procs = ScanQqProcesses();
            bool portUp = IsQcePortOpen(150), apiOk = false;
            string uin = "", nick = "", apiError = "";
#if MACOS
            bool online = false;
#endif
            if (portUp)
            {
                try
                {
                    var r = QceApiCall("GET", "/api/system/info", null, 1500);
                    apiOk = QceOk(r);
#if MACOS
                    online = apiOk && MacQceOnline(r);
#endif
                    if (apiOk) FindQceAccount(JGet(r, "data"), 0, ref uin, ref nick); else apiError = QceErr(r);
                }
                catch (Exception ex) { apiError = ex.Message; }
            }
            Dictionary<string, object> job;
            lock (_qceJobLock)
            {
                var j = _qceJob;
                job = new Dictionary<string, object>
                {
                    { "running", j.Running }, { "phase", j.Phase }, { "current", j.Current }, { "message", j.Message },
                    { "total", j.Total }, { "done", j.Done }, { "failed", j.Failed }, { "messages", j.Messages },
                    { "started_at", j.StartedAt }, { "finished_at", j.FinishedAt }, { "results", new List<object>(j.Results) }
                };
            }
            int unmatchedAi;
            lock (_stateLock) { unmatchedAi = _unmatchedAiCount; }
            int backfillCount = CountQceBackfillTargets(uin, apiOk);
            return new Dictionary<string, object>
            {
                { "configured", info.Exists && info.Edition != "unknown" }, { "dir", info.Dir }, { "edition", info.Edition },
                { "qce_version", info.QceVersion }, { "napcat_version", info.NapcatVersion }, { "accounts", info.Accounts },
                { "qq_path_known", info.QqPath.Length > 0 && File.Exists(info.QqPath) }, { "token_found", TryReadQceToken().Length > 0 },
                { "port_up", portUp }, { "api_ok", apiOk }, { "api_error", apiError }, { "uin", uin }, { "nick", nick },
#if MACOS
                { "online", online },
#endif
                { "injected_qq", procs.Injected.Count }, { "plain_qq", procs.Plain.Count },
                { "running", apiOk || procs.Injected.Count > 0 }, { "export_dir", _config.qce_export_dir ?? "" },
                { "auto_close", _config.qce_auto_close }, { "new_group_days", _config.qce_new_group_days }, { "job", job }, { "auto_control", QceAutoControlOn },
                { "include_friends", _config.qce_include_friends }, { "unmatched_ai_count", unmatchedAi }, { "backfill_count", backfillCount }
            };
        }

        // ---------- 开关 ----------
#if !MACOS
        /// <summary>closeQq：已确认先退出普通 QQ；keepQq：已确认不退出普通 QQ（Shell 版用小号时）。</summary>
        private static Dictionary<string, object> StartQce(bool closeQq, bool keepQq)
        {
            var info = DetectQce(_config.qce_dir);
            if (!info.Exists) return new Dictionary<string, object> { { "error", "请先在「QCE 设置」里选择 QCE 所在目录" } };
            if (info.Edition == "unknown") return new Dictionary<string, object> { { "error", "这个目录里没有找到 QCE 的启动程序（napiLoader.bat 或 launcher.bat），请确认选的是 QCE 解压后的文件夹" } };
            var procs = ScanQqProcesses();
            if (procs.Injected.Count > 0 || QceApiReady(1500)) return new Dictionary<string, object> { { "ok", true }, { "msg", "QCE 已经在运行" } };
            if (procs.Plain.Count > 0 && !keepQq)
            {
                if (!closeQq) return new Dictionary<string, object> { { "need_confirm", "close_qq" }, { "edition", info.Edition }, { "plain_qq", procs.Plain.Count } };
                LogInfo("启动 QCE 前退出普通 QQ（" + procs.Plain.Count + " 个进程树）");
                KillProcessTrees(procs.Plain);
                for (int i = 0; i < 20 && ScanQqProcesses().Plain.Count > 0; i++) Thread.Sleep(300);
            }
            var psi = new ProcessStartInfo(info.Launcher) { WorkingDirectory = info.Dir, UseShellExecute = true };
            // Framework 版且已保存 QQ 路径时，批处理不会再提问，隐藏黑框窗口；否则保持可见以便首次选择 QQ 路径 / Shell 版扫码登录
            if (info.Edition == "framework" && info.QqPath.Length > 0 && File.Exists(info.QqPath)) psi.WindowStyle = ProcessWindowStyle.Hidden;
            try { Process.Start(psi); }
            catch (Exception ex) { LogError("启动 QCE 失败", ex); return new Dictionary<string, object> { { "error", "启动 QCE 失败：" + ex.Message } }; }
            LogInfo("已启动 QCE（" + info.Edition + "）：" + info.Launcher);
            return new Dictionary<string, object> { { "ok", true }, { "started", true }, { "msg", info.Edition == "framework" ? "正在启动带 QCE 的 QQ，如出现登录界面请正常登录" : "已启动 QCE（Shell 版），如需扫码请在弹出的窗口里登录" } };
        }

        private static Dictionary<string, object> StopQce(bool reopenQq)
        {
            var info = DetectQce(_config.qce_dir);
            var procs = ScanQqProcesses();
            var targets = new List<int>(procs.Injected);
            foreach (var t in NativeMethods.GetProcessTable())
            {
                string n = t.Item3;
                if (!(n.Equals("qce-server.exe", StringComparison.OrdinalIgnoreCase) || n.Equals("napimain.exe", StringComparison.OrdinalIgnoreCase) || n.Equals("NapCatWinBootMain.exe", StringComparison.OrdinalIgnoreCase))) continue;
                try { using (var p = Process.GetProcessById(t.Item1)) if (info.Exists && p.MainModule.FileName.StartsWith(info.Dir, StringComparison.OrdinalIgnoreCase)) targets.Add(t.Item1); } catch { }
            }
            if (targets.Count == 0 && !QceApiReady(800)) return new Dictionary<string, object> { { "ok", true }, { "msg", "QCE 没有在运行" } };
            LogInfo("关闭 QCE：结束 " + targets.Count + " 个进程树");
            KillProcessTrees(targets);
            for (int i = 0; i < 20 && IsTcpPortOpen(QcePort, 100); i++) Thread.Sleep(300);
            bool reopened = false;
            if (reopenQq && info.Edition == "framework" && info.QqPath.Length > 0 && File.Exists(info.QqPath))
            {
                try { Process.Start(new ProcessStartInfo(info.QqPath) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(info.QqPath) }); reopened = true; }
                catch (Exception ex) { LogError("重新打开普通 QQ 失败", ex); }
            }
            return new Dictionary<string, object> { { "ok", true }, { "reopened", reopened }, { "msg", reopened ? "已关闭 QCE，并用普通方式重新打开了 QQ" : "已关闭 QCE" } };
        }

#endif
        // ---------- 群列表 / 设置 ----------
        private static List<KeyValuePair<string, Dictionary<string, object>>> FetchQceGroups()
        {
            var res = new List<KeyValuePair<string, Dictionary<string, object>>>();
            for (int page = 1; page <= 60; page++)
            {
                var r = QceApiCall("GET", "/api/groups?page=" + page + "&limit=100", null, 15000);
                if (!QceOk(r)) throw new Exception("获取群列表失败：" + QceErr(r));
                var data = JGet(r, "data") as IDictionary<string, object>;
                var groups = JGet(data, "groups") as IList;
                if (groups != null)
                    foreach (object g in groups)
                    {
                        var gd = g as Dictionary<string, object>;
                        string code = FirstNonEmpty(JStr(gd, "groupCode"), JStr(gd, "groupId"), JStr(gd, "peerUid"));
                        if (code.Length > 0) res.Add(new KeyValuePair<string, Dictionary<string, object>>(code, gd));
                    }
                if (!(JGet(data, "hasNext") is bool) || !(bool)JGet(data, "hasNext")) break;
            }
            return res;
        }

        private sealed class QceFriendInfo
        {
            public string Key = "";
            public string Uid = "";
            public string Uin = "";
            public string Name = "";
        }

        private sealed class QceTarget
        {
            public bool IsFriend;
            public string ConfigKey = "";
            public string StateKey = "";
            public string PeerUid = "";
            public string PeerUin = "";
            public string Name = "";
            public string DisplayName { get { return IsFriend ? "私聊 · " + Name : Name; } }
        }

        private static List<QceFriendInfo> FetchQceFriends()
        {
            var res = new List<QceFriendInfo>();
            var r = QceApiCall("GET", "/api/friends", null, 15000);
            if (!QceOk(r)) throw new Exception("获取好友列表失败：" + QceErr(r));
            var dataObj = JGet(r, "data");
            var dataDict = dataObj as IDictionary<string, object>;
            var friends = (dataDict != null ? (JGet(dataDict, "friends") as IList ?? JGet(dataDict, "list") as IList) : null) ?? dataObj as IList;
            if (friends != null)
            {
                foreach (object f in friends)
                {
                    var fd = f as IDictionary<string, object>;
                    if (fd == null) continue;
                    string uid = FirstNonEmpty(JStr(fd, "uid"), JStr(fd, "peerUid"), JStr(fd, "uin"), JStr(fd, "peerUin"));
                    string uin = FirstNonEmpty(JStr(fd, "uin"), JStr(fd, "peerUin"), JStr(fd, "qq"), PureQqRe.IsMatch(uid) ? uid : "");
                    string key = uin.Length > 0 ? uin : uid;
                    if (key.Length == 0) continue;
                    string name = FirstNonEmpty(JStr(fd, "remark"), JStr(fd, "nick"), JStr(fd, "nickname"), JStr(fd, "name"), uin, uid);
                    res.Add(new QceFriendInfo { Key = key, Uid = uid.Length > 0 ? uid : key, Uin = uin.Length > 0 ? uin : key, Name = name });
                }
            }
            return res;
        }

        private static void SaveQceExportState(QceExportStateData state)
        {
            try
            {
                var payload = new Dictionary<string, object> { { "version", 1 }, { "groups", state.Groups }, { "friends", state.Friends } };
                if (!string.IsNullOrEmpty(state.LastSelfUin)) payload["last_self_uin"] = state.LastSelfUin;
                WriteFileAtomic(QceStatePath, NewJson().Serialize(payload));
            }
            catch (Exception ex) { LogError("保存 QCE 导出进度失败", ex); }
        }

        private static string FriendStateKey(string selfUin, string peerKey)
        {
            return !string.IsNullOrEmpty(selfUin) ? selfUin + ":" + peerKey : peerKey;
        }

        private static Dictionary<string, object> LookupFriendCheckpoint(QceExportStateData stateAll, string selfUin, params string[] keys)
        {
            if (stateAll == null || keys == null) return null;
            foreach (string k in keys)
            {
                if (string.IsNullOrEmpty(k)) continue;
                Dictionary<string, object> st;
                if (!string.IsNullOrEmpty(selfUin))
                {
                    if (stateAll.Friends.TryGetValue(selfUin + ":" + k, out st)) return st;
                    if (stateAll.Friends.TryGetValue(k, out st) && string.Equals(JStr(st, "self_uin"), selfUin, StringComparison.Ordinal)) return st;
                }
                else
                {
                    if (stateAll.Friends.TryGetValue(k, out st) && string.IsNullOrEmpty(JStr(st, "self_uin"))) return st;
                }
            }
            return null;
        }

        private static Dictionary<string, object> LookupFriendCheckpointForDisplay(QceExportStateData stateAll, string peerKey)
        {
            if (stateAll == null || string.IsNullOrEmpty(peerKey)) return null;
            var st = LookupFriendCheckpoint(stateAll, stateAll.LastSelfUin, peerKey);
            if (st != null) return st;
            if (stateAll.Friends.TryGetValue(peerKey, out st)) return st;
            string suffix = ":" + peerKey;
            foreach (var kv in stateAll.Friends)
                if (kv.Key.EndsWith(suffix, StringComparison.Ordinal)) return kv.Value;
            return null;
        }

        private static long GetStateLong(IDictionary<string, object> st, string key, long defVal)
        {
            if (st == null) return defVal;
            long v;
            return long.TryParse(ToInvariantString(JGet(st, key)), out v) ? v : defVal;
        }

        private static int GetStateInt(IDictionary<string, object> st, string key, int defVal)
        {
            if (st == null) return defVal;
            int v;
            return int.TryParse(ToInvariantString(JGet(st, key)), out v) ? v : defVal;
        }

        private static bool GetStateBool(IDictionary<string, object> st, string key, bool defVal)
        {
            if (st == null) return defVal;
            object v = JGet(st, key);
            if (v is bool) return (bool)v;
            bool b;
            return v != null && bool.TryParse(v.ToString(), out b) ? b : defVal;
        }

        private static long GetStateLatestDone(IDictionary<string, object> st)
        {
            long v = GetStateLong(st, "latest_done", 0);
            return v > 0 ? v : GetStateLong(st, "last_end", 0);
        }

        private static bool HasStatePendingGap(IDictionary<string, object> st)
        {
            if (st == null) return false;
            long gs = GetStateLong(st, "pending_gap_start", 0);
            long ge = GetStateLong(st, "pending_gap_end", 0);
            return ge > 0 && ge > gs;
        }

        private static bool NeedsQceBackfill(IDictionary<string, object> st)
        {
            if (st == null) return true;
            if (!GetStateBool(st, "history_complete", false)) return true;
            if (HasStatePendingGap(st)) return true;
            if (!string.IsNullOrEmpty(JStr(st, "last_error"))) return true;
            return GetStateLatestDone(st) <= 0;
        }

        private static int CountQceBackfillTargets(string liveSelfUin, bool apiOk)
        {
            var state = LoadQceExportStateAll();
            string effectiveSelfUin = apiOk ? liveSelfUin : state.LastSelfUin;
            int count = 0;
            foreach (string code in DefaultQceExportGroups())
            {
                Dictionary<string, object> st;
                state.Groups.TryGetValue(code, out st);
                if (NeedsQceBackfill(st)) count++;
            }
            if (_config.qce_include_friends && _config.qce_export_friends != null)
            {
                foreach (string f in _config.qce_export_friends)
                {
                    if (string.IsNullOrEmpty(f)) continue;
                    var st = LookupFriendCheckpoint(state, effectiveSelfUin, f);
                    if (NeedsQceBackfill(st)) count++;
                }
            }
            return count;
        }

        private static List<string> DefaultQceExportGroups()
        {
            if (_config.qce_groups_set) return new List<string>(_config.qce_export_groups ?? new List<string>());
            lock (_srcLock) { EnsureDirectoriesLoadedLocked(); return _groups.Keys.Where(k => k > 0).Select(k => k.ToString(CultureInfo.InvariantCulture)).ToList(); }
        }

        private static string FormatUnixMinute(long ts)
        {
            return ts > 0 ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(ts).ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "";
        }

        private static void PopulateStateSummary(Dictionary<string, object> item, Dictionary<string, object> st)
        {
            long earliest = 0, latest = 0, lastExport = 0;
            bool complete = false;
            string lastErr = "";
            if (st != null)
            {
                earliest = GetStateLong(st, "earliest_done", 0);
                latest = GetStateLatestDone(st);
                lastExport = GetStateLong(st, "last_export", 0);
                if (lastExport <= 0) lastExport = latest;
                complete = GetStateBool(st, "history_complete", false);
                lastErr = JStr(st, "last_error");
            }
            item["last_export"] = FormatUnixMinute(lastExport);
            item["earliest_done"] = earliest;
            item["latest_done"] = latest;
            item["history_complete"] = complete;
            item["last_error"] = lastErr;
        }

        private static Dictionary<string, object> GetQceGroupsForUi(bool includeFriendsParam = false)
        {
            var selected = new HashSet<string>(DefaultQceExportGroups());
            var stateAll = LoadQceExportStateAll();
            var state = stateAll.Groups;
            var byCode = new Dictionary<string, Dictionary<string, object>>();
            string apiError = "";
            bool apiUp = TryProbeQceAccount(1500, out _, out string liveSelfUin, out _);
            string effectiveSelfUin = apiUp ? liveSelfUin : stateAll.LastSelfUin;
            bool fetchFriends = includeFriendsParam || _config.qce_include_friends;
            var friendsList = new List<QceFriendInfo>();
            if (apiUp)
            {
                try
                {
                    foreach (var kv in FetchQceGroups())
                        byCode[kv.Key] = new Dictionary<string, object> { { "code", kv.Key }, { "name", FirstNonEmpty(JStr(kv.Value, "groupName"), JStr(kv.Value, "name"), kv.Key) }, { "members", ToInvariantString(JGet(kv.Value, "memberCount")) }, { "in_qce", true } };
                    if (fetchFriends) friendsList = FetchQceFriends();
                }
                catch (Exception ex)
                {
                    apiError = ex.Message;
#if MACOS
                    apiUp = false;
#endif
                }
            }
            lock (_srcLock)
            {
                EnsureDirectoriesLoadedLocked();
                foreach (var g in _groups)
                {
                    if (g.Key <= 0) continue;
                    string code = g.Key.ToString(CultureInfo.InvariantCulture);
                    Dictionary<string, object> d;
                    if (!byCode.TryGetValue(code, out d)) byCode[code] = d = new Dictionary<string, object> { { "code", code }, { "name", g.Value.Name }, { "members", "" }, { "in_qce", false } };
                    d["known"] = true;
                }
            }
            int backfillCount = 0;
            foreach (var d in byCode.Values)
            {
                string code = (string)d["code"];
                bool chk = selected.Contains(code);
                d["checked"] = chk;
                if (!d.ContainsKey("known")) d["known"] = false;
                Dictionary<string, object> s;
                state.TryGetValue(code, out s);
                PopulateStateSummary(d, s);
                if (chk && NeedsQceBackfill(s)) backfillCount++;
            }
            var list = byCode.Values.OrderByDescending(d => (bool)d["checked"]).ThenByDescending(d => (bool)d["known"]).ThenBy(d => (string)d["name"], StringComparer.CurrentCulture).Cast<object>().ToList();
            var res = new Dictionary<string, object>
            {
                { "api_up", apiUp }, { "api_error", apiError }, { "groups", list },
                { "include_friends", _config.qce_include_friends }
            };
            if (fetchFriends)
            {
                var selectedFriends = new HashSet<string>(_config.qce_export_friends ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
                var byFriend = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in friendsList)
                {
                    bool chk = selectedFriends.Contains(f.Key) || selectedFriends.Contains(f.Uid) || selectedFriends.Contains(f.Uin);
                    byFriend[f.Key] = new Dictionary<string, object>
                    {
                        { "code", f.Key }, { "uid", f.Uid }, { "uin", f.Uin }, { "name", f.Name }, { "in_qce", true }, { "checked", chk }
                    };
                }
                foreach (string sk in selectedFriends)
                {
                    if (string.IsNullOrEmpty(sk) || byFriend.ContainsKey(sk)) continue;
                    if (byFriend.Values.Any(fd => string.Equals(JStr(fd, "uid"), sk, StringComparison.OrdinalIgnoreCase) || string.Equals(JStr(fd, "uin"), sk, StringComparison.OrdinalIgnoreCase))) continue;
                    var fs = LookupFriendCheckpoint(stateAll, effectiveSelfUin, sk);
                    string sname = fs != null ? FirstNonEmpty(JStr(fs, "name"), sk) : sk;
                    byFriend[sk] = new Dictionary<string, object>
                    {
                        { "code", sk }, { "uid", sk }, { "uin", sk }, { "name", sname }, { "in_qce", false }, { "checked", true }
                    };
                }
                foreach (var fd in byFriend.Values)
                {
                    string fcode = (string)fd["code"];
                    var fs = LookupFriendCheckpoint(stateAll, effectiveSelfUin, fcode, JStr(fd, "uid"), JStr(fd, "uin"));
                    PopulateStateSummary(fd, fs);
                    if ((bool)fd["checked"] && NeedsQceBackfill(fs)) backfillCount++;
                }
                res["friends"] = byFriend.Values.OrderByDescending(d => (bool)d["checked"]).ThenBy(d => (string)d["name"], StringComparer.CurrentCulture).Cast<object>().ToList();
            }
            res["backfill_count"] = backfillCount;
            return res;
        }

        private static Dictionary<string, object> SaveQceSettings(Dictionary<string, object> body)
        {
#if MACOS
            lock (_qceJobLock)
            {
                if (_qceJob.Running) return new() { { "error", "正在更新聊天记录，请等任务结束后再修改 QCE 设置。" } };
                var invalid = ValidateMacQceSettings(body);
                if (invalid != null) return invalid;
                return SaveQceSettingsCore(body);
            }
#else
            return SaveQceSettingsCore(body);
#endif
        }

        private static Dictionary<string, object> SaveQceSettingsCore(Dictionary<string, object> body)
        {
            if (body.ContainsKey("qce_dir"))
            {
                string dir = GetBodyStr(body, "qce_dir", "").Trim();
                if (dir.Length > 0 && !Directory.Exists(dir)) return new Dictionary<string, object> { { "error", "QCE 目录不存在：" + dir } };
                _config.qce_dir = dir;
            }
#if MACOS
            if (body.ContainsKey("qce_export_dir") || body.ContainsKey("export_dir"))
            {
                string dir = GetBodyStr(body, "qce_export_dir", GetBodyStr(body, "export_dir", "")).Trim();
                _config.qce_export_dir = dir.Length > 0 ? NormDir(dir) : DefaultQceExportsDir;
            }
            if (body.ContainsKey("auto_sync_qce")) _config.auto_sync_qce = GetBodyBool(body, "auto_sync_qce", true);
#else
            if (body.ContainsKey("export_dir")) { string ed = GetBodyStr(body, "export_dir", "").Trim(); if (ed.Length > 0) _config.qce_export_dir = ed; }
#endif
            if (body.ContainsKey("groups"))
            {
                var groups = new List<string>();
                var arr = JGet(body, "groups") as IList;
                if (arr != null) foreach (object o in arr) { string s = ToInvariantString(o); if (PureQqRe.IsMatch(s) && !groups.Contains(s)) groups.Add(s); }
                _config.qce_export_groups = groups;
                _config.qce_groups_set = true;
            }
            if (body.ContainsKey("qce_include_friends") || body.ContainsKey("include_friends"))
                _config.qce_include_friends = GetBodyBool(body, body.ContainsKey("qce_include_friends") ? "qce_include_friends" : "include_friends", false);
            if (body.ContainsKey("friends"))
            {
                var friends = new List<string>();
                var farr = JGet(body, "friends") as IList;
                if (farr != null) foreach (object o in farr) { string s = ToInvariantString(o).Trim(); if (s.Length > 0 && !friends.Contains(s)) friends.Add(s); }
                _config.qce_export_friends = friends;
            }
            if (body.ContainsKey("new_group_days")) _config.qce_new_group_days = Math.Max(0, GetBodyInt(body, "new_group_days", 30));
            if (body.ContainsKey("auto_close")) _config.qce_auto_close = GetBodyBool(body, "auto_close", false);
            if (body.ContainsKey("auto_control")) _config.qce_auto_control = GetBodyBool(body, "auto_control", false);
            SaveConfig();
            var info = DetectQce(_config.qce_dir);
            var result = new Dictionary<string, object> { { "ok", true }, { "edition", info.Edition }, { "qce_version", info.QceVersion }, { "napcat_version", info.NapcatVersion }, { "accounts", info.Accounts } };
#if MACOS
            result["export_dir"] = _config.qce_export_dir;
            result["auto_control"] = QceAutoControlOn;
            result["include_friends"] = _config.qce_include_friends;
#endif
            return result;
        }

        // ---------- 一键更新：（必要时启动 QCE）→ 按群/好友分块导出新消息 → 即时同步 →（可选）关闭 ----------
        private static Dictionary<string, object> StartQceUpdate(bool closeQq, bool keepQq, List<string> groups, List<string> friends = null, string mode = "")
        {
            lock (_qceJobLock) { if (_qceJob.Running) return new Dictionary<string, object> { { "error", "已有一个更新任务在进行中" } }; }
            string qceDirectory = _config.qce_dir;
            var info = DetectQce(qceDirectory);
#if MACOS
            // This option only controls process management. A manually started QCE
            // can still export, so long as it is authenticated and QQ is online.
            keepQq = false;
#endif
            if (!info.Exists || info.Edition == "unknown") return new Dictionary<string, object> { { "error", "请先在「QCE 设置」里选择有效的 QCE 目录" } };
            string normMode = (mode ?? "").Trim().ToLowerInvariant();
            bool isBackfill = normMode == "backfill";
            bool semiAuto = normMode == "incremental" || isBackfill;

            bool hasExplicit = (groups != null && groups.Count > 0) || (friends != null && friends.Count > 0);
            var targetGroups = hasExplicit ? (groups ?? new List<string>()) : DefaultQceExportGroups();
            var targetFriends = hasExplicit ? (friends ?? new List<string>()) : (_config.qce_include_friends ? new List<string>(_config.qce_export_friends ?? new List<string>()) : new List<string>());

            var targets = new List<QceTarget>();
            foreach (string g in targetGroups)
                if (!string.IsNullOrEmpty(g)) targets.Add(new QceTarget { IsFriend = false, ConfigKey = g, StateKey = g, PeerUid = g, PeerUin = g, Name = g });
            foreach (string f in targetFriends)
                if (!string.IsNullOrEmpty(f)) targets.Add(new QceTarget { IsFriend = true, ConfigKey = f, StateKey = f, PeerUid = f, PeerUin = f, Name = f });

            if (targets.Count == 0)
                return new Dictionary<string, object> { { "error", _config.qce_include_friends ? "还没有要导出的群或好友：请在「QCE 设置」里勾选" : "还没有要导出的群：请在「QCE 设置」里勾选" } };

            bool apiUp = TryProbeQceAccount(1500, out _, out string liveSelfUin, out _);

            if (isBackfill)
            {
                var stateAll = LoadQceExportStateAll();
                targets = targets.Where(t =>
                {
                    if (!t.IsFriend)
                    {
                        Dictionary<string, object> st;
                        stateAll.Groups.TryGetValue(t.StateKey, out st);
                        return NeedsQceBackfill(st);
                    }
                    if (!apiUp) return true; // QCE not started yet: resolve logged-in account once ready
                    return NeedsQceBackfill(LookupFriendCheckpoint(stateAll, liveSelfUin, t.ConfigKey, t.PeerUid));
                }).ToList();
                if (targets.Count == 0)
                    return new Dictionary<string, object> { { "error", "没有需要补拉的缺失或断层会话" } };
            }

            if (!apiUp)
            {
#if MACOS
                if (!QceAutoControlOn && !semiAuto)
                    return new Dictionary<string, object> { { "error", "请先手动启动 QCE 并登录 QQ，再一键更新。" } };
#endif
                var procs = ScanQqProcesses();
                if (procs.Injected.Count == 0 && procs.Plain.Count > 0 && !closeQq && !keepQq)
                    return new Dictionary<string, object> { { "need_confirm", "close_qq" }, { "edition", info.Edition }, { "plain_qq", procs.Plain.Count } };
            }
            var job = new QceJob { Running = true, Phase = apiUp ? "exporting" : "starting", StartedAt = UnixNow(), Total = targets.Count, Message = apiUp ? "准备导出…" : "正在启动 QCE…" };
            lock (_qceJobLock)
            {
                if (_qceJob.Running) return new Dictionary<string, object> { { "error", "已有一个更新任务在进行中" } };
#if MACOS
                if (_config.qce_dir != qceDirectory)
                    return new Dictionary<string, object> { { "error", "QCE 目录已更改，请重新开始更新。" } };
#endif
                _qceJob = job;
            }
            var th = new Thread(() => RunQceUpdate(job, info, !apiUp, closeQq, keepQq, targets, isBackfill, semiAuto)) { IsBackground = true, Name = "QceUpdate" };
            th.Start();
            return new Dictionary<string, object> { { "ok", true }, { "groups", targets.Count }, { "starting", !apiUp } };
        }

        private static long UnixNow() { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; }

        private static void SetJob(QceJob job, string phase, string message)
        {
            lock (_qceJobLock) { if (phase != null) job.Phase = phase; if (message != null) job.Message = message; }
        }

        private static void RunQceUpdate(QceJob job, QceInfo info, bool needStart, bool closeQq, bool keepQq, List<QceTarget> targets, bool isBackfill, bool semiAuto)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                if (needStart)
                {
#if MACOS
                    if (job.Cancel) { SetJob(job, "cancelled", "已取消一键更新"); return; }
                    var r = StartQce(closeQq, keepQq, jobOwned: semiAuto);
#else
                    var r = StartQce(closeQq, keepQq);
#endif
                    if (r.ContainsKey("error")) throw new Exception((string)r["error"]);
                    job.StartedQce = r.ContainsKey("started");
#if MACOS
                    if (r.ContainsKey("need_confirm")) throw new Exception("普通 QQ 已启动，请重新更新并确认退出。");
                    job.ClosedQq = GetBodyBool(r, "closed_qq", false);
                    if (!job.StartedQce && !QceApiReady(1500) && ScanQqProcesses().Injected.Count == 0)
                        throw new Exception("QCE 未就绪，请先登录 QQ。");
#endif
                    SetJob(job, "starting", "等待 QCE 就绪（如弹出 QQ 登录界面请正常登录）…");
                    int readyAttempts = 90;
#if MACOS
                    if (_devMode && MacQcePort != 0 &&
                        int.TryParse(Environment.GetEnvironmentVariable("KOKOMI_QCE_TEST_READY_ATTEMPTS"), out int fixtureAttempts) &&
                        fixtureAttempts is > 0 and <= 5)
                        readyAttempts = fixtureAttempts;
#endif
                    bool ready = false;
                    for (int i = 0; i < readyAttempts && !job.Cancel; i++) { if (QceApiReady(1500)) { ready = true; break; } Thread.Sleep(2000); }
                    if (!ready) throw new Exception(job.Cancel ? "已取消" : "等待 " + (readyAttempts * 2) + " 秒 QCE 仍未就绪：请确认 QQ 已登录，或在 QCE 网页检查状态");
                }

                var qceGroups = new Dictionary<string, string>();
                if (targets.Any(t => !t.IsFriend))
                {
                    SetJob(job, "exporting", "正在读取群列表…");
                    try { foreach (var kv in FetchQceGroups()) qceGroups[kv.Key] = FirstNonEmpty(JStr(kv.Value, "groupName"), JStr(kv.Value, "name"), kv.Key); }
                    catch (Exception ex) { LogWarn("获取 QCE 群列表失败，按已知群名导出：" + ex.Message); }
                }
                var qceFriends = new List<QceFriendInfo>();
                if (targets.Any(t => t.IsFriend))
                {
                    SetJob(job, "exporting", "正在读取好友列表…");
                    try { qceFriends = FetchQceFriends(); }
                    catch (Exception ex) { LogWarn("获取 QCE 好友列表失败，按已知信息导出：" + ex.Message); }
                }

                TryProbeQceAccount(1500, out _, out string activeSelfUin, out _);
                var state = LoadQceExportStateAll();
                var latest = new Dictionary<long, long>();
                lock (_srcLock)
                {
                    ScanAllSourceStatsLocked(out _, out _, latest, null);
                }
                string outDir = (_config.qce_export_dir ?? "").Trim();
                if (string.IsNullOrEmpty(outDir)) outDir = DefaultQceExportsDir;

                BeginQceQqMapBatch();
                try
                {
                foreach (var target in targets)
                {
                    if (job.Cancel) break;
                    if (!target.IsFriend)
                    {
                        if (qceGroups.ContainsKey(target.ConfigKey)) target.Name = qceGroups[target.ConfigKey];
                        else lock (_srcLock) { long g; GroupInfo gi; if (long.TryParse(target.ConfigKey, out g) && _groups.TryGetValue(g, out gi) && gi.Name.Length > 0) target.Name = gi.Name; }
                    }
                    else
                    {
                        var matched = qceFriends.FirstOrDefault(fi =>
                            string.Equals(fi.Uin, target.ConfigKey, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(fi.Uid, target.ConfigKey, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(fi.Key, target.ConfigKey, StringComparison.OrdinalIgnoreCase));
                        string peerKey = target.ConfigKey;
                        if (matched != null)
                        {
                            target.PeerUid = matched.Uid;
                            target.PeerUin = matched.Uin;
                            target.Name = matched.Name;
                            peerKey = matched.Key;
                        }
                        target.StateKey = FriendStateKey(activeSelfUin, peerKey);
                        if (isBackfill && needStart)
                        {
                            var friendSt = LookupFriendCheckpoint(state, activeSelfUin, peerKey, target.ConfigKey, target.PeerUid);
                            if (!NeedsQceBackfill(friendSt))
                            {
                                lock (_qceJobLock) { job.Total = Math.Max(0, job.Total - 1); }
                                continue;
                            }
                        }
                    }

                    lock (_qceJobLock) { job.Current = target.DisplayName; job.Message = "正在导出「" + target.DisplayName + "」（" + (job.Done + job.Failed + 1) + "/" + job.Total + "）"; }
                    var result = new Dictionary<string, object> { { "code", target.ConfigKey }, { "name", target.DisplayName } };
                    if (!target.IsFriend && qceGroups.Count > 0 && !qceGroups.ContainsKey(target.ConfigKey))
                    {
                        result["status"] = "skipped"; result["error"] = "QQ 群列表里没有这个群（可能已退群）";
                        lock (_qceJobLock) { job.Failed++; job.Results.Add(result); }
                        continue;
                    }
                    if (target.IsFriend && qceFriends.Count > 0 && qceFriends.All(fi =>
                        !string.Equals(fi.Uin, target.ConfigKey, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(fi.Uid, target.ConfigKey, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(fi.Key, target.ConfigKey, StringComparison.OrdinalIgnoreCase)))
                    {
                        result["status"] = "skipped"; result["error"] = "好友列表里没有这个好友";
                        lock (_qceJobLock) { job.Failed++; job.Results.Add(result); }
                        continue;
                    }

                    try
                    {
                        ExportTargetReverseChunked(job, target, activeSelfUin, outDir, state, latest, isBackfill, result);
                    }
                    catch (Exception ex)
                    {
                        result["status"] = "failed"; result["error"] = ex.Message;
#if MACOS
                        LogWarn("QCE 会话导出失败：" + ex.GetType().Name);
#else
                        LogWarn("QCE 导出「" + target.DisplayName + "」失败：" + ex.Message);
#endif
                        lock (_qceJobLock) { job.Failed++; job.Results.Add(result); }
                    }
                    if (!job.Cancel && !_devMode) Thread.Sleep(300);
                }
                }
                finally
                {
                    EndQceQqMapBatch();
                }

                SetJob(job, "syncing", "正在把新导出的记录同步进来源档案…");
                if (job.Done > 0) Thread.Sleep(_devMode ? 200 : 1600);
                var sr = SyncQceExportDir(true);
                string syncText = ToInvariantString(JGet(sr, "files")) == "0" ? "" : "，同步 " + ToInvariantString(JGet(sr, "files")) + " 个文件";

                bool shouldAutoClose = _config.qce_auto_close || (semiAuto && job.StartedQce);
                if (shouldAutoClose && job.StartedQce && !job.Cancel)
                {
                    SetJob(job, "closing", "正在关闭 QCE…");
#if MACOS
                    var stopped = StopQce(job.ClosedQq, jobOwned: true);
                    if (stopped.TryGetValue("error", out object error)) syncText += "；自动关闭失败：" + error;
                    else if (job.ClosedQq && !GetBodyBool(stopped, "reopened", false)) syncText += "；请手动重新打开普通 QQ";
#else
                    StopQce(true);
#endif
                }
                string summary = string.Format("一键更新完成：{0} 个会话导出成功{1}，共 {2} 条新消息{3}（{4:F0} 秒）", job.Done, job.Failed > 0 ? "、" + job.Failed + " 个失败" : "", job.Messages, syncText, sw.Elapsed.TotalSeconds);
                if (job.Cancel) summary = "已取消一键更新（已完成 " + job.Done + " 个会话）";
#if MACOS
                if (job.Cancel && job.Failed > 0)
                    summary += "。部分任务未成功，请在 QCE 网页检查任务状态。";
#endif
                lock (_qceJobLock)
                {
#if MACOS
                    job.Phase = job.Cancel ? (job.Failed > 0 ? "error" : "cancelled") : "done";
#else
                    job.Phase = "done";
#endif
                    job.Message = summary;
                }
                lock (_stateLock) { _lastSyncNotice = summary; _dataVersion++; }
                LogInfo(summary);
            }
            catch (Exception ex)
            {
#if MACOS
                if (job.Cancel && needStart) SetJob(job, "cancelled", "已取消一键更新");
                else
#endif
                {
                    LogError("一键更新失败", ex);
                    lock (_qceJobLock) { job.Phase = "error"; job.Message = "一键更新失败：" + ex.Message; }
                }
            }
            finally
            {
#if MACOS
                if (needStart && job.StartedQce && (job.Cancel || job.Phase == "error"))
                {
                    try
                    {
                        var stopped = StopQce(job.ClosedQq, jobOwned: true);
                        string cleanupError = stopped.TryGetValue("error", out object error)
                            ? "启动的 QCE 未能清理：" + error
                            : job.ClosedQq && !GetBodyBool(stopped, "reopened", false)
                                ? "普通 QQ 未能自动重新打开，请手动重新打开。"
                                : "";
                        if (cleanupError.Length > 0)
                        {
                            lock (_qceJobLock)
                            {
                                job.Phase = "error";
                                job.Message += "；" + cleanupError;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        lock (_qceJobLock)
                        {
                            job.Phase = "error";
                            job.Message += "；启动的 QCE 未能清理：" + ex.GetType().Name;
                        }
                    }
                }
#endif
                lock (_qceJobLock) { job.Running = false; job.FinishedAt = UnixNow(); job.Current = ""; }
            }
        }

        private sealed class ChunkRunProgress
        {
            public long EarliestDone;
            public long LatestDone;
            public long LastExport;
            public long PendingGapStart;
            public long PendingGapEnd;
            public long PendingTailEnd;
            public long ActiveWindowStart;
            public long ContiguousBase;
            public bool GapPriorComplete;
            public bool GapClearedThisRun;
            public string SelfUin = "";
            public string ActiveMidRunError = "";
            public int TotalMsgs;
            public int SessionMsgs;
            public int ChunksSucceeded;
            public string LastFile = "";
            public bool HitNoMoreFloor;
            public bool HadFailure;
            public string LastStatus = "";
            public string FatalErr = "";
            public bool HasPendingGap { get { return PendingGapEnd > 0 && PendingGapEnd > PendingGapStart; } }
        }

        private static void SaveTargetCheckpoint(QceExportStateData state, QceTarget target, ChunkRunProgress cp, bool historyComplete, string lastError)
        {
            var map = target.IsFriend ? state.Friends : state.Groups;
            bool hasGap = cp.HasPendingGap;
            var entry = new Dictionary<string, object>
            {
                { "name", target.Name },
                { "earliest_done", cp.EarliestDone },
                { "latest_done", cp.LatestDone },
                { "last_end", cp.LatestDone },
                { "history_complete", !hasGap && historyComplete },
                { "last_error", lastError ?? "" },
                { "last_export", cp.LastExport },
                { "messages", cp.TotalMsgs },
                { "file", cp.LastFile ?? "" }
            };
            if (target.IsFriend && !string.IsNullOrEmpty(cp.SelfUin))
                entry["self_uin"] = cp.SelfUin;
            if (hasGap)
            {
                entry["pending_gap_start"] = cp.PendingGapStart;
                entry["pending_gap_end"] = cp.PendingGapEnd;
                entry["pending_tail_end"] = cp.PendingTailEnd;
                entry["gap_prior_complete"] = cp.GapPriorComplete;
            }
            map[target.StateKey] = entry;
            if (target.IsFriend && !string.IsNullOrEmpty(cp.SelfUin))
                state.LastSelfUin = cp.SelfUin;
            SaveQceExportState(state);
        }

        private static void ClearPendingGapAndPromoteTail(ChunkRunProgress cp)
        {
            if (!cp.HasPendingGap) return;
            long promoted = Math.Max(cp.LatestDone, cp.PendingTailEnd);
            if (promoted > cp.LatestDone) cp.LatestDone = promoted;
            cp.PendingGapStart = 0;
            cp.PendingGapEnd = 0;
            cp.PendingTailEnd = 0;
            cp.GapClearedThisRun = true;
        }

        private static void ExportTargetReverseChunked(QceJob job, QceTarget target, string activeSelfUin, string outDir, QceExportStateData state,
            Dictionary<long, long> archiveLatest, bool isBackfill, Dictionary<string, object> result)
        {
            Dictionary<string, object> st = null;
            if (target.IsFriend)
                st = LookupFriendCheckpoint(state, activeSelfUin, target.ConfigKey, target.PeerUin, target.PeerUid);
            else
                state.Groups.TryGetValue(target.StateKey, out st);

            long prevEarliest = GetStateLong(st, "earliest_done", 0);
            long prevLatest = GetStateLatestDone(st);
            bool prevComplete = GetStateBool(st, "history_complete", false);
            string prevError = JStr(st, "last_error");
            long prevGapStart = GetStateLong(st, "pending_gap_start", 0);
            long prevGapEnd = GetStateLong(st, "pending_gap_end", 0);
            long prevTailEnd = GetStateLong(st, "pending_tail_end", 0);
            bool hasPrevGap = prevGapEnd > 0 && prevGapEnd > prevGapStart;
            if (hasPrevGap && prevTailEnd < prevGapEnd) prevTailEnd = prevGapEnd;
            long now = UnixNow();

            var cp = new ChunkRunProgress
            {
                EarliestDone = prevEarliest,
                LatestDone = prevLatest,
                LastExport = GetStateLong(st, "last_export", 0),
                PendingGapStart = hasPrevGap ? prevGapStart : 0,
                PendingGapEnd = hasPrevGap ? prevGapEnd : 0,
                PendingTailEnd = hasPrevGap ? prevTailEnd : 0,
                GapPriorComplete = hasPrevGap ? GetStateBool(st, "gap_prior_complete", prevComplete) : prevComplete,
                SelfUin = activeSelfUin ?? "",
                ActiveMidRunError = prevComplete ? "" : prevError,
                TotalMsgs = GetStateInt(st, "messages", 0),
                LastFile = JStr(st, "file")
            };

            Func<long, string> formatRangeFrom = s => s > 0
                ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(s).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : "全部历史";

            bool willMarkComplete = false;
            if (isBackfill)
            {
                long anchor = Math.Max(prevLatest, cp.PendingTailEnd);
                if (anchor <= 0) anchor = now;
                long desiredFloor = _config.qce_new_group_days > 0 ? Math.Max(0, anchor - _config.qce_new_group_days * 86400L) : 0;
                result["range_from"] = formatRangeFrom(desiredFloor);
                if (prevLatest == 0)
                {
                    cp.ContiguousBase = 0;
                    cp.ActiveWindowStart = desiredFloor;
                    RunReverseChunkWindow(job, target, outDir, state, cp, desiredFloor, now);
                }
                else
                {
                    if (prevEarliest == 0 || prevEarliest > desiredFloor)
                    {
                        long oldEnd = prevEarliest == 0 ? prevLatest : prevEarliest;
                        cp.ContiguousBase = 0;
                        cp.ActiveWindowStart = desiredFloor;
                        RunReverseChunkWindow(job, target, outDir, state, cp, desiredFloor, oldEnd);
                    }
                    if (!cp.HadFailure && !job.Cancel && cp.HasPendingGap)
                    {
                        cp.ContiguousBase = cp.LatestDone;
                        cp.ActiveWindowStart = cp.PendingGapStart;
                        RunReverseChunkWindow(job, target, outDir, state, cp, cp.PendingGapStart, cp.PendingGapEnd);
                        if (!cp.HadFailure && !job.Cancel && cp.HasPendingGap)
                            ClearPendingGapAndPromoteTail(cp);
                    }
                    if (!cp.HadFailure && !job.Cancel && !cp.HasPendingGap && cp.LatestDone > 0 &&
                        (now - cp.LatestDone >= 600 || ((prevEarliest == 0 || prevEarliest <= desiredFloor) && !string.IsNullOrEmpty(prevError) && !cp.GapClearedThisRun)))
                    {
                        long tailStart = Math.Max(0, cp.LatestDone - 600);
                        cp.ContiguousBase = cp.LatestDone;
                        cp.ActiveWindowStart = tailStart;
                        RunReverseChunkWindow(job, target, outDir, state, cp, tailStart, now);
                    }
                }
                willMarkComplete = !cp.HadFailure && !job.Cancel && !cp.HasPendingGap &&
                    (cp.ChunksSucceeded > 0 || cp.HitNoMoreFloor || (cp.EarliestDone > 0 && cp.EarliestDone <= desiredFloor));
            }
            else
            {
                if (prevLatest > 0)
                {
                    if (cp.HasPendingGap)
                    {
                        result["range_from"] = formatRangeFrom(cp.PendingGapStart);
                        cp.ContiguousBase = cp.LatestDone;
                        cp.ActiveWindowStart = cp.PendingGapStart;
                        RunReverseChunkWindow(job, target, outDir, state, cp, cp.PendingGapStart, cp.PendingGapEnd);
                        if (!cp.HadFailure && !job.Cancel && cp.HasPendingGap)
                            ClearPendingGapAndPromoteTail(cp);
                    }
                    if (!cp.HadFailure && !job.Cancel && !cp.HasPendingGap)
                    {
                        long start = Math.Max(0, cp.LatestDone - 600);
                        if (!result.ContainsKey("range_from")) result["range_from"] = formatRangeFrom(start);
                        cp.ContiguousBase = cp.LatestDone;
                        cp.ActiveWindowStart = start;
                        if (now > start)
                            RunReverseChunkWindow(job, target, outDir, state, cp, start, now);
                    }
                    willMarkComplete = cp.GapPriorComplete && !cp.HadFailure && !job.Cancel && !cp.HasPendingGap;
                }
                else
                {
                    long start = 0;
                    long arch = 0, gcode;
                    if (!target.IsFriend && long.TryParse(target.ConfigKey, out gcode)) archiveLatest.TryGetValue(gcode, out arch);
                    if (arch > 0)
                    {
                        start = Math.Max(0, arch - 600);
                        willMarkComplete = _config.qce_new_group_days > 0 && start <= now - _config.qce_new_group_days * 86400L;
                    }
                    else
                    {
                        start = _config.qce_new_group_days > 0 ? Math.Max(0, now - _config.qce_new_group_days * 86400L) : 0;
                        willMarkComplete = true;
                    }
                    cp.ContiguousBase = 0;
                    cp.ActiveWindowStart = start;
                    result["range_from"] = formatRangeFrom(start);
                    RunReverseChunkWindow(job, target, outDir, state, cp, start, now);
                    if (cp.HitNoMoreFloor && !cp.HadFailure && !job.Cancel && !cp.HasPendingGap)
                        willMarkComplete = true;
                }
            }

            result["messages"] = cp.SessionMsgs;
            result["file"] = cp.LastFile;

            if (job.Cancel)
            {
                if (cp.ChunksSucceeded > 0 || cp.GapClearedThisRun)
                {
                    bool cancelComplete = !cp.HasPendingGap && cp.GapPriorComplete;
                    string cancelErr = cancelComplete ? "" : prevError;
                    SaveTargetCheckpoint(state, target, cp, cancelComplete, cancelErr);
                }
                result["status"] = cp.LastStatus.Length > 0 ? cp.LastStatus : "cancelled";
                lock (_qceJobLock) { job.Messages += cp.SessionMsgs; job.Results.Add(result); }
                return;
            }

            if (cp.HadFailure)
            {
                SaveTargetCheckpoint(state, target, cp, false, cp.FatalErr);
                result["status"] = "failed";
                result["error"] = cp.FatalErr;
                lock (_qceJobLock) { job.Failed++; job.Messages += cp.SessionMsgs; job.Results.Add(result); }
                return;
            }

            if (prevLatest == 0 && cp.ChunksSucceeded == 0 && cp.HitNoMoreFloor)
            {
                cp.LatestDone = now;
                if (cp.EarliestDone == 0) cp.EarliestDone = now;
                cp.LastExport = now;
                cp.TotalMsgs = 0;
                SaveTargetCheckpoint(state, target, cp, true, "");
                result["status"] = "completed";
                lock (_qceJobLock) { job.Done++; job.Results.Add(result); }
                return;
            }

            if (cp.ChunksSucceeded > 0 || cp.GapClearedThisRun ||
                (prevLatest > 0 && isBackfill && (cp.HitNoMoreFloor || willMarkComplete)))
            {
                string saveErr = willMarkComplete ? "" : prevError;
                SaveTargetCheckpoint(state, target, cp, willMarkComplete, saveErr);
                result["status"] = "completed";
                lock (_qceJobLock) { job.Done++; job.Messages += cp.SessionMsgs; job.Results.Add(result); }
                return;
            }

            if (cp.HitNoMoreFloor)
            {
                result["status"] = "skipped";
                result["error"] = prevLatest > 0 ? "该会话近期无新消息" : "该群近期无消息或建群时间较短（QCE 返回 no any more msg）";
                lock (_qceJobLock) job.Results.Add(result);
                return;
            }

            result["status"] = "completed";
            lock (_qceJobLock) { job.Done++; job.Results.Add(result); }
        }

        private static void RunReverseChunkWindow(QceJob job, QceTarget target, string outDir, QceExportStateData state,
            ChunkRunProgress cp, long rangeStart, long rangeEnd)
        {
            const long DaySec = 86400L;
            const long MaxChunkSec = 30L * DaySec;
            const long MinHistoryEpoch = 946684800L; // 2000-01-01
            long curEnd = rangeEnd;
            long maxSpan = MaxChunkSec;

            while (curEnd > rangeStart && !job.Cancel)
            {
                if (rangeStart == 0 && curEnd <= MinHistoryEpoch) { cp.HitNoMoreFloor = true; break; }
                long span = rangeStart > 0 ? Math.Min(maxSpan, curEnd - rangeStart) : maxSpan;
                long chunkStart = Math.Max(rangeStart, curEnd - span);

                int msgCount; string fileName, filePath, taskErr;
                string status = RunSingleQceExport(job, target, outDir, chunkStart, curEnd, out msgCount, out fileName, out filePath, out taskErr);
                if ((status == "failed" || status == "error") && !job.Cancel && IsQceRetryLimitError(taskErr))
                {
                    Thread.Sleep(_devMode ? 50 : 5000);
                    if (!job.Cancel)
                        status = RunSingleQceExport(job, target, outDir, chunkStart, curEnd, out msgCount, out fileName, out filePath, out taskErr);
                }

                cp.LastStatus = status;
                if (status == "completed" || status == "success")
                {
                    CommitChunkCompletion(outDir, state, target, cp, chunkStart, curEnd, msgCount, fileName, filePath);
                    curEnd = chunkStart;
                    continue;
                }
                if (status == "cancelled" && job.Cancel) break;

                if ((status == "failed" || status == "error") && (IsQceNoMoreMsgError(taskErr) || IsQceRetryLimitError(taskErr)))
                {
                    bool outerWasRetryLimit = IsQceRetryLimitError(taskErr);
                    string outerRetryErr = outerWasRetryLimit ? taskErr : "";
                    long lastFailedSpan = curEnd - chunkStart;
                    bool splitSucceeded = false;
                    foreach (long days in new long[] { 14, 7, 1 })
                    {
                        if (job.Cancel) break;
                        long subSpan = days * DaySec;
                        if (subSpan >= lastFailedSpan) continue;
                        if (IsQceRetryLimitError(taskErr))
                        {
                            Thread.Sleep(_devMode ? 50 : 3000);
                            if (job.Cancel) break;
                        }
                        long subStart = Math.Max(rangeStart, curEnd - subSpan);
                        status = RunSingleQceExport(job, target, outDir, subStart, curEnd, out msgCount, out fileName, out filePath, out taskErr);
                        if ((status == "failed" || status == "error") && !job.Cancel && IsQceRetryLimitError(taskErr))
                        {
                            Thread.Sleep(_devMode ? 50 : 5000);
                            if (!job.Cancel)
                                status = RunSingleQceExport(job, target, outDir, subStart, curEnd, out msgCount, out fileName, out filePath, out taskErr);
                        }
                        cp.LastStatus = status;
                        if (status == "completed" || status == "success")
                        {
                            CommitChunkCompletion(outDir, state, target, cp, subStart, curEnd, msgCount, fileName, filePath);
                            curEnd = subStart;
                            maxSpan = Math.Min(maxSpan, subSpan);
                            splitSucceeded = true;
                            break;
                        }
                        if (status == "cancelled" && job.Cancel) break;
                        if (!IsQceNoMoreMsgError(taskErr) && !IsQceRetryLimitError(taskErr))
                        {
                            cp.HadFailure = true;
                            cp.FatalErr = status == "timeout" ? "等待超过 60 分钟" : (taskErr.Length > 0 ? taskErr : "QCE 任务状态：" + status);
                            return;
                        }
                        lastFailedSpan = curEnd - subStart;
                    }
                    if (job.Cancel) break;
                    if (splitSucceeded) continue;
                    if (IsQceNoMoreMsgError(taskErr) && !outerWasRetryLimit) { cp.HitNoMoreFloor = true; break; }
                    cp.HadFailure = true;
                    string failMsg = status == "timeout" ? "等待超过 60 分钟" : (taskErr.Length > 0 ? taskErr : "QCE 任务状态：" + status);
                    if (outerWasRetryLimit && IsQceNoMoreMsgError(taskErr) && !string.IsNullOrEmpty(outerRetryErr))
                        failMsg = outerRetryErr;
                    cp.FatalErr = failMsg;
                    break;
                }

                cp.HadFailure = true;
                cp.FatalErr = status == "timeout" ? "等待超过 60 分钟" : (taskErr.Length > 0 ? taskErr : "QCE 任务状态：" + status);
                break;
            }
        }

        private static void CommitChunkCompletion(string outDir, QceExportStateData state, QceTarget target, ChunkRunProgress cp,
            long chunkStart, long chunkEnd, int msgCount, string fileName, string filePath)
        {
            string resolved = !string.IsNullOrEmpty(filePath) ? filePath : (!string.IsNullOrEmpty(fileName) && !string.IsNullOrEmpty(outDir) ? Path.Combine(outDir, fileName) : "");
            if (!string.IsNullOrEmpty(resolved)) SyncSingleQceFile(resolved, true);
            cp.ChunksSucceeded++;
            cp.SessionMsgs += msgCount;
            cp.TotalMsgs += msgCount;
            if (cp.ContiguousBase > 0)
            {
                if (chunkStart > cp.ContiguousBase)
                {
                    cp.PendingGapStart = cp.ActiveWindowStart;
                    cp.PendingGapEnd = chunkStart;
                    if (chunkEnd > cp.PendingTailEnd) cp.PendingTailEnd = chunkEnd;
                }
                else
                {
                    long promoted = Math.Max(chunkEnd, cp.PendingTailEnd);
                    if (promoted > cp.LatestDone) cp.LatestDone = promoted;
                    if (cp.HasPendingGap) cp.GapClearedThisRun = true;
                    cp.PendingGapStart = 0;
                    cp.PendingGapEnd = 0;
                    cp.PendingTailEnd = 0;
                    if (chunkStart > 0 && (cp.EarliestDone == 0 || chunkStart < cp.EarliestDone)) cp.EarliestDone = chunkStart;
                }
            }
            else
            {
                if (chunkStart > 0 && (cp.EarliestDone == 0 || chunkStart < cp.EarliestDone)) cp.EarliestDone = chunkStart;
                if (chunkEnd > cp.LatestDone && !cp.HasPendingGap) cp.LatestDone = chunkEnd;
            }
            cp.LastExport = UnixNow();
            if (!string.IsNullOrEmpty(fileName)) cp.LastFile = fileName;
            SaveTargetCheckpoint(state, target, cp, false, cp.ActiveMidRunError ?? "");
        }

        private static bool IsQceNoMoreMsgError(string err)
        {
            return !string.IsNullOrEmpty(err) &&
                (err.IndexOf("2004000", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 err.IndexOf("no any more msg", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static bool IsQceRetryLimitError(string err)
        {
            return !string.IsNullOrEmpty(err) &&
                (err.IndexOf("2004007", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 err.IndexOf("reach max retry time limit", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static string RunSingleQceExport(QceJob job, QceTarget target, string outDir, long start, long endTime,
            out int msgCount, out string fileName, out string filePath, out string taskErr)
        {
            msgCount = 0; fileName = ""; filePath = ""; taskErr = "";
            var filter = new Dictionary<string, object> { { "endTime", endTime }, { "includeRecalled", false } };
            if (start > 0) filter["startTime"] = start;
            var options = new Dictionary<string, object>
            {
                { "batchSize", 5000 }, { "includeResourceLinks", true },
                { "skipDownloadResourceTypes", new string[] { "image", "video", "audio", "file" } },
                { "includeSystemMessages", false }, { "filterPureImageMessages", false },
                { "prettyFormat", true }, { "exportAsZip", false },
                { "embedAvatarsAsBase64", false }, { "embedResourcesAsDataUri", false },
                { "preferGroupMemberName", true }, { "debugExport", false }
            };
            if (outDir.Length > 0) options["outputDir"] = outDir;
            var body = new Dictionary<string, object>
            {
                { "peer", new Dictionary<string, object> { { "chatType", target.IsFriend ? 1 : 2 }, { "peerUid", target.PeerUid }, { "peerUin", target.PeerUin }, { "guildId", "" } } },
                { "sessionName", target.Name }, { "format", "JSON" }, { "filter", filter }, { "options", options }
            };

            var cr = QceApiCall("POST", "/api/messages/export", body, 30000);
            if (!QceOk(cr)) throw new Exception("创建导出任务失败：" + QceErr(cr));
            string taskId = JStr(JGet(cr, "data") as IDictionary<string, object>, "taskId");
            if (taskId.Length == 0) throw new Exception("QCE 没有返回任务编号");
            lock (_qceJobLock) { job.CurrentTaskId = taskId; }

            string status = ""; var waitStart = DateTime.UtcNow; int pollErrors = 0;
            while (true)
            {
                Thread.Sleep(1500);
                if (job.Cancel)
                {
#if MACOS
                    var cancelled = QceApiCall("POST", "/api/tasks/" + Uri.EscapeDataString(taskId) + "/cancel", new Dictionary<string, object>(), 10000);
                    if (!QceOk(cancelled)) throw new IOException("QCE 未确认取消任务，请在 QCE 网页查看任务状态。");
#else
                    try { QceApiCall("POST", "/api/tasks/" + Uri.EscapeDataString(taskId) + "/cancel", new Dictionary<string, object>(), 10000); } catch { }
#endif
                    return "cancelled";
                }
                Dictionary<string, object> tr;
                try
                {
                    tr = QceApiCall("GET", "/api/tasks/" + Uri.EscapeDataString(taskId), null, 15000);
                    pollErrors = 0;
                }
                catch (Exception ex) when (ex is IOException || ex is WebException)
                {
                    pollErrors++;
                    if (pollErrors <= 4 && !job.Cancel)
                    {
                        Thread.Sleep(_devMode ? 200 : 2000);
                        continue;
                    }
                    try { QceApiCall("POST", "/api/tasks/" + Uri.EscapeDataString(taskId) + "/cancel", new Dictionary<string, object>(), 10000); } catch { }
                    throw;
                }

                var td = (JGet(tr, "data") as IDictionary<string, object>) ?? tr;
                status = JStr(td, "status");
                int.TryParse(ToInvariantString(JGet(td, "messageCount")), out msgCount);
                filePath = JStr(td, "filePath");
                fileName = FirstNonEmpty(JStr(td, "fileName"), Path.GetFileName(filePath));
                taskErr = FirstNonEmpty(JStr(td, "error"), JStr(td, "errorMessage"),
                    JStr(JGet(td, "error") as IDictionary<string, object>, "message"));
                string prog = ToInvariantString(JGet(td, "progress")), tmsg = FirstNonEmpty(JStr(td, "message"), JStr(td, "progressMessage"));
                SetJob(job, null, "正在导出「" + target.DisplayName + "」（" + (job.Done + job.Failed + 1) + "/" + job.Total + "）" + (prog.Length > 0 ? " " + prog + "%" : "") + (tmsg.Length > 0 ? " · " + tmsg : ""));
                if (status == "completed" || status == "success" || status == "failed" || status == "cancelled" || status == "error") break;
                if ((DateTime.UtcNow - waitStart).TotalMinutes > 60)
                {
                    try { QceApiCall("POST", "/api/tasks/" + Uri.EscapeDataString(taskId) + "/cancel", new Dictionary<string, object>(), 10000); } catch { }
                    taskErr = "等待超过 60 分钟";
                    return "timeout";
                }
            }
            return status;
        }

        private static Dictionary<string, object> CancelQceUpdate()
        {
            lock (_qceJobLock) { if (!_qceJob.Running) return new Dictionary<string, object> { { "ok", true }, { "msg", "没有进行中的任务" } }; _qceJob.Cancel = true; }
            return new Dictionary<string, object> { { "ok", true }, { "msg", "正在取消…" } };
        }
    }
}
