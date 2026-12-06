// =====================================================================================
// macOS 显示器坐标的纯函数（与系统无关，Windows 上也能单元测试）。
//   - 输入坐标系：CoreGraphics 全局“点”坐标，主显示器左上角为原点、y 向下（CGDisplayBounds、CGEventGetLocation、
//     CGWarpMouseCursorPosition、CGEventCreateMouseEvent 都用它）；
//   - DisplayInfo：Bounds = 点坐标（四舍五入为整数），Scale = 1（点已是逻辑单位），PixelWidth / PixelHeight = 物理像素
//     （界面据此自动显示 Retina 的 200% 等系统缩放，并写出 pw / ph）；
//   - Cocoa 屏幕坐标（NSWindow 用）：主显示器左下角为原点、y 向上，识别浮层用它定位。
// =====================================================================================

using System.Globalization;
using MouseShare.Engine;
using static EasyTierExt.Contracts.Localization.Lang;

namespace MouseShare.Platform.MacOS;

/// <summary>macOS 显示器坐标换算。</summary>
public static class MacDisplayMath
{
    public static string BuiltinName => Tr("内建显示器", "Built-in display");
    public static string ExternalName => Tr("外接显示器", "External display");

    /// <summary>
    /// 由 CoreGraphics 查询结果生成 <see cref="DisplayInfo"/>。
    /// </summary>
    /// <param name="displayId">CGDirectDisplayID。</param>
    /// <param name="uuid">显示器 UUID（跨次启动稳定，作为排列中的显示器 id）；为空时用 <paramref name="displayId"/> 的十进制。</param>
    /// <param name="x">CGDisplayBounds 的 origin.x（点）。</param>
    /// <param name="y">CGDisplayBounds 的 origin.y（点）。</param>
    /// <param name="width">CGDisplayBounds 的宽（点）。</param>
    /// <param name="height">CGDisplayBounds 的高（点）。</param>
    /// <param name="pixelWidth">当前模式的物理像素宽；未知（≤ 0）时按点数。</param>
    /// <param name="pixelHeight">当前模式的物理像素高；未知（≤ 0）时按点数。</param>
    /// <param name="main">CGDisplayIsMain。</param>
    /// <param name="builtin">CGDisplayIsBuiltin（只用于名称）。</param>
    public static DisplayInfo ToDisplayInfo(uint displayId, string? uuid, double x, double y, double width, double height,
        long pixelWidth, long pixelHeight, bool main, bool builtin)
    {
        var bounds = new PixelRect(Round(x), Round(y), Math.Max(0, Round(width)), Math.Max(0, Round(height)));
        int pw = pixelWidth > 0 && pixelWidth <= int.MaxValue ? (int)pixelWidth : bounds.W;
        int ph = pixelHeight > 0 && pixelHeight <= int.MaxValue ? (int)pixelHeight : bounds.H;
        string id = string.IsNullOrWhiteSpace(uuid) ? displayId.ToString(CultureInfo.InvariantCulture) : uuid.Trim();
        return new DisplayInfo(id, builtin ? BuiltinName : ExternalName, bounds, pw, ph, 1, main);
    }

    /// <summary>
    /// CoreGraphics 全局点坐标中的矩形 → Cocoa 屏幕坐标中矩形左下角的 y（x 不变）。
    /// <paramref name="mainDisplayHeight"/> 为主显示器的高度（点）。
    /// </summary>
    public static double ToCocoaY(PixelRect rect, double mainDisplayHeight) => mainDisplayHeight - rect.Y - rect.H;

    private static int Round(double v)
    {
        if (!double.IsFinite(v)) return 0;
        return (int)Math.Clamp(Math.Round(v, MidpointRounding.AwayFromZero), int.MinValue, int.MaxValue);
    }
}
