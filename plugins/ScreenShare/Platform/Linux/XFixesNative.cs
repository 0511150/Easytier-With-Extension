// =====================================================================================
// libXfixes 绑定（光标采样）：XFixesQueryExtension / XFixesQueryVersion / XFixesGetCursorImage。
//   - NativeLibrary.TryLoad("libXfixes.so.3")：缺少库只让光标采样不可用（观众端退回本机箭头 / 不叠加），绝不抛 DllNotFoundException。
//   - 只在 X11Worker 的工作线程上、用该线程自己的连接调用（libX11 已先调用 XInitThreads，见 X11Native）。
//   - 结构体布局按 <X11/extensions/Xfixes.h>（LP64：long / unsigned long / Atom / 指针均为 8 字节），见 XFixesCursorImage。
// =====================================================================================

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using EasyTierExt.PluginKit.Setup;

namespace ScreenShare.Platform.Linux;

/// <summary>
/// <c>&lt;X11/extensions/Xfixes.h&gt;</c> 的 XFixesCursorImage（XFixesGetCursorImage 的返回值，整块由库分配，用 XFree 释放）：
/// <code>
/// typedef struct {
///     short           x, y;               // 热点在根窗口上的位置
///     unsigned short  width, height;
///     unsigned short  xhot, yhot;         // 热点相对图像左上角
///     unsigned long   cursor_serial;      // 光标序号：同一光标对象不变
///     unsigned long   *pixels;            // width × height 个 unsigned long，每个的低 32 位为预乘 alpha 的 ARGB
///     Atom            atom;               // XFIXES ≥ 2
///     const char      *name;              // XFIXES ≥ 2
/// } XFixesCursorImage;
/// </code>
/// LP64（x86_64 / aarch64）偏移：x 0、y 2、width 4、height 6、xhot 8、yhot 10、（填充 4 字节）cursor_serial 16、pixels 24、atom 32、name 40，共 48 字节。
/// unsigned long / Atom 用 <see cref="nuint"/>、指针用 <see cref="IntPtr"/>，与 C 的 LP64 宽度一致。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct XFixesCursorImage
{
    public short x;
    public short y;
    public ushort width;
    public ushort height;
    public ushort xhot;
    public ushort yhot;
    public nuint cursor_serial;
    public IntPtr pixels;
    public nuint atom;
    public IntPtr name;
}

[SupportedOSPlatform("linux")]
internal static unsafe class XFixesNative
{
    public const string LibXfixes = "libXfixes.so.3";

    private static readonly object Gate = new();
    private static volatile bool _attempted;
    private static bool _ready;

    // Bool XFixesQueryExtension(Display *dpy, int *event_base, int *error_base)
    private static delegate* unmanaged<IntPtr, int*, int*, int> _queryExtension;
    // Status XFixesQueryVersion(Display *dpy, int *major, int *minor)
    private static delegate* unmanaged<IntPtr, int*, int*, int> _queryVersion;
    // XFixesCursorImage *XFixesGetCursorImage(Display *dpy)
    private static delegate* unmanaged<IntPtr, XFixesCursorImage*> _getCursorImage;

    /// <summary>加载 libXfixes 并解析所需函数（只尝试一次）；失败返回 false。</summary>
    public static bool EnsureLoaded()
    {
        if (_attempted) return _ready;
        lock (Gate)
        {
            if (!_attempted)
            {
                try
                {
                    _ready = Load();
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

    private static bool Load()
    {
        if (!BundledNative.TryLoadLibrary(LibXfixes, out var lib) && !BundledNative.TryLoadLibrary("libXfixes.so", out lib))
        {
            return false;
        }
        if (!NativeLibrary.TryGetExport(lib, "XFixesQueryExtension", out var queryExtension) || queryExtension == IntPtr.Zero ||
            !NativeLibrary.TryGetExport(lib, "XFixesQueryVersion", out var queryVersion) || queryVersion == IntPtr.Zero ||
            !NativeLibrary.TryGetExport(lib, "XFixesGetCursorImage", out var getCursorImage) || getCursorImage == IntPtr.Zero)
        {
            return false;
        }
        _queryExtension = (delegate* unmanaged<IntPtr, int*, int*, int>)queryExtension;
        _queryVersion = (delegate* unmanaged<IntPtr, int*, int*, int>)queryVersion;
        _getCursorImage = (delegate* unmanaged<IntPtr, XFixesCursorImage*>)getCursorImage;
        return true;
    }

    /// <summary>该连接的服务器启用了 XFIXES 且版本 ≥ 1（XFixesGetCursorImage 自 1.0 起提供）。</summary>
    public static bool QueryCursorImageSupport(IntPtr dpy)
    {
        if (dpy == IntPtr.Zero || !EnsureLoaded()) return false;
        int eventBase, errorBase;
        if (_queryExtension(dpy, &eventBase, &errorBase) == 0) return false;
        int major = 0, minor = 0;
        return _queryVersion(dpy, &major, &minor) != 0 && major >= 1;
    }

    /// <summary>当前光标的位置、热点、序号与图像；失败返回 null。结果用 <see cref="X11Native.Free"/> 释放。</summary>
    public static XFixesCursorImage* GetCursorImage(IntPtr dpy) => _getCursorImage(dpy);
}
