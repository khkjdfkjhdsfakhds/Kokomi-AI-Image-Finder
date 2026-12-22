using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.IO;
using System.Linq;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private static bool QceAutoControlOn => _config.qce_auto_control == true;

    // In development, QCE access requires an isolated HOME and data directory inside
    // a private fixture root. A missing or invalid port never falls back to 40653.
    private static string MacQceTestRoot()
    {
        if (!_devMode) return "";
        try
        {
            string configured = Environment.GetEnvironmentVariable("KOKOMI_QCE_TEST_ROOT") ?? "";
            if (!Path.IsPathFullyQualified(configured)) return "";
            string root = NativeMethods.ResolveExistingPath(configured);
            string temp = NativeMethods.ResolveExistingPath("/tmp");
            if (!Within(root, temp) || File.GetUnixFileMode(root) !=
                (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)) return "";
            string home = NativeMethods.ResolveExistingPath(UserHome);
            return (home == root || Within(home, root)) && Within(DataDir, root) && home != DataDir ? root : "";
        }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
        catch (ArgumentException) { return ""; }
    }

    private static bool Within(string path, string root)
        => path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static string LocalMacQcePath(string path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal)) return "";
        try
        {
            if (!_devMode) return NativeMethods.ResolveExistingPath(path);
            string root = MacQceTestRoot();
            if (root.Length == 0) return "";
            string real = NativeMethods.ResolveExistingPath(path);
            return Within(real, root) ? real : "";
        }
        catch (IOException) { return ""; }
        catch (ArgumentException) { return ""; }
    }

    private static string ResolveMacQqPath(string configured)
    {
        if (_devMode && MacQceTestRoot().Length == 0) return "";
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(configured);
        if (!_devMode)
        {
            string external = Environment.GetEnvironmentVariable("NAPCAT_QQ_PATH");
            if (!string.IsNullOrEmpty(external)) candidates.Add(external);
            candidates.Add("/Applications/QQ.app");
        }
        candidates.Add(Path.Combine(UserHome, "Applications", "QQ.app"));
        foreach (string candidate in candidates)
        {
            string path = LocalMacQcePath(candidate.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(candidate, "Contents", "MacOS", "QQ") : candidate);
            if (path.EndsWith("/Contents/MacOS/QQ", StringComparison.Ordinal) && File.Exists(path)) return path;
        }
        return "";
    }

    private static Dictionary<string, object> DescribeMacQce(QceInfo info) => new()
    {
        { "exists", info.Exists }, { "dir", info.Dir }, { "edition", info.Edition },
        { "qce_version", info.QceVersion }, { "napcat_version", info.NapcatVersion },
        { "accounts", info.Accounts }, { "qq_path_known", (info.Exists ? info.QqPath : ResolveMacQqPath("")).Length > 0 }
    };

    private static Dictionary<string, object> FindQceForUi()
    {
        var candidates = new List<Dictionary<string, object>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string path, string how)
        {
            var info = DetectQce(path);
            if (info.Edition == "unknown" || !seen.Add(info.Dir)) return;
            var entry = DescribeMacQce(info);
            entry["how"] = how;
            candidates.Add(entry);
        }

        if (!_devMode || MacQceTestRoot().Length > 0)
        {
            Add(_config.qce_dir, "当前设置");
            if (!string.IsNullOrEmpty(_config.qce_launcher_path)) Add(Path.GetDirectoryName(_config.qce_launcher_path), "旧设置");
            foreach (var proc in MacQceProcessSnapshot())
            {
                const string runtime = "/QQNapCatRuntime.app/Contents/MacOS/QQ";
                if (proc.Executable.EndsWith(runtime, StringComparison.Ordinal))
                    Add(proc.Executable[..^runtime.Length], "正在运行的 QCE");
            }
            foreach (string parent in new[] { Path.Combine(UserHome, "qce"), Path.Combine(UserHome, "Downloads"), Path.Combine(UserHome, "Applications") })
            {
                Add(parent, "常见目录");
                var local = LocalMacQcePath(parent);
                if (local.Length == 0 || !Directory.Exists(local)) continue;
                try
                {
                    foreach (string child in Directory.EnumerateDirectories(local, "NapCat-QCE-macOS-arm64*").Take(50))
                        Add(child, "常见目录");
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        return new() { { "ok", true }, { "current", _config.qce_dir ?? "" }, { "candidates", candidates },
            { "used_before", LocalMacQcePath(DefaultQceBaseDir).Length > 0 && Directory.Exists(DefaultQceBaseDir) } };
    }

    private static Dictionary<string, object> ValidateMacQceSettings(Dictionary<string, object> body)
    {
        string install = GetBodyStr(body, "qce_dir", "").Trim();
        if (install.Length > 0 && DetectQce(install).Edition != "macos")
            return new() { { "error", "请选择包含 launcher-user.sh 的 macOS QCE 文件夹。" } };
        string exports = GetBodyStr(body, "qce_export_dir", GetBodyStr(body, "export_dir", "")).Trim();
        if (exports.Length > 0 && !IsDefaultMacQceExports(exports) &&
            (!Path.IsPathFullyQualified(exports) || !Directory.Exists(_devMode && MacQceTestRoot().Length > 0
                ? LocalMacQcePath(exports) : exports)))
            return new() { { "error", "请选择存在的本地 QCE 导出目录。" } };
        return null;
    }

    private static bool IsDefaultMacQceExports(string path)
        => Path.IsPathFullyQualified(path) && NormDir(path) == NormDir(DefaultQceExportsDir);

    private static int MacQcePort
    {
        get
        {
            if (!_devMode) return QcePort;
            return MacQceTestRoot().Length > 0 &&
                int.TryParse(Environment.GetEnvironmentVariable("KOKOMI_QCE_TEST_PORT"), out int port) &&
                port >= 1024 && port <= 65535 && port != QcePort && port != QcePort + 1 && port != DefaultPort && port != Port
                ? port : 0;
        }
    }

    private static bool IsQcePortOpen(int timeoutMs)
    {
        int port = MacQcePort;
        if (port == 0) return false;
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync(IPAddress.Loopback, port).Wait(timeoutMs) && client.Connected;
        }
        catch (AggregateException) { return false; }
        catch (SocketException) { return false; }
    }

    private static string TryReadQceToken()
    {
        string path = LocalMacQcePath(Path.Combine(DefaultQceBaseDir, "security.json"));
        if (path.Length == 0) return "";
        try
        {
            using var security = JsonDocument.Parse(File.ReadAllText(path));
            if (security.RootElement.ValueKind == JsonValueKind.Object && security.RootElement.TryGetProperty("accessToken", out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString()?.Trim() ?? "";
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        return "";
    }

    private static bool MacQceIdentified(int timeoutMs)
    {
        var response = SendQceRequest("GET", "/", null, timeoutMs, MacQcePort, "");
        var data = JGet(response, "data") as IDictionary<string, object>;
        var frontend = JGet(data, "frontend") as IDictionary<string, object>;
        return QceOk(response) && JStr(data, "name") == "QQ聊天记录导出工具API" &&
            JStr(data, "version").Length > 0 && Uri.TryCreate(JStr(frontend, "url"), UriKind.Absolute, out var web) &&
            web.IsLoopback && web.AbsolutePath.TrimEnd('/') == "/qce";
    }

    private static Dictionary<string, object> MacQceApiCall(string method, string path, object body, int timeoutMs)
    {
        if (MacQcePort == 0 || !MacQceIdentified(Math.Min(1200, timeoutMs)))
            throw new IOException("本地端口未响应为 QCE。请检查 QCE 的启动状态。");
        string token = TryReadQceToken();
        if (token.Length == 0)
            throw new IOException("找不到 QCE 访问令牌。请先按 QCE 的启动说明登录。");
        return SendQceRequest(method, path, body, timeoutMs, MacQcePort, token);
    }

    private static bool MacQceOnline(Dictionary<string, object> response)
    {
        if (!QceOk(response)) return false;
        var data = JGet(response, "data") as IDictionary<string, object>;
        var napcat = JGet(data, "napcat") as IDictionary<string, object>;
        if (napcat != null)
        {
            object onVal = JGet(napcat, "online");
            if (onVal is bool online) return online;
            // Some QCE versions omit napcat.online once logged in; fall back to logged-in account detection.
            return QceHasAccount(response);
        }
        object rootOn = JGet(data, "online");
        if (rootOn is bool rootOnline) return rootOnline;
        return QceHasAccount(response);
    }

    private static Dictionary<string, object> OpenQceWebOrLauncher(bool ignored)
    {
        if (!IsQcePortOpen(250))
        {
            var info = DetectQce(_config.qce_dir);
            if (info.Edition == "unknown") return new() { { "need_setup", true }, { "msg", "请先选择 macOS QCE 的安装目录。" } };
            if (QceAutoControlOn) return new() { { "need_start", true }, { "msg", "QCE 没有在运行。" } };
            return new() { { "not_running", true }, { "edition", info.Edition }, { "launcher", "launcher-user.sh" },
                { "msg", "请完全退出桌面 QQ，在终端运行 QCE 目录里的 ./launcher-user.sh，并按提示登录。" } };
        }

        try
        {
            if (!MacQceIdentified(1200))
                return new() { { "error", "本地端口被其他服务占用，无法验证 QCE。" } };
            string token = TryReadQceToken();
            if (token.Length == 0)
                return new() { { "error", "找不到 QCE 访问令牌。请先按 QCE 的启动说明登录。" } };
            if (!QceOk(SendQceRequest("GET", "/api/system/info", null, 1500, MacQcePort, token)))
                return new() { { "error", "无法验证 QCE 访问令牌。请检查 QCE 是否已启动并允许本机访问。" } };
            RunMacQceOpen($"http://127.0.0.1:{MacQcePort}/qce/auth?token={Uri.EscapeDataString(token)}");
            return new() { { "ok", true }, { "msg", "已免密打开 QCE 管理页面。" } };
        }
        catch
        {
            // Browser launch arguments include the access token. Avoid logging command errors.
            return new() { { "error", "无法打开 QCE 网页。请检查 QCE 是否已启动。" } };
        }
    }

    private static void RunMacQceOpen(string target)
    {
        if (_devMode)
        {
            string root = MacQceTestRoot();
            string opener = root.Length > 0 ? LocalMacQcePath(Path.Combine(root, "open")) : "";
            if (!File.Exists(opener)) throw new IOException("测试启动器不可用。");
            RunDesktopProcess(opener, 3000, target);
            return;
        }
        RunDesktopProcess("/usr/bin/open", 10000, "--", target);
    }

}
