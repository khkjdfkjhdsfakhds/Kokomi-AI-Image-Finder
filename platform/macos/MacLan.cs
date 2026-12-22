using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint CFStringEncodingUtf8 = 0x08000100;
    private const int HostActivationMsgReopen = 1;
    private const int HostActivationMsgPairAsk = 2;
    private const int KCFMessagePortSuccess = 0;

    [DllImport(CoreFoundationLib, EntryPoint = "CFStringCreateWithCString")]
    private static extern IntPtr CFStringCreateWithCString(IntPtr alloc, [MarshalAs(UnmanagedType.LPUTF8Str)] string cStr, uint encoding);

    [DllImport(CoreFoundationLib, EntryPoint = "CFMessagePortCreateRemote")]
    private static extern IntPtr CFMessagePortCreateRemote(IntPtr allocator, IntPtr name);

    [DllImport(CoreFoundationLib, EntryPoint = "CFMessagePortSendRequest")]
    private static extern int CFMessagePortSendRequest(
        IntPtr remote,
        int msgid,
        IntPtr data,
        double sendTimeout,
        double rcvTimeout,
        IntPtr replyMode,
        IntPtr returnData);

    [DllImport(CoreFoundationLib, EntryPoint = "CFRelease")]
    private static extern void CFRelease(IntPtr cf);

    private static readonly object _mobileSwitchLock = new();
    private static readonly object _lanSnapLock = new();

    internal sealed class LanDeleteMemberSnap
    {
        public long FileId;
        public string Path = "";
        public long StDev;
        public long StIno;
        public long Mtime;
        public long Size;
    }

    private sealed class LanDeleteBinding
    {
        public bool Ambiguous;
        public List<LanDeleteMemberSnap> Members = new();
    }

    private static string _lanSnapActiveRunId = "";
    private static readonly Dictionary<(string DeviceId, int RecId), LanDeleteBinding> _lanSnapBindings = new();

    private static int GetLanSnapshotMaxEntriesMac()
    {
        string raw = Environment.GetEnvironmentVariable("KOKOMI_TEST_LAN_SNAPSHOT_MAX_ENTRIES");
        if (!string.IsNullOrEmpty(raw) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n > 0)
            return n;
        return 50000;
    }

    // Test-only deterministic pre-commit barrier (strictly inactive unless KOKOMI_TEST_LAN_BEFORE_COMMIT_FILE is set).
    private static void MaybePauseLanBeforeCommitForTestMac(string envName = "KOKOMI_TEST_LAN_BEFORE_COMMIT_FILE")
    {
        string hookPath = Environment.GetEnvironmentVariable(envName);
        if (string.IsNullOrEmpty(hookPath)) return;
        int waitMs = 5000;
        string rawMs = Environment.GetEnvironmentVariable("KOKOMI_TEST_LAN_BEFORE_COMMIT_MS");
        if (!string.IsNullOrEmpty(rawMs) && int.TryParse(rawMs, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMs) && parsedMs > 0)
            waitMs = Math.Min(parsedMs, 30000);
        try
        {
            string enteredPath = hookPath + ".entered";
            string releasePath = hookPath + ".release";
            File.WriteAllText(enteredPath, (_activeHttpPath ?? "") + "\n" + (_activeLanDeviceId ?? ""));
            long deadline = Environment.TickCount64 + waitMs;
            while (!File.Exists(releasePath) && Environment.TickCount64 < deadline && _running)
                Thread.Sleep(15);
        }
        catch { }
    }

    // ---------- Virtual-Library-Aware Mobile Info & Switching ----------

    private static string ComputeMobileRoutePathForFavMac(FolderFav fav, HashSet<string> usedPaths)
    {
        if (fav == null) return "";
        bool isVirtual = IsMultiRootFav(fav);
        string candidate = (fav.path ?? "").Trim();
        if (!isVirtual && Path.IsPathRooted(candidate))
            candidate = NormDir(candidate);
        if (string.IsNullOrEmpty(candidate) || (usedPaths != null && usedPaths.Contains(candidate)))
            candidate = !string.IsNullOrEmpty(fav.library_id) ? fav.library_id : candidate;
        if (usedPaths != null && !string.IsNullOrEmpty(candidate))
            usedPaths.Add(candidate);
        return candidate;
    }

    private static Dictionary<string, object> GetMobileInfoMac()
    {
        string cur, curLibId, curKind;
        bool qq;
        lock (_stateLock)
        {
            cur = _currentFolder ?? "";
            curLibId = _currentLibraryId ?? "";
            curKind = _currentLibraryKind ?? "";
            qq = _isQqLibrary;
        }
        var favs = FolderFavsSnapshot();
        var libs = new List<object>(favs.Count);
        var usedPaths = new HashSet<string>(PathComparer);
        string curName = cur.Length > 0
            ? (Path.IsPathRooted(cur) ? Path.GetFileName(cur.TrimEnd('\\', '/')) : cur)
            : "";
        string curRoutePath = cur;
        foreach (var f in favs)
        {
            if (f == null) continue;
            string routePath = ComputeMobileRoutePathForFavMac(f, usedPaths);
            string displayName = !string.IsNullOrEmpty(f.name) ? f.name : routePath;
            bool isCur = IsFavCurrentLibrary(f, cur, curLibId);
            if (isCur)
            {
                if (!string.IsNullOrEmpty(f.name)) curName = f.name;
                curRoutePath = routePath;
                if (string.IsNullOrEmpty(curLibId)) curLibId = f.library_id ?? "";
                if (string.IsNullOrEmpty(curKind)) curKind = f.kind ?? "";
            }
            libs.Add(new Dictionary<string, object>
            {
                { "id", f.library_id ?? "" },
                { "library_id", f.library_id ?? "" },
                { "path", routePath },
                { "name", displayName },
                { "kind", f.kind ?? "folder" },
                { "current", isCur }
            });
        }
        return new Dictionary<string, object>
        {
            { "app", "pc" },
            { "version", AppVersionText },
            { "run_id", RunId },
            { "library", new Dictionary<string, object>
                {
                    { "id", curLibId },
                    { "library_id", curLibId },
                    { "path", curRoutePath },
                    { "name", curName },
                    { "kind", curKind }
                }
            },
            { "libraries", libs },
            { "qq_library", qq },
            { "can_switch", true }
        };
    }

    private static FolderFav MatchSavedLibraryForMobileMac(List<FolderFav> favs, string reqPath, string reqLibId)
    {
        if (favs == null || favs.Count == 0) return null;
        if (!string.IsNullOrEmpty(reqLibId))
        {
            var byId = favs.FirstOrDefault(f => f != null && string.Equals(f.library_id, reqLibId, StringComparison.OrdinalIgnoreCase));
            if (byId != null) return byId;
        }
        if (string.IsNullOrEmpty(reqPath)) return null;

        // 1) Exact library_id token passed in "path"
        var pathAsId = favs.FirstOrDefault(f => f != null && string.Equals(f.library_id, reqPath, StringComparison.OrdinalIgnoreCase));
        if (pathAsId != null) return pathAsId;

        // 2) Exact emitted mobile route path match
        var usedPaths = new HashSet<string>(PathComparer);
        foreach (var f in favs)
        {
            if (f == null) continue;
            string routePath = ComputeMobileRoutePathForFavMac(f, usedPaths);
            if (string.Equals(routePath, reqPath, PathComparison))
                return f;
        }

        // 3) Raw or normalized path match
        string normReq = Path.IsPathRooted(reqPath) ? NormDir(reqPath) : reqPath;
        return favs.FirstOrDefault(f => f != null && (
            string.Equals(f.path ?? "", reqPath, PathComparison)
            || (Path.IsPathRooted(f.path ?? "") && string.Equals(NormDir(f.path), normReq, PathComparison))));
    }

    private static Dictionary<string, object> SwitchLibraryFromMobileMac(Dictionary<string, object> body)
    {
        string reqPath = GetBodyStr(body, "path", "").Trim();
        string reqLibId = GetBodyStr(body, "library_id", "").Trim();
        if (string.IsNullOrEmpty(reqLibId)) reqLibId = GetBodyStr(body, "id", "").Trim();
        if (string.IsNullOrEmpty(reqPath) && string.IsNullOrEmpty(reqLibId))
            return new Dictionary<string, object> { { "error", "请指定要切换的图库" } };

        lock (_mobileSwitchLock)
        {
            var favs = FolderFavsSnapshot();
            var matchedFav = MatchSavedLibraryForMobileMac(favs, reqPath, reqLibId);
            if (matchedFav == null)
                return new Dictionary<string, object> { { "error", "只能切换到「已有图库」里的图库" } };

            var resolved = ResolveLibraryTarget(
                matchedFav.path,
                matchedFav.kind,
                matchedFav.roots,
                matchedFav.account_ids,
                matchedFav.library_id,
                true);
            bool isVirtualMulti = string.Equals(resolved.Kind, "qq_all", StringComparison.OrdinalIgnoreCase)
                || string.Equals(resolved.Kind, "qq_multi", StringComparison.OrdinalIgnoreCase);

            if (resolved.Roots.Count == 0 || !resolved.Roots.Any(Directory.Exists))
                return new Dictionary<string, object> { { "error", isVirtualMulti ? "未找到可用的 QQ 账号图片目录" : "这个图库的文件夹不在了" } };

            if (IsLibraryBeingDeleted(resolved.LibraryId)
                || (!isVirtualMulti && (resolved.Roots.Any(IsLibraryBeingDeleted) || IsLibraryBeingDeleted(resolved.Folder))))
                return new Dictionary<string, object> { { "error", "这个图库正在删除" } };

            string revErr;
            if (!CheckLanMutationAuthorizedBeforeCommit(out revErr))
                return LanRevokedError(revErr);

            int nextActiveVer;
            lock (_stateLock)
            {
                // Re-verify target library still exists in saved favs before mutating active library state
                var currentFavs = FolderFavsSnapshotLocked();
                if (!currentFavs.Any(f => f != null && string.Equals(f.library_id, matchedFav.library_id, StringComparison.OrdinalIgnoreCase)))
                    return new Dictionary<string, object> { { "error", "这个图库已不在「已有图库」列表里" } };

                _config.last_folder = resolved.Folder;
                _config.last_library_id = resolved.LibraryId;
                _config.last_library_kind = resolved.Kind;
                _config.last_account_ids = new List<string>(resolved.AccountIds);
                _config.last_roots = (isVirtualMulti || resolved.Roots.Count > 1 || resolved.Kind != "folder")
                    ? new List<string>(resolved.Roots)
                    : new List<string>();
                _config.last_recursive = true;
                _libraryStateVersion++;
                _activeLibraryVersion++;
                nextActiveVer = _activeLibraryVersion;
            }
            SaveConfig();
            StartScan(
                resolved.Folder,
                true,
                _config.last_stealth,
                _config.fast_alpha_only,
                _config.dedupe_ori_thumb,
                _config.ai_only,
                true,
                resolved.Roots,
                resolved.Kind,
                resolved.LibraryId);

            string routePath = ComputeMobileRoutePathForFavMac(matchedFav, null);
            LogInfo("手机访问：从手机切换图库（" + (matchedFav.name ?? resolved.LibraryId) + "）");
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "id", resolved.LibraryId },
                { "library_id", resolved.LibraryId },
                { "library_kind", resolved.Kind },
                { "path", routePath },
                { "folder", resolved.Folder },
                { "active_library_version", nextActiveVer }
            };
        }
    }

    // ---------- Server-Side Mobile Delete Physical Snapshot Binding ----------

    private static List<LanDeleteMemberSnap> CaptureRecordMembersSnapshotMac(int recId)
    {
        var rec = GetRecordById(recId);
        if (rec == null || rec.origin_tag == "drop" || string.IsNullOrEmpty(rec.path) || IsRecordTrashedMac(rec))
            return null;

        CaptureLibraryStateSnapshotMac(null, out string curLibKey, out _, out _, out _, out var curRoots);
        bool dedupe;
        lock (_stateLock) { dedupe = _currentDedupe; }

        List<(long FileId, string Path)> rawMembers;
        lock (_cacheFileLock)
        {
            IntPtr db = EnsureCacheDbOpenedLocked();
            rawMembers = CollectLogicalMembersForRecordLocked(db, rec, curLibKey, curRoots, dedupe, out _);
        }
        if (rawMembers == null || rawMembers.Count == 0) return null;

        var snaps = new List<LanDeleteMemberSnap>(rawMembers.Count);
        var seen = new HashSet<string>(PathComparer);
        foreach (var (fid, p) in rawMembers)
        {
            if (string.IsNullOrEmpty(p) || !seen.Add(p)) continue;
            if (!TryCapturePhysicalMember(p, out _, out var idInfo))
                continue;
            snaps.Add(new LanDeleteMemberSnap
            {
                FileId = fid,
                Path = p,
                StDev = idInfo.Dev,
                StIno = idInfo.Ino,
                Mtime = idInfo.MtimeTicks,
                Size = idInfo.Size
            });
        }
        if (snaps.Count == 0) return null;
        snaps.Sort((a, b) => PathComparer.Compare(a.Path, b.Path));
        return snaps;
    }

    private static bool MemberSnapshotsEqual(List<LanDeleteMemberSnap> a, List<LanDeleteMemberSnap> b)
    {
        if (a == null || b == null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];
            if (!string.Equals(x.Path, y.Path, PathComparison)
                || x.StDev != y.StDev
                || x.StIno != y.StIno
                || x.Mtime != y.Mtime
                || x.Size != y.Size)
                return false;
        }
        return true;
    }

    internal static void BindLanQueryResponseSnapshotsMac(Dictionary<string, object> queryResponse)
    {
        if (!_activeRequestIsLan || string.IsNullOrEmpty(_activeLanDeviceId) || queryResponse == null) return;
        if (!queryResponse.TryGetValue("items", out object itemsObj) || itemsObj is not System.Collections.IEnumerable items)
            return;

        var recIds = new List<int>();
        var seen = new HashSet<int>();
        foreach (object o in items)
        {
            if (o is not IDictionary<string, object> item) continue;
            if (item.ContainsKey("trash")) continue;
            if (item.TryGetValue("id", out object idObj) && idObj != null && int.TryParse(idObj.ToString(), out int id) && id > 0 && seen.Add(id))
                recIds.Add(id);
            if (item.TryGetValue("stack", out object stObj) && stObj is IDictionary<string, object> st
                && st.TryGetValue("ids", out object sidsObj) && sidsObj is System.Collections.IEnumerable sids)
            {
                foreach (object so in sids)
                    if (so != null && int.TryParse(so.ToString(), out int sid) && sid > 0 && seen.Add(sid))
                        recIds.Add(sid);
            }
        }
        if (recIds.Count == 0) return;

        string effectiveRunId = BindLanServedRecordsMac(_activeLanDeviceId, recIds, allowRebindOnRotate: true);
        if (!string.IsNullOrEmpty(effectiveRunId))
            queryResponse["run_id"] = effectiveRunId;
    }

    internal static void BindLanPromptDetailSnapshotMac(ImageRecord rec)
    {
        if (!_activeRequestIsLan || string.IsNullOrEmpty(_activeLanDeviceId) || rec == null || rec.id <= 0 || rec.origin_tag == "drop")
            return;
        BindLanServedRecordsMac(_activeLanDeviceId, new[] { rec.id }, allowRebindOnRotate: false);
    }

    private static string BindLanServedRecordsMac(string deviceId, IEnumerable<int> recIds, bool allowRebindOnRotate)
    {
        var allIds = new List<int>();
        var captured = new List<(int RecId, List<LanDeleteMemberSnap> Members)>();
        var missingIds = new List<int>();
        foreach (int id in recIds)
        {
            allIds.Add(id);
            var members = CaptureRecordMembersSnapshotMac(id);
            if (members != null && members.Count > 0)
                captured.Add((id, members));
            else
                missingIds.Add(id);
        }
        if (allIds.Count == 0) return RunId;

        int maxEntries = GetLanSnapshotMaxEntriesMac();
        lock (_lanSnapLock)
        {
            string curRunId = RunId;
            if (!string.Equals(_lanSnapActiveRunId, curRunId, StringComparison.Ordinal))
            {
                _lanSnapBindings.Clear();
                _lanSnapActiveRunId = curRunId;
            }

            // (a) Ambiguity check: NEVER overwrite an already-bound (device_id, run_id, rec_id) with different physical members (or vanished/symlinked)!
            bool sawAmbiguity = false;
            int newInsertCount = 0;
            foreach (int mid in missingIds)
            {
                if (_lanSnapBindings.TryGetValue((deviceId, mid), out var existingMissing))
                {
                    existingMissing.Ambiguous = true;
                    sawAmbiguity = true;
                }
            }
            foreach (var (rid, members) in captured)
            {
                var key = (deviceId, rid);
                if (_lanSnapBindings.TryGetValue(key, out var existing))
                {
                    if (existing.Ambiguous || !MemberSnapshotsEqual(existing.Members, members))
                    {
                        existing.Ambiguous = true;
                        sawAmbiguity = true;
                    }
                }
                else
                {
                    newInsertCount++;
                }
            }

            if (sawAmbiguity)
            {
                // Rotate active run_id and retire the ENTIRE previous run_id map as a unit.
                string nextRunId = RotateRunId();
                _lanSnapBindings.Clear();
                _lanSnapActiveRunId = nextRunId;
                if (allowRebindOnRotate)
                {
                    int added = 0;
                    foreach (var (rid, members) in captured)
                    {
                        if (added >= maxEntries) break;
                        _lanSnapBindings[(deviceId, rid)] = new LanDeleteBinding { Ambiguous = false, Members = members };
                        added++;
                    }
                }
                LogInfo($"手机访问：检测到图片物理身份变化，已轮换 run_id（{curRunId} -> {nextRunId}）以防止误删替换文件");
                return nextRunId;
            }

            // (b) Capacity rule: NEVER evict individual rec_ids while their run_id stays active!
            if (_lanSnapBindings.Count + newInsertCount > maxEntries)
            {
                string nextRunId = RotateRunId();
                _lanSnapBindings.Clear();
                _lanSnapActiveRunId = nextRunId;
                if (allowRebindOnRotate)
                {
                    int added = 0;
                    foreach (var (rid, members) in captured)
                    {
                        if (added >= maxEntries) break;
                        _lanSnapBindings[(deviceId, rid)] = new LanDeleteBinding { Ambiguous = false, Members = members };
                        added++;
                    }
                }
                LogInfo($"手机访问：删除快照表达到容量上限（{maxEntries}），已轮换 run_id（{curRunId} -> {nextRunId}）并整批退役旧快照");
                return nextRunId;
            }

            foreach (var (rid, members) in captured)
            {
                var key = (deviceId, rid);
                if (!_lanSnapBindings.ContainsKey(key))
                    _lanSnapBindings[key] = new LanDeleteBinding { Ambiguous = false, Members = members };
            }
            return _lanSnapActiveRunId;
        }
    }

    internal static bool TryValidateLanDeleteBindingsMac(
        string reqRunId,
        List<int> recIds,
        out Dictionary<int, List<LanDeleteMemberSnap>> expectedByRecId,
        out string conflictError)
    {
        expectedByRecId = null;
        conflictError = null;
        if (!_activeRequestIsLan) return true;

        string devId = _activeLanDeviceId ?? "";
        lock (_lanSnapLock)
        {
            string curRunId = RunId;
            if (string.IsNullOrEmpty(reqRunId)
                || !string.Equals(reqRunId, curRunId, StringComparison.Ordinal)
                || !string.Equals(_lanSnapActiveRunId, curRunId, StringComparison.Ordinal))
            {
                conflictError = "图片列表会话（run_id）已过期或文件已变化，请刷新列表后重新确认删除。";
                return false;
            }
            if (string.IsNullOrEmpty(devId) || recIds == null || recIds.Count == 0)
            {
                conflictError = "缺少有效的移动端删除快照绑定，请刷新后重试。";
                return false;
            }

            var map = new Dictionary<int, List<LanDeleteMemberSnap>>(recIds.Count);
            foreach (int rid in recIds)
            {
                if (!_lanSnapBindings.TryGetValue((devId, rid), out var binding)
                    || binding == null
                    || binding.Ambiguous
                    || binding.Members == null
                    || binding.Members.Count == 0)
                {
                    conflictError = "待删除图片没有有效的最新物理快照绑定（或已发生替换冲突），请刷新后重新确认。";
                    return false;
                }
                map[rid] = binding.Members;
            }
            expectedByRecId = map;
            return true;
        }
    }

    internal static bool VerifyLanDeleteCandidateMatchesSnapshotMac(
        int recId,
        List<(long FileId, string Path, PosixVolumeIdentity Vol, PosixFileIdentity Id)> liveMembers,
        List<LanDeleteMemberSnap> expectedMembers)
    {
        if (expectedMembers == null || expectedMembers.Count == 0 || liveMembers == null || liveMembers.Count != expectedMembers.Count)
            return false;
        var liveSnaps = new List<LanDeleteMemberSnap>(liveMembers.Count);
        foreach (var m in liveMembers)
        {
            liveSnaps.Add(new LanDeleteMemberSnap
            {
                FileId = m.FileId,
                Path = m.Path,
                StDev = m.Id.Dev,
                StIno = m.Id.Ino,
                Mtime = m.Id.MtimeTicks,
                Size = m.Id.Size
            });
        }
        liveSnaps.Sort((a, b) => PathComparer.Compare(a.Path, b.Path));
        return MemberSnapshotsEqual(liveSnaps, expectedMembers);
    }

    internal static void MarkLanDeleteConflictAndRotateMac(int recId)
    {
        if (!_activeRequestIsLan) return;
        string devId = _activeLanDeviceId ?? "";
        lock (_lanSnapLock)
        {
            if (_lanSnapBindings.TryGetValue((devId, recId), out var b) && b != null)
                b.Ambiguous = true;
            string oldRun = RunId;
            string nextRun = RotateRunId();
            _lanSnapBindings.Clear();
            _lanSnapActiveRunId = nextRun;
            LogInfo($"手机访问：删除前磁盘校验发现物理文件变更，已中止删除并轮换 run_id（{oldRun} -> {nextRun}）");
        }
    }

    internal static Dictionary<string, object> LanDeleteConflictError(string message)
    {
        _activeHttpStatusOverride = 409;
        return new Dictionary<string, object>
        {
            { "error", string.IsNullOrEmpty(message) ? "图片文件已变化或会话已过期，请刷新后重新确认删除。" : message },
            { "conflict", true },
            { "run_id", RunId }
        };
    }

    // ---------- Native macOS Foreground Pair-Ask IPC (HostActivation CFMessagePort) ----------

    private static bool TrySendHostActivationPairAskMac()
    {
        try
        {
            if (!PosixFs.TryLStat(DataDir, out var st, out _) || !st.IsDirectory)
                return false;
            string portName = $"io.kokomi.host.{PosixFs.GetUid()}.{st.Dev}.{unchecked((ulong)st.Ino)}";
            IntPtr cfName = CFStringCreateWithCString(IntPtr.Zero, portName, CFStringEncodingUtf8);
            if (cfName == IntPtr.Zero) return false;
            IntPtr remote = IntPtr.Zero;
            try
            {
                remote = CFMessagePortCreateRemote(IntPtr.Zero, cfName);
                if (remote == IntPtr.Zero) return false;
                int rc = CFMessagePortSendRequest(
                    remote,
                    HostActivationMsgPairAsk,
                    IntPtr.Zero,
                    2.0,
                    0.0,
                    IntPtr.Zero,
                    IntPtr.Zero);
                return rc == KCFMessagePortSuccess;
            }
            finally
            {
                if (remote != IntPtr.Zero) CFRelease(remote);
                CFRelease(cfName);
            }
        }
        catch (Exception ex)
        {
            LogWarn("手机访问：发送 HostActivation Mach 消息失败：" + ex.Message);
            return false;
        }
    }

    private static void BringPairPageToFrontMac(bool pagesOpen)
    {
        string url = "http://127.0.0.1:" + Port + "/?lan=ask";
        if (TrySendHostActivationPairAskMac())
        {
            LogInfo("手机访问：已通过 HostActivation 唤醒桌面窗口显示配对码");
            return;
        }
        // Headless mode (no KokomiMenu Mach port listening): fall back to opening local browser URL
        string browserLog = Environment.GetEnvironmentVariable("KOKOMI_TEST_PAIR_ASK_BROWSER_LOG");
        if (!string.IsNullOrEmpty(browserLog))
        {
            try
            {
                File.AppendAllText(browserLog, url + "\n");
                LogInfo("手机访问（测试模式）：记录无桌面宿主时的浏览器回退地址 " + url);
            }
            catch (Exception ex) { LogWarn("写入 pair_ask 浏览器测试日志失败：" + ex.Message); }
            return;
        }
        if (!pagesOpen)
        {
            LogInfo("手机访问：未检测到桌面窗口宿主，回退在浏览器中打开配对码页");
            OpenBrowser(url);
        }
    }
}
