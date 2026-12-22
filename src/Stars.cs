using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TiefseeFilterApp
{
    // === 图片星标：exe 同目录 image_stars.json ===
    // 键 = NTQQ 文件名中的 32 位 MD5（同一张图的 Ori / Thumb 副本共用一个星标，重扫、切目录都不丢）；
    // 非 NTQQ 文件名则用 "path:" + 小写完整路径。值 = 打星时间（Unix 毫秒）。
    // 2026-12-02（审查 D4）：读不出星标文件时不再当成「没有星标」，而是本次先不显示、稍后重试，期间拒绝保存，绝不覆盖历史星标。
    internal static partial class Program
    {
        private static readonly object _starLock = new object();
        private static Dictionary<string, long> _stars;
        private static DateTime _starsRetryAt = DateTime.MinValue;
        private static string StarsPath { get { return Path.Combine(DataDir, "image_stars.json"); } }

        private static string AlternatePathStarKey(string path)
        {
#if MACOS
            if (string.IsNullOrEmpty(path)) return "";
            if (path.StartsWith("/private/var/", StringComparison.Ordinal) ||
                path.StartsWith("/private/tmp/", StringComparison.Ordinal) ||
                path.StartsWith("/private/etc/", StringComparison.Ordinal))
                return "path:" + PathKey(path.Substring("/private".Length));
            if (path.StartsWith("/var/", StringComparison.Ordinal) ||
                path.StartsWith("/tmp/", StringComparison.Ordinal) ||
                path.StartsWith("/etc/", StringComparison.Ordinal))
                return "path:" + PathKey("/private" + path);
#endif
            return "";
        }

        private static string StarKeyOf(string path)
        {
            string md5 = ExtractNtqqMd5Key(path);
            return !string.IsNullOrEmpty(md5) ? md5 : "path:" + PathKey(path);
        }

        /// <summary>记录上已有 qq_media_key 或 content_md5 时优先取之；仅用于默认键生成与兼容查找，所有读取需通过 alias 辅助匹配旧 path 键。</summary>
        private static string StarKeyOf(ImageRecord r)
        {
            if (r == null) return "";
            if (!string.IsNullOrEmpty(r.md5)) return r.md5;
            if (!string.IsNullOrEmpty(r.content_md5)) return r.content_md5;
            return StarKeyOf(r.path);
        }

        private static bool IsStarredKeyMatch(HashSet<string> starSnap, string qqMediaKey, string contentMd5, string path)
        {
            if (starSnap == null || starSnap.Count == 0) return false;
            if (!string.IsNullOrEmpty(qqMediaKey) && starSnap.Contains(qqMediaKey)) return true;
            if (!string.IsNullOrEmpty(contentMd5) && starSnap.Contains(contentMd5)) return true;
            if (!string.IsNullOrEmpty(path))
            {
                if (starSnap.Contains("path:" + PathKey(path))) return true;
                string alt = AlternatePathStarKey(path);
                if (alt.Length > 0 && starSnap.Contains(alt)) return true;
            }
            return false;
        }

        private static bool TryGetStarTimeMatch(Dictionary<string, long> starTimes, string qqMediaKey, string contentMd5, string path, out long starTimeMs)
        {
            starTimeMs = 0;
            if (starTimes == null || starTimes.Count == 0) return false;
            if (!string.IsNullOrEmpty(qqMediaKey) && starTimes.TryGetValue(qqMediaKey, out starTimeMs)) return true;
            if (!string.IsNullOrEmpty(contentMd5) && starTimes.TryGetValue(contentMd5, out starTimeMs)) return true;
            if (!string.IsNullOrEmpty(path))
            {
                if (starTimes.TryGetValue("path:" + PathKey(path), out starTimeMs)) return true;
                string alt = AlternatePathStarKey(path);
                if (alt.Length > 0 && starTimes.TryGetValue(alt, out starTimeMs)) return true;
            }
            return false;
        }

        private static bool IsRecordStarred(ImageRecord r, HashSet<string> starSnap)
        {
            if (r == null) return false;
            return IsStarredKeyMatch(starSnap, r.md5, r.content_md5, r.path);
        }

        private static bool TryGetRecordStarTime(ImageRecord r, Dictionary<string, long> starTimes, out long starTimeMs)
        {
            starTimeMs = 0;
            if (r == null) return false;
            return TryGetStarTimeMatch(starTimes, r.md5, r.content_md5, r.path, out starTimeMs);
        }

        private static List<string> CollectStarAliases(ImageRecord rec)
        {
            var list = new List<string>(4);
            if (rec == null) return list;
            if (!string.IsNullOrEmpty(rec.md5)) list.Add(rec.md5);
            if (!string.IsNullOrEmpty(rec.content_md5) && !list.Contains(rec.content_md5)) list.Add(rec.content_md5);
            if (!string.IsNullOrEmpty(rec.path))
            {
                string pk = "path:" + PathKey(rec.path);
                if (!list.Contains(pk)) list.Add(pk);
                string alt = AlternatePathStarKey(rec.path);
                if (alt.Length > 0 && !list.Contains(alt)) list.Add(alt);
            }
            return list;
        }

        /// <summary>返回已载入的星标表；文件暂时读不了时返回 null（调用方按「未知」处理，不得写入）。</summary>
        private static Dictionary<string, long> EnsureStarsLoadedLocked()
        {
            if (_stars != null) return _stars;
            if (DateTime.UtcNow < _starsRetryAt) return null;
            var dict = new Dictionary<string, long>(PathComparer);
            int rc = LoadDataFile(StarsPath, "星标文件", delegate(string text)
            {
                var obj = NewJson().DeserializeObject(text) as IDictionary<string, object>;
                if (obj == null) return false;
                dict.Clear();
                object starsObj;
                var map = obj.TryGetValue("stars", out starsObj) ? starsObj as IDictionary<string, object> : null;
                if (map != null)
                    foreach (var kv in map)
                    {
                        long t; long.TryParse(Convert.ToString(kv.Value, System.Globalization.CultureInfo.InvariantCulture), out t);
                        dict[kv.Key] = t;
                    }
                return true;
            });
            if (rc == LoadIoError)
            {
                _starsRetryAt = DateTime.UtcNow.AddSeconds(15);
                AddDataWarning("stars", "星标文件暂时读不了（可能被其它程序占用），先不显示星标，稍后自动重试；在此期间打星不会保存。");
                return null;
            }
            ClearDataWarning("stars");
            _stars = dict;
            return dict;
        }

        /// <summary>星标键集合的副本，可在锁外随意读取（文件读不了时为空集合）。</summary>
        private static HashSet<string> GetStarKeysSnapshot()
        {
            lock (_starLock)
            {
                var d = EnsureStarsLoadedLocked();
                return d != null ? new HashSet<string>(d.Keys, PathComparer) : new HashSet<string>(PathComparer);
            }
        }

        // 这次运行里刚取消的星标 → 原来的打星时间（只在内存里，最多 5000 条，v2.8）：
        // 只看星标时取消了星标的图仍按原来的位置排；重新点上星标时恢复原来的打星时间（等于撤销）
        private static readonly Dictionary<string, long> _recentUnstarred = new Dictionary<string, long>(PathComparer);

        /// <summary>星标键 → 加星标的时间（Unix 毫秒）的副本；按加星标时间排序用（v2.7）。includeRecent：也带上这次运行里刚取消的。</summary>
        private static Dictionary<string, long> GetStarTimesSnapshot(bool includeRecent = false)
        {
            lock (_starLock)
            {
                var d = EnsureStarsLoadedLocked();
                var res = d != null ? new Dictionary<string, long>(d, PathComparer) : new Dictionary<string, long>(PathComparer);
                if (includeRecent) foreach (var kv in _recentUnstarred) if (!res.ContainsKey(kv.Key)) res[kv.Key] = kv.Value;
                return res;
            }
        }

        private static void SaveStarsLocked(Dictionary<string, long> dict)
        {
            WriteTextAtomic(StarsPath, NewJson().Serialize(new Dictionary<string, object> { { "version", 1 }, { "stars", dict } }), true);
        }

        private static Dictionary<string, object> SetStars(List<int> ids, bool starred)
        {
            var recs = new List<ImageRecord>();
            int missing = 0;
            foreach (int id in ids) { var rec = GetRecordById(id); if (rec != null && rec.origin_tag != "drop") recs.Add(rec); else missing++; } // 拖入查看的临时图不打星
            if (recs.Count == 0)
                return new Dictionary<string, object> { { "error", "这些图片已不在当前列表里（可能被移动、删除或刷新过），请重新选择后再试。" }, { "missing", missing } };
            int changed = 0, total;
            lock (_starLock)
            {
                var dict = EnsureStarsLoadedLocked();
                if (dict == null) return new Dictionary<string, object> { { "error", "星标文件暂时读不了（可能被其它程序占用），这次没有保存，请稍后再试。" } };
                string revErr;
                if (!CheckLanMutationAuthorizedBeforeCommit(out revErr)) return LanRevokedError(revErr);
                long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
                var undo = new Dictionary<string, long>();
                var added = new List<string>();
                var restored = new Dictionary<string, long>();
                foreach (var rec in recs)
                {
                    string canon = StarKeyOf(rec);
                    if (string.IsNullOrEmpty(canon)) continue;
                    var aliases = CollectStarAliases(rec);
                    if (starred)
                    {
                        bool already = false;
                        foreach (string a in aliases) if (dict.ContainsKey(a)) { already = true; break; }
                        if (!already)
                        {
                            long oldT = 0;
                            string restoredAlias = "";
                            foreach (string a in aliases)
                            {
                                if (_recentUnstarred.TryGetValue(a, out oldT)) { restoredAlias = a; break; }
                            }
                            if (restoredAlias.Length > 0)
                            {
                                dict[canon] = oldT;
                                restored[restoredAlias] = oldT;
                                _recentUnstarred.Remove(restoredAlias);
                            }
                            else dict[canon] = now;
                            added.Add(canon); changed++;
                        }
                    }
                    else
                    {
                        bool removedAny = false;
                        foreach (string a in aliases)
                        {
                            long oldT;
                            if (dict.TryGetValue(a, out oldT))
                            {
                                undo[a] = oldT;
                                dict.Remove(a);
                                removedAny = true;
                            }
                        }
                        if (removedAny) changed++;
                    }
                }
                total = dict.Count;
                if (changed > 0)
                {
                    try
                    {
                        SaveStarsLocked(dict);
                        foreach (var kv in undo) { if (_recentUnstarred.Count >= 5000) _recentUnstarred.Clear(); _recentUnstarred[kv.Key] = kv.Value; }
                    }
                    catch (Exception ex)
                    {
                        // 保存失败：内存回滚到保存前，界面与文件保持一致
                        foreach (string k in added) dict.Remove(k);
                        foreach (var kv in undo) dict[kv.Key] = kv.Value;
                        foreach (var kv in restored) _recentUnstarred[kv.Key] = kv.Value;
                        LogError("保存星标文件失败", ex);
                        return new Dictionary<string, object> { { "error", "星标没有保存成功（星标文件可能正被其它程序占用），请稍后再试。" } };
                    }
                }
            }
            return new Dictionary<string, object> { { "ok", true }, { "changed", changed }, { "total", total }, { "starred", starred }, { "missing", missing } };
        }

        /// <summary>文件被移动后，非 NTQQ 文件（"path:" 键）的星标跟着搬到新路径（审查 D13）。NTQQ 文件按 MD5 记，不受影响。</summary>
        private static void MoveStarsForPaths(List<KeyValuePair<string, string>> moves)
        {
            if (moves == null || moves.Count == 0) return;
            lock (_starLock)
            {
                var dict = EnsureStarsLoadedLocked();
                if (dict == null) return;
                int moved = 0;
                foreach (var mv in moves)
                {
                    string oldKey = StarKeyOf(mv.Key), newKey = StarKeyOf(mv.Value);
                    if (oldKey != newKey)
                    {
                        long t;
                        if (dict.TryGetValue(oldKey, out t)) { dict.Remove(oldKey); dict[newKey] = t; moved++; }
                    }
                    string oldPathKey = "path:" + PathKey(mv.Key);
                    string newPathKey = "path:" + PathKey(mv.Value);
                    if (oldPathKey != newPathKey)
                    {
                        long pt;
                        if (dict.TryGetValue(oldPathKey, out pt)) { dict.Remove(oldPathKey); if (!dict.ContainsKey(newPathKey)) dict[newPathKey] = pt; moved++; }
                        string altOld = AlternatePathStarKey(mv.Key);
                        if (altOld.Length > 0 && dict.TryGetValue(altOld, out pt)) { dict.Remove(altOld); if (!dict.ContainsKey(newPathKey)) dict[newPathKey] = pt; moved++; }
                    }
                }
                if (moved > 0) { try { SaveStarsLocked(dict); } catch (Exception ex) { LogError("移动文件后更新星标失败", ex); } }
            }
        }
    }
}
