using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private const int TakomaFocusTimeoutMs = 3000;
    private const int TakomaOpenTimeoutMs = 8000;
    private const int TakomaPlutilTimeoutMs = 1500;
    private const string TakomaOrigin = "https://staging.takoma.app";

    private static readonly string[] TakomaOrigins =
    {
        "https://staging.takoma.app",
        "https://takoma.app",
        "https://www.takoma.app",
    };

    private sealed record MacTakomaBrowser(string AppName, string Kind, string AppBundleMarker);
    private sealed record MacTakomaPwa(string BundlePath, string DisplayName, string ShortcutUrl, int Tier, bool IsStaging, bool Running);

    // Supported macOS browsers for bounded-timeout AppleScript tab matching.
    private static readonly MacTakomaBrowser[] MacTakomaBrowsers =
    {
        new("Google Chrome", "chromium", "/Google Chrome.app/"),
        new("Google Chrome Beta", "chromium", "/Google Chrome Beta.app/"),
        new("Google Chrome Canary", "chromium", "/Google Chrome Canary.app/"),
        new("Chromium", "chromium", "/Chromium.app/"),
        new("Microsoft Edge", "chromium", "/Microsoft Edge.app/"),
        new("Microsoft Edge Beta", "chromium", "/Microsoft Edge Beta.app/"),
        new("Safari", "safari", "/Safari.app/"),
        new("Arc", "arc", "/Arc.app/"),
        new("Brave Browser", "chromium", "/Brave Browser.app/"),
        new("Vivaldi", "chromium", "/Vivaldi.app/"),
    };

    private static bool _macAccessibilityPromptedOnce;

    private sealed class MacTakomaNavResult
    {
        public bool Focused;
        public bool Opened;
        public string Browser = "";
        public string TargetKind = "";  // pwa | browser | any_browser | ""
        public string TargetMatch = ""; // bundle path for pwa, AppBundleMarker for browser
        public string FocusStatus = "not_found"; // focused_pwa | opened_pwa | focused | not_found | timeout | denied | error
        public string OpenError = "";
    }

    private static int TakomaUrlTierMac(string url)
    {
        string s = (url ?? "").Trim();
        if (s.Length == 0) return 0;
        foreach (string origin in TakomaOrigins)
        {
            string imgPrefix = origin + "/image";
            if (s.StartsWith(imgPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (s.Length == imgPrefix.Length) return 2;
                char next = s[imgPrefix.Length];
                if (next == '/' || next == '?' || next == '#') return 2;
            }
            if (s.Equals(origin, StringComparison.OrdinalIgnoreCase) ||
                s.Equals(origin + "/", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith(origin + "/?", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith(origin + "/#", StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }
        }
        return 0;
    }

    private static bool IsPreferredTakomaHostMac(string url)
        => !string.IsNullOrWhiteSpace(url) && url.Trim().StartsWith(TakomaOrigin, StringComparison.OrdinalIgnoreCase);

    private static string TryGetEnclosingAppBundleMac(string executablePath)
    {
        if (string.IsNullOrEmpty(executablePath)) return "";
        int idx = executablePath.IndexOf(".app/Contents/MacOS/", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return "";
        return executablePath.Substring(0, idx + ".app".Length);
    }

    private static bool IsCandidateTakomaPwaExecutableMac(string executablePath)
    {
        if (string.IsNullOrEmpty(executablePath)) return false;
        return executablePath.EndsWith("/Contents/MacOS/app_mode_loader", StringComparison.OrdinalIgnoreCase) ||
               executablePath.EndsWith("/Contents/MacOS/WebApp", StringComparison.OrdinalIgnoreCase) ||
               executablePath.IndexOf("Apps.localized/", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool TryReadPlistXmlMac(string plistPath, out XDocument doc)
    {
        doc = null;
        try
        {
            bool isBinary = false;
            using (var fs = new FileStream(plistPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                byte[] header = new byte[6];
                int n = fs.Read(header, 0, header.Length);
                isBinary = n == 6 &&
                           header[0] == (byte)'b' && header[1] == (byte)'p' && header[2] == (byte)'l' &&
                           header[3] == (byte)'i' && header[4] == (byte)'s' && header[5] == (byte)'t';
            }

            if (isBinary)
            {
                bool ok = RunTakomaSubprocess("/usr/bin/plutil", new[] { "-convert", "xml1", "-o", "-", plistPath },
                    TakomaPlutilTimeoutMs, out int exitCode, out string stdout, out _, out _);
                if (!ok || exitCode != 0 || string.IsNullOrWhiteSpace(stdout)) return false;
                doc = XDocument.Parse(stdout);
                return doc != null;
            }

            using var sr = new StreamReader(plistPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string xmlText = sr.ReadToEnd();
            if (string.IsNullOrWhiteSpace(xmlText)) return false;
            doc = XDocument.Parse(xmlText);
            return doc != null;
        }
        catch { return false; }
    }

    private static Dictionary<string, XElement> ReadPlistDictElementsMac(XElement dict)
    {
        var map = new Dictionary<string, XElement>(StringComparer.Ordinal);
        if (dict == null || dict.Name.LocalName != "dict") return map;
        string pendingKey = null;
        foreach (XElement el in dict.Elements())
        {
            if (el.Name.LocalName == "key")
            {
                pendingKey = el.Value;
                continue;
            }
            if (pendingKey != null)
            {
                map[pendingKey] = el;
                pendingKey = null;
            }
        }
        return map;
    }

    private static MacTakomaPwa TryInspectTakomaPwaBundleMac(string bundlePath, bool running)
    {
        if (string.IsNullOrWhiteSpace(bundlePath)) return null;
        string resolvedBundle;
        try { resolvedBundle = NativeMethods.ResolveExistingPath(bundlePath); }
        catch { return null; }
        if (!Directory.Exists(resolvedBundle)) return null;

        string plistPath = Path.Combine(resolvedBundle, "Contents", "Info.plist");
        if (!File.Exists(plistPath)) return null;

        string parentName = Path.GetFileName(Path.GetDirectoryName(resolvedBundle) ?? "");
        bool looksLikeWebApp =
            File.Exists(Path.Combine(resolvedBundle, "Contents", "MacOS", "app_mode_loader")) ||
            File.Exists(Path.Combine(resolvedBundle, "Contents", "MacOS", "WebApp")) ||
            parentName.EndsWith("Apps.localized", StringComparison.OrdinalIgnoreCase);
        if (!looksLikeWebApp) return null;

        if (!TryReadPlistXmlMac(plistPath, out XDocument doc)) return null;
        XElement rootDict = doc.Root?.Element("dict");
        if (rootDict == null) return null;

        var items = ReadPlistDictElementsMac(rootDict);
        string shortcutUrl = "";
        if (items.TryGetValue("CrAppModeShortcutURL", out XElement crUrlEl) && crUrlEl.Name.LocalName == "string")
        {
            shortcutUrl = crUrlEl.Value.Trim();
        }
        else if (items.TryGetValue("CFBundleIdentifier", out XElement bidEl) &&
                 bidEl.Name.LocalName == "string" &&
                 bidEl.Value.Trim().StartsWith("com.apple.Safari.WebApp.", StringComparison.OrdinalIgnoreCase) &&
                 items.TryGetValue("Manifest", out XElement manifestEl) &&
                 manifestEl.Name.LocalName == "dict")
        {
            var manifest = ReadPlistDictElementsMac(manifestEl);
            if (manifest.TryGetValue("start_url", out XElement startEl) && startEl.Name.LocalName == "string")
                shortcutUrl = startEl.Value.Trim();
        }

        int tier = TakomaUrlTierMac(shortcutUrl);
        if (tier <= 0) return null;

        string displayName = "";
        foreach (string key in new[] { "CFBundleDisplayName", "CrAppModeShortcutName", "CFBundleName" })
        {
            if (items.TryGetValue(key, out XElement el) && el.Name.LocalName == "string" && !string.IsNullOrWhiteSpace(el.Value))
            {
                displayName = el.Value.Trim();
                break;
            }
        }
        if (displayName.Length == 0) displayName = Path.GetFileNameWithoutExtension(resolvedBundle);

        return new MacTakomaPwa(resolvedBundle, displayName, shortcutUrl, tier, IsPreferredTakomaHostMac(shortcutUrl), running);
    }

    private static List<string> GetConfiguredTestTakomaAppDirsMac()
    {
        var dirs = new List<string>();
        string raw = (Environment.GetEnvironmentVariable("KOKOMI_TEST_TAKOMA_APP_DIRS") ?? "").Trim();
        if (raw.Length == 0) return dirs;
        foreach (string entry in raw.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = entry.Trim();
            if (trimmed.Length == 0) continue;
            try
            {
                if (!Directory.Exists(trimmed)) continue;
                string resolved = NativeMethods.ResolveExistingPath(trimmed);
                if (!dirs.Contains(resolved, PathComparer)) dirs.Add(resolved);
            }
            catch { }
        }
        return dirs;
    }

    private static void AddMacPwaRootWithLocalizedSubdirs(List<string> roots, string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
        try
        {
            string resolved = NativeMethods.ResolveExistingPath(dir);
            if (!roots.Contains(resolved, PathComparer)) roots.Add(resolved);
            foreach (string sub in Directory.EnumerateDirectories(resolved, "*Apps.localized"))
            {
                try
                {
                    string subResolved = NativeMethods.ResolveExistingPath(sub);
                    if (!roots.Contains(subResolved, PathComparer)) roots.Add(subResolved);
                }
                catch { }
            }
        }
        catch { }
    }

    private static MacTakomaPwa FindBestTakomaPwaMac(bool testMode)
    {
        var testDirs = GetConfiguredTestTakomaAppDirsMac();
        // Keep opener unit tests isolated from whatever PWAs are installed on the developer's Mac.
        if (testMode && testDirs.Count == 0) return null;

        var candidates = new Dictionary<string, MacTakomaPwa>(PathComparer);
        try
        {
            const uint procUidOnly = 4;
            int bytes = ListMacPids(procUidOnly, MacUid(), null, 0);
            if (bytes > 0)
            {
                var pids = new int[bytes / sizeof(int) + 128];
                int count = ListMacPids(procUidOnly, MacUid(), pids, pids.Length * sizeof(int)) / sizeof(int);
                for (int i = 0; i < count; i++)
                {
                    var proc = InspectMacProcess(pids[i]);
                    if (proc == null || !IsCandidateTakomaPwaExecutableMac(proc.Executable)) continue;
                    string bundlePath = TryGetEnclosingAppBundleMac(proc.Executable);
                    if (bundlePath.Length == 0) continue;
                    if (testMode)
                    {
                        string resolved;
                        try { resolved = NativeMethods.ResolveExistingPath(bundlePath); }
                        catch { continue; }
                        if (!testDirs.Any(d => Within(resolved, d))) continue;
                    }
                    var pwa = TryInspectTakomaPwaBundleMac(bundlePath, running: true);
                    if (pwa != null) candidates[pwa.BundlePath] = pwa;
                }
            }
        }
        catch (Exception ex)
        {
            LogWarn("检测运行中的 Takoma 应用失败：" + ex.Message);
        }

        var searchRoots = new List<string>();
        if (testMode)
        {
            foreach (string d in testDirs) AddMacPwaRootWithLocalizedSubdirs(searchRoots, d);
        }
        else
        {
            AddMacPwaRootWithLocalizedSubdirs(searchRoots, "/Applications");
            AddMacPwaRootWithLocalizedSubdirs(searchRoots, Path.Combine(UserHome, "Applications"));
        }

        foreach (string root in searchRoots)
        {
            IEnumerable<string> apps;
            try { apps = Directory.EnumerateDirectories(root, "*.app"); }
            catch { continue; }
            foreach (string appDir in apps)
            {
                string resolved;
                try { resolved = NativeMethods.ResolveExistingPath(appDir); }
                catch { continue; }
                if (candidates.TryGetValue(resolved, out var existing) && existing.Running) continue;
                var pwa = TryInspectTakomaPwaBundleMac(resolved, running: false);
                if (pwa != null) candidates[pwa.BundlePath] = pwa;
            }
        }

        return candidates.Values
            .OrderByDescending(c => c.Running)
            .ThenByDescending(c => c.Tier)
            .ThenByDescending(c => c.IsStaging)
            .ThenBy(c => c.BundlePath, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static bool TryOpenOrFocusTakomaPwaMac(MacTakomaPwa pwa, string testOpener, out MacTakomaNavResult nav)
    {
        nav = null;
        if (pwa == null) return false;

        if (!string.IsNullOrEmpty(testOpener))
        {
            string action = pwa.Running ? "focus_app" : "open_app";
            bool ok = RunTakomaSubprocess(testOpener, new[] { action, pwa.BundlePath }, TakomaOpenTimeoutMs,
                out int code, out _, out string stderr, out bool timedOut);
            if (ok && code == 0)
            {
                nav = new MacTakomaNavResult
                {
                    Focused = pwa.Running,
                    Opened = !pwa.Running,
                    Browser = pwa.DisplayName,
                    TargetKind = "pwa",
                    TargetMatch = pwa.BundlePath,
                    FocusStatus = pwa.Running ? "focused_pwa" : "opened_pwa",
                };
                return true;
            }
            string detail = timedOut ? "超时" : (stderr.Length > 0 ? stderr : "退出码 " + code);
            LogWarn("打开 Takoma 应用失败，回退到浏览器：" + detail);
            return false;
        }

        var openArgs = new List<string>();
        if (Environment.GetEnvironmentVariable("KOKOMI_DESKTOP_BACKGROUND") == "1") openArgs.Add("-g");
        openArgs.Add("-a");
        openArgs.Add(pwa.BundlePath);
        bool completed = RunTakomaSubprocess("/usr/bin/open", openArgs.ToArray(), TakomaOpenTimeoutMs,
            out int openCode, out _, out string openErr, out bool openTimedOut);
        if (completed && openCode == 0)
        {
            nav = new MacTakomaNavResult
            {
                Focused = pwa.Running,
                Opened = !pwa.Running,
                Browser = pwa.DisplayName,
                TargetKind = "pwa",
                TargetMatch = pwa.BundlePath,
                FocusStatus = pwa.Running ? "focused_pwa" : "opened_pwa",
            };
            return true;
        }
        string errText = openTimedOut ? "超时" : (openErr.Length > 0 ? openErr : "退出码 " + openCode);
        LogWarn("打开 Takoma 应用失败，回退到浏览器：" + errText);
        return false;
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
        sb.AppendLine("on takomaUrlTier(u)");
        sb.AppendLine("  if u is missing value then return 0");
        sb.AppendLine("  set s to u as text");
        sb.AppendLine("  repeat with h in {\"https://staging.takoma.app\", \"https://takoma.app\", \"https://www.takoma.app\"}");
        sb.AppendLine("    set hText to h as text");
        sb.AppendLine("    set imgPrefix to hText & \"/image\"");
        sb.AppendLine("    if s starts with imgPrefix then");
        sb.AppendLine("      if (length of s) is (length of imgPrefix) then return 2");
        sb.AppendLine("      set nextCh to character ((length of imgPrefix) + 1) of s");
        sb.AppendLine("      if nextCh is \"/\" or nextCh is \"?\" or nextCh is \"#\" then return 2");
        sb.AppendLine("    end if");
        sb.AppendLine("    if s is hText or s is (hText & \"/\") then return 1");
        sb.AppendLine("    if s starts with (hText & \"/?\") or s starts with (hText & \"/#\") then return 1");
        sb.AppendLine("  end repeat");
        sb.AppendLine("  return 0");
        sb.AppendLine("end takomaUrlTier");
        sb.AppendLine("set deniedAny to false");
        sb.AppendLine("set lastErr to \"\"");

        foreach (var b in browsers)
        {
            sb.AppendLine("try");
            sb.AppendLine("  tell application \"" + b.AppName + "\"");
            sb.AppendLine("    set bestScore to -1");
            sb.AppendLine("    set bestWin to missing value");
            sb.AppendLine("    set bestTab to missing value");
            sb.AppendLine("    set bestTabIdx to 0");
            sb.AppendLine("    set winIdx to 0");
            sb.AppendLine("    repeat with w in windows");
            sb.AppendLine("      set winIdx to winIdx + 1");
            sb.AppendLine("      try");
            if (b.Kind == "chromium")
            {
                sb.AppendLine("        set curIdx to 0");
                sb.AppendLine("        try");
                sb.AppendLine("          set curIdx to active tab index of w");
                sb.AppendLine("        end try");
                sb.AppendLine("        set wIdx to winIdx");
                sb.AppendLine("        try");
                sb.AppendLine("          set wIdx to index of w");
                sb.AppendLine("        end try");
                sb.AppendLine("        set tabIdx to 0");
                sb.AppendLine("        repeat with t in tabs of w");
                sb.AppendLine("          set tabIdx to tabIdx + 1");
                sb.AppendLine("          set tabUrl to missing value");
                sb.AppendLine("          try");
                sb.AppendLine("            set tabUrl to URL of t");
                sb.AppendLine("          end try");
                sb.AppendLine("          set tier to my takomaUrlTier(tabUrl)");
                sb.AppendLine("          if tier > 0 then");
                sb.AppendLine("            set sc to tier * 100");
                sb.AppendLine("            if wIdx is 1 then set sc to sc + 20");
                sb.AppendLine("            if tabIdx is curIdx then set sc to sc + 10");
                sb.AppendLine("            if sc > bestScore then");
                sb.AppendLine("              set bestScore to sc");
                sb.AppendLine("              set bestWin to w");
                sb.AppendLine("              set bestTabIdx to tabIdx");
                sb.AppendLine("            end if");
                sb.AppendLine("          end if");
                sb.AppendLine("        end repeat");
            }
            else if (b.Kind == "safari")
            {
                sb.AppendLine("        set curIdx to 0");
                sb.AppendLine("        try");
                sb.AppendLine("          set curIdx to index of current tab of w");
                sb.AppendLine("        end try");
                sb.AppendLine("        set wIdx to winIdx");
                sb.AppendLine("        try");
                sb.AppendLine("          set wIdx to index of w");
                sb.AppendLine("        end try");
                sb.AppendLine("        set tabIdx to 0");
                sb.AppendLine("        repeat with t in tabs of w");
                sb.AppendLine("          set tabIdx to tabIdx + 1");
                sb.AppendLine("          set tabUrl to missing value");
                sb.AppendLine("          try");
                sb.AppendLine("            set tabUrl to URL of t");
                sb.AppendLine("          end try");
                sb.AppendLine("          set tier to my takomaUrlTier(tabUrl)");
                sb.AppendLine("          if tier > 0 then");
                sb.AppendLine("            set sc to tier * 100");
                sb.AppendLine("            if wIdx is 1 then set sc to sc + 20");
                sb.AppendLine("            if tabIdx is curIdx then set sc to sc + 10");
                sb.AppendLine("            if sc > bestScore then");
                sb.AppendLine("              set bestScore to sc");
                sb.AppendLine("              set bestWin to w");
                sb.AppendLine("              set bestTab to t");
                sb.AppendLine("            end if");
                sb.AppendLine("          end if");
                sb.AppendLine("        end repeat");
            }
            else if (b.Kind == "arc")
            {
                sb.AppendLine("        set wIdx to winIdx");
                sb.AppendLine("        try");
                sb.AppendLine("          set wIdx to index of w");
                sb.AppendLine("        end try");
                sb.AppendLine("        repeat with t in tabs of w");
                sb.AppendLine("          set tabUrl to missing value");
                sb.AppendLine("          try");
                sb.AppendLine("            set tabUrl to URL of t");
                sb.AppendLine("          end try");
                sb.AppendLine("          set tier to my takomaUrlTier(tabUrl)");
                sb.AppendLine("          if tier > 0 then");
                sb.AppendLine("            set sc to tier * 100");
                sb.AppendLine("            if wIdx is 1 then set sc to sc + 20");
                sb.AppendLine("            if sc > bestScore then");
                sb.AppendLine("              set bestScore to sc");
                sb.AppendLine("              set bestWin to w");
                sb.AppendLine("              set bestTab to t");
                sb.AppendLine("            end if");
                sb.AppendLine("          end if");
                sb.AppendLine("        end repeat");
            }
            sb.AppendLine("      end try");
            sb.AppendLine("    end repeat");
            sb.AppendLine("    if bestWin is not missing value then");
            if (b.Kind == "chromium")
            {
                sb.AppendLine("      set active tab index of bestWin to bestTabIdx");
                sb.AppendLine("      try");
                sb.AppendLine("        if minimized of bestWin then set minimized of bestWin to false");
                sb.AppendLine("      end try");
            }
            else if (b.Kind == "safari")
            {
                sb.AppendLine("      set current tab of bestWin to bestTab");
                sb.AppendLine("      try");
                sb.AppendLine("        if miniaturized of bestWin then set miniaturized of bestWin to false");
                sb.AppendLine("      end try");
            }
            else if (b.Kind == "arc")
            {
                sb.AppendLine("      select bestTab");
                sb.AppendLine("      try");
                sb.AppendLine("        if minimized of bestWin then set minimized of bestWin to false");
                sb.AppendLine("      end try");
            }
            sb.AppendLine("      try");
            sb.AppendLine("        set index of bestWin to 1");
            sb.AppendLine("      end try");
            sb.AppendLine("      activate");
            sb.AppendLine("      return \"focused|\" & \"" + b.AppName + "\"");
            sb.AppendLine("    end if");
            sb.AppendLine("  end tell");
            sb.AppendLine("on error errMsg number errNum");
            sb.AppendLine("  if errNum is -1743 then");
            sb.AppendLine("    set deniedAny to true");
            sb.AppendLine("  else if lastErr is \"\" then");
            sb.AppendLine("    set lastErr to \"" + b.AppName + " (\" & (errNum as text) & \"): \" & errMsg");
            sb.AppendLine("  end if");
            sb.AppendLine("end try");
        }
        sb.AppendLine("if deniedAny then return \"denied\"");
        sb.AppendLine("if lastErr is not \"\" then return \"error|\" & lastErr");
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

    private static string ResolveMacTakomaBrowserMarker(string browserName)
    {
        if (string.IsNullOrWhiteSpace(browserName)) return "";
        var hit = MacTakomaBrowsers.FirstOrDefault(b => string.Equals(b.AppName, browserName, StringComparison.OrdinalIgnoreCase));
        return hit != null ? hit.AppBundleMarker : "";
    }

    private static MacTakomaNavResult FocusOrOpenTakomaMac()
    {
        var nav = new MacTakomaNavResult();
        string testOpener = (Environment.GetEnvironmentVariable("KOKOMI_TEST_TAKOMA_OPENER") ?? "").Trim();

        var pwa = FindBestTakomaPwaMac(testMode: testOpener.Length > 0);
        if (TryOpenOrFocusTakomaPwaMac(pwa, testOpener, out var pwaNav))
            return pwaNav;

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
                            string marker = ResolveMacTakomaBrowserMarker(browser);
                            nav.TargetKind = marker.Length > 0 ? "browser" : "any_browser";
                            nav.TargetMatch = marker.Length > 0 ? marker : browser;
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
                nav.TargetKind = "any_browser";
                nav.TargetMatch = "";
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
            else if (completed && code == 0 && stdout.StartsWith("focused|", StringComparison.Ordinal))
            {
                nav.Focused = true;
                nav.Browser = stdout.Substring("focused|".Length).Trim();
                string marker = ResolveMacTakomaBrowserMarker(nav.Browser);
                nav.TargetKind = marker.Length > 0 ? "browser" : "any_browser";
                nav.TargetMatch = marker;
                nav.FocusStatus = "focused";
                TryRememberMacTakomaBrowser(nav.Browser);
                return nav;
            }
            else if (completed && stdout.StartsWith("error|", StringComparison.Ordinal))
            {
                nav.FocusStatus = "error";
                LogWarn("Takoma 浏览器标签检测出错，回退为打开 Takoma 网页：" + stdout.Substring("error|".Length).Trim());
            }
            else if (!completed || code != 0)
            {
                nav.FocusStatus = "error";
                if (!string.IsNullOrWhiteSpace(stderr))
                    LogWarn("Takoma 浏览器标签检测失败，回退为打开 Takoma 网页：" + stderr);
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
                nav.TargetKind = "browser";
                nav.TargetMatch = ResolveMacTakomaBrowserMarker(preferred);
            }
            else
            {
                nav.TargetKind = "any_browser";
                nav.TargetMatch = "";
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

    private static void TryAutoPasteToTakomaMac(
        MacTakomaNavResult nav,
        long expectedChangeCount,
        string testOpener,
        out bool pasted,
        out bool accessibilityGranted,
        out bool clipboardStillIntact,
        out string pasteReason)
    {
        pasted = false;
        accessibilityGranted = false;
        clipboardStillIntact = true;
        pasteReason = "";

        if (!string.IsNullOrEmpty(testOpener))
        {
            bool completed = RunTakomaSubprocess(
                testOpener,
                new[] { "paste", nav.TargetKind ?? "", nav.TargetMatch ?? "", nav.Opened ? "1" : "0", expectedChangeCount.ToString() },
                5000,
                out int code, out string stdout, out _, out bool timedOut);
            if (!completed || timedOut || code != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                pasteReason = "accessibility_denied";
                return;
            }
            try
            {
                var obj = NewJson().DeserializeObject(stdout) as Dictionary<string, object>;
                if (obj == null)
                {
                    pasteReason = "accessibility_denied";
                    return;
                }
                if (obj.TryGetValue("trusted", out object to) && to is bool tb) accessibilityGranted = tb;
                if (obj.TryGetValue("pasted", out object po) && po is bool pb) pasted = pb;
                if (obj.TryGetValue("clipboard_intact", out object co) && co is bool cb) clipboardStillIntact = cb;
                if (obj.TryGetValue("reason", out object ro) && ro != null) pasteReason = ro.ToString() ?? "";
                if (!accessibilityGranted && pasteReason.Length == 0) pasteReason = "accessibility_denied";
            }
            catch
            {
                pasteReason = "accessibility_denied";
            }
            return;
        }

        if (Environment.GetEnvironmentVariable("KOKOMI_DESKTOP_BACKGROUND") == "1" || string.IsNullOrEmpty(nav.TargetKind))
        {
            pasteReason = "background_mode";
            return;
        }

        bool shouldPrompt = !_macAccessibilityPromptedOnce;
        try
        {
            string raw = RunDesktopBridge(
                16000,
                "paste-to-app",
                nav.TargetKind,
                nav.TargetMatch ?? "",
                nav.Opened ? "1" : "0",
                expectedChangeCount.ToString(),
                shouldPrompt ? "1" : "0");
            var obj = string.IsNullOrWhiteSpace(raw) ? null : NewJson().DeserializeObject(raw) as Dictionary<string, object>;
            if (obj != null)
            {
                if (obj.TryGetValue("trusted", out object to) && to is bool tb) accessibilityGranted = tb;
                if (obj.TryGetValue("pasted", out object po) && po is bool pb) pasted = pb;
                if (obj.TryGetValue("clipboard_intact", out object co) && co is bool cb) clipboardStillIntact = cb;
                if (obj.TryGetValue("reason", out object ro) && ro != null) pasteReason = ro.ToString() ?? "";
            }
            if (!accessibilityGranted && shouldPrompt) _macAccessibilityPromptedOnce = true;
        }
        catch (Exception ex)
        {
            pasteReason = "bridge_error";
            LogWarn("Takoma 自动粘贴失败：" + ex.Message);
        }
    }

    private static void TryShowMacTakomaHud(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        if (Environment.GetEnvironmentVariable("KOKOMI_DESKTOP_BACKGROUND") == "1") return;
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KOKOMI_TEST_TAKOMA_OPENER"))) return;
        try
        {
            string bridge = Path.Combine(AppDir, "Kokomi.DesktopBridge");
            if (!File.Exists(bridge)) return;
            var psi = new ProcessStartInfo(bridge) { UseShellExecute = false };
            psi.ArgumentList.Add("hud");
            psi.ArgumentList.Add(message);
            using var p = Process.Start(psi);
        }
        catch { }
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
            string actionDesc = nav.FocusStatus == "focused_pwa" ? "切到 Takoma 应用（" + nav.Browser + "）"
                : nav.FocusStatus == "opened_pwa" ? "打开 Takoma 应用（" + nav.Browser + "）"
                : nav.Focused ? "切到 " + nav.Browser
                : nav.Opened ? "浏览器新开（" + nav.FocusStatus + "）"
                : "失败：" + error;
            LogInfo("打开 Takoma：" + actionDesc);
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
            string testOpener = (Environment.GetEnvironmentVariable("KOKOMI_TEST_TAKOMA_OPENER") ?? "").Trim();
            var copyRes = CopyResolvedRecordToClipboardMac(rec, out long expectedChangeCount, out string copiedFilePath, preferMetadataPngFile: true);
            if (copyRes.TryGetValue("error", out object copyErrObj) && copyErrObj != null && !string.IsNullOrEmpty(copyErrObj.ToString()))
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "copied", false },
                    { "focused", false },
                    { "opened", false },
                    { "pasted", false },
                    { "accessibility_granted", false },
                    { "clipboard_intact", false },
                    { "browser", "" },
                    { "hint", "" },
                    { "error", copyErrObj.ToString() }
                };
            }

            var nav = FocusOrOpenTakomaMac();

            bool pasted = false;
            bool accessibilityGranted = false;
            bool pasteClipboardIntact = true;
            string pasteReason = "";
            if (nav.Focused || nav.Opened)
            {
                TryAutoPasteToTakomaMac(
                    nav, expectedChangeCount, testOpener,
                    out pasted, out accessibilityGranted, out pasteClipboardIntact, out pasteReason);
            }

            // Re-read pasteboard state after focus/open/paste to verify clipboard was not overwritten mid-operation.
            bool clipboardIntact = false;
            if (expectedChangeCount >= 0 && TryReadPasteboardStateMac(out long actualChangeCount, out bool hasPng, out string actualPath))
            {
                clipboardIntact = pasteClipboardIntact && actualChangeCount == expectedChangeCount && hasPng && PathsEqualMac(actualPath, copiedFilePath);
            }

            string targetLabel = nav.FocusStatus == "focused_pwa" || nav.FocusStatus == "opened_pwa"
                ? "Takoma 应用（" + (nav.Browser.Length > 0 ? nav.Browser : "Takoma") + "）"
                : ((nav.Browser.Length > 0 ? nav.Browser : "浏览器") + " 中的 Takoma");

            string hint;
            string reason;
            if (!clipboardIntact)
            {
                hint = "剪贴板在切换期间已被其他程序改动，请重新点击导入后在 Takoma 页面按 ⌘V";
                reason = "剪贴板内容已变化";
            }
            else if (pasted)
            {
                hint = "已复制图片并自动导入到 " + targetLabel;
                reason = "";
            }
            else if (nav.Focused || nav.Opened)
            {
                if (!accessibilityGranted)
                {
                    TryShowMacTakomaHud("已复制图片，按 ⌘V 即可导入 Takoma（开启辅助功能可自动粘贴）");
                    string fallbackNote = nav.Opened && nav.FocusStatus == "denied" ? "（未授予浏览器自动化权限）"
                        : nav.Opened && nav.FocusStatus == "timeout" ? "（检测已开标签超时）"
                        : "";
                    hint = "已复制图片并" + (nav.Focused ? "切到 " : "打开 ") + targetLabel + fallbackNote + "，请按 ⌘V 粘贴导入（开启「辅助功能」权限后可自动导入）";
                    reason = "未授予辅助功能权限，请按 ⌘V 粘贴";
                }
                else
                {
                    TryShowMacTakomaHud("已复制图片，请在 Takoma 页面准备好后按 ⌘V 导入");
                    hint = pasteReason == "page_not_ready" ? "Takoma 页面还在加载或尚未登录，请在进入生图页后按 ⌘V 粘贴导入"
                        : pasteReason == "focus_lost" ? "窗口焦点已切离 Takoma，请切回后按 ⌘V 粘贴导入"
                        : "已复制图片，请在 Takoma 中按 ⌘V 粘贴导入";
                    reason = hint;
                }
            }
            else
            {
                hint = "图片已复制到剪贴板，请手动打开 Takoma 后按 ⌘V 粘贴导入";
                reason = nav.OpenError.Length > 0 ? nav.OpenError : "未能自动切换或打开 Takoma";
            }

            string error = (nav.Focused || nav.Opened) ? "" : nav.OpenError;
            LogInfo("导入到 Takoma（macOS）：" + rec.name + " copied=true focused=" + nav.Focused + " opened=" + nav.Opened +
                    " pasted=" + pasted + " trusted=" + accessibilityGranted + " intact=" + clipboardIntact +
                    " status=" + nav.FocusStatus + (string.IsNullOrEmpty(pasteReason) ? "" : " reason=" + pasteReason) +
                    "（" + sw.ElapsedMilliseconds + "ms）");
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "copied", true },
                { "focused", nav.Focused },
                { "opened", nav.Opened },
                { "pasted", pasted },
                { "accessibility_granted", accessibilityGranted },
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
