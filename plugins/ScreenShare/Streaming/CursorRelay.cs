// ============================================================================================
// 光标转发（协议 v2 的 cursor / cursor_shape，平台无关的纯逻辑）：
//   - CursorGeometry：采集源坐标 ↔ 编码画面坐标（含黑边）的 letterbox 换算，与远控注入的 MapViewerToSource 互逆。
//   - CursorShapeCodec：平台位图（BGRA 非预乘）→ RGBA PNG base64（共享端）；收到的 cursor_shape → 校验并解码为 BGRA（观看端）。
//   - CursorShapeRegistry：共享端把平台 ShapeKey 映射为 shape_id（单调递增、从不复用），缓存 PNG。
//   - CursorStateBuilder：一次采样 → 要发给观众的 cursor 状态（区域外 / 隐藏视为不可见，不可见时坐标保持不变以免刷屏）。
// ============================================================================================

using System.Buffers.Binary;
using System.IO.Compression;
using ScreenShare.Media;
using ScreenShare.Platform;
using ScreenShare.Platform.Unix;
using EasyTierExt.PluginKit.Imaging;

namespace ScreenShare.Streaming;

/// <summary>线路上的光标形状（cursor_shape 的字段）。</summary>
public sealed record CursorWireShape(long ShapeId, int Width, int Height, int HotspotX, int HotspotY, string PngBase64);

/// <summary>线路上的光标状态（cursor 的字段）：x / y 相对编码画面（含黑边）0–1。</summary>
public readonly record struct CursorWireState(bool Visible, double X, double Y, long ShapeId);

/// <summary>采集源与编码画面之间的坐标换算（源按 <see cref="ColorConvert.ComputeLetterboxFit"/> 等比居中填黑）。</summary>
public static class CursorGeometry
{
    /// <summary>
    /// 纯函数：采集源上的归一化坐标 → 编码画面（含黑边）上的归一化坐标，即 <see cref="ScreenShareServer.MapViewerToSource"/> 的逆运算。
    /// 不做截断：源区域外的点换算到画面内容区之外（可能落在黑边上或超出 0–1）。
    /// </summary>
    public static (double X, double Y) MapSourceToViewer(double sourceX, double sourceY, int srcW, int srcH, int dstW, int dstH)
    {
        dstW = Math.Max(1, dstW);
        dstH = Math.Max(1, dstH);
        var (padX, padY, fitW, fitH) = ColorConvert.ComputeLetterboxFit(Math.Max(1, srcW), Math.Max(1, srcH), dstW, dstH);
        double x = (padX + sourceX * fitW) / dstW;
        double y = (padY + sourceY * fitH) / dstH;
        return (x, y);
    }

    /// <summary>
    /// 光标形状从采集源像素换算到编码画面像素的比例：源在画面里等比缩放后的宽度 / 源宽度（保留两位小数，避免窗口尺寸的细小变化反复重发形状）。
    /// 观看端按“显示宽度 / 编码宽度”缩放光标，形状先乘上这个比例，光标相对画面内容的大小才与共享端屏幕上一致。
    /// </summary>
    public static double ShapeScale(int srcW, int srcH, int dstW, int dstH)
    {
        srcW = Math.Max(1, srcW);
        var (_, _, fitW, _) = ColorConvert.ComputeLetterboxFit(srcW, Math.Max(1, srcH), Math.Max(1, dstW), Math.Max(1, dstH));
        double scale = (double)fitW / srcW;
        return double.IsFinite(scale) && scale > 0 ? Math.Round(scale, 2) : 1.0;
    }

    /// <summary>采样点是否落在采集源区域内（含边界）。</summary>
    public static bool IsInsideSource(double sourceX, double sourceY) =>
        double.IsFinite(sourceX) && double.IsFinite(sourceY) &&
        sourceX >= 0 && sourceX <= 1 && sourceY >= 0 && sourceY <= 1;
}

/// <summary>由采样得到要发送的光标状态（纯函数）。</summary>
public static class CursorStateBuilder
{
    /// <summary>坐标保留的小数位数（约为 4K 画面的 1/25 像素），避免浮点噪声导致重复发送。</summary>
    public const int CoordinateDecimals = 5;

    /// <param name="sample">本次采样。</param>
    /// <param name="shapeId">该采样形状对应的 shape_id（0 = 默认箭头）。</param>
    /// <param name="previous">上次的状态：不可见时沿用它的坐标，鼠标在共享区域外移动不会产生新消息。</param>
    public static CursorWireState Build(CursorSample sample, long shapeId, CursorWireState? previous, int srcW, int srcH, int dstW, int dstH)
    {
        bool inside = CursorGeometry.IsInsideSource(sample.SourceX, sample.SourceY);
        if (!sample.Visible || !inside)
        {
            var (px, py) = previous is { } p ? (p.X, p.Y) : (0.5, 0.5);
            return new CursorWireState(false, px, py, previous?.ShapeId ?? shapeId);
        }
        var (x, y) = CursorGeometry.MapSourceToViewer(sample.SourceX, sample.SourceY, srcW, srcH, dstW, dstH);
        return new CursorWireState(true, Math.Round(x, CoordinateDecimals), Math.Round(y, CoordinateDecimals), Math.Max(0, shapeId));
    }
}

/// <summary>光标形状在线路上的编码与解码。</summary>
public static class CursorShapeCodec
{
    /// <summary>
    /// 平台位图 → 线路形状：先按 <paramref name="scale"/>（<see cref="CursorGeometry.ShapeScale"/>，采集源像素 → 编码画面像素）缩放，
    /// 超过 256 的再按比例缩小、热点限制在位图内，编码为 RGBA PNG base64。位图无效或编码结果过大时返回 null。
    /// </summary>
    public static CursorWireShape? Encode(long shapeId, CursorShapeImage? image, double scale = 1.0)
    {
        if (shapeId < 1) return null;
        var fitted = CursorBitmaps.FitForWire(CursorBitmaps.Scale(image, scale), ScreenShareProtocol.MaxCursorShapeSize);
        if (fitted is null) return null;
        try
        {
            var png = PngEncoder.EncodeBgra(fitted.Bgra, fitted.Width, fitted.Height, fitted.Width * 4, includeAlpha: true);
            string base64 = Convert.ToBase64String(png);
            if (base64.Length > ScreenShareProtocol.MaxCursorPngBase64Length) return null;
            return new CursorWireShape(shapeId, fitted.Width, fitted.Height, fitted.HotspotX, fitted.HotspotY, base64);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 观看端校验收到的 cursor_shape：shape_id ≥ 1、宽高 1–256、热点在位图内、png 为同尺寸的 RGBA / RGB 8 位 PNG（≤ 512 KB base64）。
    /// 不合法时返回 null（该形状按默认箭头处理）。
    /// </summary>
    public static RemoteCursorShape? Decode(long shapeId, int width, int height, int hotspotX, int hotspotY, string? pngBase64)
    {
        if (shapeId < 1 ||
            width is < 1 or > ScreenShareProtocol.MaxCursorShapeSize ||
            height is < 1 or > ScreenShareProtocol.MaxCursorShapeSize ||
            hotspotX < 0 || hotspotX >= width || hotspotY < 0 || hotspotY >= height ||
            string.IsNullOrEmpty(pngBase64) || pngBase64.Length > ScreenShareProtocol.MaxCursorPngBase64Length)
        {
            return null;
        }

        byte[] png;
        try
        {
            png = Convert.FromBase64String(pngBase64);
        }
        catch (FormatException)
        {
            return null;
        }

        var decoded = CursorPngDecoder.Decode(png, ScreenShareProtocol.MaxCursorShapeSize);
        if (decoded is not { } d || d.Width != width || d.Height != height) return null;
        return new RemoteCursorShape(shapeId, width, height, hotspotX, hotspotY, d.Bgra, pngBase64);
    }
}

/// <summary>
/// 解码光标用的 PNG（纯托管、校验 CRC）：只接受 8 位 RGBA / RGB、非隔行，五种行滤波；输出紧凑 BGRA（非预乘）。
/// 不合法、不支持或超过尺寸上限时返回 null，不抛异常。
/// </summary>
public static class CursorPngDecoder
{
    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static (int Width, int Height, byte[] Bgra)? Decode(ReadOnlySpan<byte> png, int maxSide)
    {
        try
        {
            return DecodeCore(png, maxSide);
        }
        catch
        {
            return null;
        }
    }

    private static (int Width, int Height, byte[] Bgra)? DecodeCore(ReadOnlySpan<byte> png, int maxSide)
    {
        if (png.Length < 8 || !png[..8].SequenceEqual(Signature)) return null;
        int width = 0, height = 0, channels = 0;
        bool sawHeader = false, sawEnd = false;
        using var idat = new MemoryStream();
        int pos = 8;
        while (pos + 12 <= png.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.Slice(pos, 4));
            if (length < 0 || pos + 12L + length > png.Length) return null;
            var type = png.Slice(pos + 4, 4);
            var data = png.Slice(pos + 8, length);
            uint crc = BinaryPrimitives.ReadUInt32BigEndian(png.Slice(pos + 8 + length, 4));
            if (Crc32.Compute(png.Slice(pos + 4, length + 4)) != crc) return null;

            if (type.SequenceEqual("IHDR"u8))
            {
                if (length != 13) return null;
                width = BinaryPrimitives.ReadInt32BigEndian(data);
                height = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                byte bitDepth = data[8], colorType = data[9], compression = data[10], filter = data[11], interlace = data[12];
                if (width < 1 || height < 1 || width > maxSide || height > maxSide) return null;
                if (bitDepth != 8 || compression != 0 || filter != 0 || interlace != 0) return null;
                channels = colorType switch { 6 => 4, 2 => 3, _ => 0 };
                if (channels == 0) return null;
                sawHeader = true;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                if (!sawHeader) return null;
                idat.Write(data);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                sawEnd = true;
                break;
            }
            pos += 12 + length;
        }
        if (!sawHeader || !sawEnd) return null;

        int rowBytes = width * channels;
        var raw = new byte[(rowBytes + 1) * height];
        idat.Position = 0;
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress))
        {
            zlib.ReadExactly(raw);
        }

        var bgra = new byte[width * height * 4];
        var prev = new byte[rowBytes];
        var cur = new byte[rowBytes];
        for (int y = 0; y < height; y++)
        {
            int rowStart = y * (rowBytes + 1);
            byte filter = raw[rowStart];
            if (filter > 4) return null;
            Buffer.BlockCopy(raw, rowStart + 1, cur, 0, rowBytes);
            for (int i = 0; i < rowBytes; i++)
            {
                int a = i >= channels ? cur[i - channels] : 0;
                int b = prev[i];
                int c = i >= channels ? prev[i - channels] : 0;
                int predictor = filter switch
                {
                    1 => a,
                    2 => b,
                    3 => (a + b) >> 1,
                    4 => Paeth(a, b, c),
                    _ => 0
                };
                cur[i] = (byte)(cur[i] + predictor);
            }
            for (int x = 0; x < width; x++)
            {
                int s = x * channels;
                int d = (y * width + x) * 4;
                bgra[d] = cur[s + 2];
                bgra[d + 1] = cur[s + 1];
                bgra[d + 2] = cur[s];
                bgra[d + 3] = channels == 4 ? cur[s + 3] : (byte)255;
            }
            (prev, cur) = (cur, prev);
        }
        return (width, height, bgra);
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}

/// <summary>
/// 共享端的形状登记：平台 ShapeKey → shape_id（从 1 起单调递增、从不复用），shape_id → 编码好的 PNG。
/// ShapeKey 为 0 或取形状失败时为 0（观看端用本机默认箭头），失败结果同样缓存，避免每次采样都重新取。
/// 条目超过 <see cref="MaxEntries"/> 时、或形状缩放比例（采集源 → 编码画面）变化时整体清空
/// （之后为同一形状分配新的 id，观众按新 id 重新收到形状）。
/// 不是线程安全的：只在服务端的光标线程上使用。
/// </summary>
public sealed class CursorShapeRegistry
{
    public const int MaxEntries = 256;

    private readonly Dictionary<long, long> _idByKey = [];
    private readonly Dictionary<long, CursorWireShape> _shapeById = [];
    private long _nextId = 1;
    private double _scale = 1.0;

    public int Count => _idByKey.Count;

    /// <summary>
    /// 取 <paramref name="shapeKey"/> 对应的 shape_id；没见过的 key 调用 <paramref name="getShape"/> 取位图并按 <paramref name="scale"/>
    /// （<see cref="CursorGeometry.ShapeScale"/>）缩放后编码。
    /// </summary>
    public long Resolve(long shapeKey, Func<long, CursorShapeImage?> getShape, double scale = 1.0)
    {
        ArgumentNullException.ThrowIfNull(getShape);
        if (!double.IsFinite(scale) || scale <= 0) scale = 1.0;
        if (scale != _scale)
        {
            // 编码画面相对采集源的缩放变了：已编码的形状尺寸作废
            _idByKey.Clear();
            _shapeById.Clear();
            _scale = scale;
        }
        if (shapeKey == 0) return 0;
        if (_idByKey.TryGetValue(shapeKey, out long known)) return known;

        if (_idByKey.Count >= MaxEntries)
        {
            _idByKey.Clear();
            _shapeById.Clear();
        }

        CursorShapeImage? image;
        try
        {
            image = getShape(shapeKey);
        }
        catch
        {
            image = null;
        }

        long id = _nextId;
        var shape = CursorShapeCodec.Encode(id, image, _scale);
        if (shape is null)
        {
            _idByKey[shapeKey] = 0;
            return 0;
        }
        _nextId++;
        _idByKey[shapeKey] = id;
        _shapeById[id] = shape;
        return id;
    }

    /// <summary>已编码的形状；未知 id 返回 null。</summary>
    public CursorWireShape? Get(long shapeId) => _shapeById.GetValueOrDefault(shapeId);
}
