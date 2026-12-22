using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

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
        string selectedPath, int fallbackId, bool useTiefsee,
        List<MacBatchManifestTarget> viewerTargets, List<VerifiedTargetHandles> carried)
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
                string root = CreateMacQueueRoot(DataDir);

                session = Path.Combine(root, "v_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(session);
                MacViewerQueues.Add(session);
                SaveMacQueueState();

                if (!PosixFs.TryOpenDirNoFollow(session, out var sessionDirFd, out int dirErr))
                    throw new IOException($"无法打开翻看目录（errno={dirErr}）");
                using var sessionDir = sessionDirFd;
                string copyLimitError = $"翻看当前 {matched.Count} 张图时，超过 {MaxViewerCopies} 张无法创建硬链接。请缩小筛选范围或勾选少量图片后重试。";
                if (viewerTargets.Count > MaxViewerCopies)
                {
                    if (!PosixFs.TryFStat(sessionDir, out var directoryIdentity, out _))
                        throw new IOException("无法读取翻看目录身份");
                    bool supportsHardlinks = ViewerQueueSupportsHardlinksMac(sessionDir, session);
                    int requiredCopies = supportsHardlinks
                        ? viewerTargets.Count(t => t.Physical.Dev != directoryIdentity.Dev)
                        : viewerTargets.Count;
                    if (requiredCopies > MaxViewerCopies) return new() { { "error", copyLimitError } };
                }
                var paths = new string[matched.Count];
                int linked = 0, copied = 0;
                var indices = matched.Select((record, index) => (record.id, index)).ToDictionary(x => x.id, x => x.index);
                void QueueOne(VerifiedTargetHandles h)
                {
                    if (!_running) throw new OperationCanceledException();
                    int i = indices[h.Target.RecId];
                    byte[] head = new byte[16];
                    int read = RandomAccess.Read(h.SrcFd, head, 0);
                    Array.Resize(ref head, read);
                    string mime = DetectImageMime(head, h.Target.Path);
                    string queueName = $"{i + 1:D6}_{SanitizeFileName(DragFileName(matched[i], mime))}";
                    if (PosixFs.TryLinkAt(h.ParentDirFd, h.Target.FileName, sessionDir, queueName, out _))
                    {
                        bool valid = false;
                        if (PosixFs.TryOpenAtNoFollow(sessionDir, queueName, out var queuedFd, out _))
                        {
                            using (queuedFd)
                                valid = PosixFs.TryFStat(queuedFd, out var identity, out _) && identity.MatchesFull4Tuple(in h.Target.Physical);
                        }
                        if (valid)
                        {
                            paths[i] = Path.Combine(session, queueName);
                            linked++;
                            return;
                        }
                        if (!PosixFs.TryUnlinkAt(sessionDir, queueName, removeDir: false, out _))
                            throw new IOException("清理已变化的翻看链接失败");
                    }
                    // A path replacement can invalidate linkat while the carried descriptor still identifies A.
                    if (copied >= MaxViewerCopies)
                        throw new IOException(copyLimitError);
                    if (TryCopyViewerFromFdMac(h, sessionDir, session, queueName))
                    {
                        paths[i] = Path.Combine(session, queueName);
                        copied++;
                    }
                }
                if (carried != null)
                {
                    MaybeRunBatchTestHookMac("KOKOMI_TEST_BATCH_AFTER_PREFLIGHT_HOOK");
                    foreach (var h in carried) QueueOne(h);
                }
                else
                {
                    // Two descriptors per target, at most 56 descriptors retained per chunk.
                    int chunkIndex = 0;
                    for (int offset = 0; offset < viewerTargets.Count; offset += BatchChunkMaxOpenFds / 2)
                    {
                        MaybeRunBatchTestHookMac("KOKOMI_TEST_BATCH_BEFORE_CHUNK_HOOK", chunkIndex: chunkIndex);
                        var chunk = new List<VerifiedTargetHandles>();
                        try
                        {
                            foreach (var target in viewerTargets.Skip(offset).Take(BatchChunkMaxOpenFds / 2))
                                if (TryOpenAndVerifyTargetMac(target, verifyTwin: false, out var h, out _)) chunk.Add(h);
                            MaybeRunBatchTestHookMac("KOKOMI_TEST_BATCH_AFTER_PREFLIGHT_HOOK", chunkIndex: chunkIndex);
                            foreach (var h in chunk) QueueOne(h);
                        }
                        finally { DisposeHandlesList(chunk); }
                        chunkIndex++;
                    }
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

    private static bool ViewerQueueSupportsHardlinksMac(SafeFileHandle sessionDir, string session)
    {
        string probe = ".link-probe-" + Guid.NewGuid().ToString("N");
        string linkedProbe = probe + ".link";
        try
        {
            using (new FileStream(Path.Combine(session, probe), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            return PosixFs.TryLinkAt(sessionDir, probe, sessionDir, linkedProbe, out _);
        }
        finally
        {
            PosixFs.TryUnlinkAt(sessionDir, linkedProbe, removeDir: false, out _);
            PosixFs.TryUnlinkAt(sessionDir, probe, removeDir: false, out _);
        }
    }

    private static bool TryCopyViewerFromFdMac(VerifiedTargetHandles h, SafeFileHandle sessionDir, string session, string queueName)
    {
        string temporaryName = ".kokomi-viewer-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(Path.Combine(session, temporaryName), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[65536];
                long offset = 0;
                while (offset <= h.Target.Physical.Size)
                {
                    int read = RandomAccess.Read(h.SrcFd, buffer, offset);
                    if (read == 0) break;
                    output.Write(buffer, 0, read);
                    offset += read;
                }
                MaybeRunBatchTestHookMac("KOKOMI_TEST_BATCH_AFTER_READ_HOOK", matchPath: h.Target.Path);
                if (offset != h.Target.Physical.Size || !PosixFs.TryFStat(h.SrcFd, out var after, out _)
                    || !after.MatchesFull4Tuple(in h.Target.Physical)) return false;
                output.Flush(true);
            }
            if (!PosixFs.TryRenameAtExcl(sessionDir, temporaryName, sessionDir, queueName, out _)) return false;
            PosixFs.FsyncHandle(sessionDir, out _);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        finally { PosixFs.TryUnlinkAt(sessionDir, temporaryName, removeDir: false, out _); }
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
