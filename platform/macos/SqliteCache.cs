using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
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

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_bind_double")]
        internal static extern int BindDouble(IntPtr stmt, int index, double val);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_bind_null")]
        internal static extern int BindNull(IntPtr stmt, int index);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_column_type")]
        internal static extern int ColumnType(IntPtr stmt, int col);

        internal const int TypeNull = 5;

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_column_text")]
        private static extern IntPtr ColumnTextPtr(IntPtr stmt, int col);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_column_bytes")]
        private static extern int ColumnBytes(IntPtr stmt, int col);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_column_int64")]
        internal static extern long ColumnInt64(IntPtr stmt, int col);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_column_int")]
        internal static extern int ColumnInt(IntPtr stmt, int col);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_column_double")]
        internal static extern double ColumnDouble(IntPtr stmt, int col);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_changes")]
        internal static extern int Changes(IntPtr db);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_wal_checkpoint_v2")]
        internal static extern int WalCheckpointV2(IntPtr db, IntPtr dbName, int mode, out int logSize, out int framesCheckpointed);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_get_autocommit")]
        internal static extern int GetAutocommit(IntPtr db);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_backup_init")]
        internal static extern IntPtr BackupInit(
            IntPtr destDb, [MarshalAs(UnmanagedType.LPUTF8Str)] string destName,
            IntPtr sourceDb, [MarshalAs(UnmanagedType.LPUTF8Str)] string sourceName);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_backup_step")]
        internal static extern int BackupStep(IntPtr backup, int nPage);

        [DllImport(LibSqlite, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_backup_finish")]
        internal static extern int BackupFinish(IntPtr backup);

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

        internal static long StepRowInt64OrThrow(IntPtr db, IntPtr stmt)
        {
            int rc = Step(stmt);
            if (rc != Row)
                throw new IOException($"SQLite RETURNING row expected ({rc}): {ErrMsg(db)}");
            long id = ColumnInt64(stmt, 0);
            return id;
        }
    }

    private const string SchemaVersionV2 = "2";
    private const int SchemaExtVerV2 = 2;
    private static string CacheDbPath => Path.Combine(DataDir, "tiefsee_filter_cache.sqlite");
    private static string CachePreV2BackupPath => Path.Combine(DataDir, "tiefsee_filter_cache.sqlite.pre-v2.bak");
    private static string CacheMigrationLockPath => Path.Combine(DataDir, "tiefsee_filter_cache.migrate.lock");
    private static string CacheJsonlMigratedMarkerPath => CachePath + ".migrated";
    private const int JsonlMigrationMarkerVersion = 1;
    private static IntPtr _cacheDb;
    private static bool _cacheDbInitialized;

    private sealed class BoundedLruCache<TKey, TValue>
    {
        private readonly int _capacity;
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map;
        private readonly LinkedList<(TKey Key, TValue Value)> _list = new();
        private readonly object _lock = new();

        public BoundedLruCache(int capacity, IEqualityComparer<TKey> comparer = null)
        {
            _capacity = Math.Max(1, capacity);
            _map = new Dictionary<TKey, LinkedListNode<(TKey, TValue)>>(_capacity, comparer);
        }

        public bool TryGet(TKey key, out TValue value)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    _list.Remove(node);
                    _list.AddFirst(node);
                    value = node.Value.Value;
                    return true;
                }
            }
            value = default;
            return false;
        }

        public void Set(TKey key, TValue value)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(key, out var existing))
                {
                    existing.Value = (key, value);
                    _list.Remove(existing);
                    _list.AddFirst(existing);
                    return;
                }
                var node = new LinkedListNode<(TKey, TValue)>((key, value));
                _list.AddFirst(node);
                _map[key] = node;
                while (_map.Count > _capacity && _list.Last != null)
                {
                    var last = _list.Last;
                    _list.RemoveLast();
                    _map.Remove(last.Value.Key);
                }
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _map.Clear();
                _list.Clear();
            }
        }
    }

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

    private static string ComputeDirPathMac(string filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return "";
        string dir = Path.GetDirectoryName(filePath) ?? "";
        return NormalizeTrimmedDirMac(dir);
    }

    private static string ComputeRootKindMac(string filePath)
    {
        return GetQqRootKind(filePath);
    }

    private static string ComputeFamilyMac(string source, string model)
    {
        if (string.IsNullOrEmpty(source) || source == "none" || string.IsNullOrEmpty(model)) return "";
        return ModelFamilyOf(new ImageRecord { source = source, model = model });
    }

    private static long ComputeDisplayHintMac(string filePath, long mtimeTicks)
    {
        return TryResolveQqMonthDisplayTicks(filePath, mtimeTicks, out long qqt) ? qqt : 0;
    }

    private static bool HasTableLocked(IntPtr db, string tableName)
    {
        IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name=?1 LIMIT 1;");
        try
        {
            SqliteNative.BindText(stmt, 1, tableName);
            return SqliteNative.Step(stmt) == SqliteNative.Row;
        }
        finally { SqliteNative.Finalize(stmt); }
    }

    private static string GetMetaTextLocked(IntPtr db, string key)
    {
        IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT value FROM cache_meta WHERE key = ?1 LIMIT 1;");
        try
        {
            SqliteNative.BindText(stmt, 1, key);
            return SqliteNative.Step(stmt) == SqliteNative.Row ? SqliteNative.ColText(stmt, 0) : "";
        }
        finally { SqliteNative.Finalize(stmt); }
    }

    private static void SetMetaTextLocked(IntPtr db, string key, string value)
    {
        IntPtr stmt = SqliteNative.PrepareOrThrow(db, "INSERT OR REPLACE INTO cache_meta(key, value) VALUES (?1, ?2);");
        try
        {
            SqliteNative.BindText(stmt, 1, key);
            SqliteNative.BindText(stmt, 2, value ?? "");
            SqliteNative.StepDoneOrThrow(db, stmt);
        }
        finally { SqliteNative.Finalize(stmt); }
    }

    private static long BumpMetaCounterLocked(IntPtr db, string key)
    {
        string curText = GetMetaTextLocked(db, key);
        long.TryParse(curText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long cur);
        long next = cur + 1;
        SetMetaTextLocked(db, key, next.ToString(CultureInfo.InvariantCulture));
        return next;
    }

    private static void EnsureSchemaV2TablesLocked(IntPtr db)
    {
        SqliteNative.ExecOrThrow(db, @"
            CREATE TABLE IF NOT EXISTS file (
                file_id INTEGER PRIMARY KEY AUTOINCREMENT,
                path TEXT UNIQUE NOT NULL,
                dir_path TEXT NOT NULL,
                root_kind TEXT NOT NULL DEFAULT '',
                account_id TEXT NOT NULL DEFAULT '',
                mtime INTEGER NOT NULL,
                size INTEGER NOT NULL,
                cache_ver INTEGER NOT NULL,
                model_ver INTEGER NOT NULL,
                source TEXT NOT NULL,
                model TEXT NOT NULL,
                family TEXT NOT NULL DEFAULT '',
                display_hint INTEGER NOT NULL DEFAULT 0,
                origin_tag TEXT NOT NULL DEFAULT '',
                qq_media_key TEXT NOT NULL DEFAULT '',
                content_md5 TEXT NOT NULL DEFAULT '',
                sender_qq TEXT NOT NULL DEFAULT '',
                chat_time INTEGER NOT NULL DEFAULT 0,
                st_dev INTEGER NOT NULL DEFAULT 0,
                st_ino INTEGER NOT NULL DEFAULT 0,
                row_rev INTEGER NOT NULL DEFAULT 1
            );
            CREATE INDEX IF NOT EXISTS idx_file_dir_cover ON file(dir_path, path, mtime, size, cache_ver, model_ver, source);
            CREATE INDEX IF NOT EXISTS idx_file_qq_media_key ON file(qq_media_key) WHERE qq_media_key != '';
            CREATE INDEX IF NOT EXISTS idx_file_content_md5 ON file(content_md5) WHERE content_md5 != '';
            CREATE INDEX IF NOT EXISTS idx_file_source ON file(source);

            CREATE TABLE IF NOT EXISTS file_payload (
                file_id INTEGER PRIMARY KEY REFERENCES file(file_id) ON DELETE CASCADE,
                prompt TEXT NOT NULL DEFAULT '',
                prompt_lower TEXT NOT NULL DEFAULT '',
                neg_start INTEGER NOT NULL DEFAULT -1,
                prompt_key INTEGER NOT NULL DEFAULT 0,
                prompt_key_ver INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS file_analysis (
                file_id INTEGER PRIMARY KEY REFERENCES file(file_id) ON DELETE CASCADE,
                mtime INTEGER NOT NULL,
                size INTEGER NOT NULL,
                anim_kind TEXT NOT NULL DEFAULT '',
                tomato_state INTEGER NOT NULL DEFAULT -1,
                tomato_dir INTEGER NOT NULL DEFAULT 0,
                tomato_src_path TEXT NOT NULL DEFAULT '',
                sim_state INTEGER NOT NULL DEFAULT -1,
                sim_p INTEGER NOT NULL DEFAULT 0,
                sim_d INTEGER NOT NULL DEFAULT 0,
                prm_state INTEGER NOT NULL DEFAULT -1,
                prm_w INTEGER NOT NULL DEFAULT -1,
                prm_h INTEGER NOT NULL DEFAULT -1,
                prm_aw INTEGER NOT NULL DEFAULT -1,
                prm_ah INTEGER NOT NULL DEFAULT -1,
                prm_steps REAL,
                prm_cfg REAL,
                prm_seed TEXT NOT NULL DEFAULT '',
                prm_sampler TEXT NOT NULL DEFAULT '',
                prm_software TEXT NOT NULL DEFAULT '',
                prm_gen TEXT,
                prm_gen_ver INTEGER NOT NULL DEFAULT 0,
                tomato_meta_state INTEGER NOT NULL DEFAULT -1,
                tomato_meta_src_mtime INTEGER NOT NULL DEFAULT 0,
                tomato_meta_src_size INTEGER NOT NULL DEFAULT 0,
                tomato_meta_model_ver INTEGER NOT NULL DEFAULT 0,
                tomato_meta_src TEXT NOT NULL DEFAULT '',
                tomato_meta_model TEXT NOT NULL DEFAULT '',
                tomato_meta_family TEXT NOT NULL DEFAULT '',
                tomato_meta_prompt TEXT NOT NULL DEFAULT '',
                recheck_algo_ver INTEGER NOT NULL DEFAULT 0,
                recheck_mode INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS library_image (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                library_key TEXT NOT NULL,
                logical_key TEXT NOT NULL,
                rep_file_id INTEGER NOT NULL,
                rep_path TEXT NOT NULL,
                rep_mtime INTEGER NOT NULL,
                rep_size INTEGER NOT NULL,
                display_time INTEGER NOT NULL,
                rep_chat_time INTEGER NOT NULL,
                source TEXT NOT NULL,
                model TEXT NOT NULL,
                family TEXT NOT NULL,
                origin_tag TEXT NOT NULL,
                sender_qq TEXT NOT NULL,
                qq_media_key TEXT NOT NULL,
                content_md5 TEXT NOT NULL,
                is_tomato INTEGER NOT NULL DEFAULT 0,
                anim_kind TEXT NOT NULL DEFAULT '',
                accounts_csv TEXT NOT NULL DEFAULT '',
                proj_gen INTEGER NOT NULL DEFAULT 0,
                ph_rule TEXT NOT NULL DEFAULT '',
                ph_exc_rule TEXT NOT NULL DEFAULT '',
                ph_ver INTEGER NOT NULL DEFAULT 0,
                prm_gen TEXT,
                prm_gen_ver INTEGER NOT NULL DEFAULT 0,
                prompt_key INTEGER NOT NULL DEFAULT 0,
                has_tomato_meta INTEGER NOT NULL DEFAULT 0,
                UNIQUE(library_key, logical_key)
            );
            CREATE INDEX IF NOT EXISTS idx_libimg_key_dt ON library_image(library_key, display_time DESC, id DESC);
            CREATE INDEX IF NOT EXISTS idx_libimg_key_size ON library_image(library_key, rep_size DESC, display_time DESC, id DESC);
            CREATE INDEX IF NOT EXISTS idx_libimg_key_rep ON library_image(library_key, rep_file_id);
            CREATE INDEX IF NOT EXISTS idx_libimg_key_src ON library_image(library_key, source, is_tomato, anim_kind);
            CREATE INDEX IF NOT EXISTS idx_libimg_key_qqmk ON library_image(library_key, qq_media_key) WHERE qq_media_key != '';
            CREATE INDEX IF NOT EXISTS idx_libimg_key_cmd5 ON library_image(library_key, content_md5) WHERE content_md5 != '';

            CREATE TABLE IF NOT EXISTS library_image_member (
                library_image_id INTEGER NOT NULL REFERENCES library_image(id) ON DELETE CASCADE,
                file_id INTEGER NOT NULL REFERENCES file(file_id) ON DELETE CASCADE,
                account_id TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(library_image_id, file_id)
            );
            CREATE INDEX IF NOT EXISTS idx_libmember_file ON library_image_member(file_id);
            CREATE INDEX IF NOT EXISTS idx_libmember_acct ON library_image_member(account_id, library_image_id);

            CREATE TABLE IF NOT EXISTS qq_map_file (
                file_path TEXT PRIMARY KEY,
                mtime INTEGER NOT NULL,
                size INTEGER NOT NULL,
                entry_count INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS qq_map_entry (
                file_path TEXT NOT NULL REFERENCES qq_map_file(file_path) ON DELETE CASCADE,
                map_key TEXT NOT NULL,
                qq TEXT NOT NULL,
                PRIMARY KEY (map_key, file_path)
            );

            CREATE TABLE IF NOT EXISTS source_archive_file (
                file_path TEXT PRIMARY KEY,
                mtime INTEGER NOT NULL,
                size INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS source_sighting (
                sighting_key INTEGER PRIMARY KEY,
                md5 TEXT NOT NULL,
                qq INTEGER NOT NULL,
                grp INTEGER NOT NULL,
                time INTEGER NOT NULL,
                kind TEXT NOT NULL,
                actor INTEGER NOT NULL,
                msg_id TEXT NOT NULL DEFAULT '',
                file_size INTEGER NOT NULL DEFAULT 0,
                file_ext TEXT NOT NULL DEFAULT '',
                self_uin INTEGER NOT NULL DEFAULT 0,
                elem_path TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS idx_source_sighting_md5 ON source_sighting(md5);
            CREATE INDEX IF NOT EXISTS idx_source_sighting_grp ON source_sighting(grp);
            CREATE INDEX IF NOT EXISTS idx_source_sighting_qq_kind ON source_sighting(qq, kind, md5);

            CREATE TABLE IF NOT EXISTS dir_snapshot (
                dir_path TEXT PRIMARY KEY,
                dir_mtime INTEGER NOT NULL,
                target_cache_ver INTEGER NOT NULL,
                model_ver INTEGER NOT NULL,
                file_count INTEGER NOT NULL,
                has_subdirs INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS trash_item (
                trash_id INTEGER PRIMARY KEY AUTOINCREMENT,
                rec_id INTEGER NOT NULL,
                display_path TEXT NOT NULL,
                qq_media_key TEXT NOT NULL DEFAULT '',
                account_id TEXT NOT NULL DEFAULT '',
                is_group INTEGER NOT NULL DEFAULT 0,
                trashed_at_ms INTEGER NOT NULL,
                expires_at_ms INTEGER NOT NULL,
                status TEXT NOT NULL DEFAULT 'active',
                last_error TEXT NOT NULL DEFAULT '',
                snapshot_json TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS trash_file (
                trash_file_id INTEGER PRIMARY KEY AUTOINCREMENT,
                trash_id INTEGER NOT NULL REFERENCES trash_item(trash_id) ON DELETE CASCADE,
                file_id INTEGER NOT NULL DEFAULT 0,
                path TEXT NOT NULL,
                mount_root TEXT NOT NULL,
                fsid_lo INTEGER NOT NULL,
                fsid_hi INTEGER NOT NULL,
                st_dev INTEGER NOT NULL,
                st_ino INTEGER NOT NULL,
                mtime INTEGER NOT NULL,
                size INTEGER NOT NULL,
                staging_path TEXT NOT NULL DEFAULT '',
                state TEXT NOT NULL DEFAULT 'active',
                is_offline INTEGER NOT NULL DEFAULT 0,
                last_error TEXT NOT NULL DEFAULT ''
            );
        ");
        EnsureSourceSightingColumnsLocked(db);
        EnsureSchemaV2PlaceholderColumnsLocked(db);
        EnsureSchemaV2ExtensionColumnsAndIndexesLocked(db);
    }

    private static void EnsureSourceSightingColumnsLocked(IntPtr db)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var stmt = new SqliteStmtScope(db, "PRAGMA table_info(source_sighting);"))
        {
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                cols.Add(SqliteNative.ColText(stmt.Stmt, 1));
        }
        if (cols.Contains("msg_id") && cols.Contains("self_uin") && cols.Contains("elem_path"))
            return;
        SqliteNative.ExecOrThrow(db, @"
            DROP TABLE IF EXISTS source_sighting;
            DELETE FROM source_archive_file;
            CREATE TABLE source_sighting (
                sighting_key INTEGER PRIMARY KEY,
                md5 TEXT NOT NULL,
                qq INTEGER NOT NULL,
                grp INTEGER NOT NULL,
                time INTEGER NOT NULL,
                kind TEXT NOT NULL,
                actor INTEGER NOT NULL,
                msg_id TEXT NOT NULL DEFAULT '',
                file_size INTEGER NOT NULL DEFAULT 0,
                file_ext TEXT NOT NULL DEFAULT '',
                self_uin INTEGER NOT NULL DEFAULT 0,
                elem_path TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX idx_source_sighting_md5 ON source_sighting(md5);
            CREATE INDEX idx_source_sighting_grp ON source_sighting(grp);
            CREATE INDEX idx_source_sighting_qq_kind ON source_sighting(qq, kind, md5);
        ");
    }

    private static void EnsureSchemaV2PlaceholderColumnsLocked(IntPtr db)
    {
        var faCols = GetTableColumnsLocked(db, "file_analysis");
        EnsureColumnLocked(db, "file_analysis", faCols, "prm_state", "INTEGER NOT NULL DEFAULT -1");
        EnsureColumnLocked(db, "file_analysis", faCols, "prm_w", "INTEGER NOT NULL DEFAULT -1");
        EnsureColumnLocked(db, "file_analysis", faCols, "prm_h", "INTEGER NOT NULL DEFAULT -1");
        EnsureColumnLocked(db, "file_analysis", faCols, "prm_aw", "INTEGER NOT NULL DEFAULT -1");
        EnsureColumnLocked(db, "file_analysis", faCols, "prm_ah", "INTEGER NOT NULL DEFAULT -1");
        EnsureColumnLocked(db, "file_analysis", faCols, "prm_steps", "REAL");
        EnsureColumnLocked(db, "file_analysis", faCols, "prm_cfg", "REAL");
        EnsureColumnLocked(db, "file_analysis", faCols, "prm_seed", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnLocked(db, "file_analysis", faCols, "prm_sampler", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnLocked(db, "file_analysis", faCols, "prm_software", "TEXT NOT NULL DEFAULT ''");

        var liCols = GetTableColumnsLocked(db, "library_image");
        EnsureColumnLocked(db, "library_image", liCols, "ph_rule", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnLocked(db, "library_image", liCols, "ph_exc_rule", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnLocked(db, "library_image", liCols, "ph_ver", "INTEGER NOT NULL DEFAULT 0");

        SqliteNative.ExecOrThrow(db, @"
            CREATE INDEX IF NOT EXISTS idx_libimg_key_ph ON library_image(library_key, ph_rule, source);
            CREATE INDEX IF NOT EXISTS idx_libimg_key_phver ON library_image(library_key, ph_ver) WHERE source != 'none';
        ");
    }

    private static void EnsureSchemaV2ExtensionColumnsAndIndexesLocked(IntPtr db)
    {
        var fCols = GetTableColumnsLocked(db, "file");
        EnsureColumnLocked(db, "file", fCols, "st_dev", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnLocked(db, "file", fCols, "st_ino", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnLocked(db, "file", fCols, "row_rev", "INTEGER NOT NULL DEFAULT 1");

        var fpCols = GetTableColumnsLocked(db, "file_payload");
        EnsureColumnLocked(db, "file_payload", fpCols, "prompt_key", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnLocked(db, "file_payload", fpCols, "prompt_key_ver", "INTEGER NOT NULL DEFAULT 0");

        var faCols = GetTableColumnsLocked(db, "file_analysis");
        EnsureColumnLocked(db, "file_analysis", faCols, "prm_gen", "TEXT");
        EnsureColumnLocked(db, "file_analysis", faCols, "prm_gen_ver", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnLocked(db, "file_analysis", faCols, "tomato_meta_state", "INTEGER NOT NULL DEFAULT -1");
        EnsureColumnLocked(db, "file_analysis", faCols, "tomato_meta_src_mtime", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnLocked(db, "file_analysis", faCols, "tomato_meta_src_size", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnLocked(db, "file_analysis", faCols, "tomato_meta_model_ver", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnLocked(db, "file_analysis", faCols, "tomato_meta_src", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnLocked(db, "file_analysis", faCols, "tomato_meta_model", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnLocked(db, "file_analysis", faCols, "tomato_meta_family", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnLocked(db, "file_analysis", faCols, "tomato_meta_prompt", "TEXT NOT NULL DEFAULT ''");
        EnsureColumnLocked(db, "file_analysis", faCols, "recheck_algo_ver", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnLocked(db, "file_analysis", faCols, "recheck_mode", "INTEGER NOT NULL DEFAULT 0");

        var liCols = GetTableColumnsLocked(db, "library_image");
        EnsureColumnLocked(db, "library_image", liCols, "prm_gen", "TEXT");
        EnsureColumnLocked(db, "library_image", liCols, "prm_gen_ver", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnLocked(db, "library_image", liCols, "prompt_key", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnLocked(db, "library_image", liCols, "has_tomato_meta", "INTEGER NOT NULL DEFAULT 0");

        SqliteNative.ExecOrThrow(db, @"
            CREATE INDEX IF NOT EXISTS idx_file_dev_ino ON file(st_dev, st_ino) WHERE st_ino != 0;
            CREATE INDEX IF NOT EXISTS idx_file_ai_src_mver ON file(source, model_ver) WHERE source != 'none';
            CREATE INDEX IF NOT EXISTS idx_libimg_key_prompt_key ON library_image(library_key, prompt_key) WHERE prompt_key NOT IN (0, 1);
            CREATE INDEX IF NOT EXISTS idx_trash_item_status_exp ON trash_item(status, expires_at_ms);
            CREATE INDEX IF NOT EXISTS idx_trash_file_identity ON trash_file(file_id, st_dev, st_ino, mtime, size);
            CREATE INDEX IF NOT EXISTS idx_trash_file_trash_state ON trash_file(trash_id, state);
            CREATE INDEX IF NOT EXISTS idx_trash_file_path_state ON trash_file(path, state);
        ");
    }

    private static bool HasNonTrashV2SchemaLocked(IntPtr db)
    {
        if (!HasTableLocked(db, "file") || !HasTableLocked(db, "file_payload") ||
            !HasTableLocked(db, "file_analysis") || !HasTableLocked(db, "library_image"))
            return false;

        var fCols = GetTableColumnsLocked(db, "file");
        if (!fCols.Contains("st_dev") || !fCols.Contains("st_ino") || !fCols.Contains("row_rev"))
            return false;

        var fpCols = GetTableColumnsLocked(db, "file_payload");
        if (!fpCols.Contains("prompt_key") || !fpCols.Contains("prompt_key_ver"))
            return false;

        var faCols = GetTableColumnsLocked(db, "file_analysis");
        if (!faCols.Contains("prm_state") || !faCols.Contains("prm_gen") || !faCols.Contains("prm_gen_ver") ||
            !faCols.Contains("tomato_meta_state") || !faCols.Contains("tomato_meta_src_mtime") ||
            !faCols.Contains("tomato_meta_src_size") || !faCols.Contains("tomato_meta_model_ver") ||
            !faCols.Contains("tomato_meta_src") || !faCols.Contains("tomato_meta_model") ||
            !faCols.Contains("tomato_meta_family") || !faCols.Contains("tomato_meta_prompt") ||
            !faCols.Contains("recheck_algo_ver") || !faCols.Contains("recheck_mode"))
            return false;

        var liCols = GetTableColumnsLocked(db, "library_image");
        if (!liCols.Contains("ph_rule") || !liCols.Contains("ph_exc_rule") || !liCols.Contains("ph_ver") ||
            !liCols.Contains("prm_gen") || !liCols.Contains("prm_gen_ver") ||
            !liCols.Contains("prompt_key") || !liCols.Contains("has_tomato_meta"))
            return false;

        if (!HasTableLocked(db, "source_sighting"))
            return false;
        var ssCols = GetTableColumnsLocked(db, "source_sighting");
        if (!ssCols.Contains("msg_id") || !ssCols.Contains("self_uin") || !ssCols.Contains("elem_path"))
            return false;

        return true;
    }

    private static void TryReadSchemaExtVerLocked(IntPtr db, out int schemaExtVer, out bool hasTables)
    {
        schemaExtVer = 0;
        hasTables = false;
        using (var cntStmt = new SqliteStmtScope(db, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';"))
        {
            if (SqliteNative.Step(cntStmt.Stmt) == SqliteNative.Row)
                hasTables = SqliteNative.ColumnInt(cntStmt.Stmt, 0) > 0;
        }
        if (hasTables && HasTableLocked(db, "cache_meta"))
        {
            string raw = GetMetaTextLocked(db, "schema_ext_ver");
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out schemaExtVer);
        }
    }

    private static void VerifyWalCheckpointTruncateLocked(IntPtr db)
    {
        int busy = 1;
        int logFrames = -1;
        int checkpointed = -1;
        using (var stmt = new SqliteStmtScope(db, "PRAGMA wal_checkpoint(TRUNCATE);"))
        {
            int rc = SqliteNative.Step(stmt.Stmt);
            if (rc != SqliteNative.Row)
                throw new IOException($"SQLite 缓存升级至 v2 失败：无法执行 WAL 检查点（rc={rc}，{SqliteNative.ErrMsg(db)}）。请先关闭占用数据库的其他程序后重试。");
            busy = SqliteNative.ColumnInt(stmt.Stmt, 0);
            logFrames = SqliteNative.ColumnInt(stmt.Stmt, 1);
            checkpointed = SqliteNative.ColumnInt(stmt.Stmt, 2);
        }
        if (busy != 0 || checkpointed != logFrames)
        {
            throw new IOException(
                $"SQLite 缓存升级至 v2 失败：数据库正被其他进程占用，WAL 检查点未完成（busy={busy}, log={logFrames}, checkpointed={checkpointed}）。请先关闭占用数据库的其他程序后重试。");
        }
        string walPath = CacheDbPath + "-wal";
        if (File.Exists(walPath))
        {
            var walInfo = new FileInfo(walPath);
            if (walInfo.Exists && walInfo.Length > 0)
            {
                throw new IOException(
                    $"SQLite 缓存升级至 v2 失败：WAL 日志未能截断归零（残留 {walInfo.Length} 字节），可能仍有其他进程正在读取数据库。请先关闭占用数据库的其他程序后重试。");
            }
        }
    }

    private static void SqliteBackupToFileAtomicLocked(IntPtr sourceDb, string dstPath)
    {
        if (sourceDb == IntPtr.Zero || string.IsNullOrEmpty(dstPath))
            throw new IOException("升级前备份参数无效。");
        string dstDir = Path.GetDirectoryName(dstPath);
        if (string.IsNullOrEmpty(dstDir))
            throw new IOException("升级前备份目录无效：" + dstPath);

        if (PosixFs.TryLStat(dstPath, out var existingDst, out _))
        {
            if (existingDst.IsDirectory)
                throw new IOException("无法写入升级前备份：目标路径是一个目录：" + dstPath);
            if (existingDst.IsSymlink)
                throw new IOException("无法写入升级前备份：目标路径是一个符号链接：" + dstPath);
        }

        string tmpPath = dstPath + ".tmp." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N").Substring(0, 8);
        IntPtr destDb = IntPtr.Zero;
        IntPtr backup = IntPtr.Zero;
        bool renamed = false;
        try
        {
            int openRc = SqliteNative.OpenV2(tmpPath, out destDb, SqliteNative.OpenReadWriteCreateFullMutex, IntPtr.Zero);
            if (openRc != SqliteNative.Ok || destDb == IntPtr.Zero)
            {
                string msg = destDb != IntPtr.Zero ? SqliteNative.ErrMsg(destDb) : $"rc={openRc}";
                throw new IOException($"无法创建升级前备份临时文件（{msg}）：{tmpPath}");
            }
            backup = SqliteNative.BackupInit(destDb, "main", sourceDb, "main");
            if (backup == IntPtr.Zero)
                throw new IOException($"初始化 SQLite 备份失败：{SqliteNative.ErrMsg(destDb)}");

            int stepRc = SqliteNative.BackupStep(backup, -1);
            int finishRc = SqliteNative.BackupFinish(backup);
            backup = IntPtr.Zero;
            if (stepRc != SqliteNative.Done || finishRc != SqliteNative.Ok)
                throw new IOException($"执行 SQLite 升级前备份失败（stepRc={stepRc}, finishRc={finishRc}, {SqliteNative.ErrMsg(destDb)}）");

            int closeRc = SqliteNative.CloseV2(destDb);
            destDb = IntPtr.Zero;
            if (closeRc != SqliteNative.Ok)
                throw new IOException($"关闭升级前备份文件失败（rc={closeRc}）：{tmpPath}");

            PosixFs.FsyncFileOrThrow(tmpPath);
            PosixFs.RenameOrThrow(tmpPath, dstPath);
            renamed = true;
            PosixFs.FsyncDirectoryBestEffort(dstDir);
        }
        finally
        {
            if (backup != IntPtr.Zero) { try { SqliteNative.BackupFinish(backup); } catch { } }
            if (destDb != IntPtr.Zero) { try { SqliteNative.CloseV2(destDb); } catch { } }
            if (!renamed)
            {
                foreach (string suffix in new[] { "", "-journal", "-wal", "-shm" })
                {
                    try { if (File.Exists(tmpPath + suffix)) File.Delete(tmpPath + suffix); } catch { }
                }
            }
        }
    }

    private static void ApplyRuntimeConnectionPragmasLocked(IntPtr db)
    {
        SqliteNative.BusyTimeout(db, 5000);
        SqliteNative.ExecOrThrow(db, @"
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;
            PRAGMA cache_size = -32000;
            PRAGMA temp_store = MEMORY;
            PRAGMA mmap_size = 134217728;
        ");
    }

    private static void InitializeCacheDbOnStartupMac()
    {
        lock (_cacheFileLock)
        {
            EnsureCacheDbOpenedLocked();
        }
    }

    private static HashSet<string> GetTableColumnsLocked(IntPtr db, string tableName)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IntPtr stmt = SqliteNative.PrepareOrThrow(db, "PRAGMA table_info(" + tableName + ");");
        try
        {
            while (SqliteNative.Step(stmt) == SqliteNative.Row)
            {
                string name = SqliteNative.ColText(stmt, 1);
                if (!string.IsNullOrEmpty(name)) cols.Add(name);
            }
        }
        finally { SqliteNative.Finalize(stmt); }
        return cols;
    }

    private static void EnsureColumnLocked(IntPtr db, string tableName, HashSet<string> existingCols, string colName, string colDef)
    {
        if (existingCols.Contains(colName)) return;
        SqliteNative.ExecOrThrow(db, "ALTER TABLE " + tableName + " ADD COLUMN " + colName + " " + colDef + ";");
        existingCols.Add(colName);
    }

    private static long _sqliteSavepointSeq;

    private static void AssertCacheLockOrderMac()
    {
#if KOKOMI_HOST_TESTING
        if (System.Threading.Monitor.IsEntered(_srcLock))
            throw new InvalidOperationException("Lock inversion: _cacheFileLock / SQLite accessed while holding _srcLock.");
#endif
    }

    private static bool BeginSqliteTxOrSavepointLocked(IntPtr db, string prefix, out string savepointName)
    {
        if (SqliteNative.GetAutocommit(db) == 0)
        {
            long seq = System.Threading.Interlocked.Increment(ref _sqliteSavepointSeq);
            savepointName = "sp_" + prefix + "_" + seq.ToString(CultureInfo.InvariantCulture);
            SqliteNative.ExecOrThrow(db, "SAVEPOINT " + savepointName + ";");
            return true;
        }
        savepointName = null;
        SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
        return false;
    }

    private static void CommitSqliteTxOrSavepointLocked(IntPtr db, bool isSavepoint, string savepointName)
    {
        if (isSavepoint) SqliteNative.ExecOrThrow(db, "RELEASE SAVEPOINT " + savepointName + ";");
        else SqliteNative.ExecOrThrow(db, "COMMIT;");
    }

    private static void RollbackSqliteTxOrSavepointLocked(IntPtr db, bool isSavepoint, string savepointName)
    {
        if (isSavepoint)
        {
            try { SqliteNative.ExecOrThrow(db, "ROLLBACK TO SAVEPOINT " + savepointName + ";"); } catch { }
            try { SqliteNative.ExecOrThrow(db, "RELEASE SAVEPOINT " + savepointName + ";"); } catch { }
        }
        else
        {
            try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { }
        }
    }

    private static IntPtr EnsureCacheDbOpenedLocked()
    {
        AssertCacheLockOrderMac();
        if (_cacheDb != IntPtr.Zero && _cacheDbInitialized) return _cacheDb;
        bool dbExistedBeforeOpen = false;
        if (_cacheDb == IntPtr.Zero)
        {
            Directory.CreateDirectory(DataDir);
            try
            {
                var fi = new FileInfo(CacheDbPath);
                dbExistedBeforeOpen = fi.Exists && fi.Length > 0;
            }
            catch { dbExistedBeforeOpen = File.Exists(CacheDbPath); }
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
            SqliteNative.BusyTimeout(_cacheDb, 1500);
            TryReadSchemaExtVerLocked(_cacheDb, out int schemaExtVer, out bool hasTables);
            bool hasLegacyV1 = false;
            string schemaVer = "";

            if (!dbExistedBeforeOpen || !hasTables)
            {
                // Brand-new empty DB: initialize full v2 schema in a single transaction (no .pre-v2.bak needed).
                ApplyRuntimeConnectionPragmasLocked(_cacheDb);
                SqliteNative.ExecOrThrow(_cacheDb, "BEGIN IMMEDIATE;");
                bool committed = false;
                try
                {
                    SqliteNative.ExecOrThrow(_cacheDb, @"
                        CREATE TABLE IF NOT EXISTS cache_meta (
                            key TEXT PRIMARY KEY,
                            value TEXT NOT NULL
                        ) WITHOUT ROWID;");
                    EnsureSchemaV2TablesLocked(_cacheDb);
                    SetMetaTextLocked(_cacheDb, "schema_version", SchemaVersionV2);
                    SetMetaTextLocked(_cacheDb, "schema_ext_ver", SchemaExtVerV2.ToString(CultureInfo.InvariantCulture));
                    SqliteNative.ExecOrThrow(_cacheDb, "COMMIT;");
                    committed = true;
                }
                finally
                {
                    if (!committed) { try { SqliteNative.ExecOrThrow(_cacheDb, "ROLLBACK;"); } catch { } }
                }
            }
            else if (schemaExtVer < SchemaExtVerV2)
            {
                // Existing pre-v2 DB: fail-closed exclusive migration lock -> WAL checkpoint(TRUNCATE) ->
                // atomic SQLite online backup (.pre-v2.bak via temp + fsync + rename) ->
                // single transactional BEGIN IMMEDIATE ... COMMIT DDL + schema_ext_ver = 2.
                using var migLock = PosixFs.AcquireExclusiveFileLock(CacheMigrationLockPath, 1500);
                SqliteNative.ExecOrThrow(_cacheDb, "PRAGMA foreign_keys = ON;");
                VerifyWalCheckpointTruncateLocked(_cacheDb);
                SqliteBackupToFileAtomicLocked(_cacheDb, CachePreV2BackupPath);

                SqliteNative.ExecOrThrow(_cacheDb, "BEGIN IMMEDIATE;");
                bool committed = false;
                try
                {
                    SqliteNative.ExecOrThrow(_cacheDb, @"
                        CREATE TABLE IF NOT EXISTS cache_meta (
                            key TEXT PRIMARY KEY,
                            value TEXT NOT NULL
                        ) WITHOUT ROWID;");
                    schemaVer = GetMetaTextLocked(_cacheDb, "schema_version");
                    hasLegacyV1 = HasTableLocked(_cacheDb, "cache_entries");
                    EnsureSchemaV2TablesLocked(_cacheDb);
                    if (!hasLegacyV1 && schemaVer != SchemaVersionV2)
                        SetMetaTextLocked(_cacheDb, "schema_version", SchemaVersionV2);
                    SetMetaTextLocked(_cacheDb, "schema_ext_ver", SchemaExtVerV2.ToString(CultureInfo.InvariantCulture));

                    SqliteNative.ExecOrThrow(_cacheDb, "COMMIT;");
                    committed = true;
                }
                finally
                {
                    if (!committed) { try { SqliteNative.ExecOrThrow(_cacheDb, "ROLLBACK;"); } catch { } }
                }

                ApplyRuntimeConnectionPragmasLocked(_cacheDb);
                LogInfo($"SQLite 缓存已原子升级至 v2（schema_ext_ver={SchemaExtVerV2}），已创建升级前备份：{Path.GetFileName(CachePreV2BackupPath)}");
                if (hasLegacyV1 && schemaVer != SchemaVersionV2)
                    MigrateV1ToV2Locked(_cacheDb);
            }
            else
            {
                ApplyRuntimeConnectionPragmasLocked(_cacheDb);
                // Do NOT silently recreate dropped/corrupted trash_item/trash_file on an already-v2 DB;
                // InitializeTrashOnStartupMac() detects missing/corrupt trash tables and locks out (_trashBlocked=true).
                if (!HasNonTrashV2SchemaLocked(_cacheDb))
                {
                    SqliteNative.ExecOrThrow(_cacheDb, "BEGIN IMMEDIATE;");
                    bool committed = false;
                    try
                    {
                        EnsureSourceSightingColumnsLocked(_cacheDb);
                        EnsureSchemaV2PlaceholderColumnsLocked(_cacheDb);
                        EnsureSchemaV2ExtensionColumnsAndIndexesLocked(_cacheDb);
                        SqliteNative.ExecOrThrow(_cacheDb, "COMMIT;");
                        committed = true;
                    }
                    finally
                    {
                        if (!committed) { try { SqliteNative.ExecOrThrow(_cacheDb, "ROLLBACK;"); } catch { } }
                    }
                }
                schemaVer = GetMetaTextLocked(_cacheDb, "schema_version");
                hasLegacyV1 = HasTableLocked(_cacheDb, "cache_entries");
                if (hasLegacyV1 && schemaVer != SchemaVersionV2)
                    MigrateV1ToV2Locked(_cacheDb);
                else if (schemaVer != SchemaVersionV2)
                    SetMetaTextLocked(_cacheDb, "schema_version", SchemaVersionV2);
            }

            _cacheDbInitialized = true;
            MaybeMigrateJsonlToSqliteLocked(_cacheDb);
            EnsureTicket04IdentifierHygieneLocked(_cacheDb);
            EnsureTicket09TimelineAlignmentLocked(_cacheDb);

            if (!HasMetaFlagLocked(_cacheDb, "tsv_hydrated") && HasAnyFileLocked(_cacheDb) && HasAnyAnalysisTsvOnDisk())
            {
                SqliteNative.ExecOrThrow(_cacheDb, "BEGIN IMMEDIATE;");
                bool committed = false;
                try
                {
                    HydrateFileAnalysisFromTsvsLocked(_cacheDb);
                    SetMetaTextLocked(_cacheDb, "tsv_hydrated", "1");
                    SqliteNative.ExecOrThrow(_cacheDb, "COMMIT;");
                    committed = true;
                }
                finally
                {
                    if (!committed) { try { SqliteNative.ExecOrThrow(_cacheDb, "ROLLBACK;"); } catch { } }
                }
            }

            InitTransientIdFloorLocked(_cacheDb);
            return _cacheDb;
        }
        catch
        {
            CloseCacheDbLocked(skipCheckpoint: !_cacheDbInitialized);
            throw;
        }
    }

    private static void InitTransientIdFloorLocked(IntPtr db)
    {
        IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT COALESCE(MAX(id), 0) FROM library_image;");
        try
        {
            if (SqliteNative.Step(stmt) == SqliteNative.Row)
            {
                long maxId = SqliteNative.ColumnInt64(stmt, 0);
                int floor = (int)Math.Min(int.MaxValue - 100000, Math.Max(1000000000L, maxId + 10000L));
                int cur;
                do
                {
                    cur = System.Threading.Volatile.Read(ref _nextRecordId);
                    if (cur >= floor) break;
                } while (System.Threading.Interlocked.CompareExchange(ref _nextRecordId, floor, cur) != cur);
            }
        }
        finally { SqliteNative.Finalize(stmt); }
    }

    private static bool HasMetaFlagLocked(IntPtr db, string key)
    {
        return GetMetaTextLocked(db, key) == "1";
    }

    private static bool HasAnyFileLocked(IntPtr db)
    {
        IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT 1 FROM file LIMIT 1;");
        try { return SqliteNative.Step(stmt) == SqliteNative.Row; }
        finally { SqliteNative.Finalize(stmt); }
    }

    private static bool HasAnyAnalysisTsvOnDisk()
    {
        return File.Exists(AnimIndexPath) || File.Exists(TomatoIndexPath) || File.Exists(SimIndexPath);
    }

    private static void MigrateV1ToV2Locked(IntPtr db)
    {
        var sw = Stopwatch.StartNew();
        bool hasMd5Col = false;
        IntPtr infoStmt = SqliteNative.PrepareOrThrow(db, "PRAGMA table_info(cache_entries);");
        try
        {
            while (SqliteNative.Step(infoStmt) == SqliteNative.Row)
            {
                if (string.Equals(SqliteNative.ColText(infoStmt, 1), "md5", StringComparison.OrdinalIgnoreCase))
                {
                    hasMd5Col = true;
                    break;
                }
            }
        }
        finally { SqliteNative.Finalize(infoStmt); }

        string selectSql = hasMd5Col
            ? "SELECT path, mtime, size, cache_ver, model_ver, source, model, prompt, sender_qq, md5 FROM cache_entries;"
            : "SELECT path, mtime, size, cache_ver, model_ver, source, model, prompt, sender_qq, '' FROM cache_entries;";

        int migrated = 0;
        SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
        bool committed = false;
        IntPtr readStmt = IntPtr.Zero;
        IntPtr fileStmt = IntPtr.Zero;
        IntPtr payloadStmt = IntPtr.Zero;
        try
        {
            readStmt = SqliteNative.PrepareOrThrow(db, selectSql);
            fileStmt = PrepareUpsertFileLocked(db);
            payloadStmt = PrepareUpsertFilePayloadLocked(db);
            while (SqliteNative.Step(readStmt) == SqliteNative.Row)
            {
                string path = SqliteNative.ColText(readStmt, 0);
                if (string.IsNullOrEmpty(path)) continue;
                long mtime = SqliteNative.ColumnInt64(readStmt, 1);
                long size = SqliteNative.ColumnInt64(readStmt, 2);
                int cacheVer = SqliteNative.ColumnInt(readStmt, 3);
                int modelVer = SqliteNative.ColumnInt(readStmt, 4);
                string source = SqliteNative.ColText(readStmt, 5);
                if (string.IsNullOrEmpty(source)) source = "none";
                string model = SqliteNative.ColText(readStmt, 6);
                string prompt = SqliteNative.ColText(readStmt, 7);
                string senderQq = SqliteNative.ColText(readStmt, 8);
                string md5 = SqliteNative.ColText(readStmt, 9);
                if (string.IsNullOrEmpty(md5)) md5 = ExtractNtqqMd5Key(path);

                long fileId = UpsertFileAndPayloadLocked(db, fileStmt, payloadStmt, IntPtr.Zero, path, mtime, size, cacheVer, modelVer, source, model, prompt, senderQq, md5, null);
                migrated++;
            }
            SqliteNative.Finalize(readStmt); readStmt = IntPtr.Zero;
            SqliteNative.Finalize(fileStmt); fileStmt = IntPtr.Zero;
            SqliteNative.Finalize(payloadStmt); payloadStmt = IntPtr.Zero;

            HydrateFileAnalysisFromTsvsLocked(db);
            SetMetaTextLocked(db, "tsv_hydrated", "1");
            SqliteNative.ExecOrThrow(db, "DROP TABLE cache_entries;");
            SetMetaTextLocked(db, "schema_version", SchemaVersionV2);
            BumpMetaCounterLocked(db, "proj_file_ver");
            SqliteNative.ExecOrThrow(db, "COMMIT;");
            committed = true;
        }
        catch (Exception ex)
        {
            LogError("SQLite v1->v2 迁移失败", ex);
            throw;
        }
        finally
        {
            if (readStmt != IntPtr.Zero) SqliteNative.Finalize(readStmt);
            if (fileStmt != IntPtr.Zero) SqliteNative.Finalize(fileStmt);
            if (payloadStmt != IntPtr.Zero) SqliteNative.Finalize(payloadStmt);
            if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
        }
        LogInfo($"SQLite 缓存已无损迁移至 v2：{migrated} 条物理文件记录，耗时 {sw.ElapsedMilliseconds} ms");
    }

    private static void HydrateFileAnalysisFromTsvsLocked(IntPtr db)
    {
        var animMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (File.Exists(AnimIndexPath))
        {
            try
            {
                foreach (string line in File.ReadLines(AnimIndexPath, Encoding.UTF8))
                {
                    int t = line.LastIndexOf('\t');
                    if (t <= 0 || t != line.Length - 2) continue;
                    char c = line[t + 1];
                    if (c == 'g' || c == 'w' || c == '-') animMap[line.Substring(0, t)] = c.ToString();
                }
            }
            catch (Exception ex) { LogWarn("迁移读取动图索引失败：" + ex.Message); }
        }

        var tomatoMap = new Dictionary<string, (int State, int Dir, string Src)>(StringComparer.Ordinal);
        if (File.Exists(TomatoIndexPath))
        {
            try
            {
                foreach (string line in File.ReadLines(TomatoIndexPath, Encoding.UTF8))
                {
                    string[] parts = line.Split('\t');
                    if (parts.Length < 2 || parts[0].Length == 0) continue;
                    string flag = parts[1].Trim();
                    if (flag != "0" && flag != "1") continue;
                    string key = parts[0];
                    if (flag == "1")
                    {
                        int dir = 0; string srcFile = "";
                        if (parts.Length >= 4 && int.TryParse(parts[2], out dir) && (dir == 1 || dir == 2))
                            srcFile = parts[3].Trim();
                        tomatoMap[key] = (1, dir, srcFile);
                    }
                    else if (parts.Length >= 3 && parts[2].Trim() == "2")
                    {
                        tomatoMap[key] = (0, 0, "");
                    }
                    else
                    {
                        tomatoMap.Remove(key);
                    }
                }
            }
            catch (Exception ex) { LogWarn("迁移读取小番茄索引失败：" + ex.Message); }
        }

        var simMap = new Dictionary<string, (int State, ulong P, ulong D)>(StringComparer.Ordinal);
        if (File.Exists(SimIndexPath))
        {
            try
            {
                foreach (string line in File.ReadLines(SimIndexPath, Encoding.UTF8))
                {
                    string[] parts = line.Split('\t');
                    if (parts.Length < 2 || parts[0].Length < 3) continue;
                    if (parts[1] == "x") { simMap[parts[0]] = (0, 0, 0); continue; }
                    if (parts[1] == "-") { simMap.Remove(parts[0]); continue; }
                    if (parts.Length >= 3 &&
                        ulong.TryParse(parts[1], NumberStyles.HexNumber, null, out ulong p) &&
                        ulong.TryParse(parts[2], NumberStyles.HexNumber, null, out ulong d))
                    {
                        simMap[parts[0]] = (1, p, d);
                    }
                }
            }
            catch (Exception ex) { LogWarn("迁移读取相似图索引失败：" + ex.Message); }
        }

        if (animMap.Count == 0 && tomatoMap.Count == 0 && simMap.Count == 0) return;

        var rows = new List<(long FileId, long Mtime, long Size, string AnimKind, int TomatoState, int TomatoDir, string TomatoSrc, int SimState, ulong SimP, ulong SimD)>();
        IntPtr readStmt = SqliteNative.PrepareOrThrow(db, "SELECT file_id, path, mtime, size, qq_media_key FROM file;");
        try
        {
            while (SqliteNative.Step(readStmt) == SqliteNative.Row)
            {
                long fid = SqliteNative.ColumnInt64(readStmt, 0);
                string path = SqliteNative.ColText(readStmt, 1);
                long mtime = SqliteNative.ColumnInt64(readStmt, 2);
                long size = SqliteNative.ColumnInt64(readStmt, 3);
                string qqmk = SqliteNative.ColText(readStmt, 4);
                string k = PathKey(path) + "|" + mtime + "|" + size;

                bool any = false;
                string animKind = "";
                if (animMap.TryGetValue(k, out string ak)) { animKind = ak; any = true; }
                int tState = -1, tDir = 0; string tSrc = "";
                if (tomatoMap.TryGetValue(k, out var tm)) { tState = tm.State; tDir = tm.Dir; tSrc = tm.Src; any = true; }
                int sState = -1; ulong sP = 0, sD = 0;
                string simKey = !string.IsNullOrEmpty(qqmk) ? ("m:" + qqmk.ToLowerInvariant()) : ("p:" + k);
                if (simMap.TryGetValue(simKey, out var sm)) { sState = sm.State; sP = sm.P; sD = sm.D; any = true; }

                if (any) rows.Add((fid, mtime, size, animKind, tState, tDir, tSrc, sState, sP, sD));
            }
        }
        finally { SqliteNative.Finalize(readStmt); }

        if (rows.Count == 0) return;
        IntPtr upStmt = SqliteNative.PrepareOrThrow(db, @"
            INSERT INTO file_analysis(file_id, mtime, size, anim_kind, tomato_state, tomato_dir, tomato_src_path, sim_state, sim_p, sim_d)
            VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)
            ON CONFLICT(file_id) DO UPDATE SET
                mtime = excluded.mtime,
                size = excluded.size,
                anim_kind = CASE WHEN excluded.anim_kind != '' THEN excluded.anim_kind ELSE file_analysis.anim_kind END,
                tomato_state = CASE WHEN excluded.tomato_state >= 0 THEN excluded.tomato_state ELSE file_analysis.tomato_state END,
                tomato_dir = CASE WHEN excluded.tomato_state >= 0 THEN excluded.tomato_dir ELSE file_analysis.tomato_dir END,
                tomato_src_path = CASE WHEN excluded.tomato_state >= 0 THEN excluded.tomato_src_path ELSE file_analysis.tomato_src_path END,
                sim_state = CASE WHEN excluded.sim_state >= 0 THEN excluded.sim_state ELSE file_analysis.sim_state END,
                sim_p = CASE WHEN excluded.sim_state >= 0 THEN excluded.sim_p ELSE file_analysis.sim_p END,
                sim_d = CASE WHEN excluded.sim_state >= 0 THEN excluded.sim_d ELSE file_analysis.sim_d END;
        ");
        try
        {
            foreach (var r in rows)
            {
                SqliteNative.Reset(upStmt);
                SqliteNative.ClearBindings(upStmt);
                SqliteNative.BindInt64(upStmt, 1, r.FileId);
                SqliteNative.BindInt64(upStmt, 2, r.Mtime);
                SqliteNative.BindInt64(upStmt, 3, r.Size);
                SqliteNative.BindText(upStmt, 4, r.AnimKind);
                SqliteNative.BindInt(upStmt, 5, r.TomatoState);
                SqliteNative.BindInt(upStmt, 6, r.TomatoDir);
                SqliteNative.BindText(upStmt, 7, r.TomatoSrc);
                SqliteNative.BindInt(upStmt, 8, r.SimState);
                SqliteNative.BindInt64(upStmt, 9, unchecked((long)r.SimP));
                SqliteNative.BindInt64(upStmt, 10, unchecked((long)r.SimD));
                SqliteNative.StepDoneOrThrow(db, upStmt);
            }
        }
        finally { SqliteNative.Finalize(upStmt); }
    }

    private static void MarkJsonlMigratedInDbLocked(IntPtr db)
    {
        SetMetaTextLocked(db, "jsonl_migrated", "1");
    }

    private static string ComputeFileSha256HexMac(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
            using var sha = System.Security.Cryptography.SHA256.Create();
            byte[] hash = sha.ComputeHash(fs);
            var sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
        catch
        {
            return "";
        }
    }

    private static bool TryReadJsonlMigrationMarker(out long size, out long mtimeUtcTicks, out int version, out string sha256)
    {
        size = -1;
        mtimeUtcTicks = 0;
        version = 0;
        sha256 = "";
        try
        {
            if (!File.Exists(CacheJsonlMigratedMarkerPath)) return false;
            string text = File.ReadAllText(CacheJsonlMigratedMarkerPath, Encoding.UTF8);
            var obj = NewJson().DeserializeObject(text) as IDictionary<string, object>;
            if (obj == null) return false;
            if (!obj.TryGetValue("version", out object verObj) || verObj == null) return false;
            if (!obj.TryGetValue("size", out object sizeObj) || sizeObj == null) return false;
            if (!obj.TryGetValue("mtime_utc_ticks", out object ticksObj) || ticksObj == null) return false;
            version = Convert.ToInt32(verObj, CultureInfo.InvariantCulture);
            size = Convert.ToInt64(sizeObj, CultureInfo.InvariantCulture);
            mtimeUtcTicks = Convert.ToInt64(ticksObj, CultureInfo.InvariantCulture);
            if (obj.TryGetValue("sha256", out object shaObj) && shaObj != null)
                sha256 = Convert.ToString(shaObj, CultureInfo.InvariantCulture) ?? "";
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
        if (!TryReadJsonlMigrationMarker(out long markerSize, out long markerTicks, out _, out string markerSha256)) return false;
        try
        {
            var fi = new FileInfo(candidatePath);
            if (fi.Length != markerSize) return false;
            if (fi.LastWriteTimeUtc.Ticks == markerTicks) return true;
            if (!string.IsNullOrEmpty(markerSha256))
            {
                string actualSha = ComputeFileSha256HexMac(candidatePath);
                if (!string.IsNullOrEmpty(actualSha) && string.Equals(actualSha, markerSha256, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteJsonlMigrationMarker(string sourcePath, long size, long mtimeUtcTicks, string sha256, int migratedRows)
    {
        try
        {
            var payload = new Dictionary<string, object>
            {
                { "version", JsonlMigrationMarkerVersion },
                { "source_path", sourcePath },
                { "size", size },
                { "mtime_utc_ticks", mtimeUtcTicks },
                { "sha256", sha256 ?? "" },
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
        if (HasAnyFileLocked(db)) return;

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
        string sourceSha256 = "";
        bool hasSourceStat = false;
        try
        {
            var fi = new FileInfo(loadPath);
            if (fi.Exists)
            {
                sourceSize = fi.Length;
                sourceTicks = fi.LastWriteTimeUtc.Ticks;
                sourceSha256 = ComputeFileSha256HexMac(loadPath);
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
        IntPtr fileStmt = IntPtr.Zero;
        IntPtr payloadStmt = IntPtr.Zero;
        try
        {
            fileStmt = PrepareUpsertFileLocked(db);
            payloadStmt = PrepareUpsertFilePayloadLocked(db);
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
                    UpsertFileAndPayloadLocked(db, fileStmt, payloadStmt, IntPtr.Zero, ce.p, ce.t, ce.s, ce.v, ce.mv, ce.src, ce.mdl, ce.pr, ce.qq, null, null);
                    migrated++;
                }
            }
            HydrateFileAnalysisFromTsvsLocked(db);
            MarkJsonlMigratedInDbLocked(db);
            SetMetaTextLocked(db, "tsv_hydrated", "1");
            SetMetaTextLocked(db, "schema_version", SchemaVersionV2);
            BumpMetaCounterLocked(db, "proj_file_ver");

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
            if (fileStmt != IntPtr.Zero) SqliteNative.Finalize(fileStmt);
            if (payloadStmt != IntPtr.Zero) SqliteNative.Finalize(payloadStmt);
            if (!committed)
            {
                try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { }
            }
        }
        if (committed)
        {
            if (hasSourceStat) WriteJsonlMigrationMarker(loadPath, sourceSize, sourceTicks, sourceSha256, migrated);
            LogInfo($"JSONL 缓存已无损迁移至 SQLite v2：{migrated} 行写入（原 {lines} 行{(fallback > 0 ? "，兜底解析 " + fallback : "")}{(bad > 0 ? "，跳过损坏 " + bad : "")}），耗时 {sw.ElapsedMilliseconds} ms");
            GC.Collect(2, GCCollectionMode.Optimized, false);
        }
    }

    private static IntPtr PrepareUpsertFileLocked(IntPtr db)
    {
        return SqliteNative.PrepareOrThrow(db, @"
            INSERT INTO file(
                path, dir_path, root_kind, account_id, mtime, size, cache_ver, model_ver,
                source, model, family, display_hint, origin_tag, qq_media_key, content_md5, sender_qq, chat_time,
                st_dev, st_ino
            )
            VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19)
            ON CONFLICT(path) DO UPDATE SET
                dir_path = excluded.dir_path,
                root_kind = excluded.root_kind,
                account_id = CASE WHEN excluded.account_id != '' THEN excluded.account_id ELSE file.account_id END,
                mtime = excluded.mtime,
                size = excluded.size,
                cache_ver = excluded.cache_ver,
                model_ver = excluded.model_ver,
                source = excluded.source,
                model = excluded.model,
                family = excluded.family,
                display_hint = excluded.display_hint,
                origin_tag = excluded.origin_tag,
                qq_media_key = excluded.qq_media_key,
                content_md5 = CASE
                    WHEN excluded.content_md5 != '' THEN excluded.content_md5
                    WHEN file.mtime = excluded.mtime AND file.size = excluded.size
                         AND (file.st_ino = 0 OR excluded.st_ino = 0 OR (file.st_dev = excluded.st_dev AND file.st_ino = excluded.st_ino))
                    THEN file.content_md5
                    ELSE ''
                END,
                sender_qq = CASE WHEN excluded.sender_qq != '' THEN excluded.sender_qq ELSE file.sender_qq END,
                chat_time = CASE WHEN excluded.chat_time > 0 THEN excluded.chat_time ELSE file.chat_time END,
                st_dev = CASE WHEN excluded.st_ino != 0 THEN excluded.st_dev ELSE file.st_dev END,
                st_ino = CASE WHEN excluded.st_ino != 0 THEN excluded.st_ino ELSE file.st_ino END,
                row_rev = file.row_rev + 1
            RETURNING file_id;
        ");
    }

    private static IntPtr PrepareUpsertFilePayloadLocked(IntPtr db)
    {
        return SqliteNative.PrepareOrThrow(db, @"
            INSERT INTO file_payload(file_id, prompt, prompt_lower, neg_start)
            VALUES (?1, ?2, ?3, ?4)
            ON CONFLICT(file_id) DO UPDATE SET
                prompt = excluded.prompt,
                prompt_lower = excluded.prompt_lower,
                neg_start = excluded.neg_start;
        ");
    }

    private static IntPtr PrepareDeleteStaleAnalysisLocked(IntPtr db)
    {
        return SqliteNative.PrepareOrThrow(db, "DELETE FROM file_analysis WHERE file_id = ?1 AND (mtime != ?2 OR size != ?3);");
    }

    private static long UpsertFileAndPayloadLocked(
        IntPtr db, IntPtr fileStmt, IntPtr payloadStmt, IntPtr staleAnalysisStmt,
        string path, long mtime, long size, int cacheVer, int modelVer,
        string source, string model, string prompt, string senderQq,
        string explicitMd5, IReadOnlyList<AccountDescriptor> accounts,
        long stDev = 0, long stIno = 0, bool resolveIdentityFromDisk = false)
    {
        if (stIno == 0 && resolveIdentityFromDisk && PosixFs.TryLStat(path, out var st, out _) && st.IsRegularFile)
        {
            stDev = st.Dev;
            stIno = st.Ino;
        }
        bool identityChanged = false;
        if (staleAnalysisStmt != IntPtr.Zero && stIno != 0)
        {
            using var prevStmt = new SqliteStmtScope(db, "SELECT st_dev, st_ino FROM file WHERE path = ?1 LIMIT 1;");
            SqliteNative.BindText(prevStmt.Stmt, 1, path);
            if (SqliteNative.Step(prevStmt.Stmt) == SqliteNative.Row)
            {
                long prevDev = SqliteNative.ColumnInt64(prevStmt.Stmt, 0);
                long prevIno = SqliteNative.ColumnInt64(prevStmt.Stmt, 1);
                if (prevIno != 0 && (prevDev != stDev || prevIno != stIno))
                    identityChanged = true;
            }
        }
        string src = string.IsNullOrEmpty(source) ? "none" : source;
        string mdl = model ?? "";
        string fam = ComputeFamilyMac(src, mdl);
        string qqmk = !string.IsNullOrEmpty(explicitMd5) ? explicitMd5.ToLowerInvariant() : ExtractNtqqMd5Key(path);
        string dirPath = ComputeDirPathMac(path);
        string rootKind = ComputeRootKindMac(path);
        string acctId = ResolveAccountIdForPath(path, accounts);
        long displayHint = ComputeDisplayHintMac(path, mtime);
        string originTag = GetOriginTag(path);

        SqliteNative.Reset(fileStmt);
        SqliteNative.ClearBindings(fileStmt);
        SqliteNative.BindText(fileStmt, 1, path);
        SqliteNative.BindText(fileStmt, 2, dirPath);
        SqliteNative.BindText(fileStmt, 3, rootKind);
        SqliteNative.BindText(fileStmt, 4, acctId);
        SqliteNative.BindInt64(fileStmt, 5, mtime);
        SqliteNative.BindInt64(fileStmt, 6, size);
        SqliteNative.BindInt(fileStmt, 7, cacheVer);
        SqliteNative.BindInt(fileStmt, 8, modelVer);
        SqliteNative.BindText(fileStmt, 9, src);
        SqliteNative.BindText(fileStmt, 10, mdl);
        SqliteNative.BindText(fileStmt, 11, fam);
        SqliteNative.BindInt64(fileStmt, 12, displayHint);
        SqliteNative.BindText(fileStmt, 13, originTag);
        SqliteNative.BindText(fileStmt, 14, qqmk);
        SqliteNative.BindText(fileStmt, 15, "");
        SqliteNative.BindText(fileStmt, 16, senderQq ?? "");
        SqliteNative.BindInt64(fileStmt, 17, 0);
        SqliteNative.BindInt64(fileStmt, 18, stDev);
        SqliteNative.BindInt64(fileStmt, 19, stIno);
        long fileId = SqliteNative.StepRowInt64OrThrow(db, fileStmt);
        SqliteNative.Reset(fileStmt);

        string pr = prompt ?? "";
        string prLow = BuildSearchLower(pr, out int negStart);
        SqliteNative.Reset(payloadStmt);
        SqliteNative.ClearBindings(payloadStmt);
        SqliteNative.BindInt64(payloadStmt, 1, fileId);
        SqliteNative.BindText(payloadStmt, 2, pr);
        SqliteNative.BindText(payloadStmt, 3, prLow);
        SqliteNative.BindInt(payloadStmt, 4, negStart);
        SqliteNative.StepDoneOrThrow(db, payloadStmt);

        if (identityChanged)
        {
            using var delAnalysis = new SqliteStmtScope(db, "DELETE FROM file_analysis WHERE file_id = ?1;");
            SqliteNative.BindInt64(delAnalysis.Stmt, 1, fileId);
            SqliteNative.StepDoneOrThrow(db, delAnalysis.Stmt);
        }
        else if (staleAnalysisStmt != IntPtr.Zero)
        {
            SqliteNative.Reset(staleAnalysisStmt);
            SqliteNative.ClearBindings(staleAnalysisStmt);
            SqliteNative.BindInt64(staleAnalysisStmt, 1, fileId);
            SqliteNative.BindInt64(staleAnalysisStmt, 2, mtime);
            SqliteNative.BindInt64(staleAnalysisStmt, 3, size);
            SqliteNative.StepDoneOrThrow(db, staleAnalysisStmt);
        }
        if (cacheVer >= CacheVerNoStealth + MetaAlgoStep)
        {
            int recMode = IsStealthExtension(path) ? NoneMode(cacheVer) : CacheVerNoStealth;
            using var rcStmt = new SqliteStmtScope(db, @"
                INSERT INTO file_analysis(file_id, mtime, size, recheck_algo_ver, recheck_mode)
                VALUES (?1, ?2, ?3, ?4, ?5)
                ON CONFLICT(file_id) DO UPDATE SET
                    mtime = excluded.mtime,
                    size = excluded.size,
                    recheck_algo_ver = excluded.recheck_algo_ver,
                    recheck_mode = excluded.recheck_mode;");
            SqliteNative.BindInt64(rcStmt.Stmt, 1, fileId);
            SqliteNative.BindInt64(rcStmt.Stmt, 2, mtime);
            SqliteNative.BindInt64(rcStmt.Stmt, 3, size);
            SqliteNative.BindInt(rcStmt.Stmt, 4, MetaRecheckVer);
            SqliteNative.BindInt(rcStmt.Stmt, 5, recMode);
            SqliteNative.StepDoneOrThrow(db, rcStmt.Stmt);
        }
        return fileId;
    }

    private static void CloseCacheDbLocked(bool skipCheckpoint = false)
    {
        if (_cacheDb == IntPtr.Zero) return;
        if (!skipCheckpoint)
        {
            try
            {
                SqliteNative.WalCheckpointV2(_cacheDb, IntPtr.Zero, SqliteNative.CheckpointTruncate, out _, out _);
            }
            catch { }
        }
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
            qq = qq.Length == 0 ? "" : string.Intern(qq),
            stDev = SqliteNative.ColumnInt64(stmt, 9),
            stIno = SqliteNative.ColumnInt64(stmt, 10)
        };
    }

    private static bool HasAnyCacheEntryInBoundsLocked(IntPtr db, string prefix, string upper, bool recursive)
    {
        string checkSql = recursive
            ? "SELECT 1 FROM file WHERE path >= ?1 AND path < ?2 LIMIT 1;"
            : "SELECT path FROM file WHERE path >= ?1 AND path < ?2;";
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

    private static bool SqliteHasFilePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT 1 FROM file WHERE path = ?1 LIMIT 1;");
            try
            {
                SqliteNative.BindText(stmt, 1, path);
                return SqliteNative.Step(stmt) == SqliteNative.Row;
            }
            finally { SqliteNative.Finalize(stmt); }
        }
    }

    private static bool SqliteTryGetEntryLocked(IntPtr db, string path, out CacheEntry ce)
    {
        ce = null;
        IntPtr stmt = SqliteNative.PrepareOrThrow(db, @"
            SELECT f.path, f.mtime, f.size, f.cache_ver, f.model_ver, f.source, f.model, COALESCE(fp.prompt, ''), f.sender_qq, f.st_dev, f.st_ino
            FROM file f
            LEFT JOIN file_payload fp ON fp.file_id = f.file_id
            WHERE f.path = ?1
            LIMIT 1;");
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
            IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT path FROM file WHERE path >= ?1 AND path < ?2;");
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

    private sealed class DirEnumResultMac
    {
        public string FullPath = "";
        public string NormDir = "";
        public bool Completed;
        public bool Denied;
        public List<DiskFileEntry> Files = new();
        public bool SeenInDb;
        public bool SkippedUnchanged;
        public int SkippedFileCount;
        public long DirMtime;
        public bool HasSubdirs;
        public int SnapTargetCacheVer;
        public int SnapModelVer;
        public bool HadStaleRefresh;
        public bool HadMembershipDelta;
    }

    private struct DirSnapshotRowMac
    {
        public long DirMtime;
        public int TargetCacheVer;
        public int ModelVer;
        public int FileCount;
        public bool HasSubdirs;
    }

    private static void InvalidateDirSnapshotsLocked(IntPtr db, IEnumerable<string> dirPaths)
    {
        if (dirPaths == null) return;
        var unique = new HashSet<string>(PathComparer);
        foreach (string d in dirPaths)
        {
            if (!string.IsNullOrEmpty(d)) unique.Add(d);
        }
        if (unique.Count == 0) return;
        using var stmt = new SqliteStmtScope(db, "DELETE FROM dir_snapshot WHERE dir_path = ?1;");
        foreach (string dir in unique)
        {
            SqliteNative.Reset(stmt.Stmt);
            SqliteNative.ClearBindings(stmt.Stmt);
            SqliteNative.BindText(stmt.Stmt, 1, dir);
            SqliteNative.StepDoneOrThrow(db, stmt.Stmt);
        }
    }

    private static void SqliteLoadDirStateUnderRootMac(
        string rootFolder,
        bool recursive,
        out Dictionary<string, DirSnapshotRowMac> snapshots,
        out Dictionary<string, int> dbCountsByDir)
    {
        SqliteLoadDirStateUnderRootMac(rootFolder, recursive, true, out snapshots, out dbCountsByDir);
    }

    private static void SqliteLoadDirStateUnderRootMac(
        string rootFolder,
        bool recursive,
        bool loadDbCounts,
        out Dictionary<string, DirSnapshotRowMac> snapshots,
        out Dictionary<string, int> dbCountsByDir)
    {
        snapshots = new Dictionary<string, DirSnapshotRowMac>(PathComparer);
        dbCountsByDir = loadDbCounts ? new Dictionary<string, int>(PathComparer) : null;
        if (string.IsNullOrEmpty(rootFolder)) return;

        string normRoot = NormalizeTrimmedDirMac(NormDir(rootFolder));
        PrefixBounds(rootFolder, out string prefix, out string upper);

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            using (var s1 = new SqliteStmtScope(db,
                "SELECT dir_path, dir_mtime, target_cache_ver, model_ver, file_count, has_subdirs FROM dir_snapshot WHERE dir_path = ?1;"))
            {
                SqliteNative.BindText(s1.Stmt, 1, normRoot);
                while (SqliteNative.Step(s1.Stmt) == SqliteNative.Row)
                {
                    snapshots[SqliteNative.ColText(s1.Stmt, 0)] = new DirSnapshotRowMac
                    {
                        DirMtime = SqliteNative.ColumnInt64(s1.Stmt, 1),
                        TargetCacheVer = SqliteNative.ColumnInt(s1.Stmt, 2),
                        ModelVer = SqliteNative.ColumnInt(s1.Stmt, 3),
                        FileCount = SqliteNative.ColumnInt(s1.Stmt, 4),
                        HasSubdirs = SqliteNative.ColumnInt(s1.Stmt, 5) != 0
                    };
                }
            }
            if (recursive)
            {
                using var s2 = new SqliteStmtScope(db,
                    "SELECT dir_path, dir_mtime, target_cache_ver, model_ver, file_count, has_subdirs FROM dir_snapshot WHERE dir_path >= ?1 AND dir_path < ?2;");
                SqliteNative.BindText(s2.Stmt, 1, prefix);
                SqliteNative.BindText(s2.Stmt, 2, upper);
                while (SqliteNative.Step(s2.Stmt) == SqliteNative.Row)
                {
                    snapshots[SqliteNative.ColText(s2.Stmt, 0)] = new DirSnapshotRowMac
                    {
                        DirMtime = SqliteNative.ColumnInt64(s2.Stmt, 1),
                        TargetCacheVer = SqliteNative.ColumnInt(s2.Stmt, 2),
                        ModelVer = SqliteNative.ColumnInt(s2.Stmt, 3),
                        FileCount = SqliteNative.ColumnInt(s2.Stmt, 4),
                        HasSubdirs = SqliteNative.ColumnInt(s2.Stmt, 5) != 0
                    };
                }
            }

            if (loadDbCounts)
            {
                using (var c1 = new SqliteStmtScope(db, "SELECT COUNT(*) FROM file WHERE dir_path = ?1;"))
                {
                    SqliteNative.BindText(c1.Stmt, 1, normRoot);
                    if (SqliteNative.Step(c1.Stmt) == SqliteNative.Row)
                    {
                        int cnt = SqliteNative.ColumnInt(c1.Stmt, 0);
                        if (cnt > 0) dbCountsByDir[normRoot] = cnt;
                    }
                }
                if (recursive)
                {
                    using var c2 = new SqliteStmtScope(db,
                        "SELECT dir_path, COUNT(*) FROM file WHERE dir_path >= ?1 AND dir_path < ?2 GROUP BY dir_path;");
                    SqliteNative.BindText(c2.Stmt, 1, prefix);
                    SqliteNative.BindText(c2.Stmt, 2, upper);
                    while (SqliteNative.Step(c2.Stmt) == SqliteNative.Row)
                    {
                        dbCountsByDir[SqliteNative.ColText(c2.Stmt, 0)] = SqliteNative.ColumnInt(c2.Stmt, 1);
                    }
                }
            }
        }
    }

    private static void SqliteSaveDirSnapshotsMac(
        IReadOnlyList<(string DirPath, long DirMtime, int TargetCacheVer, int ModelVer, int FileCount, bool HasSubdirs)> upserts,
        IReadOnlyList<string> deleteDirPaths)
    {
        bool hasUpserts = upserts != null && upserts.Count > 0;
        bool hasDeletes = deleteDirPaths != null && deleteDirPaths.Count > 0;
        if (!hasUpserts && !hasDeletes) return;

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            try
            {
                if (hasDeletes)
                    InvalidateDirSnapshotsLocked(db, deleteDirPaths);
                if (hasUpserts)
                {
                    using var upStmt = new SqliteStmtScope(db, @"
                        INSERT INTO dir_snapshot(dir_path, dir_mtime, target_cache_ver, model_ver, file_count, has_subdirs)
                        VALUES (?1, ?2, ?3, ?4, ?5, ?6)
                        ON CONFLICT(dir_path) DO UPDATE SET
                            dir_mtime = excluded.dir_mtime,
                            target_cache_ver = excluded.target_cache_ver,
                            model_ver = excluded.model_ver,
                            file_count = excluded.file_count,
                            has_subdirs = excluded.has_subdirs;");
                    for (int i = 0; i < upserts.Count; i++)
                    {
                        var u = upserts[i];
                        if (string.IsNullOrEmpty(u.DirPath)) continue;
                        SqliteNative.Reset(upStmt.Stmt);
                        SqliteNative.ClearBindings(upStmt.Stmt);
                        SqliteNative.BindText(upStmt.Stmt, 1, u.DirPath);
                        SqliteNative.BindInt64(upStmt.Stmt, 2, u.DirMtime);
                        SqliteNative.BindInt(upStmt.Stmt, 3, u.TargetCacheVer);
                        SqliteNative.BindInt(upStmt.Stmt, 4, u.ModelVer);
                        SqliteNative.BindInt(upStmt.Stmt, 5, u.FileCount);
                        SqliteNative.BindInt(upStmt.Stmt, 6, u.HasSubdirs ? 1 : 0);
                        SqliteNative.StepDoneOrThrow(db, upStmt.Stmt);
                    }
                }
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
            }
            catch (Exception ex)
            {
                LogError("保存目录快照失败", ex);
            }
            finally
            {
                if (!committed)
                {
                    try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { }
                }
            }
        }
    }

    private static bool IsDirUnderFailedPrefixesMac(string dirPath, List<(string Prefix, string Trimmed)> failedBounds)
    {
        if (failedBounds == null || failedBounds.Count == 0 || string.IsNullOrEmpty(dirPath)) return false;
        for (int i = 0; i < failedBounds.Count; i++)
        {
            var fb = failedBounds[i];
            if (string.Equals(dirPath, fb.Trimmed, PathComparison) || dirPath.StartsWith(fb.Prefix, PathComparison))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Single-pass ordered streaming diff over covering index idx_file_dir_cover
    /// (dir_path, path, mtime, size, cache_ver, model_ver, source), without touching file table rows or file_payload.
    /// </summary>
    private static void SqliteDiffRootStreamingMac(
        string rootFolder,
        bool recursive,
        List<DirEnumResultMac> diskDirs,
        List<string> failedDirPrefixes,
        int targetCacheVer,
        List<DiskFileEntry> toParseEntries,
        Dictionary<int, CacheEntry> oldAiHits,
        List<string> deletedPaths,
        ref bool anyVisibleDelta,
        ref int cacheHits)
    {
        long ignoredStatCount = 0;
        SqliteDiffRootStreamingMac(rootFolder, recursive, diskDirs, failedDirPrefixes, targetCacheVer,
            toParseEntries, oldAiHits, deletedPaths, ref anyVisibleDelta, ref cacheHits, null, ref ignoredStatCount);
    }

    private static void SqliteDiffRootStreamingMac(
        string rootFolder,
        bool recursive,
        List<DirEnumResultMac> diskDirs,
        List<string> failedDirPrefixes,
        int targetCacheVer,
        List<DiskFileEntry> toParseEntries,
        Dictionary<int, CacheEntry> oldAiHits,
        List<string> deletedPaths,
        ref bool anyVisibleDelta,
        ref int cacheHits,
        HashSet<int> cachedNoneIndices,
        ref long statCount)
    {
        if (string.IsNullOrEmpty(rootFolder)) return;
        string normRoot = NormalizeTrimmedDirMac(NormDir(rootFolder));
        bool anySkipped = false;
        var diskByDir = new Dictionary<string, DirEnumResultMac>(diskDirs != null ? diskDirs.Count : 0, PathComparer);
        if (diskDirs != null)
        {
            for (int i = 0; i < diskDirs.Count; i++)
            {
                var d = diskDirs[i];
                if (d == null) continue;
                if (d.SkippedUnchanged) anySkipped = true;
                if (!string.IsNullOrEmpty(d.NormDir))
                    diskByDir[d.NormDir] = d;
            }
        }

        List<(string Prefix, string Trimmed)> failedBounds = null;
        if (failedDirPrefixes != null && failedDirPrefixes.Count > 0)
        {
            failedBounds = new List<(string Prefix, string Trimmed)>(failedDirPrefixes.Count);
            for (int i = 0; i < failedDirPrefixes.Count; i++)
            {
                string fp = failedDirPrefixes[i];
                if (string.IsNullOrEmpty(fp)) continue;
                failedBounds.Add((fp, NormalizeTrimmedDirMac(fp)));
            }
        }

        var needOldAi = new List<(int OutIdx, string Path)>();
        var identityBackfills = new List<(string Path, long Dev, long Ino, long Mtime, long Size)>();
        var skippedDirsByPath = anySkipped ? new Dictionary<string, DirEnumResultMac>(PathComparer) : null;
        if (anySkipped && diskDirs != null)
        {
            for (int i = 0; i < diskDirs.Count; i++)
            {
                var d = diskDirs[i];
                if (d != null && d.SkippedUnchanged && !string.IsNullOrEmpty(d.NormDir))
                    skippedDirsByPath[d.NormDir] = d;
            }
        }
        bool localDelta = anyVisibleDelta;
        int localHits = cacheHits;
        long localStatCount = statCount;

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();

            void StreamQuery(IntPtr stmt)
            {
                string curDir = null;
                DirEnumResultMac curDisk = null;
                bool curProtected = false;
                Dictionary<string, int> curIndex = null;
                bool[] curMatched = null;

                void FlushCurrentDir()
                {
                    if (curDisk == null || !curDisk.Completed || curIndex == null) return;
                    var files = curDisk.Files;
                    for (int i = 0; i < files.Count; i++)
                    {
                        if (!curMatched[i])
                        {
                            toParseEntries.Add(files[i]);
                            localDelta = true;
                        }
                    }
                }

                while (SqliteNative.Step(stmt) == SqliteNative.Row)
                {
                    string dir = SqliteNative.ColText(stmt, 0);
                    if (!string.Equals(dir, curDir, PathComparison))
                    {
                        FlushCurrentDir();
                        curDir = dir;
                        curIndex = null;
                        curMatched = null;
                        curProtected = false;
                        if (diskByDir.TryGetValue(dir, out curDisk))
                        {
                            curDisk.SeenInDb = true;
                            if (!curDisk.Completed)
                            {
                                curProtected = true;
                            }
                            else if (curDisk.Files.Count > 0)
                            {
                                var files = curDisk.Files;
                                curIndex = new Dictionary<string, int>(files.Count, PathComparer);
                                for (int i = 0; i < files.Count; i++) curIndex[files[i].FullPath] = i;
                                curMatched = new bool[files.Count];
                            }
                        }
                        else
                        {
                            curProtected = IsDirUnderFailedPrefixesMac(dir, failedBounds);
                        }
                    }

                    if (curProtected) continue;
                    string p = SqliteNative.ColText(stmt, 1);
                    if (curDisk == null || curDisk.Files.Count == 0)
                    {
                        deletedPaths.Add(p);
                        localDelta = true;
                        continue;
                    }
                    if (!curIndex.TryGetValue(p, out int idx))
                    {
                        deletedPaths.Add(p);
                        localDelta = true;
                        continue;
                    }
                    curMatched[idx] = true;
                    var df = curDisk.Files[idx];
                    long cachedTicks = SqliteNative.ColumnInt64(stmt, 2);
                    long cachedSize = SqliteNative.ColumnInt64(stmt, 3);
                    int cachedVer = SqliteNative.ColumnInt(stmt, 4);
                    int cachedModelVer = SqliteNative.ColumnInt(stmt, 5);
                    string src = SqliteNative.ColText(stmt, 6);
                    if (string.IsNullOrEmpty(src)) src = "none";
                    long cachedDev = SqliteNative.ColumnInt64(stmt, 7);
                    long cachedIno = SqliteNative.ColumnInt64(stmt, 8);
                    bool identitySwapped = cachedIno != 0 && df.StIno != 0 && (cachedDev != df.StDev || cachedIno != df.StIno);

                    if (!identitySwapped && IsCacheHitValues(p, cachedTicks, cachedSize, cachedVer, cachedModelVer, src, df.Ticks, df.Size, targetCacheVer))
                    {
                        localHits++;
                        if (cachedIno == 0 && df.StIno != 0)
                            identityBackfills.Add((p, df.StDev, df.StIno, df.Ticks, df.Size));
                    }
                    else
                    {
                        int outIdx = toParseEntries.Count;
                        toParseEntries.Add(df);
                        if (!identitySwapped && src == "none")
                            cachedNoneIndices?.Add(outIdx);
                        if (!identitySwapped && cachedTicks == df.Ticks && cachedSize == df.Size && src != "none")
                            needOldAi.Add((outIdx, p));
                        localDelta = true;
                    }
                }
                FlushCurrentDir();
            }

            if (!anySkipped)
            {
                using (var directStmt = new SqliteStmtScope(db,
                    "SELECT dir_path, path, mtime, size, cache_ver, model_ver, source, st_dev, st_ino FROM file WHERE dir_path = ?1;"))
                {
                    SqliteNative.BindText(directStmt.Stmt, 1, normRoot);
                    StreamQuery(directStmt.Stmt);
                }

                if (recursive)
                {
                    PrefixBounds(rootFolder, out string prefix, out string upper);
                    using (var subStmt = new SqliteStmtScope(db,
                        "SELECT dir_path, path, mtime, size, cache_ver, model_ver, source, st_dev, st_ino FROM file WHERE dir_path >= ?1 AND dir_path < ?2 ORDER BY dir_path;"))
                    {
                        SqliteNative.BindText(subStmt.Stmt, 1, prefix);
                        SqliteNative.BindText(subStmt.Stmt, 2, upper);
                        StreamQuery(subStmt.Stmt);
                    }
                }
            }
            else
            {
                if (diskDirs != null)
                {
                    using var dirStmt = new SqliteStmtScope(db,
                        "SELECT dir_path, path, mtime, size, cache_ver, model_ver, source, st_dev, st_ino FROM file WHERE dir_path = ?1;");
                    for (int i = 0; i < diskDirs.Count; i++)
                    {
                        var dr = diskDirs[i];
                        if (dr == null) continue;
                        if (dr.SkippedUnchanged)
                        {
                            localHits += dr.SkippedFileCount;
                            dr.SeenInDb = true;
                            continue;
                        }
                        if (!dr.Completed)
                        {
                            dr.SeenInDb = true;
                            continue;
                        }
                        SqliteNative.Reset(dirStmt.Stmt);
                        SqliteNative.ClearBindings(dirStmt.Stmt);
                        SqliteNative.BindText(dirStmt.Stmt, 1, dr.NormDir);
                        StreamQuery(dirStmt.Stmt);
                    }
                }

                var missingDbDirs = new List<string>();
                using (var chkRootStmt = new SqliteStmtScope(db, "SELECT 1 FROM file WHERE dir_path = ?1 LIMIT 1;"))
                {
                    SqliteNative.BindText(chkRootStmt.Stmt, 1, normRoot);
                    if (SqliteNative.Step(chkRootStmt.Stmt) == SqliteNative.Row)
                    {
                        if (!diskByDir.ContainsKey(normRoot) && !IsDirUnderFailedPrefixesMac(normRoot, failedBounds))
                            missingDbDirs.Add(normRoot);
                    }
                }
                if (recursive)
                {
                    PrefixBounds(rootFolder, out string prefix, out string upper);
                    using var distinctDirStmt = new SqliteStmtScope(db,
                        "SELECT DISTINCT dir_path FROM file WHERE dir_path >= ?1 AND dir_path < ?2;");
                    SqliteNative.BindText(distinctDirStmt.Stmt, 1, prefix);
                    SqliteNative.BindText(distinctDirStmt.Stmt, 2, upper);
                    while (SqliteNative.Step(distinctDirStmt.Stmt) == SqliteNative.Row)
                    {
                        string dbDir = SqliteNative.ColText(distinctDirStmt.Stmt, 0);
                        if (!diskByDir.ContainsKey(dbDir) && !IsDirUnderFailedPrefixesMac(dbDir, failedBounds))
                            missingDbDirs.Add(dbDir);
                    }
                }
                if (missingDbDirs.Count > 0)
                {
                    using var delDirStmt = new SqliteStmtScope(db, "SELECT path FROM file WHERE dir_path = ?1;");
                    for (int i = 0; i < missingDbDirs.Count; i++)
                    {
                        SqliteNative.Reset(delDirStmt.Stmt);
                        SqliteNative.ClearBindings(delDirStmt.Stmt);
                        SqliteNative.BindText(delDirStmt.Stmt, 1, missingDbDirs[i]);
                        while (SqliteNative.Step(delDirStmt.Stmt) == SqliteNative.Row)
                        {
                            deletedPaths.Add(SqliteNative.ColText(delDirStmt.Stmt, 0));
                            localDelta = true;
                        }
                    }
                }

                // Decoupled dir_snapshot: targeted stale non-'none' AI query for skipped directories using idx_file_ai_src_mver.
                if (skippedDirsByPath != null && skippedDirsByPath.Count > 0)
                {
                    var distinctAiSources = new List<string>();
                    using (var srcStmt = new SqliteStmtScope(db, "SELECT DISTINCT source FROM file WHERE source != 'none';"))
                    {
                        while (SqliteNative.Step(srcStmt.Stmt) == SqliteNative.Row)
                        {
                            string aiSrc = SqliteNative.ColText(srcStmt.Stmt, 0);
                            if (!string.IsNullOrEmpty(aiSrc) && !string.Equals(aiSrc, "none", StringComparison.Ordinal))
                                distinctAiSources.Add(aiSrc);
                        }
                    }
                    if (distinctAiSources.Count > 0)
                    {
                        using var staleAiStmt = new SqliteStmtScope(db,
                            "SELECT dir_path, path, mtime, size, st_dev, st_ino FROM file WHERE source = ?1 AND model_ver < ?2;");
                        for (int i = 0; i < distinctAiSources.Count; i++)
                        {
                            string aiSrc = distinctAiSources[i];
                            int reqMv = RequiredModelVerForSource(aiSrc);
                            SqliteNative.Reset(staleAiStmt.Stmt);
                            SqliteNative.ClearBindings(staleAiStmt.Stmt);
                            SqliteNative.BindText(staleAiStmt.Stmt, 1, aiSrc);
                            SqliteNative.BindInt(staleAiStmt.Stmt, 2, reqMv);
                            while (SqliteNative.Step(staleAiStmt.Stmt) == SqliteNative.Row)
                            {
                                string dPath = SqliteNative.ColText(staleAiStmt.Stmt, 0);
                                if (!skippedDirsByPath.TryGetValue(dPath, out var dr)) continue;
                                string fPath = SqliteNative.ColText(staleAiStmt.Stmt, 1);
                                long cachedTicks = SqliteNative.ColumnInt64(staleAiStmt.Stmt, 2);
                                long cachedSize = SqliteNative.ColumnInt64(staleAiStmt.Stmt, 3);
                                long cachedDev = SqliteNative.ColumnInt64(staleAiStmt.Stmt, 4);
                                long cachedIno = SqliteNative.ColumnInt64(staleAiStmt.Stmt, 5);
                                localStatCount++;
                                if (PosixFs.TryLStat(fPath, out var st, out _) && st.IsRegularFile)
                                {
                                    if (localHits > 0) localHits--;
                                    int outIdx = toParseEntries.Count;
                                    toParseEntries.Add(new DiskFileEntry(fPath, st.MtimeTicks, st.Size, st.Dev, st.Ino));
                                    bool swapped = cachedIno != 0 && (cachedDev != st.Dev || cachedIno != st.Ino);
                                    if (!swapped && cachedTicks == st.MtimeTicks && cachedSize == st.Size)
                                        needOldAi.Add((outIdx, fPath));
                                    dr.HadStaleRefresh = true;
                                    localDelta = true;
                                }
                                else
                                {
                                    if (localHits > 0) localHits--;
                                    deletedPaths.Add(fPath);
                                    dr.HadMembershipDelta = true;
                                    localDelta = true;
                                }
                            }
                        }
                    }

                    // If user explicitly raised stealth mode (e.g. fast_alpha_only: true -> false), target only stale PNG 'none' rows in those skipped dirs.
                    using var stealthStmt = new SqliteStmtScope(db,
                        "SELECT path, cache_ver FROM file WHERE dir_path = ?1 AND source = 'none';");
                    foreach (var kv in skippedDirsByPath)
                    {
                        var dr = kv.Value;
                        if (dr.SnapTargetCacheVer >= targetCacheVer) continue;
                        SqliteNative.Reset(stealthStmt.Stmt);
                        SqliteNative.ClearBindings(stealthStmt.Stmt);
                        SqliteNative.BindText(stealthStmt.Stmt, 1, dr.NormDir);
                        while (SqliteNative.Step(stealthStmt.Stmt) == SqliteNative.Row)
                        {
                            string fPath = SqliteNative.ColText(stealthStmt.Stmt, 0);
                            if (!IsStealthExtension(fPath)) continue;
                            int cachedVer = SqliteNative.ColumnInt(stealthStmt.Stmt, 1);
                            if (NoneMode(cachedVer) >= targetCacheVer) continue;
                            localStatCount++;
                            if (PosixFs.TryLStat(fPath, out var st, out _) && st.IsRegularFile)
                            {
                                if (localHits > 0) localHits--;
                                int outIdx = toParseEntries.Count;
                                toParseEntries.Add(new DiskFileEntry(fPath, st.MtimeTicks, st.Size, st.Dev, st.Ino));
                                cachedNoneIndices?.Add(outIdx);
                                dr.HadStaleRefresh = true;
                                localDelta = true;
                            }
                            else
                            {
                                if (localHits > 0) localHits--;
                                deletedPaths.Add(fPath);
                                dr.HadMembershipDelta = true;
                                localDelta = true;
                            }
                        }
                    }
                }
            }

            if (needOldAi.Count > 0)
            {
                for (int i = 0; i < needOldAi.Count; i++)
                {
                    var item = needOldAi[i];
                    if (SqliteTryGetEntryLocked(db, item.Path, out CacheEntry oldCe))
                        oldAiHits[item.OutIdx] = oldCe;
                }
            }

            if (identityBackfills.Count > 0)
            {
                SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
                bool bfCommitted = false;
                try
                {
                    using var bfStmt = new SqliteStmtScope(db,
                        "UPDATE file SET st_dev = ?1, st_ino = ?2, row_rev = row_rev + 1 WHERE path = ?3 AND st_ino = 0 AND mtime = ?4 AND size = ?5;");
                    for (int i = 0; i < identityBackfills.Count; i++)
                    {
                        var bf = identityBackfills[i];
                        SqliteNative.Reset(bfStmt.Stmt);
                        SqliteNative.ClearBindings(bfStmt.Stmt);
                        SqliteNative.BindInt64(bfStmt.Stmt, 1, bf.Dev);
                        SqliteNative.BindInt64(bfStmt.Stmt, 2, bf.Ino);
                        SqliteNative.BindText(bfStmt.Stmt, 3, bf.Path);
                        SqliteNative.BindInt64(bfStmt.Stmt, 4, bf.Mtime);
                        SqliteNative.BindInt64(bfStmt.Stmt, 5, bf.Size);
                        SqliteNative.StepDoneOrThrow(db, bfStmt.Stmt);
                    }
                    SqliteNative.ExecOrThrow(db, "COMMIT;");
                    bfCommitted = true;
                }
                finally
                {
                    if (!bfCommitted) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
                }
            }
        }

        if (diskDirs != null)
        {
            for (int i = 0; i < diskDirs.Count; i++)
            {
                var d = diskDirs[i];
                if (d != null && !d.SkippedUnchanged && !d.SeenInDb && d.Completed && d.Files.Count > 0)
                {
                    toParseEntries.AddRange(d.Files);
                    localDelta = true;
                }
            }
        }

        anyVisibleDelta = localDelta;
        cacheHits = localHits;
        statCount = localStatCount;
    }

    private static void SqliteUpsertEntries(IEnumerable<CacheEntry> entries, IReadOnlyList<AccountDescriptor> accounts = null)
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
            IntPtr fileStmt = IntPtr.Zero;
            IntPtr payloadStmt = IntPtr.Zero;
            IntPtr staleStmt = IntPtr.Zero;
            try
            {
                fileStmt = PrepareUpsertFileLocked(db);
                payloadStmt = PrepareUpsertFilePayloadLocked(db);
                staleStmt = PrepareDeleteStaleAnalysisLocked(db);
                var dirtyDirs = new HashSet<string>(PathComparer);
                foreach (var ce in list)
                {
                    UpsertFileAndPayloadLocked(db, fileStmt, payloadStmt, staleStmt, ce.p, ce.t, ce.s, ce.v, ce.mv, ce.src, ce.mdl, ce.pr, ce.qq, null, accounts, ce.stDev, ce.stIno, resolveIdentityFromDisk: true);
                    string dp = ComputeDirPathMac(ce.p);
                    if (!string.IsNullOrEmpty(dp)) dirtyDirs.Add(dp);
                }
                InvalidateDirSnapshotsLocked(db, dirtyDirs);
                BumpMetaCounterLocked(db, "proj_file_ver");
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
            }
            catch (Exception ex)
            {
                LogError("写入 SQLite 缓存失败", ex);
            }
            finally
            {
                if (fileStmt != IntPtr.Zero) SqliteNative.Finalize(fileStmt);
                if (payloadStmt != IntPtr.Zero) SqliteNative.Finalize(payloadStmt);
                if (staleStmt != IntPtr.Zero) SqliteNative.Finalize(staleStmt);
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
                    var dirtyDirs = new HashSet<string>(PathComparer);
                    stmt = SqliteNative.PrepareOrThrow(db, "DELETE FROM file WHERE path = ?1;");
                    foreach (string p in list)
                    {
                        SqliteNative.Reset(stmt);
                        SqliteNative.ClearBindings(stmt);
                        SqliteNative.BindText(stmt, 1, p);
                        SqliteNative.StepDoneOrThrow(db, stmt);
                        totalDeleted += SqliteNative.Changes(db);
                        string dp = ComputeDirPathMac(p);
                        if (!string.IsNullOrEmpty(dp)) dirtyDirs.Add(dp);
                    }
                    InvalidateDirSnapshotsLocked(db, dirtyDirs);
                    SqliteNative.ExecOrThrow(db,
                        "DELETE FROM library_image WHERE NOT EXISTS (SELECT 1 FROM library_image_member m WHERE m.library_image_id = library_image.id);");
                }
                if (clearRoots.Count > 0)
                {
                    rootStmt = SqliteNative.PrepareOrThrow(db, "DELETE FROM cache_meta WHERE key = ?1;");
                    using var snapClearStmt = new SqliteStmtScope(db,
                        "DELETE FROM dir_snapshot WHERE dir_path = ?1 OR (dir_path >= ?2 AND dir_path < ?3);");
                    foreach (string nr in clearRoots)
                    {
                        SqliteNative.Reset(rootStmt);
                        SqliteNative.ClearBindings(rootStmt);
                        SqliteNative.BindText(rootStmt, 1, "root_scanned:" + nr);
                        SqliteNative.StepDoneOrThrow(db, rootStmt);

                        string normDir = NormalizeTrimmedDirMac(nr);
                        PrefixBounds(nr, out string sPrefix, out string sUpper);
                        SqliteNative.Reset(snapClearStmt.Stmt);
                        SqliteNative.ClearBindings(snapClearStmt.Stmt);
                        SqliteNative.BindText(snapClearStmt.Stmt, 1, normDir);
                        SqliteNative.BindText(snapClearStmt.Stmt, 2, sPrefix);
                        SqliteNative.BindText(snapClearStmt.Stmt, 3, sUpper);
                        SqliteNative.StepDoneOrThrow(db, snapClearStmt.Stmt);
                    }
                }
                BumpMetaCounterLocked(db, "proj_file_ver");
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
                InvalidateMacRecordCache();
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
            IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT path FROM file WHERE qq_media_key = ?1 AND qq_media_key != '';");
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

    private static Dictionary<string, int> SqliteCountByImmediateSubdir(string baseDir)
    {
        var indexed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(baseDir)) return indexed;
        PrefixBounds(baseDir, out string prefix, out string upper);
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT path FROM file WHERE path >= ?1 AND path < ?2;");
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
                "SELECT path, size, qq_media_key FROM file WHERE qq_media_key != '' AND path >= ?1 AND path < ?2;");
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

    private static void SqliteForEachGlobalCandidate(Action<long, string, long, long, string, string, int, ulong, ulong> visitor)
    {
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            IntPtr stmt = SqliteNative.PrepareOrThrow(db, $@"
                SELECT f.file_id, f.path, f.mtime, f.size, f.source, f.qq_media_key,
                       COALESCE(fa.sim_state, -1), COALESCE(fa.sim_p, 0), COALESCE(fa.sim_d, 0)
                FROM file f
                LEFT JOIN file_analysis fa ON fa.file_id = f.file_id AND fa.mtime = f.mtime AND fa.size = f.size
                WHERE {ActiveTrashExcludeFileSql("f")};");
            try
            {
                while (SqliteNative.Step(stmt) == SqliteNative.Row)
                {
                    visitor(
                        SqliteNative.ColumnInt64(stmt, 0),
                        SqliteNative.ColText(stmt, 1),
                        SqliteNative.ColumnInt64(stmt, 2),
                        SqliteNative.ColumnInt64(stmt, 3),
                        SqliteNative.ColText(stmt, 4),
                        SqliteNative.ColText(stmt, 5),
                        SqliteNative.ColumnInt(stmt, 6),
                        unchecked((ulong)SqliteNative.ColumnInt64(stmt, 7)),
                        unchecked((ulong)SqliteNative.ColumnInt64(stmt, 8)));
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
                "SELECT path, mtime, size, qq_media_key FROM file WHERE path >= ?1 AND path < ?2;");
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
                IntPtr md5Stmt = SqliteNative.PrepareOrThrow(db, "SELECT path FROM file WHERE qq_media_key = ?1 AND qq_media_key != '';");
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

    private static void EnsureTicket04IdentifierHygieneLocked(IntPtr db)
        {
            if (HasMetaFlagLocked(db, "t4_id_hygiene_v1")) return;
            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            try
            {
                int fixedFiles = 0;
                if (HasAnyFileLocked(db))
                {
                    var updates = new List<(long FileId, string RootKind, string OriginTag, string QqMediaKey, long DisplayHint)>();
                    using (var sel = new SqliteStmtScope(db,
                        "SELECT file_id, path, mtime, root_kind, origin_tag, qq_media_key, display_hint FROM file;"))
                    {
                        while (SqliteNative.Step(sel.Stmt) == SqliteNative.Row)
                        {
                            long fid = SqliteNative.ColumnInt64(sel.Stmt, 0);
                            string p = SqliteNative.ColText(sel.Stmt, 1);
                            long mtime = SqliteNative.ColumnInt64(sel.Stmt, 2);
                            string oldRk = SqliteNative.ColText(sel.Stmt, 3);
                            string oldOt = SqliteNative.ColText(sel.Stmt, 4);
                            string oldMk = SqliteNative.ColText(sel.Stmt, 5);
                            long oldDh = SqliteNative.ColumnInt64(sel.Stmt, 6);

                            string newRk = ComputeRootKindMac(p);
                            string newOt = GetOriginTag(p);
                            string newMk = ExtractNtqqMd5Key(p);
                            long newDh = ComputeDisplayHintMac(p, mtime);
                            if (newRk != oldRk || newOt != oldOt || newMk != oldMk || newDh != oldDh)
                                updates.Add((fid, newRk, newOt, newMk, newDh));
                        }
                    }
                    if (updates.Count > 0)
                    {
                        using var upd = new SqliteStmtScope(db,
                            "UPDATE file SET root_kind = ?1, origin_tag = ?2, qq_media_key = ?3, display_hint = ?4, row_rev = row_rev + 1 WHERE file_id = ?5;");
                        foreach (var u in updates)
                        {
                            SqliteNative.Reset(upd.Stmt);
                            SqliteNative.ClearBindings(upd.Stmt);
                            SqliteNative.BindText(upd.Stmt, 1, u.RootKind);
                            SqliteNative.BindText(upd.Stmt, 2, u.OriginTag);
                            SqliteNative.BindText(upd.Stmt, 3, u.QqMediaKey);
                            SqliteNative.BindInt64(upd.Stmt, 4, u.DisplayHint);
                            SqliteNative.BindInt64(upd.Stmt, 5, u.FileId);
                            SqliteNative.StepDoneOrThrow(db, upd.Stmt);
                        }
                        fixedFiles = updates.Count;
                    }
                }
                if (fixedFiles > 0)
                {
                    // Re-project libraries that may have stored stale UUID qq_media_key or non-QQ origin/date tags
                    SqliteNative.ExecOrThrow(db, "DELETE FROM library_image;");
                }
                SetMetaTextLocked(db, "t4_id_hygiene_v1", "1");
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
            }
            finally
            {
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }
        }

    private static void EnsureTicket09TimelineAlignmentLocked(IntPtr db)
    {
        if (HasMetaFlagLocked(db, "t9_timeline_align_v1")) return;
        SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
        bool committed = false;
        try
        {
            bool hasFiles = HasAnyFileLocked(db);
            if (hasFiles)
            {
                var updates = new List<(long FileId, long DisplayHint)>();
                using (var sel = new SqliteStmtScope(db,
                    "SELECT file_id, path, mtime, display_hint FROM file WHERE root_kind = 'pic' OR display_hint > 0;"))
                {
                    while (SqliteNative.Step(sel.Stmt) == SqliteNative.Row)
                    {
                        long fid = SqliteNative.ColumnInt64(sel.Stmt, 0);
                        string p = SqliteNative.ColText(sel.Stmt, 1);
                        long mtime = SqliteNative.ColumnInt64(sel.Stmt, 2);
                        long oldDh = SqliteNative.ColumnInt64(sel.Stmt, 3);
                        long newDh = ComputeDisplayHintMac(p, mtime);
                        if (newDh != oldDh)
                            updates.Add((fid, newDh));
                    }
                }
                if (updates.Count > 0)
                {
                    using var upd = new SqliteStmtScope(db, "UPDATE file SET display_hint = ?1, row_rev = row_rev + 1 WHERE file_id = ?2;");
                    foreach (var u in updates)
                    {
                        SqliteNative.Reset(upd.Stmt);
                        SqliteNative.ClearBindings(upd.Stmt);
                        SqliteNative.BindInt64(upd.Stmt, 1, u.DisplayHint);
                        SqliteNative.BindInt64(upd.Stmt, 2, u.FileId);
                        SqliteNative.StepDoneOrThrow(db, upd.Stmt);
                    }
                }
                SqliteNative.ExecOrThrow(db, "DELETE FROM library_image;");
                SqliteNative.ExecOrThrow(db, "DELETE FROM cache_meta WHERE key LIKE 'proj_sources_sig:%';");
            }
            SetMetaTextLocked(db, "t9_timeline_align_v1", "1");
            SqliteNative.ExecOrThrow(db, "COMMIT;");
            committed = true;
        }
        finally
        {
            if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
        }
    }

        private static void SqlitePlanVirtualPurge(string libraryId, List<string> roots, out int projectionCount, out int underlyingFilesCount)
        {
            projectionCount = 0;
            underlyingFilesCount = 0;
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                if (!string.IsNullOrEmpty(libraryId))
                {
                    string prefix = "v3|lib=" + libraryId + "|";
                    using var stmt = new SqliteStmtScope(db, "SELECT COUNT(*) FROM library_image WHERE substr(library_key, 1, ?2) = ?1;");
                    SqliteNative.BindText(stmt.Stmt, 1, prefix);
                    SqliteNative.BindInt(stmt.Stmt, 2, prefix.Length);
                    if (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                        projectionCount = SqliteNative.ColumnInt(stmt.Stmt, 0);
                }
                if (roots != null && roots.Count > 0)
                {
                    var seenIds = new HashSet<long>();
                    using var fStmt = new SqliteStmtScope(db, "SELECT file_id FROM file WHERE path >= ?1 AND path < ?2;");
                    foreach (string nr in NormalizeDistinctRoots(roots))
                    {
                        PrefixBounds(nr, out string prefix, out string upper);
                        SqliteNative.Reset(fStmt.Stmt);
                        SqliteNative.ClearBindings(fStmt.Stmt);
                        SqliteNative.BindText(fStmt.Stmt, 1, prefix);
                        SqliteNative.BindText(fStmt.Stmt, 2, upper);
                        while (SqliteNative.Step(fStmt.Stmt) == SqliteNative.Row)
                            seenIds.Add(SqliteNative.ColumnInt64(fStmt.Stmt, 0));
                    }
                    underlyingFilesCount = seenIds.Count;
                }
            }
        }

        private static bool SqliteDeleteVirtualProjection(string libraryId, out int removedCount)
        {
            removedCount = 0;
            if (string.IsNullOrEmpty(libraryId)) return true;
            try
            {
                lock (_cacheFileLock)
                {
                    IntPtr db = EnsureCacheDbOpenedLocked();
                    string prefix = "v3|lib=" + libraryId + "|";
                    SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
                    bool committed = false;
                    try
                    {
                        using (var cntStmt = new SqliteStmtScope(db, "SELECT COUNT(*) FROM library_image WHERE substr(library_key, 1, ?2) = ?1;"))
                        {
                            SqliteNative.BindText(cntStmt.Stmt, 1, prefix);
                            SqliteNative.BindInt(cntStmt.Stmt, 2, prefix.Length);
                            if (SqliteNative.Step(cntStmt.Stmt) == SqliteNative.Row)
                                removedCount = SqliteNative.ColumnInt(cntStmt.Stmt, 0);
                        }
                        using (var delStmt = new SqliteStmtScope(db, "DELETE FROM library_image WHERE substr(library_key, 1, ?2) = ?1;"))
                        {
                            SqliteNative.BindText(delStmt.Stmt, 1, prefix);
                            SqliteNative.BindInt(delStmt.Stmt, 2, prefix.Length);
                            SqliteNative.StepDoneOrThrow(db, delStmt.Stmt);
                        }
                        using (var metaStmt = new SqliteStmtScope(db, "DELETE FROM cache_meta WHERE instr(key, ?1) > 0;"))
                        {
                            SqliteNative.BindText(metaStmt.Stmt, 1, ":" + prefix);
                            SqliteNative.StepDoneOrThrow(db, metaStmt.Stmt);
                        }
                        SqliteNative.ExecOrThrow(db, "COMMIT;");
                        committed = true;
                    }
                    finally
                    {
                        if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                LogError("删除虚拟图库 SQLite 投影失败", ex);
                return false;
            }
        }

        private static void SqliteMarkRootsScannedMac(IEnumerable<string> roots)
        {
            if (roots == null) return;
            var normRoots = NormalizeDistinctRoots(roots);
            if (normRoots.Count == 0) return;
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
                bool committed = false;
                try
                {
                    foreach (string nr in normRoots)
                        SetMetaTextLocked(db, "root_scanned:" + nr, "1");
                    SqliteNative.ExecOrThrow(db, "COMMIT;");
                    committed = true;
                }
                finally
                {
                    if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
                }
            }
        }

        private static void PersistContentMd5UpdatesLocked(IntPtr db, IReadOnlyList<(long FileId, string ContentMd5)> updates)
        {
            if (updates == null || updates.Count == 0) return;
            using var stmt = new SqliteStmtScope(db, "UPDATE file SET content_md5 = ?1, row_rev = row_rev + 1 WHERE file_id = ?2;");
            for (int i = 0; i < updates.Count; i++)
            {
                SqliteNative.Reset(stmt.Stmt);
                SqliteNative.ClearBindings(stmt.Stmt);
                SqliteNative.BindText(stmt.Stmt, 1, updates[i].ContentMd5 ?? "");
                SqliteNative.BindInt64(stmt.Stmt, 2, updates[i].FileId);
                SqliteNative.StepDoneOrThrow(db, stmt.Stmt);
            }
        }

        // ---------- Ticket 05: SQLite Indexed qq_map & image_sources + Incremental Analysis Helpers ----------
        private static int _macSourceArchiveGen = 0;
        private static int _macDeferSourceSqliteSync = 0;

        private static void BeginMacDeferredSourceSqliteSync()
        {
            System.Threading.Interlocked.Increment(ref _macDeferSourceSqliteSync);
        }

        private static void EndMacDeferredSourceSqliteSync()
        {
            int rem = System.Threading.Interlocked.Decrement(ref _macDeferSourceSqliteSync);
            if (rem < 0)
                System.Threading.Interlocked.CompareExchange(ref _macDeferSourceSqliteSync, 0, rem);
        }

        private static bool SqliteIsTsvHydratedMac()
        {
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                return HasMetaFlagLocked(db, "tsv_hydrated");
            }
        }

        private static void SqliteEnsureTsvHydratedOnceMac()
        {
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                if (HasMetaFlagLocked(db, "tsv_hydrated") || !HasAnyFileLocked(db) || !HasAnyAnalysisTsvOnDisk())
                    return;
                SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
                bool committed = false;
                try
                {
                    HydrateFileAnalysisFromTsvsLocked(db);
                    SetMetaTextLocked(db, "tsv_hydrated", "1");
                    SqliteNative.ExecOrThrow(db, "COMMIT;");
                    committed = true;
                }
                finally
                {
                    if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
                }
            }
        }

        private static void SqliteInvalidateQqMapFileMac(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return;
            string full;
            try { full = Path.GetFullPath(filePath); } catch { full = filePath; }
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
                bool committed = false;
                try
                {
                    using var stmt = new SqliteStmtScope(db, "DELETE FROM qq_map_file WHERE file_path = ?1;");
                    SqliteNative.BindText(stmt.Stmt, 1, full);
                    SqliteNative.StepDoneOrThrow(db, stmt.Stmt);
                    SqliteNative.ExecOrThrow(db, "COMMIT;");
                    committed = true;
                }
                finally
                {
                    if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
                }
            }
        }

        private static Dictionary<string, string> SqliteLoadQqMapForKeysMac(IReadOnlyList<string> candidates, HashSet<string> wantKeys, out bool anyFailed)
        {
            anyFailed = false;
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (candidates == null || candidates.Count == 0) return result;
            if (wantKeys != null && wantKeys.Count == 0) return result;

            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                return SqliteLoadQqMapForKeysLocked(db, candidates, wantKeys, out anyFailed);
            }
        }

        private static void SqliteEnsureQqMapSyncedLocked(IntPtr db, IReadOnlyList<string> candidates, out Dictionary<string, int> rankByPath, out bool anyFailed)
        {
            anyFailed = false;
            rankByPath = new Dictionary<string, int>(candidates != null ? candidates.Count : 0, PathComparer);
            if (candidates == null || candidates.Count == 0) return;

            for (int i = 0; i < candidates.Count; i++)
            {
                string p = candidates[i];
                if (string.IsNullOrEmpty(p)) continue;
                rankByPath[p] = i;

                long curMtime = 0, curSize = -1;
                try
                {
                    var fi = new FileInfo(p);
                    if (!fi.Exists) continue;
                    curMtime = fi.LastWriteTimeUtc.Ticks;
                    curSize = fi.Length;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    anyFailed = true;
                    LogWarn("读取 QQ 映射表失败 " + p + "：" + ex.Message);
                    continue;
                }

                bool synced = false;
                using (var chk = new SqliteStmtScope(db, "SELECT mtime, size FROM qq_map_file WHERE file_path = ?1 LIMIT 1;"))
                {
                    SqliteNative.BindText(chk.Stmt, 1, p);
                    if (SqliteNative.Step(chk.Stmt) == SqliteNative.Row)
                    {
                        long dbMtime = SqliteNative.ColumnInt64(chk.Stmt, 0);
                        long dbSize = SqliteNative.ColumnInt64(chk.Stmt, 1);
                        if (dbMtime == curMtime && dbSize == curSize) synced = true;
                    }
                }
                if (synced) continue;

                var sw = Stopwatch.StartNew();
                FileStream fs = null;
                try
                {
                    // Open BEFORE starting a SQLite transaction so chmod 000 / lock fails immediately without mutating DB.
                    fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    anyFailed = true;
                    LogWarn("读取 QQ 映射表失败 " + p + "：" + ex.Message);
                    continue;
                }

                bool txStarted = false;
                bool useSavepoint = false;
                string savepointName = null;
                bool committed = false;
                int count = 0;
                try
                {
                    using (fs)
                    {
                        useSavepoint = BeginSqliteTxOrSavepointLocked(db, "qqmap", out savepointName);
                        txStarted = true;
                        using (var del = new SqliteStmtScope(db, "DELETE FROM qq_map_file WHERE file_path = ?1;"))
                        {
                            SqliteNative.BindText(del.Stmt, 1, p);
                            SqliteNative.StepDoneOrThrow(db, del.Stmt);
                        }
                        using (var insFile = new SqliteStmtScope(db, "INSERT INTO qq_map_file(file_path, mtime, size, entry_count) VALUES (?1, ?2, ?3, 0);"))
                        {
                            SqliteNative.BindText(insFile.Stmt, 1, p);
                            SqliteNative.BindInt64(insFile.Stmt, 2, curMtime);
                            SqliteNative.BindInt64(insFile.Stmt, 3, curSize);
                            SqliteNative.StepDoneOrThrow(db, insFile.Stmt);
                        }
                        using (var insEntry = new SqliteStmtScope(db, "INSERT OR REPLACE INTO qq_map_entry(file_path, map_key, qq) VALUES (?1, ?2, ?3);"))
                        {
                            StreamJsonStringMapMac(fs, (k, v) =>
                            {
                                string kNorm = k.ToLowerInvariant();
                                SqliteNative.Reset(insEntry.Stmt);
                                SqliteNative.ClearBindings(insEntry.Stmt);
                                SqliteNative.BindText(insEntry.Stmt, 1, p);
                                SqliteNative.BindText(insEntry.Stmt, 2, kNorm);
                                SqliteNative.BindText(insEntry.Stmt, 3, v);
                                SqliteNative.StepDoneOrThrow(db, insEntry.Stmt);
                                count++;
                            });
                        }
                        using (var updCnt = new SqliteStmtScope(db, "UPDATE qq_map_file SET entry_count = ?1 WHERE file_path = ?2;"))
                        {
                            SqliteNative.BindInt(updCnt.Stmt, 1, count);
                            SqliteNative.BindText(updCnt.Stmt, 2, p);
                            SqliteNative.StepDoneOrThrow(db, updCnt.Stmt);
                        }
                        CommitSqliteTxOrSavepointLocked(db, useSavepoint, savepointName);
                        committed = true;
                        LogInfo("QQ 映射表已载入：" + count + " 条，已索引 " + p + "，耗时 " + sw.ElapsedMilliseconds + " ms");
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    anyFailed = true;
                    LogWarn("读取 QQ 映射表失败 " + p + "：" + ex.Message);
                }
                catch (Exception ex)
                {
                    anyFailed = true;
                    LogError("读取 QQ 映射表失败 " + p, ex);
                }
                finally
                {
                    if (txStarted && !committed)
                        RollbackSqliteTxOrSavepointLocked(db, useSavepoint, savepointName);
                }
            }
        }

        private static Dictionary<string, string> SqliteLoadQqMapForKeysLocked(IntPtr db, IReadOnlyList<string> candidates, HashSet<string> wantKeys, out bool anyFailed)
        {
            anyFailed = false;
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (candidates == null || candidates.Count == 0) return result;
            if (wantKeys != null && wantKeys.Count == 0) return result;

            SqliteEnsureQqMapSyncedLocked(db, candidates, out var rankByPath, out anyFailed);

            var best = new Dictionary<string, (int Rank, string Qq)>(StringComparer.OrdinalIgnoreCase);
            void ConsumeRows(IntPtr stmt)
            {
                while (SqliteNative.Step(stmt) == SqliteNative.Row)
                {
                    string fp = SqliteNative.ColText(stmt, 0);
                    if (!rankByPath.TryGetValue(fp, out int rank)) continue;
                    string mk = SqliteNative.ColText(stmt, 1);
                    string qq = SqliteNative.ColText(stmt, 2);
                    if (string.IsNullOrEmpty(mk) || string.IsNullOrEmpty(qq)) continue;
                    if (!best.TryGetValue(mk, out var prev) || rank > prev.Rank)
                        best[mk] = (rank, string.Intern(qq));
                }
            }

            if (wantKeys == null)
            {
                foreach (string fp in candidates)
                {
                    if (string.IsNullOrEmpty(fp)) continue;
                    using var stmt = new SqliteStmtScope(db, "SELECT file_path, map_key, qq FROM qq_map_entry WHERE file_path = ?1;");
                    SqliteNative.BindText(stmt.Stmt, 1, fp);
                    ConsumeRows(stmt.Stmt);
                }
            }
            else
            {
                var normSet = new HashSet<string>(StringComparer.Ordinal);
                foreach (string k in wantKeys)
                {
                    if (string.IsNullOrWhiteSpace(k)) continue;
                    normSet.Add(k.Trim().ToLowerInvariant());
                }
                if (normSet.Count == 0) return result;

                var normList = new List<string>(normSet);
                if (normList.Count <= 1000)
                {
                    const int chunk = 400;
                    for (int off = 0; off < normList.Count; off += chunk)
                    {
                        int n = Math.Min(chunk, normList.Count - off);
                        var marks = new List<string>(n);
                        for (int i = 0; i < n; i++) marks.Add("?" + (i + 1));
                        using var stmt = new SqliteStmtScope(db,
                            $"SELECT file_path, map_key, qq FROM qq_map_entry WHERE map_key IN ({string.Join(",", marks)});");
                        for (int i = 0; i < n; i++)
                            SqliteNative.BindText(stmt.Stmt, i + 1, normList[off + i]);
                        ConsumeRows(stmt.Stmt);
                    }
                }
                else
                {
                    SqliteNative.ExecOrThrow(db, "CREATE TEMP TABLE IF NOT EXISTS _tmp_want_map(k TEXT PRIMARY KEY); DELETE FROM _tmp_want_map;");
                    using (var insTmp = new SqliteStmtScope(db, "INSERT OR IGNORE INTO _tmp_want_map(k) VALUES (?1);"))
                    {
                        for (int i = 0; i < normList.Count; i++)
                        {
                            SqliteNative.Reset(insTmp.Stmt);
                            SqliteNative.ClearBindings(insTmp.Stmt);
                            SqliteNative.BindText(insTmp.Stmt, 1, normList[i]);
                            SqliteNative.StepDoneOrThrow(db, insTmp.Stmt);
                        }
                    }
                    using (var stmt = new SqliteStmtScope(db,
                        "SELECT e.file_path, e.map_key, e.qq FROM qq_map_entry e JOIN _tmp_want_map w ON w.k = e.map_key;"))
                    {
                        ConsumeRows(stmt.Stmt);
                    }
                    SqliteNative.ExecOrThrow(db, "DELETE FROM _tmp_want_map;");
                }
            }

            foreach (var kv in best)
                result[kv.Key] = kv.Value.Qq;
            return result;
        }

        private static bool SqliteEnsureSourcesSyncedLocked(IntPtr db, out bool ioFailed, bool forceSync = false)
        {
            ioFailed = false;
            if (!forceSync && System.Threading.Volatile.Read(ref _macDeferSourceSqliteSync) > 0)
                return true;
            string path = SourcesTsvPath;
            bool exists = false;
            try { exists = File.Exists(path); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                ioFailed = true;
                LogWarn("检查图片来源档案失败：" + ex.Message);
                return false;
            }

            if (!exists)
            {
                bool hadRow = false;
                using (var chk = new SqliteStmtScope(db, "SELECT 1 FROM source_archive_file WHERE file_path = ?1 LIMIT 1;"))
                {
                    SqliteNative.BindText(chk.Stmt, 1, path);
                    hadRow = SqliteNative.Step(chk.Stmt) == SqliteNative.Row;
                }
                if (hadRow)
                {
                    bool txStarted = false;
                    bool useSavepoint = false;
                    string savepointName = null;
                    bool committed = false;
                    try
                    {
                        useSavepoint = BeginSqliteTxOrSavepointLocked(db, "srcclr", out savepointName);
                        txStarted = true;
                        SqliteNative.ExecOrThrow(db, "DELETE FROM source_archive_file; DELETE FROM source_sighting;");
                        CommitSqliteTxOrSavepointLocked(db, useSavepoint, savepointName);
                        committed = true;
                        System.Threading.Interlocked.Increment(ref _macSourceArchiveGen);
                    }
                    finally
                    {
                        if (txStarted && !committed) RollbackSqliteTxOrSavepointLocked(db, useSavepoint, savepointName);
                    }
                }
                return true;
            }

            long curMtime = 0, curSize = -1;
            try
            {
                var fi = new FileInfo(path);
                curMtime = fi.LastWriteTimeUtc.Ticks;
                curSize = fi.Length;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                ioFailed = true;
                LogWarn("读取图片来源档案属性失败：" + ex.Message);
                return false;
            }

            using (var chk = new SqliteStmtScope(db, "SELECT mtime, size FROM source_archive_file WHERE file_path = ?1 LIMIT 1;"))
            {
                SqliteNative.BindText(chk.Stmt, 1, path);
                if (SqliteNative.Step(chk.Stmt) == SqliteNative.Row)
                {
                    long dbMtime = SqliteNative.ColumnInt64(chk.Stmt, 0);
                    long dbSize = SqliteNative.ColumnInt64(chk.Stmt, 1);
                    if (dbMtime == curMtime && dbSize == curSize) return true;
                }
            }

            var sw = Stopwatch.StartNew();
            FileStream fs = null;
            try
            {
                fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                ioFailed = true;
                LogWarn("按需读取图片来源档案失败：" + ex.Message);
                return false;
            }

            bool txStartedSync = false;
            bool useSavepointSync = false;
            string savepointSync = null;
            bool committedSync = false;
            int rows = 0;
            try
            {
                using (fs)
                using (var reader = new StreamReader(fs, Encoding.UTF8, true, 65536))
                {
                    useSavepointSync = BeginSqliteTxOrSavepointLocked(db, "srcsync", out savepointSync);
                    txStartedSync = true;
                    SqliteNative.ExecOrThrow(db, "DELETE FROM source_archive_file; DELETE FROM source_sighting;");
                    using (var ins = new SqliteStmtScope(db, @"
                        INSERT OR IGNORE INTO source_sighting(sighting_key, md5, qq, grp, time, kind, actor, msg_id, file_size, file_ext, self_uin, elem_path)
                        VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12);"))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (!TryParseSourceRow(line, out string md5, out Sighting s, out long key)) continue;
                            SqliteNative.Reset(ins.Stmt);
                            SqliteNative.ClearBindings(ins.Stmt);
                            SqliteNative.BindInt64(ins.Stmt, 1, key);
                            SqliteNative.BindText(ins.Stmt, 2, md5.ToLowerInvariant());
                            SqliteNative.BindInt64(ins.Stmt, 3, s.Qq);
                            SqliteNative.BindInt64(ins.Stmt, 4, s.Group);
                            SqliteNative.BindInt64(ins.Stmt, 5, s.Time);
                            SqliteNative.BindText(ins.Stmt, 6, s.Kind.ToString());
                            SqliteNative.BindInt64(ins.Stmt, 7, s.Actor);
                            SqliteNative.BindText(ins.Stmt, 8, s.MsgId ?? "");
                            SqliteNative.BindInt64(ins.Stmt, 9, s.FileSize);
                            SqliteNative.BindText(ins.Stmt, 10, s.FileExt ?? "");
                            SqliteNative.BindInt64(ins.Stmt, 11, s.SelfUin);
                            SqliteNative.BindText(ins.Stmt, 12, s.ElemPath ?? "");
                            SqliteNative.StepDoneOrThrow(db, ins.Stmt);
                            rows++;
                        }
                    }
                    using (var metaIns = new SqliteStmtScope(db, "INSERT INTO source_archive_file(file_path, mtime, size) VALUES (?1, ?2, ?3);"))
                    {
                        SqliteNative.BindText(metaIns.Stmt, 1, path);
                        SqliteNative.BindInt64(metaIns.Stmt, 2, curMtime);
                        SqliteNative.BindInt64(metaIns.Stmt, 3, curSize);
                        SqliteNative.StepDoneOrThrow(db, metaIns.Stmt);
                    }
                    CommitSqliteTxOrSavepointLocked(db, useSavepointSync, savepointSync);
                    committedSync = true;
                    System.Threading.Interlocked.Increment(ref _macSourceArchiveGen);
                    LogInfo($"图片来源档案已索引：{rows} 条记录，耗时 {sw.ElapsedMilliseconds} ms");
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                ioFailed = true;
                LogWarn("按需读取图片来源档案失败：" + ex.Message);
                return false;
            }
            catch (Exception ex)
            {
                ioFailed = true;
                LogError("索引图片来源档案失败", ex);
                return false;
            }
            finally
            {
                if (txStartedSync && !committedSync) RollbackSqliteTxOrSavepointLocked(db, useSavepointSync, savepointSync);
            }
        }

        private static void SqliteInvalidateSourcesArchiveMac()
        {
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
                bool committed = false;
                try
                {
                    SqliteNative.ExecOrThrow(db, "DELETE FROM source_archive_file; DELETE FROM source_sighting;");
                    SqliteNative.ExecOrThrow(db, "COMMIT;");
                    committed = true;
                    System.Threading.Interlocked.Increment(ref _macSourceArchiveGen);
                }
                finally
                {
                    if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
                }
                SqliteEnsureSourcesSyncedLocked(db, out _, forceSync: true);
            }
        }

        private static void SqliteAppendSyncedSourceRowsMac(IReadOnlyList<string> rows, long prevSize, long newMtime, long newSize)
        {
            if (rows == null || rows.Count == 0) return;
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                string path = SourcesTsvPath;
                long dbSize = -1;
                using (var chk = new SqliteStmtScope(db, "SELECT size FROM source_archive_file WHERE file_path = ?1 LIMIT 1;"))
                {
                    SqliteNative.BindText(chk.Stmt, 1, path);
                    if (SqliteNative.Step(chk.Stmt) == SqliteNative.Row)
                        dbSize = SqliteNative.ColumnInt64(chk.Stmt, 0);
                }
                if (dbSize != prevSize && !(prevSize == 0 && dbSize < 0)) return;

                SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
                bool committed = false;
                try
                {
                    using (var ins = new SqliteStmtScope(db, @"
                        INSERT OR IGNORE INTO source_sighting(sighting_key, md5, qq, grp, time, kind, actor, msg_id, file_size, file_ext, self_uin, elem_path)
                        VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12);"))
                    {
                        for (int i = 0; i < rows.Count; i++)
                        {
                            if (!TryParseSourceRow(rows[i], out string md5, out Sighting s, out long key)) continue;
                            SqliteNative.Reset(ins.Stmt);
                            SqliteNative.ClearBindings(ins.Stmt);
                            SqliteNative.BindInt64(ins.Stmt, 1, key);
                            SqliteNative.BindText(ins.Stmt, 2, md5.ToLowerInvariant());
                            SqliteNative.BindInt64(ins.Stmt, 3, s.Qq);
                            SqliteNative.BindInt64(ins.Stmt, 4, s.Group);
                            SqliteNative.BindInt64(ins.Stmt, 5, s.Time);
                            SqliteNative.BindText(ins.Stmt, 6, s.Kind.ToString());
                            SqliteNative.BindInt64(ins.Stmt, 7, s.Actor);
                            SqliteNative.BindText(ins.Stmt, 8, s.MsgId ?? "");
                            SqliteNative.BindInt64(ins.Stmt, 9, s.FileSize);
                            SqliteNative.BindText(ins.Stmt, 10, s.FileExt ?? "");
                            SqliteNative.BindInt64(ins.Stmt, 11, s.SelfUin);
                            SqliteNative.BindText(ins.Stmt, 12, s.ElemPath ?? "");
                            SqliteNative.StepDoneOrThrow(db, ins.Stmt);
                        }
                    }
                    using (var metaIns = new SqliteStmtScope(db, "INSERT OR REPLACE INTO source_archive_file(file_path, mtime, size) VALUES (?1, ?2, ?3);"))
                    {
                        SqliteNative.BindText(metaIns.Stmt, 1, path);
                        SqliteNative.BindInt64(metaIns.Stmt, 2, newMtime);
                        SqliteNative.BindInt64(metaIns.Stmt, 3, newSize);
                        SqliteNative.StepDoneOrThrow(db, metaIns.Stmt);
                    }
                    SqliteNative.ExecOrThrow(db, "COMMIT;");
                    committed = true;
                    System.Threading.Interlocked.Increment(ref _macSourceArchiveGen);
                }
                finally
                {
                    if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
                }
            }
        }

        private static Dictionary<string, List<Sighting>> SqliteQuerySourcesForMd5sLocked(
            IntPtr db, IEnumerable<string> md5s, out int archiveGen, out bool ioFailed)
        {
            SqliteEnsureSourcesSyncedLocked(db, out ioFailed);
            archiveGen = System.Threading.Volatile.Read(ref _macSourceArchiveGen);
            var fetched = new Dictionary<string, List<Sighting>>(StringComparer.OrdinalIgnoreCase);
            if (md5s == null) return fetched;

            var wantList = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string m in md5s)
            {
                if (!string.IsNullOrEmpty(m) && m.Length == 32)
                {
                    string ml = m.ToLowerInvariant();
                    if (seen.Add(ml)) wantList.Add(ml);
                }
            }
            if (wantList.Count == 0) return fetched;

            void ReadRows(IntPtr stmt)
            {
                while (SqliteNative.Step(stmt) == SqliteNative.Row)
                {
                    string m = SqliteNative.ColText(stmt, 0);
                    string kStr = SqliteNative.ColText(stmt, 4);
                    char kind = kStr.Length > 0 ? kStr[0] : 'd';
                    var s = new Sighting
                    {
                        Qq = SqliteNative.ColumnInt64(stmt, 1),
                        Group = SqliteNative.ColumnInt64(stmt, 2),
                        Time = SqliteNative.ColumnInt64(stmt, 3),
                        Kind = kind,
                        Actor = SqliteNative.ColumnInt64(stmt, 5),
                        MsgId = SqliteNative.ColText(stmt, 6),
                        FileSize = SqliteNative.ColumnInt64(stmt, 7),
                        FileExt = SqliteNative.ColText(stmt, 8),
                        SelfUin = SqliteNative.ColumnInt64(stmt, 9),
                        ElemPath = SqliteNative.ColText(stmt, 10)
                    };
                    if (!fetched.TryGetValue(m, out var list))
                        fetched[m] = list = new List<Sighting>(2);
                    list.Add(s);
                }
            }

            if (wantList.Count <= 1000)
            {
                const int chunk = 400;
                for (int off = 0; off < wantList.Count; off += chunk)
                {
                    int n = Math.Min(chunk, wantList.Count - off);
                    var marks = new List<string>(n);
                    for (int i = 0; i < n; i++) marks.Add("?" + (i + 1));
                    using var stmt = new SqliteStmtScope(db,
                        $"SELECT md5, qq, grp, time, kind, actor, msg_id, file_size, file_ext, self_uin, elem_path FROM source_sighting WHERE md5 IN ({string.Join(",", marks)});");
                    for (int i = 0; i < n; i++)
                        SqliteNative.BindText(stmt.Stmt, i + 1, wantList[off + i]);
                    ReadRows(stmt.Stmt);
                }
            }
            else
            {
                SqliteNative.ExecOrThrow(db, "CREATE TEMP TABLE IF NOT EXISTS _tmp_want_md5(m TEXT PRIMARY KEY); DELETE FROM _tmp_want_md5;");
                using (var insTmp = new SqliteStmtScope(db, "INSERT OR IGNORE INTO _tmp_want_md5(m) VALUES (?1);"))
                {
                    for (int i = 0; i < wantList.Count; i++)
                    {
                        SqliteNative.Reset(insTmp.Stmt);
                        SqliteNative.ClearBindings(insTmp.Stmt);
                        SqliteNative.BindText(insTmp.Stmt, 1, wantList[i]);
                        SqliteNative.StepDoneOrThrow(db, insTmp.Stmt);
                    }
                }
                using (var stmt = new SqliteStmtScope(db,
                    "SELECT s.md5, s.qq, s.grp, s.time, s.kind, s.actor, s.msg_id, s.file_size, s.file_ext, s.self_uin, s.elem_path FROM source_sighting s JOIN _tmp_want_md5 w ON w.m = s.md5;"))
                {
                    ReadRows(stmt.Stmt);
                }
                SqliteNative.ExecOrThrow(db, "DELETE FROM _tmp_want_md5;");
            }
            return fetched;
        }

        private static Dictionary<string, List<Sighting>> SqliteQuerySourcesForMd5sMac(
            IEnumerable<string> md5s, out int archiveGen, out bool ioFailed)
        {
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                return SqliteQuerySourcesForMd5sLocked(db, md5s, out archiveGen, out ioFailed);
            }
        }

        private static HashSet<long> SqliteGetSourceImportKeysMac(out bool ioFailed)
        {
            var keys = new HashSet<long>();
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                SqliteEnsureSourcesSyncedLocked(db, out ioFailed);
                using var stmt = new SqliteStmtScope(db, "SELECT sighting_key FROM source_sighting;");
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                    keys.Add(SqliteNative.ColumnInt64(stmt.Stmt, 0));
            }
            return keys;
        }

        private static void SqliteScanAllSourceStatsMac(
            out int sightings, out int uniqueImages,
            Dictionary<long, long> latestByGroup, Dictionary<long, int> countByGroup, out bool ioFailed)
        {
            sightings = 0;
            uniqueImages = 0;
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                SqliteEnsureSourcesSyncedLocked(db, out ioFailed);
                using (var stmt = new SqliteStmtScope(db, "SELECT COUNT(*), COUNT(DISTINCT md5) FROM source_sighting;"))
                {
                    if (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                    {
                        sightings = SqliteNative.ColumnInt(stmt.Stmt, 0);
                        uniqueImages = SqliteNative.ColumnInt(stmt.Stmt, 1);
                    }
                }
                if (latestByGroup != null || countByGroup != null)
                {
                    using var gStmt = new SqliteStmtScope(db, "SELECT grp, MAX(time), COUNT(*) FROM source_sighting GROUP BY grp;");
                    while (SqliteNative.Step(gStmt.Stmt) == SqliteNative.Row)
                    {
                        long grp = SqliteNative.ColumnInt64(gStmt.Stmt, 0);
                        long maxT = SqliteNative.ColumnInt64(gStmt.Stmt, 1);
                        int cnt = SqliteNative.ColumnInt(gStmt.Stmt, 2);
                        if (latestByGroup != null)
                        {
                            latestByGroup.TryGetValue(grp, out long prev);
                            if (maxT > prev) latestByGroup[grp] = maxT;
                        }
                        if (countByGroup != null)
                        {
                            countByGroup.TryGetValue(grp, out int pc);
                            countByGroup[grp] = pc + cnt;
                        }
                    }
                }
            }
        }

        private static List<ImageRecord> SqliteFetchFilesByIdsMac(IReadOnlyList<long> fileIds)
        {
            var list = new List<ImageRecord>();
            if (fileIds == null || fileIds.Count == 0) return list;
            var seen = new HashSet<long>();
            var distinct = new List<long>(fileIds.Count);
            for (int i = 0; i < fileIds.Count; i++)
                if (fileIds[i] > 0 && seen.Add(fileIds[i])) distinct.Add(fileIds[i]);
            if (distinct.Count == 0) return list;
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                const int chunk = 400;
                for (int off = 0; off < distinct.Count; off += chunk)
                {
                    int n = Math.Min(chunk, distinct.Count - off);
                    var marks = new List<string>(n);
                    for (int i = 0; i < n; i++) marks.Add("?" + (i + 1));
                    using var stmt = new SqliteStmtScope(db, $@"
                        SELECT f.file_id, f.path, f.mtime, f.size, f.qq_media_key, COALESCE(fa.anim_kind, '')
                        FROM file f
                        LEFT JOIN file_analysis fa ON fa.file_id = f.file_id AND fa.mtime = f.mtime AND fa.size = f.size
                        WHERE f.file_id IN ({string.Join(",", marks)});");
                    for (int i = 0; i < n; i++) SqliteNative.BindInt64(stmt.Stmt, i + 1, distinct[off + i]);
                    while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                    {
                        if (!string.IsNullOrEmpty(SqliteNative.ColText(stmt.Stmt, 5))) continue;
                        list.Add(new ImageRecord
                        {
                            _fileId = SqliteNative.ColumnInt64(stmt.Stmt, 0),
                            path = SqliteNative.ColText(stmt.Stmt, 1),
                            mtime = SqliteNative.ColumnInt64(stmt.Stmt, 2),
                            size = SqliteNative.ColumnInt64(stmt.Stmt, 3),
                            md5 = SqliteNative.ColText(stmt.Stmt, 4)
                        });
                    }
                }
            }
            return list;
        }

        private static bool SqliteHasIndexedDirectoryPrefixMac(string dirPath)
        {
            if (string.IsNullOrEmpty(dirPath)) return false;
            string norm = NormalizeTrimmedDirMac(dirPath);
            PrefixBounds(norm, out string prefix, out string upper);
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                using (var dStmt = new SqliteStmtScope(db, "SELECT 1 FROM file WHERE dir_path = ?1 LIMIT 1;"))
                {
                    SqliteNative.BindText(dStmt.Stmt, 1, norm);
                    if (SqliteNative.Step(dStmt.Stmt) == SqliteNative.Row) return true;
                }
                using (var sStmt = new SqliteStmtScope(db, "SELECT 1 FROM file WHERE dir_path >= ?1 AND dir_path < ?2 LIMIT 1;"))
                {
                    SqliteNative.BindText(sStmt.Stmt, 1, prefix);
                    SqliteNative.BindText(sStmt.Stmt, 2, upper);
                    if (SqliteNative.Step(sStmt.Stmt) == SqliteNative.Row) return true;
                }
            }
            return false;
        }

        private static List<string> SqliteGetPathsUnderSubtreeMac(string dirPath, bool recursive)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(dirPath)) return list;
            string norm = NormalizeTrimmedDirMac(dirPath);
            PrefixBounds(norm, out string prefix, out string upper);
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                using (var dStmt = new SqliteStmtScope(db, "SELECT path FROM file WHERE dir_path = ?1;"))
                {
                    SqliteNative.BindText(dStmt.Stmt, 1, norm);
                    while (SqliteNative.Step(dStmt.Stmt) == SqliteNative.Row)
                        list.Add(SqliteNative.ColText(dStmt.Stmt, 0));
                }
                if (recursive)
                {
                    using var sStmt = new SqliteStmtScope(db, "SELECT path FROM file WHERE dir_path >= ?1 AND dir_path < ?2;");
                    SqliteNative.BindText(sStmt.Stmt, 1, prefix);
                    SqliteNative.BindText(sStmt.Stmt, 2, upper);
                    while (SqliteNative.Step(sStmt.Stmt) == SqliteNative.Row)
                        list.Add(SqliteNative.ColText(sStmt.Stmt, 0));
                }
            }
            return list;
        }

        private static List<(ImageRecord Rec, int ExistingSimState, ulong ExistingP, ulong ExistingD)> SqliteFetchSimCandidatesByIdsMac(IReadOnlyList<long> fileIds)
        {
            var list = new List<(ImageRecord Rec, int ExistingSimState, ulong ExistingP, ulong ExistingD)>();
            if (fileIds == null || fileIds.Count == 0) return list;
            var seen = new HashSet<long>();
            var distinct = new List<long>(fileIds.Count);
            for (int i = 0; i < fileIds.Count; i++)
                if (fileIds[i] > 0 && seen.Add(fileIds[i])) distinct.Add(fileIds[i]);
            if (distinct.Count == 0) return list;
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                const int chunk = 400;
                for (int off = 0; off < distinct.Count; off += chunk)
                {
                    int n = Math.Min(chunk, distinct.Count - off);
                    var marks = new List<string>(n);
                    for (int i = 0; i < n; i++) marks.Add("?" + (i + 1));
                    using var stmt = new SqliteStmtScope(db, $@"
                        SELECT f.file_id, f.path, f.mtime, f.size, f.qq_media_key,
                               COALESCE(fa.sim_state, -1), COALESCE(fa.sim_p, 0), COALESCE(fa.sim_d, 0)
                        FROM file f
                        LEFT JOIN file_analysis fa ON fa.file_id = f.file_id AND fa.mtime = f.mtime AND fa.size = f.size
                        WHERE f.file_id IN ({string.Join(",", marks)});");
                    for (int i = 0; i < n; i++) SqliteNative.BindInt64(stmt.Stmt, i + 1, distinct[off + i]);
                    while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                    {
                        int st = SqliteNative.ColumnInt(stmt.Stmt, 5);
                        if (st >= 0) continue;
                        var rec = new ImageRecord
                        {
                            _fileId = SqliteNative.ColumnInt64(stmt.Stmt, 0),
                            path = SqliteNative.ColText(stmt.Stmt, 1),
                            mtime = SqliteNative.ColumnInt64(stmt.Stmt, 2),
                            size = SqliteNative.ColumnInt64(stmt.Stmt, 3),
                            md5 = SqliteNative.ColText(stmt.Stmt, 4)
                        };
                        int exSt = -1; ulong exP = 0, exD = 0;
                        if (!string.IsNullOrEmpty(rec.md5))
                        {
                            using var mStmt = new SqliteStmtScope(db, @"
                                SELECT fa.sim_state, fa.sim_p, fa.sim_d
                                FROM file_analysis fa
                                JOIN file f ON f.file_id = fa.file_id
                                WHERE f.qq_media_key = ?1 AND fa.sim_state >= 0 AND fa.mtime = f.mtime AND fa.size = f.size
                                ORDER BY fa.sim_state DESC LIMIT 1;");
                            SqliteNative.BindText(mStmt.Stmt, 1, rec.md5.ToLowerInvariant());
                            if (SqliteNative.Step(mStmt.Stmt) == SqliteNative.Row)
                            {
                                exSt = SqliteNative.ColumnInt(mStmt.Stmt, 0);
                                exP = unchecked((ulong)SqliteNative.ColumnInt64(mStmt.Stmt, 1));
                                exD = unchecked((ulong)SqliteNative.ColumnInt64(mStmt.Stmt, 2));
                            }
                        }
                        list.Add((rec, exSt, exP, exD));
                    }
                }
            }
            return list;
        }
}
