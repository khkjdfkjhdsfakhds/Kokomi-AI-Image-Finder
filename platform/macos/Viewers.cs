using System;
using System.Collections.Generic;
using System.IO;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private const string PreviewApp = "/System/Applications/Preview.app";
    private static readonly object ViewerIconLock = new();
    private static string ViewerIconKey;
    private static byte[] ViewerIconPng;

    private static bool IsViewerApp(string path)
        => !string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path) &&
           path.EndsWith(".app", StringComparison.OrdinalIgnoreCase) &&
           File.Exists(Path.Combine(path, "Contents", "Info.plist"));

    private static string BoundViewer()
    {
        string path = TrimDirectoryEnd(_config.tiefsee_exe);
        return IsViewerApp(path) ? path : null;
    }

    private static Dictionary<string, object> DetectTiefseeForUi(bool quick = false)
    {
        object candidates = Array.Empty<object>();
        try { candidates = NewJson().DeserializeObject(RunDesktopBridge(10000, "viewers")); }
        catch (Exception ex) { LogError("查找 macOS 看图应用失败", ex); }
        return new()
        {
            { "ok", true }, { "platform", "macos" }, { "quick", quick },
            { "current", _config.tiefsee_exe ?? "" },
            { "current_ok", BoundViewer() != null }, { "candidates", candidates }
        };
    }

    // macOS falls back to built-in Preview.app / bound macOS viewer; never trigger the Windows Tiefsee Store wizard.
    private static bool NeedInstallTiefsee(Dictionary<string, object> body) => false;

    private static Dictionary<string, object> TiefseeEnvForUi() => new()
    {
        { "ok", true },
        { "platform", "macos" },
        { "store_supported", false },
        { "needs_install_wizard", false },
        { "dotnet10", "" },
        { "webview2", "" },
        { "win64", false }
    };

    private static Dictionary<string, object> OpenTiefseeStorePage() => new()
    {
        { "ok", true },
        { "platform", "macos" },
        { "supported", false },
        { "opened", false },
        { "message", "macOS 不使用 Windows 微软商店，请直接绑定「预览」或 Pixea 等本地看图应用。" }
    };

    private static Dictionary<string, object> SetTiefseePath(string path)
    {
        string candidate = TrimDirectoryEnd((path ?? "").Trim());
        if (candidate.Length > 0 && !IsViewerApp(candidate))
            return new() { { "error", "请选择一个有效的 macOS 看图应用（.app）" } };
        _config.tiefsee_exe = candidate.Length == 0 ? "" : NativeMethods.ResolveExistingPath(candidate);
        SaveConfig();
        return new() { { "ok", true }, { "path", _config.tiefsee_exe } };
    }

    private static byte[] GetTiefseeIconPng()
    {
        string app = BoundViewer() ?? PreviewApp;
        if (!IsViewerApp(app)) return null;
        string key = app + "|" + File.GetLastWriteTimeUtc(Path.Combine(app, "Contents", "Info.plist")).Ticks;
        lock (ViewerIconLock)
        {
            if (key == ViewerIconKey) return ViewerIconPng;
            try
            {
                ViewerIconPng = Convert.FromBase64String(RunDesktopBridge(10000, "icon", app));
                ViewerIconKey = key;
                return ViewerIconPng;
            }
            catch (Exception ex) { LogError("提取 macOS 看图应用图标失败", ex); return null; }
        }
    }

    private static bool LaunchViewer(string filePath, bool useTiefsee)
    {
        string app = useTiefsee ? BoundViewer() : null;
        MacOpen(filePath, application: app ?? (useTiefsee ? PreviewApp : null));
        return app != null;
    }

    private static string LaunchViewerQueue(string[] paths, int start, bool useTiefsee)
    {
        string app = (useTiefsee ? BoundViewer() : null) ?? PreviewApp;
        if (Environment.GetEnvironmentVariable("KOKOMI_TEST_SKIP_VIEWER_LAUNCH") == "1")
            return app;
        if (paths.Length == 1 || app != PreviewApp) MacOpen(paths[start], application: app);
        else
        {
            string manifest = Path.Combine(DataDir, "viewer-" + Guid.NewGuid().ToString("N") + ".json");
            var order = new string[paths.Length];
            Array.Copy(paths, start, order, 0, paths.Length - start);
            Array.Copy(paths, 0, order, paths.Length - start, start);
            try
            {
                File.WriteAllText(manifest, NewJson().Serialize(order));
                RunDesktopBridge(30000, "open-group", app, manifest);
            }
            finally { File.Delete(manifest); }
        }
        return app;
    }
}
