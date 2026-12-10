using System.Runtime.InteropServices;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.Windows;

/// <summary>
/// Windows 共享端光标源：GetCursorInfo 取位置（热点的屏幕物理坐标，插件进程为 Per-Monitor V2）、是否显示与 HCURSOR，
/// 坐标按 <see cref="WindowsCaptureGeometry.TryGetSourceBounds"/>（与远控注入同一来源）换算到采集源的 0–1；
/// 形状用 GetIconInfo + GetDIBits 转成 BGRA（<see cref="WindowsCursorBitmaps.Convert"/>），以 HCURSOR 为 ShapeKey 并缓存。
/// 两个方法只在服务端的光标采样线程上顺序调用，不抛异常。
/// </summary>
public sealed class WindowsCursorSource : ICursorSource
{
    private const int MaxCachedShapes = 64;
    private const int CURSOR_SHOWING = 0x00000001;

    private readonly object _lock = new();
    private readonly Dictionary<long, CursorShapeImage?> _shapes = [];
    private readonly Queue<long> _shapeOrder = new();

    public CursorSample? Sample(VideoCaptureTarget target) => Sample(target, 0, 0);

    public CursorSample? Sample(VideoCaptureTarget target, int frameWidth, int frameHeight)
    {
        try
        {
            var info = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            // 安全桌面（UAC、锁屏）等情况下取不到：保持上次状态
            if (!GetCursorInfo(ref info)) return null;
            if (!WindowsCaptureGeometry.TryGetSourceBounds(target, out var bounds, frameWidth, frameHeight)) return null;
            // CURSOR_SUPPRESSED（触摸 / 笔输入时系统不画光标）按不可见处理
            bool showing = (info.flags & CURSOR_SHOWING) != 0 && info.hCursor != IntPtr.Zero;
            var (x, y) = WindowsCaptureGeometry.ToSourceCoordinates(info.ptScreenPos.X, info.ptScreenPos.Y, bounds);
            return new CursorSample(showing, x, y, showing ? info.hCursor.ToInt64() : 0);
        }
        catch
        {
            return null;
        }
    }

    public CursorShapeImage? GetShape(long shapeKey)
    {
        if (shapeKey == 0) return null;
        lock (_lock)
        {
            if (_shapes.TryGetValue(shapeKey, out var cached)) return cached;
        }

        CursorShapeImage? shape;
        try
        {
            shape = Win32Cursors.ReadShape(new IntPtr(shapeKey));
        }
        catch
        {
            shape = null;
        }

        lock (_lock)
        {
            if (!_shapes.ContainsKey(shapeKey))
            {
                _shapeOrder.Enqueue(shapeKey);
                while (_shapeOrder.Count > MaxCachedShapes && _shapeOrder.TryDequeue(out long oldest))
                {
                    _shapes.Remove(oldest);
                }
            }
            _shapes[shapeKey] = shape;
        }
        return shape;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    /// <summary>winuser.h CURSORINFO：cbSize / flags 为 DWORD，hCursor 为句柄，ptScreenPos 为 POINT。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);
}

/// <summary>
/// 光标位图换算（纯函数，不调用系统 API）：GetIconInfo / GetDIBits 读出的 32 位位图 → 紧凑 BGRA（非预乘 alpha），
/// 以及生成 HCURSOR 所需的 AND 掩码。
/// </summary>
public static class WindowsCursorBitmaps
{
    /// <summary>
    /// 把光标的位图换算成 BGRA（非预乘）。输入都是 GetDIBits 以 32 位、自上而下读出的像素（每像素 4 字节 B、G、R、A）：
    /// <list type="bullet">
    ///   <item>彩色光标：<paramref name="colorBgra"/> 为颜色位图（width × height），<paramref name="maskBgra"/> 为 AND 掩码（至少 width × height）。
    ///   颜色位图有 alpha（任一像素 A ≠ 0）时直接使用（GDI 光标位图为非预乘）；没有 alpha 时按掩码生成：AND = 0 不透明，
    ///   AND = 1 且颜色为 0 透明，AND = 1 且颜色非 0 为反色像素。</item>
    ///   <item>单色光标：<paramref name="colorBgra"/> 为空，<paramref name="maskBgra"/> 为 width × 2·height：上半 AND 掩码、下半 XOR 掩码。
    ///   (AND, XOR) = (0, 0) 黑、(0, 1) 白、(1, 0) 透明、(1, 1) 反色。</item>
    /// </list>
    /// 掩码像素的 RGB 非 0 即该位为 1（单色位图读成 32 位后，0 位为黑、1 位为白）。
    /// 反色像素（与屏幕异或，如文本 I 形光标）无法用 alpha 表达，近似为黑色，并在其周围透明处加 1 像素白边，深浅背景上都看得清。
    /// 尺寸无效或数据不足时返回 null；热点限制在位图内。
    /// </summary>
    public static CursorShapeImage? Convert(int width, int height, int hotspotX, int hotspotY, ReadOnlySpan<byte> colorBgra, ReadOnlySpan<byte> maskBgra)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 1024 * 1024) return null;
        int n = width * height;
        bool monochrome = colorBgra.IsEmpty;
        if (monochrome ? maskBgra.Length < n * 8 : colorBgra.Length < n * 4 || maskBgra.Length < n * 4) return null;

        var dst = new byte[n * 4];
        if (!monochrome && HasAlpha(colorBgra[..(n * 4)]))
        {
            colorBgra[..(n * 4)].CopyTo(dst);
            for (int i = 0; i < dst.Length; i += 4)
            {
                if (dst[i + 3] == 0) dst[i] = dst[i + 1] = dst[i + 2] = 0;
            }
            return new CursorShapeImage(width, height, Math.Clamp(hotspotX, 0, width - 1), Math.Clamp(hotspotY, 0, height - 1), dst);
        }

        bool[]? inverted = null;
        for (int i = 0; i < n; i++)
        {
            int o = i * 4;
            bool and = IsSet(maskBgra, i);
            byte b, g, r;
            bool xorNonZero;
            if (monochrome)
            {
                bool xor = IsSet(maskBgra, n + i);
                b = g = r = xor ? (byte)255 : (byte)0;
                xorNonZero = xor;
            }
            else
            {
                b = colorBgra[o];
                g = colorBgra[o + 1];
                r = colorBgra[o + 2];
                xorNonZero = (b | g | r) != 0;
            }

            if (!and)
            {
                dst[o] = b;
                dst[o + 1] = g;
                dst[o + 2] = r;
                dst[o + 3] = 255;
            }
            else if (xorNonZero)
            {
                // 反色像素：近似为不透明黑色，稍后加白边
                dst[o + 3] = 255;
                inverted ??= new bool[n];
                inverted[i] = true;
            }
            // 否则透明（全 0）
        }

        if (inverted is not null)
        {
            AddOutline(dst, inverted, width, height);
        }
        return new CursorShapeImage(width, height, Math.Clamp(hotspotX, 0, width - 1), Math.Clamp(hotspotY, 0, height - 1), dst);
    }

    /// <summary>反色像素周围（8 邻域）的透明像素改为不透明白色。</summary>
    private static void AddOutline(byte[] bgra, bool[] inverted, int width, int height)
    {
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (!inverted[y * width + x]) continue;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = y + dy;
                    if (ny < 0 || ny >= height) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx;
                        if (nx < 0 || nx >= width || (dx == 0 && dy == 0)) continue;
                        int o = (ny * width + nx) * 4;
                        if (bgra[o + 3] != 0) continue;
                        bgra[o] = bgra[o + 1] = bgra[o + 2] = bgra[o + 3] = 255;
                    }
                }
            }
        }
    }

    private static bool HasAlpha(ReadOnlySpan<byte> bgra)
    {
        for (int i = 3; i < bgra.Length; i += 4)
        {
            if (bgra[i] != 0) return true;
        }
        return false;
    }

    private static bool IsSet(ReadOnlySpan<byte> mask32, int pixel)
    {
        int o = pixel * 4;
        return (mask32[o] | mask32[o + 1] | mask32[o + 2]) != 0;
    }

    /// <summary>
    /// 生成 HCURSOR 用的 AND 掩码（1 位位图，CreateBitmap 要求每行按 16 位对齐，最高位为最左像素）：
    /// alpha &lt; 128 的像素为 1（透明），其余为 0。系统按 alpha 混合 32 位光标时忽略掩码，掩码只在不支持 alpha 的场合（如部分远程桌面）使用。
    /// </summary>
    public static byte[] BuildAndMask(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), Tr("图像尺寸必须为正数。", "Image size must be positive."));
        if (bgra.Length < width * height * 4) throw new ArgumentException(Tr("像素数据长度不足。", "Pixel data is too short."), nameof(bgra));
        int stride = MaskStride(width);
        var mask = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (bgra[(y * width + x) * 4 + 3] < 128)
                {
                    mask[y * stride + x / 8] |= (byte)(0x80 >> (x % 8));
                }
            }
        }
        return mask;
    }

    /// <summary>1 位位图每行字节数（按 16 位对齐）。</summary>
    public static int MaskStride(int width) => (width + 15) / 16 * 2;

    /// <summary>
    /// 系统默认箭头取不到时的备用形状（经典 12×19 箭头：黑边白芯，热点在尖端）。
    /// </summary>
    public static CursorShapeImage FallbackArrow()
    {
        string[] rows =
        [
            "B...........",
            "BB..........",
            "BWB.........",
            "BWWB........",
            "BWWWB.......",
            "BWWWWB......",
            "BWWWWWB.....",
            "BWWWWWWB....",
            "BWWWWWWWB...",
            "BWWWWWWWWB..",
            "BWWWWWWWWWB.",
            "BWWWWWWBBBBB",
            "BWWWBWWB....",
            "BWWBBWWB....",
            "BWB..BWWB...",
            "BB...BWWB...",
            "B.....BWWB..",
            "......BWWB..",
            ".......BB..."
        ];
        int w = rows[0].Length, h = rows.Length;
        var bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                switch (rows[y][x])
                {
                    case 'B':
                        bgra[o + 3] = 255;
                        break;
                    case 'W':
                        bgra[o] = bgra[o + 1] = bgra[o + 2] = bgra[o + 3] = 255;
                        break;
                }
            }
        }
        return new CursorShapeImage(w, h, 0, 0, bgra);
    }
}

/// <summary>HCURSOR 的读取与生成（GDI / USER32）。</summary>
public static class Win32Cursors
{
    public const int IDC_ARROW = 32512;
    public const int IDC_IBEAM = 32513;
    public const int IDC_WAIT = 32514;
    public const int IDC_CROSS = 32515;
    public const int IDC_SIZENWSE = 32642;
    public const int IDC_SIZENESW = 32643;
    public const int IDC_SIZEWE = 32644;
    public const int IDC_SIZENS = 32645;
    public const int IDC_SIZEALL = 32646;
    public const int IDC_NO = 32648;
    public const int IDC_HAND = 32649;
    public const int IDC_APPSTARTING = 32650;

    /// <summary>光标位图边长上限（超过的视为异常数据）。</summary>
    private const int MaxSide = 1024;

    private const uint DIB_RGB_COLORS = 0;
    private const uint BI_RGB = 0;

    /// <summary>系统共享光标（LoadCursor(NULL, IDC_*)，不得销毁）。</summary>
    public static IntPtr LoadSystemCursor(int id) => LoadCursorW(IntPtr.Zero, new IntPtr(id));

    /// <summary>读出光标形状（BGRA 非预乘，热点为像素坐标）；句柄无效或读取失败时返回 null。</summary>
    public static unsafe CursorShapeImage? ReadShape(IntPtr hCursor)
    {
        if (hCursor == IntPtr.Zero || !GetIconInfo(hCursor, out var info)) return null;
        try
        {
            if (info.hbmMask == IntPtr.Zero) return null;
            if (GetObjectW(info.hbmMask, Marshal.SizeOf<BITMAP>(), out var maskBitmap) == 0) return null;
            bool monochrome = info.hbmColor == IntPtr.Zero;
            int width = maskBitmap.bmWidth;
            int maskHeight = Math.Abs(maskBitmap.bmHeight);
            int height = monochrome ? maskHeight / 2 : maskHeight;
            if (!monochrome)
            {
                if (GetObjectW(info.hbmColor, Marshal.SizeOf<BITMAP>(), out var colorBitmap) == 0) return null;
                width = colorBitmap.bmWidth;
                height = Math.Abs(colorBitmap.bmHeight);
            }
            if (width <= 0 || height <= 0 || width > MaxSide || height > MaxSide || maskHeight < height || maskHeight > MaxSide * 2) return null;

            IntPtr hdc = GetDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero) return null;
            try
            {
                byte[]? color = monochrome ? [] : ReadDib32(hdc, info.hbmColor, width, height);
                // 掩码按自身高度整张读出（单色为 AND + XOR 两段；彩色只用前 height 行），请求的行数与位图一致时 GetDIBits 的行序才确定
                byte[]? mask = maskBitmap.bmWidth == width ? ReadDib32(hdc, info.hbmMask, width, maskHeight) : null;
                if (color is null || mask is null) return null;
                return WindowsCursorBitmaps.Convert(width, height, info.xHotspot, info.yHotspot, color, mask);
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, hdc);
            }
        }
        finally
        {
            if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask);
            if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor);
        }
    }

    /// <summary>
    /// 由 BGRA（非预乘）生成 HCURSOR（CreateIconIndirect，fIcon = FALSE）。调用方用 <see cref="Destroy"/>（DestroyIcon）释放。失败返回 0。
    /// </summary>
    public static unsafe IntPtr CreateCursor(ReadOnlySpan<byte> bgra, int width, int height, int hotspotX, int hotspotY)
    {
        if (width <= 0 || height <= 0 || width > MaxSide || height > MaxSide || bgra.Length < width * height * 4) return IntPtr.Zero;

        var header = NewHeader(width, height);
        IntPtr color = CreateDIBSection(IntPtr.Zero, &header, DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
        if (color == IntPtr.Zero || bits == IntPtr.Zero)
        {
            if (color != IntPtr.Zero) DeleteObject(color);
            return IntPtr.Zero;
        }

        IntPtr mask = IntPtr.Zero;
        try
        {
            // 透明像素的颜色清零：不支持 alpha 时按掩码绘制，异或 0 不改变屏幕
            var dst = new Span<byte>((void*)bits, width * height * 4);
            bgra[..dst.Length].CopyTo(dst);
            for (int i = 0; i < dst.Length; i += 4)
            {
                if (dst[i + 3] == 0) dst[i] = dst[i + 1] = dst[i + 2] = 0;
            }
            GdiFlush();

            var maskBits = WindowsCursorBitmaps.BuildAndMask(bgra, width, height);
            fixed (byte* pMask = maskBits)
            {
                mask = CreateBitmap(width, height, 1, 1, pMask);
            }
            if (mask == IntPtr.Zero) return IntPtr.Zero;

            var info = new ICONINFO
            {
                fIcon = 0,
                xHotspot = Math.Clamp(hotspotX, 0, width - 1),
                yHotspot = Math.Clamp(hotspotY, 0, height - 1),
                hbmMask = mask,
                hbmColor = color
            };
            // CreateIconIndirect 复制位图，之后即可删除
            return CreateIconIndirect(ref info);
        }
        finally
        {
            if (mask != IntPtr.Zero) DeleteObject(mask);
            DeleteObject(color);
        }
    }

    /// <summary>释放 <see cref="CreateCursor"/> 生成的光标。</summary>
    public static void Destroy(IntPtr hCursor)
    {
        if (hCursor != IntPtr.Zero) DestroyIcon(hCursor);
    }

    private static unsafe byte[]? ReadDib32(IntPtr hdc, IntPtr hBitmap, int width, int height)
    {
        var buffer = new byte[width * height * 4];
        var header = NewHeader(width, height);
        fixed (byte* p = buffer)
        {
            int lines = GetDIBits(hdc, hBitmap, 0, (uint)height, p, &header, DIB_RGB_COLORS);
            return lines == height ? buffer : null;
        }
    }

    /// <summary>32 位、自上而下（biHeight 为负）、BI_RGB 的位图头。</summary>
    private static BITMAPINFO NewHeader(int width, int height) => new()
    {
        bmiHeader = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = BI_RGB
        }
    };

    /// <summary>winuser.h ICONINFO：BOOL fIcon、DWORD xHotspot / yHotspot、HBITMAP hbmMask / hbmColor。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public int fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    /// <summary>wingdi.h BITMAP。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    /// <summary>wingdi.h BITMAPINFOHEADER（40 字节）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    /// <summary>BITMAPINFO：头 + 颜色表（32 位 BI_RGB 不用颜色表，预留 256 项防止 GetDIBits 写越界）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public fixed uint bmiColors[256];
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern int GetObjectW(IntPtr h, int c, out BITMAP pv);

    [DllImport("gdi32.dll")]
    private static extern unsafe int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines, void* lpvBits, BITMAPINFO* lpbmi, uint usage);

    [DllImport("gdi32.dll")]
    private static extern unsafe IntPtr CreateDIBSection(IntPtr hdc, BITMAPINFO* pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern unsafe IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, void* lpBits);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GdiFlush();
}
