using Avalonia;
using Avalonia.Input;

namespace EasyTierExt.App.Native;

/// <summary>viewport 的几何与输入换算（纯函数，便于测试）。</summary>
public static class ViewportGeometry
{
    /// <summary>
    /// 画面图像区域：把 <paramref name="imageWidth"/>×<paramref name="imageHeight"/> 的帧等比缩放后居中放进 <paramref name="area"/>。
    /// 任一尺寸无效时返回空矩形。
    /// </summary>
    public static Rect FitImage(Size area, int imageWidth, int imageHeight)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || !(area.Width > 0) || !(area.Height > 0) ||
            double.IsInfinity(area.Width) || double.IsInfinity(area.Height))
        {
            return default;
        }

        double scale = Math.Min(area.Width / imageWidth, area.Height / imageHeight);
        double width = imageWidth * scale;
        double height = imageHeight * scale;
        return new Rect((area.Width - width) / 2, (area.Height - height) / 2, width, height);
    }

    /// <summary>
    /// 把控件内坐标换算为相对图像区域的归一化坐标（0~1）。
    /// 点在图像区域外时：<paramref name="clamp"/> 为 false 返回 false（事件应忽略）；为 true 时夹到边缘（按住按键拖出画面时使用）。
    /// </summary>
    public static bool TryNormalize(Point point, Rect imageRect, bool clamp, out double x, out double y)
    {
        x = 0;
        y = 0;
        if (!(imageRect.Width > 0) || !(imageRect.Height > 0))
        {
            return false;
        }

        double nx = (point.X - imageRect.X) / imageRect.Width;
        double ny = (point.Y - imageRect.Y) / imageRect.Height;
        if (double.IsNaN(nx) || double.IsNaN(ny))
        {
            return false;
        }

        bool inside = nx >= 0 && nx <= 1 && ny >= 0 && ny <= 1;
        if (!inside && !clamp)
        {
            return false;
        }

        x = Math.Clamp(nx, 0, 1);
        y = Math.Clamp(ny, 0, 1);
        return true;
    }

    /// <summary>逻辑尺寸（DIP）→ 物理像素尺寸，至少 1×1。</summary>
    public static PixelSize ToPhysicalSize(Size size, double scale)
    {
        if (!(scale > 0) || double.IsInfinity(scale))
        {
            scale = 1;
        }
        int width = Math.Max(1, (int)Math.Round(SafeLength(size.Width) * scale));
        int height = Math.Max(1, (int)Math.Round(SafeLength(size.Height) * scale));
        return new PixelSize(width, height);
    }

    /// <summary>逻辑坐标（DIP）→ 物理像素坐标。</summary>
    public static PixelPoint ToPhysicalPoint(Point point, double scale)
    {
        if (!(scale > 0) || double.IsInfinity(scale))
        {
            scale = 1;
        }
        return new PixelPoint((int)Math.Round(point.X * scale), (int)Math.Round(point.Y * scale));
    }

    /// <summary>指针按键变化 → 协议中的按键名（left / right / middle / x1 / x2）；非按键变化返回 null。</summary>
    public static string? GetButtonName(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => "left",
        PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => "right",
        PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => "middle",
        PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton1Released => "x1",
        PointerUpdateKind.XButton2Pressed or PointerUpdateKind.XButton2Released => "x2",
        _ => null
    };

    /// <summary>
    /// Avalonia 滚轮增量 → 协议增量（1.0 = 一格，向上 / 向右为正）。
    /// Avalonia 的 Delta.Y 向上为正、Delta.X 向左为正（与其 ScrollViewer 的约定一致），因此水平方向取反。
    /// </summary>
    public static (double DeltaX, double DeltaY) ToWheelDelta(Vector delta) =>
        (delta.X == 0 ? 0 : -delta.X, delta.Y);

    /// <summary>光标形状缩放后的最小边长（物理像素，按较长边计）。</summary>
    public const int MinCursorPixels = 16;

    /// <summary>光标形状缩放后的最大边长（物理像素，按较长边计）。</summary>
    public const int MaxCursorPixels = 128;

    /// <summary>独立窗口的初始内容区参考尺寸（DIP）。</summary>
    public static readonly Size PopoutPreferredSize = new(1280, 720);

    /// <summary>独立窗口的最小尺寸（DIP）。</summary>
    public static readonly Size PopoutMinSize = new(320, 180);

    /// <summary>
    /// 光标形状的显示尺寸：按 <paramref name="scale"/>（每个形状像素对应的物理像素数）等比缩放，
    /// 再把较长边限制在 16–128 物理像素内（保持宽高比，较短边至少 1）。
    /// 返回位图尺寸与最终缩放系数（热点按同一系数换算）。形状尺寸无效时返回 (0×0, 0)。
    /// </summary>
    public static (PixelSize Size, double Factor) ComputeCursorSize(int shapeWidth, int shapeHeight, double scale)
    {
        if (shapeWidth <= 0 || shapeHeight <= 0)
        {
            return (default, 0);
        }
        if (!(scale > 0) || double.IsInfinity(scale))
        {
            scale = 1;
        }

        int longest = Math.Max(shapeWidth, shapeHeight);
        double factor = Math.Clamp(longest * scale, MinCursorPixels, MaxCursorPixels) / longest;
        int width = Math.Clamp((int)Math.Round(shapeWidth * factor), 1, MaxCursorPixels);
        int height = Math.Clamp((int)Math.Round(shapeHeight * factor), 1, MaxCursorPixels);
        return (new PixelSize(width, height), factor);
    }

    /// <summary>热点按缩放系数换算并夹到位图范围内。</summary>
    public static PixelPoint ScaleHotspot(int hotspotX, int hotspotY, double factor, PixelSize size)
    {
        int x = (int)Math.Round(Math.Max(0, hotspotX) * factor);
        int y = (int)Math.Round(Math.Max(0, hotspotY) * factor);
        return new PixelPoint(
            Math.Clamp(x, 0, Math.Max(0, size.Width - 1)),
            Math.Clamp(y, 0, Math.Max(0, size.Height - 1)));
    }

    /// <summary>
    /// 独立窗口的初始大小（DIP）：按画面宽高比放进约 1280×720 的区域（宽画面定宽、高画面定高），
    /// 不小于 320×180；<paramref name="workingArea"/> 有效时再等比缩到其 90% 以内。画面尺寸未知时按 16:9。
    /// </summary>
    public static Size ComputePopoutSize(int contentWidth, int contentHeight, Size? workingArea = null)
    {
        double aspect = InitialViewerAspect(contentWidth, contentHeight);

        double width;
        double height;
        if (aspect >= PopoutPreferredSize.Width / PopoutPreferredSize.Height)
        {
            width = PopoutPreferredSize.Width;
            height = width / aspect;
        }
        else
        {
            height = PopoutPreferredSize.Height;
            width = height * aspect;
        }

        if (workingArea is { } area && area.Width > 0 && area.Height > 0 &&
            !double.IsInfinity(area.Width) && !double.IsInfinity(area.Height))
        {
            double fit = Math.Min(1, Math.Min(area.Width * 0.9 / width, area.Height * 0.9 / height));
            width *= fit;
            height *= fit;
        }

        return new Size(
            Math.Round(Math.Max(PopoutMinSize.Width, width)),
            Math.Round(Math.Max(PopoutMinSize.Height, height)));
    }

    internal static Size ComputeViewerWindowSize(int width, int height, Size chrome, Size minimum, Size available)
    {
        double aspect = InitialViewerAspect(width, height);
        double maxWidth = Math.Max(1, available.Width - chrome.Width);
        double maxHeight = Math.Max(1, available.Height - chrome.Height);
        double targetHeight = Math.Min(PopoutPreferredSize.Height, PopoutPreferredSize.Width / aspect);
        double minHeight = Math.Max(minimum.Height - chrome.Height, (minimum.Width - chrome.Width) / aspect);
        double contentHeight = Math.Min(Math.Max(targetHeight, minHeight), Math.Min(maxHeight, maxWidth / aspect));
        return new Size(
            Math.Max(minimum.Width, Math.Round(contentHeight * aspect + chrome.Width)),
            Math.Max(minimum.Height, Math.Round(contentHeight + chrome.Height)));
    }

    internal static double CalibrateViewerHeight(int width, int height, double windowWidth, Size chrome,
        double minimumHeight, double availableHeight)
    {
        double aspect = InitialViewerAspect(width, height);
        double desired = Math.Round(Math.Max(1, windowWidth - chrome.Width) / aspect + chrome.Height);
        return Math.Max(minimumHeight, Math.Min(availableHeight, desired));
    }

    private static double InitialViewerAspect(int width, int height) =>
        width > 0 && height > 0
            ? Math.Clamp((double)width / height, 0.5, 2)
            : PopoutPreferredSize.Width / PopoutPreferredSize.Height;

    private static double SafeLength(double value) =>
        double.IsNaN(value) || double.IsInfinity(value) || value < 0 ? 0 : value;
}
