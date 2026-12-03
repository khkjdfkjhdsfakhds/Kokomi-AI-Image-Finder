using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace TiefseeFilterApp
{
    // === 图库里的小番茄混淆图：自动认出来、缩略图 / 预览 / 大图显示还原后的样子（公开 v1.0，2026-12-03）===
    // · 只检查「无数据」、30KB 以上、约 450×450 以上的图（表情包、小截图不可能是混淆图，也省时间）。
    // · 不在扫描时全部检查（33 万张要好几个小时），而是网格里显示到哪一页，就把那一页还没检查过的图排进一个低优先级后台线程；
    //   结果记在 tomato_checked.tsv（路径|修改时间|大小 → 0/1，可以随时删，删了就重新检查），所以每张图只检查一次。
    // · 发现混淆图后 _tomatoVersion + 1，网页轮询到变化时刷新这一页的缩略图和标注。
    // · 原文件从不改动：缩略图按还原后的像素生成（另一个缓存键），大图 / 预览由 /api/img 现场还原（最近几张放内存里）。
    internal static partial class Program
    {
        private static string TomatoIndexPath { get { return Path.Combine(DataDir, "tomato_checked.tsv"); } }
        private static readonly object _tomatoLock = new object();
        private static Dictionary<string, bool> _tomatoIndex;                 // 在 _tomatoLock 内访问
        private static readonly LinkedList<ImageRecord> _tomatoQueue = new LinkedList<ImageRecord>();
        private static readonly HashSet<string> _tomatoQueued = new HashSet<string>(StringComparer.Ordinal);
        private static readonly AutoResetEvent _tomatoSignal = new AutoResetEvent(false);
        private static Thread _tomatoThread;
        private static int _tomatoVersion;                                     // 发现新的混淆图 / 改了标记时 + 1（/api/scan_status 返回）
        private static int _tomatoFound;
        private const int TomatoMinPixels = 200000;                           // 约 450×450
        private static readonly LinkedList<KeyValuePair<string, byte[]>> _tomatoPngCache = new LinkedList<KeyValuePair<string, byte[]>>(); // 最近还原的几张大图

        private static string TomatoKey(ImageRecord r) { return PathKey(r.path) + "|" + r.mtime + "|" + r.size; }

        private static void EnsureTomatoIndexLoadedLocked()
        {
            if (_tomatoIndex != null) return;
            var d = new Dictionary<string, bool>(StringComparer.Ordinal);
            int found = 0;
            try
            {
                if (File.Exists(TomatoIndexPath))
                    foreach (string line in File.ReadLines(TomatoIndexPath, Encoding.UTF8))
                    {
                        int tab = line.LastIndexOf('\t');
                        if (tab <= 0) continue;
                        string flag = line.Substring(tab + 1).Trim();
                        if (flag != "0" && flag != "1") continue;   // 写到一半的行
                        d[line.Substring(0, tab)] = flag == "1";
                    }
                foreach (var kv in d) if (kv.Value) found++;
            }
            catch (Exception ex) { LogWarn("读取小番茄检查记录失败（会重新检查）：" + ex.Message); }
            _tomatoIndex = d; _tomatoFound = found;
        }

        /// <summary>1 = 是混淆图，0 = 不是，-1 = 还没检查（拖入查看的临时记录另算，一律 -1）。</summary>
        private static int TomatoState(ImageRecord r)
        {
            if (r == null || r.origin_tag == "drop" || string.IsNullOrEmpty(r.path)) return -1;
            string k = TomatoKey(r);
            lock (_tomatoLock) { EnsureTomatoIndexLoadedLocked(); bool v; return _tomatoIndex.TryGetValue(k, out v) ? (v ? 1 : 0) : -1; }
        }
        private static bool IsTomatoRecord(ImageRecord r) { return TomatoState(r) == 1; }

        private static bool IsTomatoCandidate(ImageRecord r)
        {
            if (r == null || r.source != "none" || r.origin_tag == "drop") return false;
#if !MACOS
            if (r.size < 30 * 1024) return false;
#endif
            return !r.path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>列表接口调用：把这一页里还没检查过的图排进后台检查，排在最前面（最新看的先查）。</summary>
        private static void QueueTomatoChecks(List<ImageRecord> recs)
        {
            if (recs == null || recs.Count == 0) return;
            bool any = false;
            lock (_tomatoLock)
            {
                EnsureTomatoIndexLoadedLocked();
                for (int i = recs.Count - 1; i >= 0; i--)
                {
                    var r = recs[i];
                    if (!IsTomatoCandidate(r)) continue;
                    string k = TomatoKey(r);
                    if (_tomatoIndex.ContainsKey(k) || _tomatoQueued.Contains(k)) continue;
                    _tomatoQueue.AddFirst(r); _tomatoQueued.Add(k); any = true;
                }
                while (_tomatoQueue.Count > 3000) { var last = _tomatoQueue.Last.Value; _tomatoQueue.RemoveLast(); _tomatoQueued.Remove(TomatoKey(last)); }
                if (any && _tomatoThread == null)
                {
                    _tomatoThread = new Thread(TomatoLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "TomatoCheck" };
                    _tomatoThread.Start();
                }
            }
            if (any) _tomatoSignal.Set();
        }

        private static void TomatoLoop()
        {
            while (_running)
            {
                _tomatoSignal.WaitOne(10000);
                while (_running)
                {
                    ImageRecord r; string k;
                    lock (_tomatoLock)
                    {
                        if (_tomatoQueue.Count == 0) break;
                        r = _tomatoQueue.First.Value; _tomatoQueue.RemoveFirst();
                        k = TomatoKey(r); _tomatoQueued.Remove(k);
                        if (_tomatoIndex.ContainsKey(k)) continue;
                    }
                    try { CheckLibraryTomato(r, k); }
                    catch (Exception ex) { LogError("检查小番茄混淆失败 " + r.path, ex); RecordTomatoResult(k, false); }
                }
            }
        }

        private static void CheckLibraryTomato(ImageRecord r, string key)
        {
            byte[] bytes;
            try { bytes = ReadAllBytesShared(r.path); }
            catch (Exception) { return; }   // 文件被占用 / 没了：不记结果，下次显示到时再查
            int w, h; bool alpha; string why;
            // 先只读尺寸（不解码像素），小图直接记「不是」
            try
            {
#if !MACOS
                using (var ms = new MemoryStream(bytes))
                using (var img = System.Drawing.Image.FromStream(ms, false, false))
                    if ((long)img.Width * img.Height < TomatoMinPixels || (long)img.Width * img.Height > TomatoMaxPixels) { RecordTomatoResult(key, false); return; }
#else
                long pixels = ReadPixelCount(bytes);
                if (pixels < TomatoMinPixels || pixels > TomatoMaxPixels) { RecordTomatoResult(key, false); return; }
#endif
            }
            catch { RecordTomatoResult(key, false); return; }   // GDI+ 读不了（WebP 等）
            int[] px = LoadArgbPixels(bytes, false, out w, out h, out alpha, out why);
            if (px == null) { RecordTomatoResult(key, false); return; }
            string detail;
            int[] restored = DetectTomatoPixels(px, w, h, out detail);
            if (restored == null) { RecordTomatoResult(key, false); return; }
            // 先把还原后的缩略图做好，网页刷新时直接就有
            try
            {
                byte[] png = EncodeArgbPng(restored, w, h, alpha);
                RememberTomatoPng(key, png);
                byte[] thumb = null;
#if MACOS
                try { thumb = RenderThumbJpeg(png); } catch { }
#else
                try { thumb = RenderThumbJpegWic(png); } catch { try { thumb = RenderThumbJpeg(png); } catch { } }
#endif
                if (thumb != null) SaveThumbAtomic(GetThumbPath(r, "|tomato"), thumb);
            }
            catch (Exception ex) { LogWarn("生成混淆图的还原缩略图失败：" + ex.Message); }
            RecordTomatoResult(key, true);
            LogInfo("图库里发现小番茄混淆图：" + r.name + "（" + detail + "）");
        }

        private static void RecordTomatoResult(string key, bool isTomato)
        {
            lock (_tomatoLock)
            {
                EnsureTomatoIndexLoadedLocked();
                bool old;
                bool had = _tomatoIndex.TryGetValue(key, out old);
                _tomatoIndex[key] = isTomato;
                if (isTomato && !(had && old)) { _tomatoFound++; _tomatoVersion++; }
                else if (!isTomato && had && old) { _tomatoFound--; _tomatoVersion++; }
                try { File.AppendAllText(TomatoIndexPath, key + "\t" + (isTomato ? "1" : "0") + "\r\n", new UTF8Encoding(false)); }
                catch (Exception ex) { LogWarn("写入小番茄检查记录失败：" + ex.Message); }
            }
        }

        private static void RememberTomatoPng(string key, byte[] png)
        {
            lock (_tomatoPngCache)
            {
                for (var n = _tomatoPngCache.First; n != null; n = n.Next) if (n.Value.Key == key) { _tomatoPngCache.Remove(n); break; }
                _tomatoPngCache.AddFirst(new KeyValuePair<string, byte[]>(key, png));
                while (_tomatoPngCache.Count > 4) _tomatoPngCache.RemoveLast();
            }
        }

        /// <summary>还原后的整张图（PNG）。最近几张从内存取，否则现场还原；原文件变了 / 不再像混淆图时返回 null。</summary>
        private static byte[] GetTomatoRestoredPng(ImageRecord r)
        {
            string key = TomatoKey(r);
            lock (_tomatoPngCache)
                for (var n = _tomatoPngCache.First; n != null; n = n.Next)
                    if (n.Value.Key == key) { _tomatoPngCache.Remove(n); _tomatoPngCache.AddFirst(n); return n.Value.Value; }
            int w, h; bool alpha; string why;
            int[] px = LoadArgbPixels(r.path, false, out w, out h, out alpha, out why);
            if (px == null) return null;
            string detail;
            int[] restored = DetectTomatoPixels(px, w, h, out detail);
            if (restored == null) return null;
            byte[] png = EncodeArgbPng(restored, w, h, alpha);
            RememberTomatoPng(key, png);
            return png;
        }

        /// <summary>混淆图的缩略图：按还原后的像素生成（缓存键和普通缩略图不同）；图本身够小时返回还原后的 PNG。</summary>
        private static byte[] GetTomatoThumb(ImageRecord r, out string mime)
        {
            mime = "image/jpeg";
            string tp = GetThumbPath(r, "|tomato");
            try { if (File.Exists(tp)) return File.ReadAllBytes(tp); } catch { }
            byte[] png = GetTomatoRestoredPng(r);
            if (png == null) return null;
            byte[] thumb = null;
#if MACOS
            try { thumb = RenderThumbJpeg(png); } catch { }
#else
            try { thumb = RenderThumbJpegWic(png); } catch { try { thumb = RenderThumbJpeg(png); } catch { } }
#endif
            if (thumb == null) { mime = "image/png"; return png; }
            SaveThumbAtomic(tp, thumb);
            return thumb;
        }

        /// <summary>用户说「这不是混淆图」：记成不是（以后照原样显示）。</summary>
        private static Dictionary<string, object> MarkTomato(ImageRecord r, bool isTomato)
        {
            if (r == null || r.origin_tag == "drop") return new Dictionary<string, object> { { "error", "记录不存在，请刷新后重试" } };
            RecordTomatoResult(TomatoKey(r), isTomato);
            return new Dictionary<string, object> { { "ok", true } };
        }

        /// <summary>网页轮询到 tomato_version 变化后问：这些 id 里哪些是混淆图。</summary>
        private static Dictionary<string, object> GetTomatoFlags(List<int> ids)
        {
            var hit = new List<int>();
            if (ids != null)
                foreach (int id in ids)
                {
                    var r = GetRecordById(id);
                    if (r != null && IsTomatoRecord(r)) hit.Add(id);
                }
            return new Dictionary<string, object> { { "ok", true }, { "ids", hit } };
        }

        /// <summary>混淆图另存成还原后的 PNG 文件（复制图片 / 用看图软件打开时用）；失败返回 null。</summary>
        private static string WriteTomatoRestoredFile(ImageRecord r)
        {
            byte[] png = GetTomatoRestoredPng(r);
            if (png == null) return null;
#if MACOS
            string directory = Path.Combine(TomatoOutDir, r.id.ToString());
#else
            string directory = TomatoOutDir;
#endif
            Directory.CreateDirectory(directory);
            string stem = Path.GetFileNameWithoutExtension(string.IsNullOrEmpty(r.name) ? r.path : r.name);
            foreach (char c in Path.GetInvalidFileNameChars()) stem = stem.Replace(c, '_');
            string file = Path.Combine(directory, (stem.Length == 0 ? "image" : stem) + "_已还原.png");
#if MACOS
            WriteImageAtomic(file, png);
#else
            File.WriteAllBytes(file, png);
#endif
            return file;
        }

        private static string TomatoRestoredName(ImageRecord r)
        {
            string stem = Path.GetFileNameWithoutExtension(string.IsNullOrEmpty(r.name) ? r.path : r.name);
            return (string.IsNullOrEmpty(stem) ? "image" : stem) + "_已还原.png";
        }
    }
}
