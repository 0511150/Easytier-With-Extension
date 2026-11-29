using MouseShare.Engine;

namespace MouseShare.Platform;

/// <summary>显示器相关的纯函数（与平台无关，可在任意系统上测试）。</summary>
public static class DisplayMath
{
    /// <summary>缩放取值范围之外或无效时按 1 处理。</summary>
    public static double SanitizeScale(double scale) => double.IsFinite(scale) && scale > 0 ? scale : 1;

    /// <summary>
    /// 把平台显示器转换为排列中的 <see cref="MonitorInfo"/>：去掉宽高为 0 的显示器，缩放保留两位小数，
    /// 物理分辨率与输入坐标尺寸不同时写入 <see cref="MonitorInfo.PixelW"/> / <see cref="MonitorInfo.PixelH"/>；
    /// 主显示器在前，其余从左到右、从上到下（与 1.0 版 Windows 枚举结果一致）。
    /// id 为空时按枚举序号生成 <c>M1</c>、<c>M2</c>…；重复的 id 追加 <c>#2</c>、<c>#3</c>…，保证排列中唯一。
    /// </summary>
    public static List<MonitorInfo> ToMonitorInfos(IEnumerable<DisplayInfo> displays)
    {
        var list = new List<MonitorInfo>();
        int index = 0;
        foreach (var d in displays)
        {
            index++;
            if (d is null) continue;
            var b = d.Bounds;
            var m = new MonitorInfo
            {
                Id = string.IsNullOrEmpty(d.Id) ? $"M{index}" : d.Id,
                X = b.X,
                Y = b.Y,
                W = b.W,
                H = b.H,
                Scale = Math.Round(SanitizeScale(d.Scale), 2),
                Primary = d.Primary
            };
            if (d.PixelWidth > 0 && d.PixelHeight > 0 && (d.PixelWidth != b.W || d.PixelHeight != b.H))
            {
                m.PixelW = d.PixelWidth;
                m.PixelH = d.PixelHeight;
            }
            list.Add(m);
        }

        var result = list.Where(m => m.W > 0 && m.H > 0)
            .OrderByDescending(m => m.Primary)
            .ThenBy(m => m.X)
            .ThenBy(m => m.Y)
            .ToList();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in result)
        {
            if (seen.Add(m.Id)) continue;
            int n = 2;
            while (!seen.Add($"{m.Id}#{n}")) n++;
            m.Id = $"{m.Id}#{n}";
        }
        return result;
    }

    /// <summary>识别编号方块：边长为显示器短边的 30%（至少 120），居中。</summary>
    public static PixelRect IdentifyBox(PixelRect monitor)
    {
        int size = Math.Max(120, (int)(Math.Min(monitor.W, monitor.H) * 0.3));
        return new PixelRect(monitor.X + (monitor.W - size) / 2, monitor.Y + (monitor.H - size) / 2, size, size);
    }

    /// <summary>停放点：控制其他设备时本机光标停在离开时所在显示器的中心。</summary>
    public static (int X, int Y) ParkPoint(PixelRect monitor) => (monitor.X + monitor.W / 2, monitor.Y + monitor.H / 2);
}
