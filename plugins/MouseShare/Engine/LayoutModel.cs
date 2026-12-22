using System.Text.Json.Serialization;

namespace MouseShare.Engine;

/// <summary>
/// 一台显示器在其所属设备桌面中的位置与系统缩放。
/// X/Y/W/H 位于该设备的“输入坐标系”：光标位置与键鼠注入使用的坐标（Windows、X11 为物理像素，macOS 为点）。
/// 控制方按这个坐标系给被控方发送绝对坐标，因此每个平台上报的几何必须与自己的注入坐标一致。
/// </summary>
public sealed class MonitorInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("x")] public int X { get; set; }
    [JsonPropertyName("y")] public int Y { get; set; }
    [JsonPropertyName("w")] public int W { get; set; }
    [JsonPropertyName("h")] public int H { get; set; }
    /// <summary>系统缩放：输入坐标单位 / 排列单位（Windows 1.5 = 150%；macOS 的点已是逻辑单位，为 1）。</summary>
    [JsonPropertyName("scale")] public double Scale { get; set; } = 1;
    [JsonPropertyName("primary")] public bool Primary { get; set; }

    /// <summary>
    /// 物理像素分辨率，仅在与 W/H 不同时写出（macOS 的 W/H 为点）；0 表示与 W/H 相同。
    /// 只用于界面显示，不参与换算；旧版本忽略这两个字段，Windows 上报的内容与 1.0 完全一致。
    /// </summary>
    [JsonPropertyName("pw")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int PixelW { get; set; }

    [JsonPropertyName("ph")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int PixelH { get; set; }

    /// <summary>界面显示的分辨率（物理像素）。</summary>
    [JsonIgnore] public int ResolutionW => PixelW > 0 ? PixelW : W;

    [JsonIgnore] public int ResolutionH => PixelH > 0 ? PixelH : H;

    /// <summary>界面显示的系统缩放：每个排列单位对应的物理像素数（Windows 即 <see cref="Scale"/>；Retina 屏为 2）。</summary>
    [JsonIgnore] public double ResolutionScale => PixelW > 0 && W > 0 ? Scale * PixelW / W : Scale;

    public MonitorInfo Clone() => (MonitorInfo)MemberwiseClone();

    public bool SameGeometry(MonitorInfo o) =>
        Id == o.Id && X == o.X && Y == o.Y && W == o.W && H == o.H && Math.Abs(Scale - o.Scale) < 0.001 && Primary == o.Primary &&
        PixelW == o.PixelW && PixelH == o.PixelH;
}

/// <summary>用户为某台显示器指定的大小依据。</summary>
public sealed class MonitorSetting
{
    public const string ModeAuto = "auto";
    public const string ModeScale = "scale";
    public const string ModeSize = "size";

    /// <summary>auto：跟随系统缩放；scale：指定缩放百分比；size：按对角线英寸换算。</summary>
    [JsonPropertyName("mode")] public string Mode { get; set; } = ModeAuto;
    [JsonPropertyName("scale")] public double ScalePercent { get; set; } = 100;
    [JsonPropertyName("inches")] public double Inches { get; set; }

    [JsonPropertyName("follow"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EdgeFollow? Follow { get; set; }

    public MonitorSetting Clone() => (MonitorSetting)MemberwiseClone();
}

/// <summary>排列中的一台设备。位置、是否加入画布与显示器设置由任一设备修改（rev），显示器几何只由设备自己上报（mrev）。</summary>
public sealed class DeviceEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    /// <summary>主显示器左上角在排列中的位置（布局单位，约 1/96 英寸）。</summary>
    [JsonPropertyName("x")] public double X { get; set; }
    [JsonPropertyName("y")] public double Y { get; set; }
    /// <summary>
    /// 是否已加入屏幕排列画布：false 表示停留在标题栏“未加入设备”标签区；null 为旧版本数据（兼容视为已加入）。
    /// 随 <see cref="Rev"/> 在网络内同步。
    /// </summary>
    [JsonPropertyName("joined"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Joined { get; set; }
    [JsonIgnore] public bool IsJoined => Joined ?? true;
    [JsonPropertyName("rev")] public long Rev { get; set; }
    [JsonPropertyName("mrev")] public long MRev { get; set; }
    [JsonPropertyName("monitors")] public List<MonitorInfo> Monitors { get; set; } = [];
    [JsonPropertyName("settings")] public Dictionary<string, MonitorSetting> Settings { get; set; } = new(StringComparer.Ordinal);

    public DeviceEntry Clone() => new()
    {
        Name = Name,
        X = X,
        Y = Y,
        Joined = Joined,
        Rev = Rev,
        MRev = MRev,
        Monitors = Monitors.Select(m => m.Clone()).ToList(),
        Settings = Settings.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal)
    };

    public MonitorSetting SettingFor(string monitorId) =>
        Settings.TryGetValue(monitorId, out var s) ? s : new MonitorSetting();
}

/// <summary>一台设备对其所在连通域的控制权声明（随排列文档在网络内同步，按 rev 后写者胜）。</summary>
public sealed class ControlClaim
{
    [JsonPropertyName("active")] public bool Active { get; set; }
    [JsonPropertyName("rev")] public long Rev { get; set; }
    /// <summary>首次获得当前控制权时的逻辑版本（用于单屏桥接两个有控域时保留较早获得控制权的一方）。</summary>
    [JsonPropertyName("since")] public long Since { get; set; }

    public ControlClaim Clone() => (ControlClaim)MemberwiseClone();
}

/// <summary>所有已配对设备共享的排列文档，按设备逐项“后写者胜”合并。</summary>
public sealed class LayoutDoc
{
    [JsonPropertyName("devices")] public Dictionary<string, DeviceEntry> Devices { get; set; } = new(StringComparer.Ordinal);

    /// <summary>各设备的域控制权声明（仅运行时同步，不在磁盘持久恢复为旧控制权）。</summary>
    [JsonPropertyName("controls"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, ControlClaim>? Controls { get; set; }

    public Dictionary<string, ControlClaim> EnsureControls() => Controls ??= new(StringComparer.Ordinal);

    public LayoutDoc Clone() => new()
    {
        Devices = Devices.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal),
        Controls = Controls is null ? null : Controls.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal)
    };

    /// <summary>只保留布局几何的副本（持久化到磁盘时剥离运行期控制权状态）。</summary>
    public LayoutDoc WithoutControls() => new()
    {
        Devices = Devices.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal),
        Controls = null
    };

    /// <summary>文档中出现过的最大版本号，用于生成严格递增的新版本（不受各机时钟偏差影响）。</summary>
    public long MaxRev()
    {
        long max = Devices.Count == 0 ? 0 : Devices.Values.Max(d => Math.Max(d.Rev, d.MRev));
        if (Controls is { Count: > 0 })
        {
            long cmax = Controls.Values.Max(c => c.Rev);
            if (cmax > max) max = cmax;
        }
        return max;
    }

    public long NextRev() => Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), MaxRev() + 1);

    /// <summary>合并对方发来的文档，只接收 <paramref name="known"/> 中的设备。返回是否有变化。</summary>
    public bool Merge(LayoutDoc incoming, IReadOnlySet<string> known, bool mergePositions = true, bool mergeControls = true)
    {
        bool changed = false;
        foreach (var (id, inc) in incoming.Devices)
        {
            if (!known.Contains(id)) continue;
            if (!Devices.TryGetValue(id, out var cur))
            {
                Devices[id] = inc.Clone();
                changed = true;
                continue;
            }
            if (mergePositions && inc.Rev > cur.Rev)
            {
                cur.X = inc.X;
                cur.Y = inc.Y;
                cur.Joined = inc.Joined;
                cur.Rev = inc.Rev;
                cur.Settings = inc.Clone().Settings;
                changed = true;
            }
            if (inc.MRev > cur.MRev)
            {
                cur.Name = inc.Name;
                cur.MRev = inc.MRev;
                cur.Monitors = inc.Monitors.Select(m => m.Clone()).ToList();
                changed = true;
            }
        }
        if (mergeControls && incoming.Controls is { Count: > 0 })
        {
            var dest = EnsureControls();
            foreach (var (id, inc) in incoming.Controls)
            {
                if (!known.Contains(id)) continue;
                if (!dest.TryGetValue(id, out var cur) || inc.Rev > cur.Rev)
                {
                    dest[id] = inc.Clone();
                    changed = true;
                }
            }
        }
        return changed;
    }
}
