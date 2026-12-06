// ============================================================================================
// macOS 共享端光标源（“使用主控端鼠标”：avfoundation 用 -capture_cursor 0 采集，光标位置与形状单独发送）。
//   - 位置：CGEventCreate(NULL) + CGEventGetLocation 得到全局点坐标（主屏左上角为原点、y 向下，与 CGDisplayBounds 同一坐标系），
//     按采集显示器的 CGDisplayBounds 与显示模式像素尺寸换算成该屏像素，再除以像素尺寸得到相对采集画面的 0–1 坐标
//     （与 MacRemoteInputInjector 的 MacDisplays.ToGlobalPoint 互逆）；光标在其他屏幕上时超出 0–1，服务端按不可见处理。
//     采集显示器按 VideoCaptureTarget 解析（与远控注入相同的规则），结果缓存 1 秒。
//   - 可见性：CGCursorIsVisible（可用时；不可用按可见）。全透明的形状同样按不可见处理。
//   - 形状：AppKit NSCursor.currentSystemCursor（系统当前显示的光标，经 Objective-C 运行时调用）→ image（NSImage）与 hotSpot（点），
//     按采集屏的缩放比（Retina 为 2）把图像画进 CGBitmapContext（kCGImageAlphaPremultipliedFirst | kCGBitmapByteOrder32Little，
//     内存中为预乘 BGRA），再反预乘成直通 alpha；热点按“图像点 → 像素”的比例换算。较长边超过 256 像素时按比例缩小。
//     读取最多每 33 毫秒一次（位置每次采样都取），包在自动释放池里。
//   - ShapeKey：图像内容哈希（尺寸 + 热点 + 像素的 FNV-1a）。系统光标对象会被复用 / 重建，指针不能可靠区分形状，以内容为准；
//     同一形状 key 不变，按 FIFO 最多缓存 64 个形状供 GetShape 取用。取不到形状（AppKit 不可用、currentSystemCursor 为 nil、
//     绘制失败）时 ShapeKey 为 0（观看端用默认箭头），不会崩溃。
// 约束：不抛异常；构造函数不调用系统框架；Windows / Linux 上（单元测试）Sample 恒为 null。
// ============================================================================================

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

using EasyTierExt.PluginKit.MacOS;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.MacOS;

/// <summary>macOS 共享端光标源。两个方法在服务端的光标采样线程上调用（最高 60 Hz），线程安全、不抛异常。</summary>
public sealed class MacCursorSource : ICursorSource
{
    /// <summary>重新读取光标形状的最短间隔（位置每次采样都取）。</summary>
    public const long ShapeRefreshMilliseconds = 33;

    /// <summary>采集显示器解析结果的缓存时长（显示器排列变化后很快跟上）。</summary>
    public const long DisplayCacheMilliseconds = 1000;

    private readonly object _lock = new();
    private readonly MacCursorTracker _tracker = new();

    // 以下字段只在持有 _lock 时使用
    private bool _hasDisplay;
    private long _displayResolvedAt;
    private long _displayKeyId;
    private string? _displayKeyDevice;
    private MacDisplayInfo? _display;

    private bool _hasShape;
    private long _shapeReadAt;
    private double _shapeScale;
    private long _shapeKey;
    private bool _shapeTransparent;

    /// <summary>当前缓存的形状数（诊断 / 测试用）。</summary>
    public int CachedShapeCount => _tracker.CachedShapeCount;

    public CursorSample? Sample(VideoCaptureTarget target)
    {
        if (!OperatingSystem.IsMacOS()) return null;
        // 首版只支持共享整块屏幕
        if (target is null || target.IsWindow) return null;
        try
        {
            lock (_lock)
            {
                return SampleCore(target);
            }
        }
        catch
        {
            return null;
        }
    }

    public CursorShapeImage? GetShape(long shapeKey)
    {
        try
        {
            return _tracker.GetShape(shapeKey);
        }
        catch
        {
            return null;
        }
    }

    [SupportedOSPlatform("macos")]
    private CursorSample? SampleCore(VideoCaptureTarget target)
    {
        if (!MacNative.IsAvailable) return null;
        var display = ResolveDisplay(target);
        if (display is null) return null;
        if (!MacNative.TryGetCursorLocation(out var location)) return null;

        bool systemVisible = MacNative.IsCursorVisible() != false;
        RefreshShape(display.Scale);
        var (x, y) = MacCursorGeometry.ToSourceCoordinates(display, location.X, location.Y);
        return MacCursorTracker.BuildSample(systemVisible, x, y, _shapeKey, _shapeTransparent);
    }

    /// <summary>采集显示器（按 ID，再按设备名；结果缓存 <see cref="DisplayCacheMilliseconds"/>）。</summary>
    [SupportedOSPlatform("macos")]
    private MacDisplayInfo? ResolveDisplay(VideoCaptureTarget target)
    {
        long now = Environment.TickCount64;
        if (_hasDisplay && _displayKeyId == target.MonitorId && _displayKeyDevice == target.MonitorDevice
            && now - _displayResolvedAt < DisplayCacheMilliseconds)
        {
            return _display;
        }
        _display = MacDisplays.Resolve(MacDisplays.Enumerate(), target.MonitorId, target.MonitorDevice);
        _displayKeyId = target.MonitorId;
        _displayKeyDevice = target.MonitorDevice;
        _displayResolvedAt = now;
        _hasDisplay = true;
        return _display;
    }

    /// <summary>到了刷新间隔（或采集屏缩放比变了）就重新读取系统光标形状并登记，得到当前 ShapeKey。</summary>
    [SupportedOSPlatform("macos")]
    private void RefreshShape(double scale)
    {
        long now = Environment.TickCount64;
        if (!MacCursorTracker.ShouldRefreshShape(_hasShape, _shapeReadAt, now, _shapeScale, scale, ShapeRefreshMilliseconds)) return;
        _hasShape = true;
        _shapeReadAt = now;
        _shapeScale = scale;

        CursorShapeImage? image;
        try
        {
            image = MacCursorReader.ReadCurrent(scale);
        }
        catch
        {
            image = null;
        }
        _shapeKey = _tracker.Register(image, out _shapeTransparent);
    }
}

/// <summary>光标形状登记与采样组合（纯逻辑，不调用系统 API，可在任何系统上测试）。线程安全。</summary>
public sealed class MacCursorTracker
{
    /// <summary>最多缓存的形状数（先进先出；服务端对每个 key 只取一次形状）。</summary>
    public const int MaxCachedShapes = 64;

    private readonly object _lock = new();
    private readonly Dictionary<long, CachedShape> _shapes = [];
    private readonly Queue<long> _order = new();

    public int CachedShapeCount
    {
        get
        {
            lock (_lock)
            {
                return _shapes.Count;
            }
        }
    }

    /// <summary>
    /// 登记一个形状，返回它的 ShapeKey（内容哈希，见 <see cref="MacCursorBitmaps.ShapeKey"/>）；无效或为 null 时返回 0（默认箭头）。
    /// <paramref name="transparent"/> 为 true 表示形状全透明（程序隐藏光标时常用的空白光标），应按不可见处理。
    /// </summary>
    public long Register(CursorShapeImage? image, out bool transparent)
    {
        transparent = false;
        if (!CursorBitmaps.IsValid(image)) return 0;
        long key = MacCursorBitmaps.ShapeKey(image!);
        lock (_lock)
        {
            if (!_shapes.TryGetValue(key, out var cached))
            {
                cached = new CachedShape(image!, MacCursorBitmaps.IsFullyTransparent(image!.Bgra));
                _shapes[key] = cached;
                _order.Enqueue(key);
                while (_order.Count > MaxCachedShapes && _order.TryDequeue(out long oldest))
                {
                    _shapes.Remove(oldest);
                }
            }
            transparent = cached.Transparent;
        }
        return key;
    }

    /// <summary>取缓存的形状；0 或未知的 key 返回 null（服务端退回默认箭头）。</summary>
    public CursorShapeImage? GetShape(long shapeKey)
    {
        if (shapeKey == 0) return null;
        lock (_lock)
        {
            return _shapes.TryGetValue(shapeKey, out var cached) ? cached.Image : null;
        }
    }

    /// <summary>
    /// 组合一次采样（纯函数）：系统隐藏光标或形状全透明时不可见；全透明的形状不发送（ShapeKey 为 0）。
    /// </summary>
    public static CursorSample BuildSample(bool systemVisible, double sourceX, double sourceY, long shapeKey, bool transparent) =>
        new(systemVisible && !transparent, sourceX, sourceY, transparent ? 0 : Math.Max(0, shapeKey));

    /// <summary>是否需要重新读取形状（纯函数）：从没读过、距上次超过 <paramref name="intervalMs"/>、或采集屏缩放比变了。</summary>
    public static bool ShouldRefreshShape(bool hasShape, long lastReadMs, long nowMs, double lastScale, double scale, long intervalMs) =>
        !hasShape || nowMs - lastReadMs >= intervalMs || !lastScale.Equals(scale);

    private sealed record CachedShape(CursorShapeImage Image, bool Transparent);
}

/// <summary>光标坐标与尺寸换算（纯函数）。</summary>
public static class MacCursorGeometry
{
    /// <summary>NSImage 尺寸（点）的合理上限；更大的视为异常数据。</summary>
    public const double MaxImagePoints = 1024;

    /// <summary>
    /// 全局点坐标 → 采集画面（该屏显示模式像素）上的 0–1 坐标：先按 CGDisplayBounds 换成该屏像素（偏移 × 像素宽 / 点宽），
    /// 再除以像素尺寸。光标在其他屏幕上时结果超出 0–1；坐标或显示器尺寸无效时返回 (-1, -1)（区域外）。
    /// </summary>
    public static (double X, double Y) ToSourceCoordinates(MacDisplayInfo display, double pointX, double pointY)
    {
        ArgumentNullException.ThrowIfNull(display);
        if (!double.IsFinite(pointX) || !double.IsFinite(pointY) || !(display.Width > 0) || !(display.Height > 0))
        {
            return (-1, -1);
        }
        int pixelWidth = display.PixelWidth > 0 ? display.PixelWidth : (int)Math.Round(display.Width);
        int pixelHeight = display.PixelHeight > 0 ? display.PixelHeight : (int)Math.Round(display.Height);
        if (pixelWidth <= 0 || pixelHeight <= 0) return (-1, -1);
        double pixelX = (pointX - display.X) * (pixelWidth / display.Width);
        double pixelY = (pointY - display.Y) * (pixelHeight / display.Height);
        return (pixelX / pixelWidth, pixelY / pixelHeight);
    }

    /// <summary>
    /// 形状位图的像素尺寸：图像点尺寸 × 采集屏缩放比（Retina 为 2），较长边超过 <paramref name="maxSide"/> 时按比例缩小，宽高至少 1。
    /// 图像尺寸无效（非正数、非有限值或超过 <see cref="MaxImagePoints"/>）时返回 null；缩放比无效时按 1。
    /// </summary>
    public static (int Width, int Height)? ComputeBitmapSize(double widthPoints, double heightPoints, double scale, int maxSide = CursorBitmaps.MaxWireSize)
    {
        if (!double.IsFinite(widthPoints) || !double.IsFinite(heightPoints) || widthPoints <= 0 || heightPoints <= 0 ||
            widthPoints > MaxImagePoints || heightPoints > MaxImagePoints)
        {
            return null;
        }
        if (!double.IsFinite(scale) || scale <= 0) scale = 1;
        scale = Math.Min(scale, 8);
        maxSide = Math.Max(1, maxSide);
        double width = widthPoints * scale;
        double height = heightPoints * scale;
        double longest = Math.Max(width, height);
        if (longest > maxSide)
        {
            double factor = maxSide / longest;
            width *= factor;
            height *= factor;
        }
        return (Math.Clamp((int)Math.Round(width), 1, maxSide), Math.Clamp((int)Math.Round(height), 1, maxSide));
    }

    /// <summary>
    /// 热点（图像点坐标，左上角为原点）→ 位图像素坐标：按“像素宽 / 点宽”的比例换算后取所在像素，限制在位图内。
    /// </summary>
    public static (int X, int Y) ScaleHotspot(double hotX, double hotY, double widthPoints, double heightPoints, int pixelWidth, int pixelHeight)
    {
        pixelWidth = Math.Max(1, pixelWidth);
        pixelHeight = Math.Max(1, pixelHeight);
        double sx = double.IsFinite(widthPoints) && widthPoints > 0 ? pixelWidth / widthPoints : 1;
        double sy = double.IsFinite(heightPoints) && heightPoints > 0 ? pixelHeight / heightPoints : 1;
        int x = double.IsFinite(hotX) ? (int)Math.Floor(hotX * sx + 1e-6) : 0;
        int y = double.IsFinite(hotY) ? (int)Math.Floor(hotY * sy + 1e-6) : 0;
        return (Math.Clamp(x, 0, pixelWidth - 1), Math.Clamp(y, 0, pixelHeight - 1));
    }
}

/// <summary>光标位图换算（纯函数）。</summary>
public static class MacCursorBitmaps
{
    /// <summary>kCGImageAlphaPremultipliedFirst（CGImage.h）。</summary>
    public const uint AlphaPremultipliedFirst = 2;

    /// <summary>kCGBitmapByteOrder32Little（CGImage.h：2 &lt;&lt; 12）。</summary>
    public const uint ByteOrder32Little = 2u << 12;

    /// <summary>位图上下文格式：32 位小端的预乘 ARGB，内存中依次为 B、G、R、A。</summary>
    public const uint BitmapInfo = AlphaPremultipliedFirst | ByteOrder32Little;

    /// <summary>kCGInterpolationHigh（CGContext.h）。</summary>
    public const int InterpolationHigh = 3;

    /// <summary>
    /// 位图上下文的预乘 BGRA（每行 <paramref name="bytesPerRow"/> 字节，可能有行尾填充）→ 紧凑的直通 alpha BGRA（stride = width × 4）。
    /// </summary>
    public static byte[] ToStraightBgra(ReadOnlySpan<byte> premultiplied, int width, int height, int bytesPerRow)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), Tr("光标尺寸必须为正数。", "The cursor size must be positive."));
        }
        int rowBytes = checked(width * 4);
        if (bytesPerRow < rowBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(bytesPerRow), Tr("每行字节数小于宽度 × 4。", "Bytes per row is less than width x 4."));
        }
        if ((long)bytesPerRow * (height - 1) + rowBytes > premultiplied.Length)
        {
            throw new ArgumentException(Tr("光标像素数据长度不足。", "The cursor pixel data is too short."), nameof(premultiplied));
        }
        var bgra = new byte[rowBytes * height];
        for (int y = 0; y < height; y++)
        {
            premultiplied.Slice(y * bytesPerRow, rowBytes).CopyTo(bgra.AsSpan(y * rowBytes, rowBytes));
        }
        CursorBitmaps.Unpremultiply(bgra);
        return bgra;
    }

    /// <summary>所有像素的 alpha 都为 0。</summary>
    public static bool IsFullyTransparent(ReadOnlySpan<byte> bgra)
    {
        for (int i = 3; i < bgra.Length; i += 4)
        {
            if (bgra[i] != 0) return false;
        }
        return true;
    }

    /// <summary>形状标识：尺寸、热点与像素的 64 位 FNV-1a 哈希，结果总是大于 0（0 留给“默认箭头”）。</summary>
    public static long ShapeKey(CursorShapeImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        const ulong prime = 1099511628211;
        ulong hash = 14695981039346656037;
        void MixInt(int value)
        {
            for (int shift = 0; shift < 32; shift += 8)
            {
                hash ^= (uint)(value >> shift) & 0xFF;
                hash *= prime;
            }
        }

        MixInt(image.Width);
        MixInt(image.Height);
        MixInt(image.HotspotX);
        MixInt(image.HotspotY);
        int count = (int)Math.Min(image.Bgra.Length, Math.Max(0L, (long)image.Width * image.Height * 4));
        foreach (byte b in image.Bgra.AsSpan(0, count))
        {
            hash ^= b;
            hash *= prime;
        }
        long key = (long)(hash & 0x7FFF_FFFF_FFFF_FFFF);
        return key == 0 ? 1 : key;
    }
}

/// <summary>
/// 经 Objective-C 运行时读取系统当前光标（NSCursor.currentSystemCursor）并画成直通 alpha 的 BGRA。
/// 第一次调用时加载 AppKit 并确认所需的类与方法都存在；任何一步失败都返回 null（服务端退回默认箭头）。
/// </summary>
[SupportedOSPlatform("macos")]
internal static unsafe class MacCursorReader
{
    private sealed class Runtime
    {
        public IntPtr CursorClass;
        public IntPtr CurrentSystemCursor;
        public IntPtr Image;
        public IntPtr HotSpot;
        public IntPtr Size;
        public IntPtr CGImageForProposedRect;
    }

    private static readonly Lazy<Runtime?> s_runtime = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    private static Runtime? Load()
    {
        try
        {
            // hotSpot / size 返回 16 字节结构体：两种架构都经 objc_msgSend 寄存器返回（见 MacObjCAbi）
            var arch = RuntimeInformation.ProcessArchitecture;
            if (MacObjCAbi.RequiresStructReturnEntry(arch, MacObjCAbi.PointSize) || MacObjCAbi.RequiresStructReturnEntry(arch, MacObjCAbi.SizeSize))
            {
                return null;
            }
            if (!NativeLibrary.TryLoad(ObjC.AppKitPath, out _)) return null;

            IntPtr cursorClass = ObjC.GetClass(MacObjCNames.NSCursor);
            IntPtr imageClass = ObjC.GetClass(MacObjCNames.NSImage);
            if (cursorClass == IntPtr.Zero || imageClass == IntPtr.Zero) return null;

            var runtime = new Runtime
            {
                CursorClass = cursorClass,
                CurrentSystemCursor = ObjC.RegisterSelector(MacObjCNames.CurrentSystemCursor),
                Image = ObjC.RegisterSelector(MacObjCNames.Image),
                HotSpot = ObjC.RegisterSelector(MacObjCNames.HotSpot),
                Size = ObjC.RegisterSelector(MacObjCNames.Size),
                CGImageForProposedRect = ObjC.RegisterSelector(MacObjCNames.CGImageForProposedRect)
            };

            // 类方法看元类；实例方法看类本身
            IntPtr cursorMeta = ObjC.GetObjectClass(cursorClass);
            if (!ObjC.RespondsTo(cursorMeta, runtime.CurrentSystemCursor) ||
                !ObjC.RespondsTo(cursorClass, runtime.Image) ||
                !ObjC.RespondsTo(cursorClass, runtime.HotSpot) ||
                !ObjC.RespondsTo(imageClass, runtime.Size) ||
                !ObjC.RespondsTo(imageClass, runtime.CGImageForProposedRect))
            {
                return null;
            }
            return runtime;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读取系统当前光标；<paramref name="scale"/> 为采集屏的缩放比（点 → 像素）。取不到时返回 null。</summary>
    public static CursorShapeImage? ReadCurrent(double scale)
    {
        var runtime = s_runtime.Value;
        if (runtime is null) return null;
        IntPtr pool = ObjC.AutoreleasePoolPush();
        try
        {
            return ReadCore(runtime, scale);
        }
        finally
        {
            ObjC.AutoreleasePoolPop(pool);
        }
    }

    private static CursorShapeImage? ReadCore(Runtime runtime, double scale)
    {
        IntPtr cursor = ObjC.SendPtr(runtime.CursorClass, runtime.CurrentSystemCursor);
        if (cursor == IntPtr.Zero) return null;
        IntPtr image = ObjC.SendPtr(cursor, runtime.Image);
        if (image == IntPtr.Zero) return null;
        CGPoint hotSpot = MacObjC.SendPoint(cursor, runtime.HotSpot);
        CGSize size = MacObjC.SendSize(image, runtime.Size);

        if (MacCursorGeometry.ComputeBitmapSize(size.Width, size.Height, scale) is not { } pixels) return null;
        int width = pixels.Width, height = pixels.Height;

        // 建议的目标矩形取像素尺寸：NSImage 据此挑选最合适的表示（Retina 光标取 2x 图像）。该参数是输入输出参数，传局部变量
        var proposed = new CGRect(0, 0, width, height);
        IntPtr cgImage = MacObjC.SendCGImageForProposedRect(image, runtime.CGImageForProposedRect, &proposed, IntPtr.Zero, IntPtr.Zero);
        if (cgImage == IntPtr.Zero || MacNative.CGImageGetWidth(cgImage) == 0 || MacNative.CGImageGetHeight(cgImage) == 0) return null;

        var premultiplied = Render(cgImage, width, height);
        if (premultiplied is null) return null;
        var bgra = MacCursorBitmaps.ToStraightBgra(premultiplied, width, height, width * 4);
        var (hotX, hotY) = MacCursorGeometry.ScaleHotspot(hotSpot.X, hotSpot.Y, size.Width, size.Height, width, height);
        return new CursorShapeImage(width, height, hotX, hotY, bgra);
    }

    /// <summary>把 CGImage 画进 <paramref name="width"/> × <paramref name="height"/> 的预乘 BGRA 位图（缓冲区由托管数组提供并在绘制期间固定）。</summary>
    private static byte[]? Render(IntPtr cgImage, int width, int height)
    {
        int bytesPerRow = width * 4;
        var buffer = new byte[bytesPerRow * height];
        IntPtr space = MacNative.CGColorSpaceCreateDeviceRGB();
        if (space == IntPtr.Zero) return null;
        try
        {
            fixed (byte* data = buffer)
            {
                IntPtr context = MacNative.CGBitmapContextCreate(data, (nuint)width, (nuint)height, 8, (nuint)bytesPerRow, space, MacCursorBitmaps.BitmapInfo);
                if (context == IntPtr.Zero) return null;
                try
                {
                    MacNative.CGContextSetInterpolationQuality(context, MacCursorBitmaps.InterpolationHigh);
                    // 位图上下文的用户空间原点在左下，CGContextDrawImage 把图像正立画入；缓冲区第一行即图像顶行
                    MacNative.CGContextDrawImage(context, new CGRect(0, 0, width, height), cgImage);
                }
                finally
                {
                    MacNative.CGContextRelease(context);
                }
            }
        }
        finally
        {
            MacNative.CGColorSpaceRelease(space);
        }
        return buffer;
    }
}
