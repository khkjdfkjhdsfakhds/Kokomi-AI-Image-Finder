using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private const int MaxViewerCopies = 300;
    private static readonly object ViewerQueueLock = new();
    private static readonly HashSet<string> MacViewerQueues = new(StringComparer.Ordinal);
    private static string ActiveMacQueue;
    private static string QueueOwner => "mac-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DataDir)))[..24];
    private static string MacQueueState => Path.Combine(DataDir, "viewer_queues.json");

    private static Dictionary<string, object> OpenFilteredInViewer(List<ImageRecord> matched, int selectedId,
        string selectedPath, int fallbackId, bool useTiefsee)
    {
        if (matched.Count == 0) return new() { { "error", "当前筛选结果为空，没有可打开的图片。" } };
        string folder;
        lock (_stateLock) { folder = _currentRoots.FirstOrDefault(Directory.Exists) ?? _currentFolder; }
        lock (ViewerQueueLock)
        {
            if (!_running) return new() { { "error", "程序正在退出" } };
            string session = null;
            try
            {
                string root;
                try { root = !string.IsNullOrEmpty(folder) && Path.IsPathRooted(folder) ? CreateMacQueueRoot(ResolveDataDirectory(folder)) : CreateMacQueueRoot(DataDir); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                { root = CreateMacQueueRoot(DataDir); }

                session = Path.Combine(root, "v_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(session);
                MacViewerQueues.Add(session);
                SaveMacQueueState();

                var paths = new string[matched.Count];
                var fallback = new List<(int index, string path)>();
                int linked = 0, copied = 0;
                for (int i = 0; i < matched.Count; i++)
                {
                    if (!_running) throw new OperationCanceledException();
                    ImageRecord record = matched[i];
                    if (!File.Exists(record.path)) continue;
                    string mime = ReadImageMimeQuick(record.path);
                    string path = Path.Combine(session, $"{i + 1:D6}_{SanitizeFileName(DragFileName(record, mime))}");
                    if (NativeMethods.CreateHardLink(path, record.path, IntPtr.Zero))
                    {
                        paths[i] = path;
                        linked++;
                    }
                    else
                    {
                        fallback.Add((i, path));
                        if (fallback.Count > MaxViewerCopies)
                            return new() { { "error", $"翻看当前 {matched.Count} 张图时，超过 {MaxViewerCopies} 张无法创建硬链接。请缩小筛选范围或勾选少量图片后重试。" } };
                    }
                }

                foreach (var entry in fallback)
                {
                    if (!_running) throw new OperationCanceledException();
                    try
                    {
                        File.Copy(matched[entry.index].path, entry.path, false);
                        paths[entry.index] = entry.path;
                        copied++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                var available = Enumerable.Range(0, paths.Length).Where(i => paths[i] != null).ToArray();
                if (available.Length == 0)
                    return new() { { "error", "创建翻看队列失败，原文件可能已被移动或删除。" } };
                int start = Array.FindIndex(available, i => matched[i].id == selectedId ||
                    (!string.IsNullOrEmpty(selectedPath) && matched[i].path.Equals(selectedPath, PathComparison)));
                if (start < 0 && fallbackId > 0) start = Array.FindIndex(available, i => matched[i].id == fallbackId);
                if (start < 0) start = 0;

                string app = LaunchViewerQueue(available.Select(i => paths[i]).ToArray(), start, useTiefsee);
                string previous = ActiveMacQueue;
                ActiveMacQueue = session;
                if (previous != null) ThreadPool.QueueUserWorkItem(_ => RemovePreviousMacQueue(previous));
                return new()
                {
                    { "ok", true }, { "total", matched.Count }, { "linked", linked }, { "copied", copied },
                    { "failed", matched.Count - available.Length }, { "opened_name", matched[available[start]].name },
                    { "used_tiefsee", useTiefsee && BoundViewer() != null }, { "tiefsee_exe", _config.tiefsee_exe ?? "" },
                    { "viewer_app", app }, { "queue_dir", session }
                };
            }
            catch (Exception ex)
            {
                LogError("打开 macOS 翻看队列失败", ex);
                return new() { { "error", "打开翻看队列失败：" + ex.Message } };
            }
            finally
            {
                if (session != null && session != ActiveMacQueue && TryRemoveMacQueue(session))
                {
                    MacViewerQueues.Remove(session);
                    TrySaveMacQueueState();
                }
            }
        }
    }

    private static string CreateMacQueueRoot(string folder)
    {
        string container = Path.Combine(folder, ViewDirName);
        string owner = Path.Combine(container, QueueOwner);
        foreach (string dir in new[] { container, owner })
        {
            if (Directory.Exists(dir) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("翻看目录不能是符号链接");
            Directory.CreateDirectory(dir);
        }
        return owner;
    }

    private static void SaveMacQueueState()
    {
        if (MacViewerQueues.Count == 0) File.Delete(MacQueueState);
        else WriteTextAtomic(MacQueueState, NewJson().Serialize(MacViewerQueues), false);
    }

    private static void TrySaveMacQueueState()
    {
        try { SaveMacQueueState(); }
        catch (Exception ex) { LogError("保存翻看队列清理记录失败", ex); }
    }

    private static bool TryRemoveMacQueue(string session, Stopwatch budget = null, int budgetMs = 0)
    {
        try
        {
            if (!Directory.Exists(session)) return true;
            string owner = Path.GetDirectoryName(session);
            string container = Path.GetDirectoryName(owner);
            string name = Path.GetFileName(session);
            if (Path.GetFileName(owner) != QueueOwner || Path.GetFileName(container) != ViewDirName ||
                !name.StartsWith("v_", StringComparison.Ordinal) || !Guid.TryParseExact(name.AsSpan(2), "N", out _) ||
                NativeMethods.ResolveExistingPath(session) != session) return false;

            foreach (string link in Directory.EnumerateFiles(session))
            {
                if (budgetMs > 0 && budget.ElapsedMilliseconds >= budgetMs) return false;
                File.Delete(link);
            }
            Directory.Delete(session);
            try { Directory.Delete(owner); } catch (IOException) { }
            try { Directory.Delete(container); } catch (IOException) { }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogWarn("清理 macOS 翻看队列失败：" + ex.Message);
            return false;
        }
    }

    private static void RemovePreviousMacQueue(string path)
    {
        lock (ViewerQueueLock)
        {
            if (MacViewerQueues.Contains(path) && TryRemoveMacQueue(path))
            {
                MacViewerQueues.Remove(path);
                TrySaveMacQueueState();
            }
        }
    }

    private static void CleanupViewDirs(int budgetMs)
    {
        lock (ViewerQueueLock)
        {
            var watch = Stopwatch.StartNew();
            MacViewerQueues.RemoveWhere(path => TryRemoveMacQueue(path, watch, budgetMs));
            TrySaveMacQueueState();
        }
    }

    private static void CleanupLeftoverViewDirsOnStartup()
    {
        try
        {
            if (!File.Exists(MacQueueState)) return;
            MacViewerQueues.UnionWith(NewJson().Deserialize<string[]>(File.ReadAllText(MacQueueState)) ?? Array.Empty<string>());
            CleanupViewDirs(1500);
        }
        catch (Exception ex) { LogError("载入 macOS 翻看队列清理记录失败", ex); }
    }
}
