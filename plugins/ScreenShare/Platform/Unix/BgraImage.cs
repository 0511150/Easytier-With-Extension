using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.Unix;

/// <summary>
/// BGRA 图像缩放与缩略图工具（纯托管）：平台用原生 API 拿到整屏 / 窗口像素后，缩成卡片缩略图并编码为 PNG base64。
/// </summary>
public static class BgraImage
{
    /// <summary>
    /// 等比缩放后放进 <paramref name="width"/>×<paramref name="height"/> 的画布，居中、四周填黑（不透明），返回紧凑 BGRA（stride = width × 4）。
    /// 缩小时按面积平均（缩略图不闪烁、文字边缘平滑），放大时取最近邻。
    /// </summary>
    public static byte[] FitInto(ReadOnlySpan<byte> src, int srcWidth, int srcHeight, int srcStride, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), Tr("目标尺寸必须为正数。", "The target size must be positive."));
        var dst = new byte[width * height * 4];
        for (int i = 3; i < dst.Length; i += 4) dst[i] = 255;
        if (srcWidth <= 0 || srcHeight <= 0 || srcStride < srcWidth * 4 || src.Length < (long)srcStride * (srcHeight - 1) + srcWidth * 4)
        {
            return dst;
        }

        var (x0, y0, fitW, fitH) = ComputeFit(srcWidth, srcHeight, width, height);
        Resize(src, srcWidth, srcHeight, srcStride, dst.AsSpan(), width * 4, x0, y0, fitW, fitH);
        return dst;
    }

    /// <summary>
    /// 缩略图的放置矩形：比例 = min(目标宽 / 源宽, 目标高 / 源高)，尺寸四舍五入且至少 1，居中（与 Windows 版缩略图一致）。
    /// </summary>
    public static (int X, int Y, int Width, int Height) ComputeFit(int srcWidth, int srcHeight, int width, int height)
    {
        double scale = Math.Min((double)width / srcWidth, (double)height / srcHeight);
        int fitW = Math.Clamp((int)Math.Round(srcWidth * scale), 1, width);
        int fitH = Math.Clamp((int)Math.Round(srcHeight * scale), 1, height);
        return ((width - fitW) / 2, (height - fitH) / 2, fitW, fitH);
    }

    /// <summary>缩放到缩略图并编码为 PNG base64；源无效时返回 null。</summary>
    public static string? ToThumbnailPngBase64(ReadOnlySpan<byte> src, int srcWidth, int srcHeight, int srcStride, int width, int height)
    {
        if (srcWidth <= 0 || srcHeight <= 0 || width <= 0 || height <= 0) return null;
        var thumb = FitInto(src, srcWidth, srcHeight, srcStride, width, height);
        return PngEncoder.EncodeBgraToBase64(thumb, width, height, width * 4);
    }

    private static void Resize(
        ReadOnlySpan<byte> src, int srcWidth, int srcHeight, int srcStride,
        Span<byte> dst, int dstStride, int dstX, int dstY, int fitW, int fitH)
    {
        // 每个目标像素对应源中的 [sx0, sx1) × [sy0, sy1) 区域（至少 1 像素）
        Span<int> xStart = fitW <= 4096 ? stackalloc int[fitW + 1] : new int[fitW + 1];
        for (int x = 0; x <= fitW; x++) xStart[x] = (int)((long)x * srcWidth / fitW);

        for (int y = 0; y < fitH; y++)
        {
            int sy0 = (int)((long)y * srcHeight / fitH);
            int sy1 = Math.Max(sy0 + 1, (int)((long)(y + 1) * srcHeight / fitH));
            sy1 = Math.Min(sy1, srcHeight);
            var outRow = dst.Slice((dstY + y) * dstStride + dstX * 4, fitW * 4);

            for (int x = 0; x < fitW; x++)
            {
                int sx0 = xStart[x];
                int sx1 = Math.Min(Math.Max(sx0 + 1, xStart[x + 1]), srcWidth);
                long b = 0, g = 0, r = 0;
                int count = 0;
                for (int sy = sy0; sy < sy1; sy++)
                {
                    var row = src.Slice(sy * srcStride, srcWidth * 4);
                    for (int sx = sx0; sx < sx1; sx++)
                    {
                        int p = sx * 4;
                        b += row[p];
                        g += row[p + 1];
                        r += row[p + 2];
                        count++;
                    }
                }
                int o = x * 4;
                outRow[o] = (byte)(b / count);
                outRow[o + 1] = (byte)(g / count);
                outRow[o + 2] = (byte)(r / count);
                outRow[o + 3] = 255;
            }
        }
    }
}

/// <summary>用 ffmpeg 从采集设备抓一帧生成缩略图（平台没有更轻量的原生截图方式时使用）。</summary>
public static class FfmpegSnapshot
{
    /// <summary>
    /// 运行 <c>ffmpeg [inputArgs] -frames:v 1</c>，输出 <paramref name="width"/>×<paramref name="height"/>（等比缩放、居中填黑）并编码为 PNG base64。
    /// 失败或超时返回 null，不抛异常。
    /// </summary>
    public static async Task<string?> CaptureThumbnailAsync(string ffmpegPath, IReadOnlyList<string> inputArgs, int width, int height, TimeSpan timeout, CancellationToken ct = default)
    {
        try
        {
            int frameBytes = width * height * 4;
            var result = await FfmpegProcess.RunAsync(ffmpegPath, FfmpegArgs.BuildSnapshot(inputArgs, width, height), timeout, ct, frameBytes).ConfigureAwait(false);
            if (result.TimedOut || result.StandardOutput.Length < frameBytes)
            {
                return null;
            }
            return PngEncoder.EncodeBgraToBase64(result.StandardOutput.AsSpan(0, frameBytes), width, height, width * 4);
        }
        catch
        {
            return null;
        }
    }
}
