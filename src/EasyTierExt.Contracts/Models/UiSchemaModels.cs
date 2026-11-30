using System.Text.Json;
using System.Text.Json.Serialization;

namespace EasyTierExt.Contracts.Models;

public sealed class UiPageSchema
{
    [JsonPropertyName("sections")]
    public List<UiSection> Sections { get; set; } = [];
}

public sealed class UiSection
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("compact")]
    public bool Compact { get; set; }

    [JsonPropertyName("layout")]
    public string? Layout { get; set; }

    [JsonPropertyName("items")]
    public List<UiItem> Items { get; set; } = [];
}

public sealed class UiItem
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    /// <summary>
    /// Supported: switch, select, segmented, source_picker, input, number, status, button, table, chart, viewport,
    /// text, alert, badge, divider, progress, slider, checkbox, radio, checklist, textarea, password, link, image,
    /// key_value, stats, button_group, card_list, screen_layout
    /// </summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = "status";

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("column")]
    public string? Column { get; set; }

    [JsonPropertyName("stacked")]
    public bool Stacked { get; set; }

    [JsonPropertyName("primary")]
    public bool Primary { get; set; }

    [JsonPropertyName("active_tab")]
    public string? ActiveTab { get; set; }

    [JsonPropertyName("tabs")]
    public List<UiSelectOption>? Tabs { get; set; }

    [JsonPropertyName("cards")]
    public List<UiSourceCard>? Cards { get; set; }

    [JsonPropertyName("value")]
    public JsonElement? Value { get; set; }

    [JsonPropertyName("placeholder")]
    public string? Placeholder { get; set; }

    [JsonPropertyName("min")]
    public double? Min { get; set; }

    [JsonPropertyName("max")]
    public double? Max { get; set; }

    [JsonPropertyName("unit")]
    public string? Unit { get; set; }

    /// <summary>slider 的步进值。</summary>
    [JsonPropertyName("step")]
    public double? Step { get; set; }

    /// <summary>alert / badge 的样式：info、success、warning、error。</summary>
    [JsonPropertyName("severity")]
    public string? Severity { get; set; }

    /// <summary>link 点击时用系统浏览器打开的地址（仅限 http/https）。</summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("danger")]
    public bool Danger { get; set; }

    /// <summary>
    /// button 的配色（<see cref="UiItemStyles"/>，宿主 <c>ui_features</c> 含 <c>item_style</c> 时生效）：<c>success</c> 绿色、<c>accent</c> 蓝色、<c>danger</c> 红色。
    /// 可缺省；旧主程序忽略该字段，按 <see cref="Danger"/> / <see cref="Primary"/> 显示，所以需要红色时仍应同时设置 <c>danger: true</c>。
    /// </summary>
    [JsonPropertyName("style")]
    public string? Style { get; set; }

    [JsonPropertyName("disabled")]
    public bool Disabled { get; set; }

    [JsonPropertyName("options")]
    public List<UiSelectOption>? Options { get; set; }

    [JsonPropertyName("columns")]
    public List<UiTableColumn>? Columns { get; set; }

    [JsonPropertyName("row_actions")]
    public List<UiRowAction>? RowActions { get; set; }

    [JsonPropertyName("rows")]
    public List<Dictionary<string, JsonElement>>? Rows { get; set; }
}

/// <summary><see cref="UiItem.Style"/> 的取值。</summary>
public static class UiItemStyles
{
    /// <summary>绿色（如“同意”）。</summary>
    public const string Success = "success";

    /// <summary>蓝色强调色。</summary>
    public const string Accent = "accent";

    /// <summary>红色（与 <c>danger: true</c> 相同）。</summary>
    public const string Danger = "danger";
}

/// <summary>
/// <c>plugin.hello</c> 应答中 <c>ui_features</c> 的取值：宿主渲染器支持的扩展界面能力（2.0.0 正式版之后加入）。
/// 旧主程序不返回 <c>ui_features</c>，视为都不支持；插件按它决定是否走降级界面，不要按版本号猜测。
/// </summary>
public static class UiFeatures
{
    /// <summary>button 支持 <c>style</c> 配色。</summary>
    public const string ItemStyle = "item_style";

    /// <summary><c>screen_layout</c> 右键显示器时回传 <c>action: "context"</c>（value 为显示器 id）。</summary>
    public const string ScreenLayoutContext = "screen_layout_context";

    /// <summary><c>screen_layout</c> 的 value 支持 <c>pointer</c>：在显示器内的精确位置绘制鼠标指针。</summary>
    public const string ScreenLayoutPointer = "screen_layout_pointer";

    /// <summary>
    /// <c>screen_layout</c> 的显示器可带 <c>menu</c>（右键菜单项 <c>{ id, label, checked?, disabled?, items? }</c> 或 <c>{ separator: true }</c>）：
    /// 右键显示器时在鼠标处弹出菜单，选中后回传 <c>action: "menu"</c>，value 为 <c>{ screen, item }</c>。
    /// </summary>
    public const string ScreenLayoutMenu = "screen_layout_menu";

    /// <summary>本宿主支持的全部能力。</summary>
    public static readonly string[] All = [ItemStyle, ScreenLayoutContext, ScreenLayoutPointer, ScreenLayoutMenu];
}

public sealed class UiSelectOption
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public JsonElement Value { get; set; }
}

public sealed class UiTableColumn
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;
}

public sealed class UiRowAction
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("when_key")]
    public string? WhenKey { get; set; }

    [JsonPropertyName("when_equals")]
    public JsonElement? WhenEquals { get; set; }
}

public sealed class UiSourceCard
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("thumbnail_base64")]
    public string? ThumbnailBase64 { get; set; }
}

public sealed class UiSourcePickerState
{
    [JsonPropertyName("active_tab")]
    public string? ActiveTab { get; set; }

    [JsonPropertyName("selected_id")]
    public string? SelectedId { get; set; }

    [JsonPropertyName("cards")]
    public List<UiSourceCard>? Cards { get; set; }
}
