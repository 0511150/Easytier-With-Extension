namespace ScreenShare.Platform.Windows;

/// <summary>渲染窗口客户区里显示画面的矩形（物理像素，等比居中）。</summary>
public readonly record struct PictureRect(float X, float Y, float Width, float Height)
{
    /// <summary>客户区像素点是否落在画面内（左、上边界包含，右、下边界不包含）。</summary>
    public bool Contains(double px, double py) => px >= X && py >= Y && px < X + Width && py < Y + Height;
}

/// <summary>正在远控时，画面上的系统光标用哪一种。</summary>
public enum SystemCursorChoice
{
    /// <summary>本机默认箭头（未远控、画面外、远端形状为 0 或未知）。</summary>
    Arrow,

    /// <summary>远端光标隐藏：SetCursor(NULL)。</summary>
    Hidden,

    /// <summary>远端形状（CreateIconIndirect 生成的 HCURSOR）。</summary>
    Remote
}

/// <summary>
/// 观看端渲染窗口里的画面与光标几何（纯函数）：letterbox 画面矩形、鼠标坐标归一化、叠加光标的位置与尺寸、主控时系统光标的选择。
/// </summary>
public static class ViewerCursorGeometry
{
    /// <summary>窗口 <paramref name="winW"/> × <paramref name="winH"/> 里按视频宽高比居中等比缩放的画面矩形；还没有视频时为整个窗口。</summary>
    public static PictureRect ComputeLetterboxRect(int winW, int winH, int videoW, int videoH)
    {
        winW = Math.Max(1, winW);
        winH = Math.Max(1, winH);
        if (videoW <= 0 || videoH <= 0) return new PictureRect(0, 0, winW, winH);
        float winAspect = (float)winW / winH;
        float vidAspect = (float)videoW / videoH;
        if (winAspect > vidAspect)
        {
            float h = winH;
            float w = h * vidAspect;
            return new PictureRect((winW - w) * 0.5f, 0f, w, h);
        }
        else
        {
            float w = winW;
            float h = w / vidAspect;
            return new PictureRect(0f, (winH - h) * 0.5f, w, h);
        }
    }

    /// <summary>客户区像素 → 相对编码画面的坐标。不截断时可区分画面边缘和观看端黑边。</summary>
    public static (double X, double Y) ToPicture(PictureRect picture, double px, double py, bool clamp = true)
    {
        double x = (px - picture.X) / Math.Max(1f, picture.Width);
        double y = (py - picture.Y) / Math.Max(1f, picture.Height);
        return clamp ? (Math.Clamp(x, 0.0, 1.0), Math.Clamp(y, 0.0, 1.0)) : (x, y);
    }

    /// <summary>相对画面的 0–1 坐标 → 客户区像素（不截断）。</summary>
    public static (double X, double Y) ToClient(PictureRect picture, double x, double y) =>
        (picture.X + x * picture.Width, picture.Y + y * picture.Height);

    /// <summary>光标的缩放比例：画面显示宽度 / 视频宽度（都是物理像素）；还没有视频时为 1。</summary>
    public static double DisplayScale(PictureRect picture, int videoW) => videoW > 0 ? picture.Width / videoW : 1.0;

    /// <summary>光标显示尺寸：按 <see cref="DisplayScale"/> 缩放，较长边限制在 16–128 物理像素（<see cref="CursorBitmaps.ComputeDisplaySize"/>）。</summary>
    public static (int Width, int Height) ComputeCursorSize(int shapeW, int shapeH, PictureRect picture, int videoW) =>
        CursorBitmaps.ComputeDisplaySize(shapeW, shapeH, DisplayScale(picture, videoW));

    /// <summary>形状缩放到 <paramref name="displayW"/> × <paramref name="displayH"/> 后的热点（像素，限制在位图内）。</summary>
    public static (int X, int Y) ScaleHotspot(int hotspotX, int hotspotY, int shapeW, int shapeH, int displayW, int displayH) => (
        Math.Clamp((int)Math.Round(hotspotX * (double)displayW / Math.Max(1, shapeW)), 0, Math.Max(0, displayW - 1)),
        Math.Clamp((int)Math.Round(hotspotY * (double)displayH / Math.Max(1, shapeH)), 0, Math.Max(0, displayH - 1)));

    /// <summary>
    /// 叠加光标在客户区里的矩形（整像素，便于逐像素对齐采样）：位置 = 画面内 (<paramref name="x"/>, <paramref name="y"/>) 减去缩放后的热点，
    /// 尺寸为 <paramref name="displayW"/> × <paramref name="displayH"/>。
    /// </summary>
    public static (int X, int Y, int Width, int Height) ComputeOverlayRect(
        PictureRect picture, double x, double y, int shapeW, int shapeH, int hotspotX, int hotspotY, int displayW, int displayH)
    {
        var (px, py) = ToClient(picture, x, y);
        var (hx, hy) = ScaleHotspot(hotspotX, hotspotY, shapeW, shapeH, displayW, displayH);
        return ((int)Math.Round(px) - hx, (int)Math.Round(py) - hy, displayW, displayH);
    }

    /// <summary>
    /// 主控时画面上用哪种系统光标：只有 <see cref="RemoteCursorMode.System"/> 且指针在画面内时才跟随远端
    /// （Visible = false 隐藏，ShapeId 为 0 用箭头）；其余情况都是箭头。
    /// </summary>
    public static SystemCursorChoice ResolveSystemCursor(RemoteCursorDisplay display, bool insidePicture)
    {
        if (display.Mode != RemoteCursorMode.System || !insidePicture) return SystemCursorChoice.Arrow;
        if (!display.Visible) return SystemCursorChoice.Hidden;
        return display.ShapeId > 0 ? SystemCursorChoice.Remote : SystemCursorChoice.Arrow;
    }
}
