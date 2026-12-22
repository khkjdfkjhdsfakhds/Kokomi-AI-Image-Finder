using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private static string _currentLibraryKey = "";
    private static string _macStatsLibKey = "";
    private static int _macStatsNtqqCount = 0;
    private static bool _macStatsIsQqExplicit = false;
    private static int _macProjCacheGen = 0;
#if KOKOMI_HOST_TESTING
    private static int _testScanActivateDelayUsed = 0;
    private static int _testQueryLruDelayUsed = 0;
    private static long _macStatsFullRecalcCount = 0;
    private static long _macWatchStatsFullRecalcCount = 0;
    private static long _macStatsDeltaRecalcCount = 0;
#endif
    private static readonly BoundedLruCache<long, ImageRecord> _macRecordLru = new(1024);
    private static readonly BoundedLruCache<(long FileId, long Mtime, long Size), (string Prompt, string PromptLower, int NegStart)> _macPayloadLru = new(128);
    private static readonly List<ImageRecord> _macTransientRecords = new();

    private static string GetCurrentLibraryKeyMac()
    {
        lock (_stateLock) { return _currentLibraryKey ?? ""; }
    }

    private static void CaptureLibraryStateSnapshotMac(
        IReadOnlyList<string> explicitRoots,
        out string libKey, out string libId, out string curFolder, out string libKind, out List<string> rootsCopy)
    {
        lock (_stateLock)
        {
            libKey = _currentLibraryKey ?? "";
            libId = _currentLibraryId ?? "";
            curFolder = _currentFolder ?? "";
            libKind = _currentLibraryKind ?? "";
            if (explicitRoots != null)
                rootsCopy = new List<string>(explicitRoots);
            else if (_currentRoots.Count > 0)
                rootsCopy = new List<string>(_currentRoots);
            else if (curFolder.Length > 0)
                rootsCopy = new List<string> { curFolder };
            else
                rootsCopy = new List<string>();
        }
    }

    private static void InvalidateMacRecordCache()
    {
        Interlocked.Increment(ref _macProjCacheGen);
        _macRecordLru.Clear();
        _macPayloadLru.Clear();
    }

    private static string ComputeLibraryKeyMac(string libraryId, IReadOnlyList<string> roots, bool recursive, bool dedupe)
    {
        if (!string.IsNullOrEmpty(libraryId))
            return $"v3|lib={libraryId}|rec={(recursive ? 1 : 0)}|dedupe={(dedupe ? 1 : 0)}";
        var norm = NormalizeDistinctRoots(roots);
        norm.Sort(PathComparer);
        return $"v2|rec={(recursive ? 1 : 0)}|dedupe={(dedupe ? 1 : 0)}|roots={string.Join("\n", norm)}";
    }

    private static string FileStatSigMac(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? (fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + ":" + fi.Length.ToString(CultureInfo.InvariantCulture)) : "0";
        }
        catch { return "0"; }
    }

    private static string GetExternalSourcesSigMac(IReadOnlyList<string> roots)
    {
        var sb = new StringBuilder(256);
        sb.Append(FileStatSigMac(SourcesTsvPath)).Append('|')
          .Append(FileStatSigMac(PeoplePath)).Append('|')
          .Append(FileStatSigMac(GroupsPath)).Append('|')
          .Append(FileStatSigMac(Path.Combine(DataDir, "qq_map.json")));
        if (roots != null)
        {
            foreach (string r in roots)
                if (!string.IsNullOrEmpty(r) && Path.IsPathRooted(r))
                    sb.Append('|').Append(FileStatSigMac(Path.Combine(r, "qq_map.json")));
        }
        if (!string.IsNullOrEmpty(_config.qq_map_path))
            sb.Append('|').Append(FileStatSigMac(_config.qq_map_path));
        return sb.ToString();
    }

    private sealed class FileProjRow
    {
        public long FileId;
        public string Path = "";
        public string AccountId = "";
        public long Mtime;
        public long Size;
        public string Source = "none";
        public string Model = "";
        public string Family = "";
        public long DisplayHint;
        public string OriginTag = "";
        public string QqMediaKey = "";
        public string ContentMd5 = "";
        public string SenderQq = "";
        public long ChatTime;
        public bool HasPrompt;
        public string AnimKind = "";
        public int TomatoState = -1;
        public int TomatoDir;
        public string TomatoSrcPath = "";
        public string PrmGen;
        public int PrmGenVer;
        public bool HasTomatoMeta;
        public ulong PromptKey;
    }

    private sealed class LogicalProjItem
    {
        public string LogicalKey = "";
        public FileProjRow Rep;
        public string MergedSenderQq = "";
        public string EffectiveSenderQq = "";
        public long RepChatTime;
        public long DisplayTime;
        public readonly List<(long FileId, string AccountId)> Members = new();
        public readonly List<string> MemberPaths = new();
    }

    private static long EffectiveRowDisplayTime(FileProjRow r)
    {
        if (IsValidChatTimeTicks(r.ChatTime)) return r.ChatTime;
        return r.DisplayHint > 0 ? r.DisplayHint : r.Mtime;
    }

    private static bool IsBetterProjCandidate(FileProjRow cand, FileProjRow best)
    {
        bool cAi = !string.IsNullOrEmpty(cand.Source) && cand.Source != "none";
        bool bAi = !string.IsNullOrEmpty(best.Source) && best.Source != "none";
        if (cAi != bAi) return cAi;
        if (cand.HasPrompt != best.HasPrompt) return cand.HasPrompt;
        int t1 = GetPathOriginTier(cand.Path), t2 = GetPathOriginTier(best.Path);
        if (t1 != t2) return t1 > t2;
        if (cand.Size != best.Size) return cand.Size > best.Size;
        int r1 = GetThumbResolutionScore(cand.Path), r2 = GetThumbResolutionScore(best.Path);
        if (r1 != r2) return r1 > r2;
        int e1 = GetExtPriority(Path.GetExtension(cand.Path)), e2 = GetExtPriority(Path.GetExtension(best.Path));
        if (e1 != e2) return e1 > e2;
        long d1 = EffectiveRowDisplayTime(cand), d2 = EffectiveRowDisplayTime(best);
        if (d1 != d2) return d1 > d2;
        if (cand.Mtime != best.Mtime) return cand.Mtime > best.Mtime;
        return string.Compare(cand.Path, best.Path, PathComparison) < 0;
    }

    private static string BuildAccountsCsv(FileProjRow rep, List<(long FileId, string AccountId)> members)
    {
        var list = new List<string>(members.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(rep.AccountId) && seen.Add(rep.AccountId))
            list.Add(rep.AccountId);
        var extras = new List<string>();
        foreach (var m in members)
        {
            if (!string.IsNullOrEmpty(m.AccountId) && seen.Add(m.AccountId))
                extras.Add(m.AccountId);
        }
        extras.Sort(StringComparer.OrdinalIgnoreCase);
        list.AddRange(extras);
        return list.Count == 0 ? "" : string.Join("\n", list);
    }

    private static void ParseAccountsCsv(string csv, out string primary, out string[] extras)
    {
        primary = "";
        extras = null;
        if (string.IsNullOrEmpty(csv)) return;
        string[] parts = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        primary = string.Intern(parts[0]);
        if (parts.Length > 1)
        {
            var exList = new List<string>(parts.Length - 1);
            for (int i = 1; i < parts.Length; i++)
                if (!string.IsNullOrEmpty(parts[i])) exList.Add(string.Intern(parts[i]));
            extras = InternExtraAccounts(exList);
        }
    }

    private static bool IsTomatoMetaSourceFresh(
        string filePath, long fileMtime, long fileSize,
        string tomatoSrcPath, long cachedSrcMtime, long cachedSrcSize)
    {
        if (string.IsNullOrEmpty(tomatoSrcPath))
            return cachedSrcMtime == fileMtime && cachedSrcSize == fileSize;
        if (!PosixFs.TryLStat(tomatoSrcPath, out var st, out _) || !st.IsRegularFile)
            return false;
        return st.MtimeTicks == cachedSrcMtime && st.Size == cachedSrcSize;
    }

    private static void ApplyLayer2TomatoMetaOverlay(
        ref string src, ref string mdl, ref string fam, ref bool hasPrompt, ref bool hasTomatoMeta,
        string filePath, long fileMtime, long fileSize,
        int tomatoState, string tomatoSrcPath,
        int tmState, long tmSrcMtime, long tmSrcSize, int tmModelVer,
        string tmSrc, string tmModel, string tmFam, string tmPrompt)
    {
        if (src != "none" || tomatoState != 1 || tmState != 1 || tmModelVer != CurrentModelVer)
            return;
        if (string.IsNullOrEmpty(tmSrc) || tmSrc == "none")
            return;
        if (!IsTomatoMetaSourceFresh(filePath, fileMtime, fileSize, tomatoSrcPath, tmSrcMtime, tmSrcSize))
            return;
        src = tmSrc;
        mdl = tmModel ?? "";
        fam = !string.IsNullOrEmpty(tmFam) ? tmFam : (mdl.Length > 0 ? ComputeFamilyMac(src, mdl) : "");
        hasPrompt = !string.IsNullOrEmpty(tmPrompt);
        hasTomatoMeta = true;
    }

    private static List<FileProjRow> QueryFilesForProjectionLocked(IntPtr db, IReadOnlyList<string> roots, IReadOnlyList<AccountDescriptor> accounts, bool recursive)
    {
        EnsurePromptKeysComputedLocked(db);
        var normRoots = NormalizeDistinctRoots(roots);
        var list = new List<FileProjRow>();
        if (normRoots.Count == 0) return list;
        var seenFileIds = normRoots.Count > 1 ? new HashSet<long>() : null;

        IntPtr stmt = SqliteNative.PrepareOrThrow(db, $@"
            SELECT f.file_id, f.path, f.account_id, f.mtime, f.size, f.source, f.model, f.family,
                   f.display_hint, f.origin_tag, f.qq_media_key, f.content_md5, f.sender_qq, f.chat_time,
                   CASE WHEN length(COALESCE(fp.prompt, '')) > 0 THEN 1 ELSE 0 END,
                   COALESCE(fa.anim_kind, ''), COALESCE(fa.tomato_state, -1), COALESCE(fa.tomato_dir, 0), COALESCE(fa.tomato_src_path, ''),
                   fa.prm_gen, COALESCE(fa.prm_gen_ver, 0),
                   COALESCE(fa.tomato_meta_state, -1), COALESCE(fa.tomato_meta_src_mtime, 0), COALESCE(fa.tomato_meta_src_size, 0),
                   COALESCE(fa.tomato_meta_model_ver, 0), COALESCE(fa.tomato_meta_src, ''), COALESCE(fa.tomato_meta_model, ''),
                   COALESCE(fa.tomato_meta_family, ''), COALESCE(fa.tomato_meta_prompt, ''),
                   COALESCE(fp.prompt_key, 0)
            FROM file f
            LEFT JOIN file_payload fp ON fp.file_id = f.file_id
            LEFT JOIN file_analysis fa ON fa.file_id = f.file_id AND fa.mtime = f.mtime AND fa.size = f.size
            WHERE f.path >= ?1 AND f.path < ?2
              AND {ActiveTrashExcludeFileSql("f")};");
        try
        {
            foreach (string nr in normRoots)
            {
                PrefixBounds(nr, out string prefix, out string upper);
                SqliteNative.Reset(stmt);
                SqliteNative.ClearBindings(stmt);
                SqliteNative.BindText(stmt, 1, prefix);
                SqliteNative.BindText(stmt, 2, upper);
                while (SqliteNative.Step(stmt) == SqliteNative.Row)
                {
                    long fid = SqliteNative.ColumnInt64(stmt, 0);
                    string p = SqliteNative.ColText(stmt, 1);
                    if (!recursive && !IsDirectChild(p, prefix)) continue;
                    if (seenFileIds != null && !seenFileIds.Add(fid)) continue;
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
                    string tmPrompt = SqliteNative.ColText(stmt, 28);
                    ulong fpPromptKey = unchecked((ulong)SqliteNative.ColumnInt64(stmt, 29));
                    bool hasTomMeta = false;
                    ApplyLayer2TomatoMetaOverlay(
                        ref src, ref mdl, ref fam, ref hasPrompt, ref hasTomMeta,
                        p, fmtime, fsize, tomState, tomSrcPath,
                        SqliteNative.ColumnInt(stmt, 21), SqliteNative.ColumnInt64(stmt, 22), SqliteNative.ColumnInt64(stmt, 23),
                        SqliteNative.ColumnInt(stmt, 24), SqliteNative.ColText(stmt, 25), SqliteNative.ColText(stmt, 26),
                        SqliteNative.ColText(stmt, 27), tmPrompt);
                    ulong effPromptKey = src == "none"
                        ? 1UL
                        : (hasTomMeta
                            ? (tmPrompt.Length > 0 ? PromptKeyOf(BuildSearchLower(tmPrompt, out int tmNeg), tmNeg) : 1UL)
                            : (fpPromptKey > 0UL ? fpPromptKey : 1UL));
                    string acct = ResolveAccountIdForPath(p, accounts);
                    if (string.IsNullOrEmpty(acct)) acct = SqliteNative.ColText(stmt, 2);

                    list.Add(new FileProjRow
                    {
                        FileId = fid,
                        Path = p,
                        AccountId = acct.Length == 0 ? "" : string.Intern(acct),
                        Mtime = fmtime,
                        Size = fsize,
                        Source = string.Intern(src),
                        Model = mdl.Length == 0 ? "" : string.Intern(mdl),
                        Family = fam.Length == 0 ? "" : string.Intern(fam),
                        DisplayHint = SqliteNative.ColumnInt64(stmt, 8),
                        OriginTag = string.Intern(SqliteNative.ColText(stmt, 9)),
                        QqMediaKey = SqliteNative.ColText(stmt, 10),
                        ContentMd5 = SqliteNative.ColText(stmt, 11),
                        SenderQq = SqliteNative.ColText(stmt, 12),
                        ChatTime = SqliteNative.ColumnInt64(stmt, 13),
                        HasPrompt = hasPrompt,
                        AnimKind = SqliteNative.ColText(stmt, 15),
                        TomatoState = tomState,
                        TomatoDir = SqliteNative.ColumnInt(stmt, 17),
                        TomatoSrcPath = tomSrcPath,
                        PrmGen = SqliteNative.ColumnType(stmt, 19) == SqliteNative.TypeNull ? null : SqliteNative.ColText(stmt, 19),
                        PrmGenVer = SqliteNative.ColumnInt(stmt, 20),
                        HasTomatoMeta = hasTomMeta,
                        PromptKey = effPromptKey
                    });
                }
            }
        }
        finally { SqliteNative.Finalize(stmt); }
        return list;
    }

    private static List<LogicalProjItem> BuildLogicalProjectionItems(
        IntPtr db, List<FileProjRow> rows, IReadOnlyList<string> roots, bool dedupe, out int dedupedCount, out bool externalReadFailed)
    {
        dedupedCount = 0;
        externalReadFailed = false;
        var byKey = new Dictionary<string, LogicalProjItem>(rows.Count, StringComparer.Ordinal);
        var logicalList = new List<LogicalProjItem>(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            string lkey = (dedupe && !string.IsNullOrEmpty(r.QqMediaKey))
                ? ("m:" + r.QqMediaKey.ToLowerInvariant())
                : ("f:" + r.FileId.ToString(CultureInfo.InvariantCulture));
            if (!byKey.TryGetValue(lkey, out var item))
            {
                item = new LogicalProjItem
                {
                    LogicalKey = lkey,
                    Rep = r,
                    MergedSenderQq = r.SenderQq
                };
                item.Members.Add((r.FileId, r.AccountId));
                item.MemberPaths.Add(r.Path);
                byKey[lkey] = item;
                logicalList.Add(item);
            }
            else
            {
                dedupedCount++;
                item.Members.Add((r.FileId, r.AccountId));
                item.MemberPaths.Add(r.Path);
                if (IsBetterProjCandidate(r, item.Rep))
                    item.Rep = r;
                if (string.IsNullOrEmpty(item.MergedSenderQq) && !string.IsNullOrEmpty(r.SenderQq))
                    item.MergedSenderQq = r.SenderQq;
            }
        }

        // Enrich with qq_map.json if any map files exist across ANY member copy (e.g. Thumb carries sender key)
        var wantKeys = BuildWantKeysForPaths(rows.Select(r => r.Path));
        bool qqMapFailed = false;
        var qqMap = wantKeys.Count > 0 ? LoadQqMapForKeysLocked(db, roots, wantKeys, out qqMapFailed) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var emptyChunks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var md5s = new List<string>();
        foreach (var it in logicalList)
        {
            if (qqMap.Count > 0)
            {
                string mapped = ResolveSenderQq(it.Rep.Path, emptyChunks, qqMap);
                if (string.IsNullOrEmpty(mapped))
                {
                    for (int i = 0; i < it.MemberPaths.Count; i++)
                    {
                        mapped = ResolveSenderQq(it.MemberPaths[i], emptyChunks, qqMap);
                        if (!string.IsNullOrEmpty(mapped)) break;
                    }
                }
                if (!string.IsNullOrEmpty(mapped)) it.MergedSenderQq = mapped;
            }
            if (!string.IsNullOrEmpty(it.Rep.QqMediaKey) && it.Rep.QqMediaKey.Length == 32)
                md5s.Add(it.Rep.QqMediaKey);
            else if (!string.IsNullOrEmpty(it.Rep.ContentMd5) && it.Rep.ContentMd5.Length == 32)
                md5s.Add(it.Rep.ContentMd5);
        }

        var fetchedSources = SqliteQuerySourcesForMd5sLocked(db, md5s, out int archGen, out bool srcFailed);
        externalReadFailed = qqMapFailed || srcFailed;

        lock (_srcLock)
        {
            MergeFetchedSourcesIntoMemLocked(fetchedSources, md5s, archGen, false, srcFailed);
            foreach (var it in logicalList)
            {
                long chatTime = 0;
                string effQq = it.MergedSenderQq ?? "";
                if (TryGetPrimarySourceForRecordLocked(it.Rep.QqMediaKey, it.Rep.ContentMd5, it.Rep.Size, it.Rep.Path, out Sighting s))
                {
                    effQq = s.Qq.ToString(CultureInfo.InvariantCulture);
                    chatTime = PrimarySightingChatTimeTicks(s);
                }
                it.EffectiveSenderQq = effQq;
                it.RepChatTime = chatTime;
                it.DisplayTime = IsValidChatTimeTicks(chatTime)
                    ? chatTime
                    : (it.Rep.DisplayHint > 0 ? it.Rep.DisplayHint : it.Rep.Mtime);
            }
        }
        return logicalList;
    }

    private static bool HasLibraryProjectionLocked(IntPtr db, string libraryKey)
    {
        IntPtr stmt = SqliteNative.PrepareOrThrow(db, "SELECT 1 FROM library_image WHERE library_key = ?1 LIMIT 1;");
        try
        {
            SqliteNative.BindText(stmt, 1, libraryKey);
            return SqliteNative.Step(stmt) == SqliteNative.Row;
        }
        finally { SqliteNative.Finalize(stmt); }
    }

    private static IntPtr PrepareUpsertLibraryImageLocked(IntPtr db)
    {
        return SqliteNative.PrepareOrThrow(db, @"
            INSERT INTO library_image(
                library_key, logical_key, rep_file_id, rep_path, rep_mtime, rep_size,
                display_time, rep_chat_time, source, model, family, origin_tag,
                sender_qq, qq_media_key, content_md5, is_tomato, anim_kind, accounts_csv, proj_gen,
                prm_gen, prm_gen_ver, has_tomato_meta, prompt_key
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19, ?20, ?21, ?22, ?23)
            ON CONFLICT(library_key, logical_key) DO UPDATE SET
                rep_file_id = excluded.rep_file_id,
                rep_path = excluded.rep_path,
                rep_mtime = excluded.rep_mtime,
                rep_size = excluded.rep_size,
                display_time = excluded.display_time,
                rep_chat_time = excluded.rep_chat_time,
                source = excluded.source,
                model = excluded.model,
                family = excluded.family,
                origin_tag = excluded.origin_tag,
                sender_qq = excluded.sender_qq,
                qq_media_key = excluded.qq_media_key,
                content_md5 = excluded.content_md5,
                is_tomato = excluded.is_tomato,
                anim_kind = excluded.anim_kind,
                accounts_csv = excluded.accounts_csv,
                proj_gen = excluded.proj_gen,
                prm_gen = excluded.prm_gen,
                prm_gen_ver = excluded.prm_gen_ver,
                has_tomato_meta = excluded.has_tomato_meta,
                prompt_key = excluded.prompt_key,
                ph_ver = CASE
                    WHEN library_image.rep_file_id != excluded.rep_file_id
                      OR library_image.rep_path != excluded.rep_path
                      OR library_image.rep_mtime != excluded.rep_mtime
                      OR library_image.source != excluded.source
                      OR library_image.model != excluded.model
                      OR library_image.has_tomato_meta != excluded.has_tomato_meta THEN 0
                    ELSE library_image.ph_ver
                END
            RETURNING id;
        ");
    }

    private static long UpsertLibraryImageRowLocked(IntPtr db, IntPtr stmt, string libraryKey, LogicalProjItem it, long projGen)
    {
        var rep = it.Rep;
        string acctsCsv = BuildAccountsCsv(rep, it.Members);
        int isTomato = rep.TomatoState == 1 ? 1 : 0;
        string animKind = (rep.AnimKind == "g" || rep.AnimKind == "w") ? rep.AnimKind : "";

        SqliteNative.Reset(stmt);
        SqliteNative.ClearBindings(stmt);
        SqliteNative.BindText(stmt, 1, libraryKey);
        SqliteNative.BindText(stmt, 2, it.LogicalKey);
        SqliteNative.BindInt64(stmt, 3, rep.FileId);
        SqliteNative.BindText(stmt, 4, rep.Path);
        SqliteNative.BindInt64(stmt, 5, rep.Mtime);
        SqliteNative.BindInt64(stmt, 6, rep.Size);
        SqliteNative.BindInt64(stmt, 7, it.DisplayTime);
        SqliteNative.BindInt64(stmt, 8, it.RepChatTime);
        SqliteNative.BindText(stmt, 9, rep.Source);
        SqliteNative.BindText(stmt, 10, rep.Model);
        SqliteNative.BindText(stmt, 11, rep.Family);
        SqliteNative.BindText(stmt, 12, rep.OriginTag);
        SqliteNative.BindText(stmt, 13, it.EffectiveSenderQq);
        SqliteNative.BindText(stmt, 14, rep.QqMediaKey);
        SqliteNative.BindText(stmt, 15, rep.ContentMd5);
        SqliteNative.BindInt(stmt, 16, isTomato);
        SqliteNative.BindText(stmt, 17, animKind);
        SqliteNative.BindText(stmt, 18, acctsCsv);
        SqliteNative.BindInt64(stmt, 19, projGen);
        if (rep.PrmGen == null) SqliteNative.BindNull(stmt, 20);
        else SqliteNative.BindText(stmt, 20, rep.PrmGen);
        SqliteNative.BindInt(stmt, 21, rep.PrmGenVer);
        SqliteNative.BindInt(stmt, 22, rep.HasTomatoMeta ? 1 : 0);
        SqliteNative.BindInt64(stmt, 23, unchecked((long)rep.PromptKey));
        long id = SqliteNative.StepRowInt64OrThrow(db, stmt);
        SqliteNative.Reset(stmt);
        return id;
    }

    private static List<(long FileId, string ContentMd5)> EnsureMissingContentMd5sForRows(IList<FileProjRow> rows)
    {
        var updates = new List<(long FileId, string ContentMd5)>();
        if (rows == null || rows.Count == 0 || !HasSourceArchiveData()) return updates;
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r == null || !string.IsNullOrEmpty(r.QqMediaKey) || !string.IsNullOrEmpty(r.ContentMd5)) continue;
            if (GetQqRootKind(r.Path) == "folder") continue;
            string cmd5 = ComputeFileContentMd5(r.Path);
            if (!string.IsNullOrEmpty(cmd5))
            {
                r.ContentMd5 = cmd5;
                updates.Add((r.FileId, cmd5));
            }
        }
        return updates;
    }

    private static int RebuildLibraryProjectionLocked(
        IntPtr db, string libraryKey, IReadOnlyList<string> roots, IReadOnlyList<AccountDescriptor> accounts,
        bool recursive, bool dedupe, out int logicalCount, out int dedupedCount)
    {
        var rows = QueryFilesForProjectionLocked(db, roots, accounts, recursive);
        var cmd5Updates = EnsureMissingContentMd5sForRows(rows);
        var items = BuildLogicalProjectionItems(db, rows, roots, dedupe, out dedupedCount, out bool externalReadFailed);
        logicalCount = items.Count;

        SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
        bool committed = false;
        IntPtr upStmt = IntPtr.Zero;
        IntPtr memDelStmt = IntPtr.Zero;
        IntPtr memInsStmt = IntPtr.Zero;
        try
        {
            PersistContentMd5UpdatesLocked(db, cmd5Updates);
            long projGen = BumpMetaCounterLocked(db, "proj_gen");
            upStmt = PrepareUpsertLibraryImageLocked(db);
            var memberRows = new List<(long LibId, long FileId, string AccountId)>(rows.Count);
            foreach (var it in items)
            {
                long id = UpsertLibraryImageRowLocked(db, upStmt, libraryKey, it, projGen);
                foreach (var m in it.Members)
                    memberRows.Add((id, m.FileId, m.AccountId));
            }
            SqliteNative.Finalize(upStmt); upStmt = IntPtr.Zero;

            using (var delObsolete = new SqliteStmtScope(db, "DELETE FROM library_image WHERE library_key = ?1 AND proj_gen != ?2;"))
            {
                SqliteNative.BindText(delObsolete.Stmt, 1, libraryKey);
                SqliteNative.BindInt64(delObsolete.Stmt, 2, projGen);
                SqliteNative.StepDoneOrThrow(db, delObsolete.Stmt);
            }

            memDelStmt = SqliteNative.PrepareOrThrow(db,
                "DELETE FROM library_image_member WHERE library_image_id IN (SELECT id FROM library_image WHERE library_key = ?1);");
            SqliteNative.BindText(memDelStmt, 1, libraryKey);
            SqliteNative.StepDoneOrThrow(db, memDelStmt);
            SqliteNative.Finalize(memDelStmt); memDelStmt = IntPtr.Zero;

            memInsStmt = SqliteNative.PrepareOrThrow(db,
                "INSERT OR IGNORE INTO library_image_member(library_image_id, file_id, account_id) VALUES (?1, ?2, ?3);");
            foreach (var m in memberRows)
            {
                SqliteNative.Reset(memInsStmt);
                SqliteNative.ClearBindings(memInsStmt);
                SqliteNative.BindInt64(memInsStmt, 1, m.LibId);
                SqliteNative.BindInt64(memInsStmt, 2, m.FileId);
                SqliteNative.BindText(memInsStmt, 3, m.AccountId);
                SqliteNative.StepDoneOrThrow(db, memInsStmt);
            }
            SqliteNative.Finalize(memInsStmt); memInsStmt = IntPtr.Zero;

            var sortedNorm = new List<string>(NormalizeDistinctRoots(roots));
            sortedNorm.Sort(PathComparer);
            SetMetaTextLocked(db, "proj_roots:" + libraryKey, string.Join("\n", sortedNorm));
            SetMetaTextLocked(db, "proj_sources_sig:" + libraryKey, externalReadFailed ? "" : GetExternalSourcesSigMac(roots));
            SetMetaTextLocked(db, "proj_file_ver:" + libraryKey, GetMetaTextLocked(db, "proj_file_ver"));
            SetMetaTextLocked(db, "proj_deduped:" + libraryKey, dedupedCount.ToString(CultureInfo.InvariantCulture));
            SqliteNative.ExecOrThrow(db, "COMMIT;");
            committed = true;
            InvalidateMacRecordCache();
        }
        finally
        {
            if (upStmt != IntPtr.Zero) SqliteNative.Finalize(upStmt);
            if (memDelStmt != IntPtr.Zero) SqliteNative.Finalize(memDelStmt);
            if (memInsStmt != IntPtr.Zero) SqliteNative.Finalize(memInsStmt);
            if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
        }
        return rows.Count;
    }

    private readonly struct SqliteStmtScope : IDisposable
    {
        public readonly IntPtr Stmt;
        public SqliteStmtScope(IntPtr db, string sql) { Stmt = SqliteNative.PrepareOrThrow(db, sql); }
        public void Dispose() { if (Stmt != IntPtr.Zero) SqliteNative.Finalize(Stmt); }
    }

    private static bool SqliteTryLoadLibrarySnapshotMac(
        ScanStartSnapshot snap,
        out int resultCount, out int totalFiles, out int dedupedCount)
    {
        return SqliteTryLoadLibrarySnapshotMac(snap, out resultCount, out totalFiles, out dedupedCount, out _);
    }

    private static bool SqliteTryLoadLibrarySnapshotMac(
        ScanStartSnapshot snap,
        out int resultCount, out int totalFiles, out int dedupedCount, out bool rebuiltProjection)
    {
        resultCount = 0; totalFiles = 0; dedupedCount = 0; rebuiltProjection = false;
        if (snap == null) return false;
        lock (_stateLock)
        {
            if (!MatchesActiveScanSnapshotLocked(snap)) return false;
        }
        var normRoots = NormalizeDistinctRoots(snap.Roots);
        if (normRoots.Count == 0) return false;
        string libId = snap.LibId ?? "";
        string curFolder = snap.Folder ?? "";
        string libKind = snap.LibKind ?? "";
        var accounts = snap.Accounts ?? new List<AccountDescriptor>();
        bool recursive = snap.Recursive;
        bool dedupe = snap.Dedupe;
        string libKey = ComputeLibraryKeyMac(libId, normRoots, recursive, dedupe);
        var sortedRoots = new List<string>(normRoots);
        sortedRoots.Sort(PathComparer);
        string curRootsSig = string.Join("\n", sortedRoots);

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            int knownCount = 0;
            for (int i = 0; i < normRoots.Count; i++)
            {
                string nr = normRoots[i];
                PrefixBounds(nr, out string prefix, out string upper);
                bool knownRoot = HasMetaFlagLocked(db, "root_scanned:" + nr) || HasAnyCacheEntryInBoundsLocked(db, prefix, upper, recursive);
                if (knownRoot) knownCount++;
            }
            bool hasProj = HasLibraryProjectionLocked(db, libKey);
            if (knownCount == 0 && !hasProj) return false;

            string curFileVer = GetMetaTextLocked(db, "proj_file_ver");
            string projFileVer = GetMetaTextLocked(db, "proj_file_ver:" + libKey);
            string curSrcSig = GetExternalSourcesSigMac(normRoots);
            string projSrcSig = GetMetaTextLocked(db, "proj_sources_sig:" + libKey);
            string projRootsSig = GetMetaTextLocked(db, "proj_roots:" + libKey);

            if (!hasProj || curFileVer != projFileVer || curSrcSig != projSrcSig || curRootsSig != projRootsSig)
            {
                totalFiles = RebuildLibraryProjectionLocked(db, libKey, normRoots, accounts, recursive, dedupe, out resultCount, out dedupedCount);
                rebuiltProjection = true;
            }
            else
            {
                int.TryParse(GetMetaTextLocked(db, "proj_deduped:" + libKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out dedupedCount);
                using (var cntStmt = new SqliteStmtScope(db, "SELECT COUNT(*) FROM library_image WHERE library_key = ?1;"))
                {
                    SqliteNative.BindText(cntStmt.Stmt, 1, libKey);
                    if (SqliteNative.Step(cntStmt.Stmt) == SqliteNative.Row)
                        resultCount = SqliteNative.ColumnInt(cntStmt.Stmt, 0);
                }
                totalFiles = resultCount + dedupedCount;
            }
            lock (_stateLock)
            {
                if (!MatchesActiveScanSnapshotLocked(snap)) return false;
                _currentLibraryKey = libKey;
            }
            RefreshLibraryStatsFromSqliteLocked(db, libKey, normRoots, dedupedCount, curFolder, libKind, snap);
            return true;
        }
    }

    private static bool SqliteRebuildAndActivateLibraryMac(
        ScanStartSnapshot snap,
        out int resultCount, out int dedupedCount)
    {
        resultCount = 0; dedupedCount = 0;
        if (snap == null) return false;
        lock (_stateLock)
        {
            if (!MatchesActiveScanSnapshotLocked(snap)) return false;
        }
        var normRoots = NormalizeDistinctRoots(snap.Roots);
        string libId = snap.LibId ?? "";
        string curFolder = snap.Folder ?? "";
        string libKind = snap.LibKind ?? "";
        var accounts = snap.Accounts ?? new List<AccountDescriptor>();
        bool recursive = snap.Recursive;
        bool dedupe = snap.Dedupe;
        string libKey = ComputeLibraryKeyMac(libId, normRoots, recursive, dedupe);
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            lock (_stateLock)
            {
                if (!MatchesActiveScanSnapshotLocked(snap)) return false;
            }
            RebuildLibraryProjectionLocked(db, libKey, normRoots, accounts, recursive, dedupe, out resultCount, out dedupedCount);
            lock (_stateLock)
            {
                if (!MatchesActiveScanSnapshotLocked(snap)) return false;
                _currentLibraryKey = libKey;
            }
            RefreshLibraryStatsFromSqliteLocked(db, libKey, normRoots, dedupedCount, curFolder, libKind, snap);
            return true;
        }
    }

    private static bool SqliteReprojectDeltaMac(
        ScanStartSnapshot snap,
        IReadOnlyCollection<string> changedPaths,
        out int resultCount, out int dedupedCount, out bool usedFullRebuild)
    {
        resultCount = 0; dedupedCount = 0; usedFullRebuild = false;
        if (snap == null) return false;
        lock (_stateLock)
        {
            if (!MatchesActiveScanSnapshotLocked(snap)) return false;
        }
        var normRoots = NormalizeDistinctRoots(snap.Roots);
        string libId = snap.LibId ?? "";
        string curFolder = snap.Folder ?? "";
        string libKind = snap.LibKind ?? "";
        var accounts = snap.Accounts ?? new List<AccountDescriptor>();
        bool recursive = snap.Recursive;
        bool dedupe = snap.Dedupe;
        string libKey = ComputeLibraryKeyMac(libId, normRoots, recursive, dedupe);

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            lock (_stateLock)
            {
                if (!MatchesActiveScanSnapshotLocked(snap)) return false;
            }
            if (!HasLibraryProjectionLocked(db, libKey))
            {
                RebuildLibraryProjectionLocked(db, libKey, normRoots, accounts, recursive, dedupe, out resultCount, out dedupedCount);
                usedFullRebuild = true;
                lock (_stateLock)
                {
                    if (!MatchesActiveScanSnapshotLocked(snap)) return false;
                    _currentLibraryKey = libKey;
                }
                RefreshLibraryStatsFromSqliteLocked(db, libKey, normRoots, dedupedCount, curFolder, libKind, snap);
                return true;
            }

            SqliteEnsureSourcesSyncedLocked(db, out _);
            SqliteEnsureQqMapSyncedLocked(db, CollectQqMapCandidates(normRoots), out _, out _);

            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            try
            {
                var affectedKeys = new HashSet<string>(StringComparer.Ordinal);
                if (changedPaths != null && changedPaths.Count > 0)
                {
                    InvalidateTomatoMetaForChangedPathsLocked(db, changedPaths, dedupe, affectedKeys);
                    using var fStmt = new SqliteStmtScope(db, "SELECT file_id, qq_media_key FROM file WHERE path = ?1 LIMIT 1;");
                    using var lStmt = new SqliteStmtScope(db, "SELECT logical_key FROM library_image WHERE library_key = ?1 AND rep_path = ?2;");
                    foreach (string p in changedPaths)
                    {
                        if (string.IsNullOrEmpty(p)) continue;
                        if (dedupe)
                        {
                            string m = ExtractNtqqMd5Key(p);
                            if (!string.IsNullOrEmpty(m)) affectedKeys.Add("m:" + m.ToLowerInvariant());
                        }
                        SqliteNative.Reset(fStmt.Stmt);
                        SqliteNative.ClearBindings(fStmt.Stmt);
                        SqliteNative.BindText(fStmt.Stmt, 1, p);
                        if (SqliteNative.Step(fStmt.Stmt) == SqliteNative.Row)
                        {
                            long fid = SqliteNative.ColumnInt64(fStmt.Stmt, 0);
                            string qmk = SqliteNative.ColText(fStmt.Stmt, 1);
                            string lk = (dedupe && !string.IsNullOrEmpty(qmk))
                                ? ("m:" + qmk.ToLowerInvariant())
                                : ("f:" + fid.ToString(CultureInfo.InvariantCulture));
                            affectedKeys.Add(lk);
                        }
                        SqliteNative.Reset(lStmt.Stmt);
                        SqliteNative.ClearBindings(lStmt.Stmt);
                        SqliteNative.BindText(lStmt.Stmt, 1, libKey);
                        SqliteNative.BindText(lStmt.Stmt, 2, p);
                        while (SqliteNative.Step(lStmt.Stmt) == SqliteNative.Row)
                        {
                            string lk = SqliteNative.ColText(lStmt.Stmt, 0);
                            if (!string.IsNullOrEmpty(lk)) affectedKeys.Add(lk);
                        }
                    }
                }

                if (affectedKeys.Count > 0)
                    ReprojectLogicalKeysLocked(db, libKey, normRoots, accounts, recursive, dedupe, affectedKeys);
                EnsureLibraryPhEvaluatedLocked(db, libKey);

                int totalLogical = 0, totalMembers = 0;
                using (var c1 = new SqliteStmtScope(db, "SELECT COUNT(*) FROM library_image WHERE library_key = ?1;"))
                {
                    SqliteNative.BindText(c1.Stmt, 1, libKey);
                    if (SqliteNative.Step(c1.Stmt) == SqliteNative.Row) totalLogical = SqliteNative.ColumnInt(c1.Stmt, 0);
                }
                if (dedupe)
                {
                    using var c2 = new SqliteStmtScope(db, "SELECT COUNT(*) FROM library_image_member m JOIN library_image li ON li.id = m.library_image_id WHERE li.library_key = ?1;");
                    SqliteNative.BindText(c2.Stmt, 1, libKey);
                    if (SqliteNative.Step(c2.Stmt) == SqliteNative.Row) totalMembers = SqliteNative.ColumnInt(c2.Stmt, 0);
                }
                resultCount = totalLogical;
                dedupedCount = dedupe ? Math.Max(0, totalMembers - totalLogical) : 0;
                SetMetaTextLocked(db, "proj_deduped:" + libKey, dedupedCount.ToString(CultureInfo.InvariantCulture));
                SetMetaTextLocked(db, "proj_file_ver:" + libKey, GetMetaTextLocked(db, "proj_file_ver"));

                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
                InvalidateMacRecordCache();
            }
            finally
            {
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }

            lock (_stateLock)
            {
                if (!MatchesActiveScanSnapshotLocked(snap)) return false;
                _currentLibraryKey = libKey;
            }
            RefreshLibraryStatsFromSqliteLocked(db, libKey, normRoots, dedupedCount, curFolder, libKind, snap);
            return true;
        }
    }

    // ---------- Placeholder Filter & Param Index (SQLite v2) ----------
    private static PhParams ReadPhParamsFromStmt(
        IntPtr stmt, int stateCol, int wCol, int hCol, int awCol, int ahCol,
        int stepsCol, int cfgCol, int seedCol, int samplerCol, int softwareCol)
    {
        if (SqliteNative.ColumnInt(stmt, stateCol) != 1) return null;
        return new PhParams
        {
            W = SqliteNative.ColumnType(stmt, wCol) == SqliteNative.TypeNull ? -1 : SqliteNative.ColumnInt(stmt, wCol),
            H = SqliteNative.ColumnType(stmt, hCol) == SqliteNative.TypeNull ? -1 : SqliteNative.ColumnInt(stmt, hCol),
            AW = SqliteNative.ColumnType(stmt, awCol) == SqliteNative.TypeNull ? -1 : SqliteNative.ColumnInt(stmt, awCol),
            AH = SqliteNative.ColumnType(stmt, ahCol) == SqliteNative.TypeNull ? -1 : SqliteNative.ColumnInt(stmt, ahCol),
            Steps = SqliteNative.ColumnType(stmt, stepsCol) == SqliteNative.TypeNull ? double.NaN : SqliteNative.ColumnDouble(stmt, stepsCol),
            Cfg = SqliteNative.ColumnType(stmt, cfgCol) == SqliteNative.TypeNull ? double.NaN : SqliteNative.ColumnDouble(stmt, cfgCol),
            Seed = SqliteNative.ColText(stmt, seedCol),
            Sampler = SqliteNative.ColText(stmt, samplerCol),
            Software = SqliteNative.ColText(stmt, softwareCol)
        };
    }

    private static string PhKeyForParts(string qqMediaKey, string repPath)
    {
        return !string.IsNullOrEmpty(qqMediaKey)
            ? "m:" + qqMediaKey.ToLowerInvariant()
            : "p:" + (repPath ?? "").ToLowerInvariant();
    }

    private static bool EnsureLibraryPhEvaluatedLocked(IntPtr db, string libraryKey, out int updatedCount)
    {
        updatedCount = 0;
        if (string.IsNullOrEmpty(libraryKey)) return false;

        EnsurePhRulesSnapshot(out var rules, out var exc, out int curVer, out string curSig);
        string metaSig = GetMetaTextLocked(db, "ph_sig:" + libraryKey);
        string metaVerRaw = GetMetaTextLocked(db, "ph_ver:" + libraryKey);
        int.TryParse(metaVerRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int metaVer);
        bool fullReeval = !string.Equals(metaSig, curSig, StringComparison.Ordinal) || metaVer <= 0;

        if (!fullReeval && metaVer != curVer)
        {
            using var alignStmt = new SqliteStmtScope(db,
                "UPDATE library_image SET ph_ver = ?2 WHERE library_key = ?1 AND source != 'none' AND ph_ver = ?3;");
            SqliteNative.BindText(alignStmt.Stmt, 1, libraryKey);
            SqliteNative.BindInt(alignStmt.Stmt, 2, curVer);
            SqliteNative.BindInt(alignStmt.Stmt, 3, metaVer);
            SqliteNative.StepDoneOrThrow(db, alignStmt.Stmt);
            SetMetaTextLocked(db, "ph_ver:" + libraryKey, curVer.ToString(CultureInfo.InvariantCulture));
        }

        string whereSql = fullReeval
            ? "li.library_key = ?1 AND li.source != 'none'"
            : "li.library_key = ?1 AND li.source != 'none' AND li.ph_ver != ?2";

        var updates = new List<(long Id, string PhRule, string PhExcRule)>();
        bool anyRuleHitChanged = false;
        using (var stmt = new SqliteStmtScope(db, $@"
            SELECT li.id, li.rep_path, li.qq_media_key, li.source, li.model,
                   CASE WHEN li.has_tomato_meta = 1 THEN COALESCE(fa.tomato_meta_prompt, '') ELSE COALESCE(fp.prompt, '') END,
                   COALESCE(fa.prm_state, -1), fa.prm_w, fa.prm_h, fa.prm_aw, fa.prm_ah,
                   fa.prm_steps, fa.prm_cfg, COALESCE(fa.prm_seed, ''), COALESCE(fa.prm_sampler, ''), COALESCE(fa.prm_software, ''),
                   li.ph_rule, li.ph_exc_rule
            FROM library_image li
            LEFT JOIN file_payload fp ON fp.file_id = li.rep_file_id
            LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
            WHERE {whereSql};"))
        {
            SqliteNative.BindText(stmt.Stmt, 1, libraryKey);
            if (!fullReeval) SqliteNative.BindInt(stmt.Stmt, 2, curVer);
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                long id = SqliteNative.ColumnInt64(stmt.Stmt, 0);
                string repPath = SqliteNative.ColText(stmt.Stmt, 1);
                string qmk = SqliteNative.ColText(stmt.Stmt, 2);
                string src = SqliteNative.ColText(stmt.Stmt, 3);
                string mdl = SqliteNative.ColText(stmt.Stmt, 4);
                string prompt = SqliteNative.ColText(stmt.Stmt, 5);
                PhParams prm = ReadPhParamsFromStmt(stmt.Stmt, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
                string oldRule = SqliteNative.ColText(stmt.Stmt, 16);
                string oldExc = SqliteNative.ColText(stmt.Stmt, 17);

                string hit = rules.Count == 0 ? null : MatchPhRules(rules, BuildPhInput(src, mdl, prompt, prm));
                bool isExc = hit != null && exc.Contains(PhKeyForParts(qmk, repPath));
                string newRule = isExc ? "" : (hit ?? "");
                string newExc = isExc ? hit : "";
                if (!string.Equals(oldRule, newRule, StringComparison.Ordinal) ||
                    !string.Equals(oldExc, newExc, StringComparison.Ordinal))
                    anyRuleHitChanged = true;
                updates.Add((id, newRule, newExc));
            }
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
                        SqliteNative.BindInt64(updStmt.Stmt, 4, u.Id);
                        SqliteNative.StepDoneOrThrow(db, updStmt.Stmt);
                    }
                    updatedCount = updates.Count;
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
        }
        return anyRuleHitChanged;
    }

    private static void EnsureLibraryPhEvaluatedLocked(IntPtr db, string libraryKey)
    {
        EnsureLibraryPhEvaluatedLocked(db, libraryKey, out _);
    }

    private static void RefreshCurrentLibraryPhAndStatsMac()
    {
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
    }

    private static Dictionary<string, object> GetPhRulesPayloadMac()
    {
        var rules = CurrentPhRules();
        var compiled = rules.Select(r => CompilePhRule(r)).ToList();
        var counts = new int[rules.Count];
        int matched = 0;

        EnsurePhRulesSnapshot(out _, out var exc, out _, out _);
        string libKey = GetCurrentLibraryKeyMac();
        if (!string.IsNullOrEmpty(libKey))
        {
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                EnsureLibraryPhEvaluatedLocked(db, libKey);
                using var stmt = new SqliteStmtScope(db, @"
                    SELECT li.rep_path, li.qq_media_key, li.source, li.model,
                           CASE WHEN li.has_tomato_meta = 1 THEN COALESCE(fa.tomato_meta_prompt, '') ELSE COALESCE(fp.prompt, '') END,
                           COALESCE(fa.prm_state, -1), fa.prm_w, fa.prm_h, fa.prm_aw, fa.prm_ah,
                           fa.prm_steps, fa.prm_cfg, COALESCE(fa.prm_seed, ''), COALESCE(fa.prm_sampler, ''), COALESCE(fa.prm_software, ''),
                           li.ph_rule
                    FROM library_image li
                    LEFT JOIN file_payload fp ON fp.file_id = li.rep_file_id
                    LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
                    WHERE li.library_key = ?1 AND li.source != 'none';");
                SqliteNative.BindText(stmt.Stmt, 1, libKey);
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                {
                    string repPath = SqliteNative.ColText(stmt.Stmt, 0);
                    string qmk = SqliteNative.ColText(stmt.Stmt, 1);
                    string src = SqliteNative.ColText(stmt.Stmt, 2);
                    string mdl = SqliteNative.ColText(stmt.Stmt, 3);
                    string prompt = SqliteNative.ColText(stmt.Stmt, 4);
                    PhParams prm = ReadPhParamsFromStmt(stmt.Stmt, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14);
                    string phRule = SqliteNative.ColText(stmt.Stmt, 15);
                    if (phRule.Length > 0) matched++;
                    string pk = PhKeyForParts(qmk, repPath);
                    if (exc.Contains(pk)) continue;
                    PhInput inp = null;
                    for (int i = 0; i < compiled.Count; i++)
                    {
                        if (compiled[i] == null) continue;
                        if (inp == null) inp = BuildPhInput(src, mdl, prompt, prm);
                        if (MatchPhRule(compiled[i], inp)) counts[i]++;
                    }
                }
            }
        }

        List<ImageRecord> transSnap;
        lock (_stateLock) { transSnap = new List<ImageRecord>(_macTransientRecords); }
        foreach (var r in transSnap)
        {
            if (r == null || r.source == "none") continue;
            if (!exc.Contains(PhKey(r)))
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
            { "ok", true }, { "filter_on", _config.ph_filter }, { "matched", matched }, { "exceptions", exc.Count },
            { "using_defaults", _config.ph_rules == null },
            { "rules", rules.Select((r, i) => (object)PhRuleJson(r, counts[i])).ToList() },
            { "params", PhParamsStatus() }
        };
    }

    private static Dictionary<string, object> PreviewPhRuleMac(PhRule rule, PhCompiledRule cr)
    {
        EnsurePhRulesSnapshot(out _, out var exc, out _, out _);
        string libKey = GetCurrentLibraryKeyMac();
        int totalHits = 0;
        var hitRows = new List<(int Id, long Mtime)>();
        var dbRecs = new List<ImageRecord>();
        var previews = new Dictionary<int, (string Preview, int PromptLen)>();

        if (!string.IsNullOrEmpty(libKey))
        {
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                EnsureLibraryPhEvaluatedLocked(db, libKey);
                using (var stmt = new SqliteStmtScope(db, @"
                    SELECT li.id, li.rep_mtime, li.rep_path, li.qq_media_key, li.source, li.model,
                           CASE WHEN li.has_tomato_meta = 1 THEN COALESCE(fa.tomato_meta_prompt, '') ELSE COALESCE(fp.prompt, '') END,
                           COALESCE(fa.prm_state, -1), fa.prm_w, fa.prm_h, fa.prm_aw, fa.prm_ah,
                           fa.prm_steps, fa.prm_cfg, COALESCE(fa.prm_seed, ''), COALESCE(fa.prm_sampler, ''), COALESCE(fa.prm_software, '')
                    FROM library_image li
                    LEFT JOIN file_payload fp ON fp.file_id = li.rep_file_id
                    LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
                    WHERE li.library_key = ?1 AND li.source != 'none';"))
                {
                    SqliteNative.BindText(stmt.Stmt, 1, libKey);
                    while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                    {
                        int id = SqliteNative.ColumnInt(stmt.Stmt, 0);
                        long mtime = SqliteNative.ColumnInt64(stmt.Stmt, 1);
                        string repPath = SqliteNative.ColText(stmt.Stmt, 2);
                        string qmk = SqliteNative.ColText(stmt.Stmt, 3);
                        string src = SqliteNative.ColText(stmt.Stmt, 4);
                        string mdl = SqliteNative.ColText(stmt.Stmt, 5);
                        string prompt = SqliteNative.ColText(stmt.Stmt, 6);
                        PhParams prm = ReadPhParamsFromStmt(stmt.Stmt, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16);
                        if (!exc.Contains(PhKeyForParts(qmk, repPath)) && MatchPhRule(cr, BuildPhInput(src, mdl, prompt, prm)))
                        {
                            totalHits++;
                            hitRows.Add((id, mtime));
                        }
                    }
                }
                if (hitRows.Count > 0)
                {
                    hitRows.Sort((a, b) => b.Mtime.CompareTo(a.Mtime));
                    var topIds = hitRows.Take(12).Select(x => x.Id).ToList();
                    dbRecs = FetchHydratedPageByIdsLocked(db, libKey, topIds, previews);
                }
            }
        }

        List<ImageRecord> transSnap;
        lock (_stateLock) { transSnap = new List<ImageRecord>(_macTransientRecords); }
        var transHits = new List<ImageRecord>();
        foreach (var r in transSnap)
        {
            if (r != null && r.source != "none" && !exc.Contains(PhKey(r)) && MatchPhRule(cr, PhInputOf(r)))
            {
                totalHits++;
                transHits.Add(r);
            }
        }

        var combined = new List<ImageRecord>(dbRecs.Count + transHits.Count);
        combined.AddRange(dbRecs);
        combined.AddRange(transHits);
        combined = combined.OrderByDescending(x => x.mtime).Take(12).ToList();

        var starSnap = GetStarKeysSnapshot();
        Dictionary<string, string> acctLabels;
        lock (_stateLock)
        {
            acctLabels = new Dictionary<string, string>(_currentAccounts.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var a in _currentAccounts) if (!string.IsNullOrEmpty(a.Id) && !acctLabels.ContainsKey(a.Id)) acctLabels[a.Id] = a.Label;
        }
        var md5s = new List<string>(combined.Count);
        foreach (var r in combined)
        {
            if (!string.IsNullOrEmpty(r.md5) && r.md5.Length == 32) md5s.Add(r.md5);
            else if (!string.IsNullOrEmpty(r.content_md5) && r.content_md5.Length == 32) md5s.Add(r.content_md5);
        }
        var fetchedSources = SqliteQuerySourcesForMd5sMac(md5s, out int archGen, out bool srcFailed);
        var samples = new List<object>(combined.Count);
        lock (_srcLock)
        {
            MergeFetchedSourcesIntoMemLocked(fetchedSources, md5s, archGen, false, srcFailed);
            foreach (var r in combined)
            {
                HydrateSourceDisplayFieldsLocked(r);
                samples.Add(ItemJsonWithPreviewLocked(r, starSnap, acctLabels,
                    previews.TryGetValue(r.id, out var pv) ? pv.Preview : PromptPreview(r.prompt),
                    previews.TryGetValue(r.id, out pv) ? pv.PromptLen : (r.prompt ?? "").Length));
            }
        }

        return new Dictionary<string, object>
        {
            { "ok", true }, { "count", totalHits }, { "samples", samples },
            { "needs_params", PhRuleNeedsParams(rule) }, { "params", PhParamsStatus() }
        };
    }

    private static void HydratePhParamsFromTsvOnceLocked(IntPtr db)
    {
        if (HasMetaFlagLocked(db, "prm_tsv_hydrated")) return;
        if (!File.Exists(PhParamsPath))
        {
            SetMetaTextLocked(db, "prm_tsv_hydrated", "1");
            return;
        }
        try
        {
            var entries = new Dictionary<string, PhParams>(StringComparer.Ordinal);
            foreach (string line in File.ReadLines(PhParamsPath, Encoding.UTF8))
            {
                var f = line.Split('\t');
                if (f.Length < 10 || f[0].Length == 0) continue;
                var p = new PhParams { Seed = f[7], Sampler = f[8], Software = f[9], Gen = PrmGenFrom(f), GenOld = PrmGenIsOld(f) };
                if (int.TryParse(f[1], out int n)) p.W = n;
                if (int.TryParse(f[2], out n)) p.H = n;
                if (int.TryParse(f[3], out n)) p.AW = n;
                if (int.TryParse(f[4], out n)) p.AH = n;
                if (double.TryParse(f[5], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)) p.Steps = x;
                if (double.TryParse(f[6], NumberStyles.Float, CultureInfo.InvariantCulture, out x)) p.Cfg = x;
                entries[f[0]] = p;
            }
            if (entries.Count > 0)
            {
                SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
                bool committed = false;
                try
                {
                    using var fStmt = new SqliteStmtScope(db, "SELECT file_id, path, mtime, size FROM file;");
                    using var upStmt = new SqliteStmtScope(db, @"
                        INSERT INTO file_analysis(file_id, mtime, size, prm_state, prm_w, prm_h, prm_aw, prm_ah, prm_steps, prm_cfg, prm_seed, prm_sampler, prm_software, prm_gen, prm_gen_ver)
                        VALUES (?1, ?2, ?3, 1, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14)
                        ON CONFLICT(file_id) DO UPDATE SET
                            mtime = excluded.mtime, size = excluded.size,
                            prm_state = 1, prm_w = excluded.prm_w, prm_h = excluded.prm_h,
                            prm_aw = excluded.prm_aw, prm_ah = excluded.prm_ah,
                            prm_steps = excluded.prm_steps, prm_cfg = excluded.prm_cfg,
                            prm_seed = excluded.prm_seed, prm_sampler = excluded.prm_sampler, prm_software = excluded.prm_software,
                            prm_gen = excluded.prm_gen, prm_gen_ver = excluded.prm_gen_ver;");
                    while (SqliteNative.Step(fStmt.Stmt) == SqliteNative.Row)
                    {
                        long fid = SqliteNative.ColumnInt64(fStmt.Stmt, 0);
                        string path = SqliteNative.ColText(fStmt.Stmt, 1);
                        long mtime = SqliteNative.ColumnInt64(fStmt.Stmt, 2);
                        long size = SqliteNative.ColumnInt64(fStmt.Stmt, 3);
                        string key = (path ?? "").ToLowerInvariant() + "|" + mtime + "|" + size;
                        if (!entries.TryGetValue(key, out var p)) continue;
                        SqliteNative.Reset(upStmt.Stmt);
                        SqliteNative.ClearBindings(upStmt.Stmt);
                        BindPhParamRow(upStmt.Stmt, fid, mtime, size, p);
                        SqliteNative.StepDoneOrThrow(db, upStmt.Stmt);
                    }
                    SetMetaTextLocked(db, "prm_tsv_hydrated", "1");
                    SqliteNative.ExecOrThrow(db, "COMMIT;");
                    committed = true;
                }
                finally
                {
                    if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
                }
            }
            else
            {
                SetMetaTextLocked(db, "prm_tsv_hydrated", "1");
            }
        }
        catch (Exception ex)
        {
            LogWarn("导入图片参数索引失败：" + ex.Message);
        }
    }

    private static void BindPhParamRow(IntPtr stmt, long fileId, long mtime, long size, PhParams p)
    {
        SqliteNative.BindInt64(stmt, 1, fileId);
        SqliteNative.BindInt64(stmt, 2, mtime);
        SqliteNative.BindInt64(stmt, 3, size);
        SqliteNative.BindInt(stmt, 4, p.W);
        SqliteNative.BindInt(stmt, 5, p.H);
        SqliteNative.BindInt(stmt, 6, p.AW);
        SqliteNative.BindInt(stmt, 7, p.AH);
        if (double.IsNaN(p.Steps)) SqliteNative.BindNull(stmt, 8);
        else SqliteNative.BindDouble(stmt, 8, p.Steps);
        if (double.IsNaN(p.Cfg)) SqliteNative.BindNull(stmt, 9);
        else SqliteNative.BindDouble(stmt, 9, p.Cfg);
        SqliteNative.BindText(stmt, 10, p.Seed ?? "");
        SqliteNative.BindText(stmt, 11, p.Sampler ?? "");
        SqliteNative.BindText(stmt, 12, p.Software ?? "");
        if (p.Gen == null) SqliteNative.BindNull(stmt, 13);
        else SqliteNative.BindText(stmt, 13, p.Gen);
        SqliteNative.BindInt(stmt, 14, p.Gen == null ? 0 : (p.GenOld ? 1 : 2));
    }

    private static bool SqliteBatchSavePrmResultsMac(
        string curLib, List<(long FileId, long Mtime, long Size, PhParams Params)> batch)
    {
        if (batch == null || batch.Count == 0 || string.IsNullOrEmpty(curLib)) return false;
        CaptureLibraryStateSnapshotMac(null, out string activeLib, out _, out string curFolder, out string libKind, out var roots);
        bool anyPhChanged = false;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            try
            {
                using (var faStmt = new SqliteStmtScope(db, @"
                    INSERT INTO file_analysis(file_id, mtime, size, prm_state, prm_w, prm_h, prm_aw, prm_ah, prm_steps, prm_cfg, prm_seed, prm_sampler, prm_software, prm_gen, prm_gen_ver)
                    VALUES (?1, ?2, ?3, 1, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14)
                    ON CONFLICT(file_id) DO UPDATE SET
                        mtime = excluded.mtime, size = excluded.size,
                        prm_state = 1, prm_w = excluded.prm_w, prm_h = excluded.prm_h,
                        prm_aw = excluded.prm_aw, prm_ah = excluded.prm_ah,
                        prm_steps = excluded.prm_steps, prm_cfg = excluded.prm_cfg,
                        prm_seed = excluded.prm_seed, prm_sampler = excluded.prm_sampler, prm_software = excluded.prm_software,
                        prm_gen = excluded.prm_gen, prm_gen_ver = excluded.prm_gen_ver;"))
                using (var liStmt = new SqliteStmtScope(db,
                    "UPDATE library_image SET ph_ver = 0, prm_gen = ?4, prm_gen_ver = ?5 WHERE rep_file_id = ?1 AND rep_mtime = ?2 AND rep_size = ?3;"))
                {
                    foreach (var it in batch)
                    {
                        SqliteNative.Reset(faStmt.Stmt); SqliteNative.ClearBindings(faStmt.Stmt);
                        BindPhParamRow(faStmt.Stmt, it.FileId, it.Mtime, it.Size, it.Params);
                        SqliteNative.StepDoneOrThrow(db, faStmt.Stmt);

                        SqliteNative.Reset(liStmt.Stmt); SqliteNative.ClearBindings(liStmt.Stmt);
                        SqliteNative.BindInt64(liStmt.Stmt, 1, it.FileId);
                        SqliteNative.BindInt64(liStmt.Stmt, 2, it.Mtime);
                        SqliteNative.BindInt64(liStmt.Stmt, 3, it.Size);
                        if (it.Params.Gen == null) SqliteNative.BindNull(liStmt.Stmt, 4);
                        else SqliteNative.BindText(liStmt.Stmt, 4, it.Params.Gen);
                        SqliteNative.BindInt(liStmt.Stmt, 5, it.Params.Gen == null ? 0 : (it.Params.GenOld ? 1 : 2));
                        SqliteNative.StepDoneOrThrow(db, liStmt.Stmt);
                    }
                }
                anyPhChanged = EnsureLibraryPhEvaluatedLocked(db, curLib, out _);
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
                if (string.Equals(activeLib, curLib, StringComparison.Ordinal))
                {
                    InvalidateMacRecordCache();
                    int.TryParse(GetMetaTextLocked(db, "proj_deduped:" + curLib), NumberStyles.Integer, CultureInfo.InvariantCulture, out int deduped);
                    RefreshLibraryStatsFromSqliteLocked(db, curLib, roots, deduped, curFolder, libKind);
                }
            }
            finally
            {
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }
        }
        Interlocked.Increment(ref _genVer);
        return anyPhChanged;
    }

    private static void RunPrmIndexMac(int my)
    {
        string curLib;
        lock (_stateLock)
        {
            if (_scanning || _reconciling || (_currentRoots.Count == 0 && string.IsNullOrEmpty(_currentFolder))) return;
            curLib = _currentLibraryKey;
        }
        if (string.IsNullOrEmpty(curLib)) return;

        var todo = new List<ImageRecord>();
        int totalAi = 0, alreadyDone = 0;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            HydratePhParamsFromTsvOnceLocked(db);
            bool preEvalChanged = EnsureLibraryPhEvaluatedLocked(db, curLib, out _);
            using var stmt = new SqliteStmtScope(db, @"
                SELECT li.id, li.rep_file_id, li.rep_path, li.rep_mtime, li.rep_size,
                       li.source, li.model, li.qq_media_key, li.content_md5,
                       CASE WHEN li.has_tomato_meta = 1 THEN COALESCE(fa.tomato_meta_prompt, '') ELSE COALESCE(fp.prompt, '') END,
                       COALESCE(fa.prm_state, -1), COALESCE(fa.prm_gen_ver, 0), li.has_tomato_meta
                FROM library_image li
                LEFT JOIN file_payload fp ON fp.file_id = li.rep_file_id
                LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
                WHERE li.library_key = ?1 AND li.source != 'none'
                ORDER BY li.rep_mtime DESC;");
            SqliteNative.BindText(stmt.Stmt, 1, curLib);
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                totalAi++;
                string src = SqliteNative.ColText(stmt.Stmt, 5);
                int prmState = SqliteNative.ColumnInt(stmt.Stmt, 10);
                int prmGenVer = SqliteNative.ColumnInt(stmt.Stmt, 11);
                if (prmState == 1 && (src != "novelai" || prmGenVer >= 2)) { alreadyDone++; continue; }
                string p = SqliteNative.ColText(stmt.Stmt, 2);
                string mdl = SqliteNative.ColText(stmt.Stmt, 6);
                todo.Add(new ImageRecord
                {
                    id = SqliteNative.ColumnInt(stmt.Stmt, 0),
                    _fileId = SqliteNative.ColumnInt64(stmt.Stmt, 1),
                    path = p,
                    name = Path.GetFileName(p) ?? "",
                    mtime = SqliteNative.ColumnInt64(stmt.Stmt, 3),
                    size = SqliteNative.ColumnInt64(stmt.Stmt, 4),
                    source = string.IsNullOrEmpty(src) ? "none" : src,
                    model = mdl,
                    md5 = SqliteNative.ColText(stmt.Stmt, 7),
                    content_md5 = SqliteNative.ColText(stmt.Stmt, 8),
                    prompt = SqliteNative.ColText(stmt.Stmt, 9),
                    tomatoMeta = SqliteNative.ColumnInt(stmt.Stmt, 12) != 0,
                    _payloadLoaded = true
                });
            }
            if (preEvalChanged) Interlocked.Increment(ref _phVer);
        }
        _prmTotal = totalAi;
        _prmDone = alreadyDone;
        if (todo.Count == 0) return;

        _prmRunning = true;
        var sw = Stopwatch.StartNew();
        long lastFlush = 0;
        int readNow = 0;
        var batch = new List<(long FileId, long Mtime, long Size, PhParams Params)>(64);
        try
        {
            bool logIt = todo.Count >= 20;
            if (logIt) LogInfo("过滤图：开始在后台读取 " + todo.Count + " 张图的参数（已读 " + _prmDone + " 张）");
            for (int i = 0; i < todo.Count; i++)
            {
                if (my != _prmToken || !_running) break;
                bool busy;
                lock (_stateLock) { busy = _scanning || _reconciling || !string.Equals(curLib, _currentLibraryKey, StringComparison.Ordinal); }
                if (busy) break;

                var r = todo[i];
                PhParams p;
                try
                {
                    var det = BuildPromptDetail(r);
                    int aw, ah;
                    if (!TryReadImageDims(r.path, out aw, out ah)) { aw = -1; ah = -1; }
                    p = PhParamsFromDet(det, aw, ah);
                }
                catch (Exception) { continue; }

                batch.Add((r._fileId, r.mtime, r.size, p));
                Interlocked.Increment(ref _prmDone);
                readNow++;
                if (batch.Count >= 64 || sw.ElapsedMilliseconds - lastFlush > 1500)
                {
                    if (SqliteBatchSavePrmResultsMac(curLib, batch))
                        Interlocked.Increment(ref _prmStatVer);
                    batch.Clear();
                    lastFlush = sw.ElapsedMilliseconds;
                }
                if ((i & 31) == 31) Thread.Sleep(2);
            }
            if (batch.Count > 0)
            {
                if (SqliteBatchSavePrmResultsMac(curLib, batch))
                    Interlocked.Increment(ref _prmStatVer);
                batch.Clear();
            }
            if (logIt) LogInfo("过滤图：这次读了 " + readNow + " 张图的参数，用时 " + sw.Elapsed.TotalSeconds.ToString("F0") + " 秒" + (readNow < todo.Count ? "（中途停下，之后接着读）" : ""));
        }
        finally
        {
            _prmRunning = false;
            Interlocked.Increment(ref _genVer);
            Interlocked.Increment(ref _phVer);
        }
    }

    private static void RefreshLibraryStatsFromSqliteLocked(
        IntPtr db, string libraryKey, IReadOnlyList<string> roots, int dedupedCount, string curFolder, string libKind,
        ScanStartSnapshot snap = null)
    {
        EnsureLibraryPhEvaluatedLocked(db, libraryKey);
        var stats = NewEmptyStats();
        var qqCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var phBySrc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int phTotal = 0;
        int ntqq = 0;
        int animCount = 0;
        int tomatoCount = 0;
#if KOKOMI_HOST_TESTING
        Interlocked.Increment(ref _macStatsFullRecalcCount);
#endif

        using (var stmt = new SqliteStmtScope(db, @"
            SELECT source, is_tomato, CASE WHEN anim_kind IN ('g','w') THEN 1 ELSE 0 END, ph_rule, COUNT(*)
            FROM library_image
            WHERE library_key = ?1
            GROUP BY 1, 2, 3, 4;"))
        {
            SqliteNative.BindText(stmt.Stmt, 1, libraryKey);
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                string src = SqliteNative.ColText(stmt.Stmt, 0);
                if (string.IsNullOrEmpty(src)) src = "none";
                int isTom = SqliteNative.ColumnInt(stmt.Stmt, 1);
                int isAnim = SqliteNative.ColumnInt(stmt.Stmt, 2);
                string phRule = SqliteNative.ColText(stmt.Stmt, 3);
                int cnt = SqliteNative.ColumnInt(stmt.Stmt, 4);

                stats["all"] = stats["all"] + cnt;
                stats.TryGetValue(src, out int cur);
                stats[src] = cur + cnt;
                if (src != "none" || isTom == 1 || isAnim == 1)
                    stats["ai"] = stats["ai"] + cnt;
                if (isTom == 1)
                {
                    stats["tomato"] = stats["tomato"] + cnt;
                    tomatoCount += cnt;
                }
                if (isAnim == 1)
                    animCount += cnt;
                if (!string.IsNullOrEmpty(phRule))
                {
                    phTotal += cnt;
                    phBySrc.TryGetValue(src, out int pc);
                    phBySrc[src] = pc + cnt;
                }
            }
        }

        // NAI generation mode stats (nai_i / nai_e / nai_m / nai_r / nai_v / takoma)
        foreach (char gc in GenCodes) stats[GenSourceName(gc)] = 0;
        using (var stmt = new SqliteStmtScope(db, @"
            SELECT prm_gen, COUNT(*)
            FROM library_image
            WHERE library_key = ?1 AND source = 'novelai' AND prm_gen IS NOT NULL AND prm_gen != ''
              AND (?2 = 0 OR ph_rule = '')
            GROUP BY prm_gen;"))
        {
            SqliteNative.BindText(stmt.Stmt, 1, libraryKey);
            SqliteNative.BindInt(stmt.Stmt, 2, _config.ph_filter ? 1 : 0);
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                string g = SqliteNative.ColText(stmt.Stmt, 0);
                int cnt = SqliteNative.ColumnInt(stmt.Stmt, 1);
                if (string.IsNullOrEmpty(g) || cnt <= 0) continue;
                foreach (char gc in GenCodes)
                    if (g.IndexOf(gc) >= 0)
                        stats[GenSourceName(gc)] = stats[GenSourceName(gc)] + cnt;
            }
        }

        using (var stmt = new SqliteStmtScope(db,
            "SELECT sender_qq, COUNT(*) FROM library_image WHERE library_key = ?1 AND sender_qq != '' GROUP BY sender_qq;"))
        {
            SqliteNative.BindText(stmt.Stmt, 1, libraryKey);
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                string qq = SqliteNative.ColText(stmt.Stmt, 0);
                int cnt = SqliteNative.ColumnInt(stmt.Stmt, 1);
                if (!string.IsNullOrEmpty(qq))
                {
                    qqCounts.TryGetValue(qq, out int c);
                    qqCounts[qq] = c + cnt;
                }
            }
        }

        using (var stmt = new SqliteStmtScope(db,
            "SELECT COUNT(*) FROM library_image WHERE library_key = ?1 AND (origin_tag != '' OR qq_media_key != '');"))
        {
            SqliteNative.BindText(stmt.Stmt, 1, libraryKey);
            if (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                ntqq = SqliteNative.ColumnInt(stmt.Stmt, 0);
        }

        // Fold transient unreadable uncached records if any
        List<ImageRecord> transSnap;
        lock (_stateLock) { transSnap = new List<ImageRecord>(_macTransientRecords); }
        foreach (var r in transSnap)
        {
            stats["all"] = stats["all"] + 1;
            string s = string.IsNullOrEmpty(r.source) ? "none" : r.source;
            stats.TryGetValue(s, out int cur);
            stats[s] = cur + 1;
            if (s != "none") stats["ai"] = stats["ai"] + 1;
            if (!string.IsNullOrEmpty(r.sender_qq))
            {
                qqCounts.TryGetValue(r.sender_qq, out int qc);
                qqCounts[r.sender_qq] = qc + 1;
            }
            if (!string.IsNullOrEmpty(r.origin_tag) || !string.IsNullOrEmpty(r.md5)) ntqq++;
            if (PhRuleOf(r) != null)
            {
                phTotal++;
                phBySrc.TryGetValue(s, out int pc);
                phBySrc[s] = pc + 1;
            }
        }

        bool isQqExplicit = IsQqLibraryKind(libKind)
            || (roots != null && roots.Any(IsQqLibraryFolder))
            || IsQqLibraryFolder(curFolder);
        bool isQqLib = isQqExplicit
            || (stats["all"] > 0 && ntqq * 10 >= stats["all"] * 3);

        int unmatched = 0;
        if (isQqLib)
        {
            var checkRows = new List<(string QqMediaKey, string ContentMd5, long RepSize, string RepPath)>();
            var checkMd5s = new List<string>();
            using (var stmt = new SqliteStmtScope(db,
                "SELECT qq_media_key, content_md5, rep_size, rep_path FROM library_image WHERE library_key = ?1 AND source != 'none' AND sender_qq = '';"))
            {
                SqliteNative.BindText(stmt.Stmt, 1, libraryKey);
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                {
                    string m = SqliteNative.ColText(stmt.Stmt, 0);
                    string cm = SqliteNative.ColText(stmt.Stmt, 1);
                    long sz = SqliteNative.ColumnInt64(stmt.Stmt, 2);
                    string p = SqliteNative.ColText(stmt.Stmt, 3);
                    if (m.Length == 0 && cm.Length == 0) unmatched++;
                    else
                    {
                        checkRows.Add((m, cm, sz, p));
                        if (m.Length == 32) checkMd5s.Add(m);
                        else if (cm.Length == 32) checkMd5s.Add(cm);
                    }
                }
            }
            if (checkRows.Count > 0)
            {
                var fetchedSources = SqliteQuerySourcesForMd5sLocked(db, checkMd5s, out int archGen, out bool srcFailed);
                lock (_srcLock)
                {
                    MergeFetchedSourcesIntoMemLocked(fetchedSources, checkMd5s, archGen, false, srcFailed);
                    foreach (var cr in checkRows)
                    {
                        var sl = GetMatchingSightingsForRecordLocked(cr.QqMediaKey, cr.ContentMd5, cr.RepSize, cr.RepPath);
                        if (sl == null || sl.Count == 0) unmatched++;
                    }
                }
            }
            foreach (var r in transSnap)
            {
                if (!string.Equals(r.source, "none", StringComparison.Ordinal) && r.group_id == -1 && string.IsNullOrEmpty(r.sender_qq))
                    unmatched++;
            }
        }

        int animDone = 0;
        using (var stmt = new SqliteStmtScope(db, @"
            SELECT COUNT(*)
            FROM library_image li
            JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
            WHERE li.library_key = ?1 AND fa.anim_kind != '';"))
        {
            SqliteNative.BindText(stmt.Stmt, 1, libraryKey);
            if (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                animDone = SqliteNative.ColumnInt(stmt.Stmt, 0);
        }

        int tomatoTotal = 0, tomatoDone = 0;
        using (var stmt = new SqliteStmtScope(db, @"
            SELECT COUNT(*),
                   SUM(CASE WHEN fa.tomato_state >= 0 THEN 1 ELSE 0 END)
            FROM library_image li
            LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
            WHERE li.library_key = ?1
              AND li.rep_size >= ?2
              AND lower(li.rep_path) NOT LIKE '%.gif';"))
        {
            SqliteNative.BindText(stmt.Stmt, 1, libraryKey);
            SqliteNative.BindInt64(stmt.Stmt, 2, 30 * 1024);
            if (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                tomatoTotal = SqliteNative.ColumnInt(stmt.Stmt, 0);
                tomatoDone = SqliteNative.ColumnInt(stmt.Stmt, 1);
            }
        }

        int prmTotal = 0, prmDone = 0;
        using (var stmt = new SqliteStmtScope(db, @"
            SELECT COUNT(*),
                   SUM(CASE WHEN fa.prm_state = 1 THEN 1 ELSE 0 END)
            FROM library_image li
            LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
            WHERE li.library_key = ?1
              AND li.source != 'none';"))
        {
            SqliteNative.BindText(stmt.Stmt, 1, libraryKey);
            if (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                prmTotal = SqliteNative.ColumnInt(stmt.Stmt, 0);
                prmDone = SqliteNative.ColumnInt(stmt.Stmt, 1);
            }
        }

        lock (_stateLock)
        {
            if (snap != null && !MatchesActiveScanSnapshotLocked(snap)) return;
            if (snap == null && !string.Equals(_currentLibraryKey, libraryKey, StringComparison.Ordinal)) return;
            _macStatsLibKey = libraryKey;
            _macStatsNtqqCount = ntqq;
            _macStatsIsQqExplicit = isQqExplicit;
            _stats = stats;
            _macPhFilteredTotal = phTotal;
            _macPhFilteredBySrc = phBySrc;
            _qqCounts = qqCounts;
            _unmatchedAiCount = unmatched;
            _isQqLibrary = isQqLib;
            _dedupedCount = dedupedCount;
            _animTotal = stats["all"];
            _animDone = animDone;
            _animCount = animCount;
            _tomatoTotal = tomatoTotal;
            _tomatoDone = tomatoDone;
            _tomatoCount = tomatoCount;
            _prmTotal = prmTotal;
            _prmDone = prmDone;
        }
        Interlocked.Increment(ref _animVersion);
    }

    // ---------- Record Hydration & Bounded LRU ----------
    private static ImageRecord HydrateRecordFromLibRow(
        IntPtr stmt, int idCol, int fileIdCol, int pathCol, int mtimeCol, int sizeCol,
        int displayTimeCol, int chatTimeCol, int sourceCol, int modelCol, int familyCol,
        int originCol, int senderQqCol, int qqMkCol, int isTomatoCol, int animKindCol, int acctsCsvCol,
        int contentMd5Col = -1, int phRuleCol = -1, int phExcRuleCol = -1, int phVerCol = -1,
        int prmGenCol = -1, int prmGenVerCol = -1, int hasTomatoMetaCol = -1,
        int promptKeyCol = -1, int stDevCol = -1, int stInoCol = -1)
    {
        int id = SqliteNative.ColumnInt(stmt, idCol);
        long fileId = SqliteNative.ColumnInt64(stmt, fileIdCol);
        string path = SqliteNative.ColText(stmt, pathCol);
        long mtime = SqliteNative.ColumnInt64(stmt, mtimeCol);
        long size = SqliteNative.ColumnInt64(stmt, sizeCol);
        long displayTime = SqliteNative.ColumnInt64(stmt, displayTimeCol);
        long chatTime = SqliteNative.ColumnInt64(stmt, chatTimeCol);
        string src = SqliteNative.ColText(stmt, sourceCol);
        if (string.IsNullOrEmpty(src)) src = "none";
        string mdl = SqliteNative.ColText(stmt, modelCol);
        string origin = SqliteNative.ColText(stmt, originCol);
        string senderQq = SqliteNative.ColText(stmt, senderQqCol);
        string qqmk = SqliteNative.ColText(stmt, qqMkCol);
        bool isTom = SqliteNative.ColumnInt(stmt, isTomatoCol) != 0;
        string animStr = SqliteNative.ColText(stmt, animKindCol);
        string acctsCsv = SqliteNative.ColText(stmt, acctsCsvCol);
        string cmd5 = contentMd5Col >= 0 ? SqliteNative.ColText(stmt, contentMd5Col) : "";
        string phRuleStr = phRuleCol >= 0 ? SqliteNative.ColText(stmt, phRuleCol) : "";
        string phExcStr = phExcRuleCol >= 0 ? SqliteNative.ColText(stmt, phExcRuleCol) : "";
        int phVer = phVerCol >= 0 ? SqliteNative.ColumnInt(stmt, phVerCol) : 0;
        string prmGen = (prmGenCol >= 0 && SqliteNative.ColumnType(stmt, prmGenCol) != SqliteNative.TypeNull)
            ? SqliteNative.ColText(stmt, prmGenCol) : null;
        int prmGenVer = prmGenVerCol >= 0 ? SqliteNative.ColumnInt(stmt, prmGenVerCol) : 0;
        bool hasTomMeta = hasTomatoMetaCol >= 0 && SqliteNative.ColumnInt(stmt, hasTomatoMetaCol) != 0;
        ulong pkey = promptKeyCol >= 0 ? unchecked((ulong)SqliteNative.ColumnInt64(stmt, promptKeyCol)) : 0UL;
        long stDev = stDevCol >= 0 ? SqliteNative.ColumnInt64(stmt, stDevCol) : 0;
        long stIno = stInoCol >= 0 ? SqliteNative.ColumnInt64(stmt, stInoCol) : 0;

        ParseAccountsCsv(acctsCsv, out string primaryAcct, out string[] extraAccts);
        char animCh = '\0';
        if (animStr == "g") animCh = 'g';
        else if (animStr == "w") animCh = 'w';
        else if (animStr == "-") animCh = '-';

        var rec = new ImageRecord
        {
            id = id,
            _fileId = fileId,
            _stDev = stDev,
            _stIno = stIno,
            _promptKey = pkey,
            path = path,
            name = Path.GetFileName(path) ?? "",
            source = string.Intern(src),
            model = mdl.Length == 0 ? "" : string.Intern(mdl),
            model_lower = mdl.Length == 0 ? "" : string.Intern(LowerShared(mdl)),
            sender_qq = senderQq.Length == 0 ? "" : string.Intern(senderQq),
            origin_tag = origin.Length == 0 ? "" : string.Intern(origin),
            mtime = mtime,
            chat_time = chatTime,
            display_time = displayTime,
            size = size,
            md5 = qqmk,
            content_md5 = cmd5,
            account = primaryAcct,
            extra_accounts = extraAccts,
            _isTomato = isTom,
            tomatoMeta = hasTomMeta,
            _prmGen = prmGen,
            _prmGenVer = prmGenVer,
            anim = animCh,
            phRule = phRuleStr.Length > 0 ? phRuleStr : null,
            phExcRule = phExcStr.Length > 0 ? phExcStr : null,
            phVer = phVer
        };
        return rec;
    }

    private static void HydrateSourceDisplayFieldsLocked(ImageRecord r)
    {
        if (r == null) return;
        EnsureDirectoriesLoadedLocked();
        if (TryGetPrimarySourceForRecordLocked(r.md5, r.content_md5, r.size, r.path, out Sighting s))
        {
            r.sender_qq = s.Qq.ToString(CultureInfo.InvariantCulture);
            r.group_id = s.Group;
            r.source_kind = s.Kind.ToString();
            r.sender_name = DisplayNameLocked(s.Qq, s.Group);
            r.chat_time = PrimarySightingChatTimeTicks(s);
        }
        else
        {
            r.group_id = -1;
            bool hasQq = long.TryParse(r.sender_qq, out long q);
            r.source_kind = hasQq ? "legacy" : "";
            r.sender_name = hasQq ? DisplayNameLocked(q, 0) : "";
            r.chat_time = 0;
        }
        r.display_time = ResolveDisplayTime(r);
    }

    private static ImageRecord GetLibraryRecordByIdMac(int id)
    {
        if (id <= 0) return null;
        lock (_stateLock)
        {
            for (int i = 0; i < _macTransientRecords.Count; i++)
                if (_macTransientRecords[i].id == id) return _macTransientRecords[i];
        }
        string libKey = GetCurrentLibraryKeyMac();
        if (string.IsNullOrEmpty(libKey)) return null;
        int gen = Volatile.Read(ref _macProjCacheGen);
        long lruKey = ((long)gen << 32) | (uint)id;
        if (_macRecordLru.TryGet(lruKey, out var cached) && cached != null)
            return cached;

        ImageRecord rec = null;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            EnsureLibraryPhEvaluatedLocked(db, libKey);
            using (var stmt = new SqliteStmtScope(db, @"
                SELECT li.id, li.rep_file_id, li.rep_path, li.rep_mtime, li.rep_size, li.display_time, li.rep_chat_time,
                       li.source, li.model, li.family, li.origin_tag, li.sender_qq, li.qq_media_key,
                       li.is_tomato, li.anim_kind, li.accounts_csv,
                       COALESCE(fa.anim_kind, ''), COALESCE(fa.tomato_state, -1), COALESCE(fa.tomato_dir, 0), COALESCE(fa.tomato_src_path, ''),
                       li.content_md5, li.ph_rule, li.ph_exc_rule, li.ph_ver,
                       li.prm_gen, li.prm_gen_ver, li.has_tomato_meta,
                       li.prompt_key, COALESCE(f.st_dev, 0), COALESCE(f.st_ino, 0)
                FROM library_image li
                LEFT JOIN file f ON f.file_id = li.rep_file_id
                LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
                WHERE li.id = ?1 AND li.library_key = ?2
                LIMIT 1;"))
            {
                SqliteNative.BindInt(stmt.Stmt, 1, id);
                SqliteNative.BindText(stmt.Stmt, 2, libKey);
                if (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                {
                    rec = HydrateRecordFromLibRow(stmt.Stmt, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29);
                    string faAnim = SqliteNative.ColText(stmt.Stmt, 16);
                    if (faAnim.Length > 0 && rec.anim == '\0') rec.anim = faAnim[0];
                    int faTom = SqliteNative.ColumnInt(stmt.Stmt, 17);
                    if (faTom == 1) rec._isTomato = true;
                    rec._tomatoDir = SqliteNative.ColumnInt(stmt.Stmt, 18);
                    rec._tomatoSrcPath = SqliteNative.ColText(stmt.Stmt, 19);
                }
            }
        }
        if (rec != null)
        {
            string srcMd5 = !string.IsNullOrEmpty(rec.md5) ? rec.md5 : rec.content_md5;
            Dictionary<string, List<Sighting>> fetchedSources = null;
            int archGen = 0; bool srcFailed = false;
            string[] reqMd5s = !string.IsNullOrEmpty(srcMd5) && srcMd5.Length == 32 ? new[] { srcMd5 } : Array.Empty<string>();
            if (reqMd5s.Length > 0)
                fetchedSources = SqliteQuerySourcesForMd5sMac(reqMd5s, out archGen, out srcFailed);
            lock (_srcLock)
            {
                if (reqMd5s.Length > 0)
                    MergeFetchedSourcesIntoMemLocked(fetchedSources, reqMd5s, archGen, false, srcFailed);
                HydrateSourceDisplayFieldsLocked(rec);
            }
            if (Volatile.Read(ref _macProjCacheGen) == gen)
                _macRecordLru.Set(lruKey, rec);
        }
        return rec;
    }

    private static void EnsureRecordPayloadLoadedMac(ImageRecord rec)
    {
        AssertCacheLockOrderMac();
        if (rec == null || rec.origin_tag == "drop" || rec._payloadLoaded) return;
        long fid = rec._fileId;
        var pKey = (fid, rec.mtime, rec.size);
        if (fid > 0 && _macPayloadLru.TryGet(pKey, out var cached))
        {
            rec.prompt = cached.Prompt;
            rec.prompt_lower = cached.PromptLower;
            rec.neg_start = cached.NegStart;
            rec._payloadLoaded = true;
            return;
        }
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            string sql = fid > 0
                ? @"SELECT fp.prompt, fp.prompt_lower, fp.neg_start, f.file_id,
                           COALESCE(fa.tomato_state, -1), COALESCE(fa.tomato_meta_state, -1),
                           COALESCE(fa.tomato_meta_model_ver, 0), COALESCE(fa.tomato_meta_prompt, '')
                    FROM file f
                    LEFT JOIN file_payload fp ON fp.file_id = f.file_id
                    LEFT JOIN file_analysis fa ON fa.file_id = f.file_id AND fa.mtime = f.mtime AND fa.size = f.size
                    WHERE f.file_id = ?1 LIMIT 1;"
                : @"SELECT fp.prompt, fp.prompt_lower, fp.neg_start, f.file_id,
                           COALESCE(fa.tomato_state, -1), COALESCE(fa.tomato_meta_state, -1),
                           COALESCE(fa.tomato_meta_model_ver, 0), COALESCE(fa.tomato_meta_prompt, '')
                    FROM file f
                    LEFT JOIN file_payload fp ON fp.file_id = f.file_id
                    LEFT JOIN file_analysis fa ON fa.file_id = f.file_id AND fa.mtime = f.mtime AND fa.size = f.size
                    WHERE f.path = ?1 LIMIT 1;";
            using (var stmt = new SqliteStmtScope(db, sql))
            {
                if (fid > 0) SqliteNative.BindInt64(stmt.Stmt, 1, fid);
                else SqliteNative.BindText(stmt.Stmt, 1, rec.path);
                if (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                {
                    string pr = SqliteNative.ColText(stmt.Stmt, 0);
                    string prLow = SqliteNative.ColText(stmt.Stmt, 1);
                    int negStart = SqliteNative.ColumnInt(stmt.Stmt, 2);
                    long actualFid = SqliteNative.ColumnInt64(stmt.Stmt, 3);
                    int tState = SqliteNative.ColumnInt(stmt.Stmt, 4);
                    int tmState = SqliteNative.ColumnInt(stmt.Stmt, 5);
                    int tmVer = SqliteNative.ColumnInt(stmt.Stmt, 6);
                    string tmPrompt = SqliteNative.ColText(stmt.Stmt, 7);
                    if (rec.tomatoMeta && tState == 1 && tmState == 1 && tmVer == CurrentModelVer)
                    {
                        pr = tmPrompt;
                        prLow = pr.Length > 0 ? BuildSearchLower(pr, out negStart) : "";
                        if (pr.Length == 0) negStart = -1;
                    }
                    else if (prLow.Length == 0 && pr.Length > 0)
                        prLow = BuildSearchLower(pr, out negStart);
                    rec.prompt = pr;
                    rec.prompt_lower = prLow;
                    rec.neg_start = negStart;
                    rec._fileId = actualFid;
                    rec._payloadLoaded = true;
                    _macPayloadLru.Set((actualFid, rec.mtime, rec.size), (pr, prLow, negStart));
                    return;
                }
            }
        }
        rec._payloadLoaded = true;
    }

    private static ImageRecord SqliteFindLibraryRecordByMd5Mac(string md5)
    {
        if (string.IsNullOrEmpty(md5)) return null;
        string libKey = GetCurrentLibraryKeyMac();
        if (string.IsNullOrEmpty(libKey)) return null;
        int id = 0;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            using (var stmt = new SqliteStmtScope(db,
                "SELECT id FROM library_image WHERE library_key = ?1 AND qq_media_key = ?2 LIMIT 1;"))
            {
                SqliteNative.BindText(stmt.Stmt, 1, libKey);
                SqliteNative.BindText(stmt.Stmt, 2, md5.ToLowerInvariant());
                if (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                    id = SqliteNative.ColumnInt(stmt.Stmt, 0);
            }
        }
        return id > 0 ? GetLibraryRecordByIdMac(id) : null;
    }

    private static Dictionary<string, int> GetFavCountsMac()
    {
        var res = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        List<QqFavorite> favSnap;
        List<ImageRecord> transSnap;
        string libKey;
        lock (_stateLock)
        {
            libKey = _currentLibraryKey ?? "";
            if (_config.fav_qqs == null || _config.fav_qqs.Count == 0) return res;
            favSnap = new List<QqFavorite>(_config.fav_qqs);
            transSnap = new List<ImageRecord>(_macTransientRecords);
        }

        var idSets = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        var numericToKeys = new Dictionary<long, List<string>>();
        var favKeys = new List<string>(favSnap.Count);
        foreach (var f in favSnap)
        {
            if (f == null || string.IsNullOrEmpty(f.qq)) continue;
            if (!idSets.ContainsKey(f.qq))
            {
                idSets[f.qq] = new HashSet<int>();
                favKeys.Add(f.qq);
                res[f.qq] = 0;
                if (long.TryParse(f.qq, out long nq) && nq > 0)
                {
                    if (!numericToKeys.TryGetValue(nq, out var list)) numericToKeys[nq] = list = new List<string>(1);
                    list.Add(f.qq);
                }
            }
        }
        if (favKeys.Count == 0) return res;

        if (!string.IsNullOrEmpty(libKey))
        {
            var favNums = numericToKeys.Keys.ToList();
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                SqliteEnsureSourcesSyncedLocked(db, out _);

                const int chunk = 400;
                for (int off = 0; off < favKeys.Count; off += chunk)
                {
                    int n = Math.Min(chunk, favKeys.Count - off);
                    var marks = new List<string>(n);
                    for (int i = 0; i < n; i++) marks.Add("?" + (i + 2) + " COLLATE NOCASE");
                    using var stmt = new SqliteStmtScope(db,
                        $"SELECT li.id, li.sender_qq FROM library_image li WHERE li.library_key = ?1 AND li.sender_qq IN ({string.Join(",", marks)});");
                    SqliteNative.BindText(stmt.Stmt, 1, libKey);
                    for (int i = 0; i < n; i++) SqliteNative.BindText(stmt.Stmt, i + 2, favKeys[off + i]);
                    while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                    {
                        int id = SqliteNative.ColumnInt(stmt.Stmt, 0);
                        string sqq = SqliteNative.ColText(stmt.Stmt, 1);
                        if (idSets.TryGetValue(sqq, out var set)) set.Add(id);
                    }
                }

                for (int off = 0; off < favNums.Count; off += chunk)
                {
                    int n = Math.Min(chunk, favNums.Count - off);
                    var marks = new List<string>(n);
                    for (int i = 0; i < n; i++) marks.Add("?" + (i + 2));
                    string numIn = string.Join(",", marks);

                    using (var stmt = new SqliteStmtScope(db,
                        $"SELECT DISTINCT li.id, s.qq FROM library_image li JOIN source_sighting s ON s.md5 = li.qq_media_key WHERE li.library_key = ?1 AND li.qq_media_key != '' AND s.kind IN ('d','f') AND s.qq IN ({numIn});"))
                    {
                        SqliteNative.BindText(stmt.Stmt, 1, libKey);
                        for (int i = 0; i < n; i++) SqliteNative.BindInt64(stmt.Stmt, i + 2, favNums[off + i]);
                        while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                        {
                            int id = SqliteNative.ColumnInt(stmt.Stmt, 0);
                            long sqq = SqliteNative.ColumnInt64(stmt.Stmt, 1);
                            if (numericToKeys.TryGetValue(sqq, out var keys))
                                foreach (string k in keys) idSets[k].Add(id);
                        }
                    }

                    using (var stmt = new SqliteStmtScope(db,
                        $"SELECT li.id, li.rep_size, li.rep_path, s.qq, s.file_size, s.file_ext FROM library_image li JOIN source_sighting s ON s.md5 = li.content_md5 WHERE li.library_key = ?1 AND li.qq_media_key = '' AND li.content_md5 != '' AND s.kind IN ('d','f') AND s.qq IN ({numIn});"))
                    {
                        SqliteNative.BindText(stmt.Stmt, 1, libKey);
                        for (int i = 0; i < n; i++) SqliteNative.BindInt64(stmt.Stmt, i + 2, favNums[off + i]);
                        while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                        {
                            int id = SqliteNative.ColumnInt(stmt.Stmt, 0);
                            long repSize = SqliteNative.ColumnInt64(stmt.Stmt, 1);
                            string repPath = SqliteNative.ColText(stmt.Stmt, 2);
                            long sqq = SqliteNative.ColumnInt64(stmt.Stmt, 3);
                            var s = new Sighting { FileSize = SqliteNative.ColumnInt64(stmt.Stmt, 4), FileExt = SqliteNative.ColText(stmt.Stmt, 5) };
                            if (!IsContentMd5SightingMatch(s, repSize, repPath)) continue;
                            if (numericToKeys.TryGetValue(sqq, out var keys))
                                foreach (string k in keys) idSets[k].Add(id);
                        }
                    }
                }
            }
        }

        if (transSnap.Count > 0)
        {
            var transMd5s = CollectRecordMd5Keys(transSnap);
            if (transMd5s.Count > 0)
            {
                var fetched = SqliteQuerySourcesForMd5sMac(transMd5s, out int archGen, out bool srcFailed);
                lock (_srcLock) { MergeFetchedSourcesIntoMemLocked(fetched, transMd5s, archGen, false, srcFailed); }
            }
            lock (_srcLock)
            {
                foreach (var tr in transSnap)
                {
                    if (tr == null) continue;
                    foreach (string fq in favKeys)
                    {
                        var single = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fq };
                        if (RecordMatchesSenderQqLocked(tr, single)) idSets[fq].Add(tr.id);
                    }
                }
            }
        }

        foreach (string fq in favKeys) res[fq] = idSets[fq].Count;
        return res;
    }

    // ---------- Query & Filtering ----------
    private sealed class SqlBindParam
    {
        public string Text;
        public long IntVal;
        public bool IsInt;
        public static SqlBindParam Str(string s) => new() { Text = s ?? "" };
        public static SqlBindParam Num(long n) => new() { IntVal = n, IsInt = true };
    }

    private sealed class PreparedQueryContext
    {
        public string LibraryKey = "";
        public string NormSrc = "all";
        public char GenCode = '\0';
        public string Origin = "all";
        public string Model = "";
        public string Family = "";
        public string FamilyPrefix;
        public string SubRoot;
        public string Subdir = "";
        public string AccountFilterId = "";
        public HashSet<string> QqTargets = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> FavSet = new(StringComparer.OrdinalIgnoreCase);
        public bool FavOnly;
        public long GroupFilter;
        public bool HasGroupFilter;
        public HashSet<string> GroupMd5s;
        public List<string> Includes = new();
        public List<string> Excludes = new();
        public List<string> ExactInc = new();
        public List<string> ExactExc = new();
        public bool HasTextFilter;
        public string PromptScope = "pos";
        public bool ModelCounts = true;
        public long FromTicks = -1;
        public long ToTicks = -1;
        public HashSet<string> Stars;
        public HashSet<int> KeepIds;
        public HashSet<int> OnlyIds;
        public string Sort = "new";
        public bool NeedPayloadJoin;
        public LibSameOverlayMac SameOv;
        public bool HasTwins => SameOv != null && SameOv.Twins.Count > 0;
        public bool NeedSameCSharpVerify =>
            NormSrc == "twin" || NormSrc == "dup" || NormSrc == "sprompt"
            || (HasTwins && (
                NormSrc == "meta" || NormSrc == "ai" || GenCode != '\0'
                || (NormSrc != "all" && NormSrc != "none" && NormSrc != "filtered" && NormSrc != "anim" && NormSrc != "tomato")
                || Model.Length > 0 || Family.Length > 0 || HasTextFilter));
        public bool NeedStarFilter => Stars != null;
        public bool NeedStarSort => Sort == "star_new" || Sort == "star_old";
        public bool NeedCSharpVerify => HasTextFilter || HasGroupFilter || NeedStarFilter || NeedStarSort
            || NeedSameCSharpVerify
            || FamilyPrefix != null || Subdir == "." || (OnlyIds != null && OnlyIds.Count > 500)
            || FavOnly || QqTargets.Count > 0;
    }

    private static PreparedQueryContext PrepareQueryContextMac(FilterSpec spec)
    {
        var ctx = new PreparedQueryContext
        {
            LibraryKey = "",
            NormSrc = (spec.source ?? "all").Trim().ToLowerInvariant(),
            Origin = string.IsNullOrEmpty(spec.origin) ? "all" : spec.origin,
            Model = spec.model ?? "",
            Family = spec.family ?? "",
            Sort = spec.sort ?? "new",
            FavOnly = spec.fav_only,
            PromptScope = spec.prompt_scope == "neg" || spec.prompt_scope == "all" ? spec.prompt_scope : "pos"
        };
        ctx.GenCode = GenCodeOf(ctx.NormSrc);
        ctx.FamilyPrefix = ctx.Family.Length > 1 && ctx.Family.EndsWith("*") ? ctx.Family.Substring(0, ctx.Family.Length - 1) : null;
        ctx.ModelCounts = ctx.PromptScope != "neg";

        string subdir = (spec.subdir ?? "").Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        ctx.Subdir = subdir;
        string curFolderSnap; int rootCount;
        List<QqFavorite> favSnap;
        List<AccountDescriptor> acctSnap;
        lock (_stateLock)
        {
            ctx.LibraryKey = _currentLibraryKey ?? "";
            curFolderSnap = _currentFolder ?? "";
            rootCount = _currentRoots.Count;
            favSnap = _config.fav_qqs != null ? new List<QqFavorite>(_config.fav_qqs) : new List<QqFavorite>();
            acctSnap = new List<AccountDescriptor>(_currentAccounts);
        }
        if (subdir.Length > 0 && rootCount <= 1 && curFolderSnap.Length > 0 && Path.IsPathRooted(curFolderSnap))
            ctx.SubRoot = DirectoryPrefix(curFolderSnap);
        string acctId = spec.account ?? "";
        if (acctId.Length > 0 && !acctSnap.Any(a => string.Equals(a.Id, acctId, StringComparison.OrdinalIgnoreCase)))
        {
            var byLabel = acctSnap.FirstOrDefault(a => string.Equals(a.Label, acctId, StringComparison.OrdinalIgnoreCase));
            if (byLabel != null) acctId = byLabel.Id;
        }
        ctx.AccountFilterId = acctId;
        foreach (var f in favSnap) if (f != null && !string.IsNullOrEmpty(f.qq)) ctx.FavSet.Add(f.qq);

        foreach (string rawTok in (spec.qq ?? "").Split(new[] { ',', '，', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string tok = rawTok.Trim();
            if (string.IsNullOrEmpty(tok)) continue;
            ctx.QqTargets.Add(tok);
            foreach (var fav in favSnap)
                if (fav != null && !string.IsNullOrEmpty(fav.qq) && !string.IsNullOrEmpty(fav.note) && fav.note.IndexOf(tok, StringComparison.OrdinalIgnoreCase) >= 0)
                    ctx.QqTargets.Add(fav.qq);
            if (!PureQqRe.IsMatch(tok)) lock (_srcLock) { EnsureDirectoriesLoadedLocked(); foreach (string q in FindQqByNameLocked(tok)) ctx.QqTargets.Add(q); }
        }

        if ((ctx.FavOnly && ctx.FavSet.Count > 500) || ctx.QqTargets.Count > 500)
            EnsureLibrarySourcesLoadedMac();

        if (!string.IsNullOrEmpty(spec.group))
        {
            if (spec.group == "unknown") { ctx.GroupFilter = -1; ctx.HasGroupFilter = true; }
            else if (long.TryParse(spec.group, out long gf)) { ctx.GroupFilter = gf; ctx.HasGroupFilter = true; }
        }
        if (ctx.HasGroupFilter)
        {
            EnsureLibrarySourcesLoadedMac();
            if (ctx.GroupFilter != -1)
            {
                var md5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                lock (_srcLock)
                {
                    foreach (var kv in _srcByMd5)
                        foreach (var s in kv.Value)
                            if (s.Group == ctx.GroupFilter) { md5s.Add(kv.Key); break; }
                }
                ctx.GroupMd5s = md5s;
            }
        }

        foreach (System.Text.RegularExpressions.Match tm in SearchTokenRe.Matches(spec.prompt ?? ""))
        {
            string tok = tm.Value.Trim();
            bool neg = tok.Length > 1 && tok[0] == '-';
            if (neg) tok = tok.Substring(1);
            bool exact = tok.Length >= 2 && ((tok[0] == '"' && tok[tok.Length - 1] == '"') || (tok[0] == '“' && tok[tok.Length - 1] == '”'));
            if (exact) tok = tok.Substring(1, tok.Length - 2).Trim();
            tok = tok.ToLowerInvariant();
            if (tok.Length == 0 || tok == "-") continue;
            if (exact) (neg ? ctx.ExactExc : ctx.ExactInc).Add(tok);
            else (neg ? ctx.Excludes : ctx.Includes).Add(tok);
        }
        ctx.HasTextFilter = ctx.Includes.Count + ctx.Excludes.Count + ctx.ExactInc.Count + ctx.ExactExc.Count > 0;
        ctx.NeedPayloadJoin = ctx.HasTextFilter;

        ctx.FromTicks = LocalDateToUtcTicks(spec.date_from, false);
        ctx.ToTicks = LocalDateToUtcTicks(spec.date_to, true);
        if (spec.starred_only) ctx.Stars = GetStarKeysSnapshot();
        ctx.KeepIds = spec.starred_only && spec.keep_ids != null && spec.keep_ids.Count > 0 ? new HashSet<int>(spec.keep_ids) : null;
        ctx.OnlyIds = spec.only_ids != null && spec.only_ids.Count > 0 ? new HashSet<int>(spec.only_ids) : null;

        if (!string.IsNullOrEmpty(ctx.LibraryKey) && _sameView != null && (_sameView.Groups > 0 || _sameView.Prompts.Count > 0))
        {
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                EnsureLibraryPhEvaluatedLocked(db, ctx.LibraryKey);
                ctx.SameOv = GetLibSameOverlayMac(db, ctx.LibraryKey);
            }
            if (ctx.HasTextFilter && ctx.HasTwins)
            {
                var seenTwins = new HashSet<ImageRecord>();
                foreach (var kv in ctx.SameOv.Twins.Values)
                {
                    if (kv.Twin != null && seenTwins.Add(kv.Twin))
                        EnsureRecordPayloadLoadedMac(kv.Twin);
                }
            }
        }
        return ctx;
    }

    private static string BuildIdSetSqlOrFallback(ICollection<int> ids, string fallbackSql, List<SqlBindParam> parms)
    {
        if (ids == null || ids.Count == 0) return null;
        if (ids.Count > 400) return fallbackSql;
        var marks = new List<string>(ids.Count);
        foreach (int id in ids)
        {
            parms.Add(SqlBindParam.Num(id));
            marks.Add("?" + parms.Count);
        }
        return "li.id IN (" + string.Join(",", marks) + ")";
    }

    private static bool HasNonAscii(string s)
    {
        for (int i = 0; i < s.Length; i++) if (s[i] > 127) return true;
        return false;
    }

    private static void AddSenderFilterSqlClause(HashSet<string> targets, List<string> clauses, List<SqlBindParam> parms)
    {
        if (targets == null || targets.Count == 0 || targets.Count > 500) return;
        var strMarks = new List<string>(targets.Count);
        var numMarks = new List<string>(targets.Count);
        foreach (string q in targets)
        {
            parms.Add(SqlBindParam.Str(q));
            strMarks.Add("?" + parms.Count + " COLLATE NOCASE");
            if (long.TryParse(q, out long nq) && nq > 0)
            {
                parms.Add(SqlBindParam.Num(nq));
                numMarks.Add("?" + parms.Count);
            }
        }
        string senderClause = "li.sender_qq IN (" + string.Join(",", strMarks) + ")";
        if (numMarks.Count > 0)
        {
            string numIn = string.Join(",", numMarks);
            clauses.Add($@"({senderClause}
                OR (li.qq_media_key != '' AND EXISTS (SELECT 1 FROM source_sighting s WHERE s.md5 = li.qq_media_key AND s.kind IN ('d','f') AND s.qq IN ({numIn})))
                OR (li.qq_media_key = '' AND li.content_md5 != '' AND EXISTS (SELECT 1 FROM source_sighting s WHERE s.md5 = li.content_md5 AND s.kind IN ('d','f') AND s.qq IN ({numIn}))))");
        }
        else
        {
            clauses.Add(senderClause);
        }
    }

    private static string BuildWhereClause(PreparedQueryContext ctx, List<SqlBindParam> parms, out bool impossible)
    {
        impossible = false;
        var clauses = new List<string> { "li.library_key = ?" + (parms.Count + 1) };
        parms.Add(SqlBindParam.Str(ctx.LibraryKey));

        if (ctx.OnlyIds != null)
        {
            if (ctx.OnlyIds.Count == 0) { impossible = true; return ""; }
            if (ctx.OnlyIds.Count <= 500)
            {
                var idMarks = new List<string>(ctx.OnlyIds.Count);
                foreach (int id in ctx.OnlyIds)
                {
                    parms.Add(SqlBindParam.Num(id));
                    idMarks.Add("?" + parms.Count);
                }
                clauses.Add("li.id IN (" + string.Join(",", idMarks) + ")");
            }
        }

        string twinOrClause = ctx.HasTwins ? BuildIdSetSqlOrFallback(ctx.SameOv.Twins.Keys, "li.source = 'none'", parms) : null;

        if (ctx.NormSrc == "filtered")
            clauses.Add("li.ph_rule != ''");
        else
        {
            if (_config.ph_filter && !ctx.NeedStarFilter) clauses.Add("li.ph_rule = ''");
            char genCode = ctx.GenCode;
            if (ctx.NormSrc == "anim")
                clauses.Add("li.anim_kind IN ('g','w')");
            else if (ctx.NormSrc == "tomato")
                clauses.Add("li.is_tomato = 1");
            else if (ctx.NormSrc == "twin")
            {
                if (twinOrClause == null) { impossible = true; return ""; }
                clauses.Add(twinOrClause);
            }
            else if (ctx.NormSrc == "dup")
            {
                if (ctx.SameOv == null || ctx.SameOv.DupIds.Count == 0) { impossible = true; return ""; }
                string dupSql = BuildIdSetSqlOrFallback(ctx.SameOv.DupIds, null, parms);
                if (dupSql != null) clauses.Add(dupSql);
            }
            else if (ctx.NormSrc == "sprompt")
            {
                if (ctx.SameOv == null || ctx.SameOv.SamePromptIds.Count == 0) { impossible = true; return ""; }
                string spSql = BuildIdSetSqlOrFallback(ctx.SameOv.SamePromptIds, null, parms);
                if (spSql != null) clauses.Add(spSql);
            }
            else if (ctx.NormSrc == "ai")
            {
                string baseAi = "li.source != 'none' OR li.is_tomato = 1 OR li.anim_kind IN ('g','w')";
                clauses.Add(twinOrClause != null ? $"({baseAi} OR {twinOrClause})" : $"({baseAi})");
            }
            else if (genCode != '\0')
            {
                parms.Add(SqlBindParam.Str("%" + genCode + "%"));
                string baseGen = $"li.source = 'novelai' AND li.prm_gen IS NOT NULL AND li.prm_gen LIKE ?{parms.Count}";
                clauses.Add(twinOrClause != null ? $"(({baseGen}) OR {twinOrClause})" : baseGen);
            }
            else if (ctx.NormSrc == "meta")
            {
                clauses.Add(twinOrClause != null ? $"(li.source != 'none' OR {twinOrClause})" : "li.source != 'none'");
            }
            else if (ctx.NormSrc == "none")
            {
                clauses.Add("li.source = 'none'");
            }
            else if (ctx.NormSrc != "all")
            {
                parms.Add(SqlBindParam.Str(ctx.NormSrc));
                string baseSrc = "li.source = ?" + parms.Count;
                clauses.Add(twinOrClause != null ? $"({baseSrc} OR {twinOrClause})" : baseSrc);
            }
        }

        if (ctx.Origin == "ori") clauses.Add("li.origin_tag = 'ori'");
        else if (ctx.Origin == "thumb") clauses.Add("li.origin_tag = 'thumb'");
        else if (ctx.Origin == "other") clauses.Add("li.origin_tag = ''");

        if (ctx.AccountFilterId.Length > 0)
        {
            parms.Add(SqlBindParam.Str(ctx.AccountFilterId));
            clauses.Add($"EXISTS (SELECT 1 FROM library_image_member m WHERE m.library_image_id = li.id AND m.account_id = ?{parms.Count} COLLATE NOCASE)");
        }

        if (ctx.SubRoot != null)
        {
            if (ctx.Subdir == ".")
            {
                PrefixBounds(ctx.SubRoot, out string p, out string u);
                parms.Add(SqlBindParam.Str(p)); int pi = parms.Count;
                parms.Add(SqlBindParam.Str(u)); int ui = parms.Count;
                clauses.Add($"li.rep_path >= ?{pi} AND li.rep_path < ?{ui}");
            }
            else if (ctx.Subdir.Length > 0)
            {
                string subFull = Path.Combine(ctx.SubRoot, ctx.Subdir);
                PrefixBounds(subFull, out string p, out string u);
                parms.Add(SqlBindParam.Str(p)); int pi = parms.Count;
                parms.Add(SqlBindParam.Str(u)); int ui = parms.Count;
                clauses.Add($"li.rep_path >= ?{pi} AND li.rep_path < ?{ui}");
            }
        }

        if (ctx.Model.Length > 0)
        {
            string mSql;
            if (ctx.Model == UnknownModelKey) mSql = "(li.source != 'none' AND li.model = '')";
            else { parms.Add(SqlBindParam.Str(ctx.Model)); mSql = $"li.model = ?{parms.Count} COLLATE NOCASE"; }
            clauses.Add(twinOrClause != null ? $"({mSql} OR {twinOrClause})" : mSql);
        }

        if (ctx.Family.Length > 0)
        {
            string fSql;
            if (ctx.Family == UnknownModelKey) fSql = "(li.source != 'none' AND li.model = '')";
            else if (ctx.FamilyPrefix != null)
            {
                parms.Add(SqlBindParam.Str(ctx.FamilyPrefix)); int pi = parms.Count;
                string upper = ctx.FamilyPrefix.Substring(0, ctx.FamilyPrefix.Length - 1) + (char)(ctx.FamilyPrefix[ctx.FamilyPrefix.Length - 1] + 1);
                parms.Add(SqlBindParam.Str(upper)); int ui = parms.Count;
                fSql = $"(li.family >= ?{pi} AND li.family < ?{ui})";
            }
            else
            {
                parms.Add(SqlBindParam.Str(ctx.Family));
                fSql = $"li.family = ?{parms.Count}";
            }
            clauses.Add(twinOrClause != null ? $"({fSql} OR {twinOrClause})" : fSql);
        }

        if (ctx.FromTicks >= 0) { parms.Add(SqlBindParam.Num(ctx.FromTicks)); clauses.Add($"li.display_time >= ?{parms.Count}"); }
        if (ctx.ToTicks >= 0) { parms.Add(SqlBindParam.Num(ctx.ToTicks)); clauses.Add($"li.display_time < ?{parms.Count}"); }

        if (ctx.FavOnly)
        {
            if (ctx.FavSet.Count == 0) { impossible = true; return ""; }
            AddSenderFilterSqlClause(ctx.FavSet, clauses, parms);
        }
        if (ctx.QqTargets.Count > 0)
            AddSenderFilterSqlClause(ctx.QqTargets, clauses, parms);

        if (ctx.HasGroupFilter)
        {
            if (ctx.GroupFilter != -1)
            {
                if (ctx.GroupMd5s == null || ctx.GroupMd5s.Count == 0) { impossible = true; return ""; }
                clauses.Add("(li.qq_media_key != '' OR li.content_md5 != '')");
            }
        }

        if (ctx.NeedStarFilter)
        {
            if (ctx.Stars.Count == 0 && (ctx.KeepIds == null || ctx.KeepIds.Count == 0))
            {
                impossible = true;
                return "";
            }
        }

        if (ctx.HasTextFilter)
        {
            // Sound SQLite superset pre-filter: include Layer 2 Tomato (`li.has_tomato_meta = 1`) and Layer 3 twin candidates
            // so exact text matching in VerifyCandidateRow never drops borrowed/tomato metadata.
            string extraOr = twinOrClause != null ? $" OR li.has_tomato_meta = 1 OR {twinOrClause}" : " OR li.has_tomato_meta = 1";
            if (ctx.PromptScope == "neg")
                clauses.Add($"(fp.neg_start >= 0{extraOr})");
            else if (!ctx.ModelCounts)
                clauses.Add($"(fp.prompt_lower != ''{extraOr})");
            else
                clauses.Add($"(fp.prompt_lower != '' OR li.model != ''{extraOr})");

            foreach (string inc in ctx.Includes)
            {
                parms.Add(SqlBindParam.Str(inc)); int pi = parms.Count;
                if (!ctx.ModelCounts)
                    clauses.Add($"(instr(fp.prompt_lower, ?{pi}) > 0{extraOr})");
                else if (HasNonAscii(inc))
                    clauses.Add($"(instr(fp.prompt_lower, ?{pi}) > 0 OR li.model != ''{extraOr})");
                else
                    clauses.Add($"(instr(fp.prompt_lower, ?{pi}) > 0 OR instr(lower(li.model), ?{pi}) > 0{extraOr})");
            }
            foreach (string tag in ctx.ExactInc)
            {
                string tSpace = tag.IndexOf('_') >= 0 ? tag.Replace('_', ' ') : tag;
                string tUnder = tag.IndexOf(' ') >= 0 ? tag.Replace(' ', '_') : tag;
                var orParts = new List<string>();
                parms.Add(SqlBindParam.Str(tSpace));
                orParts.Add($"instr(fp.prompt_lower, ?{parms.Count}) > 0");
                if (tUnder != tSpace)
                {
                    parms.Add(SqlBindParam.Str(tUnder));
                    orParts.Add($"instr(fp.prompt_lower, ?{parms.Count}) > 0");
                }
                if (ctx.ModelCounts)
                {
                    parms.Add(SqlBindParam.Str(tag));
                    orParts.Add(HasNonAscii(tag) ? "li.model != ''" : $"lower(li.model) = ?{parms.Count}");
                }
                orParts.Add("li.has_tomato_meta = 1");
                if (twinOrClause != null) orParts.Add(twinOrClause);
                clauses.Add("(" + string.Join(" OR ", orParts) + ")");
            }
        }

        return string.Join(" AND ", clauses);
    }

    private static string BuildOrderByClause(string sort)
    {
        return (sort ?? "new") switch
        {
            "old" => "ORDER BY li.display_time ASC, li.id DESC",
            "size_desc" => "ORDER BY li.rep_size DESC, li.display_time DESC, li.id DESC",
            "size_asc" => "ORDER BY li.rep_size ASC, li.display_time DESC, li.id DESC",
            _ => "ORDER BY li.display_time DESC, li.id DESC",
        };
    }

    private static void BindParams(IntPtr stmt, List<SqlBindParam> parms)
    {
        for (int i = 0; i < parms.Count; i++)
        {
            var p = parms[i];
            if (p.IsInt) SqliteNative.BindInt64(stmt, i + 1, p.IntVal);
            else SqliteNative.BindText(stmt, i + 1, p.Text);
        }
    }

    private static bool VerifyCandidateRow(
        PreparedQueryContext ctx, int id, string repPath, long repSize, string qqMediaKey, string contentMd5, string senderQq,
        string liSource, string family, string modelRaw, string modelLower, string promptLower, int negStart)
    {
        if (ctx.OnlyIds != null && !ctx.OnlyIds.Contains(id)) return false;
        if (ctx.SubRoot != null && ctx.Subdir == "." && !InSubdir(repPath, ctx.SubRoot, ".")) return false;

        ImageRecord tw = null;
        if (ctx.SameOv != null && ctx.SameOv.Twins.TryGetValue(id, out var twPair))
            tw = twPair.Twin;

        if (ctx.NormSrc == "twin" && tw == null) return false;
        if (ctx.NormSrc == "dup" && (ctx.SameOv == null || !ctx.SameOv.DupIds.Contains(id))) return false;
        if (ctx.NormSrc == "sprompt" && (ctx.SameOv == null || !ctx.SameOv.SamePromptIds.Contains(id))) return false;

        string effSource = tw != null ? tw.source : liSource;
        string effModel = tw != null ? (tw.model ?? "") : (modelRaw ?? "");
        string effModelLower = tw != null ? LowerShared(effModel) : (modelLower ?? "");
        string effFamily = tw != null ? ModelFamilyOf(tw) : (family ?? "");

        if (ctx.NeedSameCSharpVerify)
        {
            if (ctx.NormSrc == "meta")
            {
                if (effSource == "none") return false;
            }
            else if (ctx.NormSrc == "ai")
            {
                if (tw == null && liSource == "none") return false;
            }
            else if (ctx.GenCode != '\0')
            {
                if (tw != null)
                {
                    string gc = tw.source == "novelai" ? NaiGenOf(tw) : null;
                    if (string.IsNullOrEmpty(gc) || gc.IndexOf(ctx.GenCode) < 0) return false;
                }
                else if (liSource != "novelai")
                {
                    return false;
                }
            }
            else if (ctx.NormSrc != "all" && ctx.NormSrc != "none" && ctx.NormSrc != "filtered"
                && ctx.NormSrc != "anim" && ctx.NormSrc != "tomato"
                && ctx.NormSrc != "twin" && ctx.NormSrc != "dup" && ctx.NormSrc != "sprompt")
            {
                if (!string.Equals(liSource, ctx.NormSrc, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(effSource, ctx.NormSrc, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            if (ctx.Model.Length > 0)
            {
                if (ctx.Model == UnknownModelKey)
                {
                    if (effSource == "none" || effModel.Length > 0) return false;
                }
                else if (!string.Equals(effModel, ctx.Model, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            if (ctx.Family.Length > 0)
            {
                if (ctx.Family == UnknownModelKey)
                {
                    if (effSource == "none" || effModel.Length > 0) return false;
                }
                else if (ctx.FamilyPrefix != null)
                {
                    if (!FamilyInGroup(effFamily, ctx.FamilyPrefix)) return false;
                }
                else if (!string.Equals(effFamily, ctx.Family, StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }
        else if (ctx.FamilyPrefix != null && !FamilyInGroup(effFamily, ctx.FamilyPrefix))
        {
            return false;
        }

        if (ctx.FavOnly || ctx.QqTargets.Count > 0)
        {
            var candRec = new ImageRecord
            {
                md5 = qqMediaKey,
                content_md5 = contentMd5,
                size = repSize,
                path = repPath,
                sender_qq = senderQq
            };
            lock (_srcLock)
            {
                if (ctx.FavOnly && !RecordMatchesSenderQqLocked(candRec, ctx.FavSet)) return false;
                if (ctx.QqTargets.Count > 0 && !RecordMatchesSenderQqLocked(candRec, ctx.QqTargets)) return false;
            }
        }
        if (ctx.HasGroupFilter)
        {
            lock (_srcLock)
            {
                if (!ImageSeenInGroupForRecordLocked(qqMediaKey, contentMd5, repSize, repPath, ctx.GroupFilter))
                    return false;
            }
        }
        if (ctx.NeedStarFilter)
        {
            if (!IsStarredKeyMatch(ctx.Stars, qqMediaKey, contentMd5, repPath) && (ctx.KeepIds == null || !ctx.KeepIds.Contains(id))) return false;
        }
        if (ctx.HasTextFilter)
        {
            string effPrLow = promptLower ?? "";
            int effNeg = negStart;
            if (tw != null)
            {
                if (tw.prompt_lower == null)
                {
                    int n;
                    tw.prompt_lower = BuildSearchLower(tw.prompt ?? "", out n);
                    tw.neg_start = n;
                }
                effPrLow = tw.prompt_lower;
                effNeg = tw.neg_start;
            }
            var r = new ImageRecord
            {
                model_lower = effModelLower,
                prompt_lower = effPrLow,
                neg_start = effNeg
            };
            bool hasText = PromptRange(r, ctx.PromptScope, out int from, out int to);
            bool hasModel = ctx.ModelCounts && !string.IsNullOrEmpty(effModelLower);
            if (!hasText && !hasModel) return false;
            foreach (string tag in ctx.ExactInc) if (!MatchesExactTag(r, tag, hasText, from, to, hasModel)) return false;
            foreach (string tag in ctx.ExactExc) if (MatchesExactTag(r, tag, hasText, from, to, hasModel)) return false;
            foreach (string inc in ctx.Includes)
            {
                bool inP = hasText && ContainsIn(r.prompt_lower, inc, from, to);
                bool inM = hasModel && effModelLower.IndexOf(inc, StringComparison.Ordinal) >= 0;
                if (!inP && !inM) return false;
            }
            foreach (string exc in ctx.Excludes)
            {
                bool inP = hasText && ContainsIn(r.prompt_lower, exc, from, to);
                bool inM = hasModel && effModelLower.IndexOf(exc, StringComparison.Ordinal) >= 0;
                if (inP || inM) return false;
            }
        }
        return true;
    }

    private static List<ImageRecord> FetchHydratedPageByIdsLocked(
        IntPtr db, string libKey, IReadOnlyList<int> pageIds,
        Dictionary<int, (string Preview, int PromptLen)> outPreviews)
    {
        var byId = new Dictionary<int, ImageRecord>(pageIds.Count);
        if (pageIds.Count == 0) return new List<ImageRecord>();

        var idMarks = new List<string>(pageIds.Count);
        for (int i = 0; i < pageIds.Count; i++) idMarks.Add("?" + (i + 2));
        string sql = $@"
            SELECT li.id, li.rep_file_id, li.rep_path, li.rep_mtime, li.rep_size, li.display_time, li.rep_chat_time,
                   li.source, li.model, li.family, li.origin_tag, li.sender_qq, li.qq_media_key,
                   li.is_tomato, li.anim_kind, li.accounts_csv,
                   substr(CASE WHEN li.has_tomato_meta = 1 THEN COALESCE(fa.tomato_meta_prompt, '') ELSE COALESCE(fp.prompt, '') END, 1, 241),
                   length(CASE WHEN li.has_tomato_meta = 1 THEN COALESCE(fa.tomato_meta_prompt, '') ELSE COALESCE(fp.prompt, '') END),
                   li.content_md5,
                   li.ph_rule, li.ph_exc_rule, li.ph_ver,
                   li.prm_gen, li.prm_gen_ver, li.has_tomato_meta,
                   li.prompt_key, COALESCE(f.st_dev, 0), COALESCE(f.st_ino, 0)
            FROM library_image li
            LEFT JOIN file f ON f.file_id = li.rep_file_id
            LEFT JOIN file_payload fp ON fp.file_id = li.rep_file_id
            LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
            WHERE li.library_key = ?1 AND li.id IN ({string.Join(",", idMarks)});";
        using (var stmt = new SqliteStmtScope(db, sql))
        {
            SqliteNative.BindText(stmt.Stmt, 1, libKey);
            for (int i = 0; i < pageIds.Count; i++) SqliteNative.BindInt(stmt.Stmt, i + 2, pageIds[i]);
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                var rec = HydrateRecordFromLibRow(stmt.Stmt, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27);
                if (outPreviews != null)
                {
                    string pv = SqliteNative.ColText(stmt.Stmt, 16);
                    int plen = SqliteNative.ColumnInt(stmt.Stmt, 17);
                    outPreviews[rec.id] = (PromptPreview(pv), plen);
                }
                byId[rec.id] = rec;
            }
        }
        var result = new List<ImageRecord>(pageIds.Count);
        foreach (int id in pageIds) if (byId.TryGetValue(id, out var r)) result.Add(r);
        return result;
    }

    private static List<ImageRecord> FilterTransientRecords(FilterSpec spec)
    {
        List<ImageRecord> trans;
        lock (_stateLock) { trans = new List<ImageRecord>(_macTransientRecords); }
        if (trans.Count == 0) return trans;
        if (!string.IsNullOrEmpty(spec.group) || spec.fav_only || !string.IsNullOrEmpty(spec.qq))
        {
            var md5s = new List<string>();
            foreach (var r in trans)
            {
                string m = !string.IsNullOrEmpty(r.md5) ? r.md5 : r.content_md5;
                if (!string.IsNullOrEmpty(m) && m.Length == 32) md5s.Add(m);
            }
            if (md5s.Count > 0)
            {
                var fetched = SqliteQuerySourcesForMd5sMac(md5s, out int archGen, out bool srcFailed);
                lock (_srcLock) { MergeFetchedSourcesIntoMemLocked(fetched, md5s, archGen, false, srcFailed); }
            }
        }
        return FilterRecordsFromSnapshot(trans, spec);
    }

    private sealed class MacIdStackMeta
    {
        public string Key = "";
        public List<int> MemberIds = new();
        public bool Open;
        public int Index;
        public int StarredCount;
    }

    private static Dictionary<string, object> QueryRecordsMac(FilterSpec spec, int page, int pageSize, string jumpDate, int jumpId)
    {
        pageSize = ClampPageSize(pageSize);
        if (spec.similar_to > 0)
            return QuerySimilarRecordsMac(spec, page, pageSize);
        if (spec.same_prompt_to > 0 || spec.same_image_to > 0)
            return QuerySpecialRecordsMac(spec, page, pageSize);
        if (string.Equals((spec.source ?? "").Trim(), "trash", StringComparison.OrdinalIgnoreCase))
            return QueryTrashRecordsMac(spec, page, pageSize);
        if (spec.starred_only && !IsCurrentStarScope(spec.star_scope))
            return QueryCrossLibStarredRecordsMac(spec, page, pageSize, jumpDate, jumpId);

        int sameVersion = _sameVersion;
        var ctx = PrepareQueryContextMac(spec);
        var transMatches = FilterTransientRecords(spec);
        var previews = new Dictionary<int, (string Preview, int PromptLen)>();

        if (string.IsNullOrEmpty(ctx.LibraryKey))
            return new Dictionary<string, object>
            {
                { "total", 0 }, { "files", 0 }, { "page", 1 }, { "pages", 1 },
                { "page_size", pageSize }, { "run_id", RunId }, { "same_version", sameVersion },
                { "items", new List<Dictionary<string, object>>() }
            };

        var parms = new List<SqlBindParam>();
        string whereSql = BuildWhereClause(ctx, parms, out bool impossible);
        string orderSql = BuildOrderByClause(ctx.Sort);

        bool wantStack = spec.stack && ctx.SameOv != null && ctx.SameOv.DupIds.Count > 0;
        int total = 0;
        int files = 0;
        int jumpedIndex = -1;
        List<ImageRecord> pageRecords = new();
        Dictionary<int, MacIdStackMeta> pageStackMeta = null;
        int startGen = Volatile.Read(ref _macProjCacheGen);
        var starSnap = GetStarKeysSnapshot();

        if (!impossible)
        {
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                EnsureLibraryPhEvaluatedLocked(db, ctx.LibraryKey);
                bool canFastPage = !ctx.NeedCSharpVerify && !wantStack && string.IsNullOrEmpty(jumpDate) && jumpId <= 0 && transMatches.Count == 0;

                if (canFastPage)
                {
                    using (var cntStmt = new SqliteStmtScope(db, $"SELECT COUNT(*) FROM library_image li WHERE {whereSql};"))
                    {
                        BindParams(cntStmt.Stmt, parms);
                        if (SqliteNative.Step(cntStmt.Stmt) == SqliteNative.Row)
                            total = SqliteNative.ColumnInt(cntStmt.Stmt, 0);
                    }
                    files = total;
                    int pagesFast = Math.Max(1, (total + pageSize - 1) / pageSize);
                    page = Math.Max(1, Math.Min(page, pagesFast));
                    int startFast = Math.Max(0, (page - 1) * pageSize);

                    string pageSql = $@"
                        SELECT li.id, li.rep_file_id, li.rep_path, li.rep_mtime, li.rep_size, li.display_time, li.rep_chat_time,
                               li.source, li.model, li.family, li.origin_tag, li.sender_qq, li.qq_media_key,
                               li.is_tomato, li.anim_kind, li.accounts_csv,
                               substr(CASE WHEN li.has_tomato_meta = 1 THEN COALESCE(fa.tomato_meta_prompt, '') ELSE COALESCE(fp.prompt, '') END, 1, 241),
                               length(CASE WHEN li.has_tomato_meta = 1 THEN COALESCE(fa.tomato_meta_prompt, '') ELSE COALESCE(fp.prompt, '') END),
                               li.content_md5,
                               li.ph_rule, li.ph_exc_rule, li.ph_ver,
                               li.prm_gen, li.prm_gen_ver, li.has_tomato_meta,
                               li.prompt_key, COALESCE(f.st_dev, 0), COALESCE(f.st_ino, 0)
                        FROM library_image li
                        LEFT JOIN file f ON f.file_id = li.rep_file_id
                        LEFT JOIN file_payload fp ON fp.file_id = li.rep_file_id
                        LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
                        WHERE {whereSql}
                        {orderSql}
                        LIMIT {pageSize} OFFSET {startFast};";
                    using (var stmt = new SqliteStmtScope(db, pageSql))
                    {
                        BindParams(stmt.Stmt, parms);
                        while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                        {
                            var rec = HydrateRecordFromLibRow(stmt.Stmt, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27);
                            string pv = SqliteNative.ColText(stmt.Stmt, 16);
                            int plen = SqliteNative.ColumnInt(stmt.Stmt, 17);
                            previews[rec.id] = (PromptPreview(pv), plen);
                            pageRecords.Add(rec);
                        }
                    }
                }
                else
                {
                    var starTimes = ctx.NeedStarSort ? GetStarTimesSnapshot(true) : null;
                    var matchedIds = CollectVerifiedCandidatesLocked(db, ctx, whereSql, orderSql, parms, starTimes);

                    // Merge transient records if any
                    if (transMatches.Count > 0)
                    {
                        foreach (var tr in transMatches)
                        {
                            long stVal = long.MinValue;
                            if (starTimes != null && TryGetRecordStarTime(tr, starTimes, out long foundSt)) stVal = foundSt;
                            matchedIds.Add((tr.id, DisplayTimeOf(tr), tr.size, stVal));
                        }
                        if (ctx.Sort == "old") matchedIds.Sort((a, b) => { int c = a.DisplayTime.CompareTo(b.DisplayTime); return c != 0 ? c : b.Id.CompareTo(a.Id); });
                        else if (ctx.Sort == "size_desc") matchedIds.Sort((a, b) => { int c = b.Size.CompareTo(a.Size); if (c != 0) return c; c = b.DisplayTime.CompareTo(a.DisplayTime); return c != 0 ? c : b.Id.CompareTo(a.Id); });
                        else if (ctx.Sort == "size_asc") matchedIds.Sort((a, b) => { int c = a.Size.CompareTo(b.Size); if (c != 0) return c; c = b.DisplayTime.CompareTo(a.DisplayTime); return c != 0 ? c : b.Id.CompareTo(a.Id); });
                        else if (!ctx.NeedStarSort) matchedIds.Sort((a, b) => { int c = b.DisplayTime.CompareTo(a.DisplayTime); return c != 0 ? c : b.Id.CompareTo(a.Id); });
                    }

                    if (ctx.NeedStarSort && matchedIds.Count > 0)
                    {
                        if (ctx.Sort == "star_new")
                        {
                            matchedIds.Sort((a, b) =>
                            {
                                int c = b.StarTime.CompareTo(a.StarTime);
                                if (c != 0) return c;
                                c = b.DisplayTime.CompareTo(a.DisplayTime);
                                return c != 0 ? c : b.Id.CompareTo(a.Id);
                            });
                        }
                        else
                        {
                            matchedIds.Sort((a, b) =>
                            {
                                long ta = a.StarTime, tb = b.StarTime;
                                int ua = ta == long.MinValue ? 1 : 0, ub = tb == long.MinValue ? 1 : 0;
                                int c = ua.CompareTo(ub);
                                if (c != 0) return c;
                                c = ta.CompareTo(tb);
                                if (c != 0) return c;
                                c = b.DisplayTime.CompareTo(a.DisplayTime);
                                return c != 0 ? c : b.Id.CompareTo(a.Id);
                            });
                        }
                    }

                    files = matchedIds.Count;
                    Dictionary<int, int> stackHiddenId = null;
                    Dictionary<int, MacIdStackMeta> allStackMeta = null;
                    if (wantStack && matchedIds.Count > 1)
                    {
                        var openSet = spec.open_stacks != null && spec.open_stacks.Count > 0
                            ? new HashSet<string>(spec.open_stacks, StringComparer.Ordinal) : null;
                        var groupMembers = new Dictionary<SameGroup, List<(int Id, long DisplayTime, long Size, long StarTime)>>();
                        var idGroup = new SameGroup[matchedIds.Count];
                        for (int i = 0; i < matchedIds.Count; i++)
                        {
                            if (ctx.SameOv.GroupsById.TryGetValue(matchedIds[i].Id, out var g))
                            {
                                idGroup[i] = g;
                                if (!groupMembers.TryGetValue(g, out var gl)) { gl = new List<(int, long, long, long)>(); groupMembers[g] = gl; }
                                gl.Add(matchedIds[i]);
                            }
                        }
                        foreach (var gl in groupMembers.Values)
                        {
                            if (gl.Count > 1)
                                gl.Sort((a, b) =>
                                {
                                    int c = b.DisplayTime.CompareTo(a.DisplayTime);
                                    if (c != 0) return c;
                                    c = b.Size.CompareTo(a.Size);
                                    return c != 0 ? c : a.Id.CompareTo(b.Id);
                                });
                        }
                        var stacked = new List<(int Id, long DisplayTime, long Size, long StarTime)>(matchedIds.Count);
                        for (int i = 0; i < matchedIds.Count; i++)
                        {
                            var g = idGroup[i];
                            if (g == null) { stacked.Add(matchedIds[i]); continue; }
                            var members = groupMembers[g];
                            if (members.Count < 2) { stacked.Add(matchedIds[i]); continue; }
                            string key = g.Key;
                            bool open = openSet != null && openSet.Contains(key);
                            if (matchedIds[i].Id != members[0].Id)
                            {
                                if (!open)
                                {
                                    stackHiddenId ??= new Dictionary<int, int>();
                                    stackHiddenId[matchedIds[i].Id] = members[0].Id;
                                }
                                continue;
                            }
                            var mIds = new List<int>(members.Count);
                            for (int k = 0; k < members.Count; k++) mIds.Add(members[k].Id);
                            allStackMeta ??= new Dictionary<int, MacIdStackMeta>();
                            if (open)
                            {
                                for (int k = 0; k < members.Count; k++)
                                {
                                    stacked.Add(members[k]);
                                    allStackMeta[members[k].Id] = new MacIdStackMeta { Key = key, MemberIds = mIds, Open = true, Index = k };
                                }
                            }
                            else
                            {
                                stacked.Add(members[0]);
                                allStackMeta[members[0].Id] = new MacIdStackMeta { Key = key, MemberIds = mIds, Open = false, Index = 0 };
                            }
                        }
                        matchedIds = stacked;
                    }

                    total = matchedIds.Count;
                    if (!string.IsNullOrEmpty(jumpDate) && (ctx.Sort == "new" || ctx.Sort == "old" || string.IsNullOrEmpty(ctx.Sort)) && total > 0)
                    {
                        bool newFirst = ctx.Sort != "old";
                        long dayStart = LocalDateToUtcTicks(jumpDate, false), dayEnd = LocalDateToUtcTicks(jumpDate, true);
                        if (dayStart >= 0)
                        {
                            for (int i = 0; i < total; i++)
                            {
                                long dt = matchedIds[i].DisplayTime;
                                if (newFirst ? dt < dayEnd : dt >= dayStart) { jumpedIndex = i; break; }
                            }
                            if (jumpedIndex < 0) jumpedIndex = total - 1;
                        }
                    }
                    if (jumpId > 0 && stackHiddenId != null && stackHiddenId.TryGetValue(jumpId, out int jumpTopId))
                        jumpId = jumpTopId;
                    if (jumpId > 0)
                    {
                        for (int i = 0; i < total; i++)
                            if (matchedIds[i].Id == jumpId) { jumpedIndex = i; break; }
                    }
                    if (jumpedIndex >= 0) page = jumpedIndex / pageSize + 1;

                    int pages = Math.Max(1, (total + pageSize - 1) / pageSize);
                    page = Math.Max(1, Math.Min(page, pages));
                    int start = Math.Max(0, (page - 1) * pageSize);
                    int end = Math.Min(total, start + pageSize);
                    var sliceIds = new List<int>(end - start);
                    for (int i = start; i < end; i++) sliceIds.Add(matchedIds[i].Id);

                    if (allStackMeta != null && sliceIds.Count > 0)
                    {
                        pageStackMeta = new Dictionary<int, MacIdStackMeta>();
                        var memberStarCheckIds = new HashSet<int>();
                        foreach (int sid in sliceIds)
                        {
                            if (allStackMeta.TryGetValue(sid, out var sm))
                            {
                                pageStackMeta[sid] = sm;
                                if (starSnap.Count > 0)
                                    foreach (int mid in sm.MemberIds) memberStarCheckIds.Add(mid);
                            }
                        }
                        if (memberStarCheckIds.Count > 0)
                        {
                            var starredMemberIds = new HashSet<int>();
                            var chkList = memberStarCheckIds.ToList();
                            const int chunk = 400;
                            for (int off = 0; off < chkList.Count; off += chunk)
                            {
                                var part = chkList.GetRange(off, Math.Min(chunk, chkList.Count - off));
                                var marks = new List<string>(part.Count);
                                for (int i = 0; i < part.Count; i++) marks.Add("?" + (i + 2));
                                using var stStmt = new SqliteStmtScope(db,
                                    $"SELECT id, qq_media_key, content_md5, rep_path FROM library_image WHERE library_key = ?1 AND id IN ({string.Join(",", marks)});");
                                SqliteNative.BindText(stStmt.Stmt, 1, ctx.LibraryKey);
                                for (int i = 0; i < part.Count; i++) SqliteNative.BindInt(stStmt.Stmt, i + 2, part[i]);
                                while (SqliteNative.Step(stStmt.Stmt) == SqliteNative.Row)
                                {
                                    int cid = SqliteNative.ColumnInt(stStmt.Stmt, 0);
                                    if (IsStarredKeyMatch(starSnap, SqliteNative.ColText(stStmt.Stmt, 1), SqliteNative.ColText(stStmt.Stmt, 2), SqliteNative.ColText(stStmt.Stmt, 3)))
                                        starredMemberIds.Add(cid);
                                }
                            }
                            foreach (var sm in pageStackMeta.Values)
                            {
                                int sc = 0;
                                foreach (int mid in sm.MemberIds) if (starredMemberIds.Contains(mid)) sc++;
                                sm.StarredCount = sc;
                            }
                        }
                    }

                    var dbRecs = FetchHydratedPageByIdsLocked(db, ctx.LibraryKey, sliceIds, previews);
                    var dbById = dbRecs.ToDictionary(r => r.id);
                    var transById = transMatches.ToDictionary(r => r.id);
                    foreach (int id in sliceIds)
                    {
                        if (dbById.TryGetValue(id, out var dr)) pageRecords.Add(dr);
                        else if (transById.TryGetValue(id, out var tr))
                        {
                            previews[tr.id] = (PromptPreview(tr.prompt), (tr.prompt ?? "").Length);
                            pageRecords.Add(tr);
                        }
                    }
                }
            }
        }
        else if (transMatches.Count > 0)
        {
            files = transMatches.Count;
            total = transMatches.Count;
            int pagesT = Math.Max(1, (total + pageSize - 1) / pageSize);
            page = Math.Max(1, Math.Min(page, pagesT));
            int startT = Math.Max(0, (page - 1) * pageSize);
            int endT = Math.Min(total, startT + pageSize);
            pageRecords = transMatches.GetRange(startT, endT - startT);
            foreach (var tr in pageRecords) previews[tr.id] = (PromptPreview(tr.prompt), (tr.prompt ?? "").Length);
        }

        int finalPages = Math.Max(1, (total + pageSize - 1) / pageSize);
        page = Math.Max(1, Math.Min(page, finalPages));
#if KOKOMI_HOST_TESTING
        if (pageRecords.Count > 0
            && int.TryParse(Environment.GetEnvironmentVariable("KOKOMI_TEST_QUERY_LRU_ONCE_MS"), out int qDelayMs) && qDelayMs > 0
            && Interlocked.Exchange(ref _testQueryLruDelayUsed, 1) == 0)
            Thread.Sleep(qDelayMs);
#endif

        var starTimesSnap = ctx.NeedStarSort ? GetStarTimesSnapshot(true) : null;
        var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Dictionary<string, string> acctLabels;
        lock (_stateLock)
        {
            acctLabels = new Dictionary<string, string>(_currentAccounts.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var a in _currentAccounts) if (!string.IsNullOrEmpty(a.Id) && !acctLabels.ContainsKey(a.Id)) acctLabels[a.Id] = a.Label;
        }

        var pageMd5s = new List<string>(pageRecords.Count);
        foreach (var r in pageRecords)
        {
            if (!string.IsNullOrEmpty(r.md5) && r.md5.Length == 32) pageMd5s.Add(r.md5);
            else if (!string.IsNullOrEmpty(r.content_md5) && r.content_md5.Length == 32) pageMd5s.Add(r.content_md5);
        }

        var fetchedSources = SqliteQuerySourcesForMd5sMac(pageMd5s, out int archGen, out bool srcFailed);
        Dictionary<ImageRecord, bool> preTomatoMap = null;
        PrewarmSamePromptPayloadsMac(pageRecords);
        var preSameMap = new Dictionary<ImageRecord, (SameGroup Group, ImageRecord Twin, string TwinLib, int SamePromptN, string Gen)>(pageRecords.Count);
        foreach (var r in pageRecords)
        {
            if (r == null) continue;
            if (r._fileId <= 0)
            {
                preTomatoMap ??= new Dictionary<ImageRecord, bool>();
                if (!preTomatoMap.ContainsKey(r)) preTomatoMap[r] = IsTomatoRecord(r);
            }
            var g = SameOf(r);
            var tw = TwinOf(r);
            if (tw != null) EnsureRecordPayloadLoadedMac(tw);
            var mt = tw ?? r;
            int sp = SamePromptCount(r);
            string gen = mt.source == "novelai" ? NaiGenOf(mt) : null;
            string twLib = tw != null ? TwinLibOf(g, tw) : "";
            preSameMap[r] = (g, tw, twLib, sp, gen);
        }
        var items = new List<Dictionary<string, object>>(pageRecords.Count);
        bool canCacheLru = Volatile.Read(ref _macProjCacheGen) == startGen;
        lock (_srcLock)
        {
            MergeFetchedSourcesIntoMemLocked(fetchedSources, pageMd5s, archGen, false, srcFailed);
            foreach (var r in pageRecords)
            {
                HydrateSourceDisplayFieldsLocked(r);
                if (canCacheLru && Volatile.Read(ref _macProjCacheGen) == startGen)
                    _macRecordLru.Set(((long)startGen << 32) | (uint)r.id, r);
                bool? preTom = (preTomatoMap != null && preTomatoMap.TryGetValue(r, out bool tk)) ? tk : (bool?)null;
                var item = ItemJsonWithPreviewLocked(r, starSnap, acctLabels,
                    previews.TryGetValue(r.id, out var pv) ? pv.Preview : PromptPreview(r.prompt),
                    previews.TryGetValue(r.id, out pv) ? pv.PromptLen : (r.prompt ?? "").Length,
                    preTom,
                    preSameMap.TryGetValue(r, out var ps) ? ps : default);
                if (pageStackMeta != null && pageStackMeta.TryGetValue(r.id, out var sm))
                {
                    item["stack"] = new Dictionary<string, object>
                    {
                        { "key", sm.Key }, { "n", sm.MemberIds.Count }, { "ids", sm.MemberIds },
                        { "open", sm.Open }, { "index", sm.Index }, { "starred", sm.StarredCount }
                    };
                    if (!sm.Open && sm.StarredCount > 0) item["starred"] = true;
                }
                if (starTimesSnap != null && TryGetRecordStarTime(r, starTimesSnap, out long stMs) && stMs > 0)
                    item["starred_at"] = epoch.AddMilliseconds(stMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                items.Add(item);
            }
        }

        QueueTomatoChecks(pageRecords);
        var res = new Dictionary<string, object>
        {
            { "total", total }, { "files", files }, { "page", page }, { "pages", finalPages },
            { "page_size", pageSize }, { "run_id", RunId }, { "same_version", sameVersion }, { "items", items }
        };
        if (jumpedIndex >= 0 && pageRecords.Count > 0)
        {
            int relIdx = jumpedIndex - Math.Max(0, (page - 1) * pageSize);
            if (relIdx >= 0 && relIdx < pageRecords.Count) res["jump_id"] = pageRecords[relIdx].id;
        }
        return res;
    }

    private static Dictionary<string, object> ItemJsonWithPreviewLocked(
        ImageRecord r, HashSet<string> starSnap, Dictionary<string, string> acctLabels,
        string promptPreview, int promptLen, bool? preTomato = null,
        (SameGroup Group, ImageRecord Twin, string TwinLib, int SamePromptN, string Gen)? preSame = null)
    {
        long displayTicks = DisplayTimeOf(r);
        long safeDisplayTicks = ClampUtcTicks(displayTicks);
        var accts = RecordAccountIds(r);
        var labels = new List<string>(accts.Count);
        foreach (string aid in accts)
        {
            if (acctLabels != null && acctLabels.TryGetValue(aid, out string lbl) && !string.IsNullOrEmpty(lbl)) labels.Add(lbl);
            else labels.Add(aid);
        }
        string primaryLabel = labels.Count > 0 ? labels[0] : "";
        var d = new Dictionary<string, object>
        {
            { "id", r.id }, { "name", r.name }, { "path", r.path },
            { "source", r.source }, { "model", r.model }, { "family", ModelFamilyOf(r) }, { "sender_qq", r.sender_qq },
            { "sender_name", r.sender_name ?? "" }, { "source_kind", r.source_kind ?? "" },
            { "group_name", r.group_id != -1 ? GroupNameLocked(r.group_id) : "" },
            { "account", r.account ?? "" }, { "account_label", primaryLabel },
            { "accounts", accts }, { "account_labels", labels },
            { "origin_tag", r.origin_tag }, { "prompt", promptPreview ?? "" }, { "prompt_len", promptLen },
            { "mtime", r.mtime.ToString() }, { "file_mtime", r.mtime.ToString() }, { "display_time", displayTicks.ToString() }, { "size", r.size },
            { "date", new DateTime(safeDisplayTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm") },
            { "time_source", TimeSourceOf(r) },
            { "starred", IsRecordStarred(r, starSnap) }
        };
        if (preTomato ?? IsTomatoRecord(r)) d["tomato"] = true;
        if (IsAnimRecord(r)) d["anim"] = r.anim == 'w' ? "webp" : "gif";
        string gc = preSame.HasValue ? preSame.Value.Gen : (r.source == "novelai" ? NaiGenOf(r) : null);
        if (!string.IsNullOrEmpty(gc)) d["gen"] = gc;
        var tr = TrashInfoOf(r.id);
        if (tr != null) d["trash"] = tr;
        bool isLocalSqlite = r._fileId > 0 && ForeignLibName(r.id) == null && r.origin_tag != "drop";
        string ph = isLocalSqlite ? (string.IsNullOrEmpty(r.phRule) ? null : r.phRule) : PhRuleOf(r);
        if (ph != null) d["ph"] = ph;
        else if (!string.IsNullOrEmpty(r.phExcRule)) d["ph_exc"] = r.phExcRule;
        if (preSame.HasValue)
        {
            var g = preSame.Value.Group;
            if (g != null)
            {
                d["same_n"] = g.Members.Length;
                d["same_gid"] = g.Key;
            }
            if (preSame.Value.SamePromptN > 0) d["same_prompt_n"] = preSame.Value.SamePromptN;
            var tw = preSame.Value.Twin;
            if (tw != null)
            {
                d["twin"] = new Dictionary<string, object>
                {
                    { "source", tw.source }, { "model", tw.model }, { "family", ModelFamilyOf(tw) },
                    { "name", tw.name }, { "path", tw.path }, { "size", tw.size },
                    { "lib", preSame.Value.TwinLib ?? "" }, { "prompt", PromptPreview(tw.prompt) }
                };
            }
        }
        return d;
    }

    private static Dictionary<string, object> QuerySimilarRecordsMac(FilterSpec spec, int page, int pageSize)
    {
        int sameVersion = _sameVersion;
        var simTarget = GetRecordById(spec.similar_to);
        var found = FindSimilarHits(simTarget, spec.similar_threshold, spec.similar_rot, spec.similar_flip,
            spec.similar_scope != "current", out int simHashed, out int simAll, out int simRemoved);
        var matched = new List<ImageRecord>(found.Count);
        var simDist = new Dictionary<int, int>(found.Count);
        int simTargetId = -1;
        bool phOn = _config.ph_filter;
        foreach (var h in found)
        {
            if (simDist.ContainsKey(h.Rec.id)) continue;
            if (phOn && !h.IsTarget && PhRuleOf(h.Rec) != null) continue;
            matched.Add(h.Rec);
            simDist[h.Rec.id] = h.Dp;
            if (h.IsTarget) simTargetId = h.Rec.id;
        }
        int total = matched.Count;
        int pages = Math.Max(1, (total + pageSize - 1) / pageSize);
        page = Math.Max(1, Math.Min(page, pages));
        int start = Math.Max(0, (page - 1) * pageSize);
        int end = Math.Min(total, start + pageSize);
        var slice = matched.GetRange(start, end - start);

        var starSnap = GetStarKeysSnapshot();
        Dictionary<string, string> acctLabels;
        lock (_stateLock)
        {
            acctLabels = new Dictionary<string, string>(_currentAccounts.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var a in _currentAccounts) if (!string.IsNullOrEmpty(a.Id) && !acctLabels.ContainsKey(a.Id)) acctLabels[a.Id] = a.Label;
        }
        var md5s = new List<string>(slice.Count);
        foreach (var r in slice)
        {
            if (!string.IsNullOrEmpty(r.md5) && r.md5.Length == 32) md5s.Add(r.md5);
            else if (!string.IsNullOrEmpty(r.content_md5) && r.content_md5.Length == 32) md5s.Add(r.content_md5);
        }
        var fetchedSources = SqliteQuerySourcesForMd5sMac(md5s, out int archGen, out bool srcFailed);
        var preTomatoMap = new Dictionary<ImageRecord, bool>(slice.Count);
        var preSameMap = new Dictionary<ImageRecord, (SameGroup Group, ImageRecord Twin, string TwinLib, int SamePromptN, string Gen)>(slice.Count);
        var localPhIds = new List<int>();
        foreach (var r in slice)
        {
            if (r == null) continue;
            if (!preTomatoMap.ContainsKey(r))
            {
                bool isLocalCached = r._fileId > 0 && ForeignLibName(r.id) == null;
                preTomatoMap[r] = isLocalCached ? r._isTomato : (SqliteGetTomatoStateMac(r) == 1);
            }
            if (r._fileId > 0 && ForeignLibName(r.id) == null && r.origin_tag != "drop" && r.source != "none")
                localPhIds.Add(r.id);
            EnsureRecordPayloadLoadedMac(r);
            var g = SameOf(r);
            var tw = TwinOf(r);
            if (tw != null) EnsureRecordPayloadLoadedMac(tw);
            var mt = tw ?? r;
            int sp = SamePromptCount(r);
            string gen = mt.source == "novelai" ? NaiGenOf(mt) : null;
            string twLib = tw != null ? TwinLibOf(g, tw) : "";
            preSameMap[r] = (g, tw, twLib, sp, gen);
        }
        if (localPhIds.Count > 0)
        {
            string curLibKey = GetCurrentLibraryKeyMac();
            if (!string.IsNullOrEmpty(curLibKey))
            {
                var byId = slice.Where(x => x != null && x._fileId > 0 && ForeignLibName(x.id) == null && x.origin_tag != "drop")
                    .GroupBy(x => x.id).ToDictionary(g => g.Key, g => g.First());
                lock (_cacheFileLock)
                {
                    IntPtr db = EnsureCacheDbOpenedLocked();
                    EnsureLibraryPhEvaluatedLocked(db, curLibKey);
                    var idMarks = new List<string>(localPhIds.Count);
                    for (int i = 0; i < localPhIds.Count; i++) idMarks.Add("?" + (i + 2));
                    using var phStmt = new SqliteStmtScope(db,
                        $"SELECT id, ph_rule, ph_exc_rule, ph_ver FROM library_image WHERE library_key = ?1 AND id IN ({string.Join(",", idMarks)});");
                    SqliteNative.BindText(phStmt.Stmt, 1, curLibKey);
                    for (int i = 0; i < localPhIds.Count; i++) SqliteNative.BindInt(phStmt.Stmt, i + 2, localPhIds[i]);
                    while (SqliteNative.Step(phStmt.Stmt) == SqliteNative.Row)
                    {
                        int rid = SqliteNative.ColumnInt(phStmt.Stmt, 0);
                        if (byId.TryGetValue(rid, out var lr))
                        {
                            string pr = SqliteNative.ColText(phStmt.Stmt, 1);
                            string px = SqliteNative.ColText(phStmt.Stmt, 2);
                            lr.phRule = pr.Length > 0 ? pr : null;
                            lr.phExcRule = px.Length > 0 ? px : null;
                            lr.phVer = SqliteNative.ColumnInt(phStmt.Stmt, 3);
                        }
                    }
                }
            }
        }
        var items = new List<Dictionary<string, object>>(slice.Count);
        lock (_srcLock)
        {
            MergeFetchedSourcesIntoMemLocked(fetchedSources, md5s, archGen, false, srcFailed);
            foreach (var r in slice)
            {
                if (r.origin_tag != "drop" && ForeignLibName(r.id) == null)
                    HydrateSourceDisplayFieldsLocked(r);
                bool preTom = preTomatoMap.TryGetValue(r, out bool isTom) && isTom;
                var item = ItemJsonWithPreviewLocked(r, starSnap, acctLabels, PromptPreview(r.prompt), (r.prompt ?? "").Length, preTom,
                    preSameMap.TryGetValue(r, out var ps) ? ps : default);
                if (simDist.TryGetValue(r.id, out int sd))
                {
                    item["sim"] = (int)Math.Round((64 - sd) * 100.0 / 64);
                    if (r.id == simTargetId) item["is_target"] = true;
                    string lib = ForeignLibName(r.id);
                    if (lib != null) item["lib"] = lib;
                }
                items.Add(item);
            }
        }
        QueueTomatoChecks(slice);
        return new Dictionary<string, object>
        {
            { "total", total }, { "files", total }, { "page", page }, { "pages", pages }, { "page_size", pageSize },
            { "run_id", RunId }, { "same_version", sameVersion }, { "items", items },
            { "similar", new Dictionary<string, object>
                {
                    { "target_id", spec.similar_to }, { "target_name", simTarget != null ? simTarget.name : "" }, { "scope", spec.similar_scope },
                    { "ok", simTarget != null && simTarget.simHashed }, { "threshold", spec.similar_threshold }, { "rot", spec.similar_rot }, { "flip", spec.similar_flip }, { "removed", simRemoved },
                    { "done", simHashed }, { "total", simAll }, { "running", _simRunning }, { "enabled", _config.sim_index }
                }
            }
        };
    }

    private static List<(int Id, long DisplayTime, long Size, long StarTime)> CollectVerifiedCandidatesLocked(
        IntPtr db, PreparedQueryContext ctx, string whereSql, string orderSql, List<SqlBindParam> parms,
        Dictionary<string, long> starTimes)
    {
        if (ctx.FavOnly || ctx.QqTargets.Count > 0)
            SqliteEnsureSourcesSyncedLocked(db, out _);

        var matchedIds = new List<(int Id, long DisplayTime, long Size, long StarTime)>();
        string joinSql = ctx.NeedPayloadJoin
            ? "LEFT JOIN file_payload fp ON fp.file_id = li.rep_file_id LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size"
            : "";
        string selectCols = ctx.NeedCSharpVerify
            ? "li.id, li.display_time, li.rep_size, li.rep_path, li.qq_media_key, li.content_md5, li.sender_qq, li.source, li.family, li.model"
              + (ctx.NeedPayloadJoin ? ", COALESCE(fp.prompt_lower, ''), COALESCE(fp.neg_start, -1), li.has_tomato_meta, COALESCE(fa.tomato_meta_prompt, '')" : "")
            : "li.id, li.display_time, li.rep_size";

        bool needCandPrefetch = ctx.NeedCSharpVerify && (ctx.FavOnly || ctx.QqTargets.Count > 0) &&
            !((ctx.FavOnly && ctx.FavSet.Count > 500) || ctx.QqTargets.Count > 500);

        if (needCandPrefetch)
        {
            var cands = new List<(int Id, long Dt, long Sz, string Path, string Qmk, string Cmd5, string Sqq, string Src, string Fam, string MdlRaw, string MdlLow, string PrLow, int NegStart)>();
            var candMd5s = new List<string>();
            using (var stmt = new SqliteStmtScope(db, $"SELECT {selectCols} FROM library_image li {joinSql} WHERE {whereSql} {orderSql};"))
            {
                BindParams(stmt.Stmt, parms);
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                {
                    int id = SqliteNative.ColumnInt(stmt.Stmt, 0);
                    long dt = SqliteNative.ColumnInt64(stmt.Stmt, 1);
                    long sz = SqliteNative.ColumnInt64(stmt.Stmt, 2);
                    string rPath = SqliteNative.ColText(stmt.Stmt, 3);
                    string qqmk = SqliteNative.ColText(stmt.Stmt, 4);
                    string cmd5 = SqliteNative.ColText(stmt.Stmt, 5);
                    string sqq = SqliteNative.ColText(stmt.Stmt, 6);
                    string liSrc = SqliteNative.ColText(stmt.Stmt, 7);
                    string fam = SqliteNative.ColText(stmt.Stmt, 8);
                    string mdl = SqliteNative.ColText(stmt.Stmt, 9);
                    string prLow = "";
                    int negStart = -1;
                    if (ctx.NeedPayloadJoin)
                    {
                        if (SqliteNative.ColumnInt(stmt.Stmt, 12) != 0)
                        {
                            string tmPr = SqliteNative.ColText(stmt.Stmt, 13);
                            prLow = tmPr.Length > 0 ? BuildSearchLower(tmPr, out negStart) : "";
                        }
                        else
                        {
                            prLow = SqliteNative.ColText(stmt.Stmt, 10);
                            negStart = SqliteNative.ColumnInt(stmt.Stmt, 11);
                        }
                    }
                    if (qqmk.Length == 32) candMd5s.Add(qqmk);
                    else if (cmd5.Length == 32) candMd5s.Add(cmd5);
                    cands.Add((id, dt, sz, rPath, qqmk, cmd5, sqq, liSrc, fam, mdl, LowerShared(mdl), prLow, negStart));
                }
            }
            if (candMd5s.Count > 0)
            {
                var fetchedCands = SqliteQuerySourcesForMd5sLocked(db, candMd5s, out int cArchGen, out bool cSrcFailed);
                lock (_srcLock) { MergeFetchedSourcesIntoMemLocked(fetchedCands, candMd5s, cArchGen, false, cSrcFailed); }
            }
            foreach (var c in cands)
            {
                if (!VerifyCandidateRow(ctx, c.Id, c.Path, c.Sz, c.Qmk, c.Cmd5, c.Sqq, c.Src, c.Fam, c.MdlRaw, c.MdlLow, c.PrLow, c.NegStart))
                    continue;
                long stVal = long.MinValue;
                if (starTimes != null && TryGetStarTimeMatch(starTimes, c.Qmk, c.Cmd5, c.Path, out long foundSt)) stVal = foundSt;
                matchedIds.Add((c.Id, c.Dt, c.Sz, stVal));
            }
        }
        else
        {
            using (var stmt = new SqliteStmtScope(db, $"SELECT {selectCols} FROM library_image li {joinSql} WHERE {whereSql} {orderSql};"))
            {
                BindParams(stmt.Stmt, parms);
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                {
                    int id = SqliteNative.ColumnInt(stmt.Stmt, 0);
                    long dt = SqliteNative.ColumnInt64(stmt.Stmt, 1);
                    long sz = SqliteNative.ColumnInt64(stmt.Stmt, 2);
                    if (ctx.NeedCSharpVerify)
                    {
                        string rPath = SqliteNative.ColText(stmt.Stmt, 3);
                        string qqmk = SqliteNative.ColText(stmt.Stmt, 4);
                        string cmd5 = SqliteNative.ColText(stmt.Stmt, 5);
                        string sqq = SqliteNative.ColText(stmt.Stmt, 6);
                        string liSrc = SqliteNative.ColText(stmt.Stmt, 7);
                        string fam = SqliteNative.ColText(stmt.Stmt, 8);
                        string mdl = SqliteNative.ColText(stmt.Stmt, 9);
                        string prLow = "";
                        int negStart = -1;
                        if (ctx.NeedPayloadJoin)
                        {
                            if (SqliteNative.ColumnInt(stmt.Stmt, 12) != 0)
                            {
                                string tmPr = SqliteNative.ColText(stmt.Stmt, 13);
                                prLow = tmPr.Length > 0 ? BuildSearchLower(tmPr, out negStart) : "";
                            }
                            else
                            {
                                prLow = SqliteNative.ColText(stmt.Stmt, 10);
                                negStart = SqliteNative.ColumnInt(stmt.Stmt, 11);
                            }
                        }
                        if (!VerifyCandidateRow(ctx, id, rPath, sz, qqmk, cmd5, sqq, liSrc, fam, mdl, LowerShared(mdl), prLow, negStart))
                            continue;
                        long stVal = long.MinValue;
                        if (starTimes != null && TryGetStarTimeMatch(starTimes, qqmk, cmd5, rPath, out long foundSt)) stVal = foundSt;
                        matchedIds.Add((id, dt, sz, stVal));
                    }
                    else
                    {
                        matchedIds.Add((id, dt, sz, long.MinValue));
                    }
                }
            }
        }
        return matchedIds;
    }

    private static List<ImageRecord> ResolveTargetRecordsMac(FilterSpec spec, List<int> ids)
    {
        if (spec.similar_to > 0)
        {
            var simTarget = GetRecordById(spec.similar_to);
            var found = FindSimilarHits(simTarget, spec.similar_threshold, spec.similar_rot, spec.similar_flip,
                spec.similar_scope != "current", out _, out _, out _);
            var list = new List<ImageRecord>(found.Count);
            var seen = new HashSet<int>();
            bool phOn = _config.ph_filter;
            foreach (var h in found)
            {
                if (!seen.Add(h.Rec.id)) continue;
                if (phOn && !h.IsTarget && PhRuleOf(h.Rec) != null) continue;
                list.Add(h.Rec);
            }
            return FilterSelectedTargetListMac(list, ids, spec.sort);
        }
        if (spec.same_prompt_to > 0 || spec.same_image_to > 0)
        {
            var list = SpecialMatched(spec, out _);
            return FilterSelectedTargetListMac(list, ids, spec.sort);
        }
        if (string.Equals((spec.source ?? "").Trim(), "trash", StringComparison.OrdinalIgnoreCase))
            return ResolveTrashTargetRecordsMac(spec, ids);
        if (spec.starred_only && !IsCurrentStarScope(spec.star_scope))
        {
            var list = FilterRecordsFromSnapshot(StarredAcrossLibrariesMac(spec.star_scope, spec.keep_ids), spec);
            return FilterSelectedTargetListMac(list, ids, spec.sort);
        }

        var ctx = PrepareQueryContextMac(spec);
        var transMatches = FilterTransientRecords(spec);
        var matchedIds = new List<int>();
        var parms = new List<SqlBindParam>();
        string whereSql = BuildWhereClause(ctx, parms, out bool impossible);
        string orderSql = BuildOrderByClause(ctx.Sort);

        if (!impossible && !string.IsNullOrEmpty(ctx.LibraryKey))
        {
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                EnsureLibraryPhEvaluatedLocked(db, ctx.LibraryKey);
                foreach (var m in CollectVerifiedCandidatesLocked(db, ctx, whereSql, orderSql, parms, null))
                    matchedIds.Add(m.Id);
            }
        }
        foreach (var tr in transMatches) matchedIds.Add(tr.id);

        if (ids == null || ids.Count == 0)
            return LoadRecordsByOrderedIdsMac(ctx.LibraryKey, matchedIds, transMatches);

        var want = new HashSet<int>(ids);
        var orderedSelected = new List<int>(ids.Count);
        foreach (int mid in matchedIds)
            if (want.Remove(mid)) orderedSelected.Add(mid);
        if (want.Count > 0)
        {
            var primary = LoadRecordsByOrderedIdsMac(ctx.LibraryKey, orderedSelected, transMatches);
            var extra = LoadRecordsByOrderedIdsMac(ctx.LibraryKey, want.ToList(), transMatches);
            var loadedExtraIds = new HashSet<int>(extra.Select(x => x.id));
            foreach (int wid in want)
            {
                if (!loadedExtraIds.Contains(wid))
                {
                    var fr = GetRecordById(wid);
                    if (fr != null) extra.Add(fr);
                }
            }
            extra = SortRecords(extra, spec.sort);
            primary.AddRange(extra);
            return primary;
        }
        return LoadRecordsByOrderedIdsMac(ctx.LibraryKey, orderedSelected, transMatches);
    }

    private static List<ImageRecord> FilterSelectedTargetListMac(List<ImageRecord> filtered, List<int> ids, string sort)
    {
        if (ids == null || ids.Count == 0) return filtered;
        var want = new HashSet<int>(ids);
        var res = new List<ImageRecord>(ids.Count);
        foreach (var r in filtered) if (want.Remove(r.id)) res.Add(r);
        if (want.Count > 0)
        {
            var extra = new List<ImageRecord>(want.Count);
            foreach (int wid in want)
            {
                var r = GetRecordById(wid);
                if (r != null) extra.Add(r);
            }
            res.AddRange(SortRecords(extra, sort));
        }
        return res;
    }

    private static List<ImageRecord> LoadRecordsByOrderedIdsMac(string libKey, List<int> orderedIds, List<ImageRecord> transMatches)
    {
        if (orderedIds.Count == 0) return new List<ImageRecord>();
        var byId = new Dictionary<int, ImageRecord>(orderedIds.Count);
        foreach (var tr in transMatches) byId[tr.id] = tr;

        var missingIds = new List<int>();
        foreach (int id in orderedIds) if (!byId.ContainsKey(id)) missingIds.Add(id);
        if (missingIds.Count > 0 && !string.IsNullOrEmpty(libKey))
        {
            lock (_cacheFileLock)
            {
                IntPtr db = EnsureCacheDbOpenedLocked();
                const int chunk = 500;
                for (int off = 0; off < missingIds.Count; off += chunk)
                {
                    var slice = missingIds.GetRange(off, Math.Min(chunk, missingIds.Count - off));
                    foreach (var rec in FetchHydratedPageByIdsLocked(db, libKey, slice, null))
                        byId[rec.id] = rec;
                }
            }
        }
        var res = new List<ImageRecord>(orderedIds.Count);
        foreach (int id in orderedIds) if (byId.TryGetValue(id, out var r)) res.Add(r);
        return res;
    }

    // ---------- Facets ----------
    private static void EnsureLibrarySourcesLoadedMac()
    {
        string libKey = GetCurrentLibraryKeyMac();
        if (string.IsNullOrEmpty(libKey)) return;
        var md5s = new List<string>();
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            using (var stmt = new SqliteStmtScope(db,
                "SELECT qq_media_key, content_md5 FROM library_image WHERE library_key = ?1 AND (qq_media_key != '' OR content_md5 != '');"))
            {
                SqliteNative.BindText(stmt.Stmt, 1, libKey);
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                {
                    string qmk = SqliteNative.ColText(stmt.Stmt, 0);
                    string cmd5 = SqliteNative.ColText(stmt.Stmt, 1);
                    if (qmk.Length == 32) md5s.Add(qmk);
                    if (cmd5.Length == 32) md5s.Add(cmd5);
                }
            }
        }
        if (md5s.Count > 0)
        {
            var distinct = md5s.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var fetchedSources = SqliteQuerySourcesForMd5sMac(distinct, out int archGen, out bool srcFailed);
            lock (_srcLock) { MergeFetchedSourcesIntoMemLocked(fetchedSources, distinct, archGen, false, srcFailed); }
        }
    }

    private static Dictionary<string, object> GetFacetsMac(string source = null)
    {
        string srcSel = (source ?? "").Trim().ToLowerInvariant();
        string libKey = GetCurrentLibraryKeyMac();
        if (string.IsNullOrEmpty(libKey))
            return new Dictionary<string, object>
            {
                { "models", new List<object>() }, { "families", new List<object>() }, { "unknown_model", 0 },
                { "starred", 0 }, { "groups", new Dictionary<string, object> { { "items", new List<object>() }, { "unknown", 0 } } },
                { "accounts", new Dictionary<string, object> { { "items", new List<object>() } } },
                { "subdirs", null },
                { "origins", new Dictionary<string, object> { { "ori", 0 }, { "thumb", 0 }, { "other", 0 } } },
                { "source", srcSel }
            };

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var display = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var srcCounts = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var famCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        int unknown = 0, ori = 0, thumb = 0, other = 0, starred = 0;

        var starSnap = GetStarKeysSnapshot();
        var acctCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sourceCheckRows = new List<(string QqMediaKey, string ContentMd5, long RepSize, string RepPath)>();
        var md5Keys = new List<string>();
        var repPaths = new List<string>();
        bool anySubdirInWhole = false;
        bool wantSubdirs;
        string curFolder;
        List<AccountDescriptor> acctSnap;
        lock (_stateLock)
        {
            curFolder = _currentFolder ?? "";
            wantSubdirs = !_isQqLibrary && _currentRoots.Count <= 1 && curFolder.Length > 0 && Path.IsPathRooted(curFolder);
            acctSnap = new List<AccountDescriptor>(_currentAccounts);
        }
        string wholeRootPrefix = wantSubdirs ? DirectoryPrefix(curFolder) : "";

        bool filterBySource = srcSel.Length > 0 && srcSel != "all";
        PreparedQueryContext srcCtx = filterBySource ? PrepareQueryContextMac(new FilterSpec { source = srcSel }) : null;
        HashSet<int> allowedIds = null;
        bool sourceImpossible = false;
        var srcParms = new List<SqlBindParam>();
        string srcWhere = filterBySource ? BuildWhereClause(srcCtx, srcParms, out sourceImpossible) : "";

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            EnsureLibraryPhEvaluatedLocked(db, libKey);
            var ov = srcCtx?.SameOv ?? (_sameView != null && (_sameView.Groups > 0 || _sameView.Prompts.Count > 0) ? GetLibSameOverlayMac(db, libKey) : null);
            bool phOn = _config.ph_filter;

            if (filterBySource)
            {
                allowedIds = new HashSet<int>();
                if (!sourceImpossible)
                {
                    foreach (var m in CollectVerifiedCandidatesLocked(db, srcCtx, srcWhere, "ORDER BY li.id DESC", srcParms, null))
                        allowedIds.Add(m.Id);
                }
            }

            using (var stmt = new SqliteStmtScope(db,
                "SELECT id, origin_tag, source, model, family, qq_media_key, content_md5, rep_size, rep_path, ph_rule, accounts_csv FROM library_image WHERE library_key = ?1;"))
            {
                SqliteNative.BindText(stmt.Stmt, 1, libKey);
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                {
                    int id = SqliteNative.ColumnInt(stmt.Stmt, 0);
                    string ot = SqliteNative.ColText(stmt.Stmt, 1);
                    string src = SqliteNative.ColText(stmt.Stmt, 2);
                    string mdl = SqliteNative.ColText(stmt.Stmt, 3);
                    string fam = SqliteNative.ColText(stmt.Stmt, 4);
                    string m = SqliteNative.ColText(stmt.Stmt, 5);
                    string cm = SqliteNative.ColText(stmt.Stmt, 6);
                    long sz = SqliteNative.ColumnInt64(stmt.Stmt, 7);
                    string p = SqliteNative.ColText(stmt.Stmt, 8);
                    string phRule = SqliteNative.ColText(stmt.Stmt, 9);
                    string acctsCsv = SqliteNative.ColText(stmt.Stmt, 10);

                    // Unfiltered starred count & anySubdirInWhole across the whole library
                    if (starSnap.Count > 0 && IsStarredKeyMatch(starSnap, m, cm, p)) starred++;
                    if (wantSubdirs && !anySubdirInWhole && !string.IsNullOrEmpty(RelDirOf(p, wholeRootPrefix)))
                        anySubdirInWhole = true;

                    if (allowedIds != null)
                    {
                        if (!allowedIds.Contains(id)) continue;
                    }
                    else if (phOn && phRule.Length > 0)
                    {
                        continue;
                    }

                    if (ot == "ori") ori++;
                    else if (ot == "thumb") thumb++;
                    else other++;

                    // Layer 3 twin borrowing for model / family facets
                    string effSrc = src;
                    string effMdl = mdl;
                    string effFam = fam;
                    if (effSrc == "none" && ov != null && ov.Twins.TryGetValue(id, out var twPair) && twPair.Twin != null)
                    {
                        effSrc = twPair.Twin.source;
                        effMdl = twPair.Twin.model ?? "";
                        effFam = ModelFamilyOf(twPair.Twin);
                    }
                    if (!string.IsNullOrEmpty(effSrc) && effSrc != "none")
                    {
                        if (effFam.Length == 0 && effMdl.Length > 0) effFam = ComputeFamilyMac(effSrc, effMdl);
                        string famKey = effSrc + "\n" + (string.IsNullOrEmpty(effMdl) ? UnknownModelKey : effFam);
                        famCounts.TryGetValue(famKey, out int fc);
                        famCounts[famKey] = fc + 1;
                        if (string.IsNullOrEmpty(effMdl)) unknown++;
                        else
                        {
                            if (counts.TryGetValue(effMdl, out int c)) counts[effMdl] = c + 1;
                            else { counts[effMdl] = 1; display[effMdl] = effMdl; srcCounts[effMdl] = new Dictionary<string, int>(); }
                            srcCounts[effMdl].TryGetValue(effSrc, out int scCur);
                            srcCounts[effMdl][effSrc] = scCur + 1;
                        }
                    }

                    if (acctsCsv.Length > 0)
                    {
                        string[] parts = acctsCsv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                        for (int pi = 0; pi < parts.Length; pi++)
                        {
                            acctCounts.TryGetValue(parts[pi], out int cur);
                            acctCounts[parts[pi]] = cur + 1;
                        }
                    }

                    sourceCheckRows.Add((m, cm, sz, p));
                    if (m.Length == 32) md5Keys.Add(m);
                    else if (cm.Length == 32) md5Keys.Add(cm);
                    if (wantSubdirs) repPaths.Add(p);
                }
            }
        }

        // Groups facet
        var groupCounts = new Dictionary<long, int>();
        int groupUnknown = 0;
        var distinctMd5s = md5Keys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var fetchedSources = SqliteQuerySourcesForMd5sMac(distinctMd5s, out int archGen, out bool srcFailed);
        List<object> groupItems;
        lock (_srcLock)
        {
            MergeFetchedSourcesIntoMemLocked(fetchedSources, distinctMd5s, archGen, false, srcFailed);
            var seen = new HashSet<long>();
            foreach (var sr in sourceCheckRows)
            {
                var sl = GetMatchingSightingsForRecordLocked(sr.QqMediaKey, sr.ContentMd5, sr.RepSize, sr.RepPath);
                if (sl == null || sl.Count == 0) { groupUnknown++; continue; }
                seen.Clear();
                foreach (var s in sl) if (seen.Add(s.Group)) { groupCounts.TryGetValue(s.Group, out int gc); groupCounts[s.Group] = gc + 1; }
            }
            groupItems = groupCounts.OrderByDescending(kv => kv.Value)
                .Select(kv => (object)new Dictionary<string, object> { { "id", kv.Key.ToString(CultureInfo.InvariantCulture) }, { "name", GroupNameLocked(kv.Key) }, { "count", kv.Value } }).ToList();
        }

        // Accounts facet
        var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < acctSnap.Count; i++)
        {
            var a = acctSnap[i];
            if (a == null || string.IsNullOrEmpty(a.Id) || order.ContainsKey(a.Id)) continue;
            order[a.Id] = i;
            if (!acctCounts.ContainsKey(a.Id)) acctCounts[a.Id] = 0;
            labels[a.Id] = string.IsNullOrEmpty(a.Label) ? a.Id : a.Label;
            roots[a.Id] = a.Root ?? "";
        }
        foreach (string k in acctCounts.Keys.ToList())
        {
            if (!labels.ContainsKey(k))
            {
                order[k] = order.Count;
                labels[k] = k;
                roots[k] = "";
            }
        }
        var acctItems = acctCounts.Keys
            .OrderByDescending(k => acctCounts[k])
            .ThenBy(k => order[k])
            .Select(k => (object)new Dictionary<string, object>
            {
                { "id", k }, { "label", labels[k] }, { "root", roots[k] }, { "count", acctCounts[k] }
            }).ToList();

        // Subdir facet
        Dictionary<string, object> subdirsFacet = null;
        if (wantSubdirs)
        {
            string rootPrefix = DirectoryPrefix(curFolder);
            var direct = new Dictionary<string, int>(PathComparer);
            int rootCount = 0, total = 0;
            foreach (string p in repPaths)
            {
                string rel = RelDirOf(p, rootPrefix);
                if (rel == null) continue;
                total++;
                if (rel.Length == 0) { rootCount++; continue; }
                direct.TryGetValue(rel, out int c);
                direct[rel] = c + 1;
            }
            var all = new Dictionary<string, int>(PathComparer);
            foreach (var kv in direct)
            {
                string d = kv.Key;
                while (d.Length > 0)
                {
                    all.TryGetValue(d, out int c);
                    all[d] = c + kv.Value;
                    int s = d.LastIndexOf(Path.DirectorySeparatorChar);
                    d = s > 0 ? d.Substring(0, s) : "";
                }
            }
            var keys = all.Keys.ToList();
            keys.Sort((x, y) =>
            {
                string[] xa = x.Split(Path.DirectorySeparatorChar), ya = y.Split(Path.DirectorySeparatorChar);
                for (int i = 0; i < Math.Min(xa.Length, ya.Length); i++) { int c = string.Compare(xa[i], ya[i], StringComparison.OrdinalIgnoreCase); if (c != 0) return c; }
                return xa.Length.CompareTo(ya.Length);
            });
            int maxDepth = int.MaxValue;
            while (keys.Count(k => k.Count(ch => ch == Path.DirectorySeparatorChar) < maxDepth) > 400 && maxDepth > 1) maxDepth = maxDepth == int.MaxValue ? 4 : maxDepth - 1;
            var list = new List<object>();
            foreach (string k in keys)
            {
                int depth = k.Count(ch => ch == Path.DirectorySeparatorChar);
                if (depth >= maxDepth) continue;
                if (list.Count >= 400) break;
                int s = k.LastIndexOf(Path.DirectorySeparatorChar);
                list.Add(new Dictionary<string, object> { { "path", k }, { "name", s >= 0 ? k.Substring(s + 1) : k }, { "depth", depth }, { "count", all[k] } });
            }
            subdirsFacet = new Dictionary<string, object> { { "items", list }, { "root", rootCount }, { "total", total }, { "truncated", list.Count < keys.Count }, { "any", keys.Count > 0 || anySubdirInWhole } };
        }

        var srcOf = srcCounts.ToDictionary(kv => kv.Key, kv => kv.Value.OrderByDescending(x => x.Value).First().Key, StringComparer.OrdinalIgnoreCase);
        var models = counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => (object)new Dictionary<string, object> { { "model", display[kv.Key] }, { "source", srcOf[kv.Key] }, { "count", kv.Value } }).ToList();
        var families = famCounts.Select(kv =>
        {
            int nl = kv.Key.IndexOf('\n');
            string fam = kv.Key.Substring(nl + 1);
            return (object)new Dictionary<string, object>
            {
                { "source", kv.Key.Substring(0, nl) }, { "family", fam }, { "count", kv.Value },
                { "rank", fam == UnknownModelKey ? 100000 : FamilyRank(fam) }
            };
        }).ToList();

        return new Dictionary<string, object>
        {
            { "models", models }, { "families", families }, { "unknown_model", unknown }, { "starred", starred },
            { "groups", new Dictionary<string, object> { { "items", groupItems }, { "unknown", groupUnknown } } },
            { "accounts", new Dictionary<string, object> { { "items", acctItems } } },
            { "subdirs", subdirsFacet },
            { "origins", new Dictionary<string, object> { { "ori", ori }, { "thumb", thumb }, { "other", other } } },
            { "source", srcSel }
        };
    }

    // ---------- Incremental Reprojection, Watcher, Moves, Source/QqMap Refresh ----------
    private static void ReprojectLogicalKeysLocked(
        IntPtr db, string libraryKey, IReadOnlyList<string> roots, IReadOnlyList<AccountDescriptor> accounts,
        bool recursive, bool dedupe, IEnumerable<string> affectedLogicalKeys)
    {
        var keys = new HashSet<string>(affectedLogicalKeys ?? Array.Empty<string>(), StringComparer.Ordinal);
        if (keys.Count == 0 || string.IsNullOrEmpty(libraryKey)) return;
        EnsurePromptKeysComputedLocked(db);

        var normRoots = NormalizeDistinctRoots(roots);
        var bounds = new List<(string Prefix, string Upper)>(normRoots.Count);
        foreach (string r in normRoots) { PrefixBounds(r, out string p, out string u); bounds.Add((p, u)); }

        var md5Keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fileIds = new HashSet<long>();
        foreach (string lk in keys)
        {
            if (lk.StartsWith("m:", StringComparison.Ordinal)) md5Keys.Add(lk.Substring(2));
            else if (lk.StartsWith("f:", StringComparison.Ordinal) && long.TryParse(lk.Substring(2), out long fid)) fileIds.Add(fid);
        }

        var rows = new List<FileProjRow>();
        var seenFid = new HashSet<long>();
        const string selectCols = @"
            SELECT f.file_id, f.path, f.account_id, f.mtime, f.size, f.source, f.model, f.family,
                   f.display_hint, f.origin_tag, f.qq_media_key, f.content_md5, f.sender_qq, f.chat_time,
                   CASE WHEN length(COALESCE(fp.prompt, '')) > 0 THEN 1 ELSE 0 END,
                   COALESCE(fa.anim_kind, ''), COALESCE(fa.tomato_state, -1), COALESCE(fa.tomato_dir, 0), COALESCE(fa.tomato_src_path, ''),
                   fa.prm_gen, COALESCE(fa.prm_gen_ver, 0),
                   COALESCE(fa.tomato_meta_state, -1), COALESCE(fa.tomato_meta_src_mtime, 0), COALESCE(fa.tomato_meta_src_size, 0),
                   COALESCE(fa.tomato_meta_model_ver, 0), COALESCE(fa.tomato_meta_src, ''), COALESCE(fa.tomato_meta_model, ''),
                   COALESCE(fa.tomato_meta_family, ''), COALESCE(fa.tomato_meta_prompt, ''),
                   COALESCE(fp.prompt_key, 0)
            FROM file f
            LEFT JOIN file_payload fp ON fp.file_id = f.file_id
            LEFT JOIN file_analysis fa ON fa.file_id = f.file_id AND fa.mtime = f.mtime AND fa.size = f.size ";

        void ReadMatchingRows(IntPtr stmt)
        {
            while (SqliteNative.Step(stmt) == SqliteNative.Row)
            {
                long fid = SqliteNative.ColumnInt64(stmt, 0);
                string p = SqliteNative.ColText(stmt, 1);
                bool under = false;
                for (int i = 0; i < bounds.Count; i++)
                {
                    if (p.StartsWith(bounds[i].Prefix, PathComparison) && (recursive || IsDirectChild(p, bounds[i].Prefix)))
                    {
                        under = true; break;
                    }
                }
                if (!under || !seenFid.Add(fid)) continue;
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
                string tmPrompt = SqliteNative.ColText(stmt, 28);
                ulong fpPromptKey = unchecked((ulong)SqliteNative.ColumnInt64(stmt, 29));
                bool hasTomMeta = false;
                ApplyLayer2TomatoMetaOverlay(
                    ref src, ref mdl, ref fam, ref hasPrompt, ref hasTomMeta,
                    p, fmtime, fsize, tomState, tomSrcPath,
                    SqliteNative.ColumnInt(stmt, 21), SqliteNative.ColumnInt64(stmt, 22), SqliteNative.ColumnInt64(stmt, 23),
                    SqliteNative.ColumnInt(stmt, 24), SqliteNative.ColText(stmt, 25), SqliteNative.ColText(stmt, 26),
                    SqliteNative.ColText(stmt, 27), tmPrompt);
                ulong effPromptKey = src == "none"
                    ? 1UL
                    : (hasTomMeta
                        ? (tmPrompt.Length > 0 ? PromptKeyOf(BuildSearchLower(tmPrompt, out int tmNeg), tmNeg) : 1UL)
                        : (fpPromptKey > 0UL ? fpPromptKey : 1UL));
                string acct = ResolveAccountIdForPath(p, accounts);
                if (string.IsNullOrEmpty(acct)) acct = SqliteNative.ColText(stmt, 2);
                rows.Add(new FileProjRow
                {
                    FileId = fid, Path = p, AccountId = acct.Length == 0 ? "" : string.Intern(acct),
                    Mtime = fmtime, Size = fsize,
                    Source = string.Intern(src), Model = mdl.Length == 0 ? "" : string.Intern(mdl),
                    Family = fam.Length == 0 ? "" : string.Intern(fam),
                    DisplayHint = SqliteNative.ColumnInt64(stmt, 8), OriginTag = string.Intern(SqliteNative.ColText(stmt, 9)),
                    QqMediaKey = SqliteNative.ColText(stmt, 10), ContentMd5 = SqliteNative.ColText(stmt, 11),
                    SenderQq = SqliteNative.ColText(stmt, 12), ChatTime = SqliteNative.ColumnInt64(stmt, 13),
                    HasPrompt = hasPrompt,
                    AnimKind = SqliteNative.ColText(stmt, 15), TomatoState = tomState,
                    TomatoDir = SqliteNative.ColumnInt(stmt, 17), TomatoSrcPath = tomSrcPath,
                    PrmGen = SqliteNative.ColumnType(stmt, 19) == SqliteNative.TypeNull ? null : SqliteNative.ColText(stmt, 19),
                    PrmGenVer = SqliteNative.ColumnInt(stmt, 20),
                    HasTomatoMeta = hasTomMeta,
                    PromptKey = effPromptKey
                });
            }
        }

        string trashExcludeSql = ActiveTrashExcludeFileSql("f");
        if (md5Keys.Count > 0)
        {
            using var stmt = new SqliteStmtScope(db, selectCols + $"WHERE f.qq_media_key = ?1 AND {trashExcludeSql};");
            foreach (string m in md5Keys)
            {
                SqliteNative.Reset(stmt.Stmt);
                SqliteNative.ClearBindings(stmt.Stmt);
                SqliteNative.BindText(stmt.Stmt, 1, m);
                ReadMatchingRows(stmt.Stmt);
            }
        }
        if (fileIds.Count > 0)
        {
            using var stmt = new SqliteStmtScope(db, selectCols + $"WHERE f.file_id = ?1 AND {trashExcludeSql};");
            foreach (long fid in fileIds)
            {
                SqliteNative.Reset(stmt.Stmt);
                SqliteNative.ClearBindings(stmt.Stmt);
                SqliteNative.BindInt64(stmt.Stmt, 1, fid);
                ReadMatchingRows(stmt.Stmt);
            }
        }

        var cmd5Updates = EnsureMissingContentMd5sForRows(rows);
        PersistContentMd5UpdatesLocked(db, cmd5Updates);
        var items = BuildLogicalProjectionItems(db, rows, normRoots, dedupe, out _, out bool externalReadFailed);
        var projByKey = items.ToDictionary(it => it.LogicalKey, StringComparer.Ordinal);
        long projGen = BumpMetaCounterLocked(db, "proj_gen");

        using var upStmt = new SqliteStmtScope(db, @"
            INSERT INTO library_image(
                library_key, logical_key, rep_file_id, rep_path, rep_mtime, rep_size,
                display_time, rep_chat_time, source, model, family, origin_tag,
                sender_qq, qq_media_key, content_md5, is_tomato, anim_kind, accounts_csv, proj_gen,
                prm_gen, prm_gen_ver, has_tomato_meta, prompt_key
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19, ?20, ?21, ?22, ?23)
            ON CONFLICT(library_key, logical_key) DO UPDATE SET
                rep_file_id = excluded.rep_file_id, rep_path = excluded.rep_path,
                rep_mtime = excluded.rep_mtime, rep_size = excluded.rep_size,
                display_time = excluded.display_time, rep_chat_time = excluded.rep_chat_time,
                source = excluded.source, model = excluded.model, family = excluded.family,
                origin_tag = excluded.origin_tag, sender_qq = excluded.sender_qq,
                qq_media_key = excluded.qq_media_key, content_md5 = excluded.content_md5,
                is_tomato = excluded.is_tomato, anim_kind = excluded.anim_kind,
                accounts_csv = excluded.accounts_csv, proj_gen = excluded.proj_gen,
                prm_gen = excluded.prm_gen, prm_gen_ver = excluded.prm_gen_ver,
                has_tomato_meta = excluded.has_tomato_meta,
                prompt_key = excluded.prompt_key,
                ph_ver = CASE
                    WHEN library_image.rep_file_id != excluded.rep_file_id
                      OR library_image.rep_path != excluded.rep_path
                      OR library_image.rep_mtime != excluded.rep_mtime
                      OR library_image.source != excluded.source
                      OR library_image.model != excluded.model
                      OR library_image.has_tomato_meta != excluded.has_tomato_meta THEN 0
                    ELSE library_image.ph_ver
                END
            RETURNING id;");
        using var delLibStmt = new SqliteStmtScope(db, "DELETE FROM library_image WHERE library_key = ?1 AND logical_key = ?2;");
        using var delMemStmt = new SqliteStmtScope(db, "DELETE FROM library_image_member WHERE library_image_id = ?1;");
        using var insMemStmt = new SqliteStmtScope(db, "INSERT OR IGNORE INTO library_image_member(library_image_id, file_id, account_id) VALUES (?1, ?2, ?3);");

        foreach (string lk in keys)
        {
            if (projByKey.TryGetValue(lk, out var it))
            {
                long id = UpsertLibraryImageRowLocked(db, upStmt.Stmt, libraryKey, it, projGen);
                SqliteNative.Reset(delMemStmt.Stmt);
                SqliteNative.ClearBindings(delMemStmt.Stmt);
                SqliteNative.BindInt64(delMemStmt.Stmt, 1, id);
                SqliteNative.StepDoneOrThrow(db, delMemStmt.Stmt);

                foreach (var m in it.Members)
                {
                    SqliteNative.Reset(insMemStmt.Stmt);
                    SqliteNative.ClearBindings(insMemStmt.Stmt);
                    SqliteNative.BindInt64(insMemStmt.Stmt, 1, id);
                    SqliteNative.BindInt64(insMemStmt.Stmt, 2, m.FileId);
                    SqliteNative.BindText(insMemStmt.Stmt, 3, m.AccountId);
                    SqliteNative.StepDoneOrThrow(db, insMemStmt.Stmt);
                }
            }
            else
            {
                SqliteNative.Reset(delLibStmt.Stmt);
                SqliteNative.ClearBindings(delLibStmt.Stmt);
                SqliteNative.BindText(delLibStmt.Stmt, 1, libraryKey);
                SqliteNative.BindText(delLibStmt.Stmt, 2, lk);
                SqliteNative.StepDoneOrThrow(db, delLibStmt.Stmt);
            }
        }
        SetMetaTextLocked(db, "proj_sources_sig:" + libraryKey, externalReadFailed ? "" : GetExternalSourcesSigMac(normRoots));
        SetMetaTextLocked(db, "proj_file_ver:" + libraryKey, GetMetaTextLocked(db, "proj_file_ver"));
    }

    private static void SqliteApplyWatcherChangesMac(
        List<CacheEntry> toUpsert, List<string> toDelete,
        IReadOnlyList<string> roots, IReadOnlyList<AccountDescriptor> accounts,
        bool recursive, bool dedupe,
        out int addedCount, out int upgradedCount, out int removedCount)
    {
        SqliteApplyWatcherChangesMac(toUpsert, toDelete, roots, accounts, recursive, dedupe,
            out addedCount, out upgradedCount, out removedCount, out _);
    }

    private struct WatchRowSnap
    {
        public long RepFileId;
        public string RepPath;
        public long RepMtime;
        public long RepSize;
        public string Source;
        public string Model;
        public string SenderQq;
        public string OriginTag;
        public string QqMediaKey;
        public string ContentMd5;
        public int IsTomato;
        public string AnimKind;
        public string AccountsCsv;
        public int MemberCount;
        public string FaAnimKind;
        public int FaTomatoState;
        public int FaPrmState;
        public string PhRule;
    }

    private static Dictionary<string, WatchRowSnap> ReadWatchRowSnapsLocked(
        IntPtr db, string libKey, IEnumerable<string> logicalKeys)
    {
        var snaps = new Dictionary<string, WatchRowSnap>(StringComparer.Ordinal);
        using var stmt = new SqliteStmtScope(db, @"
            SELECT li.rep_file_id, li.rep_path, li.rep_mtime, li.rep_size,
                   li.source, li.model, li.sender_qq, li.origin_tag,
                   li.qq_media_key, li.content_md5, li.is_tomato, li.anim_kind,
                   li.accounts_csv,
                   (SELECT COUNT(*) FROM library_image_member m WHERE m.library_image_id = li.id),
                   COALESCE(fa.anim_kind, ''),
                   COALESCE(fa.tomato_state, -1),
                   COALESCE(fa.prm_state, -1),
                   li.ph_rule
            FROM library_image li
            LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
            WHERE li.library_key = ?1 AND li.logical_key = ?2
            LIMIT 1;");
        foreach (string lk in logicalKeys)
        {
            if (string.IsNullOrEmpty(lk) || snaps.ContainsKey(lk)) continue;
            SqliteNative.Reset(stmt.Stmt);
            SqliteNative.ClearBindings(stmt.Stmt);
            SqliteNative.BindText(stmt.Stmt, 1, libKey);
            SqliteNative.BindText(stmt.Stmt, 2, lk);
            if (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                string src = SqliteNative.ColText(stmt.Stmt, 4);
                snaps[lk] = new WatchRowSnap
                {
                    RepFileId = SqliteNative.ColumnInt64(stmt.Stmt, 0),
                    RepPath = SqliteNative.ColText(stmt.Stmt, 1),
                    RepMtime = SqliteNative.ColumnInt64(stmt.Stmt, 2),
                    RepSize = SqliteNative.ColumnInt64(stmt.Stmt, 3),
                    Source = string.IsNullOrEmpty(src) ? "none" : src,
                    Model = SqliteNative.ColText(stmt.Stmt, 5),
                    SenderQq = SqliteNative.ColText(stmt.Stmt, 6),
                    OriginTag = SqliteNative.ColText(stmt.Stmt, 7),
                    QqMediaKey = SqliteNative.ColText(stmt.Stmt, 8),
                    ContentMd5 = SqliteNative.ColText(stmt.Stmt, 9),
                    IsTomato = SqliteNative.ColumnInt(stmt.Stmt, 10),
                    AnimKind = SqliteNative.ColText(stmt.Stmt, 11),
                    AccountsCsv = SqliteNative.ColText(stmt.Stmt, 12),
                    MemberCount = Math.Max(1, SqliteNative.ColumnInt(stmt.Stmt, 13)),
                    FaAnimKind = SqliteNative.ColText(stmt.Stmt, 14),
                    FaTomatoState = SqliteNative.ColumnInt(stmt.Stmt, 15),
                    FaPrmState = SqliteNative.ColumnInt(stmt.Stmt, 16),
                    PhRule = SqliteNative.ColText(stmt.Stmt, 17)
                };
            }
        }
        return snaps;
    }

    private static bool TryApplyWatchIncrementalStatsLocked(
        IntPtr db, string libKey, int dedupedCount,
        HashSet<string> affectedLogicalKeys,
        Dictionary<string, WatchRowSnap> beforeSnapshots,
        Dictionary<string, WatchRowSnap> afterSnapshots)
    {
        if (affectedLogicalKeys == null || affectedLogicalKeys.Count > 500) return false;

        Dictionary<string, int> curStats, curQq, curPhBySrc;
        int curNtqq, curTomatoTotal, curTomatoDone, curTomatoCount, curUnmatched, curPhTotal, curPrmTotal, curPrmDone;
        bool curIsQqLib, curIsQqExplicit;
        lock (_stateLock)
        {
            if (!string.Equals(_macStatsLibKey, libKey, StringComparison.Ordinal)
                || !string.Equals(_currentLibraryKey, libKey, StringComparison.Ordinal)
                || _stats == null || _qqCounts == null)
                return false;
            curStats = new Dictionary<string, int>(_stats, StringComparer.Ordinal);
            curQq = new Dictionary<string, int>(_qqCounts, StringComparer.OrdinalIgnoreCase);
            curPhTotal = _macPhFilteredTotal;
            curPhBySrc = new Dictionary<string, int>(_macPhFilteredBySrc ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
            curNtqq = _macStatsNtqqCount;
            curIsQqLib = _isQqLibrary;
            curIsQqExplicit = _macStatsIsQqExplicit;
            curUnmatched = _unmatchedAiCount;
            curTomatoTotal = _tomatoTotal;
            curTomatoDone = _tomatoDone;
            curTomatoCount = _tomatoCount;
            curPrmTotal = _prmTotal;
            curPrmDone = _prmDone;
        }

        int animDoneDelta = 0;
        int animCountDelta = 0;
        var unmatchedChecks = curIsQqLib ? new List<(WatchRowSnap Snap, int Sign)>() : null;
        var checkMd5s = curIsQqLib ? new List<string>() : null;

        void ApplyRow(WatchRowSnap row, int sign)
        {
            string src = string.IsNullOrEmpty(row.Source) ? "none" : row.Source;
            curStats.TryGetValue("all", out int curAll);
            curStats["all"] = curAll + sign;
            curStats.TryGetValue(src, out int curSrc);
            curStats[src] = curSrc + sign;
            if (src != "none")
            {
                curPrmTotal += sign;
                if (row.FaPrmState == 1) curPrmDone += sign;
            }
            if (!string.IsNullOrEmpty(row.PhRule))
            {
                curPhTotal += sign;
                curPhBySrc.TryGetValue(src, out int ps);
                int nps = ps + sign;
                if (nps <= 0) curPhBySrc.Remove(src);
                else curPhBySrc[src] = nps;
            }

            bool isAnim = row.AnimKind == "g" || row.AnimKind == "w";
            bool isTom = row.IsTomato != 0;
            if (src != "none" || isTom || isAnim)
            {
                curStats.TryGetValue("ai", out int curAi);
                curStats["ai"] = curAi + sign;
            }
            if (isTom)
            {
                curStats.TryGetValue("tomato", out int curTomStat);
                curStats["tomato"] = curTomStat + sign;
                curTomatoCount += sign;
            }
            if (isAnim) animCountDelta += sign;
            if (!string.IsNullOrEmpty(row.SenderQq))
            {
                curQq.TryGetValue(row.SenderQq, out int qc);
                int nq = qc + sign;
                if (nq <= 0) curQq.Remove(row.SenderQq);
                else curQq[row.SenderQq] = nq;
            }
            if (!string.IsNullOrEmpty(row.OriginTag) || !string.IsNullOrEmpty(row.QqMediaKey))
                curNtqq += sign;
            if (!string.IsNullOrEmpty(row.FaAnimKind))
                animDoneDelta += sign;
            if (row.RepSize >= 30 * 1024
                && !row.RepPath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
            {
                curTomatoTotal += sign;
                if (row.FaTomatoState >= 0) curTomatoDone += sign;
            }
            if (curIsQqLib && src != "none" && string.IsNullOrEmpty(row.SenderQq))
            {
                if (row.QqMediaKey.Length == 0 && row.ContentMd5.Length == 0)
                    curUnmatched += sign;
                else
                {
                    unmatchedChecks.Add((row, sign));
                    if (row.QqMediaKey.Length == 32) checkMd5s.Add(row.QqMediaKey);
                    else if (row.ContentMd5.Length == 32) checkMd5s.Add(row.ContentMd5);
                }
            }
        }

        foreach (string lk in affectedLogicalKeys)
        {
            if (beforeSnapshots.TryGetValue(lk, out var bef)) ApplyRow(bef, -1);
            if (afterSnapshots.TryGetValue(lk, out var aft)) ApplyRow(aft, +1);
        }

        int newAll = curStats.TryGetValue("all", out int aVal) ? aVal : 0;
        if (newAll < 0 || curNtqq < 0 || curTomatoTotal < 0 || curTomatoDone < 0 || curTomatoCount < 0 || curPhTotal < 0 || curPrmTotal < 0 || curPrmDone < 0)
            return false;
        foreach (int sv in curStats.Values)
            if (sv < 0) return false;

        bool newIsQqLib = curIsQqExplicit || (newAll > 0 && curNtqq * 10 >= newAll * 3);
        if (newIsQqLib != curIsQqLib)
            return false;

        if (curIsQqLib && unmatchedChecks != null && unmatchedChecks.Count > 0)
        {
            if (checkMd5s.Count > 0)
            {
                var fetchedSources = SqliteQuerySourcesForMd5sLocked(db, checkMd5s, out int archGen, out bool srcFailed);
                if (srcFailed) return false;
                lock (_srcLock)
                {
                    MergeFetchedSourcesIntoMemLocked(fetchedSources, checkMd5s, archGen, false, srcFailed);
                    foreach (var uc in unmatchedChecks)
                    {
                        var sl = GetMatchingSightingsForRecordLocked(uc.Snap.QqMediaKey, uc.Snap.ContentMd5, uc.Snap.RepSize, uc.Snap.RepPath);
                        if (sl == null || sl.Count == 0) curUnmatched += uc.Sign;
                    }
                }
            }
            else
            {
                lock (_srcLock)
                {
                    foreach (var uc in unmatchedChecks)
                    {
                        var sl = GetMatchingSightingsForRecordLocked(uc.Snap.QqMediaKey, uc.Snap.ContentMd5, uc.Snap.RepSize, uc.Snap.RepPath);
                        if (sl == null || sl.Count == 0) curUnmatched += uc.Sign;
                    }
                }
            }
        }
        if (curUnmatched < 0) return false;

        lock (_stateLock)
        {
            if (!string.Equals(_macStatsLibKey, libKey, StringComparison.Ordinal)
                || !string.Equals(_currentLibraryKey, libKey, StringComparison.Ordinal))
                return false;
            _macStatsNtqqCount = curNtqq;
            _stats = curStats;
            _macPhFilteredTotal = curPhTotal;
            _macPhFilteredBySrc = curPhBySrc;
            _qqCounts = curQq;
            _unmatchedAiCount = curUnmatched;
            _dedupedCount = dedupedCount;
            _animTotal = newAll;
            if (animDoneDelta != 0)
            {
                int nd = Interlocked.Add(ref _animDone, animDoneDelta);
                if (nd < 0) _animDone = 0;
            }
            if (animCountDelta != 0)
            {
                int nc = Interlocked.Add(ref _animCount, animCountDelta);
                if (nc < 0) _animCount = 0;
            }
            _tomatoTotal = curTomatoTotal;
            _tomatoDone = curTomatoDone;
            _tomatoCount = curTomatoCount;
            _prmTotal = curPrmTotal;
            _prmDone = curPrmDone;
        }
        Interlocked.Increment(ref _animVersion);
#if KOKOMI_HOST_TESTING
        Interlocked.Increment(ref _macStatsDeltaRecalcCount);
#endif
        return true;
    }

    private static void SqliteApplyWatcherChangesMac(
        List<CacheEntry> toUpsert, List<string> toDelete,
        IReadOnlyList<string> roots, IReadOnlyList<AccountDescriptor> accounts,
        bool recursive, bool dedupe,
        out int addedCount, out int upgradedCount, out int removedCount,
        out List<long> upsertedFileIds)
    {
        addedCount = 0; upgradedCount = 0; removedCount = 0;
        upsertedFileIds = new List<long>();
        CaptureLibraryStateSnapshotMac(roots, out string libKey, out _, out string curFolder, out string libKind, out var rootsCopy);
        if (string.IsNullOrEmpty(libKey)) return;

        var affectedLogicalKeys = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, WatchRowSnap> beforeSnapshots = null;

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            int srcGenBefore = Volatile.Read(ref _macSourceArchiveGen);
            SqliteEnsureSourcesSyncedLocked(db, out _);
            SqliteEnsureQqMapSyncedLocked(db, CollectQqMapCandidates(rootsCopy), out _, out _);
            bool sourcesReloaded = Volatile.Read(ref _macSourceArchiveGen) != srcGenBefore;

            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            bool canDelta = false;
            int dedupedCount = 0;
            Dictionary<string, WatchRowSnap> afterSnapshots = null;
            try
            {
                // 1) Collect affected logical keys for deletions and upserts BEFORE mutating file table
                void CaptureExistingByPath(string p)
                {
                    using var qStmt = new SqliteStmtScope(db,
                        "SELECT file_id, qq_media_key FROM file WHERE path = ?1 LIMIT 1;");
                    SqliteNative.BindText(qStmt.Stmt, 1, p);
                    if (SqliteNative.Step(qStmt.Stmt) == SqliteNative.Row)
                    {
                        long fid = SqliteNative.ColumnInt64(qStmt.Stmt, 0);
                        string m = SqliteNative.ColText(qStmt.Stmt, 1);
                        string lk = (dedupe && !string.IsNullOrEmpty(m)) ? ("m:" + m.ToLowerInvariant()) : ("f:" + fid.ToString(CultureInfo.InvariantCulture));
                        affectedLogicalKeys.Add(lk);
                    }
                    else if (dedupe)
                    {
                        string m = ExtractNtqqMd5Key(p);
                        if (!string.IsNullOrEmpty(m)) affectedLogicalKeys.Add("m:" + m.ToLowerInvariant());
                    }
                }

                foreach (string p in toDelete) CaptureExistingByPath(p);
                foreach (var ce in toUpsert) CaptureExistingByPath(ce.p);

                // Capture lightweight before state ONLY for affectedLogicalKeys
                beforeSnapshots = ReadWatchRowSnapsLocked(db, libKey, affectedLogicalKeys);

                // 2) Delete removed files
                var dirtySnapshotDirs = new HashSet<string>(PathComparer);
                if (toDelete.Count > 0)
                {
                    using var delStmt = new SqliteStmtScope(db, "DELETE FROM file WHERE path = ?1;");
                    foreach (string p in toDelete)
                    {
                        SqliteNative.Reset(delStmt.Stmt);
                        SqliteNative.ClearBindings(delStmt.Stmt);
                        SqliteNative.BindText(delStmt.Stmt, 1, p);
                        SqliteNative.StepDoneOrThrow(db, delStmt.Stmt);
                        string dp = ComputeDirPathMac(p);
                        if (!string.IsNullOrEmpty(dp)) dirtySnapshotDirs.Add(dp);
                    }
                }

                // 3) Upsert new/modified files
                if (toUpsert.Count > 0)
                {
                    IntPtr fileStmt = PrepareUpsertFileLocked(db);
                    IntPtr payloadStmt = PrepareUpsertFilePayloadLocked(db);
                    IntPtr staleStmt = PrepareDeleteStaleAnalysisLocked(db);
                    try
                    {
                        foreach (var ce in toUpsert)
                        {
                            long fid = UpsertFileAndPayloadLocked(db, fileStmt, payloadStmt, staleStmt,
                                ce.p, ce.t, ce.s, ce.v, ce.mv, ce.src, ce.mdl, ce.pr, ce.qq, null, accounts,
                                ce.stDev, ce.stIno, resolveIdentityFromDisk: true);
                            upsertedFileIds.Add(fid);
                            string m = ExtractNtqqMd5Key(ce.p);
                            string lk = (dedupe && !string.IsNullOrEmpty(m)) ? ("m:" + m.ToLowerInvariant()) : ("f:" + fid.ToString(CultureInfo.InvariantCulture));
                            affectedLogicalKeys.Add(lk);
                            string dp = ComputeDirPathMac(ce.p);
                            if (!string.IsNullOrEmpty(dp)) dirtySnapshotDirs.Add(dp);
                        }
                    }
                    finally
                    {
                        SqliteNative.Finalize(fileStmt);
                        SqliteNative.Finalize(payloadStmt);
                        SqliteNative.Finalize(staleStmt);
                    }
                }
                InvalidateDirSnapshotsLocked(db, dirtySnapshotDirs);
                var watchChangedPaths = new List<string>(toUpsert.Count + toDelete.Count);
                foreach (var ce in toUpsert) watchChangedPaths.Add(ce.p);
                foreach (string dp in toDelete) watchChangedPaths.Add(dp);
                InvalidateTomatoMetaForChangedPathsLocked(db, watchChangedPaths, dedupe, affectedLogicalKeys);

                // 4) Reproject affected logical keys (preserving library_image.id!)
                ReprojectLogicalKeysLocked(db, libKey, rootsCopy, accounts, recursive, dedupe, affectedLogicalKeys);
                EnsureLibraryPhEvaluatedLocked(db, libKey);

                // 5) Compute added/upgraded/removed counts + O(|affectedLogicalKeys|) deduped delta
                afterSnapshots = ReadWatchRowSnapsLocked(db, libKey, affectedLogicalKeys);
                int dedupedDelta = 0;
                foreach (string lk in affectedLogicalKeys)
                {
                    bool had = beforeSnapshots.TryGetValue(lk, out var bef);
                    bool hasNow = afterSnapshots.TryGetValue(lk, out var aft);
                    if (!had && hasNow) addedCount++;
                    else if (had && !hasNow) removedCount++;
                    else if (had && hasNow)
                    {
                        if (bef.RepFileId != aft.RepFileId || !string.Equals(bef.RepPath, aft.RepPath, PathComparison) ||
                            bef.RepMtime != aft.RepMtime || bef.RepSize != aft.RepSize || bef.Source != aft.Source ||
                            bef.Model != aft.Model || bef.SenderQq != aft.SenderQq || bef.AccountsCsv != aft.AccountsCsv)
                        {
                            upgradedCount++;
                        }
                    }
                    dedupedDelta += (hasNow ? (aft.MemberCount - 1) : 0) - (had ? (bef.MemberCount - 1) : 0);
                }

                bool statsInited;
                lock (_stateLock) { statsInited = string.Equals(_macStatsLibKey, libKey, StringComparison.Ordinal) && _stats != null && _qqCounts != null; }
                canDelta = !sourcesReloaded && statsInited && affectedLogicalKeys.Count <= 500;
                if (!dedupe)
                {
                    dedupedCount = 0;
                }
                else if (canDelta && int.TryParse(GetMetaTextLocked(db, "proj_deduped:" + libKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out int prevProjDeduped))
                {
                    dedupedCount = Math.Max(0, prevProjDeduped + dedupedDelta);
                }
                else
                {
                    canDelta = false;
                    int totalFileCount = 0, totalLogicalCount = 0;
                    using (var c1 = new SqliteStmtScope(db, "SELECT COUNT(*) FROM library_image WHERE library_key = ?1;"))
                    {
                        SqliteNative.BindText(c1.Stmt, 1, libKey);
                        if (SqliteNative.Step(c1.Stmt) == SqliteNative.Row) totalLogicalCount = SqliteNative.ColumnInt(c1.Stmt, 0);
                    }
                    using (var c2 = new SqliteStmtScope(db, "SELECT COUNT(*) FROM library_image_member m JOIN library_image li ON li.id = m.library_image_id WHERE li.library_key = ?1;"))
                    {
                        SqliteNative.BindText(c2.Stmt, 1, libKey);
                        if (SqliteNative.Step(c2.Stmt) == SqliteNative.Row) totalFileCount = SqliteNative.ColumnInt(c2.Stmt, 0);
                    }
                    dedupedCount = Math.Max(0, totalFileCount - totalLogicalCount);
                }

                SetMetaTextLocked(db, "proj_deduped:" + libKey, dedupedCount.ToString(CultureInfo.InvariantCulture));
                BumpMetaCounterLocked(db, "proj_file_ver");
                SetMetaTextLocked(db, "proj_file_ver:" + libKey, GetMetaTextLocked(db, "proj_file_ver"));

                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
                InvalidateMacRecordCache();
                if (affectedLogicalKeys.Count > 0)
                {
                    if (!canDelta || !TryApplyWatchIncrementalStatsLocked(db, libKey, dedupedCount, affectedLogicalKeys, beforeSnapshots, afterSnapshots))
                    {
#if KOKOMI_HOST_TESTING
                        Interlocked.Increment(ref _macWatchStatsFullRecalcCount);
#endif
                        RefreshLibraryStatsFromSqliteLocked(db, libKey, rootsCopy, dedupedCount, curFolder, libKind);
                    }
                }
            }
            finally
            {
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }
        }
    }

    private static void SqliteApplyMovedRecordsMac(List<KeyValuePair<ImageRecord, string>> moves)
    {
        if (moves == null || moves.Count == 0) return;
        CaptureLibraryStateSnapshotMac(null, out string libKey, out _, out string curFolder, out string libKind, out var roots);
        List<AccountDescriptor> accounts; bool recursive, dedupe;
        lock (_stateLock)
        {
            accounts = new List<AccountDescriptor>(_currentAccounts);
            recursive = _currentRecursive;
            dedupe = _currentDedupe;
        }
        var prefixes = roots.Where(p => !string.IsNullOrEmpty(p) && Path.IsPathRooted(p)).Select(DirectoryPrefix).ToList();
        var affectedKeys = new HashSet<string>(StringComparer.Ordinal);

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            SqliteEnsureSourcesSyncedLocked(db, out _);
            SqliteEnsureQqMapSyncedLocked(db, CollectQqMapCandidates(roots), out _, out _);
            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            try
            {
                using var findStmt = new SqliteStmtScope(db, "SELECT file_id, qq_media_key FROM file WHERE path = ?1 LIMIT 1;");
                using var delConfStmt = new SqliteStmtScope(db, "DELETE FROM file WHERE path = ?1 AND file_id != ?2;");
                using var updStmt = new SqliteStmtScope(db, @"
                    UPDATE file SET path = ?1, dir_path = ?2, root_kind = ?3, account_id = ?4, display_hint = ?5, origin_tag = ?6,
                        st_dev = CASE WHEN ?7 != 0 THEN ?7 ELSE st_dev END,
                        st_ino = CASE WHEN ?8 != 0 THEN ?8 ELSE st_ino END,
                        row_rev = row_rev + 1
                    WHERE file_id = ?9;");
                using var delOutStmt = new SqliteStmtScope(db, "DELETE FROM file WHERE file_id = ?1;");

                var dirtySnapshotDirs = new HashSet<string>(PathComparer);
                foreach (var mv in moves)
                {
                    string src = mv.Key.path, dst = mv.Value;
                    SqliteNative.Reset(findStmt.Stmt);
                    SqliteNative.ClearBindings(findStmt.Stmt);
                    SqliteNative.BindText(findStmt.Stmt, 1, src);
                    if (SqliteNative.Step(findStmt.Stmt) != SqliteNative.Row) continue;
                    long fid = SqliteNative.ColumnInt64(findStmt.Stmt, 0);
                    string qqmk = SqliteNative.ColText(findStmt.Stmt, 1);
                    string lk = (dedupe && !string.IsNullOrEmpty(qqmk)) ? ("m:" + qqmk.ToLowerInvariant()) : ("f:" + fid.ToString(CultureInfo.InvariantCulture));
                    affectedKeys.Add(lk);

                    string srcDir = ComputeDirPathMac(src);
                    string dstDir = ComputeDirPathMac(dst);
                    if (!string.IsNullOrEmpty(srcDir)) dirtySnapshotDirs.Add(srcDir);
                    if (!string.IsNullOrEmpty(dstDir)) dirtySnapshotDirs.Add(dstDir);

                    bool inFolder = prefixes.Any(folder => folder.Length > 1 && dst.StartsWith(folder, PathComparison) && (recursive || string.Equals(DirectoryPrefix(Path.GetDirectoryName(dst)), folder, PathComparison)));
                    // Keep file_id intact when updating path so library_image.id and file_analysis/file_payload stay preserved!
                    SqliteNative.Reset(delConfStmt.Stmt);
                    SqliteNative.ClearBindings(delConfStmt.Stmt);
                    SqliteNative.BindText(delConfStmt.Stmt, 1, dst);
                    SqliteNative.BindInt64(delConfStmt.Stmt, 2, fid);
                    SqliteNative.StepDoneOrThrow(db, delConfStmt.Stmt);

                    long dstDev = 0, dstIno = 0;
                    if (PosixFs.TryLStat(dst, out var dstStat, out _) && dstStat.IsRegularFile)
                    {
                        dstDev = dstStat.Dev;
                        dstIno = dstStat.Ino;
                    }
                    SqliteNative.Reset(updStmt.Stmt);
                    SqliteNative.ClearBindings(updStmt.Stmt);
                    SqliteNative.BindText(updStmt.Stmt, 1, dst);
                    SqliteNative.BindText(updStmt.Stmt, 2, dstDir);
                    SqliteNative.BindText(updStmt.Stmt, 3, ComputeRootKindMac(dst));
                    SqliteNative.BindText(updStmt.Stmt, 4, ResolveAccountIdForPath(dst, accounts));
                    SqliteNative.BindInt64(updStmt.Stmt, 5, ComputeDisplayHintMac(dst, mv.Key.mtime));
                    SqliteNative.BindText(updStmt.Stmt, 6, GetOriginTag(dst));
                    SqliteNative.BindInt64(updStmt.Stmt, 7, dstDev);
                    SqliteNative.BindInt64(updStmt.Stmt, 8, dstIno);
                    SqliteNative.BindInt64(updStmt.Stmt, 9, fid);
                    SqliteNative.StepDoneOrThrow(db, updStmt.Stmt);

                    if (inFolder)
                    {
                        mv.Key.path = dst;
                        mv.Key.name = Path.GetFileName(dst);
                        mv.Key.origin_tag = string.Intern(GetOriginTag(dst));
                        mv.Key.display_time = ResolveDisplayTime(mv.Key);
                        InitRecordAccount(mv.Key, accounts);
                    }
                }
                InvalidateDirSnapshotsLocked(db, dirtySnapshotDirs);

                if (!string.IsNullOrEmpty(libKey) && affectedKeys.Count > 0)
                    ReprojectLogicalKeysLocked(db, libKey, roots, accounts, recursive, dedupe, affectedKeys);

                int dedupedCount = 0;
                if (dedupe && !string.IsNullOrEmpty(libKey))
                {
                    int totF = 0, totL = 0;
                    using (var c1 = new SqliteStmtScope(db, "SELECT COUNT(*) FROM library_image WHERE library_key = ?1;"))
                    { SqliteNative.BindText(c1.Stmt, 1, libKey); if (SqliteNative.Step(c1.Stmt) == SqliteNative.Row) totL = SqliteNative.ColumnInt(c1.Stmt, 0); }
                    using (var c2 = new SqliteStmtScope(db, "SELECT COUNT(*) FROM library_image_member m JOIN library_image li ON li.id = m.library_image_id WHERE li.library_key = ?1;"))
                    { SqliteNative.BindText(c2.Stmt, 1, libKey); if (SqliteNative.Step(c2.Stmt) == SqliteNative.Row) totF = SqliteNative.ColumnInt(c2.Stmt, 0); }
                    dedupedCount = Math.Max(0, totF - totL);
                    SetMetaTextLocked(db, "proj_deduped:" + libKey, dedupedCount.ToString(CultureInfo.InvariantCulture));
                }
                BumpMetaCounterLocked(db, "proj_file_ver");
                if (!string.IsNullOrEmpty(libKey))
                    SetMetaTextLocked(db, "proj_file_ver:" + libKey, GetMetaTextLocked(db, "proj_file_ver"));

                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
                InvalidateMacRecordCache();
                if (!string.IsNullOrEmpty(libKey))
                    RefreshLibraryStatsFromSqliteLocked(db, libKey, roots, dedupedCount, curFolder, libKind);
                lock (_stateLock) { _dataVersion++; }
            }
            finally
            {
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }
        }
    }

    private static int SqliteRefreshSourceArchiveMac(bool allowClearMissing = false)
    {
        CaptureLibraryStateSnapshotMac(null, out string libKey, out _, out string curFolder, out string libKind, out var roots);
        if (string.IsNullOrEmpty(libKey)) return 0;
        bool hasArchive = HasSourceArchiveData();
        int changed = 0;
        var candidates = new List<(int Id, long RepFileId, string RepPath, long RepSize, string QqMediaKey, string ContentMd5, bool HadContentMd5, string OldSender, long OldDisplay, long OldChat, long DisplayHint, long Mtime)>();
        var md5s = new List<string>();
        var fileCmd5Updates = new List<(long FileId, string ContentMd5)>();
        var wantMapKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            using (var stmt = new SqliteStmtScope(db, @"
                SELECT li.id, li.rep_file_id, li.rep_path, li.rep_size, li.qq_media_key, li.content_md5,
                       li.sender_qq, li.display_time, li.rep_chat_time, f.display_hint, li.rep_mtime, f.root_kind
                FROM library_image li
                JOIN file f ON f.file_id = li.rep_file_id
                WHERE li.library_key = ?1 AND (li.qq_media_key != '' OR li.content_md5 != '' OR f.root_kind IN ('file', 'dataline') OR (?2 = 1 AND (li.sender_qq != '' OR li.rep_chat_time > 0)));"))
            {
                SqliteNative.BindText(stmt.Stmt, 1, libKey);
                SqliteNative.BindInt(stmt.Stmt, 2, allowClearMissing ? 1 : 0);
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                {
                    int id = SqliteNative.ColumnInt(stmt.Stmt, 0);
                    long repFid = SqliteNative.ColumnInt64(stmt.Stmt, 1);
                    string repPath = SqliteNative.ColText(stmt.Stmt, 2);
                    long repSize = SqliteNative.ColumnInt64(stmt.Stmt, 3);
                    string qmk = SqliteNative.ColText(stmt.Stmt, 4);
                    string cmd5 = SqliteNative.ColText(stmt.Stmt, 5);
                    string oldSender = SqliteNative.ColText(stmt.Stmt, 6);
                    long oldDisplay = SqliteNative.ColumnInt64(stmt.Stmt, 7);
                    long oldChat = SqliteNative.ColumnInt64(stmt.Stmt, 8);
                    long displayHint = SqliteNative.ColumnInt64(stmt.Stmt, 9);
                    long mtime = SqliteNative.ColumnInt64(stmt.Stmt, 10);
                    string rootKind = SqliteNative.ColText(stmt.Stmt, 11);

                    bool hadCmd5 = !string.IsNullOrEmpty(cmd5);
                    if (string.IsNullOrEmpty(qmk) && !hadCmd5 && hasArchive && (rootKind == "file" || rootKind == "dataline" || GetQqRootKind(repPath) != "folder"))
                    {
                        cmd5 = ComputeFileContentMd5(repPath);
                        if (!string.IsNullOrEmpty(cmd5))
                            fileCmd5Updates.Add((repFid, cmd5));
                    }
                    if (qmk.Length == 32) md5s.Add(qmk);
                    else if (cmd5.Length == 32) md5s.Add(cmd5);
                    if (allowClearMissing && !string.IsNullOrEmpty(repPath))
                    {
                        foreach (string k in BuildWantKeysForPaths(new[] { repPath })) wantMapKeys.Add(k);
                    }
                    candidates.Add((id, repFid, repPath, repSize, qmk, cmd5, hadCmd5, oldSender, oldDisplay, oldChat, displayHint, mtime));
                }
            }
            Dictionary<string, string> qqMap = allowClearMissing && wantMapKeys.Count > 0
                ? SqliteLoadQqMapForKeysLocked(db, CollectQqMapCandidates(roots), wantMapKeys, out _)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var emptyChunks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var updates = new List<(int Id, long RepFileId, string NewSender, long NewDisplay, long NewChat, string ContentMd5)>();
            var distinctMd5s = md5s.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var fetchedSources = SqliteQuerySourcesForMd5sLocked(db, distinctMd5s, out int archGen, out bool srcFailed);
            lock (_srcLock)
            {
                MergeFetchedSourcesIntoMemLocked(fetchedSources, distinctMd5s, archGen, allowClearMissing, srcFailed);
                foreach (var c in candidates)
                {
                    bool cmd5Added = !c.HadContentMd5 && !string.IsNullOrEmpty(c.ContentMd5);
                    if (TryGetPrimarySourceForRecordLocked(c.QqMediaKey, c.ContentMd5, c.RepSize, c.RepPath, out Sighting s))
                    {
                        string newQq = s.Qq.ToString(CultureInfo.InvariantCulture);
                        long newChat = PrimarySightingChatTimeTicks(s);
                        long newDisplay = IsValidChatTimeTicks(newChat) ? newChat : (c.DisplayHint > 0 ? c.DisplayHint : c.Mtime);
                        if (newQq != c.OldSender || newDisplay != c.OldDisplay || newChat != c.OldChat || cmd5Added)
                            updates.Add((c.Id, c.RepFileId, newQq, newDisplay, newChat, c.ContentMd5));
                    }
                    else if (allowClearMissing)
                    {
                        string mapped = ResolveSenderQq(c.RepPath, emptyChunks, qqMap);
                        long newDisplay = c.DisplayHint > 0 ? c.DisplayHint : c.Mtime;
                        if (mapped != c.OldSender || newDisplay != c.OldDisplay || c.OldChat != 0 || cmd5Added)
                            updates.Add((c.Id, c.RepFileId, mapped, newDisplay, 0, c.ContentMd5));
                    }
                    else if (cmd5Added)
                    {
                        updates.Add((c.Id, c.RepFileId, c.OldSender, c.OldDisplay, c.OldChat, c.ContentMd5));
                    }
                }
            }

            if (updates.Count > 0 || fileCmd5Updates.Count > 0)
            {
                SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
                bool committed = false;
                try
                {
                    PersistContentMd5UpdatesLocked(db, fileCmd5Updates);
                    if (updates.Count > 0)
                    {
                        using var updStmt = new SqliteStmtScope(db,
                            "UPDATE library_image SET sender_qq = ?1, display_time = ?2, rep_chat_time = ?3, content_md5 = ?4 WHERE id = ?5;");
                        using var fileStmt = new SqliteStmtScope(db,
                            "UPDATE file SET sender_qq = ?1, chat_time = ?2, row_rev = row_rev + 1 WHERE file_id = ?3;");
                        foreach (var u in updates)
                        {
                            SqliteNative.Reset(updStmt.Stmt);
                            SqliteNative.ClearBindings(updStmt.Stmt);
                            SqliteNative.BindText(updStmt.Stmt, 1, u.NewSender);
                            SqliteNative.BindInt64(updStmt.Stmt, 2, u.NewDisplay);
                            SqliteNative.BindInt64(updStmt.Stmt, 3, u.NewChat);
                            SqliteNative.BindText(updStmt.Stmt, 4, u.ContentMd5 ?? "");
                            SqliteNative.BindInt(updStmt.Stmt, 5, u.Id);
                            SqliteNative.StepDoneOrThrow(db, updStmt.Stmt);

                            SqliteNative.Reset(fileStmt.Stmt);
                            SqliteNative.ClearBindings(fileStmt.Stmt);
                            SqliteNative.BindText(fileStmt.Stmt, 1, u.NewSender);
                            SqliteNative.BindInt64(fileStmt.Stmt, 2, u.NewChat);
                            SqliteNative.BindInt64(fileStmt.Stmt, 3, u.RepFileId);
                            SqliteNative.StepDoneOrThrow(db, fileStmt.Stmt);
                        }
                    }
                    SetMetaTextLocked(db, "proj_sources_sig:" + libKey, srcFailed ? "" : GetExternalSourcesSigMac(roots));
                    SqliteNative.ExecOrThrow(db, "COMMIT;");
                    committed = true;
                    changed = updates.Count;
                    InvalidateMacRecordCache();
                }
                finally
                {
                    if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
                }
            }
            else
            {
                SetMetaTextLocked(db, "proj_sources_sig:" + libKey, srcFailed ? "" : GetExternalSourcesSigMac(roots));
            }
            int.TryParse(GetMetaTextLocked(db, "proj_deduped:" + libKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out int dedupedCount);
            RefreshLibraryStatsFromSqliteLocked(db, libKey, roots, dedupedCount, curFolder, libKind);
        }
        if (changed > 0) lock (_stateLock) { _dataVersion++; }
        return changed;
    }

    private static int SqliteRefreshQqMapMac()
    {
        CaptureLibraryStateSnapshotMac(null, out string libKey, out _, out string curFolder, out string libKind, out var roots);
        if (string.IsNullOrEmpty(libKey)) return 0;
        var paths = new List<(int Id, long FileId, string Path, string OldQq, string Md5, List<string> MemberPaths)>();
        var byId = new Dictionary<int, List<string>>();
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            using (var mStmt = new SqliteStmtScope(db, @"
                SELECT m.library_image_id, f.path
                FROM library_image_member m
                JOIN library_image li ON li.id = m.library_image_id
                JOIN file f ON f.file_id = m.file_id
                WHERE li.library_key = ?1;"))
            {
                SqliteNative.BindText(mStmt.Stmt, 1, libKey);
                while (SqliteNative.Step(mStmt.Stmt) == SqliteNative.Row)
                {
                    int lid = SqliteNative.ColumnInt(mStmt.Stmt, 0);
                    if (!byId.TryGetValue(lid, out var ml)) byId[lid] = ml = new List<string>();
                    ml.Add(SqliteNative.ColText(mStmt.Stmt, 1));
                }
            }
            using var stmt = new SqliteStmtScope(db,
                "SELECT id, rep_file_id, rep_path, sender_qq, qq_media_key FROM library_image WHERE library_key = ?1;");
            SqliteNative.BindText(stmt.Stmt, 1, libKey);
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                int lid = SqliteNative.ColumnInt(stmt.Stmt, 0);
                string repP = SqliteNative.ColText(stmt.Stmt, 2);
                paths.Add((
                    lid,
                    SqliteNative.ColumnInt64(stmt.Stmt, 1),
                    repP,
                    SqliteNative.ColText(stmt.Stmt, 3),
                    SqliteNative.ColText(stmt.Stmt, 4),
                    byId.TryGetValue(lid, out var ml) ? ml : new List<string> { repP }
                ));
            }
        }
        if (paths.Count == 0) return 0;
        var wantKeys = BuildWantKeysForPaths(paths.SelectMany(p => p.MemberPaths));
        var qqMap = LoadQqMapForKeys(roots, wantKeys, out bool qqMapFailed);
        if (qqMap.Count == 0) return 0;

        var md5s = paths.Where(p => !string.IsNullOrEmpty(p.Md5) && p.Md5.Length == 32).Select(p => p.Md5).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int archGen = 0; bool srcFailed = false;
        var fetchedSources = md5s.Count > 0 ? SqliteQuerySourcesForMd5sMac(md5s, out archGen, out srcFailed) : new Dictionary<string, List<Sighting>>();
        if (md5s.Count == 0) { archGen = 0; srcFailed = false; }

        var emptyChunks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var updates = new List<(int Id, long FileId, string Qq)>();
        lock (_srcLock)
        {
            if (md5s.Count > 0)
                MergeFetchedSourcesIntoMemLocked(fetchedSources, md5s, archGen, false, srcFailed);
            else
                EnsureDirectoriesLoadedLocked();
            foreach (var item in paths)
            {
                if (!string.IsNullOrEmpty(item.Md5) && _srcByMd5.TryGetValue(item.Md5, out var sl) && sl.Count > 0) continue;
                string mapped = ResolveSenderQq(item.Path, emptyChunks, qqMap);
                if (string.IsNullOrEmpty(mapped))
                {
                    for (int i = 0; i < item.MemberPaths.Count; i++)
                    {
                        mapped = ResolveSenderQq(item.MemberPaths[i], emptyChunks, qqMap);
                        if (!string.IsNullOrEmpty(mapped)) break;
                    }
                }
                if (!string.IsNullOrEmpty(mapped) && mapped != item.OldQq)
                    updates.Add((item.Id, item.FileId, mapped));
            }
        }
        if (updates.Count == 0) return 0;

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            try
            {
                using var fStmt = new SqliteStmtScope(db, "UPDATE file SET sender_qq = ?1, row_rev = row_rev + 1 WHERE file_id = ?2;");
                using var lStmt = new SqliteStmtScope(db, "UPDATE library_image SET sender_qq = ?1 WHERE id = ?2;");
                foreach (var u in updates)
                {
                    SqliteNative.Reset(fStmt.Stmt); SqliteNative.ClearBindings(fStmt.Stmt);
                    SqliteNative.BindText(fStmt.Stmt, 1, u.Qq); SqliteNative.BindInt64(fStmt.Stmt, 2, u.FileId);
                    SqliteNative.StepDoneOrThrow(db, fStmt.Stmt);

                    SqliteNative.Reset(lStmt.Stmt); SqliteNative.ClearBindings(lStmt.Stmt);
                    SqliteNative.BindText(lStmt.Stmt, 1, u.Qq); SqliteNative.BindInt(lStmt.Stmt, 2, u.Id);
                    SqliteNative.StepDoneOrThrow(db, lStmt.Stmt);
                }
                SetMetaTextLocked(db, "proj_sources_sig:" + libKey, (qqMapFailed || srcFailed) ? "" : GetExternalSourcesSigMac(roots));
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
                InvalidateMacRecordCache();
                int.TryParse(GetMetaTextLocked(db, "proj_deduped:" + libKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out int dedupedCount);
                RefreshLibraryStatsFromSqliteLocked(db, libKey, roots, dedupedCount, curFolder, libKind);
            }
            finally
            {
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }
        }
        lock (_stateLock) { _dataVersion++; }
        return updates.Count;
    }

    // ---------- Analysis Persistence (Tomato, Anim, Sim) ----------
    private static int SqliteGetTomatoStateMac(ImageRecord r)
    {
        if (r == null || r.origin_tag == "drop" || string.IsNullOrEmpty(r.path)) return -1;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            string sql = r._fileId > 0
                ? "SELECT tomato_state, tomato_dir, tomato_src_path FROM file_analysis WHERE file_id = ?1 AND mtime = ?2 AND size = ?3 LIMIT 1;"
                : "SELECT fa.tomato_state, fa.tomato_dir, fa.tomato_src_path FROM file_analysis fa JOIN file f ON f.file_id = fa.file_id WHERE f.path = ?1 AND fa.mtime = ?2 AND fa.size = ?3 LIMIT 1;";
            using var stmt = new SqliteStmtScope(db, sql);
            if (r._fileId > 0) SqliteNative.BindInt64(stmt.Stmt, 1, r._fileId);
            else SqliteNative.BindText(stmt.Stmt, 1, r.path);
            SqliteNative.BindInt64(stmt.Stmt, 2, r.mtime);
            SqliteNative.BindInt64(stmt.Stmt, 3, r.size);
            if (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                int st = SqliteNative.ColumnInt(stmt.Stmt, 0);
                if (st == 1)
                {
                    r._isTomato = true;
                    r._tomatoDir = SqliteNative.ColumnInt(stmt.Stmt, 1);
                    r._tomatoSrcPath = SqliteNative.ColText(stmt.Stmt, 2);
                }
                else r._isTomato = false;
                return st;
            }
        }
        return -1;
    }

    private static bool SqliteTryGetTomatoSrcMac(ImageRecord r, out int dir, out string srcPath)
    {
        dir = 0; srcPath = "";
        if (r == null || string.IsNullOrEmpty(r.path)) return false;
        if (r._tomatoDir == 1 || r._tomatoDir == 2)
        {
            dir = r._tomatoDir; srcPath = r._tomatoSrcPath ?? "";
            return true;
        }
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            string sql = r._fileId > 0
                ? "SELECT tomato_state, tomato_dir, tomato_src_path FROM file_analysis WHERE file_id = ?1 AND mtime = ?2 AND size = ?3 LIMIT 1;"
                : "SELECT fa.tomato_state, fa.tomato_dir, fa.tomato_src_path FROM file_analysis fa JOIN file f ON f.file_id = fa.file_id WHERE f.path = ?1 AND fa.mtime = ?2 AND fa.size = ?3 LIMIT 1;";
            using var stmt = new SqliteStmtScope(db, sql);
            if (r._fileId > 0) SqliteNative.BindInt64(stmt.Stmt, 1, r._fileId);
            else SqliteNative.BindText(stmt.Stmt, 1, r.path);
            SqliteNative.BindInt64(stmt.Stmt, 2, r.mtime);
            SqliteNative.BindInt64(stmt.Stmt, 3, r.size);
            if (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row && SqliteNative.ColumnInt(stmt.Stmt, 0) == 1)
            {
                int d = SqliteNative.ColumnInt(stmt.Stmt, 1);
                if (d == 1 || d == 2)
                {
                    dir = d;
                    srcPath = SqliteNative.ColText(stmt.Stmt, 2);
                    r._tomatoDir = dir;
                    r._tomatoSrcPath = srcPath;
                    return true;
                }
            }
        }
        return false;
    }

    private static void InvalidateTomatoMetaForChangedPathsLocked(
        IntPtr db, IEnumerable<string> changedPaths, bool dedupe, HashSet<string> affectedKeys)
    {
        if (changedPaths == null) return;
        var seen = new HashSet<string>(PathComparer);
        var toReset = new List<(long FileId, string Path, long Mtime, long Size, string QqMediaKey)>();
        using (var qStmt = new SqliteStmtScope(db, @"
            SELECT f.file_id, f.path, f.mtime, f.size, f.qq_media_key
            FROM file_analysis fa
            JOIN file f ON f.file_id = fa.file_id
            WHERE fa.tomato_src_path = ?1;"))
        {
            foreach (string p in changedPaths)
            {
                if (string.IsNullOrEmpty(p) || !seen.Add(p)) continue;
                SqliteNative.Reset(qStmt.Stmt);
                SqliteNative.ClearBindings(qStmt.Stmt);
                SqliteNative.BindText(qStmt.Stmt, 1, p);
                while (SqliteNative.Step(qStmt.Stmt) == SqliteNative.Row)
                {
                    toReset.Add((
                        SqliteNative.ColumnInt64(qStmt.Stmt, 0),
                        SqliteNative.ColText(qStmt.Stmt, 1),
                        SqliteNative.ColumnInt64(qStmt.Stmt, 2),
                        SqliteNative.ColumnInt64(qStmt.Stmt, 3),
                        SqliteNative.ColText(qStmt.Stmt, 4)
                    ));
                }
            }
        }
        if (toReset.Count == 0) return;
        using var updStmt = new SqliteStmtScope(db, @"
            UPDATE file_analysis
            SET tomato_meta_state = -1,
                tomato_meta_src_mtime = 0,
                tomato_meta_src_size = 0,
                tomato_meta_model_ver = 0,
                tomato_meta_src = '',
                tomato_meta_model = '',
                tomato_meta_family = '',
                tomato_meta_prompt = '',
                prm_state = -1,
                prm_gen = NULL,
                prm_gen_ver = 0
            WHERE file_id = ?1;");
        foreach (var row in toReset)
        {
            SqliteNative.Reset(updStmt.Stmt);
            SqliteNative.ClearBindings(updStmt.Stmt);
            SqliteNative.BindInt64(updStmt.Stmt, 1, row.FileId);
            SqliteNative.StepDoneOrThrow(db, updStmt.Stmt);
            ForgetTomatoPng(PathKey(row.Path) + "|" + row.Mtime + "|" + row.Size);
            try
            {
                string tp = GetThumbPath(new ImageRecord { path = row.Path, mtime = row.Mtime, size = row.Size }, "|tomato");
                if (File.Exists(tp)) File.Delete(tp);
            }
            catch { }
            if (affectedKeys != null)
            {
                string lk = (dedupe && !string.IsNullOrEmpty(row.QqMediaKey))
                    ? ("m:" + row.QqMediaKey.ToLowerInvariant())
                    : ("f:" + row.FileId.ToString(CultureInfo.InvariantCulture));
                affectedKeys.Add(lk);
            }
        }
    }

    private static void HydrateTomatoMetaFromTsvOnceLocked(IntPtr db)
    {
        if (HasMetaFlagLocked(db, "tomato_meta_tsv_hydrated")) return;
        if (!File.Exists(TomatoMetaPath))
        {
            SetMetaTextLocked(db, "tomato_meta_tsv_hydrated", "1");
            return;
        }
        try
        {
            var entries = new Dictionary<string, (int Mv, string Src, string Mdl, string Pr)>(StringComparer.Ordinal);
            foreach (string rawLine in File.ReadLines(TomatoMetaPath, Encoding.UTF8))
            {
                string line = rawLine.Length > 0 && rawLine[0] == '\uFEFF' ? rawLine.Substring(1) : rawLine;
                var f = line.Split('\t');
                if (f.Length < 5 || f[0].Length == 0) continue;
                if (!int.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mv)) continue;
                entries[f[0]] = (mv, f[2] ?? "", TomatoUnesc(f[3]), TomatoUnesc(f[4]));
            }
            if (entries.Count > 0)
            {
                SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
                bool committed = false;
                try
                {
                    using var qStmt = new SqliteStmtScope(db, @"
                        SELECT fa.file_id, f.path, f.mtime, f.size, fa.tomato_src_path
                        FROM file_analysis fa
                        JOIN file f ON f.file_id = fa.file_id
                        WHERE fa.tomato_state = 1 AND fa.tomato_meta_state = -1;");
                    using var upStmt = new SqliteStmtScope(db, @"
                        UPDATE file_analysis
                        SET tomato_meta_state = ?2,
                            tomato_meta_src_mtime = ?3,
                            tomato_meta_src_size = ?4,
                            tomato_meta_model_ver = ?5,
                            tomato_meta_src = ?6,
                            tomato_meta_model = ?7,
                            tomato_meta_family = ?8,
                            tomato_meta_prompt = ?9
                        WHERE file_id = ?1;");
                    var matches = new List<(long Fid, int State, long SrcMtime, long SrcSize, int Mv, string Src, string Mdl, string Fam, string Pr)>();
                    while (SqliteNative.Step(qStmt.Stmt) == SqliteNative.Row)
                    {
                        long fid = SqliteNative.ColumnInt64(qStmt.Stmt, 0);
                        string fpath = SqliteNative.ColText(qStmt.Stmt, 1);
                        long fmtime = SqliteNative.ColumnInt64(qStmt.Stmt, 2);
                        long fsize = SqliteNative.ColumnInt64(qStmt.Stmt, 3);
                        string tsrc = SqliteNative.ColText(qStmt.Stmt, 4);
                        string key = PathKey(fpath) + "|" + fmtime + "|" + fsize;
                        if (!entries.TryGetValue(key, out var e)) continue;
                        long sm = fmtime, ss = fsize;
                        if (!string.IsNullOrEmpty(tsrc))
                        {
                            if (!PosixFs.TryLStat(tsrc, out var st, out _) || !st.IsRegularFile) continue;
                            sm = st.MtimeTicks; ss = st.Size;
                        }
                        bool hasMeta = !string.IsNullOrEmpty(e.Src) && e.Src != "none";
                        string fam = hasMeta && !string.IsNullOrEmpty(e.Mdl) ? ComputeFamilyMac(e.Src, e.Mdl) : "";
                        matches.Add((fid, hasMeta ? 1 : 0, sm, ss, e.Mv, hasMeta ? e.Src : "", hasMeta ? e.Mdl : "", fam, hasMeta ? e.Pr : ""));
                    }
                    foreach (var m in matches)
                    {
                        SqliteNative.Reset(upStmt.Stmt);
                        SqliteNative.ClearBindings(upStmt.Stmt);
                        SqliteNative.BindInt64(upStmt.Stmt, 1, m.Fid);
                        SqliteNative.BindInt(upStmt.Stmt, 2, m.State);
                        SqliteNative.BindInt64(upStmt.Stmt, 3, m.SrcMtime);
                        SqliteNative.BindInt64(upStmt.Stmt, 4, m.SrcSize);
                        SqliteNative.BindInt(upStmt.Stmt, 5, m.Mv);
                        SqliteNative.BindText(upStmt.Stmt, 6, m.Src);
                        SqliteNative.BindText(upStmt.Stmt, 7, m.Mdl);
                        SqliteNative.BindText(upStmt.Stmt, 8, m.Fam);
                        SqliteNative.BindText(upStmt.Stmt, 9, m.Pr);
                        SqliteNative.StepDoneOrThrow(db, upStmt.Stmt);
                    }
                    SetMetaTextLocked(db, "tomato_meta_tsv_hydrated", "1");
                    SqliteNative.ExecOrThrow(db, "COMMIT;");
                    committed = true;
                }
                finally
                {
                    if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
                }
            }
            else
            {
                SetMetaTextLocked(db, "tomato_meta_tsv_hydrated", "1");
            }
        }
        catch (Exception ex)
        {
            LogWarn("导入混淆图参数索引失败：" + ex.Message);
        }
    }

    private static void SqliteSaveTomatoMetaMac(ImageRecord r, MetaResult meta, string tomatoSrcPath, long srcMtime, long srcSize)
    {
        if (r == null || string.IsNullOrEmpty(r.path) || meta == null) return;
        CaptureLibraryStateSnapshotMac(null, out string libKey, out _, out string curFolder, out string libKind, out var roots);
        bool hasMeta = !string.IsNullOrEmpty(meta.Source) && meta.Source != "none";
        string tmSrc = hasMeta ? meta.Source : "";
        string tmModel = hasMeta ? (meta.Model ?? "") : "";
        string tmFam = hasMeta && tmModel.Length > 0 ? ComputeFamilyMac(tmSrc, tmModel) : "";
        string tmPrompt = hasMeta ? (meta.Prompt ?? "") : "";
        bool overlayChanged = false;

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            long fileId = r._fileId;
            string rawSrc = "none";
            long dbMtime = 0, dbSize = 0;
            using (var fStmt = new SqliteStmtScope(db, fileId > 0
                ? "SELECT file_id, mtime, size, source FROM file WHERE file_id = ?1 LIMIT 1;"
                : "SELECT file_id, mtime, size, source FROM file WHERE path = ?1 LIMIT 1;"))
            {
                if (fileId > 0) SqliteNative.BindInt64(fStmt.Stmt, 1, fileId);
                else SqliteNative.BindText(fStmt.Stmt, 1, r.path);
                if (SqliteNative.Step(fStmt.Stmt) == SqliteNative.Row)
                {
                    fileId = SqliteNative.ColumnInt64(fStmt.Stmt, 0);
                    dbMtime = SqliteNative.ColumnInt64(fStmt.Stmt, 1);
                    dbSize = SqliteNative.ColumnInt64(fStmt.Stmt, 2);
                    rawSrc = SqliteNative.ColText(fStmt.Stmt, 3);
                    if (string.IsNullOrEmpty(rawSrc)) rawSrc = "none";
                }
                else return;
            }
            if (dbMtime != r.mtime || dbSize != r.size) return;

            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            try
            {
                using (var upFa = new SqliteStmtScope(db, @"
                    INSERT INTO file_analysis(
                        file_id, mtime, size, tomato_state,
                        tomato_meta_state, tomato_meta_src_mtime, tomato_meta_src_size, tomato_meta_model_ver,
                        tomato_meta_src, tomato_meta_model, tomato_meta_family, tomato_meta_prompt
                    ) VALUES (?1, ?2, ?3, 1, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)
                    ON CONFLICT(file_id) DO UPDATE SET
                        mtime = excluded.mtime, size = excluded.size,
                        tomato_meta_state = excluded.tomato_meta_state,
                        tomato_meta_src_mtime = excluded.tomato_meta_src_mtime,
                        tomato_meta_src_size = excluded.tomato_meta_src_size,
                        tomato_meta_model_ver = excluded.tomato_meta_model_ver,
                        tomato_meta_src = excluded.tomato_meta_src,
                        tomato_meta_model = excluded.tomato_meta_model,
                        tomato_meta_family = excluded.tomato_meta_family,
                        tomato_meta_prompt = excluded.tomato_meta_prompt,
                        prm_state = CASE WHEN excluded.tomato_meta_state = 1 THEN -1 ELSE file_analysis.prm_state END,
                        prm_gen = CASE WHEN excluded.tomato_meta_state = 1 THEN NULL ELSE file_analysis.prm_gen END,
                        prm_gen_ver = CASE WHEN excluded.tomato_meta_state = 1 THEN 0 ELSE file_analysis.prm_gen_ver END;"))
                {
                    SqliteNative.BindInt64(upFa.Stmt, 1, fileId);
                    SqliteNative.BindInt64(upFa.Stmt, 2, r.mtime);
                    SqliteNative.BindInt64(upFa.Stmt, 3, r.size);
                    SqliteNative.BindInt(upFa.Stmt, 4, hasMeta ? 1 : 0);
                    SqliteNative.BindInt64(upFa.Stmt, 5, srcMtime);
                    SqliteNative.BindInt64(upFa.Stmt, 6, srcSize);
                    SqliteNative.BindInt(upFa.Stmt, 7, CurrentModelVer);
                    SqliteNative.BindText(upFa.Stmt, 8, tmSrc);
                    SqliteNative.BindText(upFa.Stmt, 9, tmModel);
                    SqliteNative.BindText(upFa.Stmt, 10, tmFam);
                    SqliteNative.BindText(upFa.Stmt, 11, tmPrompt);
                    SqliteNative.StepDoneOrThrow(db, upFa.Stmt);
                }

                // Layer 1 (file.source != 'none') always wins over Layer 2 (Tomato embedded metadata).
                ulong tmPkey = hasMeta
                    ? (tmPrompt.Length > 0 ? PromptKeyOf(BuildSearchLower(tmPrompt, out int tmNeg), tmNeg) : 1UL)
                    : 1UL;
                if (rawSrc == "none")
                {
                    using var upLib = new SqliteStmtScope(db, @"
                        UPDATE library_image
                        SET source = ?1, model = ?2, family = ?3, has_tomato_meta = ?4,
                            prompt_key = ?8,
                            ph_ver = 0, prm_gen = NULL, prm_gen_ver = 0
                        WHERE rep_file_id = ?5 AND rep_mtime = ?6 AND rep_size = ?7;");
                    SqliteNative.BindText(upLib.Stmt, 1, hasMeta ? tmSrc : "none");
                    SqliteNative.BindText(upLib.Stmt, 2, hasMeta ? tmModel : "");
                    SqliteNative.BindText(upLib.Stmt, 3, hasMeta ? tmFam : "");
                    SqliteNative.BindInt(upLib.Stmt, 4, hasMeta ? 1 : 0);
                    SqliteNative.BindInt64(upLib.Stmt, 5, fileId);
                    SqliteNative.BindInt64(upLib.Stmt, 6, r.mtime);
                    SqliteNative.BindInt64(upLib.Stmt, 7, r.size);
                    SqliteNative.BindInt64(upLib.Stmt, 8, unchecked((long)tmPkey));
                    SqliteNative.StepDoneOrThrow(db, upLib.Stmt);
                    overlayChanged = hasMeta || r.tomatoMeta;
                }

                if (overlayChanged)
                {
                    BumpMetaCounterLocked(db, "proj_file_ver");
                    if (!string.IsNullOrEmpty(libKey))
                        SetMetaTextLocked(db, "proj_file_ver:" + libKey, GetMetaTextLocked(db, "proj_file_ver"));
                }
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
            }
            finally
            {
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }

            if (overlayChanged)
            {
                if (rawSrc == "none")
                {
                    r.source = hasMeta ? string.Intern(tmSrc) : "none";
                    r.model = hasMeta ? tmModel : "";
                    r.prompt = hasMeta ? tmPrompt : "";
                    r.tomatoMeta = hasMeta;
                    r._promptKey = hasMeta
                        ? (tmPrompt.Length > 0 ? PromptKeyOf(BuildSearchLower(tmPrompt, out int tmNeg2), tmNeg2) : 1UL)
                        : 1UL;
                    r.prompt_lower = null;
                    r.model_lower = null;
                    r._payloadLoaded = false;
                }
                InvalidateMacRecordCache();
                if (!string.IsNullOrEmpty(libKey))
                {
                    int.TryParse(GetMetaTextLocked(db, "proj_deduped:" + libKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out int deduped);
                    RefreshLibraryStatsFromSqliteLocked(db, libKey, roots, deduped, curFolder, libKind);
                }
            }
        }
        if (overlayChanged)
        {
            lock (_tomatoLock) { _tomatoVersion++; }
            lock (_stateLock) { _dataVersion++; }
            _simGlobalDirty = _simGlobalMust = true;
            ScheduleSameView(150);
            if (hasMeta) SchedulePrmIndex(1000);
        }
    }

    private static List<ImageRecord> SqliteFetchTomatoMetaBackfillBatchMac(int limit, HashSet<long> transientSkips)
    {
        var list = new List<ImageRecord>();
        string libKey = GetCurrentLibraryKeyMac();
        if (string.IsNullOrEmpty(libKey)) return list;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            HydrateTomatoMetaFromTsvOnceLocked(db);
            using var stmt = new SqliteStmtScope(db, @"
                SELECT li.id, li.rep_file_id, li.rep_path, li.rep_mtime, li.rep_size, li.display_time, li.rep_chat_time,
                       li.source, li.model, li.family, li.origin_tag, li.sender_qq, li.qq_media_key,
                       li.is_tomato, li.anim_kind, li.accounts_csv,
                       fa.tomato_dir, fa.tomato_src_path
                FROM library_image li
                JOIN file f ON f.file_id = li.rep_file_id
                JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
                WHERE li.library_key = ?1
                  AND fa.tomato_state = 1
                  AND f.source = 'none'
                  AND (
                      fa.tomato_meta_state = -1
                      OR fa.tomato_meta_model_ver != ?2
                      OR (fa.tomato_meta_state = 1 AND li.has_tomato_meta = 0)
                  )
                ORDER BY li.display_time DESC, li.id DESC
                LIMIT ?3;");
            SqliteNative.BindText(stmt.Stmt, 1, libKey);
            SqliteNative.BindInt(stmt.Stmt, 2, CurrentModelVer);
            SqliteNative.BindInt(stmt.Stmt, 3, limit + (transientSkips?.Count ?? 0));
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                var rec = HydrateRecordFromLibRow(stmt.Stmt, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
                if (transientSkips != null && transientSkips.Contains(rec._fileId)) continue;
                rec._isTomato = true;
                rec._tomatoDir = SqliteNative.ColumnInt(stmt.Stmt, 16);
                rec._tomatoSrcPath = SqliteNative.ColText(stmt.Stmt, 17);
                list.Add(rec);
                if (list.Count >= limit) break;
            }
        }
        return list;
    }

    private static Dictionary<string, object> TomatoItemJsonMac(ImageRecord r)
    {
        if (r == null) return null;
        EnsureRecordPayloadLoadedMac(r);
        var starSnap = GetStarKeysSnapshot();
        Dictionary<string, string> acctLabels;
        lock (_stateLock)
        {
            acctLabels = new Dictionary<string, string>(_currentAccounts.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var a in _currentAccounts) if (!string.IsNullOrEmpty(a.Id) && !acctLabels.ContainsKey(a.Id)) acctLabels[a.Id] = a.Label;
        }
        string md5 = !string.IsNullOrEmpty(r.md5) ? r.md5 : r.content_md5;
        Dictionary<string, List<Sighting>> fetched = null;
        int archGen = 0; bool srcFailed = false;
        if (!string.IsNullOrEmpty(md5) && md5.Length == 32)
            fetched = SqliteQuerySourcesForMd5sMac(new[] { md5 }, out archGen, out srcFailed);
        bool isTom = IsTomatoRecord(r);
        lock (_srcLock)
        {
            if (fetched != null) MergeFetchedSourcesIntoMemLocked(fetched, new[] { md5 }, archGen, false, srcFailed);
            HydrateSourceDisplayFieldsLocked(r);
            return ItemJsonWithPreviewLocked(r, starSnap, acctLabels, PromptPreview(r.prompt), (r.prompt ?? "").Length, isTom);
        }
    }

    private static void SqliteRecordTomatoResultMac(ImageRecord r, bool isTomato, int dir, string srcPath, bool stateChanged)
    {
        if (r == null || string.IsNullOrEmpty(r.path)) return;
        CaptureLibraryStateSnapshotMac(null, out string libKey, out _, out string curFolder, out string libKind, out var roots);
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            long fileId = r._fileId;
            string rawSrc = "none", rawModel = "", rawFamily = "";
            long rawPromptKey = 1;
            using (var fStmt = new SqliteStmtScope(db, fileId > 0
                ? "SELECT f.file_id, f.source, f.model, f.family, COALESCE(fp.prompt_key, 1) FROM file f LEFT JOIN file_payload fp ON fp.file_id = f.file_id WHERE f.file_id = ?1 LIMIT 1;"
                : "SELECT f.file_id, f.source, f.model, f.family, COALESCE(fp.prompt_key, 1) FROM file f LEFT JOIN file_payload fp ON fp.file_id = f.file_id WHERE f.path = ?1 LIMIT 1;"))
            {
                if (fileId > 0) SqliteNative.BindInt64(fStmt.Stmt, 1, fileId);
                else SqliteNative.BindText(fStmt.Stmt, 1, r.path);
                if (SqliteNative.Step(fStmt.Stmt) == SqliteNative.Row)
                {
                    fileId = SqliteNative.ColumnInt64(fStmt.Stmt, 0);
                    rawSrc = SqliteNative.ColText(fStmt.Stmt, 1);
                    if (string.IsNullOrEmpty(rawSrc)) rawSrc = "none";
                    rawModel = SqliteNative.ColText(fStmt.Stmt, 2);
                    rawFamily = SqliteNative.ColText(fStmt.Stmt, 3);
                    rawPromptKey = rawSrc == "none" ? 1 : SqliteNative.ColumnInt64(fStmt.Stmt, 4);
                }
            }
            if (fileId <= 0) return;

            string normSrcPath = isTomato ? (srcPath ?? "") : "";
            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            try
            {
                if (isTomato)
                {
                    using var upFa = new SqliteStmtScope(db, @"
                        INSERT INTO file_analysis(file_id, mtime, size, tomato_state, tomato_dir, tomato_src_path)
                        VALUES (?1, ?2, ?3, 1, ?4, ?5)
                        ON CONFLICT(file_id) DO UPDATE SET
                            mtime = excluded.mtime, size = excluded.size,
                            tomato_state = 1,
                            tomato_dir = excluded.tomato_dir,
                            tomato_src_path = excluded.tomato_src_path,
                            tomato_meta_state = CASE
                                WHEN file_analysis.tomato_dir != excluded.tomato_dir
                                  OR file_analysis.tomato_src_path != excluded.tomato_src_path
                                  OR file_analysis.tomato_state != 1 THEN -1
                                ELSE file_analysis.tomato_meta_state
                            END;");
                    SqliteNative.BindInt64(upFa.Stmt, 1, fileId);
                    SqliteNative.BindInt64(upFa.Stmt, 2, r.mtime);
                    SqliteNative.BindInt64(upFa.Stmt, 3, r.size);
                    SqliteNative.BindInt(upFa.Stmt, 4, dir);
                    SqliteNative.BindText(upFa.Stmt, 5, normSrcPath);
                    SqliteNative.StepDoneOrThrow(db, upFa.Stmt);

                    using var upLib = new SqliteStmtScope(db,
                        "UPDATE library_image SET is_tomato = 1 WHERE rep_file_id = ?1 AND rep_mtime = ?2 AND rep_size = ?3;");
                    SqliteNative.BindInt64(upLib.Stmt, 1, fileId);
                    SqliteNative.BindInt64(upLib.Stmt, 2, r.mtime);
                    SqliteNative.BindInt64(upLib.Stmt, 3, r.size);
                    SqliteNative.StepDoneOrThrow(db, upLib.Stmt);
                }
                else
                {
                    using var upFa = new SqliteStmtScope(db, @"
                        INSERT INTO file_analysis(
                            file_id, mtime, size, tomato_state, tomato_dir, tomato_src_path,
                            tomato_meta_state, tomato_meta_src_mtime, tomato_meta_src_size, tomato_meta_model_ver,
                            tomato_meta_src, tomato_meta_model, tomato_meta_family, tomato_meta_prompt
                        ) VALUES (?1, ?2, ?3, 0, 0, '', -1, 0, 0, 0, '', '', '', '')
                        ON CONFLICT(file_id) DO UPDATE SET
                            mtime = excluded.mtime, size = excluded.size,
                            tomato_state = 0, tomato_dir = 0, tomato_src_path = '',
                            tomato_meta_state = -1, tomato_meta_src_mtime = 0, tomato_meta_src_size = 0,
                            tomato_meta_model_ver = 0, tomato_meta_src = '', tomato_meta_model = '',
                            tomato_meta_family = '', tomato_meta_prompt = '',
                            prm_state = CASE WHEN file_analysis.tomato_meta_state = 1 THEN -1 ELSE file_analysis.prm_state END,
                            prm_gen = CASE WHEN file_analysis.tomato_meta_state = 1 THEN NULL ELSE file_analysis.prm_gen END,
                            prm_gen_ver = CASE WHEN file_analysis.tomato_meta_state = 1 THEN 0 ELSE file_analysis.prm_gen_ver END;");
                    SqliteNative.BindInt64(upFa.Stmt, 1, fileId);
                    SqliteNative.BindInt64(upFa.Stmt, 2, r.mtime);
                    SqliteNative.BindInt64(upFa.Stmt, 3, r.size);
                    SqliteNative.StepDoneOrThrow(db, upFa.Stmt);

                    using var upLib = new SqliteStmtScope(db, @"
                        UPDATE library_image
                        SET is_tomato = 0,
                            source = ?1, model = ?2, family = ?3,
                            has_tomato_meta = 0,
                            prompt_key = ?7,
                            ph_ver = CASE WHEN has_tomato_meta = 1 THEN 0 ELSE ph_ver END,
                            prm_gen = CASE WHEN has_tomato_meta = 1 THEN NULL ELSE prm_gen END,
                            prm_gen_ver = CASE WHEN has_tomato_meta = 1 THEN 0 ELSE prm_gen_ver END
                        WHERE rep_file_id = ?4 AND rep_mtime = ?5 AND rep_size = ?6;");
                    SqliteNative.BindText(upLib.Stmt, 1, rawSrc);
                    SqliteNative.BindText(upLib.Stmt, 2, rawModel);
                    SqliteNative.BindText(upLib.Stmt, 3, rawFamily);
                    SqliteNative.BindInt64(upLib.Stmt, 4, fileId);
                    SqliteNative.BindInt64(upLib.Stmt, 5, r.mtime);
                    SqliteNative.BindInt64(upLib.Stmt, 6, r.size);
                    SqliteNative.BindInt64(upLib.Stmt, 7, rawPromptKey);
                    SqliteNative.StepDoneOrThrow(db, upLib.Stmt);
                }
                BumpMetaCounterLocked(db, "proj_file_ver");
                if (!string.IsNullOrEmpty(libKey))
                    SetMetaTextLocked(db, "proj_file_ver:" + libKey, GetMetaTextLocked(db, "proj_file_ver"));

                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
                r._isTomato = isTomato;
                r._tomatoDir = isTomato ? dir : 0;
                r._tomatoSrcPath = normSrcPath;
                if (!isTomato && r.tomatoMeta)
                {
                    r.source = string.Intern(rawSrc);
                    r.model = rawModel;
                    r.tomatoMeta = false;
                    r._promptKey = unchecked((ulong)rawPromptKey);
                    r.prompt = "";
                    r.prompt_lower = null;
                    r.model_lower = null;
                    r._payloadLoaded = false;
                }
                if (stateChanged) InvalidateMacRecordCache();
            }
            finally
            {
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }
            if (!string.IsNullOrEmpty(libKey))
            {
                int.TryParse(GetMetaTextLocked(db, "proj_deduped:" + libKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out int deduped);
                RefreshLibraryStatsFromSqliteLocked(db, libKey, roots, deduped, curFolder, libKind);
            }
        }
        if (stateChanged)
        {
            lock (_stateLock) { _dataVersion++; }
            _simGlobalDirty = _simGlobalMust = true;
            ScheduleSameView(150);
        }
    }

    private static List<ImageRecord> SqliteFetchUncheckedTomatoBatchMac(int limit, HashSet<long> transientSkips)
    {
        var list = new List<ImageRecord>();
        string libKey = GetCurrentLibraryKeyMac();
        if (string.IsNullOrEmpty(libKey)) return list;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            using var stmt = new SqliteStmtScope(db, @"
                SELECT li.id, li.rep_file_id, li.rep_path, li.rep_mtime, li.rep_size, li.display_time, li.rep_chat_time,
                       li.source, li.model, li.family, li.origin_tag, li.sender_qq, li.qq_media_key,
                       li.is_tomato, li.anim_kind, li.accounts_csv
                FROM library_image li
                LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
                WHERE li.library_key = ?1
                  AND li.rep_size >= ?2
                  AND lower(li.rep_path) NOT LIKE '%.gif'
                  AND COALESCE(fa.tomato_state, -1) = -1
                ORDER BY li.display_time DESC, li.id DESC
                LIMIT ?3;");
            SqliteNative.BindText(stmt.Stmt, 1, libKey);
            SqliteNative.BindInt64(stmt.Stmt, 2, 30 * 1024);
            SqliteNative.BindInt(stmt.Stmt, 3, limit + (transientSkips?.Count ?? 0));
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                var rec = HydrateRecordFromLibRow(stmt.Stmt, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
                if (transientSkips != null && transientSkips.Contains(rec._fileId)) continue;
                list.Add(rec);
                if (list.Count >= limit) break;
            }
        }
        return list;
    }

    private static List<ImageRecord> SqliteFetchUncheckedAnimBatchMac(int limit, HashSet<long> transientSkips, out int totalCount, out int doneCount, out int animCount)
    {
        totalCount = 0; doneCount = 0; animCount = 0;
        var list = new List<ImageRecord>();
        string libKey = GetCurrentLibraryKeyMac();
        if (string.IsNullOrEmpty(libKey)) return list;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            using (var cStmt = new SqliteStmtScope(db, @"
                SELECT COUNT(*),
                       SUM(CASE WHEN fa.anim_kind != '' THEN 1 ELSE 0 END),
                       SUM(CASE WHEN li.anim_kind IN ('g','w') THEN 1 ELSE 0 END)
                FROM library_image li
                LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
                WHERE li.library_key = ?1;"))
            {
                SqliteNative.BindText(cStmt.Stmt, 1, libKey);
                if (SqliteNative.Step(cStmt.Stmt) == SqliteNative.Row)
                {
                    totalCount = SqliteNative.ColumnInt(cStmt.Stmt, 0);
                    doneCount = SqliteNative.ColumnInt(cStmt.Stmt, 1);
                    animCount = SqliteNative.ColumnInt(cStmt.Stmt, 2);
                }
            }
            using (var stmt = new SqliteStmtScope(db, @"
                SELECT li.id, li.rep_file_id, li.rep_path, li.rep_mtime, li.rep_size, li.display_time, li.rep_chat_time,
                       li.source, li.model, li.family, li.origin_tag, li.sender_qq, li.qq_media_key,
                       li.is_tomato, li.anim_kind, li.accounts_csv
                FROM library_image li
                LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
                WHERE li.library_key = ?1 AND COALESCE(fa.anim_kind, '') = ''
                ORDER BY li.display_time DESC, li.id DESC
                LIMIT ?2;"))
            {
                SqliteNative.BindText(stmt.Stmt, 1, libKey);
                SqliteNative.BindInt(stmt.Stmt, 2, limit + (transientSkips?.Count ?? 0));
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                {
                    var rec = HydrateRecordFromLibRow(stmt.Stmt, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
                    if (transientSkips != null && transientSkips.Contains(rec._fileId)) continue;
                    list.Add(rec);
                    if (list.Count >= limit) break;
                }
            }
        }
        return list;
    }

    private static void SqliteBatchSaveAnimResultsMac(List<(long FileId, long Mtime, long Size, char Anim)> batch)
    {
        if (batch == null || batch.Count == 0) return;
        CaptureLibraryStateSnapshotMac(null, out string libKey, out _, out string curFolder, out string libKind, out var roots);
        bool anyAnimFound = false;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            try
            {
                using var faStmt = new SqliteStmtScope(db, @"
                    INSERT INTO file_analysis(file_id, mtime, size, anim_kind)
                    VALUES (?1, ?2, ?3, ?4)
                    ON CONFLICT(file_id) DO UPDATE SET
                        mtime = excluded.mtime, size = excluded.size, anim_kind = excluded.anim_kind;");
                using var liStmt = new SqliteStmtScope(db,
                    "UPDATE library_image SET anim_kind = ?1 WHERE rep_file_id = ?2 AND rep_mtime = ?3 AND rep_size = ?4;");
                foreach (var it in batch)
                {
                    string animStr = it.Anim.ToString();
                    string libAnimStr = (it.Anim == 'g' || it.Anim == 'w') ? animStr : "";
                    if (libAnimStr.Length > 0) anyAnimFound = true;

                    SqliteNative.Reset(faStmt.Stmt); SqliteNative.ClearBindings(faStmt.Stmt);
                    SqliteNative.BindInt64(faStmt.Stmt, 1, it.FileId);
                    SqliteNative.BindInt64(faStmt.Stmt, 2, it.Mtime);
                    SqliteNative.BindInt64(faStmt.Stmt, 3, it.Size);
                    SqliteNative.BindText(faStmt.Stmt, 4, animStr);
                    SqliteNative.StepDoneOrThrow(db, faStmt.Stmt);

                    SqliteNative.Reset(liStmt.Stmt); SqliteNative.ClearBindings(liStmt.Stmt);
                    SqliteNative.BindText(liStmt.Stmt, 1, libAnimStr);
                    SqliteNative.BindInt64(liStmt.Stmt, 2, it.FileId);
                    SqliteNative.BindInt64(liStmt.Stmt, 3, it.Mtime);
                    SqliteNative.BindInt64(liStmt.Stmt, 4, it.Size);
                    SqliteNative.StepDoneOrThrow(db, liStmt.Stmt);
                }
                if (anyAnimFound)
                {
                    BumpMetaCounterLocked(db, "proj_file_ver");
                    if (!string.IsNullOrEmpty(libKey))
                        SetMetaTextLocked(db, "proj_file_ver:" + libKey, GetMetaTextLocked(db, "proj_file_ver"));
                }
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
                if (anyAnimFound) InvalidateMacRecordCache();
                if (anyAnimFound && !string.IsNullOrEmpty(libKey))
                {
                    int.TryParse(GetMetaTextLocked(db, "proj_deduped:" + libKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out int deduped);
                    RefreshLibraryStatsFromSqliteLocked(db, libKey, roots, deduped, curFolder, libKind);
                }
            }
            finally
            {
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }
        }
        if (anyAnimFound) lock (_stateLock) { _dataVersion++; }
    }

    private static void SqliteRecordSimHashMac(long fileId, string path, long mtime, long size, string md5, bool ok, ulong p, ulong d)
    {
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            if (fileId <= 0 && !string.IsNullOrEmpty(path))
            {
                using var fStmt = new SqliteStmtScope(db, "SELECT file_id FROM file WHERE path = ?1 LIMIT 1;");
                SqliteNative.BindText(fStmt.Stmt, 1, path);
                if (SqliteNative.Step(fStmt.Stmt) == SqliteNative.Row) fileId = SqliteNative.ColumnInt64(fStmt.Stmt, 0);
            }
            if (fileId <= 0) return;
            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            try
            {
                using var faStmt = new SqliteStmtScope(db, @"
                    INSERT INTO file_analysis(file_id, mtime, size, sim_state, sim_p, sim_d)
                    VALUES (?1, ?2, ?3, ?4, ?5, ?6)
                    ON CONFLICT(file_id) DO UPDATE SET
                        mtime = excluded.mtime, size = excluded.size,
                        sim_state = excluded.sim_state, sim_p = excluded.sim_p, sim_d = excluded.sim_d;");
                SqliteNative.BindInt64(faStmt.Stmt, 1, fileId);
                SqliteNative.BindInt64(faStmt.Stmt, 2, mtime);
                SqliteNative.BindInt64(faStmt.Stmt, 3, size);
                SqliteNative.BindInt(faStmt.Stmt, 4, ok ? 1 : 0);
                SqliteNative.BindInt64(faStmt.Stmt, 5, unchecked((long)p));
                SqliteNative.BindInt64(faStmt.Stmt, 6, unchecked((long)d));
                SqliteNative.StepDoneOrThrow(db, faStmt.Stmt);
                SqliteNative.ExecOrThrow(db, "COMMIT;");
                committed = true;
            }
            finally
            {
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }
        }
    }

    private static Dictionary<int, int> SqliteResolveCurrentLibIdsForFilesMac(List<(long FileId, string Md5)> candidates)
    {
        var resolved = new Dictionary<int, int>(); // index -> library_image.id
        string libKey = GetCurrentLibraryKeyMac();
        if (string.IsNullOrEmpty(libKey) || candidates == null || candidates.Count == 0) return resolved;

        var byFileId = new Dictionary<long, int>();
        var byMd5 = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            var fids = candidates.Where(c => c.FileId > 0).Select(c => c.FileId).Distinct().ToList();
            const int chunk = 400;
            for (int off = 0; off < fids.Count; off += chunk)
            {
                var slice = fids.GetRange(off, Math.Min(chunk, fids.Count - off));
                var marks = new List<string>(slice.Count);
                for (int i = 0; i < slice.Count; i++) marks.Add("?" + (i + 2));
                using var stmt = new SqliteStmtScope(db, $@"
                    SELECT m.file_id, li.id
                    FROM library_image_member m
                    JOIN library_image li ON li.id = m.library_image_id
                    WHERE li.library_key = ?1 AND m.file_id IN ({string.Join(",", marks)});");
                SqliteNative.BindText(stmt.Stmt, 1, libKey);
                for (int i = 0; i < slice.Count; i++) SqliteNative.BindInt64(stmt.Stmt, i + 2, slice[i]);
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                    byFileId[SqliteNative.ColumnInt64(stmt.Stmt, 0)] = SqliteNative.ColumnInt(stmt.Stmt, 1);
            }

            var md5s = candidates.Where(c => !string.IsNullOrEmpty(c.Md5)).Select(c => c.Md5.ToLowerInvariant()).Distinct().ToList();
            for (int off = 0; off < md5s.Count; off += chunk)
            {
                var slice = md5s.GetRange(off, Math.Min(chunk, md5s.Count - off));
                var marks = new List<string>(slice.Count);
                for (int i = 0; i < slice.Count; i++) marks.Add("?" + (i + 2));
                using var stmt = new SqliteStmtScope(db, $@"
                    SELECT li.qq_media_key, li.id
                    FROM library_image li
                    WHERE li.library_key = ?1 AND li.qq_media_key IN ({string.Join(",", marks)});");
                SqliteNative.BindText(stmt.Stmt, 1, libKey);
                for (int i = 0; i < slice.Count; i++) SqliteNative.BindText(stmt.Stmt, i + 2, slice[i]);
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                    byMd5[SqliteNative.ColText(stmt.Stmt, 0)] = SqliteNative.ColumnInt(stmt.Stmt, 1);
            }
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (c.FileId > 0 && byFileId.TryGetValue(c.FileId, out int lid)) resolved[i] = lid;
            else if (!string.IsNullOrEmpty(c.Md5) && byMd5.TryGetValue(c.Md5, out lid)) resolved[i] = lid;
        }
        return resolved;
    }

    private static List<ImageRecord> SqliteLoadCurrentLibrarySimItemsMac(out Dictionary<string, (int State, ulong P, ulong D)> byMd5Hash)
    {
        byMd5Hash = new Dictionary<string, (int State, ulong P, ulong D)>(StringComparer.OrdinalIgnoreCase);
        var list = new List<ImageRecord>();
        string libKey = GetCurrentLibraryKeyMac();
        if (string.IsNullOrEmpty(libKey)) return list;

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            // Load any known md5 sim hashes from file_analysis across all files so Thumb/Ori share hash state
            using (var mStmt = new SqliteStmtScope(db, @"
                SELECT f.qq_media_key, fa.sim_state, fa.sim_p, fa.sim_d
                FROM file_analysis fa
                JOIN file f ON f.file_id = fa.file_id
                WHERE f.qq_media_key != '' AND fa.sim_state >= 0 AND fa.mtime = f.mtime AND fa.size = f.size;"))
            {
                while (SqliteNative.Step(mStmt.Stmt) == SqliteNative.Row)
                {
                    string m = SqliteNative.ColText(mStmt.Stmt, 0);
                    int st = SqliteNative.ColumnInt(mStmt.Stmt, 1);
                    ulong p = unchecked((ulong)SqliteNative.ColumnInt64(mStmt.Stmt, 2));
                    ulong d = unchecked((ulong)SqliteNative.ColumnInt64(mStmt.Stmt, 3));
                    if (!byMd5Hash.TryGetValue(m, out var existing) || (st == 1 && existing.State != 1))
                        byMd5Hash[m] = (st, p, d);
                }
            }

            using (var stmt = new SqliteStmtScope(db, @"
                SELECT li.id, li.rep_file_id, li.rep_path, li.rep_mtime, li.rep_size, li.display_time, li.rep_chat_time,
                       li.source, li.model, li.family, li.origin_tag, li.sender_qq, li.qq_media_key,
                       li.is_tomato, li.anim_kind, li.accounts_csv,
                       COALESCE(fa.sim_state, -1), COALESCE(fa.sim_p, 0), COALESCE(fa.sim_d, 0)
                FROM library_image li
                LEFT JOIN file_analysis fa ON fa.file_id = li.rep_file_id AND fa.mtime = li.rep_mtime AND fa.size = li.rep_size
                WHERE li.library_key = ?1;"))
            {
                SqliteNative.BindText(stmt.Stmt, 1, libKey);
                while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
                {
                    var rec = HydrateRecordFromLibRow(stmt.Stmt, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
                    int simSt = SqliteNative.ColumnInt(stmt.Stmt, 16);
                    ulong simP = unchecked((ulong)SqliteNative.ColumnInt64(stmt.Stmt, 17));
                    ulong simD = unchecked((ulong)SqliteNative.ColumnInt64(stmt.Stmt, 18));
                    if (simSt < 0 && !string.IsNullOrEmpty(rec.md5) && byMd5Hash.TryGetValue(rec.md5, out var mHash))
                    {
                        simSt = mHash.State; simP = mHash.P; simD = mHash.D;
                    }
                    if (simSt == 1) { rec.simP = simP; rec.simD = simD; rec.simHashed = true; }
                    else if (simSt == 0) { rec.simFailed = true; }
                    list.Add(rec);
                }
            }
        }
        return list;
    }

    // ---------- MetaRecheck SQLite Query & Revision-Guarded CAS Commit ----------
    private static List<MetaRecheckCandidateMac> SqliteQueryMetaRecheckCandidatesMac(string libKey, int targetMode)
    {
        var list = new List<MetaRecheckCandidateMac>();
        if (string.IsNullOrEmpty(libKey)) return list;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            using var stmt = new SqliteStmtScope(db, @"
                SELECT DISTINCT f.file_id, f.path, f.st_dev, f.st_ino, f.mtime, f.size, f.row_rev,
                       f.source, f.model, COALESCE(fp.prompt, ''), f.cache_ver, f.model_ver, f.qq_media_key
                FROM library_image li
                JOIN library_image_member m ON m.library_image_id = li.id
                JOIN file f ON f.file_id = m.file_id
                LEFT JOIN file_payload fp ON fp.file_id = f.file_id
                LEFT JOIN file_analysis fa ON fa.file_id = f.file_id AND fa.mtime = f.mtime AND fa.size = f.size
                WHERE li.library_key = ?1
                  AND lower(f.path) NOT LIKE '%.gif'
                  AND NOT EXISTS (
                      SELECT 1 FROM trash_file tf
                      WHERE tf.file_id = f.file_id
                        AND tf.st_dev = f.st_dev
                        AND tf.st_ino = f.st_ino
                        AND tf.mtime = f.mtime
                        AND tf.size = f.size
                        AND tf.state IN ('active', 'purging', 'staged')
                  )
                  AND (
                      (f.source = 'none' AND (
                          COALESCE(fa.recheck_algo_ver, 0) < ?2
                          OR ((lower(f.path) LIKE '%.png' OR lower(f.path) LIKE '%.webp') AND COALESCE(fa.recheck_mode, 0) < ?3)
                          OR COALESCE(fa.recheck_mode, 0) < ?4
                      ))
                      OR (f.source != 'none' AND f.model_ver < ?5 AND instr(COALESCE(fp.prompt, ''), '\u') > 0)
                  )
                ORDER BY f.mtime DESC, f.file_id DESC;");
            SqliteNative.BindText(stmt.Stmt, 1, libKey);
            SqliteNative.BindInt(stmt.Stmt, 2, MetaRecheckVer);
            SqliteNative.BindInt(stmt.Stmt, 3, targetMode);
            SqliteNative.BindInt(stmt.Stmt, 4, CacheVerNoStealth);
            SqliteNative.BindInt(stmt.Stmt, 5, CurrentModelVer);
            while (SqliteNative.Step(stmt.Stmt) == SqliteNative.Row)
            {
                list.Add(new MetaRecheckCandidateMac
                {
                    FileId = SqliteNative.ColumnInt64(stmt.Stmt, 0),
                    Path = SqliteNative.ColText(stmt.Stmt, 1),
                    StDev = SqliteNative.ColumnInt64(stmt.Stmt, 2),
                    StIno = SqliteNative.ColumnInt64(stmt.Stmt, 3),
                    Mtime = SqliteNative.ColumnInt64(stmt.Stmt, 4),
                    Size = SqliteNative.ColumnInt64(stmt.Stmt, 5),
                    RowRev = SqliteNative.ColumnInt64(stmt.Stmt, 6),
                    Source = SqliteNative.ColText(stmt.Stmt, 7),
                    Model = SqliteNative.ColText(stmt.Stmt, 8),
                    Prompt = SqliteNative.ColText(stmt.Stmt, 9),
                    CacheVer = SqliteNative.ColumnInt(stmt.Stmt, 10),
                    ModelVer = SqliteNative.ColumnInt(stmt.Stmt, 11),
                    QqMediaKey = SqliteNative.ColText(stmt.Stmt, 12)
                });
            }
        }
        return list;
    }

    private static int SqliteCommitMetaRecheckBatchMac(
        string libKey, List<string> roots, List<AccountDescriptor> accounts,
        bool recursive, bool dedupe, string curFolder, string libKind,
        List<MetaRecheckResultMac> results)
    {
        if (results == null || results.Count == 0) return 0;
        var normRoots = NormalizeDistinctRoots(roots);
        int foundCommitted = 0;
        int anyCommitted = 0;
        var affectedKeys = new HashSet<string>(StringComparer.Ordinal);

        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            SqliteNative.ExecOrThrow(db, "BEGIN IMMEDIATE;");
            bool committed = false;
            try
            {
                using var casNoneStmt = new SqliteStmtScope(db, @"
                    UPDATE file
                    SET cache_ver = ?1,
                        st_dev = CASE WHEN st_dev = 0 THEN ?2 ELSE st_dev END,
                        st_ino = CASE WHEN st_ino = 0 THEN ?3 ELSE st_ino END,
                        row_rev = row_rev + 1
                    WHERE file_id = ?4
                      AND row_rev = ?5
                      AND mtime = ?6
                      AND size = ?7
                      AND (st_dev = 0 OR (st_dev = ?8 AND st_ino = ?9));");
                using var casMvStmt = new SqliteStmtScope(db, @"
                    UPDATE file
                    SET model_ver = ?1,
                        st_dev = CASE WHEN st_dev = 0 THEN ?2 ELSE st_dev END,
                        st_ino = CASE WHEN st_ino = 0 THEN ?3 ELSE st_ino END,
                        row_rev = row_rev + 1
                    WHERE file_id = ?4
                      AND row_rev = ?5
                      AND mtime = ?6
                      AND size = ?7
                      AND (st_dev = 0 OR (st_dev = ?8 AND st_ino = ?9));");
                using var casFoundStmt = new SqliteStmtScope(db, @"
                    UPDATE file
                    SET source = ?1,
                        model = ?2,
                        family = ?3,
                        cache_ver = ?4,
                        model_ver = ?5,
                        st_dev = CASE WHEN st_dev = 0 THEN ?6 ELSE st_dev END,
                        st_ino = CASE WHEN st_ino = 0 THEN ?7 ELSE st_ino END,
                        row_rev = row_rev + 1
                    WHERE file_id = ?8
                      AND row_rev = ?9
                      AND mtime = ?10
                      AND size = ?11
                      AND (st_dev = 0 OR (st_dev = ?12 AND st_ino = ?13));");
                using var upPayloadStmt = new SqliteStmtScope(db, @"
                    INSERT INTO file_payload(file_id, prompt, prompt_lower, neg_start, prompt_key, prompt_key_ver)
                    VALUES (?1, ?2, ?3, ?4, ?5, ?6)
                    ON CONFLICT(file_id) DO UPDATE SET
                        prompt = excluded.prompt,
                        prompt_lower = excluded.prompt_lower,
                        neg_start = excluded.neg_start,
                        prompt_key = excluded.prompt_key,
                        prompt_key_ver = excluded.prompt_key_ver;");
                using var upAnalysisStmt = new SqliteStmtScope(db, @"
                    INSERT INTO file_analysis(file_id, mtime, size, recheck_algo_ver, recheck_mode)
                    VALUES (?1, ?2, ?3, ?4, ?5)
                    ON CONFLICT(file_id) DO UPDATE SET
                        mtime = excluded.mtime,
                        size = excluded.size,
                        recheck_algo_ver = excluded.recheck_algo_ver,
                        recheck_mode = excluded.recheck_mode,
                        prm_state = CASE WHEN ?6 = 1 THEN -1 ELSE file_analysis.prm_state END,
                        prm_gen = CASE WHEN ?6 = 1 THEN NULL ELSE file_analysis.prm_gen END,
                        prm_gen_ver = CASE WHEN ?6 = 1 THEN 0 ELSE file_analysis.prm_gen_ver END;");

                foreach (var r in results)
                {
                    var c = r.Cand;
                    if (r.Kind == MetaRecheckOutcomeKind.VerifiedNone)
                    {
                        SqliteNative.Reset(casNoneStmt.Stmt);
                        SqliteNative.ClearBindings(casNoneStmt.Stmt);
                        SqliteNative.BindInt(casNoneStmt.Stmt, 1, r.NewCacheVer);
                        SqliteNative.BindInt64(casNoneStmt.Stmt, 2, r.ObservedDev);
                        SqliteNative.BindInt64(casNoneStmt.Stmt, 3, r.ObservedIno);
                        SqliteNative.BindInt64(casNoneStmt.Stmt, 4, c.FileId);
                        SqliteNative.BindInt64(casNoneStmt.Stmt, 5, c.RowRev);
                        SqliteNative.BindInt64(casNoneStmt.Stmt, 6, c.Mtime);
                        SqliteNative.BindInt64(casNoneStmt.Stmt, 7, c.Size);
                        SqliteNative.BindInt64(casNoneStmt.Stmt, 8, r.ObservedDev);
                        SqliteNative.BindInt64(casNoneStmt.Stmt, 9, r.ObservedIno);
                        SqliteNative.StepDoneOrThrow(db, casNoneStmt.Stmt);
                        if (SqliteNative.Changes(db) != 1) continue;
                    }
                    else if (r.Kind == MetaRecheckOutcomeKind.ModelVerBumped)
                    {
                        SqliteNative.Reset(casMvStmt.Stmt);
                        SqliteNative.ClearBindings(casMvStmt.Stmt);
                        SqliteNative.BindInt(casMvStmt.Stmt, 1, CurrentModelVer);
                        SqliteNative.BindInt64(casMvStmt.Stmt, 2, r.ObservedDev);
                        SqliteNative.BindInt64(casMvStmt.Stmt, 3, r.ObservedIno);
                        SqliteNative.BindInt64(casMvStmt.Stmt, 4, c.FileId);
                        SqliteNative.BindInt64(casMvStmt.Stmt, 5, c.RowRev);
                        SqliteNative.BindInt64(casMvStmt.Stmt, 6, c.Mtime);
                        SqliteNative.BindInt64(casMvStmt.Stmt, 7, c.Size);
                        SqliteNative.BindInt64(casMvStmt.Stmt, 8, r.ObservedDev);
                        SqliteNative.BindInt64(casMvStmt.Stmt, 9, r.ObservedIno);
                        SqliteNative.StepDoneOrThrow(db, casMvStmt.Stmt);
                        if (SqliteNative.Changes(db) != 1) continue;
                    }
                    else
                    {
                        string src = string.IsNullOrEmpty(r.Meta.Source) ? "none" : r.Meta.Source;
                        string mdl = r.Meta.Model ?? "";
                        string fam = ComputeFamilyMac(src, mdl);
                        SqliteNative.Reset(casFoundStmt.Stmt);
                        SqliteNative.ClearBindings(casFoundStmt.Stmt);
                        SqliteNative.BindText(casFoundStmt.Stmt, 1, src);
                        SqliteNative.BindText(casFoundStmt.Stmt, 2, mdl);
                        SqliteNative.BindText(casFoundStmt.Stmt, 3, fam);
                        SqliteNative.BindInt(casFoundStmt.Stmt, 4, r.NewCacheVer);
                        SqliteNative.BindInt(casFoundStmt.Stmt, 5, CurrentModelVer);
                        SqliteNative.BindInt64(casFoundStmt.Stmt, 6, r.ObservedDev);
                        SqliteNative.BindInt64(casFoundStmt.Stmt, 7, r.ObservedIno);
                        SqliteNative.BindInt64(casFoundStmt.Stmt, 8, c.FileId);
                        SqliteNative.BindInt64(casFoundStmt.Stmt, 9, c.RowRev);
                        SqliteNative.BindInt64(casFoundStmt.Stmt, 10, c.Mtime);
                        SqliteNative.BindInt64(casFoundStmt.Stmt, 11, c.Size);
                        SqliteNative.BindInt64(casFoundStmt.Stmt, 12, r.ObservedDev);
                        SqliteNative.BindInt64(casFoundStmt.Stmt, 13, r.ObservedIno);
                        SqliteNative.StepDoneOrThrow(db, casFoundStmt.Stmt);
                        if (SqliteNative.Changes(db) != 1) continue;

                        string pr = r.Meta.Prompt ?? "";
                        string prLow = BuildSearchLower(pr, out int negStart);
                        ulong pkey = src == "none" ? 1UL : PromptKeyOf(prLow, negStart);
                        SqliteNative.Reset(upPayloadStmt.Stmt);
                        SqliteNative.ClearBindings(upPayloadStmt.Stmt);
                        SqliteNative.BindInt64(upPayloadStmt.Stmt, 1, c.FileId);
                        SqliteNative.BindText(upPayloadStmt.Stmt, 2, pr);
                        SqliteNative.BindText(upPayloadStmt.Stmt, 3, prLow);
                        SqliteNative.BindInt(upPayloadStmt.Stmt, 4, negStart);
                        SqliteNative.BindInt64(upPayloadStmt.Stmt, 5, unchecked((long)pkey));
                        SqliteNative.BindInt(upPayloadStmt.Stmt, 6, PromptKeyVer);
                        SqliteNative.StepDoneOrThrow(db, upPayloadStmt.Stmt);

                        string lk = (dedupe && !string.IsNullOrEmpty(c.QqMediaKey))
                            ? ("m:" + c.QqMediaKey.ToLowerInvariant())
                            : ("f:" + c.FileId.ToString(CultureInfo.InvariantCulture));
                        affectedKeys.Add(lk);
                        foundCommitted++;
                    }

                    SqliteNative.Reset(upAnalysisStmt.Stmt);
                    SqliteNative.ClearBindings(upAnalysisStmt.Stmt);
                    SqliteNative.BindInt64(upAnalysisStmt.Stmt, 1, c.FileId);
                    SqliteNative.BindInt64(upAnalysisStmt.Stmt, 2, c.Mtime);
                    SqliteNative.BindInt64(upAnalysisStmt.Stmt, 3, c.Size);
                    SqliteNative.BindInt(upAnalysisStmt.Stmt, 4, MetaRecheckVer);
                    SqliteNative.BindInt(upAnalysisStmt.Stmt, 5, r.RequiredMode);
                    SqliteNative.BindInt(upAnalysisStmt.Stmt, 6, r.Kind == MetaRecheckOutcomeKind.MetadataFound ? 1 : 0);
                    SqliteNative.StepDoneOrThrow(db, upAnalysisStmt.Stmt);
                    anyCommitted++;
                }

                if (foundCommitted > 0 && affectedKeys.Count > 0)
                {
                    ReprojectLogicalKeysLocked(db, libKey, normRoots, accounts, recursive, dedupe, affectedKeys);
                    EnsureLibraryPhEvaluatedLocked(db, libKey);
                    BumpMetaCounterLocked(db, "proj_file_ver");
                    SetMetaTextLocked(db, "proj_file_ver:" + libKey, GetMetaTextLocked(db, "proj_file_ver"));
                }

                if (anyCommitted > 0)
                {
                    SqliteNative.ExecOrThrow(db, "COMMIT;");
                    committed = true;
                }
                else
                {
                    SqliteNative.ExecOrThrow(db, "ROLLBACK;");
                    committed = true;
                }
            }
            finally
            {
                if (!committed) { try { SqliteNative.ExecOrThrow(db, "ROLLBACK;"); } catch { } }
            }

            if (foundCommitted > 0)
            {
                InvalidateMacRecordCache();
                int.TryParse(GetMetaTextLocked(db, "proj_deduped:" + libKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out int deduped);
                RefreshLibraryStatsFromSqliteLocked(db, libKey, normRoots, deduped, curFolder, libKind);
            }
        }
        if (foundCommitted > 0)
        {
            lock (_stateLock) { _dataVersion++; }
        }
        return foundCommitted;
    }
}
