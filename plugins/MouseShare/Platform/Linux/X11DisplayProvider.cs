// =====================================================================================
// X11 显示器枚举（XRandR）。
//   - RandR ≥ 1.5：XRRGetMonitors（活动显示器；拼接屏算一块，克隆到同一 CRTC 的输出算一块）；
//   - RandR 1.2~1.4：逐个 CRTC（XRRGetScreenResourcesCurrent / XRRGetCrtcInfo），名称取第一个输出，XRRGetOutputPrimary 得到主屏；
//   - 都不可用（如没有 RANDR 的服务器）：整个根窗口算一块，id 为 screen0。
// Bounds 为根窗口像素（与 XQueryPointer / XWarpPointer / XTestFakeMotionEvent 同一坐标系）；
// Scale 为全局缩放（X11DisplayMath.ResolveScale：Xft.dpi → GDK_SCALE → QT_SCALE_FACTOR → 物理尺寸估算 → 1）。
// 插件每 2 秒调用一次：复用一个连接（加锁），连接断开时下次调用重连；任何错误都返回空列表。
// 不监听 RRScreenChangeNotify（插件按 2 秒轮询即可感知变化），DisplaysChanged 不会触发。
// =====================================================================================

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MouseShare.Platform.Linux;

/// <summary>X11 显示器枚举（XRandR）。</summary>
public sealed class X11DisplayProvider : IDisplayProvider, IDisposable
{
    private const long RetryIntervalMs = 2000;

    private readonly string? _displayName;
    private readonly object _lock = new();
    private readonly Dictionary<nuint, string> _atomNames = [];
    private IntPtr _dpy;
    private (int Major, int Minor) _randr;
    private long _nextAttempt;
    private bool _disposed;

    public X11DisplayProvider(string? displayName)
    {
        _displayName = displayName;
    }

    /// <summary>传给 XOpenDisplay 的显示名。</summary>
    public string? DisplayName => _displayName;

    public IReadOnlyList<DisplayInfo> GetDisplays()
    {
        if (!OperatingSystem.IsLinux()) return [];
        lock (_lock)
        {
            try
            {
                return Enumerate();
            }
            catch
            {
                Disconnect();
                return [];
            }
        }
    }

    /// <summary>X11 没有逐屏的变化通知需要转发：插件每 2 秒轮询一次。</summary>
    public event Action? DisplaysChanged
    {
        add { }
        remove { }
    }

    [SupportedOSPlatform("linux")]
    private List<DisplayInfo> Enumerate()
    {
        if (!EnsureConnected()) return [];
        nuint root = X11Native.DefaultRootWindow(_dpy);

        var monitors = QueryMonitors(root);
        if (X11Native.IsBroken(_dpy))
        {
            Disconnect();
            return [];
        }

        string? resources = X11Native.GetStringProperty(_dpy, root, X11Native.XA_RESOURCE_MANAGER) ?? X11Native.ResourceManagerString(_dpy);
        double scale = X11DisplayMath.ResolveScale(
            resources,
            Environment.GetEnvironmentVariable("GDK_SCALE"),
            Environment.GetEnvironmentVariable("QT_SCALE_FACTOR"),
            X11DisplayMath.PrimaryPhysicalDpi(monitors));
        return X11DisplayMath.BuildDisplays(monitors, scale);
    }

    [SupportedOSPlatform("linux")]
    private List<X11Monitor> QueryMonitors(nuint root)
    {
        var list = new List<X11Monitor>();
        bool v15 = _randr.Major > 1 || (_randr.Major == 1 && _randr.Minor >= 5);
        bool v12 = _randr.Major > 1 || (_randr.Major == 1 && _randr.Minor >= 2);
        bool v13 = _randr.Major > 1 || (_randr.Major == 1 && _randr.Minor >= 3);

        if (v15 && X11Native.HasRandrMonitors) ReadMonitors(root, list);
        if (list.Count == 0 && v12) ReadCrtcs(root, v13, list);
        if (list.Count == 0 && X11Native.GetGeometry(_dpy, root, out int w, out int h) && w > 0 && h > 0)
        {
            list.Add(new X11Monitor("screen0", 0, 0, w, h, 0, 0, true));
        }
        return list;
    }

    [SupportedOSPlatform("linux")]
    private unsafe void ReadMonitors(nuint root, List<X11Monitor> list)
    {
        var monitors = X11Native.XRRGetMonitors(_dpy, root, out int count);
        if (monitors == null) return;
        try
        {
            for (int i = 0; i < count; i++)
            {
                var m = monitors[i];
                list.Add(new X11Monitor(AtomName(m.name), m.x, m.y, m.width, m.height, m.mwidth, m.mheight, m.primary != 0));
            }
        }
        finally
        {
            X11Native.XRRFreeMonitors(monitors);
        }
    }

    [SupportedOSPlatform("linux")]
    private unsafe void ReadCrtcs(nuint root, bool v13, List<X11Monitor> list)
    {
        var res = X11Native.XRRGetScreenResources(_dpy, root, current: v13);
        if (res == null) return;
        try
        {
            nuint primary = v13 && X11Native.HasRandrOutputPrimary ? X11Native.XRRGetOutputPrimary(_dpy, root) : X11Native.None;
            for (int i = 0; i < res->ncrtc; i++)
            {
                var crtc = X11Native.XRRGetCrtcInfo(_dpy, res, res->crtcs[i]);
                if (crtc == null) continue;
                try
                {
                    // 未启用的 CRTC 没有模式与输出；同一 CRTC 克隆到多个输出时只算一块
                    if (crtc->mode == X11Native.None || crtc->noutput <= 0 || crtc->width == 0 || crtc->height == 0) continue;
                    string name = string.Empty;
                    int mmW = 0, mmH = 0;
                    bool isPrimary = false;
                    for (int j = 0; j < crtc->noutput; j++)
                    {
                        nuint output = crtc->outputs[j];
                        if (output == primary && primary != X11Native.None) isPrimary = true;
                        if (name.Length > 0) continue;
                        var info = X11Native.XRRGetOutputInfo(_dpy, res, output);
                        if (info == null) continue;
                        try
                        {
                            if (info->name != null && info->nameLen > 0)
                                name = Marshal.PtrToStringUTF8((IntPtr)info->name, info->nameLen) ?? string.Empty;
                            mmW = (int)Math.Min(info->mm_width, int.MaxValue);
                            mmH = (int)Math.Min(info->mm_height, int.MaxValue);
                        }
                        finally
                        {
                            X11Native.XRRFreeOutputInfo(info);
                        }
                    }
                    list.Add(new X11Monitor(name, crtc->x, crtc->y, (int)Math.Min(crtc->width, int.MaxValue),
                        (int)Math.Min(crtc->height, int.MaxValue), mmW, mmH, isPrimary));
                }
                finally
                {
                    X11Native.XRRFreeCrtcInfo(crtc);
                }
            }
        }
        finally
        {
            X11Native.XRRFreeScreenResources(res);
        }
    }

    /// <summary>显示器名称 Atom → 字符串（同一连接内 Atom 不变，缓存避免每次往返）。</summary>
    [SupportedOSPlatform("linux")]
    private string AtomName(nuint atom)
    {
        if (atom == X11Native.None) return string.Empty;
        if (_atomNames.TryGetValue(atom, out var cached)) return cached;
        var name = X11Native.GetAtomName(_dpy, atom) ?? string.Empty;
        _atomNames[atom] = name;
        return name;
    }

    [SupportedOSPlatform("linux")]
    private bool EnsureConnected()
    {
        if (_disposed) return false;
        if (_dpy != IntPtr.Zero)
        {
            if (!X11Native.IsBroken(_dpy)) return true;
            Disconnect();
        }
        long now = Environment.TickCount64;
        if (now < _nextAttempt) return false;
        _nextAttempt = now + RetryIntervalMs;

        _dpy = X11Native.OpenDisplay(_displayName);
        if (_dpy == IntPtr.Zero) return false;
        _randr = X11Native.XRRVersion(_dpy);
        return true;
    }

    private void Disconnect()
    {
        var dpy = _dpy;
        _dpy = IntPtr.Zero;
        _atomNames.Clear();
        _randr = (0, 0);
        if (dpy != IntPtr.Zero && OperatingSystem.IsLinux())
        {
            try
            {
                X11Native.CloseDisplay(dpy);
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            Disconnect();
        }
    }
}
