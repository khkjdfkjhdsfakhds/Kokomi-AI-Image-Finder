using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private const string LibProc = "/usr/lib/libproc.dylib";
    private const string MacLibSystem = "/usr/lib/libSystem.B.dylib";
    private const int MacBsdInfoFlavor = 3, MacBsdInfoSize = 136, MacProcessZombie = 5;
    private static readonly object MacQceControlLock = new();
    private static readonly object MacLauncherLock = new();
    private static MacProcess _macQceLauncher;
    private static string _macQceLaunchDir = "", _macQqToRestore = "";
    private static int _macLauncherSeq;
    private static bool _macLauncherExited;
    private static int _macLauncherExitCode;
    private static bool _macLauncherNeedQr;
    private static string _macLauncherQrPath = "", _macLauncherQrUrl = "", _macLauncherError = "", _macLauncherHint = "";
    private static int _macDetectedBridgePort;

    private const long MaxMacQceQrBytes = 2L * 1024 * 1024;
    private static readonly Regex AnsiEscapeRe = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);
    private static readonly Regex BridgePortRe = new(@"(?:bridge\s+ready\s+on\s+port\s+|NapCat\s+bridge:\s*https?://(?:127\.0\.0\.1|localhost):)(\d{2,5})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex UrlExtractRe = new(@"(https?://[^\s""'<>]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex QrPngPathRe = new(@"([/~][^\s""'<>]+?\.png)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SavedQrPngWithSpacesRe = new(@"二维码已保存到[\s:：]+[""']?((?:~/|/(?!/))[^""'<>]+?\.png)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal sealed record MacLauncherTelemetry(
        int Seq, bool Exited, int ExitCode, bool NeedQr,
        string QrPath, string QrUrl, string Error, string Hint, int BridgePort);

    internal static MacLauncherTelemetry GetMacLauncherTelemetry()
    {
        lock (MacLauncherLock)
        {
            return new MacLauncherTelemetry(
                _macLauncherSeq, _macLauncherExited, _macLauncherExitCode,
                _macLauncherNeedQr, _macLauncherQrPath, _macLauncherQrUrl,
                _macLauncherError, _macLauncherHint, _macDetectedBridgePort);
        }
    }

    internal static void ClearMacLauncherQrOnReady()
    {
        lock (MacLauncherLock)
        {
            _macLauncherNeedQr = false;
            _macLauncherQrPath = "";
            _macLauncherQrUrl = "";
            _macLauncherError = "";
        }
    }

    private static string ExpandMacUserHome(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string trimmed = path.Trim();
        if (trimmed == "~") return UserHome ?? "";
        if (trimmed.StartsWith("~/", StringComparison.Ordinal))
            return string.IsNullOrEmpty(UserHome) ? "" : Path.Combine(UserHome, trimmed.Substring(2));
        return trimmed;
    }

    private static string CanonicalizeMacPrefix(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        if (path.Equals("/tmp", StringComparison.Ordinal)) return "/private/tmp";
        if (path.StartsWith("/tmp/", StringComparison.Ordinal)) return "/private" + path;
        if (path.Equals("/var", StringComparison.Ordinal)) return "/private/var";
        if (path.StartsWith("/var/", StringComparison.Ordinal)) return "/private" + path;
        return path;
    }

    private static bool HasPngMagic(ReadOnlySpan<byte> data)
        => data.Length >= 4 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47;

    internal static string ResolveMacQceQrPath(string rawPath)
    {
        string expanded = ExpandMacUserHome(rawPath);
        if (string.IsNullOrEmpty(expanded) || !Path.IsPathFullyQualified(expanded) || expanded.StartsWith("//", StringComparison.Ordinal))
            return "";
        string fullPath;
        try { fullPath = Path.GetFullPath(expanded); }
        catch (Exception) { return ""; }
        if (!fullPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            return "";
        if (NativeMethods.IsSymlinkPath(fullPath))
            return "";

        string qceDir;
        lock (MacLauncherLock) { qceDir = _macQceLaunchDir; }
        if (string.IsNullOrEmpty(qceDir))
        {
            lock (_configLock) { qceDir = _config.qce_dir ?? ""; }
        }
        qceDir = ExpandMacUserHome(qceDir);
        if (string.IsNullOrEmpty(qceDir) || !Path.IsPathFullyQualified(qceDir) || qceDir.StartsWith("//", StringComparison.Ordinal))
            return "";
        string fullQceDir;
        try { fullQceDir = Path.GetFullPath(qceDir); }
        catch (Exception) { return ""; }

        string canonicalQce = LocalMacQcePath(fullQceDir);
        string canonicalFile = LocalMacQcePath(fullPath);
        if (canonicalQce.Length == 0 || canonicalFile.Length == 0)
            return "";
        canonicalQce = CanonicalizeMacPrefix(canonicalQce.TrimEnd(Path.DirectorySeparatorChar));
        canonicalFile = CanonicalizeMacPrefix(canonicalFile);
        if (!canonicalFile.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            return "";
        if (!Within(canonicalFile, canonicalQce) || NativeMethods.IsSymlinkPath(canonicalFile))
            return "";
        return canonicalFile;
    }

    internal static long GetMacQceQrMtimeMs(string rawPath)
    {
        string resolved = ResolveMacQceQrPath(rawPath);
        if (resolved.Length == 0) return 0L;
        try
        {
            var fi = new FileInfo(resolved);
            if (!fi.Exists || fi.Length < 8 || fi.Length > MaxMacQceQrBytes) return 0L;
            byte[] magic = new byte[4];
            using (var fs = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                int got = 0;
                while (got < 4)
                {
                    int r = fs.Read(magic, got, 4 - got);
                    if (r <= 0) return 0L;
                    got += r;
                }
            }
            if (!HasPngMagic(magic)) return 0L;
            return new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
        }
        catch (IOException) { return 0L; }
        catch (UnauthorizedAccessException) { return 0L; }
    }

    private static readonly TimeSpan MacQceExternalQrFreshWindow = TimeSpan.FromMinutes(5);

    private static bool HasManagedMacQceLauncher()
    {
        lock (MacLauncherLock) { return _macQceLauncher != null; }
    }

    private static string FindFreshMacQceFallbackQrPath(QceInfo info, bool qceRunning, bool online, out long qrMtimeMs)
    {
        qrMtimeMs = 0L;
        if (!qceRunning || online || HasManagedMacQceLauncher() || info == null || !info.Exists || info.Edition == "unknown") return "";
        string[] relCandidates =
        {
            Path.Combine("cache", "qrcode.png"),
            "qrcode.png",
            Path.Combine("napcat", "cache", "qrcode.png")
        };
        DateTime cutoffUtc = DateTime.UtcNow - MacQceExternalQrFreshWindow;
        string bestPath = "";
        long bestMtime = 0L;
        foreach (string rel in relCandidates)
        {
            string candidate = Path.Combine(info.Dir, rel);
            string resolved = ResolveMacQceQrPath(candidate);
            if (resolved.Length == 0) continue;
            long mtime = GetMacQceQrMtimeMs(resolved);
            if (mtime <= 0L) continue;
            DateTime writeUtc = DateTimeOffset.FromUnixTimeMilliseconds(mtime).UtcDateTime;
            if (writeUtc < cutoffUtc) continue;
            if (bestPath.Length == 0 || mtime > bestMtime)
            {
                bestPath = resolved;
                bestMtime = mtime;
            }
        }
        qrMtimeMs = bestMtime;
        return bestPath;
    }

    internal static byte[] TryReadMacQceQrPng()
    {
        var telemetry = GetMacLauncherTelemetry();
        string resolved = "";
        if (telemetry.NeedQr || !string.IsNullOrEmpty(telemetry.QrPath))
        {
            if (!telemetry.NeedQr || string.IsNullOrEmpty(telemetry.QrPath)) return null;
            resolved = ResolveMacQceQrPath(telemetry.QrPath);
        }
        else
        {
            // Fallback for externally-started QCE (or launcher without stdout path): serve fresh cache/qrcode.png while running offline.
            string qceDir;
            lock (_configLock) { qceDir = _config.qce_dir ?? ""; }
            var info = DetectQce(qceDir);
            bool portUp = IsQcePortOpen(150), apiOk = false, online = false;
            if (portUp)
            {
                try
                {
                    var r = QceApiCall("GET", "/api/system/info", null, 1500);
                    apiOk = QceOk(r);
                    online = apiOk && MacQceOnline(r);
                }
                catch { }
            }
            bool qceRunning = apiOk || portUp || ScanQqProcesses().Injected.Count > 0;
            resolved = FindFreshMacQceFallbackQrPath(info, qceRunning, online, out _);
        }
        if (resolved.Length == 0) return null;
        try
        {
            var fi = new FileInfo(resolved);
            if (!fi.Exists || fi.Length < 8 || fi.Length > MaxMacQceQrBytes) return null;
            using var fs = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            byte[] buf = new byte[16384];
            int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0)
            {
                if (ms.Length + n > MaxMacQceQrBytes) return null;
                ms.Write(buf, 0, n);
            }
            byte[] data = ms.ToArray();
            if (data.Length < 8 || !HasPngMagic(data)) return null;
            return data;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    // Darwin's struct proc_bsdinfo (sys/proc_info.h, arm64).
    [StructLayout(LayoutKind.Explicit, Size = 136)]
    private struct ProcBsdInfo
    {
        [FieldOffset(4)] public uint Status;
        [FieldOffset(12)] public uint Pid;
        [FieldOffset(16)] public uint Parent;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(120)] public ulong StartedSeconds;
        [FieldOffset(128)] public ulong StartedMicroseconds;
    }

    private sealed record MacProcess(int Pid, int Parent, ulong Seconds, ulong Microseconds, string Executable)
    {
        public bool SameInstance(MacProcess current) => current != null && Pid == current.Pid &&
            Seconds == current.Seconds && Microseconds == current.Microseconds;
    }

    [DllImport(LibProc, EntryPoint = "proc_listpids")]
    private static extern int ListMacPids(uint type, uint typeInfo, [Out] int[] buffer, int bytes);

    [DllImport(LibProc, EntryPoint = "proc_listchildpids")]
    private static extern int ListMacChildren(int pid, [Out] int[] buffer, int bytes);

    [DllImport(LibProc, EntryPoint = "proc_pidinfo")]
    private static extern int ReadMacBsdInfo(int pid, int flavor, ulong arg, out ProcBsdInfo info, int bytes);

    [DllImport(LibProc, EntryPoint = "proc_pidpath")]
    private static extern int ReadMacExecutable(int pid, [Out] byte[] buffer, uint size);

    [DllImport(MacLibSystem, EntryPoint = "geteuid")]
    private static extern uint MacUid();

    [DllImport(MacLibSystem, EntryPoint = "kill")]
    private static extern int MacSignal(int pid, int signal);

    [DllImport(MacLibSystem, EntryPoint = "getxattr", SetLastError = true)]
    private static extern nint MacReadXattr(string path, string name, IntPtr value, nuint size, uint position, int options);

    [DllImport(MacLibSystem, EntryPoint = "sysctl", SetLastError = true)]
    private static extern int MacSysctl([In] int[] name, uint namelen, [Out] byte[] oldp, ref nuint oldlenp, IntPtr newp, nuint newlen);

    private static List<string> ReadMacProcessArgs(int pid)
    {
        var args = new List<string>();
        if (pid <= 1) return args;
        try
        {
            int[] mib = new[] { 1 /* CTL_KERN */, 49 /* KERN_PROCARGS2 */, pid };
            nuint len = 0;
            if (MacSysctl(mib, 3, null, ref len, IntPtr.Zero, 0) != 0 || len < 4 || len > 262144)
                return args;
            nuint alloc = Math.Min((nuint)262144, len + 1024);
            var buf = new byte[alloc];
            len = alloc;
            if (MacSysctl(mib, 3, buf, ref len, IntPtr.Zero, 0) != 0 || len < 4)
                return args;
            int total = (int)Math.Min(len, (nuint)buf.Length);
            int argc = BitConverter.ToInt32(buf, 0);
            if (argc < 0 || argc > 4096) return args;
            int idx = Array.IndexOf<byte>(buf, 0, 4, total - 4);
            if (idx < 0) return args;
            string execPath = Encoding.UTF8.GetString(buf, 4, idx - 4);
            if (!string.IsNullOrEmpty(execPath)) args.Add(execPath);
            int pos = idx;
            while (pos < total && buf[pos] == 0) pos++;
            for (int i = 0; i < argc && pos < total; i++)
            {
                int nxt = Array.IndexOf<byte>(buf, 0, pos, total - pos);
                if (nxt < 0) break;
                string item = Encoding.UTF8.GetString(buf, pos, nxt - pos);
                if (!string.IsNullOrEmpty(item)) args.Add(item);
                pos = nxt + 1;
            }
        }
        catch { }
        return args;
    }

    private static bool IsMacProcessScopedToDir(MacProcess proc, string dir)
    {
        if (proc == null || string.IsNullOrEmpty(dir)) return false;
        if (Within(proc.Executable, dir)) return true;
        string prefix = dir + Path.DirectorySeparatorChar;
        foreach (string arg in ReadMacProcessArgs(proc.Pid))
        {
            if (arg.Equals(dir, StringComparison.Ordinal) ||
                arg.StartsWith(prefix, StringComparison.Ordinal) ||
                arg.Contains(prefix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static MacProcess InspectMacProcess(int pid)
    {
        if (pid <= 1 || pid == Environment.ProcessId ||
            ReadMacBsdInfo(pid, MacBsdInfoFlavor, 0, out var info, MacBsdInfoSize) != MacBsdInfoSize ||
            info.Pid != pid || info.Uid != MacUid() || info.Status == MacProcessZombie || info.StartedSeconds == 0) return null;
        var buffer = new byte[4096];
        int length = ReadMacExecutable(pid, buffer, (uint)buffer.Length);
        if (length <= 0) return null;
        string path = Encoding.UTF8.GetString(buffer, 0, length).TrimEnd('\0');
        return new MacProcess(pid, (int)info.Parent, info.StartedSeconds, info.StartedMicroseconds, path);
    }

    private static List<MacProcess> MacQceProcessSnapshot()
    {
        if (!_devMode)
        {
            const uint procUidOnly = 4;
            int bytes = ListMacPids(procUidOnly, MacUid(), null, 0);
            if (bytes <= 0) return new();
            var pids = new int[bytes / sizeof(int) + 128];
            int count = ListMacPids(procUidOnly, MacUid(), pids, pids.Length * sizeof(int)) / sizeof(int);
            return pids.Take(count).Select(InspectMacProcess).Where(p => p != null).ToList();
        }

        if (MacQcePort == 0) return new();
        string root = MacQceTestRoot();
        var verified = new Dictionary<int, MacProcess>();
        string manifest = LocalMacQcePath(Path.Combine(root, "processes"));
        if (File.Exists(manifest))
        {
            try
            {
                foreach (string line in File.ReadLines(manifest).Take(256))
                {
                    if (!int.TryParse(line, out int pid)) continue;
                    var proc = InspectMacProcess(pid);
                    if (proc != null && (Within(proc.Executable, root) || IsMacProcessScopedToDir(proc, root))) verified[pid] = proc;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        MacProcess launchSnapshot;
        lock (MacLauncherLock) { launchSnapshot = _macQceLauncher; }
        if (launchSnapshot is { } launch)
        {
            var launcher = InspectMacProcess(launch.Pid);
            if (launch.SameInstance(launcher))
            {
                verified[launcher.Pid] = launcher;
                var pending = new Queue<MacProcess>();
                pending.Enqueue(launcher);
                var children = new int[128];
                while (pending.Count > 0 && verified.Count < 256)
                {
                    var parent = pending.Dequeue();
                    if (!parent.SameInstance(InspectMacProcess(parent.Pid))) continue;
                    int count = ListMacChildren(parent.Pid, children, children.Length * sizeof(int));
                    foreach (int child in children.Take(count))
                    {
                        var proc = InspectMacProcess(child);
                        if (proc == null || proc.Parent != parent.Pid ||
                            (!Within(proc.Executable, root) && !IsMacProcessScopedToDir(proc, root)) ||
                            !verified.TryAdd(proc.Pid, proc)) continue;
                        pending.Enqueue(proc);
                    }
                }
            }
        }
        return verified.Values.ToList();
    }

    private static bool IsQceRuntime(string path, string dir)
        => dir.Length > 0 && Within(path, Path.Combine(dir, "QQNapCatRuntime.app", "Contents"));

    private static bool IsQceServer(string path, string dir)
        => dir.Length > 0 && Within(path, dir) && Path.GetFileName(path) == "qce-server";

    private static bool IsMacQceLauncher(MacProcess proc, string dir)
    {
        MacProcess launcher;
        string launchDir;
        lock (MacLauncherLock)
        {
            launcher = _macQceLauncher;
            launchDir = _macQceLaunchDir;
        }
        return launcher != null && launchDir == dir && launcher.SameInstance(proc) &&
            (proc.Executable == launcher.Executable || IsQceRuntime(proc.Executable, dir) ||
             proc.Executable is "/bin/sh" or "/bin/bash" or "/bin/zsh");
    }

    private static HashSet<int> CollectDescendantPids(List<MacProcess> snapshot, IEnumerable<MacProcess> roots)
    {
        var result = new HashSet<int>();
        if (snapshot == null || roots == null) return result;
        var byParent = snapshot.GroupBy(p => p.Parent).ToDictionary(g => g.Key, g => g.ToList());
        var queue = new Queue<MacProcess>();
        foreach (var rootProc in roots)
        {
            if (rootProc != null && result.Add(rootProc.Pid))
                queue.Enqueue(rootProc);
        }
        while (queue.Count > 0 && result.Count < 256)
        {
            var cur = queue.Dequeue();
            if (!byParent.TryGetValue(cur.Pid, out var children)) continue;
            foreach (var child in children)
            {
                if ((child.Seconds, child.Microseconds).CompareTo((cur.Seconds, cur.Microseconds)) >= 0 && result.Add(child.Pid))
                    queue.Enqueue(child);
            }
        }
        return result;
    }

    private static HashSet<int> CollectLauncherDescendantPids(List<MacProcess> snapshot, string dir)
    {
        MacProcess launcher;
        string launchDir;
        lock (MacLauncherLock)
        {
            launcher = _macQceLauncher;
            launchDir = _macQceLaunchDir;
        }
        if (launcher == null || launchDir != dir) return new HashSet<int>();
        var rootProc = snapshot.FirstOrDefault(p => launcher.SameInstance(p));
        return rootProc == null ? new HashSet<int>() : CollectDescendantPids(snapshot, new[] { rootProc });
    }

    private static bool IsPreRuntimeZombieNode(MacProcess proc, string dir, List<MacProcess> activeRoots)
    {
        if (proc == null || activeRoots == null || activeRoots.Count == 0) return false;
        if (!string.Equals(Path.GetFileName(proc.Executable), "node", StringComparison.OrdinalIgnoreCase)) return false;
        if (!Within(proc.Executable, dir) && !IsMacProcessScopedToDir(proc, dir)) return false;
        foreach (var r in activeRoots)
        {
            if ((proc.Seconds, proc.Microseconds).CompareTo((r.Seconds, r.Microseconds)) < 0)
                return true;
        }
        return false;
    }

    private static bool IsQceNodeProcess(MacProcess proc, string dir, HashSet<int> activeDescendants, List<MacProcess> activeRoots)
    {
        if (proc == null || string.IsNullOrEmpty(dir)) return false;
        string name = Path.GetFileName(proc.Executable);
        if (!string.Equals(name, "node", StringComparison.OrdinalIgnoreCase)) return false;
        if (activeDescendants != null && activeDescendants.Contains(proc.Pid)) return true;
        if (!Within(proc.Executable, dir) && !IsMacProcessScopedToDir(proc, dir)) return false;
        return !IsPreRuntimeZombieNode(proc, dir, activeRoots);
    }

    private static List<MacProcess> MacQceProcesses(QceInfo info, List<MacProcess> snapshot)
    {
        var activeRoots = snapshot.Where(p => IsMacQceLauncher(p, info.Dir) || IsQceRuntime(p.Executable, info.Dir)).ToList();
        var activeDescendants = CollectDescendantPids(snapshot, activeRoots);
        foreach (int lpid in CollectLauncherDescendantPids(snapshot, info.Dir))
            activeDescendants.Add(lpid);
        return snapshot.Where(p => IsMacQceLauncher(p, info.Dir) ||
            IsQceRuntime(p.Executable, info.Dir) ||
            IsQceServer(p.Executable, info.Dir) ||
            IsQceNodeProcess(p, info.Dir, activeDescendants, activeRoots)).ToList();
    }

    private static List<MacProcess> MacPlainQqProcesses(QceInfo info, List<MacProcess> snapshot)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal) { info.QqPath };
        foreach (string app in new[] { "/Applications/QQ.app", Path.Combine(UserHome, "Applications", "QQ.app") })
        {
            if (_devMode && app == "/Applications/QQ.app") continue;
            string executable = LocalMacQcePath(Path.Combine(app, "Contents", "MacOS", "QQ"));
            if (executable.Length > 0) paths.Add(executable);
        }
        return snapshot.Where(p => paths.Contains(p.Executable) && !IsQceRuntime(p.Executable, info.Dir)).ToList();
    }

    private static QqProcState ScanQqProcesses()
    {
        var result = new QqProcState();
        if (_devMode && MacQcePort == 0) return result;
        string qceDir;
        lock (_configLock) { qceDir = _config.qce_dir ?? ""; }
        var info = DetectQce(qceDir);
        if (info.QqPath.Length == 0) info.QqPath = ResolveMacQqPath("");
        var snapshot = MacQceProcessSnapshot();
        result.Plain.AddRange(MacPlainQqProcesses(info, snapshot).Select(p => p.Pid));
        result.Injected.AddRange(MacQceProcesses(info, snapshot).Select(p => p.Pid));
        return result;
    }

    private static bool IsSameMacProcessAlive(MacProcess process)
        => ReadMacBsdInfo(process.Pid, MacBsdInfoFlavor, 0, out var info, MacBsdInfoSize) == MacBsdInfoSize && info.Status != MacProcessZombie &&
            process.Seconds == info.StartedSeconds && process.Microseconds == info.StartedMicroseconds;

    private static bool TerminateMacProcesses(List<MacProcess> targets)
    {
        // Signal selected children before their launchers. Recheck identity and
        // executable before every signal. Unknown descendants are left alone.
        var byPid = targets.ToDictionary(p => p.Pid);
        int Depth(MacProcess process)
        {
            int depth = 0;
            while (depth < 32 && byPid.TryGetValue(process.Parent, out var parent) &&
                (parent.Seconds, parent.Microseconds).CompareTo((process.Seconds, process.Microseconds)) <= 0)
            {
                process = parent;
                depth++;
            }
            return depth;
        }

        foreach (var target in targets.OrderByDescending(Depth))
        {
            var current = InspectMacProcess(target.Pid);
            if (target.SameInstance(current) && current.Executable == target.Executable)
                MacSignal(target.Pid, 15); // SIGTERM
        }

        var wait = Stopwatch.StartNew();
        while (wait.ElapsedMilliseconds < 3500 && targets.Any(IsSameMacProcessAlive))
            Thread.Sleep(60);
        return !targets.Any(IsSameMacProcessAlive);
    }

    private static bool HasMacQuarantine(string path)
    {
        const int noAttribute = 93, unsupported = 45;
        if (MacReadXattr(path, "com.apple.quarantine", IntPtr.Zero, 0, 0, 0) >= 0) return true;
        int error = Marshal.GetLastPInvokeError();
        return error != noAttribute && error != unsupported;
    }

    private static Dictionary<string, object> StartQce(bool closeQq, bool keepQq, bool jobOwned = false, string quickLoginUin = "")
    {
        lock (MacQceControlLock)
        {
            if (!QceAutoControlOn || MacQcePort == 0)
                return new() { { "error", "当前未启用 QCE 自动开关。" } };
            string qceDir;
            lock (_configLock) { qceDir = _config.qce_dir ?? ""; }
            var info = DetectQce(qceDir);
            if (info.Edition != "macos")
                return new() { { "error", "请选择包含 launcher-user.sh 的 macOS QCE 文件夹。" } };

            var snapshot = MacQceProcessSnapshot();
            if (MacQceProcesses(info, snapshot).Count > 0 || QceApiReady(1500))
                return new() { { "ok", true }, { "msg", "QCE 已经在运行或正在启动。" } };
            if (IsQcePortOpen(200))
                return new() { { "error", "QCE 端口正在使用。已启动 QCE 时请先确认 QQ 已登录。" } };
            var plain = MacPlainQqProcesses(info, snapshot);
            if (plain.Count > 0 && !closeQq)
                return new() { { "need_confirm", "close_qq" }, { "edition", info.Edition }, { "plain_qq", plain.Count } };
            if (info.QqPath.Length == 0)
                return new() { { "error", "找不到 macOS QQ。请安装 QQ 或为 QCE 设置正确的 QQ 路径。" } };
            if (HasMacQuarantine(info.Dir) || HasMacQuarantine(info.Launcher))
                return new() { { "error", "请先按 QCE 官方说明在终端运行启动器，并在 macOS 提示时完成授权。" } };
            if ((File.GetUnixFileMode(info.Launcher) & UnixFileMode.UserExecute) == 0)
                return new() { { "error", "QCE 启动器不可执行。请按官方说明安装并运行 launcher-user.sh。" } };

            if (plain.Count > 0 && (!TerminateMacProcesses(plain) ||
                MacPlainQqProcesses(info, MacQceProcessSnapshot()).Count > 0))
                return new() { { "error", "普通 QQ 仍在运行，请先完全退出 QQ。" } };

            _macQqToRestore = plain.FirstOrDefault()?.Executable ?? "";
            string cleanQuickUin = (quickLoginUin ?? "").Trim();
            if (cleanQuickUin.Length == 0)
            {
                var stateAll = LoadQceExportStateAll();
                cleanQuickUin = (GetEffectiveQceAccountConfig(stateAll.LastSelfUin, stateAll).quick_login_uin ?? "").Trim();
            }
            try
            {
                var start = new ProcessStartInfo(info.Launcher)
                {
                    WorkingDirectory = info.Dir, UseShellExecute = false,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                if (PureQqRe.IsMatch(cleanQuickUin))
                {
                    start.ArgumentList.Add("-q");
                    start.ArgumentList.Add(cleanQuickUin);
                }
                start.Environment["NAPCAT_QQ_PATH"] = info.QqPath;
                start.Environment["QCE_NO_AUTO_OPEN"] = "1";
                var process = new Process { StartInfo = start, EnableRaisingEvents = true };
                process.Start();
                var inspectedLauncher = InspectMacProcess(process.Id);
                int seq;
                lock (MacLauncherLock)
                {
                    _macQceLaunchDir = info.Dir;
                    _macQceLauncher = inspectedLauncher;
                    seq = ++_macLauncherSeq;
                    _macLauncherExited = false;
                    _macLauncherExitCode = 0;
                    _macLauncherNeedQr = false;
                    _macLauncherQrPath = "";
                    _macLauncherQrUrl = "";
                    _macLauncherError = "";
                    _macLauncherHint = "";
                    _macDetectedBridgePort = 0;
                }
                process.StandardInput.Close();
                _ = DrainMacLauncher(process, seq);
                return new() { { "ok", true }, { "started", true }, { "closed_qq", plain.Count > 0 },
                    { "msg", "正在启动 QCE。首次登录请查看实时扫码提示或 QCE 日志。" } };
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                if (_macQqToRestore.Length > 0) TryRestoreMacQq(_macQqToRestore);
                return new() { { "error", "无法运行 QCE 启动器。请按官方说明在终端检查启动结果。" } };
            }
        }
    }

    private static void ProcessMacLauncherLine(int seq, string rawLine, bool isStderr)
    {
        if (string.IsNullOrWhiteSpace(rawLine)) return;
        string clean = AnsiEscapeRe.Replace(rawLine, "");
        clean = CtrlCharsRe.Replace(clean, " ").Trim();
        if (clean.Length == 0) return;
        // Skip terminal QR ASCII block-art lines so they don't overwrite readable hints.
        bool onlyQrArt = true;
        foreach (char c in clean)
        {
            if (c != ' ' && c != '\t' && c != '█' && c != '▓' && c != '▒' && c != '░' && c != '▄' && c != '▀' &&
                c != '┌' && c != '┐' && c != '└' && c != '┘' && c != '│' && c != '─')
            {
                onlyQrArt = false;
                break;
            }
        }
        if (onlyQrArt) return;
        string fullClean = clean.Length > 4096 ? clean[..4096] : clean;
        string displayClean = clean.Length > 240 ? clean[..240] : clean;

        string jobHint = null;
        lock (MacLauncherLock)
        {
            if (seq != _macLauncherSeq) return;
            var portMatch = BridgePortRe.Match(fullClean);
            if (portMatch.Success && int.TryParse(portMatch.Groups[1].Value, out int bport) && bport is >= 1024 and <= 65535)
                _macDetectedBridgePort = bport;

            bool qrMention = fullClean.Contains("二维码", StringComparison.Ordinal) ||
                             fullClean.Contains("扫码", StringComparison.Ordinal) ||
                             fullClean.Contains("qrcode", StringComparison.OrdinalIgnoreCase) ||
                             fullClean.Contains("qr code", StringComparison.OrdinalIgnoreCase) ||
                             fullClean.Contains("ptlogin2.qq.com", StringComparison.OrdinalIgnoreCase);
            if (qrMention)
            {
                _macLauncherNeedQr = true;
                var urlMatch = UrlExtractRe.Match(fullClean);
                if (urlMatch.Success) _macLauncherQrUrl = urlMatch.Groups[1].Value;
                string extractedPng = "";
                foreach (Match pm in QrPngPathRe.Matches(fullClean))
                {
                    string candidate = pm.Groups[1].Value;
                    if (!candidate.StartsWith("//", StringComparison.Ordinal))
                    {
                        extractedPng = candidate;
                        break;
                    }
                }
                if (extractedPng.Length == 0)
                {
                    var spaceMatch = SavedQrPngWithSpacesRe.Match(fullClean);
                    if (spaceMatch.Success) extractedPng = spaceMatch.Groups[1].Value;
                }
                if (extractedPng.Length > 0) _macLauncherQrPath = extractedPng;
                if (fullClean.Contains("快速登录", StringComparison.Ordinal) &&
                    (fullClean.Contains("失败", StringComparison.Ordinal) || fullClean.Contains("错误", StringComparison.Ordinal)))
                    _macLauncherError = displayClean;
                _macLauncherHint = displayClean;
                jobHint = "等待扫码登录 QQ：" + displayClean + (_macLauncherQrUrl.Length > 0 && !displayClean.Contains(_macLauncherQrUrl, StringComparison.Ordinal) ? "（" + _macLauncherQrUrl + "）" : "");
            }
            else
            {
                bool errMention = fullClean.Contains("[Error]", StringComparison.OrdinalIgnoreCase) ||
                                  fullClean.Contains("FATAL", StringComparison.OrdinalIgnoreCase) ||
                                  fullClean.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
                                  fullClean.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase) ||
                                  (isStderr && (fullClean.Contains("Error", StringComparison.OrdinalIgnoreCase) || fullClean.Contains("失败", StringComparison.Ordinal)));
                if (errMention)
                {
                    _macLauncherError = displayClean;
                    _macLauncherHint = displayClean;
                    jobHint = displayClean;
                }
                else if (!_macLauncherNeedQr)
                {
                    _macLauncherHint = displayClean;
                    jobHint = "正在启动 QCE：" + displayClean;
                }
            }
        }
        if (jobHint != null) UpdateActiveStartingJobMessage(jobHint);
    }

    private static async Task ReadMacLauncherStream(StreamReader reader, int seq, bool isStderr)
    {
        try
        {
            while (true)
            {
                string line = await reader.ReadLineAsync();
                if (line == null) break;
                ProcessMacLauncherLine(seq, line, isStderr);
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private static async Task DrainMacLauncher(Process process, int seq)
    {
        using (process)
        {
            try
            {
                await Task.WhenAll(
                    ReadMacLauncherStream(process.StandardOutput, seq, false),
                    ReadMacLauncherStream(process.StandardError, seq, true));
                await process.WaitForExitAsync();
                lock (MacLauncherLock)
                {
                    if (seq == _macLauncherSeq)
                    {
                        _macLauncherExitCode = process.ExitCode;
                        _macLauncherExited = true;
                    }
                }
            }
            catch (IOException) { }
            catch (InvalidOperationException) { }
        }
    }

    private static bool TryRestoreMacQq(string executable)
    {
        try
        {
            if (executable.Length == 0 || LocalMacQcePath(executable) != executable || !File.Exists(executable)) return false;
            RunMacQceOpen(Path.GetFullPath(Path.Combine(executable, "../../..")));
            return true;
        }
        catch { return false; }
    }

    private static Dictionary<string, object> StopQce(bool reopenQq, bool jobOwned = false)
    {
        lock (MacQceControlLock)
        {
            if ((!QceAutoControlOn && !jobOwned) || MacQcePort == 0)
                return new() { { "error", "当前未启用 QCE 自动开关。" } };
            string qceDir;
            lock (_configLock) { qceDir = _config.qce_dir ?? ""; }
            var info = DetectQce(qceDir);
            var initialSnapshot = MacQceProcessSnapshot();
            var targets = MacQceProcesses(info, initialSnapshot);
            if (targets.Count == 0)
            {
                if (IsQcePortOpen(200))
                    return new() { { "error", "无法确认 QCE 进程归属，请使用 QCE 自己的方式退出。" } };
                bool reopened = reopenQq && _macQqToRestore.Length > 0 && TryRestoreMacQq(_macQqToRestore);
                if (reopened) _macQqToRestore = "";
                return new() { { "ok", true }, { "reopened", reopened },
                    { "msg", reopened ? "QCE 已退出，并重新打开普通 QQ。" : "QCE 没有在运行。" } };
            }
            var targetPids = new HashSet<int>(targets.Select(t => t.Pid));
            var initialRuntimeRoots = initialSnapshot.Where(p => IsMacQceLauncher(p, info.Dir) || IsQceRuntime(p.Executable, info.Dir)).ToList();
            bool terminated = TerminateMacProcesses(targets);
            for (int attempt = 0; terminated && attempt < 12 && IsQcePortOpen(100); attempt++) Thread.Sleep(100);
            var survivors = MacQceProcesses(info, MacQceProcessSnapshot())
                .Where(p => targetPids.Contains(p.Pid) || !IsPreRuntimeZombieNode(p, info.Dir, initialRuntimeRoots))
                .ToList();
            if (!terminated || survivors.Count > 0 || IsQcePortOpen(200))
                return new() { { "error", "QCE 进程或端口仍在使用。请按 QCE 的说明检查并退出。" } };
            if (reopenQq && !TryRestoreMacQq(_macQqToRestore.Length > 0 ? _macQqToRestore : info.QqPath))
                return new() { { "ok", true }, { "reopened", false }, { "msg", "已关闭 QCE，请手动重新打开普通 QQ。" } };
            _macQqToRestore = "";
            lock (MacLauncherLock)
            {
                _macQceLauncher = null;
                _macQceLaunchDir = "";
                _macLauncherNeedQr = false;
                _macLauncherQrPath = "";
                _macLauncherQrUrl = "";
                _macLauncherError = "";
                _macLauncherHint = "";
                _macDetectedBridgePort = 0;
            }
            return new() { { "ok", true }, { "reopened", reopenQq },
                { "msg", reopenQq ? "已关闭 QCE，并重新打开普通 QQ。" : "已关闭 QCE。" } };
        }
    }
}
