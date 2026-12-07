using System;
using System.IO;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace TiefseeFilterApp;

internal static partial class Program
{
    private const long MaxImagePixels = 150_000_000;
    private static readonly SKSamplingOptions ImageSampling = new(SKCubicResampler.Mitchell);

    private static SKCodec OpenImage(byte[] encoded)
    {
        using var data = SKData.CreateCopy(encoded);
        return SKCodec.Create(data) ?? throw new InvalidDataException("无法识别图片格式");
    }

    private static SKBitmap DecodeImage(SKCodec codec, long maxPixels, bool straightAlpha, float scale = 1)
    {
        if (codec.Info.Width <= 0 || codec.Info.Height <= 0 || (long)codec.Info.Width * codec.Info.Height > maxPixels)
            throw new InvalidDataException("图片像素过多");
        var size = scale < 1 ? codec.GetScaledDimensions(scale) : codec.Info.Size;
        var alpha = codec.Info.IsOpaque ? SKAlphaType.Opaque : straightAlpha ? SKAlphaType.Unpremul : SKAlphaType.Premul;
        var info = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, alpha);
        var bitmap = new SKBitmap(info);
        if (bitmap.GetPixels() != IntPtr.Zero &&
            codec.GetPixels(info, bitmap.GetPixels(), bitmap.RowBytes, SKCodecOptions.Default) == SKCodecResult.Success)
            return bitmap;
        bitmap.Dispose();
        throw new InvalidDataException("无法解码图片");
    }

    private static long ReadPixelCount(byte[] bytes)
    {
        using var codec = OpenImage(bytes);
        return (long)codec.Info.Width * codec.Info.Height;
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
        using var codec = OpenImage(bytes);
        var origin = codec.EncodedOrigin;
        int width = codec.Info.Width, height = codec.Info.Height;
        int cropWidth = (int)Math.Min(width, (long)height * ThumbMaxAspect);
        int cropHeight = (int)Math.Min(height, (long)width * ThumbMaxAspect);
        if (width == cropWidth && height == cropHeight && origin == SKEncodedOrigin.TopLeft && codec.Info.IsOpaque &&
            Math.Min(width, height) <= ThumbShortSide * 1.25 && bytes.Length <= 300 * 1024) return null;

        float scale = Math.Min(1f, (float)ThumbShortSide / Math.Min(cropWidth, cropHeight));
        using var source = DecodeImage(codec, MaxImagePixels, straightAlpha: false, Math.Min(1f, scale * 2));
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

    private static byte[] DecodeGray32(byte[] bytes)
    {
        try
        {
            using var codec = OpenImage(bytes);
            float scale = Math.Min(1f, 128f / Math.Min(codec.Info.Width, codec.Info.Height));
            using var source = DecodeImage(codec, MaxImagePixels, straightAlpha: false, scale);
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
        catch (InvalidDataException) { return null; }
    }

    private static bool LoadStealthBgra(string filePath, bool fastAlphaOnly, out byte[] buf, out int w, out int h, out int stride, out bool hasAlpha)
    {
        buf = null;
        stride = 0;
        if (!TryReadStealthPixels(filePath, out buf, out w, out h, out hasAlpha)) return false;
        if ((long)w * h > 4096L * 4096L || (long)w * h < 64) return false;
        if (fastAlphaOnly && !hasAlpha) return false;
        stride = w * 4;
        return true;
    }

    private static bool TryReadStealthPixels(string path, out byte[] pixels, out int width, out int height, out bool alpha)
    {
        width = height = 0;
        alpha = false;
        pixels = null;
        using var codec = SKCodec.Create(path);
        if (codec == null || (long)codec.Info.Width * codec.Info.Height < 64) return false;
        using var bitmap = DecodeImage(codec, TomatoMaxPixels, straightAlpha: true);
        width = bitmap.Width;
        height = bitmap.Height;
        alpha = !bitmap.Info.IsOpaque;
        pixels = new byte[width * height * 4];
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
            using var codec = OpenImage(bytes);
            using var bitmap = DecodeImage(codec, TomatoMaxPixels, straightAlpha: true);
            alpha = !bitmap.Info.IsOpaque;
            var origin = applyExif ? codec.EncodedOrigin : SKEncodedOrigin.TopLeft;
            return ReadOrientedPixels(bitmap, origin, out width, out height);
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
        using var codec = OpenImage(bytes);
        using var bitmap = DecodeImage(codec, MaxImagePixels, straightAlpha: true);
        if (codec.EncodedOrigin == SKEncodedOrigin.TopLeft)
        {
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return encoded?.ToArray() ?? throw new InvalidDataException("无法编码 PNG");
        }
        int[] pixels = ReadOrientedPixels(bitmap, codec.EncodedOrigin, out int width, out int height);
        return EncodeArgbPng(pixels, width, height, !bitmap.Info.IsOpaque);
    }

    private static bool TryReadImageDims(string path, out int width, out int height)
    {
        width = height = 0;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
            using var stream = new SKManagedStream(fs, false);
            using var codec = SKCodec.Create(stream);
            if (codec == null) return false;
            var size = OrientedSize(codec.Info.Width, codec.Info.Height, codec.EncodedOrigin);
            width = size.Width;
            height = size.Height;
            return width > 0 && height > 0;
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
}
