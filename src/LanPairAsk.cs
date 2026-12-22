using System;
using System.Collections.Generic;
using System.Threading;
#if !MACOS
using System.Windows.Automation;
#endif

namespace TiefseeFilterApp
{
    // 手机 App「连接电脑」时点了这台电脑：把检索器的窗口/网页切到前台，在界面里弹出 6 位配对码。
    // · macOS 上经由 HostActivation CFMessagePort IPC 唤醒 KokomiMenu（覆盖已打开/关至菜单栏/冷启动菜单栏三种状态）；无桌面宿主时回退打开本机浏览器。
    // · 配对码只显示在电脑屏幕上，回答手机的内容里绝不带配对码；后台保留未消费的 ask_seq，供冷启动 WebView 载入后立即展示并在配对完成后自动关闭。
    internal static partial class Program
    {
        private const string PairAskTitlePrefix = "📱 手机请求配对";
        private static readonly object _lanAskSignal = new object();
        private static int _lanAskSeq, _lanAskWaiters, _lanAskPairedSeq;
        private static bool _lanAskUnconsumed;
        private static string _lanAskName = "";
        private static long _lanAskAtMs;
        private static readonly Dictionary<string, DateTime> _lanAskAt = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private static DateTime _lanAskLast = DateTime.MinValue;

        private static void LanMarkPairAskPaired()
        {
            lock (_lanAskSignal)
            {
                _lanAskUnconsumed = false;
                if (_lanAskSeq > 0) _lanAskPairedSeq = _lanAskSeq;
                Monitor.PulseAll(_lanAskSignal);
            }
        }

        private static void LanClearUnconsumedPairAsk()
        {
            lock (_lanAskSignal)
            {
                _lanAskUnconsumed = false;
                Monitor.PulseAll(_lanAskSignal);
            }
        }

        private static double GetLanAskPerIpCooldownSeconds()
        {
#if MACOS
            string env = Environment.GetEnvironmentVariable("KOKOMI_TEST_LAN_ASK_COOLDOWN_MS");
            int ms;
            if (!string.IsNullOrEmpty(env) && int.TryParse(env, out ms) && ms >= 0) return ms / 1000.0;
#endif
            return 3.0;
        }

        private static double GetLanAskGlobalCooldownSeconds()
        {
#if MACOS
            string env = Environment.GetEnvironmentVariable("KOKOMI_TEST_LAN_ASK_COOLDOWN_MS");
            int ms;
            if (!string.IsNullOrEmpty(env) && int.TryParse(env, out ms) && ms >= 0) return Math.Min(ms, 1000) / 1000.0;
#endif
            return 1.0;
        }

        /// <summary>POST /api/lan/pair_ask（局域网端口，不用配对就能问）。没有有效的配对码时新建一个（作废后 1 分钟内不再新建）。回答里绝没有配对码。</summary>
        private static Dictionary<string, object> LanPairAsk(string ua, string ip)
        {
            string name = DeviceNameFromUa(ua);
            DateTime now = DateTime.UtcNow;
            double ipCooldown = GetLanAskPerIpCooldownSeconds();
            double globalCooldown = GetLanAskGlobalCooldownSeconds();
            int left;
            lock (_lanLock)
            {
                if (!_config.lan_enabled || _lanListener == null) return new Dictionary<string, object> { { "error", "电脑上的「手机访问」没有打开" } };
                if (LanIpLockedLocked(ip ?? "")) return new Dictionary<string, object> { { "error", "配对码输错太多次，1 分钟后再试" } };
                // 同一台手机 3 秒内、所有手机 1 秒内只处理一次
                DateTime t;
                bool recent = (ipCooldown > 0 && _lanAskAt.TryGetValue(ip ?? "", out t) && (now - t).TotalSeconds < ipCooldown)
                    || (globalCooldown > 0 && _lanAskLast > DateTime.MinValue && (now - _lanAskLast).TotalSeconds < globalCooldown);
                bool active = _lanCode.Length > 0 && now < _lanCodeUntil;
                if (!active)
                {
                    if (_lanCodeInvalidatedAt > DateTime.MinValue && (now - _lanCodeInvalidatedAt).TotalSeconds < 60)
                        return new Dictionary<string, object> { { "error", "刚才的配对码已经作废（输错太多次），1 分钟后再试" } };
                    NewLanPairingLocked(now.AddMinutes(LanCodeMinutes));
                }
                left = Math.Max(1, (int)Math.Ceiling((_lanCodeUntil - now).TotalSeconds));
                if (recent) return new Dictionary<string, object> { { "ok", true }, { "code_left", left }, { "throttled", true } };
                if (_lanAskAt.Count > 200) _lanAskAt.Clear();
                _lanAskAt[ip ?? ""] = now; _lanAskLast = now;
            }
            bool pagesOpen;
            lock (_lanAskSignal)
            {
                _lanAskSeq++;
                _lanAskName = name;
                _lanAskAtMs = NowUnixMs();
                _lanAskUnconsumed = true;
                pagesOpen = _lanAskWaiters > 0;
                Monitor.PulseAll(_lanAskSignal);
            }
            LogInfo("手机访问：" + name + " 请求配对，唤醒电脑界面显示配对码");
            var th = new Thread(delegate ()
            {
#if MACOS
                BringPairPageToFrontMac(pagesOpen);
#else
                BringPairPageToFront(pagesOpen);
#endif
            }) { IsBackground = true, Name = "pair-ask" };
#if !MACOS
            th.SetApartmentState(ApartmentState.STA);
#endif
            th.Start();
            return new Dictionary<string, object> { { "ok", true }, { "code_left", left } };
        }

        /// <summary>GET /api/lan/ask_wait?seq=N（本机端口）：网页长轮询，有新的配对请求（编号不是 N）就马上回答，否则最多等 25 秒。</summary>
        private static Dictionary<string, object> LanAskWait(int seq)
        {
            lock (_lanAskSignal)
            {
                if (_lanAskWaiters >= 2) return new Dictionary<string, object> { { "error", "别的网页已经在等了" } };
                _lanAskWaiters++;
                try
                {
                    DateTime until = DateTime.UtcNow.AddSeconds(25);
                    while (_lanAskSeq == seq)
                    {
                        int ms = (int)(until - DateTime.UtcNow).TotalMilliseconds;
                        if (ms <= 0) break;
                        Monitor.Wait(_lanAskSignal, ms);
                    }
                }
                finally { _lanAskWaiters--; }
                return LanAskInfoLocked();
            }
        }

        private static Dictionary<string, object> LanAskInfoLocked()
        {
            return new Dictionary<string, object>
            {
                { "ask_seq", _lanAskSeq },
                { "ask_name", _lanAskName },
                { "ask_at", _lanAskAtMs },
                { "unconsumed", _lanAskUnconsumed },
                { "paired", _lanAskSeq > 0 && _lanAskPairedSeq == _lanAskSeq }
            };
        }

        private static Dictionary<string, object> LanAskInfo() { lock (_lanAskSignal) return LanAskInfoLocked(); }

#if !MACOS
        /// <summary>把显示配对码的检索器网页切到前台；没开着网页（或找不到那个标签）就用默认浏览器打开 /?lan=ask。</summary>
        private static void BringPairPageToFront(bool pagesOpen)
        {
            string url = "http://127.0.0.1:" + Port + "/?lan=ask";
            try
            {
                if (pagesOpen)
                {
                    for (int i = 0; i < 12; i++)
                    {
                        Thread.Sleep(250);
                        TakomaTab tab = PickTakomaTab(FindBrowserTabs(PairAskTitleMatch));
                        if (tab == null) continue;
                        if (tab.Tab != null)
                        {
                            object p;
                            if (tab.Tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out p)) ((SelectionItemPattern)p).Select();
                            else if (tab.Tab.TryGetCurrentPattern(InvokePattern.Pattern, out p)) ((InvokePattern)p).Invoke();
                        }
                        TkBringToFront(tab.Hwnd);
                        Thread.Sleep(250);
                        if (TkNative.GetForegroundWindow() != tab.Hwnd) { Thread.Sleep(300); TkBringToFront(tab.Hwnd); }
                        LogInfo("手机访问：已把 " + TkBrowserLabel(tab.Process) + " 里的检索器网页切到前台");
                        return;
                    }
                    LogInfo("手机访问：没找到显示配对码的网页标签，新开一个");
                }
                OpenBrowser(url);
            }
            catch (Exception ex)
            {
                LogWarn("手机访问：把网页切到前台失败：" + ex.Message);
                OpenBrowser(url);
            }
        }

        private static bool PairAskTitleMatch(string t) { return !string.IsNullOrEmpty(t) && t.StartsWith(PairAskTitlePrefix, StringComparison.Ordinal); }
#endif
    }
}
