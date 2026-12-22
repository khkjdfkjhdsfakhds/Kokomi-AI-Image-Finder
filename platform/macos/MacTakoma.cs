using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private const int TakomaFocusTimeoutMs = 3000;
    private const int TakomaOpenTimeoutMs = 8000;
    private const string TakomaOrigin = "https://staging.takoma.app";
    private const string TakomaImagePrefix = "https://staging.takoma.app/image";

    private sealed record MacTakomaBrowser(string AppName, string Kind, string AppBundleMarker);

    // Supported macOS browsers for bounded-timeout AppleScript tab matching.
    private static readonly MacTakomaBrowser[] MacTakomaBrowsers =
    {
        new("Google Chrome", "chromium", "/Google Chrome.app/"),
        new("Microsoft Edge", "chromium", "/Microsoft Edge.app/"),
        new("Safari", "safari", "/Safari.app/"),
        new("Arc", "arc", "/Arc.app/"),
        new("Brave Browser", "chromium", "/Brave Browser.app/"),
        new("Vivaldi", "chromium", "/Vivaldi.app/"),
    };

    private sealed class MacTakomaNavResult
    {
        public bool Focused;
        public bool Opened;
        public string Browser = "";
        public string FocusStatus = "not_found"; // focused | not_found | timeout | denied | error
        public string OpenError = "";
    }

    private static bool RunTakomaSubprocess(string executable, string[] args, int timeoutMs,
        out int exitCode, out string stdout, out string stderr, out bool timedOut)
    {
        exitCode = -1;
        stdout = "";
        stderr = "";
        timedOut = false;

        var info = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = info };
        lock (DesktopLock)
        {
            if (DesktopStopping) return false;
            process.Start();
            DesktopProcesses.Add(process);
        }
        try
        {
            var outTask = process.StandardOutput.ReadToEndAsync();
            var errTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                timedOut = true;
                try { process.Kill(entireProcessTree: true); } catch { try { process.Kill(); } catch { } }
                try { process.WaitForExit(1000); } catch { }
                return false;
            }
            exitCode = process.ExitCode;
            stdout = outTask.GetAwaiter().GetResult().Trim();
            stderr = errTask.GetAwaiter().GetResult().Trim();
            return true;
        }
        finally
        {
            lock (DesktopLock) DesktopProcesses.Remove(process);
        }
    }

    private static bool IsAutomationPermissionDeniedMac(string stderr)
    {
        if (string.IsNullOrEmpty(stderr)) return false;
        return stderr.IndexOf("-1743", StringComparison.Ordinal) >= 0 ||
               stderr.IndexOf("Not authorized to send Apple events", StringComparison.OrdinalIgnoreCase) >= 0 ||
               stderr.IndexOf("errAEEventNotPermitted", StringComparison.OrdinalIgnoreCase) >= 0 ||
               stderr.IndexOf("not permitted", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static List<MacTakomaBrowser> GetRunningMacTakomaBrowsers()
    {
        var running = new List<MacTakomaBrowser>();
        try
        {
            const uint procUidOnly = 4;
            int bytes = ListMacPids(procUidOnly, MacUid(), null, 0);
            if (bytes <= 0) return running;
            var pids = new int[bytes / sizeof(int) + 128];
            int count = ListMacPids(procUidOnly, MacUid(), pids, pids.Length * sizeof(int)) / sizeof(int);
            var runningApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < count; i++)
            {
                var proc = InspectMacProcess(pids[i]);
                if (proc == null || string.IsNullOrEmpty(proc.Executable)) continue;
                foreach (var browser in MacTakomaBrowsers)
                {
                    if (proc.Executable.IndexOf(browser.AppBundleMarker, StringComparison.OrdinalIgnoreCase) >= 0)
                        runningApps.Add(browser.AppName);
                }
            }
            string preferred = "";
            lock (_configLock) { preferred = (_config.takoma_browser ?? "").Trim(); }
            foreach (var browser in MacTakomaBrowsers)
            {
                if (runningApps.Contains(browser.AppName) &&
                    string.Equals(browser.AppName, preferred, StringComparison.OrdinalIgnoreCase))
                    running.Add(browser);
            }
            foreach (var browser in MacTakomaBrowsers)
            {
                if (runningApps.Contains(browser.AppName) &&
                    !running.Any(b => b.AppName == browser.AppName))
                    running.Add(browser);
            }
        }
        catch (Exception ex)
        {
            LogWarn("检测运行中的浏览器失败：" + ex.Message);
        }
        return running;
    }

    private static string BuildTakomaAppleScriptMac(List<MacTakomaBrowser> browsers)
    {
        var sb = new StringBuilder();
        sb.AppendLine("on matchesTakomaUrl(u)");
        sb.AppendLine("  if u is missing value then return false");
        sb.AppendLine("  set s to u as text");
        sb.AppendLine("  if s starts with \"" + TakomaImagePrefix + "\" then return true");
        sb.AppendLine("  if s is \"" + TakomaOrigin + "\" or s is \"" + TakomaOrigin + "/\" then return true");
        sb.AppendLine("  if s starts with \"" + TakomaOrigin + "/?\" or s starts with \"" + TakomaOrigin + "/#\" then return true");
        sb.AppendLine("  return false");
        sb.AppendLine("end matchesTakomaUrl");
        sb.AppendLine("set deniedAny to false");

        foreach (var b in browsers)
        {
            sb.AppendLine("try");
            sb.AppendLine("  tell application \"" + b.AppName + "\"");
            sb.AppendLine("    repeat with w in windows");
            if (b.Kind == "chromium")
            {
                sb.AppendLine("      set tabIdx to 0");
                sb.AppendLine("      repeat with t in tabs of w");
                sb.AppendLine("        set tabIdx to tabIdx + 1");
                sb.AppendLine("        if my matchesTakomaUrl(URL of t) then");
                sb.AppendLine("          set active tab index of w to tabIdx");
                sb.AppendLine("          set index of w to 1");
                sb.AppendLine("          activate");
                sb.AppendLine("          return \"focused\" & tab & \"" + b.AppName + "\"");
                sb.AppendLine("        end if");
                sb.AppendLine("      end repeat");
            }
            else if (b.Kind == "safari")
            {
                sb.AppendLine("      repeat with t in tabs of w");
                sb.AppendLine("        if my matchesTakomaUrl(URL of t) then");
                sb.AppendLine("          set current tab of w to t");
                sb.AppendLine("          set index of w to 1");
                sb.AppendLine("          activate");
                sb.AppendLine("          return \"focused\" & tab & \"" + b.AppName + "\"");
                sb.AppendLine("        end if");
                sb.AppendLine("      end repeat");
            }
            else if (b.Kind == "arc")
            {
                sb.AppendLine("      repeat with t in tabs of w");
                sb.AppendLine("        if my matchesTakomaUrl(URL of t) then");
                sb.AppendLine("          select t");
                sb.AppendLine("          set index of w to 1");
                sb.AppendLine("          activate");
                sb.AppendLine("          return \"focused\" & tab & \"" + b.AppName + "\"");
                sb.AppendLine("        end if");
                sb.AppendLine("      end repeat");
            }
            sb.AppendLine("    end repeat");
            sb.AppendLine("  end tell");
            sb.AppendLine("on error errMsg number errNum");
            sb.AppendLine("  if errNum is -1743 then set deniedAny to true");
            sb.AppendLine("end try");
        }
        sb.AppendLine("if deniedAny then return \"denied\"");
        sb.AppendLine("return \"not_found\"");
        return sb.ToString();
    }

    private static void TryRememberMacTakomaBrowser(string browserName)
    {
        if (string.IsNullOrWhiteSpace(browserName)) return;
        bool known = MacTakomaBrowsers.Any(b => string.Equals(b.AppName, browserName, StringComparison.OrdinalIgnoreCase));
        if (!known) return;
        bool changed = false;
        lock (_configLock)
        {
            if (!string.Equals(_config.takoma_browser, browserName, StringComparison.OrdinalIgnoreCase))
            {
                _config.takoma_browser = browserName;
                changed = true;
            }
        }
        if (changed) SaveConfig();
    }

    private static MacTakomaNavResult FocusOrOpenTakomaMac()
    {
        var nav = new MacTakomaNavResult();
        string testOpener = (Environment.GetEnvironmentVariable("KOKOMI_TEST_TAKOMA_OPENER") ?? "").Trim();

        if (testOpener.Length > 0)
        {
            bool completed = RunTakomaSubprocess(testOpener, new[] { "focus", TakomaUrl }, TakomaFocusTimeoutMs,
                out int code, out string stdout, out string stderr, out bool timedOut);
            if (timedOut)
            {
                nav.FocusStatus = "timeout";
                LogWarn("Takoma 标签切换超时（3 秒），改用浏览器打开 Takoma");
            }
            else if (!completed)
            {
                nav.FocusStatus = "error";
            }
            else if (IsAutomationPermissionDeniedMac(stderr))
            {
                nav.FocusStatus = "denied";
                LogWarn("缺少浏览器自动化权限，改用浏览器打开 Takoma");
            }
            else if (code == 0 && stdout.Length > 0)
            {
                try
                {
                    var obj = NewJson().DeserializeObject(stdout) as Dictionary<string, object>;
                    if (obj != null)
                    {
                        bool focused = obj.TryGetValue("focused", out object fo) && fo is bool fb && fb;
                        string browser = obj.TryGetValue("browser", out object bo) && bo != null ? bo.ToString() ?? "" : "";
                        string st = obj.TryGetValue("status", out object so) && so != null ? so.ToString() ?? "" : "";
                        if (focused)
                        {
                            nav.Focused = true;
                            nav.Browser = browser;
                            nav.FocusStatus = "focused";
                            TryRememberMacTakomaBrowser(browser);
                            return nav;
                        }
                        if (!string.IsNullOrEmpty(st)) nav.FocusStatus = st;
                    }
                }
                catch { nav.FocusStatus = "error"; }
            }
            else
            {
                nav.FocusStatus = "not_found";
            }

            // Fallback: open Takoma URL via test opener
            bool openCompleted = RunTakomaSubprocess(testOpener, new[] { "open", TakomaUrl }, TakomaOpenTimeoutMs,
                out int openCode, out string openStdout, out string openStderr, out bool openTimedOut);
            if (openCompleted && openCode == 0)
            {
                nav.Opened = true;
                try
                {
                    var obj = NewJson().DeserializeObject(openStdout) as Dictionary<string, object>;
                    if (obj != null && obj.TryGetValue("browser", out object bo) && bo != null)
                        nav.Browser = bo.ToString() ?? "";
                }
                catch { }
            }
            else
            {
                nav.OpenError = openTimedOut ? "打开 Takoma 网页超时" : (openStderr.Length > 0 ? openStderr : "无法打开 Takoma 网页");
            }
            return nav;
        }

        // Production macOS path: bounded-timeout AppleScript tab match across running browsers only.
        var runningBrowsers = GetRunningMacTakomaBrowsers();
        if (runningBrowsers.Count > 0)
        {
            string script = BuildTakomaAppleScriptMac(runningBrowsers);
            bool completed = RunTakomaSubprocess("/usr/bin/osascript", new[] { "-e", script }, TakomaFocusTimeoutMs,
                out int code, out string stdout, out string stderr, out bool timedOut);
            if (timedOut)
            {
                nav.FocusStatus = "timeout";
                LogWarn("Takoma 浏览器标签检测超时（3 秒），回退为打开 Takoma 网页");
            }
            else if (IsAutomationPermissionDeniedMac(stderr) || string.Equals(stdout, "denied", StringComparison.OrdinalIgnoreCase))
            {
                nav.FocusStatus = "denied";
                LogWarn("未授予浏览器自动化控制权限，回退为打开 Takoma 网页");
            }
            else if (completed && code == 0 && stdout.StartsWith("focused\t", StringComparison.Ordinal))
            {
                nav.Focused = true;
                nav.Browser = stdout.Substring("focused\t".Length).Trim();
                nav.FocusStatus = "focused";
                TryRememberMacTakomaBrowser(nav.Browser);
                return nav;
            }
            else
            {
                nav.FocusStatus = "not_found";
            }
        }

        // Fallback: open Takoma URL in remembered browser (if installed) or default macOS browser.
        try
        {
            var openArgs = new List<string>();
            if (Environment.GetEnvironmentVariable("KOKOMI_DESKTOP_BACKGROUND") == "1") openArgs.Add("-g");
            string preferred;
            lock (_configLock) { preferred = (_config.takoma_browser ?? "").Trim(); }
            if (preferred.Length > 0 && MacTakomaBrowsers.Any(b => string.Equals(b.AppName, preferred, StringComparison.OrdinalIgnoreCase)) &&
                Directory.Exists("/Applications/" + preferred + ".app"))
            {
                openArgs.Add("-a");
                openArgs.Add(preferred);
                nav.Browser = preferred;
            }
            openArgs.Add(TakomaUrl);
            bool openOk = RunTakomaSubprocess("/usr/bin/open", openArgs.ToArray(), TakomaOpenTimeoutMs,
                out int openCode, out _, out string openErr, out bool openTimedOut);
            if (openOk && openCode == 0) nav.Opened = true;
            else nav.OpenError = openTimedOut ? "打开 Takoma 网页超时" : (openErr.Length > 0 ? openErr : "打不开 Takoma 网页");
        }
        catch (Exception ex)
        {
            nav.OpenError = "打不开 Takoma 网页：" + ex.Message;
        }
        return nav;
    }

    private static bool PathsEqualMac(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        if (string.Equals(a, b, PathComparison)) return true;
        try
        {
            string ra = NativeMethods.ResolveExistingPath(a);
            string rb = NativeMethods.ResolveExistingPath(b);
            return string.Equals(ra, rb, PathComparison);
        }
        catch { return false; }
    }

    private static Dictionary<string, object> FocusTakoma()
    {
        lock (_takomaLock)
        {
            var nav = FocusOrOpenTakomaMac();
            bool ok = nav.Focused || nav.Opened;
            string error = ok ? "" : (nav.OpenError.Length > 0 ? nav.OpenError : "无法切换或打开 Takoma");
            LogInfo("打开 Takoma：" + (nav.Focused ? "切到 " + nav.Browser : (nav.Opened ? "浏览器新开（" + nav.FocusStatus + "）" : "失败：" + error)));
            return new Dictionary<string, object>
            {
                { "ok", ok },
                { "copied", false },
                { "focused", nav.Focused },
                { "opened", nav.Opened },
                { "pasted", false },
                { "browser", nav.Browser ?? "" },
                { "focus_status", nav.FocusStatus },
                { "hint", "请在 Takoma 页面按 ⌘V 粘贴图片" },
                { "error", error }
            };
        }
    }

    private static Dictionary<string, object> ImportToTakoma(ImageRecord rec)
    {
        if (rec == null)
        {
            return new Dictionary<string, object>
            {
                { "ok", false },
                { "copied", false },
                { "focused", false },
                { "opened", false },
                { "pasted", false },
                { "clipboard_intact", false },
                { "browser", "" },
                { "hint", "" },
                { "error", "记录不存在，请刷新后重试" }
            };
        }

        lock (_takomaLock)
        {
            var sw = Stopwatch.StartNew();
            var copyRes = CopyResolvedRecordToClipboardMac(rec, out long expectedChangeCount, out string copiedFilePath);
            if (copyRes.TryGetValue("error", out object copyErrObj) && copyErrObj != null && !string.IsNullOrEmpty(copyErrObj.ToString()))
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "copied", false },
                    { "focused", false },
                    { "opened", false },
                    { "pasted", false },
                    { "clipboard_intact", false },
                    { "browser", "" },
                    { "hint", "" },
                    { "error", copyErrObj.ToString() }
                };
            }

            var nav = FocusOrOpenTakomaMac();

            // Re-read pasteboard state after focus/open to verify clipboard was not overwritten mid-operation.
            bool clipboardIntact = false;
            if (expectedChangeCount >= 0 && TryReadPasteboardStateMac(out long actualChangeCount, out bool hasPng, out string actualPath))
            {
                clipboardIntact = actualChangeCount == expectedChangeCount && hasPng && PathsEqualMac(actualPath, copiedFilePath);
            }

            string hint;
            string reason;
            if (!clipboardIntact)
            {
                hint = "剪贴板在切换浏览器期间已被其他程序改动，请重新点击导入后在 Takoma 页面按 ⌘V";
                reason = "剪贴板内容已变化";
            }
            else if (nav.Focused)
            {
                hint = "已复制图片并切到 " + (nav.Browser.Length > 0 ? nav.Browser : "浏览器") + " 中的 Takoma，请按 ⌘V 粘贴导入";
                reason = "macOS 需手动按 ⌘V 粘贴";
            }
            else if (nav.Opened)
            {
                string extra = nav.FocusStatus == "denied" ? "（未授予浏览器自动化权限，已改为打开网页）"
                    : nav.FocusStatus == "timeout" ? "（检测已开标签超时，已改为打开网页）"
                    : "（未检测到已打开的 Takoma 标签，已用浏览器打开）";
                hint = "已复制图片并打开 Takoma" + extra + "，请在页面加载后按 ⌘V 粘贴导入";
                reason = "已打开 Takoma 网页，请按 ⌘V 粘贴";
            }
            else
            {
                hint = "图片已复制到剪贴板，请手动打开 Takoma 后按 ⌘V 粘贴导入";
                reason = nav.OpenError.Length > 0 ? nav.OpenError : "未能自动切换或打开 Takoma";
            }

            string error = (nav.Focused || nav.Opened) ? "" : nav.OpenError;
            LogInfo("导入到 Takoma（macOS）：" + rec.name + " copied=true focused=" + nav.Focused + " opened=" + nav.Opened +
                    " intact=" + clipboardIntact + " status=" + nav.FocusStatus + "（" + sw.ElapsedMilliseconds + "ms）");
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "copied", true },
                { "focused", nav.Focused },
                { "opened", nav.Opened },
                { "pasted", false },
                { "clipboard_intact", clipboardIntact },
                { "hint", hint },
                { "reason", reason },
                { "browser", nav.Browser ?? "" },
                { "focus_status", nav.FocusStatus },
                { "error", error }
            };
        }
    }
}
