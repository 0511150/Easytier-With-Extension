using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using static EasyTierExt.Contracts.Localization.Lang;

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
    bool DropOverlay = false,
    bool LegacyNotice = false,
    bool TitleBarTools = false,
    bool PageFileDrop = false);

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
    public static string AddButtonLabel(bool dropOpen) => Tr("分享文件", "Share files");

    /// <summary>“N 个待下载”标记的文字。</summary>
    public static string PendingBadgeText(int pending) => Tr($"{pending} 个待下载", $"{pending} to download");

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
        if (skipped <= 0) return Tr($"已分享 {added} 个文件", added == 1 ? "Shared 1 file" : $"Shared {added} files");
        if (added > 0) return Tr($"已分享 {added} 个，{skipped} 个未添加", $"Shared {added}, {skipped} not added");
        string reason = firstReason ?? string.Empty;
        int paren = reason.IndexOfAny(['（', '(']);
        if (paren > 0) reason = reason[..paren];
        reason = reason.Trim().TrimEnd('。', '.');
        return reason.Length == 0 ? Tr($"{skipped} 个文件未添加", skipped == 1 ? "1 file not added" : $"{skipped} files not added")
            : skipped == 1 ? Tr($"未添加：{reason}", $"Not added: {reason}")
            : Tr($"{skipped} 个未添加：{reason}", $"{skipped} not added: {reason}");
    }

    public static UiPageSchema BuildPage(FileSharePageModel m)
    {
        // 页面名称与在线网络数主程序顶栏已经显示，这里不再重复一行标题；
        // 只有主程序不支持顶栏通知时保留一行提示（显示添加 / 下载结果）
        var sections = new List<UiSection>();
        if (m.LegacyNotice)
        {
            sections.Add(new UiSection
            {
                Id = "header",
                Compact = true,
                Items = [new UiItem { Key = "notice", Type = "alert", Severity = "info", Value = J(new { message = string.Empty, visible = false }) }]
            });
        }

        if (m.ShowSettings)
        {
            // 先选文件、再选分享对象：添加文件后弹出，默认沿用上次的选择
            var items = new List<UiItem>
            {
                new()
                {
                    Key = "new_audience", Type = "segmented", Label = Tr("分享给", "Share with"),
                    Value = J(m.NewAllDevices ? "all" : "devices"),
                    Options = [UiValues.Option(Tr("所有人", "Everyone"), "all"), UiValues.Option(Tr("指定用户", "Specific users"), "devices")]
                }
            };
            if (!m.NewAllDevices) items.Add(DeviceChecklist("new_devices", m.DeviceOptions, m.NewDeviceIds));
            if (m.PendingShareCount > 0)
            {
                items.Add(new UiItem { Key = "btn_settings_cancel", Type = "button", Label = Tr("取消", "Cancel") });
                items.Add(new UiItem { Key = "btn_settings_done", Type = "button", Label = Tr("分享", "Share"), Primary = true });
            }
            else
            {
                items.Add(new UiItem { Key = "btn_settings_done", Type = "button", Label = Tr("完成", "Done"), Primary = true });
            }
            string title = m.PendingShareCount > 0
                ? Tr($"分享 {m.PendingShareCount} 个文件", m.PendingShareCount == 1 ? "Share 1 file" : $"Share {m.PendingShareCount} files")
                : Tr("分享设置", "Share settings");
            // 主程序 2.0.6 起为页面中央的浮层，不推动文件列表；旧主程序照常显示在页面中
            sections.Add(new UiSection { Id = "settings", Title = title, Icon = UiIconNames.Upload, Items = items, Overlay = string.Empty });
        }

        if (m.EditingName is { } editing)
        {
            var items = new List<UiItem>
            {
                new()
                {
                    Key = "edit_audience", Type = "radio", Label = Tr("分享给", "Share with"),
                    Value = J(m.EditAll ? "all" : "devices"),
                    Options = [UiValues.Option(Tr("所有人", "Everyone"), "all"), UiValues.Option(Tr("指定用户", "Specific users"), "devices")]
                }
            };
            if (!m.EditAll) items.Add(DeviceChecklist("edit_devices", m.DeviceOptions, m.EditIds));
            items.Add(new UiItem { Key = "btn_edit_cancel", Type = "button", Label = Tr("取消", "Cancel") });
            items.Add(new UiItem { Key = "btn_edit_save", Type = "button", Label = Tr("保存", "Save"), Primary = true });
            sections.Add(new UiSection { Id = "edit", Title = Tr($"修改分享对象 · {editing}", $"Change recipients · {editing}"), Icon = UiIconNames.Edit, Items = items, Overlay = string.Empty });
        }

        var dirActions = new List<UiRowAction> { new() { Id = "change", Label = Tr("更改", "Change"), Style = UiItemStyles.Link } };
        if (m.CanOpenPath) dirActions.Add(new UiRowAction { Id = "open_dir", Label = Tr("打开目录", "Open folder"), Icon = UiIconNames.External });
        var addButton = new UiItem
        {
            Key = "btn_add", Type = "button", Label = m.CanToggleDrop ? AddButtonLabel(m.DropOpen) : Tr("分享文件", "Share files"),
            Icon = UiIconNames.Plus, Style = UiItemStyles.Accent
        };
        if (m.TitleBarTools)
        {
            sections.Add(new UiSection
            {
                Id = "title_tools",
                Layout = "title",
                Items =
                [
                    new UiItem { Key = "pending_chips", Type = "chips", Value = J(Array.Empty<object>()) },
                    new UiItem { Key = "btn_refresh", Type = "icon_button", Label = Tr("刷新", "Refresh"), Icon = UiIconNames.Refresh },
                    new UiItem { Key = "btn_download_all", Type = "button", Label = Tr("全部下载", "Download all") },
                    addButton
                ]
            });
        }
        sections.Add(new UiSection
        {
            Id = "files",
            Title = m.TitleBarTools ? string.Empty : Tr("文件", "Files"),
            // 主程序 2.0.6 起占满剩余高度、文件列表在卡片内滚动；旧主程序忽略
            Fill = true,
            Layout = "flat",
            Icon = m.TitleBarTools ? null : UiIconNames.Folder,
            HeaderItems = m.TitleBarTools ? null :
            [
                new UiItem { Key = "pending_badge", Type = "badge", Severity = "info", Value = J(new { text = PendingBadgeText(0), visible = false }) },
                new UiItem { Key = "btn_refresh", Type = "icon_button", Label = Tr("刷新", "Refresh"), Icon = UiIconNames.Refresh },
                new UiItem { Key = "btn_download_all", Type = "button", Label = Tr("全部下载", "Download all") },
                addButton
            ],
            Items =
            [
                // 主程序支持整页拖放或浮层时不在文件列表上方占位置；支持整页拖放时无需点击即可直接拖入
                .. (m.PageFileDrop || m.DropOverlay) ? Array.Empty<UiItem>() :
                [
                    new UiItem
                    {
                        Key = "drop", Type = "drop_zone", Label = DropLabel,
                        Hidden = m.CanToggleDrop ? !m.DropOpen : null
                    }
                ],
                new UiItem
                {
                    Key = "files", Type = "file_list", Style = UiItemStyles.NoBottomBorder,
                    Placeholder = m.TitleBarTools ? null : m.PageFileDrop
                        ? Tr("暂无文件：点“分享文件”或将文件拖到这里分享给别人，别人分享给你的也显示在这里（对方也需要安装本插件）",
                            "No files yet. Click \"Share files\" or drag files here to share with others. Files others share with you show up here too (they also need this plugin)")
                        : Tr("暂无文件：点“分享文件”分享给别人，别人分享给你的也显示在这里（对方也需要安装本插件）",
                            "No files yet. Click \"Share files\" to share with others. Files others share with you show up here too (they also need this plugin)"),
                    Value = J(Array.Empty<object>())
                },
                new UiItem { Key = "dl_dir", Type = "path", Label = Tr("保存至", "Save to"), Value = J(m.DownloadDirectory), RowActions = dirActions, Style = UiItemStyles.TopDivider }
            ]
        });

        if (!m.PageFileDrop && m.DropOverlay && m.DropOpen)
        {
            sections.Add(new UiSection
            {
                Id = DropPanelId,
                Overlay = "btn_add",
                Items = [new UiItem { Key = "drop", Type = "drop_zone", Label = DropLabel }]
            });
        }

        return new UiPageSchema
        {
            Sections = sections,
            FileDrop = m.PageFileDrop ? new UiFileDrop { Key = "drop", Label = Tr("将文件拖到这里", "Drop files here") } : null
        };
    }

    private static string DropLabel => Tr("将文件拖到这里，或点击选择文件", "Drag files here, or click to choose");

    /// <summary>拖放区浮层的区块 id（点浮层外关闭时回传 dismiss）。</summary>
    public const string DropPanelId = "drop_panel";

    /// <summary>拖放区菜单按钮的文字（2.0.5 起的主程序直接显示在按钮上，旧主程序作为提示）。</summary>
    public static string AudienceSummary(bool allDevices) => allDevices
        ? Tr("新分享默认给：所有人", "New shares go to: Everyone")
        : Tr("新分享默认给：指定用户", "New shares go to: Specific users");

    /// <summary>拖放区菜单：新分享的默认对象。</summary>
    public static JsonElement SettingsMenu(bool allDevices) => J(new object[]
    {
        new { label = Tr("新分享默认给", "New shares go to"), disabled = true },
        new { id = "aud_all", label = Tr("所有人", "Everyone"), @checked = allDevices },
        new { id = "aud_devices", label = Tr("指定用户…", "Specific users…"), @checked = !allDevices }
    });

    public static UiItem DeviceChecklist(string key, IReadOnlyList<(string Id, string Label)> options, IReadOnlyList<string> selected) =>
        options.Count == 0
            ? new UiItem
            {
                Key = key + "_empty", Type = "text",
                Value = J(Tr("暂未发现其他用户（对方也需安装本插件），可先选择“所有人”", "No other users found yet (they also need this plugin). You can choose \"Everyone\" for now"))
            }
            : new UiItem
            {
                Key = key, Type = "checklist",
                Value = J(selected),
                Options = options.Select(o => UiValues.Option(o.Label, o.Id)).ToList()
            };

    /// <summary>“我分享的文件”的一行：状态为在线 / 离线 / 正在计算校验值，操作都在“⋯”菜单里。</summary>
    public static Dictionary<string, object?> ShareRow(string id, string name, string size, string audience, string? downloads,
        bool online, bool hashed, bool hashing, bool canOpenPath)
    {
        object status = !online ? Status(OfflineText, UiTones.Warning)
            : !hashed ? Status(hashing ? Tr("正在计算校验值", "Computing checksum") : Tr("等待计算校验值", "Waiting to compute checksum"), UiTones.Muted)
            : Status(Tr("在线", "Online"), UiTones.Success);
        var menu = new List<object> { new { id = "edit", label = Tr("修改分享对象", "Change recipients") } };
        if (canOpenPath && online) menu.Add(new { id = "reveal", label = ShowInFolderText });
        menu.Add(new { separator = true });
        menu.Add(new { id = "remove", label = Tr("取消分享", "Stop sharing") });
        string subtitle = Tr($"{size} · 我分享给 {audience}", $"{size} · Shared with {audience}");
        if (!string.IsNullOrEmpty(downloads)) subtitle += Tr($" · 已下载：{downloads}", $" · Downloaded by: {downloads}");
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
                status = Status(detail ?? Tr("下载中", "Downloading"), UiTones.Accent);
                shownProgress = progress ?? -1;
                actions.Add(Action("cancel", Tr("取消", "Cancel"), UiItemStyles.Outline));
                break;
            case IncomingState.Offline:
                status = Status(OfflineText, UiTones.Muted);
                break;
            case IncomingState.PeerError:
                status = Status(string.IsNullOrEmpty(detail) ? Tr("无法连接分享者", "Can't reach the sharer") : Tr($"无法连接：{detail}", $"Can't connect: {detail}"), UiTones.Error);
                break;
            case IncomingState.Failed:
                status = Status(detail ?? Tr("下载失败", "Download failed"), UiTones.Error);
                actions.Add(Action("download", hasPart ? Tr("继续", "Resume") : Tr("重试", "Retry"), UiItemStyles.Accent));
                break;
            case IncomingState.Done:
                status = Status(Tr("已完成", "Done"), UiTones.Success);
                if (canOpenPath)
                {
                    actions.Add(Action("open", Tr("打开", "Open"), UiItemStyles.Outline));
                    menu.Add(new { id = "reveal", label = ShowInFolderText });
                }
                break;
            case IncomingState.Preparing:
                status = Status(Tr("分享端正在准备", "Sharer is preparing"), UiTones.Muted);
                break;
            case IncomingState.Partial:
                status = Status(Tr("已下载一部分", "Partly downloaded"), UiTones.Muted);
                actions.Add(Action("download", Tr("继续", "Resume"), UiItemStyles.Accent));
                break;
            case IncomingState.NewVersion:
                status = Status(Tr("有新版本", "New version"), UiTones.Accent);
                actions.Add(Action("download", Tr("下载", "Download"), UiItemStyles.Accent));
                break;
            default:
                status = Status(Tr("待下载", "Ready to download"), UiTones.Muted);
                actions.Add(Action("download", Tr("下载", "Download"), UiItemStyles.Accent));
                break;
        }
        if (hasPart && state != IncomingState.Running) menu.Add(new { id = "discard", label = Tr("删除下载进度", "Delete partial download") });
        return new Dictionary<string, object?>
        {
            ["id"] = id,
            ["icon"] = UiFileKinds.ForFileName(name),
            ["title"] = name,
            ["subtitle"] = Tr($"{size} · 来自 {sharer}", $"{size} · From {sharer}"),
            ["status"] = status,
            ["progress"] = shownProgress,
            ["actions"] = actions,
            ["menu"] = menu.Count > 0 ? menu : null
        };
    }

    /// <summary>可以一键“全部下载”的状态（也计入“N 个待下载”）。</summary>
    public static bool IsPending(IncomingState state) =>
        state is IncomingState.Ready or IncomingState.NewVersion or IncomingState.Partial;

    private static string OfflineText => Tr("离线（文件已移动或删除）", "Offline (file moved or deleted)");

    private static string ShowInFolderText => Tr("在文件夹中显示", "Show in folder");

    private static object Status(string text, string tone) => new { text, tone };

    private static object Action(string id, string label, string style) => new { id, label, style };

    private static JsonElement J<T>(T value) => UiValues.Json(value);
}
