using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
#if !MACOS
using System.Windows.Automation;
using Microsoft.Win32;
#endif

namespace TiefseeFilterApp
{
    // === 用 Tiefsee 打开（v2.0）===
    // Windows 下处理 Tiefsee 商店版、批量浏览模式切换与微软商店安装向导；macOS 下在 platform/macos/Viewers.cs 保留原生 Preview / Pixea 绑定且不触发 Windows 商店向导。
    internal static partial class Program
    {
#if !MACOS
        // Tiefsee 界面语言有 5 种，按钮名字跟着变
        private static readonly string[] TiefseeListButtonNames = { "批量浏览模式", "大量瀏覽模式", "Bulk View", "バルクビュー", "Галерея" };
        private static readonly Regex TiefseeSingleTitle = new Regex(@"^「\d+/\d+」 (.+)$", RegexOptions.Compiled);

        private static class TfNative
        {
            public delegate bool EnumProc(IntPtr h, IntPtr l);
            [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
            [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
            [DllImport("user32.dll")] public static extern uint MapVirtualKey(uint code, uint type);
        }

        [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IApplicationActivationManager
        {
            [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, [MarshalAs(UnmanagedType.LPWStr)] string arguments, int options, out uint processId);
            [PreserveSig] int ActivateForFile([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, IntPtr itemArray, [MarshalAs(UnmanagedType.LPWStr)] string verb, out uint processId);
            [PreserveSig] int ActivateForProtocol([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, IntPtr itemArray, out uint processId);
        }

        /// <summary>商店版程序的应用编号（包家族名!App）；不是商店版返回 null。文件夹名是「名字_版本_架构_资源_发布者」。</summary>
        private static string StoreAppIdOf(string exe)
        {
            var m = Regex.Match(exe ?? "", @"\\WindowsApps\\([^\\_]+)_[^\\]*_([0-9a-z]{13})\\", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value + "_" + m.Groups[2].Value + "!App" : null;
        }

        /// <summary>启动 Tiefsee 打开一个文件或文件夹。</summary>
        private static void StartTiefsee(string exe, string target)
        {
            string arg = "\"" + target + "\"";
            string appId = StoreAppIdOf(exe);
            if (appId != null)
            {
                object mgr = null;
                try
                {
                    mgr = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")));
                    uint pid;
                    int hr = ((IApplicationActivationManager)mgr).ActivateApplication(appId, arg, 0, out pid);
                    if (hr >= 0) return;
                    LogWarn("按应用编号启动商店版 Tiefsee 失败（0x" + hr.ToString("X8") + "），改为直接运行");
                }
                catch (Exception ex) { LogWarn("按应用编号启动商店版 Tiefsee 失败，改为直接运行：" + ex.Message); }
                finally { if (mgr != null) try { Marshal.ReleaseComObject(mgr); } catch { } }
            }
            var psi = new ProcessStartInfo(exe, arg) { UseShellExecute = true };
            string exeDir = Path.GetDirectoryName(exe);
            if (!string.IsNullOrEmpty(exeDir)) psi.WorkingDirectory = exeDir;
            Process.Start(psi);
        }

        /// <summary>等 Tiefsee 打开 sessionDir 的窗口出现，把它切成全部图的列表。返回 true = 已经是列表。</summary>
        private static bool SwitchTiefseeToList(string exe, string sessionDir, int count)
        {
            var sw = Stopwatch.StartNew();
            string dirName = Path.GetFileName(sessionDir), procName = Path.GetFileNameWithoutExtension(exe);
            long limit = 15000 + Math.Min(45000, count / 5000 * 1000L);
            int clicks = 0; bool keyTried = false; long firstSeen = -1, lastTry = -100000;
            while (sw.ElapsedMilliseconds < limit)
            {
                bool isList;
                IntPtr h = FindTiefseeWindow(procName, sessionDir, dirName, out isList);
                if (isList) { LogInfo("Tiefsee 已显示成全部图的列表（" + count + " 张，" + sw.ElapsedMilliseconds + " 毫秒" + (keyTried ? "，用的快捷键" : "") + "）"); return true; }
                if (h != IntPtr.Zero)
                {
                    if (firstSeen < 0)
                    {
                        firstSeen = sw.ElapsedMilliseconds;
                        if (TkNative.GetForegroundWindow() != h) TkBringToFront(h);
                    }
                    if (sw.ElapsedMilliseconds - lastTry > 1500)
                    {
                        if (clicks < 3 && ClickTiefseeListButton(h)) { clicks++; lastTry = sw.ElapsedMilliseconds; }
                        else if (!keyTried && sw.ElapsedMilliseconds - firstSeen > 3000)
                        {
                            keyTried = true; lastTry = sw.ElapsedMilliseconds;
                            if (!PressTiefseeListKey(exe, h)) break;
                        }
                        else if (keyTried) break;
                    }
                }
                Thread.Sleep(80);
            }
            LogWarn("Tiefsee 没能切到全部图的列表（" + (firstSeen < 0 ? "没等到它的窗口" : "找到了窗口，按钮点了 " + clicks + " 次") + "，" + sw.ElapsedMilliseconds + " 毫秒）");
            return false;
        }

        private static IntPtr FindTiefseeWindow(string procName, string sessionDir, string dirName, out bool isList)
        {
            IntPtr found = IntPtr.Zero; bool list = false;
            var pids = new HashSet<uint>();
            foreach (var p in Process.GetProcessesByName(procName)) { pids.Add((uint)p.Id); p.Dispose(); }
            if (pids.Count > 0)
                TfNative.EnumWindows((h, l) =>
                {
                    uint pid; TkNative.GetWindowThreadProcessId(h, out pid);
                    if (!pids.Contains(pid) || !TfNative.IsWindowVisible(h)) return true;
                    string t = TkWindowTitle(h);
                    if (t == dirName) { found = h; list = true; return false; }
                    var m = TiefseeSingleTitle.Match(t);
                    if (m.Success && Regex.IsMatch(m.Groups[1].Value, @"^\d{6}_") && File.Exists(Path.Combine(sessionDir, m.Groups[1].Value))) found = h;
                    return true;
                }, IntPtr.Zero);
            isList = list;
            return found;
        }

        private static bool ClickTiefseeListButton(IntPtr h)
        {
            try
            {
                var conds = new Condition[TiefseeListButtonNames.Length];
                for (int i = 0; i < conds.Length; i++) conds[i] = new PropertyCondition(AutomationElement.NameProperty, TiefseeListButtonNames[i]);
                var win = AutomationElement.FromHandle(h);
                foreach (AutomationElement b in win.FindAll(TreeScope.Descendants, new OrCondition(conds)))
                {
                    object p;
                    if (!b.TryGetCurrentPattern(InvokePattern.Pattern, out p)) continue;
                    ((InvokePattern)p).Invoke();
                    return true;
                }
            }
            catch (Exception ex) { LogWarn("点 Tiefsee 的「批量浏览模式」出错：" + ex.Message); }
            return false;
        }

        private static bool PressTiefseeListKey(string exe, IntPtr h)
        {
            string key = "B";
            try
            {
                var hk = TiefseeSetting(exe, "hotkeys") as System.Collections.IEnumerable;
                if (hk != null)
                {
                    key = "";
                    foreach (object o in hk)
                    {
                        var d = o as Dictionary<string, object>; object k, v;
                        if (d != null && d.TryGetValue("key", out k) && (k as string) == "bulkView" && d.TryGetValue("hotkey", out v)) { key = v as string ?? ""; break; }
                    }
                }
            }
            catch { }
            if (key.Length != 1 || !char.IsLetterOrDigit(key[0]) || key[0] > 127) return false;
            if (TkNative.GetForegroundWindow() != h) { TkBringToFront(h); Thread.Sleep(250); }
            if (TkNative.GetForegroundWindow() != h) return false;
            byte vk = (byte)char.ToUpperInvariant(key[0]);
            byte scan = (byte)TfNative.MapVirtualKey(vk, 0);
            TkNative.keybd_event(vk, scan, 0, UIntPtr.Zero);
            TkNative.keybd_event(vk, scan, 2, UIntPtr.Zero);
            return true;
        }

        private static object TiefseeSetting(string exe, string name)
        {
            try
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), appId = StoreAppIdOf(exe), exeDir = Path.GetDirectoryName(exe) ?? "";
                string dir = appId != null ? Path.Combine(local, "Packages", appId.Substring(0, appId.IndexOf('!')), "LocalCache", "Local", "Tiefsee")
                    : Directory.Exists(Path.Combine(exeDir, "PortableMode")) ? Path.Combine(exeDir, "PortableMode") : Path.Combine(local, "Tiefsee");
                string file = Path.Combine(dir, "Setting.json"), text;
                if (!File.Exists(file)) return null;
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8)) text = sr.ReadToEnd();
                object cur = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 }.DeserializeObject(text);
                foreach (string part in name.Split('.'))
                {
                    var d = cur as Dictionary<string, object>;
                    if (d == null || !d.TryGetValue(part, out cur)) return null;
                }
                return cur;
            }
            catch { return null; }
        }

        private static bool NeedInstallTiefsee(Dictionary<string, object> body)
        {
            if (!GetBodyBool(body, "ask_install", false) || !GetBodyBool(body, "use_tiefsee", _config.use_tiefsee)) return false;
            _tiefseeMissUntil = DateTime.MinValue;
            return EnsureTiefseeExe() == null;
        }

        private static Dictionary<string, object> OpenTiefseeStorePage()
        {
            try
            {
                using (var k = Registry.ClassesRoot.OpenSubKey("ms-windows-store"))
                    if (k == null) return new Dictionary<string, object> { { "error", "这台电脑上没有微软商店" } };
                Process.Start(new ProcessStartInfo("ms-windows-store://pdp/?ProductId=9N04QDXBNMCQ") { UseShellExecute = true });
                BringToFrontWhenShown(t => t == "Microsoft Store" || t == "微软商店", 10000);
                LogInfo("已打开微软商店的 Tiefsee 安装页");
                return new Dictionary<string, object> { { "ok", true } };
            }
            catch (Exception ex) { return new Dictionary<string, object> { { "error", "打不开微软商店：" + ex.Message } }; }
        }

        private static Dictionary<string, object> TiefseeEnvForUi()
        {
            string dotnet = "";
            try
            {
                string pf = Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string dir = Path.Combine(pf, "dotnet", "shared", "Microsoft.WindowsDesktop.App");
                if (Directory.Exists(dir))
                    foreach (string d in Directory.GetDirectories(dir, "10.*")) dotnet = Path.GetFileName(d);
            }
            catch { }
            string webview = "";
            foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
                foreach (string sub in new[] { @"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\", @"SOFTWARE\Microsoft\EdgeUpdate\Clients\" })
                {
                    if (webview.Length > 0) continue;
                    try { using (var k = root.OpenSubKey(sub + "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}")) { string v = k == null ? null : k.GetValue("pv") as string; if (!string.IsNullOrEmpty(v) && v != "0.0.0.0") webview = v; } } catch { }
                }
            return new Dictionary<string, object> { { "ok", true }, { "dotnet10", dotnet }, { "webview2", webview }, { "win64", Environment.Is64BitOperatingSystem } };
        }
#endif
    }
}
