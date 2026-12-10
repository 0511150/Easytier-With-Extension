using System.Runtime.Versioning;
using System.Text;
using ScreenShare.Platform.Unix;

namespace ScreenShare.Platform.Linux;

/// <summary>
/// 基于一个 <see cref="X11Connection"/> 的查询：显示器（XRandR）、可共享窗口（EWMH）、窗口几何与区域截图（XGetImage）。
/// 只在对应 <see cref="X11Worker"/> 的线程上调用；所有方法不抛异常（X 协议错误由全局错误处理器吞掉，表现为返回失败）。
/// </summary>
[SupportedOSPlatform("linux")]
internal static unsafe class X11Desktop
{
    /// <summary>主程序（Avalonia 界面）的进程名与 WM_CLASS。</summary>
    public const string HostProcessName = "EasyTierClient";

    private const int MaxWindows = 256;

    // ---------------- 显示器 ----------------

    /// <summary>根窗口（整个 X 屏幕）当前尺寸；每次都向服务器查询（XRandR 改分辨率后立即生效）。</summary>
    public static (int Width, int Height) RootSize(X11Connection c) =>
        X11Native.GetWindowAttributes(c.Display, c.Root, out var attrs) ? (attrs.width, attrs.height) : (0, 0);

    /// <summary>显示器列表：XRRGetMonitors（RandR 1.5）→ 输出 / CRTC（RandR 1.2）→ 整个根窗口。</summary>
    public static List<CapturableMonitorInfo> GetMonitors(X11Connection c)
    {
        var (rootW, rootH) = RootSize(c);
        List<X11MonitorGeometry>? raw = null;
        if (c.HasRandrMonitors)
        {
            raw = X11Native.GetRandrMonitors(c.Display, c.Root);
        }
        if ((raw is null || raw.Count == 0) && c.HasRandr)
        {
            raw = X11Native.GetRandrCrtcOutputs(c.Display, c.Root);
        }
        return LinuxGeometry.BuildMonitorList(raw ?? [], rootW, rootH);
    }

    // ---------------- 窗口 ----------------

    /// <summary>
    /// 可共享的窗口（上层在前，本进程与主程序的窗口排在最后）：_NET_CLIENT_LIST_STACKING / _NET_CLIENT_LIST 中
    /// 可见（已映射、未最小化）、不是 Dock / 桌面 / 菜单等辅助窗口、不跳过任务栏、有标题的窗口。
    /// 窗口管理器不支持 EWMH 时退化为根窗口下带 WM_STATE 的顶层窗口。
    /// </summary>
    public static List<CapturableWindowInfo> GetWindows(X11Connection c, int selfPid)
    {
        var ids = ReadWindowList(c, "_NET_CLIENT_LIST_STACKING") ?? ReadWindowList(c, "_NET_CLIENT_LIST");
        List<nuint> ordered;
        if (ids is { Count: > 0 })
        {
            ordered = [.. ids];
            ordered.Reverse(); // 叠放顺序自底向上 → 上层在前
        }
        else
        {
            ordered = FindClientWindowsByTree(c);
        }

        var result = new List<CapturableWindowInfo>();
        var seen = new HashSet<nuint>();
        foreach (var window in ordered)
        {
            if (result.Count >= MaxWindows) break;
            if (window == 0 || !seen.Add(window)) continue;
            var info = DescribeWindow(c, window, selfPid);
            if (info is not null) result.Add(info);
        }
        return [.. result.OrderBy(w => w.IsSelfProcess ? 1 : 0)];
    }

    private static CapturableWindowInfo? DescribeWindow(X11Connection c, nuint window, int selfPid)
    {
        if (!X11Native.GetWindowAttributes(c.Display, window, out var attrs)) return null;
        if (attrs.map_state != X11Native.IsViewable || attrs.@class == X11Native.InputOnly) return null;
        if (attrs.width < 2 || attrs.height < 2) return null;

        var states = ReadAtomNames(c, window, "_NET_WM_STATE");
        if (!LinuxWindowFilter.IsListedState(states)) return null;
        var types = ReadAtomNames(c, window, "_NET_WM_WINDOW_TYPE");
        if (!LinuxWindowFilter.IsCapturableType(types)) return null;

        var title = (ReadText(c, window, "_NET_WM_NAME") ?? ReadText(c, window, "WM_NAME"))?.Trim();
        if (string.IsNullOrWhiteSpace(title)) return null;

        int pid = ReadCardinal(c, window, "_NET_WM_PID") is { } p and > 0 and <= int.MaxValue ? (int)p : 0;
        var (instance, className) = ReadWmClass(c, window);
        string? comm = pid > 0 ? LinuxWindowFilter.ReadProcessName(pid) : null;
        string processName = LinuxWindowFilter.ProcessName(comm, className, instance);
        bool isSelf = LinuxWindowFilter.IsSelfWindow(pid, selfPid, comm, instance, className, HostProcessName);
        return new CapturableWindowInfo((long)window, title, processName, MonitorListing.WindowLabel(processName, title), isSelf);
    }

    /// <summary>窗口是否存在（XGetWindowAttributes 成功）。</summary>
    public static bool WindowExists(X11Connection c, nuint window) =>
        window != 0 && X11Native.GetWindowAttributes(c.Display, window, out _);

    /// <summary>
    /// 窗口当前状态：是否存在、是否可见（已映射且未最小化）、客户区、窗口矩形（含窗口管理器边框、去掉客户端阴影）
    /// 与可采集区域（窗口矩形裁到屏幕内）。坐标由 XGetWindowAttributes + XTranslateCoordinates 求得。
    /// </summary>
    public static LinuxWindowState QueryWindow(X11Connection c, nuint window)
    {
        if (window == 0 || !X11Native.GetWindowAttributes(c.Display, window, out var attrs)) return LinuxWindowState.Missing;
        if (!X11Native.TranslateCoordinates(c.Display, window, c.Root, 0, 0, out int x, out int y))
        {
            return WindowExists(c, window) ? new LinuxWindowState(true, false, default, default, null) : LinuxWindowState.Missing;
        }

        var client = new ScreenRect(x, y, attrs.width, attrs.height);
        bool viewable = attrs.map_state == X11Native.IsViewable &&
                        LinuxWindowFilter.IsListedState(ReadAtomNames(c, window, "_NET_WM_STATE"), allowSkipTaskbar: true);
        var wmFrame = FrameExtents.FromCardinals(ReadCardinals(c, window, "_NET_FRAME_EXTENTS"));
        var shadow = FrameExtents.FromCardinals(ReadCardinals(c, window, "_GTK_FRAME_EXTENTS"));
        var frame = LinuxGeometry.VisibleWindowRect(client, wmFrame, shadow);
        var (rootW, rootH) = RootSize(c);
        var region = viewable ? LinuxGeometry.ClipToRoot(frame, rootW, rootH) : null;
        return new LinuxWindowState(true, viewable, client, frame, region);
    }

    public static bool IsWindowAtPoint(X11Connection c, nuint window, int x, int y)
    {
        if (!X11Native.TranslateCoordinates(c.Display, c.Root, c.Root, x, y, out _, out _, out nuint hit) || hit == 0)
            return false;

        // A reparenting window manager puts the client below the top-level frame.
        // Comparing the frame also allows its title bar and resize borders.
        for (nuint current = window; current != 0 && current != c.Root;)
        {
            nuint parent = X11Native.GetParentWindow(c.Display, current);
            if (parent == c.Root) return current == hit;
            current = parent;
        }

        return false;
    }

    /// <summary>采集参数所需的屏幕信息：显示器列表与根窗口尺寸（一次查询）。</summary>
    public static (List<CapturableMonitorInfo> Monitors, int RootWidth, int RootHeight) QueryScreens(X11Connection c)
    {
        var (rootW, rootH) = RootSize(c);
        return (GetMonitors(c), rootW, rootH);
    }

    // ---------------- 截图 ----------------

    /// <summary>
    /// 从根窗口读取一块区域（屏幕上实际看到的内容，XGetImage ZPixmap），直接缩成 <paramref name="width"/>×<paramref name="height"/> 的
    /// 缩略图（紧凑 BGRA，等比缩放、居中、四周填黑，见 <see cref="BgraImage.FitInto"/>）；失败返回 null。
    /// 最常见的 BGRX 格式直接从 XImage 的内存缩放，不复制整块屏幕的像素。
    /// </summary>
    public static byte[]? CaptureThumbnail(X11Connection c, ScreenRect region, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        var (rootW, rootH) = RootSize(c);
        if (LinuxGeometry.ClipToRoot(region, rootW, rootH) is not { } clipped) return null;
        var image = X11Native.GetImage(c.Display, c.Root, clipped.Left, clipped.Top, clipped.Width, clipped.Height);
        if (image == null) return null;
        try
        {
            int w = image->width, h = image->height, stride = image->bytes_per_line;
            if (w <= 0 || h <= 0 || stride <= 0 || image->data == null || image->format != X11Native.ZPixmap) return null;
            long size = (long)stride * h;
            if (size > int.MaxValue) return null;
            var data = new ReadOnlySpan<byte>(image->data, (int)size);
            bool msbFirst = image->byte_order == X11Native.MSBFirst;
            ulong r = image->red_mask, g = image->green_mask, b = image->blue_mask;
            if (X11PixelConverter.IsNativeBgra(image->bits_per_pixel, msbFirst, r, g, b))
            {
                return BgraImage.FitInto(data, w, h, stride, width, height);
            }
            var converted = X11PixelConverter.ToBgra(data, w, h, stride, image->bits_per_pixel, msbFirst, r, g, b);
            return converted is null ? null : BgraImage.FitInto(converted, w, h, w * 4, width, height);
        }
        finally
        {
            X11Native.DestroyImage(image);
        }
    }

    // ---------------- 属性读取 ----------------

    /// <summary>根窗口上的窗口列表属性；不存在、类型不符或为空时返回 null（调用方据此换用下一个来源）。</summary>
    private static List<nuint>? ReadWindowList(X11Connection c, string property)
    {
        if (!X11Native.TryGetProperty(c.Display, c.Root, c.Atom(property), X11Native.XA_WINDOW, 1 << 16, out var value) ||
            value.Format != 32 || value.Items.Length == 0)
        {
            return null;
        }
        return value.Items.Select(v => (nuint)v).ToList();
    }

    private static List<string> ReadAtomNames(X11Connection c, nuint window, string property)
    {
        var names = new List<string>();
        if (!X11Native.TryGetProperty(c.Display, window, c.Atom(property), X11Native.XA_ATOM, 64, out var value) || value.Format != 32)
        {
            return names;
        }
        foreach (var atom in value.Items)
        {
            if (c.AtomName((nuint)atom) is { } name) names.Add(name);
        }
        return names;
    }

    private static List<ulong>? ReadCardinals(X11Connection c, nuint window, string property)
    {
        if (!X11Native.TryGetProperty(c.Display, window, c.Atom(property), X11Native.XA_CARDINAL, 16, out var value) || value.Format != 32)
        {
            return null;
        }
        return [.. value.Items];
    }

    private static ulong? ReadCardinal(X11Connection c, nuint window, string property) =>
        ReadCardinals(c, window, property) is { Count: > 0 } values ? values[0] : null;

    /// <summary>文本属性：UTF8_STRING 按 UTF-8，STRING 按 Latin-1，COMPOUND_TEXT 能按 UTF-8 解码就按 UTF-8，否则按 Latin-1。</summary>
    private static string? ReadText(X11Connection c, nuint window, string property)
    {
        if (!X11Native.TryGetProperty(c.Display, window, c.Atom(property), X11Native.AnyPropertyType, 4096, out var value) ||
            value.Format != 8 || value.Bytes.Length == 0)
        {
            return null;
        }
        var bytes = value.Bytes.AsSpan();
        int nul = bytes.IndexOf((byte)0);
        if (nul >= 0) bytes = bytes[..nul];
        if (bytes.IsEmpty) return null;
        if (value.Type == X11Native.XA_STRING) return Encoding.Latin1.GetString(bytes);
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    /// <summary>WM_CLASS：两个以 NUL 结尾的字符串（实例名、类名）。</summary>
    private static (string? Instance, string? ClassName) ReadWmClass(X11Connection c, nuint window)
    {
        if (!X11Native.TryGetProperty(c.Display, window, c.Atom("WM_CLASS"), X11Native.XA_STRING, 256, out var value) || value.Format != 8)
        {
            return (null, null);
        }
        var parts = Encoding.Latin1.GetString(value.Bytes).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return (parts.Length > 0 ? parts[0] : null, parts.Length > 1 ? parts[1] : null);
    }

    /// <summary>窗口管理器不支持 EWMH 时：根窗口的子窗口（或其子窗口）中带 WM_STATE 的就是客户端窗口。上层在前。</summary>
    private static List<nuint> FindClientWindowsByTree(X11Connection c)
    {
        var result = new List<nuint>();
        var children = X11Native.QueryTreeChildren(c.Display, c.Root);
        if (children is null) return result;
        nuint wmState = c.Atom("WM_STATE");
        for (int i = children.Length - 1; i >= 0; i--)
        {
            var top = children[i];
            if (HasProperty(c, top, wmState))
            {
                result.Add(top);
                continue;
            }
            var grandChildren = X11Native.QueryTreeChildren(c.Display, top);
            if (grandChildren is null) continue;
            for (int j = grandChildren.Length - 1; j >= 0; j--)
            {
                if (HasProperty(c, grandChildren[j], wmState))
                {
                    result.Add(grandChildren[j]);
                    break;
                }
            }
        }
        return result;
    }

    private static bool HasProperty(X11Connection c, nuint window, nuint property) =>
        X11Native.TryGetProperty(c.Display, window, property, X11Native.AnyPropertyType, 1, out _);
}
