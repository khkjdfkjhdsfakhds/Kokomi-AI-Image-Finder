using System;
using System.Collections.Generic;

namespace TiefseeFilterApp;

// Native capabilities are supplied by the subsequent imaging and desktop port tickets.
internal static partial class Program
{
    private static Dictionary<string, object> DesktopUnavailable() => new() { { "error", "macOS 桌面适配尚未完成" } };
    private static string PickPathOnUiThread(string mode, string initialDir, string titleOverride) => "";
    private static string[] PickQqExportFilesOnUiThread() => Array.Empty<string>();
    private static Dictionary<string, object> CopyImageToClipboard(ImageRecord rec) => DesktopUnavailable();
    private static Dictionary<string, object> CopyPngToClipboard(string path, byte[] png) => DesktopUnavailable();
    private static byte[] GetTiefseeIconPng() => null;
    private static string EnsureTiefseeExe() => "";
    private static Dictionary<string, object> SetTiefseePath(string path) => DesktopUnavailable();
    private static Dictionary<string, object> DetectTiefseeForUi() => new() { { "candidates", Array.Empty<object>() } };
    private static Dictionary<string, object> FindQceForUi() => new() { { "candidates", Array.Empty<object>() } };
}
