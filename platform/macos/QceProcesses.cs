using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private const string LibProc = "/usr/lib/libproc.dylib";
    private const string MacLibSystem = "/usr/lib/libSystem.B.dylib";
    private const int MacBsdInfoFlavor = 3, MacBsdInfoSize = 136, MacProcessZombie = 5;
    private static readonly object MacQceControlLock = new();
    private static MacProcess _macQceLauncher;
    private static string _macQceLaunchDir = "", _macQqToRestore = "";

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
                    if (proc != null && Within(proc.Executable, root)) verified[pid] = proc;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        if (_macQceLauncher is { } launch)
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
                        if (proc == null || proc.Parent != parent.Pid || !Within(proc.Executable, root) ||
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
        => _macQceLauncher is { } launcher && _macQceLaunchDir == dir && launcher.SameInstance(proc) &&
            (proc.Executable == launcher.Executable || IsQceRuntime(proc.Executable, dir) ||
             proc.Executable is "/bin/sh" or "/bin/bash" or "/bin/zsh");

    private static List<MacProcess> MacQceProcesses(QceInfo info, List<MacProcess> snapshot)
        => snapshot.Where(p => IsMacQceLauncher(p, info.Dir) ||
            IsQceRuntime(p.Executable, info.Dir) || IsQceServer(p.Executable, info.Dir)).ToList();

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
        var info = DetectQce(_config.qce_dir);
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

    private static Dictionary<string, object> StartQce(bool closeQq, bool keepQq, bool jobOwned = false)
    {
        lock (MacQceControlLock)
        {
            if ((!QceAutoControlOn && !jobOwned) || MacQcePort == 0)
                return new() { { "error", "当前未启用 QCE 自动开关。" } };
            var info = DetectQce(_config.qce_dir);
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
            try
            {
                var start = new ProcessStartInfo(info.Launcher)
                {
                    WorkingDirectory = info.Dir, UseShellExecute = false,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
                };
                start.Environment["NAPCAT_QQ_PATH"] = info.QqPath;
                start.Environment["QCE_NO_AUTO_OPEN"] = "1";
                var process = new Process { StartInfo = start, EnableRaisingEvents = true };
                process.Start();
                _macQceLaunchDir = info.Dir;
                _macQceLauncher = InspectMacProcess(process.Id);
                process.StandardInput.Close();
                _ = DrainMacLauncher(process);
                return new() { { "ok", true }, { "started", true }, { "closed_qq", plain.Count > 0 },
                    { "msg", "正在启动 QCE。首次登录请查看 QCE 日志或按官方说明从终端运行启动器。" } };
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                if (_macQqToRestore.Length > 0) TryRestoreMacQq(_macQqToRestore);
                return new() { { "error", "无法运行 QCE 启动器。请按官方说明在终端检查启动结果。" } };
            }
        }
    }

    private static async System.Threading.Tasks.Task DrainMacLauncher(Process process)
    {
        using (process)
        {
            try
            {
                await System.Threading.Tasks.Task.WhenAll(
                    process.StandardOutput.BaseStream.CopyToAsync(Stream.Null),
                    process.StandardError.BaseStream.CopyToAsync(Stream.Null));
            }
            catch (IOException) { }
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
            var info = DetectQce(_config.qce_dir);
            var targets = MacQceProcesses(info, MacQceProcessSnapshot());
            if (targets.Count == 0)
            {
                if (IsQcePortOpen(200))
                    return new() { { "error", "无法确认 QCE 进程归属，请使用 QCE 自己的方式退出。" } };
                bool reopened = reopenQq && _macQqToRestore.Length > 0 && TryRestoreMacQq(_macQqToRestore);
                if (reopened) _macQqToRestore = "";
                return new() { { "ok", true }, { "reopened", reopened },
                    { "msg", reopened ? "QCE 已退出，并重新打开普通 QQ。" : "QCE 没有在运行。" } };
            }
            bool terminated = TerminateMacProcesses(targets);
            for (int attempt = 0; terminated && attempt < 12 && IsQcePortOpen(100); attempt++) Thread.Sleep(100);
            if (!terminated || MacQceProcesses(info, MacQceProcessSnapshot()).Count > 0 || IsQcePortOpen(200))
                return new() { { "error", "QCE 进程或端口仍在使用。请按 QCE 的说明检查并退出。" } };
            if (reopenQq && !TryRestoreMacQq(_macQqToRestore.Length > 0 ? _macQqToRestore : info.QqPath))
                return new() { { "ok", true }, { "reopened", false }, { "msg", "已关闭 QCE，请手动重新打开普通 QQ。" } };
            _macQqToRestore = "";
            return new() { { "ok", true }, { "reopened", reopenQq },
                { "msg", reopenQq ? "已关闭 QCE，并重新打开普通 QQ。" : "已关闭 QCE。" } };
        }
    }
}
