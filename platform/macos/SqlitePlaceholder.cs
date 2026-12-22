using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private const int DefaultMacPhQuickLimit = 1500;

    private sealed class MacPhMemoRow
    {
        public int Id;
        public long RepFileId;
        public long RepMtime;
        public long RepSize;
        public int RowRev;
        public int HasTomatoMeta;
        public long TomatoSrcMtime;
        public long TomatoSrcSize;
        public int TomatoModelVer;
        public int PrmState;
        public ulong PrmStamp;
        public string Source = "";
        public string Model = "";
        public string QqMediaKey = "";
        public string RepPath = "";
        public int LastPhVer;
        public PhHitMemo Memo;
    }

    private sealed class MacPhDbRowSnap
    {
        public int Id;
        public long RepFileId;
        public long RepMtime;
        public long RepSize;
        public int RowRev;
        public string RepPath;
        public string QqMediaKey;
        public string Source;
        public string Model;
        public int HasTomatoMeta;
        public long TomatoSrcMtime;
        public long TomatoSrcSize;
        public int TomatoModelVer;
        public int PrmState;
        public PhParams Prm;
        public ulong PrmStamp;
        public string OldPhRule;
        public string OldPhExcRule;
        public int OldPhVer;
        public bool IsTomato;
        public bool IsAnim;
        public string PrmGen;
    }

    private static readonly object _macPhMemoLock = new object();
    private static readonly object _macPhRecountRunLock = new object();
    private static readonly string[] _macPhSlots = new string[64];
    private static int _macPhSlotGen = 1;
    private static long _macPhSlotReusedCount = 0;
    private static long _macPhMemoInvalidations = 0;
    private static string _macPhMemoLibKey = "";
    private static int _macPhLastSameViewVer = 0;
    private static int _macPhLastTomatoVer = 0;
    private static Dictionary<int, MacPhMemoRow> _macPhMemoById = new();

    private static int _macPhRecountToken = 0;
    private static volatile bool _macPhRecountRunning = false;
    private static long _macPhRecountSeq = 0;
    private static long _macFullReprojectCountTotal = 0;
    private static long _macPhFilesOpenedTotal = 0;

    // Telemetry snapshot exposed in /api/scan_status ("ph_telemetry")
    private static long _macPhLastEditMs = 0;
    private static long _macPhLastEditFullReproject = 0;
    private static long _macPhLastEditFilesOpened = 0;
    private static long _macPhLastRecountFullReproject = 0;
    private static long _macPhLastRecountFilesOpened = 0;
    private static int _macPhLastRecountRowsEvaluated = 0;
    private static int _macPhLastRecountRowsUpdated = 0;

    private static int GetMacPhQuickLimit()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("KOKOMI_TEST_PH_QUICK_LIMIT"), out int lim) && lim >= 0)
            return lim;
        return DefaultMacPhQuickLimit;
    }

    private static string MacPhRuleSig(PhRule r)
    {
        if (r == null || r.conditions == null || r.conditions.Count == 0) return "";
        return string.Join("\u0001", r.conditions.Where(c => c != null).Select(c => (c.field ?? "") + "\u0002" + (c.op ?? "") + "\u0002" + (c.value ?? "")).ToArray());
    }

    private static ulong ComputePrmStamp(int prmState, PhParams p, string prmGen, int prmGenVer)
    {
        ulong h = 14695981039346656037UL;
        void Mix(long v) { unchecked { h ^= (ulong)v; h *= 1099511628211UL; } }
        Mix(prmState);
        Mix(prmGenVer);
        if (!string.IsNullOrEmpty(prmGen)) h = SameHash(prmGen, h);
        if (p != null)
        {
            Mix(p.W); Mix(p.H); Mix(p.AW); Mix(p.AH);
            Mix(double.IsNaN(p.Steps) ? long.MinValue : BitConverter.DoubleToInt64Bits(p.Steps));
            Mix(double.IsNaN(p.Cfg) ? long.MinValue : BitConverter.DoubleToInt64Bits(p.Cfg));
            if (!string.IsNullOrEmpty(p.Seed)) h = SameHash(p.Seed, h);
            if (!string.IsNullOrEmpty(p.Sampler)) h = SameHash(p.Sampler, h);
            if (!string.IsNullOrEmpty(p.Software)) h = SameHash(p.Software, h);
        }
        return h;
    }

    private static Dictionary<string, object> BuildPhTelemetryPayloadMac()
    {
        int slotCount = 0;
        int memoCount = 0;
        int slotGen;
        lock (_macPhMemoLock)
        {
            for (int i = 0; i < _macPhSlots.Length; i++) if (_macPhSlots[i] != null) slotCount++;
            memoCount = _macPhMemoById.Count;
            slotGen = _macPhSlotGen;
        }
        return new Dictionary<string, object>
        {
            { "last_edit_ms", Interlocked.Read(ref _macPhLastEditMs) },
            { "last_edit_full_reproject_count", Interlocked.Read(ref _macPhLastEditFullReproject) },
            { "last_edit_files_opened", Interlocked.Read(ref _macPhLastEditFilesOpened) },
            { "recount_running", _macPhRecountRunning },
            { "recount_seq", Interlocked.Read(ref _macPhRecountSeq) },
            { "recount_full_reproject_count", Interlocked.Read(ref _macPhLastRecountFullReproject) },
            { "recount_files_opened", Interlocked.Read(ref _macPhLastRecountFilesOpened) },
            { "recount_rows_evaluated", Volatile.Read(ref _macPhLastRecountRowsEvaluated) },
            { "recount_rows_updated", Volatile.Read(ref _macPhLastRecountRowsUpdated) },
            { "slot_count", slotCount },
            { "slot_gen", slotGen },
            { "slot_reused_count", Interlocked.Read(ref _macPhSlotReusedCount) },
            { "memo_entries", memoCount },
            { "memo_invalidations", Interlocked.Read(ref _macPhMemoInvalidations) }
        };
    }

    /// <summary>
    /// 为一批规则（<= 64 条）分配位槽：
    /// 1) 相同条件签名直接复用原槽；
    /// 2) 优先用空槽；
    /// 3) 其次回收已删除/非活跃规则的旧槽，并清除所有 PhHitMemo 里该槽的 Done/Hit 位（避免任何旧规则残留命中）；
    /// 4) 若 64 槽全被当前活跃规则+本批规则占满，则清空全表并递增 _macPhSlotGen。
    /// </summary>
    private static int[] AllocateMacPhSlotsLocked(List<PhRule> batch, List<PhRule> allActiveRules)
    {
        var sigs = new List<string>(batch.Count);
        for (int i = 0; i < batch.Count; i++) sigs.Add(MacPhRuleSig(batch[i]));

        var protectedSigs = new HashSet<string>(StringComparer.Ordinal);
        if (allActiveRules != null)
            foreach (var ar in allActiveRules) if (ar != null) protectedSigs.Add(MacPhRuleSig(ar));
        foreach (string s in sigs) protectedSigs.Add(s);

        var assigned = new int[sigs.Count];
        var sigToSlot = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int s = 0; s < 64; s++)
            if (_macPhSlots[s] != null && !sigToSlot.ContainsKey(_macPhSlots[s])) sigToSlot[_macPhSlots[s]] = s;

        for (int i = 0; i < sigs.Count; i++)
        {
            string sig = sigs[i];
            if (sigToSlot.TryGetValue(sig, out int existing))
            {
                assigned[i] = existing;
                continue;
            }
            int freeSlot = -1;
            for (int s = 0; s < 64; s++) { if (_macPhSlots[s] == null) { freeSlot = s; break; } }
            if (freeSlot >= 0)
            {
                _macPhSlots[freeSlot] = sig;
                sigToSlot[sig] = freeSlot;
                assigned[i] = freeSlot;
                continue;
            }
            // Reclaim an inactive slot (deleted/replaced rule) and clear ONLY its bit across existing memos
            int reclaimSlot = -1;
            for (int s = 0; s < 64; s++)
            {
                if (_macPhSlots[s] != null && !protectedSigs.Contains(_macPhSlots[s]))
                {
                    reclaimSlot = s;
                    break;
                }
            }
            if (reclaimSlot >= 0)
            {
                string evicted = _macPhSlots[reclaimSlot];
                if (evicted != null) sigToSlot.Remove(evicted);
                _macPhSlots[reclaimSlot] = sig;
                sigToSlot[sig] = reclaimSlot;
                ulong clearMask = ~(1UL << reclaimSlot);
                foreach (var row in _macPhMemoById.Values)
                {
                    if (row.Memo != null)
                    {
                        row.Memo.Done &= clearMask;
                        row.Memo.Hit &= clearMask;
                    }
                }
                Interlocked.Increment(ref _macPhSlotReusedCount);
                Interlocked.Increment(ref _macPhMemoInvalidations);
                assigned[i] = reclaimSlot;
                continue;
            }
            // Overflow: >64 simultaneous protected signatures — clear all slots & bump generation
            Array.Clear(_macPhSlots, 0, 64);
            _macPhSlotGen++;
            Interlocked.Increment(ref _macPhMemoInvalidations);
            sigToSlot.Clear();
            int nextSlot = 0;
            for (int k = 0; k < sigs.Count; k++)
            {
                if (!sigToSlot.TryGetValue(sigs[k], out int sl))
                {
                    sl = nextSlot++;
                    _macPhSlots[sl] = sigs[k];
                    sigToSlot[sigs[k]] = sl;
                }
                assigned[k] = sl;
            }
            break;
        }
        return assigned;
    }

    private static List<MacPhDbRowSnap> LoadMacPhRowSnapsLocked(IntPtr db, string libraryKey)
    {
        var rows = new List<MacPhDbRowSnap>();
        using var stmt = new SqliteStmtScope(db, @"
            SELECT li.id, li.rep_file_id, li.rep_mtime, li.rep_size, COALESCE(f.row_rev, 0),
                   li.rep_path, li.qq_media_key, li.source, li.model,
                   li.has_tomato_meta, COALESCE(fa.tomato_meta_src_mtime, 0), COALESCE(fa.tomato_meta_src_size, 0), COALESCE(fa.tomato_meta_model_ver, 0),
                   COALESCE(fa.prm_state, -1), fa.prm_w, fa.prm_h, fa.prm_aw, fa.prm_ah,
                   fa.prm_steps, fa.prm_cfg, COALESCE(fa.prm_seed, ''), COALESCE(fa.prm_sampler, ''), COALESCE(fa.prm_software, ''),
                   fa.prm_gen, COALESCE(fa.prm_gen_ver, 0),
                   li.ph_rule, li.ph_exc_rule, li.ph_ver,
                   li.is_tomato, li.anim_kind
            FROM library_image li
            LEFT JOIN file f ON f.file_id = li.rep_file_id
            LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
            WHERE li.library_key = ?1 AND li.source != 'none';");
        SqliteNative.BindText(stmt.Stmt, 1, libraryKey);
        while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
        {
            int prmState = SqliteNative.ColumnInt(stmt.Stmt, 13);
            PhParams prm = ReadPhParamsFromStmt(stmt.Stmt, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22);
            string prmGen = SqliteNative.ColumnType(stmt.Stmt, 23) == SqliteNative.TypeNull ? null : SqliteNative.ColText(stmt.Stmt, 23);
            int prmGenVer = SqliteNative.ColumnInt(stmt.Stmt, 24);
            if (prm != null) { prm.Gen = prmGen; prm.GenOld = prmGenVer == 1; }
            string animK = SqliteNative.ColText(stmt.Stmt, 29);

            rows.Add(new MacPhDbRowSnap
            {
                Id = SqliteNative.ColumnInt(stmt.Stmt, 0),
                RepFileId = SqliteNative.ColumnInt64(stmt.Stmt, 1),
                RepMtime = SqliteNative.ColumnInt64(stmt.Stmt, 2),
                RepSize = SqliteNative.ColumnInt64(stmt.Stmt, 3),
                RowRev = SqliteNative.ColumnInt(stmt.Stmt, 4),
                RepPath = SqliteNative.ColText(stmt.Stmt, 5),
                QqMediaKey = SqliteNative.ColText(stmt.Stmt, 6),
                Source = SqliteNative.ColText(stmt.Stmt, 7),
                Model = SqliteNative.ColText(stmt.Stmt, 8),
                HasTomatoMeta = SqliteNative.ColumnInt(stmt.Stmt, 9),
                TomatoSrcMtime = SqliteNative.ColumnInt64(stmt.Stmt, 10),
                TomatoSrcSize = SqliteNative.ColumnInt64(stmt.Stmt, 11),
                TomatoModelVer = SqliteNative.ColumnInt(stmt.Stmt, 12),
                PrmState = prmState,
                Prm = prm,
                PrmStamp = ComputePrmStamp(prmState, prm, prmGen, prmGenVer),
                OldPhRule = SqliteNative.ColText(stmt.Stmt, 25),
                OldPhExcRule = SqliteNative.ColText(stmt.Stmt, 26),
                OldPhVer = SqliteNative.ColumnInt(stmt.Stmt, 27),
                IsTomato = SqliteNative.ColumnInt(stmt.Stmt, 28) != 0,
                IsAnim = animK == "g" || animK == "w",
                PrmGen = prmGen ?? ""
            });
        }
        return rows;
    }

    private static Dictionary<int, string> LoadPromptsForLibImageIdsLocked(IntPtr db, string libraryKey, List<int> ids)
    {
        var result = new Dictionary<int, string>(ids.Count);
        if (ids.Count == 0) return result;
        if (ids.Count > 2000)
        {
            var want = new HashSet<int>(ids);
            using var stmt = new SqliteStmtScope(db, @"
                SELECT li.id,
                       CASE WHEN li.has_tomato_meta = 1 THEN COALESCE(fa.tomato_meta_prompt, '') ELSE COALESCE(fp.prompt, '') END
                FROM library_image li
                LEFT JOIN file_payload fp ON fp.file_id = li.rep_file_id
                LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
                WHERE li.library_key = ?1 AND li.source != 'none';");
            SqliteNative.BindText(stmt.Stmt, 1, libraryKey);
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                int id = SqliteNative.ColumnInt(stmt.Stmt, 0);
                if (want.Contains(id)) result[id] = SqliteNative.ColText(stmt.Stmt, 1);
            }
            return result;
        }
        const int chunk = 400;
        for (int off = 0; off < ids.Count; off += chunk)
        {
            int n = Math.Min(chunk, ids.Count - off);
            var marks = new List<string>(n);
            for (int i = 0; i < n; i++) marks.Add("?" + (i + 2));
            using var stmt = new SqliteStmtScope(db, $@"
                SELECT li.id,
                       CASE WHEN li.has_tomato_meta = 1 THEN COALESCE(fa.tomato_meta_prompt, '') ELSE COALESCE(fp.prompt, '') END
                FROM library_image li
                LEFT JOIN file_payload fp ON fp.file_id = li.rep_file_id
                LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
                WHERE li.library_key = ?1 AND li.id IN ({string.Join(",", marks)});");
            SqliteNative.BindText(stmt.Stmt, 1, libraryKey);
            for (int i = 0; i < n; i++) SqliteNative.BindInt(stmt.Stmt, i + 2, ids[off + i]);
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                result[SqliteNative.ColumnInt(stmt.Stmt, 0)] = SqliteNative.ColText(stmt.Stmt, 1);
        }
        return result;
    }

    private static bool IsMemoRowFresh(MacPhMemoRow cached, MacPhDbRowSnap snap, int curSlotGen)
    {
        if (cached == null || cached.Memo == null) return false;
        if (cached.Memo.Gen != curSlotGen) return false;
        if (snap.OldPhVer == 0 && cached.LastPhVer != 0) return false;
        return cached.RepFileId == snap.RepFileId
            && cached.RepMtime == snap.RepMtime
            && cached.RepSize == snap.RepSize
            && cached.RowRev == snap.RowRev
            && cached.HasTomatoMeta == snap.HasTomatoMeta
            && cached.TomatoSrcMtime == snap.TomatoSrcMtime
            && cached.TomatoSrcSize == snap.TomatoSrcSize
            && cached.TomatoModelVer == snap.TomatoModelVer
            && cached.PrmState == snap.PrmState
            && cached.PrmStamp == snap.PrmStamp
            && string.Equals(cached.Source, snap.Source, StringComparison.Ordinal)
            && string.Equals(cached.Model, snap.Model, StringComparison.Ordinal);
    }

    /// <summary>
    /// 使用 64 位 PhHitMemo 对一批规则（<=64）计算每条规则命中的 library_image ID 列表。
    /// 若 maxTodo >= 0 且待评估张数 > maxTodo，不评估、直接返回 false（由调用方返回 counting=true 并调度后台重算）。
    /// 全程仅使用 SQLite 缓存元数据与缓存 PhParams，绝不打开任何磁盘图片文件（files_opened == 0）且绝不触发全库投影重建。
    /// </summary>
    private static bool EvaluateMacPhRuleBatchLocked(
        IntPtr db, string libraryKey, List<MacPhDbRowSnap> snaps, List<PhRule> batch, List<PhRule> allActiveRules,
        HashSet<string> exc, int maxTodo, out List<List<int>> hitIdsPerRule, out int evaluatedRows)
    {
        hitIdsPerRule = null;
        evaluatedRows = 0;

        int[] slots;
        int curSlotGen;
        ulong wantBits = 0;
        var compiledBySlot = new PhCompiledRule[64];
        var todoList = new List<(MacPhDbRowSnap Snap, MacPhMemoRow Row, ulong MissingBits)>();
        var currentRows = new List<MacPhMemoRow>(snaps.Count);

        lock (_macPhMemoLock)
        {
            if (!string.Equals(_macPhMemoLibKey, libraryKey, StringComparison.Ordinal))
            {
                _macPhMemoById.Clear();
                _macPhMemoLibKey = libraryKey;
            }
            int sameVer = SameViewVer();
            int tomVer = _tomatoVersion;
            if (sameVer != _macPhLastSameViewVer) _macPhLastSameViewVer = sameVer;
            if (tomVer != _macPhLastTomatoVer) _macPhLastTomatoVer = tomVer;

            slots = AllocateMacPhSlotsLocked(batch, allActiveRules);
            curSlotGen = _macPhSlotGen;
            for (int i = 0; i < slots.Length; i++)
            {
                int s = slots[i];
                wantBits |= 1UL << s;
                if (compiledBySlot[s] == null) compiledBySlot[s] = CompilePhRule(batch[i]);
            }

            var aliveIds = new HashSet<int>(snaps.Count);
            for (int i = 0; i < snaps.Count; i++)
            {
                var sn = snaps[i];
                aliveIds.Add(sn.Id);
                MacPhMemoRow row;
                bool had = _macPhMemoById.TryGetValue(sn.Id, out row);
                if (!had || !IsMemoRowFresh(row, sn, curSlotGen))
                {
                    if (had) Interlocked.Increment(ref _macPhMemoInvalidations);
                    row = new MacPhMemoRow
                    {
                        Id = sn.Id,
                        RepFileId = sn.RepFileId,
                        RepMtime = sn.RepMtime,
                        RepSize = sn.RepSize,
                        RowRev = sn.RowRev,
                        HasTomatoMeta = sn.HasTomatoMeta,
                        TomatoSrcMtime = sn.TomatoSrcMtime,
                        TomatoSrcSize = sn.TomatoSrcSize,
                        TomatoModelVer = sn.TomatoModelVer,
                        PrmState = sn.PrmState,
                        PrmStamp = sn.PrmStamp,
                        Source = sn.Source,
                        Model = sn.Model,
                        QqMediaKey = sn.QqMediaKey,
                        RepPath = sn.RepPath,
                        LastPhVer = sn.OldPhVer,
                        Memo = new PhHitMemo { Gen = curSlotGen, Source = sn.Source, Model = sn.Model, Prm = sn.Prm }
                    };
                    _macPhMemoById[sn.Id] = row;
                }
                else
                {
                    row.QqMediaKey = sn.QqMediaKey;
                    row.RepPath = sn.RepPath;
                    row.LastPhVer = sn.OldPhVer;
                }
                currentRows.Add(row);
                ulong missing = wantBits & ~row.Memo.Done;
                if (missing != 0UL) todoList.Add((sn, row, missing));
            }

            // Prune deleted IDs so memo stays bounded to live library_image rows
            if (_macPhMemoById.Count > aliveIds.Count)
            {
                var dead = new List<int>();
                foreach (int k in _macPhMemoById.Keys) if (!aliveIds.Contains(k)) dead.Add(k);
                foreach (int k in dead) _macPhMemoById.Remove(k);
            }
        }

        if (maxTodo >= 0 && todoList.Count > maxTodo)
            return false;

        if (todoList.Count > 0)
        {
            var todoIds = new List<int>(todoList.Count);
            for (int i = 0; i < todoList.Count; i++) todoIds.Add(todoList[i].Snap.Id);
            var prompts = LoadPromptsForLibImageIdsLocked(db, libraryKey, todoIds);
            evaluatedRows = todoList.Count;

            var evalResults = new (ulong Missing, ulong NewHits, string Prompt)[todoList.Count];
            if (todoList.Count >= 256)
            {
                Parallel.ForEach(Partitioner.Create(0, todoList.Count, 256),
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(8, Environment.ProcessorCount / 2)) },
                    range =>
                    {
                        for (int i = range.Item1; i < range.Item2; i++)
                        {
                            var item = todoList[i];
                            prompts.TryGetValue(item.Snap.Id, out string pr);
                            pr ??= "";
                            var inp = BuildPhInput(item.Snap.Source, item.Snap.Model, pr, item.Snap.Prm);
                            ulong bits = item.MissingBits;
                            ulong hits = 0;
                            for (int s = 0; s < 64; s++)
                            {
                                ulong b = 1UL << s;
                                if ((bits & b) != 0 && compiledBySlot[s] != null && MatchPhRule(compiledBySlot[s], inp))
                                    hits |= b;
                            }
                            evalResults[i] = (bits, hits, pr);
                        }
                    });
            }
            else
            {
                for (int i = 0; i < todoList.Count; i++)
                {
                    var item = todoList[i];
                    prompts.TryGetValue(item.Snap.Id, out string pr);
                    pr ??= "";
                    var inp = BuildPhInput(item.Snap.Source, item.Snap.Model, pr, item.Snap.Prm);
                    ulong bits = item.MissingBits;
                    ulong hits = 0;
                    for (int s = 0; s < 64; s++)
                    {
                        ulong b = 1UL << s;
                        if ((bits & b) != 0 && compiledBySlot[s] != null && MatchPhRule(compiledBySlot[s], inp))
                            hits |= b;
                    }
                    evalResults[i] = (bits, hits, pr);
                }
            }

            lock (_macPhMemoLock)
            {
                if (_macPhSlotGen == curSlotGen)
                {
                    for (int i = 0; i < todoList.Count; i++)
                    {
                        var row = todoList[i].Row;
                        var er = evalResults[i];
                        row.Memo.Hit = (row.Memo.Hit & ~er.Missing) | er.NewHits;
                        row.Memo.Done |= er.Missing;
                        row.Memo.Prompt = er.Prompt;
                    }
                }
            }
        }

        hitIdsPerRule = new List<List<int>>(slots.Length);
        lock (_macPhMemoLock)
        {
            for (int rIdx = 0; rIdx < slots.Length; rIdx++)
            {
                ulong bit = 1UL << slots[rIdx];
                var list = new List<int>();
                for (int i = 0; i < currentRows.Count; i++)
                {
                    var row = currentRows[i];
                    if (row.Memo != null && row.Memo.Gen == curSlotGen && (row.Memo.Hit & bit) != 0
                        && !IsPhExceptionHit(exc, row.QqMediaKey, row.RepPath))
                        list.Add(row.Id);
                }
                hitIdsPerRule.Add(list);
            }
        }
        return true;
    }

    private static bool EvaluateMacPhRulesLocked(
        IntPtr db, string libraryKey, List<MacPhDbRowSnap> snaps, List<PhRule> rules, List<PhRule> allActiveRules,
        HashSet<string> exc, int maxTodo, out List<List<int>> allHits, out int totalEvaluated)
    {
        allHits = new List<List<int>>(rules.Count);
        totalEvaluated = 0;
        if (rules.Count == 0) return true;
        for (int off = 0; off < rules.Count; off += 64)
        {
            var batch = rules.GetRange(off, Math.Min(64, rules.Count - off));
            if (!EvaluateMacPhRuleBatchLocked(db, libraryKey, snaps, batch, allActiveRules, exc, maxTodo, out var partHits, out int partEval))
            {
                allHits = null;
                return false;
            }
            allHits.AddRange(partHits);
            totalEvaluated += partEval;
        }
        return true;
    }

    /// <summary>
    /// 使用 PhHitMemo 增量同步当前图库的 library_image.ph_rule / ph_exc_rule / ph_ver：
    /// 仅对 ph_rule / ph_exc_rule 实际变化或 ph_ver == 0 的行执行 UPDATE，绝不触发全表 200k 重写或重建投影。
    /// </summary>
    private static bool EnsureLibraryPhEvaluatedLocked(IntPtr db, string libraryKey, out int updatedCount)
    {
        updatedCount = 0;
        if (string.IsNullOrEmpty(libraryKey)) return false;

        EnsurePhRulesSnapshot(out var compiledEnabled, out var exc, out int curVer, out string curSig);
        string metaSig = GetMetaTextLocked(db, "ph_sig:" + libraryKey);
        string metaVerRaw = GetMetaTextLocked(db, "ph_ver:" + libraryKey);
        int.TryParse(metaVerRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int metaVer);
        bool fullReeval = !string.Equals(metaSig, curSig, StringComparison.Ordinal) || metaVer <= 0;

        if (!fullReeval)
        {
            // Fast path: rule signature unchanged — check if ANY row has ph_ver == 0 (newly inserted / prm updated / tomato updated)
            bool anyZero = false;
            using (var chk = new SqliteStmtScope(db,
                "SELECT 1 FROM library_image WHERE library_key = ?1 AND source != 'none' AND ph_ver = 0 LIMIT 1;"))
            {
                SqliteNative.BindText(chk.Stmt, 1, libraryKey);
                if (SqliteNative.Step(chk.Stmt) == SqliteNative.Row) anyZero = true;
            }
            if (!anyZero)
            {
                if (metaVer != curVer)
                    SetMetaTextLocked(db, "ph_ver:" + libraryKey, curVer.ToString(CultureInfo.InvariantCulture));
                return false;
            }
        }

        var enabledRules = CurrentPhRules().Where(r => r != null && r.enabled && CompilePhRule(r) != null).ToList();
        var snaps = LoadMacPhRowSnapsLocked(db, libraryKey);

        // Compute per-row first-matching enabled rule via PhHitMemo (incremental across rule edits!)
        var firstHitById = new Dictionary<int, string>();
        if (enabledRules.Count > 0 && snaps.Count > 0)
        {
            // Evaluate WITHOUT exception filter so we know BOTH ph_rule and ph_exc_rule!
            EvaluateMacPhRulesLocked(db, libraryKey, snaps, enabledRules, CurrentPhRules(), exc: null, maxTodo: -1, out var rawHitsPerRule, out _);
            if (rawHitsPerRule != null)
            {
                for (int rIdx = 0; rIdx < enabledRules.Count; rIdx++)
                {
                    string rName = (enabledRules[rIdx].name ?? "").Trim();
                    var hits = rawHitsPerRule[rIdx];
                    for (int hi = 0; hi < hits.Count; hi++)
                    {
                        int id = hits[hi];
                        if (!firstHitById.ContainsKey(id)) firstHitById[id] = rName;
                    }
                }
            }
        }

        var updates = new List<(int Id, string PhRule, string PhExcRule)>();
        var activeRuleById = new Dictionary<int, string>();
        bool anyRuleHitChanged = false;
        for (int i = 0; i < snaps.Count; i++)
        {
            var sn = snaps[i];
            firstHitById.TryGetValue(sn.Id, out string hit);
            bool isExc = !string.IsNullOrEmpty(hit) && IsPhExceptionHit(exc, sn.QqMediaKey, sn.RepPath);
            string newRule = isExc ? "" : (hit ?? "");
            string newExc = isExc ? hit : "";
            if (newRule.Length > 0) activeRuleById[sn.Id] = newRule;
            bool changed = !string.Equals(sn.OldPhRule, newRule, StringComparison.Ordinal)
                || !string.Equals(sn.OldPhExcRule, newExc, StringComparison.Ordinal);
            if (changed) anyRuleHitChanged = true;
            if (changed || sn.OldPhVer == 0)
                updates.Add((sn.Id, newRule, newExc));
        }

        if (updates.Count > 0 || fullReeval)
        {
            bool isSavepoint = BeginSqliteTxOrSavepointLocked(db, "pheval", out string spName);
            bool committed = false;
            try
            {
                if (fullReeval)
                {
                    using var clrNone = new SqliteStmtScope(db,
                        "UPDATE library_image SET ph_rule = '', ph_exc_rule = '', ph_ver = 0 WHERE library_key = ?1 AND source = 'none' AND (ph_rule != '' OR ph_exc_rule != '' OR ph_ver != 0);");
                    SqliteNative.BindText(clrNone.Stmt, 1, libraryKey);
                    SqliteNative.StepDoneOrThrow(db, clrNone.Stmt);
                    if (SqliteNative.Changes(db) > 0) anyRuleHitChanged = true;
                }
                if (updates.Count > 0)
                {
                    using var updStmt = new SqliteStmtScope(db,
                        "UPDATE library_image SET ph_rule = ?1, ph_exc_rule = ?2, ph_ver = ?3 WHERE id = ?4;");
                    foreach (var u in updates)
                    {
                        SqliteNative.Reset(updStmt.Stmt);
                        SqliteNative.ClearBindings(updStmt.Stmt);
                        SqliteNative.BindText(updStmt.Stmt, 1, u.PhRule);
                        SqliteNative.BindText(updStmt.Stmt, 2, u.PhExcRule);
                        SqliteNative.BindInt(updStmt.Stmt, 3, curVer);
                        SqliteNative.BindInt(updStmt.Stmt, 4, u.Id);
                        SqliteNative.StepDoneOrThrow(db, updStmt.Stmt);
                    }
                    updatedCount = updates.Count;
                    lock (_macPhMemoLock)
                    {
                        foreach (var u in updates)
                            if (_macPhMemoById.TryGetValue(u.Id, out var mr)) mr.LastPhVer = curVer;
                    }
                }
                if (fullReeval || metaVer != curVer)
                {
                    SetMetaTextLocked(db, "ph_sig:" + libraryKey, curSig);
                    SetMetaTextLocked(db, "ph_ver:" + libraryKey, curVer.ToString(CultureInfo.InvariantCulture));
                }
                CommitSqliteTxOrSavepointLocked(db, isSavepoint, spName);
                committed = true;
            }
            finally
            {
                if (!committed) RollbackSqliteTxOrSavepointLocked(db, isSavepoint, spName);
            }
            if (anyRuleHitChanged && string.Equals(GetCurrentLibraryKeyMac(), libraryKey, StringComparison.Ordinal))
                UpdateMacPhFilteredStatsInMemory(snaps, activeRuleById);
        }
        return anyRuleHitChanged;
    }

    private static void EnsureLibraryPhEvaluatedLocked(IntPtr db, string libraryKey)
    {
        EnsureLibraryPhEvaluatedLocked(db, libraryKey, out _);
    }

    private static void UpdateMacPhFilteredStatsInMemory(List<MacPhDbRowSnap> snaps, Dictionary<int, string> activeRuleById)
    {
        var phBySrc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var phGenBySrc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int phTotal = 0, phAi = 0, phTom = 0, phAnim = 0;

        for (int i = 0; i < snaps.Count; i++)
        {
            var sn = snaps[i];
            if (!activeRuleById.TryGetValue(sn.Id, out string hit) || string.IsNullOrEmpty(hit)) continue;
            phTotal++;
            string src = string.IsNullOrEmpty(sn.Source) ? "none" : sn.Source;
            phBySrc.TryGetValue(src, out int c); phBySrc[src] = c + 1;
            if (src != "none" || sn.IsTomato || sn.IsAnim) phAi++;
            if (sn.IsTomato) phTom++;
            if (sn.IsAnim) phAnim++;
            if (src == "novelai" && !string.IsNullOrEmpty(sn.PrmGen))
            {
                foreach (char gc in GenCodes)
                    if (sn.PrmGen.IndexOf(gc) >= 0)
                    {
                        string gn = GenSourceName(gc);
                        phGenBySrc.TryGetValue(gn, out int gcCnt);
                        phGenBySrc[gn] = gcCnt + 1;
                    }
            }
        }

        List<ImageRecord> transSnap;
        lock (_stateLock) { transSnap = new List<ImageRecord>(_macTransientRecords); }
        foreach (var r in transSnap)
        {
            if (r == null || PhRuleOf(r) == null) continue;
            phTotal++;
            string s = string.IsNullOrEmpty(r.source) ? "none" : r.source;
            phBySrc.TryGetValue(s, out int c); phBySrc[s] = c + 1;
            if (s != "none") phAi++;
        }

        lock (_stateLock)
        {
            _macPhFilteredTotal = phTotal;
            _macPhFilteredBySrc = phBySrc;
            _macPhFilteredAi = phAi;
            _macPhFilteredTomato = phTom;
            _macPhFilteredAnim = phAnim;
            _macPhFilteredGenBySrc = phGenBySrc;
        }
    }

    private static void SyncDbPhColumnsFromHitsLocked(
        IntPtr db, string libraryKey, List<MacPhDbRowSnap> snaps, List<PhRule> rules, List<List<int>> hitsPerRule,
        HashSet<string> exc, out int updatedCount)
    {
        updatedCount = 0;
        EnsurePhRulesSnapshot(out _, out _, out int curVer, out string curSig);

        // Rebuild first-matching enabled rule (including exceptions so ph_exc_rule stays accurate!)
        var activeRuleById = new Dictionary<int, string>();
        for (int rIdx = 0; rIdx < rules.Count; rIdx++)
        {
            var r = rules[rIdx];
            if (r == null || !r.enabled) continue;
            string rName = (r.name ?? "").Trim();
            var hits = hitsPerRule[rIdx];
            for (int hi = 0; hi < hits.Count; hi++)
            {
                int id = hits[hi];
                if (!activeRuleById.ContainsKey(id)) activeRuleById[id] = rName;
            }
        }

        // For rows that are in exc, determine which enabled rule would have matched them (for ph_exc_rule)
        var excRuleById = new Dictionary<int, string>();
        if (exc != null && exc.Count > 0)
        {
            var enabledCompiled = rules.Where(r => r != null && r.enabled).Select(CompilePhRule).Where(cr => cr != null).ToList();
            if (enabledCompiled.Count > 0)
            {
                var excSnaps = new List<MacPhDbRowSnap>();
                for (int i = 0; i < snaps.Count; i++)
                    if (IsPhExceptionHit(exc, snaps[i].QqMediaKey, snaps[i].RepPath)) excSnaps.Add(snaps[i]);
                if (excSnaps.Count > 0)
                {
                    var excIds = excSnaps.Select(x => x.Id).ToList();
                    var prompts = LoadPromptsForLibImageIdsLocked(db, libraryKey, excIds);
                    foreach (var sn in excSnaps)
                    {
                        prompts.TryGetValue(sn.Id, out string pr);
                        string hit = MatchPhRules(enabledCompiled, BuildPhInput(sn.Source, sn.Model, pr ?? "", sn.Prm));
                        if (!string.IsNullOrEmpty(hit)) excRuleById[sn.Id] = hit;
                    }
                }
            }
        }

        var updates = new List<(int Id, string PhRule, string PhExcRule)>();
        for (int i = 0; i < snaps.Count; i++)
        {
            var sn = snaps[i];
            activeRuleById.TryGetValue(sn.Id, out string newRule);
            newRule ??= "";
            excRuleById.TryGetValue(sn.Id, out string newExc);
            newExc ??= "";
            bool changed = !string.Equals(sn.OldPhRule, newRule, StringComparison.Ordinal)
                || !string.Equals(sn.OldPhExcRule, newExc, StringComparison.Ordinal);
            if (changed || sn.OldPhVer == 0)
                updates.Add((sn.Id, newRule, newExc));
        }

        bool isSavepoint = BeginSqliteTxOrSavepointLocked(db, "phsync", out string spName);
        bool committed = false;
        try
        {
            using (var clrNone = new SqliteStmtScope(db,
                "UPDATE library_image SET ph_rule = '', ph_exc_rule = '', ph_ver = 0 WHERE library_key = ?1 AND source = 'none' AND (ph_rule != '' OR ph_exc_rule != '' OR ph_ver != 0);"))
            {
                SqliteNative.BindText(clrNone.Stmt, 1, libraryKey);
                SqliteNative.StepDoneOrThrow(db, clrNone.Stmt);
            }
            if (updates.Count > 0)
            {
                using var updStmt = new SqliteStmtScope(db,
                    "UPDATE library_image SET ph_rule = ?1, ph_exc_rule = ?2, ph_ver = ?3 WHERE id = ?4;");
                foreach (var u in updates)
                {
                    SqliteNative.Reset(updStmt.Stmt);
                    SqliteNative.ClearBindings(updStmt.Stmt);
                    SqliteNative.BindText(updStmt.Stmt, 1, u.PhRule);
                    SqliteNative.BindText(updStmt.Stmt, 2, u.PhExcRule);
                    SqliteNative.BindInt(updStmt.Stmt, 3, curVer);
                    SqliteNative.BindInt(updStmt.Stmt, 4, u.Id);
                    SqliteNative.StepDoneOrThrow(db, updStmt.Stmt);
                }
                updatedCount = updates.Count;
                lock (_macPhMemoLock)
                {
                    foreach (var u in updates)
                        if (_macPhMemoById.TryGetValue(u.Id, out var mr)) mr.LastPhVer = curVer;
                }
            }
            SetMetaTextLocked(db, "ph_sig:" + libraryKey, curSig);
            SetMetaTextLocked(db, "ph_ver:" + libraryKey, curVer.ToString(CultureInfo.InvariantCulture));
            CommitSqliteTxOrSavepointLocked(db, isSavepoint, spName);
            committed = true;
        }
        finally
        {
            if (!committed) RollbackSqliteTxOrSavepointLocked(db, isSavepoint, spName);
        }

        InvalidateMacRecordCache();
        UpdateMacPhFilteredStatsInMemory(snaps, activeRuleById);
    }

    private static void ScheduleMacPhRecount(string libraryKey)
    {
        if (string.IsNullOrEmpty(libraryKey)) return;
        int myToken = Interlocked.Increment(ref _macPhRecountToken);
        _macPhRecountRunning = true;
        ThreadPool.QueueUserWorkItem(delegate
        {
            RunMacPhRecountBackground(myToken, libraryKey);
        });
    }

    private static void RunMacPhRecountBackground(int myToken, string libraryKey)
    {
        lock (_macPhRecountRunLock)
        {
            if (myToken != Volatile.Read(ref _macPhRecountToken) || !_running)
            {
                if (myToken == Volatile.Read(ref _macPhRecountToken)) _macPhRecountRunning = false;
                return;
            }
            _macPhRecountRunning = true;
            long reprojBefore = Interlocked.Read(ref _macFullReprojectCountTotal);
            long filesBefore = Interlocked.Read(ref _macPhFilesOpenedTotal);
            int evalRows = 0, updRows = 0;
            try
            {
                string curLib = GetCurrentLibraryKeyMac();
                if (!string.Equals(curLib, libraryKey, StringComparison.Ordinal)) return;
                var rules = CurrentPhRules();
                EnsurePhRulesSnapshot(out _, out var exc, out _, out _);
                lock (_cacheFileLock)
                {
                    if (myToken != Volatile.Read(ref _macPhRecountToken) || !_running) return;
                    IntPtr db = EnsureCacheDbOpenedLocked();
                    var snaps = LoadMacPhRowSnapsLocked(db, libraryKey);
                    if (EvaluateMacPhRulesLocked(db, libraryKey, snaps, rules, rules, exc, maxTodo: -1, out var hitsPerRule, out evalRows))
                    {
                        if (myToken != Volatile.Read(ref _macPhRecountToken) || !_running) return;
                        SyncDbPhColumnsFromHitsLocked(db, libraryKey, snaps, rules, hitsPerRule, exc, out updRows);
                    }
                }
                Interlocked.Increment(ref _prmStatVer);
            }
            catch (Exception ex)
            {
                LogError("后台重算过滤图规则命中数失败", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _macPhLastRecountFullReproject, Interlocked.Read(ref _macFullReprojectCountTotal) - reprojBefore);
                Interlocked.Exchange(ref _macPhLastRecountFilesOpened, Interlocked.Read(ref _macPhFilesOpenedTotal) - filesBefore);
                Volatile.Write(ref _macPhLastRecountRowsEvaluated, evalRows);
                Volatile.Write(ref _macPhLastRecountRowsUpdated, updRows);
                Interlocked.Increment(ref _macPhRecountSeq);
                if (myToken == Volatile.Read(ref _macPhRecountToken)) _macPhRecountRunning = false;
            }
        }
    }

    private static void RefreshCurrentLibraryPhAndStatsMac()
    {
        var sw = Stopwatch.StartNew();
        long reprojBefore = Interlocked.Read(ref _macFullReprojectCountTotal);
        long filesBefore = Interlocked.Read(ref _macPhFilesOpenedTotal);
        CaptureLibraryStateSnapshotMac(null, out string libKey, out _, out string curFolder, out string libKind, out var roots);
        if (string.IsNullOrEmpty(libKey)) return;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            EnsureLibraryPhEvaluatedLocked(db, libKey);
            InvalidateMacRecordCache();
            int.TryParse(GetMetaTextLocked(db, "proj_deduped:" + libKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out int deduped);
            RefreshLibraryStatsFromSqliteLocked(db, libKey, roots, deduped, curFolder, libKind);
        }
        sw.Stop();
        Interlocked.Exchange(ref _macPhLastEditMs, sw.ElapsedMilliseconds);
        Interlocked.Exchange(ref _macPhLastEditFullReproject, Interlocked.Read(ref _macFullReprojectCountTotal) - reprojBefore);
        Interlocked.Exchange(ref _macPhLastEditFilesOpened, Interlocked.Read(ref _macPhFilesOpenedTotal) - filesBefore);
    }

    private static Dictionary<string, object> BuildCountingPhRulesResponse(List<PhRule> rules, int excCount)
    {
        return new Dictionary<string, object>
        {
            { "ok", true },
            { "filter_on", _config.ph_filter },
            { "matched", -1 },
            { "exceptions", excCount },
            { "using_defaults", _config.ph_rules == null },
            { "counting", true },
            { "rules", rules.Select(r => (object)PhRuleJson(r, -1)).ToList() },
            { "params", PhParamsStatus() }
        };
    }

    private static Dictionary<string, object> GetPhRulesPayloadMac(bool quick = false, bool syncDbOnHit = false)
    {
        var rules = CurrentPhRules();
        EnsurePhRulesSnapshot(out _, out var exc, out _, out _);
        string libKey = GetCurrentLibraryKeyMac();

        if (quick && _macPhRecountRunning && !string.IsNullOrEmpty(libKey))
            return BuildCountingPhRulesResponse(rules, exc.Count);

        var counts = new int[rules.Count];
        int matched = 0;
        int quickLimit = quick ? GetMacPhQuickLimit() : -1;

        if (!string.IsNullOrEmpty(libKey))
        {
            bool acquired = quick ? Monitor.TryEnter(_cacheFileLock, 30) : true;
            if (!quick) Monitor.Enter(_cacheFileLock);
            if (!acquired)
            {
                ScheduleMacPhRecount(libKey);
                return BuildCountingPhRulesResponse(rules, exc.Count);
            }
            try
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                var snaps = LoadMacPhRowSnapsLocked(db, libKey);
                bool completed = EvaluateMacPhRulesLocked(db, libKey, snaps, rules, rules, exc, quickLimit, out var hitsPerRule, out _);
                if (!completed)
                {
                    ScheduleMacPhRecount(libKey);
                    return BuildCountingPhRulesResponse(rules, exc.Count);
                }
                if (syncDbOnHit || !quick)
                    SyncDbPhColumnsFromHitsLocked(db, libKey, snaps, rules, hitsPerRule, exc, out _);
                var anyEnabled = new HashSet<int>();
                for (int i = 0; i < rules.Count; i++)
                {
                    counts[i] = hitsPerRule[i].Count;
                    if (rules[i] != null && rules[i].enabled) anyEnabled.UnionWith(hitsPerRule[i]);
                }
                matched = anyEnabled.Count;
            }
            finally
            {
                Monitor.Exit(_cacheFileLock);
            }
        }

        List<ImageRecord> transSnap;
        lock (_stateLock) { transSnap = new List<ImageRecord>(_macTransientRecords); }
        var compiled = transSnap.Count > 0 ? rules.Select(CompilePhRule).ToList() : null;
        foreach (var r in transSnap)
        {
            if (r == null || r.source == "none") continue;
            if (!IsPhExceptionHit(exc, r))
            {
                PhInput inp = null;
                for (int i = 0; i < compiled.Count; i++)
                {
                    if (compiled[i] == null) continue;
                    if (inp == null) inp = PhInputOf(r);
                    if (MatchPhRule(compiled[i], inp)) counts[i]++;
                }
            }
            if (PhRuleOf(r) != null) matched++;
        }

        return new Dictionary<string, object>
        {
            { "ok", true },
            { "filter_on", _config.ph_filter },
            { "matched", matched },
            { "exceptions", exc.Count },
            { "using_defaults", _config.ph_rules == null },
            { "counting", false },
            { "rules", rules.Select((r, i) => (object)PhRuleJson(r, counts[i])).ToList() },
            { "params", PhParamsStatus() }
        };
    }

    private static Dictionary<string, object> HandleMacPhEditFast(bool rulesChanged)
    {
        var sw = Stopwatch.StartNew();
        long reprojBefore = Interlocked.Read(ref _macFullReprojectCountTotal);
        long filesBefore = Interlocked.Read(ref _macPhFilesOpenedTotal);
        Dictionary<string, object> res;
        if (!rulesChanged)
        {
            // Toggle filter_on only: zero SQLite projection rebuild, zero files opened, stats update instantly via StatsWithPhLocked!
            res = GetPhRulesPayloadMac(quick: true, syncDbOnHit: false);
        }
        else
        {
            // Rule list edited/reset: inline if dirty rows <= quickLimit (fast <50ms), else immediate counting=true + background recount!
            res = GetPhRulesPayloadMac(quick: true, syncDbOnHit: true);
        }
        sw.Stop();
        Interlocked.Exchange(ref _macPhLastEditMs, sw.ElapsedMilliseconds);
        Interlocked.Exchange(ref _macPhLastEditFullReproject, Interlocked.Read(ref _macFullReprojectCountTotal) - reprojBefore);
        Interlocked.Exchange(ref _macPhLastEditFilesOpened, Interlocked.Read(ref _macPhFilesOpenedTotal) - filesBefore);
        return res;
    }

    private static List<ImageRecord> PhRuleRecordsMac(FilterSpec spec)
    {
        if (spec == null || spec.ph_rule == null) return new List<ImageRecord>();
        var rule = ClonePhRuleForBrowse(spec.ph_rule);
        if (CompilePhRule(rule) == null) return new List<ImageRecord>();

        EnsurePhRulesSnapshot(out _, out var exc, out _, out _);
        string libKey = GetCurrentLibraryKeyMac();
        var hitIds = new List<int>();
        if (!string.IsNullOrEmpty(libKey))
        {
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                var snaps = LoadMacPhRowSnapsLocked(db, libKey);
                var single = new List<PhRule> { rule };
                if (EvaluateMacPhRuleBatchLocked(db, libKey, snaps, single, CurrentPhRules(), exc, maxTodo: -1, out var batchHits, out _)
                    && batchHits != null && batchHits.Count == 1)
                {
                    hitIds = batchHits[0];
                }
            }
        }

        List<ImageRecord> transSnap;
        lock (_stateLock) { transSnap = new List<ImageRecord>(_macTransientRecords); }
        var transHits = new List<ImageRecord>();
        if (transSnap.Count > 0)
        {
            var cr = CompilePhRule(rule);
            foreach (var r in transSnap)
                if (r != null && r.source != "none" && !IsPhExceptionHit(exc, r) && MatchPhRule(cr, PhInputOf(r)))
                    transHits.Add(r);
        }

        var combined = LoadRecordsByOrderedIdsMac(libKey, hitIds, transHits);
        foreach (var tr in transHits)
            if (!combined.Any(x => x.id == tr.id)) combined.Add(tr);
        string sort = (spec.sort ?? "").StartsWith("star_", StringComparison.Ordinal) ? "new" : spec.sort;
        return SortRecords(combined, sort);
    }

    private static Dictionary<string, object> QueryPhRuleRecordsMac(FilterSpec spec, int page, int pageSize)
    {
        pageSize = ClampPageSize(pageSize);
        int sameVersion = _sameVersion;
        var matched = spec.ph_rule != null ? PhRuleRecordsMac(spec) : new List<ImageRecord>();
        int total = matched.Count;
        int pages = Math.Max(1, (total + pageSize - 1) / pageSize);
        page = Math.Max(1, Math.Min(page, pages));
        int start = Math.Max(0, (page - 1) * pageSize);
        int end = Math.Min(total, start + pageSize);
        var slice = matched.GetRange(start, end - start);

        var items = BuildRichItemsJsonMac(slice, stacks: null, specialTarget: null, includeParamsBrief: false, starTimesSnap: null);
        QueueTomatoChecks(slice);
        return new Dictionary<string, object>
        {
            { "total", total },
            { "files", total },
            { "page", page },
            { "pages", pages },
            { "page_size", pageSize },
            { "run_id", RunId },
            { "same_version", sameVersion },
            { "items", items },
            { "special", new Dictionary<string, object>
                {
                    { "kind", "rule" },
                    { "ok", spec.ph_rule != null },
                    { "error", spec.ph_rule_error ?? "" },
                    { "needs_params", spec.ph_rule != null && PhRuleNeedsParams(spec.ph_rule) },
                    { "rule_id", spec.ph_rule != null ? (spec.ph_rule.id ?? "") : "" },
                    { "rule_name", spec.ph_rule != null ? (spec.ph_rule.name ?? "") : "" }
                }
            }
        };
    }
}
