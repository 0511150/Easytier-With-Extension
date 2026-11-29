// ============================================================================================
// macOS 显示器：CGGetActiveDisplayList 枚举，几何换算为纯函数（Windows 上也能单元测试）。
//   - 顺序：CGGetActiveDisplayList 的顺序（第一个是主屏）。ffmpeg avfoundation 的 “Capture screen N” 与
//     screencapture -D N+1 都按这个顺序编号，所以 ScreenIndex 取在完整列表中的位置（含镜像屏）。
//   - 单位：CGDisplayBounds 为全局“点”（主屏左上角为原点，y 向下）；像素尺寸取当前显示模式的
//     CGDisplayModeGetPixelWidth / Height（Retina 为点数 × 2，缩放模式下为渲染缓冲的尺寸，与 avfoundation 采集到的画面一致），
//     取不到时退回 CGDisplayPixelsWide / High。界面与远控坐标换算用的“物理像素”矩形 = 点坐标 × 该屏缩放比。
//   - 镜像屏（CGDisplayMirrorsDisplay ≠ 0）画面与被镜像的屏幕相同，不列入可共享的显示器。
//   - DeviceName：显示器 UUID（CGDisplayCreateUUIDFromDisplayID，跨次启动稳定）；取不到时为 “display-厂商-型号-序列号”。
// ============================================================================================

using System.Globalization;
using System.Runtime.Versioning;

namespace ScreenShare.Platform.MacOS;

/// <summary>一块活动显示器（CoreGraphics）。</summary>
/// <param name="Id">CGDirectDisplayID（&gt; 0），即 <see cref="CapturableMonitorInfo.Id"/>。</param>
/// <param name="ScreenIndex">在 CGGetActiveDisplayList 中的位置（avfoundation 的 “Capture screen N”）。</param>
/// <param name="X">全局点坐标（CGDisplayBounds）。</param>
/// <param name="PixelWidth">当前显示模式的像素宽（avfoundation 采集画面的宽）。</param>
public sealed record MacDisplayInfo(
    uint Id,
    int ScreenIndex,
    double X,
    double Y,
    double Width,
    double Height,
    int PixelWidth,
    int PixelHeight,
    bool IsMain,
    bool IsMirror,
    string DeviceName)
{
    /// <summary>点 → 像素的缩放比（Retina 为 2）；尺寸无效时为 1。</summary>
    public double Scale => Width > 0 && PixelWidth > 0 ? PixelWidth / Width : 1.0;
}

/// <summary>显示器几何与选择（纯函数）以及 CoreGraphics 枚举（仅 macOS）。</summary>
public static class MacDisplays
{
    /// <summary>最多枚举的显示器数。</summary>
    public const int MaxDisplays = 32;

    /// <summary>
    /// 显示器的“物理像素”矩形：左上角 = 点坐标 × 缩放比（四舍五入），尺寸 = 显示模式像素尺寸。
    /// 混合缩放比的多屏环境里没有统一的像素坐标系，这里的左上角只用于排序与几何变化检测。
    /// </summary>
    public static ScreenRect PixelBounds(MacDisplayInfo display)
    {
        double scale = display.Scale;
        int width = display.PixelWidth > 0 ? display.PixelWidth : (int)Math.Round(display.Width);
        int height = display.PixelHeight > 0 ? display.PixelHeight : (int)Math.Round(display.Height);
        return new ScreenRect(
            (int)Math.Round(display.X * scale),
            (int)Math.Round(display.Y * scale),
            Math.Max(0, width),
            Math.Max(0, height));
    }

    /// <summary>可共享的显示器列表：去掉镜像屏与尺寸无效的屏，主屏在前，生成“屏幕 N · 主屏 (W×H)”标签。</summary>
    public static List<CapturableMonitorInfo> ToMonitorList(IEnumerable<MacDisplayInfo> displays)
    {
        var monitors = new List<CapturableMonitorInfo>();
        foreach (var d in displays)
        {
            if (d.IsMirror || d.Id == 0) continue;
            var rect = PixelBounds(d);
            if (rect.Width <= 0 || rect.Height <= 0) continue;
            monitors.Add(new CapturableMonitorInfo(d.Id, d.DeviceName, rect.Left, rect.Top, rect.Width, rect.Height, d.IsMain, string.Empty));
        }
        return MonitorListing.SortAndLabel(monitors);
    }

    /// <summary>
    /// 找到采集目标对应的显示器：先按 CGDirectDisplayID，再按设备名（显示器重新连接后 ID 可能变化）；
    /// 两者都没给（尚未选择）时取主屏。指定的显示器已不存在时返回 null（不擅自改为共享其他屏幕）。
    /// </summary>
    public static MacDisplayInfo? Resolve(IReadOnlyList<MacDisplayInfo> displays, long monitorId, string? monitorDevice)
    {
        if (displays.Count == 0) return null;
        if (monitorId > 0 && monitorId <= uint.MaxValue)
        {
            var byId = displays.FirstOrDefault(d => d.Id == (uint)monitorId);
            if (byId is not null) return byId;
        }
        if (!string.IsNullOrWhiteSpace(monitorDevice))
        {
            var byName = displays.FirstOrDefault(d => string.Equals(d.DeviceName, monitorDevice, StringComparison.OrdinalIgnoreCase));
            if (byName is not null) return byName;
        }
        if (monitorId <= 0 && string.IsNullOrWhiteSpace(monitorDevice))
        {
            return displays.FirstOrDefault(d => d.IsMain) ?? displays[0];
        }
        return null;
    }

    /// <summary>
    /// 归一化坐标（相对显示器内容 0~1）→ 全局点坐标（CGEventPost 使用的坐标系）。超出范围时夹到显示器内，
    /// 右 / 下边缘取最后一个点，避免光标越过边界跑到相邻的显示器上。
    /// </summary>
    public static (double X, double Y) ToGlobalPoint(double left, double top, double width, double height, double sourceX, double sourceY)
    {
        double nx = double.IsFinite(sourceX) ? Math.Clamp(sourceX, 0, 1) : 0;
        double ny = double.IsFinite(sourceY) ? Math.Clamp(sourceY, 0, 1) : 0;
        double maxX = left + Math.Max(0, width - 1);
        double maxY = top + Math.Max(0, height - 1);
        return (Math.Clamp(left + nx * width, left, maxX), Math.Clamp(top + ny * height, top, maxY));
    }

    /// <summary>没有 UUID 时的设备名：“display-厂商-型号-序列号”（十六进制）。</summary>
    public static string FallbackDeviceName(uint vendor, uint model, uint serial, uint displayId) =>
        vendor == 0 && model == 0 && serial == 0
            ? "display-" + displayId.ToString(CultureInfo.InvariantCulture)
            : $"display-{vendor:x}-{model:x}-{serial:x}";

    // ---------------- CoreGraphics 枚举（仅 macOS） ----------------

    /// <summary>当前活动显示器（按 CGGetActiveDisplayList 顺序）。非 macOS、框架不可用或出错时返回空列表，不抛异常。</summary>
    public static IReadOnlyList<MacDisplayInfo> Enumerate()
    {
        if (!OperatingSystem.IsMacOS()) return [];
        try
        {
            return MacNative.IsAvailable ? EnumerateCore() : [];
        }
        catch
        {
            return [];
        }
    }

    [SupportedOSPlatform("macos")]
    private static unsafe List<MacDisplayInfo> EnumerateCore()
    {
        var result = new List<MacDisplayInfo>();
        uint* ids = stackalloc uint[MaxDisplays];
        uint count = 0;
        if (MacNative.CGGetActiveDisplayList(MaxDisplays, ids, &count) != 0) return result;
        uint main = MacNative.CGMainDisplayID();
        for (int i = 0; i < (int)Math.Min(count, (uint)MaxDisplays); i++)
        {
            uint id = ids[i];
            if (id == 0) continue;
            var bounds = MacNative.CGDisplayBounds(id);
            var (pixelWidth, pixelHeight) = PixelSize(id);
            bool mirror = MacNative.CGDisplayMirrorsDisplay(id) != 0;
            string device = MacNative.DisplayUuid(id)
                ?? FallbackDeviceName(MacNative.CGDisplayVendorNumber(id), MacNative.CGDisplayModelNumber(id), MacNative.CGDisplaySerialNumber(id), id);
            result.Add(new MacDisplayInfo(id, i, bounds.X, bounds.Y, bounds.Width, bounds.Height, pixelWidth, pixelHeight, id == main, mirror, device));
        }
        return result;
    }

    [SupportedOSPlatform("macos")]
    private static (int Width, int Height) PixelSize(uint id)
    {
        var mode = MacNative.CGDisplayCopyDisplayMode(id);
        if (mode != IntPtr.Zero)
        {
            try
            {
                int w = (int)Math.Min(MacNative.CGDisplayModeGetPixelWidth(mode), int.MaxValue);
                int h = (int)Math.Min(MacNative.CGDisplayModeGetPixelHeight(mode), int.MaxValue);
                if (w > 0 && h > 0) return (w, h);
            }
            finally
            {
                MacNative.CGDisplayModeRelease(mode);
            }
        }
        return ((int)Math.Min(MacNative.CGDisplayPixelsWide(id), int.MaxValue), (int)Math.Min(MacNative.CGDisplayPixelsHigh(id), int.MaxValue));
    }
}
