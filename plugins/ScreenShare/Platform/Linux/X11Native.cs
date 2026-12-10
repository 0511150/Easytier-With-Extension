// =====================================================================================
// X11 系统库绑定：libX11（必需）、libXrandr（显示器）、libXtst（远控注入）；libXfixes（光标采样）见 XFixesNative.cs。
//   - 用 NativeLibrary.TryLoad + TryGetExport 取函数指针：缺少的库只让对应功能不可用，绝不抛 DllNotFoundException；
//   - 首次加载时先调用 XInitThreads（必须先于任何其他 Xlib 调用），再安装全进程的错误处理器：
//     协议错误（如查询已销毁的窗口、XGetImage 区域越界）只记录不退出；连接断开（I/O 错误）时标记该连接失效，
//     libX11 ≥ 1.7 上借 XSetIOErrorExitHandler 避免 Xlib 结束整个进程，随后由 X11Worker 关闭并重连。
//   - 每个 X11Worker 在自己的专用线程上使用自己的连接（XOpenDisplay），连接从不跨线程共用。
// 只在 Linux 上调用（[SupportedOSPlatform("linux")]）；Windows 上的单元测试不会加载这里的任何库。
// 结构体布局按 LP64（x86_64 / aarch64）：C 的 long / unsigned long / XID（Window、Atom 等）对应 nint / nuint。
// =====================================================================================

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using EasyTierExt.PluginKit.Setup;

namespace ScreenShare.Platform.Linux;

[SupportedOSPlatform("linux")]
internal static unsafe class X11Native
{
    public const string LibX11 = "libX11.so.6";
    public const string LibXrandr = "libXrandr.so.2";
    public const string LibXtst = "libXtst.so.6";

    public const int False = 0;
    public const int True = 1;
    public const int Success = 0;

    /// <summary>XWindowAttributes.map_state：已映射且所有祖先都已映射（真正可见）。</summary>
    public const int IsViewable = 2;

    /// <summary>XWindowAttributes.class：只接收输入、没有内容的窗口。</summary>
    public const int InputOnly = 2;

    public const int ZPixmap = 2;
    public const int MSBFirst = 1;

    public const nuint AnyPropertyType = 0;
    public const nuint XA_ATOM = 4;
    public const nuint XA_CARDINAL = 6;
    public const nuint XA_STRING = 31;
    public const nuint XA_WINDOW = 33;

    public const ushort RRConnected = 0;

    // ---------------- 结构体 ----------------

    [StructLayout(LayoutKind.Sequential)]
    public struct XErrorEvent
    {
        public int type;
        public IntPtr display;
        public nuint resourceid;
        public nuint serial;
        public byte error_code;
        public byte request_code;
        public byte minor_code;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XWindowAttributes
    {
        public int x, y;
        public int width, height;
        public int border_width;
        public int depth;
        public IntPtr visual;
        public nuint root;
        public int @class;
        public int bit_gravity;
        public int win_gravity;
        public int backing_store;
        public nuint backing_planes;
        public nuint backing_pixel;
        public int save_under;
        public nuint colormap;
        public int map_installed;
        public int map_state;
        public nint all_event_masks;
        public nint your_event_mask;
        public nint do_not_propagate_mask;
        public int override_redirect;
        public IntPtr screen;
    }

    /// <summary>XImage（含 f 函数表，释放时调用其中的 destroy_image）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct XImage
    {
        public int width, height;
        public int xoffset;
        public int format;
        public byte* data;
        public int byte_order;
        public int bitmap_unit;
        public int bitmap_bit_order;
        public int bitmap_pad;
        public int depth;
        public int bytes_per_line;
        public int bits_per_pixel;
        public nuint red_mask;
        public nuint green_mask;
        public nuint blue_mask;
        public IntPtr obdata;
        public IntPtr create_image;
        public IntPtr destroy_image;
        public IntPtr get_pixel;
        public IntPtr put_pixel;
        public IntPtr sub_image;
        public IntPtr add_pixel;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XRRMonitorInfo
    {
        public nuint name;
        public int primary;
        public int automatic;
        public int noutput;
        public int x;
        public int y;
        public int width;
        public int height;
        public int mwidth;
        public int mheight;
        public nuint* outputs;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XRRScreenResources
    {
        public nuint timestamp;
        public nuint configTimestamp;
        public int ncrtc;
        public nuint* crtcs;
        public int noutput;
        public nuint* outputs;
        public int nmode;
        public void* modes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XRRCrtcInfo
    {
        public nuint timestamp;
        public int x, y;
        public uint width, height;
        public nuint mode;
        public ushort rotation;
        public int noutput;
        public nuint* outputs;
        public ushort rotations;
        public int npossible;
        public nuint* possible;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XRROutputInfo
    {
        public nuint timestamp;
        public nuint crtc;
        public byte* name;
        public int nameLen;
        public nuint mm_width;
        public nuint mm_height;
        public ushort connection;
        public ushort subpixel_order;
        public int ncrtc;
        public nuint* crtcs;
        public int nclone;
        public nuint* clones;
        public int nmode;
        public int npreferred;
        public nuint* modes;
    }

    /// <summary>一个窗口属性的值：8 位格式在 <see cref="Bytes"/>，16 / 32 位格式在 <see cref="Items"/>（32 位项在内存中是 C long）。</summary>
    public readonly record struct PropertyValue(nuint Type, int Format, byte[] Bytes, ulong[] Items);

    // ---------------- 加载状态 ----------------

    private static readonly object Gate = new();
    private static readonly ConcurrentDictionary<IntPtr, byte> BrokenDisplays = new();
    private static volatile bool _attempted;
    private static bool _ready;
    private static int _errorCount;

    [ThreadStatic]
    private static int t_lastErrorCode;

    /// <summary>libXrandr 已加载（所需函数齐全）。</summary>
    public static bool HasXRandrLibrary { get; private set; }

    /// <summary>libXrandr 提供 XRRGetMonitors（RandR 1.5）。</summary>
    public static bool HasRandrMonitorsApi => HasXRandrLibrary && _xrrGetMonitors != null && _xrrFreeMonitors != null;

    /// <summary>libXtst 已加载。</summary>
    public static bool HasXTestLibrary { get; private set; }

    /// <summary>累计收到的 X 协议错误数（诊断用）。</summary>
    public static int ErrorCount => Volatile.Read(ref _errorCount);

    // ---------------- 函数指针 ----------------

    private static delegate* unmanaged<int> _xInitThreads;
    private static delegate* unmanaged<byte*, IntPtr> _xOpenDisplay;
    private static delegate* unmanaged<IntPtr, int> _xCloseDisplay;
    private static delegate* unmanaged<IntPtr, nuint> _xDefaultRootWindow;
    private static delegate* unmanaged<IntPtr, int> _xDefaultScreen;
    private static delegate* unmanaged<IntPtr, int> _xFlush;
    private static delegate* unmanaged<IntPtr, int, int> _xSync;
    private static delegate* unmanaged<void*, int> _xFree;
    private static delegate* unmanaged<IntPtr, IntPtr> _xSetErrorHandler;
    private static delegate* unmanaged<IntPtr, IntPtr> _xSetIOErrorHandler;
    private static delegate* unmanaged<IntPtr, IntPtr, IntPtr, void> _xSetIOErrorExitHandler; // libX11 ≥ 1.7，可选
    private static delegate* unmanaged<IntPtr, byte*, int, nuint> _xInternAtom;
    private static delegate* unmanaged<IntPtr, nuint, byte*> _xGetAtomName;
    private static delegate* unmanaged<IntPtr, nuint, nuint, nint, nint, int, nuint, nuint*, int*, nuint*, nuint*, byte**, int> _xGetWindowProperty;
    private static delegate* unmanaged<IntPtr, nuint, XWindowAttributes*, int> _xGetWindowAttributes;
    private static delegate* unmanaged<IntPtr, nuint, nuint, int, int, int*, int*, nuint*, int> _xTranslateCoordinates;
    private static delegate* unmanaged<IntPtr, nuint, nuint*, nuint*, nuint**, uint*, int> _xQueryTree;
    private static delegate* unmanaged<IntPtr, nuint, int, int, uint, uint, nuint, int, XImage*> _xGetImage;

    private static delegate* unmanaged<IntPtr, int*, int*, int> _xrrQueryExtension;
    private static delegate* unmanaged<IntPtr, int*, int*, int> _xrrQueryVersion;
    private static delegate* unmanaged<IntPtr, nuint, int, int*, XRRMonitorInfo*> _xrrGetMonitors; // 可选（1.5）
    private static delegate* unmanaged<XRRMonitorInfo*, void> _xrrFreeMonitors; // 可选（1.5）
    private static delegate* unmanaged<IntPtr, nuint, XRRScreenResources*> _xrrGetScreenResources;
    private static delegate* unmanaged<IntPtr, nuint, XRRScreenResources*> _xrrGetScreenResourcesCurrent; // 可选（1.3）
    private static delegate* unmanaged<XRRScreenResources*, void> _xrrFreeScreenResources;
    private static delegate* unmanaged<IntPtr, XRRScreenResources*, nuint, XRRCrtcInfo*> _xrrGetCrtcInfo;
    private static delegate* unmanaged<XRRCrtcInfo*, void> _xrrFreeCrtcInfo;
    private static delegate* unmanaged<IntPtr, XRRScreenResources*, nuint, XRROutputInfo*> _xrrGetOutputInfo;
    private static delegate* unmanaged<XRROutputInfo*, void> _xrrFreeOutputInfo;
    private static delegate* unmanaged<IntPtr, nuint, nuint> _xrrGetOutputPrimary; // 可选（1.3）

    private static delegate* unmanaged<IntPtr, int*, int*, int*, int*, int> _xTestQueryExtension;
    private static delegate* unmanaged<IntPtr, int, int, int, nuint, int> _xTestFakeMotionEvent;
    private static delegate* unmanaged<IntPtr, uint, int, nuint, int> _xTestFakeButtonEvent;
    private static delegate* unmanaged<IntPtr, uint, int, nuint, int> _xTestFakeKeyEvent;

    // ---------------- 加载 ----------------

    /// <summary>加载 libX11（并调用 XInitThreads、安装错误处理器）；可选库缺失不影响返回值。只尝试一次。</summary>
    public static bool EnsureLoaded()
    {
        if (_attempted) return _ready;
        lock (Gate)
        {
            if (!_attempted)
            {
                try
                {
                    _ready = LoadAll();
                }
                catch
                {
                    _ready = false;
                }
                _attempted = true;
            }
            return _ready;
        }
    }

    private static bool LoadAll()
    {
        var x11 = Open(LibX11, "libX11.so");
        if (x11 == IntPtr.Zero || !ResolveX11(x11)) return false;

        // 必须先于任何其他 Xlib 调用：之后各工作线程可以各自使用自己的连接
        _xInitThreads();
        _xSetErrorHandler((IntPtr)(delegate* unmanaged<IntPtr, XErrorEvent*, int>)&OnXError);
        _xSetIOErrorHandler((IntPtr)(delegate* unmanaged<IntPtr, int>)&OnXIOError);

        var xrandr = Open(LibXrandr, "libXrandr.so");
        HasXRandrLibrary = xrandr != IntPtr.Zero && ResolveXRandr(xrandr);

        var xtst = Open(LibXtst, "libXtst.so");
        HasXTestLibrary = xtst != IntPtr.Zero && ResolveXTest(xtst);
        return true;
    }

    private static IntPtr Open(string name, string fallback)
    {
        if (BundledNative.TryLoadLibrary(name, out var handle)) return handle;
        return BundledNative.TryLoadLibrary(fallback, out handle) ? handle : IntPtr.Zero;
    }

    private static IntPtr Req(IntPtr lib, string name, ref bool ok)
    {
        if (NativeLibrary.TryGetExport(lib, name, out var p) && p != IntPtr.Zero) return p;
        ok = false;
        return IntPtr.Zero;
    }

    private static IntPtr Opt(IntPtr lib, string name) =>
        NativeLibrary.TryGetExport(lib, name, out var p) ? p : IntPtr.Zero;

    private static bool ResolveX11(IntPtr l)
    {
        bool ok = true;
        _xInitThreads = (delegate* unmanaged<int>)Req(l, "XInitThreads", ref ok);
        _xOpenDisplay = (delegate* unmanaged<byte*, IntPtr>)Req(l, "XOpenDisplay", ref ok);
        _xCloseDisplay = (delegate* unmanaged<IntPtr, int>)Req(l, "XCloseDisplay", ref ok);
        _xDefaultRootWindow = (delegate* unmanaged<IntPtr, nuint>)Req(l, "XDefaultRootWindow", ref ok);
        _xDefaultScreen = (delegate* unmanaged<IntPtr, int>)Req(l, "XDefaultScreen", ref ok);
        _xFlush = (delegate* unmanaged<IntPtr, int>)Req(l, "XFlush", ref ok);
        _xSync = (delegate* unmanaged<IntPtr, int, int>)Req(l, "XSync", ref ok);
        _xFree = (delegate* unmanaged<void*, int>)Req(l, "XFree", ref ok);
        _xSetErrorHandler = (delegate* unmanaged<IntPtr, IntPtr>)Req(l, "XSetErrorHandler", ref ok);
        _xSetIOErrorHandler = (delegate* unmanaged<IntPtr, IntPtr>)Req(l, "XSetIOErrorHandler", ref ok);
        _xSetIOErrorExitHandler = (delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)Opt(l, "XSetIOErrorExitHandler");
        _xInternAtom = (delegate* unmanaged<IntPtr, byte*, int, nuint>)Req(l, "XInternAtom", ref ok);
        _xGetAtomName = (delegate* unmanaged<IntPtr, nuint, byte*>)Req(l, "XGetAtomName", ref ok);
        _xGetWindowProperty = (delegate* unmanaged<IntPtr, nuint, nuint, nint, nint, int, nuint, nuint*, int*, nuint*, nuint*, byte**, int>)Req(l, "XGetWindowProperty", ref ok);
        _xGetWindowAttributes = (delegate* unmanaged<IntPtr, nuint, XWindowAttributes*, int>)Req(l, "XGetWindowAttributes", ref ok);
        _xTranslateCoordinates = (delegate* unmanaged<IntPtr, nuint, nuint, int, int, int*, int*, nuint*, int>)Req(l, "XTranslateCoordinates", ref ok);
        _xQueryTree = (delegate* unmanaged<IntPtr, nuint, nuint*, nuint*, nuint**, uint*, int>)Req(l, "XQueryTree", ref ok);
        _xGetImage = (delegate* unmanaged<IntPtr, nuint, int, int, uint, uint, nuint, int, XImage*>)Req(l, "XGetImage", ref ok);
        return ok;
    }

    private static bool ResolveXRandr(IntPtr l)
    {
        bool ok = true;
        _xrrQueryExtension = (delegate* unmanaged<IntPtr, int*, int*, int>)Req(l, "XRRQueryExtension", ref ok);
        _xrrQueryVersion = (delegate* unmanaged<IntPtr, int*, int*, int>)Req(l, "XRRQueryVersion", ref ok);
        _xrrGetScreenResources = (delegate* unmanaged<IntPtr, nuint, XRRScreenResources*>)Req(l, "XRRGetScreenResources", ref ok);
        _xrrFreeScreenResources = (delegate* unmanaged<XRRScreenResources*, void>)Req(l, "XRRFreeScreenResources", ref ok);
        _xrrGetCrtcInfo = (delegate* unmanaged<IntPtr, XRRScreenResources*, nuint, XRRCrtcInfo*>)Req(l, "XRRGetCrtcInfo", ref ok);
        _xrrFreeCrtcInfo = (delegate* unmanaged<XRRCrtcInfo*, void>)Req(l, "XRRFreeCrtcInfo", ref ok);
        _xrrGetOutputInfo = (delegate* unmanaged<IntPtr, XRRScreenResources*, nuint, XRROutputInfo*>)Req(l, "XRRGetOutputInfo", ref ok);
        _xrrFreeOutputInfo = (delegate* unmanaged<XRROutputInfo*, void>)Req(l, "XRRFreeOutputInfo", ref ok);
        _xrrGetMonitors = (delegate* unmanaged<IntPtr, nuint, int, int*, XRRMonitorInfo*>)Opt(l, "XRRGetMonitors");
        _xrrFreeMonitors = (delegate* unmanaged<XRRMonitorInfo*, void>)Opt(l, "XRRFreeMonitors");
        _xrrGetScreenResourcesCurrent = (delegate* unmanaged<IntPtr, nuint, XRRScreenResources*>)Opt(l, "XRRGetScreenResourcesCurrent");
        _xrrGetOutputPrimary = (delegate* unmanaged<IntPtr, nuint, nuint>)Opt(l, "XRRGetOutputPrimary");
        return ok;
    }

    private static bool ResolveXTest(IntPtr l)
    {
        bool ok = true;
        _xTestQueryExtension = (delegate* unmanaged<IntPtr, int*, int*, int*, int*, int>)Req(l, "XTestQueryExtension", ref ok);
        _xTestFakeMotionEvent = (delegate* unmanaged<IntPtr, int, int, int, nuint, int>)Req(l, "XTestFakeMotionEvent", ref ok);
        _xTestFakeButtonEvent = (delegate* unmanaged<IntPtr, uint, int, nuint, int>)Req(l, "XTestFakeButtonEvent", ref ok);
        _xTestFakeKeyEvent = (delegate* unmanaged<IntPtr, uint, int, nuint, int>)Req(l, "XTestFakeKeyEvent", ref ok);
        return ok;
    }

    // ---------------- 错误处理（全进程一次） ----------------

    [UnmanagedCallersOnly]
    private static int OnXError(IntPtr display, XErrorEvent* error)
    {
        // 协议错误（BadWindow、BadMatch 等）只记录，绝不退出进程；错误在发出请求的线程上回调
        t_lastErrorCode = error == null ? -1 : error->error_code;
        Interlocked.Increment(ref _errorCount);
        return 0;
    }

    [UnmanagedCallersOnly]
    private static int OnXIOError(IntPtr display)
    {
        MarkBroken(display);
        return 0;
    }

    [UnmanagedCallersOnly]
    private static void OnXIOErrorExit(IntPtr display, IntPtr userData)
    {
        // libX11 ≥ 1.7：默认的退出处理器会结束进程；这里只标记连接失效，由 X11Worker 关闭并重连
        MarkBroken(display);
    }

    private static void MarkBroken(IntPtr display)
    {
        try
        {
            if (display != IntPtr.Zero) BrokenDisplays[display] = 1;
        }
        catch
        {
        }
    }

    /// <summary>连接是否已断开（I/O 错误）；断开后只能关闭。</summary>
    public static bool IsBroken(IntPtr display) => display != IntPtr.Zero && BrokenDisplays.ContainsKey(display);

    /// <summary>清除当前线程记录的协议错误。</summary>
    public static void ClearError() => t_lastErrorCode = 0;

    /// <summary>当前线程上次 <see cref="ClearError"/> 之后收到的协议错误码（0 = 没有）。</summary>
    public static int LastError => t_lastErrorCode;

    // ---------------- libX11 ----------------

    /// <summary>按 DISPLAY 环境变量打开连接，失败返回 0。</summary>
    public static IntPtr OpenDisplay()
    {
        if (!EnsureLoaded()) return IntPtr.Zero;
        var dpy = _xOpenDisplay(null);
        if (dpy != IntPtr.Zero && _xSetIOErrorExitHandler != null)
        {
            _xSetIOErrorExitHandler(dpy, (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, void>)&OnXIOErrorExit, IntPtr.Zero);
        }
        return dpy;
    }

    public static void CloseDisplay(IntPtr dpy)
    {
        if (dpy == IntPtr.Zero) return;
        try
        {
            _xCloseDisplay(dpy);
        }
        finally
        {
            BrokenDisplays.TryRemove(dpy, out _);
        }
    }

    public static nuint DefaultRootWindow(IntPtr dpy) => _xDefaultRootWindow(dpy);

    public static int DefaultScreen(IntPtr dpy) => _xDefaultScreen(dpy);

    public static void Flush(IntPtr dpy) => _xFlush(dpy);

    public static void Sync(IntPtr dpy) => _xSync(dpy, False);

    /// <summary>XFree：释放 Xlib / 扩展库分配的内存（如 XFixesGetCursorImage 的结果）。</summary>
    public static void Free(void* data)
    {
        if (data != null) _xFree(data);
    }

    public static nuint InternAtom(IntPtr dpy, string name, bool onlyIfExists)
    {
        var bytes = Utf8Z(name);
        fixed (byte* p = bytes)
        {
            return _xInternAtom(dpy, p, onlyIfExists ? True : False);
        }
    }

    public static string? GetAtomName(IntPtr dpy, nuint atom)
    {
        if (atom == 0) return null;
        ClearError();
        byte* name = _xGetAtomName(dpy, atom);
        if (name == null) return null;
        try
        {
            return Marshal.PtrToStringUTF8((IntPtr)name);
        }
        finally
        {
            _xFree(name);
        }
    }

    /// <summary>读取窗口属性（最多 <paramref name="maxLongs"/> 个 32 位单位）；属性不存在或出错时返回 false。</summary>
    public static bool TryGetProperty(IntPtr dpy, nuint window, nuint property, nuint requestType, nint maxLongs, out PropertyValue value)
    {
        value = default;
        if (property == 0) return false;
        nuint actualType;
        int actualFormat;
        nuint itemCount;
        nuint bytesAfter;
        byte* data = null;
        ClearError();
        int status = _xGetWindowProperty(dpy, window, property, 0, maxLongs, False, requestType,
            &actualType, &actualFormat, &itemCount, &bytesAfter, &data);
        try
        {
            if (status != Success || data == null || actualType == 0 || LastError != 0) return false;
            int count = (int)Math.Min(itemCount, (nuint)(1 << 22));
            switch (actualFormat)
            {
                case 8:
                    value = new PropertyValue(actualType, 8, new ReadOnlySpan<byte>(data, count).ToArray(), []);
                    return true;
                case 16:
                {
                    var items = new ulong[count];
                    var shorts = (ushort*)data;
                    for (int i = 0; i < count; i++) items[i] = shorts[i];
                    value = new PropertyValue(actualType, 16, [], items);
                    return true;
                }
                case 32:
                {
                    // 格式 32 的数据在客户端内存中是 C long 数组（LP64 上每项 8 字节）
                    var items = new ulong[count];
                    var longs = (nuint*)data;
                    for (int i = 0; i < count; i++) items[i] = (ulong)longs[i] & 0xFFFF_FFFF;
                    value = new PropertyValue(actualType, 32, [], items);
                    return true;
                }
                default:
                    return false;
            }
        }
        finally
        {
            if (data != null) _xFree(data);
        }
    }

    public static bool GetWindowAttributes(IntPtr dpy, nuint window, out XWindowAttributes attributes)
    {
        XWindowAttributes attrs = default;
        ClearError();
        int status = _xGetWindowAttributes(dpy, window, &attrs);
        attributes = attrs;
        return status != 0 && LastError == 0;
    }

    /// <summary>窗口坐标 (x, y) → 目标窗口坐标；窗口不存在时返回 false。</summary>
    public static bool TranslateCoordinates(IntPtr dpy, nuint source, nuint destination, int x, int y, out int destX, out int destY)
        => TranslateCoordinates(dpy, source, destination, x, y, out destX, out destY, out _);

    public static bool TranslateCoordinates(IntPtr dpy, nuint source, nuint destination, int x, int y, out int destX, out int destY, out nuint childWindow)
    {
        int dx = 0, dy = 0;
        nuint child = 0;
        ClearError();
        int ok = _xTranslateCoordinates(dpy, source, destination, x, y, &dx, &dy, &child);
        destX = dx;
        destY = dy;
        childWindow = child;
        return ok != 0 && LastError == 0;
    }

    public static nuint GetParentWindow(IntPtr dpy, nuint window)
    {
        nuint root = 0, parent = 0;
        nuint* children = null;
        uint count = 0;
        ClearError();
        int status = _xQueryTree(dpy, window, &root, &parent, &children, &count);
        if (children != null) _xFree(children);
        return status != 0 && LastError == 0 ? parent : 0;
    }

    /// <summary>子窗口列表（自底向上的叠放顺序）；失败返回 null。</summary>
    public static nuint[]? QueryTreeChildren(IntPtr dpy, nuint window)
    {
        nuint root = 0, parent = 0;
        nuint* children = null;
        uint count = 0;
        ClearError();
        int status = _xQueryTree(dpy, window, &root, &parent, &children, &count);
        try
        {
            if (status == 0 || LastError != 0) return null;
            var result = new nuint[count];
            for (int i = 0; i < count; i++) result[i] = children[i];
            return result;
        }
        finally
        {
            if (children != null) _xFree(children);
        }
    }

    /// <summary>XGetImage（ZPixmap，全部位平面）；失败（区域越界、窗口不可见等）返回 null。用完必须 <see cref="DestroyImage"/>。</summary>
    public static XImage* GetImage(IntPtr dpy, nuint drawable, int x, int y, int width, int height)
    {
        ClearError();
        var image = _xGetImage(dpy, drawable, x, y, (uint)width, (uint)height, nuint.MaxValue, ZPixmap);
        if (image != null && LastError != 0)
        {
            DestroyImage(image);
            return null;
        }
        return image;
    }

    /// <summary>释放 XImage（XDestroyImage 宏：调用结构体里的 destroy_image）。</summary>
    public static void DestroyImage(XImage* image)
    {
        if (image == null) return;
        if (image->destroy_image != IntPtr.Zero)
        {
            ((delegate* unmanaged<XImage*, int>)image->destroy_image)(image);
        }
    }

    // ---------------- libXrandr ----------------

    /// <summary>服务器支持 RandR 时返回其版本。</summary>
    public static bool QueryRandr(IntPtr dpy, out int major, out int minor)
    {
        major = minor = 0;
        if (!HasXRandrLibrary) return false;
        int eventBase, errorBase;
        if (_xrrQueryExtension(dpy, &eventBase, &errorBase) == 0) return false;
        int ma = 0, mi = 0;
        if (_xrrQueryVersion(dpy, &ma, &mi) == 0) return false;
        major = ma;
        minor = mi;
        return true;
    }

    /// <summary>XRRGetMonitors（RandR 1.5，活动的逻辑显示器）；不支持或失败返回 null。</summary>
    public static List<X11MonitorGeometry>? GetRandrMonitors(IntPtr dpy, nuint root)
    {
        if (!HasRandrMonitorsApi) return null;
        int count = 0;
        ClearError();
        var list = _xrrGetMonitors(dpy, root, True, &count);
        if (list == null) return null;
        try
        {
            if (LastError != 0) return null;
            var result = new List<X11MonitorGeometry>(Math.Max(0, count));
            for (int i = 0; i < count; i++)
            {
                var m = list[i];
                string name = GetAtomName(dpy, m.name) ?? string.Empty;
                result.Add(new X11MonitorGeometry(name, m.x, m.y, m.width, m.height, m.primary != 0));
            }
            return result;
        }
        finally
        {
            _xrrFreeMonitors(list);
        }
    }

    /// <summary>RandR 1.2+：已连接且启用了 CRTC 的输出（镜像输出共享 CRTC，只取第一个）；失败返回 null。</summary>
    public static List<X11MonitorGeometry>? GetRandrCrtcOutputs(IntPtr dpy, nuint root)
    {
        if (!HasXRandrLibrary) return null;
        ClearError();
        var res = _xrrGetScreenResourcesCurrent != null ? _xrrGetScreenResourcesCurrent(dpy, root) : _xrrGetScreenResources(dpy, root);
        if (res == null) return null;
        try
        {
            nuint primary = _xrrGetOutputPrimary != null ? _xrrGetOutputPrimary(dpy, root) : 0;
            var result = new List<X11MonitorGeometry>();
            var usedCrtcs = new HashSet<nuint>();
            for (int i = 0; i < res->noutput; i++)
            {
                nuint output = res->outputs[i];
                var info = _xrrGetOutputInfo(dpy, res, output);
                if (info == null) continue;
                try
                {
                    if (info->connection != RRConnected || info->crtc == 0 || !usedCrtcs.Add(info->crtc)) continue;
                    var crtc = _xrrGetCrtcInfo(dpy, res, info->crtc);
                    if (crtc == null) continue;
                    try
                    {
                        if (crtc->mode == 0 || crtc->width == 0 || crtc->height == 0) continue;
                        string name = info->name != null && info->nameLen > 0
                            ? Encoding.UTF8.GetString(info->name, info->nameLen)
                            : string.Empty;
                        result.Add(new X11MonitorGeometry(name, crtc->x, crtc->y, (int)crtc->width, (int)crtc->height, output == primary));
                    }
                    finally
                    {
                        _xrrFreeCrtcInfo(crtc);
                    }
                }
                finally
                {
                    _xrrFreeOutputInfo(info);
                }
            }
            return result;
        }
        finally
        {
            _xrrFreeScreenResources(res);
        }
    }

    // ---------------- libXtst ----------------

    /// <summary>服务器启用了 XTEST 扩展（且 libXtst 已加载）。</summary>
    public static bool QueryXTest(IntPtr dpy)
    {
        if (!HasXTestLibrary) return false;
        int eventBase, errorBase, major, minor;
        return _xTestQueryExtension(dpy, &eventBase, &errorBase, &major, &minor) != 0;
    }

    public static void FakeMotion(IntPtr dpy, int screen, int x, int y) => _xTestFakeMotionEvent(dpy, screen, x, y, 0);

    public static void FakeButton(IntPtr dpy, uint button, bool press) => _xTestFakeButtonEvent(dpy, button, press ? True : False, 0);

    public static void FakeKey(IntPtr dpy, uint keycode, bool press) => _xTestFakeKeyEvent(dpy, keycode, press ? True : False, 0);

    // ---------------- 工具 ----------------

    private static byte[] Utf8Z(string text)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(text) + 1];
        Encoding.UTF8.GetBytes(text, 0, text.Length, bytes, 0);
        return bytes;
    }
}
