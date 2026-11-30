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
    string DownloadDirectory);

/// <summary>
/// 文件分享页面的新布局（主程序声明 section_header / file_list / drop_zone / path_bar 界面能力与 pick_files / pick_folder 时启用）：
/// 页面标题行 → “我分享的文件”（拖放区 + 文件列表）→ 分享设置 / 修改分享对象 → “接收文件”（文件列表 + 保存位置）。
/// 不支持这些能力的旧主程序继续使用原来的表格布局（见 Program.BuildLegacySchema）。
/// </summary>
public static class FileShareUi
{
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
            },
            new()
            {
                Id = "share",
                Title = "我分享的文件",
                Icon = UiIconNames.Upload,
                HeaderItems = [new UiItem { Key = "btn_add", Type = "button", Label = "分享文件", Icon = UiIconNames.Plus, Style = UiItemStyles.Accent }],
                Items =
                [
                    new UiItem
                    {
                        Key = "drop", Type = "drop_zone", Label = "将文件拖到这里，或点击选择文件",
                        Placeholder = "分享设置", Menu = SettingsMenu(m.NewAllDevices)
                    },
                    new UiItem { Key = "shares", Type = "file_list", Value = J(Array.Empty<object>()) }
                ]
            }
        };

        if (m.ShowSettings)
        {
            var items = new List<UiItem>
            {
                new()
                {
                    Key = "new_audience", Type = "radio", Label = "新分享给",
                    Subtitle = "“所有人”包括现在和以后加入的所有设备、所有网络",
                    Value = J(m.NewAllDevices ? "all" : "devices"),
                    Options = [UiValues.Option("所有人", "all"), UiValues.Option("指定设备", "devices")]
                }
            };
            if (!m.NewAllDevices) items.Add(DeviceChecklist("new_devices", m.DeviceOptions, m.NewDeviceIds));
            if (m.PendingShareCount > 0)
            {
                items.Add(new UiItem { Key = "pending_text", Type = "text", Value = J($"有 {m.PendingShareCount} 个文件等待分享：选好分享对象后点“分享”。") });
                items.Add(new UiItem { Key = "btn_settings_cancel", Type = "button", Label = "不分享了" });
                items.Add(new UiItem { Key = "btn_settings_done", Type = "button", Label = $"分享 {m.PendingShareCount} 个文件", Primary = true });
            }
            else
            {
                items.Add(new UiItem { Key = "btn_settings_done", Type = "button", Label = "完成", Primary = true });
            }
            sections.Add(new UiSection { Id = "settings", Title = "分享设置", Icon = UiIconNames.Settings, Items = items });
        }

        if (m.EditingName is { } editing)
        {
            var items = new List<UiItem>
            {
                new()
                {
                    Key = "edit_audience", Type = "radio", Label = "分享给",
                    Value = J(m.EditAll ? "all" : "devices"),
                    Options = [UiValues.Option("所有人", "all"), UiValues.Option("指定设备", "devices")]
                }
            };
            if (!m.EditAll) items.Add(DeviceChecklist("edit_devices", m.DeviceOptions, m.EditIds));
            items.Add(new UiItem { Key = "btn_edit_cancel", Type = "button", Label = "取消" });
            items.Add(new UiItem { Key = "btn_edit_save", Type = "button", Label = "保存", Primary = true });
            sections.Add(new UiSection { Id = "edit", Title = $"修改分享对象 · {editing}", Icon = UiIconNames.Edit, Items = items });
        }

        var dirActions = new List<UiRowAction> { new() { Id = "change", Label = "更改", Style = UiItemStyles.Link } };
        if (m.CanOpenPath) dirActions.Add(new UiRowAction { Id = "open_dir", Label = "打开目录", Icon = UiIconNames.External });
        sections.Add(new UiSection
        {
            Id = "incoming",
            Title = "接收文件",
            Icon = UiIconNames.Download,
            HeaderItems =
            [
                new UiItem { Key = "pending_badge", Type = "badge", Severity = "info", Value = J(new { text = "0 个待下载", visible = false }) },
                new UiItem { Key = "btn_refresh", Type = "icon_button", Label = "刷新", Icon = UiIconNames.Refresh },
                new UiItem { Key = "btn_download_all", Type = "button", Label = "全部下载", Style = UiItemStyles.Accent }
            ],
            Items =
            [
                new UiItem
                {
                    Key = "incoming", Type = "file_list",
                    Placeholder = "暂时没有分享给你的文件（对方也需要安装并启用本插件）",
                    Value = J(Array.Empty<object>())
                },
                new UiItem { Key = "dl_dir", Type = "path", Label = "保存至", Value = J(m.DownloadDirectory), RowActions = dirActions }
            ]
        });

        return new UiPageSchema { Sections = sections };
    }

    /// <summary>拖放区“⋯”菜单：新分享的默认对象。</summary>
    public static JsonElement SettingsMenu(bool allDevices) => J(new object[]
    {
        new { label = "新分享默认给", disabled = true },
        new { id = "aud_all", label = "所有人", @checked = allDevices },
        new { id = "aud_devices", label = "指定设备…", @checked = !allDevices }
    });

    public static UiItem DeviceChecklist(string key, IReadOnlyList<(string Id, string Label)> options, IReadOnlyList<string> selected) =>
        options.Count == 0
            ? new UiItem { Key = key + "_empty", Type = "text", Label = "设备", Value = J("暂未发现其他运行本插件的设备，可先选择“所有人”") }
            : new UiItem
            {
                Key = key, Type = "checklist", Label = "设备",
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
        string subtitle = $"{size} · {audience}";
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
            ["subtitle"] = $"{size} · {sharer}",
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
