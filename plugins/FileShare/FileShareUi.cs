using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;

namespace FileSharePlugin;

/// <summary>“接收文件”列表中一个文件的状态（按优先级从上到下判断）。</summary>
public enum IncomingState
{
    /// <summary>正在下载或排队。</summary>
    Running,
    /// <summary>分享端的文件已移动或删除。</summary>
    Offline,
    /// <summary>分享者暂时无法连接。</summary>
    PeerError,
    /// <summary>上次下载失败或被取消。</summary>
    Failed,
    /// <summary>本次运行中已下载当前版本。</summary>
    Done,
    /// <summary>分享端还在计算校验值。</summary>
    Preparing,
    /// <summary>已下载一部分（有 .part 临时文件），可继续。</summary>
    Partial,
    /// <summary>下载过旧版本，分享端有新版本。</summary>
    NewVersion,
    /// <summary>待下载。</summary>
    Ready
}

/// <summary>新布局（设计稿）页面需要的状态。</summary>
public sealed record FileSharePageModel(
    bool NewAllDevices,
    IReadOnlyList<string> NewDeviceIds,
    IReadOnlyList<(string Id, string Label)> DeviceOptions,
    bool ShowSettings,
    int PendingShareCount,
    string? EditingName,
    bool EditAll,
    IReadOnlyList<string> EditIds,
    bool CanOpenPath,
    string DownloadDirectory,
    bool CanToggleDrop = false,
    bool DropOpen = false,
    bool DropOverlay = false);

/// <summary>
/// 文件分享页面的新布局（主程序声明 section_header / file_list / drop_zone / path_bar 界面能力与 pick_files / pick_folder 时启用）：
/// 页面标题行 → 分享设置 / 修改分享对象 → “文件”卡片（拖放区 + 分享和接收合在一起的文件列表 + 保存位置）。
/// 拖放区平时收起，点“分享文件”展开（主程序支持 visibility 时；否则一直显示，按钮直接打开选择框）。
/// 不支持这些能力的旧主程序继续使用原来的表格布局（见 Program.BuildLegacySchema）。
/// </summary>
public static class FileShareUi
{
    /// <summary>合并列表里“我分享的文件”行 id 的前缀。</summary>
    public const string SharePrefix = "s:";
    /// <summary>合并列表里“接收的文件”行 id 的前缀。</summary>
    public const string IncomingPrefix = "r:";

    /// <summary>“分享文件”按钮的文字：展开 / 收起拖放区时不变（按钮宽度不变，旁边的按钮不移动）。</summary>
    public static string AddButtonLabel(bool dropOpen) => "分享文件";

    /// <summary>新布局需要的全部能力。</summary>
    public static bool Supported(Func<string, bool> hasUiFeature, Func<string, bool> hasHostFeature) =>
        hasHostFeature(HostFeatures.PickFiles) && hasHostFeature(HostFeatures.PickFolder) &&
        hasUiFeature(UiFeatures.SectionHeader) && hasUiFeature(UiFeatures.FileList) &&
        hasUiFeature(UiFeatures.DropZone) && hasUiFeature(UiFeatures.PathBar);

    /// <summary>
    /// 添加分享结果的一行提示（通知规范：精简、不带句号）：“已分享 3 个文件”“已分享 2 个，1 个未添加”“未添加：文件不存在”。
    /// <paramref name="firstReason"/> 为第一个未添加文件的原因，去掉括号里的补充说明。
    /// </summary>
    public static string AddSharesNotice(int added, int skipped, string? firstReason)
    {
        if (skipped <= 0) return $"已分享 {added} 个文件";
        if (added > 0) return $"已分享 {added} 个，{skipped} 个未添加";
        string reason = firstReason ?? string.Empty;
        int paren = reason.IndexOf('（');
        if (paren > 0) reason = reason[..paren];
        reason = reason.Trim().TrimEnd('。');
        return reason.Length == 0 ? $"{skipped} 个文件未添加" : skipped == 1 ? $"未添加：{reason}" : $"{skipped} 个未添加：{reason}";
    }

    public static UiPageSchema BuildPage(FileSharePageModel m)
    {
        var sections = new List<UiSection>
        {
            new()
            {
                Id = "header",
                Title = "文件分享",
                Icon = UiIconNames.Folder,
                Layout = "header",
                Items =
                [
                    new UiItem { Key = "net_status", Type = "status", Icon = UiIconNames.CheckCircle, Severity = "success", Value = J("在线网络：0") },
                    new UiItem { Key = "device_name", Type = "status", Column = "right", Value = J(string.Empty) },
                    new UiItem { Key = "notice", Type = "alert", Severity = "info", Value = J(new { message = string.Empty, visible = false }) }
                ]
            }
        };

        if (m.ShowSettings)
        {
            // 先选文件、再选分享对象：添加文件后弹出，默认沿用上次的选择
            var items = new List<UiItem>
            {
                new()
                {
                    Key = "new_audience", Type = "segmented", Label = "分享给",
                    Value = J(m.NewAllDevices ? "all" : "devices"),
                    Options = [UiValues.Option("所有人", "all"), UiValues.Option("指定用户", "devices")]
                }
            };
            if (!m.NewAllDevices) items.Add(DeviceChecklist("new_devices", m.DeviceOptions, m.NewDeviceIds));
            if (m.PendingShareCount > 0)
            {
                items.Add(new UiItem { Key = "btn_settings_cancel", Type = "button", Label = "取消" });
                items.Add(new UiItem { Key = "btn_settings_done", Type = "button", Label = "分享", Primary = true });
            }
            else
            {
                items.Add(new UiItem { Key = "btn_settings_done", Type = "button", Label = "完成", Primary = true });
            }
            string title = m.PendingShareCount > 0 ? $"分享 {m.PendingShareCount} 个文件" : "分享设置";
            // 主程序 2.0.6 起为页面中央的浮层，不推动文件列表；旧主程序照常显示在页面中
            sections.Add(new UiSection { Id = "settings", Title = title, Icon = UiIconNames.Upload, Items = items, Overlay = string.Empty });
        }

        if (m.EditingName is { } editing)
        {
            var items = new List<UiItem>
            {
                new()
                {
                    Key = "edit_audience", Type = "radio", Label = "分享给",
                    Value = J(m.EditAll ? "all" : "devices"),
                    Options = [UiValues.Option("所有人", "all"), UiValues.Option("指定用户", "devices")]
                }
            };
            if (!m.EditAll) items.Add(DeviceChecklist("edit_devices", m.DeviceOptions, m.EditIds));
            items.Add(new UiItem { Key = "btn_edit_cancel", Type = "button", Label = "取消" });
            items.Add(new UiItem { Key = "btn_edit_save", Type = "button", Label = "保存", Primary = true });
            sections.Add(new UiSection { Id = "edit", Title = $"修改分享对象 · {editing}", Icon = UiIconNames.Edit, Items = items, Overlay = string.Empty });
        }

        var dirActions = new List<UiRowAction> { new() { Id = "change", Label = "更改", Style = UiItemStyles.Link } };
        if (m.CanOpenPath) dirActions.Add(new UiRowAction { Id = "open_dir", Label = "打开目录", Icon = UiIconNames.External });
        sections.Add(new UiSection
        {
            Id = "files",
            Title = "文件",
            // 主程序 2.0.6 起占满剩余高度、文件列表在卡片内滚动；旧主程序忽略
            Fill = true,
            Icon = UiIconNames.Folder,
            HeaderItems =
            [
                new UiItem { Key = "pending_badge", Type = "badge", Severity = "info", Value = J(new { text = "0 个待下载", visible = false }) },
                new UiItem { Key = "btn_refresh", Type = "icon_button", Label = "刷新", Icon = UiIconNames.Refresh },
                new UiItem { Key = "btn_download_all", Type = "button", Label = "全部下载" },
                new UiItem
                {
                    Key = "btn_add", Type = "button", Label = m.CanToggleDrop ? AddButtonLabel(m.DropOpen) : "分享文件",
                    Icon = UiIconNames.Plus, Style = UiItemStyles.Accent
                }
            ],
            Items =
            [
                // 主程序支持浮层时拖放区弹在“分享文件”按钮下方，不占文件列表的位置
                .. m.DropOverlay ? Array.Empty<UiItem>() :
                [
                    new UiItem
                    {
                        Key = "drop", Type = "drop_zone", Label = "将文件拖到这里，或点击选择文件",
                        Hidden = m.CanToggleDrop ? !m.DropOpen : null
                    }
                ],
                new UiItem
                {
                    Key = "files", Type = "file_list",
                    Placeholder = "暂无文件：点“分享文件”分享给别人，别人分享给你的也显示在这里（对方也需要安装本插件）",
                    Value = J(Array.Empty<object>())
                },
                new UiItem { Key = "dl_dir", Type = "path", Label = "保存至", Value = J(m.DownloadDirectory), RowActions = dirActions }
            ]
        });

        if (m.DropOverlay && m.DropOpen)
        {
            sections.Add(new UiSection
            {
                Id = DropPanelId,
                Overlay = "btn_add",
                Items = [new UiItem { Key = "drop", Type = "drop_zone", Label = "将文件拖到这里，或点击选择文件" }]
            });
        }

        return new UiPageSchema { Sections = sections };
    }

    /// <summary>拖放区浮层的区块 id（点浮层外关闭时回传 dismiss）。</summary>
    public const string DropPanelId = "drop_panel";

    /// <summary>拖放区菜单按钮的文字（2.0.5 起的主程序直接显示在按钮上，旧主程序作为提示）。</summary>
    public static string AudienceSummary(bool allDevices) => allDevices ? "新分享默认给：所有人" : "新分享默认给：指定用户";

    /// <summary>拖放区菜单：新分享的默认对象。</summary>
    public static JsonElement SettingsMenu(bool allDevices) => J(new object[]
    {
        new { label = "新分享默认给", disabled = true },
        new { id = "aud_all", label = "所有人", @checked = allDevices },
        new { id = "aud_devices", label = "指定用户…", @checked = !allDevices }
    });

    public static UiItem DeviceChecklist(string key, IReadOnlyList<(string Id, string Label)> options, IReadOnlyList<string> selected) =>
        options.Count == 0
            ? new UiItem { Key = key + "_empty", Type = "text", Label = "用户", Value = J("暂未发现其他用户（对方也需安装本插件），可先选择“所有人”") }
            : new UiItem
            {
                Key = key, Type = "checklist", Label = "用户",
                Subtitle = "按设备识别，对方换了 IP 或网络也不受影响",
                Value = J(selected),
                Options = options.Select(o => UiValues.Option(o.Label, o.Id)).ToList()
            };

    /// <summary>“我分享的文件”的一行：状态为在线 / 离线 / 正在计算校验值，操作都在“⋯”菜单里。</summary>
    public static Dictionary<string, object?> ShareRow(string id, string name, string size, string audience, string? downloads,
        bool online, bool hashed, bool hashing, bool canOpenPath)
    {
        object status = !online ? Status("离线（文件已移动或删除）", UiTones.Warning)
            : !hashed ? Status(hashing ? "正在计算校验值" : "等待计算校验值", UiTones.Muted)
            : Status("在线", UiTones.Success);
        var menu = new List<object> { new { id = "edit", label = "修改分享对象" } };
        if (canOpenPath && online) menu.Add(new { id = "reveal", label = "在文件夹中显示" });
        menu.Add(new { separator = true });
        menu.Add(new { id = "remove", label = "取消分享" });
        string subtitle = $"{size} · 我分享给 {audience}";
        if (!string.IsNullOrEmpty(downloads)) subtitle += $" · 已下载：{downloads}";
        return new Dictionary<string, object?>
        {
            ["id"] = id,
            ["icon"] = UiFileKinds.ForFileName(name),
            ["title"] = name,
            ["subtitle"] = subtitle,
            ["status"] = status,
            ["actions"] = Array.Empty<object>(),
            ["menu"] = menu
        };
    }

    /// <summary>“接收文件”的一行：状态文字 + 下载 / 取消 / 打开按钮，删除进度与“在文件夹中显示”放在菜单里。</summary>
    public static Dictionary<string, object?> IncomingRow(string id, string name, string size, string sharer, IncomingState state,
        string? detail, double? progress, bool hasPart, bool canOpenPath)
    {
        var actions = new List<object>();
        var menu = new List<object>();
        object status;
        double? shownProgress = null;
        switch (state)
        {
            case IncomingState.Running:
                status = Status(detail ?? "下载中", UiTones.Accent);
                shownProgress = progress ?? -1;
                actions.Add(Action("cancel", "取消", UiItemStyles.Outline));
                break;
            case IncomingState.Offline:
                status = Status("离线（文件已移动或删除）", UiTones.Muted);
                break;
            case IncomingState.PeerError:
                status = Status(string.IsNullOrEmpty(detail) ? "无法连接分享者" : $"无法连接：{detail}", UiTones.Error);
                break;
            case IncomingState.Failed:
                status = Status(detail ?? "下载失败", UiTones.Error);
                actions.Add(Action("download", hasPart ? "继续" : "重试", UiItemStyles.Accent));
                break;
            case IncomingState.Done:
                status = Status("已完成", UiTones.Success);
                if (canOpenPath)
                {
                    actions.Add(Action("open", "打开", UiItemStyles.Outline));
                    menu.Add(new { id = "reveal", label = "在文件夹中显示" });
                }
                break;
            case IncomingState.Preparing:
                status = Status("分享端正在准备", UiTones.Muted);
                break;
            case IncomingState.Partial:
                status = Status("已下载一部分", UiTones.Muted);
                actions.Add(Action("download", "继续", UiItemStyles.Accent));
                break;
            case IncomingState.NewVersion:
                status = Status("有新版本", UiTones.Accent);
                actions.Add(Action("download", "下载", UiItemStyles.Accent));
                break;
            default:
                status = Status("待下载", UiTones.Muted);
                actions.Add(Action("download", "下载", UiItemStyles.Accent));
                break;
        }
        if (hasPart && state != IncomingState.Running) menu.Add(new { id = "discard", label = "删除下载进度" });
        return new Dictionary<string, object?>
        {
            ["id"] = id,
            ["icon"] = UiFileKinds.ForFileName(name),
            ["title"] = name,
            ["subtitle"] = $"{size} · 来自 {sharer}",
            ["status"] = status,
            ["progress"] = shownProgress,
            ["actions"] = actions,
            ["menu"] = menu.Count > 0 ? menu : null
        };
    }

    /// <summary>可以一键“全部下载”的状态（也计入“N 个待下载”）。</summary>
    public static bool IsPending(IncomingState state) =>
        state is IncomingState.Ready or IncomingState.NewVersion or IncomingState.Partial;

    private static object Status(string text, string tone) => new { text, tone };

    private static object Action(string id, string label, string style) => new { id, label, style };

    private static JsonElement J<T>(T value) => UiValues.Json(value);
}
