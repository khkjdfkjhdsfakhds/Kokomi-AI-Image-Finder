using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
#if !MACOS
using System.Drawing;
using System.Drawing.Imaging;
#endif
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
#if !MACOS
using System.Windows.Forms;
#endif

namespace TiefseeFilterApp
{
    internal static partial class Program
    {
        private static Dictionary<string, string> ReadStealthPng(string filePath, bool fastAlphaOnly)
        {
            var chunks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                // 先只解码前几十~120 行读签名（审查 P8）：两种签名都没有就不必整张解码。预判不了（隔行扫描、16 位、调色板等）时照旧整张解码。
                if (PrecheckStealthSignature(filePath, !fastAlphaOnly) == 0) return chunks;

                byte[] buf; int w, h, stride; bool hasAlpha;
                if (!LoadStealthBgra(filePath, fastAlphaOnly, out buf, out w, out h, out stride, out hasAlpha)) return chunks;
                string payload = hasAlpha ? ExtractStealthPayload(buf, w, h, stride, true) : null;
                if (string.IsNullOrEmpty(payload) && !fastAlphaOnly) payload = ExtractStealthPayload(buf, w, h, stride, false);
                if (string.IsNullOrEmpty(payload)) return chunks;
                try
                {
                    var jss = NewJson();
                    var dict = jss.DeserializeObject(payload) as IDictionary<string, object>;
                    if (dict != null)
                    {
                        foreach (var kv in dict)
                            if (kv.Value != null)
                                chunks[kv.Key] = (kv.Value is IDictionary<string, object> || kv.Value is IList) ? jss.Serialize(kv.Value) : kv.Value.ToString();
                        chunks["_from_stealth"] = "1";
                        return chunks;
                    }
                }
                catch { }
                // 不是 JSON：多半是图被压缩 / 缩放过、隐写位已损坏的残片——去掉控制字符并限长，免得几万字的乱码进缓存（审查 S7）
                chunks["parameters"] = CleanStealthText(payload); chunks["_from_stealth"] = "1";
            }
            catch { }
            return chunks;
        }

#if !KOKOMI_ANDROID && !MACOS
        /// <summary>读出整张图的 32 位像素（内存顺序 B G R A，同 LockBits Format32bppArgb）。太大 / 太小、只查透明通道但没有透明通道时返回 false。
        /// 安卓版（android 文件夹）与 macOS 版用自己的同名实现。</summary>
        private static bool LoadStealthBgra(string filePath, bool fastAlphaOnly, out byte[] buf, out int w, out int h, out int stride, out bool hasAlpha)
        {
            buf = null; stride = 0;
            using (var bmp = new Bitmap(filePath))
            {
                w = bmp.Width; h = bmp.Height;
                hasAlpha = Image.IsAlphaPixelFormat(bmp.PixelFormat);
                if (w * h > 4096 * 4096 || w * h < 64) return false;
                if (fastAlphaOnly && !hasAlpha) return false;
                var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try { stride = bd.Stride; if (stride <= 0) return false; buf = new byte[stride * h]; Marshal.Copy(bd.Scan0, buf, 0, buf.Length); }
                finally { bmp.UnlockBits(bd); }
            }
            return true;
        }
#endif

        private static string CleanStealthText(string payload)
        {
            int ctrl = 0;
            foreach (char c in payload) if (c < 0x20 && c != '\n' && c != '\r' && c != '\t') ctrl++;
            if (ctrl == 0) return payload;
            string s = CtrlCharsRe.Replace(payload, " ").Trim();
            return s.Length > 4000 ? s.Substring(0, 4000) : s;
        }

        /// <summary>
        /// 隐写签名预判：只解压 IDAT 到读出签名所需的行数（签名按列优先存放，alpha 签名 120 位 = 第 0 列前 120 行，RGB 签名 = 前 40 行）。
        /// 返回 0 = 要检查的签名都没有（可以跳过整张解码）；1 = 有签名或无法预判（交给完整解码）。
        /// 只处理 8 位、非隔行的 RGB / RGBA；RGB 带 tRNS（GDI+ 会生成 alpha 通道）或 RGB 签名检查时图里带色彩校正块（GDI+ 可能改动 RGB 值）一律交给完整解码。
        /// </summary>
        private static int PrecheckStealthSignature(string filePath, bool checkRgb)
        {
            try
            {
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536))
                {
                    byte[] sig = new byte[8];
                    if (ReadExact(fs, sig, 0, 8) != 8 || sig[0] != 0x89 || sig[1] != 0x50 || sig[2] != 0x4E || sig[3] != 0x47) return 1;
                    int w = 0, h = 0, bitDepth = 0, colorType = -1, interlace = 0;
                    bool hasTrns = false, hasColorMgmt = false;
                    byte[] hdr = new byte[8];
                    while (ReadExact(fs, hdr, 0, 8) == 8)
                    {
                        uint len = ((uint)hdr[0] << 24) | ((uint)hdr[1] << 16) | ((uint)hdr[2] << 8) | hdr[3];
                        string type = Encoding.ASCII.GetString(hdr, 4, 4);
                        if (len > fs.Length - fs.Position) return 1;
                        if (type == "IHDR")
                        {
                            if (len != 13) return 1;
                            byte[] ih = new byte[13];
                            if (ReadExact(fs, ih, 0, 13) != 13) return 1;
                            w = (ih[0] << 24) | (ih[1] << 16) | (ih[2] << 8) | ih[3];
                            h = (ih[4] << 24) | (ih[5] << 16) | (ih[6] << 8) | ih[7];
                            bitDepth = ih[8]; colorType = ih[9]; interlace = ih[12];
                            fs.Seek(4, SeekOrigin.Current);
                            continue;
                        }
                        if (type == "IDAT")
                        {
                            if (w <= 0 || h <= 0 || bitDepth != 8 || interlace != 0 || (colorType != 6 && colorType != 2)) return 1;
                            if (colorType == 2 && hasTrns) return 1;
                            bool checkAlpha = colorType == 6;
                            bool rgb = checkRgb;
                            if (!checkAlpha && !rgb) return 0;     // 只查 alpha 却没有 alpha 通道：与完整解码的结论一致（不会有）
                            int bpp = colorType == 6 ? 4 : 3;
                            if ((long)w * bpp > 64L * 1024 * 1024) return 1;
                            int needRows = checkAlpha ? 120 : 40;   // 15 字节签名：alpha 每像素 1 位，RGB 每像素 3 位
                            bool columnOnly = h >= needRows;
                            int rows = columnOnly ? needRows : h;
                            int outW = columnOnly ? 1 : w;
                            if (!columnOnly && (long)w * h > 4096L * 4096L) return 1;
                            byte[] outBuf = new byte[outW * rows * 4];
                            using (var idat = new PngIdatStream(fs, len))
                            {
                                int cmf = idat.ReadByte(), flg = idat.ReadByte();
                                if (cmf < 0 || flg < 0 || (cmf & 0x0F) != 8 || (flg & 0x20) != 0) return 1;
                                using (var ds = new DeflateStream(idat, CompressionMode.Decompress))
                                {
                                    int rowBytes = w * bpp;
                                    byte[] prev = new byte[rowBytes], cur = new byte[rowBytes];
                                    for (int y = 0; y < rows; y++)
                                    {
                                        int ft = ds.ReadByte();
                                        if (ft < 0 || ReadExact(ds, cur, 0, rowBytes) != rowBytes) return 1;
                                        if (!UnfilterPngRow(ft, cur, prev, bpp)) return 1;
                                        for (int x = 0; x < outW; x++)
                                        {
                                            int si = x * bpp, di = (y * outW + x) * 4;
                                            outBuf[di + 2] = cur[si]; outBuf[di + 1] = cur[si + 1]; outBuf[di] = cur[si + 2];
                                            outBuf[di + 3] = bpp == 4 ? cur[si + 3] : (byte)255;
                                        }
                                        byte[] t = prev; prev = cur; cur = t;
                                    }
                                }
                            }
                            int stride = outW * 4;
                            if (checkAlpha)
                            {
                                byte[] s;
                                if (new StealthBitReader(outBuf, outW, rows, stride, true).TryReadBytes(15, out s))
                                {
                                    string a = Encoding.ASCII.GetString(s);
                                    if (a == "stealth_pngcomp" || a == "stealth_pnginfo") return 1;
                                }
                            }
                            if (rgb)
                            {
                                if (hasColorMgmt) return 1;
                                int rgbRows = Math.Min(rows, 40);
                                byte[] s;
                                if (new StealthBitReader(outBuf, outW, columnOnly ? rgbRows : rows, stride, false).TryReadBytes(15, out s))
                                {
                                    string r = Encoding.ASCII.GetString(s);
                                    if (r == "stealth_rgbcomp" || r == "stealth_rgbinfo") return 1;
                                }
                            }
                            return 0;
                        }
                        if (type == "tRNS") hasTrns = true;
                        else if (type == "gAMA" || type == "iCCP" || type == "cHRM" || type == "sRGB") hasColorMgmt = true;
                        else if (type == "IEND") return 1;
                        fs.Seek((long)len + 4, SeekOrigin.Current);
                    }
                }
            }
            catch { }
            return 1;
        }

        private static bool UnfilterPngRow(int filter, byte[] cur, byte[] prev, int bpp)
        {
            int n = cur.Length;
            switch (filter)
            {
                case 0: return true;
                case 1: for (int i = bpp; i < n; i++) cur[i] = (byte)(cur[i] + cur[i - bpp]); return true;
                case 2: for (int i = 0; i < n; i++) cur[i] = (byte)(cur[i] + prev[i]); return true;
                case 3:
                    for (int i = 0; i < n; i++) cur[i] = (byte)(cur[i] + (((i >= bpp ? cur[i - bpp] : 0) + prev[i]) >> 1));
                    return true;
                case 4:
                    for (int i = 0; i < n; i++)
                    {
                        int a = i >= bpp ? cur[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                        cur[i] = (byte)(cur[i] + ((pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c)));
                    }
                    return true;
                default: return false;
            }
        }

        /// <summary>把连续的 IDAT 块拼成一个只读流（不读 IDAT 之后的内容）。</summary>
        private sealed class PngIdatStream : Stream
        {
            private readonly FileStream _fs;
            private long _remaining;
            private bool _done;
            public PngIdatStream(FileStream fs, uint firstLen) { _fs = fs; _remaining = firstLen; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                while (_remaining == 0)
                {
                    if (_done) return 0;
                    byte[] hdr = new byte[12];   // 上一块的 CRC + 下一块的长度与类型
                    if (ReadExact(_fs, hdr, 0, 12) != 12) { _done = true; return 0; }
                    uint len = ((uint)hdr[4] << 24) | ((uint)hdr[5] << 16) | ((uint)hdr[6] << 8) | hdr[7];
                    if (hdr[8] != 'I' || hdr[9] != 'D' || hdr[10] != 'A' || hdr[11] != 'T') { _done = true; return 0; }
                    _remaining = len;
                }
                int n = _fs.Read(buffer, offset, (int)Math.Min(count, _remaining));
                if (n <= 0) { _done = true; _remaining = 0; return 0; }
                _remaining -= n;
                return n;
            }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }

        private sealed class StealthBitReader
        {
            private readonly byte[] _buf; private readonly int _w, _h, _stride; private readonly bool _isAlpha; private int _x, _y, _ch;
            public StealthBitReader(byte[] buf, int w, int h, int stride, bool isAlpha) { _buf = buf; _w = w; _h = h; _stride = stride; _isAlpha = isAlpha; }
            public bool TryReadBytes(int count, out byte[] result)
            {
                result = new byte[count];
                for (int i = 0; i < count; i++)
                {
                    int b = 0;
                    for (int bit = 0; bit < 8; bit++)
                    {
                        if (_x >= _w) return false;
                        int px = _y * _stride + _x * 4, val;
                        if (_isAlpha) { val = _buf[px + 3] & 1; _y++; if (_y >= _h) { _y = 0; _x++; } }
                        else { int off = (_ch == 0) ? 2 : ((_ch == 1) ? 1 : 0); val = _buf[px + off] & 1; _ch++; if (_ch >= 3) { _ch = 0; _y++; if (_y >= _h) { _y = 0; _x++; } } }
                        b = (b << 1) | val;
                    }
                    result[i] = (byte)b;
                }
                return true;
            }
        }

        private static string ExtractStealthPayload(byte[] buf, int w, int h, int stride, bool isAlpha)
        {
            var reader = new StealthBitReader(buf, w, h, stride, isAlpha);
            byte[] sigBytes; if (!reader.TryReadBytes(15, out sigBytes)) return null;
            string sig = Encoding.ASCII.GetString(sigBytes);
            bool compressed;
            if (isAlpha) { if (sig == "stealth_pngcomp") compressed = true; else if (sig == "stealth_pnginfo") compressed = false; else return null; }
            else { if (sig == "stealth_rgbcomp") compressed = true; else if (sig == "stealth_rgbinfo") compressed = false; else return null; }

            byte[] lenBytes; if (!reader.TryReadBytes(4, out lenBytes)) return null;
            uint bitLen = ((uint)lenBytes[0] << 24) | ((uint)lenBytes[1] << 16) | ((uint)lenBytes[2] << 8) | lenBytes[3];
            int byteLen = (int)(bitLen / 8), maxBytes = (w * h * (isAlpha ? 1 : 3)) / 8;
            if (byteLen <= 0 || byteLen > maxBytes || byteLen > 4 * 1024 * 1024) return null;
            byte[] raw; if (!reader.TryReadBytes(byteLen, out raw)) return null;
            try
            {
                if (compressed) { try { raw = GZipDecompress(raw); } catch { raw = ZlibDecompress(raw, 0, raw.Length); } }
                return Encoding.UTF8.GetString(raw).Trim();
            }
            catch { return null; }
        }
    }
}
