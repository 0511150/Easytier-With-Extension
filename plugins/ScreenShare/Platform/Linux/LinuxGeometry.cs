using System.Globalization;
using System.Text;

namespace ScreenShare.Platform.Linux;

/// <summary>XRandR 给出的一个显示器（输出）：名称（如 HDMI-1）与根窗口坐标系中的几何（物理像素）。</summary>
public readonly record struct X11MonitorGeometry(string Name, int X, int Y, int Width, int Height, bool Primary);

/// <summary>窗口边距（左、右、上、下，像素）：_NET_FRAME_EXTENTS（窗口管理器加的标题栏 / 边框）或 _GTK_FRAME_EXTENTS（客户端阴影）。</summary>
public readonly record struct FrameExtents(int Left, int Right, int Top, int Bottom)
{
    /// <summary>由 CARDINAL[4] 属性值构造；数量不足或数值异常（超过 4096）时返回 null。</summary>
    public static FrameExtents? FromCardinals(IReadOnlyList<ulong>? values)
    {
        if (values is not { Count: >= 4 }) return null;
        for (int i = 0; i < 4; i++)
        {
            if (values[i] > 4096) return null;
        }
        return new FrameExtents((int)values[0], (int)values[1], (int)values[2], (int)values[3]);
    }
}

/// <summary>
/// 一个窗口的当前状态：是否存在、是否可见（已映射且未最小化）、客户区、窗口在屏幕上的完整矩形
/// （<see cref="Frame"/>：含窗口管理器边框、去掉客户端阴影，未裁剪）与“可采集区域”（<see cref="Frame"/> 裁到根窗口范围内；
/// 不可见或完全在屏幕外时为 null）。
/// </summary>
public readonly record struct LinuxWindowState(bool Exists, bool Viewable, ScreenRect Client, ScreenRect Frame, ScreenRect? Region)
{
    public static LinuxWindowState Missing { get; } = new(false, false, default, default, null);

    /// <summary>可以按区域采集：可见且至少有一部分在屏幕内。</summary>
    public bool IsCapturable => Exists && Viewable && Region is { Width: > 0, Height: > 0 };
}

/// <summary>X11 坐标、显示器列表与采集区域的纯函数（任何系统上都能测试）。</summary>
public static class LinuxGeometry
{
    /// <summary>
    /// 窗口在屏幕上的可见矩形（与 Windows 版 DWMWA_EXTENDED_FRAME_BOUNDS 对应）：
    /// 客户区按 _NET_FRAME_EXTENTS 向外扩出标题栏与边框，再按 _GTK_FRAME_EXTENTS 向内去掉客户端绘制的阴影。
    /// </summary>
    public static ScreenRect VisibleWindowRect(ScreenRect client, FrameExtents? wmFrame, FrameExtents? clientShadow)
    {
        int left = client.Left, top = client.Top, right = client.Left + client.Width, bottom = client.Top + client.Height;
        if (wmFrame is { } f)
        {
            left -= f.Left;
            top -= f.Top;
            right += f.Right;
            bottom += f.Bottom;
        }
        if (clientShadow is { } s && s.Left + s.Right < right - left && s.Top + s.Bottom < bottom - top)
        {
            left += s.Left;
            top += s.Top;
            right -= s.Right;
            bottom -= s.Bottom;
        }
        return new ScreenRect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    /// <summary>裁到根窗口（整个 X 屏幕）范围内；没有交集时返回 null。x11grab 只能抓屏幕内的区域。</summary>
    public static ScreenRect? ClipToRoot(ScreenRect rect, int rootWidth, int rootHeight)
    {
        int left = Math.Max(0, rect.Left);
        int top = Math.Max(0, rect.Top);
        int right = Math.Min(rootWidth, rect.Left + rect.Width);
        int bottom = Math.Min(rootHeight, rect.Top + rect.Height);
        if (right - left < 1 || bottom - top < 1) return null;
        return new ScreenRect(left, top, right - left, bottom - top);
    }

    /// <summary>
    /// 显示器标识：输出名的 FNV-1a 哈希（31 位，大于 0）。XRandR 没有跨次启动不变的句柄，用名称哈希保证
    /// 同一输出在重启、热插拔后标识不变（界面卡片 id 为 <c>mon:{Id}</c>，设置里也据此记住所选屏幕）。
    /// </summary>
    public static long MonitorId(string name)
    {
        uint hash = 2166136261;
        foreach (byte b in Encoding.UTF8.GetBytes(name ?? string.Empty))
        {
            hash ^= b;
            hash *= 16777619;
        }
        long id = hash & 0x7FFF_FFFF;
        return id == 0 ? 1 : id;
    }

    /// <summary>
    /// XRandR 输出 → 界面显示器列表：去掉零尺寸与重复（镜像）项，标识为名称哈希（冲突时顺延），
    /// 没有主屏时把包含原点（否则最左上）的一块视为主屏，最后按 <see cref="MonitorListing.SortAndLabel"/> 排序并生成标签。
    /// 一个输出也没有时退化为整个根窗口一块屏。
    /// </summary>
    public static List<CapturableMonitorInfo> BuildMonitorList(IReadOnlyList<X11MonitorGeometry> raw, int rootWidth, int rootHeight)
    {
        var items = new List<X11MonitorGeometry>();
        var seenRects = new HashSet<(int, int, int, int)>();
        foreach (var m in raw)
        {
            if (m.Width <= 0 || m.Height <= 0) continue;
            if (!seenRects.Add((m.X, m.Y, m.Width, m.Height))) continue;
            items.Add(m);
        }
        if (items.Count == 0 && rootWidth > 0 && rootHeight > 0)
        {
            items.Add(new X11MonitorGeometry("screen", 0, 0, rootWidth, rootHeight, true));
        }

        int primaryIndex = items.FindIndex(m => m.Primary);
        if (primaryIndex < 0 && items.Count > 0)
        {
            primaryIndex = items.FindIndex(m => m.X <= 0 && m.Y <= 0 && m.X + m.Width > 0 && m.Y + m.Height > 0);
            if (primaryIndex < 0)
            {
                primaryIndex = items
                    .Select((m, i) => (m, i))
                    .OrderBy(t => t.m.Y).ThenBy(t => t.m.X)
                    .First().i;
            }
        }

        var usedIds = new HashSet<long>();
        var list = new List<CapturableMonitorInfo>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var m = items[i];
            string name = string.IsNullOrWhiteSpace(m.Name) ? $"screen-{i + 1}" : m.Name.Trim();
            long id = MonitorId(name);
            while (!usedIds.Add(id))
            {
                id = id >= 0x7FFF_FFFF ? 1 : id + 1;
            }
            list.Add(new CapturableMonitorInfo(id, name, m.X, m.Y, m.Width, m.Height, i == primaryIndex, string.Empty));
        }
        return MonitorListing.SortAndLabel(list);
    }

    /// <summary>按标识 → 设备名 → 主屏 → 第一块的顺序找到采集目标对应的显示器；列表为空时返回 null。</summary>
    public static CapturableMonitorInfo? ResolveMonitor(IReadOnlyList<CapturableMonitorInfo> monitors, long monitorId, string? deviceName)
    {
        if (monitors.Count == 0) return null;
        if (monitorId != 0 && monitors.FirstOrDefault(m => m.Id == monitorId) is { } byId) return byId;
        if (!string.IsNullOrWhiteSpace(deviceName) &&
            monitors.FirstOrDefault(m => string.Equals(m.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase)) is { } byName)
        {
            return byName;
        }
        return monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
    }

    public static ScreenRect ToRect(CapturableMonitorInfo monitor) => new(monitor.Left, monitor.Top, monitor.Width, monitor.Height);

    /// <summary>
    /// 归一化坐标（0~1，相对采集区域）→ 根窗口像素坐标：x = 左 + ⌊nx × 宽⌋，限制在区域内（右 / 下边界取最后一个像素）。
    /// </summary>
    public static (int X, int Y) MapToRoot(ScreenRect region, double normalizedX, double normalizedY)
    {
        static int Axis(int origin, int size, double value)
        {
            if (size <= 0) return origin;
            double v = double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 0.0;
            int offset = (int)Math.Floor(v * size);
            return origin + Math.Clamp(offset, 0, size - 1);
        }

        return (Axis(region.Left, region.Width, normalizedX), Axis(region.Top, region.Height, normalizedY));
    }

    /// <summary>Map within the captured region and require the resulting pixel to still be inside the window.</summary>
    public static (int X, int Y)? MapWindowPoint(ScreenRect captured, ScreenRect current, double x, double y,
        bool requiresCurrentCapture)
    {
        if (captured.Width <= 0 || captured.Height <= 0 || (requiresCurrentCapture && captured != current) ||
            !(x >= 0 && x <= 1 && y >= 0 && y <= 1))
            return null;

        var point = MapToRoot(captured, x, y);
        return point.X >= current.Left && point.X < (long)current.Left + current.Width &&
               point.Y >= current.Top && point.Y < (long)current.Top + current.Height
            ? point
            : null;
    }

    /// <summary>
    /// 根窗口像素坐标 → 相对采集区域的 0–1 坐标（<see cref="MapToRoot"/> 的逆运算，远控注入与光标采样因此是同一坐标系）：
    /// x = (rootX − 左) / 宽，像素左上角对齐（与 Windows 版 WindowsCaptureGeometry.ToSourceCoordinates 一致）；区域外的点超出 0–1，不截断。
    /// </summary>
    public static (double X, double Y) ToSourceCoordinates(ScreenRect region, int rootX, int rootY) =>
        ((rootX - region.Left) / (double)Math.Max(1, region.Width), (rootY - region.Top) / (double)Math.Max(1, region.Height));

    /// <summary>
    /// 采集中目标向 <see cref="Unix.IFfmpegCaptureBackend.GetTargetBounds"/> 报告的矩形。
    /// FfmpegVideoStreamer 只在尺寸变化时重启采集，而 x11grab 抓的是固定的屏幕区域：
    /// <list type="bullet">
    ///   <item>目标不可见（最小化、在其他工作区、完全移出屏幕）：报告 0×0，正在抓区域时据此重启为黑色占位画面；</item>
    ///   <item>目标移动了位置：报告 0×0（保留新位置），促使管线按新位置重启采集；
    ///   远控按住鼠标键时（<paramref name="holdPosition"/>，如远程拖动标题栏）暂不跟随，松开后再重启，避免拖动中坐标基准突变；</item>
    ///   <item>其余情况报告当前区域（尺寸变化同样会重启）。</item>
    /// </list>
    /// </summary>
    /// <param name="capturing">正在采集的区域；正在显示占位画面时为 <see cref="ScreenRect"/> 0×0；还没开始采集时为 null。</param>
    /// <param name="current">目标当前的可采集区域；不可见时为 null。</param>
    public static ScreenRect ReportedBounds(ScreenRect? capturing, ScreenRect? current, bool holdPosition)
    {
        var empty = new ScreenRect(0, 0, 0, 0);
        if (current is not { Width: > 0, Height: > 0 } now)
        {
            return empty;
        }
        if (capturing is { Width: > 0, Height: > 0 } active &&
            (active.Left != now.Left || active.Top != now.Top) &&
            !holdPosition)
        {
            return new ScreenRect(now.Left, now.Top, 0, 0);
        }
        return now;
    }
}

/// <summary>x11grab / 占位画面的 ffmpeg 输入参数（纯函数）。</summary>
public static class X11GrabArgs
{
    /// <summary>x11grab 的输入地址：“显示名+X,Y”，如 “:0+1920,0”。</summary>
    public static string DisplayUrl(string display, int x, int y) =>
        $"{display.Trim()}+{x.ToString(CultureInfo.InvariantCulture)},{y.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// 抓取根窗口上的一块区域（显示器或窗口所在位置）：
    /// <c>-f x11grab -framerate F -draw_mouse 0 -video_size WxH -i :0+X,Y</c>。x11grab 按帧率持续出帧（画面静止时也会出帧）。
    /// 画面不含光标（“使用主控端鼠标”）：光标位置与形状由 <see cref="LinuxCursorSource"/> 用 XFixes 单独采样发送。
    /// </summary>
    public static List<string> Region(string display, ScreenRect region, int fps) =>
    [
        "-f", "x11grab",
        "-framerate", Math.Clamp(fps, 1, 240).ToString(CultureInfo.InvariantCulture),
        "-draw_mouse", "0",
        "-video_size", Size(region.Width, region.Height),
        "-i", DisplayUrl(display, region.Left, region.Top)
    ];

    /// <summary>缩略图兜底（XGetImage 失败时）：x11grab 抓一帧，不画鼠标。</summary>
    public static List<string> Snapshot(string display, ScreenRect region) =>
    [
        "-f", "x11grab",
        "-draw_mouse", "0",
        "-video_size", Size(region.Width, region.Height),
        "-i", DisplayUrl(display, region.Left, region.Top)
    ];

    /// <summary>
    /// 窗口暂时不可见（最小化、在其他工作区）时的黑色占位画面：按实时速度输出指定尺寸与帧率的纯黑帧，
    /// 尺寸沿用窗口的尺寸，避免观众端反复切换分辨率。
    /// </summary>
    public static List<string> Placeholder(int width, int height, int fps) =>
    [
        "-re",
        "-f", "lavfi",
        "-i", $"color=c=black:s={Size(width, height)}:r={Math.Clamp(fps, 1, 240).ToString(CultureInfo.InvariantCulture)}"
    ];

    private static string Size(int width, int height) =>
        $"{Math.Max(2, width).ToString(CultureInfo.InvariantCulture)}x{Math.Max(2, height).ToString(CultureInfo.InvariantCulture)}";
}
