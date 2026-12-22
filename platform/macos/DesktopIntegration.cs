using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private static readonly object DesktopLock = new();
    private static readonly object PickerLock = new();
    private static readonly HashSet<Process> DesktopProcesses = new();
    private static bool DesktopStopping;

    private static string RunDesktopBridge(int timeout, params string[] args)
        => RunDesktopProcess(Path.Combine(AppDir, "Kokomi.DesktopBridge"), timeout, args);

    private static string RunDesktopProcess(string executable, int timeout, params string[] args)
    {
        var info = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = info };
        lock (DesktopLock)
        {
            if (DesktopStopping) throw new OperationCanceledException();
            process.Start();
            DesktopProcesses.Add(process);
        }
        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                process.Kill();
                process.WaitForExit(1000);
                throw new IOException("macOS 操作等待超时");
            }
            if (process.ExitCode != 0)
            {
                string error = errors.GetAwaiter().GetResult().Trim();
                throw new IOException(error.Length == 0 ? "macOS 操作失败" : error);
            }
            return output.GetAwaiter().GetResult();
        }
        finally { lock (DesktopLock) DesktopProcesses.Remove(process); }
    }

    private static void StopDesktopProcesses()
    {
        lock (DesktopLock)
        {
            DesktopStopping = true;
            foreach (var process in DesktopProcesses)
            {
                try
                {
                    if (!process.HasExited) process.Kill();
                    process.WaitForExit(1000);
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }
    }

    private sealed class PickerResult
    {
        public string[] paths { get; set; } = Array.Empty<string>();
        public bool verifiedCancelled { get; set; }
    }

    private static string[] PickMacPaths(string mode, string initialDirectory, string title)
    {
        lock (PickerLock)
        {
            try
            {
                var result = NewJson().Deserialize<PickerResult>(RunDesktopBridge(Timeout.Infinite,
                    "pick", mode, initialDirectory ?? "", title));
                if (result.verifiedCancelled) LogInfo("NSOpenPanel 已显示并取消：" + mode);
                return result.paths;
            }
            catch (OperationCanceledException) { return Array.Empty<string>(); }
            catch (Exception ex)
            {
                LogError("打开 macOS 选择面板失败", ex);
                return Array.Empty<string>();
            }
        }
    }

    private static string PickPathOnUiThread(string mode, string initialDir, string titleOverride)
    {
        var (kind, title) = mode switch
        {
            "exe" => ("app", "选择看图应用（.app）"),
            "json" => ("json", "选择 QQ 图片映射表（JSON）"),
            "qce_dir" => ("directory", "选择 QCE 聊天记录导出目录"),
            "qce_root" => ("directory", "选择 QCE 文件夹"),
            "qq_root" => ("directory", "选择 QQ 数据文件夹"),
            "export_folder" => ("directory", "选择导出目标文件夹"),
            "qce_launcher" => ("app", "选择 QCE 应用（.app）"),
            _ => ("directory", "选择图片文件夹")
        };
        string[] paths = PickMacPaths(kind, initialDir, string.IsNullOrWhiteSpace(titleOverride) ? title : titleOverride);
        return paths.Length > 0 ? paths[0] : "";
    }

    private static string[] PickQqExportFilesOnUiThread()
        => PickMacPaths("exports", "", "选择 QQ 聊天记录导出文件（可多选）");

    private static byte[] PrepareClipboardPngBytes(byte[] raw)
    {
        if (raw == null || raw.Length == 0) return ConvertImageToPng(raw);
        if (raw.Length > 8 && raw[0] == 0x89 && raw[1] == 0x50 && raw[2] == 0x4E && raw[3] == 0x47)
        {
            using var codec = TryOpenImage(raw);
            if (codec != null && codec.EncodedOrigin == SkiaSharp.SKEncodedOrigin.TopLeft)
                return raw; // Preserve exact PNG text chunks AND Stealth PNG alpha LSBs
            byte[] oriented = ConvertImageToPng(raw);
            return PreservePngRawTextChunks(raw, oriented);
        }
        return ConvertImageToPng(raw);
    }

    private static byte[] PreservePngRawTextChunks(byte[] srcPng, byte[] dstPng)
    {
        if (srcPng == null || dstPng == null || dstPng.Length <= 8) return dstPng;
        try
        {
            var rawChunks = new List<(string Type, byte[] Data)>();
            int pos = 8;
            while (pos + 12 <= srcPng.Length)
            {
                long len = ((long)srcPng[pos] << 24) | ((long)srcPng[pos + 1] << 16) | ((long)srcPng[pos + 2] << 8) | srcPng[pos + 3];
                if (len < 0 || len > int.MaxValue - 12 || pos + 12L + len > srcPng.Length) break;
                int ilen = (int)len;
                string type = System.Text.Encoding.ASCII.GetString(srcPng, pos + 4, 4);
                if (type == "tEXt" || type == "zTXt" || type == "iTXt")
                {
                    var data = new byte[ilen];
                    Buffer.BlockCopy(srcPng, pos + 8, data, 0, ilen);
                    rawChunks.Add((type, data));
                }
                pos += 12 + ilen;
                if (type == "IEND") break;
            }
            if (rawChunks.Count == 0) return dstPng;

            using var outMs = new MemoryStream(dstPng.Length + 4096);
            outMs.Write(dstPng, 0, 8);
            int dpos = 8;
            bool inserted = false;
            while (dpos + 12 <= dstPng.Length)
            {
                long len = ((long)dstPng[dpos] << 24) | ((long)dstPng[dpos + 1] << 16) | ((long)dstPng[dpos + 2] << 8) | dstPng[dpos + 3];
                if (len < 0 || len > int.MaxValue - 12 || dpos + 12L + len > dstPng.Length) return dstPng;
                int ilen = (int)len;
                string type = System.Text.Encoding.ASCII.GetString(dstPng, dpos + 4, 4);
                if (type != "tEXt" && type != "zTXt" && type != "iTXt")
                    outMs.Write(dstPng, dpos, 12 + ilen);
                if (type == "IHDR" && !inserted)
                {
                    foreach (var c in rawChunks) WritePngChunk(outMs, c.Type, c.Data);
                    inserted = true;
                }
                dpos += 12 + ilen;
                if (type == "IEND") break;
            }
            return inserted ? outMs.ToArray() : dstPng;
        }
        catch { return dstPng; }
    }

    private static readonly string[] MacProtectedContainerSubtrees =
    {
        "Library/Containers",
        "Library/Group Containers",
        "Library/Mail",
        "Library/Messages",
        "Library/Safari",
    };

    private static bool RequiresMacClipboardStaging(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var candidates = new HashSet<string>(PathComparer);
        try { candidates.Add(Path.GetFullPath(path)); } catch { }
        try
        {
            string resolved = NativeMethods.ResolveExistingPath(path);
            if (!string.IsNullOrEmpty(resolved)) candidates.Add(resolved);
        }
        catch { }

        var protectedRoots = new HashSet<string>(PathComparer);
        void AddProtectedRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return;
            try
            {
                string full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
                if (!string.IsNullOrEmpty(full)) protectedRoots.Add(full);
            }
            catch { }
            try
            {
                string res = NativeMethods.ResolveExistingPath(root).TrimEnd(Path.DirectorySeparatorChar);
                if (!string.IsNullOrEmpty(res)) protectedRoots.Add(res);
            }
            catch { }
        }

        foreach (string sub in MacProtectedContainerSubtrees)
            AddProtectedRoot(Path.Combine(UserHome, sub.Replace('/', Path.DirectorySeparatorChar)));

        string testProtected = (Environment.GetEnvironmentVariable("KOKOMI_TEST_TCC_PROTECTED_ROOT") ?? "").Trim();
        if (testProtected.Length > 0)
        {
            foreach (string entry in testProtected.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                AddProtectedRoot(entry.Trim());
        }

        foreach (string c in candidates)
        {
            foreach (string r in protectedRoots)
            {
                if (c.StartsWith(r + Path.DirectorySeparatorChar, PathComparison))
                    return true;
            }
        }
        return false;
    }

    private static void PruneMacCopyTempDir(int maxKeep = 24)
    {
        try
        {
            if (!Directory.Exists(CopyTempDir)) return;
            var dirs = Directory.GetDirectories(CopyTempDir);
            if (dirs.Length <= maxKeep) return;
            Array.Sort(dirs, (a, b) => Directory.GetLastWriteTimeUtc(b).CompareTo(Directory.GetLastWriteTimeUtc(a)));
            for (int i = maxKeep; i < dirs.Length; i++)
            {
                try { Directory.Delete(dirs[i], true); } catch { }
            }
        }
        catch { }
    }

    private static string StageMacClipboardBytes(ImageRecord record, byte[] bytes, string fileName)
    {
        string safeName = string.IsNullOrWhiteSpace(fileName) ? "image.png" : fileName;
        foreach (char c in Path.GetInvalidFileNameChars()) safeName = safeName.Replace(c, '_');
        string dir = Path.Combine(CopyTempDir, record.id.ToString());
        Directory.CreateDirectory(dir);
        string destPath = Path.Combine(dir, safeName);
        WriteImageAtomic(destPath, bytes);
        PruneMacCopyTempDir();
        return destPath;
    }

    private static Dictionary<string, object> CopyImageToClipboard(ImageRecord record)
        => CopyImageToClipboardWithState(record, out _, out _);

    private static Dictionary<string, object> CopyImageToClipboardWithState(
        ImageRecord record, out long changeCount, out string copiedFilePath, bool preferMetadataPngFile = false)
    {
        changeCount = -1;
        copiedFilePath = "";
        if (record == null || !File.Exists(record.path))
            return new() { { "error", "未找到该图片文件，请刷新后重试" } };
        try
        {
            byte[] raw = ReadAllBytesShared(record.path);
            bool isRawPng = raw != null && raw.Length > 8 &&
                            raw[0] == 0x89 && raw[1] == 0x50 && raw[2] == 0x4E && raw[3] == 0x47;
            byte[] png = null;
            string original = "";
            if (!isRawPng && !string.Equals(record.source, "none", StringComparison.OrdinalIgnoreCase))
            {
                byte[] metaPng = BuildMetadataPng(record, out string metaName, out _);
                if (metaPng != null)
                {
                    png = metaPng;
                    if (preferMetadataPngFile)
                        original = StageMacClipboardBytes(record, metaPng, string.IsNullOrEmpty(metaName) ? "image_with_meta.png" : metaName);
                }
            }
            if (png == null) png = PrepareClipboardPngBytes(raw);
            if (original.Length == 0)
            {
                original = RequiresMacClipboardStaging(record.path)
                    ? StageMacClipboardBytes(record, raw, RealFileName(record))
                    : ClipboardFileFor(record);
            }
            copiedFilePath = original;
            return CopyPngToClipboardWithState(original, png, out changeCount);
        }
        catch (Exception ex) { return ClipboardError(ex); }
    }

    private static Dictionary<string, object> CopyResolvedRecordToClipboardMac(ImageRecord record)
        => CopyResolvedRecordToClipboardMac(record, out _, out _, preferMetadataPngFile: false);

    private static Dictionary<string, object> CopyResolvedRecordToClipboardMac(
        ImageRecord record, out long changeCount, out string copiedFilePath, bool preferMetadataPngFile = false)
    {
        changeCount = -1;
        copiedFilePath = "";
        var chosen = ResolveTakomaOutputRecord(record);
        if (chosen == null || !File.Exists(chosen.path))
            return new() { { "error", "未找到该图片文件，请刷新后重试" } };
        if (IsTomatoRecord(chosen))
        {
            // Route Tomato records through Tomato restoration + metadata-preserving PNG copy (never raw CopyImageToClipboard).
            byte[] restoredPng = GetTomatoRestoredPng(chosen);
            if (restoredPng == null)
                return new() { { "error", "还原小番茄混淆图失败，请刷新后重试" } };
            string restoredFile;
            try
            {
                string directory = Path.Combine(TomatoOutDir, chosen.id.ToString());
                Directory.CreateDirectory(directory);
                string stem = Path.GetFileNameWithoutExtension(string.IsNullOrEmpty(chosen.name) ? chosen.path : chosen.name);
                foreach (char c in Path.GetInvalidFileNameChars()) stem = stem.Replace(c, '_');
                restoredFile = Path.Combine(directory, (stem.Length == 0 ? "image" : stem) + "_已还原.png");
                WriteImageAtomic(restoredFile, restoredPng);
            }
            catch (Exception ex) { return ClipboardError(ex); }
            copiedFilePath = restoredFile;
            return CopyPngToClipboardWithState(restoredFile, restoredPng, out changeCount);
        }
        return CopyImageToClipboardWithState(chosen, out changeCount, out copiedFilePath, preferMetadataPngFile);
    }

    private static Dictionary<string, object> CopyPngToClipboard(string original, byte[] png)
        => CopyPngToClipboardWithState(original, png, out _);

    private static Dictionary<string, object> CopyPngToClipboardWithState(string original, byte[] png, out long changeCount)
    {
        changeCount = -1;
        string tmp = Path.Combine(DropDir, "drop_clipboard_" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            Directory.CreateDirectory(DropDir);
            File.WriteAllBytes(tmp, png);
            string output = RunDesktopBridge(10000, "copy", original, tmp);
            if (!string.IsNullOrWhiteSpace(output))
            {
                try
                {
                    var parsed = NewJson().DeserializeObject(output) as Dictionary<string, object>;
                    if (parsed != null && parsed.TryGetValue("changeCount", out object ccObj) && ccObj != null)
                        long.TryParse(ccObj.ToString(), out changeCount);
                }
                catch { }
            }
            return new() { { "ok", true }, { "with_bitmap", true } };
        }
        catch (Exception ex) { return ClipboardError(ex); }
        finally { try { File.Delete(tmp); } catch (IOException) { } }
    }

    private static bool TryReadPasteboardStateMac(out long changeCount, out bool hasPng, out string filePath)
    {
        changeCount = -1;
        hasPng = false;
        filePath = "";
        try
        {
            string output = RunDesktopBridge(5000, "pasteboard-state");
            var parsed = NewJson().DeserializeObject(output) as Dictionary<string, object>;
            if (parsed == null) return false;
            if (parsed.TryGetValue("changeCount", out object ccObj) && ccObj != null)
                long.TryParse(ccObj.ToString(), out changeCount);
            if (parsed.TryGetValue("hasPng", out object hpObj) && hpObj is bool b)
                hasPng = b;
            if (parsed.TryGetValue("filePath", out object fpObj) && fpObj != null)
                filePath = fpObj.ToString() ?? "";
            return changeCount >= 0;
        }
        catch (Exception ex)
        {
            LogWarn("读取 macOS 剪贴板状态失败：" + ex.Message);
            return false;
        }
    }

    private static void WriteImageAtomic(string path, byte[] png)
    {
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, png);
            ReplaceFileAtomic(tmp, path, false);
        }
        finally { try { File.Delete(tmp); } catch (IOException) { } }
    }

    private static Dictionary<string, object> ClipboardError(Exception ex)
    {
        LogError("复制图片到剪贴板失败", ex);
        return new() { { "error", "复制失败：" + ex.Message } };
    }

    private static void MacOpen(string path, bool reveal = false, string application = null)
    {
        var args = new List<string>();
        if (Environment.GetEnvironmentVariable("KOKOMI_DESKTOP_BACKGROUND") == "1") args.Add("-g");
        if (reveal) args.Add("-R");
        if (!string.IsNullOrEmpty(application)) { args.Add("-a"); args.Add(application); }
        args.Add("--");
        args.Add(Path.GetFullPath(path));
        RunDesktopProcess("/usr/bin/open", 12000, args.ToArray());
    }

    private static Dictionary<string, object> OpenMacFullDiskAccessSettings()
    {
        const string destination = "x-apple.systempreferences:com.apple.preference.security?Privacy_AllFiles";
        try
        {
            string verify = Environment.GetEnvironmentVariable("KOKOMI_VERIFY_QQ_SETTINGS");
            if (verify != null)
            {
                if (!_devMode || verify != "1")
                    return new() { { "error", "完全磁盘访问权限设置的测试模式未启用。" } };
                WriteTextAtomic(Path.Combine(DataDir, "verify-qq-settings.txt"), destination, false);
            }
            else RunDesktopProcess("/usr/bin/open", 10000, destination);
            return new() { { "ok", true } };
        }
        catch (Exception ex)
        {
            LogError("打开完全磁盘访问权限设置失败", ex);
            return new() { { "error", "无法打开系统设置，请手动前往「隐私与安全性 → 完全磁盘访问权限」。" } };
        }
    }

    private static Dictionary<string, object> OpenMacAccessibilitySettings()
    {
        const string destination = "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility";
        try
        {
            string verify = Environment.GetEnvironmentVariable("KOKOMI_VERIFY_ACCESSIBILITY_SETTINGS");
            if (verify != null)
            {
                if (!_devMode || verify != "1")
                    return new() { { "error", "辅助功能权限设置的测试模式未启用。" } };
                WriteTextAtomic(Path.Combine(DataDir, "verify-accessibility-settings.txt"), destination, false);
            }
            else RunDesktopProcess("/usr/bin/open", 10000, destination);
            return new() { { "ok", true } };
        }
        catch (Exception ex)
        {
            LogError("打开辅助功能权限设置失败", ex);
            return new() { { "error", "无法打开系统设置，请手动前往「隐私与安全性 → 辅助功能」。" } };
        }
    }

    private static Dictionary<string, object> OpenMacPath(string path, bool reveal)
    {
        if (string.IsNullOrEmpty(path) || (!File.Exists(path) && !Directory.Exists(path)))
            return new() { { "error", "文件或文件夹不存在" } };
        bool background = Environment.GetEnvironmentVariable("KOKOMI_DESKTOP_BACKGROUND") == "1";
        try
        {
            if (reveal && !background)
            {
                try
                {
                    RunDesktopBridge(10000, "reveal", Path.GetFullPath(path));
                    return new() { { "ok", true }, { "front", true } };
                }
                catch (Exception ex)
                {
                    LogWarn("通过 NSWorkspace 定位文件失败，回退为 open -R：" + ex.Message);
                }
            }
            MacOpen(path, reveal: reveal);
            return new() { { "ok", true }, { "front", !background } };
        }
        catch (Exception ex)
        {
            LogError("在 macOS 打开路径失败", ex);
            return new() { { "error", "打开失败：" + ex.Message } };
        }
    }

    private static Dictionary<string, object> RevealInExplorer(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return new() { { "error", "这张图的文件已经不在了，点一下「刷新」重新同步。" } };
        return OpenMacPath(path, reveal: true);
    }

    private static Dictionary<string, object> OpenFolderInExplorer(string dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return new() { { "error", "文件夹不存在：" + dir } };
        return OpenMacPath(dir, reveal: false);
    }
}
