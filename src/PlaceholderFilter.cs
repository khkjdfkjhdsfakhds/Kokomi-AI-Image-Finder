using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 过滤图（电脑版部分）：规则在 PlaceholderRules.cs ===
    // · 规则存在配置里（ph_rules，null = 内置默认规则），总开关 ph_filter（默认关），例外 ph_exceptions。
    // · 判断结果按「规则版本」缓存在记录上（ImageRecord.phVer / phRule），改规则、加例外、读到新参数时版本 +1，用到时再重新判断。
    // · 尺寸 / 步数 / CFG / 种子 / 软件 / 采样器要从图片里读：后台一个最低优先级线程慢慢读（只读带元数据的图），
    //   存 image_params.tsv（「小写路径|修改时间|大小 \t 宽 \t 高 \t 实际宽 \t 实际高 \t 步数 \t CFG \t 种子 \t 采样器 \t 软件」，后写的为准，可随时删，删了重新读）。
    // · 总开关打开时：命中的图只在来源「过滤图」里出现，其它来源、全部来源、模型 / 群 / 文件夹计数里都去掉。
    internal static partial class Program
    {
        private static readonly object _phLock = new object();
        private static List<PhCompiledRule> _phCompiled;
        private static HashSet<string> _phExceptions = new HashSet<string>(StringComparer.Ordinal);
        private static int _phVer = 1;
        private static string _phRuleSig = "";

        private static string PhKey(ImageRecord r)
        {
            if (r == null) return "";
            return !string.IsNullOrEmpty(r.md5) ? "m:" + r.md5.ToLowerInvariant() : "p:" + PathKey(r.path);
        }

        private static string AlternatePathPhKey(string path)
        {
#if MACOS
            if (string.IsNullOrEmpty(path)) return "";
            if (path.StartsWith("/private/var/", StringComparison.Ordinal) ||
                path.StartsWith("/private/tmp/", StringComparison.Ordinal) ||
                path.StartsWith("/private/etc/", StringComparison.Ordinal))
                return "p:" + PathKey(path.Substring("/private".Length));
            if (path.StartsWith("/var/", StringComparison.Ordinal) ||
                path.StartsWith("/tmp/", StringComparison.Ordinal) ||
                path.StartsWith("/etc/", StringComparison.Ordinal))
                return "p:" + PathKey("/private" + path);
#endif
            return "";
        }

        private static bool IsPhExceptionHit(HashSet<string> exc, string qqMediaKey, string path)
        {
            if (exc == null || exc.Count == 0) return false;
            if (!string.IsNullOrEmpty(qqMediaKey)) return exc.Contains("m:" + qqMediaKey.ToLowerInvariant());
            if (string.IsNullOrEmpty(path)) return false;
            if (exc.Contains("p:" + PathKey(path))) return true;
            string alt = AlternatePathPhKey(path);
            return alt.Length > 0 && exc.Contains(alt);
        }

        private static bool IsPhExceptionHit(HashSet<string> exc, ImageRecord r)
        {
            if (r == null) return false;
            return IsPhExceptionHit(exc, r.md5, r.path);
        }

        private static ImageRecord PhExceptionDonorOf(ImageRecord r)
        {
            if (r == null) return null;
            var m = MetaOf(r);
            return m ?? r;
        }

        private static List<PhRule> CurrentPhRules() { return _config.ph_rules ?? DefaultPhRules(); }

        // 默认规则的版本：2 = v1.47 加了「NAI 图没有任何提示词」。用户自己改过规则（ph_rules 不是 null）时，升级后把新加的那条补进去一次；
        // 之后用户停用 / 删掉它都照用户的来，不会再补
        private const int PhDefaultsVer = 2;
        private static void AddNewDefaultPhRules()
        {
            if (_config.ph_rules == null || _config.ph_rules_ver >= PhDefaultsVer) return;
            foreach (var d in DefaultPhRules())
            {
                if (d.id != "d-empty") continue;
                if (_config.ph_rules.Any(x => x != null && (x.id == d.id || string.Equals((x.name ?? "").Trim(), d.name, StringComparison.OrdinalIgnoreCase)))) continue;
                _config.ph_rules.Add(d);
                LogInfo("过滤图：补上新版本的默认规则「" + d.name + "」");
            }
            _config.ph_rules_ver = PhDefaultsVer;
        }

        private static string ComputePhRuleSig(List<PhRule> rules, HashSet<string> exc)
        {
            var sb = new StringBuilder();
            if (rules != null)
            {
                foreach (var r in rules)
                {
                    if (r == null) continue;
                    sb.Append(r.enabled ? "1" : "0").Append('\x1f').Append(r.name ?? "").Append('\x1f');
                    if (r.conditions != null)
                        foreach (var c in r.conditions)
                            if (c != null)
                                sb.Append(c.field ?? "").Append('\x1e').Append(c.op ?? "").Append('\x1e').Append(c.value ?? "").Append('\x1d');
                    sb.Append('\n');
                }
            }
            sb.Append("---\n");
            if (exc != null && exc.Count > 0)
            {
                var arr = exc.ToArray();
                Array.Sort(arr, StringComparer.Ordinal);
                foreach (string k in arr) sb.Append(k).Append('\n');
            }
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                var hex = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) hex.Append(hash[i].ToString("x2"));
                return hex.ToString();
            }
        }

        private static void RebuildPhRules()
        {
            lock (_phLock)
            {
                if (_config.ph_rules != null) // 旧写法（不超过 N）换成现在的写法，下次保存配置时写回
                    foreach (var r in _config.ph_rules) if (r != null && r.conditions != null) foreach (var c in r.conditions) NormalizePhCondition(c);
                var cur = CurrentPhRules();
                _phCompiled = CompilePhRules(cur);
                _phExceptions = new HashSet<string>(_config.ph_exceptions ?? new List<string>(), StringComparer.Ordinal);
                _phRuleSig = ComputePhRuleSig(cur, _phExceptions);
                Interlocked.Increment(ref _phVer);
            }
            if (_sameView != null) ScheduleSameView(200);
        }

        private static void EnsurePhRulesSnapshot(out List<PhCompiledRule> rules, out HashSet<string> exc, out int ver, out string sig)
        {
            lock (_phLock)
            {
                if (_phCompiled == null)
                {
                    var cur = CurrentPhRules();
                    _phCompiled = CompilePhRules(cur);
                    _phExceptions = new HashSet<string>(_config.ph_exceptions ?? new List<string>(), StringComparer.Ordinal);
                    _phRuleSig = ComputePhRuleSig(cur, _phExceptions);
                }
                rules = _phCompiled;
                exc = _phExceptions;
                ver = _phVer;
                sig = _phRuleSig;
            }
        }

        private static PhInput PhInputOf(ImageRecord r) { return BuildPhInput(r.source, r.model, r.prompt, r.prm); }

        /// <summary>这张图命中的过滤规则名（标了例外的、没命中的、无数据的图返回 null）。</summary>
        private static string PhRuleOf(ImageRecord r)
        {
            if (r == null || r.source == "none") return null;
            int v = _phVer;
            if (r.phVer == v) return r.phRule;
            List<PhCompiledRule> rules; HashSet<string> exc; int initVer; string sig;
            EnsurePhRulesSnapshot(out rules, out exc, out initVer, out sig);
            v = initVer;
            string hit = rules.Count == 0 ? null : MatchPhRules(rules, PhInputOf(r));
            bool isExc = hit != null && IsPhExceptionHit(exc, r);
            r.phExcRule = isExc ? hit : null;
            r.phRule = isExc ? null : hit;
            r.phVer = v;
            return r.phRule;
        }

        private static bool PhHidden(ImageRecord r) { return _config.ph_filter && PhRuleOf(r) != null; }

        // ---------- 来源计数（总开关打开时把命中的图从各来源挪到「过滤图」） ----------
#if MACOS
        private static int _macPhFilteredTotal;
        private static int _macPhFilteredAi;
        private static int _macPhFilteredTomato;
        private static int _macPhFilteredAnim;
        private static Dictionary<string, int> _macPhFilteredBySrc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static Dictionary<string, int> _macPhFilteredGenBySrc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>在 _stateLock 里调用：返回加上「filtered」（过滤图张数）的来源计数；总开关打开时各来源、全部、ai 和 NAI 生成方式扣掉命中的图。</summary>
        private static Dictionary<string, int> StatsWithPhLocked(Dictionary<string, int> stats)
        {
            if (stats == null) return null;
            var res = new Dictionary<string, int>(stats, StringComparer.OrdinalIgnoreCase);
            int total = _macPhFilteredTotal;
            res["filtered"] = total;
            if (_config.ph_filter && total > 0)
            {
                foreach (var kv in _macPhFilteredBySrc)
                {
                    int c;
                    if (res.TryGetValue(kv.Key, out c)) res[kv.Key] = Math.Max(0, c - kv.Value);
                }
                foreach (var kv in _macPhFilteredGenBySrc)
                {
                    int c;
                    if (res.TryGetValue(kv.Key, out c)) res[kv.Key] = Math.Max(0, c - kv.Value);
                }
                int all;
                if (res.TryGetValue("all", out all)) res["all"] = Math.Max(0, all - total);
                int ai;
                if (res.TryGetValue("ai", out ai)) res["ai"] = Math.Max(0, ai - _macPhFilteredAi);
                int tom;
                if (_macPhFilteredTomato > 0 && res.TryGetValue("tomato", out tom)) res["tomato"] = Math.Max(0, tom - _macPhFilteredTomato);
                int anim;
                if (_macPhFilteredAnim > 0 && res.TryGetValue("anim", out anim)) res["anim"] = Math.Max(0, anim - _macPhFilteredAnim);
            }
            return res;
        }
#else
        private static Dictionary<string, int> _phStatsCache;
        private static string _phStatsKey = "";

        /// <summary>在 _stateLock 里调用：返回加上「filtered」（过滤图张数）的来源计数；总开关打开时各来源和「全部」扣掉命中的图。</summary>
        private static Dictionary<string, int> StatsWithPhLocked(Dictionary<string, int> stats)
        {
            if (stats == null) return null;
            string key = _phVer + "|" + _dataVersion + "|" + _watchVersion + "|" + _records.Count + "|" + _config.ph_filter + "|" + RuntimeHelpersHash(stats);
            if (key == _phStatsKey && _phStatsCache != null) return _phStatsCache;
            var bySrc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int total = 0;
            foreach (var r in _records)
            {
                if (PhRuleOf(r) == null) continue;
                total++;
                int c; bySrc.TryGetValue(r.source, out c); bySrc[r.source] = c + 1;
            }
            var res = new Dictionary<string, int>(stats, StringComparer.OrdinalIgnoreCase);
            res["filtered"] = total;
            if (_config.ph_filter && total > 0)
            {
                foreach (var kv in bySrc) { int c; if (res.TryGetValue(kv.Key, out c)) res[kv.Key] = Math.Max(0, c - kv.Value); }
                int all; if (res.TryGetValue("all", out all)) res["all"] = Math.Max(0, all - total);
            }
            _phStatsCache = res; _phStatsKey = key;
            return res;
        }
#endif

        private static int RuntimeHelpersHash(object o) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o); }

        // ---------- 网页接口 ----------
        private static Dictionary<string, object> PhRuleJson(PhRule r, int count)
        {
            return new Dictionary<string, object>
            {
                { "id", r.id ?? "" }, { "name", r.name ?? "" }, { "enabled", r.enabled }, { "count", count }, { "needs_params", PhRuleNeedsParams(r) },
                { "conditions", (r.conditions ?? new List<PhCondition>()).Select(c => (object)new Dictionary<string, object> { { "field", c.field ?? "" }, { "op", c.op ?? "" }, { "value", c.value ?? "" } }).ToList() }
            };
        }

        /// <summary>规则列表 + 每条规则在当前图库里命中几张（单独算，不管别的规则）+ 参数读取进度。quick = 打开窗口时先要一次，脏行超过阈值时立刻回 counting=true。</summary>
        private static Dictionary<string, object> GetPhRulesPayload(bool quick = false)
        {
#if MACOS
            return GetPhRulesPayloadMac(quick);
#else
            var rules = CurrentPhRules();
            List<ImageRecord> snap;
            lock (_stateLock) { snap = new List<ImageRecord>(_records); }
            HashSet<string> exc; lock (_phLock) { exc = _phExceptions; }
            var compiled = rules.Select(r => CompilePhRule(r)).ToList();
            var counts = new int[rules.Count];
            int matched = 0;
            foreach (var r in snap)
            {
                if (r.source == "none") continue;
                PhInput inp = null;
                for (int i = 0; i < compiled.Count; i++)
                {
                    if (compiled[i] == null) continue;
                    if (inp == null) inp = PhInputOf(r);
                    if (MatchPhRule(compiled[i], inp) && !IsPhExceptionHit(exc, r)) counts[i]++;
                }
                if (PhRuleOf(r) != null) matched++;
            }
            return new Dictionary<string, object>
            {
                { "ok", true }, { "filter_on", _config.ph_filter }, { "matched", matched }, { "exceptions", exc.Count },
                { "using_defaults", _config.ph_rules == null }, { "counting", false },
                { "rules", rules.Select((r, i) => (object)PhRuleJson(r, counts[i])).ToList() },
                { "params", PhParamsStatus() }
            };
#endif
        }

        private static PhRule ResolvePhRuleFromQuery(object o, out string err)
        {
            err = null;
            if (o is string)
            {
                string rid = ((string)o).Trim();
                if (rid.Length == 0) { err = "规则格式不对"; return null; }
                var found = CurrentPhRules().FirstOrDefault(x => x != null && string.Equals(x.id ?? "", rid, StringComparison.OrdinalIgnoreCase));
                if (found == null) { err = "找不到这条过滤规则：" + rid; return null; }
                return ClonePhRuleForBrowse(found);
            }
            var d = o as IDictionary<string, object>;
            if (d != null && !d.ContainsKey("conditions") && d.ContainsKey("id"))
            {
                string rid = (Convert.ToString(GetObj(d, "id") ?? "") ?? "").Trim();
                if (rid.Length > 0)
                {
                    var found = CurrentPhRules().FirstOrDefault(x => x != null && string.Equals(x.id ?? "", rid, StringComparison.OrdinalIgnoreCase));
                    if (found != null) return ClonePhRuleForBrowse(found);
                }
            }
            return PhRuleFromBody(o, out err);
        }

        private static PhRule ClonePhRuleForBrowse(PhRule src)
        {
            var copy = new PhRule { id = src.id ?? "", name = (src.name ?? "").Trim(), enabled = true };
            if (src.conditions != null)
                foreach (var c in src.conditions)
                    if (c != null)
                    {
                        var pc = new PhCondition { field = c.field ?? "", op = c.op ?? "", value = c.value ?? "" };
                        NormalizePhCondition(pc);
                        copy.conditions.Add(pc);
                    }
            return copy;
        }

        private static List<ImageRecord> PhRuleRecords(FilterSpec spec)
        {
#if MACOS
            return PhRuleRecordsMac(spec);
#else
            if (spec == null || spec.ph_rule == null) return new List<ImageRecord>();
            var rule = ClonePhRuleForBrowse(spec.ph_rule);
            var cr = CompilePhRule(rule);
            if (cr == null) return new List<ImageRecord>();
            List<ImageRecord> snap;
            lock (_stateLock) { snap = new List<ImageRecord>(_records); }
            HashSet<string> exc; lock (_phLock) { exc = _phExceptions ?? new HashSet<string>(_config.ph_exceptions ?? new List<string>(), StringComparer.Ordinal); }
            var hits = new List<ImageRecord>();
            foreach (var r in snap)
                if (r.source != "none" && !IsPhExceptionHit(exc, r) && MatchPhRule(cr, PhInputOf(r))) hits.Add(r);
            return SortRecords(hits, (spec.sort ?? "").StartsWith("star_", StringComparison.Ordinal) ? "new" : spec.sort);
#endif
        }

        private static PhRule PhRuleFromBody(object o, out string err)
        {
            err = null;
            var d = o as IDictionary<string, object>;
            if (d == null) { err = "规则格式不对"; return null; }
            var r = new PhRule
            {
                id = Convert.ToString(GetObj(d, "id") ?? "") ?? "",
                name = (Convert.ToString(GetObj(d, "name") ?? "") ?? "").Trim(),
                enabled = !(GetObj(d, "enabled") is bool) || (bool)GetObj(d, "enabled"),
            };
            if (r.id.Length == 0 || r.id.Length > 40) r.id = "u-" + Guid.NewGuid().ToString("N").Substring(0, 10);
            var conds = GetObj(d, "conditions") as IEnumerable;
            if (conds != null && !(conds is string))
                foreach (object co in conds)
                {
                    var cd = co as IDictionary<string, object>;
                    if (cd == null) continue;
                    var pc = new PhCondition
                    {
                        field = Convert.ToString(GetObj(cd, "field") ?? "") ?? "",
                        op = Convert.ToString(GetObj(cd, "op") ?? "") ?? "",
                        value = Convert.ToString(GetObj(cd, "value") ?? "") ?? ""
                    };
                    NormalizePhCondition(pc); // 粘贴进来的旧规则
                    r.conditions.Add(pc);
                }
            err = ValidatePhRule(r);
            return err == null ? r : null;
        }

        private static object GetObj(IDictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v : null; }

        /// <summary>保存规则 / 总开关（body：rules = 全部规则、filter_on = 总开关，可只传其中一个）。</summary>
        private static Dictionary<string, object> SavePhRules(Dictionary<string, object> body)
        {
            bool rulesChanged = body.ContainsKey("rules");
            if (rulesChanged)
            {
                var arr = body["rules"] as IEnumerable;
                if (arr == null || arr is string) return new Dictionary<string, object> { { "error", "规则格式不对" } };
                var list = new List<PhRule>();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (object o in arr)
                {
                    string err;
                    var r = PhRuleFromBody(o, out err);
                    if (r == null) return new Dictionary<string, object> { { "error", err } };
                    if (!names.Add(r.name)) return new Dictionary<string, object> { { "error", "有两条规则都叫「" + r.name + "」，请改个名字" } };
                    list.Add(r);
                }
                if (list.Count > 100) return new Dictionary<string, object> { { "error", "规则太多（最多 100 条）" } };
                string revErrRules;
                if (!CheckLanMutationAuthorizedBeforeCommit(out revErrRules)) return LanRevokedError(revErrRules);
                _config.ph_rules = list;
                _config.ph_rules_ver = PhDefaultsVer;
            }
            if (body.ContainsKey("filter_on"))
            {
                if (!rulesChanged)
                {
                    string revErrSw;
                    if (!CheckLanMutationAuthorizedBeforeCommit(out revErrSw)) return LanRevokedError(revErrSw);
                }
                _config.ph_filter = GetBodyBool(body, "filter_on", false);
            }
            SaveConfig();
            if (rulesChanged) RebuildPhRules();
            else Interlocked.Increment(ref _phVer);
            LogInfo("过滤图：规则 " + CurrentPhRules().Count + " 条，总开关" + (_config.ph_filter ? "开" : "关"));
#if MACOS
            return HandleMacPhEditFast(rulesChanged);
#else
            return GetPhRulesPayload();
#endif
        }

        /// <summary>POST /api/ph_switch：仅开关过滤图总开关，不改规则，瞬间返回。</summary>
        private static Dictionary<string, object> SwitchPhFilter(bool on)
        {
            return SavePhRules(new Dictionary<string, object> { { "filter_on", on } });
        }

        private static Dictionary<string, object> ResetPhRules()
        {
            _config.ph_rules = null;
            SaveConfig();
            RebuildPhRules();
#if MACOS
            return HandleMacPhEditFast(true);
#else
            return GetPhRulesPayload();
#endif
        }

        /// <summary>编辑规则时的实时预览：这条规则（不管开没开）在当前图库命中几张，附最新的 12 张。</summary>
        private static Dictionary<string, object> PreviewPhRule(Dictionary<string, object> body)
        {
            string err;
            var rule = PhRuleFromBody(GetObj(body, "rule"), out err);
            if (rule == null) return new Dictionary<string, object> { { "ok", false }, { "error", err } };
            rule.enabled = true;
            var cr = CompilePhRule(rule);
#if MACOS
            return PreviewPhRuleMac(rule, cr);
#else
            List<ImageRecord> snap;
            lock (_stateLock) { snap = new List<ImageRecord>(_records); }
            HashSet<string> exc; lock (_phLock) { exc = _phExceptions; }
            var hits = new List<ImageRecord>();
            foreach (var r in snap)
                if (r.source != "none" && MatchPhRule(cr, PhInputOf(r)) && !IsPhExceptionHit(exc, r)) hits.Add(r);
            var samples = new List<object>();
            var starSnap = GetStarKeysSnapshot();
            lock (_stateLock)
                foreach (var r in hits.OrderByDescending(x => x.mtime).Take(12)) samples.Add(ItemJsonLocked(r, starSnap));
            return new Dictionary<string, object>
            {
                { "ok", true }, { "count", hits.Count }, { "samples", samples },
                { "needs_params", PhRuleNeedsParams(rule) }, { "params", PhParamsStatus() }
            };
#endif
        }

        /// <summary>「这张不是占位图」/ 撤销（body：id, add）。按 MetaOf(rec) 的底层捐助者标识计算例外键，macOS 路径严格保留大小写。</summary>
        private static Dictionary<string, object> SetPhException(Dictionary<string, object> body)
        {
            var rec = GetRecordById(GetBodyInt(body, "id", -1));
            if (rec == null) return new Dictionary<string, object> { { "error", "找不到这张图" } };
            bool add = GetBodyBool(body, "add", true);
            var donor = PhExceptionDonorOf(rec);
            string key = PhKey(donor);
            string altKey = string.IsNullOrEmpty(donor.md5) ? AlternatePathPhKey(donor.path) : "";
            string revErr;
            if (!CheckLanMutationAuthorizedBeforeCommit(out revErr)) return LanRevokedError(revErr);
            var list = _config.ph_exceptions ?? new List<string>();
            list.RemoveAll(x => string.Equals(x, key, StringComparison.Ordinal) || (altKey.Length > 0 && string.Equals(x, altKey, StringComparison.Ordinal)));
            if (add) list.Add(key);
            if (list.Count > 20000) list.RemoveRange(0, list.Count - 20000);
            _config.ph_exceptions = list;
            SaveConfig();
            RebuildPhRules();
#if MACOS
            RefreshCurrentLibraryPhAndStatsMac();
            if (ReferenceEquals(donor, rec))
            {
                var updated = GetRecordById(rec.id) ?? rec;
                return new Dictionary<string, object> { { "ok", true }, { "ph", updated.phRule ?? "" }, { "ph_exc", updated.phExcRule ?? "" } };
            }
            EnsureRecordPayloadLoadedMac(donor);
            if (donor.prm == null) SqliteLoadPhParamsForRecordMac(donor, computeIfMissing: false);
            PhRuleOf(donor);
            return new Dictionary<string, object> { { "ok", true }, { "ph", donor.phRule ?? "" }, { "ph_exc", donor.phExcRule ?? "" } };
#else
            PhRuleOf(donor);
            return new Dictionary<string, object> { { "ok", true }, { "ph", donor.phRule ?? "" }, { "ph_exc", donor.phExcRule ?? "" } };
#endif
        }

        // ---------- 后台读参数（image_params.tsv） ----------
#if MACOS
        private static string PhParamsPath { get { return Path.Combine(DataDir, "image_params.tsv"); } }
#else
        private static string PhParamsPath { get { return Path.Combine(AppDir, "image_params.tsv"); } }
#endif
        private static readonly object _prmLock = new object();
        private static readonly object _prmRunLock = new object();
        private static Dictionary<string, PhParams> _prmIndex;
        private static readonly List<string> _prmPendingLines = new List<string>();
        private static int _prmToken;
        private static volatile bool _prmRunning;
        private static int _prmDone, _prmTotal;
        private static int _genVer;
        private static int _prmStatVer;

        private static Dictionary<string, object> PhParamsStatus()
        {
            return new Dictionary<string, object> { { "done", _prmDone }, { "total", _prmTotal }, { "running", _prmRunning } };
        }

        private static string PrmField(string s) { return (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '); }
        private static string PrmNum(double d) { return double.IsNaN(d) ? "" : d.ToString("R", System.Globalization.CultureInfo.InvariantCulture); }

        private static void EnsurePrmIndexLoadedLocked()
        {
            if (_prmIndex != null) return;
            var d = new Dictionary<string, PhParams>(StringComparer.Ordinal);
            try
            {
                if (File.Exists(PhParamsPath))
                    foreach (string line in File.ReadLines(PhParamsPath, Encoding.UTF8))
                    {
                        var f = line.Split('\t');
                        if (f.Length < 10 || f[0].Length == 0) continue;
                        var p = new PhParams { Seed = f[7], Sampler = f[8], Software = f[9], Gen = PrmGenFrom(f), GenOld = PrmGenIsOld(f) };
                        int n; double x;
                        if (int.TryParse(f[1], out n)) p.W = n;
                        if (int.TryParse(f[2], out n)) p.H = n;
                        if (int.TryParse(f[3], out n)) p.AW = n;
                        if (int.TryParse(f[4], out n)) p.AH = n;
                        if (double.TryParse(f[5], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out x)) p.Steps = x;
                        if (double.TryParse(f[6], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out x)) p.Cfg = x;
                        d[f[0]] = p;
                    }
            }
            catch (Exception ex) { LogWarn("读取图片参数索引失败（会重新读）：" + ex.Message); }
            _prmIndex = d;
        }

        private static void PrmRemember(string key, PhParams p)
        {
            lock (_prmLock)
            {
                EnsurePrmIndexLoadedLocked();
                _prmIndex[key] = p;
                _prmPendingLines.Add(string.Join("\t", new[] { key, p.W >= 0 ? p.W.ToString() : "", p.H >= 0 ? p.H.ToString() : "", p.AW >= 0 ? p.AW.ToString() : "", p.AH >= 0 ? p.AH.ToString() : "",
                    PrmNum(p.Steps), PrmNum(p.Cfg), PrmField(p.Seed), PrmField(p.Sampler), PrmField(p.Software), PrmGenText(p.Gen) }));
                if (_prmPendingLines.Count >= 300) FlushPrmLinesLocked();
            }
        }

        private static void FlushPrmLinesLocked()
        {
            if (_prmPendingLines.Count == 0) return;
            try { File.AppendAllText(PhParamsPath, string.Join("\r\n", _prmPendingLines) + "\r\n", new UTF8Encoding(false)); _prmPendingLines.Clear(); }
            catch (Exception ex) { LogWarn("写入图片参数索引失败：" + ex.Message); if (_prmPendingLines.Count > 20000) _prmPendingLines.Clear(); }
        }

        private static void FlushPrmIndex() { lock (_prmLock) { FlushPrmLinesLocked(); } }
        private static void CancelPrmIndex() { Interlocked.Increment(ref _prmToken); }

        /// <summary>扫描完 / 切回图库 / 收录新图后调用：等 delayMs 再在后台读还没读过参数的带元数据的图。</summary>
        private static void SchedulePrmIndex(int delayMs)
        {
            int envMs;
            if (int.TryParse(Environment.GetEnvironmentVariable("KOKOMI_TEST_PRM_DELAY_MS"), out envMs) && envMs >= 0) delayMs = envMs;
            int my = Interlocked.Increment(ref _prmToken);
            var th = new Thread(delegate ()
            {
                try { Thread.Sleep(delayMs); RunPrmIndex(my); }
                catch (Exception ex) { LogError("读取图片参数", ex); _prmRunning = false; }
            }) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "PhParams" };
            th.Start();
        }

        /// <summary>生成方式的代号；null = 还没读到，空 = 普通文生图 / 不是 NAI。</summary>
        private static string NaiGenOf(ImageRecord m)
        {
            if (m == null || m.source != "novelai") return "";
#if MACOS
            if (m._prmGen != null) return m._prmGen;
#endif
            var p = m.prm;
            if (p != null && p.Gen != null) return p.Gen;
            return null;
        }

        private static void RunPrmIndex(int my)
        {
            lock (_prmRunLock)
            {
                if (my != _prmToken) return;
#if MACOS
                RunPrmIndexMac(my);
#else
                List<ImageRecord> recs;
                lock (_stateLock)
                {
                    if (_scanning || string.IsNullOrEmpty(_currentFolder)) return;
                    recs = _records.Where(r => r.source != "none").ToList();
                }
                var todo = new List<ImageRecord>();
                bool attached = false;
                lock (_prmLock)
                {
                    EnsurePrmIndexLoadedLocked();
                    foreach (var r in recs)
                    {
                        PhParams p;
                        if (_prmIndex.TryGetValue(AnimKey(r), out p)) { if (r.prm != p) { r.prm = p; attached = true; } }
                        else { r.prm = null; todo.Add(r); }
                    }
                }
                _prmTotal = recs.Count; _prmDone = recs.Count - todo.Count;
                if (attached) Interlocked.Increment(ref _phVer);
                if (todo.Count == 0) return;
                _prmRunning = true;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long lastBump = 0; int readNow = 0;
                try
                {
                    todo.Sort((a, b) => b.mtime.CompareTo(a.mtime)); // 最新的先读
                    bool logIt = todo.Count >= 20;
                    if (logIt) LogInfo("过滤图：开始在后台读取 " + todo.Count + " 张图的参数（已读 " + _prmDone + " 张）");
                    for (int i = 0; i < todo.Count; i++)
                    {
                        if (my != _prmToken || !_running) break;
                        bool scanning; lock (_stateLock) { scanning = _scanning; }
                        if (scanning) break;
                        var r = todo[i];
                        PhParams p;
                        try
                        {
                            var det = BuildPromptDetail(r);
                            int aw, ah;
                            if (!TryReadImageDims(r.path, out aw, out ah)) { aw = -1; ah = -1; }
                            p = PhParamsFromDet(det, aw, ah);
                        }
                        catch (Exception) { continue; } // 被占用 / 没了：下次再读
                        r.prm = p;
                        PrmRemember(AnimKey(r), p);
                        Interlocked.Increment(ref _prmDone);
                        readNow++;
                        if (sw.ElapsedMilliseconds - lastBump > 2000) { lastBump = sw.ElapsedMilliseconds; Interlocked.Increment(ref _phVer); } // 让用到参数的规则重新判断
                        if ((i & 31) == 31) Thread.Sleep(2);
                    }
                    if (logIt) LogInfo("过滤图：这次读了 " + readNow + " 张图的参数，用时 " + sw.Elapsed.TotalSeconds.ToString("F0") + " 秒" + (readNow < todo.Count ? "（中途停下，之后接着读）" : ""));
                }
                finally
                {
                    FlushPrmIndex();
                    _prmRunning = false;
                    Interlocked.Increment(ref _phVer);
                }
#endif
            }
        }
    }
}
