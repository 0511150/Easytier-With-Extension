// ============================================================================================
// PNG → BGRA 解码（用于把 screencapture / sips 生成的截图缩成缩略图）。
//   解码由共用的 PngCodec 完成（全部标准颜色类型与位深、Adam7 隔行）；Alpha 忽略（缩略图不透明）。
//   损坏、不支持或超过像素上限的文件返回 null，不抛异常。
// ============================================================================================

using System.Buffers.Binary;
using EasyTierExt.PluginKit.Imaging;

namespace ScreenShare.Platform.MacOS;

/// <summary>解码后的图像：紧凑 BGRA（stride = Width × 4，Alpha 为 255）。</summary>
public sealed record BgraBitmap(int Width, int Height, byte[] Pixels)
{
    public int Stride => Width * 4;
}

/// <summary>PNG 解码为 BGRA（纯函数）。</summary>
public static class PngBgraDecoder
{
    /// <summary>默认像素上限（约 8K × 8K），防止异常文件耗尽内存。</summary>
    public const long DefaultMaxPixels = 64L * 1024 * 1024;

    /// <summary>只读 IHDR 里的宽高；不是 PNG 时返回 null。</summary>
    public static (int Width, int Height)? ReadSize(ReadOnlySpan<byte> png)
    {
        if (png.Length < 24 || !PngCodec.IsPng(png) || !png.Slice(12, 4).SequenceEqual("IHDR"u8)) return null;
        int width = BinaryPrimitives.ReadInt32BigEndian(png.Slice(16, 4));
        int height = BinaryPrimitives.ReadInt32BigEndian(png.Slice(20, 4));
        return width > 0 && height > 0 ? (width, height) : null;
    }

    /// <summary>解码为 BGRA；格式不支持、数据损坏或超过 <paramref name="maxPixels"/> 时返回 null。</summary>
    public static BgraBitmap? Decode(ReadOnlySpan<byte> png, long maxPixels = DefaultMaxPixels)
    {
        if (!PngCodec.IsPng(png)) return null;
        try
        {
            var (pixels, width, height) = PngCodec.Decode(png.ToArray(), PngPixelLayout.Bgra, opaque: true, maxPixels);
            return new BgraBitmap(width, height, pixels);
        }
        catch
        {
            return null;
        }
    }
}
