using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace TiefseeFilterApp;

internal static partial class Program
{
    internal const string TrashStageDirPrefix = ".kokomi-purge-stage-";
    private static string TrashStageDirName => TrashStageDirPrefix + PosixFs.GetUid().ToString(CultureInfo.InvariantCulture);
    private static string LegacyTrashJsonPath => Path.Combine(DataDir, "image_trash.json");

    internal static bool IsTrashStagingPath(string path)
        => !string.IsNullOrEmpty(path) && path.IndexOf(TrashStageDirPrefix, StringComparison.Ordinal) >= 0;

    internal static string ActiveTrashExcludeFileSql(string fileAlias = "f")
    {
        if (_trashBlocked) return "1=1";
        return $@"NOT EXISTS (
            SELECT 1 FROM trash_file tf
            WHERE tf.state IN ('active', 'purging', 'staged')
              AND ((tf.file_id > 0 AND tf.file_id = {fileAlias}.file_id) OR (tf.file_id = 0 AND tf.path = {fileAlias}.path))
              AND tf.st_dev = {fileAlias}.st_dev
              AND tf.st_ino = {fileAlias}.st_ino
              AND tf.mtime = {fileAlias}.mtime
              AND tf.size = {fileAlias}.size
        )";
    }

    private sealed class MacTrashFileRow
    {
        public long TrashFileId;
        public long TrashId;
        public long FileId;
        public string Path = "";
        public string MountRoot = "";
        public long FsidLo;
        public long FsidHi;
        public long StDev;
        public long StIno;
        public long Mtime;
        public long Size;
        public string StagingPath = "";
        public string State = "active";
        public bool IsOffline;
        public string LastError = "";
    }

    private sealed class MacTrashItemRow
    {
        public long TrashId;
        public int OrigRecId;
        public string DisplayPath = "";
        public string QqMediaKey = "";
        public string AccountId = "";
        public bool IsGroup;
        public long TrashedAtMs;
        public long ExpiresAtMs;
        public string Status = "active";
        public string LastError = "";
        public string SnapshotJson = "{}";
        public readonly List<MacTrashFileRow> Files = new();
        public ImageRecord DisplayRec;
    }

    private sealed class TrashSnapshotDto
    {
        public string name = "";
        public string path = "";
        public string source = "none";
        public string model = "";
        public string prompt = "";
        public string sender_qq = "";
        public string sender_name = "";
        public string source_kind = "";
        public long group_id = -1;
        public string origin_tag = "";
        public long mtime;
        public long chat_time;
        public long display_time;
        public long size;
        public string md5 = "";
        public string content_md5 = "";
        public string account = "";
        public List<string> extra_accounts = new();
        public bool is_tomato;
        public string anim = "";
        public long file_id;
    }

    private sealed class LegacyTrashFileDto { public string p = ""; public long t = 0; public long s = 0; }
    private sealed class LegacyTrashItemDto
    {
        public string path = "";
        public long at = 0;
        public bool group = false;
        public string md5 = "";
        public List<LegacyTrashFileDto> files = new();
    }
    private sealed class LegacyTrashStoreDto { public int version = 1; public List<LegacyTrashItemDto> items = new(); }

    private static readonly HashSet<string> ValidTrashItemStatuses = new(StringComparer.Ordinal)
    {
        "active", "purging", "paused_offline", "paused_mismatch", "partial_restored"
    };

    private static readonly HashSet<string> ValidTrashFileStates = new(StringComparer.Ordinal)
    {
        "active", "purging", "staged", "purged", "mismatch"
    };

    private static readonly string[] RequiredTrashItemCols =
    {
        "trash_id", "rec_id", "display_path", "qq_media_key", "account_id",
        "is_group", "trashed_at_ms", "expires_at_ms", "status", "last_error", "snapshot_json"
    };

    private static readonly string[] RequiredTrashFileCols =
    {
        "trash_file_id", "trash_id", "file_id", "path", "mount_root",
        "fsid_lo", "fsid_hi", "st_dev", "st_ino", "mtime", "size",
        "staging_path", "state", "is_offline", "last_error"
    };

    private static readonly object _macTrashLock = new();
    private static List<MacTrashItemRow> _macTrashItems = new();
    private static readonly Dictionary<int, MacTrashItemRow> _macTrashByRecId = new();
    private static readonly Dictionary<long, MacTrashItemRow> _macTrashByTrashId = new();
    private static readonly Dictionary<long, int> _macTrashRecIdByTrashId = new();
    private static int _macTrashLoopStarted = 0;

    private enum VolumeCheckResult
    {
        Online,
        OnlineDirAbsent,
        Offline,
        SymlinkMismatch,
        PermissionMismatch,
        RetryableError
    }

    private enum FilePurgeOutcome
    {
        Purged,
        Offline,
        Mismatch,
        RetryableError
    }

    // ---------- Lockout / Corruption Guard ----------
    private static void BlockTrashMac(string detail)
    {
        _trashBlocked = true;
        lock (_macTrashLock)
        {
            _macTrashItems = new List<MacTrashItemRow>();
            _macTrashByRecId.Clear();
            _macTrashByTrashId.Clear();
            _trashCount = 0;
            _trashVersion++;
        }
        string msg = "回收站数据表损坏或无法读取：已锁定本次运行的软删除与彻底删除操作，不会删除任何磁盘文件。请先备份并检查数据库后再重启。"
            + (string.IsNullOrEmpty(detail) ? "" : "（" + detail + "）");
        AddDataWarning("trash", msg);
        LogWarn("临时回收站已锁定（_trashBlocked=true）：" + (detail ?? "未知错误"));
    }

    private static Dictionary<string, object> TrashBlockedError()
        => new()
        {
            { "error", "回收站数据表损坏或无法读取，本次运行已锁定所有删除与彻底删除操作。请检查数据库后重启检索器。" },
            { "trash_blocked", true }
        };

    private static string TrashPrecheckMac(Dictionary<string, object> body, out bool isBlocked)
    {
        isBlocked = false;
        if (GetBodyStr(body, "run_id", "") != RunId)
            return "后台程序重新启动过，这个网页里的图片编号已经失效。请刷新网页后重新选择。";
        if (_trashBlocked)
        {
            isBlocked = true;
            return "回收站数据表损坏或无法读取，本次运行已锁定所有删除与彻底删除操作。请检查数据库后重启检索器。";
        }
        lock (_stateLock)
        {
            if (_scanning) return "正在扫描图库，等扫描完再试。";
        }
        return null;
    }

    // ---------- Startup Initialization, Integrity Validation & Crash Recovery ----------
    private static void InitializeTrashOnStartupMac()
    {
        List<MacTrashFileRow> recoveryRows;
        try
        {
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                ValidateTrashSchemaAndIntegrityLocked(db);
                MaybeImportLegacyTrashJsonOnceLocked(db);
                recoveryRows = LoadRecoveryCandidateFilesLocked(db);
            }
        }
        catch (Exception ex)
        {
            BlockTrashMac(ex.Message);
            return;
        }

        try
        {
            if (recoveryRows.Count > 0)
            {
                LogInfo($"启动恢复临时回收站：发现 {recoveryRows.Count} 个未完成清理的文件记录");
                foreach (var tf in recoveryRows)
                {
                    if (_trashBlocked) return;
                    RecoverSingleTrashFileMac(tf);
                }
            }

            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                ReconcileAllTrashItemStatusesAndHideActiveLocked(db);
                RefreshTrashMemoryCacheLocked(db);
            }
        }
        catch (Exception ex)
        {
            BlockTrashMac(ex.Message);
            return;
        }

        if (_trashCount > 0)
            LogInfo($"回收站里有 {_trashCount} 张图");

        if (Interlocked.Exchange(ref _macTrashLoopStarted, 1) == 0)
        {
            var th = new Thread(TrashPurgeLoopMac)
            {
                IsBackground = true,
                Name = "MacTrash",
                Priority = ThreadPriority.BelowNormal
            };
            th.Start();
        }
    }

    private static void ValidateTrashSchemaAndIntegrityLocked(IntPtr db)
    {
        if (!HasTableLocked(db, "trash_item") || !HasTableLocked(db, "trash_file"))
            throw new IOException("缺少 trash_item 或 trash_file 数据表");

        var itemCols = GetTableColumnsLocked(db, "trash_item");
        foreach (string col in RequiredTrashItemCols)
            if (!itemCols.Contains(col))
                throw new IOException($"trash_item 缺少必需列 {col}");

        var fileCols = GetTableColumnsLocked(db, "trash_file");
        foreach (string col in RequiredTrashFileCols)
            if (!fileCols.Contains(col))
                throw new IOException($"trash_file 缺少必需列 {col}");

        CheckTableIntegrityLocked(db, "trash_item");
        CheckTableIntegrityLocked(db, "trash_file");

        var itemIds = new HashSet<long>();
        using (var stmt = new SqliteStmtScope(db,
            "SELECT trash_id, display_path, status, snapshot_json FROM trash_item;"))
        {
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                long tid = SqliteNative.ColumnInt64(stmt.Stmt, 0);
                string dispPath = SqliteNative.ColText(stmt.Stmt, 1);
                string status = SqliteNative.ColText(stmt.Stmt, 2);
                string snapJson = SqliteNative.ColText(stmt.Stmt, 3);
                if (tid <= 0 || string.IsNullOrEmpty(dispPath))
                    throw new IOException($"trash_item({tid}) 缺少有效路径");
                if (!ValidTrashItemStatuses.Contains(status))
                    throw new IOException($"trash_item({tid}) 包含非法状态 '{status}'");
                var parsed = NewJson().DeserializeObject(snapJson) as Dictionary<string, object>;
                if (parsed == null)
                    throw new IOException($"trash_item({tid}) 的 snapshot_json 损坏");
                itemIds.Add(tid);
            }
        }

        using (var stmt = new SqliteStmtScope(db,
            "SELECT trash_file_id, trash_id, path, state FROM trash_file;"))
        {
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                long tfid = SqliteNative.ColumnInt64(stmt.Stmt, 0);
                long tid = SqliteNative.ColumnInt64(stmt.Stmt, 1);
                string p = SqliteNative.ColText(stmt.Stmt, 2);
                string st = SqliteNative.ColText(stmt.Stmt, 3);
                if (!itemIds.Contains(tid))
                    throw new IOException($"trash_file({tfid}) 引用了不存在的 trash_id={tid}");
                if (!ValidTrashFileStates.Contains(st))
                    throw new IOException($"trash_file({tfid}) 包含非法状态 '{st}'");
                if (st != "purged" && string.IsNullOrEmpty(p))
                    throw new IOException($"trash_file({tfid}) 缺少有效路径");
            }
        }
    }

    private static void CheckTableIntegrityLocked(IntPtr db, string tableName)
    {
        var results = new List<string>();
        using (var stmt = new SqliteStmtScope(db, $"PRAGMA integrity_check({tableName});"))
        {
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                results.Add(SqliteNative.ColText(stmt.Stmt, 0));
        }
        if (results.Count != 1 || !string.Equals(results[0], "ok", StringComparison.OrdinalIgnoreCase))
            throw new IOException($"{tableName} 完整性校验失败：{string.Join("; ", results)}");
    }

    private static void MaybeImportLegacyTrashJsonOnceLocked(IntPtr db)
    {
        if (HasMetaFlagLocked(db, "trash_json_imported")) return;
        string legacyPath = LegacyTrashJsonPath;
        if (!File.Exists(legacyPath))
        {
            SetMetaTextLocked(db, "trash_json_imported", "1");
            return;
        }
        try
        {
            string raw = File.ReadAllText(legacyPath);
            var store = NewJson().Deserialize<LegacyTrashStoreDto>(raw);
            if (store?.items != null && store.items.Count > 0)
            {
                long now = NowUnixMs();
                bool isSp = BeginSqliteTxOrSavepointLocked(db, "legacy_trash", out string spName);
                bool committed = false;
                try
                {
                    int imported = 0;
                    foreach (var it in store.items)
                    {
                        if (it == null || string.IsNullOrEmpty(it.path) || it.files == null || it.files.Count == 0) continue;
                        var captured = new List<(long FileId, string Path, PosixVolumeIdentity Vol, PosixFileIdentity Id)>();
                        foreach (var f in it.files)
                        {
                            if (f == null || string.IsNullOrEmpty(f.p)) continue;
                            if (!TryCapturePhysicalMember(f.p, out var vol, out var fidInfo)) continue;
                            long fid = LookupFileIdByPathLocked(db, f.p);
                            if (fid > 0) BackfillFileIdentityLocked(db, fid, fidInfo.Dev, fidInfo.Ino, fidInfo.MtimeTicks, fidInfo.Size);
                            captured.Add((fid, f.p, vol, fidInfo));
                        }
                        if (captured.Count == 0) continue;
                        long at = it.at > now + 300000 ? now : (it.at > 0 ? it.at : now);
                        long exp = at + TrashKeepMs;
                        var snap = new TrashSnapshotDto
                        {
                            name = Path.GetFileName(it.path) ?? "",
                            path = it.path,
                            mtime = captured[0].Id.MtimeTicks,
                            display_time = captured[0].Id.MtimeTicks,
                            size = captured[0].Id.Size,
                            md5 = it.md5 ?? "",
                            file_id = captured[0].FileId
                        };
                        long trashId = InsertTrashItemLocked(db, 0, it.path, it.md5 ?? "", "", it.group, at, exp, "active", "", NewJson().Serialize(snap));
                        foreach (var c in captured)
                            InsertTrashFileLocked(db, trashId, c.FileId, c.Path, c.Vol.MountRoot, c.Vol.FsidLo, c.Vol.FsidHi, c.Id.Dev, c.Id.Ino, c.Id.MtimeTicks, c.Id.Size);
                        imported++;
                    }
                    SetMetaTextLocked(db, "trash_json_imported", "1");
                    CommitSqliteTxOrSavepointLocked(db, isSp, spName);
                    committed = true;
                    if (imported > 0) LogInfo($"已单向导入旧版 image_trash.json 中的 {imported} 条回收站记录至 SQLite");
                }
                finally
                {
                    if (!committed) RollbackSqliteTxOrSavepointLocked(db, isSp, spName);
                }
            }
            else
            {
                SetMetaTextLocked(db, "trash_json_imported", "1");
            }
        }
        catch (Exception ex)
        {
            LogWarn("导入旧版 image_trash.json 失败（不影响 SQLite 回收站）：" + ex.Message);
        }
    }

    private static List<MacTrashFileRow> LoadRecoveryCandidateFilesLocked(IntPtr db)
    {
        var list = new List<MacTrashFileRow>();
        using var stmt = new SqliteStmtScope(db, @"
            SELECT trash_file_id, trash_id, file_id, path, mount_root, fsid_lo, fsid_hi,
                   st_dev, st_ino, mtime, size, staging_path, state, is_offline, last_error
            FROM trash_file
            WHERE state IN ('purging', 'staged')
            ORDER BY trash_file_id ASC;");
        while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            list.Add(ReadTrashFileRow(stmt.Stmt));
        return list;
    }

    private static MacTrashFileRow ReadTrashFileRow(IntPtr stmt)
    {
        return new MacTrashFileRow
        {
            TrashFileId = SqliteNative.ColumnInt64(stmt, 0),
            TrashId = SqliteNative.ColumnInt64(stmt, 1),
            FileId = SqliteNative.ColumnInt64(stmt, 2),
            Path = SqliteNative.ColText(stmt, 3),
            MountRoot = SqliteNative.ColText(stmt, 4),
            FsidLo = SqliteNative.ColumnInt64(stmt, 5),
            FsidHi = SqliteNative.ColumnInt64(stmt, 6),
            StDev = SqliteNative.ColumnInt64(stmt, 7),
            StIno = SqliteNative.ColumnInt64(stmt, 8),
            Mtime = SqliteNative.ColumnInt64(stmt, 9),
            Size = SqliteNative.ColumnInt64(stmt, 10),
            StagingPath = SqliteNative.ColText(stmt, 11),
            State = SqliteNative.ColText(stmt, 12),
            IsOffline = SqliteNative.ColumnInt(stmt, 13) != 0,
            LastError = SqliteNative.ColText(stmt, 14)
        };
    }

    // ---------- Physical Capture & Volume Verification Helpers ----------
    private static bool TryCapturePhysicalMember(string filePath, out PosixVolumeIdentity vol, out PosixFileIdentity id)
    {
        vol = default;
        id = default;
        if (string.IsNullOrEmpty(filePath)) return false;
        string parentDir = Path.GetDirectoryName(filePath);
        string fileName = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(parentDir) || string.IsNullOrEmpty(fileName)) return false;
        if (!PosixFs.TryOpenDirNoFollow(parentDir, out var dirFd, out _)) return false;
        using (dirFd)
        {
            if (!PosixFs.TryFStatFs(dirFd, out vol, out _, parentDir)) return false;
            if (!PosixFs.TryOpenAtNoFollow(dirFd, fileName, out var fileFd, out _)) return false;
            using (fileFd)
            {
                if (!PosixFs.TryFStat(fileFd, out id, out _)) return false;
                return id.IsRegularFile;
            }
        }
    }

    private static bool MatchesFull4Tuple(in PosixFileIdentity cur, MacTrashFileRow tf)
        => cur.IsRegularFile
           && cur.Dev == tf.StDev
           && cur.Ino == tf.StIno
           && cur.MtimeTicks == tf.Mtime
           && cur.Size == tf.Size;

    private static VolumeCheckResult OpenAndVerifyVolumeForDir(
        string dirPath, string expectedMountRoot, long expectedFsidLo, long expectedFsidHi,
        out SafeFileHandle dirFd, out int lastErrno)
    {
        dirFd = null;
        lastErrno = 0;
        if (PosixFs.TryOpenDirNoFollow(dirPath, out var fd, out int openErr))
        {
            if (!PosixFs.TryFStatFs(fd, out var vol, out int sfErr, dirPath))
            {
                fd.Dispose();
                lastErrno = sfErr;
                return VolumeCheckResult.RetryableError;
            }
            if (!vol.Matches(expectedMountRoot, expectedFsidLo, expectedFsidHi))
            {
                fd.Dispose();
                return VolumeCheckResult.Offline;
            }
            dirFd = fd;
            return VolumeCheckResult.Online;
        }

        lastErrno = openErr;
        if (openErr == PosixFs.ELOOP) return VolumeCheckResult.SymlinkMismatch;
        if (openErr == PosixFs.EACCES || openErr == PosixFs.EPERM) return VolumeCheckResult.PermissionMismatch;
        if (openErr != PosixFs.ENOENT && openErr != PosixFs.ENOTDIR) return VolumeCheckResult.RetryableError;

        // Directory is absent: walk ancestors via O_DIRECTORY|O_NOFOLLOW + fstatfs to distinguish
        // unmounted external volume (Offline!) from genuinely deleted subdirectory on the verified volume.
        string cur = Path.GetDirectoryName(dirPath);
        while (!string.IsNullOrEmpty(cur))
        {
            if (PosixFs.TryOpenDirNoFollow(cur, out var ancFd, out int ancErr))
            {
                using (ancFd)
                {
                    if (!PosixFs.TryFStatFs(ancFd, out var ancVol, out int sfErr, cur))
                    {
                        lastErrno = sfErr;
                        return VolumeCheckResult.RetryableError;
                    }
                    return ancVol.Matches(expectedMountRoot, expectedFsidLo, expectedFsidHi)
                        ? VolumeCheckResult.OnlineDirAbsent
                        : VolumeCheckResult.Offline;
                }
            }
            if (ancErr == PosixFs.ELOOP) return VolumeCheckResult.SymlinkMismatch;
            if (ancErr == PosixFs.EACCES || ancErr == PosixFs.EPERM) return VolumeCheckResult.PermissionMismatch;
            string next = Path.GetDirectoryName(cur);
            if (string.Equals(next, cur, StringComparison.Ordinal)) break;
            cur = next;
        }
        return VolumeCheckResult.Offline;
    }

    private static bool TryOpenOrCreatePrivateStageDir(
        SafeFileHandle parentDirFd, string parentDirPath,
        string expectedMountRoot, long expectedFsidLo, long expectedFsidHi,
        out SafeFileHandle stageDirFd, out bool isOffline, out string errMsg)
    {
        stageDirFd = null;
        isOffline = false;
        errMsg = "";
        string stageName = TrashStageDirName;
        if (!PosixFs.TryMkdirAt(parentDirFd, stageName, PosixFs.ModeOwnerOnlyDir, out int mkErr) && mkErr != PosixFs.EEXIST)
        {
            errMsg = $"无法创建私密暂存目录（errno={mkErr}）";
            return false;
        }
        if (!PosixFs.TryOpenDirAtNoFollow(parentDirFd, stageName, out var sfd, out int openErr))
        {
            errMsg = $"无法安全打开私密暂存目录（errno={openErr}）";
            return false;
        }
        if (!PosixFs.TryFStat(sfd, out var st, out int stErr))
        {
            sfd.Dispose();
            errMsg = $"无法校验暂存目录属性（errno={stErr}）";
            return false;
        }
        uint uid = PosixFs.GetUid();
        if (!st.IsDirectory || st.Uid != uid || st.Permissions != PosixFs.ModeOwnerOnlyDir)
        {
            sfd.Dispose();
            errMsg = $"私密暂存目录权限或属主校验失败（uid={st.Uid}, mode={Convert.ToString(st.Permissions, 8)}）";
            return false;
        }
        string stageFullPath = Path.Combine(parentDirPath, stageName);
        if (!PosixFs.TryFStatFs(sfd, out var vol, out int sfErr, stageFullPath))
        {
            sfd.Dispose();
            errMsg = $"无法校验暂存目录所属卷（errno={sfErr}）";
            return false;
        }
        if (!vol.Matches(expectedMountRoot, expectedFsidLo, expectedFsidHi))
        {
            sfd.Dispose();
            isOffline = true;
            errMsg = "暂存目录所在卷与原始卷不一致";
            return false;
        }
        stageDirFd = sfd;
        return true;
    }

    // ---------- Test-Only Deterministic Fault Injection Helpers (100% no-op when env vars unset) ----------
    private static void MaybeRunTestCrashHook(string stageName)
    {
        string target = Environment.GetEnvironmentVariable("KOKOMI_TEST_TRASH_CRASH_STAGE");
        if (string.IsNullOrEmpty(target)) return;
        if (string.Equals(target, stageName, StringComparison.Ordinal))
            PosixFs.KillSelfSigKillForTest();
    }

    private static void MaybeRunTestPreStageSwapHook(string targetPath)
    {
        string spec = Environment.GetEnvironmentVariable("KOKOMI_TEST_TRASH_SWAP_BEFORE_STAGE");
        if (string.IsNullOrEmpty(spec) || string.IsNullOrEmpty(targetPath)) return;
        string raw = spec;
        string specFile = null;
        if (spec.StartsWith("@", StringComparison.Ordinal))
        {
            specFile = spec.Substring(1);
            if (!File.Exists(specFile)) return;
            try { raw = File.ReadAllText(specFile).Trim(); }
            catch { return; }
        }
        if (string.IsNullOrWhiteSpace(raw)) return;
        string[] parts = raw.Split('|');
        if (parts.Length < 3) return;
        if (!string.Equals(parts[0], targetPath, StringComparison.Ordinal)) return;

        // Disarm immediately so retries/subsequent steps do not repeat the swap.
        if (specFile != null) { try { File.Delete(specFile); } catch { } }
        else { try { Environment.SetEnvironmentVariable("KOKOMI_TEST_TRASH_SWAP_BEFORE_STAGE", null); } catch { } }

        string mode = parts[1];
        string payload = parts[2];
        try
        {
            if (string.Equals(mode, "symlink", StringComparison.Ordinal))
            {
                string tmpLink = targetPath + ".kokomi-test-symlink-" + Guid.NewGuid().ToString("N");
                File.CreateSymbolicLink(tmpLink, payload);
                PosixFs.RenameOrThrow(tmpLink, targetPath);
            }
            else if (string.Equals(mode, "replace", StringComparison.Ordinal) ||
                     string.Equals(mode, "replace_preserve", StringComparison.Ordinal))
            {
                DateTime origMtime = File.GetLastWriteTimeUtc(targetPath);
                string tmpNew = targetPath + ".kokomi-test-swap-" + Guid.NewGuid().ToString("N");
                File.Copy(payload, tmpNew, overwrite: true);
                if (string.Equals(mode, "replace_preserve", StringComparison.Ordinal))
                    File.SetLastWriteTimeUtc(tmpNew, origMtime);
                PosixFs.RenameOrThrow(tmpNew, targetPath);
            }
        }
        catch (Exception ex)
        {
            LogWarn("测试预暂存替换钩子执行失败：" + ex.Message);
        }
    }

    // ---------- Core TOCTOU-Free Single-File Purge & Recovery State Machine ----------
    private static FilePurgeOutcome ExecuteSingleFilePurgeMac(MacTrashFileRow tf, out bool unlinkedFile)
    {
        unlinkedFile = false;
        if (tf.State == "purged") return FilePurgeOutcome.Purged;
        if (tf.State == "mismatch") return FilePurgeOutcome.Mismatch;
        if (tf.State == "staged") return ResumeStagedFileMac(tf, out unlinkedFile);
        if (tf.State == "purging") return ResumePurgingFileMac(tf, out unlinkedFile);
        return PurgeActiveFileFromStep1Mac(tf, out unlinkedFile);
    }

    private static void RecoverSingleTrashFileMac(MacTrashFileRow tf)
    {
        if (tf.State == "staged")
        {
            ResumeStagedFileMac(tf, out _);
        }
        else if (tf.State == "purging")
        {
            ResumePurgingFileMac(tf, out _);
        }
    }

    private static FilePurgeOutcome PurgeActiveFileFromStep1Mac(MacTrashFileRow tf, out bool unlinkedFile)
    {
        unlinkedFile = false;
        string parentDir = Path.GetDirectoryName(tf.Path);
        string fileName = Path.GetFileName(tf.Path);
        if (string.IsNullOrEmpty(parentDir) || string.IsNullOrEmpty(fileName))
        {
            MarkTrashFileMismatchMac(tf, "文件路径无效");
            return FilePurgeOutcome.Mismatch;
        }

        // Step 1: Open parent dir FIRST + fstatfs(dirfd)
        var volRes = OpenAndVerifyVolumeForDir(parentDir, tf.MountRoot, tf.FsidLo, tf.FsidHi, out var dirFd, out int dirErr);
        if (volRes == VolumeCheckResult.Offline)
        {
            MarkTrashFileOfflineMac(tf, "目标所在卷未挂载或卷标识已变更");
            return FilePurgeOutcome.Offline;
        }
        if (volRes == VolumeCheckResult.OnlineDirAbsent)
        {
            FinalizeTrashFilePurgedMac(tf);
            return FilePurgeOutcome.Purged;
        }
        if (volRes == VolumeCheckResult.SymlinkMismatch)
        {
            MarkTrashFileMismatchMac(tf, "父目录已被替换为符号链接，已跳过删除");
            return FilePurgeOutcome.Mismatch;
        }
        if (volRes == VolumeCheckResult.PermissionMismatch)
        {
            MarkTrashFileMismatchMac(tf, $"无权限访问父目录（errno={dirErr}），已跳过删除");
            return FilePurgeOutcome.Mismatch;
        }
        if (volRes != VolumeCheckResult.Online || dirFd == null)
        {
            UpdateTrashFileErrorMac(tf, $"打开父目录失败（errno={dirErr}）");
            return FilePurgeOutcome.RetryableError;
        }

        using (dirFd)
        {
            // Step 2: openat(dirfd, name, O_RDONLY|O_NOFOLLOW) + fstat(fd) full 4-tuple check
            if (!PosixFs.TryOpenAtNoFollow(dirFd, fileName, out var fileFd, out int openAtErr))
            {
                if (openAtErr == PosixFs.ENOENT)
                {
                    // Volume identity already verified on this exact dirFd -> genuinely absent on verified volume.
                    FinalizeTrashFilePurgedMac(tf);
                    return FilePurgeOutcome.Purged;
                }
                if (openAtErr == PosixFs.ELOOP)
                {
                    MarkTrashFileMismatchMac(tf, "目标路径已被替换为符号链接，已跳过删除");
                    return FilePurgeOutcome.Mismatch;
                }
                if (openAtErr == PosixFs.EACCES || openAtErr == PosixFs.EPERM)
                {
                    MarkTrashFileMismatchMac(tf, $"无权限读取目标文件（errno={openAtErr}），已跳过删除");
                    return FilePurgeOutcome.Mismatch;
                }
                UpdateTrashFileErrorMac(tf, $"打开目标文件失败（errno={openAtErr}）");
                return FilePurgeOutcome.RetryableError;
            }

            using (fileFd)
            {
                if (!PosixFs.TryFStat(fileFd, out var curId, out int stErr))
                {
                    UpdateTrashFileErrorMac(tf, $"读取目标文件状态失败（errno={stErr}）");
                    return FilePurgeOutcome.RetryableError;
                }
                if (!MatchesFull4Tuple(in curId, tf))
                {
                    MarkTrashFileMismatchMac(tf, "目标文件物理身份或内容已改变，已跳过删除");
                    return FilePurgeOutcome.Mismatch;
                }
            }

            // Step 3: Stage into private 0700 same-volume dir -> verify -> commit 'staged' -> unlinkat -> Step 4 finalize
            return StageVerifyUnlinkAndFinalizeMac(tf, dirFd, parentDir, fileName, out unlinkedFile);
        }
    }

    private static FilePurgeOutcome StageVerifyUnlinkAndFinalizeMac(
        MacTrashFileRow tf, SafeFileHandle dirFd, string parentDir, string fileName, out bool unlinkedFile)
    {
        unlinkedFile = false;
        if (!TryOpenOrCreatePrivateStageDir(dirFd, parentDir, tf.MountRoot, tf.FsidLo, tf.FsidHi,
            out var stageDirFd, out bool stageOffline, out string stageErr))
        {
            if (stageOffline)
            {
                MarkTrashFileOfflineMac(tf, stageErr);
                return FilePurgeOutcome.Offline;
            }
            UpdateTrashFileErrorMac(tf, stageErr);
            return FilePurgeOutcome.RetryableError;
        }

        using (stageDirFd)
        {
            string stageDirName = TrashStageDirName;
            string uniqueName = $"t{tf.TrashFileId}_{Guid.NewGuid():N}";
            string stagingPath = Path.Combine(parentDir, stageDirName, uniqueName);

            // Durable pre-stage commit BEFORE moving on disk
            CommitTrashFilePhaseMac(tf, "purging", stagingPath, isOffline: false, lastError: "");
            MaybeRunTestCrashHook("after_purging_commit");
            MaybeRunTestPreStageSwapHook(tf.Path);

            if (!PosixFs.TryRenameAtExcl(dirFd, fileName, stageDirFd, uniqueName, out int renErr))
            {
                if (renErr == PosixFs.ENOENT)
                {
                    FinalizeTrashFilePurgedMac(tf);
                    TryCleanupEmptyStageDirBestEffort(dirFd, stageDirName);
                    return FilePurgeOutcome.Purged;
                }
                UpdateTrashFileErrorMac(tf, $"移动文件到私密暂存目录失败（errno={renErr}）");
                return FilePurgeOutcome.RetryableError;
            }

            // Verify staged entry via openat(stage_dirfd, unique_name, O_RDONLY|O_NOFOLLOW) + fstat full 4-tuple
            if (!PosixFs.TryOpenAtNoFollow(stageDirFd, uniqueName, out var stagedFd, out int openStagedErr))
            {
                if (openStagedErr == PosixFs.ELOOP)
                {
                    // Symlink got swapped in right before renameatx_np -> roll back and mark mismatch!
                    bool restoredBack = PosixFs.TryRenameAtExcl(stageDirFd, uniqueName, dirFd, fileName, out _);
                    MarkTrashFileMismatchMac(tf, "暂存校验检测到符号链接替换，已中止删除", clearStagingPath: restoredBack);
                    TryCleanupEmptyStageDirBestEffort(dirFd, stageDirName);
                    return FilePurgeOutcome.Mismatch;
                }
                UpdateTrashFileErrorMac(tf, $"打开暂存文件失败（errno={openStagedErr}）");
                return FilePurgeOutcome.RetryableError;
            }

            PosixFileIdentity stagedId;
            int stagedStatErr;
            bool stagedStatOk;
            using (stagedFd)
            {
                stagedStatOk = PosixFs.TryFStat(stagedFd, out stagedId, out stagedStatErr);
            }

            if (!stagedStatOk)
            {
                UpdateTrashFileErrorMac(tf, $"校验暂存文件状态失败（errno={stagedStatErr}）");
                return FilePurgeOutcome.RetryableError;
            }

            if (!MatchesFull4Tuple(in stagedId, tf))
            {
                // Concurrent path swap OR in-place content rewrite detected -> restore back via RENAME_EXCL!
                bool restoredBack = PosixFs.TryRenameAtExcl(stageDirFd, uniqueName, dirFd, fileName, out _);
                MarkTrashFileMismatchMac(tf, "暂存校验发现文件身份或内容已变更，已回滚并中止删除", clearStagingPath: restoredBack);
                TryCleanupEmptyStageDirBestEffort(dirFd, stageDirName);
                return FilePurgeOutcome.Mismatch;
            }

            // Durable transition state = 'staged' BEFORE calling unlinkat!
            CommitTrashFilePhaseMac(tf, "staged", stagingPath, isOffline: false, lastError: "");
            MaybeRunTestCrashHook("after_staged_commit");

            // Now safely unlink inside owner-only 0700 staging directory
            if (!PosixFs.TryUnlinkAt(stageDirFd, uniqueName, removeDir: false, out int unlinkErr) && unlinkErr != PosixFs.ENOENT)
            {
                UpdateTrashFileErrorMac(tf, $"删除暂存文件失败（errno={unlinkErr}）");
                return FilePurgeOutcome.RetryableError;
            }
            unlinkedFile = unlinkErr == 0;
            TryCleanupEmptyStageDirBestEffort(dirFd, stageDirName);
            MaybeRunTestCrashHook("after_unlink_before_finalize");

            // Step 4: Finalization transaction (physical-identity CAS + cross-library rep re-election)
            FinalizeTrashFilePurgedMac(tf);
            return FilePurgeOutcome.Purged;
        }
    }

    private static FilePurgeOutcome ResumeStagedFileMac(MacTrashFileRow tf, out bool unlinkedFile)
    {
        unlinkedFile = false;
        string stagingPath = tf.StagingPath ?? "";
        string stageDir = Path.GetDirectoryName(stagingPath);
        string uniqueName = Path.GetFileName(stagingPath);
        string parentDir = Path.GetDirectoryName(tf.Path);
        string stageDirName = !string.IsNullOrEmpty(stageDir) ? Path.GetFileName(stageDir) : TrashStageDirName;

        if (string.IsNullOrEmpty(stagingPath) || string.IsNullOrEmpty(stageDir) || string.IsNullOrEmpty(uniqueName))
        {
            // Defensive: if somehow staged without staging_path, verify volume of parentDir before finalizing
            var pCheck = OpenAndVerifyVolumeForDir(parentDir, tf.MountRoot, tf.FsidLo, tf.FsidHi, out var pFd, out _);
            pFd?.Dispose();
            if (pCheck == VolumeCheckResult.Offline)
            {
                MarkTrashFileOfflineMac(tf, "目标所在卷未挂载（staged 待恢复）");
                return FilePurgeOutcome.Offline;
            }
            FinalizeTrashFilePurgedMac(tf);
            return FilePurgeOutcome.Purged;
        }

        var volRes = OpenAndVerifyVolumeForDir(stageDir, tf.MountRoot, tf.FsidLo, tf.FsidHi, out var stageDirFd, out int dirErr);
        if (volRes == VolumeCheckResult.Offline)
        {
            // Preserve state = 'staged' with orthogonal is_offline = 1!
            MarkTrashFileOfflineMac(tf, "目标所在卷未挂载，已保留 staged 状态等待重挂后恢复");
            return FilePurgeOutcome.Offline;
        }
        if (volRes == VolumeCheckResult.OnlineDirAbsent)
        {
            // Verified f_fsid volume is online and staging dir is gone -> unlink already completed before crash!
            FinalizeTrashFilePurgedMac(tf);
            return FilePurgeOutcome.Purged;
        }
        if (volRes == VolumeCheckResult.SymlinkMismatch)
        {
            MarkTrashFileMismatchMac(tf, $"暂存目录异常（errno={dirErr}），已中止恢复", clearStagingPath: false);
            return FilePurgeOutcome.Mismatch;
        }
        if (volRes != VolumeCheckResult.Online || stageDirFd == null)
        {
            UpdateTrashFileErrorMac(tf, $"恢复时无法打开暂存目录（errno={dirErr}）");
            return FilePurgeOutcome.RetryableError;
        }

        using (stageDirFd)
        {
            if (!PosixFs.TryFStat(stageDirFd, out var dirStat, out _) ||
                !dirStat.IsDirectory || dirStat.Uid != PosixFs.GetUid() || dirStat.Permissions != PosixFs.ModeOwnerOnlyDir)
            {
                UpdateTrashFileErrorMac(tf, "暂存目录属主或 0700 权限校验失败，已保留恢复记录");
                return FilePurgeOutcome.RetryableError;
            }

            if (!PosixFs.TryOpenAtNoFollow(stageDirFd, uniqueName, out var sfd, out int openErr))
            {
                if (openErr == PosixFs.ENOENT || openErr == PosixFs.ENOTDIR)
                {
                    // Staged entry already unlinked before crash on verified f_fsid volume -> finalize directly!
                    if (PosixFs.TryOpenDirNoFollow(parentDir, out var pfd, out _))
                    {
                        using (pfd) TryCleanupEmptyStageDirBestEffort(pfd, stageDirName);
                    }
                    FinalizeTrashFilePurgedMac(tf);
                    return FilePurgeOutcome.Purged;
                }
                if (openErr == PosixFs.ELOOP)
                {
                    MarkTrashFileMismatchMac(tf, $"暂存条目异常（errno={openErr}），已中止删除", clearStagingPath: false);
                    return FilePurgeOutcome.Mismatch;
                }
                UpdateTrashFileErrorMac(tf, $"恢复时无法打开暂存条目（errno={openErr}）");
                return FilePurgeOutcome.RetryableError;
            }

            PosixFileIdentity stagedId;
            int stErr;
            bool stOk;
            using (sfd) { stOk = PosixFs.TryFStat(sfd, out stagedId, out stErr); }
            if (!stOk)
            {
                UpdateTrashFileErrorMac(tf, $"恢复时读取暂存条目状态失败（errno={stErr}）");
                return FilePurgeOutcome.RetryableError;
            }
            if (!MatchesFull4Tuple(in stagedId, tf))
            {
                MarkTrashFileMismatchMac(tf, "恢复校验发现暂存文件与捕获身份不符，已中止删除", clearStagingPath: false);
                return FilePurgeOutcome.Mismatch;
            }

            if (!PosixFs.TryUnlinkAt(stageDirFd, uniqueName, removeDir: false, out int unlinkErr) && unlinkErr != PosixFs.ENOENT)
            {
                UpdateTrashFileErrorMac(tf, $"恢复时删除暂存文件失败（errno={unlinkErr}）");
                return FilePurgeOutcome.RetryableError;
            }
            unlinkedFile = unlinkErr == 0;
            if (PosixFs.TryOpenDirNoFollow(parentDir, out var parentFd, out _))
            {
                using (parentFd) TryCleanupEmptyStageDirBestEffort(parentFd, stageDirName);
            }
            FinalizeTrashFilePurgedMac(tf);
            return FilePurgeOutcome.Purged;
        }
    }

    private static FilePurgeOutcome ResumePurgingFileMac(MacTrashFileRow tf, out bool unlinkedFile)
    {
        unlinkedFile = false;
        string stagingPath = tf.StagingPath ?? "";
        string parentDir = Path.GetDirectoryName(tf.Path);
        string fileName = Path.GetFileName(tf.Path);

        // Inspect the original path only after positive evidence that staging is absent.
        if (!string.IsNullOrEmpty(stagingPath))
        {
            string stageDir = Path.GetDirectoryName(stagingPath);
            string uniqueName = Path.GetFileName(stagingPath);
            if (string.IsNullOrEmpty(stageDir) || string.IsNullOrEmpty(uniqueName))
            {
                UpdateTrashFileErrorMac(tf, "暂存路径无效，已保留恢复记录");
                return FilePurgeOutcome.RetryableError;
            }
            var stVol = OpenAndVerifyVolumeForDir(stageDir, tf.MountRoot, tf.FsidLo, tf.FsidHi, out var stageDirFd, out int stDirErr);
            if (stVol == VolumeCheckResult.Offline)
            {
                MarkTrashFileOfflineMac(tf, "目标所在卷未挂载，已保留 purging 状态等待重挂后恢复");
                return FilePurgeOutcome.Offline;
            }
            if (stVol == VolumeCheckResult.SymlinkMismatch)
            {
                MarkTrashFileMismatchMac(tf, "暂存目录为符号链接，已中止恢复", clearStagingPath: false);
                return FilePurgeOutcome.Mismatch;
            }
            if (stVol != VolumeCheckResult.OnlineDirAbsent)
            {
                if (stVol != VolumeCheckResult.Online || stageDirFd == null)
                {
                    stageDirFd?.Dispose();
                    UpdateTrashFileErrorMac(tf, $"恢复时无法打开暂存目录（errno={stDirErr}）");
                    return FilePurgeOutcome.RetryableError;
                }
                using (stageDirFd)
                {
                    if (!PosixFs.TryFStat(stageDirFd, out var dirStat, out _) || !dirStat.IsDirectory
                        || dirStat.Uid != PosixFs.GetUid() || dirStat.Permissions != PosixFs.ModeOwnerOnlyDir)
                    {
                        UpdateTrashFileErrorMac(tf, "暂存目录属主或 0700 权限校验失败，已保留恢复记录");
                        return FilePurgeOutcome.RetryableError;
                    }
                    if (PosixFs.TryOpenAtNoFollow(stageDirFd, uniqueName, out var sfd, out int openErr))
                    {
                        PosixFileIdentity stagedId;
                        bool statOk;
                        using (sfd) { statOk = PosixFs.TryFStat(sfd, out stagedId, out _); }
                        if (!statOk)
                        {
                            UpdateTrashFileErrorMac(tf, "恢复时无法读取暂存文件状态");
                            return FilePurgeOutcome.RetryableError;
                        }
                        if (!MatchesFull4Tuple(in stagedId, tf))
                        {
                            MarkTrashFileMismatchMac(tf, "恢复时暂存文件身份不符，已中止删除", clearStagingPath: false);
                            return FilePurgeOutcome.Mismatch;
                        }
                        CommitTrashFilePhaseMac(tf, "staged", stagingPath, isOffline: false, lastError: "");
                        return ResumeStagedFileMac(tf, out unlinkedFile);
                    }
                    if (openErr == PosixFs.ELOOP)
                    {
                        MarkTrashFileMismatchMac(tf, "暂存文件为符号链接，已中止删除", clearStagingPath: false);
                        return FilePurgeOutcome.Mismatch;
                    }
                    if (openErr != PosixFs.ENOENT && openErr != PosixFs.ENOTDIR)
                    {
                        UpdateTrashFileErrorMac(tf, $"恢复时无法打开暂存条目（errno={openErr}）");
                        return FilePurgeOutcome.RetryableError;
                    }
                }
            }
        }

        // 2) staging_path is absent -> inspect parentDir on verified f_fsid
        var pVol = OpenAndVerifyVolumeForDir(parentDir, tf.MountRoot, tf.FsidLo, tf.FsidHi, out var parentDirFd, out int pErr);
        if (pVol == VolumeCheckResult.Offline)
        {
            MarkTrashFileOfflineMac(tf, "目标所在卷未挂载，已保留 purging 状态等待重挂后恢复");
            return FilePurgeOutcome.Offline;
        }
        if (pVol == VolumeCheckResult.OnlineDirAbsent)
        {
            FinalizeTrashFilePurgedMac(tf);
            return FilePurgeOutcome.Purged;
        }
        if (pVol == VolumeCheckResult.SymlinkMismatch || pVol == VolumeCheckResult.PermissionMismatch)
        {
            MarkTrashFileMismatchMac(tf, $"恢复 purging 时父目录校验失败（errno={pErr}），已中止删除");
            return FilePurgeOutcome.Mismatch;
        }
        if (pVol != VolumeCheckResult.Online || parentDirFd == null)
        {
            UpdateTrashFileErrorMac(tf, $"恢复 purging 时无法打开父目录（errno={pErr}）");
            return FilePurgeOutcome.RetryableError;
        }

        using (parentDirFd)
        {
            if (!PosixFs.TryOpenAtNoFollow(parentDirFd, fileName, out var origFd, out int origErr))
            {
                if (origErr == PosixFs.ENOENT)
                {
                    // Absent on verified f_fsid -> finalize step 4 directly!
                    FinalizeTrashFilePurgedMac(tf);
                    return FilePurgeOutcome.Purged;
                }
                if (origErr == PosixFs.ELOOP || origErr == PosixFs.EACCES || origErr == PosixFs.EPERM)
                {
                    MarkTrashFileMismatchMac(tf, $"恢复 purging 时原路径异常（errno={origErr}），已中止删除");
                    return FilePurgeOutcome.Mismatch;
                }
                UpdateTrashFileErrorMac(tf, $"恢复 purging 时无法打开原路径（errno={origErr}）");
                return FilePurgeOutcome.RetryableError;
            }

            PosixFileIdentity origId;
            int stErr;
            bool stOk;
            using (origFd) { stOk = PosixFs.TryFStat(origFd, out origId, out stErr); }
            if (!stOk)
            {
                UpdateTrashFileErrorMac(tf, $"恢复 purging 时读取原文件状态失败（errno={stErr}）");
                return FilePurgeOutcome.RetryableError;
            }
            if (!MatchesFull4Tuple(in origId, tf))
            {
                // Different 4-tuple at original path during pre-stage recovery -> NEVER assume pre-stage unlink!
                MarkTrashFileMismatchMac(tf, "恢复 purging 时原路径已被新文件替换，已中止删除且保留新文件");
                return FilePurgeOutcome.Mismatch;
            }

            // Original file still matches full 4-tuple -> resume Step 3!
            return StageVerifyUnlinkAndFinalizeMac(tf, parentDirFd, parentDir, fileName, out unlinkedFile);
        }
    }

    private static void TryCleanupEmptyStageDirBestEffort(SafeFileHandle parentDirFd, string stageDirName)
    {
        if (parentDirFd == null || parentDirFd.IsInvalid || parentDirFd.IsClosed || string.IsNullOrEmpty(stageDirName)) return;
        PosixFs.TryUnlinkAt(parentDirFd, stageDirName, removeDir: true, out _);
    }

    // ---------- SQLite Durable State Transitions & Finalization ----------
    private static void TraceTrashSyncForTestMac(IntPtr db, string phase)
    {
        string path = Environment.GetEnvironmentVariable("KOKOMI_TEST_TRASH_SYNC_TRACE");
        if (string.IsNullOrEmpty(path)) return;
        using (var stmt = new SqliteStmtScope(db, "PRAGMA synchronous;"))
        {
            if (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                File.AppendAllText(path, NewJson().Serialize(new Dictionary<string, object> {
                    { "phase", phase }, { "sync", SqliteNative.ColumnInt(stmt.Stmt, 0) } }) + "\n");
        }
    }

    private static void CommitTrashFilePhaseMac(MacTrashFileRow tf, string newState, string stagingPath, bool isOffline, string lastError)
    {
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            SqliteNative.ExecOrThrow(db, "PRAGMA synchronous = FULL;");
            bool committed = false;
            bool began = false;
            try
            {
                SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
                began = true;
                TraceTrashSyncForTestMac(db, newState);
                using (var stmt = new SqliteStmtScope(db, @"
                    UPDATE trash_file
                    SET state = ?1, staging_path = ?2, is_offline = ?3, last_error = ?4
                    WHERE trash_file_id = ?5;"))
                {
                    SqliteNative.BindText(stmt.Stmt, 1, newState);
                    SqliteNative.BindText(stmt.Stmt, 2, stagingPath ?? "");
                    SqliteNative.BindInt(stmt.Stmt, 3, isOffline ? 1 : 0);
                    SqliteNative.BindText(stmt.Stmt, 4, lastError ?? "");
                    SqliteNative.BindInt64(stmt.Stmt, 5, tf.TrashFileId);
                    SqliteNative.StepDoneOrThrow(db, stmt.Stmt);
                }
                RecomputeTrashItemStatusLocked(db, tf.TrashId, removeIfAllPurged: false);
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
                // FULL commit has synced the WAL. Checkpoint is additional best-effort consolidation.
                int busyTimeout = 1500;
                using (var timeout = new SqliteStmtScope(db, "PRAGMA busy_timeout;"))
                    if (SqliteNative.Step(timeout.Stmt) == SqliteNative.Row) busyTimeout = SqliteNative.ColumnInt(timeout.Stmt, 0);
                SqliteNative.BusyTimeout(db, 0);
                try { SqliteNative.WalCheckpointV2(db, IntPtr.Zero, 1, out _, out _); }
                finally { SqliteNative.BusyTimeout(db, busyTimeout); }
            }
            finally
            {
                if (began && !committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
                SqliteNative.ExecOrThrow(db, "PRAGMA synchronous = NORMAL;");
                TraceTrashSyncForTestMac(db, "normal");
            }
        }
        tf.State = newState;
        tf.StagingPath = stagingPath ?? "";
        tf.IsOffline = isOffline;
        tf.LastError = lastError ?? "";
    }

    private static void MarkTrashFileOfflineMac(MacTrashFileRow tf, string errMsg)
    {
        // Orthogonal is_offline = 1 WITHOUT overwriting trash_file.state!
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            try
            {
                using (var stmt = new SqliteStmtScope(db,
                    "UPDATE trash_file SET is_offline = 1, last_error = ?1 WHERE trash_file_id = ?2;"))
                {
                    SqliteNative.BindText(stmt.Stmt, 1, errMsg ?? "");
                    SqliteNative.BindInt64(stmt.Stmt, 2, tf.TrashFileId);
                    SqliteNative.StepDoneOrThrow(db, stmt.Stmt);
                }
                RecomputeTrashItemStatusLocked(db, tf.TrashId, removeIfAllPurged: false);
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
            }
            finally
            {
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }
        }
        tf.IsOffline = true;
        tf.LastError = errMsg ?? "";
    }

    private static void MarkTrashFileMismatchMac(MacTrashFileRow tf, string errMsg, bool clearStagingPath = true)
    {
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            try
            {
                string nextStage = clearStagingPath ? "" : (tf.StagingPath ?? "");
                using (var stmt = new SqliteStmtScope(db, @"
                    UPDATE trash_file
                    SET state = 'mismatch', staging_path = ?1, is_offline = 0, last_error = ?2
                    WHERE trash_file_id = ?3;"))
                {
                    SqliteNative.BindText(stmt.Stmt, 1, nextStage);
                    SqliteNative.BindText(stmt.Stmt, 2, errMsg ?? "");
                    SqliteNative.BindInt64(stmt.Stmt, 3, tf.TrashFileId);
                    SqliteNative.StepDoneOrThrow(db, stmt.Stmt);
                }
                RecomputeTrashItemStatusLocked(db, tf.TrashId, removeIfAllPurged: false);
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
            }
            finally
            {
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }
        }
        tf.State = "mismatch";
        if (clearStagingPath) tf.StagingPath = "";
        tf.IsOffline = false;
        tf.LastError = errMsg ?? "";
        LogWarn($"临时回收站跳过不匹配文件 {tf.Path}：{errMsg}");
    }

    private static void UpdateTrashFileErrorMac(MacTrashFileRow tf, string errMsg)
    {
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            try
            {
                using (var stmt = new SqliteStmtScope(db,
                    "UPDATE trash_file SET last_error = ?1 WHERE trash_file_id = ?2;"))
                {
                    SqliteNative.BindText(stmt.Stmt, 1, errMsg ?? "");
                    SqliteNative.BindInt64(stmt.Stmt, 2, tf.TrashFileId);
                    SqliteNative.StepDoneOrThrow(db, stmt.Stmt);
                }
                RecomputeTrashItemStatusLocked(db, tf.TrashId, removeIfAllPurged: false);
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
            }
            finally
            {
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }
        }
        tf.LastError = errMsg ?? "";
    }

    private static void FinalizeTrashFilePurgedMac(MacTrashFileRow tf)
    {
        CaptureLibraryStateSnapshotMac(null, out string curLibKey, out _, out string curFolder, out string curKind, out var curRoots);
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            try
            {
                // 1) Mark trash_file purged
                using (var upTf = new SqliteStmtScope(db, @"
                    UPDATE trash_file
                    SET state = 'purged', staging_path = '', is_offline = 0, last_error = ''
                    WHERE trash_file_id = ?1;"))
                {
                    SqliteNative.BindInt64(upTf.Stmt, 1, tf.TrashFileId);
                    SqliteNative.StepDoneOrThrow(db, upTf.Stmt);
                }

                // 2) Capture affected (library_key, logical_key) across ALL Libraries BEFORE deleting file row
                var affectedFileIds = new HashSet<long>();
                if (tf.FileId > 0) affectedFileIds.Add(tf.FileId);
                else
                {
                    long foundFid = LookupFileIdByPathLocked(db, tf.Path);
                    if (foundFid > 0) affectedFileIds.Add(foundFid);
                }
                var affectedMd5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string md5 = ExtractNtqqMd5Key(tf.Path);
                if (!string.IsNullOrEmpty(md5)) affectedMd5s.Add(md5);

                var preAffectedByLib = CollectAffectedLibrariesForFileIdsLocked(db, affectedFileIds, affectedMd5s);

                // 3) Physical-identity CAS delete on file table (NEVER deletes a replacement file!)
                int deletedFileRows = 0;
                if (tf.FileId > 0)
                {
                    using var delFile = new SqliteStmtScope(db, @"
                        DELETE FROM file
                        WHERE file_id = ?1 AND st_dev = ?2 AND st_ino = ?3 AND mtime = ?4 AND size = ?5;");
                    SqliteNative.BindInt64(delFile.Stmt, 1, tf.FileId);
                    SqliteNative.BindInt64(delFile.Stmt, 2, tf.StDev);
                    SqliteNative.BindInt64(delFile.Stmt, 3, tf.StIno);
                    SqliteNative.BindInt64(delFile.Stmt, 4, tf.Mtime);
                    SqliteNative.BindInt64(delFile.Stmt, 5, tf.Size);
                    SqliteNative.StepDoneOrThrow(db, delFile.Stmt);
                    deletedFileRows = SqliteNative.Changes(db);
                }
                else
                {
                    using var delFile = new SqliteStmtScope(db, @"
                        DELETE FROM file
                        WHERE path = ?1 AND st_dev = ?2 AND st_ino = ?3 AND mtime = ?4 AND size = ?5;");
                    SqliteNative.BindText(delFile.Stmt, 1, tf.Path);
                    SqliteNative.BindInt64(delFile.Stmt, 2, tf.StDev);
                    SqliteNative.BindInt64(delFile.Stmt, 3, tf.StIno);
                    SqliteNative.BindInt64(delFile.Stmt, 4, tf.Mtime);
                    SqliteNative.BindInt64(delFile.Stmt, 5, tf.Size);
                    SqliteNative.StepDoneOrThrow(db, delFile.Stmt);
                    deletedFileRows = SqliteNative.Changes(db);
                }

                // 4) Re-elect rep_file_id and projected columns across ALL affected Libraries
                if (preAffectedByLib.Count > 0)
                    ReprojectAffectedLibrariesLocked(db, preAffectedByLib);

                // 5) Invalidate affected dir_snapshot
                string dirPath = ComputeDirPathMac(tf.Path);
                if (!string.IsNullOrEmpty(dirPath))
                    InvalidateDirSnapshotsLocked(db, new[] { dirPath });

                // 6) Update or remove trash_item once all its trash_file rows are finalized
                RecomputeTrashItemStatusLocked(db, tf.TrashId, removeIfAllPurged: true);

                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
                InvalidateMacRecordCache();
                RefreshTrashMemoryCacheLocked(db);

                if (!string.IsNullOrEmpty(curLibKey) && (deletedFileRows > 0 || preAffectedByLib.ContainsKey(curLibKey)))
                {
                    int.TryParse(GetMetaTextLocked(db, "proj_deduped:" + curLibKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out int deduped);
                    RefreshLibraryStatsFromSqliteLocked(db, curLibKey, curRoots, deduped, curFolder, curKind);
                }
            }
            finally
            {
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }
        }
        tf.State = "purged";
        tf.StagingPath = "";
        tf.IsOffline = false;
        tf.LastError = "";
        lock (_stateLock) { _dataVersion++; }
        _simGlobalDirty = _simGlobalMust = true;
        ScheduleSameView(100);
    }

    private static void RecomputeTrashItemStatusLocked(IntPtr db, long trashId, bool removeIfAllPurged)
    {
        int total = 0, purged = 0, active = 0, purging = 0, staged = 0, mismatch = 0, offline = 0;
        string firstErr = "";
        using (var stmt = new SqliteStmtScope(db,
            "SELECT state, is_offline, last_error FROM trash_file WHERE trash_id = ?1;"))
        {
            SqliteNative.BindInt64(stmt.Stmt, 1, trashId);
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                total++;
                string st = SqliteNative.ColText(stmt.Stmt, 0);
                bool off = SqliteNative.ColumnInt(stmt.Stmt, 1) != 0;
                string err = SqliteNative.ColText(stmt.Stmt, 2);
                if (st == "purged") purged++;
                else if (st == "active") active++;
                else if (st == "purging") purging++;
                else if (st == "staged") staged++;
                else if (st == "mismatch") mismatch++;
                if (off) offline++;
                if (firstErr.Length == 0 && err.Length > 0) firstErr = err;
            }
        }

        if (total == 0 || (removeIfAllPurged && purged == total))
        {
            using var del = new SqliteStmtScope(db, "DELETE FROM trash_item WHERE trash_id = ?1;");
            SqliteNative.BindInt64(del.Stmt, 1, trashId);
            SqliteNative.StepDoneOrThrow(db, del.Stmt);
            return;
        }

        string nextStatus;
        if (offline > 0) nextStatus = "paused_offline";
        else if (mismatch > 0) nextStatus = "paused_mismatch";
        else if (purging > 0 || staged > 0) nextStatus = "purging";
        else nextStatus = "active";

        using (var upd = new SqliteStmtScope(db,
            "UPDATE trash_item SET status = ?1, last_error = ?2 WHERE trash_id = ?3;"))
        {
            SqliteNative.BindText(upd.Stmt, 1, nextStatus);
            SqliteNative.BindText(upd.Stmt, 2, firstErr);
            SqliteNative.BindInt64(upd.Stmt, 3, trashId);
            SqliteNative.StepDoneOrThrow(db, upd.Stmt);
        }
    }

    private static void ReconcileAllTrashItemStatusesAndHideActiveLocked(IntPtr db)
    {
        var trashIds = new List<long>();
        using (var stmt = new SqliteStmtScope(db, "SELECT trash_id FROM trash_item;"))
        {
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                trashIds.Add(SqliteNative.ColumnInt64(stmt.Stmt, 0));
        }
        var activeFileIds = new HashSet<long>();
        var activeMd5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var stmt = new SqliteStmtScope(db,
            "SELECT file_id, path FROM trash_file WHERE state IN ('active', 'purging', 'staged');"))
        {
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                long fid = SqliteNative.ColumnInt64(stmt.Stmt, 0);
                string p = SqliteNative.ColText(stmt.Stmt, 1);
                if (fid > 0) activeFileIds.Add(fid);
                string m = ExtractNtqqMd5Key(p);
                if (!string.IsNullOrEmpty(m)) activeMd5s.Add(m);
            }
        }
        if (trashIds.Count == 0 && activeFileIds.Count == 0) return;

        SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
        bool committed = false;
        try
        {
            foreach (long tid in trashIds)
                RecomputeTrashItemStatusLocked(db, tid, removeIfAllPurged: true);
            if (activeFileIds.Count > 0)
            {
                var affected = CollectAffectedLibrariesForFileIdsLocked(db, activeFileIds, activeMd5s);
                if (affected.Count > 0) ReprojectAffectedLibrariesLocked(db, affected);
            }
            SqliteNative.ExecOrThrow(db, "COMMIT;");
            committed = true;
            InvalidateMacRecordCache();
        }
        finally
        {
            if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
        }
    }

    // ---------- Cross-Library Projection & Representative Re-Election ----------
    private static bool ParseLibraryKeyFlagsMac(string libKey, out bool recursive, out bool dedupe)
    {
        recursive = true;
        dedupe = true;
        if (string.IsNullOrEmpty(libKey)) return false;
        if (libKey.IndexOf("|rec=0", StringComparison.Ordinal) >= 0) recursive = false;
        else if (libKey.IndexOf("|rec=1", StringComparison.Ordinal) >= 0) recursive = true;
        if (libKey.IndexOf("|dedupe=0", StringComparison.Ordinal) >= 0) dedupe = false;
        else if (libKey.IndexOf("|dedupe=1", StringComparison.Ordinal) >= 0) dedupe = true;
        return true;
    }

    private static Dictionary<string, List<string>> LoadAllProjectedLibraryRootsLocked(IntPtr db)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using (var stmt = new SqliteStmtScope(db,
            "SELECT key, value FROM cache_meta WHERE key LIKE 'proj_roots:%';"))
        {
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                string key = SqliteNative.ColText(stmt.Stmt, 0);
                string val = SqliteNative.ColText(stmt.Stmt, 1);
                if (key.Length <= "proj_roots:".Length) continue;
                string libKey = key.Substring("proj_roots:".Length);
                var roots = val.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(NormDir)
                    .Where(r => r.Length > 0)
                    .Distinct(PathComparer)
                    .ToList();
                if (roots.Count > 0) map[libKey] = roots;
            }
        }
        // Fallback for v2|...|roots=... keys or current active library if not yet in proj_roots
        using (var stmt = new SqliteStmtScope(db, "SELECT DISTINCT library_key FROM library_image;"))
        {
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                string libKey = SqliteNative.ColText(stmt.Stmt, 0);
                if (string.IsNullOrEmpty(libKey) || map.ContainsKey(libKey)) continue;
                int idx = libKey.IndexOf("|roots=", StringComparison.Ordinal);
                if (idx >= 0)
                {
                    string raw = libKey.Substring(idx + "|roots=".Length);
                    var roots = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .Select(NormDir).Where(r => r.Length > 0).Distinct(PathComparer).ToList();
                    if (roots.Count > 0) map[libKey] = roots;
                }
            }
        }
        CaptureLibraryStateSnapshotMac(null, out string curKey, out _, out _, out _, out var curRoots);
        if (!string.IsNullOrEmpty(curKey) && !map.ContainsKey(curKey) && curRoots.Count > 0)
            map[curKey] = NormalizeDistinctRoots(curRoots);
        return map;
    }

    private static Dictionary<string, HashSet<string>> CollectAffectedLibrariesForFileIdsLocked(
        IntPtr db, IReadOnlyCollection<long> fileIds, IReadOnlyCollection<string> md5s)
    {
        var byLib = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void AddKey(string lk, string logKey)
        {
            if (string.IsNullOrEmpty(lk) || string.IsNullOrEmpty(logKey)) return;
            if (!byLib.TryGetValue(lk, out var set)) byLib[lk] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(logKey);
        }

        if (fileIds != null && fileIds.Count > 0)
        {
            var fidList = fileIds.Where(id => id > 0).Distinct().ToList();
            const int chunk = 400;
            for (int off = 0; off < fidList.Count; off += chunk)
            {
                var slice = fidList.GetRange(off, Math.Min(chunk, fidList.Count - off));
                var marks = new List<string>(slice.Count);
                for (int i = 0; i < slice.Count; i++) marks.Add("?" + (i + 1));
                string inClause = string.Join(",", marks);
                using var stmt = new SqliteStmtScope(db, $@"
                    SELECT DISTINCT li.library_key, li.logical_key
                    FROM library_image li
                    WHERE li.rep_file_id IN ({inClause})
                       OR li.id IN (SELECT m.library_image_id FROM library_image_member m WHERE m.file_id IN ({inClause}));");
                for (int i = 0; i < slice.Count; i++) SqliteNative.BindInt64(stmt.Stmt, i + 1, slice[i]);
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                    AddKey(SqliteNative.ColText(stmt.Stmt, 0), SqliteNative.ColText(stmt.Stmt, 1));
            }
        }

        if (md5s != null && md5s.Count > 0)
        {
            var mList = md5s.Where(m => !string.IsNullOrEmpty(m)).Select(m => m.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
            const int chunk = 400;
            for (int off = 0; off < mList.Count; off += chunk)
            {
                var slice = mList.GetRange(off, Math.Min(chunk, mList.Count - off));
                var marks = new List<string>(slice.Count);
                for (int i = 0; i < slice.Count; i++) marks.Add("?" + (i + 1));
                string inClause = string.Join(",", marks);
                using var stmt = new SqliteStmtScope(db, $@"
                    SELECT DISTINCT library_key, logical_key
                    FROM library_image
                    WHERE qq_media_key IN ({inClause});");
                for (int i = 0; i < slice.Count; i++) SqliteNative.BindText(stmt.Stmt, i + 1, slice[i]);
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                    AddKey(SqliteNative.ColText(stmt.Stmt, 0), SqliteNative.ColText(stmt.Stmt, 1));
            }
        }
        return byLib;
    }

    private static void ReprojectAffectedLibrariesLocked(
        IntPtr db, Dictionary<string, HashSet<string>> affectedByLib, bool preserveUnaffectedFileVer = true)
    {
        if (affectedByLib == null || affectedByLib.Count == 0) return;
        string oldFileVer = GetMetaTextLocked(db, "proj_file_ver");
        var rootsByLib = LoadAllProjectedLibraryRootsLocked(db);

        // Snapshot all libraries currently synced to oldFileVer so unaffected libraries don't needlessly full-rebuild
        var syncedLibs = new List<string>();
        if (preserveUnaffectedFileVer && !string.IsNullOrEmpty(oldFileVer))
        {
            using var stmt = new SqliteStmtScope(db,
                "SELECT key, value FROM cache_meta WHERE key LIKE 'proj_file_ver:%';");
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                string k = SqliteNative.ColText(stmt.Stmt, 0);
                string v = SqliteNative.ColText(stmt.Stmt, 1);
                if (v == oldFileVer && k.Length > "proj_file_ver:".Length)
                    syncedLibs.Add(k.Substring("proj_file_ver:".Length));
            }
        }

        foreach (var kv in affectedByLib)
        {
            string libKey = kv.Key;
            var keys = kv.Value;
            if (keys == null || keys.Count == 0) continue;
            ParseLibraryKeyFlagsMac(libKey, out bool recursive, out bool dedupe);
            if (rootsByLib.TryGetValue(libKey, out var roots) && roots.Count > 0)
            {
                var accounts = roots.Select(ResolveAccountDescriptorForRoot).ToList();
                ReprojectLogicalKeysLocked(db, libKey, roots, accounts, recursive, dedupe, keys);
                EnsureLibraryPhEvaluatedLocked(db, libKey);
                RecomputeAndStoreProjDedupedLocked(db, libKey, dedupe);
            }
            else
            {
                // Fallback when proj_roots meta is absent (e.g., handcrafted fixture DB): re-elect directly from library_image_member
                ReprojectOrphanedLibraryKeysFallbackLocked(db, libKey, keys);
            }
        }

        long nextFileVer = BumpMetaCounterLocked(db, "proj_file_ver");
        string nextFileVerStr = nextFileVer.ToString(CultureInfo.InvariantCulture);
        foreach (string lk in affectedByLib.Keys)
            SetMetaTextLocked(db, "proj_file_ver:" + lk, nextFileVerStr);
        foreach (string lk in syncedLibs)
            if (!affectedByLib.ContainsKey(lk))
                SetMetaTextLocked(db, "proj_file_ver:" + lk, nextFileVerStr);
    }

    private static void ReprojectOrphanedLibraryKeysFallbackLocked(IntPtr db, string libKey, HashSet<string> logicalKeys)
    {
        long projGen = BumpMetaCounterLocked(db, "proj_gen");
        string activeTrashFilter = ActiveTrashExcludeFileSql("f");
        using var upStmt = new SqliteStmtScope(db, @"
            INSERT INTO library_image(
                library_key, logical_key, rep_file_id, rep_path, rep_mtime, rep_size,
                display_time, rep_chat_time, source, model, family, origin_tag,
                sender_qq, qq_media_key, content_md5, is_tomato, anim_kind, accounts_csv, proj_gen
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19)
            ON CONFLICT(library_key, logical_key) DO UPDATE SET
                rep_file_id = excluded.rep_file_id, rep_path = excluded.rep_path,
                rep_mtime = excluded.rep_mtime, rep_size = excluded.rep_size,
                display_time = excluded.display_time, rep_chat_time = excluded.rep_chat_time,
                source = excluded.source, model = excluded.model, family = excluded.family,
                origin_tag = excluded.origin_tag, sender_qq = excluded.sender_qq,
                qq_media_key = excluded.qq_media_key, content_md5 = excluded.content_md5,
                is_tomato = excluded.is_tomato, anim_kind = excluded.anim_kind,
                accounts_csv = excluded.accounts_csv, proj_gen = excluded.proj_gen,
                ph_ver = 0
            RETURNING id;");
        using var delLibStmt = new SqliteStmtScope(db, "DELETE FROM library_image WHERE library_key = ?1 AND logical_key = ?2;");
        using var delMemStmt = new SqliteStmtScope(db, "DELETE FROM library_image_member WHERE library_image_id = ?1;");
        using var insMemStmt = new SqliteStmtScope(db, "INSERT OR IGNORE INTO library_image_member(library_image_id, file_id, account_id) VALUES (?1, ?2, ?3);");

        foreach (string lk in logicalKeys)
        {
            var rows = new List<FileProjRow>();
            using (var stmt = new SqliteStmtScope(db, $@"
                SELECT f.file_id, f.path, f.account_id, f.mtime, f.size, f.source, f.model, f.family,
                       f.display_hint, f.origin_tag, f.qq_media_key, f.content_md5, f.sender_qq, f.chat_time,
                       EXISTS(SELECT 1 FROM file_payload fp WHERE fp.file_id = f.file_id AND fp.prompt != ''),
                       COALESCE(fa.anim_kind, ''), COALESCE(fa.tomato_state, -1), COALESCE(fa.tomato_dir, 0), COALESCE(fa.tomato_src_path, '')
                FROM library_image li
                JOIN library_image_member m ON m.library_image_id = li.id
                JOIN file f ON f.file_id = m.file_id
                LEFT JOIN file_analysis fa ON fa.file_id = f.file_id AND fa.mtime = f.mtime AND fa.size = f.size
                WHERE li.library_key = ?1 AND li.logical_key = ?2 AND {activeTrashFilter};"))
            {
                SqliteNative.BindText(stmt.Stmt, 1, libKey);
                SqliteNative.BindText(stmt.Stmt, 2, lk);
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                {
                    string src = SqliteNative.ColText(stmt.Stmt, 5);
                    if (string.IsNullOrEmpty(src)) src = "none";
                    string mdl = SqliteNative.ColText(stmt.Stmt, 6);
                    string fam = SqliteNative.ColText(stmt.Stmt, 7);
                    if (fam.Length == 0 && src != "none" && mdl.Length > 0) fam = ComputeFamilyMac(src, mdl);
                    rows.Add(new FileProjRow
                    {
                        FileId = SqliteNative.ColumnInt64(stmt.Stmt, 0),
                        Path = SqliteNative.ColText(stmt.Stmt, 1),
                        AccountId = SqliteNative.ColText(stmt.Stmt, 2),
                        Mtime = SqliteNative.ColumnInt64(stmt.Stmt, 3),
                        Size = SqliteNative.ColumnInt64(stmt.Stmt, 4),
                        Source = string.Intern(src),
                        Model = mdl.Length == 0 ? "" : string.Intern(mdl),
                        Family = fam.Length == 0 ? "" : string.Intern(fam),
                        DisplayHint = SqliteNative.ColumnInt64(stmt.Stmt, 8),
                        OriginTag = string.Intern(SqliteNative.ColText(stmt.Stmt, 9)),
                        QqMediaKey = SqliteNative.ColText(stmt.Stmt, 10),
                        ContentMd5 = SqliteNative.ColText(stmt.Stmt, 11),
                        SenderQq = SqliteNative.ColText(stmt.Stmt, 12),
                        ChatTime = SqliteNative.ColumnInt64(stmt.Stmt, 13),
                        HasPrompt = SqliteNative.ColumnInt(stmt.Stmt, 14) != 0,
                        AnimKind = SqliteNative.ColText(stmt.Stmt, 15),
                        TomatoState = SqliteNative.ColumnInt(stmt.Stmt, 16),
                        TomatoDir = SqliteNative.ColumnInt(stmt.Stmt, 17),
                        TomatoSrcPath = SqliteNative.ColText(stmt.Stmt, 18)
                    });
                }
            }
            if (rows.Count == 0)
            {
                SqliteNative.Reset(delLibStmt.Stmt); SqliteNative.ClearBindings(delLibStmt.Stmt);
                SqliteNative.BindText(delLibStmt.Stmt, 1, libKey);
                SqliteNative.BindText(delLibStmt.Stmt, 2, lk);
                SqliteNative.StepDoneOrThrow(db, delLibStmt.Stmt);
                continue;
            }
            var best = rows[0];
            var members = new List<(long FileId, string AccountId)>(rows.Count);
            string mergedQq = best.SenderQq;
            foreach (var r in rows)
            {
                members.Add((r.FileId, r.AccountId));
                if (IsBetterProjCandidate(r, best)) best = r;
                if (string.IsNullOrEmpty(mergedQq) && !string.IsNullOrEmpty(r.SenderQq)) mergedQq = r.SenderQq;
            }
            var item = new LogicalProjItem
            {
                LogicalKey = lk,
                Rep = best,
                MergedSenderQq = mergedQq,
                EffectiveSenderQq = mergedQq,
                RepChatTime = best.ChatTime,
                DisplayTime = EffectiveRowDisplayTime(best)
            };
            item.Members.AddRange(members);
            long id = UpsertLibraryImageRowLocked(db, upStmt.Stmt, libKey, item, projGen);
            SqliteNative.Reset(delMemStmt.Stmt); SqliteNative.ClearBindings(delMemStmt.Stmt);
            SqliteNative.BindInt64(delMemStmt.Stmt, 1, id);
            SqliteNative.StepDoneOrThrow(db, delMemStmt.Stmt);
            foreach (var m in members)
            {
                SqliteNative.Reset(insMemStmt.Stmt); SqliteNative.ClearBindings(insMemStmt.Stmt);
                SqliteNative.BindInt64(insMemStmt.Stmt, 1, id);
                SqliteNative.BindInt64(insMemStmt.Stmt, 2, m.FileId);
                SqliteNative.BindText(insMemStmt.Stmt, 3, m.AccountId);
                SqliteNative.StepDoneOrThrow(db, insMemStmt.Stmt);
            }
        }
    }

    private static void RecomputeAndStoreProjDedupedLocked(IntPtr db, string libKey, bool dedupe)
    {
        int dedupedCount = 0;
        if (dedupe)
        {
            int totL = 0, totM = 0;
            using (var c1 = new SqliteStmtScope(db, "SELECT COUNT(*) FROM library_image WHERE library_key = ?1;"))
            {
                SqliteNative.BindText(c1.Stmt, 1, libKey);
                if (SqliteNative.Step(c1.Stmt) == SqliteNative.Row) totL = SqliteNative.ColumnInt(c1.Stmt, 0);
            }
            using (var c2 = new SqliteStmtScope(db,
                "SELECT COUNT(*) FROM library_image_member m JOIN library_image li ON li.id = m.library_image_id WHERE li.library_key = ?1;"))
            {
                SqliteNative.BindText(c2.Stmt, 1, libKey);
                if (SqliteNative.Step(c2.Stmt) == SqliteNative.Row) totM = SqliteNative.ColumnInt(c2.Stmt, 0);
            }
            dedupedCount = Math.Max(0, totM - totL);
        }
        SetMetaTextLocked(db, "proj_deduped:" + libKey, dedupedCount.ToString(CultureInfo.InvariantCulture));
    }

    // ---------- SQLite Helpers ----------
    private static long LookupFileIdByPathLocked(IntPtr db, string path)
    {
        if (string.IsNullOrEmpty(path)) return 0;
        using var stmt = new SqliteStmtScope(db, "SELECT file_id FROM file WHERE path = ?1 LIMIT 1;");
        SqliteNative.BindText(stmt.Stmt, 1, path);
        return SqliteNative.Step(stmt.Stmt) == SqliteNative.Row ? SqliteNative.ColumnInt64(stmt.Stmt, 0) : 0;
    }

    private static void BackfillFileIdentityLocked(IntPtr db, long fileId, long stDev, long stIno, long mtime, long size)
    {
        if (fileId <= 0 || stIno == 0) return;
        using var stmt = new SqliteStmtScope(db, @"
            UPDATE file
            SET st_dev = ?1, st_ino = ?2
            WHERE file_id = ?3 AND mtime = ?4 AND size = ?5
              AND (st_ino = 0 OR (st_dev = ?1 AND st_ino = ?2));");
        SqliteNative.BindInt64(stmt.Stmt, 1, stDev);
        SqliteNative.BindInt64(stmt.Stmt, 2, stIno);
        SqliteNative.BindInt64(stmt.Stmt, 3, fileId);
        SqliteNative.BindInt64(stmt.Stmt, 4, mtime);
        SqliteNative.BindInt64(stmt.Stmt, 5, size);
        SqliteNative.StepDoneOrThrow(db, stmt.Stmt);
    }

    private static long InsertTrashItemLocked(
        IntPtr db, int recId, string displayPath, string qqMediaKey, string accountId,
        bool isGroup, long trashedAtMs, long expiresAtMs, string status, string lastError, string snapshotJson)
    {
        using var stmt = new SqliteStmtScope(db, @"
            INSERT INTO trash_item(
                rec_id, display_path, qq_media_key, account_id, is_group,
                trashed_at_ms, expires_at_ms, status, last_error, snapshot_json
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)
            RETURNING trash_id;");
        SqliteNative.BindInt(stmt.Stmt, 1, recId);
        SqliteNative.BindText(stmt.Stmt, 2, displayPath ?? "");
        SqliteNative.BindText(stmt.Stmt, 3, qqMediaKey ?? "");
        SqliteNative.BindText(stmt.Stmt, 4, accountId ?? "");
        SqliteNative.BindInt(stmt.Stmt, 5, isGroup ? 1 : 0);
        SqliteNative.BindInt64(stmt.Stmt, 6, trashedAtMs);
        SqliteNative.BindInt64(stmt.Stmt, 7, expiresAtMs);
        SqliteNative.BindText(stmt.Stmt, 8, status ?? "active");
        SqliteNative.BindText(stmt.Stmt, 9, lastError ?? "");
        SqliteNative.BindText(stmt.Stmt, 10, snapshotJson ?? "{}");
        return SqliteNative.StepRowInt64OrThrow(db, stmt.Stmt);
    }

    private static void InsertTrashFileLocked(
        IntPtr db, long trashId, long fileId, string path,
        string mountRoot, long fsidLo, long fsidHi,
        long stDev, long stIno, long mtime, long size)
    {
        using var stmt = new SqliteStmtScope(db, @"
            INSERT INTO trash_file(
                trash_id, file_id, path, mount_root, fsid_lo, fsid_hi,
                st_dev, st_ino, mtime, size, staging_path, state, is_offline, last_error
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, '', 'active', 0, '');");
        SqliteNative.BindInt64(stmt.Stmt, 1, trashId);
        SqliteNative.BindInt64(stmt.Stmt, 2, fileId);
        SqliteNative.BindText(stmt.Stmt, 3, path ?? "");
        SqliteNative.BindText(stmt.Stmt, 4, mountRoot ?? "");
        SqliteNative.BindInt64(stmt.Stmt, 5, fsidLo);
        SqliteNative.BindInt64(stmt.Stmt, 6, fsidHi);
        SqliteNative.BindInt64(stmt.Stmt, 7, stDev);
        SqliteNative.BindInt64(stmt.Stmt, 8, stIno);
        SqliteNative.BindInt64(stmt.Stmt, 9, mtime);
        SqliteNative.BindInt64(stmt.Stmt, 10, size);
        SqliteNative.StepDoneOrThrow(db, stmt.Stmt);
    }

    private static bool IsPhysicalIdentityAlreadyTrashedLocked(IntPtr db, long fileId, string path, long stDev, long stIno, long mtime, long size)
    {
        using var stmt = new SqliteStmtScope(db, @"
            SELECT 1 FROM trash_file
            WHERE state IN ('active', 'purging', 'staged')
              AND ((?1 > 0 AND file_id = ?1) OR (?1 = 0 AND path = ?2))
              AND st_dev = ?3 AND st_ino = ?4 AND mtime = ?5 AND size = ?6
            LIMIT 1;");
        SqliteNative.BindInt64(stmt.Stmt, 1, fileId);
        SqliteNative.BindText(stmt.Stmt, 2, path ?? "");
        SqliteNative.BindInt64(stmt.Stmt, 3, stDev);
        SqliteNative.BindInt64(stmt.Stmt, 4, stIno);
        SqliteNative.BindInt64(stmt.Stmt, 5, mtime);
        SqliteNative.BindInt64(stmt.Stmt, 6, size);
        return SqliteNative.Step(stmt.Stmt) == SqliteNative.Row;
    }

    // ---------- In-Memory Display Cache & Hydration ----------
    private static ImageRecord BuildDisplayRecordFromSnapshot(MacTrashItemRow item, int assignedRecId)
    {
        TrashSnapshotDto dto = null;
        try { dto = NewJson().Deserialize<TrashSnapshotDto>(item.SnapshotJson); } catch { }
        dto ??= new TrashSnapshotDto { path = item.DisplayPath, name = Path.GetFileName(item.DisplayPath) ?? "" };
        string p = !string.IsNullOrEmpty(dto.path) ? dto.path : item.DisplayPath;
        string name = !string.IsNullOrEmpty(dto.name) ? dto.name : (Path.GetFileName(p) ?? "");
        string src = string.IsNullOrEmpty(dto.source) ? "none" : dto.source;
        string mdl = dto.model ?? "";
        char anim = '\0';
        if (!string.IsNullOrEmpty(dto.anim)) anim = dto.anim[0];

        var rec = new ImageRecord
        {
            id = assignedRecId,
            _fileId = dto.file_id,
            path = p,
            name = name,
            source = string.Intern(src),
            model = mdl.Length == 0 ? "" : string.Intern(mdl),
            model_lower = mdl.Length == 0 ? "" : string.Intern(LowerShared(mdl)),
            prompt = dto.prompt ?? "",
            sender_qq = dto.sender_qq ?? "",
            sender_name = dto.sender_name ?? "",
            source_kind = dto.source_kind ?? "",
            group_id = dto.group_id,
            origin_tag = dto.origin_tag ?? "",
            mtime = dto.mtime,
            chat_time = dto.chat_time,
            display_time = dto.display_time > 0 ? dto.display_time : dto.mtime,
            size = dto.size,
            md5 = !string.IsNullOrEmpty(dto.md5) ? dto.md5 : item.QqMediaKey,
            content_md5 = dto.content_md5 ?? "",
            account = !string.IsNullOrEmpty(dto.account) ? dto.account : item.AccountId,
            extra_accounts = dto.extra_accounts != null && dto.extra_accounts.Count > 0 ? dto.extra_accounts.ToArray() : null,
            _isTomato = dto.is_tomato,
            anim = anim,
            _payloadLoaded = true
        };
        rec.prompt_lower = BuildSearchLower(rec.prompt, out rec.neg_start);
        return rec;
    }

    private static void RefreshTrashMemoryCacheLocked(IntPtr db)
    {
        if (_trashBlocked) return;
        var items = new List<MacTrashItemRow>();
        var byId = new Dictionary<long, MacTrashItemRow>();
        using (var stmt = new SqliteStmtScope(db, @"
            SELECT trash_id, rec_id, display_path, qq_media_key, account_id, is_group,
                   trashed_at_ms, expires_at_ms, status, last_error, snapshot_json
            FROM trash_item
            ORDER BY trashed_at_ms DESC, trash_id DESC;"))
        {
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                var it = new MacTrashItemRow
                {
                    TrashId = SqliteNative.ColumnInt64(stmt.Stmt, 0),
                    OrigRecId = SqliteNative.ColumnInt(stmt.Stmt, 1),
                    DisplayPath = SqliteNative.ColText(stmt.Stmt, 2),
                    QqMediaKey = SqliteNative.ColText(stmt.Stmt, 3),
                    AccountId = SqliteNative.ColText(stmt.Stmt, 4),
                    IsGroup = SqliteNative.ColumnInt(stmt.Stmt, 5) != 0,
                    TrashedAtMs = SqliteNative.ColumnInt64(stmt.Stmt, 6),
                    ExpiresAtMs = SqliteNative.ColumnInt64(stmt.Stmt, 7),
                    Status = SqliteNative.ColText(stmt.Stmt, 8),
                    LastError = SqliteNative.ColText(stmt.Stmt, 9),
                    SnapshotJson = SqliteNative.ColText(stmt.Stmt, 10)
                };
                items.Add(it);
                byId[it.TrashId] = it;
            }
        }

        using (var stmt = new SqliteStmtScope(db, @"
            SELECT trash_file_id, trash_id, file_id, path, mount_root, fsid_lo, fsid_hi,
                   st_dev, st_ino, mtime, size, staging_path, state, is_offline, last_error
            FROM trash_file
            ORDER BY trash_file_id ASC;"))
        {
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                var tf = ReadTrashFileRow(stmt.Stmt);
                if (byId.TryGetValue(tf.TrashId, out var owner))
                    owner.Files.Add(tf);
            }
        }

        lock (_macTrashLock)
        {
            var aliveTrashIds = new HashSet<long>();
            _macTrashByRecId.Clear();
            _macTrashByTrashId.Clear();
            foreach (var it in items)
            {
                aliveTrashIds.Add(it.TrashId);
                if (!_macTrashRecIdByTrashId.TryGetValue(it.TrashId, out int recId) || recId <= 0)
                {
                    recId = Interlocked.Increment(ref _nextRecordId);
                    _macTrashRecIdByTrashId[it.TrashId] = recId;
                }
                it.DisplayRec = BuildDisplayRecordFromSnapshot(it, recId);
                _macTrashByRecId[recId] = it;
                _macTrashByTrashId[it.TrashId] = it;
            }
            foreach (long staleTid in _macTrashRecIdByTrashId.Keys.Where(k => !aliveTrashIds.Contains(k)).ToList())
                _macTrashRecIdByTrashId.Remove(staleTid);

            _macTrashItems = items;
            _trashCount = items.Count;
            _trashVersion++;
        }
    }

    // ---------- Query / Lookup Bridges Called from src/ & SqliteLibrary.cs ----------
    private static bool IsTrashedMac(string path)
    {
        if (_trashBlocked || _trashCount == 0 || string.IsNullOrEmpty(path)) return false;
        lock (_macTrashLock)
        {
            foreach (var it in _macTrashItems)
                foreach (var f in it.Files)
                    if ((f.State == "active" || f.State == "purging" || f.State == "staged") &&
                        string.Equals(f.Path, path, PathComparison))
                        return true;
        }
        return false;
    }

    private static bool IsRecordTrashedMac(ImageRecord r)
    {
        if (r == null || _trashBlocked || _trashCount == 0) return false;
        if (GetTrashRecordMac(r.id) != null) return true;
        lock (_macTrashLock)
        {
            foreach (var it in _macTrashItems)
            {
                foreach (var f in it.Files)
                {
                    if (f.State != "active" && f.State != "purging" && f.State != "staged") continue;
                    bool idMatch = (r._fileId > 0 && f.FileId > 0 && f.FileId == r._fileId)
                        || (!string.IsNullOrEmpty(r.path) && string.Equals(f.Path, r.path, PathComparison));
                    if (!idMatch) continue;
                    if (f.Mtime == r.mtime && f.Size == r.size
                        && (r._stIno == 0 || f.StIno == 0 || (f.StDev == r._stDev && f.StIno == r._stIno)))
                        return true;
                }
            }
        }
        return false;
    }

    private static bool IsPhysicalIdentityTrashedMac(long fileId, string path, in PosixFileIdentity id)
    {
        if (_trashBlocked || _trashCount == 0) return false;
        lock (_macTrashLock)
        {
            foreach (var it in _macTrashItems)
            {
                foreach (var f in it.Files)
                {
                    if (f.State != "active" && f.State != "purging" && f.State != "staged") continue;
                    bool locMatch = (fileId > 0 && f.FileId > 0 && f.FileId == fileId)
                        || (!string.IsNullOrEmpty(path) && string.Equals(f.Path, path, PathComparison));
                    if (!locMatch) continue;
                    if (f.StDev == id.Dev && f.StIno == id.Ino && f.Mtime == id.MtimeTicks && f.Size == id.Size)
                        return true;
                }
            }
        }
        return false;
    }

    private static bool IsEntryTrashedMac(SimEntry e)
    {
        if (e == null || _trashBlocked || _trashCount == 0) return false;
        lock (_macTrashLock)
        {
            foreach (var it in _macTrashItems)
            {
                foreach (var f in it.Files)
                {
                    if (f.State != "active" && f.State != "purging" && f.State != "staged") continue;
                    bool idMatch = (e.FileId > 0 && f.FileId > 0 && f.FileId == e.FileId)
                        || (!string.IsNullOrEmpty(e.Path) && string.Equals(f.Path, e.Path, PathComparison));
                    if (!idMatch) continue;
                    if (f.Mtime == e.Mtime && f.Size == e.Size
                        && (e.StIno == 0 || f.StIno == 0 || (f.StDev == e.StDev && f.StIno == e.StIno)))
                        return true;
                }
            }
        }
        return false;
    }

    private static ImageRecord GetTrashRecordMac(int id)
    {
        if (_trashCount == 0 || id <= 0) return null;
        lock (_macTrashLock)
        {
            return _macTrashByRecId.TryGetValue(id, out var it) ? it.DisplayRec : null;
        }
    }

    private static Dictionary<string, object> TrashInfoOfMac(int recId)
    {
        if (_trashCount == 0 || recId <= 0) return null;
        lock (_macTrashLock)
        {
            if (!_macTrashByRecId.TryGetValue(recId, out var it)) return null;
            long left = Math.Max(0, it.ExpiresAtMs - NowUnixMs());
            int active = 0, purging = 0, staged = 0, purged = 0, mismatch = 0, offline = 0;
            foreach (var f in it.Files)
            {
                if (f.State == "active") active++;
                else if (f.State == "purging") purging++;
                else if (f.State == "staged") staged++;
                else if (f.State == "purged") purged++;
                else if (f.State == "mismatch") mismatch++;
                if (f.IsOffline) offline++;
            }
            return new Dictionary<string, object>
            {
                { "trash_id", it.TrashId },
                { "left_min", (left + 59999) / 60000 },
                { "remaining_ms", left },
                { "trashed_at", it.TrashedAtMs },
                { "expires_at", it.ExpiresAtMs },
                { "at", FromUnixMs(it.TrashedAtMs) },
                { "until", FromUnixMs(it.ExpiresAtMs) },
                { "status", it.Status },
                { "is_offline", offline > 0 },
                { "last_error", it.LastError ?? "" },
                { "file_count", it.Files.Count },
                { "active_count", active },
                { "purging_count", purging },
                { "staged_count", staged },
                { "purged_count", purged },
                { "mismatch_count", mismatch },
                { "offline_count", offline }
            };
        }
    }

    private static Dictionary<int, long> TrashTimesMac()
    {
        lock (_macTrashLock)
        {
            var d = new Dictionary<int, long>(_macTrashItems.Count);
            foreach (var it in _macTrashItems)
                if (it.DisplayRec != null) d[it.DisplayRec.id] = it.TrashedAtMs;
            return d;
        }
    }

    private static List<ImageRecord> TrashRecordsMac()
    {
        if (_trashBlocked) return new List<ImageRecord>();
        lock (_macTrashLock)
        {
            var res = new List<ImageRecord>(_macTrashItems.Count);
            foreach (var it in _macTrashItems)
                if (it.DisplayRec != null) res.Add(it.DisplayRec);
            return res;
        }
    }

    private static Dictionary<string, object> QueryTrashRecordsMac(FilterSpec spec, int page, int pageSize)
    {
        pageSize = ClampPageSize(pageSize);
        var matched = FilterRecordsFromSnapshot(TrashRecordsMac(), spec);
        int total = matched.Count;
        int pages = Math.Max(1, (total + pageSize - 1) / pageSize);
        page = Math.Max(1, Math.Min(page, pages));
        int start = Math.Max(0, (page - 1) * pageSize);
        int end = Math.Min(total, start + pageSize);

        var starSnap = GetStarKeysSnapshot();
        Dictionary<string, string> acctLabels;
        lock (_stateLock)
        {
            acctLabels = new Dictionary<string, string>(_currentAccounts.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var a in _currentAccounts)
                if (!string.IsNullOrEmpty(a.Id) && !acctLabels.ContainsKey(a.Id)) acctLabels[a.Id] = a.Label;
        }

        var items = new List<Dictionary<string, object>>(end - start);
        lock (_srcLock)
        {
            EnsureDirectoriesLoadedLocked();
            for (int i = start; i < end; i++)
            {
                var r = matched[i];
                var item = ItemJsonWithPreviewLocked(r, starSnap, acctLabels, PromptPreview(r.prompt), (r.prompt ?? "").Length, preTomato: r._isTomato);
                items.Add(item);
            }
        }
        return new Dictionary<string, object>
        {
            { "total", total }, { "files", total }, { "page", page }, { "pages", pages },
            { "page_size", pageSize }, { "run_id", RunId }, { "same_version", _sameVersion }, { "items", items }
        };
    }

    private static List<ImageRecord> ResolveTrashTargetRecordsMac(FilterSpec spec, List<int> ids)
    {
        var matched = FilterRecordsFromSnapshot(TrashRecordsMac(), spec);
        if (ids == null || ids.Count == 0) return matched;
        var want = new HashSet<int>(ids);
        var res = new List<ImageRecord>(ids.Count);
        foreach (var r in matched) if (want.Remove(r.id)) res.Add(r);
        foreach (int remId in want)
        {
            var r = GetTrashRecordMac(remId);
            if (r != null) res.Add(r);
        }
        return res;
    }

    // ---------- Soft-Delete: POST /api/delete_images ----------
    private sealed class SoftDeleteCandidate
    {
        public ImageRecord Rec;
        public bool IsGroup;
        public string QqMediaKey = "";
        public string AccountId = "";
        public readonly List<(long FileId, string Path, PosixVolumeIdentity Vol, PosixFileIdentity Id)> Members = new();
    }

    private static List<(long FileId, string Path)> CollectLogicalMembersForRecordLocked(
        IntPtr db, ImageRecord rec, string curLibKey, List<string> activeRoots, bool dedupe, out bool isQqGroup)
    {
        isQqGroup = false;
        var members = new List<(long FileId, string Path)>();
        var seenPaths = new HashSet<string>(PathComparer);

        void AddCandidate(long fid, string p)
        {
            if (string.IsNullOrEmpty(p) || IsTrashStagingPath(p)) return;
            if (!seenPaths.Add(p)) return;
            if (fid <= 0) fid = LookupFileIdByPathLocked(db, p);
            members.Add((fid, p));
        }

        // Plain local folders (even named "Ori" or "Thumb") have rootKind == "folder" and are NEVER grouped as QQ Ori/Thumb!
        string rootKind = GetQqRootKind(rec.path);
        bool isQqPath = !string.Equals(rootKind, "folder", StringComparison.Ordinal);
        string md5 = isQqPath ? (!string.IsNullOrEmpty(rec.md5) ? rec.md5 : ExtractNtqqMd5Key(rec.path)) : "";
        isQqGroup = dedupe && isQqPath && md5.Length == 32;

        AddCandidate(rec._fileId, rec.path);
        if (!isQqGroup)
            return members;

        var memberAccounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(rec.account)) memberAccounts.Add(rec.account);
        if (ParseMacQqDataPath(rec.path, out _, out string parsedAcct, out _, out _, out _) && !string.IsNullOrEmpty(parsedAcct))
            memberAccounts.Add(parsedAcct);

        // 1) Collect all confirmed QQ members belonging to this library_image row
        if (!string.IsNullOrEmpty(curLibKey) && rec.id > 0)
        {
            using var stmt = new SqliteStmtScope(db, $@"
                SELECT f.file_id, f.path, f.account_id
                FROM library_image_member m
                JOIN library_image li ON li.id = m.library_image_id
                JOIN file f ON f.file_id = m.file_id
                WHERE li.id = ?1 AND li.library_key = ?2
                  AND {ActiveTrashExcludeFileSql("f")};");
            SqliteNative.BindInt(stmt.Stmt, 1, rec.id);
            SqliteNative.BindText(stmt.Stmt, 2, curLibKey);
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                long fid = SqliteNative.ColumnInt64(stmt.Stmt, 0);
                string p = SqliteNative.ColText(stmt.Stmt, 1);
                string acct = SqliteNative.ColText(stmt.Stmt, 2);
                if (GetQqRootKind(p) == "folder") continue;
                AddCandidate(fid, p);
                if (!string.IsNullOrEmpty(acct)) memberAccounts.Add(acct);
                if (ParseMacQqDataPath(p, out _, out string pa, out _, out _, out _) && !string.IsNullOrEmpty(pa))
                    memberAccounts.Add(pa);
            }
        }

        // 2) Also discover any unindexed on-disk QQ siblings with the exact same md5 within activeRoots & represented accounts
        //    covering nt_data/Pic/YYYY-MM/{Ori,Thumb}, nt_data/File/{Ori,Thumb}, and nt_data/dataline(/.thumb)
        var scanDirs = new HashSet<string>(PathComparer);
        var activePrefixes = (activeRoots ?? new List<string>())
            .Where(r => !string.IsNullOrEmpty(r) && Path.IsPathRooted(r))
            .Select(DirectoryPrefix)
            .ToList();

        bool UnderActiveRoots(string path)
        {
            if (activePrefixes.Count == 0) return true;
            for (int i = 0; i < activePrefixes.Count; i++)
                if (path.StartsWith(activePrefixes[i], PathComparison) ||
                    string.Equals(DirectoryPrefix(path), activePrefixes[i], PathComparison))
                    return true;
            return false;
        }

        foreach (var (_, mp) in members.ToList())
        {
            if (!ParseMacQqDataPath(mp, out string cRoot, out string acct, out string dk, out string month, out _)) continue;
            if (memberAccounts.Count > 0 && !memberAccounts.Contains(acct)) continue;
            string ntData = string.IsNullOrEmpty(cRoot) ? "" : MacNtDataDirOf(cRoot, acct);
            if (string.IsNullOrEmpty(ntData)) continue;

            if (dk == "pic" && month.Length == 7)
            {
                string monthDir = Path.Combine(ntData, "Pic", month);
                foreach (string sub in new[] { "Ori", "Thumb" })
                {
                    string sd = Path.Combine(monthDir, sub);
                    if (UnderActiveRoots(sd)) scanDirs.Add(sd);
                }
            }
            string fileDir = Path.Combine(ntData, "File");
            foreach (string sub in new[] { "Ori", "Thumb" })
            {
                string sd = Path.Combine(fileDir, sub);
                if (UnderActiveRoots(sd)) scanDirs.Add(sd);
            }
            string dlDir = Path.Combine(ntData, "dataline");
            if (UnderActiveRoots(dlDir))
            {
                scanDirs.Add(dlDir);
                scanDirs.Add(Path.Combine(dlDir, ".thumb"));
            }
        }

        foreach (string sd in scanDirs)
        {
            try
            {
                if (!Directory.Exists(sd)) continue;
                foreach (string f in Directory.EnumerateFiles(sd))
                {
                    string ext = Path.GetExtension(f);
                    if (string.IsNullOrEmpty(ext) || !ImageExts.Contains(ext)) continue;
                    if (!string.Equals(ExtractNtqqMd5Key(f), md5, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!IsQqFilePathWhitelisted(f)) continue;
                    AddCandidate(0, f);
                }
            }
            catch { }
        }

        return members;
    }

    private static Dictionary<string, object> MoveToTrashMac(Dictionary<string, object> body)
    {
        string reqRunId = GetBodyStr(body, "run_id", "");
        if (_activeRequestIsLan && !string.Equals(reqRunId, RunId, StringComparison.Ordinal))
            return LanDeleteConflictError("图片列表会话（run_id）已过期或文件已变化，请刷新列表后重新确认删除。");
        string err = TrashPrecheckMac(body, out bool blocked);
        if (err != null) return blocked ? TrashBlockedError() : TrashError(err);

        var rawIds = GetBodyIntList(body, "ids").Distinct().ToList();
        if (rawIds.Count == 0) return TrashError("请先选择要删除的图片。");

        Dictionary<int, List<LanDeleteMemberSnap>> lanExpectedSnapshots = null;
        if (_activeRequestIsLan)
        {
            if (!TryValidateLanDeleteBindingsMac(reqRunId, rawIds, out lanExpectedSnapshots, out string snapErr))
                return LanDeleteConflictError(snapErr);
        }

        lock (_moveLock)
        {
            if (_trashBlocked) return TrashBlockedError();

            CaptureLibraryStateSnapshotMac(null, out string curLibKey, out _, out string curFolder, out string curKind, out var curRoots);
            bool dedupe;
            lock (_stateLock) { dedupe = _currentDedupe; }

            // Phase 1: Resolve confirmed logical members for each selected ID
            var plans = new List<(ImageRecord Rec, bool IsGroup, string Md5, string AccountId, List<(long FileId, string Path)> RawMembers)>();
            try
            {
                foreach (int id in rawIds)
                {
                    var rec = GetRecordById(id);
                    if (rec == null || rec.origin_tag == "drop" || string.IsNullOrEmpty(rec.path) || IsRecordTrashedMac(rec))
                    {
                        if (_activeRequestIsLan)
                        {
                            MarkLanDeleteConflictAndRotateMac(id);
                            return LanDeleteConflictError("选中的图片状态已变化或不在当前列表，请刷新后重新确认删除。");
                        }
                        continue;
                    }
                    EnsureRecordPayloadLoadedMac(rec);
                    List<(long FileId, string Path)> rawMembers;
                    bool isGroup;
                    lock (_cacheFileLock)
                    {
                        IntPtr db = EnsureCacheDbOpenedLocked();
                        rawMembers = CollectLogicalMembersForRecordLocked(db, rec, curLibKey, curRoots, dedupe, out isGroup);
                    }
                    if (rawMembers.Count == 0)
                    {
                        if (_activeRequestIsLan)
                        {
                            MarkLanDeleteConflictAndRotateMac(id);
                            return LanDeleteConflictError("选中的图片成员已变化，请刷新后重新确认删除。");
                        }
                        continue;
                    }
                    plans.Add((rec, isGroup, isGroup ? rec.md5 : "", rec.account ?? "", rawMembers));
                }
            }
            catch (Exception ex)
            {
                BlockTrashMac("读取待删除成员失败：" + ex.Message);
                return TrashBlockedError();
            }

            if (plans.Count == 0)
                return _activeRequestIsLan
                    ? LanDeleteConflictError("选中的图片已经不在了或已变化，请刷新后重新选择。")
                    : TrashError("选中的图片已经不在了，请重新选择。");

            // Phase 2: Outside _cacheFileLock, open parent dirfd + fstatfs + openat(O_NOFOLLOW) + fstat for each member
            var candidates = new List<SoftDeleteCandidate>(plans.Count);
            bool sawRejectedSymlink = false;
            var seenGlobalMembers = new HashSet<string>(PathComparer);
            foreach (var plan in plans)
            {
                var cand = new SoftDeleteCandidate
                {
                    Rec = plan.Rec,
                    IsGroup = plan.IsGroup,
                    QqMediaKey = plan.Md5 ?? "",
                    AccountId = plan.AccountId ?? ""
                };
                var perRecLive = _activeRequestIsLan
                    ? new List<(long FileId, string Path, PosixVolumeIdentity Vol, PosixFileIdentity Id)>(plan.RawMembers.Count)
                    : null;
                foreach (var (fid, p) in plan.RawMembers)
                {
                    if (!TryCapturePhysicalMember(p, out var vol, out var idInfo))
                    {
                        if (PosixFs.TryLStat(p, out var lst, out _) && lst.IsSymlink)
                        {
                            sawRejectedSymlink = true;
                            LogWarn("拒绝将符号链接加入临时回收站自动清理：" + p);
                        }
                        if (_activeRequestIsLan)
                        {
                            MarkLanDeleteConflictAndRotateMac(plan.Rec.id);
                            return LanDeleteConflictError("磁盘上的图片已被替换、删除或改为符号链接，已中止删除，请刷新列表。");
                        }
                        continue;
                    }
                    perRecLive?.Add((fid, p, vol, idInfo));
                    if (seenGlobalMembers.Add(p))
                        cand.Members.Add((fid, p, vol, idInfo));
                }
                if (_activeRequestIsLan)
                {
                    if (lanExpectedSnapshots == null
                        || !lanExpectedSnapshots.TryGetValue(plan.Rec.id, out var expectedSnaps)
                        || !VerifyLanDeleteCandidateMatchesSnapshotMac(plan.Rec.id, perRecLive, expectedSnaps))
                    {
                        MarkLanDeleteConflictAndRotateMac(plan.Rec.id);
                        return LanDeleteConflictError("磁盘上的图片物理身份（inode/mtime/size）与确认前不一致，已中止删除，请刷新列表。");
                    }
                }
                if (cand.Members.Count > 0)
                    candidates.Add(cand);
            }

            if (candidates.Count == 0)
            {
                if (sawRejectedSymlink)
                    return TrashError("符号链接不允许加入临时回收站自动删除。");
                return TrashError("选中的图片已经不在了，请重新选择。");
            }

            // Pre-commit revocation check (with deterministic test hook when configured) before touching SQLite
            if (!CheckLanMutationAuthorizedBeforeCommit(out string revErrBeforeTx))
                return LanRevokedError(revErrBeforeTx);

            return CommitSoftDeleteCandidatesMac(candidates, curLibKey, curFolder, curKind, curRoots);
        }
    }

    private static Dictionary<string, object> CommitSoftDeleteCandidatesMac(
        List<SoftDeleteCandidate> candidates,
        string curLibKey, string curFolder, string curKind, List<string> curRoots)
    {
            // Phase 3: Single atomic SQLite transaction committing trash_item + trash_file + cross-library hiding/re-election
            long now = NowUnixMs();
            long expiresAt = now + TrashKeepMs;
            var deletedIds = new List<int>(candidates.Count);
            var trashIds = new List<long>(candidates.Count);
            int totalFiles = 0;

            try
            {
                lock (_cacheFileLock)
                {
                    IntPtr db = EnsureCacheDbOpenedLocked();
                    SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
                    bool committed = false;
                    try
                    {
                        if (!CheckLanMutationAuthorizedBeforeCommit(out string revErrInTx, runTestHook: false))
                            return LanRevokedError(revErrInTx);
                        var affectedFileIds = new HashSet<long>();
                        var affectedMd5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var dirtyDirs = new HashSet<string>(PathComparer);

                        foreach (var cand in candidates)
                        {
                            var activeMembers = new List<(long FileId, string Path, PosixVolumeIdentity Vol, PosixFileIdentity Id)>(cand.Members.Count);
                            foreach (var m in cand.Members)
                            {
                                long fid = m.FileId > 0 ? m.FileId : LookupFileIdByPathLocked(db, m.Path);
                                if (fid > 0) BackfillFileIdentityLocked(db, fid, m.Id.Dev, m.Id.Ino, m.Id.MtimeTicks, m.Id.Size);
                                if (IsPhysicalIdentityAlreadyTrashedLocked(db, fid, m.Path, m.Id.Dev, m.Id.Ino, m.Id.MtimeTicks, m.Id.Size))
                                    continue;
                                activeMembers.Add((fid, m.Path, m.Vol, m.Id));
                            }
                            if (activeMembers.Count == 0) continue;

                            var r = cand.Rec;
                            var snapDto = new TrashSnapshotDto
                            {
                                name = r.name ?? "",
                                path = r.path ?? "",
                                source = r.source ?? "none",
                                model = r.model ?? "",
                                prompt = r.prompt ?? "",
                                sender_qq = r.sender_qq ?? "",
                                sender_name = r.sender_name ?? "",
                                source_kind = r.source_kind ?? "",
                                group_id = r.group_id,
                                origin_tag = r.origin_tag ?? "",
                                mtime = r.mtime,
                                chat_time = r.chat_time,
                                display_time = DisplayTimeOf(r),
                                size = r.size,
                                md5 = r.md5 ?? "",
                                content_md5 = r.content_md5 ?? "",
                                account = r.account ?? "",
                                extra_accounts = r.extra_accounts != null ? new List<string>(r.extra_accounts) : new List<string>(),
                                is_tomato = r._isTomato,
                                anim = r.anim != '\0' ? r.anim.ToString() : "",
                                file_id = r._fileId
                            };

                            long trashId = InsertTrashItemLocked(
                                db, r.id, r.path, cand.QqMediaKey, cand.AccountId,
                                cand.IsGroup, now, expiresAt, "active", "", NewJson().Serialize(snapDto));
                            foreach (var m in activeMembers)
                            {
                                InsertTrashFileLocked(
                                    db, trashId, m.FileId, m.Path,
                                    m.Vol.MountRoot, m.Vol.FsidLo, m.Vol.FsidHi,
                                    m.Id.Dev, m.Id.Ino, m.Id.MtimeTicks, m.Id.Size);
                                if (m.FileId > 0) affectedFileIds.Add(m.FileId);
                                string mm = ExtractNtqqMd5Key(m.Path);
                                if (!string.IsNullOrEmpty(mm)) affectedMd5s.Add(mm);
                                string dp = ComputeDirPathMac(m.Path);
                                if (!string.IsNullOrEmpty(dp)) dirtyDirs.Add(dp);
                                totalFiles++;
                            }
                            deletedIds.Add(r.id);
                            trashIds.Add(trashId);
                        }

                        if (dirtyDirs.Count > 0)
                            InvalidateDirSnapshotsLocked(db, dirtyDirs);

                        if (affectedFileIds.Count > 0 || affectedMd5s.Count > 0)
                        {
                            var affectedByLib = CollectAffectedLibrariesForFileIdsLocked(db, affectedFileIds, affectedMd5s);
                            if (affectedByLib.Count > 0)
                                ReprojectAffectedLibrariesLocked(db, affectedByLib);
                        }

                        SqliteNative.ExecOrThrow(db, "COMMIT;");
                        committed = true;
                        InvalidateMacRecordCache();
                        RefreshTrashMemoryCacheLocked(db);

                        if (!string.IsNullOrEmpty(curLibKey))
                        {
                            int.TryParse(GetMetaTextLocked(db, "proj_deduped:" + curLibKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out int deduped);
                            RefreshLibraryStatsFromSqliteLocked(db, curLibKey, curRoots, deduped, curFolder, curKind);
                        }
                    }
                    finally
                    {
                        if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
                    }
                }
            }
            catch (Exception ex)
            {
                BlockTrashMac("写入临时回收站失败：" + ex.Message);
                return TrashBlockedError();
            }

            if (deletedIds.Count == 0)
                return TrashError("选中的图片已经在回收站里了。");

            lock (_stateLock) { _dataVersion++; _watchVersion++; }
            _simGlobalDirty = _simGlobalMust = true;
            ScheduleSameView(100);
            LogInfo($"放进回收站 {deletedIds.Count} 张（{totalFiles} 个文件），{(TrashKeepMs >= 3600000 ? (TrashKeepMs / 3600000) + " 小时" : (TrashKeepMs / 1000) + " 秒")}后彻底删除");
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "ok_count", deletedIds.Count },
                { "deleted_ids", deletedIds },
                { "trash_ids", trashIds },
                { "files", totalFiles }
            };
    }

    private static Dictionary<string, object> MoveToTrashWithManifestMac(
        MacBatchManifest manifest, List<MacBatchManifestTarget> targets, Dictionary<string, object> body, out int statusCode)
    {
        statusCode = 200;
        string err = TrashPrecheckMac(body, out bool blocked);
        if (err != null) return blocked ? TrashBlockedError() : TrashError(err);

        if (targets == null || targets.Count == 0)
            return TrashError("选中的图片已经不在了，请重新选择。");

        lock (_moveLock)
        {
            if (_trashBlocked) return TrashBlockedError();

            CaptureLibraryStateSnapshotMac(null, out string curLibKey, out _, out string curFolder, out string curKind, out var curRoots);

            // Pre-flight open & verify EVERY bound physical member's full 4-tuple (st_dev, st_ino, mtime, size) + fstatfs
            // Strictly operates ONLY on selected physical members (NEVER touches a SameGroup visual twin!)
            var candidates = new List<SoftDeleteCandidate>(targets.Count);
            var seenGlobalMembers = new HashSet<string>(PathComparer);
            for (int i = 0; i < targets.Count; i++)
            {
                var t = targets[i];
                if (t.SourceRecord == null || t.SourceRecord.origin_tag == "drop" || IsRecordTrashedMac(t.SourceRecord))
                {
                    statusCode = 409;
                    return BatchConflict("target_trashed_or_missing", "目标图片已移入回收站或不存在，已取消本次批量删除。", t.Path);
                }

                var members = (t.DeleteMembers != null && t.DeleteMembers.Count > 0)
                    ? t.DeleteMembers
                    : new List<MacBatchPhysicalMember>
                    {
                        new MacBatchPhysicalMember
                        {
                            FileId = t.FileId,
                            Path = t.Path,
                            ParentDir = t.ParentDir,
                            FileName = t.FileName,
                            Vol = t.Vol,
                            Physical = t.Physical,
                            Captured = t.Captured
                        }
                    };

                var cand = new SoftDeleteCandidate
                {
                    Rec = t.SourceRecord,
                    IsGroup = t.DeleteIsGroup,
                    QqMediaKey = t.DeleteQqMediaKey ?? "",
                    AccountId = t.DeleteAccountId ?? ""
                };

                for (int m = 0; m < members.Count; m++)
                {
                    var mem = members[m];
                    if (!seenGlobalMembers.Add(mem.Path)) continue;
                    if (!mem.Captured)
                    {
                        statusCode = 409;
                        return BatchConflict("member_not_captured", "目标文件不可读取或为符号链接，已取消本次批量删除。", mem.Path);
                    }
                    if (!TryVerifySinglePhysicalMemberNow(mem.ParentDir, mem.FileName, mem.Path, in mem.Vol, in mem.Physical, out string failReason))
                    {
                        statusCode = 409;
                        return BatchConflict(failReason, "目标文件在确认后已变化，已取消本次批量删除（未做任何改动）。", mem.Path);
                    }
                    cand.Members.Add((mem.FileId, mem.Path, mem.Vol, mem.Physical));
                }

                if (cand.Members.Count > 0)
                    candidates.Add(cand);
            }

            if (candidates.Count == 0)
            {
                statusCode = 409;
                return BatchConflict("no_valid_targets", "目标图片在确认后已不存在，已取消本次批量删除。", "");
            }

            return CommitSoftDeleteCandidatesMac(candidates, curLibKey, curFolder, curKind, curRoots);
        }
    }

    // ---------- Pick Selected Trash Items ----------
    private static List<MacTrashItemRow> LoadTrashItemsByTrashIdsMac(IEnumerable<long> trashIds)
    {
        var res = new List<MacTrashItemRow>();
        if (trashIds == null) return res;
        var distinct = trashIds.Where(id => id > 0).Distinct().ToList();
        if (distinct.Count == 0) return res;

        // Reload authoritative rows directly from SQLite so purge/restore never acts on stale memory snapshots
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            foreach (long tid in distinct)
            {
                MacTrashItemRow item = null;
                using (var stmt = new SqliteStmtScope(db, @"
                    SELECT trash_id, rec_id, display_path, qq_media_key, account_id, is_group,
                           trashed_at_ms, expires_at_ms, status, last_error, snapshot_json
                    FROM trash_item WHERE trash_id = ?1 LIMIT 1;"))
                {
                    SqliteNative.BindInt64(stmt.Stmt, 1, tid);
                    if (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                    {
                        item = new MacTrashItemRow
                        {
                            TrashId = SqliteNative.ColumnInt64(stmt.Stmt, 0),
                            OrigRecId = SqliteNative.ColumnInt(stmt.Stmt, 1),
                            DisplayPath = SqliteNative.ColText(stmt.Stmt, 2),
                            QqMediaKey = SqliteNative.ColText(stmt.Stmt, 3),
                            AccountId = SqliteNative.ColText(stmt.Stmt, 4),
                            IsGroup = SqliteNative.ColumnInt(stmt.Stmt, 5) != 0,
                            TrashedAtMs = SqliteNative.ColumnInt64(stmt.Stmt, 6),
                            ExpiresAtMs = SqliteNative.ColumnInt64(stmt.Stmt, 7),
                            Status = SqliteNative.ColText(stmt.Stmt, 8),
                            LastError = SqliteNative.ColText(stmt.Stmt, 9),
                            SnapshotJson = SqliteNative.ColText(stmt.Stmt, 10)
                        };
                    }
                }
                if (item == null) continue;
                using (var fStmt = new SqliteStmtScope(db, @"
                    SELECT trash_file_id, trash_id, file_id, path, mount_root, fsid_lo, fsid_hi,
                           st_dev, st_ino, mtime, size, staging_path, state, is_offline, last_error
                    FROM trash_file WHERE trash_id = ?1 ORDER BY trash_file_id ASC;"))
                {
                    SqliteNative.BindInt64(fStmt.Stmt, 1, tid);
                    while (SqliteNative.Step(fStmt.Stmt) == SqliteNative.Row)
                        item.Files.Add(ReadTrashFileRow(fStmt.Stmt));
                }
                res.Add(item);
            }
        }
        return res;
    }

    private static List<MacTrashItemRow> PickTrashItemsMac(Dictionary<string, object> body)
    {
        bool pickAll = GetBodyBool(body, "all", false);
        var ids = GetBodyIntList(body, "ids").Distinct().ToList();
        var trashIds = new HashSet<long>();
        lock (_macTrashLock)
        {
            if (pickAll)
            {
                foreach (var it in _macTrashItems) trashIds.Add(it.TrashId);
            }
            else
            {
                foreach (int id in ids)
                {
                    if (_macTrashByRecId.TryGetValue(id, out var byRec)) trashIds.Add(byRec.TrashId);
                    else if (_macTrashByTrashId.TryGetValue(id, out var byTid)) trashIds.Add(byTid.TrashId);
                }
            }
        }
        return LoadTrashItemsByTrashIdsMac(trashIds);
    }

    // ---------- Restore: POST /api/trash/restore ----------
    private static Dictionary<string, object> RestoreTrashMac(Dictionary<string, object> body)
    {
        if (_activeRequestIsLan && !string.Equals(GetBodyStr(body, "run_id", ""), RunId, StringComparison.Ordinal))
            return LanDeleteConflictError("图片列表会话（run_id）已过期，请刷新后重试还原。");
        string err = TrashPrecheckMac(body, out bool blocked);
        if (err != null) return blocked ? TrashBlockedError() : TrashError(err);

        lock (_moveLock)
        {
            if (_trashBlocked) return TrashBlockedError();

            List<MacTrashItemRow> items;
            try { items = PickTrashItemsMac(body); }
            catch (Exception ex) { BlockTrashMac("读取待还原回收站记录失败：" + ex.Message); return TrashBlockedError(); }
            if (items.Count == 0) return TrashError("这些图已经不在回收站里了。");

            CaptureLibraryStateSnapshotMac(null, out string curLibKey, out _, out string curFolder, out string curKind, out var curRoots);

            // Inspect each trash_file on disk OUTSIDE _cacheFileLock
            var perItemReports = new List<Dictionary<string, object>>(items.Count);
            var fileIdsToRestoreRows = new List<MacTrashFileRow>();
            var trashFileIdsToDelete = new List<long>();
            var absentFileRowsToCasDelete = new List<MacTrashFileRow>();
            var trashIdsToDeleteItem = new List<long>();
            var trashIdsPartialKept = new List<(long TrashId, string Msg)>();

            var allMissingFiles = new List<string>();
            var allAlreadyPurged = new List<string>();
            var allAlreadyStaged = new List<string>();
            var allOfflineRestored = new List<string>();
            var unindexedDiskPathsToFlush = new List<string>();
            int restoredItemCount = 0, goneItemCount = 0, restoredFilesTotal = 0;
            bool anyPartialRestored = false;

            foreach (var it in items)
            {
                var itemRestored = new List<string>();
                var itemOfflineRestored = new List<string>();
                var itemMissing = new List<string>();
                var itemAlreadyPurged = new List<string>();
                var itemAlreadyStaged = new List<string>();
                var itemInProgress = new List<string>();
                var itemMismatch = new List<string>();
                int keptFilesInItem = 0;

                foreach (var tf in it.Files)
                {
                    if (tf.State == "purged")
                    {
                        itemAlreadyPurged.Add(tf.Path);
                        allAlreadyPurged.Add(tf.Path);
                        absentFileRowsToCasDelete.Add(tf);
                        trashFileIdsToDelete.Add(tf.TrashFileId);
                        continue;
                    }
                    if (tf.State == "staged")
                    {
                        itemAlreadyStaged.Add(tf.Path);
                        allAlreadyStaged.Add(tf.Path);
                        keptFilesInItem++;
                        continue;
                    }
                    if (tf.State == "purging")
                    {
                        itemInProgress.Add(tf.Path);
                        keptFilesInItem++;
                        continue;
                    }
                    if (tf.State == "mismatch")
                    {
                        itemMismatch.Add(tf.Path);
                        trashFileIdsToDelete.Add(tf.TrashFileId);
                        continue;
                    }

                    // tf.State == "active": check volume & file presence on verified volume
                    string parentDir = Path.GetDirectoryName(tf.Path);
                    string fileName = Path.GetFileName(tf.Path);
                    var volRes = OpenAndVerifyVolumeForDir(parentDir, tf.MountRoot, tf.FsidLo, tf.FsidHi, out var dirFd, out _);
                    if (volRes == VolumeCheckResult.Offline)
                    {
                        // Surviving active sibling on an offline volume MUST still transition back to visible!
                        itemRestored.Add(tf.Path);
                        itemOfflineRestored.Add(tf.Path);
                        allOfflineRestored.Add(tf.Path);
                        fileIdsToRestoreRows.Add(tf);
                        trashFileIdsToDelete.Add(tf.TrashFileId);
                        continue;
                    }
                    if (volRes == VolumeCheckResult.OnlineDirAbsent)
                    {
                        itemMissing.Add(tf.Path);
                        allMissingFiles.Add(tf.Path);
                        absentFileRowsToCasDelete.Add(tf);
                        trashFileIdsToDelete.Add(tf.TrashFileId);
                        continue;
                    }
                    if (volRes == VolumeCheckResult.Online && dirFd != null)
                    {
                        using (dirFd)
                        {
                            if (!PosixFs.TryOpenAtNoFollow(dirFd, fileName, out var ffd, out int oErr))
                            {
                                if (oErr == PosixFs.ENOENT)
                                {
                                    itemMissing.Add(tf.Path);
                                    allMissingFiles.Add(tf.Path);
                                    absentFileRowsToCasDelete.Add(tf);
                                    trashFileIdsToDelete.Add(tf.TrashFileId);
                                    continue;
                                }
                            }
                            else
                            {
                                ffd.Dispose();
                            }
                        }
                    }

                    // Present (or non-ENOENT accessible active sibling) -> restore back to visible
                    itemRestored.Add(tf.Path);
                    fileIdsToRestoreRows.Add(tf);
                    trashFileIdsToDelete.Add(tf.TrashFileId);
                    if (tf.FileId == 0) unindexedDiskPathsToFlush.Add(tf.Path);
                }

                restoredFilesTotal += itemRestored.Count;
                bool hadUnrestorable = itemMissing.Count > 0 || itemAlreadyPurged.Count > 0 || itemAlreadyStaged.Count > 0 || itemInProgress.Count > 0;
                string itemStatus;
                if (itemRestored.Count > 0 && hadUnrestorable)
                {
                    itemStatus = "partial_restored";
                    anyPartialRestored = true;
                    restoredItemCount++;
                }
                else if (itemRestored.Count > 0)
                {
                    itemStatus = "restored";
                    restoredItemCount++;
                }
                else
                {
                    itemStatus = "gone";
                    goneItemCount++;
                    if (hadUnrestorable && (itemAlreadyPurged.Count > 0 || itemAlreadyStaged.Count > 0))
                        anyPartialRestored = true;
                }

                if (keptFilesInItem == 0)
                    trashIdsToDeleteItem.Add(it.TrashId);
                else
                    trashIdsPartialKept.Add((it.TrashId, "部分副本已在彻底删除阶段，仅还原了剩余有效副本"));

                perItemReports.Add(new Dictionary<string, object>
                {
                    { "trash_id", it.TrashId },
                    { "display_path", it.DisplayPath },
                    { "status", itemStatus },
                    { "restored_files", itemRestored },
                    { "offline_restored_files", itemOfflineRestored },
                    { "missing_files", itemMissing },
                    { "already_purged_files", itemAlreadyPurged },
                    { "already_staged_files", itemAlreadyStaged },
                    { "in_progress_files", itemInProgress },
                    { "mismatch_files", itemMismatch }
                });
            }

            if (!CheckLanMutationAuthorizedBeforeCommit(out string revErrBeforeRestore))
                return LanRevokedError(revErrBeforeRestore);

            // Commit restore atomically in SQLite and reproject ALL affected Libraries
            try
            {
                lock (_cacheFileLock)
                {
                    IntPtr db = EnsureCacheDbOpenedLocked();
                    SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
                    bool committed = false;
                    try
                    {
                        if (!CheckLanMutationAuthorizedBeforeCommit(out string revErrInRestore, runTestHook: false))
                            return LanRevokedError(revErrInRestore);
                        using (var delTf = new SqliteStmtScope(db, "DELETE FROM trash_file WHERE trash_file_id = ?1;"))
                        {
                            foreach (long tfid in trashFileIdsToDelete)
                            {
                                SqliteNative.Reset(delTf.Stmt); SqliteNative.ClearBindings(delTf.Stmt);
                                SqliteNative.BindInt64(delTf.Stmt, 1, tfid);
                                SqliteNative.StepDoneOrThrow(db, delTf.Stmt);
                            }
                        }
                        using (var delTi = new SqliteStmtScope(db, "DELETE FROM trash_item WHERE trash_id = ?1;"))
                        {
                            foreach (long tid in trashIdsToDeleteItem)
                            {
                                SqliteNative.Reset(delTi.Stmt); SqliteNative.ClearBindings(delTi.Stmt);
                                SqliteNative.BindInt64(delTi.Stmt, 1, tid);
                                SqliteNative.StepDoneOrThrow(db, delTi.Stmt);
                            }
                        }
                        using (var updTi = new SqliteStmtScope(db,
                            "UPDATE trash_item SET status = 'partial_restored', last_error = ?1 WHERE trash_id = ?2;"))
                        {
                            foreach (var (tid, msg) in trashIdsPartialKept)
                            {
                                SqliteNative.Reset(updTi.Stmt); SqliteNative.ClearBindings(updTi.Stmt);
                                SqliteNative.BindText(updTi.Stmt, 1, msg);
                                SqliteNative.BindInt64(updTi.Stmt, 2, tid);
                                SqliteNative.StepDoneOrThrow(db, updTi.Stmt);
                            }
                        }

                        // CAS-clean absent/already-purged files on verified volume so ghosts aren't restored
                        foreach (var absent in absentFileRowsToCasDelete)
                        {
                            if (absent.FileId > 0)
                            {
                                using var df = new SqliteStmtScope(db,
                                    "DELETE FROM file WHERE file_id = ?1 AND st_dev = ?2 AND st_ino = ?3 AND mtime = ?4 AND size = ?5;");
                                SqliteNative.BindInt64(df.Stmt, 1, absent.FileId);
                                SqliteNative.BindInt64(df.Stmt, 2, absent.StDev);
                                SqliteNative.BindInt64(df.Stmt, 3, absent.StIno);
                                SqliteNative.BindInt64(df.Stmt, 4, absent.Mtime);
                                SqliteNative.BindInt64(df.Stmt, 5, absent.Size);
                                SqliteNative.StepDoneOrThrow(db, df.Stmt);
                            }
                            else
                            {
                                using var df = new SqliteStmtScope(db,
                                    "DELETE FROM file WHERE path = ?1 AND st_dev = ?2 AND st_ino = ?3 AND mtime = ?4 AND size = ?5;");
                                SqliteNative.BindText(df.Stmt, 1, absent.Path);
                                SqliteNative.BindInt64(df.Stmt, 2, absent.StDev);
                                SqliteNative.BindInt64(df.Stmt, 3, absent.StIno);
                                SqliteNative.BindInt64(df.Stmt, 4, absent.Mtime);
                                SqliteNative.BindInt64(df.Stmt, 5, absent.Size);
                                SqliteNative.StepDoneOrThrow(db, df.Stmt);
                            }
                        }

                        // Reproject ALL projected Libraries whose roots cover any restored file!
                        var rootsByLib = LoadAllProjectedLibraryRootsLocked(db);
                        var affectedByLib = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                        var dirtyDirs = new HashSet<string>(PathComparer);

                        foreach (var rf in fileIdsToRestoreRows)
                        {
                            long fid = rf.FileId > 0 ? rf.FileId : LookupFileIdByPathLocked(db, rf.Path);
                            string md5 = ExtractNtqqMd5Key(rf.Path);
                            string dp = ComputeDirPathMac(rf.Path);
                            if (!string.IsNullOrEmpty(dp)) dirtyDirs.Add(dp);

                            foreach (var kv in rootsByLib)
                            {
                                string libKey = kv.Key;
                                var libRoots = kv.Value;
                                ParseLibraryKeyFlagsMac(libKey, out bool recursive, out bool dedupe);
                                bool covered = false;
                                for (int i = 0; i < libRoots.Count; i++)
                                {
                                    string pref = DirectoryPrefix(libRoots[i]);
                                    if (rf.Path.StartsWith(pref, PathComparison) && (recursive || IsDirectChild(rf.Path, pref)))
                                    {
                                        covered = true;
                                        break;
                                    }
                                }
                                if (!covered) continue;
                                if (!affectedByLib.TryGetValue(libKey, out var lkSet))
                                    affectedByLib[libKey] = lkSet = new HashSet<string>(StringComparer.Ordinal);
                                if (dedupe && !string.IsNullOrEmpty(md5))
                                    lkSet.Add("m:" + md5.ToLowerInvariant());
                                else if (fid > 0)
                                    lkSet.Add("f:" + fid.ToString(CultureInfo.InvariantCulture));
                            }
                        }

                        if (dirtyDirs.Count > 0) InvalidateDirSnapshotsLocked(db, dirtyDirs);
                        if (affectedByLib.Count > 0) ReprojectAffectedLibrariesLocked(db, affectedByLib);

                        SqliteNative.ExecOrThrow(db, "COMMIT;");
                        committed = true;
                        InvalidateMacRecordCache();
                        RefreshTrashMemoryCacheLocked(db);

                        if (!string.IsNullOrEmpty(curLibKey))
                        {
                            int.TryParse(GetMetaTextLocked(db, "proj_deduped:" + curLibKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out int deduped);
                            RefreshLibraryStatsFromSqliteLocked(db, curLibKey, curRoots, deduped, curFolder, curKind);
                        }
                    }
                    finally
                    {
                        if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
                    }
                }
            }
            catch (Exception ex)
            {
                BlockTrashMac("还原回收站记录失败：" + ex.Message);
                return TrashBlockedError();
            }

            if (unindexedDiskPathsToFlush.Count > 0)
            {
                try { FlushPendingImagesNow(forceReadyPaths: unindexedDiskPathsToFlush); }
                catch (Exception ex) { LogWarn("还原未索引副本后刷新列表失败：" + ex.Message); }
            }

            lock (_stateLock) { _dataVersion++; _watchVersion++; }
            _simGlobalDirty = _simGlobalMust = true;
            ScheduleSameView(100);
            LogInfo($"从回收站还原 {restoredItemCount} 张（{restoredFilesTotal} 个文件）" + (goneItemCount > 0 ? $"，另有 {goneItemCount} 张文件已不在" : ""));
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "restored", restoredItemCount },
                { "gone", goneItemCount },
                { "restored_files", restoredFilesTotal },
                { "partial_restored", anyPartialRestored },
                { "missing_files", allMissingFiles },
                { "already_purged_files", allAlreadyPurged },
                { "already_staged_files", allAlreadyStaged },
                { "offline_restored_files", allOfflineRestored },
                { "details", perItemReports }
            };
        }
    }

    // ---------- Manual Purge & Dismiss Mismatch: POST /api/trash/purge ----------
    private static Dictionary<string, object> PurgeTrashNowMac(Dictionary<string, object> body)
    {
        if (_activeRequestIsLan && !string.Equals(GetBodyStr(body, "run_id", ""), RunId, StringComparison.Ordinal))
            return LanDeleteConflictError("图片列表会话（run_id）已过期，请刷新后重试彻底删除。");
        string err = TrashPrecheckMac(body, out bool blocked);
        if (err != null) return blocked ? TrashBlockedError() : TrashError(err);

        bool dismissMismatch = GetBodyBool(body, "dismiss_mismatch", false);
        lock (_moveLock)
        {
            if (_trashBlocked) return TrashBlockedError();

            List<MacTrashItemRow> items;
            try { items = PickTrashItemsMac(body); }
            catch (Exception ex) { BlockTrashMac("读取待彻底删除记录失败：" + ex.Message); return TrashBlockedError(); }
            if (items.Count == 0) return TrashError("这些图已经不在回收站里了。");

            if (!CheckLanMutationAuthorizedBeforeCommit(out string revErrPurge))
                return LanRevokedError(revErrPurge);

            try
            {
                PurgeItemsMac(items, dismissMismatch, "手动彻底删除",
                    out int ok, out int kept, out int changed, out int files, out int offline, out int dismissed, out string midRevErr);
                if (!string.IsNullOrEmpty(midRevErr))
                    return LanRevokedError(midRevErr);
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "ok_count", ok },
                    { "kept", kept },
                    { "changed", changed },
                    { "files", files },
                    { "offline", offline },
                    { "mismatch", changed },
                    { "dismissed", dismissed }
                };
            }
            catch (Exception ex)
            {
                BlockTrashMac("执行彻底删除失败：" + ex.Message);
                return TrashBlockedError();
            }
        }
    }

    private static void PurgeItemsMac(
        List<MacTrashItemRow> items, bool dismissMismatch, string why,
        out int ok, out int kept, out int changed, out int files, out int offline, out int dismissed)
        => PurgeItemsMac(items, dismissMismatch, why, out ok, out kept, out changed, out files, out offline, out dismissed, out _);

    private static void PurgeItemsMac(
        List<MacTrashItemRow> items, bool dismissMismatch, string why,
        out int ok, out int kept, out int changed, out int files, out int offline, out int dismissed, out string revokedError)
    {
        ok = 0; kept = 0; changed = 0; files = 0; offline = 0; dismissed = 0;
        revokedError = null;
        var names = new List<string>();

        foreach (var it in items)
        {
            if (_trashBlocked) break;
            if (_activeRequestIsLan && !CheckLanMutationAuthorizedBeforeCommit(out revokedError, runTestHook: false))
                break;

            // Optional user-initiated dismiss of terminal mismatch records (NEVER touches disk!)
            if (dismissMismatch && it.Files.All(f => f.State == "mismatch" || f.State == "purged"))
            {
                lock (_cacheFileLock)
                {
                    IntPtr db = EnsureCacheDbOpenedLocked();
                    SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
                    bool committed = false;
                    try
                    {
                        using var del = new SqliteStmtScope(db, "DELETE FROM trash_item WHERE trash_id = ?1;");
                        SqliteNative.BindInt64(del.Stmt, 1, it.TrashId);
                        SqliteNative.StepDoneOrThrow(db, del.Stmt);
                        SqliteNative.ExecOrThrow(db, "COMMIT;");
                        committed = true;
                        RefreshTrashMemoryCacheLocked(db);
                    }
                    finally
                    {
                        if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
                    }
                }
                dismissed++;
                continue;
            }

            bool itemOffline = false, itemMismatch = false, itemRetryable = false;
            foreach (var tf in it.Files)
            {
                if (_trashBlocked) break;
                if (tf.State == "purged") continue;
                if (tf.State == "mismatch") { itemMismatch = true; continue; }

                var outcome = ExecuteSingleFilePurgeMac(tf, out bool unlinked);
                if (unlinked) files++;
                if (outcome == FilePurgeOutcome.Offline) itemOffline = true;
                else if (outcome == FilePurgeOutcome.Mismatch) itemMismatch = true;
                else if (outcome == FilePurgeOutcome.RetryableError) itemRetryable = true;
            }

            if (itemOffline) { offline++; kept++; }
            else if (itemRetryable) { kept++; }
            else if (itemMismatch) { changed++; }
            else
            {
                ok++;
                if (names.Count < 30) names.Add(Path.GetFileName(it.DisplayPath));
            }
        }

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            RefreshTrashMemoryCacheLocked(db);
        }

        LogInfo("回收站：" + why + " " + ok + " 张（" + files + " 个文件）"
            + (kept > 0 ? "，暂时保留 " + kept + " 张" : "")
            + (offline > 0 ? "（离线 " + offline + " 张）" : "")
            + (changed > 0 ? "，校验不匹配未删 " + changed + " 张" : "")
            + (dismissed > 0 ? "，已忽略失效记录 " + dismissed + " 张" : "")
            + (names.Count > 0 ? "：" + string.Join("、", names.ToArray()) + (ok > names.Count ? " 等" : "") : ""));
    }

    // ---------- Background Expiry Loop (--trash-seconds=N or 24h) ----------
    private static void TrashPurgeLoopMac()
    {
        int waitMs = _trashSecondsOverride > 0 ? 1000 : 60000;
        DateTime retryAfter = DateTime.MinValue;
        while (_running)
        {
            int slept = 0;
            while (slept < waitMs && _running)
            {
                int step = Math.Min(250, waitMs - slept);
                Thread.Sleep(step);
                slept += step;
            }
            if (!_running || _trashBlocked) return;
            try
            {
                bool scanning;
                lock (_stateLock) { scanning = _scanning; }
                if (scanning || DateTime.UtcNow < retryAfter) continue;

                long now = NowUnixMs();
                var dueTrashIds = new List<long>();
                lock (_cacheFileLock)
                {
                    if (_trashBlocked) return;
                    IntPtr db = EnsureCacheDbOpenedLocked();
                    using var stmt = new SqliteStmtScope(db, @"
                        SELECT ti.trash_id
                        FROM trash_item ti
                        WHERE ti.expires_at_ms <= ?1
                          AND EXISTS (
                              SELECT 1 FROM trash_file tf
                              WHERE tf.trash_id = ti.trash_id
                                AND tf.state IN ('active', 'purging', 'staged')
                          )
                        ORDER BY ti.expires_at_ms ASC;");
                    SqliteNative.BindInt64(stmt.Stmt, 1, now);
                    while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                        dueTrashIds.Add(SqliteNative.ColumnInt64(stmt.Stmt, 0));
                }
                if (dueTrashIds.Count == 0) continue;

                lock (_moveLock)
                {
                    if (_trashBlocked || !_running) return;
                    var dueItems = LoadTrashItemsByTrashIdsMac(dueTrashIds);
                    if (dueItems.Count == 0) continue;
                    PurgeItemsMac(dueItems, dismissMismatch: false, "放满保留期，自动彻底删除",
                        out _, out int kept, out _, out _, out _, out _);
                    if (kept > 0)
                        retryAfter = _trashSecondsOverride > 0 ? DateTime.UtcNow.AddSeconds(2) : DateTime.UtcNow.AddMinutes(30);
                }
            }
            catch (Exception ex)
            {
                LogWarn("后台清理临时回收站异常：" + ex.Message);
                retryAfter = _trashSecondsOverride > 0 ? DateTime.UtcNow.AddSeconds(5) : DateTime.UtcNow.AddMinutes(30);
            }
        }
    }
}
