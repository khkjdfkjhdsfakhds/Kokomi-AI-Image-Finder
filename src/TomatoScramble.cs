using System;
using System.Collections.Generic;
using System.Collections.Specialized;
#if !MACOS
using System.Drawing;
using System.Drawing.Imaging;
#endif
using System.IO;
using System.Runtime.InteropServices;
#if !MACOS
using System.Windows.Forms;
#endif

namespace TiefseeFilterApp
{
    // === 小番茄混淆：识别、还原、生成（公开 v1.0，2026-12-03）===
    // 小番茄图片混淆：沿一条铺满整张图的 Gilbert 曲线（任意宽高的广义希尔伯特曲线）给像素排序，
    // 每个像素沿曲线往后挪 round(像素总数 × 0.618…) 位（黄金分割偏移），不需要密钥，图片尺寸不变，也不留任何标记。
    //   混淆：out[curve[(k + offset) % N]] = in[curve[k]]
    //   还原：out[curve[k]] = in[curve[(k + offset) % N]]
    // 曲线生成与掘金文章《图片混淆技术…》里标注「小番茄混淆」的实现逐条核对过（同样的拆分规则、向下取整、三段顺序）。
    // 因为没有标记，识别只能「试着还原一次，看图是不是明显变顺滑了」：相邻像素的平均差值降到原来的 55% 以下才算混淆过。
    // 两个方向都试（防止有的工具方向相反），取更顺滑的那个。还原只用于拖进网页查看的图片，不碰图库里的文件。
    internal static partial class Program
    {
        private const int TomatoMaxPixels = 4096 * 4096;
        private static string TomatoOutDir { get { return Path.Combine(DropDir, "scrambled"); } }

        /// <summary>按小番茄的 Gilbert 曲线顺序列出每个像素的下标（x + y × 宽）。</summary>
        private static int[] GilbertCurve(int width, int height)
        {
            var list = new int[width * height];
            int n = 0;
            if (width >= height) Gilbert2d(0, 0, width, 0, 0, height, width, list, ref n);
            else Gilbert2d(0, 0, 0, height, width, 0, width, list, ref n);
            if (n != list.Length) throw new InvalidOperationException("Gilbert 曲线长度不对：" + n + " / " + list.Length);
            return list;
        }

        // 与 Jakub Červený 的 gilbert2d 相同；除以 2 一律向下取整（>> 1），与 JS 的 Math.floor 一致
        private static void Gilbert2d(int x, int y, int ax, int ay, int bx, int by, int stride, int[] list, ref int n)
        {
            int w = Math.Abs(ax + ay), h = Math.Abs(bx + by);
            int dax = Math.Sign(ax), day = Math.Sign(ay), dbx = Math.Sign(bx), dby = Math.Sign(by);
            if (h == 1)
            {
                for (int i = 0; i < w; i++) { list[n++] = x + y * stride; x += dax; y += day; }
                return;
            }
            if (w == 1)
            {
                for (int i = 0; i < h; i++) { list[n++] = x + y * stride; x += dbx; y += dby; }
                return;
            }
            int ax2 = ax >> 1, ay2 = ay >> 1, bx2 = bx >> 1, by2 = by >> 1;
            int w2 = Math.Abs(ax2 + ay2), h2 = Math.Abs(bx2 + by2);
            if (2 * w > 3 * h)
            {
                if ((w2 % 2) != 0 && w > 2) { ax2 += dax; ay2 += day; }
                Gilbert2d(x, y, ax2, ay2, bx, by, stride, list, ref n);
                Gilbert2d(x + ax2, y + ay2, ax - ax2, ay - ay2, bx, by, stride, list, ref n);
            }
            else
            {
                if ((h2 % 2) != 0 && h > 2) { bx2 += dbx; by2 += dby; }
                Gilbert2d(x, y, bx2, by2, ax2, ay2, stride, list, ref n);
                Gilbert2d(x + bx2, y + by2, ax, ay, bx - bx2, by - by2, stride, list, ref n);
                Gilbert2d(x + (ax - dax) + (bx2 - dbx), y + (ay - day) + (by2 - dby), -bx2, -by2, -(ax - ax2), -(ay - ay2), stride, list, ref n);
            }
        }

        private static int TomatoOffset(int total) { return (int)Math.Floor(total * (Math.Sqrt(5) - 1) / 2 + 0.5); } // 同 JS Math.round

        /// <summary>decode = true：还原；false：混淆。</summary>
        private static void TomatoPermute(int[] src, int[] dst, int[] curve, bool decode)
        {
            int total = curve.Length, off = TomatoOffset(total);
            for (int k = 0; k < total; k++)
            {
                int j = k + off; if (j >= total) j -= total;
                if (decode) dst[curve[k]] = src[curve[j]];
                else dst[curve[j]] = src[curve[k]];
            }
        }

        /// <summary>相邻像素（右、下）的平均差值：照片 / 插画一般在十几，被打乱的图会高得多。超过约一百万个像素时隔几个取样。</summary>
        private static double NeighborDiff(int[] px, int w, int h)
        {
            int step = Math.Max(1, (int)Math.Sqrt((double)w * h / 1000000.0));
            long sum = 0, cnt = 0;
            for (int y = 0; y < h - 1; y += step)
            {
                int row = y * w;
                for (int x = 0; x < w - 1; x += step)
                {
                    int a = px[row + x];
                    sum += PixDiff(a, px[row + x + 1]) + PixDiff(a, px[row + w + x]);
                    cnt += 2;
                }
            }
            return cnt == 0 ? 0 : (double)sum / cnt;
        }

        private static int PixDiff(int a, int b)
        {
            return Math.Abs(((a >> 16) & 255) - ((b >> 16) & 255)) + Math.Abs(((a >> 8) & 255) - ((b >> 8) & 255))
                 + Math.Abs((a & 255) - (b & 255)) + Math.Abs(((a >> 24) & 255) - ((b >> 24) & 255));
        }

        /// <summary>读出 32 位 ARGB 像素。applyExif = true 时先按 EXIF 方向转正（和浏览器里看到的一样）。读不了 / 太大返回 null 并给出原因。</summary>
        private static int[] LoadArgbPixels(string file, bool applyExif, out int w, out int h, out bool hasAlpha, out string why)
        {
            byte[] bytes;
            try { bytes = ReadAllBytesShared(file); }
            catch (Exception ex) { w = h = 0; hasAlpha = false; why = "读不了文件：" + ex.Message; return null; }
            return LoadArgbPixels(bytes, applyExif, out w, out h, out hasAlpha, out why);
        }

#if !MACOS && !KOKOMI_ANDROID
        // 安卓版（android 文件夹）与 macOS 版有自己的 LoadArgbPixels(byte[]) / SaveArgbPng(Stream) 实现
        private static int[] LoadArgbPixels(byte[] bytes, bool applyExif, out int w, out int h, out bool hasAlpha, out string why)
        {
            w = h = 0; hasAlpha = false; why = "";
            try
            {
                using (var ms = new MemoryStream(bytes))
                using (var img = Image.FromStream(ms))
                {
                    if (img.RawFormat.Guid == ImageFormat.Gif.Guid) { why = "GIF 动图不支持"; return null; }
                    if ((long)img.Width * img.Height > TomatoMaxPixels) { why = "图片太大（" + img.Width + "×" + img.Height + "，最大 4096×4096）"; return null; }
                    if (img.Width < 16 || img.Height < 16) { why = "图片太小（" + img.Width + "×" + img.Height + "）"; return null; }
                    hasAlpha = Image.IsAlphaPixelFormat(img.PixelFormat);
                    // 直接锁解码出来的位图（不经过 new Bitmap(img) 重画一遍：重画会把半透明像素的颜色算偏 1，像素就不再原样了）
                    var bmp = img as Bitmap;
                    if (bmp == null) { why = "不是位图"; return null; }
                    {
                        if (applyExif) { var orient = GetExifRotateFlip(img); if (orient != RotateFlipType.RotateNoneFlipNone) bmp.RotateFlip(orient); }
                        w = bmp.Width; h = bmp.Height;
                        var px = new int[w * h];
                        var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                        try
                        {
                            if (bd.Stride == w * 4) Marshal.Copy(bd.Scan0, px, 0, px.Length);
                            else for (int y = 0; y < h; y++) Marshal.Copy(new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), px, y * w, w);
                        }
                        finally { bmp.UnlockBits(bd); }
                        return px;
                    }
                }
            }
            catch (Exception ex) { why = "读不出像素（WebP 等格式不支持）：" + ex.Message; return null; }
        }
#endif
        /// <summary>把像素原样存成 PNG（有透明通道时存 32 位，保证 NAI 隐写这类藏在透明通道最低位的数据不丢）。</summary>
        private static void SaveArgbPng(int[] px, int w, int h, bool hasAlpha, string outFile)
        {
            using (var fs = new FileStream(outFile, FileMode.Create, FileAccess.Write, FileShare.Read)) SaveArgbPng(px, w, h, hasAlpha, fs);
        }

#if !MACOS
        private static void SaveArgbPng(int[] px, int w, int h, bool hasAlpha, Stream outStream)
        {
            using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
            {
                var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    if (bd.Stride == w * 4) Marshal.Copy(px, 0, bd.Scan0, px.Length);
                    else for (int y = 0; y < h; y++) Marshal.Copy(px, y * w, new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), w);
                }
                finally { bmp.UnlockBits(bd); }
                if (hasAlpha) bmp.Save(outStream, ImageFormat.Png);
                else using (var rgb = bmp.Clone(new Rectangle(0, 0, w, h), PixelFormat.Format24bppRgb)) rgb.Save(outStream, ImageFormat.Png);
            }
        }
#endif

        /// <summary>
        /// 看看拖进来的图是不是被小番茄混淆过；是的话把还原后的图存成 PNG（像素原样保留，NAI 隐写也就跟着回来了）并返回它的路径，不是返回 null。
        /// </summary>
        private static string TryUndoTomato(string file, string outFile, out string detail)
        {
            int w, h; bool hasAlpha;
            int[] px = LoadArgbPixels(file, false, out w, out h, out hasAlpha, out detail); // 混淆图本身不按 EXIF 转（小番茄输出的 PNG / JPEG 没有方向信息）
            if (px == null) return null;
            int[] outPx = DetectTomatoPixels(px, w, h, out detail);
            if (outPx == null) return null;
            try { SaveArgbPng(outPx, w, h, hasAlpha, outFile); return outFile; }
            catch (Exception ex) { detail += "；保存还原图失败：" + ex.Message; try { File.Delete(outFile); } catch { } return null; }
        }

        /// <summary>判断这些像素是不是小番茄混淆过的；是的话返回还原后的像素，不是返回 null。</summary>
        private static int[] DetectTomatoPixels(int[] px, int w, int h, out string detail) { int dir; return DetectTomatoPixels(px, w, h, out detail, out dir); }

        /// <summary>
        /// 手动解混淆：不判断像不像混淆图，直接按更平滑的方向还原。dir：1 = 还原方向，2 = 反方向；
        /// ratio = 还原后 / 原图 的相邻像素差（真正的混淆图一般 0.6~0.8，压得很厉害的 JPEG 混淆图约 0.95 也能还原；超过 1.1 = 还原后反而更乱，说明这张图没法这样还原）。
        /// </summary>
        private static int[] ForceTomatoPixels(int[] px, int w, int h, out int dir, out double ratio, out string detail)
        {
            double dIn = Math.Max(0.01, NeighborDiff(px, w, h));
            int[] curve = GilbertCurve(w, h);
            int[] outPx = new int[px.Length];
            TomatoPermute(px, outPx, curve, false);
            double dEnc = NeighborDiff(outPx, w, h);
            TomatoPermute(px, outPx, curve, true);
            double dDec = NeighborDiff(outPx, w, h);
            if (dEnc < dDec * 0.95) { dir = 2; TomatoPermute(px, outPx, curve, false); ratio = dEnc / dIn; }
            else { dir = 1; ratio = dDec / dIn; }
            detail = w + "×" + h + "，相邻像素差 原图 " + dIn.ToString("0.0") + " / 还原方向 " + dDec.ToString("0.0") + " / 反方向 " + dEnc.ToString("0.0") + "（手动）";
            return outPx;
        }

        /// <summary>按记下的方向直接还原（dir：1 = 还原方向，2 = 反方向）。</summary>
        private static int[] ApplyTomatoDir(int[] px, int w, int h, int dir)
        {
            int[] outPx = new int[px.Length];
            TomatoPermute(px, outPx, GilbertCurve(w, h), dir != 2);
            return outPx;
        }

        private static int[] DetectTomatoPixels(int[] px, int w, int h, out string detail, out int dir)
        {
            dir = 0;
            double dIn = NeighborDiff(px, w, h);
            if (dIn < 1.5) { detail = "纯色图（" + dIn.ToString("0.0") + "）"; return null; }
            // 实测：Gilbert 曲线会把一段段像素保持在一起，所以打乱后的图并不完全是噪点（插画约 ×1.5 粗糙）。
            // 普通图片无论往哪个方向变换都会更粗糙（×1.4~2.4）；小番茄混淆过的图往还原方向变换会明显更平滑（PNG ×0.66、JPEG ×0.75），往另一个方向则更粗糙。
            // 所以要求某个方向同时比原图和另一个方向都平滑 15% 以上。
            int[] curve = GilbertCurve(w, h);
            int[] outPx = new int[px.Length];
            TomatoPermute(px, outPx, curve, true);
            double dDec = NeighborDiff(outPx, w, h);
            TomatoPermute(px, outPx, curve, false);
            double dEnc = NeighborDiff(outPx, w, h);
            bool decOk = dDec < dIn * 0.85 && dDec < dEnc * 0.85, encOk = !decOk && dEnc < dIn * 0.85 && dEnc < dDec * 0.85;
            detail = w + "×" + h + "，相邻像素差 原图 " + dIn.ToString("0.0") + " / 还原方向 " + dDec.ToString("0.0") + " / 反方向 " + dEnc.ToString("0.0");
            if (!decOk && !encOk) return null;
            if (decOk) { TomatoPermute(px, outPx, curve, true); dir = 1; } // 缓冲区里现在是反方向的结果：重新算一遍还原方向
            else { detail += "（按反方向还原）"; dir = 2; }
            return outPx;
        }

        /// <summary>像素编码成 PNG 字节（同 SaveArgbPng，不落盘）。</summary>
        private static byte[] EncodeArgbPng(int[] px, int w, int h, bool hasAlpha)
        {
            using (var ms = new MemoryStream()) { SaveArgbPng(px, w, h, hasAlpha, ms); return ms.ToArray(); }
        }

        /// <summary>
        /// 「复制混淆图」：把这张图用小番茄的算法打乱，存成 PNG 放进剪贴板（文件 + PNG + 位图，同「复制图片」）。
        /// 粘贴到 QQ 发出去的是这个 PNG 文件（无损），对方用小番茄或本程序（拖进网页）就能还原，NAI 隐写也会跟着还原。
        /// </summary>
#if !KOKOMI_ANDROID
        private static Dictionary<string, object> CopyTomatoToClipboard(ImageRecord rec)
        {
            if (rec == null || !File.Exists(rec.path)) return new Dictionary<string, object> { { "error", "未找到该图片文件，请刷新后重试" } };
#if !MACOS
            if (_uiForm == null || _uiForm.IsDisposed) return new Dictionary<string, object> { { "error", "程序界面线程不可用" } };
#endif

            int w, h; bool hasAlpha; string why;
            int[] px = LoadArgbPixels(rec.path, true, out w, out h, out hasAlpha, out why);
            if (px == null) return new Dictionary<string, object> { { "error", why } };
            int[] outPx = new int[px.Length];
            TomatoPermute(px, outPx, GilbertCurve(w, h), false);
            px = null;
            string outFile;
            byte[] png;
            try
            {
#if MACOS
                string directory = Path.Combine(TomatoOutDir, rec.id.ToString());
#else
                string directory = TomatoOutDir;
#endif
                Directory.CreateDirectory(directory);
                string stem = Path.GetFileNameWithoutExtension(string.IsNullOrEmpty(rec.name) ? rec.path : rec.name);
                foreach (char c in Path.GetInvalidFileNameChars()) stem = stem.Replace(c, '_');
                if (stem.Length > 80) stem = stem.Substring(0, 80);
                outFile = Path.Combine(directory, (stem.Length == 0 ? "image" : stem) + "_混淆.png");
#if MACOS
                png = CopyPngTextChunks(rec.path, EncodeArgbPng(outPx, w, h, hasAlpha));
                WriteImageAtomic(outFile, png);
#else
                SaveArgbPng(outPx, w, h, hasAlpha, outFile);
                png = CopyPngTextChunks(rec.path, File.ReadAllBytes(outFile));
                File.WriteAllBytes(outFile, png);
#endif
            }
            catch (Exception ex) { LogWarn("生成混淆图失败：" + ex.Message); return new Dictionary<string, object> { { "error", "生成混淆图失败：" + ex.Message } }; }

#if !MACOS
            string err = null;
            Bitmap bmp = null;
            try
            {
                using (var ms = new MemoryStream(png)) using (var img = Image.FromStream(ms)) bmp = new Bitmap(img);
                _uiForm.Invoke((MethodInvoker)delegate
                {
                    try
                    {
                        var data = new DataObject();
                        var files = new StringCollection();
                        files.Add(outFile);
                        data.SetFileDropList(files);
                        data.SetImage(bmp);
                        data.SetData("PNG", false, new MemoryStream(png));
                        Clipboard.SetDataObject(data, true, 5, 100);
                    }
                    catch (Exception ex) { err = ex.Message; }
                });
            }
            catch (Exception ex) { err = ex.Message; }
            finally { if (bmp != null) bmp.Dispose(); }
            if (err != null) { LogWarn("复制混淆图到剪贴板失败：" + err); return new Dictionary<string, object> { { "error", "复制失败：" + err } }; }
            LogInfo("复制混淆图：" + w + "×" + h + "，" + png.Length + " 字节");
            return new Dictionary<string, object> { { "ok", true }, { "width", w }, { "height", h } };
#else
            var result = CopyPngToClipboard(outFile, png);
            if (result.ContainsKey("ok")) { result["width"] = w; result["height"] = h; }
            return result;
#endif
        }
#endif
    }
}
