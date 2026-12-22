using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TiefseeFilterApp
{
    /// <summary>
    /// 手机访问：让同一个 Wi-Fi 里的手机用浏览器或官方 Android App v2.0 访问电脑上的图库。
    /// · 默认关；打开后另开一个端口（lan_port，默认 18800）监听局域网（--lan-loopback 仅监听 127.0.0.1 供隔离测试），原 18742 本机管理端口不变。
    /// · 仅接受 IPv4/IPv6 字面量 Host（阻断 DNS 重绑定），强制浏览器 Origin 匹配与非页面 Sec-Fetch-Site 检查，POST 必须为 application/json。
    /// · 配对校验、一次性密钥/6 位码轮换与 LanDevice 持久化在单一 _lanLock 临界区内原子完成，并发竞态严格只允许 1 次成功。
    /// · 所有本机管理/主机路由在 LAN 端口一律返回 403；所有 LAN 写操作在提交前于 _lanLock 下二次核验启用状态与设备凭据。
    /// </summary>
    internal static partial class Program
    {
        private static TcpListener _lanListener;
        private static CancellationTokenSource _lanAcceptCts;
        // Lock order: mutation gate -> subsystem locks -> _lanLock. Revocation only takes gate -> _lanLock -> config.
        private static readonly ReaderWriterLockSlim _lanMutationGate = new ReaderWriterLockSlim(LockRecursionPolicy.SupportsRecursion);
        private static readonly HashSet<string> LanMutationPaths = new HashSet<string>(StringComparer.Ordinal)
        {
            "/api/star", "/api/m/switch", "/api/tomato_mark", "/api/delete_images",
            "/api/trash/restore", "/api/trash/purge", "/api/ph_switch", "/api/ph_exception"
        };
        private static readonly object _lanLock = new object();
        private static string _lanError = "";
        private static string _lanCode = "", _lanKey = "";
        private static DateTime _lanCodeUntil = DateTime.MinValue;
        private static DateTime _lanCodeInvalidatedAt = DateTime.MinValue;
        private static int _lanFails, _lanPairSeq;
        private static string _lanLastPairName = "";
        private static bool _lanLoopbackForTest;   // --lan-loopback：手机访问端口只监听 127.0.0.1（测试用）
        private static int _lanPortOverride = -1;  // --lan-port=N（0 = 随机端口，仅供测试）
        private static int _lanBoundPort = 0;
        private const int LanCodeMinutes = 10, LanMaxDevices = 20;
        private const string LanCookieName = "kk_lan";
        private const string MobileResourceName = "TiefseeFilterApp.web.mobile.html";
        private const string LanSecurityHeaders = "Cache-Control: no-store\r\nX-Frame-Options: DENY\r\nContent-Security-Policy: frame-ancestors 'none'\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n";
        private static byte[] _embeddedMobileHtml;

        private static readonly Regex LanHostRe = new Regex(@"^(?:(\d{1,3}(?:\.\d{1,3}){3})|\[([0-9a-f:.]+)\]):(\d{1,5})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly HashSet<string> LanGetPaths = new HashSet<string>(StringComparer.Ordinal)
        {
            "/api/m/info", "/api/facets", "/api/thumb", "/api/img", "/api/prompt_detail", "/api/image_sources", "/api/img_dims", "/api/scan_status", "/api/star_scopes", "/favicon.ico"
        };
        // 手机上也能：查询、打星标、切换图库、解混淆 /「不是混淆图」、删除（进回收站）/ 还原 / 彻底删除、过滤总开关 /「不是占位图」
        private static readonly HashSet<string> LanPostPaths = new HashSet<string>(StringComparer.Ordinal)
        {
            "/api/query", "/api/star", "/api/m/switch", "/api/tomato_flags", "/api/tomato_mark", "/api/delete_images", "/api/trash/restore", "/api/trash/purge", "/api/ph_switch", "/api/ph_exception"
        };

        /// <summary>这台电脑的固定编号（换了 IP 也不变；App 靠它找回电脑）。第一次用到时生成并存进配置。</summary>
        private static string LanPcId
        {
            get
            {
                lock (_lanLock)
                {
                    if (string.IsNullOrEmpty(_config.lan_pc_id))
                    {
                        _config.lan_pc_id = Guid.NewGuid().ToString("N");
                        SaveConfig();
                    }
                    return _config.lan_pc_id;
                }
            }
        }

        private static int ConfiguredLanPort
        {
            get
            {
                if (_lanPortOverride >= 0) return _lanPortOverride;
                int p = _config.lan_port;
                return p >= 1024 && p <= 65535 && p != Port ? p : 18800;
            }
        }

        private static int LanPort
        {
            get
            {
                int bound = _lanBoundPort;
                if (bound > 0) return bound;
                int cfg = ConfiguredLanPort;
                return cfg > 0 ? cfg : 18800;
            }
        }

        private static void StartLanAccessIfEnabled()
        {
            if (_config.lan_enabled) StartLanListener();
        }

        private static bool StartLanListener()
        {
            lock (_lanLock)
            {
                if (_lanListener != null) return true;
                int requestedPort = ConfiguredLanPort;
                TcpListener l = null;
                try
                {
                    l = new TcpListener(_lanLoopbackForTest ? IPAddress.Loopback : IPAddress.Any, requestedPort);
                    l.Start();
                    int actualPort = ((IPEndPoint)l.LocalEndpoint).Port;
                    NativeMethods.DisableHandleInheritance(l.Server);
                    var cts = new CancellationTokenSource();
                    _lanListener = l;
                    _lanAcceptCts = cts;
                    _lanBoundPort = actualPort;
                    _lanError = "";
                    var t = new Thread(delegate () { LanAcceptLoop(l, cts.Token); }) { IsBackground = true, Name = "LanAccept" };
                    t.Start();
                    LogInfo("手机访问：开始监听端口 " + actualPort);
                    return true;
                }
                catch (Exception ex)
                {
                    try { if (l != null) l.Stop(); } catch { }
                    var se = ex as SocketException;
                    _lanError = se != null && se.SocketErrorCode == SocketError.AddressAlreadyInUse ? "端口 " + requestedPort + " 被别的程序占用了" : ex.Message;
                    LogWarn("手机访问：监听端口 " + requestedPort + " 失败：" + ex.Message);
                    return false;
                }
            }
        }

        private static void StopLanListener()
        {
            TcpListener toStop = null;
            CancellationTokenSource ctsToCancel = null;
            lock (_lanLock)
            {
                _lanCode = ""; _lanKey = ""; _lanCodeUntil = DateTime.MinValue;
                _lanIpFails.Clear();
                _lanIpLock.Clear();
                _lanBoundPort = 0;
                toStop = _lanListener;
                ctsToCancel = _lanAcceptCts;
                _lanListener = null;
                _lanAcceptCts = null;
            }
            if (ctsToCancel != null)
            {
                try { ctsToCancel.Cancel(); } catch { }
                try { ctsToCancel.Dispose(); } catch { }
            }
            if (toStop != null)
            {
                try { toStop.Stop(); } catch { }
                LogInfo("手机访问：已关闭");
            }
            LanClearUnconsumedPairAsk();
        }

        private static void LanAcceptLoop(TcpListener l, CancellationToken ct)
        {
            while (_running && !ct.IsCancellationRequested)
            {
                TcpClient c;
                try
                {
#if MACOS
                    c = l.AcceptTcpClientAsync(ct).GetAwaiter().GetResult();
#else
                    c = l.AcceptTcpClient();
#endif
                }
                catch
                {
                    bool stopped; lock (_lanLock) { stopped = _lanListener != l; }
                    if (!_running || stopped || ct.IsCancellationRequested) break;
                    Thread.Sleep(200); continue;
                }
                NativeMethods.DisableHandleInheritance(c.Client);
                ThreadPool.QueueUserWorkItem(delegate { HandleClient(c, true); });
            }
        }

        private static bool IsValidLanHostHeader(string host, int expectedPort)
        {
            if (string.IsNullOrEmpty(host)) return false;
            var m = LanHostRe.Match(host);
            if (!m.Success) return false;
            int hostPort;
            if (!int.TryParse(m.Groups[3].Value, out hostPort) || hostPort != expectedPort) return false;
            IPAddress addr;
            if (m.Groups[1].Success)
            {
                if (!IPAddress.TryParse(m.Groups[1].Value, out addr) || addr.AddressFamily != AddressFamily.InterNetwork)
                    return false;
                return string.Equals(addr.ToString(), m.Groups[1].Value, StringComparison.Ordinal);
            }
            if (m.Groups[2].Success)
            {
                if (!IPAddress.TryParse(m.Groups[2].Value, out addr) || addr.AddressFamily != AddressFamily.InterNetworkV6)
                    return false;
                return true;
            }
            return false;
        }

        // === 请求检查（手机访问端口上的每个请求都走这里，代替 CheckRequestAllowed） ===
        private static string CheckLanRequest(string method, string path, Dictionary<string, string> headers, out bool authed, out string deviceId)
        {
            authed = false;
            deviceId = "";
            if (method != "GET" && method != "POST") return "Forbidden: method not allowed";
            string host = GetHeader(headers, "Host").ToLowerInvariant();
            if (!IsValidLanHostHeader(host, LanPort)) return "Forbidden: please open by IP address";
            string origin = GetHeader(headers, "Origin").ToLowerInvariant();
            if (origin.Length > 0 && origin != "http://" + host) return "Forbidden: cross-origin request";
            bool page = method == "GET" && (path == "/" || path == "/m" || path == "/pair");
            if (!page && GetHeader(headers, "Sec-Fetch-Site").Equals("cross-site", StringComparison.OrdinalIgnoreCase)) return "Forbidden: cross-site request";
            if (method == "POST")
            {
                string ct = GetHeader(headers, "Content-Type");
                int semi = ct.IndexOf(';');
                if (semi >= 0) ct = ct.Substring(0, semi);
                if (!ct.Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase)) return "Forbidden: JSON body required";
            }
            authed = LanAuthOk(GetHeader(headers, "Cookie"), out deviceId);
            return null;
        }

        private static void RouteLanRequest(NetworkStream ns, string method, string path, string query, string bodyStr, Dictionary<string, string> headers, bool authed)
        {
            if (method == "GET" && path == "/pair")
            {
                string k = LanQueryStr(query, "k");
                if (k.Length > 0)
                {
                    string token = LanRedeemKeyAtomic(k, GetHeader(headers, "User-Agent"), GetHeader(headers, "X-Kokomi-Remote-Ip"));
                    if (token != null)
                    {
                        SendBytes(ns, 302, "text/plain; charset=utf-8", new byte[0], "Location: /\r\n" + LanSetCookie(token) + LanSecurityHeaders, false);
                        return;
                    }
                }
                if (authed)
                {
                    SendBytes(ns, 302, "text/plain; charset=utf-8", new byte[0], "Location: /\r\n" + LanSecurityHeaders, false);
                    return;
                }
                SendBytes(ns, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(LanPairPage(k.Length > 0)), LanSecurityHeaders, false);
                return;
            }
            // 手机 App 在同一个 Wi-Fi 里找电脑：不用配对就能问，只回答「我是扣扣米原图检索器」和电脑名；带 nonce+dev 时返回 HMAC-SHA256 proof
            if (method == "GET" && path == "/api/lan/hello")
            {
                var hello = new Dictionary<string, object> { { "app", "kokomi" }, { "name", Environment.MachineName }, { "version", AppVersionText }, { "pc_id", LanPcId } };
                string nonce = LanQueryStr(query, "nonce"), devKey = LanQueryStr(query, "dev");
                if (nonce.Length >= 16 && nonce.Length <= 128 && devKey.Length == 64)
                {
                    string hitHash = null;
                    lock (_lanLock)
                    {
                        if (_config.lan_devices != null)
                            foreach (var d in _config.lan_devices)
                                if (d != null && !string.IsNullOrEmpty(d.hash) && FixedTimeEquals(Sha256Hex("id:" + d.hash), devKey))
                                {
                                    hitHash = d.hash;
                                    break;
                                }
                    }
                    if (!string.IsNullOrEmpty(hitHash)) hello["proof"] = HmacSha256Hex(hitHash, "kokomi-hello:" + nonce);
                }
                SendBytes(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(NewJson().Serialize(hello)), LanSecurityHeaders, true);
                return;
            }
            // 手机 App 在「连接电脑」里点了这台电脑：把电脑窗口唤到前台显示 6 位配对码。不用配对就能问，回答里绝不带配对码
            if (method == "POST" && path == "/api/lan/pair_ask")
            {
                Dictionary<string, object> askBody;
                if (!TryParseJsonBody(bodyStr, out askBody)) { SendStatus(ns, 400, "请求体不是有效的 JSON 对象"); return; }
                var ask = LanPairAsk(GetHeader(headers, "User-Agent"), GetHeader(headers, "X-Kokomi-Remote-Ip"));
                SendBytes(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(NewJson().Serialize(ask)), LanSecurityHeaders, !IsErrorJsonPayload(ask));
                return;
            }
            if (method == "POST" && path == "/api/lan/pair")
            {
                Dictionary<string, object> pb;
                if (!TryParseJsonBody(bodyStr, out pb)) { SendStatus(ns, 400, "请求体不是有效的 JSON 对象"); return; }
                string err;
                string token = LanRedeemCodeAtomic(GetBodyStr(pb, "code", ""), GetHeader(headers, "User-Agent"), GetHeader(headers, "X-Kokomi-Remote-Ip"), out err);
                if (token == null)
                {
                    SendBytes(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(NewJson().Serialize(new Dictionary<string, object> { { "error", err } })), LanSecurityHeaders, false);
                    return;
                }
                // 手机 App 自己保存凭据（want_token=true），浏览器配对只给 HttpOnly Cookie
                var okBody = new Dictionary<string, object> { { "ok", true }, { "name", Environment.MachineName }, { "pc_id", LanPcId } };
                if (GetBodyBool(pb, "want_token", false)) okBody["token"] = token;
                SendBytes(ns, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(NewJson().Serialize(okBody)), LanSetCookie(token) + LanSecurityHeaders, true);
                return;
            }
            if (method == "GET" && path == "/favicon.ico")
            {
                RouteRequest(ns, method, path, query, bodyStr);
                return;
            }

            // 严格路由白名单：本机管理 / 主机接口在 LAN 端口无论是否已认证一律 403
            bool isAllowedPage = method == "GET" && (path == "/" || path == "/m");
            bool isAllowedApi = (method == "GET" && LanGetPaths.Contains(path)) || (method == "POST" && LanPostPaths.Contains(path));
            if (!isAllowedPage && !isAllowedApi)
            {
                SendBytes(ns, 403, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(NewJson().Serialize(new Dictionary<string, object> { { "error", "手机上不能用这个功能，请在电脑上操作。" } })), LanSecurityHeaders, false);
                return;
            }

            if (!authed)
            {
                if (isAllowedPage)
                {
                    SendBytes(ns, 302, "text/plain; charset=utf-8", new byte[0], "Location: /pair\r\n" + LanSecurityHeaders, false);
                    return;
                }
                SendBytes(ns, 401, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(NewJson().Serialize(new Dictionary<string, object> { { "error", "这台手机还没有和电脑配对，或者配对已经被删除了：请在电脑上打开「手机访问」重新配对。" }, { "need_pair", true } })), LanSecurityHeaders, false);
                return;
            }

            if (isAllowedPage)
            {
                SendBytes(ns, 200, "text/html; charset=utf-8", GetMobileHtmlBytes(), LanSecurityHeaders, false);
                return;
            }
            RouteRequest(ns, method, path, query, bodyStr);
        }

        private static string LanSetCookie(string token)
        {
            return "Set-Cookie: " + LanCookieName + "=" + token + "; Path=/; Max-Age=31536000; HttpOnly; SameSite=Lax\r\n";
        }

        private static string LanQueryStr(string query, string key)
        {
            if (string.IsNullOrEmpty(query)) return "";
            foreach (string part in query.Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && part.Substring(0, eq) == key) { try { return Uri.UnescapeDataString(part.Substring(eq + 1)); } catch { return ""; } }
            }
            return "";
        }

        // === 配对与认证（所有设备列表读写与一次性凭据消费均受 _lanLock 串行保护） ===
        private static string ExtractLanCookieToken(string cookieHeader)
        {
            foreach (string part in (cookieHeader ?? "").Split(';'))
            {
                string p = part.Trim();
                if (p.StartsWith(LanCookieName + "=", StringComparison.Ordinal))
                    return p.Substring(LanCookieName.Length + 1);
            }
            return "";
        }

        private static bool LanAuthOkLocked(string cookieHeader, out string deviceId, out bool needSave)
        {
            deviceId = "";
            needSave = false;
            if (!_config.lan_enabled || _lanListener == null) return false;
            string tok = ExtractLanCookieToken(cookieHeader);
            if (tok.Length < 20) return false;
            string h = Sha256Hex(tok);
            LanDevice hit = null;
            if (_config.lan_devices != null)
            {
                foreach (var d in _config.lan_devices)
                    if (d != null && !string.IsNullOrEmpty(d.hash) && FixedTimeEquals(d.hash, h)) { hit = d; break; }
            }
            if (hit == null) return false;
            deviceId = hit.id ?? "";
            long now = NowUnixMs();
            if (now - hit.last > 600000) { hit.last = now; needSave = true; }
            return true;
        }

        private static bool LanAuthOk(string cookieHeader, out string deviceId)
        {
            bool ok, save;
            lock (_lanLock) { ok = LanAuthOkLocked(cookieHeader, out deviceId, out save); }
            if (save) ThreadPool.QueueUserWorkItem(delegate { try { SaveConfig(); } catch { } });
            return ok;
        }

        /// <summary>所有已认证 LAN 写操作在提交前调用：在 _lanLock 下二次核验 lan_enabled 与当前设备凭据，阻断撤权/关闭期间的在途写操作。</summary>
        private static bool CheckLanMutationAuthorizedBeforeCommit(out string error, bool runTestHook = true)
        {
            error = null;
            if (!_activeRequestIsLan) return true;
            bool ok;
            lock (_lanLock)
            {
                string curDevId; bool dummySave;
                ok = LanAuthOkLocked(_activeLanCookie, out curDevId, out dummySave)
                    && !string.IsNullOrEmpty(curDevId)
                    && string.Equals(curDevId, _activeLanDeviceId, StringComparison.Ordinal);
            }
            if (!ok)
            {
                _activeHttpStatusOverride = 401;
                error = "这台手机的配对已被撤销或「手机访问」已关闭，操作已中止。";
                return false;
            }
            return true;
        }

        private static Dictionary<string, object> LanRevokedError(string error)
        {
            _activeHttpStatusOverride = 401;
            return new Dictionary<string, object>
            {
                { "error", string.IsNullOrEmpty(error) ? "这台手机的配对已被撤销或「手机访问」已关闭，操作已中止。" : error },
                { "need_pair", true },
                { "revoked", true }
            };
        }

        // 输错次数按来源地址算：同一个地址输错 5 次锁 1 分钟；同一个配对码一共输错 30 次就作废
        private static readonly Dictionary<string, int> _lanIpFails = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<string, DateTime> _lanIpLock = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        // 调用时持有 _lanLock；返回 true = 这次输错以后被锁了
        private static bool LanNoteFailLocked(string ip)
        {
            ip = ip ?? "";
            if (++_lanFails >= 30)
            {
                _lanCodeUntil = DateTime.UtcNow;
                _lanCodeInvalidatedAt = DateTime.UtcNow;
            }
            int n; _lanIpFails.TryGetValue(ip, out n); n++;
            if (n >= 5) { _lanIpFails.Remove(ip); _lanIpLock[ip] = DateTime.UtcNow.AddMinutes(1); return true; }
            _lanIpFails[ip] = n;
            if (_lanIpFails.Count > 500) _lanIpFails.Clear();
            return false;
        }

        private static bool LanIpLockedLocked(string ip)
        {
            DateTime until;
            if (_lanIpLock.TryGetValue(ip ?? "", out until))
            {
                if (DateTime.UtcNow < until) return true;
                _lanIpLock.Remove(ip ?? "");
            }
            return false;
        }

        /// <summary>原子消费一次性二维码密钥（校验 + 轮换 + 签发持久化全在同一 _lanLock 内）。</summary>
        private static string LanRedeemKeyAtomic(string k, string ua, string ip)
        {
            string devName = null;
            string token = null;
            lock (_lanLock)
            {
                if (!_config.lan_enabled || _lanListener == null) return null;
                if (_lanKey.Length == 0 || DateTime.UtcNow > _lanCodeUntil || LanIpLockedLocked(ip)) return null;
                if (!FixedTimeEquals(k, _lanKey)) { LanNoteFailLocked(ip); return null; }
                _lanIpFails.Remove(ip ?? "");
                token = LanIssueDeviceLocked(ua, out devName);
            }
            LanMarkPairAskPaired();
            LogInfo("手机访问：新配对了一台设备（" + devName + "）");
            return token;
        }

        /// <summary>原子消费 6 位配对码（校验 + 轮换 + 签发持久化全在同一 _lanLock 内）。</summary>
        private static string LanRedeemCodeAtomic(string code, string ua, string ip, out string err)
        {
            err = null;
            code = new string((code ?? "").Where(char.IsDigit).ToArray());
            string devName = null;
            string token = null;
            lock (_lanLock)
            {
                if (!_config.lan_enabled || _lanListener == null) { err = "电脑上的「手机访问」已经关了"; return null; }
                if (LanIpLockedLocked(ip)) { err = "输错太多次了，请 1 分钟后再试"; return null; }
                if (_lanCode.Length == 0 || DateTime.UtcNow > _lanCodeUntil)
                {
                    err = _lanFails >= 30 ? "这个配对码输错太多次，已经作废：请在电脑上「手机访问」里换一个配对码" : "配对码已经过期：请在电脑上打开「手机访问」，用新的配对码";
                    return null;
                }
                if (!FixedTimeEquals(code, _lanCode))
                {
                    err = LanNoteFailLocked(ip) ? "配对码不对，已经输错 5 次，请 1 分钟后再试" : "配对码不对";
                    return null;
                }
                _lanIpFails.Remove(ip ?? "");
                token = LanIssueDeviceLocked(ua, out devName);
            }
            LanMarkPairAskPaired();
            LogInfo("手机访问：新配对了一台设备（" + devName + "）");
            return token;
        }

        /// <summary>调用时必须持有 _lanLock：立即轮换一次性码/密钥并持久化新设备。</summary>
        private static string LanIssueDeviceLocked(string ua, out string devName)
        {
            bool active = _lanCode.Length > 0 && DateTime.UtcNow < _lanCodeUntil;
            if (active) NewLanPairingLocked(_lanCodeUntil);
            else { _lanCode = ""; _lanKey = ""; }

            string token = RandomToken(32);
            long now = NowUnixMs();
            devName = DeviceNameFromUa(ua);
            var dev = new LanDevice { id = RandomToken(6), hash = Sha256Hex(token), name = devName, created = now, last = now };
            var list = new List<LanDevice>(_config.lan_devices ?? new List<LanDevice>());
            list.Add(dev);
            while (list.Count > LanMaxDevices) list.Remove(list.OrderBy(d => d.last).First());
            _config.lan_devices = list;
            _lanPairSeq++;
            _lanLastPairName = dev.name;
            SaveConfig();
            return token;
        }

        private static void NewLanPairingLocked(DateTime until)
        {
            var b = new byte[4];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            _lanCode = (BitConverter.ToUInt32(b, 0) % 1000000).ToString("D6");
            _lanKey = RandomToken(18);
            _lanCodeUntil = until;
            _lanFails = 0;
        }

        private static string DeviceNameFromUa(string ua)
        {
            ua = ua ?? "";
            if (ua.StartsWith("KokomiViewer/", StringComparison.Ordinal))
            {
                var am = Regex.Match(ua, @"\(Android [\d.]+; ([^)]+)\)");
                return "扣扣米 App" + (am.Success ? " · " + am.Groups[1].Value.Trim() : "");
            }
            string os = "";
            var m = Regex.Match(ua, @"Android [\d.]+;\s*([^;)]+?)(\s+Build/|\))");
            if (m.Success) os = m.Groups[1].Value.Trim();
            if (os.Length == 0 || os == "K") os = ua.IndexOf("Android", StringComparison.Ordinal) >= 0 ? "安卓手机" : ua.IndexOf("iPhone", StringComparison.Ordinal) >= 0 ? "iPhone" : ua.IndexOf("iPad", StringComparison.Ordinal) >= 0 ? "iPad" : "手机";
            string browser = ua.Contains("MiuiBrowser") || ua.Contains("XiaoMi/MiuiBrowser") ? "小米浏览器" : ua.Contains("EdgA/") || ua.Contains("Edg/") ? "Edge" : ua.Contains("MQQBrowser") ? "QQ浏览器" : ua.Contains("UCBrowser") ? "UC浏览器" : ua.Contains("HuaweiBrowser") ? "华为浏览器" : ua.Contains("Firefox/") ? "Firefox" : ua.Contains("CriOS/") || ua.Contains("Chrome/") ? "Chrome" : ua.Contains("Safari/") ? "Safari" : "浏览器";
            string name = os + " · " + browser;
            return name.Length > 60 ? name.Substring(0, 60) : name;
        }

        private static string RandomToken(int bytes)
        {
            var b = new byte[bytes];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static string HmacSha256Hex(string key, string data)
        {
            using (var h = new HMACSHA256(Encoding.UTF8.GetBytes(key)))
            {
                var sb = new StringBuilder(64);
                foreach (byte x in h.ComputeHash(Encoding.UTF8.GetBytes(data))) sb.Append(x.ToString("x2"));
                return sb.ToString();
            }
        }

        private static string Sha256Hex(string s)
        {
            using (var sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(s));
                var sb = new StringBuilder(64);
                foreach (byte x in h) sb.Append(x.ToString("x2"));
                return sb.ToString();
            }
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        /// <summary>本机在局域网里的 IPv4 地址：有网关的（正在用的 Wi-Fi / 网线）排前，虚拟网卡排后；macOS 排除 utun/awdl/llw/bridge/ap 等接口。</summary>
        private static List<string> GetLanIPv4s()
        {
            if (_lanLoopbackForTest) return new List<string> { "127.0.0.1" };
            var list = new List<KeyValuePair<int, string>>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    string ifName = (ni.Name ?? "").ToLowerInvariant();
                    if (ifName.StartsWith("utun", StringComparison.Ordinal)
                        || ifName.StartsWith("awdl", StringComparison.Ordinal)
                        || ifName.StartsWith("llw", StringComparison.Ordinal)
                        || ifName.StartsWith("bridge", StringComparison.Ordinal)
                        || ifName.StartsWith("ap", StringComparison.Ordinal)
                        || ifName.StartsWith("anpi", StringComparison.Ordinal)
                        || ifName.StartsWith("gif", StringComparison.Ordinal)
                        || ifName.StartsWith("stf", StringComparison.Ordinal)
                        || ifName.StartsWith("feth", StringComparison.Ordinal))
                        continue;
                    IPInterfaceProperties props;
                    try { props = ni.GetIPProperties(); } catch { continue; }
                    bool gw = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                    string desc = (ni.Name + " " + ni.Description).ToLowerInvariant();
                    bool virt = desc.Contains("vmware") || desc.Contains("virtualbox") || desc.Contains("hyper-v") || desc.Contains("vethernet") || desc.Contains("wsl") || desc.Contains("docker") || desc.Contains("virtual") || desc.Contains("tap-") || desc.Contains("vpn") || desc.Contains("zerotier") || desc.Contains("tailscale");
                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("169.254.") || ip.StartsWith("127.")) continue;
                        bool priv = ip.StartsWith("192.168.") || ip.StartsWith("10.") || Regex.IsMatch(ip, @"^172\.(1[6-9]|2\d|3[01])\.");
                        int rank = (gw ? 0 : 4) + (virt ? 2 : 0) + (priv ? 0 : 1);
                        list.Add(new KeyValuePair<int, string>(rank, ip));
                    }
                }
            }
            catch (Exception ex) { LogWarn("读取本机 IP 地址失败：" + ex.Message); }
            return list.OrderBy(kv => kv.Key).Select(kv => kv.Value).Distinct().ToList();
        }

        // === 电脑网页用的管理接口（只在本机端口上能用） ===
        private static Dictionary<string, object> GetLanStatus()
        {
            bool listening, enabled; string code, key, err; int left, seq, port; string lastName;
            var devices = new List<object>();
            lock (_lanLock)
            {
                enabled = _config.lan_enabled;
                listening = _lanListener != null; err = _lanError;
                bool active = listening && _lanCode.Length > 0 && DateTime.UtcNow < _lanCodeUntil;
                code = active ? _lanCode : ""; key = active ? _lanKey : "";
                left = active ? (int)Math.Ceiling((_lanCodeUntil - DateTime.UtcNow).TotalSeconds) : 0;
                seq = _lanPairSeq; lastName = _lanLastPairName;
                port = LanPort;
                if (_config.lan_devices != null)
                    foreach (var d in _config.lan_devices.OrderByDescending(x => x.last))
                        devices.Add(new Dictionary<string, object> { { "id", d.id }, { "name", d.name }, { "created", d.created }, { "last", d.last } });
            }
            var ips = listening ? GetLanIPv4s() : new List<string>();
            return new Dictionary<string, object>
            {
                { "enabled", enabled }, { "listening", listening }, { "error", err ?? "" }, { "port", port },
                { "urls", ips.Select(ip => "http://" + ip + ":" + port + "/").ToList() },
                { "pair_urls", key.Length > 0 ? ips.Select(ip => "http://" + ip + ":" + port + "/pair?k=" + key).ToList() : new List<string>() },
                { "code", code }, { "code_left", left }, { "pair_seq", seq }, { "last_pair_name", lastName }, { "ask", LanAskInfo() },
                { "devices", devices }
            };
        }

        private static Dictionary<string, object> SetLanEnabled(bool on)
        {
            _lanMutationGate.EnterWriteLock();
            try
            {
                lock (_lanLock)
                {
                    _config.lan_enabled = on;
                    SaveConfig();
                }
            }
            finally { _lanMutationGate.ExitWriteLock(); }
            if (on)
            {
                if (StartLanListener())
                    lock (_lanLock) NewLanPairingLocked(DateTime.UtcNow.AddMinutes(LanCodeMinutes));
            }
            else
            {
                StopLanListener();
            }
            return GetLanStatus();
        }

        private static Dictionary<string, object> NewLanPairing()
        {
            lock (_lanLock)
            {
                if (_lanListener != null)
                {
                    _lanCodeInvalidatedAt = DateTime.MinValue;
                    _lanIpFails.Clear();
                    _lanIpLock.Clear();
                    NewLanPairingLocked(DateTime.UtcNow.AddMinutes(LanCodeMinutes));
                }
            }
            return GetLanStatus();
        }

        private static Dictionary<string, object> RemoveLanDevice(string id, bool all)
        {
            string removed = "";
            _lanMutationGate.EnterWriteLock();
            try
            {
                lock (_lanLock)
                {
                    var list = new List<LanDevice>(_config.lan_devices ?? new List<LanDevice>());
                    int before = list.Count;
                    if (all) list.Clear(); else list.RemoveAll(d => d != null && d.id == id);
                    removed = (before - list.Count).ToString();
                    _config.lan_devices = list;
                    SaveConfig();
                }
            }
            finally { _lanMutationGate.ExitWriteLock(); }
            LogInfo("手机访问：删除了 " + removed + " 台已配对的设备");
            return GetLanStatus();
        }

        // === 手机网页（web/mobile.html）和它用的两个接口（本机端口和手机访问端口都能用） ===
        private static byte[] GetMobileHtmlBytes()
        {
            if (_devMode)
            {
#if MACOS
                string diskPath = Path.Combine(Directory.GetCurrentDirectory(), "web", "mobile.html");
#else
                string diskPath = Path.Combine(AppDir, "web", "mobile.html");
#endif
                try { if (File.Exists(diskPath)) return InjectAppVersion(File.ReadAllBytes(diskPath)); } catch { }
            }
            if (_embeddedMobileHtml == null)
            {
                try
                {
                    using (var s = typeof(Program).Assembly.GetManifestResourceStream(MobileResourceName))
                    using (var ms = new MemoryStream())
                    {
                        if (s != null) s.CopyTo(ms);
                        _embeddedMobileHtml = InjectAppVersion(ms.ToArray());
                    }
                }
                catch { _embeddedMobileHtml = new byte[0]; }
            }
            if (_embeddedMobileHtml.Length == 0) return Encoding.UTF8.GetBytes("<!DOCTYPE html><meta charset='utf-8'><p>手机网页资源缺失，请重新部署。</p>");
            return _embeddedMobileHtml;
        }

        private static Dictionary<string, object> GetMobileInfo()
        {
#if MACOS
            return GetMobileInfoMac();
#else
            string cur; bool qq;
            lock (_stateLock) { cur = _currentFolder ?? ""; qq = _isQqLibrary; }
            var libs = new List<object>();
            string curName = cur.Length > 0 ? Path.GetFileName(cur.TrimEnd('\\', '/')) : "";
            foreach (var f in FolderFavsSnapshot())
            {
                bool isCur = string.Equals((f.path ?? "").TrimEnd('\\', '/'), cur.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
                if (isCur && !string.IsNullOrEmpty(f.name)) curName = f.name;
                libs.Add(new Dictionary<string, object>
                {
                    { "id", f.library_id ?? "" }, { "library_id", f.library_id ?? "" },
                    { "path", f.path ?? "" }, { "name", f.name ?? "" }, { "kind", f.kind ?? "folder" }, { "current", isCur }
                });
            }
            return new Dictionary<string, object>
            {
                { "app", "pc" }, { "version", AppVersionText }, { "run_id", RunId },
                { "library", new Dictionary<string, object> { { "path", cur }, { "name", curName } } },
                { "libraries", libs }, { "qq_library", qq }, { "can_switch", true }
            };
#endif
        }

        /// <summary>手机上切换图库：只能切到「已有图库」里的，包含虚拟图库（qq_all/qq_multi）与普通目录。</summary>
        private static Dictionary<string, object> SwitchLibraryFromMobile(Dictionary<string, object> body)
        {
#if MACOS
            return SwitchLibraryFromMobileMac(body);
#else
            string path = GetBodyStr(body, "path", "").Trim();
            bool known = FolderFavsSnapshot().Any(f => string.Equals((f.path ?? "").TrimEnd('\\', '/'), path.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
            if (!known) return new Dictionary<string, object> { { "error", "只能切换到「已有图库」里的图库" } };
            if (!Directory.Exists(path)) return new Dictionary<string, object> { { "error", "这个图库的文件夹不在了" } };
            if (IsLibraryBeingDeleted(path)) return new Dictionary<string, object> { { "error", "这个图库正在删除" } };
            string revErr;
            if (!CheckLanMutationAuthorizedBeforeCommit(out revErr)) return LanRevokedError(revErr);
            _config.last_folder = path; _config.last_recursive = true;
            SaveConfig();
            StartScan(path, true, _config.last_stealth, _config.fast_alpha_only, _config.dedupe_ori_thumb);
            LogInfo("手机访问：从手机切换图库");
            return new Dictionary<string, object> { { "ok", true } };
#endif
        }

        private static string LanPairPage(bool badKey)
        {
            return @"<!DOCTYPE html><html lang='zh-CN'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width, initial-scale=1, viewport-fit=cover'>
<title>配对 · 扣扣米原图检索器</title><link rel='icon' href='/favicon.ico'>
<style>
body{margin:0;background:#13152c;color:#fff;font-family:'Noto Sans SC','MiSans',sans-serif;display:flex;min-height:100vh;align-items:center;justify-content:center;padding:20px;box-sizing:border-box}
.box{background:#191b31;border:1px solid #22253f;border-radius:14px;padding:24px 20px;max-width:360px;width:100%;display:flex;flex-direction:column;gap:14px}
h1{margin:0;font-size:19px}p{margin:0;color:rgba(255,255,255,.7);font-size:14px;line-height:1.65}
input{font:inherit;font-size:26px;letter-spacing:8px;text-align:center;background:#0e0f21;color:#fff;border:1px solid #22253f;border-radius:10px;padding:12px}
input:focus{outline:none;border-color:#f5f3c2}
button{font:inherit;font-weight:700;font-size:16px;background:#f5f3c2;color:#0e0f21;border:none;border-radius:10px;padding:13px}
.err{color:#ff9d90;font-size:14px;min-height:20px}.warn{color:#ffad72}
</style></head><body><div class='box'>
<h1>和电脑配对</h1>
" + (badKey ? "<p class='warn'>这个二维码已经用过或过期了。</p>" : "") + @"
<p>在电脑上打开扣扣米原图检索器，点顶栏的「手机」→「手机访问…」，把上面显示的 <b>6 位配对码</b> 输在这里（也可以直接用手机相机扫那里的二维码）。</p>
<input id='c' inputmode='numeric' maxlength='6' autocomplete='one-time-code' placeholder='000000'>
<button id='b'>配对</button><div class='err' id='e'></div>
</div><script>
var c=document.getElementById('c'),b=document.getElementById('b'),e=document.getElementById('e');
function go(){var v=c.value.replace(/\D/g,'');if(v.length!==6){e.textContent='配对码是 6 位数字';return;}b.disabled=true;e.textContent='';
fetch('/api/lan/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({code:v})}).then(function(r){return r.json();}).then(function(d){
if(d.ok){location.replace('/');}else{e.textContent=d.error||'配对失败';b.disabled=false;}}).catch(function(){e.textContent='连不上电脑';b.disabled=false;});}
b.onclick=go;c.addEventListener('keydown',function(ev){if(ev.key==='Enter')go();});c.addEventListener('input',function(){if(c.value.replace(/\D/g,'').length===6)go();});
</script></body></html>";
        }
    }
}
