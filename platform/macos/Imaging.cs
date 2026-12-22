using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private const long MaxImagePixels = 150_000_000;
    private const long MaxSameThumbPixels = 60_000_000;
    private static readonly SKSamplingOptions ImageSampling = new(SKCubicResampler.Mitchell);

    // Native macOS ImageIO / CoreGraphics / CoreFoundation fallback for formats SkiaSharp lacks (AVIF).
    // Zero new NuGet dependencies; 100% GPL-3.0 compatible macOS system frameworks.
    private static class MacImageIO
    {
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
        private const string ImageIO = "/System/Library/Frameworks/ImageIO.framework/ImageIO";

        private const uint kCFStringEncodingUTF8 = 0x08000100u;
        private const nint kCFNumberSInt32Type = 3;
        private const uint kCGBitmapByteOrder32Little = 2u << 12;
        private const uint kCGImageAlphaPremultipliedFirst = 2u;

        [StructLayout(LayoutKind.Sequential)]
        private struct CGRect
        {
            public double X, Y, Width, Height;
        }

        [DllImport(CoreFoundation)] private static extern IntPtr CFDataCreate(IntPtr allocator, IntPtr bytes, nint length);
        [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr alloc, string cStr, uint encoding);
        [DllImport(CoreFoundation)] private static extern IntPtr CFDictionaryGetValue(IntPtr theDict, IntPtr key);
        [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CFNumberGetValue(IntPtr number, nint theType, out int valuePtr);
        [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr cf);

        [DllImport(ImageIO)] private static extern IntPtr CGImageSourceCreateWithData(IntPtr data, IntPtr options);
        [DllImport(ImageIO)] private static extern nuint CGImageSourceGetCount(IntPtr isrc);
        [DllImport(ImageIO)] private static extern IntPtr CGImageSourceCopyPropertiesAtIndex(IntPtr isrc, nuint index, IntPtr options);
        [DllImport(ImageIO)] private static extern IntPtr CGImageSourceCreateImageAtIndex(IntPtr isrc, nuint index, IntPtr options);

        [DllImport(CoreGraphics)] private static extern nuint CGImageGetWidth(IntPtr image);
        [DllImport(CoreGraphics)] private static extern nuint CGImageGetHeight(IntPtr image);
        [DllImport(CoreGraphics)] private static extern uint CGImageGetAlphaInfo(IntPtr image);
        [DllImport(CoreGraphics)] private static extern IntPtr CGColorSpaceCreateDeviceRGB();
        [DllImport(CoreGraphics)] private static extern IntPtr CGImageCreateCopyWithColorSpace(IntPtr image, IntPtr space);
        [DllImport(CoreGraphics)] private static extern IntPtr CGBitmapContextCreate(IntPtr data, nuint width, nuint height, nuint bitsPerComponent, nuint bytesPerRow, IntPtr space, uint bitmapInfo);
        [DllImport(CoreGraphics)] private static extern void CGContextDrawImage(IntPtr context, CGRect rect, IntPtr image);
        [DllImport(CoreGraphics)] private static extern void CGContextRelease(IntPtr context);
        [DllImport(CoreGraphics)] private static extern void CGColorSpaceRelease(IntPtr space);
        [DllImport(CoreGraphics)] private static extern void CGImageRelease(IntPtr image);

        private static readonly IntPtr KeyPixelWidth = CFStringCreateWithCString(IntPtr.Zero, "PixelWidth", kCFStringEncodingUTF8);
        private static readonly IntPtr KeyPixelHeight = CFStringCreateWithCString(IntPtr.Zero, "PixelHeight", kCFStringEncodingUTF8);
        private static readonly IntPtr KeyOrientation = CFStringCreateWithCString(IntPtr.Zero, "Orientation", kCFStringEncodingUTF8);

        private static bool TryGetDictInt(IntPtr dict, IntPtr key, out int value)
        {
            value = 0;
            if (dict == IntPtr.Zero || key == IntPtr.Zero) return false;
            IntPtr num = CFDictionaryGetValue(dict, key);
            return num != IntPtr.Zero && CFNumberGetValue(num, kCFNumberSInt32Type, out value);
        }

        private static SKEncodedOrigin ToSkOrigin(int exifOrientation)
        {
            return exifOrientation is >= 1 and <= 8 ? (SKEncodedOrigin)exifOrientation : SKEncodedOrigin.TopLeft;
        }

        private static IntPtr CreateSource(byte[] encoded)
        {
            if (encoded == null || encoded.Length == 0) return IntPtr.Zero;
            var handle = GCHandle.Alloc(encoded, GCHandleType.Pinned);
            IntPtr cfData = IntPtr.Zero;
            try
            {
                cfData = CFDataCreate(IntPtr.Zero, handle.AddrOfPinnedObject(), encoded.Length);
                if (cfData == IntPtr.Zero) return IntPtr.Zero;
                return CGImageSourceCreateWithData(cfData, IntPtr.Zero);
            }
            finally
            {
                if (cfData != IntPtr.Zero) CFRelease(cfData);
                handle.Free();
            }
        }

        public static bool TryReadInfo(byte[] encoded, out int width, out int height, out SKEncodedOrigin origin, out int frames)
        {
            width = height = 0;
            origin = SKEncodedOrigin.TopLeft;
            frames = 1;
            IntPtr src = CreateSource(encoded);
            if (src == IntPtr.Zero) return false;
            IntPtr props = IntPtr.Zero;
            try
            {
                nuint count = CGImageSourceGetCount(src);
                if (count == 0) return false;
                frames = count > int.MaxValue ? int.MaxValue : (int)count;
                props = CGImageSourceCopyPropertiesAtIndex(src, 0, IntPtr.Zero);
                if (props == IntPtr.Zero) return false;
                if (!TryGetDictInt(props, KeyPixelWidth, out width) || !TryGetDictInt(props, KeyPixelHeight, out height))
                    return false;
                if (TryGetDictInt(props, KeyOrientation, out int ori))
                    origin = ToSkOrigin(ori);
                return width > 0 && height > 0;
            }
            catch { return false; }
            finally
            {
                if (props != IntPtr.Zero) CFRelease(props);
                CFRelease(src);
            }
        }

        public static bool TryDecodeBitmap(
            byte[] encoded, long maxPixels, bool straightAlpha, bool ignoreColorProfile,
            out SKBitmap bitmap, out SKEncodedOrigin origin, out int frames, out bool isOpaque)
        {
            bitmap = null;
            origin = SKEncodedOrigin.TopLeft;
            frames = 1;
            isOpaque = true;

            IntPtr src = CreateSource(encoded);
            if (src == IntPtr.Zero) return false;
            IntPtr props = IntPtr.Zero;
            IntPtr cgImg = IntPtr.Zero;
            IntPtr cgImgToDraw = IntPtr.Zero;
            IntPtr cs = IntPtr.Zero;
            IntPtr ctx = IntPtr.Zero;
            try
            {
                nuint count = CGImageSourceGetCount(src);
                if (count == 0) return false;
                frames = count > int.MaxValue ? int.MaxValue : (int)count;

                // Enforce pre-allocation pixel cap BEFORE decoding full image pixels!
                props = CGImageSourceCopyPropertiesAtIndex(src, 0, IntPtr.Zero);
                if (props != IntPtr.Zero)
                {
                    if (TryGetDictInt(props, KeyPixelWidth, out int pw) && TryGetDictInt(props, KeyPixelHeight, out int ph))
                    {
                        if (pw <= 0 || ph <= 0 || (long)pw * ph > maxPixels) return false;
                    }
                    if (TryGetDictInt(props, KeyOrientation, out int ori))
                        origin = ToSkOrigin(ori);
                }

                cgImg = CGImageSourceCreateImageAtIndex(src, 0, IntPtr.Zero);
                if (cgImg == IntPtr.Zero) return false;
                int w = (int)CGImageGetWidth(cgImg);
                int h = (int)CGImageGetHeight(cgImg);
                if (w <= 0 || h <= 0 || (long)w * h > maxPixels) return false;

                uint alphaInfo = CGImageGetAlphaInfo(cgImg);
                isOpaque = alphaInfo == 0 || alphaInfo == 5 || alphaInfo == 6;

                cs = CGColorSpaceCreateDeviceRGB();
                if (cs == IntPtr.Zero) return false;
                cgImgToDraw = cgImg;
                IntPtr noIccCopy = IntPtr.Zero;
                if (ignoreColorProfile)
                {
                    noIccCopy = CGImageCreateCopyWithColorSpace(cgImg, cs);
                    if (noIccCopy != IntPtr.Zero) cgImgToDraw = noIccCopy;
                }
                try
                {
                    var alphaType = isOpaque ? SKAlphaType.Opaque : (straightAlpha ? SKAlphaType.Unpremul : SKAlphaType.Premul);
                    var info = new SKImageInfo(w, h, SKColorType.Bgra8888, alphaType, null);
                    var bmp = new SKBitmap(info);
                    IntPtr pixelsPtr = bmp.GetPixels();
                    if (pixelsPtr == IntPtr.Zero) { bmp.Dispose(); return false; }

                    // Zero buffer so transparent regions start clean before drawing premultiplied BGRA8888.
                    bmp.Erase(SKColors.Transparent);

                    ctx = CGBitmapContextCreate(pixelsPtr, (nuint)w, (nuint)h, 8, (nuint)bmp.RowBytes, cs,
                        kCGBitmapByteOrder32Little | kCGImageAlphaPremultipliedFirst);
                    if (ctx == IntPtr.Zero) { bmp.Dispose(); return false; }

                    CGContextDrawImage(ctx, new CGRect { X = 0, Y = 0, Width = w, Height = h }, cgImgToDraw);

                    if (straightAlpha && !isOpaque)
                    {
                        int totalBytes = bmp.RowBytes * h;
                        byte[] tmp = new byte[totalBytes];
                        Marshal.Copy(pixelsPtr, tmp, 0, totalBytes);
                        for (int y = 0; y < h; y++)
                        {
                            int rowOff = y * bmp.RowBytes;
                            for (int x = 0; x < w; x++)
                            {
                                int o = rowOff + x * 4;
                                byte a = tmp[o + 3];
                                if (a > 0 && a < 255)
                                {
                                    tmp[o] = (byte)Math.Min(255, (tmp[o] * 255 + (a >> 1)) / a);
                                    tmp[o + 1] = (byte)Math.Min(255, (tmp[o + 1] * 255 + (a >> 1)) / a);
                                    tmp[o + 2] = (byte)Math.Min(255, (tmp[o + 2] * 255 + (a >> 1)) / a);
                                }
                            }
                        }
                        Marshal.Copy(tmp, 0, pixelsPtr, totalBytes);
                    }

                    bitmap = bmp;
                    return true;
                }
                finally
                {
                    if (noIccCopy != IntPtr.Zero) CGImageRelease(noIccCopy);
                }
            }
            catch { return false; }
            finally
            {
                if (ctx != IntPtr.Zero) CGContextRelease(ctx);
                if (cs != IntPtr.Zero) CGColorSpaceRelease(cs);
                if (cgImg != IntPtr.Zero) CGImageRelease(cgImg);
                if (props != IntPtr.Zero) CFRelease(props);
                CFRelease(src);
            }
        }
    }

    private static SKCodec TryOpenImage(byte[] encoded)
    {
        if (encoded == null || encoded.Length == 0) return null;
        using var data = SKData.CreateCopy(encoded);
        return SKCodec.Create(data);
    }

    private static SKCodec OpenImage(byte[] encoded)
    {
        return TryOpenImage(encoded) ?? throw new InvalidDataException("无法识别图片格式");
    }

    private static SKBitmap DecodeImage(SKCodec codec, long maxPixels, bool straightAlpha, float scale = 1, bool ignoreColorProfile = false)
    {
        if (codec.Info.Width <= 0 || codec.Info.Height <= 0 || (long)codec.Info.Width * codec.Info.Height > maxPixels)
            throw new InvalidDataException("图片像素过多");
        var size = scale < 1 ? codec.GetScaledDimensions(scale) : codec.Info.Size;
        var alpha = codec.Info.IsOpaque ? SKAlphaType.Opaque : straightAlpha ? SKAlphaType.Unpremul : SKAlphaType.Premul;
        var info = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, alpha, ignoreColorProfile ? null : codec.Info.ColorSpace);
        var bitmap = new SKBitmap(info);
        if (bitmap.GetPixels() != IntPtr.Zero &&
            codec.GetPixels(info, bitmap.GetPixels(), bitmap.RowBytes, SKCodecOptions.Default) == SKCodecResult.Success)
            return bitmap;
        bitmap.Dispose();
        throw new InvalidDataException("无法解码图片");
    }

    private static long ReadPixelCount(byte[] bytes)
    {
        using var codec = TryOpenImage(bytes);
        if (codec != null) return (long)codec.Info.Width * codec.Info.Height;
        if (MacImageIO.TryReadInfo(bytes, out int w, out int h, out _, out _)) return (long)w * h;
        throw new InvalidDataException("无法识别图片格式");
    }

    private static SKSizeI OrientedSize(int width, int height, SKEncodedOrigin origin)
        => (int)origin >= 5 ? new SKSizeI(height, width) : new SKSizeI(width, height);

    private static SKMatrix Orientation(int width, int height, SKEncodedOrigin origin)
    {
        return origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, width, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, width, 0, -1, height, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, height, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, height, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, height, -1, 0, width, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, width, 0, 0, 1),
            _ => SKMatrix.Identity
        };
    }

    private static byte[] RenderThumbJpeg(byte[] bytes)
    {
        using var codec = TryOpenImage(bytes);
        SKBitmap source;
        SKEncodedOrigin origin;
        int width, height;
        bool isOpaque;
        if (codec != null)
        {
            origin = codec.EncodedOrigin;
            width = codec.Info.Width; height = codec.Info.Height;
            isOpaque = codec.Info.IsOpaque;
            int cw = (int)Math.Min(width, (long)height * ThumbMaxAspect);
            int ch = (int)Math.Min(height, (long)width * ThumbMaxAspect);
            if (width == cw && height == ch && origin == SKEncodedOrigin.TopLeft && isOpaque &&
                Math.Min(width, height) <= ThumbShortSide * 1.25 && bytes.Length <= 300 * 1024) return null;
            float sc = Math.Min(1f, (float)ThumbShortSide / Math.Min(cw, ch));
            source = DecodeImage(codec, MaxImagePixels, straightAlpha: false, Math.Min(1f, sc * 2));
        }
        else if (MacImageIO.TryDecodeBitmap(bytes, MaxImagePixels, straightAlpha: false, ignoreColorProfile: false, out source, out origin, out _, out isOpaque))
        {
            width = source.Width; height = source.Height;
        }
        else
        {
            throw new InvalidDataException("无法识别图片格式");
        }

        using (source)
        {
            int cropWidth = (int)Math.Min(width, (long)height * ThumbMaxAspect);
            int cropHeight = (int)Math.Min(height, (long)width * ThumbMaxAspect);
            float scale = Math.Min(1f, (float)ThumbShortSide / Math.Min(cropWidth, cropHeight));
            int destWidth = Math.Max(1, (int)Math.Round(cropWidth * scale));
            int destHeight = Math.Max(1, (int)Math.Round(cropHeight * scale));
            var size = OrientedSize(destWidth, destHeight, origin);
            using var target = new SKBitmap(new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            using (var canvas = new SKCanvas(target))
            using (var image = SKImage.FromBitmap(source))
            {
                canvas.Clear(new SKColor(0x13, 0x15, 0x2c));
                canvas.SetMatrix(Orientation(destWidth, destHeight, origin));
                float cropX = (source.Width - (float)cropWidth / width * source.Width) / 2;
                float cropY = (source.Height - (float)cropHeight / height * source.Height) / 2;
                canvas.DrawImage(image, new SKRect(cropX, cropY, source.Width - cropX, source.Height - cropY),
                    new SKRect(0, 0, destWidth, destHeight), ImageSampling, null);
            }
            using var encoded = target.Encode(SKEncodedImageFormat.Jpeg, (int)ThumbJpegQuality);
            return encoded?.ToArray() ?? throw new InvalidDataException("无法编码 JPEG 缩略图");
        }
    }

    private static byte[] DecodeGray32(byte[] bytes)
    {
        try
        {
            SKBitmap source;
            using var codec = TryOpenImage(bytes);
            if (codec != null)
            {
                float scale = Math.Min(1f, 128f / Math.Min(codec.Info.Width, codec.Info.Height));
                source = DecodeImage(codec, MaxImagePixels, straightAlpha: false, scale);
            }
            else if (!MacImageIO.TryDecodeBitmap(bytes, MaxImagePixels, straightAlpha: false, ignoreColorProfile: false, out source, out _, out _, out _))
            {
                return null;
            }
            using (source)
            {
                using var target = new SKBitmap(new SKImageInfo(SimHashSide, SimHashSide, SKColorType.Bgra8888, SKAlphaType.Opaque));
                using (var canvas = new SKCanvas(target))
                using (var image = SKImage.FromBitmap(source))
                {
                    canvas.Clear(SKColors.Black);
                    canvas.DrawImage(image, new SKRect(0, 0, SimHashSide, SimHashSide), ImageSampling, null);
                }
                var pixels = new int[SimHashSide * SimHashSide];
                var gray = new byte[pixels.Length];
                Marshal.Copy(target.GetPixels(), pixels, 0, pixels.Length);
                for (int i = 0; i < pixels.Length; i++)
                {
                    int p = pixels[i];
                    gray[i] = (byte)(((p >> 16 & 255) * 299 + (p >> 8 & 255) * 587 + (p & 255) * 114) / 1000);
                }
                return gray;
            }
        }
        catch (InvalidDataException) { return null; }
        catch { return null; }
    }

    /// <summary>
    /// Contract #3: SameCompare 48x48 comparator decode.
    /// Pre-allocation cap w*h <= 60_000_000 (and min(w,h) >= 8), large-JPEG subsampling (k=1,2,4,8 while min(W,H)/(k*2) >= 48*7),
    /// premultiplied BGRA8888, ignore ICC color profiles, preserve raw pixel orientation, normalize Frames via SKCodec.FrameCount.
    /// </summary>
    private static SameThumb DecodeSameThumb(byte[] bytes, bool countFrames)
    {
        if (bytes == null || bytes.Length < 4) return null;
        try
        {
            using var codec = TryOpenImage(bytes);
            if (codec != null)
            {
                int origW = codec.Info.Width, origH = codec.Info.Height;
                if (origW < 1 || origH < 1 || (long)origW * origH > MaxSameThumbPixels) return null;
                var t = new SameThumb
                {
                    W = origW,
                    H = origH,
                    Frames = countFrames ? (codec.FrameCount <= 1 ? 1 : codec.FrameCount) : 1
                };
                if (Math.Min(origW, origH) < 8) return t;

                int k = 1;
                if (bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xD8)
                    while (k < 8 && Math.Min(origW, origH) / (k * 2) >= SameSide * 7) k *= 2;
                var size = k > 1 ? codec.GetScaledDimensions(1f / k) : codec.Info.Size;
                int w = size.Width, h = size.Height;
                if (w < 1 || h < 1 || (long)w * h > MaxSameThumbPixels) return null;

                var alphaType = codec.Info.IsOpaque ? SKAlphaType.Opaque : SKAlphaType.Premul;
                var info = new SKImageInfo(w, h, SKColorType.Bgra8888, alphaType, null); // null ColorSpace = ignore ICC
                using var bitmap = new SKBitmap(info);
                if (bitmap.GetPixels() == IntPtr.Zero ||
                    codec.GetPixels(info, bitmap.GetPixels(), bitmap.RowBytes, SKCodecOptions.Default) != SKCodecResult.Success)
                    return null;

                int stride = w * 4;
                int needed = stride * h;
                if (_sameBuf == null || _sameBuf.Length < needed)
                    _sameBuf = new byte[Math.Max(needed, 4 << 20)];
                CopyBitmapRowsTight(bitmap, _sameBuf, w, h);
                t.Px = AreaAverage(_sameBuf, w, h, SameSide);
                t.Al = AlphaAverage(_sameBuf, w, h);
                return t;
            }

            // Fallback to native macOS ImageIO (e.g. AVIF)
            if (!MacImageIO.TryReadInfo(bytes, out int iw, out int ih, out _, out int iFrames)) return null;
            if (iw < 1 || ih < 1 || (long)iw * ih > MaxSameThumbPixels) return null;
            var it = new SameThumb
            {
                W = iw,
                H = ih,
                Frames = countFrames ? (iFrames <= 1 ? 1 : iFrames) : 1
            };
            if (Math.Min(iw, ih) < 8) return it;
            if (!MacImageIO.TryDecodeBitmap(bytes, MaxSameThumbPixels, straightAlpha: false, ignoreColorProfile: true, out var ibmp, out _, out _, out _))
                return null;
            using (ibmp)
            {
                int w = ibmp.Width, h = ibmp.Height;
                int needed = w * h * 4;
                if (_sameBuf == null || _sameBuf.Length < needed)
                    _sameBuf = new byte[Math.Max(needed, 4 << 20)];
                CopyBitmapRowsTight(ibmp, _sameBuf, w, h);
                it.Px = AreaAverage(_sameBuf, w, h, SameSide);
                it.Al = AlphaAverage(_sameBuf, w, h);
            }
            return it;
        }
        catch { return null; }
    }

    private static void CopyBitmapRowsTight(SKBitmap bitmap, byte[] dst, int w, int h)
    {
        int tightStride = w * 4;
        int rowBytes = bitmap.RowBytes;
        IntPtr src = bitmap.GetPixels();
        if (rowBytes == tightStride)
        {
            Marshal.Copy(src, dst, 0, tightStride * h);
            return;
        }
        for (int y = 0; y < h; y++)
            Marshal.Copy(IntPtr.Add(src, y * rowBytes), dst, y * tightStride, tightStride);
    }

    /// <summary>
    /// Contract #2: Full-image Stealth fallback (interlaced/palette/16-bit PNG & lossless WebP VP8L).
    /// Pre-allocation cap w*h <= 4096*4096 (and >= 160 px), decoded into straight UNPREMULTIPLIED BGRA8888
    /// ignoring ICC profiles so exact pixel LSBs survive untouched.
    /// </summary>
    private static bool LoadStealthBgra(string filePath, bool fastAlphaOnly, out byte[] buf, out int w, out int h, out int stride, out bool hasAlpha)
    {
        buf = null;
        w = h = stride = 0;
        hasAlpha = false;
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
            return LoadStealthBgraFromStream(fs, fastAlphaOnly, out buf, out w, out h, out stride, out hasAlpha);
        }
        catch { return false; }
    }

    private static bool LoadStealthBgraFromStream(Stream fs, bool fastAlphaOnly, out byte[] buf, out int w, out int h, out int stride, out bool hasAlpha)
    {
        buf = null;
        w = h = stride = 0;
        hasAlpha = false;
        if (fs == null || !fs.CanSeek) return false;
        try
        {
            fs.Seek(0, SeekOrigin.Begin);
            using var managed = new SKManagedStream(fs, false);
            using var codec = SKCodec.Create(managed);
            if (codec == null) return false;
            return TryDecodeStealthFromCodec(codec, fastAlphaOnly, out buf, out w, out h, out stride, out hasAlpha);
        }
        catch { return false; }
    }

    private static bool TryDecodeStealthFromCodec(SKCodec codec, bool fastAlphaOnly, out byte[] pixels, out int width, out int height, out int stride, out bool alpha)
    {
        width = height = stride = 0;
        alpha = false;
        pixels = null;
        if (codec == null) return false;
        int cw = codec.Info.Width, ch = codec.Info.Height;
        long total = (long)cw * ch;
        // Pre-allocation cap strictly enforced BEFORE allocating SKBitmap (4096*4096 max, >= 160 px).
        if (cw <= 0 || ch <= 0 || total > 4096L * 4096L || total < 160) return false;
        bool hasAlpha = !codec.Info.IsOpaque;
        if (fastAlphaOnly && !hasAlpha) return false;
        var info = new SKImageInfo(cw, ch, SKColorType.Bgra8888, hasAlpha ? SKAlphaType.Unpremul : SKAlphaType.Opaque, null);
        using var bitmap = new SKBitmap(info);
        if (bitmap.GetPixels() == IntPtr.Zero ||
            codec.GetPixels(info, bitmap.GetPixels(), bitmap.RowBytes, SKCodecOptions.Default) != SKCodecResult.Success)
            return false;
        width = cw;
        height = ch;
        alpha = hasAlpha;
        stride = bitmap.RowBytes;
        pixels = new byte[stride * height];
        Marshal.Copy(bitmap.GetPixels(), pixels, 0, pixels.Length);
        return true;
    }

    private static int[] LoadArgbPixels(byte[] bytes, bool applyExif, out int width, out int height, out bool alpha, out string why)
    {
        width = height = 0;
        alpha = false;
        why = "";
        try
        {
            using var codec = TryOpenImage(bytes);
            if (codec != null)
            {
                using var bitmap = DecodeImage(codec, TomatoMaxPixels, straightAlpha: true);
                alpha = !bitmap.Info.IsOpaque;
                var origin = applyExif ? codec.EncodedOrigin : SKEncodedOrigin.TopLeft;
                return ReadOrientedPixels(bitmap, origin, out width, out height);
            }
            if (MacImageIO.TryDecodeBitmap(bytes, TomatoMaxPixels, straightAlpha: true, ignoreColorProfile: false, out var ibmp, out var iOrigin, out _, out bool isOpaque))
            {
                using (ibmp)
                {
                    alpha = !isOpaque;
                    var origin = applyExif ? iOrigin : SKEncodedOrigin.TopLeft;
                    return ReadOrientedPixels(ibmp, origin, out width, out height);
                }
            }
            why = "无法识别图片格式";
            return null;
        }
        catch (InvalidDataException ex) { why = ex.Message; return null; }
    }

    private static int[] ReadOrientedPixels(SKBitmap bitmap, SKEncodedOrigin origin, out int width, out int height)
    {
        var size = OrientedSize(bitmap.Width, bitmap.Height, origin);
        width = size.Width;
        height = size.Height;
        var pixels = new int[width * height];
        Marshal.Copy(bitmap.GetPixels(), pixels, 0, pixels.Length);
        if (origin == SKEncodedOrigin.TopLeft) return pixels;

        var oriented = new int[pixels.Length];
        var matrix = Orientation(bitmap.Width, bitmap.Height, origin);
        for (int y = 0; y < bitmap.Height; y++)
            for (int x = 0; x < bitmap.Width; x++)
            {
                var point = matrix.MapPoint(x + 0.5f, y + 0.5f);
                oriented[(int)point.Y * width + (int)point.X] = pixels[y * bitmap.Width + x];
            }
        return oriented;
    }

    private static void SaveArgbPng(int[] pixels, int width, int height, bool alpha, Stream output)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888,
            alpha ? SKAlphaType.Unpremul : SKAlphaType.Opaque));
        Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        if (encoded == null) throw new InvalidDataException("无法编码 PNG");
        encoded.SaveTo(output);
    }

    private static byte[] ConvertImageToPng(byte[] bytes)
    {
        using var codec = TryOpenImage(bytes);
        if (codec != null)
        {
            using var bitmap = DecodeImage(codec, MaxImagePixels, straightAlpha: true);
            if (codec.EncodedOrigin == SKEncodedOrigin.TopLeft)
            {
                using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                return encoded?.ToArray() ?? throw new InvalidDataException("无法编码 PNG");
            }
            int[] pixels = ReadOrientedPixels(bitmap, codec.EncodedOrigin, out int width, out int height);
            return EncodeArgbPng(pixels, width, height, !bitmap.Info.IsOpaque);
        }
        if (MacImageIO.TryDecodeBitmap(bytes, MaxImagePixels, straightAlpha: true, ignoreColorProfile: false, out var ibmp, out var iOrigin, out _, out bool isOpaque))
        {
            using (ibmp)
            {
                if (iOrigin == SKEncodedOrigin.TopLeft)
                {
                    using var encoded = ibmp.Encode(SKEncodedImageFormat.Png, 100);
                    return encoded?.ToArray() ?? throw new InvalidDataException("无法编码 PNG");
                }
                int[] pixels = ReadOrientedPixels(ibmp, iOrigin, out int width, out int height);
                return EncodeArgbPng(pixels, width, height, !isOpaque);
            }
        }
        throw new InvalidDataException("无法识别图片格式");
    }

    private static bool TryReadImageDims(string path, out int width, out int height)
    {
        width = height = 0;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
            using (var stream = new SKManagedStream(fs, false))
            using (var codec = SKCodec.Create(stream))
            {
                if (codec != null)
                {
                    var size = OrientedSize(codec.Info.Width, codec.Info.Height, codec.EncodedOrigin);
                    width = size.Width;
                    height = size.Height;
                    if (width > 0 && height > 0) return true;
                }
            }
            // Fallback for AVIF / formats unsupported by SkiaSharp on osx-arm64
            fs.Seek(0, SeekOrigin.Begin);
            byte[] hd = new byte[12];
            if (ReadExact(fs, hd, 0, 12) == 12 && IsAvifHead(hd, 12))
            {
                if (fs.Length <= 32 * 1024 * 1024)
                {
                    fs.Seek(0, SeekOrigin.Begin);
                    byte[] raw = new byte[fs.Length];
                    if (ReadExact(fs, raw, 0, raw.Length) == raw.Length &&
                        MacImageIO.TryReadInfo(raw, out int iw, out int ih, out var ori, out _))
                    {
                        var size = OrientedSize(iw, ih, ori);
                        width = size.Width;
                        height = size.Height;
                        if (width > 0 && height > 0) return true;
                    }
                }
                fs.Seek(0, SeekOrigin.Begin);
                ReadAvifMetadataChunks(fs, out width, out height);
                return width > 0 && height > 0;
            }
            return false;
        }
        catch { return false; }
    }

    private static bool TryReadTomatoCandidateDims(string path, out int width, out int height, out long size, out bool isAnimatedOrGif)
    {
        width = height = 0;
        size = 0;
        isAnimatedOrGif = false;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
        size = fs.Length;
        if (size <= 0) return false;
        using var stream = new SKManagedStream(fs, false);
        using var codec = SKCodec.Create(stream);
        if (codec == null) return false;
        isAnimatedOrGif = codec.EncodedFormat == SKEncodedImageFormat.Gif || codec.FrameCount > 1;
        width = codec.Info.Width;
        height = codec.Info.Height;
        return width > 0 && height > 0;
    }

    /// <summary>Isolated CLI self-test helper (--selftest-imaging=spec.json) to directly verify the three SkiaSharp pixel contracts & pre-allocation caps.</summary>
    private static int RunImagingSelfTestMac(string specPath)
    {
        var spec = NewJson().DeserializeObject(File.ReadAllText(specPath, System.Text.Encoding.UTF8)) as IDictionary<string, object>;
        if (spec == null) return 2;
        string S(string k) => spec.TryGetValue(k, out var v) && v != null ? v.ToString() : "";

        bool giantPngOk = LoadStealthBgra(S("giant_png"), false, out _, out _, out _, out _, out _);
        bool giantVp8lOk = LoadStealthBgra(S("giant_vp8l"), false, out _, out _, out _, out _, out _);
        var giantSame = DecodeSameThumb(File.ReadAllBytes(S("giant_same")), true);
        var tinySame = DecodeSameThumb(File.ReadAllBytes(S("tiny_png")), true);
        var bigSame = DecodeSameThumb(File.ReadAllBytes(S("big_jpg")), true);
        var smallSame = DecodeSameThumb(File.ReadAllBytes(S("small_twin")), true);
        bool bigMatchesSmall = IsSameThumb(bigSame, smallSame);

        // Contract #2 vs #3 on transparent PNG (top-left pixel is RGBA(255,255,255,0))
        bool alphaUnpremulPreserved = false;
        if (LoadStealthBgra(S("alpha_png"), false, out var abuf, out int aw, out int ah, out int astride, out bool aHasAlpha) && aHasAlpha)
            alphaUnpremulPreserved = abuf[0] == 255 && abuf[1] == 255 && abuf[2] == 255 && abuf[3] == 0;
        var alphaSame = DecodeSameThumb(File.ReadAllBytes(S("alpha_png")), true);
        bool alphaSamePremulZero = alphaSame != null && alphaSame.Px != null && alphaSame.Px[0] == 0 && alphaSame.Px[1] == 0 && alphaSame.Px[2] == 0;
        bool alphaSameHasAl = alphaSame != null && alphaSame.Al != null && alphaSame.Al[0] == 0;

        var oriSame = DecodeSameThumb(File.ReadAllBytes(S("ori_jpg")), true);
        var animSame = DecodeSameThumb(File.ReadAllBytes(S("anim_gif")), true);
        var avifSame = DecodeSameThumb(File.ReadAllBytes(S("avif")), true);
        var avifTwinSame = DecodeSameThumb(File.ReadAllBytes(S("avif_twin")), true);
        bool avifMatchesTwin = IsSameThumb(avifSame, avifTwinSame);

        bool wideDirectOk = ReadStealthDirect(S("wide_stealth"), false, out string widePayload);

        var rep = new Dictionary<string, object>
        {
            { "giant_png_stealth_ok", giantPngOk },
            { "giant_vp8l_stealth_ok", giantVp8lOk },
            { "giant_same_is_null", giantSame == null },
            { "tiny_same_w", tinySame?.W ?? -1 },
            { "tiny_same_h", tinySame?.H ?? -1 },
            { "tiny_same_px_null", tinySame != null && tinySame.Px == null },
            { "big_jpg_subsampled_same", bigMatchesSmall },
            { "alpha_unpremul_preserved_rgb", alphaUnpremulPreserved },
            { "alpha_same_premul_zero", alphaSamePremulZero },
            { "alpha_same_has_al", alphaSameHasAl },
            { "ori_same_w", oriSame?.W ?? -1 },
            { "ori_same_h", oriSame?.H ?? -1 },
            { "anim_same_frames", animSame?.Frames ?? -1 },
            { "static_same_frames", smallSame?.Frames ?? -1 },
            { "avif_same_matches_twin", avifMatchesTwin },
            { "wide_streaming_direct_ok", wideDirectOk },
            { "wide_streaming_payload", widePayload ?? "" },
        };
        Console.WriteLine(NewJson().Serialize(rep));
        return 0;
    }
}
