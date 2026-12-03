using System;
using System.Collections.Generic;
using System.IO;

namespace TiefseeFilterApp;

// Native capabilities are supplied by the subsequent imaging and desktop port tickets.
internal static partial class Program
{
    private static byte[] RenderThumbJpegWic(byte[] bytes) => throw new PlatformNotSupportedException();
    private static byte[] RenderThumbJpeg(byte[] bytes) => throw new PlatformNotSupportedException();
    private static byte[] DecodeGray32(byte[] bytes) => null;
    private static byte[] ConvertImageToPng(byte[] bytes) => throw new PlatformNotSupportedException();
    private static long ReadPixelCount(byte[] bytes) => 0;
    private static bool TryReadStealthPixels(string path, out byte[] pixels, out int width, out int height, out bool alpha)
    {
        pixels = null;
        width = height = 0;
        alpha = false;
        return false;
    }
    private static int[] LoadArgbPixels(byte[] bytes, bool applyExif, out int width, out int height, out bool alpha, out string why)
    {
        width = height = 0;
        alpha = false;
        why = "图像解码适配尚未完成";
        return null;
    }
    private static void SaveArgbPng(int[] pixels, int width, int height, bool alpha, Stream output)
        => throw new PlatformNotSupportedException();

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
