// ============================================================================================
// Linux（X11）共享端光标源（“使用主控端鼠标”：x11grab 用 -draw_mouse 0 采集，光标位置与形状单独发送）。
//   - XFixesGetCursorImage 一次取回热点的根窗口坐标、热点、cursor_serial 与图像（LP64 上每像素一个 8 字节 unsigned long，
//     低 32 位为预乘 alpha 的 ARGB；Xlib 读入时按有符号 int 扩展，高 32 位可能全为 1，因此只取低 32 位）。
//   - 调用排队到 X11Worker.Capture 的专用线程与连接上（与采集几何查询共用），每次最多等 50 毫秒；
//     X 服务器卡住时只保留一个未完成的请求，不会堆积，本次返回 null（服务端保持上次状态）。
//   - 坐标按 LinuxCaptureState 的当前采集区域换算（与 LinuxRemoteInputInjector 同一区域、同一坐标系），
//     窗口不可见（黑色占位画面）时按不可见处理；还没开始采集或刚切换目标时返回 null。
//   - ShapeKey = cursor_serial（同一光标对象不变）；serial 为 0 时改用图像内容哈希（≥ 2^32，不与 serial 冲突、不为 0）。
//     同一 serial 的像素只复制、换算一次（BGRA、去预乘），按 FIFO 最多缓存 64 个形状。
//   - 全透明的光标（程序隐藏光标时常用的空白光标）按不可见处理。
//   - Wayland 会话（XWayland 看不到原生程序的光标）、libXfixes 缺失或服务器没有 XFIXES 时返回 null。
// 约束：不抛异常；Windows 上（单元测试）构造与调用都安全，Sample 恒为 null。
// ============================================================================================

using System.Runtime.Versioning;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.Linux;

/// <summary>
/// 一次 XFixesGetCursorImage 的结果（已复制到托管内存）。
/// </summary>
/// <param name="X">热点在根窗口上的 x（物理像素）。</param>
/// <param name="Y">热点在根窗口上的 y。</param>
/// <param name="HotspotX">热点相对图像左上角的 x。</param>
/// <param name="HotspotY">热点相对图像左上角的 y。</param>
/// <param name="Serial">cursor_serial。</param>
/// <param name="Pixels">
/// width × height 个原始 unsigned long（低 32 位为预乘 ARGB）。为 null 表示与 <see cref="LinuxCursorTracker.KnownSerial"/> 相同、省略了像素；
/// 尺寸异常（为 0 或过大）时为空数组。
/// </param>
public sealed record XFixesCursorSnapshot(int X, int Y, int Width, int Height, int HotspotX, int HotspotY, ulong Serial, ulong[]? Pixels);

/// <summary>Linux（X11 XFixes）共享端光标源。两个方法在服务端的光标采样线程上调用，线程安全、不抛异常。</summary>
public sealed class LinuxCursorSource : ICursorSource
{
    /// <summary>每次采样等待 X11 工作线程的上限。</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromMilliseconds(50);

    /// <summary>确认服务器没有 XFIXES 后，多久再查一次（X 连接重连后可能变化）。</summary>
    private const long UnsupportedRetryMilliseconds = 10_000;

    private readonly LinuxCaptureState _state;
    private readonly LinuxCursorTracker _tracker = new();
    private readonly object _readLock = new();

    // 以下字段只在持有 _readLock 时使用
    private Task<(bool Ok, XFixesReadResult Value)>? _pending;
    private long _unsupportedUntil;

    public LinuxCursorSource()
        : this(new LinuxCaptureState())
    {
    }

    /// <param name="state">与采集后端、远控注入共享的采集状态（坐标按其中的当前采集区域换算）。</param>
    public LinuxCursorSource(LinuxCaptureState state)
    {
        _state = state;
    }

    public CursorSample? Sample(VideoCaptureTarget target)
    {
        try
        {
            if (!OperatingSystem.IsLinux() || !LinuxSession.CanUseX11)
            {
                return null;
            }
            var active = _state.ActiveFor(target);
            if (active is null) return null;
            if (active.IsPlaceholder) return LinuxCursorTracker.Hidden;
            var snapshot = ReadSnapshot();
            return snapshot is null ? null : _tracker.Process(snapshot, active.Region);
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

    /// <summary>
    /// 在 X11Worker.Capture 上读一次光标，最多等 <see cref="ReadTimeout"/>。上一次请求还没完成时不再排队新请求（X 服务器卡住时不堆积），
    /// 等它完成后取用其结果。取不到时返回 null。
    /// </summary>
    [SupportedOSPlatform("linux")]
    private XFixesCursorSnapshot? ReadSnapshot()
    {
        if (!Monitor.TryEnter(_readLock)) return null;
        try
        {
            if (Environment.TickCount64 < _unsupportedUntil) return null;
            var task = _pending;
            if (task is null)
            {
                ulong known = _tracker.KnownSerial;
                task = X11Worker.Capture.InvokeAsync(c => XFixesCursorReader.Read(c, known));
            }
            if (!task.Wait(ReadTimeout))
            {
                _pending = task;
                return null;
            }
            _pending = null;
            var (ok, result) = task.Result;
            if (!ok) return null;
            if (result.Unsupported)
            {
                _unsupportedUntil = Environment.TickCount64 + UnsupportedRetryMilliseconds;
                return null;
            }
            return result.Snapshot;
        }
        finally
        {
            Monitor.Exit(_readLock);
        }
    }
}

/// <summary>
/// XFixes 快照 → 光标采样与形状缓存（纯逻辑，不调用系统 API，可在任何系统上测试）。线程安全。
/// </summary>
public sealed class LinuxCursorTracker
{
    /// <summary>最多缓存的形状数（先进先出；服务端对每个 key 只取一次形状）。</summary>
    public const int MaxCachedShapes = 64;

    /// <summary>不显示光标（如窗口不可见、正在输出黑色占位画面）。</summary>
    public static CursorSample Hidden { get; } = new(false, -1, -1, 0);

    private readonly object _lock = new();
    private readonly Dictionary<long, CachedShape> _shapes = [];
    private readonly Queue<long> _order = new();
    private ulong _knownSerial;
    private long _knownKey;

    /// <summary>
    /// 读取光标时可以省略像素的 serial（该形状已换算并缓存）；0 表示每次都需要像素。
    /// </summary>
    public ulong KnownSerial
    {
        get
        {
            lock (_lock)
            {
                return _knownSerial;
            }
        }
    }

    /// <summary>当前缓存的形状数（诊断 / 测试用）。</summary>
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
    /// 处理一次快照：坐标按 <paramref name="region"/>（当前采集区域，根窗口坐标）换算为 0–1（区域外超出 0–1），
    /// 新形状换算成 BGRA（非预乘）缓存起来；全透明的形状按不可见处理（ShapeKey 为 0，不发送空白形状）。
    /// </summary>
    public CursorSample Process(XFixesCursorSnapshot snapshot, ScreenRect region)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var (x, y) = LinuxGeometry.ToSourceCoordinates(region, snapshot.X, snapshot.Y);
        long key = ResolveShape(snapshot, out bool transparent);
        return transparent ? new CursorSample(false, x, y, 0) : new CursorSample(true, x, y, key);
    }

    /// <summary>取缓存的形状；未知的 key 返回 null（服务端退回默认箭头）。</summary>
    public CursorShapeImage? GetShape(long shapeKey)
    {
        if (shapeKey == 0) return null;
        lock (_lock)
        {
            return _shapes.TryGetValue(shapeKey, out var cached) ? cached.Image : null;
        }
    }

    private long ResolveShape(XFixesCursorSnapshot snapshot, out bool transparent)
    {
        transparent = false;
        ulong serial = snapshot.Serial & 0xFFFF_FFFF;
        lock (_lock)
        {
            if (snapshot.Pixels is null)
            {
                // 读取时省略了像素：形状应已缓存。万一缓存里没有（理论上不会），下次读取带上像素
                if (serial != 0 && serial == _knownSerial && _shapes.TryGetValue(_knownKey, out var known))
                {
                    transparent = known.Transparent;
                    return _knownKey;
                }
                _knownSerial = 0;
                return 0;
            }

            int width = snapshot.Width, height = snapshot.Height;
            if (width <= 0 || height <= 0 || (long)width * height > snapshot.Pixels.Length)
            {
                return 0;
            }

            long key = LinuxCursorPixels.ShapeKey(serial, snapshot.Pixels, width, height, snapshot.HotspotX, snapshot.HotspotY);
            if (!_shapes.TryGetValue(key, out var cached))
            {
                var bgra = LinuxCursorPixels.ToBgra(snapshot.Pixels, width, height);
                var image = new CursorShapeImage(
                    width, height,
                    Math.Clamp(snapshot.HotspotX, 0, width - 1),
                    Math.Clamp(snapshot.HotspotY, 0, height - 1),
                    bgra);
                cached = new CachedShape(image, LinuxCursorPixels.IsFullyTransparent(bgra));
                Add(key, cached);
            }
            if (serial != 0)
            {
                _knownSerial = serial;
                _knownKey = key;
            }
            transparent = cached.Transparent;
            return key;
        }
    }

    private void Add(long key, CachedShape shape)
    {
        _shapes[key] = shape;
        _order.Enqueue(key);
        while (_order.Count > MaxCachedShapes && _order.TryDequeue(out long oldest))
        {
            _shapes.Remove(oldest);
            if (oldest == _knownKey) _knownSerial = 0;
        }
    }

    private sealed record CachedShape(CursorShapeImage Image, bool Transparent);
}

/// <summary>XFixes 光标像素的换算（纯函数）。</summary>
public static class LinuxCursorPixels
{
    /// <summary>内容哈希 key 的标志位：serial 只有 32 位，带这一位的 key 不会与 serial 冲突，也不会为 0。</summary>
    public const long ContentKeyFlag = 1L << 32;

    /// <summary>
    /// XFixesCursorImage.pixels（每像素一个 unsigned long，低 32 位为预乘 alpha 的 ARGB，高 32 位可能是符号扩展）→
    /// 紧凑 BGRA（非预乘 alpha）。
    /// </summary>
    public static byte[] ToBgra(ReadOnlySpan<ulong> pixels, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), Tr("光标尺寸必须为正数。", "The cursor size must be positive."));
        }
        int count = checked(width * height);
        if (pixels.Length < count)
        {
            throw new ArgumentException(Tr("光标像素数据长度不足。", "The cursor pixel data is too short."), nameof(pixels));
        }
        var bgra = new byte[count * 4];
        for (int i = 0; i < count; i++)
        {
            uint argb = unchecked((uint)pixels[i]);
            int o = i * 4;
            bgra[o] = (byte)argb;               // B
            bgra[o + 1] = (byte)(argb >> 8);    // G
            bgra[o + 2] = (byte)(argb >> 16);   // R
            bgra[o + 3] = (byte)(argb >> 24);   // A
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

    /// <summary>
    /// 形状标识：cursor_serial（取低 32 位）非 0 时直接用它；为 0 时用尺寸、热点与像素（低 32 位）的 FNV-1a 哈希加上 <see cref="ContentKeyFlag"/>。
    /// 结果总是大于 0。
    /// </summary>
    public static long ShapeKey(ulong serial, ReadOnlySpan<ulong> pixels, int width, int height, int hotspotX, int hotspotY)
    {
        serial &= 0xFFFF_FFFF;
        if (serial != 0) return (long)serial;

        uint hash = 2166136261;
        void Mix(uint value)
        {
            for (int shift = 0; shift < 32; shift += 8)
            {
                hash ^= (value >> shift) & 0xFF;
                hash *= 16777619;
            }
        }

        Mix((uint)width);
        Mix((uint)height);
        Mix((uint)hotspotX);
        Mix((uint)hotspotY);
        int count = (int)Math.Min(pixels.Length, Math.Max(0L, (long)width * height));
        for (int i = 0; i < count; i++)
        {
            Mix(unchecked((uint)pixels[i]));
        }
        return ContentKeyFlag | hash;
    }
}

/// <summary>X11 工作线程上读取一次光标的结果：服务器 / 库不支持 XFIXES，或快照（失败时为 null）。</summary>
internal readonly record struct XFixesReadResult(bool Unsupported, XFixesCursorSnapshot? Snapshot);

/// <summary>在 X11Worker 的线程上调用 XFixesGetCursorImage，并把结果复制到托管内存。</summary>
[SupportedOSPlatform("linux")]
internal static unsafe class XFixesCursorReader
{
    /// <summary>复制像素的上限（512×512）；更大的视为异常数据。</summary>
    public const int MaxPixels = 512 * 512;

    /// <param name="knownSerial">形状已缓存的 serial：与本次相同（且不为 0）时省略像素。</param>
    public static XFixesReadResult Read(X11Connection connection, ulong knownSerial)
    {
        if (!connection.HasXFixesCursorImage) return new XFixesReadResult(true, null);

        X11Native.ClearError();
        XFixesCursorImage* image = XFixesNative.GetCursorImage(connection.Display);
        if (image == null) return new XFixesReadResult(false, null);
        try
        {
            if (X11Native.LastError != 0) return new XFixesReadResult(false, null);
            int width = image->width, height = image->height;
            ulong serial = (ulong)image->cursor_serial & 0xFFFF_FFFF;
            ulong[]? pixels = null;
            if (serial == 0 || serial != knownSerial)
            {
                long count = (long)width * height;
                if (width > 0 && height > 0 && count <= MaxPixels && image->pixels != IntPtr.Zero)
                {
                    pixels = new ulong[count];
                    var source = (nuint*)image->pixels;
                    for (int i = 0; i < pixels.Length; i++)
                    {
                        pixels[i] = source[i];
                    }
                }
                else
                {
                    pixels = [];
                }
            }
            return new XFixesReadResult(false, new XFixesCursorSnapshot(image->x, image->y, width, height, image->xhot, image->yhot, serial, pixels));
        }
        finally
        {
            X11Native.Free(image);
        }
    }
}
