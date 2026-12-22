using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private static string DataDir = Path.Combine(
        UserHome, "Library", "Application Support", "Kokomi-AI-Image-Finder");
    private static string UserHome => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static string InstancePath => Path.Combine(DataDir, "instance.json");
    private static readonly ManualResetEventSlim ShutdownFinished = new();
    private static readonly ManualResetEventSlim StartupScanInitiated = new();
    private static readonly CancellationTokenSource _shutdownCts = new();
    private static bool _listenerNoInherit;

    private static int Main(string[] args)
    {
        ParseCommandLine(args);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        foreach (string a in args)
        {
            if (a.StartsWith("--selftest-imaging=", StringComparison.OrdinalIgnoreCase))
                return RunImagingSelfTestMac(a.Substring(19).Trim('"'));
        }
        try
        {
            DataDir = ResolveDataDirectory(DataDir);
            Directory.CreateDirectory(DataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var instanceLock = NativeMethods.OpenInstanceLock(Path.Combine(DataDir, "instance.lock"));
            // Desktop activation uses the native host's Data Directory message port.
            // A backend started by the desktop host must never attach to another listener.
            bool desktopHost = args.Contains("--desktop-host", StringComparer.Ordinal);
            if (!AcquireInstance(instanceLock, desktopHost)) return 0;

            using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnShutdownSignal);
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnShutdownSignal);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => LogError("未处理异常", e.ExceptionObject as Exception);
            try
            {
                LoadConfig();
                try { FixAutoStartPath(); } catch { }
                if (_startedByAutoStart) LogInfo("这次是开机自动启动的");
                InitializeCacheDbOnStartupMac();
                InitializeTrashOnStartupMac();
                CleanupDropDir();
                CleanupLeftoverViewDirsOnStartup();
                new Thread(StartupBackgroundWork) { IsBackground = true, Name = "Startup" }.Start();
                StartupScanInitiated.Wait(300);
                BindMacListener();
                string url = "http://127.0.0.1:" + Port;
                LogInfo($"启动 {AppVersionText} 进程={Environment.ProcessId} 端口={Port} 数据目录={DataDir}");
                ThreadPool.QueueUserWorkItem(_ => AcceptLoop());
                StartLanAccessIfEnabled();
                _bgTimer = new Timer(BackgroundTick, null, 3000, 4000);
                StartThumbCacheStatsScan();
                StartUpdateChecker();

                WriteTextAtomic(InstancePath, NewJson().Serialize(MacHealth()), false);
                Console.WriteLine(url);
                if (_openBrowserOnStart) OpenBrowser(url);
                ShutdownFinished.Wait();
                return 0;
            }
            finally
            {
                StopLanListener();
                _listener?.Stop();
                File.Delete(InstancePath);
            }
        }
        catch (Exception ex)
        {
            LogError("启动失败", ex);
            Console.Error.WriteLine(RedactLog(ex.Message));
            return 1;
        }
    }

    private static void OnShutdownSignal(PosixSignalContext signal)
    {
        signal.Cancel = true;
        ThreadPool.QueueUserWorkItem(_ => ShutdownApp());
    }

    private static string ResolveDataDirectory(string path)
    {
        string fullPath = Path.GetFullPath(path);
        string parent = fullPath;
        while (!Directory.Exists(parent)) parent = Path.GetDirectoryName(parent);
        fullPath = Path.GetFullPath(Path.Combine(NativeMethods.ResolveExistingPath(parent),
            Path.GetRelativePath(parent, fullPath)));
        string binaryDir = NativeMethods.ResolveExistingPath(AppDir);
        if (fullPath.Split(Path.DirectorySeparatorChar).Any(part => part.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) ||
            fullPath.Equals(binaryDir, StringComparison.OrdinalIgnoreCase) ||
            fullPath.StartsWith(binaryDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("数据目录必须位于应用和程序目录之外。");
        return fullPath;
    }

    private static Dictionary<string, object> MacHealth() => new()
    {
        { "app", "Kokomi-AI-Image-Finder" }, { "run_id", InstanceRunId },
        { "pid", Environment.ProcessId }, { "port", Port }
    };

    private static bool AcquireInstance(SafeFileHandle instanceLock, bool desktopHost)
    {
        const int lockExclusiveNonBlocking = 2 | 4;
        const int wouldBlock = 35;
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromMilliseconds(500) };
        var timeout = DateTime.UtcNow.AddSeconds(8);
        do
        {
            if (NativeMethods.Flock(instanceLock, lockExclusiveNonBlocking) == 0) return true;
            int error = Marshal.GetLastPInvokeError();
            if (error != wouldBlock) throw new IOException($"无法锁定数据目录（错误 {error}）。");
            if (!desktopHost && TryActivateExistingInstance(http)) return false;
            Thread.Sleep(100);
        } while (DateTime.UtcNow < timeout);
        throw new IOException("同一个数据目录已由另一个检索器占用，现有实例暂时无响应。");
    }

    private static bool TryActivateExistingInstance(HttpClient http)
    {
        try
        {
            var state = NewJson().Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(File.ReadAllText(InstancePath));
            int port = state["port"].GetInt32();
            if (port <= 0 || port > 65535) return false;
            string url = "http://127.0.0.1:" + port;
            var response = http.GetStringAsync(url + "/api/health").GetAwaiter().GetResult();
            var health = NewJson().Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(response);
            if (health["app"].GetString() != "Kokomi-AI-Image-Finder" ||
                health["run_id"].GetString() != state["run_id"].GetString() ||
                health["pid"].GetInt32() != state["pid"].GetInt32()) return false;
            Console.WriteLine(url);
            if (_openBrowserOnStart) OpenBrowser(url);
            return true;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or
            KeyNotFoundException or System.Text.Json.JsonException or InvalidOperationException) { return false; }
    }

    private static void BindMacListener()
    {
        int requestedPort = Port;
        _listener = TryBindPort(requestedPort);
        if (_listener == null)
        {
            if (requestedPort == DefaultPort)
            {
                // Reuse a predictable origin while the default port is busy, so browser settings survive restart.
                for (int port = DefaultPort + 1; port <= DefaultPort + 57 && _listener == null; port++)
                    _listener = TryBindPort(port);
            }
            _listener ??= TryBindPort(0) ?? throw new IOException("无法监听本机端口。");
            LogWarn($"端口 {requestedPort} 不可用（监听进程 {string.Join(", ", NativeMethods.GetTcpOwnerPids(requestedPort))}），已改用 {((IPEndPoint)_listener.LocalEndpoint).Port}");
        }
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _listenerNoInherit = NativeMethods.DisableHandleInheritance(_listener.Server);
    }
    private static TcpListener TryBindPort(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try { listener.Start(); return listener; }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse ||
            ex.SocketErrorCode == SocketError.AccessDenied)
        {
            listener.Stop();
            return null;
        }
    }

}
