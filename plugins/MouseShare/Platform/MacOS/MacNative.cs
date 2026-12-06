// =====================================================================================
// macOS 系统框架绑定：
//   - CoreGraphics：显示器（CGGetActiveDisplayList / CGDisplayBounds / CGDisplayCopyDisplayMode）、
//     事件监听（CGEventTapCreate）、事件注入（CGEventCreate* / CGEventPost）、光标（CGWarpMouseCursorPosition、
//     CGAssociateMouseAndMouseCursorPosition、CGDisplayHideCursor）；
//   - CoreFoundation：运行循环（CFRunLoop*、CFMachPortCreateRunLoopSource）、CFString / CFUUID / CFDictionary；
//   - ApplicationServices：辅助功能权限（AXIsProcessTrustedWithOptions）、显示器 UUID（ColorSync，经伞框架再导出）。
// 约定：
//   - 只在 macOS 上调用（[SupportedOSPlatform("macos")]）；Windows / Linux 上的单元测试不会加载这里的任何框架。
//   - 参数全部可直接传递（blittable）：C 的 bool / Boolean 用 byte，boolean_t 用 int，CGFloat 用 double（64 位），
//     CFIndex / size_t 用 nint / nuint，回调用 [UnmanagedCallersOnly] 函数指针（以 IntPtr 传入）。
//   - 导出的全局常量（kCFRunLoopCommonModes、kCFBooleanTrue、kAXTrustedCheckOptionPrompt、字典回调表）与可选函数
//     （CGDisplayCreateUUIDFromDisplayID、后台隐藏光标用的 CGS 私有接口）用 NativeLibrary 读取；
//     IsAvailable 首次访问时探测框架能否加载，失败时各组件降级为不可用，不抛异常。
// =====================================================================================

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace MouseShare.Platform.MacOS;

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

/// <summary>CGRect（origin + size）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CGRect
{
    public double X;
    public double Y;
    public double Width;
    public double Height;
}

/// <summary>CFRunLoopSourceContext（version 0）。</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CFRunLoopSourceContext
{
    public nint Version;
    public IntPtr Info;
    public IntPtr Retain;
    public IntPtr Release;
    public IntPtr CopyDescription;
    public IntPtr Equal;
    public IntPtr Hash;
    public IntPtr Schedule;
    public IntPtr Cancel;
    public IntPtr Perform;
}

[SupportedOSPlatform("macos")]
internal static unsafe class MacNative
{
    public const string CoreGraphicsLib = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    public const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    public const string ApplicationServicesLib = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
    private const string ColorSyncLib = "/System/Library/Frameworks/ColorSync.framework/ColorSync";
    private const string SkyLightLib = "/System/Library/PrivateFrameworks/SkyLight.framework/SkyLight";

    // CGEventTapLocation / CGEventTapPlacement / CGEventTapOptions
    public const uint HidEventTap = 0;
    public const uint SessionEventTap = 1;
    public const uint HeadInsertEventTap = 0;
    public const uint TapOptionDefault = 0;

    // CGEventSourceStateID
    public const int SourceStateHidSystem = 1;

    // CGScrollEventUnit
    public const uint ScrollUnitLine = 1;

    public const uint StringEncodingUtf8 = 0x08000100;

    // ---------------- CoreGraphics：显示器与光标 ----------------

    [DllImport(CoreGraphicsLib)]
    public static extern int CGGetActiveDisplayList(uint maxDisplays, uint* activeDisplays, uint* displayCount);

    [DllImport(CoreGraphicsLib)]
    public static extern CGRect CGDisplayBounds(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern nuint CGDisplayPixelsWide(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern nuint CGDisplayPixelsHigh(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern IntPtr CGDisplayCopyDisplayMode(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern nuint CGDisplayModeGetPixelWidth(IntPtr mode);

    [DllImport(CoreGraphicsLib)]
    public static extern nuint CGDisplayModeGetPixelHeight(IntPtr mode);

    [DllImport(CoreGraphicsLib)]
    public static extern void CGDisplayModeRelease(IntPtr mode);

    [DllImport(CoreGraphicsLib)]
    public static extern uint CGDisplayMirrorsDisplay(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern int CGDisplayIsMain(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern int CGDisplayIsBuiltin(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern uint CGMainDisplayID();

    [DllImport(CoreGraphicsLib)]
    public static extern int CGDisplayHideCursor(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern int CGDisplayShowCursor(uint display);

    [DllImport(CoreGraphicsLib)]
    public static extern int CGWarpMouseCursorPosition(CGPoint newCursorPosition);

    [DllImport(CoreGraphicsLib)]
    public static extern int CGAssociateMouseAndMouseCursorPosition(int connected);

    // ---------------- CoreGraphics：事件 ----------------

    [DllImport(CoreGraphicsLib)]
    public static extern IntPtr CGEventTapCreate(uint tap, uint place, uint options, ulong eventsOfInterest, IntPtr callback, IntPtr userInfo);

    [DllImport(CoreGraphicsLib)]
    public static extern void CGEventTapEnable(IntPtr tap, byte enable);

    [DllImport(CoreGraphicsLib)]
    public static extern byte CGEventTapIsEnabled(IntPtr tap);

    [DllImport(CoreGraphicsLib)]
    public static extern long CGEventGetIntegerValueField(IntPtr ev, uint field);

    [DllImport(CoreGraphicsLib)]
    public static extern double CGEventGetDoubleValueField(IntPtr ev, uint field);

    [DllImport(CoreGraphicsLib)]
    public static extern void CGEventSetIntegerValueField(IntPtr ev, uint field, long value);

    [DllImport(CoreGraphicsLib)]
    public static extern CGPoint CGEventGetLocation(IntPtr ev);

    [DllImport(CoreGraphicsLib)]
    public static extern ulong CGEventGetFlags(IntPtr ev);

    [DllImport(CoreGraphicsLib)]
    public static extern void CGEventSetFlags(IntPtr ev, ulong flags);

    [DllImport(CoreGraphicsLib)]
    public static extern IntPtr CGEventCreate(IntPtr source);

    [DllImport(CoreGraphicsLib)]
    public static extern IntPtr CGEventCreateMouseEvent(IntPtr source, uint mouseType, CGPoint mouseCursorPosition, uint mouseButton);

    [DllImport(CoreGraphicsLib)]
    public static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort virtualKey, byte keyDown);

    /// <summary>非变参版本（变参函数在 Apple arm64 上不能用普通 P/Invoke 调用），macOS 10.13+。</summary>
    [DllImport(CoreGraphicsLib)]
    public static extern IntPtr CGEventCreateScrollWheelEvent2(IntPtr source, uint units, uint wheelCount, int wheel1, int wheel2, int wheel3);

    [DllImport(CoreGraphicsLib)]
    public static extern void CGEventPost(uint tap, IntPtr ev);

    [DllImport(CoreGraphicsLib)]
    public static extern IntPtr CGEventSourceCreate(int stateId);

    [DllImport(CoreGraphicsLib)]
    public static extern void CGEventSourceSetUserData(IntPtr source, long userData);

    [DllImport(CoreGraphicsLib)]
    public static extern void CGEventSourceSetLocalEventsSuppressionInterval(IntPtr source, double seconds);

    [DllImport(CoreGraphicsLib)]
    public static extern ulong CGEventSourceFlagsState(int stateId);

    // ---------------- CoreFoundation ----------------

    [DllImport(CoreFoundationLib)]
    public static extern void CFRelease(IntPtr cf);

    [DllImport(CoreFoundationLib)]
    public static extern IntPtr CFRetain(IntPtr cf);

    [DllImport(CoreFoundationLib)]
    public static extern IntPtr CFRunLoopGetCurrent();

    [DllImport(CoreFoundationLib)]
    public static extern void CFRunLoopRun();

    [DllImport(CoreFoundationLib)]
    public static extern void CFRunLoopStop(IntPtr runLoop);

    [DllImport(CoreFoundationLib)]
    public static extern void CFRunLoopWakeUp(IntPtr runLoop);

    [DllImport(CoreFoundationLib)]
    public static extern void CFRunLoopAddSource(IntPtr runLoop, IntPtr source, IntPtr mode);

    [DllImport(CoreFoundationLib)]
    public static extern void CFRunLoopRemoveSource(IntPtr runLoop, IntPtr source, IntPtr mode);

    [DllImport(CoreFoundationLib)]
    public static extern IntPtr CFRunLoopSourceCreate(IntPtr allocator, nint order, CFRunLoopSourceContext* context);

    [DllImport(CoreFoundationLib)]
    public static extern void CFRunLoopSourceSignal(IntPtr source);

    [DllImport(CoreFoundationLib)]
    public static extern void CFRunLoopSourceInvalidate(IntPtr source);

    [DllImport(CoreFoundationLib)]
    public static extern IntPtr CFMachPortCreateRunLoopSource(IntPtr allocator, IntPtr port, nint order);

    [DllImport(CoreFoundationLib)]
    public static extern void CFMachPortInvalidate(IntPtr port);

    [DllImport(CoreFoundationLib)]
    private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, byte* cStr, uint encoding);

    [DllImport(CoreFoundationLib)]
    private static extern byte CFStringGetCString(IntPtr str, byte* buffer, nint bufferSize, uint encoding);

    [DllImport(CoreFoundationLib)]
    private static extern IntPtr CFUUIDCreateString(IntPtr allocator, IntPtr uuid);

    [DllImport(CoreFoundationLib)]
    private static extern IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr* keys, IntPtr* values, nint numValues, IntPtr keyCallBacks, IntPtr valueCallBacks);

    // ---------------- ApplicationServices ----------------

    [DllImport(ApplicationServicesLib)]
    public static extern byte AXIsProcessTrusted();

    [DllImport(ApplicationServicesLib)]
    private static extern byte AXIsProcessTrustedWithOptions(IntPtr options);

    // ---------------- 全局常量与可选函数 ----------------

    private sealed class Globals
    {
        public IntPtr CommonModes;
        public IntPtr BooleanTrue;
        public IntPtr DictKeyCallBacks;
        public IntPtr DictValueCallBacks;
        public IntPtr AxTrustedPrompt;
        public delegate* unmanaged<uint, IntPtr> CreateDisplayUuid;
        public delegate* unmanaged<int> DefaultConnection;
        public delegate* unmanaged<int, int, IntPtr, IntPtr, int> SetConnectionProperty;
    }

    private static readonly Lazy<Globals?> s_globals = new(LoadGlobals);
    private static string? s_loadError;
    private static int s_backgroundCursor; // 0 未尝试，1 成功，-1 失败

    /// <summary>系统框架能否加载（首次访问时探测）。为 false 时各组件降级为不可用。</summary>
    public static bool IsAvailable => s_globals.Value is not null;

    /// <summary>框架加载失败的原因（诊断与界面提示）。</summary>
    public static string? LoadError
    {
        get
        {
            _ = s_globals.Value;
            return s_loadError;
        }
    }

    /// <summary>kCFRunLoopCommonModes。</summary>
    public static IntPtr RunLoopCommonModes => s_globals.Value?.CommonModes ?? IntPtr.Zero;

    private static Globals? LoadGlobals()
    {
        try
        {
            if (!NativeLibrary.TryLoad(CoreFoundationLib, out var cf))
            {
                s_loadError = Tr("无法加载 CoreFoundation", "Can't load CoreFoundation");
                return null;
            }
            if (!NativeLibrary.TryLoad(CoreGraphicsLib, out var cg))
            {
                s_loadError = Tr("无法加载 CoreGraphics", "Can't load CoreGraphics");
                return null;
            }
            // 事件监听与注入的关键函数必须存在
            foreach (var name in new[] { "CGEventTapCreate", "CGEventPost", "CGEventCreateScrollWheelEvent2", "CGGetActiveDisplayList" })
            {
                if (!NativeLibrary.TryGetExport(cg, name, out _))
                {
                    s_loadError = Tr($"CoreGraphics 缺少 {name}", $"CoreGraphics is missing {name}");
                    return null;
                }
            }

            var g = new Globals
            {
                CommonModes = ReadPointer(cf, "kCFRunLoopCommonModes"),
                BooleanTrue = ReadPointer(cf, "kCFBooleanTrue"),
                DictKeyCallBacks = NativeLibrary.TryGetExport(cf, "kCFTypeDictionaryKeyCallBacks", out var k) ? k : IntPtr.Zero,
                DictValueCallBacks = NativeLibrary.TryGetExport(cf, "kCFTypeDictionaryValueCallBacks", out var v) ? v : IntPtr.Zero
            };
            if (g.CommonModes == IntPtr.Zero)
            {
                s_loadError = Tr("CoreFoundation 缺少 kCFRunLoopCommonModes", "CoreFoundation is missing kCFRunLoopCommonModes");
                return null;
            }

            if (NativeLibrary.TryLoad(ApplicationServicesLib, out var appServices))
            {
                g.AxTrustedPrompt = ReadPointer(appServices, "kAXTrustedCheckOptionPrompt");
            }

            // CGDisplayCreateUUIDFromDisplayID 声明在 ColorSync 中（也经 ApplicationServices 再导出）
            foreach (var lib in new[] { ColorSyncLib, ApplicationServicesLib, CoreGraphicsLib })
            {
                if (NativeLibrary.TryLoad(lib, out var h) && NativeLibrary.TryGetExport(h, "CGDisplayCreateUUIDFromDisplayID", out var fn))
                {
                    g.CreateDisplayUuid = (delegate* unmanaged<uint, IntPtr>)fn;
                    break;
                }
            }

            // 后台程序隐藏光标所需的私有接口（Synergy / Barrier 同样使用）；找不到时光标保持可见，但仍固定在停放点
            foreach (var lib in new[] { CoreGraphicsLib, SkyLightLib })
            {
                if (NativeLibrary.TryLoad(lib, out var h)
                    && NativeLibrary.TryGetExport(h, "_CGSDefaultConnection", out var conn)
                    && NativeLibrary.TryGetExport(h, "CGSSetConnectionProperty", out var setProp))
                {
                    g.DefaultConnection = (delegate* unmanaged<int>)conn;
                    g.SetConnectionProperty = (delegate* unmanaged<int, int, IntPtr, IntPtr, int>)setProp;
                    break;
                }
            }
            return g;
        }
        catch (Exception ex)
        {
            s_loadError = ex.Message;
            return null;
        }
    }

    private static IntPtr ReadPointer(IntPtr library, string symbol) =>
        NativeLibrary.TryGetExport(library, symbol, out var address) && address != IntPtr.Zero ? Marshal.ReadIntPtr(address) : IntPtr.Zero;

    // ---------------- 辅助函数 ----------------

    /// <summary>CFString → string；失败时返回 null。不释放传入的对象。</summary>
    public static string? ToManagedString(IntPtr cfString)
    {
        if (cfString == IntPtr.Zero) return null;
        const int size = 512;
        byte* buffer = stackalloc byte[size];
        if (CFStringGetCString(cfString, buffer, size, StringEncodingUtf8) == 0) return null;
        return Marshal.PtrToStringUTF8((IntPtr)buffer);
    }

    /// <summary>创建 CFString（调用方负责 CFRelease）。</summary>
    public static IntPtr CreateCFString(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value + "\0");
        fixed (byte* p = bytes) return CFStringCreateWithCString(IntPtr.Zero, p, StringEncodingUtf8);
    }

    /// <summary>显示器 UUID（跨次启动稳定）；拿不到时返回 null。</summary>
    public static string? DisplayUuid(uint displayId)
    {
        var g = s_globals.Value;
        if (g is null || g.CreateDisplayUuid == null) return null;
        var uuid = g.CreateDisplayUuid(displayId);
        if (uuid == IntPtr.Zero) return null;
        try
        {
            var str = CFUUIDCreateString(IntPtr.Zero, uuid);
            if (str == IntPtr.Zero) return null;
            try
            {
                return ToManagedString(str);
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

    /// <summary>主显示器高度（点），用于 CoreGraphics（左上原点）与 Cocoa（左下原点）坐标互换。</summary>
    public static double MainDisplayHeight() => CGDisplayBounds(CGMainDisplayID()).Height;

    /// <summary>
    /// 允许本进程在后台（不是前台程序时）隐藏光标：CGSSetConnectionProperty(连接, 连接, "SetsCursorInBackground", true)。
    /// 只尝试一次；不支持时返回 false（此时 CGDisplayHideCursor 对后台进程无效，光标保持可见）。
    /// </summary>
    public static bool EnableBackgroundCursor()
    {
        if (s_backgroundCursor != 0) return s_backgroundCursor > 0;
        s_backgroundCursor = -1;
        var g = s_globals.Value;
        if (g is null || g.DefaultConnection == null || g.SetConnectionProperty == null || g.BooleanTrue == IntPtr.Zero) return false;
        var key = CreateCFString("SetsCursorInBackground");
        if (key == IntPtr.Zero) return false;
        try
        {
            int cid = g.DefaultConnection();
            if (g.SetConnectionProperty(cid, cid, key, g.BooleanTrue) == 0) s_backgroundCursor = 1;
        }
        finally
        {
            CFRelease(key);
        }
        return s_backgroundCursor > 0;
    }

    /// <summary>
    /// AXIsProcessTrustedWithOptions({kAXTrustedCheckOptionPrompt: true})：未授权时弹出系统提示，
    /// 并把程序加入“辅助功能”列表（用户只需打开开关）。返回当前是否已授权；无法调用时返回 null。
    /// </summary>
    public static bool? PromptAccessibility()
    {
        var g = s_globals.Value;
        if (g is null || g.AxTrustedPrompt == IntPtr.Zero || g.BooleanTrue == IntPtr.Zero
            || g.DictKeyCallBacks == IntPtr.Zero || g.DictValueCallBacks == IntPtr.Zero)
        {
            return null;
        }
        IntPtr key = g.AxTrustedPrompt, value = g.BooleanTrue;
        var dict = CFDictionaryCreate(IntPtr.Zero, &key, &value, 1, g.DictKeyCallBacks, g.DictValueCallBacks);
        if (dict == IntPtr.Zero) return null;
        try
        {
            return AXIsProcessTrustedWithOptions(dict) != 0;
        }
        finally
        {
            CFRelease(dict);
        }
    }
}
