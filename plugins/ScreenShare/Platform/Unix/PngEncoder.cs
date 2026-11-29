using System.IO.Compression;
using EasyTierExt.PluginKit.Imaging;

namespace ScreenShare.Platform.Unix;

/// <summary>
/// 缩略图与光标形状的 PNG 编码（不依赖 System.Drawing）：BGRA 输入 → 8 位 RGB（或 RGBA）PNG。
/// 编码由共用的 <see cref="PngCodec"/> 完成，这里固定为快速设置（None / Sub / Up 三种过滤器、最快压缩）。
/// </summary>
public static class PngEncoder
{
    /// <summary>编码 BGRA 像素。<paramref name="includeAlpha"/> 为 false 时输出不透明 RGB（体积更小）。</summary>
    public static byte[] EncodeBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride, bool includeAlpha = false, CompressionLevel level = CompressionLevel.Fastest) =>
        PngCodec.Encode(bgra, width, height, stride, PngPixelLayout.Bgra, includeAlpha, level, fastFilters: true);

    /// <summary>编码为 base64（source_picker 的 thumbnail_base64）。</summary>
    public static string EncodeBgraToBase64(ReadOnlySpan<byte> bgra, int width, int height, int stride) =>
        Convert.ToBase64String(EncodeBgra(bgra, width, height, stride));
}
