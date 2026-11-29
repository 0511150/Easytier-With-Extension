using MouseShare.Engine;

namespace MouseShare.Platform.Linux;

/// <summary>
/// X11 识别浮层的绘制布局（纯函数）：深色方块、蓝色描边、白色点阵编号。
/// 编号用 5×7 点阵自绘，不依赖系统字体（Xlib 核心字体在很多发行版上没有可缩放的粗体）。
/// </summary>
public static class IdentifyGlyphs
{
    public const int GlyphColumns = 5;
    public const int GlyphRows = 7;
    public const int MaxChars = 6;

    /// <summary>背景 #1E1E22、描边 #3B82F6、文字白色（与 Windows 版一致）。</summary>
    public static readonly (byte R, byte G, byte B) Background = (30, 30, 34);

    public static readonly (byte R, byte G, byte B) Accent = (59, 130, 246);

    public static readonly (byte R, byte G, byte B) Foreground = (255, 255, 255);

    private static readonly Dictionary<char, string[]> Font = new()
    {
        ['0'] = [".###.", "#...#", "#..##", "#.#.#", "##..#", "#...#", ".###."],
        ['1'] = ["..#..", ".##..", "..#..", "..#..", "..#..", "..#..", ".###."],
        ['2'] = [".###.", "#...#", "....#", "...#.", "..#..", ".#...", "#####"],
        ['3'] = ["#####", "...#.", "..#..", "...#.", "....#", "#...#", ".###."],
        ['4'] = ["...#.", "..##.", ".#.#.", "#..#.", "#####", "...#.", "...#."],
        ['5'] = ["#####", "#....", "####.", "....#", "....#", "#...#", ".###."],
        ['6'] = ["..##.", ".#...", "#....", "####.", "#...#", "#...#", ".###."],
        ['7'] = ["#####", "....#", "...#.", "..#..", ".#...", ".#...", ".#..."],
        ['8'] = [".###.", "#...#", "#...#", ".###.", "#...#", "#...#", ".###."],
        ['9'] = [".###.", "#...#", "#...#", ".####", "....#", "...#.", ".##.."],
        ['-'] = [".....", ".....", ".....", "#####", ".....", ".....", "....."],
        ['#'] = [".#.#.", ".#.#.", "#####", ".#.#.", "#####", ".#.#.", ".#.#."],
        [' '] = [".....", ".....", ".....", ".....", ".....", ".....", "....."],
        ['?'] = [".###.", "#...#", "....#", "...#.", "..#..", ".....", "..#.."]
    };

    /// <summary>是否有对应点阵（其他字符画成 “?”）。</summary>
    public static bool IsSupported(char c) => Font.ContainsKey(c);

    /// <summary>四条描边（窗口内坐标）：粗细为宽度的 1/40，至少 3 像素（与 Windows 版一致）。</summary>
    public static IReadOnlyList<PixelRect> BorderRects(int width, int height)
    {
        if (width <= 0 || height <= 0) return [];
        int t = Math.Max(3, width / 40);
        return
        [
            new PixelRect(0, 0, width, t),
            new PixelRect(0, height - t, width, t),
            new PixelRect(0, 0, t, height),
            new PixelRect(width - t, 0, t, height)
        ];
    }

    /// <summary>
    /// 文字的点阵矩形（窗口内坐标）：字高约为方块高度的 60%（与 Windows 版字号一致），过宽时按宽度的 80% 缩小；
    /// 水平、垂直居中，字间距一个点；同一行相邻的点合并为一个矩形。最多 <see cref="MaxChars"/> 个字符。
    /// </summary>
    public static IReadOnlyList<PixelRect> TextRects(string? text, int width, int height)
    {
        var rects = new List<PixelRect>();
        var chars = text?.Trim() ?? string.Empty;
        if (chars.Length == 0 || width <= 0 || height <= 0) return rects;
        if (chars.Length > MaxChars) chars = chars[..MaxChars];

        int n = chars.Length;
        int columns = n * GlyphColumns + (n - 1);
        int cell = Math.Max(1, Math.Min((int)(height * 0.6) / GlyphRows, (int)(width * 0.8) / columns));
        int ox = (width - columns * cell) / 2;
        int oy = (height - GlyphRows * cell) / 2;

        for (int c = 0; c < n; c++)
        {
            var glyph = Font.TryGetValue(chars[c], out var g) ? g : Font['?'];
            int gx = ox + c * (GlyphColumns + 1) * cell;
            for (int row = 0; row < GlyphRows; row++)
            {
                string line = glyph[row];
                int col = 0;
                while (col < GlyphColumns)
                {
                    if (line[col] != '#')
                    {
                        col++;
                        continue;
                    }
                    int start = col;
                    while (col < GlyphColumns && line[col] == '#') col++;
                    rects.Add(new PixelRect(gx + start * cell, oy + row * cell, (col - start) * cell, cell));
                }
            }
        }
        return rects;
    }
}
