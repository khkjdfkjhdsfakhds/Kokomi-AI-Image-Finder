using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace TiefseeFilterApp
{
    // === 筛选、排序、分页与模型/目录统计 ===
    internal static partial class Program
    {
        private const string UnknownModelKey = "__none__";

        private static FilterSpec ParseFilterSpec(Dictionary<string, object> body)
        {
            var spec = new FilterSpec
            {
                source = GetBodyStr(body, "source", "all"),
                prompt = GetBodyStr(body, "prompt", ""),
                prompt_scope = GetBodyStr(body, "prompt_scope", "pos").Trim().ToLowerInvariant(),
                only_ids = GetBodyIntList(body, "only_ids"),
                keep_ids = GetBodyIntList(body, "keep_ids"),
                qq = GetBodyStr(body, "qq", ""),
                model = GetBodyStr(body, "model", "").Trim(),
                family = GetBodyStr(body, "family", "").Trim(),
                origin = GetBodyStr(body, "origin", "all").Trim().ToLowerInvariant(),
                sort = GetBodyStr(body, "sort", "new").Trim().ToLowerInvariant(),
                fav_only = GetBodyBool(body, "fav_only", false),
                starred_only = GetBodyBool(body, "starred_only", false),
                star_scope = GetBodyStr(body, "star_scope", "all").Trim(),
                stack = GetBodyBool(body, "stack", false),
                open_stacks = GetBodyStrList(body, "open_stacks", 200),
                date_from = GetBodyStr(body, "date_from", "").Trim(),
                date_to = GetBodyStr(body, "date_to", "").Trim(),
                group = GetBodyStr(body, "group", "").Trim(),
                account = GetBodyStr(body, "account", "").Trim(),
                subdir = GetBodyStr(body, "subdir", "").Trim().Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            };
            if (spec.star_scope.Length == 0) spec.star_scope = "all";
            spec.similar_to = GetBodyInt(body, "similar_to", -1);
            spec.similar_level = GetBodyStr(body, "similar_level", "normal");
            spec.similar_scope = GetBodyStr(body, "similar_scope", "all").Trim().ToLowerInvariant() == "current" ? "current" : "all";
            spec.similar_threshold = Math.Max(50, Math.Min(100, GetBodyInt(body, "similar_threshold", 90)));
            spec.similar_rot = GetBodyBool(body, "similar_rot", true);
            spec.similar_flip = GetBodyBool(body, "similar_flip", true);
            spec.same_prompt_to = GetBodyInt(body, "same_prompt_to", -1);
            spec.same_image_to = GetBodyInt(body, "same_image_to", -1);
            return spec;
        }

        /// <summary>把本地日期 yyyy-MM-dd 转为 UTC ticks；endOfDay 时返回次日 0 点（不含）。解析失败返回 -1。</summary>
        private static long LocalDateToUtcTicks(string s, bool endOfDay)
        {
            DateTime d;
            if (string.IsNullOrEmpty(s) || !DateTime.TryParseExact(s, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out d)) return -1;
            if (endOfDay) d = d.AddDays(1);
            return DateTime.SpecifyKind(d, DateTimeKind.Local).ToUniversalTime().Ticks;
        }

        private static readonly long MinValidChatTimeTicks = new DateTime(2015, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        private static readonly long MaxValidChatTimeTicks = new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        private static readonly long UnixEpochUtcTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

        private static bool IsValidChatTimeTicks(long ticks)
        {
            return ticks >= MinValidChatTimeTicks && ticks <= MaxValidChatTimeTicks;
        }

        private static long ClampUtcTicks(long ticks)
        {
            if (ticks < UnixEpochUtcTicks) return UnixEpochUtcTicks;
            if (ticks > DateTime.MaxValue.Ticks - TimeSpan.TicksPerDay) return DateTime.MaxValue.Ticks - TimeSpan.TicksPerDay;
            return ticks;
        }

        private static bool IsPathSep(char c) { return c == '/' || c == '\\'; }

        private static bool SegmentEqualsIgnoreCase(string s, int start, int len, string target)
        {
            return len == target.Length && string.Compare(s, start, target, 0, len, StringComparison.OrdinalIgnoreCase) == 0;
        }

        private static bool TryParseYearMonthSpan(string s, int start, int len, out int year, out int month)
        {
            year = 0; month = 0;
            if (len != 7 || s[start + 4] != '-') return false;
            for (int i = 0; i < 7; i++)
            {
                if (i == 4) continue;
                char ch = s[start + i];
                if (ch < '0' || ch > '9') return false;
            }
            year = (s[start] - '0') * 1000 + (s[start + 1] - '0') * 100 + (s[start + 2] - '0') * 10 + (s[start + 3] - '0');
            month = (s[start + 5] - '0') * 10 + (s[start + 6] - '0');
            return year >= 2015 && year <= 2099 && month >= 1 && month <= 12;
        }

        private static void PrevSegment(string path, int beforeIdx, out int start, out int len)
        {
            int end = beforeIdx;
            while (end > 0 && IsPathSep(path[end - 1])) end--;
            if (end <= 0) { start = -1; len = 0; return; }
            int s = end;
            while (s > 0 && !IsPathSep(path[s - 1])) s--;
            start = s;
            len = end - s;
        }

        /// <summary>识别 QQ 月份目录（严格要求 .../nt_data/Pic/YYYY-MM/(Ori|Thumb|Tmp)?/...），普通文件夹不再套用 QQ 月份兜底。</summary>
        private static bool TryParseQqMonthFolder(string filePath, out int year, out int month)
        {
            year = 0; month = 0;
            if (string.IsNullOrEmpty(filePath)) return false;
            int slash = Math.Max(filePath.LastIndexOf('/'), filePath.LastIndexOf('\\'));
            if (slash <= 0) return false;
            int nextStart = -1, nextLen = 0;
            int cursor = slash;
            while (cursor > 0)
            {
                int segStart, segLen;
                PrevSegment(filePath, cursor, out segStart, out segLen);
                if (segStart < 0) break;
                int y, m;
                if (TryParseYearMonthSpan(filePath, segStart, segLen, out y, out m))
                {
                    bool validChild = nextStart < 0 ||
                        SegmentEqualsIgnoreCase(filePath, nextStart, nextLen, "Ori") ||
                        SegmentEqualsIgnoreCase(filePath, nextStart, nextLen, "Thumb") ||
                        SegmentEqualsIgnoreCase(filePath, nextStart, nextLen, "Tmp");
                    if (validChild)
                    {
                        int p1Start, p1Len, p2Start, p2Len;
                        PrevSegment(filePath, segStart, out p1Start, out p1Len);
                        if (p1Start >= 0 && SegmentEqualsIgnoreCase(filePath, p1Start, p1Len, "Pic"))
                        {
                            PrevSegment(filePath, p1Start, out p2Start, out p2Len);
                            if (p2Start >= 0 && SegmentEqualsIgnoreCase(filePath, p2Start, p2Len, "nt_data"))
                            {
                                year = y; month = m; return true;
                            }
                        }
                    }
                }
                nextStart = segStart;
                nextLen = segLen;
                cursor = segStart;
            }
            return false;
        }

        private static bool TryResolveQqMonthDisplayTicks(string path, long fileMtimeUtcTicks, out long resolvedUtcTicks)
        {
            resolvedUtcTicks = 0;
            int targetYear, targetMonth;
            if (!TryParseQqMonthFolder(path, out targetYear, out targetMonth)) return false;
            long safeTicks = ClampUtcTicks(fileMtimeUtcTicks);
            DateTime local = new DateTime(safeTicks, DateTimeKind.Utc).ToLocalTime();
            if (local.Year == targetYear && local.Month == targetMonth) return false;
            int ymLocal = local.Year * 12 + local.Month;
            int ymTarget = targetYear * 12 + targetMonth;
            DateTime resolvedLocal;
            if (ymLocal > ymTarget)
            {
                int maxDay = DateTime.DaysInMonth(targetYear, targetMonth);
                resolvedLocal = new DateTime(targetYear, targetMonth, maxDay, 23, 59, 59, DateTimeKind.Local);
            }
            else
            {
                resolvedLocal = new DateTime(targetYear, targetMonth, 1, 0, 0, 0, DateTimeKind.Local);
            }
            resolvedUtcTicks = resolvedLocal.ToUniversalTime().Ticks;
            return true;
        }

        private static string TimeSourceOf(ImageRecord r)
        {
            if (r != null && IsValidChatTimeTicks(r.chat_time)) return "chat";
            long qqTicks;
            if (r != null && TryResolveQqMonthDisplayTicks(r.path, r.mtime, out qqTicks)) return "qq_month";
            return "mtime";
        }

        private static long ResolveDisplayTime(ImageRecord r)
        {
            if (r == null) return 0;
            if (IsValidChatTimeTicks(r.chat_time)) return r.chat_time;
            long qqTicks;
            if (TryResolveQqMonthDisplayTicks(r.path, r.mtime, out qqTicks)) return qqTicks;
            return r.mtime;
        }

        private static long DisplayTimeOf(ImageRecord r)
        {
            if (r == null) return 0;
            if (IsValidChatTimeTicks(r.chat_time)) return r.chat_time;
            return r.display_time > 0 ? r.display_time : ResolveDisplayTime(r);
        }

        private static List<int> GetBodyIntList(Dictionary<string, object> d, string k)
        {
            var res = new List<int>();
            object v;
            if (!d.TryGetValue(k, out v) || v == null || v is string) return res;
            var arr = v as IEnumerable;
            if (arr == null) return res;
            foreach (object o in arr) { int n; if (o != null && int.TryParse(o.ToString(), out n) && n > 0) res.Add(n); }
            return res;
        }

        private static List<ImageRecord> FilterMatchedRecords(FilterSpec spec)
        {
            if (string.Equals((spec.source ?? "").Trim(), "trash", StringComparison.OrdinalIgnoreCase))
                return FilterRecordsFromSnapshot(TrashRecords(), spec);
            List<ImageRecord> snapshot;
            lock (_stateLock) { snapshot = new List<ImageRecord>(_records); }
            return FilterRecordsFromSnapshot(snapshot, spec);
        }

        private static List<ImageRecord> FilterRecordsFromSnapshot(List<ImageRecord> snapshot, FilterSpec spec)
        {
            if (snapshot == null || snapshot.Count == 0) return new List<ImageRecord>();
            string normSrc = (spec.source ?? "all").Trim().ToLowerInvariant();
            string origin = string.IsNullOrEmpty(spec.origin) ? "all" : spec.origin;
            string model = spec.model ?? "";
            string family = spec.family ?? "";
            // 「NAI V5*」= NAI V5 的全部型号（Full / Turbo / Curated / Inpainting / 其它），v2.1 模型下拉里的「NAI V5 全部」
            string familyPrefix = family.Length > 1 && family.EndsWith("*") ? family.Substring(0, family.Length - 1) : null;
            // 子文件夹筛选（v2.2）：相对当前图库目录
            string subdir = (spec.subdir ?? "").Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar), subRoot = null;
            if (subdir.Length > 0) { string cur; int rootCount; lock (_stateLock) { cur = _currentFolder ?? ""; rootCount = _currentRoots.Count; } if (rootCount <= 1 && cur.Length > 0 && Path.IsPathRooted(cur)) subRoot = DirectoryPrefix(cur); }
            var qqTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var favSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<QqFavorite> favSnap;
            List<AccountDescriptor> accountSnap;
            lock (_stateLock)
            {
                favSnap = _config.fav_qqs != null ? new List<QqFavorite>(_config.fav_qqs) : new List<QqFavorite>();
                accountSnap = new List<AccountDescriptor>(_currentAccounts);
            }
            string accountFilterId = spec.account ?? "";
            if (accountFilterId.Length > 0 && !accountSnap.Any(a => string.Equals(a.Id, accountFilterId, StringComparison.OrdinalIgnoreCase)))
            {
                var byLabel = accountSnap.FirstOrDefault(a => string.Equals(a.Label, accountFilterId, StringComparison.OrdinalIgnoreCase));
                if (byLabel != null) accountFilterId = byLabel.Id;
            }
            foreach (var f in favSnap) if (f != null && !string.IsNullOrEmpty(f.qq)) favSet.Add(f.qq);

            foreach (string rawTok in (spec.qq ?? "").Split(new char[] { ',', '，', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string tok = rawTok.Trim();
                if (string.IsNullOrEmpty(tok)) continue;
                qqTargets.Add(tok);
                foreach (var fav in favSnap)
                    if (fav != null && !string.IsNullOrEmpty(fav.qq) && !string.IsNullOrEmpty(fav.note) && fav.note.IndexOf(tok, StringComparison.OrdinalIgnoreCase) >= 0)
                        qqTargets.Add(fav.qq);
                // 非纯数字：按 QQ 昵称 / 群名片模糊找人
                if (!PureQqRe.IsMatch(tok)) lock (_srcLock) { EnsureDirectoriesLoadedLocked(); foreach (string q in FindQqByNameLocked(tok)) qqTargets.Add(q); }
            }
            long groupFilter = 0; bool hasGroupFilter = false;
            if (!string.IsNullOrEmpty(spec.group))
            {
                if (spec.group == "unknown") { groupFilter = -1; hasGroupFilter = true; }
                else if (long.TryParse(spec.group, out groupFilter)) hasGroupFilter = true;
            }

            // 搜索词：空格 = AND，-词 = 排除；加英文/中文双引号 = 精确匹配完整标签（"girl" 不匹配 1girl，可含空格如 "long hair"）
            var includes = new List<string>(); var excludes = new List<string>();
            var exactInc = new List<string>(); var exactExc = new List<string>();
            foreach (Match tm in SearchTokenRe.Matches(spec.prompt ?? ""))
            {
                string tok = tm.Value.Trim();
                bool neg = tok.Length > 1 && tok[0] == '-';
                if (neg) tok = tok.Substring(1);
                bool exact = tok.Length >= 2 && ((tok[0] == '"' && tok[tok.Length - 1] == '"') || (tok[0] == '“' && tok[tok.Length - 1] == '”'));
                if (exact) tok = tok.Substring(1, tok.Length - 2).Trim();
                tok = tok.ToLowerInvariant();
                if (tok.Length == 0 || tok == "-") continue;
                if (exact) (neg ? exactExc : exactInc).Add(tok);
                else (neg ? excludes : includes).Add(tok);
            }
            bool hasTextFilter = includes.Count + excludes.Count + exactInc.Count + exactExc.Count > 0;
            // 中文搜索词只按原文搜（v3.5 去掉了「中文 → 英文标签」词典，用户要求不要关联英文）
            string scope = spec.prompt_scope == "neg" || spec.prompt_scope == "all" ? spec.prompt_scope : "pos";
            bool modelCounts = scope != "neg"; // 只搜负向时不拿模型名匹配
            long fromTicks = LocalDateToUtcTicks(spec.date_from, false), toTicks = LocalDateToUtcTicks(spec.date_to, true);
            var stars = spec.starred_only ? GetStarKeysSnapshot() : null;
            HashSet<int> keepIds = spec.starred_only && spec.keep_ids != null && spec.keep_ids.Count > 0 ? new HashSet<int>(spec.keep_ids) : null;
            HashSet<int> onlyIds = spec.only_ids != null && spec.only_ids.Count > 0 ? new HashSet<int>(spec.only_ids) : null;

            if (hasGroupFilter)
            {
                // 先按群过滤（在该群出现过），再走其余条件
                var inGroup = new List<ImageRecord>();
                lock (_srcLock) { EnsureDirectoriesLoadedLocked(); foreach (var r in snapshot) if (ImageSeenInGroupForRecordLocked(r.md5, r.content_md5, r.size, r.path, groupFilter)) inGroup.Add(r); }
                snapshot = inGroup;
            }
            if (spec.fav_only || qqTargets.Count > 0)
            {
                if (spec.fav_only && favSet.Count == 0) return new List<ImageRecord>();
                var senderMatched = new List<ImageRecord>();
                var reqMd5s = CollectRecordMd5Keys(snapshot);
                lock (_srcLock)
                {
                    EnsureSourcesForMd5sLocked(reqMd5s, false);
                    foreach (var r in snapshot)
                    {
                        if (spec.fav_only && !RecordMatchesSenderQqLocked(r, favSet)) continue;
                        if (qqTargets.Count > 0 && !RecordMatchesSenderQqLocked(r, qqTargets)) continue;
                        senderMatched.Add(r);
                    }
                }
                snapshot = senderMatched;
            }
            var matched = new List<ImageRecord>();
            bool phOn = _config.ph_filter && !spec.starred_only;
            HashSet<SameGroup> dupGroups = normSrc == "dup" ? DupGroupsOf(snapshot) : null;
            char genCode = GenCodeOf(normSrc);
            foreach (var r in snapshot)
            {
                if (onlyIds != null && !onlyIds.Contains(r.id)) continue;
                var m = MetaOf(r);
                // 过滤图（占位元数据）：来源「过滤图」只看命中规则的；总开关打开时命中的图在其它来源里都不出现（回收站与星标不受过滤图隐藏）
                if (normSrc == "filtered") { if (PhRuleOf(r) == null) continue; }
                else if (phOn && normSrc != "trash" && PhRuleOf(r) != null) continue;
                if (normSrc == "filtered" || normSrc == "trash") { }
                else if (normSrc == "anim") { if (!IsAnimRecord(r)) continue; }       // 动图（GIF / WebP，按文件内容识别）
                else if (normSrc == "tomato") { if (!IsTomatoRecord(r)) continue; }
                else if (normSrc == "twin") { if (ReferenceEquals(m, r)) continue; }
                else if (normSrc == "dup") { var g = SameOf(r); if (g == null || !dupGroups.Contains(g)) continue; }
                else if (normSrc == "sprompt") { if (SamePromptCount(r) == 0) continue; }
                else if (normSrc == "ai") { if (m.source == "none" && !IsTomatoRecord(r) && !IsAnimRecord(r)) continue; }
                else if (genCode != '\0')
                {
                    if (m.source != "novelai") continue;
                    string gc = NaiGenOf(m);
                    if (string.IsNullOrEmpty(gc) || gc.IndexOf(genCode) < 0) continue;
                }
                else if (normSrc == "meta") { if (m.source == "none") continue; }      // 有元数据 = 除「无数据」以外的全部（含同图参数借用）
                else if (normSrc != "all" && r.source != normSrc && m.source != normSrc) continue;
                if (origin == "ori" && r.origin_tag != "ori") continue;
                if (origin == "thumb" && r.origin_tag != "thumb") continue;
                if (origin == "other" && !string.IsNullOrEmpty(r.origin_tag)) continue;
                if (accountFilterId.Length > 0 && !RecordHasAccount(r, accountFilterId)) continue;
                if (subRoot != null && !InSubdir(r.path, subRoot, subdir)) continue;
                if (model.Length > 0)
                {
                    if (model == UnknownModelKey) { if (m.source == "none" || !string.IsNullOrEmpty(m.model)) continue; }
                    else if (!string.Equals(m.model, model, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (family.Length > 0)
                {
                    if (family == UnknownModelKey) { if (m.source == "none" || !string.IsNullOrEmpty(m.model)) continue; }
                    else if (familyPrefix != null) { if (!FamilyInGroup(ModelFamilyOf(m), familyPrefix)) continue; }
                    else if (ModelFamilyOf(m) != family) continue;
                }
                long displayTicks = DisplayTimeOf(r);
                if (fromTicks >= 0 && displayTicks < fromTicks) continue;
                if (toTicks >= 0 && displayTicks >= toTicks) continue;
                if (stars != null && !IsRecordStarred(r, stars) && (keepIds == null || !keepIds.Contains(r.id))) continue;
                if (hasTextFilter)
                {
#if MACOS
                    EnsureRecordPayloadLoadedMac(m);
#endif
                    if (m.prompt_lower == null) { int ns; m.prompt_lower = BuildSearchLower(m.prompt ?? "", out ns); m.neg_start = ns; }
                    if (m.model_lower == null) m.model_lower = LowerShared(m.model ?? "");
                    int from, to;
                    bool hasText = PromptRange(m, scope, out from, out to);
                    bool hasModel = modelCounts && !string.IsNullOrEmpty(m.model_lower);
                    if (!hasText && !hasModel) continue; // 与以前一致：有搜索词时不显示没有提示词的图
                    bool ok = true;
                    foreach (string tag in exactInc) if (!MatchesExactTag(m, tag, hasText, from, to, hasModel)) { ok = false; break; }
                    if (!ok) continue;
                    foreach (string tag in exactExc) if (MatchesExactTag(m, tag, hasText, from, to, hasModel)) { ok = false; break; }
                    if (!ok) continue;
                    foreach (string inc in includes)
                    {
                        bool inP = hasText && ContainsIn(m.prompt_lower, inc, from, to);
                        bool inM = hasModel && m.model_lower.IndexOf(inc, StringComparison.Ordinal) >= 0;
                        if (!inP && !inM) { ok = false; break; }
                    }
                    if (!ok) continue;
                    foreach (string exc in excludes)
                    {
                        bool inP = hasText && ContainsIn(m.prompt_lower, exc, from, to);
                        bool inM = hasModel && m.model_lower.IndexOf(exc, StringComparison.Ordinal) >= 0;
                        if (inP || inM) { ok = false; break; }
                    }
                    if (!ok) continue;
                }
                matched.Add(r);
            }
            if (normSrc == "trash" && (string.IsNullOrEmpty(spec.sort) || spec.sort == "new" || spec.sort == "old"))
            {
                var at = TrashTimes();
                Func<ImageRecord, long> t = delegate(ImageRecord r) { long v; return at.TryGetValue(r.id, out v) ? v : 0; };
                return spec.sort == "old"
                    ? matched.OrderBy(t).ThenBy(r => r.mtime).ToList()
                    : matched.OrderByDescending(t).ThenByDescending(r => r.mtime).ToList();
            }
            return SortRecords(matched, spec.sort);
        }

        /// <summary>按搜索范围给出 prompt_lower 里要搜的区间 [from, to)；该范围没有文本时返回 false。</summary>
        private static bool PromptRange(ImageRecord r, string scope, out int from, out int to)
        {
            string t = r.prompt_lower ?? "";
            from = 0; to = t.Length;
            if (t.Length == 0) return false;
            if (scope == "all") return true;
            if (scope == "neg") { if (r.neg_start < 0) return false; from = r.neg_start; return from < to; }
            if (r.neg_start > 0) to = r.neg_start - 1; // 去掉 \u0001 分隔符及之后的负向
            return to > 0;
        }

        private static bool ContainsIn(string text, string tok, int from, int to)
        {
            int count = to - from;
            if (count < tok.Length) return false;
            return text.IndexOf(tok, from, count, StringComparison.Ordinal) >= 0;
        }

        // 英文逗号、顿号也当分隔符：「1girl,solo」等于「1girl solo」（以前英文逗号连着写会当成一个词，审查 S5）
        private static readonly System.Text.RegularExpressions.Regex SearchTokenRe =
            new System.Text.RegularExpressions.Regex(@"-?""[^""]*""|-?“[^”]*”|[^\s，,、]+", System.Text.RegularExpressions.RegexOptions.Compiled);
        private const string TagDelimiters = ",，、\r\n()（）[]{}:：|<>\u0001";

        /// <summary>精确标签匹配：两侧必须是标签分隔符（逗号、换行、括号、冒号等）或区间边界；空格与下划线视为等价；也可精确等于模型名。</summary>
        private static bool MatchesExactTag(ImageRecord r, string tag, bool hasText, int from, int to, bool hasModel)
        {
            if (hasModel && r.model_lower == tag) return true;
            if (!hasText) return false;
            string text = r.prompt_lower;
            if (ContainsDelimitedTag(text, tag, from, to)) return true;
            if (tag.IndexOf(' ') >= 0 && ContainsDelimitedTag(text, tag.Replace(' ', '_'), from, to)) return true;
            if (tag.IndexOf('_') >= 0 && ContainsDelimitedTag(text, tag.Replace('_', ' '), from, to)) return true;
            return false;
        }

        private static bool ContainsDelimitedTag(string text, string tag, int from, int to)
        {
            int idx = from;
            while (idx <= to - tag.Length && (idx = text.IndexOf(tag, idx, to - idx, StringComparison.Ordinal)) >= 0)
            {
                if (IsTagBoundary(text, idx - 1, -1, from, to) && IsTagBoundary(text, idx + tag.Length, 1, from, to)) return true;
                idx++;
            }
            return false;
        }

        private static bool IsTagBoundary(string s, int i, int dir, int from, int to)
        {
            while (i >= from && i < to && (s[i] == ' ' || s[i] == '\t')) i += dir;
            return i < from || i >= to || TagDelimiters.IndexOf(s[i]) >= 0;
        }

        private static List<ImageRecord> SortRecords(List<ImageRecord> list, string sort)
        {
            if (sort == "star_new" || sort == "star_old")
            {
                // 按加星标的时间（v2.7，「只看星标」时默认最近加星标在前）；没打星的排在最后，同一时间按图片新旧
                var times = GetStarTimesSnapshot(true); // 含这次运行里刚取消的星标：只看星标时取消了也留在原来的位置
                Func<ImageRecord, long> st = delegate(ImageRecord r) { long v; return TryGetRecordStarTime(r, times, out v) ? v : long.MinValue; };
                return sort == "star_new"
                    ? list.OrderByDescending(st).ThenByDescending(DisplayTimeOf).ThenByDescending(r => r.id).ToList()
                    : list.OrderBy(r => st(r) == long.MinValue ? 1 : 0).ThenBy(st).ThenByDescending(DisplayTimeOf).ThenByDescending(r => r.id).ToList();
            }
            switch (sort ?? "new")
            {
                case "old": return list.OrderBy(DisplayTimeOf).ThenBy(r => r.id).ToList();
                case "size_desc": return list.OrderByDescending(r => r.size).ThenByDescending(DisplayTimeOf).ThenByDescending(r => r.id).ToList();
                case "size_asc": return list.OrderBy(r => r.size).ThenByDescending(DisplayTimeOf).ThenByDescending(r => r.id).ToList();
                default: return list.OrderByDescending(DisplayTimeOf).ThenByDescending(r => r.id).ToList(); // 稳定排序，新图在前
            }
        }

        /// <summary>多选优先：ids 非空时返回选中的记录（按当前筛选排序在前，其余选中项随后）；否则返回筛选结果。</summary>
        private static List<ImageRecord> ResolveTargetRecords(FilterSpec spec, List<int> ids)
        {
#if MACOS
            return ResolveTargetRecordsMac(spec, ids);
#else
            var filtered = FilterMatchedRecords(spec);
            if (ids == null || ids.Count == 0) return filtered;
            var want = new HashSet<int>(ids);
            var res = new List<ImageRecord>();
            foreach (var r in filtered) if (want.Remove(r.id)) res.Add(r);
            if (want.Count > 0)
            {
                var extra = new List<ImageRecord>();
                lock (_stateLock) { foreach (int id in want) { ImageRecord rec; if (_recordsById.TryGetValue(id, out rec)) extra.Add(rec); } }
                res.AddRange(SortRecords(extra, spec.sort));
            }
            return res;
#endif
        }

        private static Dictionary<string, object> QueryRecords(FilterSpec spec, int page, int pageSize, string jumpDate, int jumpId)
        {
#if MACOS
            return QueryRecordsMac(spec, page, pageSize, jumpDate, jumpId);
#else
            pageSize = ClampPageSize(pageSize);
            List<ImageRecord> matched;
            Dictionary<ImageRecord, int> simDist = null; ImageRecord simTarget = null, simTargetHit = null; int simHashed = 0, simAll = 0, simRemoved = 0;
            if (spec.similar_to > 0)
            {
                // 找相似图：忽略其它筛选条件，按相似度排序；默认在「已有图库」的全部图片里找（SimGlobal.cs），目标图排第一并标「本图」
                simTarget = GetRecordById(spec.similar_to);
                var found = FindSimilarHits(simTarget, spec.similar_threshold, spec.similar_rot, spec.similar_flip, spec.similar_scope != "current", out simHashed, out simAll, out simRemoved);
                matched = new List<ImageRecord>(found.Count);
                simDist = new Dictionary<ImageRecord, int>(found.Count);
                foreach (var h in found) { if (simDist.ContainsKey(h.Rec)) continue; matched.Add(h.Rec); simDist[h.Rec] = h.Dp; if (h.IsTarget) simTargetHit = h.Rec; }
            }
            else matched = FilterMatchedRecords(spec);
            int total = matched.Count;
            int pages = Math.Max(1, (total + pageSize - 1) / pageSize);
            int jumpedIndex = -1;
            // 跳到某一天（按时间排序时）：新→旧排序找第一张不晚于这天结束的图，旧→新找第一张不早于这天开始的图
            if (!string.IsNullOrEmpty(jumpDate) && (spec.sort == "new" || spec.sort == "old" || string.IsNullOrEmpty(spec.sort)))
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
            // 跳到某张图所在的页（大图里翻到页边界、新图提示条定位等）
            if (jumpId > 0) for (int i = 0; i < total; i++) if (matched[i].id == jumpId) { jumpedIndex = i; break; }
            if (jumpedIndex >= 0) page = jumpedIndex / pageSize + 1;
            page = Math.Max(1, Math.Min(page, pages)); // 数据变少后不会停在空页（审查 F3）
            int start = Math.Max(0, (page - 1) * pageSize);
            int end = Math.Min(total, start + pageSize);
            var items = new List<Dictionary<string, object>>();
            var starSnap = GetStarKeysSnapshot();
            var starTimes = spec.sort == "star_new" || spec.sort == "star_old" ? GetStarTimesSnapshot(true) : null; // 按星标排序时带上加星标的日期（网格按它分组）
            var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Dictionary<string, string> acctLabels;
            lock (_stateLock)
            {
                acctLabels = new Dictionary<string, string>(_currentAccounts.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var a in _currentAccounts) if (!string.IsNullOrEmpty(a.Id) && !acctLabels.ContainsKey(a.Id)) acctLabels[a.Id] = a.Label;
            }
            lock (_srcLock)
            {
                EnsureDirectoriesLoadedLocked();
                for (int i = start; i < end; i++)
                {
                    var r = matched[i];
                    var item = ItemJsonLocked(r, starSnap, acctLabels);
                    int sd;
                    if (simDist != null && simDist.TryGetValue(r, out sd))
                    {
                        item["sim"] = (int)Math.Round((64 - sd) * 100.0 / 64);
                        if (ReferenceEquals(r, simTargetHit)) item["is_target"] = true;
                        string lib = ForeignLibName(r.id);
                        if (lib != null) item["lib"] = lib; // 不在当前图库：在哪个图库里
                    }
                    long t;
                    if (starTimes != null && TryGetRecordStarTime(r, starTimes, out t) && t > 0)
                        item["starred_at"] = epoch.AddMilliseconds(t).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                    items.Add(item);
                }
            }
            // 这一页里还没检查过的「无数据」图：排进后台看看是不是小番茄混淆图（公开 v1.0）
            QueueTomatoChecks(matched.GetRange(start, end - start));
            // 后台预热下一页缩略图，翻页时秒开
            int nextEnd = Math.Min(total, end + pageSize);
            ScheduleThumbPrewarm(end < nextEnd ? matched.GetRange(end, nextEnd - end) : new List<ImageRecord>());
            var res = new Dictionary<string, object> { { "total", total }, { "page", page }, { "pages", pages }, { "page_size", pageSize }, { "run_id", RunId }, { "items", items } };
            if (jumpedIndex >= 0 && jumpedIndex < total) res["jump_id"] = matched[jumpedIndex].id;
            if (spec.similar_to > 0)
                res["similar"] = new Dictionary<string, object>
                {
                    { "target_id", spec.similar_to }, { "target_name", simTarget != null ? simTarget.name : "" }, { "scope", spec.similar_scope },
                    { "ok", simTarget != null && simTarget.simHashed }, { "threshold", spec.similar_threshold }, { "rot", spec.similar_rot }, { "flip", spec.similar_flip }, { "removed", simRemoved },
                    { "done", simHashed }, { "total", simAll }, { "running", _simRunning }, { "enabled", _config.sim_index }
                };
            return res;
#endif
        }

        /// <summary>列表里一张图的 JSON（调用方需持有 _srcLock 并已 EnsureSourcesLoadedLocked）。拖入查看的临时记录也用它。</summary>
        private static Dictionary<string, object> ItemJsonLocked(ImageRecord r, HashSet<string> starSnap, Dictionary<string, string> acctLabels = null)
        {
            var d = ItemJsonCoreLocked(r, starSnap, acctLabels);
            if (IsTomatoRecord(r)) d["tomato"] = true; // 小番茄混淆图（显示还原后的样子）
            if (IsAnimRecord(r)) d["anim"] = r.anim == 'w' ? "webp" : "gif"; // 动图：卡片上标「动图」
            var mt = MetaOf(r);
            if (mt.source == "novelai") { string gc = NaiGenOf(mt); if (gc != null) d["gen"] = gc; }
            var tr = TrashInfoOf(r.id);
            if (tr != null) d["trash"] = tr;
            string ph = PhRuleOf(r);
            if (ph != null) d["ph"] = ph;                       // 命中的过滤规则（右栏提示「命中过滤规则」）
            else if (r.phExcRule != null) d["ph_exc"] = r.phExcRule; // 本来会命中，用户标了「不是占位图」
            var g = SameOf(r);
            if (g != null) { d["same_n"] = g.Members.Length; d["same_gid"] = g.Key; }
            int sp = SamePromptCount(r);
            if (sp > 0) d["same_prompt_n"] = sp;
            var tw = TwinOf(r);
            if (tw != null) d["twin"] = new Dictionary<string, object>
            {
                { "source", tw.source }, { "model", tw.model }, { "family", ModelFamilyOf(tw) },
                { "name", tw.name }, { "path", tw.path }, { "size", tw.size },
                { "lib", TwinLibOf(g, tw) }, { "prompt", PromptPreview(tw.prompt) }
            };
            return d;
        }

        /// <summary>种子 / 步数 / CFG / 尺寸（还没读到时为 null；macOS 优先读 SQLite file_analysis，未索引时按需解析）。</summary>
        private static Dictionary<string, object> ParamsBrief(ImageRecord r)
        {
            var m = MetaOf(r);
            if (m == null || m.source == "none") return null;
#if MACOS
            EnsureRecordPayloadLoadedMac(m);
            PhParams p = m.prm ?? SqliteLoadPhParamsForRecordMac(m);
            if (p == null)
            {
                int aw = 0, ah = 0;
                if (!string.IsNullOrEmpty(m.path) && File.Exists(m.path)) TryReadImageDims(m.path, out aw, out ah);
                p = PhParamsFromDet(BuildPromptDetail(m), aw, ah);
                if (p != null) m.prm = p;
            }
#else
            PhParams p = m.prm ?? PrmLookup(AnimKey(m));
#endif
            string seed = p != null ? p.Seed ?? "" : "";
            if (seed.Length == 0) { var sm = SameSeedRe.Match(m.prompt ?? ""); if (sm.Success) seed = sm.Groups[1].Value; }
            if (p == null && seed.Length == 0) return null;
            var d = new Dictionary<string, object> { { "seed", seed } };
            if (p != null)
            {
                if (!double.IsNaN(p.Steps)) d["steps"] = p.Steps;
                if (!double.IsNaN(p.Cfg)) d["cfg"] = p.Cfg;
                int w = p.W > 0 ? p.W : p.AW, h = p.H > 0 ? p.H : p.AH;
                if (w > 0 && h > 0) d["size"] = w + "×" + h;
            }
            return d;
        }

        private static Dictionary<string, object> ItemJsonCoreLocked(ImageRecord r, HashSet<string> starSnap, Dictionary<string, string> acctLabels = null)
        {
            long displayTicks = DisplayTimeOf(r);
            long safeDisplayTicks = ClampUtcTicks(displayTicks);
            var accts = RecordAccountIds(r);
            var labels = new List<string>(accts.Count);
            foreach (string aid in accts)
            {
                string lbl;
                if (acctLabels != null && acctLabels.TryGetValue(aid, out lbl) && !string.IsNullOrEmpty(lbl)) labels.Add(lbl);
                else labels.Add(aid);
            }
            string primaryLabel = labels.Count > 0 ? labels[0] : "";
            return new Dictionary<string, object>
            {
                { "id", r.id }, { "name", r.name }, { "path", r.path },
                { "source", r.source }, { "model", r.model }, { "family", ModelFamilyOf(r) }, { "sender_qq", r.sender_qq },
                { "sender_name", r.sender_name ?? "" }, { "source_kind", r.source_kind ?? "" },
                { "group_name", r.group_id != -1 ? GroupNameLocked(r.group_id) : "" },
                { "account", r.account ?? "" }, { "account_label", primaryLabel },
                { "accounts", accts }, { "account_labels", labels },
                // 列表只带提示词开头一小段（悬停提示 / 有无判断用），完整文本由 /api/prompt_detail 按需取（审查 P6：每页 500 张时以前要传好几 MB）
                { "origin_tag", r.origin_tag }, { "prompt", PromptPreview(r.prompt) }, { "prompt_len", (r.prompt ?? "").Length },
                { "mtime", r.mtime.ToString() }, { "file_mtime", r.mtime.ToString() }, { "display_time", displayTicks.ToString() }, { "size", r.size },
                { "date", new DateTime(safeDisplayTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm") },
                { "time_source", TimeSourceOf(r) },
                { "starred", IsRecordStarred(r, starSnap) }
            };
        }

        /// <summary>文件相对图库目录所在的文件夹（"" = 最外层）；不在图库目录里时返回 null。</summary>
        private static string RelDirOf(string path, string rootPrefix)
        {
            if (string.IsNullOrEmpty(path) || !path.StartsWith(rootPrefix, PathComparison)) return null;
            int slash = path.LastIndexOf(Path.DirectorySeparatorChar);
            return slash >= rootPrefix.Length ? path.Substring(rootPrefix.Length, slash - rootPrefix.Length) : "";
        }

        /// <summary>是否在某个子文件夹里（含它下面的子文件夹）；subdir = "." 时只看最外层。</summary>
        private static bool InSubdir(string path, string rootPrefix, string subdir)
        {
            string rel = RelDirOf(path, rootPrefix);
            if (rel == null) return false;
            if (subdir == ".") return rel.Length == 0;
            return rel.Equals(subdir, PathComparison)
                || (rel.Length > subdir.Length && rel[subdir.Length] == Path.DirectorySeparatorChar && rel.StartsWith(subdir, PathComparison));
        }

        /// <summary>
        /// 非 QQ 图库的子文件夹列表（v2.2）：每个有图的文件夹及其上级，张数含下面的子文件夹；按路径排序，最多 400 项（太多时只列前几层）。
        /// </summary>
        private static Dictionary<string, object> GetSubdirFacets(List<ImageRecord> snapshot)
        {
            string cur; bool isQq; int rootCount0;
            lock (_stateLock) { cur = _currentFolder ?? ""; isQq = _isQqLibrary; rootCount0 = _currentRoots.Count; }
            if (isQq || rootCount0 > 1 || cur.Length == 0 || !Path.IsPathRooted(cur)) return null;
            string rootPrefix = DirectoryPrefix(cur);
            var direct = new Dictionary<string, int>(PathComparer);
            int rootCount = 0, total = 0;
            foreach (var r in snapshot)
            {
                string rel = RelDirOf(r.path, rootPrefix);
                if (rel == null) continue;
                total++;
                if (rel.Length == 0) { rootCount++; continue; }
                int c; direct.TryGetValue(rel, out c); direct[rel] = c + 1;
            }
            var all = new Dictionary<string, int>(PathComparer);
            foreach (var kv in direct)
            {
                string d = kv.Key;
                while (d.Length > 0)
                {
                    int c; all.TryGetValue(d, out c); all[d] = c + kv.Value;
                    int s = d.LastIndexOf(Path.DirectorySeparatorChar);
                    d = s > 0 ? d.Substring(0, s) : "";
                }
            }
            var keys = all.Keys.ToList();
            // 按层级逐段比较排序（「a」紧跟在「a」后面，不会被「a b」插到中间）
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
            return new Dictionary<string, object> { { "items", list }, { "root", rootCount }, { "total", total }, { "truncated", list.Count < keys.Count } };
        }

        /// <summary>系列是否属于某个大版本：「NAI V4」包含「NAI V4 Full」「NAI V4（其它）」，但不包含「NAI V4.5 …」。</summary>
        private static bool FamilyInGroup(string family, string group)
        {
            if (string.IsNullOrEmpty(family) || !family.StartsWith(group, StringComparison.Ordinal)) return false;
            if (family.Length == group.Length) return true;
            char c = family[group.Length];
            return c == ' ' || c == '（' || c == '(';
        }

        private static string PromptPreview(string p)
        {
            if (string.IsNullOrEmpty(p)) return "";
            return p.Length <= 240 ? p : p.Substring(0, 240) + "…";
        }

        /// <summary>模型名按张数倒序统计 + Ori/Thumb/其他目录计数（供前端下拉框）。</summary>
        private static Dictionary<string, object> GetFacets(string source = null)
        {
#if MACOS
            return GetFacetsMac(source);
#else
            List<ImageRecord> snapshot;
            lock (_stateLock) { snapshot = new List<ImageRecord>(_records); }
            var starSnap = GetStarKeysSnapshot();
            int starred = starSnap.Count > 0 ? snapshot.Count(r => IsRecordStarred(r, starSnap)) : 0;
            string srcSel = (source ?? "").Trim().ToLowerInvariant();
            if (srcSel.Length > 0 && srcSel != "all") snapshot = FilterMatchedRecords(new FilterSpec { source = srcSel });
            else if (_config.ph_filter) snapshot = snapshot.Where(r => PhRuleOf(r) == null).ToList();
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var display = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var srcCounts = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            int unknown = 0, ori = 0, thumb = 0, other = 0;
            var famCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var r in snapshot)
            {
                if (r.origin_tag == "ori") ori++; else if (r.origin_tag == "thumb") thumb++; else other++;
                var m = MetaOf(r);
                if (m.source == "none") continue;
                string famKey = m.source + "\n" + (string.IsNullOrEmpty(m.model) ? UnknownModelKey : ModelFamilyOf(m));
                int fc;
                famCounts.TryGetValue(famKey, out fc); famCounts[famKey] = fc + 1;
                if (string.IsNullOrEmpty(m.model)) { unknown++; continue; }
                int c;
                if (counts.TryGetValue(m.model, out c)) counts[m.model] = c + 1;
                else { counts[m.model] = 1; display[m.model] = m.model; srcCounts[m.model] = new Dictionary<string, int>(); }
                var sc = srcCounts[m.model];
                sc.TryGetValue(m.source, out c); sc[m.source] = c + 1;
            }
            var srcOf = srcCounts.ToDictionary(kv => kv.Key, kv => kv.Value.OrderByDescending(x => x.Value).First().Key, StringComparer.OrdinalIgnoreCase);
            var models = counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => (object)new Dictionary<string, object> { { "model", display[kv.Key] }, { "source", srcOf[kv.Key] }, { "count", kv.Value } })
                .ToList();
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
                { "groups", GetGroupFacets(snapshot) },
                { "accounts", GetAccountFacets(snapshot) },
                { "subdirs", GetSubdirFacets(snapshot) },
                { "origins", new Dictionary<string, object> { { "ori", ori }, { "thumb", thumb }, { "other", other } } },
                { "source", srcSel }
            };
#endif
        }

        private static Dictionary<string, object> GetAccountFacets(List<ImageRecord> snapshot)
        {
            List<AccountDescriptor> acctSnap;
            lock (_stateLock) { acctSnap = new List<AccountDescriptor>(_currentAccounts); }
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var roots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < acctSnap.Count; i++)
            {
                var a = acctSnap[i];
                if (a == null || string.IsNullOrEmpty(a.Id)) continue;
                if (!order.ContainsKey(a.Id))
                {
                    order[a.Id] = i;
                    counts[a.Id] = 0;
                    labels[a.Id] = string.IsNullOrEmpty(a.Label) ? a.Id : a.Label;
                    roots[a.Id] = a.Root ?? "";
                }
            }
            var seenInRec = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in snapshot)
            {
                if (r == null) continue;
                seenInRec.Clear();
                ForEachRecordAccount(r, aid =>
                {
                    if (!seenInRec.Add(aid)) return;
                    int c;
                    counts.TryGetValue(aid, out c);
                    counts[aid] = c + 1;
                    if (!labels.ContainsKey(aid))
                    {
                        order[aid] = order.Count;
                        labels[aid] = aid;
                        roots[aid] = "";
                    }
                });
            }
            var items = counts.Keys
                .OrderByDescending(k => counts[k])
                .ThenBy(k => order[k])
                .Select(k => (object)new Dictionary<string, object>
                {
                    { "id", k }, { "label", labels[k] }, { "root", roots[k] }, { "count", counts[k] }
                })
                .ToList();
            return new Dictionary<string, object> { { "items", items } };
        }

        /// <summary>按群统计当前图片（一张图在几个群出现过就各算一次），另附「来源未知」数。</summary>
        private static Dictionary<string, object> GetGroupFacets(List<ImageRecord> snapshot)
        {
            var counts = new Dictionary<long, int>();
            int unknown = 0;
            lock (_srcLock)
            {
                EnsureDirectoriesLoadedLocked();
                var seen = new HashSet<long>();
                foreach (var r in snapshot)
                {
                    List<Sighting> list;
                    if (string.IsNullOrEmpty(r.md5) || !_srcByMd5.TryGetValue(r.md5, out list) || list.Count == 0) { unknown++; continue; }
                    seen.Clear();
                    foreach (var s in list) if (seen.Add(s.Group)) { int c; counts.TryGetValue(s.Group, out c); counts[s.Group] = c + 1; }
                }
                var items = counts.OrderByDescending(kv => kv.Value)
                    .Select(kv => (object)new Dictionary<string, object> { { "id", kv.Key.ToString(System.Globalization.CultureInfo.InvariantCulture) }, { "name", GroupNameLocked(kv.Key) }, { "count", kv.Value } }).ToList();
                return new Dictionary<string, object> { { "items", items }, { "unknown", unknown } };
            }
        }

        private static readonly Regex MonthDirRe = new Regex(@"^\d{4}-\d{2}$", RegexOptions.Compiled);

        /// <summary>
        /// 月份快速切换：当前目录是月份目录（如 2026-11）时列出其父目录下所有月份；当前目录本身包含月份子目录时列出它的子目录。
        /// 每个月份附带缓存中已索引的文件数（0 = 尚未扫描过，首次扫描会较慢）。
        /// </summary>
        private static Dictionary<string, object> GetMonthFolders()
        {
            string cur;
            lock (_stateLock) { cur = _currentFolder; }
            if (string.IsNullOrEmpty(cur)) cur = _config.last_folder ?? "";
            string baseDir = null;
            try
            {
                string trimmed = TrimDirectoryEnd(cur);
                if (trimmed.Length > 0 && Directory.Exists(trimmed))
                {
                    if (Directory.EnumerateDirectories(trimmed).Any(d => MonthDirRe.IsMatch(Path.GetFileName(d)))) baseDir = trimmed;
                    else if (MonthDirRe.IsMatch(Path.GetFileName(trimmed))) baseDir = Path.GetDirectoryName(trimmed);
                }
            }
            catch { }
            var months = new List<object>();
            if (string.IsNullOrEmpty(baseDir)) return new Dictionary<string, object> { { "base", "" }, { "months", months } };

#if MACOS
            var indexed = SqliteCountByImmediateSubdir(baseDir);
#else
            var indexed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            string prefix = DirectoryPrefix(baseDir);
            lock (_cacheFileLock)
            {
                foreach (var key in EnsureCacheLoadedLocked().Keys)
                {
                    if (!key.StartsWith(prefix, PathComparison)) continue;
                    int slash = key.IndexOf(Path.DirectorySeparatorChar, prefix.Length);
                    if (slash <= prefix.Length) continue;
                    string seg = key.Substring(prefix.Length, slash - prefix.Length);
                    int c; indexed.TryGetValue(seg, out c); indexed[seg] = c + 1;
                }
            }
#endif
            try
            {
                foreach (string d in Directory.GetDirectories(baseDir).OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(d);
                    if (!MonthDirRe.IsMatch(name)) continue;
                    int c; indexed.TryGetValue(name, out c);
                    months.Add(new Dictionary<string, object> { { "name", name }, { "path", d }, { "indexed", c } });
                }
            }
            catch (Exception ex) { LogError("列出月份目录失败 " + baseDir, ex); }
            return new Dictionary<string, object> { { "base", baseDir }, { "months", months } };
        }

        private static ImageRecord GetRecordById(int id)
        {
#if MACOS
            ImageRecord direct = GetTrashRecord(id) ?? GetDropRecord(id) ?? GetForeignRecord(id);
            if (direct != null) return direct;
            return GetLibraryRecordByIdMac(id);
#else
            lock (_stateLock) { ImageRecord rec; if (_recordsById.TryGetValue(id, out rec)) return rec; }
            return GetTrashRecord(id) ?? GetDropRecord(id) ?? GetForeignRecord(id); // 临时回收站 / 拖进网页查看的临时图片 / 其它图库里的图
#endif
        }
    }
}
