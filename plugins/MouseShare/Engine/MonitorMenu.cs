using System.Globalization;
using static EasyTierExt.Contracts.Localization.Lang;

namespace MouseShare.Engine;

/// <summary>
/// 排列图里显示器的右键菜单（宿主 <c>screen_layout_menu</c> 能力）：标题行（编号 · 设备名、分辨率）+ 大小设置。
/// 菜单项 id：<c>scale:auto</c>、<c>scale:&lt;百分比&gt;</c>、<c>inches:&lt;英寸&gt;</c>（选择屏幕尺寸即切到“按屏幕尺寸”）。
/// </summary>
public static class MonitorMenu
{
    /// <summary>常见显示器尺寸（英寸）。</summary>
    public static readonly double[] CommonInches = [13.3, 14, 15.6, 16, 17.3, 21.5, 23.8, 27, 31.5, 34, 43];

    public const string RemoveFromLayoutId = "remove_from_layout";

    public static List<Dictionary<string, object?>> Build(
        string title,
        string resolution,
        MonitorSetting setting,
        double defaultInches,
        IReadOnlyList<int> scalePercents,
        bool locked = false,
        bool canRemove = false)
    {
        bool size = setting.Mode == MonitorSetting.ModeSize;
        bool scale = setting.Mode == MonitorSetting.ModeScale;
        double currentInches = size && setting.Inches >= 3 ? Math.Round(setting.Inches, 1) : Math.Round(defaultInches, 1);

        var inches = CommonInches.ToList();
        if (!inches.Any(x => Math.Abs(x - currentInches) < 0.05)) inches.Add(currentInches);
        inches.Sort();

        var items = new List<Dictionary<string, object?>>
        {
            Header(title),
            Header(resolution),
            new() { ["separator"] = true },
            Item("scale:auto", Tr("跟随系统", "Follow system"), setting.Mode is not MonitorSetting.ModeSize and not MonitorSetting.ModeScale, locked),
            new()
            {
                ["label"] = size ? Tr($"按屏幕尺寸（{Format(currentInches)} 英寸）", $"By screen size ({Format(currentInches)}\")") : Tr("按屏幕尺寸", "By screen size"),
                ["checked"] = size,
                ["disabled"] = locked,
                ["items"] = inches.Select(x => Item(
                    "inches:" + x.ToString("0.0", CultureInfo.InvariantCulture),
                    Math.Abs(x - defaultInches) < 0.05 && !CommonInches.Contains(x) ? Tr($"{Format(x)} 英寸（按分辨率估计）", $"{Format(x)}\" (estimated from resolution)") : Tr($"{Format(x)} 英寸", $"{Format(x)}\""),
                    size && Math.Abs(x - currentInches) < 0.05,
                    locked)).ToList()
            },
            new()
            {
                ["label"] = scale ? Tr($"按比例（{Math.Round(setting.ScalePercent)}%）", $"By percentage ({Math.Round(setting.ScalePercent)}%)") : Tr("按比例", "By percentage"),
                ["checked"] = scale,
                ["disabled"] = locked,
                ["items"] = scalePercents.Select(p => Item($"scale:{p}", $"{p}%", scale && Math.Abs(setting.ScalePercent - p) < 0.5, locked)).ToList()
            }
        };
        if (canRemove)
        {
            items.Add(new() { ["separator"] = true });
            var remove = new Dictionary<string, object?>
            {
                ["id"] = RemoveFromLayoutId,
                ["label"] = Tr("移出排列", "Remove from layout")
            };
            if (locked) remove["disabled"] = true;
            items.Add(remove);
        }
        return items;
    }

    /// <summary>解析菜单项 id：大小方式（<c>auto</c> / 百分比字符串）或屏幕尺寸，二选一；无法识别返回 false。</summary>
    public static bool TryParse(string? itemId, out string? scale, out double? inches)
    {
        scale = null;
        inches = null;
        if (string.IsNullOrEmpty(itemId)) return false;
        if (itemId.StartsWith("scale:", StringComparison.Ordinal))
        {
            var v = itemId["scale:".Length..];
            if (v == MonitorSetting.ModeAuto || int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                scale = v;
                return true;
            }
            return false;
        }
        if (itemId.StartsWith("inches:", StringComparison.Ordinal)
            && double.TryParse(itemId["inches:".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out double i)
            && double.IsFinite(i) && i is >= 5 and <= 150)
        {
            inches = i;
            return true;
        }
        return false;
    }

    private static string Format(double inches) => inches.ToString("0.#", CultureInfo.InvariantCulture);

    private static Dictionary<string, object?> Header(string label) => new() { ["label"] = label, ["disabled"] = true };

    private static Dictionary<string, object?> Item(string id, string label, bool isChecked, bool disabled = false)
    {
        var item = new Dictionary<string, object?> { ["id"] = id, ["label"] = label, ["checked"] = isChecked };
        if (disabled) item["disabled"] = true;
        return item;
    }
}
