using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Imazen.WebP;

namespace MineDock.App;

internal static class ImageCodec
{
    private const int BackgroundMaximumDimension = 2560;
    private const int IconMaximumDimension = 2048;
    private const int IconDecodeWidth = 96;

    internal static byte[] NormalizeBackground(byte[] bytes)
    {
        var source = Decode(bytes, 16384, 40_000_000, "图片无法识别，请选择 PNG、JPEG、WebP 或 BMP 图片。", true, false);
        return EncodePng(Resize(source, BackgroundMaximumDimension));
    }

    internal static BitmapSource DecodeBackground(byte[] bytes)
    {
        var info = Inspect(bytes);
        if (info.Kind != ImageKind.Png || info.Width is < 1 or > BackgroundMaximumDimension ||
            info.Height is < 1 or > BackgroundMaximumDimension)
            throw new InvalidDataException("背景缓存已损坏，请重新选择图片。");
        return DecodeBitmap(bytes, info);
    }

    internal static BitmapSource DecodeIcon(byte[] bytes)
    {
        var source = Decode(bytes, IconMaximumDimension, 4_000_000, "图标无法读取。", true, true);
        var resized = Resize(source, IconDecodeWidth);
        return DecodeBitmap(EncodePng(resized), new(ImageKind.Png, resized.PixelWidth, resized.PixelHeight));
    }

    private static BitmapSource Decode(byte[] bytes, int maximumDimension, long maximumPixels, string message,
        bool allowWebp, bool allowOther)
    {
        if (bytes.Length == 0) throw new InvalidDataException(message);
        var info = Inspect(bytes);
        if ((!allowWebp && info.Kind == ImageKind.Webp) || (!allowOther && info.Kind == ImageKind.Other))
            throw new InvalidDataException(message);
        if (info.Width < 1 || info.Height < 1 || info.Width > maximumDimension || info.Height > maximumDimension ||
            (long)info.Width * info.Height > maximumPixels)
            throw new InvalidDataException("图片尺寸过大，请选择较小的图片。");
        try { return DecodeBitmap(bytes, info); }
        catch (Exception ex) when (ex is not OutOfMemoryException and not InvalidDataException)
        { throw new InvalidDataException(message, ex); }
    }

    private static ImageInfo Inspect(byte[] bytes)
    {
        try
        {
            if (WebPDecoder.IsWebP(bytes))
            {
                if (!WebPInfo.TryGetSize(bytes, out var width, out var height))
                    throw new InvalidDataException("图片无法识别。");
                return new(ImageKind.Webp, width, height);
            }
            using var stream = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.Default);
            if (decoder.Frames.Count == 0) throw new InvalidDataException("图片无法识别。");
            var frame = decoder.Frames[0];
            var kind = decoder switch
            {
                PngBitmapDecoder => ImageKind.Png,
                JpegBitmapDecoder => ImageKind.Jpeg,
                BmpBitmapDecoder => ImageKind.Bmp,
                _ => ImageKind.Other
            };
            return new(kind, frame.PixelWidth, frame.PixelHeight);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not InvalidDataException)
        { throw new InvalidDataException("图片无法识别。", ex); }
    }

    private static BitmapSource DecodeBitmap(byte[] bytes, ImageInfo info)
    {
        if (info.Kind == ImageKind.Webp)
        {
            var pixels = WebPDecoder.Decode(bytes, out var width, out var height, WebPPixelFormat.Bgra);
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            bitmap.Freeze();
            return bitmap;
        }
        using var stream = new MemoryStream(bytes, writable: false);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static BitmapSource Resize(BitmapSource source, int maximumDimension)
    {
        var scale = Math.Min(1, (double)maximumDimension / Math.Max(source.PixelWidth, source.PixelHeight));
        if (scale >= 1) return source;
        var resized = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        resized.Freeze();
        return resized;
    }

    private static byte[] EncodePng(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private enum ImageKind { Other, Png, Jpeg, Webp, Bmp }
    private readonly record struct ImageInfo(ImageKind Kind, int Width, int Height);
}
