using System.IO;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;
using MineDock.Core;

namespace MineDock.App;

internal static class BackgroundImages
{
    internal sealed record Imported(string File, string Name, BitmapSource Image);
    private static string CacheDirectory => Path.Combine(Settings.DataDirectory, "appearance");
    private const long MaximumBytes = 64L * 1024 * 1024;

    public static Imported Import(string source)
    {
        using var input = File.OpenRead(source);
        if (input.Length is < 1 or > MaximumBytes)
            throw new InvalidDataException("请选择不超过 64 MB 的图片。");
        using var sourceData = new MemoryStream();
        input.CopyTo(sourceData);
        var bytes = ImageCodec.NormalizeBackground(sourceData.ToArray());
        var result = ImageCodec.DecodeBackground(bytes);
        Directory.CreateDirectory(CacheDirectory);
        var name = "background-" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() + ".png";
        var path = CachePath(name);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return new(name, Path.GetFileName(source), result);
    }

    public static BitmapSource? Load(string file)
    {
        if (string.IsNullOrWhiteSpace(file)) return null;
        var path = CachePath(file);
        using var input = File.OpenRead(path);
        if (input.Length is < 1 or > MaximumBytes) throw new InvalidDataException("背景缓存无法读取，请重新选择图片。");
        using var data = new MemoryStream();
        input.CopyTo(data);
        return ImageCodec.DecodeBackground(data.ToArray());
    }

    private static string CachePath(string file)
    {
        if (file.Length != 79 || !file.StartsWith("background-", StringComparison.Ordinal) ||
            !file.EndsWith(".png", StringComparison.Ordinal) || file[11..75].Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("背景缓存名称无效，请重新选择图片。");
        return Path.Combine(CacheDirectory, file);
    }

}
