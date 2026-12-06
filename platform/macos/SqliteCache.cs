using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private static class SqliteNative
    {
        private const string LibSqlite = "/usr/lib/libsqlite3.dylib";
        internal const int Ok = 0;
        internal const int Row = 100;
        internal const int Done = 101;
        internal const int OpenReadWriteCreateFullMutex = 0x00000002 | 0x00000004 | 0x00010000;
        internal const int CheckpointTruncate = 3;
        internal static readonly IntPtr Transient = new(-1);
        private static readonly byte[] EmptyUtf8 = [0];

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_open_v2")]
        internal static extern int OpenV2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out IntPtr db, int flags, IntPtr vfs);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_close_v2")]
        internal static extern int CloseV2(IntPtr db);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_busy_timeout")]
        internal static extern int BusyTimeout(IntPtr db, int ms);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_exec")]
        internal static extern int Exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr arg, out IntPtr errMsg);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_free")]
        internal static extern void Free(IntPtr ptr);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_errmsg")]
        internal static extern IntPtr ErrmsgPtr(IntPtr db);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_prepare_v2")]
        internal static extern int PrepareV2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int nBytes, out IntPtr stmt, out IntPtr tail);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_finalize")]
        internal static extern int Finalize(IntPtr stmt);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_reset")]
        internal static extern int Reset(IntPtr stmt);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_clear_bindings")]
        internal static extern int ClearBindings(IntPtr stmt);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_step")]
        internal static extern int Step(IntPtr stmt);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_bind_text")]
        private static extern int BindTextBytes(IntPtr stmt, int index, byte[] val, int nBytes, IntPtr destructor);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_bind_int64")]
        internal static extern int BindInt64(IntPtr stmt, int index, long val);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_bind_int")]
        internal static extern int BindInt(IntPtr stmt, int index, int val);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_column_text")]
        private static extern IntPtr ColumnTextPtr(IntPtr stmt, int col);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_column_bytes")]
        private static extern int ColumnBytes(IntPtr stmt, int col);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_column_int64")]
        internal static extern long ColumnInt64(IntPtr stmt, int col);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_column_int")]
        internal static extern int ColumnInt(IntPtr stmt, int col);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_changes")]
        internal static extern int Changes(IntPtr db);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_wal_checkpoint_v2")]
        internal static extern int WalCheckpointV2(IntPtr db, IntPtr dbName, int mode, out int logSize, out int framesCheckpointed);

        internal static string ErrMsg(IntPtr db)
        {
            if (db == IntPtr.Zero) return "unknown sqlite error";
            IntPtr p = ErrmsgPtr(db);
            return p == IntPtr.Zero ? "unknown sqlite error" : (Marshal.PtrToStringUTF8(p) ?? "unknown sqlite error");
        }

        internal static void ExecOrThrow(IntPtr db, string sql)
        {
            int rc = Exec(db, sql, IntPtr.Zero, IntPtr.Zero, out IntPtr errPtr);
            if (rc != Ok)
            {
                string msg = errPtr != IntPtr.Zero ? (Marshal.PtrToStringUTF8(errPtr) ?? ErrMsg(db)) : ErrMsg(db);
                if (errPtr != IntPtr.Zero) Free(errPtr);
                throw new IOException($"SQLite error ({rc}): {msg}");
            }
            if (errPtr != IntPtr.Zero) Free(errPtr);
        }

        internal static IntPtr PrepareOrThrow(IntPtr db, string sql)
        {
            int rc = PrepareV2(db, sql, -1, out IntPtr stmt, out _);
            if (rc != Ok) throw new IOException($"SQLite prepare failed ({rc}): {ErrMsg(db)}");
            return stmt;
        }

        internal static void BindText(IntPtr stmt, int index, string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                int rcEmpty = BindTextBytes(stmt, index, EmptyUtf8, 0, Transient);
                if (rcEmpty != Ok) throw new IOException($"SQLite bind empty text failed ({rcEmpty})");
                return;
            }
            int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
            byte[] buf = ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                int len = Encoding.UTF8.GetBytes(value, 0, value.Length, buf, 0);
                int rc = BindTextBytes(stmt, index, buf, len, Transient);
                if (rc != Ok) throw new IOException($"SQLite bind text failed ({rc})");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        internal static string ColText(IntPtr stmt, int col)
        {
            IntPtr ptr = ColumnTextPtr(stmt, col);
            int len = ColumnBytes(stmt, col);
            if (ptr == IntPtr.Zero || len <= 0) return "";
            return Marshal.PtrToStringUTF8(ptr, len) ?? "";
        }

        internal static void StepDoneOrThrow(IntPtr db, IntPtr stmt)
        {
            int rc = Step(stmt);
            if (rc != Done && rc != Ok)
                throw new IOException($"SQLite step failed ({rc}): {ErrMsg(db)}");
        }
    }

    private static string CacheDbPath => Path.Combine(DataDir, "tiefsee_filter_cache.sqlite");
    private static string CacheJsonlMigratedMarkerPath => CachePath + ".migrated";
    private const int JsonlMigrationMarkerVersion = 1;
    private static IntPtr _cacheDb;
    private static bool _cacheDbInitialized;

    private static void PrefixBounds(string folder, out string prefix, out string upper)
    {
        string norm = NormDir(folder);
        prefix = DirectoryPrefix(norm);
        upper = string.Concat(prefix.AsSpan(0, prefix.Length - 1), "0");
    }

    private static bool IsDirectChild(string path, string prefix)
    {
        return path.Length > prefix.Length && path.IndexOf(Path.DirectorySeparatorChar, prefix.Length) < 0;
    }

    private static IntPtr EnsureCacheDbOpenedLocked()
    {
        if (_cacheDb != IntPtr.Zero && _cacheDbInitialized) return _cacheDb;
        if (_cacheDb == IntPtr.Zero)
        {
            Directory.CreateDirectory(DataDir);
            int rc = SqliteNative.OpenV2(CacheDbPath, out IntPtr db, SqliteNative.OpenReadWriteCreateFullMutex, IntPtr.Zero);
            if (rc != SqliteNative.Ok || db == IntPtr.Zero)
            {
                string msg = db != IntPtr.Zero ? SqliteNative.ErrMsg(db) : $"rc={rc}";
                if (db != IntPtr.Zero) SqliteNative.CloseV2(db);
                throw new IOException("打开 SQLite 缓存失败：" + msg);
            }
            _cacheDb = db;
        }
        try
        {
            SqliteNative.BusyTimeout(_cacheDb, 5000);
            SqliteNative.ExecOrThrow(_cacheDb, @"
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA cache_size = -4000;
                PRAGMA temp_store = DEFAULT;
                PRAGMA mmap_size = 0;
                CREATE TABLE IF NOT EXISTS cache_meta (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS cache_entries (
                    path TEXT PRIMARY KEY,
                    mtime INTEGER NOT NULL,
                    size INTEGER NOT NULL,
                    cache_ver INTEGER NOT NULL,
                    model_ver INTEGER NOT NULL,
                    source TEXT NOT NULL,
                    model TEXT NOT NULL,
                    prompt TEXT NOT NULL,
                    sender_qq TEXT NOT NULL,
                    md5 TEXT NOT NULL
                ) WITHOUT ROWID;
            ");
            EnsureMd5ColumnLocked(_cacheDb);
            SqliteNative.ExecOrThrow(_cacheDb, @"
                CREATE INDEX IF NOT EXISTS idx_cache_ai_path ON cache_entries(path) WHERE source != 'none';
                CREATE INDEX IF NOT EXISTS idx_cache_md5 ON cache_entries(md5) WHERE md5 != '';
            ");
            _cacheDbInitialized = true;
            MaybeMigrateJsonlToSqliteLocked(_cacheDb);
            return _cacheDb;
        }
        catch
        {
            CloseCacheDbLocked();
            throw;
        }
    }

    private static void EnsureMd5ColumnLocked(IntPtr db)
    {
        bool hasMd5 = false;
        IntPtr stmt = SqliteNative.PrepareOrThrow(db, "PRAGMA table_info(cache_entries);");
        try
        {
            while (SqliteNative.Step(stmt) == SqliteNative.Row)
            {
                if (string.Equals(SqliteNative.ColText(stmt, 1), "md5", StringComparison.OrdinalIgnoreCase))
                {
                    hasMd5 = true;
                    break;
                }
            }
        }
        finally { SqliteNative.Finalize(stmt); }
        if (!hasMd5)
            SqliteNative.ExecOrThrow(db, "ALTER TABLE cache_entries ADD COLUMN md5 TEXT NOT NULL DEFAULT '';");
    }

    private static bool HasMetaFlagLocked(IntPtr db, string key)
    {
        IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT value FROM cache_meta WHERE key = ?1 LIMIT 1;");
        try
        {
            SqliteNative.BindText(stmt, 1, key);
            return SqliteNative.Step(stmt) == SqliteNative.Row && SqliteNative.ColText(stmt, 0) == "1";
        }
        finally { SqliteNative.Finalize(stmt); }
    }

    private static bool HasAnyCacheEntryLocked(IntPtr db)
    {
        IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT 1 FROM cache_entries LIMIT 1;");
        try { return SqliteNative.Step(stmt) == SqliteNative.Row; }
        finally { SqliteNative.Finalize(stmt); }
    }

    private static void MarkJsonlMigratedInDbLocked(IntPtr db)
    {
        IntPtr metaStmt = SqliteNative.PrepareOrThrow(db, "INSERT OR REPLACE INTO cache_meta(key, value) VALUES ('jsonl_migrated', '1');");
        try { SqliteNative.StepDoneOrThrow(db, metaStmt); }
        finally { SqliteNative.Finalize(metaStmt); }
    }

    private static bool TryReadJsonlMigrationMarker(out long size, out long mtimeUtcTicks, out int version)
    {
        size = -1;
        mtimeUtcTicks = 0;
        version = 0;
        try
        {
            if (!File.Exists(CacheJsonlMigratedMarkerPath)) return false;
            string text = File.ReadAllText(CacheJsonlMigratedMarkerPath, Encoding.UTF8);
            var obj = NewJson().DeserializeObject(text) as IDictionary<string, object>;
            if (obj == null) return false;
            if (!obj.TryGetValue("version", out object verObj) || verObj == null) return false;
            if (!obj.TryGetValue("size", out object sizeObj) || sizeObj == null) return false;
            if (!obj.TryGetValue("mtime_utc_ticks", out object ticksObj) || ticksObj == null) return false;
            version = Convert.ToInt32(verObj, System.Globalization.CultureInfo.InvariantCulture);
            size = Convert.ToInt64(sizeObj, System.Globalization.CultureInfo.InvariantCulture);
            mtimeUtcTicks = Convert.ToInt64(ticksObj, System.Globalization.CultureInfo.InvariantCulture);
            return version >= JsonlMigrationMarkerVersion && size >= 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsJsonlAlreadyMigrated(string candidatePath)
    {
        if (string.IsNullOrEmpty(candidatePath) || !File.Exists(candidatePath)) return false;
        if (!TryReadJsonlMigrationMarker(out long markerSize, out long markerTicks, out _)) return false;
        try
        {
            var fi = new FileInfo(candidatePath);
            return fi.Length == markerSize && fi.LastWriteTimeUtc.Ticks == markerTicks;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteJsonlMigrationMarker(string sourcePath, long size, long mtimeUtcTicks, int migratedRows)
    {
        try
        {
            var payload = new Dictionary<string, object>
            {
                { "version", JsonlMigrationMarkerVersion },
                { "source_path", sourcePath },
                { "size", size },
                { "mtime_utc_ticks", mtimeUtcTicks },
                { "migrated_rows", migratedRows },
                { "migrated_at_utc", DateTime.UtcNow.ToString("O") }
            };
            WriteTextAtomic(CacheJsonlMigratedMarkerPath, NewJson().Serialize(payload), false);
        }
        catch (Exception ex)
        {
            LogWarn("写入 JSONL 迁移标记失败：" + ex.Message);
        }
    }

    private static void MaybeMigrateJsonlToSqliteLocked(IntPtr db)
    {
        if (HasMetaFlagLocked(db, "jsonl_migrated")) return;
        if (HasAnyCacheEntryLocked(db))
        {
            // External or pre-populated SQLite DB already has rows: don't overwrite with JSONL.
            return;
        }
        string loadPath = CachePath;
        if (!File.Exists(loadPath) && File.Exists(CachePath + ".tmp"))
        {
            if (IsJsonlAlreadyMigrated(CachePath + ".tmp"))
            {
                MarkJsonlMigratedInDbLocked(db);
                LogInfo("检测到旧 JSONL 临时缓存已完成过迁移，跳过重复迁移以防旧条目复活");
                return;
            }
            try
            {
                File.Move(CachePath + ".tmp", CachePath);
                LogWarn("缓存文件缺失，已用上次压缩留下的临时文件恢复");
            }
            catch (Exception ex)
            {
                LogError("用临时文件恢复缓存失败", ex);
                loadPath = CachePath + ".tmp";
            }
        }
        if (!File.Exists(loadPath)) return;
        if (IsJsonlAlreadyMigrated(loadPath))
        {
            MarkJsonlMigratedInDbLocked(db);
            LogInfo("检测到已退役的 JSONL 缓存已完成过迁移，跳过重复迁移以防旧条目复活");
            return;
        }

        long sourceSize = 0;
        long sourceTicks = 0;
        bool hasSourceStat = false;
        try
        {
            var fi = new FileInfo(loadPath);
            if (fi.Exists)
            {
                sourceSize = fi.Length;
                sourceTicks = fi.LastWriteTimeUtc.Ticks;
                hasSourceStat = true;
            }
        }
        catch { }

        var sw = Stopwatch.StartNew();
        int migrated = 0, bad = 0, fallback = 0;
        long lines = 0;
        System.Web.Script.Serialization.JavaScriptSerializer jss = null;
        var sb = new StringBuilder(256);

        SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
        bool committed = false;
        IntPtr upsertStmt = IntPtr.Zero;
        try
        {
            upsertStmt = PrepareUpsertEntryLocked(db);
            using (var fs = new FileStream(loadPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20))
            using (var reader = new StreamReader(fs, Encoding.UTF8, true, 1 << 20))
            {
                string rawLine;
                while ((rawLine = reader.ReadLine()) != null)
                {
                    if (rawLine.Length == 0) continue;
                    string line = rawLine[0] == '\uFEFF' ? rawLine.TrimStart('\uFEFF') : rawLine;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    lines++;
                    CacheEntry ce = null;
                    try { ce = ParseCacheLineFast(line, sb); } catch { ce = null; }
                    if (ce == null)
                    {
                        try
                        {
                            jss ??= NewJson();
                            ce = jss.Deserialize<CacheEntry>(line);
                            if (ce != null)
                            {
                                fallback++;
                                ce.src = string.IsNullOrEmpty(ce.src) ? "none" : string.Intern(ce.src);
                                ce.mdl = string.IsNullOrEmpty(ce.mdl) ? "" : string.Intern(ce.mdl);
                                ce.pr ??= "";
                                ce.qq = string.IsNullOrEmpty(ce.qq) ? "" : string.Intern(ce.qq);
                            }
                        }
                        catch { bad++; }
                    }
                    if (ce == null || string.IsNullOrEmpty(ce.p)) continue;
                    BindAndStepUpsertLocked(db, upsertStmt, ce);
                    migrated++;
                }
            }
            MarkJsonlMigratedInDbLocked(db);

            SqliteNative.ExecOrThrow(db, "COMMIT;");
            committed = true;
        }
        catch (Exception ex)
        {
            LogError("迁移 JSONL 缓存到 SQLite 失败（原 JSONL 未改动）", ex);
            AddDataWarning("cache", "迁移旧缓存到 SQLite 时遇到问题，原 JSONL 缓存保持完整；本次运行将按需重新解析。");
        }
        finally
        {
            if (upsertStmt != IntPtr.Zero) SqliteNative.Finalize(upsertStmt);
            if (!committed)
            {
                try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { }
            }
        }
        if (committed)
        {
            if (hasSourceStat) WriteJsonlMigrationMarker(loadPath, sourceSize, sourceTicks, migrated);
            LogInfo($"JSONL 缓存已无损迁移至 SQLite：{migrated} 行写入（原 {lines} 行{(fallback > 0 ? "，兜底解析 " + fallback : "")}{(bad > 0 ? "，跳过损坏 " + bad : "")}），耗时 {sw.ElapsedMilliseconds} ms");
            GC.Collect(2, GCCollectionMode.Optimized, false);
        }
    }

    private static IntPtr PrepareUpsertEntryLocked(IntPtr db)
    {
        return SqliteNative.PrepareOrThrow(db, @"
            INSERT INTO cache_entries(path, mtime, size, cache_ver, model_ver, source, model, prompt, sender_qq, md5)
            VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)
            ON CONFLICT(path) DO UPDATE SET
                mtime = excluded.mtime,
                size = excluded.size,
                cache_ver = excluded.cache_ver,
                model_ver = excluded.model_ver,
                source = excluded.source,
                model = excluded.model,
                prompt = excluded.prompt,
                sender_qq = excluded.sender_qq,
                md5 = excluded.md5;
        ");
    }

    private static void BindAndStepUpsertLocked(IntPtr db, IntPtr stmt, CacheEntry ce)
    {
        SqliteNative.Reset(stmt);
        SqliteNative.ClearBindings(stmt);
        string src = string.IsNullOrEmpty(ce.src) ? "none" : ce.src;
        string md5 = ExtractNtqqMd5Key(ce.p);
        SqliteNative.BindText(stmt, 1, ce.p);
        SqliteNative.BindInt64(stmt, 2, ce.t);
        SqliteNative.BindInt64(stmt, 3, ce.s);
        SqliteNative.BindInt(stmt, 4, ce.v);
        SqliteNative.BindInt(stmt, 5, ce.mv);
        SqliteNative.BindText(stmt, 6, src);
        SqliteNative.BindText(stmt, 7, ce.mdl ?? "");
        SqliteNative.BindText(stmt, 8, ce.pr ?? "");
        SqliteNative.BindText(stmt, 9, ce.qq ?? "");
        SqliteNative.BindText(stmt, 10, md5);
        SqliteNative.StepDoneOrThrow(db, stmt);
    }

    private static void CloseCacheDbLocked()
    {
        if (_cacheDb == IntPtr.Zero) return;
        try
        {
            SqliteNative.WalCheckpointV2(_cacheDb, IntPtr.Zero, SqliteNative.CheckpointTruncate, out _, out _);
        }
        catch { }
        try { SqliteNative.CloseV2(_cacheDb); } catch { }
        _cacheDb = IntPtr.Zero;
        _cacheDbInitialized = false;
    }

    private static void CloseCacheDb()
    {
        lock (_cacheFileLock) { CloseCacheDbLocked(); }
    }

    private static CacheEntry ReadCacheEntryRow(IntPtr stmt)
    {
        string src = SqliteNative.ColText(stmt, 5);
        if (string.IsNullOrEmpty(src)) src = "none";
        string mdl = SqliteNative.ColText(stmt, 6);
        string qq = SqliteNative.ColText(stmt, 8);
        return new CacheEntry
        {
            p = SqliteNative.ColText(stmt, 0),
            t = SqliteNative.ColumnInt64(stmt, 1),
            s = SqliteNative.ColumnInt64(stmt, 2),
            v = SqliteNative.ColumnInt(stmt, 3),
            mv = SqliteNative.ColumnInt(stmt, 4),
            src = string.Intern(src),
            mdl = mdl.Length == 0 ? "" : string.Intern(mdl),
            pr = SqliteNative.ColText(stmt, 7),
            qq = qq.Length == 0 ? "" : string.Intern(qq)
        };
    }

    private static bool HasAnyCacheEntryInBoundsLocked(IntPtr db, string prefix, string upper, bool recursive)
    {
        string checkSql = recursive
            ? "SELECT 1 FROM cache_entries WHERE path >= ?1 AND path < ?2 LIMIT 1;"
            : "SELECT path FROM cache_entries WHERE path >= ?1 AND path < ?2;";
        IntPtr checkStmt = SqliteNative.PrepareOrThrow(db, checkSql);
        try
        {
            SqliteNative.BindText(checkStmt, 1, prefix);
            SqliteNative.BindText(checkStmt, 2, upper);
            while (SqliteNative.Step(checkStmt) == SqliteNative.Row)
            {
                if (recursive || IsDirectChild(SqliteNative.ColText(checkStmt, 0), prefix))
                    return true;
            }
            return false;
        }
        finally { SqliteNative.Finalize(checkStmt); }
    }

    private static List<CacheEntry> SqliteQueryEntriesForRoots(IReadOnlyList<string> roots, bool recursive, bool aiOnly)
    {
        var list = new List<CacheEntry>();
        if (roots == null || roots.Count == 0) return list;
        var seenPaths = roots.Count > 1 ? new HashSet<string>(PathComparer) : null;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            string sql = aiOnly
                ? "SELECT path, mtime, size, cache_ver, model_ver, source, model, prompt, sender_qq FROM cache_entries WHERE source != 'none' AND path >= ?1 AND path < ?2;"
                : "SELECT path, mtime, size, cache_ver, model_ver, source, model, prompt, sender_qq FROM cache_entries WHERE path >= ?1 AND path < ?2;";
            IntPtr stmt = SqliteNative.PrepareOrThrow(db, sql);
            try
            {
                for (int i = 0; i < roots.Count; i++)
                {
                    string root = roots[i];
                    if (string.IsNullOrEmpty(root)) continue;
                    PrefixBounds(root, out string prefix, out string upper);
                    SqliteNative.Reset(stmt);
                    SqliteNative.ClearBindings(stmt);
                    SqliteNative.BindText(stmt, 1, prefix);
                    SqliteNative.BindText(stmt, 2, upper);
                    while (SqliteNative.Step(stmt) == SqliteNative.Row)
                    {
                        string p = SqliteNative.ColText(stmt, 0);
                        if (!recursive && !IsDirectChild(p, prefix)) continue;
                        if (seenPaths != null && !seenPaths.Add(p)) continue;
                        list.Add(ReadCacheEntryRow(stmt));
                    }
                }
            }
            finally { SqliteNative.Finalize(stmt); }
        }
        return list;
    }

    private static bool SqliteTryLoadSnapshotForRoots(IReadOnlyList<string> roots, bool recursive, bool aiOnly, out List<CacheEntry> entries)
    {
        entries = new List<CacheEntry>();
        if (roots == null || roots.Count == 0) return false;
        var normRoots = NormalizeDistinctRoots(roots);
        if (normRoots.Count == 0) return false;

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            for (int i = 0; i < normRoots.Count; i++)
            {
                string nr = normRoots[i];
                PrefixBounds(nr, out string prefix, out string upper);
                bool knownRoot = HasMetaFlagLocked(db, "root_scanned:" + nr) || HasAnyCacheEntryInBoundsLocked(db, prefix, upper, recursive);
                if (!knownRoot) return false;
            }

            var seenPaths = normRoots.Count > 1 ? new HashSet<string>(PathComparer) : null;
            string sql = aiOnly
                ? "SELECT path, mtime, size, cache_ver, model_ver, source, model, prompt, sender_qq FROM cache_entries WHERE source != 'none' AND path >= ?1 AND path < ?2;"
                : "SELECT path, mtime, size, cache_ver, model_ver, source, model, prompt, sender_qq FROM cache_entries WHERE path >= ?1 AND path < ?2;";
            IntPtr stmt = SqliteNative.PrepareOrThrow(db, sql);
            try
            {
                for (int i = 0; i < normRoots.Count; i++)
                {
                    PrefixBounds(normRoots[i], out string prefix, out string upper);
                    SqliteNative.Reset(stmt);
                    SqliteNative.ClearBindings(stmt);
                    SqliteNative.BindText(stmt, 1, prefix);
                    SqliteNative.BindText(stmt, 2, upper);
                    while (SqliteNative.Step(stmt) == SqliteNative.Row)
                    {
                        string p = SqliteNative.ColText(stmt, 0);
                        if (!recursive && !IsDirectChild(p, prefix)) continue;
                        if (seenPaths != null && !seenPaths.Add(p)) continue;
                        entries.Add(ReadCacheEntryRow(stmt));
                    }
                }
            }
            finally { SqliteNative.Finalize(stmt); }
            return true;
        }
    }

    private static void SqliteMarkRootsScanned(IEnumerable<string> roots)
    {
        var list = NormalizeDistinctRoots(roots);
        if (list.Count == 0) return;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            IntPtr stmt = IntPtr.Zero;
            try
            {
                stmt = SqliteNative.PrepareOrThrow(db, "INSERT OR REPLACE INTO cache_meta(key, value) VALUES (?1, '1');");
                foreach (string nr in list)
                {
                    SqliteNative.Reset(stmt);
                    SqliteNative.ClearBindings(stmt);
                    SqliteNative.BindText(stmt, 1, "root_scanned:" + nr);
                    SqliteNative.StepDoneOrThrow(db, stmt);
                }
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
            }
            catch (Exception ex) { LogError("写入 SQLite 根目录标记失败", ex); }
            finally
            {
                if (stmt != IntPtr.Zero) SqliteNative.Finalize(stmt);
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }
        }
    }

    private static bool SqliteTryGetEntry(string path, out CacheEntry ce)
    {
        ce = null;
        if (string.IsNullOrEmpty(path)) return false;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            return SqliteTryGetEntryLocked(db, path, out ce);
        }
    }

    private static bool SqliteTryGetEntryLocked(IntPtr db, string path, out CacheEntry ce)
    {
        ce = null;
        IntPtr stmt = SqliteNative.PrepareOrThrow(db,
            "SELECT path, mtime, size, cache_ver, model_ver, source, model, prompt, sender_qq FROM cache_entries WHERE path = ?1 LIMIT 1;");
        try
        {
            SqliteNative.BindText(stmt, 1, path);
            if (SqliteNative.Step(stmt) == SqliteNative.Row)
            {
                ce = ReadCacheEntryRow(stmt);
                return true;
            }
            return false;
        }
        finally { SqliteNative.Finalize(stmt); }
    }

    private static HashSet<string> SqliteGetPathSetForFolder(string folder, bool recursive)
    {
        var set = new HashSet<string>(PathComparer);
        if (string.IsNullOrEmpty(folder)) return set;
        PrefixBounds(folder, out string prefix, out string upper);
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT path FROM cache_entries WHERE path >= ?1 AND path < ?2;");
            try
            {
                SqliteNative.BindText(stmt, 1, prefix);
                SqliteNative.BindText(stmt, 2, upper);
                while (SqliteNative.Step(stmt) == SqliteNative.Row)
                {
                    string p = SqliteNative.ColText(stmt, 0);
                    if (!recursive && !IsDirectChild(p, prefix)) continue;
                    set.Add(p);
                }
            }
            finally { SqliteNative.Finalize(stmt); }
        }
        return set;
    }

    /// <summary>
    /// Diffs a small batch of directories against SQLite so disk paths for cached hits can be reclaimed immediately.
    /// Zero "none" CacheEntry objects are allocated or retained.
    /// </summary>
    private static void SqliteDiffDirectoryBatch(
        List<(string DirPath, bool IsLeaf, bool Completed, List<DiskFileEntry> Files)> batch,
        int targetCacheVer, int targetModelVer, bool aiOnly,
        List<DiskFileEntry> toParseEntries,
        Dictionary<int, CacheEntry> oldAiHits,
        List<string> deletedPaths,
        HashSet<string> nonLeafSeen,
        HashSet<string> incompleteDirs,
        ref bool anyVisibleDelta,
        ref int cacheHits)
    {
        if (batch.Count == 0) return;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            IntPtr pkStmt = IntPtr.Zero;
            try
            {
                foreach (var (dirPath, isLeaf, completed, files) in batch)
                {
                    if (!completed)
                    {
                        incompleteDirs?.Add(NormalizeTrimmedDirMac(dirPath));
                        continue;
                    }
                    if (isLeaf)
                    {
                        var dirIndex = new Dictionary<string, int>(files.Count, PathComparer);
                        for (int i = 0; i < files.Count; i++) dirIndex[files[i].FullPath] = i;
                        var matched = new bool[files.Count];
                        PrefixBounds(dirPath, out string prefix, out string upper);

                        IntPtr stmt = SqliteNative.PrepareOrThrow(db,
                            "SELECT path, mtime, size, cache_ver, model_ver, source FROM cache_entries WHERE path >= ?1 AND path < ?2;");
                        try
                        {
                            SqliteNative.BindText(stmt, 1, prefix);
                            SqliteNative.BindText(stmt, 2, upper);
                            while (SqliteNative.Step(stmt) == SqliteNative.Row)
                            {
                                string p = SqliteNative.ColText(stmt, 0);
                                if (!IsDirectChild(p, prefix)) continue;
                                string src = SqliteNative.ColText(stmt, 5);
                                if (string.IsNullOrEmpty(src)) src = "none";
                                bool isAi = src != "none";

                                if (!dirIndex.TryGetValue(p, out int idx))
                                {
                                    deletedPaths.Add(p);
                                    if (!aiOnly || isAi) anyVisibleDelta = true;
                                    continue;
                                }
                                matched[idx] = true;
                                var df = files[idx];
                                long cachedTicks = SqliteNative.ColumnInt64(stmt, 1);
                                long cachedSize = SqliteNative.ColumnInt64(stmt, 2);
                                int cachedVer = SqliteNative.ColumnInt(stmt, 3);
                                int cachedModelVer = SqliteNative.ColumnInt(stmt, 4);

                                bool sameFile = cachedTicks == df.Ticks && cachedSize == df.Size;
                                bool hit = sameFile && (isAi ? cachedModelVer >= targetModelVer : cachedVer >= targetCacheVer);
                                if (hit)
                                {
                                    cacheHits++;
                                }
                                else
                                {
                                    int outIdx = toParseEntries.Count;
                                    toParseEntries.Add(df);
                                    if (sameFile && isAi && SqliteTryGetEntryLocked(db, p, out CacheEntry oldCe))
                                        oldAiHits[outIdx] = oldCe;
                                    if (!aiOnly || isAi) anyVisibleDelta = true;
                                }
                            }
                        }
                        finally { SqliteNative.Finalize(stmt); }

                        for (int i = 0; i < files.Count; i++)
                        {
                            if (!matched[i]) toParseEntries.Add(files[i]);
                        }
                    }
                    else
                    {
                        if (pkStmt == IntPtr.Zero)
                        {
                            pkStmt = SqliteNative.PrepareOrThrow(db,
                                "SELECT mtime, size, cache_ver, model_ver, source FROM cache_entries WHERE path = ?1 LIMIT 1;");
                        }
                        foreach (var df in files)
                        {
                            nonLeafSeen.Add(df.FullPath);
                            SqliteNative.Reset(pkStmt);
                            SqliteNative.ClearBindings(pkStmt);
                            SqliteNative.BindText(pkStmt, 1, df.FullPath);
                            if (SqliteNative.Step(pkStmt) == SqliteNative.Row)
                            {
                                string src = SqliteNative.ColText(pkStmt, 4);
                                if (string.IsNullOrEmpty(src)) src = "none";
                                bool isAi = src != "none";
                                long cachedTicks = SqliteNative.ColumnInt64(pkStmt, 0);
                                long cachedSize = SqliteNative.ColumnInt64(pkStmt, 1);
                                int cachedVer = SqliteNative.ColumnInt(pkStmt, 2);
                                int cachedModelVer = SqliteNative.ColumnInt(pkStmt, 3);

                                bool sameFile = cachedTicks == df.Ticks && cachedSize == df.Size;
                                bool hit = sameFile && (isAi ? cachedModelVer >= targetModelVer : cachedVer >= targetCacheVer);
                                if (hit)
                                {
                                    cacheHits++;
                                }
                                else
                                {
                                    int outIdx = toParseEntries.Count;
                                    toParseEntries.Add(df);
                                    if (sameFile && isAi && SqliteTryGetEntryLocked(db, df.FullPath, out CacheEntry oldCe))
                                        oldAiHits[outIdx] = oldCe;
                                    if (!aiOnly || isAi) anyVisibleDelta = true;
                                }
                            }
                            else
                            {
                                toParseEntries.Add(df);
                            }
                        }
                    }
                }
            }
            finally
            {
                if (pkStmt != IntPtr.Zero) SqliteNative.Finalize(pkStmt);
            }
        }
    }

    private static void SqliteCollectDeletedRecursivePaths(
        string rootFolder,
        HashSet<string> existingDirs,
        HashSet<string> nonLeafDirs,
        HashSet<string> nonLeafSeen,
        HashSet<string> incompleteDirs,
        List<string> failedDirPrefixes,
        bool aiOnly,
        List<string> deletedPaths,
        ref bool anyVisibleDelta)
    {
        if (string.IsNullOrEmpty(rootFolder)) return;
        PrefixBounds(rootFolder, out string prefix, out string upper);
        var existingLookup = existingDirs.GetAlternateLookup<ReadOnlySpan<char>>();
        var nonLeafLookup = nonLeafDirs.GetAlternateLookup<ReadOnlySpan<char>>();
        var incompleteLookup = incompleteDirs != null ? incompleteDirs.GetAlternateLookup<ReadOnlySpan<char>>() : default;

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            IntPtr stmt = SqliteNative.PrepareOrThrow(db,
                "SELECT path, source FROM cache_entries WHERE path >= ?1 AND path < ?2;");
            try
            {
                SqliteNative.BindText(stmt, 1, prefix);
                SqliteNative.BindText(stmt, 2, upper);
                while (SqliteNative.Step(stmt) == SqliteNative.Row)
                {
                    string p = SqliteNative.ColText(stmt, 0);
                    if (failedDirPrefixes != null && failedDirPrefixes.Count > 0)
                    {
                        bool underFailed = false;
                        for (int i = 0; i < failedDirPrefixes.Count; i++)
                        {
                            if (p.StartsWith(failedDirPrefixes[i], PathComparison)) { underFailed = true; break; }
                        }
                        if (underFailed) continue;
                    }
                    ReadOnlySpan<char> parent = Path.GetDirectoryName(p.AsSpan());
                    if (parent.Length > 1 && parent[parent.Length - 1] == Path.DirectorySeparatorChar)
                        parent = parent.Slice(0, parent.Length - 1);
                    if (incompleteDirs != null && incompleteDirs.Count > 0 && incompleteLookup.Contains(parent))
                        continue;

                    bool deleted = !existingLookup.Contains(parent)
                        || (nonLeafLookup.Contains(parent) && !nonLeafSeen.Contains(p));
                    if (!deleted) continue;

                    string src = SqliteNative.ColText(stmt, 1);
                    if (string.IsNullOrEmpty(src)) src = "none";
                    deletedPaths.Add(p);
                    if (!aiOnly || src != "none") anyVisibleDelta = true;
                }
            }
            finally { SqliteNative.Finalize(stmt); }
        }
    }

    private static void SqliteUpsertEntries(IEnumerable<CacheEntry> entries)
    {
        var list = new List<CacheEntry>();
        foreach (var ce in entries)
            if (ce != null && !string.IsNullOrEmpty(ce.p)) list.Add(ce);
        if (list.Count == 0) return;

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            IntPtr stmt = IntPtr.Zero;
            try
            {
                stmt = PrepareUpsertEntryLocked(db);
                foreach (var ce in list) BindAndStepUpsertLocked(db, stmt, ce);
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
            }
            catch (Exception ex)
            {
                LogError("写入 SQLite 缓存失败", ex);
            }
            finally
            {
                if (stmt != IntPtr.Zero) SqliteNative.Finalize(stmt);
                if (!committed)
                {
                    try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { }
                }
            }
        }
    }

    private static bool SqliteTryDeletePaths(IEnumerable<string> paths, out int totalDeleted, IEnumerable<string> clearScannedRoots = null)
    {
        totalDeleted = 0;
        var list = new List<string>();
        if (paths != null)
        {
            foreach (string p in paths)
                if (!string.IsNullOrEmpty(p)) list.Add(p);
        }
        var clearRoots = clearScannedRoots != null ? NormalizeDistinctRoots(clearScannedRoots) : new List<string>();
        if (list.Count == 0 && clearRoots.Count == 0) return true;

        lock (_cacheFileLock)
        {
            IntPtr db = IntPtr.Zero;
            bool began = false;
            bool committed = false;
            IntPtr stmt = IntPtr.Zero;
            IntPtr rootStmt = IntPtr.Zero;
            try
            {
                db = EnsureCacheDbOpenedLocked();
                SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
                began = true;
                if (list.Count > 0)
                {
                    stmt = SqliteNative.PrepareOrThrow(db, "DELETE FROM cache_entries WHERE path = ?1;");
                    foreach (string p in list)
                    {
                        SqliteNative.Reset(stmt);
                        SqliteNative.ClearBindings(stmt);
                        SqliteNative.BindText(stmt, 1, p);
                        SqliteNative.StepDoneOrThrow(db, stmt);
                        totalDeleted += SqliteNative.Changes(db);
                    }
                }
                if (clearRoots.Count > 0)
                {
                    rootStmt = SqliteNative.PrepareOrThrow(db, "DELETE FROM cache_meta WHERE key = ?1;");
                    foreach (string nr in clearRoots)
                    {
                        SqliteNative.Reset(rootStmt);
                        SqliteNative.ClearBindings(rootStmt);
                        SqliteNative.BindText(rootStmt, 1, "root_scanned:" + nr);
                        SqliteNative.StepDoneOrThrow(db, rootStmt);
                    }
                }
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
                return true;
            }
            catch (Exception ex)
            {
                totalDeleted = 0;
                LogError("删除 SQLite 缓存条目失败", ex);
                return false;
            }
            finally
            {
                if (stmt != IntPtr.Zero) SqliteNative.Finalize(stmt);
                if (rootStmt != IntPtr.Zero) SqliteNative.Finalize(rootStmt);
                if (began && !committed && db != IntPtr.Zero)
                {
                    try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { }
                }
            }
        }
    }

    private static int SqliteDeletePaths(IEnumerable<string> paths)
    {
        SqliteTryDeletePaths(paths, out int deleted);
        return deleted;
    }

    private static List<string> SqliteFindPathsByMd5UnderRoots(IReadOnlyList<string> roots, bool recursive, IEnumerable<string> md5s)
    {
        var results = new List<string>();
        if (roots == null || roots.Count == 0 || md5s == null) return results;
        var normRoots = NormalizeDistinctRoots(roots);
        if (normRoots.Count == 0) return results;
        var bounds = new List<(string Prefix, string Upper)>(normRoots.Count);
        foreach (string r in normRoots)
        {
            PrefixBounds(r, out string prefix, out string upper);
            bounds.Add((prefix, upper));
        }
        var seen = new HashSet<string>(PathComparer);
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT path FROM cache_entries WHERE md5 = ?1 AND md5 != '';");
            try
            {
                foreach (string m in md5s)
                {
                    if (string.IsNullOrEmpty(m)) continue;
                    SqliteNative.Reset(stmt);
                    SqliteNative.ClearBindings(stmt);
                    SqliteNative.BindText(stmt, 1, m.ToLowerInvariant());
                    while (SqliteNative.Step(stmt) == SqliteNative.Row)
                    {
                        string p = SqliteNative.ColText(stmt, 0);
                        for (int i = 0; i < bounds.Count; i++)
                        {
                            string prefix = bounds[i].Prefix;
                            if (p.StartsWith(prefix, PathComparison) && (recursive || IsDirectChild(p, prefix)))
                            {
                                if (seen.Add(p)) results.Add(p);
                                break;
                            }
                        }
                    }
                }
            }
            finally { SqliteNative.Finalize(stmt); }
        }
        return results;
    }

    private static void SqlitePopulateCrossAccountTagsMac(List<ImageRecord> records, IReadOnlyList<AccountDescriptor> accounts, bool recursive)
    {
        if (records == null || records.Count == 0 || accounts == null || accounts.Count <= 1) return;
        var byMd5 = new Dictionary<string, List<ImageRecord>>(StringComparer.Ordinal);
        for (int i = 0; i < records.Count; i++)
        {
            var r = records[i];
            if (r == null || string.IsNullOrEmpty(r.md5)) continue;
            string key = r.md5.ToLowerInvariant();
            if (!byMd5.TryGetValue(key, out var list)) byMd5[key] = list = new List<ImageRecord>(1);
            list.Add(r);
        }
        if (byMd5.Count == 0) return;

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT path FROM cache_entries WHERE md5 = ?1 AND md5 != '';");
            try
            {
                foreach (var kv in byMd5)
                {
                    SqliteNative.Reset(stmt);
                    SqliteNative.ClearBindings(stmt);
                    SqliteNative.BindText(stmt, 1, kv.Key);
                    while (SqliteNative.Step(stmt) == SqliteNative.Row)
                    {
                        string p = SqliteNative.ColText(stmt, 0);
                        for (int i = 0; i < accounts.Count; i++)
                        {
                            var a = accounts[i];
                            if (a == null || string.IsNullOrEmpty(a.Prefix)) continue;
                            if (p.StartsWith(a.Prefix, PathComparison) && (recursive || IsDirectChild(p, a.Prefix)))
                            {
                                foreach (var rec in kv.Value) MergeRecordAccountId(rec, a.Id);
                                break;
                            }
                        }
                    }
                }
            }
            finally { SqliteNative.Finalize(stmt); }
        }
    }

    private static Dictionary<string, int> SqliteCountByImmediateSubdir(string baseDir)
    {
        var indexed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(baseDir)) return indexed;
        PrefixBounds(baseDir, out string prefix, out string upper);
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT path FROM cache_entries WHERE path >= ?1 AND path < ?2;");
            try
            {
                SqliteNative.BindText(stmt, 1, prefix);
                SqliteNative.BindText(stmt, 2, upper);
                while (SqliteNative.Step(stmt) == SqliteNative.Row)
                {
                    string key = SqliteNative.ColText(stmt, 0);
                    int slash = key.IndexOf(Path.DirectorySeparatorChar, prefix.Length);
                    if (slash <= prefix.Length) continue;
                    string seg = key.Substring(prefix.Length, slash - prefix.Length);
                    indexed.TryGetValue(seg, out int c);
                    indexed[seg] = c + 1;
                }
            }
            finally { SqliteNative.Finalize(stmt); }
        }
        return indexed;
    }

    private static Dictionary<string, KeyValuePair<string, long>> SqliteSmallestPathByMd5(IReadOnlyList<string> roots, bool recursive, HashSet<string> wantMd5s)
    {
        var smallest = new Dictionary<string, KeyValuePair<string, long>>(StringComparer.Ordinal);
        if (roots == null || roots.Count == 0 || wantMd5s == null || wantMd5s.Count == 0) return smallest;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            IntPtr stmt = SqliteNative.PrepareOrThrow(db,
                "SELECT path, size, md5 FROM cache_entries WHERE md5 != '' AND path >= ?1 AND path < ?2;");
            try
            {
                for (int i = 0; i < roots.Count; i++)
                {
                    string root = roots[i];
                    if (string.IsNullOrEmpty(root)) continue;
                    PrefixBounds(root, out string prefix, out string upper);
                    SqliteNative.Reset(stmt);
                    SqliteNative.ClearBindings(stmt);
                    SqliteNative.BindText(stmt, 1, prefix);
                    SqliteNative.BindText(stmt, 2, upper);
                    while (SqliteNative.Step(stmt) == SqliteNative.Row)
                    {
                        string m = SqliteNative.ColText(stmt, 2);
                        if (!wantMd5s.Contains(m)) continue;
                        string p = SqliteNative.ColText(stmt, 0);
                        if (!recursive && !IsDirectChild(p, prefix)) continue;
                        long sz = SqliteNative.ColumnInt64(stmt, 1);
                        if (!smallest.TryGetValue(m, out var cur) || sz < cur.Value)
                            smallest[m] = new KeyValuePair<string, long>(p, sz);
                    }
                }
            }
            finally { SqliteNative.Finalize(stmt); }
        }
        return smallest;
    }

    private static void SqliteForEachGlobalCandidate(Action<string, long, long, string, string> visitor)
    {
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT path, mtime, size, source, md5 FROM cache_entries;");
            try
            {
                while (SqliteNative.Step(stmt) == SqliteNative.Row)
                {
                    visitor(
                        SqliteNative.ColText(stmt, 0),
                        SqliteNative.ColumnInt64(stmt, 1),
                        SqliteNative.ColumnInt64(stmt, 2),
                        SqliteNative.ColText(stmt, 3),
                        SqliteNative.ColText(stmt, 4));
                }
            }
            finally { SqliteNative.Finalize(stmt); }
        }
    }

    private static void SqlitePlanPurge(
        List<string> targetRoots, List<KeyValuePair<string, string>> others,
        List<CacheEntry> outEntries, HashSet<string> outPurgePaths,
        HashSet<string> outPurgeMd5s, HashSet<string> outSharedNames,
        ref int totalUnder, ref int sharedCount)
    {
        if (targetRoots == null || targetRoots.Count == 0) return;
        var seenCandidate = new HashSet<string>(PathComparer);
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            IntPtr stmt = SqliteNative.PrepareOrThrow(db,
                "SELECT path, mtime, size, md5 FROM cache_entries WHERE path >= ?1 AND path < ?2;");
            try
            {
                foreach (string targetFolder in targetRoots)
                {
                    if (string.IsNullOrEmpty(targetFolder)) continue;
                    PrefixBounds(targetFolder, out string prefix, out string upper);
                    SqliteNative.Reset(stmt);
                    SqliteNative.ClearBindings(stmt);
                    SqliteNative.BindText(stmt, 1, prefix);
                    SqliteNative.BindText(stmt, 2, upper);
                    while (SqliteNative.Step(stmt) == SqliteNative.Row)
                    {
                        string path = SqliteNative.ColText(stmt, 0);
                        if (!seenCandidate.Add(path)) continue;
                        totalUnder++;
                        bool shared = false;
                        foreach (var o in others)
                        {
                            if (PathUnder(path, o.Key))
                            {
                                shared = true;
                                outSharedNames.Add(o.Value);
                            }
                        }
                        if (shared)
                        {
                            sharedCount++;
                            continue;
                        }
                        outEntries.Add(new CacheEntry
                        {
                            p = path,
                            t = SqliteNative.ColumnInt64(stmt, 1),
                            s = SqliteNative.ColumnInt64(stmt, 2)
                        });
                        outPurgePaths.Add(path);
                        string m = SqliteNative.ColText(stmt, 3);
                        if (m.Length > 0) outPurgeMd5s.Add(m);
                    }
                }
            }
            finally { SqliteNative.Finalize(stmt); }

            if (outPurgeMd5s.Count > 0)
            {
                var keepMd5s = new List<string>();
                IntPtr md5Stmt = SqliteNative.PrepareOrThrow(db, "SELECT path FROM cache_entries WHERE md5 = ?1 AND md5 != '';");
                try
                {
                    foreach (string m in outPurgeMd5s)
                    {
                        SqliteNative.Reset(md5Stmt);
                        SqliteNative.ClearBindings(md5Stmt);
                        SqliteNative.BindText(md5Stmt, 1, m.ToLowerInvariant());
                        while (SqliteNative.Step(md5Stmt) == SqliteNative.Row)
                        {
                            if (!outPurgePaths.Contains(SqliteNative.ColText(md5Stmt, 0)))
                            {
                                keepMd5s.Add(m);
                                break;
                            }
                        }
                    }
                }
                finally { SqliteNative.Finalize(md5Stmt); }
                foreach (string m in keepMd5s) outPurgeMd5s.Remove(m);
            }
        }
    }
}
