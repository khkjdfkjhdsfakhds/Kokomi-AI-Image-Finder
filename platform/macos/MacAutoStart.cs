using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private const string DefaultMacLaunchAgentLabel = "io.github.khkjdfkjhdsfakhds.kokomi-image-finder";
    private const string InstalledMacApplicationsPrefix = "/Applications/";
    private static readonly object MacAutoStartLock = new();

    private sealed class LaunchAgentPlistState
    {
        public bool Exists;
        public string PlistPath = "";
        public string Label = "";
        public string TargetPath = "";
        public List<string> ProgramArguments = new();
        public bool RunAtLoad;
        public bool TargetValid;
        public bool ParseError;
    }

    private static string ResolveMacLaunchAgentsDir(out bool isTestIsolated)
    {
        string testDir = (Environment.GetEnvironmentVariable("KOKOMI_TEST_LAUNCHAGENTS_DIR") ?? "").Trim();
        if (testDir.Length > 0 && Path.IsPathRooted(testDir))
        {
            isTestIsolated = true;
            return Path.GetFullPath(testDir);
        }
        isTestIsolated = false;
        return Path.Combine(UserHome, "Library", "LaunchAgents");
    }

    private static string ResolveMacLaunchAgentLabel()
    {
        string testLabel = (Environment.GetEnvironmentVariable("KOKOMI_TEST_LAUNCHAGENT_LABEL") ?? "").Trim();
        return testLabel.Length > 0 ? testLabel : DefaultMacLaunchAgentLabel;
    }

    private static string ResolveCurrentMacAppBundlePath()
    {
        string overrideBundle = (Environment.GetEnvironmentVariable("KOKOMI_TEST_APP_BUNDLE_PATH") ?? "").Trim();
        if (overrideBundle.Length > 0)
            return TrimDirectoryEnd(overrideBundle);

        string cur = AppDir;
        while (!string.IsNullOrEmpty(cur))
        {
            string trimmed = TrimDirectoryEnd(cur);
            if (trimmed.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                return trimmed;
            string parent = Path.GetDirectoryName(trimmed);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, trimmed, StringComparison.Ordinal))
                break;
            cur = parent;
        }
        return "";
    }

    private static bool IsValidKokomiAppBundleMac(string bundlePath, out string menuExecutable)
    {
        menuExecutable = "";
        if (string.IsNullOrWhiteSpace(bundlePath) || !Path.IsPathRooted(bundlePath)) return false;
        string trimmed = TrimDirectoryEnd(bundlePath.Trim());
        if (!trimmed.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) return false;
        if (!Directory.Exists(trimmed)) return false;
        string infoPlist = Path.Combine(trimmed, "Contents", "Info.plist");
        string exe = Path.Combine(trimmed, "Contents", "MacOS", "KokomiMenu");
        if (!File.Exists(infoPlist) || !File.Exists(exe)) return false;
        try
        {
            menuExecutable = NativeMethods.ResolveExistingPath(exe);
        }
        catch (IOException)
        {
            menuExecutable = Path.GetFullPath(exe);
        }
        return File.Exists(menuExecutable);
    }

    private static bool IsValidLaunchAgentTargetMac(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || !Path.IsPathRooted(targetPath)) return false;
        if (!File.Exists(targetPath)) return false;
        // If pointing inside a .app bundle, verify the enclosing .app still has Contents/Info.plist.
        string cur = Path.GetDirectoryName(targetPath);
        while (!string.IsNullOrEmpty(cur))
        {
            string trimmed = TrimDirectoryEnd(cur);
            if (trimmed.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                return File.Exists(Path.Combine(trimmed, "Contents", "Info.plist"));
            string parent = Path.GetDirectoryName(trimmed);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, trimmed, StringComparison.Ordinal))
                break;
            cur = parent;
        }
        return true;
    }

    private static bool IsInstalledApplicationsPathMac(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string p = path.Trim();
        if (p.StartsWith(InstalledMacApplicationsPrefix, StringComparison.OrdinalIgnoreCase))
            return true;
        string userApps = Path.Combine(UserHome, "Applications") + Path.DirectorySeparatorChar;
        if (p.StartsWith(userApps, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static bool IsTransientDevOrWorktreeBundleMac(string bundlePath)
    {
        if (_devMode) return true;
        if (string.IsNullOrWhiteSpace(bundlePath)) return true;

        var candidates = new List<string> { bundlePath.Trim() };
        try
        {
            if (Directory.Exists(bundlePath))
            {
                string resolved = NativeMethods.ResolveExistingPath(bundlePath);
                if (!string.IsNullOrEmpty(resolved) && !string.Equals(resolved, bundlePath, StringComparison.Ordinal))
                    candidates.Add(resolved);
            }
        }
        catch (IOException) { }

        foreach (string raw in candidates)
        {
            string p = raw.Replace('\\', '/');
            if (p.StartsWith("/tmp/", StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith("/private/tmp/", StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith("/var/folders/", StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith("/private/var/folders/", StringComparison.OrdinalIgnoreCase))
                return true;
            if (p.IndexOf("/worktrees/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                p.IndexOf("/.git/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                p.IndexOf("/dist/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                p.IndexOf("/bin/Debug/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                p.IndexOf("/bin/Release/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                p.IndexOf("/obj/", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    private static string CheckAutoStartWriteGuardMac(LaunchAgentPlistState existing, string currentBundle, bool isTestIsolated)
    {
        // Rule 1: ALWAYS protect an existing LaunchAgent targeting an installed /Applications or ~/Applications app
        // from being overwritten or deleted by --dev, temp, worktree, or build-output bundles.
        if (existing.Exists && IsInstalledApplicationsPathMac(existing.TargetPath))
        {
            if (IsTransientDevOrWorktreeBundleMac(currentBundle) || !IsInstalledApplicationsPathMac(currentBundle))
            {
                return "当前运行的是开发、临时或构建目录版本，已阻止覆盖「应用程序」中已安装版本的开机启动项。请从正式安装的应用设置。";
            }
        }
        // Rule 2: Outside isolated test directories, never let --dev / temp / worktree / build-output bundles
        // write into the user's real ~/Library/LaunchAgents.
        if (!isTestIsolated && IsTransientDevOrWorktreeBundleMac(currentBundle))
        {
            return "当前运行的是开发、临时或构建目录版本，不能修改系统开机启动项。请将应用放入「应用程序」文件夹后再设置。";
        }
        return null;
    }

    private static LaunchAgentPlistState ReadLaunchAgentPlistMac()
    {
        string dir = ResolveMacLaunchAgentsDir(out _);
        string label = ResolveMacLaunchAgentLabel();
        string plistPath = Path.Combine(dir, label + ".plist");
        var state = new LaunchAgentPlistState
        {
            PlistPath = plistPath,
            Label = label,
            Exists = File.Exists(plistPath)
        };
        if (!state.Exists) return state;

        try
        {
            string xmlText = ReadPlistAsXmlMac(plistPath);
            if (string.IsNullOrWhiteSpace(xmlText))
            {
                state.ParseError = true;
                return state;
            }
            var doc = XDocument.Parse(xmlText, LoadOptions.None);
            var dict = doc.Root?.Element("dict");
            if (dict == null)
            {
                state.ParseError = true;
                return state;
            }
            var nodes = dict.Elements().ToList();
            for (int i = 0; i + 1 < nodes.Count; i++)
            {
                if (nodes[i].Name.LocalName != "key") continue;
                string key = nodes[i].Value;
                XElement val = nodes[i + 1];
                i++;
                if (key == "Label" && val.Name.LocalName == "string")
                    state.Label = val.Value ?? label;
                else if (key == "RunAtLoad")
                    state.RunAtLoad = val.Name.LocalName == "true";
                else if (key == "Program" && val.Name.LocalName == "string" && state.ProgramArguments.Count == 0)
                    state.TargetPath = val.Value ?? "";
                else if (key == "ProgramArguments" && val.Name.LocalName == "array")
                {
                    state.ProgramArguments = val.Elements("string").Select(e => e.Value ?? "").ToList();
                    if (state.ProgramArguments.Count > 0)
                        state.TargetPath = state.ProgramArguments[0];
                }
            }
            state.TargetValid = IsValidLaunchAgentTargetMac(state.TargetPath);
        }
        catch (Exception ex)
        {
            state.ParseError = true;
            LogWarn("读取 LaunchAgent 配置文件失败：" + ex.Message);
        }
        return state;
    }

    private static string ReadPlistAsXmlMac(string plistPath)
    {
        byte[] raw = File.ReadAllBytes(plistPath);
        if (raw.Length >= 6 &&
            raw[0] == (byte)'b' && raw[1] == (byte)'p' && raw[2] == (byte)'l' &&
            raw[3] == (byte)'i' && raw[4] == (byte)'s' && raw[5] == (byte)'t')
        {
            return RunDesktopProcess("/usr/bin/plutil", 5000, "-convert", "xml1", "-o", "-", "--", plistPath);
        }
        string text = Encoding.UTF8.GetString(raw);
        if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
        return text;
    }

    private static string BuildLaunchAgentPlistXmlMac(string label, string executablePath)
    {
        var sb = new StringBuilder();
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = true,
            IndentChars = "\t",
            NewLineChars = "\n",
            OmitXmlDeclaration = true
        };
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
        using (var writer = XmlWriter.Create(sb, settings))
        {
            writer.WriteStartElement("plist");
            writer.WriteAttributeString("version", "1.0");
            writer.WriteStartElement("dict");

            writer.WriteElementString("key", "Label");
            writer.WriteElementString("string", label);

            writer.WriteElementString("key", "ProgramArguments");
            writer.WriteStartElement("array");
            writer.WriteElementString("string", executablePath);
            writer.WriteElementString("string", "--no-browser");
            writer.WriteElementString("string", "--autostart");
            writer.WriteEndElement();

            writer.WriteElementString("key", "RunAtLoad");
            writer.WriteStartElement("true");
            writer.WriteEndElement();

            writer.WriteElementString("key", "ProcessType");
            writer.WriteElementString("string", "Interactive");

            writer.WriteEndElement();
            writer.WriteEndElement();
        }
        sb.Append('\n');
        return sb.ToString();
    }

    private static void WriteLaunchAgentPlistAtomicMac(string plistPath, string xmlContent)
    {
        string dir = Path.GetDirectoryName(plistPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (NativeMethods.IsSymlinkPath(plistPath))
            throw new IOException("启动项文件为符号链接，已拒绝写入。");
        string tmp = plistPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, xmlContent, new UTF8Encoding(false));
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            ReplaceFileAtomic(tmp, plistPath, false);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }
    }

    internal static bool IsAutoStartOn()
    {
        lock (MacAutoStartLock)
        {
            var plist = ReadLaunchAgentPlistMac();
            bool? desired;
            lock (_configLock) { desired = _config.autostart_enabled; }
            return desired.HasValue ? desired.Value : (plist.Exists && plist.TargetValid);
        }
    }

    private static Dictionary<string, object> BuildMacAutoStartPayload(LaunchAgentPlistState plist, string error, bool refused)
    {
        bool? desired;
        lock (_configLock) { desired = _config.autostart_enabled; }
        bool enabled = desired.HasValue ? desired.Value : plist.Exists;
        string currentBundle = ResolveCurrentMacAppBundlePath();
        ResolveMacLaunchAgentsDir(out bool isTestIsolated);
        bool canManage = CheckAutoStartWriteGuardMac(plist, currentBundle, isTestIsolated) == null &&
                         IsValidKokomiAppBundleMac(currentBundle, out _);

        var d = new Dictionary<string, object>
        {
            { "ok", string.IsNullOrEmpty(error) },
            { "enabled", enabled },
            { "plist_exists", plist.Exists },
            { "target_path", plist.Exists ? (plist.TargetPath ?? "") : "" },
            { "target_valid", plist.Exists && plist.TargetValid },
            { "label", plist.Label },
            { "plist_path", plist.PlistPath },
            { "can_manage", canManage }
        };
        if (refused) d["refused"] = true;
        if (!string.IsNullOrEmpty(error)) d["error"] = error;
        return d;
    }

    private static Dictionary<string, object> AutoStartStatus(string error)
    {
        lock (MacAutoStartLock)
        {
            return BuildMacAutoStartPayload(ReadLaunchAgentPlistMac(), error, false);
        }
    }

    private static Dictionary<string, object> SetAutoStartAndStatus(bool on)
    {
        lock (MacAutoStartLock)
        {
            ResolveMacLaunchAgentsDir(out bool isTestIsolated);
            string currentBundle = ResolveCurrentMacAppBundlePath();
            var existing = ReadLaunchAgentPlistMac();
            string guardErr = CheckAutoStartWriteGuardMac(existing, currentBundle, isTestIsolated);
            if (guardErr != null)
            {
                LogWarn("拒绝修改开机启动项：" + guardErr);
                return BuildMacAutoStartPayload(existing, guardErr, true);
            }

            if (on)
            {
                if (!IsValidKokomiAppBundleMac(currentBundle, out string menuExe))
                {
                    string err = "未找到有效的应用包（KokomiMenu），请从正式安装的 .app 应用开启开机启动。";
                    LogWarn("开启开机自动启动失败：" + err);
                    return BuildMacAutoStartPayload(existing, err, true);
                }
                try
                {
                    string label = ResolveMacLaunchAgentLabel();
                    string xml = BuildLaunchAgentPlistXmlMac(label, menuExe);
                    WriteLaunchAgentPlistAtomicMac(existing.PlistPath, xml);
                    lock (_configLock) { _config.autostart_enabled = true; }
                    SaveConfig();
                    LogInfo("开机自动启动：已写入 LaunchAgent（" + menuExe + "）");
                    return BuildMacAutoStartPayload(ReadLaunchAgentPlistMac(), null, false);
                }
                catch (Exception ex)
                {
                    LogWarn("写入 LaunchAgent 失败：" + ex.Message);
                    return BuildMacAutoStartPayload(ReadLaunchAgentPlistMac(), "设置开机启动失败：" + ex.Message, false);
                }
            }
            else
            {
                try
                {
                    if (File.Exists(existing.PlistPath))
                    {
                        if (NativeMethods.IsSymlinkPath(existing.PlistPath))
                            return BuildMacAutoStartPayload(existing, "启动项文件为符号链接，已拒绝删除。", true);
                        File.Delete(existing.PlistPath);
                    }
                    lock (_configLock) { _config.autostart_enabled = false; }
                    SaveConfig();
                    LogInfo("开机自动启动：已关闭并移除 LaunchAgent");
                    return BuildMacAutoStartPayload(ReadLaunchAgentPlistMac(), null, false);
                }
                catch (Exception ex)
                {
                    LogWarn("删除 LaunchAgent 失败：" + ex.Message);
                    return BuildMacAutoStartPayload(ReadLaunchAgentPlistMac(), "关闭开机启动失败：" + ex.Message, false);
                }
            }
        }
    }

    private static void FixAutoStartPath()
    {
        lock (MacAutoStartLock)
        {
            var existing = ReadLaunchAgentPlistMac();
            if (!existing.Exists) return;

            ResolveMacLaunchAgentsDir(out bool isTestIsolated);
            string currentBundle = ResolveCurrentMacAppBundlePath();
            if (CheckAutoStartWriteGuardMac(existing, currentBundle, isTestIsolated) != null)
                return;
            if (!IsValidKokomiAppBundleMac(currentBundle, out string curExe))
                return;

            bool hasNoBrowser = existing.ProgramArguments.Any(a => string.Equals(a, "--no-browser", StringComparison.OrdinalIgnoreCase));
            bool targetMatches = string.Equals(existing.TargetPath, curExe, StringComparison.Ordinal);
            if (targetMatches && existing.RunAtLoad && hasNoBrowser && !existing.ParseError)
                return;

            // Repair stale/moved/upgraded .app target (or outdated args for the same bundle).
            if (!existing.TargetValid || targetMatches || existing.ParseError)
            {
                try
                {
                    string label = ResolveMacLaunchAgentLabel();
                    WriteLaunchAgentPlistAtomicMac(existing.PlistPath, BuildLaunchAgentPlistXmlMac(label, curExe));
                    LogInfo("开机自动启动：已修复 LaunchAgent 指向 " + curExe);
                }
                catch (Exception ex)
                {
                    LogWarn("自动修复 LaunchAgent 路径失败：" + ex.Message);
                }
            }
        }
    }
}
