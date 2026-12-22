using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 同一张图（v2.0）：找出图库里内容相同的图，用在三个地方 ===
    // ① 自己没有参数、但有一份带参数的同一张图：按那份的来源 / 模型 / 提示词参与筛选（「有元数据」、对应的模型里都能看到），卡片上特别标出来；
    // ② 列表里相同的图叠成一张，最新的在最上面（StackRecords）；③ 同一份提示词出的其它图（按归一化正向提示词分组，消歧 64-bit 哈希碰撞）。
    // · 怎么找：相似图指纹（SimIndex.cs）很近的先挑出来，再逐格比颜色（SameCompare.cs）；两张都带参数但种子不同的不算。
    // · 范围是「已有图库」里的全部图片。指纹算完后在后台慢慢比（最低优先级，扫描一开始就停），比过的记在 DataDir/image_same.tsv
    //   （「键\t组」，组 = 这一组里第一张图的键，等于自己 = 比过、没有相同的），可随时删除，删了重新比。
    // · 结果做成一份只读不可变快照 _sameView（绝不原地改 SimEntry.Path），使用前实时复核磁盘存在性、回收站与占位图状态。
    internal static partial class Program
    {
        private const int SameMaxP = 6, SameMaxD = 10; // 指纹差多少位以内才拿去逐格比（只是初步筛选，一不一样由 SameCompare.cs 说了算）
        private const string SameIndexHeader = "#same\t1"; // 判断标准改了就加 1：旧结果作废，重新比
        private const int PromptKeyVer = 1;
        private static string SameIndexPath { get { return Path.Combine(DataDir, "image_same.tsv"); } }

        private sealed class SameGroup
        {
            public string Key;
            public SimEntry[] Members;            // 构建快照时文件还在且非回收站的成员（只读数组）
            public ImageRecord Twin;              // 首选带参数的那份（null = 这一组都没有可用捐助者）
            public string TwinLib = "";           // 它在哪个图库（回退展示用）
            public ImageRecord[] TwinCandidates;  // 按优先级排好的全部非 none 候选（用于实时回收站/占位图降级复核）
        }

        private sealed class SamePromptBucket
        {
            public string NormPos;
            public SimEntry[] Entries;
            public int DistinctCount; // 去重同一张图（SameGroup）后的不同画面张数
        }

        private sealed class SameView
        {
            public int Ver;
            public Dictionary<string, SameGroup> ByMd5, ByPath;
            public Dictionary<ulong, SamePromptBucket[]> Prompts; // 64-bit prompt_key → 按精确归一化正向文本分桶（碰撞消歧）
            public Dictionary<ulong, int> PromptN;                // 64-bit prompt_key → 该键下最大不同画面数（快速判空用）
            public int Groups, Extra;
            public bool HasAnyTwin;
            public ulong Sig;
        }

        private static readonly object _sameLock = new object();       // _sameIndex / 写文件
        private static readonly object _sameBuildLock = new object();
        private static Dictionary<string, string> _sameIndex;          // 键 → 组
        private static readonly List<string> _samePendingLines = new List<string>();
        private static volatile SameView _sameView;
        private static int _sameViewSeq;
        private static volatile bool _sameRunning;
        private static int _sameDone, _sameTotal, _sameVersion;        // _sameVersion：分组有变化时加 1，网页据此刷新

        private static int SameViewVer() { var v = _sameView; return v != null ? v.Ver : 0; }

        // ---------- 查询时用（三层元数据优先级：Layer 1 原始 -> Layer 2 Tomato -> Layer 3 Twin 借用） ----------
        /// <summary>这张图所在的「同一张图」组；没有相同的返回 null。</summary>
        private static SameGroup SameOf(ImageRecord r)
        {
            var v = _sameView;
            if (v == null || r == null || r.origin_tag == "drop") return null;
            if (r.sameVer == v.Ver) return r.same as SameGroup;
            SameGroup g = null;
            if (!string.IsNullOrEmpty(r.md5)) v.ByMd5.TryGetValue(r.md5.ToLowerInvariant(), out g);
            if (g == null && !string.IsNullOrEmpty(r.path)) v.ByPath.TryGetValue(r.path, out g);
            r.same = g; r.sameVer = v.Ver;
            return g;
        }

        /// <summary>实时复核候选捐助者是否仍可用：文件仍在磁盘、不在临时回收站、且未命中占位图过滤规则。</summary>
        private static bool IsTwinUsable(ImageRecord t)
        {
            if (t == null || string.IsNullOrEmpty(t.path) || t.source == "none") return false;
#if MACOS
            if (IsRecordTrashedMac(t)) return false;
#else
            if (IsTrashed(t.path)) return false;
#endif
            if (PhRuleOf(t) != null) return false;
            return File.Exists(t.path);
        }

        /// <summary>自己没有参数（经 Layer 2 Tomato 叠加后仍为 none）、但有可用带参数同一张图时返回那一张；否则 null。</summary>
        private static ImageRecord TwinOf(ImageRecord r)
        {
            if (r == null || r.source != "none") return null;
            var g = SameOf(r);
            if (g == null) return null;
            if (g.Twin != null && IsTwinUsable(g.Twin)) return g.Twin;
            if (g.TwinCandidates != null)
            {
                for (int i = 0; i < g.TwinCandidates.Length; i++)
                {
                    var cand = g.TwinCandidates[i];
                    if (ReferenceEquals(cand, g.Twin)) continue;
                    if (IsTwinUsable(cand)) return cand;
                }
            }
            return null;
        }

        /// <summary>带参数的那份在哪个图库；就在现在打开的图库里时返回空。</summary>
        private static string TwinLibOf(SameGroup g, ImageRecord activeTwin = null)
        {
            var tw = activeTwin ?? (g != null ? g.Twin : null);
            if (tw == null || string.IsNullOrEmpty(tw.path)) return "";
#if MACOS
            if (IsPathInCurrentLibraryMac(tw.path)) return "";
            return ResolveForeignLibraryLabelMac(tw.path);
#else
            lock (_stateLock) return _knownPaths.Contains(tw.path) ? "" : (g != null ? g.TwinLib : "");
#endif
        }

        /// <summary>按哪张图的参数算（Layer 3 有效元数据）：自己已有 Layer 1/2 参数或没有可用 twin 时返回自己。</summary>
        private static ImageRecord MetaOf(ImageRecord r) { return TwinOf(r) ?? r; }

        /// <summary>
        /// 单一统一导出解析器（Copy Image / Native Drag-Out / Download & Save Metadata PNG / Import to Takoma 共用）：
        /// 若存在可用且仍在磁盘上的带参数 twin t，则替换为 t；
        /// 但若 rec 是小番茄混淆图且 t 不是混淆图，则保留 rec，确保后续始终走混淆图还原流程而不输出未还原的乱码像素。
        /// </summary>
        internal static ImageRecord ResolveOutputFileForExport(ImageRecord rec)
        {
            if (rec == null) return null;
            var t = TwinOf(rec);
            if (t == null || string.IsNullOrEmpty(t.path) || !File.Exists(t.path)) return rec;
            return IsTomatoRecord(rec) && !IsTomatoRecord(t) ? rec : t;
        }

        /// <summary>拿出去用（拖出 / 复制图片 / 导入到 Takoma）时给哪一份文件：委托给唯一统一解析器。</summary>
        private static ImageRecord TakeOutOf(ImageRecord r) { return ResolveOutputFileForExport(r); }

        /// <summary>统一剪贴板复制入口（供 /api/copy_image 与 T8 ImportToTakoma 复用）：先走 ResolveOutputFileForExport，若选中记录为混淆图则强制还原并保留元数据。</summary>
        internal static Dictionary<string, object> CopyExportImageToClipboard(ImageRecord rec)
        {
#if MACOS
            return CopyResolvedRecordToClipboardMac(rec);
#else
            var chosen = ResolveOutputFileForExport(rec);
            if (chosen == null || !File.Exists(chosen.path))
                return new Dictionary<string, object> { { "error", "未找到该图片文件，请刷新后重试" } };
            if (IsTomatoRecord(chosen))
            {
                string rf = WriteTomatoRestoredFile(chosen);
                if (rf == null)
                    return new Dictionary<string, object> { { "error", "还原小番茄混淆图失败，请刷新后重试" } };
                var rrec = new ImageRecord { id = chosen.id, path = rf, name = Path.GetFileName(rf) };
                return CopyImageToClipboard(rrec);
            }
            return CopyImageToClipboard(chosen);
#endif
        }

        // ---------- 索引文件（严格存放在 DataDir） ----------
        private static void EnsureSameIndexLoadedLocked()
        {
            if (_sameIndex != null) return;
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                if (File.Exists(SameIndexPath))
                {
                    bool first = true, ok = false;
                    foreach (string rawLine in File.ReadLines(SameIndexPath, Encoding.UTF8))
                    {
                        string line = rawLine;
                        if (first)
                        {
                            first = false;
                            if (line.Length > 0 && line[0] == '\uFEFF') line = line.Substring(1);
                            ok = line == SameIndexHeader;
                            if (!ok) break;
                            continue;
                        }
                        int t = line.IndexOf('\t');
                        if (t < 3 || t >= line.Length - 3) continue;
                        string k = line.Substring(0, t), g = line.Substring(t + 1), gk;
                        d[k] = g == k ? k : (d.TryGetValue(g, out gk) && gk == g ? gk : g); // 同一组共用一个字符串
                    }
                    if (!ok) File.Delete(SameIndexPath);
                }
            }
            catch (Exception ex) { LogWarn("读取「同一张图」索引失败（会重新比）：" + ex.Message); }
            _sameIndex = d;
        }

        private static void SameRemember(string key, string group)
        {
            lock (_sameLock)
            {
                EnsureSameIndexLoadedLocked();
                string old;
                if (_sameIndex.TryGetValue(key, out old) && old == group) return;
                _sameIndex[key] = group;
                _samePendingLines.Add(key + "\t" + group);
                if (_samePendingLines.Count >= 400) FlushSameLinesLocked();
            }
        }

        private static void FlushSameLinesLocked()
        {
            if (_samePendingLines.Count == 0) return;
            try
            {
                string head = File.Exists(SameIndexPath) ? "" : SameIndexHeader + "\r\n";
                File.AppendAllText(SameIndexPath, head + string.Join("\r\n", _samePendingLines) + "\r\n", new UTF8Encoding(false));
                _samePendingLines.Clear();
            }
            catch (Exception ex) { LogWarn("写入「同一张图」索引失败：" + ex.Message); if (_samePendingLines.Count > 20000) _samePendingLines.Clear(); }
        }

        private static void FlushSameIndex() { lock (_sameLock) { FlushSameLinesLocked(); } }

        // ---------- 后台比较 ----------
        /// <summary>前面的段里已经有一段相同：这一对在那一段已经遇到过了。</summary>
        private static bool SameEarlierBand(ulong x, int band)
        {
            for (int c = 0; c < band; c++) if (((x >> (16 * c)) & 0xFFFF) == 0) return true;
            return false;
        }

        private static long SimEntryMtime(SimEntry e)
        {
#if MACOS
            return e.Mtime;
#else
            return e.Ce != null ? e.Ce.t : 0;
#endif
        }

        private static long SimEntrySize(SimEntry e)
        {
#if MACOS
            return e.Size;
#else
            return e.Ce != null ? e.Ce.s : 0;
#endif
        }

        private static string SimEntrySource(SimEntry e)
        {
#if MACOS
            return string.IsNullOrEmpty(e.Source) ? "none" : e.Source;
#else
            return e.Ce != null && !string.IsNullOrEmpty(e.Ce.src) ? e.Ce.src : "none";
#endif
        }

        /// <summary>接在相似图指纹后面跑（RunSimIndex 里，持有 _simRunLock）：给还没比过的图找相同的图。</summary>
        private static void RunSameIndex(int my)
        {
            var all = GetSimGlobal(false);
            var arr = new List<SimEntry>(all.Count);
            foreach (var e in all) if (e.Has && !e.Removed) arr.Add(e);
            int n = arr.Count;
            var todo = new List<int>();
            lock (_sameLock)
            {
                EnsureSameIndexLoadedLocked();
                for (int i = 0; i < n; i++) if (!arr[i].SameChecked && !_sameIndex.ContainsKey(arr[i].Key)) todo.Add(i);
            }
            if (todo.Count == 0 || n < 2) { BuildSameView(); return; }

            // 指纹 64 位分成 4 段，只在某一段完全相同的图里找：差 3 位以内的一定能找到，差 4~6 位的（缩小得多、压得厉害）大多数也能找到
            var start = new int[4][]; var order = new int[4][];
            for (int b = 0; b < 4; b++)
            {
                var s = new int[65537]; var o = new int[n];
                for (int i = 0; i < n; i++) s[(int)((arr[i].P >> (16 * b)) & 0xFFFF) + 1]++;
                for (int v = 0; v < 65536; v++) s[v + 1] += s[v];
                var at = (int[])s.Clone();
                for (int i = 0; i < n; i++) o[at[(int)((arr[i].P >> (16 * b)) & 0xFFFF)]++] = i;
                start[b] = s; order[b] = o;
            }
            var near = new Dictionary<int, List<int>>();
            var parent = new Dictionary<int, int>();
            Func<int, int> find = null;
            find = x => { int p; if (!parent.TryGetValue(x, out p)) { parent[x] = x; return x; } while (p != x) { int gp = parent[p]; parent[x] = gp; x = p; p = parent[x]; } return x; };
            for (int t = 0; t < todo.Count; t++)
            {
                if ((t & 1023) == 0 && (my != _simToken || !_running)) return;
                int i = todo[t]; var e = arr[i];
                List<int> list = null;
                for (int b = 0; b < 4 && (list == null || list.Count < 64); b++)
                {
                    int v = (int)((e.P >> (16 * b)) & 0xFFFF);
                    for (int k = start[b][v]; k < start[b][v + 1]; k++)
                    {
                        int j = order[b][k];
                        if (j == i) continue;
                        ulong x = e.P ^ arr[j].P;
                        if (PopCount64(x) > SameMaxP || SameEarlierBand(x, b) || PopCount64(e.D ^ arr[j].D) > SameMaxD) continue;
                        if (list == null) list = new List<int>();
                        list.Add(j);
                        if (list.Count >= 64) break; // 纯色图之类指纹都一样：最多挑 64 张比
                    }
                }
                if (list == null) { e.SameChecked = true; continue; }
                near[i] = list;
                foreach (int j in list) { int a = find(i), c = find(j); if (a != c) parent[a] = c; }
            }
            start = null; order = null;
            var comps = new Dictionary<int, List<int>>();
            foreach (int i in new List<int>(parent.Keys)) { int r = find(i); List<int> l; if (!comps.TryGetValue(r, out l)) comps[r] = l = new List<int>(); l.Add(i); }
            var jobs = comps.Values.OrderByDescending(l => l.Max(i => SimEntryMtime(arr[i]))).ToList(); // 最新的图先比
            _sameTotal = near.Count; _sameDone = 0;
            if (jobs.Count == 0) { BuildSameView(); return; }

            _sameRunning = true;
            var sw = Stopwatch.StartNew();
            bool logIt = near.Count >= 20;
            if (logIt) LogInfo("同一张图：开始在后台比较 " + near.Count + " 张很像的图");
            try
            {
                int next = -1; long lastBuild = 0;
                var threads = new List<Thread>();
                int nThreads = Math.Max(1, Math.Min(2, Environment.ProcessorCount / 4));
                for (int w = 0; w < nThreads; w++)
                {
                    bool builder = w == 0;
                    var th = new Thread(delegate ()
                    {
                        while (true)
                        {
                            if (my != _simToken || !_running) return;
                            bool scanning; lock (_stateLock) { scanning = _scanning || _reconciling; }
                            if (scanning) return;
                            int c = Interlocked.Increment(ref next);
                            if (c >= jobs.Count) return;
                            try { SameCompareGroup(my, jobs[c], arr, near); }
                            catch (Exception ex) { LogWarn("比较相同的图失败：" + ex.Message); }
                            if (builder && sw.ElapsedMilliseconds - lastBuild > 60000) { lastBuild = sw.ElapsedMilliseconds; BuildSameView(); } // 第一次要比好几分钟：先把已经比出来的用上
                            if ((c & 15) == 15) Thread.Sleep(2);
                        }
                    }) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "SameIndex" + w };
                    threads.Add(th); th.Start();
                }
                foreach (var th in threads) th.Join();
            }
            finally { FlushSameIndex(); _sameRunning = false; }
            BuildSameView();
            if (logIt)
            {
                var v = _sameView;
                LogInfo("同一张图：这次比了 " + _sameDone + " 张，用时 " + sw.Elapsed.TotalSeconds.ToString("F0") + " 秒；现在共 " + (v != null ? v.Groups + " 组、多出来 " + v.Extra + " 张" : "0 组") + (_sameDone < near.Count ? "（中途停下，之后接着比）" : ""));
            }
        }

        /// <summary>一批互相很像的图：逐张和已有的组比，一样就归进去，都不一样就自成一组。</summary>
        private static void SameCompareGroup(int my, List<int> comp, List<SimEntry> arr, Dictionary<int, List<int>> near)
        {
            var thumbs = new Dictionary<int, SameThumb>();
            Func<int, SameThumb> thumb = i => { SameThumb t; if (!thumbs.TryGetValue(i, out t)) thumbs[i] = t = LoadSameThumb(arr[i]); return t; };
            var groupOf = new Dictionary<int, string>(); var rep = new Dictionary<string, int>(StringComparer.Ordinal);
            lock (_sameLock)
                foreach (int i in comp)
                {
                    if (near.ContainsKey(i)) continue; // 这次要比的
                    string g; if (!_sameIndex.TryGetValue(arr[i].Key, out g)) g = arr[i].Key;
                    groupOf[i] = g; if (!rep.ContainsKey(g) || arr[i].Key == g) rep[g] = i;
                }
            foreach (int i in comp.Where(near.ContainsKey).OrderBy(x => SimEntryMtime(arr[x])))
            {
                if (my != _simToken || !_running) return;
                var e = arr[i];
                string found = null; int with = -1;
                var tested = new HashSet<string>(StringComparer.Ordinal);
                foreach (int j in near[i].Where(groupOf.ContainsKey).OrderBy(x => PopCount64(e.P ^ arr[x].P) + PopCount64(e.D ^ arr[x].D)))
                {
                    string g = groupOf[j];
                    if (!tested.Add(g)) continue;
                    if (tested.Count > 12) break;
                    int k = rep[g];
                    if (thumb(k) == null) k = j;
                    if (IsSameThumb(thumb(i), thumb(k)) && !SeedsDiffer(e, arr[k])) { found = g; with = k; break; }
                }
                e.SameChecked = true;
                Interlocked.Increment(ref _sameDone);
                if (thumb(i) == null) continue; // 读不出来（被占用 / 坏图）：这次运行不再试，也不写进文件
                if (found == null) { found = e.Key; rep[found] = i; }
                else SameRemember(arr[with].Key, found); // 组里的第一张以前没有相同的图，可能还没记过
                groupOf[i] = found;
                SameRemember(e.Key, found);
            }
        }

        private static SameThumb LoadSameThumb(SimEntry e)
        {
            // 动图和静态图不算同一张，按显示的那份文件判断；像素用最小的那份读（通常是 QQ 的缩略图），太小时换成大的
            try
            {
                string dispPath = ResolveSimEntryPath(e);
                if (string.IsNullOrEmpty(dispPath)) return null;
                bool anim = DetectAnimatedFile(dispPath) != '-';
                SameThumb t = null;
                if (!anim && !string.IsNullOrEmpty(e.HashPath) && !string.Equals(e.HashPath, dispPath, PathComparison) && File.Exists(e.HashPath))
                {
                    t = DecodeSameThumb(ReadAllBytesShared(e.HashPath), false);
                    if (t != null && Math.Min(t.W, t.H) < 150) t = null;
                }
                return t ?? DecodeSameThumb(ReadAllBytesShared(dispPath), anim);
            }
            catch (Exception) { return null; }
        }

        private static readonly Regex SameSeedRe = new Regex(@"(?:^|[\n, ])Seed: *(\d+)", RegexOptions.Compiled);

        /// <summary>两张都带参数、而且种子不同：不是同一张（只改了几笔、换种子重出的图，缩小后几乎看不出差别）。</summary>
        private static bool SeedsDiffer(SimEntry a, SimEntry b)
        {
            if (SimEntrySource(a) == "none" || SimEntrySource(b) == "none") return false;
            string x = SeedOfEntry(a), y = SeedOfEntry(b);
            return x.Length > 0 && y.Length > 0 && x != y;
        }

        private static string SeedOfEntry(SimEntry e)
        {
#if MACOS
            var rec = SqliteLoadRecordByPathOrFileIdMac(e.FileId, ResolveSimEntryPath(e));
            if (rec == null || rec.source == "none") return "";
            var m = SameSeedRe.Match(rec.prompt ?? "");
            if (m.Success) return m.Groups[1].Value;
            if (rec.prm != null && !string.IsNullOrEmpty(rec.prm.Seed)) return rec.prm.Seed.Trim();
            try
            {
                var det = BuildPromptDetail(rec);
                int aw, ah; if (!TryReadImageDims(rec.path, out aw, out ah)) { aw = -1; ah = -1; }
                var p = PhParamsFromDet(det, aw, ah);
                return (p.Seed ?? "").Trim();
            }
            catch (Exception) { return ""; }
#else
            var m = SameSeedRe.Match(e.Ce.pr ?? "");
            if (m.Success) return m.Groups[1].Value;
            var p = PrmOfEntry(e.Path, e.Ce);
            if (p == null)
            {
                try
                {
                    var rec = NewRecordFromCache(new FileInfo(e.Path), e.Ce, "");
                    var det = BuildPromptDetail(rec);
                    int aw, ah; if (!TryReadImageDims(rec.path, out aw, out ah)) { aw = -1; ah = -1; }
                    p = PhParamsFromDet(det, aw, ah);
                    PrmRemember(AnimKey(rec), p);
                }
                catch (Exception) { return ""; }
            }
            return (p.Seed ?? "").Trim();
#endif
        }

        private static PhParams PrmOfEntry(string path, CacheEntry ce) { return PrmLookup(PathKey(path) + "|" + ce.t + "|" + ce.s); }

        /// <summary>按「路径|修改时间|大小」查已经读出来的参数；没有返回 null。</summary>
        private static PhParams PrmLookup(string key)
        {
            lock (_prmLock) { EnsurePrmIndexLoadedLocked(); PhParams p; return _prmIndex.TryGetValue(key, out p) ? p : null; }
        }

        // ---------- 不可变快照（SameView） ----------
        private static int _sameViewQueued;
        /// <summary>过一会儿在后台重做快照（扫描完、放进回收站、改了过滤规则、混淆图补读参数之后）。</summary>
        private static void ScheduleSameView(int delayMs)
        {
            if (Interlocked.Exchange(ref _sameViewQueued, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { if (delayMs > 0) Thread.Sleep(delayMs); Interlocked.Exchange(ref _sameViewQueued, 0); BuildSameView(); }
                catch (Exception ex) { Interlocked.Exchange(ref _sameViewQueued, 0); LogError("整理相同的图", ex); }
            });
        }

        private static ulong SameHash(string s, ulong h) { foreach (char c in s) { h ^= c; h *= 1099511628211UL; } return h; }

        private static bool IsSimEntryAlive(SimEntry e, HashSet<string> herePaths)
        {
            if (e == null || e.Removed) return false;
#if MACOS
            if (IsEntryTrashedMac(e)) return false;
#else
            if (IsTrashed(e.Path)) return false;
#endif
            if (herePaths != null && herePaths.Contains(e.Path)) return true;
            return ResolveSimEntryPath(e) != null;
        }

        private static void BuildSameView()
        {
            lock (_sameBuildLock)
            {
                var sw = Stopwatch.StartNew();
                var all = GetSimGlobal(false);
                long tGlobal = sw.ElapsedMilliseconds;
                var groups = new Dictionary<string, List<SimEntry>>(StringComparer.Ordinal);
                lock (_sameLock)
                {
                    EnsureSameIndexLoadedLocked();
                    if (_sameIndex.Count > 0)
                        foreach (var e in all)
                        {
                            string g;
                            if (e.Removed || !_sameIndex.TryGetValue(e.Key, out g)) continue;
                            List<SimEntry> l; if (!groups.TryGetValue(g, out l)) groups[g] = l = new List<SimEntry>(1);
                            l.Add(e);
                        }
                }
                var v = new SameView
                {
                    ByMd5 = new Dictionary<string, SameGroup>(StringComparer.Ordinal),
                    ByPath = new Dictionary<string, SameGroup>(PathComparer),
                    Prompts = new Dictionary<ulong, SamePromptBucket[]>(),
                    PromptN = new Dictionary<ulong, int>()
                };
                ulong sig = 0;
#if !MACOS
                var here = new HashSet<string>(PathComparer);
                lock (_stateLock)
                    foreach (var kv in groups) if (kv.Value.Count > 1) foreach (var e in kv.Value) if (_knownPaths.Contains(e.Path)) here.Add(e.Path);
#else
                HashSet<string> here = null;
#endif
                foreach (var kv in groups)
                {
                    if (kv.Value.Count < 2) continue;
                    var memList = new List<SimEntry>(kv.Value.Count);
                    for (int mi = 0; mi < kv.Value.Count; mi++)
                        if (IsSimEntryAlive(kv.Value[mi], here)) memList.Add(kv.Value[mi]);
                    if (memList.Count < 2) continue;
                    var mem = memList.ToArray();
                    var g = new SameGroup { Key = kv.Key, Members = mem };
                    PickTwin(g);
                    if (g.Twin != null || (g.TwinCandidates != null && g.TwinCandidates.Length > 0)) v.HasAnyTwin = true;
                    ulong gh = 14695981039346656037UL;
                    foreach (var e in mem)
                    {
                        if (e.Key.StartsWith("m:", StringComparison.Ordinal)) v.ByMd5[e.Key.Substring(2)] = g;
                        else v.ByPath[e.Path] = g;
                        sig += SameHash(e.Key, SameHash(kv.Key, gh));
                    }
                    if (g.Twin != null) sig += SameHash(g.Twin.path, gh);
                    v.Groups++; v.Extra += mem.Length - 1;
                }
                long tGroups = sw.ElapsedMilliseconds;

                // 同一份提示词：先按 64-bit prompt_key 分粗桶，再按精确归一化正向文本（SamePromptText）消歧碰撞，并排除同一张图（SameGroup）重复计数
                var promptBucketsRaw = new Dictionary<ulong, List<SimEntry>>();
                foreach (var e in all)
                {
                    if (e.Removed || SimEntrySource(e) == "none") continue;
#if MACOS
                    if (IsEntryTrashedMac(e)) continue;
                    ulong k = e.PromptKey;
#else
                    if (IsTrashed(e.Path)) continue;
                    ulong k = PromptKeyOf(e.Ce);
#endif
                    if (k <= 1UL) continue;
                    List<SimEntry> l; if (!promptBucketsRaw.TryGetValue(k, out l)) promptBucketsRaw[k] = l = new List<SimEntry>(1);
                    l.Add(e);
                }

                // 仅对命中 >= 2 条的桶批量取归一化正向提示词文本做精确碰撞消歧
                var multiPromptFileIds = new List<long>();
                foreach (var kv in promptBucketsRaw)
                {
                    if (kv.Value.Count < 2) continue;
#if MACOS
                    foreach (var e in kv.Value) if (e.FileId > 0) multiPromptFileIds.Add(e.FileId);
#endif
                }
#if MACOS
                var normPromptByFileId = SqliteLoadNormalizedPromptsForFileIdsMac(multiPromptFileIds);
#endif
                foreach (var kv in promptBucketsRaw)
                {
                    if (kv.Value.Count < 2) continue;
                    var byNorm = new Dictionary<string, List<SimEntry>>(StringComparer.Ordinal);
                    foreach (var e in kv.Value)
                    {
                        if (!IsSimEntryAlive(e, null)) continue;
                        string norm = "";
#if MACOS
                        normPromptByFileId.TryGetValue(e.FileId, out norm);
#else
                        if (e.Ce != null)
                        {
                            string pr = e.Ce.pr ?? "";
                            string low; int neg;
                            if (e.Ce.lower != null && ReferenceEquals(e.Ce.lowerFor, pr)) { low = e.Ce.lower; neg = e.Ce.negStart; }
                            else low = BuildSearchLower(pr, out neg);
                            norm = NormalizedPositivePromptText(low, neg);
                        }
#endif
                        if (string.IsNullOrEmpty(norm)) continue;
                        List<SimEntry> sub;
                        if (!byNorm.TryGetValue(norm, out sub)) byNorm[norm] = sub = new List<SimEntry>(2);
                        sub.Add(e);
                    }
                    var builtBuckets = new List<SamePromptBucket>(byNorm.Count);
                    int maxDistinct = 0;
                    foreach (var skv in byNorm)
                    {
                        if (skv.Value.Count < 2) continue;
                        var l = skv.Value.ToArray();
                        var gs = new HashSet<SameGroup>(); int n = 0;
                        foreach (var e in l)
                        {
                            SameGroup g = null;
                            if (e.Key.StartsWith("m:", StringComparison.Ordinal)) v.ByMd5.TryGetValue(e.Key.Substring(2), out g);
                            else v.ByPath.TryGetValue(e.Path, out g);
                            if (g == null || gs.Add(g)) n++;
                        }
                        if (n > 1)
                        {
                            builtBuckets.Add(new SamePromptBucket { NormPos = skv.Key, Entries = l, DistinctCount = n });
                            if (n > maxDistinct) maxDistinct = n;
                            sig += SameHash(skv.Key, kv.Key * (ulong)n);
                        }
                    }
                    if (builtBuckets.Count > 0)
                    {
                        v.Prompts[kv.Key] = builtBuckets.ToArray();
                        v.PromptN[kv.Key] = maxDistinct;
                    }
                }
                v.Sig = sig; v.Ver = Interlocked.Increment(ref _sameViewSeq);
                var old = _sameView;
                _sameView = v;
                if (old == null ? (v.Groups > 0 || v.PromptN.Count > 0) : old.Sig != sig) Interlocked.Increment(ref _sameVersion);
                if (sw.ElapsedMilliseconds > 3000 || old == null)
                    LogInfo("相同的图：" + v.Groups + " 组、多出来 " + v.Extra + " 张；同提示词 " + v.Prompts.Count + " 组；整理用时 " + sw.ElapsedMilliseconds + " ms（列表 " + tGlobal + "，分组 " + (tGroups - tGlobal) + "）");
            }
        }

        /// <summary>挑带参数的那份：文件还在、不在回收站、不是占位元数据；有提示词的优先，再看文件大小。组里都有参数时不用挑（没有图要借）。</summary>
        private static void PickTwin(SameGroup g)
        {
            if (!g.Members.Any(e => SimEntrySource(e) == "none")) return;
            var cands = new List<ImageRecord>();
            var ordered = g.Members
                .Where(x => SimEntrySource(x) != "none")
                .OrderByDescending(x =>
                {
#if MACOS
                    return x.HasPrompt ? 1 : 0;
#else
                    return string.IsNullOrEmpty(x.Ce.pr) ? 0 : 1;
#endif
                })
                .ThenByDescending(x => SimEntrySize(x));
            foreach (var e in ordered)
            {
                try
                {
                    string existingPath = ResolveSimEntryPath(e);
                    if (string.IsNullOrEmpty(existingPath)) continue;
#if MACOS
                    if (IsEntryTrashedMac(e)) continue;
                    var rec = SqliteLoadRecordByPathOrFileIdMac(e.FileId, existingPath);
                    if (rec == null || rec.source == "none") continue;
                    if (rec.source == "novelai" && rec._prmGen == null)
                    {
                        try
                        {
                            int aw, ah; if (!TryReadImageDims(rec.path, out aw, out ah)) { aw = -1; ah = -1; }
                            var p = PhParamsFromDet(BuildPromptDetail(rec), aw, ah);
                            if (p != null) { rec.prm = p; rec._prmGen = p.Gen ?? ""; }
                        }
                        catch (Exception) { }
                    }
#else
                    var fi = new FileInfo(existingPath);
                    if (!fi.Exists) continue;
                    var rec = NewRecordFromCache(fi, e.Ce, "");
                    rec.prm = PrmOfEntry(existingPath, e.Ce);
#endif
                    cands.Add(rec);
                    if (g.Twin == null && PhRuleOf(rec) == null)
                    {
                        g.Twin = rec;
#if MACOS
                        g.TwinLib = ResolveForeignLibraryLabelMac(existingPath);
#else
                        g.TwinLib = e.Lib >= 0 && e.Lib < _simGlobalLibNames.Count ? _simGlobalLibNames[e.Lib] : "";
#endif
                    }
                }
                catch (Exception) { }
            }
            if (cands.Count > 0) g.TwinCandidates = cands.ToArray();
        }

        // ---------- 同一份提示词 ----------
        /// <summary>提取归一化正向提示词文本（去隐写标记、去负向与 Steps 参数行、去空白，要求输入已小写）。不足 6 字返回空串。</summary>
        private static string NormalizedPositivePromptText(string low, int negStart)
        {
            if (string.IsNullOrEmpty(low)) return "";
            int from = low.StartsWith(StealthPrefix, StringComparison.Ordinal) ? StealthPrefix.Length : 0;
            int to = negStart > 0 ? negStart - 1 : low.Length;
            int st = FindLineStart(low, "steps: ", 0);
            if (st >= from && st < to) to = st;
            var sb = new StringBuilder(Math.Max(0, to - from));
            for (int i = from; i < to; i++)
            {
                char c = low[i];
                if (!char.IsWhiteSpace(c)) sb.Append(c);
            }
            return sb.Length < 6 ? "" : sb.ToString();
        }

        /// <summary>正向提示词的指纹（不看空白和大小写；去掉隐写标记和「Steps: …」参数行）；没有像样的提示词时返回 1。</summary>
        private static ulong PromptKeyOf(CacheEntry ce)
        {
            string pr = ce.pr ?? "";
            if (ce.promptKey != 0 && ReferenceEquals(ce.promptKeyFor, pr)) return ce.promptKey;
            string low; int neg;
            if (ce.lower != null && ReferenceEquals(ce.lowerFor, pr)) { low = ce.lower; neg = ce.negStart; } else low = BuildSearchLower(pr, out neg);
            ulong k = PromptKeyOf(low, neg);
            ce.promptKey = k; ce.promptKeyFor = pr;
            return k;
        }

        private static ulong PromptKeyOf(string low, int negStart)
        {
            if (string.IsNullOrEmpty(low)) return 1UL;
            int from = low.StartsWith(StealthPrefix, StringComparison.Ordinal) ? StealthPrefix.Length : 0;
            int to = negStart > 0 ? negStart - 1 : low.Length;
            int st = FindLineStart(low, "steps: ", 0);
            if (st >= from && st < to) to = st;
            ulong h = 14695981039346656037UL; int n = 0;
            for (int i = from; i < to; i++) { char c = low[i]; if (char.IsWhiteSpace(c)) continue; h ^= c; h *= 1099511628211UL; n++; }
            return n < 6 || h <= 1UL ? 1UL : h;
        }

        private static ulong GetRecordPromptKeyFast(ImageRecord m)
        {
            if (m == null || m.source == "none") return 1UL;
#if MACOS
            if (m._promptKey != 0UL) return m._promptKey;
#endif
            string low = m.prompt_lower;
            if (string.IsNullOrEmpty(low))
            {
                if (!string.IsNullOrEmpty(m.prompt))
                {
                    int neg;
                    low = BuildSearchLower(m.prompt, out neg);
                    m.prompt_lower = low; m.neg_start = neg;
                }
                else return 0UL;
            }
            ulong k = m.promptKey;
            if (k == 0UL || !ReferenceEquals(m.promptKeyFor, low))
            {
                k = PromptKeyOf(low, m.neg_start);
                m.promptKey = k; m.promptKeyFor = low;
#if MACOS
                m._promptKey = k;
#endif
            }
            return k;
        }

        /// <summary>按 64-bit prompt_key + 精确归一化正向文本查命中的同提示词桶（碰撞消歧）。调用前需确保 m 的 payload 在需要时已加载（勿在 _srcLock 内查 SQLite）。</summary>
        private static SamePromptBucket FindSamePromptBucket(SameView v, ImageRecord m)
        {
            if (v == null || v.Prompts.Count == 0 || m == null || m.source == "none" || PhRuleOf(m) != null) return null;
            ulong k = GetRecordPromptKeyFast(m);
            if (k <= 1UL) return null;
            SamePromptBucket[] buckets;
            if (!v.Prompts.TryGetValue(k, out buckets) || buckets == null || buckets.Length == 0) return null;
            string low = m.prompt_lower;
            if (string.IsNullOrEmpty(low) && !string.IsNullOrEmpty(m.prompt))
            {
                int neg;
                low = BuildSearchLower(m.prompt, out neg);
                m.prompt_lower = low; m.neg_start = neg;
            }
            string norm = NormalizedPositivePromptText(low, m.neg_start);
            if (string.IsNullOrEmpty(norm)) return null;
            for (int i = 0; i < buckets.Length; i++)
                if (string.Equals(buckets[i].NormPos, norm, StringComparison.Ordinal)) return buckets[i];
            return null;
        }

        /// <summary>在进入 _srcLock 前为本页可能命中同提示词的记录预加载 payload，避免在 _srcLock 内触碰 SQLite。</summary>
        private static void PrewarmSamePromptPayloadsMac(IEnumerable<ImageRecord> records)
        {
#if MACOS
            var v = _sameView;
            if (v == null || v.Prompts.Count == 0 || records == null) return;
            foreach (var r in records)
            {
                if (r == null || r.origin_tag == "drop") continue;
                var m = MetaOf(r);
                if (m == null || m.source == "none") continue;
                ulong k = m._promptKey;
                if (k == 1UL) continue;
                if (k == 0UL || v.Prompts.ContainsKey(k))
                    EnsureRecordPayloadLoadedMac(m);
            }
#endif
        }

        /// <summary>图片上的「同提示词 N」标记：还有几张用同一份提示词出的其它画面（排除同一张图重复与 64-bit 碰撞）。</summary>
        private static int SamePromptCount(ImageRecord r)
        {
            var v = _sameView;
            if (v == null || v.Prompts.Count == 0 || r == null || r.origin_tag == "drop") return 0;
            var m = MetaOf(r);
            var b = FindSamePromptBucket(v, m);
            return b != null && b.DistinctCount > 1 ? b.DistinctCount - 1 : 0;
        }

        /// <summary>这些图里有两张以上的「相同的图」的组（来源「相同的图」用：和图片上的「N 张」对得上，只在别的图库里有副本的不算）。</summary>
        private static HashSet<SameGroup> DupGroupsOf(IEnumerable<ImageRecord> list)
        {
            var once = new HashSet<SameGroup>(); var dup = new HashSet<SameGroup>();
            if (_sameView == null || list == null) return dup;
            bool phOn = _config.ph_filter;
            foreach (var r in list)
            {
                var g = SameOf(r);
                if (g == null || (phOn && PhRuleOf(r) != null)) continue;
                if (!once.Add(g)) dup.Add(g);
            }
            return dup;
        }

        /// <summary>和这张图同一份正向提示词、但画面不同的图（同一张图的几份只留一份，精确消歧碰撞，最多 2000 张）。</summary>
        private static List<SimEntry> SamePromptEntries(ImageRecord r)
        {
            var res = new List<SimEntry>();
            var v = _sameView; var m = MetaOf(r);
            if (v == null || m == null || m.source == "none" || PhRuleOf(m) != null) return res;
#if MACOS
            EnsureRecordPayloadLoadedMac(m);
#endif
            var b = FindSamePromptBucket(v, m);
            if (b == null || b.Entries == null || b.Entries.Length < 2) return res;
            var mine = SameOf(r);
            var seen = new HashSet<SameGroup>(); if (mine != null) seen.Add(mine);
            foreach (var e in b.Entries.OrderByDescending(x => SimEntryMtime(x)))
            {
                if (e.Removed || string.Equals(e.Path, r.path, PathComparison) || string.Equals(e.Path, m.path, PathComparison)) continue;
#if MACOS
                if (IsEntryTrashedMac(e)) continue;
#else
                if (IsTrashed(e.Path)) continue;
#endif
                SameGroup g = null;
                if (e.Key.StartsWith("m:", StringComparison.Ordinal))
                {
                    string md = e.Key.Substring(2);
                    if (string.Equals(md, r.md5, StringComparison.OrdinalIgnoreCase) || string.Equals(md, m.md5, StringComparison.OrdinalIgnoreCase)) continue;
                    v.ByMd5.TryGetValue(md, out g);
                }
                else v.ByPath.TryGetValue(e.Path, out g);
                if (g != null && !seen.Add(g)) continue;
                if (ResolveSimEntryPath(e) == null) continue;
                res.Add(e);
                if (res.Count >= 2000) break;
            }
            return res;
        }

        /// <summary>全部图库列表里的一条 → 记录：当前图库里有的用当前的，别的图库的做成临时记录（绝不原地改 SimEntry.Path）；文件不在或已入回收站返回 null。</summary>
        private static ImageRecord RecordOfEntry(SimEntry e)
        {
            if (e == null || e.Removed) return null;
#if MACOS
            if (IsEntryTrashedMac(e)) return null;
            string existingPath = ResolveSimEntryPath(e);
            if (string.IsNullOrEmpty(existingPath)) return null;
            string md5 = e.Key.StartsWith("m:", StringComparison.Ordinal) ? e.Key.Substring(2) : e.QqMediaKey;
            var curMap = SqliteResolveCurrentLibIdsForFilesMac(new List<(long FileId, string Md5)> { (e.FileId, md5) });
            if (curMap.TryGetValue(0, out int curLibId) && curLibId > 0)
            {
                var curRec = GetLibraryRecordByIdMac(curLibId);
                if (curRec != null) return curRec;
            }
            return GetOrCreateForeignRecord(e);
#else
            ImageRecord rec = null;
            lock (_stateLock)
            {
                if (e.Key.StartsWith("m:", StringComparison.Ordinal) && _recByMd5 != null) _recByMd5.TryGetValue(e.Key.Substring(2), out rec);
                if (rec == null && _recByPath != null) _recByPath.TryGetValue(e.Path, out rec);
            }
            if (rec != null) return rec;
            if (IsTrashed(e.Path)) return null;
            if (ResolveSimEntryPath(e) == null) return null;
            return GetOrCreateForeignRecord(e);
#endif
        }

        /// <summary>「同提示词的图」「相同的图」两个临时列表（忽略其它筛选条件，范围是全部图库）；目标图排第一，其余新的在前。</summary>
        private static List<ImageRecord> SpecialMatched(FilterSpec spec, out ImageRecord target)
        {
            var res = new List<ImageRecord>();
            target = GetRecordById(spec.same_prompt_to > 0 ? spec.same_prompt_to : spec.same_image_to);
            if (target == null) return res;
#if MACOS
            EnsureRecordPayloadLoadedMac(target);
#endif
            res.Add(target);
            IEnumerable<SimEntry> list;
            if (spec.same_prompt_to > 0) list = SamePromptEntries(target);
            else { var g = SameOf(target); list = g != null ? g.Members.OrderByDescending(x => SimEntryMtime(x)) : Enumerable.Empty<SimEntry>(); }
            var seenIds = new HashSet<int> { target.id };
            var seenPaths = new HashSet<string>(PathComparer) { target.path };
            foreach (var e in list)
            {
                var r = RecordOfEntry(e);
                if (r == null || !seenIds.Add(r.id) || !seenPaths.Add(r.path)) continue;
                if (_config.ph_filter && PhRuleOf(r) != null) continue;
                res.Add(r);
            }
            return res;
        }

        // ---------- 相同的图叠起来 ----------
        private sealed class StackInfo { public string Key; public List<ImageRecord> Members; public bool Open; public int Index; }

        /// <summary>
        /// 列表里相同的图只留最新的一张（放在它自己的排序位置上），其余的叠在下面；open 里的组照常全部列出来，紧跟在最新那张后面。
        /// info：留在列表里的叠着的图 → 这一叠的信息；hidden：叠在下面的图 → 最上面那张（跳转用）。
        /// </summary>
        private static List<ImageRecord> StackRecords(List<ImageRecord> matched, ICollection<string> open, out Dictionary<ImageRecord, StackInfo> info, out Dictionary<int, ImageRecord> hidden)
        {
            info = new Dictionary<ImageRecord, StackInfo>(); hidden = new Dictionary<int, ImageRecord>();
            if (_sameView == null || matched == null || matched.Count < 2) return matched;
            Dictionary<SameGroup, List<ImageRecord>> by = null;
            var gs = new SameGroup[matched.Count]; // 分组快照可能中途换掉：每张只查一次
            for (int i = 0; i < matched.Count; i++)
            {
                var r = matched[i];
                var g = gs[i] = SameOf(r);
                if (g == null) continue;
                if (by == null) by = new Dictionary<SameGroup, List<ImageRecord>>();
                List<ImageRecord> l; if (!by.TryGetValue(g, out l)) by[g] = l = new List<ImageRecord>(2);
                l.Add(r);
            }
            if (by == null || !by.Values.Any(l => l.Count > 1)) return matched;
            foreach (var l in by.Values)
            {
                if (l.Count > 1)
                    l.Sort((a, b) =>
                    {
                        int c = DisplayTimeOf(b).CompareTo(DisplayTimeOf(a));
                        if (c != 0) return c;
                        c = b.mtime.CompareTo(a.mtime);
                        return c != 0 ? c : (b.size != a.size ? b.size.CompareTo(a.size) : a.id.CompareTo(b.id));
                    });
            }
            var res = new List<ImageRecord>(matched.Count);
            for (int n = 0; n < matched.Count; n++)
            {
                var r = matched[n]; var g = gs[n]; List<ImageRecord> l;
                if (g == null || !by.TryGetValue(g, out l) || l.Count < 2) { res.Add(r); continue; }
                if (!ReferenceEquals(l[0], r)) { if (open == null || !open.Contains(g.Key)) hidden[r.id] = l[0]; continue; }
                bool isOpen = open != null && open.Contains(g.Key);
                for (int i = 0; i < (isOpen ? l.Count : 1); i++) { res.Add(l[i]); info[l[i]] = new StackInfo { Key = g.Key, Members = l, Open = isOpen, Index = i }; }
            }
            return res;
        }

        /// <summary>批量复制时「相同的图只复制一份」：每组留带参数的那份，都一样时留文件最大的。</summary>
        private static List<ImageRecord> OnePerSame(List<ImageRecord> list)
        {
            if (list == null || list.Count < 2 || _sameView == null) return list;
            var best = new Dictionary<SameGroup, ImageRecord>();
            foreach (var r in list)
            {
                var g = SameOf(r); ImageRecord b;
                if (g == null) continue;
                if (!best.TryGetValue(g, out b)) { best[g] = r; continue; }
                bool rm = r.source != "none", bm = b.source != "none";
                if (rm != bm ? rm : r.size > b.size) best[g] = r;
            }
            if (best.Count == 0) return list;
            return list.Where(r => { var g = SameOf(r); ImageRecord b; return g == null || !best.TryGetValue(g, out b) || ReferenceEquals(b, r); }).ToList();
        }
    }
}
