using static EasyTierExt.Contracts.Localization.Lang;

// ============================================================================================
// 光标（“使用主控端鼠标”）：共享端采集画面不含光标，光标位置与形状单独发送（协议 v2 的 cursor / cursor_shape）。
//   - 共享端：平台实现 ICursorSource，服务端在专用后台线程上最高 60 Hz 采样，把坐标从采集源换算到编码画面（含黑边），
//     为每个形状分配 shape_id、编码为 RGBA PNG 并按观众只发一次。
//   - 观看端：IViewerPresenter.SetCursorShape / UpdateCursor / ResetCursor 收到远端光标，按 RemoteCursorPolicy 决定显示方式：
//     正在远控（主控）时画面内显示本机系统光标、形状跟随远端；只看不控时系统光标保持箭头，在画面上叠加绘制远端光标。
// 本文件中的换算均为纯函数，可在任何系统上测试。
// ============================================================================================

namespace ScreenShare.Platform;

/// <summary>
/// 一次光标采样。<see cref="SourceX"/> / <see cref="SourceY"/> 为热点相对采集源区域（显示器 / 窗口，与远控注入同一坐标系）的 0–1 坐标，
/// 可以超出 0–1（表示光标在区域外，服务端按不可见处理）。
/// </summary>
/// <param name="Visible">系统当前是否显示光标（如 Windows CURSOR_SHOWING、macOS CGCursorIsVisible）。</param>
/// <param name="ShapeKey">平台的形状标识（Windows HCURSOR、X11 cursor_serial 等），相同形状必须相同；0 表示未知 / 默认箭头。</param>
public readonly record struct CursorSample(bool Visible, double SourceX, double SourceY, long ShapeKey);

/// <summary>光标形状位图：紧凑 BGRA（stride = Width × 4），<b>非预乘</b> alpha；热点为相对位图左上角的像素坐标。</summary>
public sealed record CursorShapeImage(int Width, int Height, int HotspotX, int HotspotY, byte[] Bgra);

/// <summary>
/// 共享端光标来源（平台实现）。两个方法都会在服务端的专用后台线程上调用（有观众时最高 60 Hz），不得抛异常、不得长时间阻塞。
/// </summary>
public interface ICursorSource
{
    /// <summary>
    /// 采样当前光标。坐标为相对采集源区域（显示器 / 窗口，与远控注入同一坐标系）的 0–1 值，可超出 0–1（表示在区域外）。
    /// 拿不到时返回 null（服务端保持上次发出的状态，不发新消息）。
    /// </summary>
    CursorSample? Sample(VideoCaptureTarget target);

    CursorSample? Sample(VideoCaptureTarget target, int frameWidth, int frameHeight) => Sample(target);

    /// <summary>取形状位图（BGRA，非预乘 alpha）。<paramref name="shapeKey"/> 来自 <see cref="Sample"/>；拿不到返回 null（服务端退回默认箭头）。</summary>
    CursorShapeImage? GetShape(long shapeKey);
}

/// <summary>取不到光标的平台：观众看到的是本机默认箭头（主控）或不叠加光标（只看）。</summary>
public sealed class NullCursorSource : ICursorSource
{
    public static NullCursorSource Instance { get; } = new();

    public CursorSample? Sample(VideoCaptureTarget target) => null;

    public CursorShapeImage? GetShape(long shapeKey) => null;
}

/// <summary>观看端收到的光标形状（cursor_shape，已校验尺寸并解码）。</summary>
/// <param name="ShapeId">共享端分配的编号（≥ 1）。</param>
/// <param name="Bgra">紧凑 BGRA，非预乘 alpha（Windows 渲染器生成 HCURSOR / 纹理用）。</param>
/// <param name="PngBase64">原样的 RGBA PNG base64（shared_memory 模式直接转给宿主的 ui.viewportCursor）。</param>
public sealed record RemoteCursorShape(long ShapeId, int Width, int Height, int HotspotX, int HotspotY, byte[] Bgra, string PngBase64);

/// <summary>观看端收到的光标状态（cursor）：x / y 为热点相对<b>编码画面（含黑边）</b>的 0–1 坐标；ShapeId 0 表示本机默认箭头。</summary>
public readonly record struct RemoteCursorState(bool Visible, double X, double Y, long ShapeId);

/// <summary>观看端光标的显示方式（与宿主 ui.viewportCursor 的 mode 一一对应）。</summary>
public enum RemoteCursorMode
{
    /// <summary>未连接：系统默认光标，不叠加。</summary>
    Default,

    /// <summary>正在远控（主控）：画面区域内的系统光标换成远端形状（Visible = false 时隐藏）。</summary>
    System,

    /// <summary>只看不控：系统光标保持箭头，在 (X, Y) 处叠加绘制远端形状（Visible = false 时不绘制）。</summary>
    Overlay
}

/// <summary>观看端此刻应如何显示光标（<see cref="RemoteCursorPolicy.Resolve"/> 的结果）。ShapeId 为 0 时用默认箭头。</summary>
public readonly record struct RemoteCursorDisplay(RemoteCursorMode Mode, bool Visible, double X, double Y, long ShapeId)
{
    public static RemoteCursorDisplay Default { get; } = new(RemoteCursorMode.Default, true, 0, 0, 0);
}

/// <summary>观看端光标显示规则（纯函数，Windows 渲染器与 shared_memory 呈现面共用）。</summary>
public static class RemoteCursorPolicy
{
    /// <param name="connected">是否已连接到共享端。</param>
    /// <param name="controlling">是否正在远控（<see cref="IViewerPresenter.ControlEnabled"/>）。</param>
    /// <param name="state">最近一次 cursor 消息；null 表示共享端还没有发来（或其平台取不到光标）。</param>
    /// <param name="isShapeKnown">本机是否收到过该 shape_id 的形状；没有时退回默认箭头。</param>
    public static RemoteCursorDisplay Resolve(bool connected, bool controlling, RemoteCursorState? state, Func<long, bool> isShapeKnown)
    {
        ArgumentNullException.ThrowIfNull(isShapeKnown);
        if (!connected) return RemoteCursorDisplay.Default;
        if (state is not { } s)
        {
            // 还不知道远端光标：主控照常显示本机箭头；只看不叠加
            return controlling
                ? new RemoteCursorDisplay(RemoteCursorMode.System, true, 0.5, 0.5, 0)
                : new RemoteCursorDisplay(RemoteCursorMode.Overlay, false, 0.5, 0.5, 0);
        }
        double x = double.IsFinite(s.X) ? s.X : 0.5;
        double y = double.IsFinite(s.Y) ? s.Y : 0.5;
        long shapeId = s.ShapeId > 0 && isShapeKnown(s.ShapeId) ? s.ShapeId : 0;
        return new RemoteCursorDisplay(controlling ? RemoteCursorMode.System : RemoteCursorMode.Overlay, s.Visible, x, y, shapeId);
    }
}

/// <summary>光标位图的通用换算（纯函数），供平台光标源、服务端与观看端渲染器使用。</summary>
public static class CursorBitmaps
{
    /// <summary>线路上形状宽高的上限（cursor_shape 与宿主 ui.viewportCursor 都是 1–256）。</summary>
    public const int MaxWireSize = 256;

    /// <summary>观看端显示时形状较长边的范围（物理像素）。</summary>
    public const int MinDisplaySide = 16;
    public const int MaxDisplaySide = 128;

    /// <summary>预乘 alpha 的 BGRA → 非预乘（就地换算；alpha 为 0 的像素清零）。X11 XFixes、macOS 位图上下文给出的都是预乘数据。</summary>
    public static void Unpremultiply(Span<byte> bgra)
    {
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            int a = bgra[i + 3];
            if (a == 255) continue;
            if (a == 0)
            {
                bgra[i] = bgra[i + 1] = bgra[i + 2] = 0;
                continue;
            }
            bgra[i] = (byte)Math.Min(255, (bgra[i] * 255 + a / 2) / a);
            bgra[i + 1] = (byte)Math.Min(255, (bgra[i + 1] * 255 + a / 2) / a);
            bgra[i + 2] = (byte)Math.Min(255, (bgra[i + 2] * 255 + a / 2) / a);
        }
    }

    /// <summary>非预乘 BGRA → 预乘（就地换算），供需要预乘数据的绘制接口（如 D3D11 预乘混合）使用。</summary>
    public static void Premultiply(Span<byte> bgra)
    {
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            int a = bgra[i + 3];
            if (a == 255) continue;
            bgra[i] = (byte)((bgra[i] * a + 127) / 255);
            bgra[i + 1] = (byte)((bgra[i + 1] * a + 127) / 255);
            bgra[i + 2] = (byte)((bgra[i + 2] * a + 127) / 255);
        }
    }

    /// <summary>形状位图是否有效：宽高至少 1、像素数据足够（热点越界由 <see cref="FitForWire"/> 修正）。</summary>
    public static bool IsValid(CursorShapeImage? image) =>
        image is { Width: > 0, Height: > 0, Bgra: not null } &&
        (long)image.Width * image.Height * 4 <= image.Bgra.Length;

    /// <summary>
    /// 规整成可以发送的形状：超过 <paramref name="maxSize"/> 的按比例缩小（区域平均），热点按比例换算并限制在位图内。
    /// 无效位图返回 null。不需要改动时返回原对象。
    /// </summary>
    public static CursorShapeImage? FitForWire(CursorShapeImage? image, int maxSize = MaxWireSize)
    {
        if (!IsValid(image)) return null;
        var src = image!;
        maxSize = Math.Max(1, maxSize);
        int w = src.Width, h = src.Height;
        if (w <= maxSize && h <= maxSize)
        {
            int hx = Math.Clamp(src.HotspotX, 0, w - 1);
            int hy = Math.Clamp(src.HotspotY, 0, h - 1);
            return hx == src.HotspotX && hy == src.HotspotY && src.Bgra.Length == w * h * 4
                ? src
                : new CursorShapeImage(w, h, hx, hy, src.Bgra.Length == w * h * 4 ? src.Bgra : src.Bgra[..(w * h * 4)]);
        }
        double scale = Math.Min((double)maxSize / w, (double)maxSize / h);
        int nw = Math.Clamp((int)Math.Round(w * scale), 1, maxSize);
        int nh = Math.Clamp((int)Math.Round(h * scale), 1, maxSize);
        var pixels = Resize(src.Bgra, w, h, nw, nh);
        int nhx = Math.Clamp((int)Math.Round(src.HotspotX * (double)nw / w), 0, nw - 1);
        int nhy = Math.Clamp((int)Math.Round(src.HotspotY * (double)nh / h), 0, nh - 1);
        return new CursorShapeImage(nw, nh, nhx, nhy, pixels);
    }

    /// <summary>
    /// 按 <paramref name="scale"/> 缩放形状（热点同比例换算），把光标换算到画面被缩放后的像素尺寸：
    /// 共享端按“采集源 → 编码画面”的比例、shared_memory 观看端按“码流 → 解码输出帧”的比例。
    /// 缩小时较长边不小于 <see cref="MinDisplaySide"/>（原图更小时保持原尺寸）：观看端显示时最小也是这么大，再缩小只会损失清晰度。
    /// 比例约为 1（相差不到 1%）或无效时返回原对象；位图无效时返回 null。
    /// </summary>
    public static CursorShapeImage? Scale(CursorShapeImage? image, double scale)
    {
        if (!IsValid(image)) return null;
        var src = image!;
        if (!double.IsFinite(scale) || scale <= 0) return src;
        if (scale < 1)
        {
            double minScale = Math.Min(1.0, (double)MinDisplaySide / Math.Max(src.Width, src.Height));
            scale = Math.Max(scale, minScale);
        }
        if (Math.Abs(scale - 1) < 0.01) return src;

        int nw = Math.Max(1, (int)Math.Round(src.Width * scale));
        int nh = Math.Max(1, (int)Math.Round(src.Height * scale));
        if (nw == src.Width && nh == src.Height) return src;
        var pixels = Resize(src.Bgra, src.Width, src.Height, nw, nh);
        int hx = Math.Clamp((int)Math.Round(src.HotspotX * (double)nw / src.Width), 0, nw - 1);
        int hy = Math.Clamp((int)Math.Round(src.HotspotY * (double)nh / src.Height), 0, nh - 1);
        return new CursorShapeImage(nw, nh, hx, hy, pixels);
    }

    /// <summary>
    /// 观看端显示尺寸：按 <paramref name="scale"/>（画面显示宽度 / 帧宽度，必要时再乘以 DPI 缩放）缩放形状，
    /// 较长边限制在 <paramref name="minSide"/>–<paramref name="maxSide"/> 物理像素内，保持宽高比（宽高至少 1）。
    /// </summary>
    public static (int Width, int Height) ComputeDisplaySize(int width, int height, double scale, int minSide = MinDisplaySide, int maxSide = MaxDisplaySide)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (!double.IsFinite(scale) || scale <= 0) scale = 1;
        double longest = Math.Max(width, height) * scale;
        double clamped = Math.Clamp(longest, minSide, Math.Max(minSide, maxSide));
        double factor = clamped / Math.Max(width, height);
        return (Math.Max(1, (int)Math.Round(width * factor)), Math.Max(1, (int)Math.Round(height * factor)));
    }

    /// <summary>
    /// 缩放紧凑 BGRA（非预乘）：缩小时按面积加权平均（颜色按 alpha 加权，透明边缘不发黑），放大时取最近邻（光标边缘保持锐利）。
    /// </summary>
    public static byte[] Resize(ReadOnlySpan<byte> bgra, int width, int height, int newWidth, int newHeight)
    {
        if (width <= 0 || height <= 0 || newWidth <= 0 || newHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), Tr("图像尺寸必须为正数。", "Image size must be positive."));
        }
        if (bgra.Length < width * height * 4)
        {
            throw new ArgumentException(Tr("像素数据长度不足。", "Pixel data is too short."), nameof(bgra));
        }
        var dst = new byte[newWidth * newHeight * 4];
        if (newWidth == width && newHeight == height)
        {
            bgra[..dst.Length].CopyTo(dst);
            return dst;
        }

        for (int y = 0; y < newHeight; y++)
        {
            int sy0 = (int)((long)y * height / newHeight);
            int sy1 = Math.Min(height, Math.Max(sy0 + 1, (int)((long)(y + 1) * height / newHeight)));
            for (int x = 0; x < newWidth; x++)
            {
                int sx0 = (int)((long)x * width / newWidth);
                int sx1 = Math.Min(width, Math.Max(sx0 + 1, (int)((long)(x + 1) * width / newWidth)));
                long b = 0, g = 0, r = 0, a = 0;
                int count = 0;
                for (int sy = sy0; sy < sy1; sy++)
                {
                    for (int sx = sx0; sx < sx1; sx++)
                    {
                        int p = (sy * width + sx) * 4;
                        int pa = bgra[p + 3];
                        b += bgra[p] * pa;
                        g += bgra[p + 1] * pa;
                        r += bgra[p + 2] * pa;
                        a += pa;
                        count++;
                    }
                }
                int o = (y * newWidth + x) * 4;
                if (a > 0)
                {
                    dst[o] = (byte)Math.Min(255, (b + a / 2) / a);
                    dst[o + 1] = (byte)Math.Min(255, (g + a / 2) / a);
                    dst[o + 2] = (byte)Math.Min(255, (r + a / 2) / a);
                }
                dst[o + 3] = (byte)((a + count / 2) / count);
            }
        }
        return dst;
    }
}
