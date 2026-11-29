using System.Numerics;

namespace ScreenShare.Platform.Linux;

/// <summary>
/// XGetImage（ZPixmap）像素 → BGRA（纯函数）。最常见的 24 / 32 位深度（32 位每像素、低字节在前、掩码 FF0000 / FF00 / FF）
/// 在内存中已经是 BGRX，可以直接使用；其余格式（RGB 顺序、高字节在前、16 位 565、30 位深色等）按掩码逐像素换算。
/// </summary>
public static class X11PixelConverter
{
    /// <summary>像素数据在内存里就是 BGRA / BGRX，无需换算（alpha 由缩略图编码时置为 255）。</summary>
    public static bool IsNativeBgra(int bitsPerPixel, bool msbFirst, ulong redMask, ulong greenMask, ulong blueMask) =>
        bitsPerPixel == 32 && !msbFirst && redMask == 0xFF0000 && greenMask == 0xFF00 && blueMask == 0xFF;

    /// <summary>
    /// 换算为紧凑 BGRA（stride = width × 4，alpha = 255）。支持 16 / 24 / 32 位每像素与任意连续掩码；
    /// 不支持的格式或数据长度不足时返回 null。
    /// </summary>
    public static byte[]? ToBgra(
        ReadOnlySpan<byte> data, int width, int height, int bytesPerLine, int bitsPerPixel, bool msbFirst,
        ulong redMask, ulong greenMask, ulong blueMask)
    {
        if (width <= 0 || height <= 0) return null;
        if (bitsPerPixel is not (16 or 24 or 32)) return null;
        int bytesPerPixel = bitsPerPixel / 8;
        if (bytesPerLine < width * bytesPerPixel) return null;
        if (data.Length < (long)bytesPerLine * (height - 1) + (long)width * bytesPerPixel) return null;
        if (!TryChannel(redMask, out var red) || !TryChannel(greenMask, out var green) || !TryChannel(blueMask, out var blue)) return null;

        var dst = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            var row = data.Slice(y * bytesPerLine, width * bytesPerPixel);
            int o = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                var px = row.Slice(x * bytesPerPixel, bytesPerPixel);
                ulong value = 0;
                if (msbFirst)
                {
                    for (int i = 0; i < bytesPerPixel; i++) value = (value << 8) | px[i];
                }
                else
                {
                    for (int i = bytesPerPixel - 1; i >= 0; i--) value = (value << 8) | px[i];
                }
                dst[o] = blue.Extract(value);
                dst[o + 1] = green.Extract(value);
                dst[o + 2] = red.Extract(value);
                dst[o + 3] = 255;
                o += 4;
            }
        }
        return dst;
    }

    private static bool TryChannel(ulong mask, out Channel channel)
    {
        channel = default;
        if (mask == 0) return false;
        int shift = BitOperations.TrailingZeroCount(mask);
        ulong bits = mask >> shift;
        if ((bits & (bits + 1)) != 0) return false; // 掩码不连续
        int width = BitOperations.PopCount(bits);
        channel = new Channel(mask, shift, width);
        return true;
    }

    private readonly record struct Channel(ulong Mask, int Shift, int Bits)
    {
        public byte Extract(ulong pixel)
        {
            ulong v = (pixel & Mask) >> Shift;
            if (Bits >= 8) return (byte)(v >> (Bits - 8));
            ulong max = (1UL << Bits) - 1;
            return (byte)((v * 255 + max / 2) / max);
        }
    }
}
