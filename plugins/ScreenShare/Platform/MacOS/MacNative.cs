// ============================================================================================
// macOS 系统框架绑定（只在 macOS 上调用，[SupportedOSPlatform("macos")]）：
//   - CoreGraphics：显示器（CGGetActiveDisplayList / CGDisplayBounds / CGDisplayPixelsWide / High / CGMainDisplayID、
//     显示模式的像素尺寸）、事件注入（CGEventCreate* / CGEventPost）、屏幕录制权限（CGPreflight / CGRequestScreenCaptureAccess）、
//     光标（CGEventCreate(NULL) + CGEventGetLocation 取位置、CGCursorIsVisible 取可见性、CGBitmapContext 把光标图像画成 BGRA）；
//   - CoreFoundation：CFRelease、CFUUID / CFString；
//   - ApplicationServices：辅助功能权限（AXIsProcessTrusted）；
//   - VideoToolbox：VTIsHardwareDecodeSupported（确认能否硬解 H.265）；
//   - ColorSync：CGDisplayCreateUUIDFromDisplayID（跨次启动稳定的显示器标识）。
// 约定：
//   - 参数全部可直接传递（blittable）：C 的 bool / Boolean 用 byte，CGFloat 用 double（64 位），size_t 用 nuint；
//     滚轮用非变参的 CGEventCreateScrollWheelEvent2（变参函数在 Apple arm64 上不能用普通 P/Invoke 调用）。
//   - 首次访问 IsAvailable 时用 NativeLibrary 探测框架与必需的导出函数；失败时 IsAvailable 为 false，各组件降级为“不支持”，不抛异常。
//     系统版本相关的可选函数（权限查询、硬解查询、显示器 UUID）按导出地址调用，找不到时返回 null。
//   - Windows / Linux 上（包括单元测试）不会加载这里的任何框架。
// ============================================================================================

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.MacOS;

/// <summary>CGPoint（全局点坐标，CGFloat 为 double）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CGPoint
{
    public double X;
    public double Y;

    public CGPoint(double x, double y)
    {
        X = x;
        Y = y;
    }
}

/// <summary>CGSize（宽高，CGFloat 为 double；NSSize 与之相同）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CGSize
{
    public double Width;
    public double Height;
}

/// <summary>CGRect（origin + size，单位为点；NSRect 与之相同）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CGRect
{
    public double X;
    public double Y;
    public double Width;
    public double Height;

    public CGRect(double x, double y, double width, double height)
    {
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }
}

[SupportedOSPlatform("macos")]
internal static unsafe class MacNative
{
    public const string CoreGraphicsLib = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    public const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    public const string ApplicationServicesLib = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    public const string VideoToolboxLib = "/System/Library/Frameworks/VideoToolbox.framework/VideoToolbox";
    private const string ColorSyncLib = "/System/Library/Frameworks/ColorSync.framework/ColorSync";

    /// <summary>CGEventTapLocation：kCGHIDEventTap。</summary>
    public const uint HidEventTap = 0;

    /// <summary>CGEventSourceStateID：kCGEventSourceStateHIDSystemState。</summary>
    public const int SourceStateHidSystem = 1;

    /// <summary>CFStringEncoding：kCFStringEncodingUTF8。</summary>
    private const uint StringEncodingUtf8 = 0x08000100;

    // ---------------- CoreGraphics：显示器 ----------------

    [DllImport(CoreGraphicsLib)]
    public static extern int CGGetActiveDisplayList(uint maxDisplays, uint* activeDisplays, uint* displayCount);

    [DllImport(CoreGraphicsLib)]
    public static extern CGRect CGDisplayBounds(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern nuint CGDisplayPixelsWide(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern nuint CGDisplayPixelsHigh(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern uint CGMainDisplayID();

    [DllImport(CoreGraphicsLib)]
    public static extern int CGDisplayIsActive(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern uint CGDisplayMirrorsDisplay(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern uint CGDisplayVendorNumber(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern uint CGDisplayModelNumber(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern uint CGDisplaySerialNumber(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern IntPtr CGDisplayCopyDisplayMode(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern nuint CGDisplayModeGetPixelWidth(IntPtr mode);

    [DllImport(CoreGraphicsLib)]
    public static extern nuint CGDisplayModeGetPixelHeight(IntPtr mode);

    [DllImport(CoreGraphicsLib)]
    public static extern void CGDisplayModeRelease(IntPtr mode);

    // ---------------- CoreGraphics：事件 ----------------

    [DllImport(CoreGraphicsLib)]
    public static extern IntPtr CGEventSourceCreate(int stateId);

    [DllImport(CoreGraphicsLib)]
    public static extern void CGEventSourceSetLocalEventsSuppressionInterval(IntPtr source, double seconds);

    [DllImport(CoreGraphicsLib)]
    public static extern ulong CGEventSourceFlagsState(int stateId);

    [DllImport(CoreGraphicsLib)]
    public static extern IntPtr CGEventCreate(IntPtr source);

    [DllImport(CoreGraphicsLib)]
    public static extern CGPoint CGEventGetLocation(IntPtr ev);

    [DllImport(CoreGraphicsLib)]
    public static extern IntPtr CGEventCreateMouseEvent(IntPtr source, uint mouseType, CGPoint mouseCursorPosition, uint mouseButton);

    [DllImport(CoreGraphicsLib)]
    public static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort virtualKey, byte keyDown);

    /// <summary>非变参版本（macOS 10.13+）。</summary>
    [DllImport(CoreGraphicsLib)]
    public static extern IntPtr CGEventCreateScrollWheelEvent2(IntPtr source, uint units, uint wheelCount, int wheel1, int wheel2, int wheel3);

    [DllImport(CoreGraphicsLib)]
    public static extern void CGEventSetIntegerValueField(IntPtr ev, uint field, long value);

    [DllImport(CoreGraphicsLib)]
    public static extern void CGEventSetFlags(IntPtr ev, ulong flags);

    [DllImport(CoreGraphicsLib)]
    public static extern void CGEventPost(uint tap, IntPtr ev);

    // ---------------- CoreGraphics：位图（光标形状） ----------------
    // 签名按 CGColorSpace.h / CGBitmapContext.h / CGContext.h / CGImage.h：size_t → nuint，CGBitmapInfo（uint32_t）→ uint，
    // CGInterpolationQuality（int32_t 枚举）→ int，CGRect 按值传递（4 个 CGFloat）。

    [DllImport(CoreGraphicsLib)]
    public static extern IntPtr CGColorSpaceCreateDeviceRGB();

    [DllImport(CoreGraphicsLib)]
    public static extern void CGColorSpaceRelease(IntPtr space);

    [DllImport(CoreGraphicsLib)]
    public static extern IntPtr CGBitmapContextCreate(void* data, nuint width, nuint height, nuint bitsPerComponent, nuint bytesPerRow, IntPtr space, uint bitmapInfo);

    [DllImport(CoreGraphicsLib)]
    public static extern void CGContextSetInterpolationQuality(IntPtr context, int quality);

    [DllImport(CoreGraphicsLib)]
    public static extern void CGContextDrawImage(IntPtr context, CGRect rect, IntPtr image);

    [DllImport(CoreGraphicsLib)]
    public static extern void CGContextRelease(IntPtr context);

    [DllImport(CoreGraphicsLib)]
    public static extern nuint CGImageGetWidth(IntPtr image);

    [DllImport(CoreGraphicsLib)]
    public static extern nuint CGImageGetHeight(IntPtr image);

    // ---------------- CoreFoundation ----------------

    [DllImport(CoreFoundationLib)]
    public static extern void CFRelease(IntPtr cf);

    [DllImport(CoreFoundationLib)]
    private static extern IntPtr CFUUIDCreateString(IntPtr allocator, IntPtr uuid);

    [DllImport(CoreFoundationLib)]
    private static extern byte CFStringGetCString(IntPtr str, byte* buffer, nint bufferSize, uint encoding);

    // ---------------- 框架探测与可选函数 ----------------

    private sealed class Loaded
    {
        public delegate* unmanaged<byte> PreflightScreenCapture;
        public delegate* unmanaged<byte> RequestScreenCapture;
        public delegate* unmanaged<byte> AxIsProcessTrusted;
        public delegate* unmanaged<uint, byte> VtIsHardwareDecodeSupported;
        public delegate* unmanaged<uint, IntPtr> CreateDisplayUuid;

        /// <summary>CGCursorIsVisible（CGRemoteOperation.h，boolean_t 为 32 位整数；10.9 起标为过时但仍导出）。</summary>
        public delegate* unmanaged<int> CursorIsVisible;
    }

    private static readonly Lazy<Loaded?> s_loaded = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);
    private static string? s_loadError;

    /// <summary>CoreGraphics / CoreFoundation 能否加载且有必需的函数（首次访问时探测）。为 false 时显示器枚举与注入都不可用。</summary>
    public static bool IsAvailable => s_loaded.Value is not null;

    /// <summary>加载失败的原因（界面提示用）。</summary>
    public static string? LoadError
    {
        get
        {
            _ = s_loaded.Value;
            return s_loadError;
        }
    }

    private static Loaded? Load()
    {
        try
        {
            if (!NativeLibrary.TryLoad(CoreFoundationLib, out var cf) || !NativeLibrary.TryGetExport(cf, "CFRelease", out _))
            {
                s_loadError = "CoreFoundation";
                return null;
            }
            if (!NativeLibrary.TryLoad(CoreGraphicsLib, out var cg))
            {
                s_loadError = "CoreGraphics";
                return null;
            }
            foreach (var name in new[]
                     {
                         "CGGetActiveDisplayList", "CGDisplayBounds", "CGDisplayPixelsWide", "CGMainDisplayID",
                         "CGEventSourceCreate", "CGEventCreateMouseEvent", "CGEventCreateKeyboardEvent",
                         "CGEventCreateScrollWheelEvent2", "CGEventPost"
                     })
            {
                if (!NativeLibrary.TryGetExport(cg, name, out _))
                {
                    s_loadError = Tr($"CoreGraphics 缺少 {name}", $"CoreGraphics is missing {name}");
                    return null;
                }
            }

            var loaded = new Loaded();
            if (NativeLibrary.TryGetExport(cg, "CGPreflightScreenCaptureAccess", out var preflight))
            {
                loaded.PreflightScreenCapture = (delegate* unmanaged<byte>)preflight;
            }
            if (NativeLibrary.TryGetExport(cg, "CGRequestScreenCaptureAccess", out var request))
            {
                loaded.RequestScreenCapture = (delegate* unmanaged<byte>)request;
            }
            if (NativeLibrary.TryGetExport(cg, "CGCursorIsVisible", out var cursorVisible))
            {
                loaded.CursorIsVisible = (delegate* unmanaged<int>)cursorVisible;
            }
            if (NativeLibrary.TryLoad(ApplicationServicesLib, out var appServices)
                && NativeLibrary.TryGetExport(appServices, "AXIsProcessTrusted", out var trusted))
            {
                loaded.AxIsProcessTrusted = (delegate* unmanaged<byte>)trusted;
            }
            if (NativeLibrary.TryLoad(VideoToolboxLib, out var vt)
                && NativeLibrary.TryGetExport(vt, "VTIsHardwareDecodeSupported", out var hwDecode))
            {
                loaded.VtIsHardwareDecodeSupported = (delegate* unmanaged<uint, byte>)hwDecode;
            }
            // CGDisplayCreateUUIDFromDisplayID 声明在 ColorSync 中（也经 ApplicationServices / CoreGraphics 再导出）
            foreach (var lib in new[] { ColorSyncLib, ApplicationServicesLib, CoreGraphicsLib })
            {
                if (NativeLibrary.TryLoad(lib, out var handle) && NativeLibrary.TryGetExport(handle, "CGDisplayCreateUUIDFromDisplayID", out var fn))
                {
                    loaded.CreateDisplayUuid = (delegate* unmanaged<uint, IntPtr>)fn;
                    break;
                }
            }
            return loaded;
        }
        catch (Exception ex)
        {
            s_loadError = ex.Message;
            return null;
        }
    }

    /// <summary>CGPreflightScreenCaptureAccess（macOS 10.15+）；函数不存在或框架不可用时返回 null。</summary>
    public static bool? PreflightScreenCaptureAccess()
    {
        var loaded = s_loaded.Value;
        if (loaded is null || loaded.PreflightScreenCapture == null) return null;
        return loaded.PreflightScreenCapture() != 0;
    }

    /// <summary>CGRequestScreenCaptureAccess：未授权时弹出系统授权框（每个程序只弹一次），并把程序加入“屏幕录制”列表。</summary>
    public static bool? RequestScreenCaptureAccess()
    {
        var loaded = s_loaded.Value;
        if (loaded is null || loaded.RequestScreenCapture == null) return null;
        return loaded.RequestScreenCapture() != 0;
    }

    /// <summary>AXIsProcessTrusted；无法调用时返回 null。</summary>
    public static bool? IsProcessTrusted()
    {
        var loaded = s_loaded.Value;
        if (loaded is null || loaded.AxIsProcessTrusted == null) return null;
        return loaded.AxIsProcessTrusted() != 0;
    }

    /// <summary>VTIsHardwareDecodeSupported(codecType)（macOS 10.13+）；无法调用时返回 null。</summary>
    public static bool? IsHardwareDecodeSupported(uint codecType)
    {
        var loaded = s_loaded.Value;
        if (loaded is null || loaded.VtIsHardwareDecodeSupported == null) return null;
        return loaded.VtIsHardwareDecodeSupported(codecType) != 0;
    }

    /// <summary>显示器 UUID（跨次启动稳定）；拿不到时返回 null。</summary>
    public static string? DisplayUuid(uint displayId)
    {
        var loaded = s_loaded.Value;
        if (loaded is null || loaded.CreateDisplayUuid == null) return null;
        var uuid = loaded.CreateDisplayUuid(displayId);
        if (uuid == IntPtr.Zero) return null;
        try
        {
            var str = CFUUIDCreateString(IntPtr.Zero, uuid);
            if (str == IntPtr.Zero) return null;
            try
            {
                const int size = 128;
                byte* buffer = stackalloc byte[size];
                return CFStringGetCString(str, buffer, size, StringEncodingUtf8) != 0 ? Marshal.PtrToStringUTF8((IntPtr)buffer) : null;
            }
            finally
            {
                CFRelease(str);
            }
        }
        finally
        {
            CFRelease(uuid);
        }
    }

    /// <summary>当前光标位置（全局点）。</summary>
    public static CGPoint CurrentCursorLocation() => TryGetCursorLocation(out var point) ? point : default;

    /// <summary>当前光标位置（全局点：主屏左上角为原点，y 向下，与 CGDisplayBounds 同一坐标系）；CGEventCreate 失败时返回 false。</summary>
    public static bool TryGetCursorLocation(out CGPoint point)
    {
        point = default;
        var ev = CGEventCreate(IntPtr.Zero);
        if (ev == IntPtr.Zero) return false;
        try
        {
            point = CGEventGetLocation(ev);
            return double.IsFinite(point.X) && double.IsFinite(point.Y);
        }
        finally
        {
            CFRelease(ev);
        }
    }

    /// <summary>CGCursorIsVisible；函数不存在或框架不可用时返回 null（按可见处理）。</summary>
    public static bool? IsCursorVisible()
    {
        var loaded = s_loaded.Value;
        if (loaded is null || loaded.CursorIsVisible == null) return null;
        return loaded.CursorIsVisible() != 0;
    }
}
