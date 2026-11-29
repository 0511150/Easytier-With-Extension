// =====================================================================================
// X11 显示器换算（纯函数，可在任意系统上测试）：XRandR 显示器 → DisplayInfo、全局缩放的确定。
// X11 没有逐屏缩放：所有显示器使用同一个缩放（与 PlatformAbstractions 中 DisplayInfo.Scale 的约定一致）。
// =====================================================================================

using System.Globalization;
using MouseShare.Engine;

namespace MouseShare.Platform.Linux;

/// <summary>XRandR 报告的一块显示器（根窗口像素坐标）。</summary>
/// <param name="Name">输出名（如 HDMI-1、eDP-1），作为显示器 id。</param>
/// <param name="X">左上角 x（根窗口像素）。</param>
/// <param name="Y">左上角 y。</param>
/// <param name="Width">宽（已含旋转）。</param>
/// <param name="Height">高。</param>
/// <param name="WidthMm">物理宽度（毫米，未知为 0）。</param>
/// <param name="HeightMm">物理高度（毫米）。</param>
/// <param name="Primary">是否主输出。</param>
public readonly record struct X11Monitor(string Name, int X, int Y, int Width, int Height, int WidthMm, int HeightMm, bool Primary);

/// <summary>X11 显示器与缩放的纯函数。</summary>
public static class X11DisplayMath
{
    public const double DefaultDpi = 96;
    public const double MinScale = 1;
    public const double MaxScale = 4;

    /// <summary>
    /// 转换为 <see cref="DisplayInfo"/>：去掉宽高为 0 的显示器；位置与大小完全相同的（镜像）只保留一块；
    /// 主显示器为标记了 primary 的那块，没有时取包含 (0, 0) 的那块，再没有取第一块；名称为空时用 <c>screenN</c>。
    /// 所有显示器使用同一个缩放 <paramref name="scale"/>。
    /// </summary>
    public static List<DisplayInfo> BuildDisplays(IReadOnlyList<X11Monitor> monitors, double scale)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        var kept = new List<X11Monitor>();
        foreach (var m in monitors)
        {
            if (m.Width <= 0 || m.Height <= 0) continue;
            int dup = kept.FindIndex(k => k.X == m.X && k.Y == m.Y && k.Width == m.Width && k.Height == m.Height);
            if (dup >= 0)
            {
                if (m.Primary) kept[dup] = kept[dup] with { Primary = true };
                continue;
            }
            kept.Add(m);
        }

        int primary = kept.FindIndex(m => m.Primary);
        if (primary < 0) primary = kept.FindIndex(m => new PixelRect(m.X, m.Y, m.Width, m.Height).Contains(0, 0));
        if (primary < 0 && kept.Count > 0) primary = 0;

        double s = NormalizeScale(scale);
        var result = new List<DisplayInfo>(kept.Count);
        for (int i = 0; i < kept.Count; i++)
        {
            var m = kept[i];
            string id = string.IsNullOrWhiteSpace(m.Name) ? $"screen{i}" : m.Name.Trim();
            result.Add(new DisplayInfo(id, id, new PixelRect(m.X, m.Y, m.Width, m.Height), m.Width, m.Height, s, i == primary));
        }
        return result;
    }

    /// <summary>从 X 资源数据库（RESOURCE_MANAGER 属性，即 xrdb 的内容）中读取 <c>Xft.dpi</c>；没有或无效时返回 null。</summary>
    public static double? ParseXftDpi(string? resources)
    {
        if (string.IsNullOrEmpty(resources)) return null;
        foreach (var raw in resources.Split('\n'))
        {
            var line = raw.Trim();
            int colon = line.IndexOf(':');
            if (colon <= 0 || line[..colon].Trim() != "Xft.dpi") continue;
            if (double.TryParse(line[(colon + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dpi) &&
                double.IsFinite(dpi) && dpi > 0)
            {
                return dpi;
            }
        }
        return null;
    }

    /// <summary>
    /// 按像素与物理尺寸估算 DPI（按对角线计算，与旋转无关）。物理尺寸不可信时返回 null：
    /// 未知、小于约 4 英寸、只是宽高比（投影仪 / 电视常报 160×90、16×10 等）、物理宽高比与像素宽高比明显不符、结果超出 50~600。
    /// </summary>
    public static double? EstimateDpi(int pixelWidth, int pixelHeight, int widthMm, int heightMm)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0 || widthMm <= 0 || heightMm <= 0) return null;
        if (IsAspectOnlySize(widthMm, heightMm)) return null;

        double diagMm = Math.Sqrt((double)widthMm * widthMm + (double)heightMm * heightMm);
        if (diagMm < 100) return null;

        double pxAspect = (double)pixelWidth / pixelHeight;
        double mmAspect = (double)widthMm / heightMm;
        // 同向或旋转 90° 后宽高比相差都超过约 20% 时不可信
        if (Math.Abs(Math.Log(pxAspect / mmAspect)) > 0.2 && Math.Abs(Math.Log(pxAspect * mmAspect)) > 0.2) return null;

        double diagPx = Math.Sqrt((double)pixelWidth * pixelWidth + (double)pixelHeight * pixelHeight);
        double dpi = diagPx / (diagMm / 25.4);
        return dpi is >= 50 and <= 600 ? dpi : null;
    }

    /// <summary>主显示器（没有时第一块）的物理 DPI 估算；不可信时返回 null。</summary>
    public static double? PrimaryPhysicalDpi(IReadOnlyList<X11Monitor> monitors)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        var valid = monitors.Where(m => m.Width > 0 && m.Height > 0).ToList();
        if (valid.Count == 0) return null;
        int primary = valid.FindIndex(x => x.Primary);
        var m = valid[primary >= 0 ? primary : 0];
        return EstimateDpi(m.Width, m.Height, m.WidthMm, m.HeightMm);
    }

    /// <summary>
    /// 全局缩放。优先级：<c>Xft.dpi</c> / 96（桌面环境设置的缩放）→ <c>GDK_SCALE</c> → <c>QT_SCALE_FACTOR</c> →
    /// 都没有设置时按主显示器物理尺寸估算（只在明显是高分屏、估算值 ≥ 1.5 时采用，按 0.25 取整）→ 1。
    /// 结果限制在 1~4，保留两位小数。
    /// </summary>
    public static double ResolveScale(string? resources, string? gdkScale, string? qtScaleFactor, double? physicalDpi)
    {
        if (ParseXftDpi(resources) is { } dpi) return NormalizeScale(dpi / DefaultDpi);
        if (int.TryParse(gdkScale?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var gdk) && gdk >= 1)
            return NormalizeScale(gdk);
        if (double.TryParse(qtScaleFactor?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var qt) &&
            double.IsFinite(qt) && qt > 0)
        {
            return NormalizeScale(qt);
        }
        if (physicalDpi is { } p && double.IsFinite(p) && p > 0)
        {
            double estimate = Math.Round(p / DefaultDpi * 4, MidpointRounding.AwayFromZero) / 4;
            if (estimate >= 1.5) return NormalizeScale(estimate);
        }
        return 1;
    }

    /// <summary>限制在 1~4 并保留两位小数；无效值按 1。</summary>
    public static double NormalizeScale(double scale) =>
        double.IsFinite(scale) ? Math.Round(Math.Clamp(scale, MinScale, MaxScale), 2) : 1;

    private static bool IsAspectOnlySize(int widthMm, int heightMm)
    {
        var (a, b) = widthMm >= heightMm ? (widthMm, heightMm) : (heightMm, widthMm);
        return (a, b) is (160, 90) or (160, 100) or (16, 9) or (16, 10) or (1600, 900) or (1600, 1000);
    }
}
