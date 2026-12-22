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
    private const int MaxBatchManifests = 64;
    private static readonly TimeSpan BatchManifestTtl = TimeSpan.FromMinutes(15);
    private const int BatchDirectCarryMaxFiles = 64;
    private const int BatchChunkMaxFiles = 32;
    private const int BatchChunkMaxOpenFds = 56;

    private static readonly object _batchManifestLock = new();
    private static readonly Dictionary<string, MacBatchManifest> _batchManifests = new(StringComparer.Ordinal);
    private static readonly LinkedList<string> _batchManifestLru = new();

    internal sealed class MacBatchPhysicalMember
    {
        public long FileId;
        public string Path = "";
        public string ParentDir = "";
        public string FileName = "";
        public PosixVolumeIdentity Vol;
        public PosixFileIdentity Physical;
        public bool Captured;
    }

    internal sealed class MacBatchManifestTarget
    {
        public int RecId;
        public long FileId;
        public string Path = "";
        public string Name = "";
        public string ParentDir = "";
        public string FileName = "";
        public PosixVolumeIdentity Vol;
        public PosixFileIdentity Physical;
        public bool Captured;
        public bool IsForeign;
        public string LibraryScope = "";

        // Copy-only twin substitution (strictly unused for Move and Delete)
        public bool HasTwinOutput;
        public long TwinFileId;
        public string TwinPath = "";
        public string TwinName = "";
        public string TwinParentDir = "";
        public string TwinFileName = "";
        public PosixVolumeIdentity TwinVol;
        public PosixFileIdentity TwinPhysical;
        public bool TwinCaptured;

        // Copy-only Tomato restoration metadata
        public bool IsTomatoOutput;
        public int TomatoDir;
        public string TomatoSrcPath = "";
        public string TomatoSrcParentDir = "";
        public string TomatoSrcFileName = "";
        public PosixFileIdentity TomatoSrcPhysical;
        public bool HasExternalTomatoSrc;
        public bool ExternalTomatoSrcCaptured;

        // Delete-only logical physical members (e.g. QQ Ori/Thumb siblings; never visual twins)
        public List<MacBatchPhysicalMember> DeleteMembers;
        public bool DeleteIsGroup;
        public string DeleteQqMediaKey = "";
        public string DeleteAccountId = "";

        public ImageRecord SourceRecord;
        public ImageRecord ChosenOutputRecord;
    }

    internal sealed class MacBatchManifest
    {
        public string ManifestId = "";
        public string LibraryKey = "";
        public long LibraryStateVersion;
        public int DataVersion;
        public string BoundRunId = "";
        public string ActionKind = "preview"; // preview | copy | move | delete | viewer
        public DateTime CreatedUtc;
        public FilterSpec Spec;
        public List<int> ExplicitIds = new();
        public bool IsSelection;
        public bool SameOneApplied;
        public bool SourceIsTrash;
        public List<MacBatchManifestTarget> OrderedTargets = new();
        public HashSet<int> SameOneSubsetIndices = new();
        public int CountOne;
        public int PhysicalCount;
        public int VisibleCount;
        public int CollapsedStackCount;
        public int HiddenStackMemberCount;
        public int ForeignCount;
        public List<Dictionary<string, object>> LibraryScopes = new();
    }

    private static bool IsTrashSourceSpec(FilterSpec spec)
        => spec != null && string.Equals((spec.source ?? "").Trim(), "trash", StringComparison.OrdinalIgnoreCase);

    private static bool IsAnyRecordTrashed(List<ImageRecord> recs)
    {
        if (recs == null) return false;
        for (int i = 0; i < recs.Count; i++)
        {
            var r = recs[i];
            if (r == null) continue;
            if (TrashInfoOf(r.id) != null || IsRecordTrashedMac(r))
                return true;
        }
        return false;
    }

    private static string NormalizeBatchActionKind(Dictionary<string, object> body, string fallback = "preview")
    {
        string raw = GetBodyStr(body, "action", "").Trim().ToLowerInvariant();
        if (raw.Length == 0) raw = GetBodyStr(body, "mode", "").Trim().ToLowerInvariant();
        if (raw == "copy" || raw == "move" || raw == "delete" || raw == "viewer") return raw;
        return fallback;
    }

    private static string CurrentLibraryDisplayNameMac()
    {
        CaptureLibraryStateSnapshotMac(null, out _, out string curLibId, out string curFolder, out _, out _);
        var favs = FolderFavsSnapshot();
        for (int i = 0; i < favs.Count; i++)
        {
            var f = favs[i];
            if (f == null) continue;
            if ((!string.IsNullOrEmpty(curLibId) && string.Equals(f.library_id, curLibId, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(curFolder) && string.Equals(f.path, curFolder, PathComparison)))
                return string.IsNullOrEmpty(f.name) ? (f.path ?? "当前图库") : f.name;
        }
        if (!string.IsNullOrEmpty(curFolder))
        {
            string leaf = Path.GetFileName(TrimDirectoryEnd(curFolder));
            return string.IsNullOrEmpty(leaf) ? curFolder : leaf;
        }
        return "当前图库";
    }

    private static void ComputeCollapsedStackSummaryMac(
        FilterSpec spec, List<int> ids, List<ImageRecord> resolved,
        out int visibleCount, out int collapsedStackCount, out int hiddenMemberCount)
    {
        visibleCount = resolved.Count;
        collapsedStackCount = 0;
        hiddenMemberCount = 0;
        if (spec == null || !spec.stack || resolved.Count == 0) return;
        if (spec.similar_to > 0 || spec.same_image_to > 0 || spec.same_prompt_to > 0
            || spec.ph_rule != null || spec.ph_rule_error != null || IsTrashSourceSpec(spec))
            return;

        var openSet = spec.open_stacks != null && spec.open_stacks.Count > 0
            ? new HashSet<string>(spec.open_stacks, StringComparer.Ordinal)
            : null;

        if (ids == null || ids.Count == 0)
        {
            var stacked = StackRecords(resolved, openSet, out var stackInfo, out var hiddenMap);
            visibleCount = stacked.Count;
            hiddenMemberCount = hiddenMap != null ? hiddenMap.Count : 0;
            if (stackInfo != null)
            {
                var seenKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var si in stackInfo.Values)
                {
                    if (si != null && !si.Open && si.Members != null && si.Members.Count > 1 && seenKeys.Add(si.Key))
                        collapsedStackCount++;
                }
            }
            return;
        }

        // Checked ids with stack=true: check whether any checked record sits in an unexpanded stack in the current view
        var viewRecords = ResolveTargetRecordsMac(spec, null);
        if (viewRecords.Count < 2) return;
        StackRecords(viewRecords, openSet, out var viewStacks, out _);
        if (viewStacks == null || viewStacks.Count == 0) return;

        var checkedSet = new HashSet<int>(ids);
        var collapsedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in viewStacks)
        {
            var si = kv.Value;
            if (si == null || si.Open || si.Members == null || si.Members.Count < 2) continue;
            if (!checkedSet.Contains(kv.Key.id)) continue;
            if (!collapsedKeys.Add(si.Key)) continue;
            collapsedStackCount++;
            foreach (var mem in si.Members)
                if (!checkedSet.Contains(mem.id)) hiddenMemberCount++;
        }
    }

    private static MacBatchManifest BuildBatchManifestMac(
        FilterSpec spec, List<int> rawIds, string actionKind, bool sameOne, bool storeInCache)
    {
        var ids = rawIds != null && rawIds.Count > 0 ? rawIds.Distinct().ToList() : new List<int>();
        bool isSelection = ids.Count > 0;
        var resolved = ResolveTargetRecordsMac(spec, ids);
        var dedupedOne = OnePerSame(resolved);
        int countOne = dedupedOne.Count;

        var effective = (sameOne && string.Equals(actionKind, "copy", StringComparison.OrdinalIgnoreCase))
            ? dedupedOne
            : resolved;

        var oneIds = new HashSet<int>(dedupedOne.Select(r => r.id));
        ComputeCollapsedStackSummaryMac(spec, ids, resolved, out int visibleCount, out int collapsedStacks, out int hiddenMembers);

        CaptureLibraryStateSnapshotMac(null, out string libKey, out _, out _, out _, out var curRoots);
        int dataVer;
        long libStateVer;
        bool dedupe;
        lock (_stateLock)
        {
            dataVer = _dataVersion;
            libStateVer = _libraryStateVersion;
            dedupe = _currentDedupe;
        }

        string curLibName = CurrentLibraryDisplayNameMac();
        bool captureTwin = actionKind == "copy" || actionKind == "preview";
        bool captureDeleteMembers = actionKind == "delete" || actionKind == "preview";

        var manifest = new MacBatchManifest
        {
            ManifestId = "bm_" + Guid.NewGuid().ToString("N"),
            LibraryKey = libKey ?? "",
            LibraryStateVersion = libStateVer,
            DataVersion = dataVer,
            BoundRunId = RunId,
            ActionKind = actionKind,
            CreatedUtc = DateTime.UtcNow,
            Spec = spec,
            ExplicitIds = ids,
            IsSelection = isSelection,
            SameOneApplied = sameOne && string.Equals(actionKind, "copy", StringComparison.OrdinalIgnoreCase),
            SourceIsTrash = IsTrashSourceSpec(spec) || IsAnyRecordTrashed(effective),
            CountOne = countOne,
            VisibleCount = visibleCount,
            CollapsedStackCount = collapsedStacks,
            HiddenStackMemberCount = hiddenMembers
        };

        var scopeCounts = new Dictionary<string, (bool Current, int Count)>(StringComparer.Ordinal);
        int foreignCount = 0;
        int physicalCount = 0;

        for (int i = 0; i < effective.Count; i++)
        {
            var rec = effective[i];
            if (rec == null) continue;
            if (oneIds.Contains(rec.id)) manifest.SameOneSubsetIndices.Add(manifest.OrderedTargets.Count);

            string foreignLabel = ForeignLibName(rec.id);
            bool isForeign = foreignLabel != null || (!string.IsNullOrEmpty(rec.path) && !IsPathInCurrentLibraryMac(rec.path));
            string scopeName = isForeign
                ? (!string.IsNullOrEmpty(foreignLabel) ? foreignLabel : ResolveForeignLibraryLabelMac(rec.path))
                : curLibName;
            if (string.IsNullOrEmpty(scopeName)) scopeName = isForeign ? "其他图库" : curLibName;

            if (isForeign) foreignCount++;
            if (scopeCounts.TryGetValue(scopeName, out var sc))
                scopeCounts[scopeName] = (sc.Current || !isForeign, sc.Count + 1);
            else
                scopeCounts[scopeName] = (!isForeign, 1);

            string parentDir = string.IsNullOrEmpty(rec.path) ? "" : (Path.GetDirectoryName(rec.path) ?? "");
            string fileName = string.IsNullOrEmpty(rec.path) ? "" : (Path.GetFileName(rec.path) ?? "");
            bool captured = TryCapturePhysicalMember(rec.path, out var vol, out var physId);

            var entry = new MacBatchManifestTarget
            {
                RecId = rec.id,
                FileId = rec._fileId,
                Path = rec.path ?? "",
                Name = rec.name ?? fileName,
                ParentDir = parentDir,
                FileName = fileName,
                Vol = vol,
                Physical = physId,
                Captured = captured,
                IsForeign = isForeign,
                LibraryScope = scopeName,
                SourceRecord = rec,
                ChosenOutputRecord = rec
            };

            if (captureTwin)
            {
                var chosen = ResolveOutputFileForExport(rec) ?? rec;
                entry.ChosenOutputRecord = chosen;
                if (!ReferenceEquals(chosen, rec) && !string.IsNullOrEmpty(chosen.path)
                    && !string.Equals(chosen.path, rec.path, PathComparison))
                {
                    entry.HasTwinOutput = true;
                    entry.TwinFileId = chosen._fileId;
                    entry.TwinPath = chosen.path;
                    entry.TwinName = chosen.name ?? Path.GetFileName(chosen.path) ?? "";
                    entry.TwinParentDir = Path.GetDirectoryName(chosen.path) ?? "";
                    entry.TwinFileName = Path.GetFileName(chosen.path) ?? "";
                    entry.TwinCaptured = TryCapturePhysicalMember(chosen.path, out entry.TwinVol, out entry.TwinPhysical);
                }

                if (IsTomatoRecord(chosen))
                {
                    entry.IsTomatoOutput = true;
                    if (SqliteTryGetTomatoSrcMac(chosen, out int tsDir, out string tsFile))
                    {
                        entry.TomatoDir = tsDir;
                        if (!string.IsNullOrEmpty(tsFile) && !string.Equals(tsFile, chosen.path, PathComparison))
                        {
                            entry.HasExternalTomatoSrc = true;
                            entry.TomatoSrcPath = tsFile;
                            entry.TomatoSrcParentDir = Path.GetDirectoryName(tsFile) ?? "";
                            entry.TomatoSrcFileName = Path.GetFileName(tsFile) ?? "";
                            entry.ExternalTomatoSrcCaptured = TryCapturePhysicalMember(tsFile, out _, out entry.TomatoSrcPhysical);
                        }
                    }
                }
            }

            if (captureDeleteMembers)
            {
                bool isQqPath = !string.Equals(GetQqRootKind(rec.path), "folder", StringComparison.Ordinal);
                if (actionKind == "delete" || isQqPath)
                {
                    List<(long FileId, string Path)> rawMembers;
                    bool isGroup;
                    lock (_cacheFileLock)
                    {
                        IntPtr db = EnsureCacheDbOpenedLocked();
                        rawMembers = CollectLogicalMembersForRecordLocked(db, rec, libKey, curRoots, dedupe, out isGroup);
                    }
                    entry.DeleteIsGroup = isGroup;
                    entry.DeleteQqMediaKey = isGroup ? (rec.md5 ?? "") : "";
                    entry.DeleteAccountId = rec.account ?? "";
                    entry.DeleteMembers = new List<MacBatchPhysicalMember>(rawMembers.Count);
                    foreach (var (mfid, mpath) in rawMembers)
                    {
                        bool mcap;
                        PosixVolumeIdentity mvol;
                        PosixFileIdentity mphys;
                        if (string.Equals(mpath, rec.path, PathComparison))
                        {
                            mcap = captured; mvol = vol; mphys = physId;
                        }
                        else
                        {
                            mcap = TryCapturePhysicalMember(mpath, out mvol, out mphys);
                        }
                        entry.DeleteMembers.Add(new MacBatchPhysicalMember
                        {
                            FileId = mfid,
                            Path = mpath,
                            ParentDir = Path.GetDirectoryName(mpath) ?? "",
                            FileName = Path.GetFileName(mpath) ?? "",
                            Vol = mvol,
                            Physical = mphys,
                            Captured = mcap
                        });
                    }
                    physicalCount += Math.Max(1, entry.DeleteMembers.Count);
                }
                else
                {
                    entry.DeleteMembers = new List<MacBatchPhysicalMember>(1)
                    {
                        new MacBatchPhysicalMember
                        {
                            FileId = rec._fileId,
                            Path = rec.path ?? "",
                            ParentDir = parentDir,
                            FileName = fileName,
                            Vol = vol,
                            Physical = physId,
                            Captured = captured
                        }
                    };
                    physicalCount += 1;
                }
            }
            else
            {
                physicalCount += 1;
            }

            manifest.OrderedTargets.Add(entry);
        }

        manifest.ForeignCount = foreignCount;
        manifest.PhysicalCount = physicalCount;
        foreach (var kv in scopeCounts.OrderByDescending(x => x.Value.Current).ThenBy(x => x.Key, StringComparer.Ordinal))
        {
            manifest.LibraryScopes.Add(new Dictionary<string, object>
            {
                { "name", kv.Key },
                { "current", kv.Value.Current },
                { "count", kv.Value.Count }
            });
        }

        if (storeInCache) StoreBatchManifestMac(manifest);
        return manifest;
    }

    private static void StoreBatchManifestMac(MacBatchManifest manifest)
    {
        lock (_batchManifestLock)
        {
            PruneExpiredManifestsLocked();
            _batchManifests[manifest.ManifestId] = manifest;
            _batchManifestLru.AddFirst(manifest.ManifestId);
            while (_batchManifests.Count > MaxBatchManifests && _batchManifestLru.Last != null)
            {
                string evict = _batchManifestLru.Last.Value;
                _batchManifestLru.RemoveLast();
                _batchManifests.Remove(evict);
            }
        }
    }

    private static MacBatchManifest TryGetBatchManifestMac(string manifestId)
    {
        if (string.IsNullOrEmpty(manifestId)) return null;
        lock (_batchManifestLock)
        {
            PruneExpiredManifestsLocked();
            if (!_batchManifests.TryGetValue(manifestId, out var m)) return null;
            if (DateTime.UtcNow - m.CreatedUtc > BatchManifestTtl)
            {
                _batchManifests.Remove(manifestId);
                return null;
            }
            return m;
        }
    }

    private static void PruneExpiredManifestsLocked()
    {
        var cutoff = DateTime.UtcNow - BatchManifestTtl;
        var node = _batchManifestLru.Last;
        while (node != null)
        {
            var prev = node.Previous;
            if (!_batchManifests.TryGetValue(node.Value, out var m) || m.CreatedUtc < cutoff)
            {
                _batchManifests.Remove(node.Value);
                _batchManifestLru.Remove(node);
            }
            node = prev;
        }
    }

    // ---------- Pre-Flight Verification & Handle Carry ----------
    private sealed class VerifiedTargetHandles : IDisposable
    {
        public MacBatchManifestTarget Target;
        public SafeFileHandle ParentDirFd;
        public SafeFileHandle SrcFd;
        public SafeFileHandle TwinParentDirFd;
        public SafeFileHandle TwinFd;
        public SafeFileHandle TomatoSrcDirFd;
        public SafeFileHandle TomatoSrcFd;

        public SafeFileHandle ReadFd => Target.HasTwinOutput ? TwinFd : SrcFd;
        public PosixFileIdentity ExpectedReadIdentity => Target.HasTwinOutput ? Target.TwinPhysical : Target.Physical;

        public void Dispose()
        {
            TomatoSrcFd?.Dispose();
            TomatoSrcDirFd?.Dispose();
            TwinFd?.Dispose();
            TwinParentDirFd?.Dispose();
            SrcFd?.Dispose();
            ParentDirFd?.Dispose();
            TomatoSrcFd = null;
            TomatoSrcDirFd = null;
            TwinFd = null;
            TwinParentDirFd = null;
            SrcFd = null;
            ParentDirFd = null;
        }
    }

    internal static Dictionary<string, object> BatchConflict(string reason, string message, string driftedPath = "", Dictionary<string, object> extra = null)
    {
        var d = new Dictionary<string, object>
        {
            { "error", message },
            { "conflict", true },
            { "manifest_drifted", true },
            { "reason", reason ?? "conflict" }
        };
        if (!string.IsNullOrEmpty(driftedPath)) d["drifted_path"] = driftedPath;
        if (extra != null)
            foreach (var kv in extra) d[kv.Key] = kv.Value;
        return d;
    }

    internal static bool TryVerifySinglePhysicalMemberNow(
        string parentDir, string fileName, string fullPath,
        in PosixVolumeIdentity expectedVol, in PosixFileIdentity expectedPhys,
        out string failReason)
    {
        failReason = "";
        if (string.IsNullOrEmpty(parentDir) || string.IsNullOrEmpty(fileName))
        {
            failReason = "invalid_path";
            return false;
        }
        if (IsPhysicalIdentityTrashedMac(0, fullPath, in expectedPhys))
        {
            failReason = "target_trashed";
            return false;
        }
        if (!PosixFs.TryOpenDirNoFollow(parentDir, out var dirFd, out int dErr))
        {
            failReason = dErr == PosixFs.ELOOP ? "parent_symlink" : "parent_open_failed";
            return false;
        }
        using (dirFd)
        {
            if (!PosixFs.TryFStatFs(dirFd, out var curVol, out _, parentDir)
                || !curVol.Matches(expectedVol.MountRoot, expectedVol.FsidLo, expectedVol.FsidHi))
            {
                failReason = "volume_mismatch";
                return false;
            }
            if (!PosixFs.TryOpenAtNoFollow(dirFd, fileName, out var fileFd, out int fErr))
            {
                failReason = fErr == PosixFs.ELOOP ? "symlink_detected" : (fErr == PosixFs.ENOENT ? "file_missing" : "file_open_failed");
                return false;
            }
            using (fileFd)
            {
                if (!PosixFs.TryFStat(fileFd, out var curId, out _))
                {
                    failReason = "fstat_failed";
                    return false;
                }
                if (!curId.MatchesFull4Tuple(in expectedPhys))
                {
                    failReason = "physical_identity_drifted";
                    return false;
                }
                return true;
            }
        }
    }

    private static bool TryOpenAndVerifyTargetMac(
        MacBatchManifestTarget target, bool verifyTwin, out VerifiedTargetHandles handles, out string failReason)
    {
        handles = null;
        failReason = "";
        if (target == null || !target.Captured)
        {
            failReason = "target_not_captured";
            return false;
        }
        if (IsPhysicalIdentityTrashedMac(target.FileId, target.Path, in target.Physical))
        {
            failReason = "target_trashed";
            return false;
        }
        if (!PosixFs.TryOpenDirNoFollow(target.ParentDir, out var parentDirFd, out int dErr))
        {
            failReason = dErr == PosixFs.ELOOP ? "parent_symlink" : "parent_open_failed";
            return false;
        }
        SafeFileHandle srcFd = null;
        SafeFileHandle twinDirFd = null;
        SafeFileHandle twinFd = null;
        SafeFileHandle tomatoDirFd = null;
        SafeFileHandle tomatoFd = null;
        try
        {
            if (!PosixFs.TryFStatFs(parentDirFd, out var curVol, out _, target.ParentDir)
                || !curVol.Matches(target.Vol.MountRoot, target.Vol.FsidLo, target.Vol.FsidHi))
            {
                failReason = "volume_mismatch";
                return false;
            }
            if (!PosixFs.TryOpenAtNoFollow(parentDirFd, target.FileName, out srcFd, out int fErr))
            {
                failReason = fErr == PosixFs.ELOOP ? "symlink_detected" : (fErr == PosixFs.ENOENT ? "file_missing" : "file_open_failed");
                return false;
            }
            if (!PosixFs.TryFStat(srcFd, out var curId, out _) || !curId.MatchesFull4Tuple(in target.Physical))
            {
                failReason = "physical_identity_drifted";
                return false;
            }

            if (verifyTwin && target.HasTwinOutput)
            {
                if (!target.TwinCaptured || IsPhysicalIdentityTrashedMac(target.TwinFileId, target.TwinPath, in target.TwinPhysical))
                {
                    failReason = "twin_unavailable";
                    return false;
                }
                if (!PosixFs.TryOpenDirNoFollow(target.TwinParentDir, out twinDirFd, out int tdErr))
                {
                    failReason = tdErr == PosixFs.ELOOP ? "twin_parent_symlink" : "twin_parent_open_failed";
                    return false;
                }
                if (!PosixFs.TryFStatFs(twinDirFd, out var curTwinVol, out _, target.TwinParentDir)
                    || !curTwinVol.Matches(target.TwinVol.MountRoot, target.TwinVol.FsidLo, target.TwinVol.FsidHi))
                {
                    failReason = "twin_volume_mismatch";
                    return false;
                }
                if (!PosixFs.TryOpenAtNoFollow(twinDirFd, target.TwinFileName, out twinFd, out int tfErr))
                {
                    failReason = tfErr == PosixFs.ELOOP ? "twin_symlink_detected" : (tfErr == PosixFs.ENOENT ? "twin_missing" : "twin_open_failed");
                    return false;
                }
                if (!PosixFs.TryFStat(twinFd, out var curTwinId, out _) || !curTwinId.MatchesFull4Tuple(in target.TwinPhysical))
                {
                    failReason = "twin_identity_drifted";
                    return false;
                }
            }

            if (verifyTwin && target.IsTomatoOutput && target.HasExternalTomatoSrc)
            {
                if (!target.ExternalTomatoSrcCaptured)
                {
                    failReason = "tomato_src_unavailable";
                    return false;
                }
                if (!PosixFs.TryOpenDirNoFollow(target.TomatoSrcParentDir, out tomatoDirFd, out _))
                {
                    failReason = "tomato_src_parent_open_failed";
                    return false;
                }
                if (!PosixFs.TryOpenAtNoFollow(tomatoDirFd, target.TomatoSrcFileName, out tomatoFd, out int tsErr))
                {
                    failReason = tsErr == PosixFs.ELOOP ? "tomato_src_symlink" : "tomato_src_open_failed";
                    return false;
                }
                if (!PosixFs.TryFStat(tomatoFd, out var curTsId, out _) || !curTsId.MatchesFull4Tuple(in target.TomatoSrcPhysical))
                {
                    failReason = "tomato_src_identity_drifted";
                    return false;
                }
            }

            handles = new VerifiedTargetHandles
            {
                Target = target,
                ParentDirFd = parentDirFd,
                SrcFd = srcFd,
                TwinParentDirFd = twinDirFd,
                TwinFd = twinFd,
                TomatoSrcDirFd = tomatoDirFd,
                TomatoSrcFd = tomatoFd
            };
            parentDirFd = null;
            srcFd = null;
            twinDirFd = null;
            twinFd = null;
            tomatoDirFd = null;
            tomatoFd = null;
            return true;
        }
        finally
        {
            tomatoFd?.Dispose();
            tomatoDirFd?.Dispose();
            twinFd?.Dispose();
            twinDirFd?.Dispose();
            srcFd?.Dispose();
            parentDirFd?.Dispose();
        }
    }

    private static bool TryPreflightAllTargetsMac(
        List<MacBatchManifestTarget> targets, bool verifyTwin, bool carryHandles,
        out List<VerifiedTargetHandles> carriedHandles, out string failReason, out string driftedPath)
    {
        carriedHandles = carryHandles ? new List<VerifiedTargetHandles>(targets.Count) : null;
        failReason = "";
        driftedPath = "";
        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                var t = targets[i];
                if (!TryOpenAndVerifyTargetMac(t, verifyTwin, out var h, out failReason))
                {
                    driftedPath = t?.Path ?? "";
                    DisposeHandlesList(carriedHandles);
                    carriedHandles = null;
                    return false;
                }
                if (carryHandles)
                    carriedHandles.Add(h);
                else
                    h.Dispose();
            }
            return true;
        }
        catch
        {
            DisposeHandlesList(carriedHandles);
            carriedHandles = null;
            throw;
        }
    }

    private static void DisposeHandlesList(List<VerifiedTargetHandles> list)
    {
        if (list == null) return;
        for (int i = 0; i < list.Count; i++)
        {
            try { list[i]?.Dispose(); } catch { }
        }
        list.Clear();
    }

    private static bool ValidateManifestForExecutionMac(
        MacBatchManifest manifest, string requestedAction, bool sameOne, bool sameOneExplicit, int expectedCount,
        out List<MacBatchManifestTarget> effectiveTargets, out Dictionary<string, object> conflictResponse)
    {
        effectiveTargets = null;
        conflictResponse = null;
        if (manifest == null)
        {
            conflictResponse = BatchConflict("manifest_expired", "批量清单已过期或不存在，请重新确认。");
            return false;
        }
        if (!string.Equals(manifest.BoundRunId, RunId, StringComparison.Ordinal))
        {
            conflictResponse = BatchConflict("run_id_mismatch", "程序会话已更新，请刷新后重新确认。");
            return false;
        }
        if (manifest.ActionKind != "preview" && !string.Equals(manifest.ActionKind, requestedAction, StringComparison.OrdinalIgnoreCase))
        {
            conflictResponse = BatchConflict("action_kind_mismatch", "批量清单的操作类型与当前请求不一致，请重新确认。");
            return false;
        }
        string curLibKey = GetCurrentLibraryKeyMac() ?? "";
        if (!string.Equals(manifest.LibraryKey, curLibKey, StringComparison.Ordinal))
        {
            conflictResponse = BatchConflict("library_changed", "当前图库已切换，请重新确认。");
            return false;
        }

        bool effectiveSameOne = sameOneExplicit ? sameOne : manifest.SameOneApplied;
        bool applySameOneSubset = effectiveSameOne && requestedAction == "copy" && !manifest.SameOneApplied;
        if (manifest.SameOneApplied && requestedAction == "copy" && sameOneExplicit && !sameOne)
        {
            // Caller explicitly requested non-deduped copy against a same_one manifest
            conflictResponse = BatchConflict("same_one_mismatch", "去重选项与清单不一致，请重新确认。");
            return false;
        }

        effectiveTargets = new List<MacBatchManifestTarget>(manifest.OrderedTargets.Count);
        for (int i = 0; i < manifest.OrderedTargets.Count; i++)
        {
            if (applySameOneSubset && !manifest.SameOneSubsetIndices.Contains(i)) continue;
            effectiveTargets.Add(manifest.OrderedTargets[i]);
        }

        if (expectedCount >= 0 && expectedCount != effectiveTargets.Count)
        {
            conflictResponse = BatchConflict("count_changed", "期间图片数量已变化，请重新确认。", "", new Dictionary<string, object>
            {
                { "count_changed", true },
                { "count", effectiveTargets.Count },
                { "expected", expectedCount }
            });
            return false;
        }

        // Re-verify ordered target membership against the current view so same-count swaps
        // (e.g. item A removed & item C added, or star/filter attribute swapped while all files stay on disk)
        // ALWAYS fail closed with 409 Conflict!
        var liveRecords = ResolveTargetRecordsMac(manifest.Spec, manifest.ExplicitIds);
        if ((manifest.SameOneApplied || applySameOneSubset) && requestedAction == "copy")
            liveRecords = OnePerSame(liveRecords);

        if (liveRecords.Count != effectiveTargets.Count)
        {
            conflictResponse = BatchConflict("membership_drifted", "期间筛选结果或目标清单已变化，已取消本次操作，请重新确认。", "", new Dictionary<string, object>
            {
                { "count_changed", true },
                { "count", liveRecords.Count },
                { "expected", effectiveTargets.Count }
            });
            return false;
        }
        for (int i = 0; i < effectiveTargets.Count; i++)
        {
            var cur = liveRecords[i];
            var exp = effectiveTargets[i];
            if (cur == null || cur.id != exp.RecId || !string.Equals(cur.path ?? "", exp.Path ?? "", PathComparison))
            {
                conflictResponse = BatchConflict("membership_drifted", "期间目标集合成员已发生变化（即使数量相同），已取消本次操作，请重新确认。", exp.Path);
                return false;
            }
        }

        return true;
    }

    // ---------- Test-Only Deterministic Fault Injection Hooks (100% no-op when env vars unset) ----------
    private static void MaybeRunBatchTestHookMac(string envVarName, string matchPath = null, int chunkIndex = -1, string stagingPath = null)
    {
        string hookPath = Environment.GetEnvironmentVariable(envVarName);
        if (string.IsNullOrEmpty(hookPath)) return;
        if (!File.Exists(hookPath)) return;
        try
        {
            string raw = File.ReadAllText(hookPath);
            var cfg = NewJson().DeserializeObject(raw) as Dictionary<string, object>;
            if (cfg == null) return;

            int wantChunk = GetBodyInt(cfg, "chunk_index", -1);
            if (wantChunk >= 0 && chunkIndex >= 0 && wantChunk != chunkIndex) return;
            if (wantChunk >= 0 && chunkIndex < 0) return;

            string wantMatch = GetBodyStr(cfg, "match_path", "");
            if (!string.IsNullOrEmpty(wantMatch) && !string.Equals(wantMatch, matchPath ?? "", PathComparison))
                return;

            string op = GetBodyStr(cfg, "op", "").Trim().ToLowerInvariant();
            string targetPath = GetBodyStr(cfg, "target_path", "");
            bool once = GetBodyBool(cfg, "once", true);

            if (once)
            {
                try { File.Delete(hookPath); } catch { }
            }

            if (string.IsNullOrEmpty(targetPath)) return;

            if (op == "swap_file")
            {
                string repPath = GetBodyStr(cfg, "replacement_path", "");
                if (string.IsNullOrEmpty(repPath) || !File.Exists(repPath)) return;
                bool preserveStat = GetBodyBool(cfg, "preserve_stat", false);
                long origMtimeTicks = 0;
                if (preserveStat && PosixFs.TryLStat(targetPath, out var origSt, out _))
                    origMtimeTicks = origSt.MtimeTicks;
                byte[] repBytes = File.ReadAllBytes(repPath);
                string parent = Path.GetDirectoryName(targetPath) ?? "";
                string tmp = Path.Combine(parent, ".kokomi-hook-swap-" + Guid.NewGuid().ToString("N"));
                File.WriteAllBytes(tmp, repBytes);
                if (preserveStat && origMtimeTicks > 0)
                {
                    try { File.SetLastWriteTimeUtc(tmp, new DateTime(origMtimeTicks, DateTimeKind.Utc)); } catch { }
                }
                PosixFs.RenameOrThrow(tmp, targetPath);
            }
            else if (op == "swap_symlink")
            {
                string linkTarget = GetBodyStr(cfg, "link_target", "");
                if (string.IsNullOrEmpty(linkTarget)) return;
                try { File.Delete(targetPath); } catch { }
                File.CreateSymbolicLink(targetPath, linkTarget);
            }
            else if (op == "rewrite_in_place")
            {
                string appendHex = GetBodyStr(cfg, "append_hex", "");
                string bytesHex = GetBodyStr(cfg, "bytes_hex", "");
                bool bumpMtime = GetBodyBool(cfg, "bump_mtime", true);
                using (var fs = new FileStream(targetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (!string.IsNullOrEmpty(bytesHex))
                    {
                        byte[] data = Convert.FromHexString(bytesHex);
                        fs.SetLength(0);
                        fs.Position = 0;
                        fs.Write(data, 0, data.Length);
                    }
                    else if (!string.IsNullOrEmpty(appendHex))
                    {
                        byte[] extra = Convert.FromHexString(appendHex);
                        fs.Seek(0, SeekOrigin.End);
                        fs.Write(extra, 0, extra.Length);
                    }
                    fs.Flush(true);
                    if (bumpMtime)
                    {
                        long nextTicks = DateTime.UtcNow.AddSeconds(2).Ticks;
                        PosixFs.TryFutimens(fs.SafeFileHandle, nextTicks, out _);
                    }
                }
            }
            else if (op == "occupy_original_touch_stage" && stagingPath != null)
            {
                File.SetLastWriteTimeUtc(stagingPath, DateTime.UtcNow.AddSeconds(5));
                File.WriteAllBytes(targetPath, Convert.FromHexString(GetBodyStr(cfg, "bytes_hex", "")));
            }
            else if (op == "delete_file")
            {
                try { File.Delete(targetPath); } catch { }
            }
        }
        catch (Exception ex)
        {
            LogWarn($"批量测试钩子执行异常（{envVarName}）：{ex.Message}");
        }
    }

    // ---------- Fd-Bound Atomic Destination & Copy Helpers (Zero Path Reopen!) ----------
    private enum BatchItemExecStatus
    {
        Succeeded,
        SkippedSameDir,
        SkippedDrifted,
        Failed
    }

    private static bool TryAtomicUniqueRenameIntoDirMac(
        SafeFileHandle fromDirFd, string fromName,
        SafeFileHandle destDirFd, string destDir, string desiredFileName,
        out string finalPath, out string finalName, out int errno)
    {
        finalPath = "";
        finalName = "";
        errno = 0;
        string clean = SanitizeFileName(string.IsNullOrEmpty(desiredFileName) ? "image" : desiredFileName);
        string stem = Path.GetFileNameWithoutExtension(clean);
        string ext = Path.GetExtension(clean);
        if (string.IsNullOrEmpty(stem)) stem = "image";

        for (int n = 0; n < 100000; n++)
        {
            string cand = n == 0 ? clean : (stem + "_" + n.ToString(CultureInfo.InvariantCulture) + ext);
            if (PosixFs.TryRenameAtExcl(fromDirFd, fromName, destDirFd, cand, out int renErr))
            {
                finalName = cand;
                finalPath = Path.Combine(destDir, cand);
                return true;
            }
            if (renErr != PosixFs.EEXIST)
            {
                errno = renErr;
                return false;
            }
        }
        string fallback = stem + "_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ext;
        if (PosixFs.TryRenameAtExcl(fromDirFd, fromName, destDirFd, fallback, out int fbErr))
        {
            finalName = fallback;
            finalPath = Path.Combine(destDir, fallback);
            return true;
        }
        errno = fbErr;
        return false;
    }

    private static bool TryReadAllFromCarriedFdMac(SafeFileHandle handle, long expectedSize, out byte[] data)
    {
        data = null;
        if (handle == null || handle.IsInvalid || handle.IsClosed || expectedSize < 0) return false;
        long maxRead = expectedSize + 65536L;
        using var ms = new MemoryStream((int)Math.Min(Math.Max(expectedSize, 0L), 64L * 1024 * 1024));
        byte[] buf = new byte[65536];
        long offset = 0;
        while (true)
        {
            int n = RandomAccess.Read(handle, buf, offset);
            if (n <= 0) break;
            offset += n;
            if (offset > maxRead) return false;
            ms.Write(buf, 0, n);
        }
        data = ms.ToArray();
        return true;
    }

    private static BatchItemExecStatus ExecuteFdBoundCopyItemMac(
        VerifiedTargetHandles h, SafeFileHandle destDirFd, string destDir,
        out string finalDstPath, out string detailReason)
    {
        finalDstPath = "";
        detailReason = "";
        var t = h.Target;
        if (!t.HasTwinOutput && !t.IsTomatoOutput &&
            NormDir(t.ParentDir).Equals(destDir, PathComparison))
        {
            detailReason = "same_dir";
            return BatchItemExecStatus.SkippedSameDir;
        }

        SafeFileHandle readFd = h.ReadFd;
        PosixFileIdentity expectedReadId = h.ExpectedReadIdentity;
        string readPath = t.HasTwinOutput ? t.TwinPath : t.Path;
        if (readFd == null || readFd.IsInvalid || readFd.IsClosed)
        {
            detailReason = "invalid_read_fd";
            return BatchItemExecStatus.Failed;
        }

        string tmpName = ".kokomi-copy-" + Guid.NewGuid().ToString("N") + ".tmp";
        string tmpPath = Path.Combine(destDir, tmpName);
        bool tmpCreated = false;

        try
        {
            if (t.IsTomatoOutput)
            {
                SafeFileHandle tomFd = t.HasExternalTomatoSrc ? h.TomatoSrcFd : readFd;
                PosixFileIdentity tomExp = t.HasExternalTomatoSrc ? t.TomatoSrcPhysical : expectedReadId;
                if (!TryReadAllFromCarriedFdMac(tomFd, tomExp.Size, out byte[] tomBytes))
                {
                    detailReason = "tomato_read_drifted";
                    return BatchItemExecStatus.SkippedDrifted;
                }
                byte[] primaryBytes = tomBytes;
                if (t.HasExternalTomatoSrc && !ReferenceEquals(tomFd, readFd))
                {
                    if (!TryReadAllFromCarriedFdMac(readFd, expectedReadId.Size, out primaryBytes))
                    {
                        detailReason = "primary_read_drifted";
                        return BatchItemExecStatus.SkippedDrifted;
                    }
                }

                MaybeRunBatchTestHookMac("KOKOMI_TEST_BATCH_AFTER_READ_HOOK", matchPath: readPath);

                // Post-read fstat full 4-tuple verification!
                if (!PosixFs.TryFStat(tomFd, out var afterTomId, out _)
                    || !afterTomId.MatchesFull4Tuple(in tomExp)
                    || tomBytes.LongLength != tomExp.Size)
                {
                    detailReason = "rewritten_during_read";
                    return BatchItemExecStatus.SkippedDrifted;
                }
                if (t.HasExternalTomatoSrc && !ReferenceEquals(tomFd, readFd))
                {
                    if (!PosixFs.TryFStat(readFd, out var afterPrimId, out _)
                        || !afterPrimId.MatchesFull4Tuple(in expectedReadId)
                        || primaryBytes.LongLength != expectedReadId.Size)
                    {
                        detailReason = "rewritten_during_read";
                        return BatchItemExecStatus.SkippedDrifted;
                    }
                }

                int[] px = LoadArgbPixels(tomBytes, false, out int w, out int hPx, out bool hasAlpha, out string why);
                if (px == null)
                {
                    detailReason = "tomato_decode_failed:" + why;
                    return BatchItemExecStatus.Failed;
                }
                int[] restoredPx = t.TomatoDir > 0
                    ? ApplyTomatoDir(px, w, hPx, t.TomatoDir)
                    : DetectTomatoPixels(px, w, hPx, out _);
                if (restoredPx == null)
                {
                    detailReason = "tomato_restore_failed";
                    return BatchItemExecStatus.Failed;
                }
                byte[] restoredPng = EncodeArgbPng(restoredPx, w, hPx, hasAlpha);
                byte[] withChunks = CopyPngTextChunks(primaryBytes, restoredPng);
                if (ReferenceEquals(withChunks, restoredPng) && !ReferenceEquals(tomBytes, primaryBytes))
                    withChunks = CopyPngTextChunks(tomBytes, restoredPng);

                using (var tmpFs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                {
                    tmpCreated = true;
                    tmpFs.Write(withChunks, 0, withChunks.Length);
                    tmpFs.Flush();
                    PosixFs.FsyncHandle(tmpFs.SafeFileHandle, out _);
                }

                string desiredTomName = TomatoRestoredName(t.ChosenOutputRecord ?? t.SourceRecord);
                if (!TryAtomicUniqueRenameIntoDirMac(destDirFd, tmpName, destDirFd, destDir, desiredTomName, out finalDstPath, out _, out int renErr))
                {
                    detailReason = $"rename_failed_errno_{renErr}";
                    return BatchItemExecStatus.Failed;
                }
                tmpCreated = false;
                PosixFs.FsyncHandle(destDirFd, out _);
                return BatchItemExecStatus.Succeeded;
            }

            // Standard fd-bound copy (direct src_fd or substituted twin_fd) — zero path reopen!
            byte[] buf = new byte[65536];
            byte[] head = new byte[16];
            int headLen = 0;
            long totalRead = 0;

            using (var tmpFs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                tmpCreated = true;
                while (true)
                {
                    int n = RandomAccess.Read(readFd, buf, totalRead);
                    if (n <= 0) break;
                    if (headLen < head.Length)
                    {
                        int take = Math.Min(head.Length - headLen, n);
                        Buffer.BlockCopy(buf, 0, head, headLen, take);
                        headLen += take;
                    }
                    tmpFs.Write(buf, 0, n);
                    totalRead += n;
                    if (totalRead > expectedReadId.Size + 65536L)
                        break;
                }

                MaybeRunBatchTestHookMac("KOKOMI_TEST_BATCH_AFTER_READ_HOOK", matchPath: readPath);

                // Post-read fstat(read_fd) full 4-tuple verification BEFORE finalizing destination!
                if (!PosixFs.TryFStat(readFd, out var afterId, out _)
                    || !afterId.MatchesFull4Tuple(in expectedReadId)
                    || totalRead != expectedReadId.Size)
                {
                    detailReason = "rewritten_during_read";
                    return BatchItemExecStatus.SkippedDrifted;
                }

                tmpFs.Flush();
                PosixFs.FsyncHandle(tmpFs.SafeFileHandle, out _);
            }

            if (headLen < head.Length) Array.Resize(ref head, headLen);
            string mime = DetectImageMime(head, readPath);
            string desiredName = DragFileName(t.SourceRecord ?? t.ChosenOutputRecord, mime);
            if (!TryAtomicUniqueRenameIntoDirMac(destDirFd, tmpName, destDirFd, destDir, desiredName, out finalDstPath, out _, out int fRenErr))
            {
                detailReason = $"rename_failed_errno_{fRenErr}";
                return BatchItemExecStatus.Failed;
            }
            tmpCreated = false;
            PosixFs.FsyncHandle(destDirFd, out _);
            return BatchItemExecStatus.Succeeded;
        }
        catch (Exception ex)
        {
            detailReason = ex.Message;
            return BatchItemExecStatus.Failed;
        }
        finally
        {
            if (tmpCreated)
            {
                try { PosixFs.TryUnlinkAt(destDirFd, tmpName, removeDir: false, out _); } catch { }
            }
        }
    }

    private static Dictionary<string, object> ExecuteFdBoundCopyBatchMac(
        MacBatchManifest manifest, List<MacBatchManifestTarget> effectiveTargets, string targetDir, out int statusCode)
    {
        statusCode = 200;
        if (string.IsNullOrEmpty(targetDir))
        {
            targetDir = PickPathOnUiThread("export_folder", "",
                string.Format("选择目标文件夹（将复制{0}的 {1} 张图片）", manifest.IsSelection ? "勾选" : "当前命中", effectiveTargets.Count));
            if (string.IsNullOrEmpty(targetDir))
                return new Dictionary<string, object> { { "cancelled", true } };
        }
        lock (_moveLock)
        {
            bool directCarry = effectiveTargets.Count <= BatchDirectCarryMaxFiles;
            if (!TryPreflightAllTargetsMac(effectiveTargets, verifyTwin: true, carryHandles: directCarry,
                out var carried, out string failReason, out string driftedPath))
            {
                statusCode = 409;
                return BatchConflict(failReason, "目标文件在确认后已变化或不可读，已取消本次批量复制（未做任何改动）。", driftedPath);
            }

            try
            {
                try { Directory.CreateDirectory(targetDir); }
                catch (Exception ex) { return new Dictionary<string, object> { { "error", "无法创建目标文件夹：" + ex.Message } }; }
                string normTarget = NormDir(targetDir);
                if (!PosixFs.TryOpenDirNoFollow(normTarget, out var destDirFd, out int dErr))
                    return new Dictionary<string, object> { { "error", $"无法安全打开目标文件夹（errno={dErr}）" } };

                using (destDirFd)
                {
                    var succeeded = new List<Dictionary<string, object>>();
                    var skippedDrifted = new List<Dictionary<string, object>>();
                    var failed = new List<Dictionary<string, object>>();
                    int skipSameDir = 0;

                    if (directCarry)
                    {
                        MaybeRunBatchTestHookMac("KOKOMI_TEST_BATCH_AFTER_PREFLIGHT_HOOK");
                        for (int i = 0; i < carried.Count; i++)
                        {
                            var h = carried[i];
                            var outcome = ExecuteFdBoundCopyItemMac(h, destDirFd, normTarget, out string dstPath, out string reason);
                            RecordCopyOutcome(h.Target, outcome, dstPath, reason, succeeded, skippedDrifted, failed, ref skipSameDir);
                        }
                    }
                    else
                    {
                        int idx = 0;
                        int chunkIndex = 0;
                        while (idx < effectiveTargets.Count)
                        {
                            MaybeRunBatchTestHookMac("KOKOMI_TEST_BATCH_BEFORE_CHUNK_HOOK", chunkIndex: chunkIndex);
                            var chunkHandles = new List<VerifiedTargetHandles>();
                            int openFds = 0;
                            try
                            {
                                while (idx < effectiveTargets.Count && chunkHandles.Count < BatchChunkMaxFiles)
                                {
                                    var t = effectiveTargets[idx];
                                    int neededFds = 2 + (t.HasTwinOutput ? 2 : 0) + (t.IsTomatoOutput && t.HasExternalTomatoSrc ? 2 : 0);
                                    if (chunkHandles.Count > 0 && openFds + neededFds > BatchChunkMaxOpenFds)
                                        break;
                                    idx++;
                                    if (!TryOpenAndVerifyTargetMac(t, verifyTwin: true, out var ch, out string cFail))
                                    {
                                        skippedDrifted.Add(new Dictionary<string, object>
                                        {
                                            { "id", t.RecId }, { "path", t.Path }, { "reason", cFail }
                                        });
                                        continue;
                                    }
                                    chunkHandles.Add(ch);
                                    openFds += neededFds;
                                }

                                MaybeRunBatchTestHookMac("KOKOMI_TEST_BATCH_AFTER_PREFLIGHT_HOOK", chunkIndex: chunkIndex);

                                for (int k = 0; k < chunkHandles.Count; k++)
                                {
                                    var ch = chunkHandles[k];
                                    var outcome = ExecuteFdBoundCopyItemMac(ch, destDirFd, normTarget, out string dstPath, out string reason);
                                    RecordCopyOutcome(ch.Target, outcome, dstPath, reason, succeeded, skippedDrifted, failed, ref skipSameDir);
                                }
                            }
                            finally
                            {
                                DisposeHandlesList(chunkHandles);
                            }
                            chunkIndex++;
                        }
                    }


                    return new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "mode", "copy" },
                        { "ok_count", succeeded.Count },
                        { "copied", succeeded.Count },
                        { "skip_count", skipSameDir + skippedDrifted.Count },
                        { "skipped", skipSameDir + skippedDrifted.Count },
                        { "drifted_count", skippedDrifted.Count },
                        { "fail_count", failed.Count },
                        { "errors", failed.Count },
                        { "target_dir", normTarget },
                        { "can_undo", false },
                        { "manifest_id", manifest.ManifestId },
                        { "succeeded", succeeded },
                        { "skipped_drifted", skippedDrifted },
                        { "failed", failed }
                    };
                }
            }
            finally { DisposeHandlesList(carried); }
        }
    }

    private static void RecordCopyOutcome(
        MacBatchManifestTarget t, BatchItemExecStatus status, string dstPath, string reason,
        List<Dictionary<string, object>> succeeded,
        List<Dictionary<string, object>> skippedDrifted,
        List<Dictionary<string, object>> failed,
        ref int skipSameDir)
    {
        if (status == BatchItemExecStatus.Succeeded)
        {
            succeeded.Add(new Dictionary<string, object>
            {
                { "id", t.RecId },
                { "src", t.Path },
                { "dst", dstPath },
                { "twin_used", t.HasTwinOutput },
                { "twin_path", t.HasTwinOutput ? t.TwinPath : "" },
                { "tomato_restored", t.IsTomatoOutput }
            });
        }
        else if (status == BatchItemExecStatus.SkippedSameDir)
        {
            skipSameDir++;
        }
        else if (status == BatchItemExecStatus.SkippedDrifted)
        {
            skippedDrifted.Add(new Dictionary<string, object>
            {
                { "id", t.RecId },
                { "path", t.HasTwinOutput ? t.TwinPath : t.Path },
                { "reason", reason }
            });
        }
        else
        {
            failed.Add(new Dictionary<string, object>
            {
                { "id", t.RecId },
                { "path", t.Path },
                { "reason", reason }
            });
        }
    }

    // ---------- Fd-Bound Move (Strictly Selected Physical File, NEVER Remote Twin!) ----------
    private static BatchItemExecStatus ExecuteFdBoundMoveItemMac(
        VerifiedTargetHandles h, SafeFileHandle destDirFd, string destDir,
        in PosixVolumeIdentity destVol, in PosixFileIdentity destDirStat,
        out string finalDstPath, out string detailReason)
    {
        finalDstPath = "";
        detailReason = "";
        var t = h.Target;
        if (NormDir(t.ParentDir).Equals(destDir, PathComparison))
        {
            detailReason = "same_dir";
            return BatchItemExecStatus.SkippedSameDir;
        }

        bool forceCrossVol = Environment.GetEnvironmentVariable("KOKOMI_TEST_BATCH_FORCE_CROSS_VOLUME") == "1";
        bool sameVolume = !forceCrossVol
            && t.Vol.FsidLo == destVol.FsidLo
            && t.Vol.FsidHi == destVol.FsidHi
            && t.Physical.Dev == destDirStat.Dev;

        if (sameVolume)
        {
            var svRes = ExecuteSameVolumeFdMoveMac(h, destDirFd, destDir, out finalDstPath, out detailReason, out bool fallbackCrossVol);
            if (!fallbackCrossVol) return svRes;
        }

        return ExecuteCrossVolumeFdMoveMac(h, destDirFd, destDir, out finalDstPath, out detailReason);
    }

    private static BatchItemExecStatus ExecuteSameVolumeFdMoveMac(
        VerifiedTargetHandles h, SafeFileHandle destDirFd, string destDir,
        out string finalDstPath, out string detailReason, out bool fallbackCrossVol)
    {
        finalDstPath = "";
        detailReason = "";
        fallbackCrossVol = false;
        var t = h.Target;

        if (!TryOpenOrCreatePrivateStageDir(h.ParentDirFd, t.ParentDir, t.Vol.MountRoot, t.Vol.FsidLo, t.Vol.FsidHi,
            out var stageDirFd, out _, out string stageErr))
        {
            detailReason = "stage_dir_failed:" + stageErr;
            return BatchItemExecStatus.Failed;
        }

        string stageDirName = TrashStageDirName;
        string uniqueStageName = $"m_{Guid.NewGuid():N}_{t.RecId}";
        string stagingPath = Path.Combine(t.ParentDir, stageDirName, uniqueStageName);
        bool inStage = false;
        bool rollbackAttempted = false;
        try
        {
            using (stageDirFd)
            {
                if (!PosixFs.TryRenameAtExcl(h.ParentDirFd, t.FileName, stageDirFd, uniqueStageName, out int stRenErr))
                {
                    if (stRenErr == PosixFs.ENOENT)
                    {
                        detailReason = "source_missing_at_stage";
                        return BatchItemExecStatus.SkippedDrifted;
                    }
                    detailReason = $"stage_rename_failed_errno_{stRenErr}";
                    return BatchItemExecStatus.Failed;
                }
                inStage = true;
                MaybeRunBatchTestHookMac("KOKOMI_TEST_BATCH_AFTER_STAGE_HOOK", stagingPath: Path.Combine(t.ParentDir, stageDirName, uniqueStageName));

                // Open staged entry with O_NOFOLLOW and verify full 4-tuple (st_dev, st_ino, mtime, size)!
                if (!PosixFs.TryOpenAtNoFollow(stageDirFd, uniqueStageName, out var stagedFd, out int openErr))
                {
                    rollbackAttempted = true;
                    bool rolledBack = PosixFs.TryRenameAtExcl(stageDirFd, uniqueStageName, h.ParentDirFd, t.FileName, out _);
                    if (rolledBack) inStage = false;
                    else
                    {
                        detailReason = "rollback_failed:" + stagingPath;
                        return BatchItemExecStatus.Failed;
                    }
                    detailReason = openErr == PosixFs.ELOOP ? "staged_symlink_detected" : $"staged_open_failed_errno_{openErr}";
                    return BatchItemExecStatus.SkippedDrifted;
                }

                PosixFileIdentity stagedId;
                bool statOk;
                using (stagedFd)
                {
                    statOk = PosixFs.TryFStat(stagedFd, out stagedId, out _);
                }
                if (!statOk || !stagedId.MatchesFull4Tuple(in t.Physical))
                {
                    // Concurrent path swap OR in-place content rewrite -> roll back via RENAME_EXCL!
                    rollbackAttempted = true;
                    bool rolledBack = PosixFs.TryRenameAtExcl(stageDirFd, uniqueStageName, h.ParentDirFd, t.FileName, out _);
                    if (rolledBack) inStage = false;
                    else
                    {
                        detailReason = "rollback_failed:" + stagingPath;
                        return BatchItemExecStatus.Failed;
                    }
                    detailReason = "staged_identity_mismatch";
                    return BatchItemExecStatus.SkippedDrifted;
                }

                // Atomically move from private 0700 stage dir to destination via RENAME_EXCL!
                if (!TryAtomicUniqueRenameIntoDirMac(stageDirFd, uniqueStageName, destDirFd, destDir, t.FileName, out finalDstPath, out _, out int finErr))
                {
                    rollbackAttempted = true;
                    bool rolledBack = PosixFs.TryRenameAtExcl(stageDirFd, uniqueStageName, h.ParentDirFd, t.FileName, out _);
                    if (rolledBack) inStage = false;
                    else
                    {
                        detailReason = "rollback_failed:" + stagingPath;
                        return BatchItemExecStatus.Failed;
                    }
                    if (finErr == PosixFs.EXDEV)
                    {
                        fallbackCrossVol = true;
                        return BatchItemExecStatus.Failed;
                    }
                    detailReason = $"dest_rename_failed_errno_{finErr}";
                    return BatchItemExecStatus.Failed;
                }
                inStage = false;
                PosixFs.FsyncHandle(destDirFd, out _);
                return BatchItemExecStatus.Succeeded;
            }
        }
        catch (Exception ex)
        {
            detailReason = ex.Message;
            return BatchItemExecStatus.Failed;
        }
        finally
        {
            if (inStage && !rollbackAttempted)
            {
                try
                {
                    if (PosixFs.TryOpenDirAtNoFollow(h.ParentDirFd, stageDirName, out var sfd, out _))
                    {
                        using (sfd)
                        {
                            bool rolledBack = PosixFs.TryRenameAtExcl(sfd, uniqueStageName, h.ParentDirFd, t.FileName, out _);
                            if (rolledBack) inStage = false;
                        }
                    }
                }
                catch { }
            }
            if (inStage) detailReason = "rollback_failed:" + stagingPath;
            TryCleanupEmptyStageDirBestEffort(h.ParentDirFd, stageDirName);
        }
    }

    private static BatchItemExecStatus ExecuteCrossVolumeFdMoveMac(
        VerifiedTargetHandles h, SafeFileHandle destDirFd, string destDir,
        out string finalDstPath, out string detailReason)
    {
        finalDstPath = "";
        detailReason = "";
        var t = h.Target;
        SafeFileHandle srcFd = h.SrcFd;
        if (srcFd == null || srcFd.IsInvalid || srcFd.IsClosed)
        {
            detailReason = "invalid_src_fd";
            return BatchItemExecStatus.Failed;
        }

        string tmpName = ".kokomi-move-" + Guid.NewGuid().ToString("N") + ".tmp";
        string tmpPath = Path.Combine(destDir, tmpName);
        bool tmpCreated = false;
        string finalName = "";
        bool destFinalized = false;

        try
        {
            // 1) Stream strictly from carried verified src_fd to destination temp
            byte[] buf = new byte[65536];
            long totalRead = 0;
            using (var tmpFs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                tmpCreated = true;
                while (true)
                {
                    int n = RandomAccess.Read(srcFd, buf, totalRead);
                    if (n <= 0) break;
                    tmpFs.Write(buf, 0, n);
                    totalRead += n;
                    if (totalRead > t.Physical.Size + 65536L) break;
                }

                MaybeRunBatchTestHookMac("KOKOMI_TEST_BATCH_AFTER_READ_HOOK", matchPath: t.Path);

                // 2) Re-verify fstat(src_fd) full 4-tuple BEFORE finalizing destination!
                if (!PosixFs.TryFStat(srcFd, out var afterId, out _)
                    || !afterId.MatchesFull4Tuple(in t.Physical)
                    || totalRead != t.Physical.Size)
                {
                    detailReason = "rewritten_during_read";
                    return BatchItemExecStatus.SkippedDrifted;
                }

                tmpFs.Flush();
                PosixFs.TryFutimens(tmpFs.SafeFileHandle, t.Physical.MtimeTicks, out _);
                PosixFs.FsyncHandle(tmpFs.SafeFileHandle, out _);
            }

            if (!TryAtomicUniqueRenameIntoDirMac(destDirFd, tmpName, destDirFd, destDir, t.FileName, out finalDstPath, out finalName, out int renErr))
            {
                detailReason = $"dest_rename_failed_errno_{renErr}";
                return BatchItemExecStatus.Failed;
            }
            tmpCreated = false;
            destFinalized = true;
            PosixFs.FsyncHandle(destDirFd, out _);

            // 3) Unlink source via private 0700 staging full-4-tuple verified unlink protocol!
            if (!TryOpenOrCreatePrivateStageDir(h.ParentDirFd, t.ParentDir, t.Vol.MountRoot, t.Vol.FsidLo, t.Vol.FsidHi,
                out var stageDirFd, out _, out string stageErr))
            {
                PosixFs.TryUnlinkAt(destDirFd, finalName, removeDir: false, out _);
                destFinalized = false;
                detailReason = "stage_dir_failed:" + stageErr;
                return BatchItemExecStatus.Failed;
            }

            string stageDirName = TrashStageDirName;
            string uniqueStageName = $"xu_{Guid.NewGuid():N}_{t.RecId}";
            try
            {
                using (stageDirFd)
                {
                    if (!PosixFs.TryRenameAtExcl(h.ParentDirFd, t.FileName, stageDirFd, uniqueStageName, out int stRenErr))
                    {
                        PosixFs.TryUnlinkAt(destDirFd, finalName, removeDir: false, out _);
                        destFinalized = false;
                        detailReason = stRenErr == PosixFs.ENOENT ? "source_missing_before_unlink" : $"stage_unlink_rename_errno_{stRenErr}";
                        return stRenErr == PosixFs.ENOENT ? BatchItemExecStatus.SkippedDrifted : BatchItemExecStatus.Failed;
                    }

                    MaybeRunBatchTestHookMac("KOKOMI_TEST_BATCH_AFTER_STAGE_HOOK", stagingPath: Path.Combine(t.ParentDir, stageDirName, uniqueStageName));
                    if (!PosixFs.TryOpenAtNoFollow(stageDirFd, uniqueStageName, out var stagedFd, out int openErr))
                    {
                        bool rolledBack = PosixFs.TryRenameAtExcl(stageDirFd, uniqueStageName, h.ParentDirFd, t.FileName, out _);
                        PosixFs.TryUnlinkAt(destDirFd, finalName, removeDir: false, out _);
                        destFinalized = false;
                        detailReason = rolledBack ? (openErr == PosixFs.ELOOP ? "staged_symlink_detected" : $"staged_open_errno_{openErr}") : "rollback_failed:" + Path.Combine(t.ParentDir, stageDirName, uniqueStageName);
                        return rolledBack ? BatchItemExecStatus.SkippedDrifted : BatchItemExecStatus.Failed;
                    }

                    PosixFileIdentity stagedId;
                    bool statOk;
                    using (stagedFd) { statOk = PosixFs.TryFStat(stagedFd, out stagedId, out _); }
                    if (!statOk || !stagedId.MatchesFull4Tuple(in t.Physical))
                    {
                        bool rolledBack = PosixFs.TryRenameAtExcl(stageDirFd, uniqueStageName, h.ParentDirFd, t.FileName, out _);
                        PosixFs.TryUnlinkAt(destDirFd, finalName, removeDir: false, out _);
                        destFinalized = false;
                        detailReason = rolledBack ? "staged_identity_mismatch" : "rollback_failed:" + Path.Combine(t.ParentDir, stageDirName, uniqueStageName);
                        return rolledBack ? BatchItemExecStatus.SkippedDrifted : BatchItemExecStatus.Failed;
                    }

                    if (!PosixFs.TryUnlinkAt(stageDirFd, uniqueStageName, removeDir: false, out int ulErr) && ulErr != PosixFs.ENOENT)
                    {
                        bool rolledBack = PosixFs.TryRenameAtExcl(stageDirFd, uniqueStageName, h.ParentDirFd, t.FileName, out _);
                        PosixFs.TryUnlinkAt(destDirFd, finalName, removeDir: false, out _);
                        destFinalized = false;
                        detailReason = rolledBack ? $"unlink_failed_errno_{ulErr}" : "rollback_failed:" + Path.Combine(t.ParentDir, stageDirName, uniqueStageName);
                        return BatchItemExecStatus.Failed;
                    }
                }
            }
            finally
            {
                TryCleanupEmptyStageDirBestEffort(h.ParentDirFd, stageDirName);
            }

            destFinalized = false; // keep finalized destination!
            return BatchItemExecStatus.Succeeded;
        }
        catch (Exception ex)
        {
            detailReason = ex.Message;
            return BatchItemExecStatus.Failed;
        }
        finally
        {
            if (tmpCreated)
            {
                try { PosixFs.TryUnlinkAt(destDirFd, tmpName, removeDir: false, out _); } catch { }
            }
            if (destFinalized && !string.IsNullOrEmpty(finalName))
            {
                try { PosixFs.TryUnlinkAt(destDirFd, finalName, removeDir: false, out _); } catch { }
            }
        }
    }

    private static Dictionary<string, object> ExecuteFdBoundMoveBatchMac(
        MacBatchManifest manifest, List<MacBatchManifestTarget> effectiveTargets, string targetDir, out int statusCode)
    {
        statusCode = 200;
        if (string.IsNullOrEmpty(targetDir))
        {
            targetDir = PickPathOnUiThread("export_folder", "",
                string.Format("选择目标文件夹（将移动{0}的 {1} 张图片）", manifest.IsSelection ? "勾选" : "当前命中", effectiveTargets.Count));
            if (string.IsNullOrEmpty(targetDir))
                return new Dictionary<string, object> { { "cancelled", true } };
        }
        lock (_moveLock)
        {
            // STRICT TWIN BOUNDARY: verifyTwin = false ALWAYS for Move!
            bool directCarry = effectiveTargets.Count <= BatchDirectCarryMaxFiles;
            if (!TryPreflightAllTargetsMac(effectiveTargets, verifyTwin: false, carryHandles: directCarry,
                out var carried, out string failReason, out string driftedPath))
            {
                statusCode = 409;
                return BatchConflict(failReason, "目标文件在确认后已变化或不可读，已取消本次批量移动（未做任何改动）。", driftedPath);
            }

            try
            {
                try { Directory.CreateDirectory(targetDir); }
                catch (Exception ex) { return new Dictionary<string, object> { { "error", "无法创建目标文件夹：" + ex.Message } }; }
                string normTarget = NormDir(targetDir);
                if (!PosixFs.TryOpenDirNoFollow(normTarget, out var destDirFd, out int dErr))
                    return new Dictionary<string, object> { { "error", $"无法安全打开目标文件夹（errno={dErr}）" } };

                using (destDirFd)
                {
                    if (!PosixFs.TryFStatFs(destDirFd, out var destVol, out int sfErr, normTarget)
                        || !PosixFs.TryFStat(destDirFd, out var destDirStat, out sfErr))
                        return new Dictionary<string, object> { { "error", $"无法校验目标文件夹属性（errno={sfErr}）" } };

                    var succeeded = new List<Dictionary<string, object>>();
                    var skippedDrifted = new List<Dictionary<string, object>>();
                    var failed = new List<Dictionary<string, object>>();
                    var moves = new List<KeyValuePair<ImageRecord, string>>();
                    var undoEntries = new List<MoveUndoEntry>();
                    int skipSameDir = 0;

                    void HandleMoveResult(MacBatchManifestTarget t, BatchItemExecStatus outcome, string dstPath, string reason)
                    {
                        if (outcome == BatchItemExecStatus.Succeeded)
                        {
                            long dstMtime = PosixFs.TryLStat(dstPath, out var dstSt, out _) ? dstSt.MtimeTicks : t.Physical.MtimeTicks;
                            succeeded.Add(new Dictionary<string, object>
                            {
                                { "id", t.RecId },
                                { "src", t.Path },
                                { "dst", dstPath },
                                { "twin_used", false }
                            });
                            undoEntries.Add(new MoveUndoEntry
                            {
                                src = t.Path,
                                dst = dstPath,
                                size = t.Physical.Size,
                                mtime = dstMtime
                            });
                            if (t.SourceRecord != null)
                                moves.Add(new KeyValuePair<ImageRecord, string>(t.SourceRecord, dstPath));
                        }
                        else if (outcome == BatchItemExecStatus.SkippedSameDir)
                        {
                            skipSameDir++;
                        }
                        else if (outcome == BatchItemExecStatus.SkippedDrifted)
                        {
                            skippedDrifted.Add(new Dictionary<string, object>
                            {
                                { "id", t.RecId }, { "path", t.Path }, { "reason", reason }
                            });
                        }
                        else
                        {
                            failed.Add(new Dictionary<string, object>
                            {
                                { "id", t.RecId }, { "path", t.Path }, { "reason", reason },
                                { "recovery_path", reason.StartsWith("rollback_failed:", StringComparison.Ordinal) ? reason.Substring("rollback_failed:".Length) : "" }
                            });
                        }
                    }

                    if (directCarry)
                    {
                        MaybeRunBatchTestHookMac("KOKOMI_TEST_BATCH_AFTER_PREFLIGHT_HOOK");
                        for (int i = 0; i < carried.Count; i++)
                        {
                            var h = carried[i];
                            var outcome = ExecuteFdBoundMoveItemMac(h, destDirFd, normTarget, in destVol, in destDirStat, out string dstPath, out string reason);
                            HandleMoveResult(h.Target, outcome, dstPath, reason);
                        }
                    }
                    else
                    {
                        int idx = 0;
                        int chunkIndex = 0;
                        while (idx < effectiveTargets.Count)
                        {
                            MaybeRunBatchTestHookMac("KOKOMI_TEST_BATCH_BEFORE_CHUNK_HOOK", chunkIndex: chunkIndex);
                            var chunkHandles = new List<VerifiedTargetHandles>();
                            int openFds = 0;
                            try
                            {
                                while (idx < effectiveTargets.Count && chunkHandles.Count < BatchChunkMaxFiles)
                                {
                                    var t = effectiveTargets[idx];
                                    const int neededFds = 2;
                                    if (chunkHandles.Count > 0 && openFds + neededFds > BatchChunkMaxOpenFds)
                                        break;
                                    idx++;
                                    if (!TryOpenAndVerifyTargetMac(t, verifyTwin: false, out var ch, out string cFail))
                                    {
                                        skippedDrifted.Add(new Dictionary<string, object>
                                        {
                                            { "id", t.RecId }, { "path", t.Path }, { "reason", cFail }
                                        });
                                        continue;
                                    }
                                    chunkHandles.Add(ch);
                                    openFds += neededFds;
                                }

                                MaybeRunBatchTestHookMac("KOKOMI_TEST_BATCH_AFTER_PREFLIGHT_HOOK", chunkIndex: chunkIndex);

                                for (int k = 0; k < chunkHandles.Count; k++)
                                {
                                    var ch = chunkHandles[k];
                                    var outcome = ExecuteFdBoundMoveItemMac(ch, destDirFd, normTarget, in destVol, in destDirStat, out string dstPath, out string reason);
                                    HandleMoveResult(ch.Target, outcome, dstPath, reason);
                                }
                            }
                            finally
                            {
                                DisposeHandlesList(chunkHandles);
                            }
                            chunkIndex++;
                        }
                    }


                    bool canUndo = false;
                    if (moves.Count > 0)
                    {
                        var log = new MoveUndoLog
                        {
                            target_dir = normTarget,
                            time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                            items = undoEntries
                        };
                        ApplyMovedRecords(moves);
                        try { WriteTextAtomic(MoveUndoPath, NewJson().Serialize(log), false); canUndo = true; }
                        catch (Exception ex) { LogError("保存移动记录失败（无法撤销这次移动）", ex); }
                        LogInfo("批量移动 " + moves.Count + " 张到 " + normTarget);
                    }

                    return new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "mode", "move" },
                        { "ok_count", succeeded.Count },
                        { "moved", succeeded.Count },
                        { "skip_count", skipSameDir + skippedDrifted.Count },
                        { "skipped", skipSameDir + skippedDrifted.Count },
                        { "drifted_count", skippedDrifted.Count },
                        { "fail_count", failed.Count },
                        { "errors", failed.Count },
                        { "target_dir", normTarget },
                        { "can_undo", canUndo },
                        { "manifest_id", manifest.ManifestId },
                        { "succeeded", succeeded },
                        { "skipped_drifted", skippedDrifted },
                        { "failed", failed }
                    };
                }
            }
            finally { DisposeHandlesList(carried); }
        }
    }

    private static bool CheckCollapsedStackConfirmationMac(
        MacBatchManifest manifest, Dictionary<string, object> body, out Dictionary<string, object> conflictResponse)
    {
        conflictResponse = null;
        if (manifest == null) return true;
        int expPhys = GetBodyInt(body, "expected_physical_count", -1);
        if (expPhys >= 0 && expPhys != manifest.PhysicalCount)
        {
            conflictResponse = BatchConflict("physical_count_changed",
                "实际物理文件数量与确认值不一致，已取消操作，请重新确认。",
                "",
                new Dictionary<string, object>
                {
                    { "count_changed", true },
                    { "physical_count", manifest.PhysicalCount },
                    { "expected_physical_count", expPhys },
                    { "count", manifest.OrderedTargets.Count }
                });
            return false;
        }
        if (manifest.CollapsedStackCount > 0 && !GetBodyBool(body, "confirm_stack_members", false))
        {
            conflictResponse = BatchConflict("stack_confirmation_required",
                $"当前视图包含 {manifest.CollapsedStackCount} 组未展开的相同图片堆叠（隐藏 {manifest.HiddenStackMemberCount} 张成员，本次将涉及 {manifest.PhysicalCount} 个物理文件），请先展开堆叠或明确确认物理文件数量后再执行。",
                "",
                new Dictionary<string, object>
                {
                    { "stack_confirmation_required", true },
                    { "visible_count", manifest.VisibleCount },
                    { "collapsed_stack_count", manifest.CollapsedStackCount },
                    { "hidden_stack_member_count", manifest.HiddenStackMemberCount },
                    { "physical_count", manifest.PhysicalCount },
                    { "count", manifest.OrderedTargets.Count }
                });
            return false;
        }
        return true;
    }

    // ---------- HTTP Entry Points ----------
    private static Dictionary<string, object> HandleMacCountManifest(Dictionary<string, object> body, out int statusCode)
    {
        statusCode = 200;
        var spec = ParseFilterSpec(body);
        var ids = GetBodyIntList(body, "ids");
        string actionKind = NormalizeBatchActionKind(body, "preview");
        bool sameOne = GetBodyBool(body, "same_one", false);

        if (IsTrashSourceSpec(spec) && (actionKind == "copy" || actionKind == "move" || actionKind == "viewer" || actionKind == "delete"))
        {
            statusCode = 400;
            return new Dictionary<string, object>
            {
                { "error", "回收站视图仅支持还原或彻底删除。" },
                { "trash_blocked_action", true }
            };
        }

        var manifest = BuildBatchManifestMac(spec, ids, actionKind, sameOne, storeInCache: true);
        if (manifest.SourceIsTrash && (actionKind == "copy" || actionKind == "move" || actionKind == "viewer" || actionKind == "delete"))
        {
            statusCode = 400;
            return new Dictionary<string, object>
            {
                { "error", "回收站里的图片仅支持还原或彻底删除。" },
                { "trash_blocked_action", true }
            };
        }

        return new Dictionary<string, object>
        {
            { "count", manifest.OrderedTargets.Count },
            { "count_one", manifest.CountOne },
            { "physical_count", manifest.PhysicalCount },
            { "visible_count", manifest.VisibleCount },
            { "collapsed_stack_count", manifest.CollapsedStackCount },
            { "hidden_stack_member_count", manifest.HiddenStackMemberCount },
            { "stack_confirmation_required", manifest.CollapsedStackCount > 0 },
            { "foreign_count", manifest.ForeignCount },
            { "library_scopes", manifest.LibraryScopes },
            { "data_version", manifest.DataVersion },
            { "library_key", manifest.LibraryKey },
            { "action_kind", manifest.ActionKind },
            { "manifest_id", manifest.ManifestId }
        };
    }

    private static Dictionary<string, object> HandleMacBatchExport(Dictionary<string, object> body, out int statusCode)
    {
        statusCode = 200;
        string mode = GetBodyStr(body, "mode", "copy").Trim().ToLowerInvariant();
        if (mode != "move") mode = "copy";
        bool isMove = mode == "move";
        string manifestId = GetBodyStr(body, "manifest_id", "").Trim();
        var spec = ParseFilterSpec(body);
        var ids = GetBodyIntList(body, "ids");
        bool sameOne = GetBodyBool(body, "same_one", false);
        string targetDir = GetBodyStr(body, "target_dir", "").Trim();
        int expectedCount = GetBodyInt(body, "expected_count", -1);

        if (IsTrashSourceSpec(spec))
        {
            statusCode = 400;
            return new Dictionary<string, object>
            {
                { "error", "回收站里的图片不能批量移动或复制，请先还原。" },
                { "trash_blocked_action", true }
            };
        }

        MacBatchManifest manifest;
        List<MacBatchManifestTarget> effectiveTargets;
        if (!string.IsNullOrEmpty(manifestId))
        {
            manifest = TryGetBatchManifestMac(manifestId);
            if (manifest != null && manifest.SourceIsTrash)
            {
                statusCode = 400;
                return new Dictionary<string, object> { { "error", "回收站里的图片不能批量移动或复制，请先还原。" }, { "trash_blocked_action", true } };
            }
            if (!ValidateManifestForExecutionMac(manifest, mode, sameOne, body.ContainsKey("same_one"), expectedCount, out effectiveTargets, out var conflictResp))
            {
                statusCode = 409;
                return conflictResp;
            }
        }
        else
        {
            manifest = BuildBatchManifestMac(spec, ids, mode, sameOne, storeInCache: false);
            if (manifest.SourceIsTrash)
            {
                statusCode = 400;
                return new Dictionary<string, object>
                {
                    { "error", "回收站里的图片不能批量移动或复制，请先还原。" },
                    { "trash_blocked_action", true }
                };
            }
            effectiveTargets = manifest.OrderedTargets;
            if (expectedCount >= 0 && expectedCount != effectiveTargets.Count)
            {
                statusCode = 409;
                return BatchConflict("count_changed", "期间图片数量已变化，请重新确认。", "", new Dictionary<string, object>
                {
                    { "count_changed", true },
                    { "count", effectiveTargets.Count },
                    { "expected", expectedCount }
                });
            }
        }

        if (effectiveTargets.Count == 0)
            return new Dictionary<string, object> { { "error", manifest.IsSelection ? "选中的图片已不存在，请重新勾选。" : "当前筛选结果为空，没有可处理的图片。" } };

        if (IsAnyRecordTrashed(effectiveTargets.Select(t => t.SourceRecord).ToList()))
        {
            statusCode = 400;
            return new Dictionary<string, object>
            {
                { "error", "回收站里的图片不能批量移动或复制，请先还原。" },
                { "trash_blocked_action", true }
            };
        }

        if (!isMove)
            return ExecuteFdBoundCopyBatchMac(manifest, effectiveTargets, targetDir, out statusCode);

        // Collapsed stacks on Move require explicit expansion or explicit confirmation of exact physical count
        if (!CheckCollapsedStackConfirmationMac(manifest, body, out var stackConflict))
        {
            statusCode = 409;
            return stackConflict;
        }

        // Foreign temporary IDs on Move require explicit scope disclosure (via manifest_id or confirm_foreign_scope)
        bool confirmForeign = GetBodyBool(body, "confirm_foreign_scope", false);
        if (manifest.ForeignCount > 0 && string.IsNullOrEmpty(manifestId) && !confirmForeign)
        {
            statusCode = 409;
            return BatchConflict("foreign_scope_confirmation_required",
                $"本次批量移动包含 {manifest.ForeignCount} 张其他图库的图片，请先预览确认图库范围后再执行。",
                "",
                new Dictionary<string, object>
                {
                    { "foreign_scope_confirmation_required", true },
                    { "foreign_count", manifest.ForeignCount },
                    { "library_scopes", manifest.LibraryScopes }
                });
        }

        return ExecuteFdBoundMoveBatchMac(manifest, effectiveTargets, targetDir, out statusCode);
    }

    private static Dictionary<string, object> HandleMacOpenFilteredViewer(Dictionary<string, object> body, out int statusCode)
    {
        statusCode = 200;
        string manifestId = GetBodyStr(body, "manifest_id", "").Trim();
        var vspec = ParseFilterSpec(body);
        var vids = GetBodyIntList(body, "ids");
        int expectedCount = GetBodyInt(body, "expected_count", -1);

        if (IsTrashSourceSpec(vspec))
        {
            statusCode = 400;
            return new Dictionary<string, object>
            {
                { "error", "回收站里的图片不支持外部翻看，请先还原。" },
                { "trash_blocked_action", true }
            };
        }

        List<ImageRecord> targets;
        List<MacBatchManifestTarget> viewerTargets;
        if (!string.IsNullOrEmpty(manifestId))
        {
            var manifest = TryGetBatchManifestMac(manifestId);
            if (manifest != null && manifest.SourceIsTrash)
            {
                statusCode = 400;
                return new Dictionary<string, object> { { "error", "回收站里的图片不支持外部翻看，请先还原。" }, { "trash_blocked_action", true } };
            }
            if (!ValidateManifestForExecutionMac(manifest, "viewer", sameOne: false, sameOneExplicit: false, expectedCount, out viewerTargets, out var conflictResp))
            {
                statusCode = 409;
                return conflictResp;
            }
            targets = viewerTargets.Select(t => t.SourceRecord).Where(r => r != null).ToList();
            vspec = manifest.Spec ?? vspec;
            vids = manifest.ExplicitIds;
        }
        else
        {
            var snapshot = BuildBatchManifestMac(vspec, vids, "viewer", sameOne: false, storeInCache: false);
            viewerTargets = snapshot.OrderedTargets;
            targets = viewerTargets.Select(t => t.SourceRecord).Where(r => r != null).ToList();
            if (expectedCount >= 0 && expectedCount != targets.Count)
            {
                statusCode = 409;
                return BatchConflict("count_changed", "期间图片数量已变化，请重新确认。", "", new Dictionary<string, object>
                {
                    { "count_changed", true },
                    { "count", targets.Count },
                    { "expected", expectedCount }
                });
            }
        }

        if (IsAnyRecordTrashed(targets))
        {
            statusCode = 400;
            return new Dictionary<string, object>
            {
                { "error", "回收站里的图片不支持外部翻看，请先还原。" },
                { "trash_blocked_action", true }
            };
        }

        if (vspec.stack && vids.Count == 0 && vspec.similar_to <= 0 && vspec.same_image_to <= 0
            && vspec.same_prompt_to <= 0 && vspec.ph_rule == null && vspec.ph_rule_error == null)
        {
            targets = StackRecords(targets, vspec.open_stacks, out _, out _);
        }

        var selectedIds = new HashSet<int>(targets.Select(r => r.id));
        viewerTargets = viewerTargets.Where(t => selectedIds.Contains(t.RecId)).ToList();
        bool directCarry = viewerTargets.Count <= BatchDirectCarryMaxFiles;
        if (!TryPreflightAllTargetsMac(viewerTargets, verifyTwin: false, carryHandles: directCarry,
            out var carried, out string failReason, out string driftedPath))
        {
            statusCode = 409;
            return BatchConflict(failReason, "目标文件在确认后已变化或不可读，已取消外部翻看。", driftedPath);
        }
        try
        {
            return OpenFilteredInViewer(
                targets,
                GetBodyInt(body, "selected_id", -1),
                GetBodyStr(body, "selected_path", ""),
                GetBodyInt(body, "fallback_id", -1),
                GetBodyBool(body, "use_tiefsee", _config.use_tiefsee), viewerTargets, carried);
        }
        finally { DisposeHandlesList(carried); }
    }

    private static Dictionary<string, object> HandleMacDeleteImages(Dictionary<string, object> body, out int statusCode)
    {
        statusCode = 200;
        var spec = ParseFilterSpec(body);
        if (IsTrashSourceSpec(spec))
        {
            statusCode = 400;
            return new Dictionary<string, object>
            {
                { "error", "回收站里的图片不能再次移入回收站，请选择还原或彻底删除。" },
                { "trash_blocked_action", true }
            };
        }

        // LAN mobile delete MUST always go through MoveToTrashMac's per-device run_id physical snapshot binding & pre-commit revocation check.
        if (_activeRequestIsLan)
            return MoveToTrash(body);

        string manifestId = GetBodyStr(body, "manifest_id", "").Trim();
        int expectedCount = GetBodyInt(body, "expected_count", -1);
        if (!string.IsNullOrEmpty(manifestId))
        {
            var manifest = TryGetBatchManifestMac(manifestId);
            if (manifest != null && manifest.SourceIsTrash)
            {
                statusCode = 400;
                return new Dictionary<string, object> { { "error", "回收站里的图片不能再次移入回收站，请选择还原或彻底删除。" }, { "trash_blocked_action", true } };
            }
            if (!ValidateManifestForExecutionMac(manifest, "delete", sameOne: false, sameOneExplicit: false, expectedCount, out var effectiveTargets, out var conflictResp))
            {
                statusCode = 409;
                return conflictResp;
            }
            if (!CheckCollapsedStackConfirmationMac(manifest, body, out var stackConflict))
            {
                statusCode = 409;
                return stackConflict;
            }
            return MoveToTrashWithManifestMac(manifest, effectiveTargets, body, out statusCode);
        }

        if (spec.stack)
        {
            var ids = GetBodyIntList(body, "ids");
            var stackCheckManifest = BuildBatchManifestMac(spec, ids, "delete", sameOne: false, storeInCache: false);
            if (!CheckCollapsedStackConfirmationMac(stackCheckManifest, body, out var stackConflict))
            {
                statusCode = 409;
                return stackConflict;
            }
        }

        return MoveToTrashMac(body);
    }
}
