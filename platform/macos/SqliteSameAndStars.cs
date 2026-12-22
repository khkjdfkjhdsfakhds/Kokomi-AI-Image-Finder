using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private readonly struct GlobalCandidateRowMac
    {
        public readonly long FileId;
        public readonly string Path;
        public readonly long Mtime;
        public readonly long Size;
        public readonly long StDev;
        public readonly long StIno;
        public readonly string Source;
        public readonly string Model;
        public readonly string Family;
        public readonly string QqMediaKey;
        public readonly string ContentMd5;
        public readonly bool HasPrompt;
        public readonly ulong PromptKey;
        public readonly int SimState;
        public readonly ulong SimP;
        public readonly ulong SimD;
        public readonly bool IsTomato;
        public readonly int TomatoDir;
        public readonly string TomatoSrcPath;
        public readonly bool HasTomatoMeta;

        public GlobalCandidateRowMac(
            long fileId, string path, long mtime, long size, long stDev, long stIno,
            string source, string model, string family, string qqMediaKey, string contentMd5,
            bool hasPrompt, ulong promptKey, int simState, ulong simP, ulong simD,
            bool isTomato, int tomatoDir, string tomatoSrcPath, bool hasTomatoMeta)
        {
            FileId = fileId; Path = path; Mtime = mtime; Size = size; StDev = stDev; StIno = stIno;
            Source = source; Model = model; Family = family; QqMediaKey = qqMediaKey; ContentMd5 = contentMd5;
            HasPrompt = hasPrompt; PromptKey = promptKey; SimState = simState; SimP = simP; SimD = simD;
            IsTomato = isTomato; TomatoDir = tomatoDir; TomatoSrcPath = tomatoSrcPath; HasTomatoMeta = hasTomatoMeta;
        }
    }

    // ---------- prompt_key Backfill & Global Candidate Enumeration ----------
    private static void EnsurePromptKeysComputedLocked(IntPtr db)
    {
        bool anyMissing = false;
        using (var chk = new SqliteStmtScope(db,
            "SELECT 1 FROM file_payload WHERE prompt != '' AND (prompt_key = 0 OR prompt_key_ver < ?1) LIMIT 1;"))
        {
            SqliteNative.BindInt(chk.Stmt, 1, PromptKeyVer);
            if (SqliteNative.Step(chk.Stmt) == SqliteNative.Row) anyMissing = true;
        }
        if (!anyMissing) return;

        var updates = new List<(long FileId, long PromptKey)>();
        using (var sel = new SqliteStmtScope(db, @"
            SELECT fp.file_id, f.source, fp.prompt, fp.prompt_lower, fp.neg_start
            FROM file_payload fp
            JOIN file f ON f.file_id = fp.file_id
            WHERE fp.prompt != '' AND (fp.prompt_key = 0 OR fp.prompt_key_ver < ?1);"))
        {
            SqliteNative.BindInt(sel.Stmt, 1, PromptKeyVer);
            while (SqliteNative.Step(sel.Stmt) == SqliteNative.Row)
            {
                long fid = SqliteNative.ColumnInt64(sel.Stmt, 0);
                string src = SqliteNative.ColText(sel.Stmt, 1);
                string pr = SqliteNative.ColText(sel.Stmt, 2);
                string prLow = SqliteNative.ColText(sel.Stmt, 3);
                int negStart = SqliteNative.ColumnInt(sel.Stmt, 4);
                ulong pk = 1UL;
                if (!string.IsNullOrEmpty(src) && src != "none")
                {
                    if (prLow.Length == 0 && pr.Length > 0) prLow = BuildSearchLower(pr, out negStart);
                    pk = PromptKeyOf(prLow, negStart);
                }
                updates.Add((fid, unchecked((long)pk)));
            }
        }
        if (updates.Count == 0) return;

        SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
        bool committed = false;
        try
        {
            using var upFp = new SqliteStmtScope(db,
                "UPDATE file_payload SET prompt_key = ?1, prompt_key_ver = ?2 WHERE file_id = ?3;");
            using var upLi = new SqliteStmtScope(db,
                "UPDATE library_image SET prompt_key = ?1 WHERE rep_file_id = ?2 AND has_tomato_meta = 0;");
            foreach (var u in updates)
            {
                SqliteNative.Reset(upFp.Stmt);
                SqliteNative.ClearBindings(upFp.Stmt);
                SqliteNative.BindInt64(upFp.Stmt, 1, u.PromptKey);
                SqliteNative.BindInt(upFp.Stmt, 2, PromptKeyVer);
                SqliteNative.BindInt64(upFp.Stmt, 3, u.FileId);
                SqliteNative.StepDoneOrThrow(db, upFp.Stmt);

                SqliteNative.Reset(upLi.Stmt);
                SqliteNative.ClearBindings(upLi.Stmt);
                SqliteNative.BindInt64(upLi.Stmt, 1, u.PromptKey);
                SqliteNative.BindInt64(upLi.Stmt, 2, u.FileId);
                SqliteNative.StepDoneOrThrow(db, upLi.Stmt);
            }
            SqliteNative.ExecOrThrow(db, "COMMIT;");
            committed = true;
        }
        finally
        {
            if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
        }
    }

    private static void SqliteForEachGlobalCandidate(Action<GlobalCandidateRowMac> visitor)
    {
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            EnsurePromptKeysComputedLocked(db);
            using var stmt = new SqliteStmtScope(db, $@"
                SELECT f.file_id, f.path, f.mtime, f.size, f.st_dev, f.st_ino,
                       f.source, f.model, f.family, f.qq_media_key, f.content_md5,
                       COALESCE(fp.prompt != '', 0), COALESCE(fp.prompt_key, 0),
                       COALESCE(fa.sim_state, -1), COALESCE(fa.sim_p, 0), COALESCE(fa.sim_d, 0),
                       COALESCE(fa.tomato_state, -1), COALESCE(fa.tomato_dir, 0), COALESCE(fa.tomato_src_path, ''),
                       COALESCE(fa.tomato_meta_state, -1), COALESCE(fa.tomato_meta_src_mtime, 0), COALESCE(fa.tomato_meta_src_size, 0),
                       COALESCE(fa.tomato_meta_model_ver, 0), COALESCE(fa.tomato_meta_src, ''), COALESCE(fa.tomato_meta_model, ''),
                       COALESCE(fa.tomato_meta_family, ''), COALESCE(fa.tomato_meta_prompt, '')
                FROM file f
                LEFT JOIN file_payload fp ON fp.file_id = f.file_id
                LEFT JOIN file_analysis fa ON fa.file_id = f.file_id AND fa.mtime = f.mtime AND fa.size = f.size
                WHERE {ActiveTrashExcludeFileSql("f")};");
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                long fid = SqliteNative.ColumnInt64(stmt.Stmt, 0);
                string path = SqliteNative.ColText(stmt.Stmt, 1);
                long mtime = SqliteNative.ColumnInt64(stmt.Stmt, 2);
                long size = SqliteNative.ColumnInt64(stmt.Stmt, 3);
                long stDev = SqliteNative.ColumnInt64(stmt.Stmt, 4);
                long stIno = SqliteNative.ColumnInt64(stmt.Stmt, 5);
                string src = SqliteNative.ColText(stmt.Stmt, 6);
                if (string.IsNullOrEmpty(src)) src = "none";
                string mdl = SqliteNative.ColText(stmt.Stmt, 7);
                string fam = SqliteNative.ColText(stmt.Stmt, 8);
                if (fam.Length == 0 && src != "none" && mdl.Length > 0) fam = ComputeFamilyMac(src, mdl);
                string qqmk = SqliteNative.ColText(stmt.Stmt, 9);
                string cmd5 = SqliteNative.ColText(stmt.Stmt, 10);
                bool hasPrompt = SqliteNative.ColumnInt(stmt.Stmt, 11) != 0;
                ulong promptKey = unchecked((ulong)SqliteNative.ColumnInt64(stmt.Stmt, 12));
                int simSt = SqliteNative.ColumnInt(stmt.Stmt, 13);
                ulong simP = unchecked((ulong)SqliteNative.ColumnInt64(stmt.Stmt, 14));
                ulong simD = unchecked((ulong)SqliteNative.ColumnInt64(stmt.Stmt, 15));
                int tomState = SqliteNative.ColumnInt(stmt.Stmt, 16);
                int tomDir = SqliteNative.ColumnInt(stmt.Stmt, 17);
                string tomSrcPath = SqliteNative.ColText(stmt.Stmt, 18);
                int tmState = SqliteNative.ColumnInt(stmt.Stmt, 19);
                long tmSrcMtime = SqliteNative.ColumnInt64(stmt.Stmt, 20);
                long tmSrcSize = SqliteNative.ColumnInt64(stmt.Stmt, 21);
                int tmMv = SqliteNative.ColumnInt(stmt.Stmt, 22);
                string tmSrc = SqliteNative.ColText(stmt.Stmt, 23);
                string tmModel = SqliteNative.ColText(stmt.Stmt, 24);
                string tmFam = SqliteNative.ColText(stmt.Stmt, 25);
                string tmPrompt = SqliteNative.ColText(stmt.Stmt, 26);

                bool hasTomMeta = false;
                ApplyLayer2TomatoMetaOverlay(
                    ref src, ref mdl, ref fam, ref hasPrompt, ref hasTomMeta,
                    path, mtime, size, tomState, tomSrcPath,
                    tmState, tmSrcMtime, tmSrcSize, tmMv, tmSrc, tmModel, tmFam, tmPrompt);
                if (hasTomMeta)
                {
                    string tmLow = BuildSearchLower(tmPrompt, out int tmNeg);
                    promptKey = PromptKeyOf(tmLow, tmNeg);
                }
                else if (src == "none")
                {
                    promptKey = 1UL;
                }

                visitor(new GlobalCandidateRowMac(
                    fid, path, mtime, size, stDev, stIno,
                    string.Intern(src),
                    mdl.Length == 0 ? "" : string.Intern(mdl),
                    fam.Length == 0 ? "" : string.Intern(fam),
                    qqmk, cmd5, hasPrompt, promptKey, simSt, simP, simD,
                    tomState == 1, tomDir, tomSrcPath, hasTomMeta));
            }
        }
    }

    private static Dictionary<long, string> SqliteLoadNormalizedPromptsForFileIdsMac(IReadOnlyList<long> fileIds)
    {
        var result = new Dictionary<long, string>();
        if (fileIds == null || fileIds.Count == 0) return result;
        var distinct = fileIds.Where(x => x > 0).Distinct().ToList();
        if (distinct.Count == 0) return result;

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            const int chunk = 400;
            for (int off = 0; off < distinct.Count; off += chunk)
            {
                var slice = distinct.GetRange(off, Math.Min(chunk, distinct.Count - off));
                var marks = new List<string>(slice.Count);
                for (int i = 0; i < slice.Count; i++) marks.Add("?" + (i + 1));
                using var stmt = new SqliteStmtScope(db, $@"
                    SELECT f.file_id, f.path, f.mtime, f.size, f.source,
                           COALESCE(fp.prompt, ''), COALESCE(fp.prompt_lower, ''), COALESCE(fp.neg_start, -1),
                           COALESCE(fa.tomato_state, -1), COALESCE(fa.tomato_src_path, ''),
                           COALESCE(fa.tomato_meta_state, -1), COALESCE(fa.tomato_meta_src_mtime, 0),
                           COALESCE(fa.tomato_meta_src_size, 0), COALESCE(fa.tomato_meta_model_ver, 0),
                           COALESCE(fa.tomato_meta_src, ''), COALESCE(fa.tomato_meta_prompt, '')
                    FROM file f
                    LEFT JOIN file_payload fp ON fp.file_id = f.file_id
                    LEFT JOIN file_analysis fa ON fa.file_id = f.file_id AND fa.mtime = f.mtime AND fa.size = f.size
                    WHERE f.file_id IN ({string.Join(",", marks)});");
                for (int i = 0; i < slice.Count; i++) SqliteNative.BindInt64(stmt.Stmt, i + 1, slice[i]);
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                {
                    long fid = SqliteNative.ColumnInt64(stmt.Stmt, 0);
                    string path = SqliteNative.ColText(stmt.Stmt, 1);
                    long mtime = SqliteNative.ColumnInt64(stmt.Stmt, 2);
                    long size = SqliteNative.ColumnInt64(stmt.Stmt, 3);
                    string src = SqliteNative.ColText(stmt.Stmt, 4);
                    if (string.IsNullOrEmpty(src)) src = "none";
                    string pr = SqliteNative.ColText(stmt.Stmt, 5);
                    string prLow = SqliteNative.ColText(stmt.Stmt, 6);
                    int negStart = SqliteNative.ColumnInt(stmt.Stmt, 7);
                    int tState = SqliteNative.ColumnInt(stmt.Stmt, 8);
                    string tSrcPath = SqliteNative.ColText(stmt.Stmt, 9);
                    int tmState = SqliteNative.ColumnInt(stmt.Stmt, 10);
                    long tmMtime = SqliteNative.ColumnInt64(stmt.Stmt, 11);
                    long tmSize = SqliteNative.ColumnInt64(stmt.Stmt, 12);
                    int tmMv = SqliteNative.ColumnInt(stmt.Stmt, 13);
                    string tmSrc = SqliteNative.ColText(stmt.Stmt, 14);
                    string tmPrompt = SqliteNative.ColText(stmt.Stmt, 15);

                    if (src == "none" && tState == 1 && tmState == 1 && tmMv == CurrentModelVer
                        && !string.IsNullOrEmpty(tmSrc) && tmSrc != "none"
                        && IsTomatoMetaSourceFresh(path, mtime, size, tSrcPath, tmMtime, tmSize))
                    {
                        pr = tmPrompt;
                        prLow = pr.Length > 0 ? BuildSearchLower(pr, out negStart) : "";
                        if (pr.Length == 0) negStart = -1;
                    }
                    else if (prLow.Length == 0 && pr.Length > 0)
                    {
                        prLow = BuildSearchLower(pr, out negStart);
                    }
                    string norm = NormalizedPositivePromptText(prLow, negStart);
                    if (norm.Length > 0) result[fid] = norm;
                }
            }
        }
        return result;
    }

    private static ImageRecord SqliteLoadRecordByPathOrFileIdMac(long fileId, string path)
    {
        AssertCacheLockOrderMac();
        if (fileId <= 0 && string.IsNullOrEmpty(path)) return null;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            string where = fileId > 0 ? "f.file_id = ?1" : "f.path = ?1";
            using var stmt = new SqliteStmtScope(db, $@"
                SELECT f.file_id, f.path, f.mtime, f.size, f.st_dev, f.st_ino,
                       f.source, f.model, f.family, f.origin_tag, f.sender_qq, f.chat_time,
                       f.display_hint, f.qq_media_key, f.content_md5, f.account_id,
                       COALESCE(fp.prompt, ''), COALESCE(fp.prompt_lower, ''), COALESCE(fp.neg_start, -1), COALESCE(fp.prompt_key, 0),
                       COALESCE(fa.anim_kind, ''), COALESCE(fa.tomato_state, -1), COALESCE(fa.tomato_dir, 0), COALESCE(fa.tomato_src_path, ''),
                       COALESCE(fa.sim_state, -1), COALESCE(fa.sim_p, 0), COALESCE(fa.sim_d, 0),
                       COALESCE(fa.prm_state, -1), fa.prm_w, fa.prm_h, fa.prm_aw, fa.prm_ah,
                       fa.prm_steps, fa.prm_cfg, COALESCE(fa.prm_seed, ''), COALESCE(fa.prm_sampler, ''), COALESCE(fa.prm_software, ''),
                       fa.prm_gen, COALESCE(fa.prm_gen_ver, 0),
                       COALESCE(fa.tomato_meta_state, -1), COALESCE(fa.tomato_meta_src_mtime, 0), COALESCE(fa.tomato_meta_src_size, 0),
                       COALESCE(fa.tomato_meta_model_ver, 0), COALESCE(fa.tomato_meta_src, ''), COALESCE(fa.tomato_meta_model, ''),
                       COALESCE(fa.tomato_meta_family, ''), COALESCE(fa.tomato_meta_prompt, '')
                FROM file f
                LEFT JOIN file_payload fp ON fp.file_id = f.file_id
                LEFT JOIN file_analysis fa ON fa.file_id = f.file_id AND fa.mtime = f.mtime AND fa.size = f.size
                WHERE {where}
                LIMIT 1;");
            if (fileId > 0) SqliteNative.BindInt64(stmt.Stmt, 1, fileId);
            else SqliteNative.BindText(stmt.Stmt, 1, path);
            if (SqliteNative.Step(stmt.Stmt) != SqliteNative.Row) return null;

            long fid = SqliteNative.ColumnInt64(stmt.Stmt, 0);
            string fpath = SqliteNative.ColText(stmt.Stmt, 1);
            long fmtime = SqliteNative.ColumnInt64(stmt.Stmt, 2);
            long fsize = SqliteNative.ColumnInt64(stmt.Stmt, 3);
            long stDev = SqliteNative.ColumnInt64(stmt.Stmt, 4);
            long stIno = SqliteNative.ColumnInt64(stmt.Stmt, 5);
            string src = SqliteNative.ColText(stmt.Stmt, 6);
            if (string.IsNullOrEmpty(src)) src = "none";
            string mdl = SqliteNative.ColText(stmt.Stmt, 7);
            string fam = SqliteNative.ColText(stmt.Stmt, 8);
            string origin = SqliteNative.ColText(stmt.Stmt, 9);
            string senderQq = SqliteNative.ColText(stmt.Stmt, 10);
            long chatTime = SqliteNative.ColumnInt64(stmt.Stmt, 11);
            long dispHint = SqliteNative.ColumnInt64(stmt.Stmt, 12);
            string qqmk = SqliteNative.ColText(stmt.Stmt, 13);
            string cmd5 = SqliteNative.ColText(stmt.Stmt, 14);
            string acctId = SqliteNative.ColText(stmt.Stmt, 15);
            string pr = SqliteNative.ColText(stmt.Stmt, 16);
            string prLow = SqliteNative.ColText(stmt.Stmt, 17);
            int negStart = SqliteNative.ColumnInt(stmt.Stmt, 18);
            ulong promptKey = unchecked((ulong)SqliteNative.ColumnInt64(stmt.Stmt, 19));
            string animStr = SqliteNative.ColText(stmt.Stmt, 20);
            int tomState = SqliteNative.ColumnInt(stmt.Stmt, 21);
            int tomDir = SqliteNative.ColumnInt(stmt.Stmt, 22);
            string tomSrcPath = SqliteNative.ColText(stmt.Stmt, 23);
            int simSt = SqliteNative.ColumnInt(stmt.Stmt, 24);
            ulong simP = unchecked((ulong)SqliteNative.ColumnInt64(stmt.Stmt, 25));
            ulong simD = unchecked((ulong)SqliteNative.ColumnInt64(stmt.Stmt, 26));
            PhParams prm = ReadPhParamsFromStmt(stmt.Stmt, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36);
            string prmGen = SqliteNative.ColumnType(stmt.Stmt, 37) == SqliteNative.TypeNull ? null : SqliteNative.ColText(stmt.Stmt, 37);
            int prmGenVer = SqliteNative.ColumnInt(stmt.Stmt, 38);
            if (prm != null) { prm.Gen = prmGen; prm.GenOld = prmGenVer == 1; }

            bool hasPrompt = pr.Length > 0;
            bool hasTomMeta = false;
            string tmPrompt = SqliteNative.ColText(stmt.Stmt, 46);
            ApplyLayer2TomatoMetaOverlay(
                ref src, ref mdl, ref fam, ref hasPrompt, ref hasTomMeta,
                fpath, fmtime, fsize, tomState, tomSrcPath,
                SqliteNative.ColumnInt(stmt.Stmt, 39), SqliteNative.ColumnInt64(stmt.Stmt, 40), SqliteNative.ColumnInt64(stmt.Stmt, 41),
                SqliteNative.ColumnInt(stmt.Stmt, 42), SqliteNative.ColText(stmt.Stmt, 43), SqliteNative.ColText(stmt.Stmt, 44),
                SqliteNative.ColText(stmt.Stmt, 45), tmPrompt);
            if (hasTomMeta)
            {
                pr = tmPrompt;
                prLow = pr.Length > 0 ? BuildSearchLower(pr, out negStart) : "";
                if (pr.Length == 0) negStart = -1;
                promptKey = PromptKeyOf(prLow, negStart);
            }
            else if (prLow.Length == 0 && pr.Length > 0)
            {
                prLow = BuildSearchLower(pr, out negStart);
            }
            if (src != "none" && promptKey == 0UL && prLow.Length > 0)
                promptKey = PromptKeyOf(prLow, negStart);
            else if (src == "none")
                promptKey = 1UL;

            char animCh = '\0';
            if (animStr == "g") animCh = 'g';
            else if (animStr == "w") animCh = 'w';
            else if (animStr == "-") animCh = '-';

            var rec = new ImageRecord
            {
                _fileId = fid,
                _stDev = stDev,
                _stIno = stIno,
                path = fpath,
                name = Path.GetFileName(fpath) ?? "",
                mtime = fmtime,
                size = fsize,
                chat_time = chatTime,
                display_time = IsValidChatTimeTicks(chatTime) ? chatTime : (dispHint > 0 ? dispHint : fmtime),
                source = string.Intern(src),
                model = mdl.Length == 0 ? "" : string.Intern(mdl),
                model_lower = mdl.Length == 0 ? "" : string.Intern(LowerShared(mdl)),
                origin_tag = origin.Length == 0 ? "" : string.Intern(origin),
                sender_qq = senderQq,
                md5 = qqmk,
                content_md5 = cmd5,
                account = acctId,
                prompt = pr,
                prompt_lower = prLow,
                neg_start = negStart,
                _promptKey = promptKey,
                promptKey = promptKey,
                promptKeyFor = prLow,
                _payloadLoaded = true,
                _isTomato = tomState == 1,
                _tomatoDir = tomDir,
                _tomatoSrcPath = tomSrcPath,
                tomatoMeta = hasTomMeta,
                prm = prm,
                _prmGen = prmGen,
                _prmGenVer = prmGenVer,
                anim = animCh,
                simHashed = simSt == 1,
                simFailed = simSt == 0,
                simP = simP,
                simD = simD
            };
            return rec;
        }
    }

    private static PhParams SqliteLoadPhParamsForRecordMac(ImageRecord m, bool computeIfMissing = true)
    {
        if (m == null || m.source == "none") return null;
        if (m.prm != null) return m.prm;
        AssertCacheLockOrderMac();
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            string sql = m._fileId > 0
                ? @"SELECT COALESCE(prm_state, -1), prm_w, prm_h, prm_aw, prm_ah,
                           prm_steps, prm_cfg, COALESCE(prm_seed, ''), COALESCE(prm_sampler, ''), COALESCE(prm_software, ''),
                           prm_gen, COALESCE(prm_gen_ver, 0)
                    FROM file_analysis WHERE file_id = ?1 AND mtime = ?2 AND size = ?3 LIMIT 1;"
                : @"SELECT COALESCE(fa.prm_state, -1), fa.prm_w, fa.prm_h, fa.prm_aw, fa.prm_ah,
                           fa.prm_steps, fa.prm_cfg, COALESCE(fa.prm_seed, ''), COALESCE(fa.prm_sampler, ''), COALESCE(fa.prm_software, ''),
                           fa.prm_gen, COALESCE(fa.prm_gen_ver, 0)
                    FROM file_analysis fa JOIN file f ON f.file_id = fa.file_id
                    WHERE f.path = ?1 AND fa.mtime = ?2 AND fa.size = ?3 LIMIT 1;";
            using var stmt = new SqliteStmtScope(db, sql);
            if (m._fileId > 0) SqliteNative.BindInt64(stmt.Stmt, 1, m._fileId);
            else SqliteNative.BindText(stmt.Stmt, 1, m.path);
            SqliteNative.BindInt64(stmt.Stmt, 2, m.mtime);
            SqliteNative.BindInt64(stmt.Stmt, 3, m.size);
            if (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                var p = ReadPhParamsFromStmt(stmt.Stmt, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9);
                if (p != null)
                {
                    p.Gen = SqliteNative.ColumnType(stmt.Stmt, 10) == SqliteNative.TypeNull ? null : SqliteNative.ColText(stmt.Stmt, 10);
                    p.GenOld = SqliteNative.ColumnInt(stmt.Stmt, 11) == 1;
                    m.prm = p;
                    if (m._prmGen == null && p.Gen != null) m._prmGen = p.Gen;
                    return p;
                }
            }
        }
        if (!computeIfMissing || string.IsNullOrEmpty(m.path) || !File.Exists(m.path)) return null;
        try
        {
            EnsureRecordPayloadLoadedMac(m);
            var det = BuildPromptDetail(m);
            int aw, ah;
            if (!TryReadImageDims(m.path, out aw, out ah)) { aw = -1; ah = -1; }
            var p = PhParamsFromDet(det, aw, ah);
            m.prm = p;
            return p;
        }
        catch { return null; }
    }

    // ---------- Path & Library Membership Helpers (Separated from SimEntry.Lib!) ----------
    private static bool PathUnderAnyRootMac(string path, IReadOnlyList<string> roots, bool recursive)
    {
        if (string.IsNullOrEmpty(path) || roots == null || roots.Count == 0) return false;
        for (int i = 0; i < roots.Count; i++)
        {
            string r = roots[i];
            if (string.IsNullOrEmpty(r)) continue;
            string pref = DirectoryPrefix(r);
            if (path.StartsWith(pref, PathComparison) && (recursive || IsDirectChild(path, pref)))
                return true;
        }
        return false;
    }

    private static bool IsPathInCurrentLibraryMac(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        List<string> roots;
        bool recursive;
        lock (_stateLock)
        {
            roots = _currentRoots.Count > 0
                ? new List<string>(_currentRoots)
                : (!string.IsNullOrEmpty(_currentFolder) && Path.IsPathRooted(_currentFolder)
                    ? new List<string> { _currentFolder }
                    : new List<string>());
            recursive = _currentRecursive;
        }
        return PathUnderAnyRootMac(path, roots, recursive);
    }

    /// <summary>
    /// 找包含该路径的最具体已保存图库名称作为外库展示标签：
    /// 优先普通文件夹 / 单 QQ 号（folder / qq_single），其次多账号（qq_multi），最后全部 QQ（qq_all）。
    /// </summary>
    private static string ResolveForeignLibraryLabelMac(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        var favs = FolderFavsSnapshot();
        string bestName = "";
        int bestRank = -1; // 3 = folder/qq_single, 2 = qq_multi, 1 = qq_all
        for (int i = 0; i < favs.Count; i++)
        {
            var f = favs[i];
            if (f == null) continue;
            var roots = FolderFavRoots(f);
            if (!PathUnderAnyRootMac(path, roots, true)) continue;
            int rank = string.Equals(f.kind, "qq_all", StringComparison.OrdinalIgnoreCase) ? 1
                : (string.Equals(f.kind, "qq_multi", StringComparison.OrdinalIgnoreCase) ? 2 : 3);
            if (rank > bestRank)
            {
                bestRank = rank;
                bestName = string.IsNullOrEmpty(f.name) ? (f.path ?? "") : f.name;
                if (bestRank == 3) break;
            }
        }
        return bestName;
    }

    // ---------- Cached Per-Library Same / Twin / SamePrompt Overlay ----------
    private sealed class LibSameOverlayMac
    {
        public string CacheKey = "";
        public int SameVer;
        public Dictionary<int, (SameGroup Group, ImageRecord Twin)> Twins = new();
        public Dictionary<int, SameGroup> GroupsById = new();
        public HashSet<SameGroup> DupGroups = new();
        public HashSet<int> DupIds = new();
        public int ActiveDupCount;
        public HashSet<int> SamePromptIds = new();
        public Dictionary<string, int> BorrowedBySource = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> BorrowedGenCounts = new(StringComparer.OrdinalIgnoreCase);
        public int BorrowedAiDelta;
    }

    private static readonly object _libSameOverlayLock = new object();
    private static LibSameOverlayMac _libSameOverlay;

    private static LibSameOverlayMac GetLibSameOverlayMac(IntPtr db, string libKey)
    {
        var v = _sameView;
        if (v == null || string.IsNullOrEmpty(libKey) || (v.Groups == 0 && v.Prompts.Count == 0))
            return null;

        int projGen = Volatile.Read(ref _macProjCacheGen);
        string cacheKey = $"{libKey}|{v.Ver}|{projGen}|{_phVer}|{_trashVersion}|{_genVer}|{_config.ph_filter}";
        lock (_libSameOverlayLock)
        {
            if (_libSameOverlay != null && _libSameOverlay.CacheKey == cacheKey)
                return _libSameOverlay;
        }

        var ov = new LibSameOverlayMac { CacheKey = cacheKey, SameVer = v.Ver };
        bool phOn = _config.ph_filter;
        var onceGroup = new HashSet<SameGroup>();
        var promptCheckCandidates = new List<(int Id, long RepFileId, string RepPath, string Qqmk, string Src, bool HasTomMeta, ulong PromptKey, ImageRecord Twin)>();

        var phHiddenIds = phOn ? new HashSet<int>() : null;
        using (var stmt = new SqliteStmtScope(db, @"
            SELECT li.id, li.rep_file_id, li.rep_path, li.qq_media_key, li.source, li.ph_rule, li.prompt_key, li.has_tomato_meta, li.is_tomato, li.anim_kind
            FROM library_image li
            WHERE li.library_key = ?1;"))
        {
            SqliteNative.BindText(stmt.Stmt, 1, libKey);
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                int id = SqliteNative.ColumnInt(stmt.Stmt, 0);
                long repFid = SqliteNative.ColumnInt64(stmt.Stmt, 1);
                string repPath = SqliteNative.ColText(stmt.Stmt, 2);
                string qqmk = SqliteNative.ColText(stmt.Stmt, 3);
                string src = SqliteNative.ColText(stmt.Stmt, 4);
                if (string.IsNullOrEmpty(src)) src = "none";
                string phRule = SqliteNative.ColText(stmt.Stmt, 5);
                ulong pkey = unchecked((ulong)SqliteNative.ColumnInt64(stmt.Stmt, 6));
                bool hasTomMeta = SqliteNative.ColumnInt(stmt.Stmt, 7) != 0;
                bool isTom = SqliteNative.ColumnInt(stmt.Stmt, 8) != 0;
                string animK = SqliteNative.ColText(stmt.Stmt, 9);
                bool isAnim = animK == "g" || animK == "w";

                SameGroup g = null;
                if (qqmk.Length > 0) v.ByMd5.TryGetValue(qqmk.ToLowerInvariant(), out g);
                if (g == null && repPath.Length > 0) v.ByPath.TryGetValue(repPath, out g);
                if (g != null) ov.GroupsById[id] = g;

                if (phOn && phRule.Length > 0)
                {
                    phHiddenIds.Add(id);
                    continue;
                }

                if (g != null && !onceGroup.Add(g)) ov.DupGroups.Add(g);

                ImageRecord twin = null;
                if (src == "none" && g != null)
                {
                    if (g.Twin != null && IsTwinUsable(g.Twin)) twin = g.Twin;
                    else if (g.TwinCandidates != null)
                    {
                        for (int ci = 0; ci < g.TwinCandidates.Length; ci++)
                            if (!ReferenceEquals(g.TwinCandidates[ci], g.Twin) && IsTwinUsable(g.TwinCandidates[ci]))
                            { twin = g.TwinCandidates[ci]; break; }
                    }
                    if (twin != null)
                    {
                        ov.Twins[id] = (g, twin);
                        ov.BorrowedBySource.TryGetValue(twin.source, out int bc);
                        ov.BorrowedBySource[twin.source] = bc + 1;
                        if (!isTom && !isAnim) ov.BorrowedAiDelta++;
                        if (twin.source == "novelai")
                        {
                            string gc = NaiGenOf(twin);
                            if (!string.IsNullOrEmpty(gc))
                            {
                                foreach (char ch in GenCodes)
                                    if (gc.IndexOf(ch) >= 0)
                                    {
                                        string gn = GenSourceName(ch);
                                        ov.BorrowedGenCounts.TryGetValue(gn, out int gcCnt);
                                        ov.BorrowedGenCounts[gn] = gcCnt + 1;
                                    }
                            }
                        }
                    }
                }

                if (v.Prompts.Count > 0)
                {
                    if (twin != null)
                    {
                        if (FindSamePromptBucket(v, twin) != null) ov.SamePromptIds.Add(id);
                    }
                    else if (src != "none" && phRule.Length == 0 && pkey > 1UL && v.Prompts.ContainsKey(pkey))
                    {
                        promptCheckCandidates.Add((id, repFid, repPath, qqmk, src, hasTomMeta, pkey, null));
                    }
                }
            }
        }

        if (ov.DupGroups.Count > 0)
        {
            foreach (var kv in ov.GroupsById)
            {
                if (ov.DupGroups.Contains(kv.Value))
                {
                    ov.DupIds.Add(kv.Key);
                    if (phHiddenIds == null || !phHiddenIds.Contains(kv.Key)) ov.ActiveDupCount++;
                }
            }
        }

        if (promptCheckCandidates.Count > 0)
        {
            var fids = promptCheckCandidates.Select(c => c.RepFileId).Where(x => x > 0).Distinct().ToList();
            var normByFid = LoadNormalizedPromptsLocked(db, fids);
            foreach (var c in promptCheckCandidates)
            {
                if (!v.Prompts.TryGetValue(c.PromptKey, out var buckets)) continue;
                if (!normByFid.TryGetValue(c.RepFileId, out string norm) || string.IsNullOrEmpty(norm)) continue;
                for (int bi = 0; bi < buckets.Length; bi++)
                {
                    if (buckets[bi].DistinctCount > 1 && string.Equals(buckets[bi].NormPos, norm, StringComparison.Ordinal))
                    {
                        ov.SamePromptIds.Add(c.Id);
                        break;
                    }
                }
            }
        }

        lock (_libSameOverlayLock) { _libSameOverlay = ov; }
        return ov;
    }

    private static Dictionary<long, string> LoadNormalizedPromptsLocked(IntPtr db, List<long> distinctFileIds)
    {
        var result = new Dictionary<long, string>();
        if (distinctFileIds == null || distinctFileIds.Count == 0) return result;
        const int chunk = 400;
        for (int off = 0; off < distinctFileIds.Count; off += chunk)
        {
            var slice = distinctFileIds.GetRange(off, Math.Min(chunk, distinctFileIds.Count - off));
            var marks = new List<string>(slice.Count);
            for (int i = 0; i < slice.Count; i++) marks.Add("?" + (i + 1));
            using var stmt = new SqliteStmtScope(db, $@"
                SELECT f.file_id, f.path, f.mtime, f.size, f.source,
                       COALESCE(fp.prompt, ''), COALESCE(fp.prompt_lower, ''), COALESCE(fp.neg_start, -1),
                       COALESCE(fa.tomato_state, -1), COALESCE(fa.tomato_src_path, ''),
                       COALESCE(fa.tomato_meta_state, -1), COALESCE(fa.tomato_meta_src_mtime, 0),
                       COALESCE(fa.tomato_meta_src_size, 0), COALESCE(fa.tomato_meta_model_ver, 0),
                       COALESCE(fa.tomato_meta_src, ''), COALESCE(fa.tomato_meta_prompt, '')
                FROM file f
                LEFT JOIN file_payload fp ON fp.file_id = f.file_id
                LEFT JOIN file_analysis fa ON fa.file_id = f.file_id AND fa.mtime = f.mtime AND fa.size = f.size
                WHERE f.file_id IN ({string.Join(",", marks)});");
            for (int i = 0; i < slice.Count; i++) SqliteNative.BindInt64(stmt.Stmt, i + 1, slice[i]);
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                long fid = SqliteNative.ColumnInt64(stmt.Stmt, 0);
                string path = SqliteNative.ColText(stmt.Stmt, 1);
                long mtime = SqliteNative.ColumnInt64(stmt.Stmt, 2);
                long size = SqliteNative.ColumnInt64(stmt.Stmt, 3);
                string src = SqliteNative.ColText(stmt.Stmt, 4);
                if (string.IsNullOrEmpty(src)) src = "none";
                string pr = SqliteNative.ColText(stmt.Stmt, 5);
                string prLow = SqliteNative.ColText(stmt.Stmt, 6);
                int negStart = SqliteNative.ColumnInt(stmt.Stmt, 7);
                int tState = SqliteNative.ColumnInt(stmt.Stmt, 8);
                string tSrcPath = SqliteNative.ColText(stmt.Stmt, 9);
                int tmState = SqliteNative.ColumnInt(stmt.Stmt, 10);
                long tmMtime = SqliteNative.ColumnInt64(stmt.Stmt, 11);
                long tmSize = SqliteNative.ColumnInt64(stmt.Stmt, 12);
                int tmMv = SqliteNative.ColumnInt(stmt.Stmt, 13);
                string tmSrc = SqliteNative.ColText(stmt.Stmt, 14);
                string tmPrompt = SqliteNative.ColText(stmt.Stmt, 15);

                if (src == "none" && tState == 1 && tmState == 1 && tmMv == CurrentModelVer
                    && !string.IsNullOrEmpty(tmSrc) && tmSrc != "none"
                    && IsTomatoMetaSourceFresh(path, mtime, size, tSrcPath, tmMtime, tmSize))
                {
                    pr = tmPrompt;
                    prLow = pr.Length > 0 ? BuildSearchLower(pr, out negStart) : "";
                    if (pr.Length == 0) negStart = -1;
                }
                else if (prLow.Length == 0 && pr.Length > 0)
                {
                    prLow = BuildSearchLower(pr, out negStart);
                }
                string norm = NormalizedPositivePromptText(prLow, negStart);
                if (norm.Length > 0) result[fid] = norm;
            }
        }
        return result;
    }

    private static Dictionary<string, int> EnrichMacStatsWithSame(Dictionary<string, int> baseStats)
    {
        if (baseStats == null) return null;
        var res = new Dictionary<string, int>(baseStats, StringComparer.OrdinalIgnoreCase);
        string libKey = GetCurrentLibraryKeyMac();
        LibSameOverlayMac ov = null;
        if (!string.IsNullOrEmpty(libKey) && _sameView != null && (_sameView.Groups > 0 || _sameView.Prompts.Count > 0))
        {
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                ov = GetLibSameOverlayMac(db, libKey);
            }
        }
        int borrowed = ov != null ? ov.Twins.Count : 0;
        if (ov != null)
        {
            foreach (var kv in ov.BorrowedBySource)
            {
                res.TryGetValue(kv.Key, out int cur);
                res[kv.Key] = cur + kv.Value;
            }
            foreach (var kv in ov.BorrowedGenCounts)
            {
                res.TryGetValue(kv.Key, out int cur);
                res[kv.Key] = cur + kv.Value;
            }
            if (ov.BorrowedAiDelta > 0)
            {
                res.TryGetValue("ai", out int curAi);
                res["ai"] = curAi + ov.BorrowedAiDelta;
            }
        }
        res.TryGetValue("all", out int allN);
        res.TryGetValue("none", out int noneN);
        res["meta"] = Math.Max(0, allN - noneN) + borrowed;
        res["borrowed"] = borrowed;
        res["twin"] = borrowed;
        res["dup"] = ov != null ? ov.ActiveDupCount : 0;
        res["sprompt"] = ov != null ? ov.SamePromptIds.Count : 0;
        return res;
    }

    // ---------- Special Views (same_image_to / same_prompt_to) ----------
    private static Dictionary<string, object> QuerySpecialRecordsMac(FilterSpec spec, int page, int pageSize)
    {
        int sameVersion = _sameVersion;
        var matched = SpecialMatched(spec, out ImageRecord target);
        int files = matched.Count;
        Dictionary<ImageRecord, StackInfo> stacks = null;
        Dictionary<int, ImageRecord> stackHidden = null;
        bool noStack = spec.same_image_to > 0;
        if (spec.stack && !noStack)
            matched = StackRecords(matched, spec.open_stacks, out stacks, out stackHidden);

        int total = matched.Count;
        int pages = Math.Max(1, (total + pageSize - 1) / pageSize);
        page = Math.Max(1, Math.Min(page, pages));
        int start = Math.Max(0, (page - 1) * pageSize);
        int end = Math.Min(total, start + pageSize);
        var slice = matched.GetRange(start, end - start);

        var items = BuildRichItemsJsonMac(slice, stacks, spec.same_prompt_to > 0 || spec.same_image_to > 0 ? target : null,
            includeParamsBrief: true, starTimesSnap: null);

        QueueTomatoChecks(slice);
        return new Dictionary<string, object>
        {
            { "total", total }, { "files", files }, { "page", page }, { "pages", pages }, { "page_size", pageSize },
            { "run_id", RunId }, { "same_version", sameVersion }, { "items", items },
            { "special", new Dictionary<string, object>
                {
                    { "kind", spec.same_prompt_to > 0 ? "prompt" : "same" },
                    { "target_id", target != null ? target.id : -1 },
                    { "target_name", target != null ? target.name : "" },
                    { "ok", target != null }
                }
            }
        };
    }

    /// <summary>
    /// 在不违反锁顺序（绝不在 _srcLock 内拿 _cacheFileLock）的前提下，为一组记录构建完整的 v2.0 列表项 JSON。
    /// 供 QuerySpecialRecordsMac、QueryCrossLibStarredRecordsMac 等共用。
    /// </summary>
    private static List<Dictionary<string, object>> BuildRichItemsJsonMac(
        List<ImageRecord> slice,
        Dictionary<ImageRecord, StackInfo> stacks,
        ImageRecord specialTarget,
        bool includeParamsBrief,
        Dictionary<string, long> starTimesSnap)
    {
        var starSnap = GetStarKeysSnapshot();
        var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Dictionary<string, string> acctLabels;
        lock (_stateLock)
        {
            acctLabels = new Dictionary<string, string>(_currentAccounts.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var a in _currentAccounts) if (!string.IsNullOrEmpty(a.Id) && !acctLabels.ContainsKey(a.Id)) acctLabels[a.Id] = a.Label;
        }

        // Phase 1 (before _srcLock): load payloads, tomato flags, same/twin/same_prompt, paramsBrief, sources
        var md5s = new List<string>(slice.Count);
        var preTomatoMap = new Dictionary<ImageRecord, bool>(slice.Count);
        var preParamsMap = includeParamsBrief ? new Dictionary<ImageRecord, Dictionary<string, object>>(slice.Count) : null;
        var preSameMap = new Dictionary<ImageRecord, (SameGroup Group, ImageRecord Twin, string TwinLib, int SamePromptN, string Gen)>(slice.Count);

        foreach (var r in slice)
        {
            if (r == null) continue;
            EnsureRecordPayloadLoadedMac(r);
            if (r.prm == null && r._fileId > 0 && r.source != "none") SqliteLoadPhParamsForRecordMac(r, computeIfMissing: false);
            var g = SameOf(r);
            var tw = TwinOf(r);
            var mt = tw ?? r;
            if (tw != null)
            {
                EnsureRecordPayloadLoadedMac(tw);
                if (tw.prm == null && tw._fileId > 0 && tw.source != "none") SqliteLoadPhParamsForRecordMac(tw, computeIfMissing: false);
            }
            if (!preTomatoMap.ContainsKey(r))
                preTomatoMap[r] = IsTomatoRecord(r);
            int sp = SamePromptCount(r);
            string gen = mt.source == "novelai" ? NaiGenOf(mt) : null;
            string twLib = tw != null ? TwinLibOf(g, tw) : "";
            preSameMap[r] = (g, tw, twLib, sp, gen);

            if (includeParamsBrief)
            {
                var pm = ParamsBrief(r);
                if (pm != null) preParamsMap[r] = pm;
            }
            if (!string.IsNullOrEmpty(r.md5) && r.md5.Length == 32) md5s.Add(r.md5);
            else if (!string.IsNullOrEmpty(r.content_md5) && r.content_md5.Length == 32) md5s.Add(r.content_md5);
        }

        var fetchedSources = SqliteQuerySourcesForMd5sMac(md5s, out int archGen, out bool srcFailed);
        var items = new List<Dictionary<string, object>>(slice.Count);
        lock (_srcLock)
        {
            MergeFetchedSourcesIntoMemLocked(fetchedSources, md5s, archGen, false, srcFailed);
            foreach (var r in slice)
            {
                if (r == null) continue;
                if (r.origin_tag != "drop") HydrateSourceDisplayFieldsLocked(r);
                bool preTom = preTomatoMap.TryGetValue(r, out bool tk) && tk;
                var item = ItemJsonWithPreviewLocked(r, starSnap, acctLabels, PromptPreview(r.prompt), (r.prompt ?? "").Length, preTom,
                    preSameMap.TryGetValue(r, out var siSame) ? siSame : default);
                if (stacks != null && stacks.TryGetValue(r, out var si))
                {
                    var ids = new List<int>(si.Members.Count);
                    int starred = 0;
                    foreach (var x in si.Members) { ids.Add(x.id); if (IsRecordStarred(x, starSnap)) starred++; }
                    item["stack"] = new Dictionary<string, object>
                    {
                        { "key", si.Key }, { "n", si.Members.Count }, { "ids", ids },
                        { "open", si.Open }, { "index", si.Index }, { "starred", starred }
                    };
                    if (!si.Open && starred > 0) item["starred"] = true;
                }
                if (specialTarget != null && r.id == specialTarget.id) item["is_target"] = true;
                if (preParamsMap != null && preParamsMap.TryGetValue(r, out var pm)) item["prm"] = pm;
                string lib = ForeignLibName(r.id);
                if (!string.IsNullOrEmpty(lib)) item["lib"] = lib;
                if (starTimesSnap != null && TryGetRecordStarTime(r, starTimesSnap, out long stMs) && stMs > 0)
                    item["starred_at"] = epoch.AddMilliseconds(stMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                items.Add(item);
            }
        }
        return items;
    }

    // ---------- Cross-Library StarScope (SQLite-Backed Over Overlapping FolderFavRoots) ----------
    private static List<FileProjRow> QueryStarredFileRowsMac(IEnumerable<string> starKeys)
    {
        var result = new List<FileProjRow>();
        if (starKeys == null) return result;
        var md5Set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pathSet = new HashSet<string>(PathComparer);
        foreach (string k in starKeys)
        {
            if (string.IsNullOrEmpty(k)) continue;
            if (k.StartsWith("path:", StringComparison.Ordinal))
            {
                string p = k.Substring(5);
                if (p.Length > 0)
                {
                    pathSet.Add(p);
                    string alt = AlternatePathStarKey(p);
                    if (alt.StartsWith("path:", StringComparison.Ordinal)) pathSet.Add(alt.Substring(5));
                }
            }
            else if (k.Length == 32)
            {
                md5Set.Add(k.ToLowerInvariant());
            }
        }
        if (md5Set.Count == 0 && pathSet.Count == 0) return result;

        var seenFileIds = new HashSet<long>();
        const string selectSql = @"
            SELECT f.file_id, f.path, f.account_id, f.mtime, f.size, f.source, f.model, f.family,
                   f.display_hint, f.origin_tag, f.qq_media_key, f.content_md5, f.sender_qq, f.chat_time,
                   EXISTS(SELECT 1 FROM file_payload fp WHERE fp.file_id = f.file_id AND fp.prompt != ''),
                   COALESCE(fa.anim_kind, ''), COALESCE(fa.tomato_state, -1), COALESCE(fa.tomato_dir, 0), COALESCE(fa.tomato_src_path, ''),
                   fa.prm_gen, COALESCE(fa.prm_gen_ver, 0),
                   COALESCE(fa.tomato_meta_state, -1), COALESCE(fa.tomato_meta_src_mtime, 0), COALESCE(fa.tomato_meta_src_size, 0),
                   COALESCE(fa.tomato_meta_model_ver, 0), COALESCE(fa.tomato_meta_src, ''), COALESCE(fa.tomato_meta_model, ''),
                   COALESCE(fa.tomato_meta_family, ''), COALESCE(fa.tomato_meta_prompt, '')
            FROM file f
            LEFT JOIN file_analysis fa ON fa.file_id = f.file_id AND fa.mtime = f.mtime AND fa.size = f.size ";

        void ReadStmt(IntPtr stmt)
        {
            while (SqliteNative.Step(stmt) == SqliteNative.Row)
            {
                long fid = SqliteNative.ColumnInt64(stmt, 0);
                if (!seenFileIds.Add(fid)) continue;
                string p = SqliteNative.ColText(stmt, 1);
                if (string.IsNullOrEmpty(p) || !File.Exists(p)) continue;
                long fmtime = SqliteNative.ColumnInt64(stmt, 3);
                long fsize = SqliteNative.ColumnInt64(stmt, 4);
                string src = SqliteNative.ColText(stmt, 5);
                if (string.IsNullOrEmpty(src)) src = "none";
                string mdl = SqliteNative.ColText(stmt, 6);
                string fam = SqliteNative.ColText(stmt, 7);
                if (fam.Length == 0 && src != "none" && mdl.Length > 0) fam = ComputeFamilyMac(src, mdl);
                bool hasPrompt = SqliteNative.ColumnInt(stmt, 14) != 0;
                int tomState = SqliteNative.ColumnInt(stmt, 16);
                string tomSrcPath = SqliteNative.ColText(stmt, 18);
                bool hasTomMeta = false;
                ApplyLayer2TomatoMetaOverlay(
                    ref src, ref mdl, ref fam, ref hasPrompt, ref hasTomMeta,
                    p, fmtime, fsize, tomState, tomSrcPath,
                    SqliteNative.ColumnInt(stmt, 21), SqliteNative.ColumnInt64(stmt, 22), SqliteNative.ColumnInt64(stmt, 23),
                    SqliteNative.ColumnInt(stmt, 24), SqliteNative.ColText(stmt, 25), SqliteNative.ColText(stmt, 26),
                    SqliteNative.ColText(stmt, 27), SqliteNative.ColText(stmt, 28));
                result.Add(new FileProjRow
                {
                    FileId = fid, Path = p, AccountId = SqliteNative.ColText(stmt, 2),
                    Mtime = fmtime, Size = fsize,
                    Source = string.Intern(src), Model = mdl, Family = fam,
                    DisplayHint = SqliteNative.ColumnInt64(stmt, 8), OriginTag = SqliteNative.ColText(stmt, 9),
                    QqMediaKey = SqliteNative.ColText(stmt, 10), ContentMd5 = SqliteNative.ColText(stmt, 11),
                    SenderQq = SqliteNative.ColText(stmt, 12), ChatTime = SqliteNative.ColumnInt64(stmt, 13),
                    HasPrompt = hasPrompt, AnimKind = SqliteNative.ColText(stmt, 15),
                    TomatoState = tomState, TomatoDir = SqliteNative.ColumnInt(stmt, 17), TomatoSrcPath = tomSrcPath,
                    PrmGen = SqliteNative.ColumnType(stmt, 19) == SqliteNative.TypeNull ? null : SqliteNative.ColText(stmt, 19),
                    PrmGenVer = SqliteNative.ColumnInt(stmt, 20), HasTomatoMeta = hasTomMeta
                });
            }
        }

        string trashFilter = ActiveTrashExcludeFileSql("f");
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            const int chunk = 400;
            var md5List = md5Set.ToList();
            for (int off = 0; off < md5List.Count; off += chunk)
            {
                var slice = md5List.GetRange(off, Math.Min(chunk, md5List.Count - off));
                var marks = new List<string>(slice.Count);
                for (int i = 0; i < slice.Count; i++) marks.Add("?" + (i + 1));
                string inList = string.Join(",", marks);
                using var stmt = new SqliteStmtScope(db,
                    selectSql + $"WHERE (f.qq_media_key IN ({inList}) OR f.content_md5 IN ({inList})) AND {trashFilter};");
                for (int i = 0; i < slice.Count; i++) SqliteNative.BindText(stmt.Stmt, i + 1, slice[i]);
                ReadStmt(stmt.Stmt);
            }
            var pathList = pathSet.ToList();
            for (int off = 0; off < pathList.Count; off += chunk)
            {
                var slice = pathList.GetRange(off, Math.Min(chunk, pathList.Count - off));
                var marks = new List<string>(slice.Count);
                for (int i = 0; i < slice.Count; i++) marks.Add("?" + (i + 1));
                using var stmt = new SqliteStmtScope(db,
                    selectSql + $"WHERE f.path IN ({string.Join(",", marks)}) AND {trashFilter};");
                for (int i = 0; i < slice.Count; i++) SqliteNative.BindText(stmt.Stmt, i + 1, slice[i]);
                ReadStmt(stmt.Stmt);
            }
        }
        return result;
    }

    private static Dictionary<string, FileProjRow> ElectStarredLogicalRepsMac(
        List<FileProjRow> rows, IReadOnlyList<string> roots, bool recursive, bool dedupe)
    {
        var bestByKey = new Dictionary<string, FileProjRow>(StringComparer.Ordinal);
        if (rows == null || rows.Count == 0 || roots == null || roots.Count == 0) return bestByKey;
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (!PathUnderAnyRootMac(r.Path, roots, recursive)) continue;
            string lkey = (dedupe && !string.IsNullOrEmpty(r.QqMediaKey))
                ? ("m:" + r.QqMediaKey.ToLowerInvariant())
                : ("f:" + r.FileId.ToString(CultureInfo.InvariantCulture));
            if (!bestByKey.TryGetValue(lkey, out var cur) || IsBetterProjCandidate(r, cur))
                bestByKey[lkey] = r;
        }
        return bestByKey;
    }

    private static Dictionary<string, object> GetStarScopesMac()
    {
        var starKeys = GetStarKeysSnapshot();
        var favs = FolderFavsSnapshot();
        string cur, curLibId;
        List<string> curRoots;
        bool curRec, curDedupe;
        lock (_stateLock)
        {
            cur = _currentFolder ?? "";
            curLibId = _currentLibraryId ?? "";
            curRoots = _currentRoots.Count > 0
                ? new List<string>(_currentRoots)
                : (!string.IsNullOrEmpty(cur) && Path.IsPathRooted(cur) ? new List<string> { cur } : new List<string>());
            curRec = _currentRecursive;
            curDedupe = _currentDedupe;
        }

        var starredRows = QueryStarredFileRowsMac(starKeys);
        var curReps = ElectStarredLogicalRepsMac(starredRows, curRoots, curRec, curDedupe);
        int curCount = curReps.Count;

        // Union across all saved libraries + current library (deduped by logical key so overlapping libraries never double-count)
        var allUnionRoots = new List<string>(curRoots);
        foreach (var f in favs)
        {
            if (f == null) continue;
            allUnionRoots.AddRange(FolderFavRoots(f));
        }
        var normAllRoots = NormalizeDistinctRoots(allUnionRoots);
        var allReps = ElectStarredLogicalRepsMac(starredRows, normAllRoots, true, curDedupe);

        var libs = new List<object>(favs.Count);
        for (int i = 0; i < favs.Count; i++)
        {
            var f = favs[i];
            if (f == null || (string.IsNullOrEmpty(f.path) && (f.roots == null || f.roots.Count == 0))) continue;
            bool isCur = IsFavCurrentLibrary(f, cur, curLibId);
            int cnt;
            if (isCur) cnt = curCount;
            else
            {
                var fRoots = FolderFavRoots(f);
                cnt = ElectStarredLogicalRepsMac(starredRows, fRoots, true, curDedupe).Count;
            }
            libs.Add(new Dictionary<string, object>
            {
                { "library_id", f.library_id ?? "" },
                { "path", f.path ?? "" },
                { "name", string.IsNullOrEmpty(f.name) ? (f.path ?? "") : f.name },
                { "kind", f.kind ?? "" },
                { "count", cnt },
                { "current", isCur }
            });
        }

        return new Dictionary<string, object>
        {
            { "ok", true },
            { "all", allReps.Count },
            { "current", curCount },
            { "current_path", cur },
            { "current_library_id", curLibId },
            { "libs", libs }
        };
    }

    private static List<ImageRecord> StarredAcrossLibrariesMac(string scope, List<int> keepIds = null)
    {
        var starTimes = GetStarTimesSnapshot(true);
        if (starTimes.Count == 0 && (keepIds == null || keepIds.Count == 0)) return new List<ImageRecord>();

        var favs = FolderFavsSnapshot();
        List<string> curRoots;
        bool curRec, curDedupe;
        List<ImageRecord> transSnap;
        lock (_stateLock)
        {
            curRoots = _currentRoots.Count > 0
                ? new List<string>(_currentRoots)
                : (!string.IsNullOrEmpty(_currentFolder) && Path.IsPathRooted(_currentFolder) ? new List<string> { _currentFolder } : new List<string>());
            curRec = _currentRecursive;
            curDedupe = _currentDedupe;
            transSnap = _macTransientRecords.Count > 0 ? new List<ImageRecord>(_macTransientRecords) : null;
        }

        List<string> targetRoots;
        string explicitTargetLibLabel = null;
        bool isAllScope = string.IsNullOrEmpty(scope) || string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase);
        if (isAllScope)
        {
            var union = new List<string>(curRoots);
            foreach (var f in favs) if (f != null) union.AddRange(FolderFavRoots(f));
            targetRoots = NormalizeDistinctRoots(union);
        }
        else
        {
            FolderFav matchedFav = null;
            for (int i = 0; i < favs.Count; i++)
            {
                var f = favs[i];
                if (f == null) continue;
                if ((!string.IsNullOrEmpty(f.library_id) && string.Equals(f.library_id, scope, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(f.path) && string.Equals(f.path, scope, PathComparison))
                    || (Path.IsPathRooted(scope) && Path.IsPathRooted(f.path) && string.Equals(StarScopeRoot(f.path), StarScopeRoot(scope), PathComparison)))
                {
                    matchedFav = f;
                    break;
                }
            }
            if (matchedFav != null)
            {
                targetRoots = FolderFavRoots(matchedFav);
                explicitTargetLibLabel = string.IsNullOrEmpty(matchedFav.name) ? matchedFav.path : matchedFav.name;
            }
            else if (Path.IsPathRooted(scope))
            {
                targetRoots = NormalizeDistinctRoots(new[] { scope });
                explicitTargetLibLabel = Path.GetFileName(TrimDirectoryEnd(scope)) ?? scope;
            }
            else
            {
                return new List<ImageRecord>();
            }
        }

        var res = new List<ImageRecord>();
        var seenIds = new HashSet<int>();
        if (starTimes.Count > 0)
        {
            var rows = QueryStarredFileRowsMac(starTimes.Keys);
            var reps = ElectStarredLogicalRepsMac(rows, targetRoots, true, curDedupe);
            if (reps.Count > 0)
            {
                var repList = reps.Values.ToList();
                var candKeys = new List<(long FileId, string Md5)>(repList.Count);
                for (int i = 0; i < repList.Count; i++)
                    candKeys.Add((repList[i].FileId, repList[i].QqMediaKey));
                var curLibMap = SqliteResolveCurrentLibIdsForFilesMac(candKeys);

                for (int i = 0; i < repList.Count; i++)
                {
                    var row = repList[i];
                    ImageRecord rec = null;
                    if (curLibMap.TryGetValue(i, out int curLibId) && curLibId > 0)
                    {
                        if (PathUnderAnyRootMac(row.Path, curRoots, curRec))
                            rec = GetLibraryRecordByIdMac(curLibId);
                    }
                    if (rec == null)
                    {
                        string lbl = explicitTargetLibLabel ?? ResolveForeignLibraryLabelMac(row.Path);
                        rec = GetOrCreateForeignRecordForPathMac(row.FileId, row.Path, lbl);
                    }
                    if (rec != null && seenIds.Add(rec.id))
                    {
                        EnsureRecordPayloadLoadedMac(rec);
                        if (rec.prm == null && rec._fileId > 0 && rec.source != "none") SqliteLoadPhParamsForRecordMac(rec, computeIfMissing: false);
                        res.Add(rec);
                    }
                }
            }
            if (transSnap != null && transSnap.Count > 0)
            {
                var starKeysSet = new HashSet<string>(starTimes.Keys, PathComparer);
                foreach (var tr in transSnap)
                {
                    if (tr == null || seenIds.Contains(tr.id)) continue;
                    if (!PathUnderAnyRootMac(tr.path, targetRoots, true)) continue;
                    if (IsRecordStarred(tr, starKeysSet) && seenIds.Add(tr.id)) res.Add(tr);
                }
            }
        }
        if (keepIds != null && keepIds.Count > 0)
        {
            foreach (int kid in keepIds)
            {
                if (kid <= 0 || seenIds.Contains(kid)) continue;
                var kr = GetRecordById(kid);
                if (kr != null && kr.origin_tag != "drop" && seenIds.Add(kr.id))
                {
                    EnsureRecordPayloadLoadedMac(kr);
                    if (kr.prm == null && kr._fileId > 0 && kr.source != "none") SqliteLoadPhParamsForRecordMac(kr, computeIfMissing: false);
                    res.Add(kr);
                }
            }
        }
        return res;
    }

    private static Dictionary<string, object> QueryCrossLibStarredRecordsMac(
        FilterSpec spec, int page, int pageSize, string jumpDate, int jumpId)
    {
        int sameVersion = _sameVersion;
        var candidates = StarredAcrossLibrariesMac(spec.star_scope, spec.keep_ids);
        var matched = FilterRecordsFromSnapshot(candidates, spec);
        int files = matched.Count;

        Dictionary<ImageRecord, StackInfo> stacks = null;
        Dictionary<int, ImageRecord> stackHidden = null;
        if (spec.stack)
            matched = StackRecords(matched, spec.open_stacks, out stacks, out stackHidden);

        int total = matched.Count;
        int pages = Math.Max(1, (total + pageSize - 1) / pageSize);
        int jumpedIndex = -1;
        if (!string.IsNullOrEmpty(jumpDate) && (spec.sort == "new" || spec.sort == "old" || string.IsNullOrEmpty(spec.sort)) && total > 0)
        {
            bool newFirst = spec.sort != "old";
            long dayStart = LocalDateToUtcTicks(jumpDate, false), dayEnd = LocalDateToUtcTicks(jumpDate, true);
            if (dayStart >= 0)
            {
                for (int i = 0; i < total; i++)
                {
                    long dt = DisplayTimeOf(matched[i]);
                    if (newFirst ? dt < dayEnd : dt >= dayStart) { jumpedIndex = i; break; }
                }
                if (jumpedIndex < 0) jumpedIndex = total - 1;
            }
        }
        if (jumpId > 0 && stackHidden != null && stackHidden.TryGetValue(jumpId, out var jumpTop)) jumpId = jumpTop.id;
        if (jumpId > 0) for (int i = 0; i < total; i++) if (matched[i].id == jumpId) { jumpedIndex = i; break; }
        if (jumpedIndex >= 0) page = jumpedIndex / pageSize + 1;
        page = Math.Max(1, Math.Min(page, pages));

        int start = Math.Max(0, (page - 1) * pageSize);
        int end = Math.Min(total, start + pageSize);
        var slice = matched.GetRange(start, end - start);
        var starTimesSnap = (spec.sort == "star_new" || spec.sort == "star_old") ? GetStarTimesSnapshot(true) : null;
        var items = BuildRichItemsJsonMac(slice, stacks, specialTarget: null, includeParamsBrief: false, starTimesSnap: starTimesSnap);

        QueueTomatoChecks(slice);
        var res = new Dictionary<string, object>
        {
            { "total", total }, { "files", files }, { "page", page }, { "pages", pages },
            { "page_size", pageSize }, { "run_id", RunId }, { "same_version", sameVersion }, { "items", items }
        };
        if (jumpedIndex >= 0 && jumpedIndex < total) res["jump_id"] = matched[jumpedIndex].id;
        return res;
    }
}
