// =====================================================================================
// X11 系统库绑定：libX11 / libXtst / libXi / libXfixes / libXrandr，以及 libc 的 eventfd / poll。
//   - 用 NativeLibrary.TryLoad + TryGetExport 取函数指针：缺少的库只让对应功能不可用，绝不抛 DllNotFoundException；
//   - 首次加载时调用 XInitThreads（必须先于任何其他 Xlib 调用），并安装全进程的错误处理器：
//     协议错误只记录不退出；连接断开（I/O 错误）时标记该连接失效，libX11 ≥ 1.7 上借 XSetIOErrorExitHandler 避免退出进程，
//     各组件随后关闭并重连。
//   - 每个组件使用自己的连接（XOpenDisplay），连接不跨线程共用（注入器、显示器枚举各自加锁，捕获端只在输入线程上使用）。
// 只在 Linux 上调用（[SupportedOSPlatform("linux")]）；Windows 上的单元测试不会加载这里的任何库。
// 结构体布局按 LP64（x86_64 / aarch64）：C 的 long / unsigned long / XID（Window、Atom、Cursor、Time 等）对应 nint / nuint。
// =====================================================================================

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using EasyTierExt.PluginKit.Setup;

namespace MouseShare.Platform.Linux;

[SupportedOSPlatform("linux")]
internal static unsafe class X11Native
{
    // ---------------- 常量 ----------------

    public const int False = 0;
    public const int True = 1;
    public const int XSuccess = 0;
    public const nuint None = 0;
    public const nuint CurrentTime = 0;

    // 事件类型
    public const int KeyPress = 2;
    public const int KeyRelease = 3;
    public const int ButtonPress = 4;
    public const int ButtonRelease = 5;
    public const int MotionNotify = 6;
    public const int Expose = 12;
    public const int GenericEvent = 35;

    // 事件掩码
    public const nint ButtonPressMask = 1 << 2;
    public const nint ButtonReleaseMask = 1 << 3;
    public const nint PointerMotionMask = 1 << 6;
    public const nint ExposureMask = 1 << 15;

    // 抓取
    public const int GrabModeAsync = 1;
    public const int GrabSuccess = 0;

    // XInput2
    public const int XIAllDevices = 0;
    public const int XIAllMasterDevices = 1;
    public const int XI_HierarchyChanged = 11;
    public const int XI_RawKeyPress = 13;
    public const int XI_RawKeyRelease = 14;
    public const int XI_RawButtonPress = 15;
    public const int XI_RawButtonRelease = 16;
    public const int XI_RawMotion = 17;
    public const int XISlavePointer = 3;
    public const int XISlaveKeyboard = 4;
    public const int XIFloatingSlave = 5;
    public const int XIMaskLength = 4; // XIMaskLen(XI_LASTEVENT) 足够容纳 0~31

    // 窗口
    public const uint InputOutput = 1;
    public const nuint CWBackPixel = 1 << 1;
    public const nuint CWBorderPixel = 1 << 3;
    public const nuint CWOverrideRedirect = 1 << 9;
    public const nuint CWSaveUnder = 1 << 10;
    public const int PropModeReplace = 0;
    public const int ShapeInput = 2;

    // 预定义 Atom
    public const nuint XA_ATOM = 4;
    public const nuint XA_CARDINAL = 6;
    public const nuint XA_STRING = 31;
    public const nuint XA_RESOURCE_MANAGER = 23;

    // libc
    private const int EfdNonBlock = 0x800;
    private const int EfdCloexec = 0x80000;
    public const short PollIn = 0x001;

    // ---------------- 结构体 ----------------

    /// <summary>XEvent 联合体（24 个 long）。</summary>
    [StructLayout(LayoutKind.Sequential, Size = 192)]
    public struct XEvent
    {
        public int type;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XKeyEvent
    {
        public int type;
        public nuint serial;
        public int send_event;
        public IntPtr display;
        public nuint window;
        public nuint root;
        public nuint subwindow;
        public nuint time;
        public int x, y;
        public int x_root, y_root;
        public uint state;
        public uint keycode;
        public int same_screen;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XButtonEvent
    {
        public int type;
        public nuint serial;
        public int send_event;
        public IntPtr display;
        public nuint window;
        public nuint root;
        public nuint subwindow;
        public nuint time;
        public int x, y;
        public int x_root, y_root;
        public uint state;
        public uint button;
        public int same_screen;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XExposeEvent
    {
        public int type;
        public nuint serial;
        public int send_event;
        public IntPtr display;
        public nuint window;
        public int x, y;
        public int width, height;
        public int count;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XGenericEventCookie
    {
        public int type;
        public nuint serial;
        public int send_event;
        public IntPtr display;
        public int extension;
        public int evtype;
        public uint cookie;
        public void* data;
    }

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
    public struct XIValuatorState
    {
        public int mask_len;
        public byte* mask;
        public double* values;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XIRawEvent
    {
        public int type;
        public nuint serial;
        public int send_event;
        public IntPtr display;
        public int extension;
        public int evtype;
        public nuint time;
        public int deviceid;
        public int sourceid;
        public int detail;
        public int flags;
        public XIValuatorState valuators;
        public double* raw_values;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XIEventMask
    {
        public int deviceid;
        public int mask_len;
        public byte* mask;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XIDeviceInfo
    {
        public int deviceid;
        public byte* name;
        public int use;
        public int attachment;
        public int enabled;
        public int num_classes;
        public void** classes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XSetWindowAttributes
    {
        public nuint background_pixmap;
        public nuint background_pixel;
        public nuint border_pixmap;
        public nuint border_pixel;
        public int bit_gravity;
        public int win_gravity;
        public int backing_store;
        public nuint backing_planes;
        public nuint backing_pixel;
        public int save_under;
        public nint event_mask;
        public nint do_not_propagate_mask;
        public int override_redirect;
        public nuint colormap;
        public nuint cursor;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XColor
    {
        public nuint pixel;
        public ushort red, green, blue;
        public byte flags;
        public byte pad;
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

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    // ---------------- 加载状态 ----------------

    private static readonly object Gate = new();
    private static readonly HashSet<string> Loaded = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<IntPtr, byte> BrokenDisplays = new();
    private static volatile bool _attempted;
    private static bool _coreReady;
    private static int _errorCount;

    /// <summary>libX11 可用且已调用 XInitThreads、安装错误处理器。</summary>
    public static bool EnsureLoaded()
    {
        if (_attempted) return _coreReady;
        lock (Gate)
        {
            if (!_attempted)
            {
                try
                {
                    _coreReady = LoadAll();
                }
                catch
                {
                    _coreReady = false;
                }
                _attempted = true;
            }
            return _coreReady;
        }
    }

    /// <summary>某个依赖库是否已成功加载（且所需函数齐全）。</summary>
    public static bool IsLibraryLoaded(string name)
    {
        EnsureLoaded();
        lock (Gate) return Loaded.Contains(name);
    }

    public static bool HasXTest { get; private set; }
    public static bool HasXi { get; private set; }
    public static bool HasXFixes { get; private set; }
    public static bool HasXRandr { get; private set; }
    public static bool HasRandrMonitors => HasXRandr && _xrrGetMonitors != null && _xrrFreeMonitors != null;
    public static bool HasRandrCurrentResources => HasXRandr && _xrrGetScreenResourcesCurrent != null;
    public static bool HasRandrOutputPrimary => HasXRandr && _xrrGetOutputPrimary != null;
    public static bool HasLibc { get; private set; }

    /// <summary>累计收到的 X 协议错误数（诊断用）。</summary>
    public static int ErrorCount => Volatile.Read(ref _errorCount);

    // ---------------- 函数指针 ----------------

    // libX11
    private static delegate* unmanaged<int> _xInitThreads;
    private static delegate* unmanaged<byte*, IntPtr> _xOpenDisplay;
    private static delegate* unmanaged<IntPtr, int> _xCloseDisplay;
    private static delegate* unmanaged<IntPtr, nuint> _xDefaultRootWindow;
    private static delegate* unmanaged<IntPtr, int> _xDefaultScreen;
    private static delegate* unmanaged<IntPtr, int, nuint> _xDefaultColormap;
    private static delegate* unmanaged<IntPtr, int> _xConnectionNumber;
    private static delegate* unmanaged<IntPtr, int> _xPending;
    private static delegate* unmanaged<IntPtr, XEvent*, int> _xNextEvent;
    private static delegate* unmanaged<IntPtr, int> _xFlush;
    private static delegate* unmanaged<IntPtr, int, int> _xSync;
    private static delegate* unmanaged<void*, int> _xFree;
    private static delegate* unmanaged<IntPtr, nuint, nuint*, nuint*, int*, int*, int*, int*, uint*, int> _xQueryPointer;
    private static delegate* unmanaged<IntPtr, nuint, nuint, int, int, uint, uint, int, int, int> _xWarpPointer;
    private static delegate* unmanaged<IntPtr, nuint, int, uint, int, int, nuint, nuint, nuint, int> _xGrabPointer;
    private static delegate* unmanaged<IntPtr, nuint, int> _xUngrabPointer;
    private static delegate* unmanaged<IntPtr, nuint, int, int, int, nuint, int> _xGrabKeyboard;
    private static delegate* unmanaged<IntPtr, nuint, int> _xUngrabKeyboard;
    private static delegate* unmanaged<IntPtr, byte*, int*, int*, int*, int> _xQueryExtension;
    private static delegate* unmanaged<IntPtr, XGenericEventCookie*, int> _xGetEventData;
    private static delegate* unmanaged<IntPtr, XGenericEventCookie*, void> _xFreeEventData;
    private static delegate* unmanaged<IntPtr, IntPtr> _xSetErrorHandler;
    private static delegate* unmanaged<IntPtr, IntPtr> _xSetIOErrorHandler;
    private static delegate* unmanaged<IntPtr, IntPtr, IntPtr, void> _xSetIOErrorExitHandler; // libX11 ≥ 1.7，可选
    private static delegate* unmanaged<IntPtr, int, int*, int> _xkbSetDetectableAutoRepeat; // 可选
    private static delegate* unmanaged<IntPtr, nuint, byte*> _xGetAtomName;
    private static delegate* unmanaged<IntPtr, byte*, int, nuint> _xInternAtom;
    private static delegate* unmanaged<IntPtr, nuint, nuint, nint, nint, int, nuint, nuint*, int*, nuint*, nuint*, byte**, int> _xGetWindowProperty;
    private static delegate* unmanaged<IntPtr, byte*> _xResourceManagerString;
    private static delegate* unmanaged<IntPtr, nuint, nuint*, int*, int*, uint*, uint*, uint*, uint*, int> _xGetGeometry;
    private static delegate* unmanaged<IntPtr, nuint, int, int, uint, uint, uint, int, uint, IntPtr, nuint, XSetWindowAttributes*, nuint> _xCreateWindow;
    private static delegate* unmanaged<IntPtr, nuint, int> _xDestroyWindow;
    private static delegate* unmanaged<IntPtr, nuint, int> _xMapRaised;
    private static delegate* unmanaged<IntPtr, nuint, nint, int> _xSelectInput;
    private static delegate* unmanaged<IntPtr, nuint, nuint, void*, IntPtr> _xCreateGC;
    private static delegate* unmanaged<IntPtr, IntPtr, int> _xFreeGC;
    private static delegate* unmanaged<IntPtr, IntPtr, nuint, int> _xSetForeground;
    private static delegate* unmanaged<IntPtr, nuint, IntPtr, int, int, uint, uint, int> _xFillRectangle;
    private static delegate* unmanaged<IntPtr, nuint, XColor*, int> _xAllocColor;
    private static delegate* unmanaged<IntPtr, nuint, nuint, nuint, int, int, byte*, int, int> _xChangeProperty;
    private static delegate* unmanaged<IntPtr, nuint, byte*, uint, uint, nuint> _xCreateBitmapFromData;
    private static delegate* unmanaged<IntPtr, nuint, nuint, XColor*, XColor*, uint, uint, nuint> _xCreatePixmapCursor;
    private static delegate* unmanaged<IntPtr, nuint, int> _xFreePixmap;
    private static delegate* unmanaged<IntPtr, nuint, int> _xFreeCursor;

    // libXtst
    private static delegate* unmanaged<IntPtr, int*, int*, int*, int*, int> _xTestQueryExtension;
    private static delegate* unmanaged<IntPtr, int, int, int, nuint, int> _xTestFakeMotionEvent;
    private static delegate* unmanaged<IntPtr, uint, int, nuint, int> _xTestFakeButtonEvent;
    private static delegate* unmanaged<IntPtr, uint, int, nuint, int> _xTestFakeKeyEvent;
    private static delegate* unmanaged<IntPtr, int, int> _xTestGrabControl;

    // libXi
    private static delegate* unmanaged<IntPtr, int*, int*, int> _xiQueryVersion;
    private static delegate* unmanaged<IntPtr, nuint, XIEventMask*, int, int> _xiSelectEvents;
    private static delegate* unmanaged<IntPtr, int, int*, XIDeviceInfo*> _xiQueryDevice;
    private static delegate* unmanaged<XIDeviceInfo*, void> _xiFreeDeviceInfo;

    // libXfixes
    private static delegate* unmanaged<IntPtr, int*, int*, int> _xFixesQueryExtension;
    private static delegate* unmanaged<IntPtr, int*, int*, int> _xFixesQueryVersion;
    private static delegate* unmanaged<IntPtr, nuint, void> _xFixesHideCursor;
    private static delegate* unmanaged<IntPtr, nuint, void> _xFixesShowCursor;
    private static delegate* unmanaged<IntPtr, void*, int, nuint> _xFixesCreateRegion;
    private static delegate* unmanaged<IntPtr, nuint, int, int, int, nuint, void> _xFixesSetWindowShapeRegion;
    private static delegate* unmanaged<IntPtr, nuint, void> _xFixesDestroyRegion;

    // libXrandr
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

    // libc
    private static delegate* unmanaged<uint, int, int> _eventfd;
    private static delegate* unmanaged<PollFd*, nuint, int, int> _poll;
    private static delegate* unmanaged<int, void*, nuint, nint> _read;
    private static delegate* unmanaged<int, void*, nuint, nint> _write;
    private static delegate* unmanaged<int, int> _close;

    // ---------------- 加载 ----------------

    private static bool LoadAll()
    {
        var x11 = Open(LinuxCapabilities.LibX11);
        if (x11 == IntPtr.Zero || !ResolveX11(x11)) return false;
        Loaded.Add(LinuxCapabilities.LibX11);

        // 必须先于任何其他 Xlib 调用：之后注入器、显示器枚举与捕获端可以在不同线程上各自使用自己的连接
        _xInitThreads();
        _xSetErrorHandler((IntPtr)(delegate* unmanaged<IntPtr, XErrorEvent*, int>)&OnXError);
        _xSetIOErrorHandler((IntPtr)(delegate* unmanaged<IntPtr, int>)&OnXIOError);

        var xtst = Open(LinuxCapabilities.LibXtst);
        HasXTest = xtst != IntPtr.Zero && ResolveXTest(xtst);
        if (HasXTest) Loaded.Add(LinuxCapabilities.LibXtst);

        var xi = Open(LinuxCapabilities.LibXi);
        HasXi = xi != IntPtr.Zero && ResolveXi(xi);
        if (HasXi) Loaded.Add(LinuxCapabilities.LibXi);

        var xfixes = Open(LinuxCapabilities.LibXfixes);
        HasXFixes = xfixes != IntPtr.Zero && ResolveXFixes(xfixes);
        if (HasXFixes) Loaded.Add(LinuxCapabilities.LibXfixes);

        var xrandr = Open(LinuxCapabilities.LibXrandr);
        HasXRandr = xrandr != IntPtr.Zero && ResolveXRandr(xrandr);
        if (HasXRandr) Loaded.Add(LinuxCapabilities.LibXrandr);

        var libc = Open("libc.so.6");
        if (libc == IntPtr.Zero) libc = Open("libc");
        HasLibc = libc != IntPtr.Zero && ResolveLibc(libc);
        return true;
    }

    private static IntPtr Open(string name) => BundledNative.TryLoadLibrary(name, out var handle) ? handle : IntPtr.Zero;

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
        _xDefaultColormap = (delegate* unmanaged<IntPtr, int, nuint>)Req(l, "XDefaultColormap", ref ok);
        _xConnectionNumber = (delegate* unmanaged<IntPtr, int>)Req(l, "XConnectionNumber", ref ok);
        _xPending = (delegate* unmanaged<IntPtr, int>)Req(l, "XPending", ref ok);
        _xNextEvent = (delegate* unmanaged<IntPtr, XEvent*, int>)Req(l, "XNextEvent", ref ok);
        _xFlush = (delegate* unmanaged<IntPtr, int>)Req(l, "XFlush", ref ok);
        _xSync = (delegate* unmanaged<IntPtr, int, int>)Req(l, "XSync", ref ok);
        _xFree = (delegate* unmanaged<void*, int>)Req(l, "XFree", ref ok);
        _xQueryPointer = (delegate* unmanaged<IntPtr, nuint, nuint*, nuint*, int*, int*, int*, int*, uint*, int>)Req(l, "XQueryPointer", ref ok);
        _xWarpPointer = (delegate* unmanaged<IntPtr, nuint, nuint, int, int, uint, uint, int, int, int>)Req(l, "XWarpPointer", ref ok);
        _xGrabPointer = (delegate* unmanaged<IntPtr, nuint, int, uint, int, int, nuint, nuint, nuint, int>)Req(l, "XGrabPointer", ref ok);
        _xUngrabPointer = (delegate* unmanaged<IntPtr, nuint, int>)Req(l, "XUngrabPointer", ref ok);
        _xGrabKeyboard = (delegate* unmanaged<IntPtr, nuint, int, int, int, nuint, int>)Req(l, "XGrabKeyboard", ref ok);
        _xUngrabKeyboard = (delegate* unmanaged<IntPtr, nuint, int>)Req(l, "XUngrabKeyboard", ref ok);
        _xQueryExtension = (delegate* unmanaged<IntPtr, byte*, int*, int*, int*, int>)Req(l, "XQueryExtension", ref ok);
        _xGetEventData = (delegate* unmanaged<IntPtr, XGenericEventCookie*, int>)Req(l, "XGetEventData", ref ok);
        _xFreeEventData = (delegate* unmanaged<IntPtr, XGenericEventCookie*, void>)Req(l, "XFreeEventData", ref ok);
        _xSetErrorHandler = (delegate* unmanaged<IntPtr, IntPtr>)Req(l, "XSetErrorHandler", ref ok);
        _xSetIOErrorHandler = (delegate* unmanaged<IntPtr, IntPtr>)Req(l, "XSetIOErrorHandler", ref ok);
        _xSetIOErrorExitHandler = (delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)Opt(l, "XSetIOErrorExitHandler");
        _xkbSetDetectableAutoRepeat = (delegate* unmanaged<IntPtr, int, int*, int>)Opt(l, "XkbSetDetectableAutoRepeat");
        _xGetAtomName = (delegate* unmanaged<IntPtr, nuint, byte*>)Req(l, "XGetAtomName", ref ok);
        _xInternAtom = (delegate* unmanaged<IntPtr, byte*, int, nuint>)Req(l, "XInternAtom", ref ok);
        _xGetWindowProperty = (delegate* unmanaged<IntPtr, nuint, nuint, nint, nint, int, nuint, nuint*, int*, nuint*, nuint*, byte**, int>)Req(l, "XGetWindowProperty", ref ok);
        _xResourceManagerString = (delegate* unmanaged<IntPtr, byte*>)Req(l, "XResourceManagerString", ref ok);
        _xGetGeometry = (delegate* unmanaged<IntPtr, nuint, nuint*, int*, int*, uint*, uint*, uint*, uint*, int>)Req(l, "XGetGeometry", ref ok);
        _xCreateWindow = (delegate* unmanaged<IntPtr, nuint, int, int, uint, uint, uint, int, uint, IntPtr, nuint, XSetWindowAttributes*, nuint>)Req(l, "XCreateWindow", ref ok);
        _xDestroyWindow = (delegate* unmanaged<IntPtr, nuint, int>)Req(l, "XDestroyWindow", ref ok);
        _xMapRaised = (delegate* unmanaged<IntPtr, nuint, int>)Req(l, "XMapRaised", ref ok);
        _xSelectInput = (delegate* unmanaged<IntPtr, nuint, nint, int>)Req(l, "XSelectInput", ref ok);
        _xCreateGC = (delegate* unmanaged<IntPtr, nuint, nuint, void*, IntPtr>)Req(l, "XCreateGC", ref ok);
        _xFreeGC = (delegate* unmanaged<IntPtr, IntPtr, int>)Req(l, "XFreeGC", ref ok);
        _xSetForeground = (delegate* unmanaged<IntPtr, IntPtr, nuint, int>)Req(l, "XSetForeground", ref ok);
        _xFillRectangle = (delegate* unmanaged<IntPtr, nuint, IntPtr, int, int, uint, uint, int>)Req(l, "XFillRectangle", ref ok);
        _xAllocColor = (delegate* unmanaged<IntPtr, nuint, XColor*, int>)Req(l, "XAllocColor", ref ok);
        _xChangeProperty = (delegate* unmanaged<IntPtr, nuint, nuint, nuint, int, int, byte*, int, int>)Req(l, "XChangeProperty", ref ok);
        _xCreateBitmapFromData = (delegate* unmanaged<IntPtr, nuint, byte*, uint, uint, nuint>)Req(l, "XCreateBitmapFromData", ref ok);
        _xCreatePixmapCursor = (delegate* unmanaged<IntPtr, nuint, nuint, XColor*, XColor*, uint, uint, nuint>)Req(l, "XCreatePixmapCursor", ref ok);
        _xFreePixmap = (delegate* unmanaged<IntPtr, nuint, int>)Req(l, "XFreePixmap", ref ok);
        _xFreeCursor = (delegate* unmanaged<IntPtr, nuint, int>)Req(l, "XFreeCursor", ref ok);
        return ok;
    }

    private static bool ResolveXTest(IntPtr l)
    {
        bool ok = true;
        _xTestQueryExtension = (delegate* unmanaged<IntPtr, int*, int*, int*, int*, int>)Req(l, "XTestQueryExtension", ref ok);
        _xTestFakeMotionEvent = (delegate* unmanaged<IntPtr, int, int, int, nuint, int>)Req(l, "XTestFakeMotionEvent", ref ok);
        _xTestFakeButtonEvent = (delegate* unmanaged<IntPtr, uint, int, nuint, int>)Req(l, "XTestFakeButtonEvent", ref ok);
        _xTestFakeKeyEvent = (delegate* unmanaged<IntPtr, uint, int, nuint, int>)Req(l, "XTestFakeKeyEvent", ref ok);
        _xTestGrabControl = (delegate* unmanaged<IntPtr, int, int>)Opt(l, "XTestGrabControl");
        return ok;
    }

    private static bool ResolveXi(IntPtr l)
    {
        bool ok = true;
        _xiQueryVersion = (delegate* unmanaged<IntPtr, int*, int*, int>)Req(l, "XIQueryVersion", ref ok);
        _xiSelectEvents = (delegate* unmanaged<IntPtr, nuint, XIEventMask*, int, int>)Req(l, "XISelectEvents", ref ok);
        _xiQueryDevice = (delegate* unmanaged<IntPtr, int, int*, XIDeviceInfo*>)Req(l, "XIQueryDevice", ref ok);
        _xiFreeDeviceInfo = (delegate* unmanaged<XIDeviceInfo*, void>)Req(l, "XIFreeDeviceInfo", ref ok);
        return ok;
    }

    private static bool ResolveXFixes(IntPtr l)
    {
        bool ok = true;
        _xFixesQueryExtension = (delegate* unmanaged<IntPtr, int*, int*, int>)Req(l, "XFixesQueryExtension", ref ok);
        _xFixesQueryVersion = (delegate* unmanaged<IntPtr, int*, int*, int>)Req(l, "XFixesQueryVersion", ref ok);
        _xFixesHideCursor = (delegate* unmanaged<IntPtr, nuint, void>)Req(l, "XFixesHideCursor", ref ok);
        _xFixesShowCursor = (delegate* unmanaged<IntPtr, nuint, void>)Req(l, "XFixesShowCursor", ref ok);
        _xFixesCreateRegion = (delegate* unmanaged<IntPtr, void*, int, nuint>)Opt(l, "XFixesCreateRegion");
        _xFixesSetWindowShapeRegion = (delegate* unmanaged<IntPtr, nuint, int, int, int, nuint, void>)Opt(l, "XFixesSetWindowShapeRegion");
        _xFixesDestroyRegion = (delegate* unmanaged<IntPtr, nuint, void>)Opt(l, "XFixesDestroyRegion");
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

    private static bool ResolveLibc(IntPtr l)
    {
        bool ok = true;
        _eventfd = (delegate* unmanaged<uint, int, int>)Req(l, "eventfd", ref ok);
        _poll = (delegate* unmanaged<PollFd*, nuint, int, int>)Req(l, "poll", ref ok);
        _read = (delegate* unmanaged<int, void*, nuint, nint>)Req(l, "read", ref ok);
        _write = (delegate* unmanaged<int, void*, nuint, nint>)Req(l, "write", ref ok);
        _close = (delegate* unmanaged<int, int>)Req(l, "close", ref ok);
        return ok;
    }

    // ---------------- 错误处理（全进程一次） ----------------

    [UnmanagedCallersOnly]
    private static int OnXError(IntPtr display, XErrorEvent* error)
    {
        // 协议错误（如对已销毁窗口的请求、服务器不支持的扩展请求）只计数，绝不退出进程
        Interlocked.Increment(ref _errorCount);
        return 0;
    }

    [UnmanagedCallersOnly]
    private static int OnXIOError(IntPtr display)
    {
        try
        {
            if (display != IntPtr.Zero) BrokenDisplays[display] = 1;
        }
        catch
        {
        }
        return 0;
    }

    [UnmanagedCallersOnly]
    private static void OnXIOErrorExit(IntPtr display, IntPtr userData)
    {
        // libX11 ≥ 1.7：默认的退出处理器会结束进程；这里只标记连接失效，由各组件关闭并重连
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

    // ---------------- libX11 包装 ----------------

    /// <summary>打开连接（null 用 DISPLAY 环境变量），失败返回 0。</summary>
    public static IntPtr OpenDisplay(string? name)
    {
        if (!EnsureLoaded()) return IntPtr.Zero;
        IntPtr dpy;
        if (string.IsNullOrEmpty(name))
        {
            dpy = _xOpenDisplay(null);
        }
        else
        {
            var bytes = Utf8Z(name);
            fixed (byte* p = bytes) dpy = _xOpenDisplay(p);
        }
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

    public static nuint DefaultColormap(IntPtr dpy) => _xDefaultColormap(dpy, _xDefaultScreen(dpy));

    public static int ConnectionNumber(IntPtr dpy) => _xConnectionNumber(dpy);

    public static int Pending(IntPtr dpy) => _xPending(dpy);

    public static void NextEvent(IntPtr dpy, XEvent* ev) => _xNextEvent(dpy, ev);

    public static void Flush(IntPtr dpy) => _xFlush(dpy);

    public static void Sync(IntPtr dpy) => _xSync(dpy, False);

    public static void Free(void* p)
    {
        if (p != null) _xFree(p);
    }

    /// <summary>光标在根窗口中的位置；光标不在该屏幕上时返回 false。</summary>
    public static bool QueryPointer(IntPtr dpy, nuint root, out int x, out int y)
    {
        nuint rootReturn, child;
        int rx, ry, wx, wy;
        uint mask;
        int ok = _xQueryPointer(dpy, root, &rootReturn, &child, &rx, &ry, &wx, &wy, &mask);
        x = rx;
        y = ry;
        return ok != False;
    }

    /// <summary>光标移到根窗口坐标 (x, y)。</summary>
    public static void WarpPointerTo(IntPtr dpy, nuint root, int x, int y) => _xWarpPointer(dpy, None, root, 0, 0, 0, 0, x, y);

    /// <summary>光标相对当前位置移动 (dx, dy)（服务器端原子完成，期间的真实移动不会丢失）。</summary>
    public static void WarpPointerBy(IntPtr dpy, int dx, int dy) => _xWarpPointer(dpy, None, None, 0, 0, 0, 0, dx, dy);

    public static int GrabPointer(IntPtr dpy, nuint window, nint eventMask, nuint cursor) =>
        _xGrabPointer(dpy, window, False, (uint)eventMask, GrabModeAsync, GrabModeAsync, None, cursor, CurrentTime);

    public static void UngrabPointer(IntPtr dpy) => _xUngrabPointer(dpy, CurrentTime);

    public static int GrabKeyboard(IntPtr dpy, nuint window) =>
        _xGrabKeyboard(dpy, window, False, GrabModeAsync, GrabModeAsync, CurrentTime);

    public static void UngrabKeyboard(IntPtr dpy) => _xUngrabKeyboard(dpy, CurrentTime);

    public static bool QueryExtension(IntPtr dpy, string name, out int opcode)
    {
        var bytes = Utf8Z(name);
        int op, ev, err;
        int ok;
        fixed (byte* p = bytes) ok = _xQueryExtension(dpy, p, &op, &ev, &err);
        opcode = op;
        return ok != False;
    }

    public static bool GetEventData(IntPtr dpy, XGenericEventCookie* cookie) => _xGetEventData(dpy, cookie) != False;

    public static void FreeEventData(IntPtr dpy, XGenericEventCookie* cookie) => _xFreeEventData(dpy, cookie);

    /// <summary>按住键时只重复发送 KeyPress（不插入假的 KeyRelease），与 Windows 低级钩子的按键重复一致。</summary>
    public static bool SetDetectableAutoRepeat(IntPtr dpy)
    {
        if (_xkbSetDetectableAutoRepeat == null) return false;
        int supported = 0;
        return _xkbSetDetectableAutoRepeat(dpy, True, &supported) != False && supported != False;
    }

    public static string? GetAtomName(IntPtr dpy, nuint atom)
    {
        if (atom == None) return null;
        byte* p = _xGetAtomName(dpy, atom);
        if (p == null) return null;
        try
        {
            return Marshal.PtrToStringUTF8((IntPtr)p);
        }
        finally
        {
            _xFree(p);
        }
    }

    public static nuint InternAtom(IntPtr dpy, string name)
    {
        var bytes = Utf8Z(name);
        fixed (byte* p = bytes) return _xInternAtom(dpy, p, False);
    }

    /// <summary>读取窗口的 8 位字符串属性（如根窗口的 RESOURCE_MANAGER），没有时返回 null。</summary>
    public static string? GetStringProperty(IntPtr dpy, nuint window, nuint property)
    {
        nuint actualType, nitems, bytesAfter;
        int actualFormat;
        byte* data = null;
        int status = _xGetWindowProperty(dpy, window, property, 0, 1 << 20, False, XA_STRING,
            &actualType, &actualFormat, &nitems, &bytesAfter, &data);
        try
        {
            if (status != XSuccess || data == null || actualFormat != 8 || nitems == 0) return null;
            return Encoding.UTF8.GetString(data, (int)Math.Min(nitems, int.MaxValue));
        }
        finally
        {
            if (data != null) _xFree(data);
        }
    }

    /// <summary>打开连接时缓存的资源数据库字符串（属性读取失败时的退路）。</summary>
    public static string? ResourceManagerString(IntPtr dpy)
    {
        byte* p = _xResourceManagerString(dpy);
        return p == null ? null : Marshal.PtrToStringUTF8((IntPtr)p);
    }

    public static bool GetGeometry(IntPtr dpy, nuint drawable, out int width, out int height)
    {
        nuint root;
        int x, y;
        uint w, h, border, depth;
        int ok = _xGetGeometry(dpy, drawable, &root, &x, &y, &w, &h, &border, &depth);
        width = (int)Math.Min(w, int.MaxValue);
        height = (int)Math.Min(h, int.MaxValue);
        return ok != False;
    }

    /// <summary>创建不受窗口管理器管理的置顶窗口（override-redirect），背景色为 <paramref name="background"/>。</summary>
    public static nuint CreateOverrideRedirectWindow(IntPtr dpy, nuint parent, int x, int y, int width, int height, nuint background)
    {
        var attrs = new XSetWindowAttributes
        {
            background_pixel = background,
            border_pixel = 0,
            override_redirect = True,
            save_under = True
        };
        return _xCreateWindow(dpy, parent, x, y, (uint)Math.Max(1, width), (uint)Math.Max(1, height), 0, 0, InputOutput, IntPtr.Zero,
            CWBackPixel | CWBorderPixel | CWOverrideRedirect | CWSaveUnder, &attrs);
    }

    public static void DestroyWindow(IntPtr dpy, nuint window) => _xDestroyWindow(dpy, window);

    public static void MapRaised(IntPtr dpy, nuint window) => _xMapRaised(dpy, window);

    public static void SelectInput(IntPtr dpy, nuint window, nint mask) => _xSelectInput(dpy, window, mask);

    public static IntPtr CreateGC(IntPtr dpy, nuint drawable) => _xCreateGC(dpy, drawable, 0, null);

    public static void FreeGC(IntPtr dpy, IntPtr gc) => _xFreeGC(dpy, gc);

    public static void SetForeground(IntPtr dpy, IntPtr gc, nuint pixel) => _xSetForeground(dpy, gc, pixel);

    public static void FillRectangle(IntPtr dpy, nuint drawable, IntPtr gc, int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        _xFillRectangle(dpy, drawable, gc, x, y, (uint)width, (uint)height);
    }

    /// <summary>在默认色表中分配颜色，返回像素值（失败时按 24 位真彩色直接拼出）。</summary>
    public static nuint AllocColor(IntPtr dpy, byte r, byte g, byte b)
    {
        var color = new XColor { red = (ushort)(r * 257), green = (ushort)(g * 257), blue = (ushort)(b * 257), flags = 7 };
        if (_xAllocColor(dpy, DefaultColormap(dpy), &color) != False) return color.pixel;
        return ((nuint)r << 16) | ((nuint)g << 8) | b;
    }

    /// <summary>设置 32 位 CARDINAL 属性（如 _NET_WM_WINDOW_OPACITY）。格式 32 的数据在 Xlib 中按 C long 传递。</summary>
    public static void SetCardinalProperty(IntPtr dpy, nuint window, nuint property, uint value)
    {
        nint data = (nint)value;
        _xChangeProperty(dpy, window, property, XA_CARDINAL, 32, PropModeReplace, (byte*)&data, 1);
    }

    /// <summary>设置 ATOM 属性（如 _NET_WM_WINDOW_TYPE）。</summary>
    public static void SetAtomProperty(IntPtr dpy, nuint window, nuint property, nuint value)
    {
        nuint data = value;
        _xChangeProperty(dpy, window, property, XA_ATOM, 32, PropModeReplace, (byte*)&data, 1);
    }

    /// <summary>全透明的光标（抓取期间作为光标，XFixes 不可用时也能隐藏光标）。</summary>
    public static nuint CreateBlankCursor(IntPtr dpy, nuint root)
    {
        byte* bits = stackalloc byte[8];
        for (int i = 0; i < 8; i++) bits[i] = 0;
        nuint pixmap = _xCreateBitmapFromData(dpy, root, bits, 8, 8);
        if (pixmap == None) return None;
        var black = new XColor();
        nuint cursor = _xCreatePixmapCursor(dpy, pixmap, pixmap, &black, &black, 0, 0);
        _xFreePixmap(dpy, pixmap);
        return cursor;
    }

    public static void FreeCursor(IntPtr dpy, nuint cursor)
    {
        if (cursor != None) _xFreeCursor(dpy, cursor);
    }

    // ---------------- libXtst ----------------

    public static bool XTestQuery(IntPtr dpy)
    {
        if (!HasXTest) return false;
        int ev, err, major, minor;
        return _xTestQueryExtension(dpy, &ev, &err, &major, &minor) != False;
    }

    /// <summary>注入的事件不受其他客户端的服务器抓取（XGrabServer）影响。</summary>
    public static void XTestGrabControl(IntPtr dpy)
    {
        if (_xTestGrabControl != null) _xTestGrabControl(dpy, True);
    }

    public static void XTestFakeMotion(IntPtr dpy, int x, int y) => _xTestFakeMotionEvent(dpy, -1, x, y, CurrentTime);

    public static void XTestFakeButton(IntPtr dpy, int button, bool press) =>
        _xTestFakeButtonEvent(dpy, (uint)button, press ? True : False, CurrentTime);

    public static void XTestFakeKey(IntPtr dpy, int keycode, bool press) =>
        _xTestFakeKeyEvent(dpy, (uint)keycode, press ? True : False, CurrentTime);

    // ---------------- libXi ----------------

    /// <summary>协商 XInput 版本（请求 <paramref name="major"/>.<paramref name="minor"/>，返回服务器接受的版本）；不支持时返回 false。</summary>
    public static bool XIQueryVersion(IntPtr dpy, ref int major, ref int minor)
    {
        if (!HasXi) return false;
        int ma = major, mi = minor;
        int status = _xiQueryVersion(dpy, &ma, &mi);
        major = ma;
        minor = mi;
        return status == XSuccess;
    }

    /// <summary>
    /// 在 <paramref name="window"/> 上选择 XI2 事件：主设备的原始事件 <paramref name="rawEvents"/> 与所有设备的
    /// <paramref name="allDeviceEvents"/>（如设备增减）。传空数组即取消选择。
    /// </summary>
    public static bool XISelect(IntPtr dpy, nuint window, ReadOnlySpan<int> rawEvents, ReadOnlySpan<int> allDeviceEvents)
    {
        if (!HasXi) return false;
        byte* masterMask = stackalloc byte[XIMaskLength];
        byte* allMask = stackalloc byte[XIMaskLength];
        for (int i = 0; i < XIMaskLength; i++) masterMask[i] = allMask[i] = 0;
        foreach (var e in rawEvents) masterMask[e >> 3] |= (byte)(1 << (e & 7));
        foreach (var e in allDeviceEvents) allMask[e >> 3] |= (byte)(1 << (e & 7));
        XIEventMask* masks = stackalloc XIEventMask[2];
        masks[0] = new XIEventMask { deviceid = XIAllMasterDevices, mask_len = XIMaskLength, mask = masterMask };
        masks[1] = new XIEventMask { deviceid = XIAllDevices, mask_len = XIMaskLength, mask = allMask };
        return _xiSelectEvents(dpy, window, masks, 2) == XSuccess;
    }

    /// <summary>全部输入设备（id、名称、用途）。</summary>
    public static List<(int Id, string Name, int Use)> XIQueryDevices(IntPtr dpy)
    {
        var list = new List<(int, string, int)>();
        if (!HasXi) return list;
        int count = 0;
        XIDeviceInfo* info = _xiQueryDevice(dpy, XIAllDevices, &count);
        if (info == null) return list;
        try
        {
            for (int i = 0; i < count; i++)
            {
                string name = info[i].name == null ? string.Empty : Marshal.PtrToStringUTF8((IntPtr)info[i].name) ?? string.Empty;
                list.Add((info[i].deviceid, name, info[i].use));
            }
        }
        finally
        {
            _xiFreeDeviceInfo(info);
        }
        return list;
    }

    // ---------------- libXfixes ----------------

    /// <summary>XFIXES 版本（不可用时为 0）。</summary>
    public static int XFixesMajorVersion(IntPtr dpy)
    {
        if (!HasXFixes) return 0;
        int ev, err;
        if (_xFixesQueryExtension(dpy, &ev, &err) == False) return 0;
        int major = 6, minor = 0;
        return _xFixesQueryVersion(dpy, &major, &minor) != False ? major : 0;
    }

    public static void XFixesHideCursor(IntPtr dpy, nuint window) => _xFixesHideCursor(dpy, window);

    public static void XFixesShowCursor(IntPtr dpy, nuint window) => _xFixesShowCursor(dpy, window);

    /// <summary>把窗口的输入区域设为空：鼠标点击穿透（XFIXES ≥ 2）。</summary>
    public static void SetEmptyInputShape(IntPtr dpy, nuint window)
    {
        if (_xFixesCreateRegion == null || _xFixesSetWindowShapeRegion == null || _xFixesDestroyRegion == null) return;
        nuint region = _xFixesCreateRegion(dpy, null, 0);
        if (region == None) return;
        _xFixesSetWindowShapeRegion(dpy, window, ShapeInput, 0, 0, region);
        _xFixesDestroyRegion(dpy, region);
    }

    // ---------------- libXrandr ----------------

    /// <summary>RANDR 版本（不可用时返回 (0, 0)）。</summary>
    public static (int Major, int Minor) XRRVersion(IntPtr dpy)
    {
        if (!HasXRandr) return (0, 0);
        int ev, err;
        if (_xrrQueryExtension(dpy, &ev, &err) == False) return (0, 0);
        int major = 0, minor = 0;
        return _xrrQueryVersion(dpy, &major, &minor) != False ? (major, minor) : (0, 0);
    }

    public static XRRMonitorInfo* XRRGetMonitors(IntPtr dpy, nuint window, out int count)
    {
        int n = 0;
        var p = _xrrGetMonitors(dpy, window, True, &n);
        count = n;
        return p;
    }

    public static void XRRFreeMonitors(XRRMonitorInfo* monitors)
    {
        if (monitors != null) _xrrFreeMonitors(monitors);
    }

    public static XRRScreenResources* XRRGetScreenResources(IntPtr dpy, nuint window, bool current) =>
        current && _xrrGetScreenResourcesCurrent != null ? _xrrGetScreenResourcesCurrent(dpy, window) : _xrrGetScreenResources(dpy, window);

    public static void XRRFreeScreenResources(XRRScreenResources* res)
    {
        if (res != null) _xrrFreeScreenResources(res);
    }

    public static XRRCrtcInfo* XRRGetCrtcInfo(IntPtr dpy, XRRScreenResources* res, nuint crtc) => _xrrGetCrtcInfo(dpy, res, crtc);

    public static void XRRFreeCrtcInfo(XRRCrtcInfo* info)
    {
        if (info != null) _xrrFreeCrtcInfo(info);
    }

    public static XRROutputInfo* XRRGetOutputInfo(IntPtr dpy, XRRScreenResources* res, nuint output) => _xrrGetOutputInfo(dpy, res, output);

    public static void XRRFreeOutputInfo(XRROutputInfo* info)
    {
        if (info != null) _xrrFreeOutputInfo(info);
    }

    public static nuint XRRGetOutputPrimary(IntPtr dpy, nuint window) => _xrrGetOutputPrimary != null ? _xrrGetOutputPrimary(dpy, window) : None;

    // ---------------- libc：输入线程的唤醒与等待 ----------------

    /// <summary>创建非阻塞的 eventfd（失败返回 -1）。</summary>
    public static int CreateEventFd() => HasLibc ? _eventfd(0, EfdNonBlock | EfdCloexec) : -1;

    public static void SignalEventFd(int fd)
    {
        if (fd < 0) return;
        ulong one = 1;
        _write(fd, &one, sizeof(ulong));
    }

    public static void DrainEventFd(int fd)
    {
        if (fd < 0) return;
        ulong value;
        _read(fd, &value, sizeof(ulong));
    }

    public static void CloseFd(int fd)
    {
        if (fd >= 0) _close(fd);
    }

    /// <summary>等待两个 fd 之一可读（fd 为 -1 时忽略），超时 <paramref name="timeoutMs"/> 毫秒。返回可读的 fd 位：1 = 第一个，2 = 第二个。</summary>
    public static int Poll(int fd1, int fd2, int timeoutMs)
    {
        PollFd* fds = stackalloc PollFd[2];
        int n = 0;
        int index1 = -1, index2 = -1;
        if (fd1 >= 0)
        {
            index1 = n;
            fds[n++] = new PollFd { fd = fd1, events = PollIn };
        }
        if (fd2 >= 0)
        {
            index2 = n;
            fds[n++] = new PollFd { fd = fd2, events = PollIn };
        }
        if (n == 0) return 0;
        int r = _poll(fds, (nuint)n, timeoutMs);
        if (r <= 0) return 0;
        int result = 0;
        if (index1 >= 0 && fds[index1].revents != 0) result |= 1;
        if (index2 >= 0 && fds[index2].revents != 0) result |= 2;
        return result;
    }

    private static byte[] Utf8Z(string s)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(s) + 1];
        Encoding.UTF8.GetBytes(s, 0, s.Length, bytes, 0);
        return bytes;
    }
}
