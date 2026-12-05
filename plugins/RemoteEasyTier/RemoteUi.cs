using System.Text.Json;
using EasyTierExt.Contracts.Models;
using RemoteEasyTier.Model;
using RemoteEasyTier.Remote;

namespace RemoteEasyTier;

/// <summary>服务器表单（浮层）的草稿：密码类字段只保存本次新输入的明文，留空表示不修改。</summary>
public sealed class ServerForm
{
    public bool IsNew { get; init; }
    public required ServerProfile Draft { get; init; }
    public string? NewPassword { get; set; }
    public string? NewPassphrase { get; set; }
    public string? NewSudoPassword { get; set; }
}

/// <summary>页面状态快照（<see cref="RemoteUi"/> 据此生成界面，纯函数便于测试与截图）。</summary>
public sealed record RemoteView
{
    public IReadOnlyList<ServerProfile> Servers { get; init; } = [];
    public string? SelectedId { get; init; }
    public bool Connecting { get; init; }
    public bool Connected { get; init; }
    public string? Error { get; init; }
    /// <summary>主机指纹改变导致连接被拒绝（状态行提供“信任新指纹”）。</summary>
    public bool HostKeyChanged { get; init; }
    public RemoteProbe? Probe { get; init; }
    public string? Toml { get; init; }
    public bool ConfigExists { get; init; }
    public string Logs { get; init; } = string.Empty;
    public RemoteNodeStatus? Node { get; init; }
    public string? Busy { get; init; }
    public double? Progress { get; init; }
    public string? LatestTag { get; init; }
    public string? Overlay { get; init; }
    public ServerForm? Form { get; init; }

    public ServerProfile? Selected => Servers.FirstOrDefault(s => s.Id == SelectedId);
}

/// <summary>
/// 页面：顶部一行（服务状态标签 + 选择服务器 + 启停 / 添加 / 服务器设置 / 刷新 / 断开，操作都是图标按钮），
/// 下面是与主程序网络配置页相同的配置编辑器（<c>network_config</c>，占满剩余高度）。
/// 连接中、出错、服务器还没装 EasyTier 等情况在顶部一行下面多一行状态（转圈、重试、安装）。
/// 服务器设置（连接信息、更新核心、删除）、删除确认与保存配置后的“是否重启”都是浮层。服务启动时总是开启开机自启。
/// </summary>
public static class RemoteUi
{
    public const string KeySummary = "summary";
    public const string KeyServer = "server";
    public const string KeyState = "state";
    public const string KeyConfig = "config";
    public const string KeyConfigText = "config_text";
    /// <summary>一行模式左侧的服务状态标签（<c>chips</c>，悬停显示服务器详情）。</summary>
    public const string KeyStateChip = "state_chip";

    /// <summary>一行模式的启动 / 停止（图标按钮，图标与提示随状态更新）。</summary>
    public const string KeySvcToggle = "svc_toggle";

    public const string OverlayForm = "server_form";
    public const string OverlayDelete = "confirm_delete";
    /// <summary>保存配置后询问是否重启（或启动）服务。</summary>
    public const string OverlayRestart = "confirm_restart";

    // 状态行的操作
    public const string ActInstall = "install";
    public const string ActStart = "start";
    public const string ActStop = "stop";
    public const string ActRestart = "restart";
    public const string ActEnable = "enable";
    public const string ActDisable = "disable";
    public const string ActRetry = "retry";
    public const string ActTrust = "trust";

    private static JsonElement J<T>(T value) => JsonSerializer.SerializeToElement(value);

    private static UiSelectOption Opt(string label, string value) => new() { Label = label, Value = J(value) };

    /// <summary>宿主是否有完整的网络配置编辑器；没有时降级为 TOML 文本框。</summary>
    public static bool HasEditor(Func<string, bool> hasFeature) => hasFeature(UiFeatures.NetworkConfig);

    /// <summary>界面显示的核心版本：去掉构建哈希（2.6.4-8428a89d → 2.6.4），预发布标记保留。</summary>
    public static string ShortVersion(string? version) =>
        System.Text.RegularExpressions.Regex.Replace(version ?? string.Empty, "-[0-9a-f]{7,40}$", string.Empty);

    public static UiPageSchema BuildSchema(RemoteView v, Func<string, bool> hasFeature, bool canPickFiles)
    {
        bool oneRow = IsOneRow(v);
        var sections = new List<UiSection> { Toolbar(v, oneRow) };
        if (!oneRow && v.Selected is not null && (v.Connected || v.Connecting || v.Error is not null))
        {
            sections.Add(new UiSection { Id = "state", Items = [new UiItem { Key = KeyState, Type = "activity" }] });
        }
        if (v.Connected && v.Toml is not null)
        {
            sections.Add(HasEditor(hasFeature)
                ? new UiSection { Id = "config", Fill = true, Items = [new UiItem { Key = KeyConfig, Type = "network_config", Label = v.Selected?.DisplayName ?? "网络配置" }] }
                : new UiSection
                {
                    // 旧主程序没有网络配置编辑器：直接编辑 TOML
                    Id = "config", Title = "网络配置（TOML）",
                    Items =
                    [
                        new UiItem { Key = KeyConfigText, Type = "textarea", Stacked = true, Value = J(v.Toml) },
                        new UiItem { Key = "legacy_save", Type = "button", Label = "保存配置" },
                        new UiItem { Key = "legacy_save_restart", Type = "button", Label = RestartLabel(v), Style = "accent" }
                    ]
                });
        }
        if (v.Overlay == OverlayForm && v.Form is not null) sections.Add(FormSection(v, v.Form, canPickFiles));
        if (v.Overlay == OverlayRestart && v.Probe is { } rp)
        {
            bool running = rp.IsRunning;
            sections.Add(new UiSection
            {
                Id = OverlayRestart, Title = running ? "重启服务" : "启动服务", Icon = running ? UiIconNames.Restart : UiIconNames.Play, Overlay = "",
                Items =
                [
                    new UiItem
                    {
                        Key = "rs_text", Type = "text",
                        Value = J(running ? "配置已保存，重启服务后生效。现在重启吗？" : "配置已保存。现在启动服务吗？")
                    },
                    new UiItem { Key = "rs_later", Type = "button", Label = "稍后" },
                    new UiItem { Key = "rs_ok", Type = "button", Label = running ? "重启" : "启动", Primary = true }
                ]
            });
        }
        if (v.Overlay == OverlayDelete && v.Selected is { } del)
        {
            sections.Add(new UiSection
            {
                Id = OverlayDelete, Title = "删除服务器", Icon = UiIconNames.Trash, Overlay = "btn_settings",
                Items =
                [
                    new UiItem { Key = "del_text", Type = "text", Value = J($"删除 {del.DisplayName}？只删除本机保存的连接信息，服务器上的 EasyTier 不受影响。") },
                    new UiItem { Key = "del_cancel", Type = "button", Label = "取消" },
                    new UiItem { Key = "del_ok", Type = "button", Label = "删除", Primary = true, Danger = true, Style = "danger" }
                ]
            });
        }
        return new UiPageSchema { Sections = sections };
    }

    /// <summary>已连接且服务器上装好了 EasyTier（systemd）：服务状态与操作都并入顶部一行。</summary>
    public static bool IsOneRow(RemoteView v) =>
        v.Connected && v.Selected is not null && v.Probe is { IsSystemd: true, CoreVersion: not null };

    private static UiSection Toolbar(RemoteView v, bool oneRow)
    {
        var items = new List<UiItem>
        {
            oneRow ? new UiItem { Key = KeyStateChip, Type = "chips" } : new UiItem { Key = KeySummary, Type = "status" }
        };
        if (v.Servers.Count > 0)
        {
            // 下拉只显示名称（地址在悬停提示与状态标签的提示里），一行放得下
            items.Add(new UiItem
            {
                Key = KeyServer, Type = "select", Placeholder = "选择服务器", Value = v.SelectedId is null ? null : J(v.SelectedId),
                Options = v.Servers.Select(s => Opt(s.DisplayName, s.Id)).ToList()
            });
        }
        if (oneRow)
        {
            items.Add(new UiItem { Key = KeySvcToggle, Type = "icon_button", Label = "停止", Icon = UiIconNames.Stop });
        }
        items.Add(new UiItem { Key = "btn_add", Type = "icon_button", Label = "添加服务器", Icon = UiIconNames.Plus });
        if (v.Selected is not null)
        {
            // 编辑连接、更新核心、删除都在服务器设置里
            items.Add(new UiItem { Key = "btn_settings", Type = "icon_button", Label = "服务器设置", Icon = UiIconNames.Settings });
            if (v.Connected) items.Add(new UiItem { Key = "btn_refresh", Type = "icon_button", Label = "刷新状态与日志", Icon = UiIconNames.Refresh });
            items.Add(v.Connected || v.Connecting
                ? new UiItem { Key = "btn_connect", Type = "icon_button", Label = "断开", Icon = UiIconNames.Unlink }
                : new UiItem { Key = "btn_connect", Type = "icon_button", Label = "连接", Icon = UiIconNames.Link, Style = "accent" });
        }
        return new UiSection { Id = "toolbar", Compact = true, Items = items };
    }

    /// <summary>一行模式的状态标签与各操作按钮的值（图标、提示、着色、禁用）。</summary>
    private static void AddOneRowValues(RemoteView v, Dictionary<string, object?> values)
    {
        var p = v.Probe!;
        bool busy = v.Busy is not null;
        string text, icon, severity;
        if (busy)
        {
            text = v.Progress is { } pr and >= 0 ? $"{v.Busy} {pr:0}%" : v.Busy!;
            icon = UiIconNames.Refresh;
            severity = "info";
        }
        else if (p.IsRunning)
        {
            text = $"运行中 · {ShortVersion(p.CoreVersion)}" + (v.Node is { } n ? $" · {n.PeerCount} 个节点" : string.Empty);
            icon = UiIconNames.CheckCircle;
            severity = "success";
        }
        else
        {
            bool failed = p.Active == "failed";
            text = $"{(failed ? "启动失败" : "已停止")} · {ShortVersion(p.CoreVersion)}";
            icon = UiIconNames.Warning;
            severity = failed ? "error" : "warning";
        }
        var tip = new List<string> { v.Selected!.Address };
        if (p.Os.Length > 0) tip.Add(p.Os);
        if (p.Machine.Length > 0) tip.Add(p.Machine);
        var lines = new List<string> { string.Join(" · ", tip), $"服务 easytier@{v.Selected.ConfigName} · 开机自启" };
        if (v.Node is { Ipv4.Length: > 0 } node) lines.Add($"虚拟 IP {node.Ipv4.Split('/')[0]}");
        if (!v.ConfigExists) lines.Add("服务器上还没有该配置，保存后创建");
        values[KeyStateChip] = new[] { new { text, tip = string.Join("\n", lines), icon, severity } };

        values[KeySvcToggle] = p.IsRunning
            ? new { icon = UiIconNames.Stop, label = "停止", severity = (string?)null, disabled = busy }
            : new { icon = UiIconNames.Play, label = "启动", severity = (string?)"success", disabled = busy };
    }

    /// <summary>一行模式里图标按钮对应的服务操作（<see cref="ActStart"/> 等）；不是这些按钮时返回 null。</summary>
    public static string? OneRowAction(string key, RemoteView v) => key switch
    {
        KeySvcToggle => v.Probe?.IsRunning == true ? ActStop : ActStart,
        _ => null
    };

    /// <summary>核心有新版本时的版本号（如 v2.7.1）；已是最新或不知道时为 null。</summary>
    private static string? UpdateTag(RemoteView v) =>
        v.Probe?.CoreVersion is { } cur && v.LatestTag is { } tag && !CoreRelease.IsSameVersion(cur, tag) ? tag : null;

    private static UiSection FormSection(RemoteView v, ServerForm f, bool canPickFiles)
    {
        var d = f.Draft;
        bool key = d.Auth == ServerProfile.AuthKey;
        string Saved(string? stored, string empty) => string.IsNullOrEmpty(stored) ? empty : "已保存，留空不修改";
        var items = new List<UiItem>
        {
            new() { Key = "f_name", Type = "input", Label = "名称", Placeholder = "可选，如 香港 VPS", Value = J(d.Name) },
            new() { Key = "f_host", Type = "input", Label = "主机", Placeholder = "IP 或域名", Value = J(d.Host) },
            new() { Key = "f_port", Type = "input", Label = "端口", Value = J(d.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)) },
            new() { Key = "f_user", Type = "input", Label = "用户名", Value = J(d.User) },
            new()
            {
                Key = "f_auth", Type = "segmented", Label = "认证方式", Value = J(d.Auth),
                Options = [Opt("密码", ServerProfile.AuthPassword), Opt("私钥", ServerProfile.AuthKey)]
            }
        };
        if (key)
        {
            items.Add(new UiItem { Key = "f_key", Type = "input", Label = "私钥文件", Placeholder = "如 ~/.ssh/id_ed25519", Value = J(d.KeyPath ?? string.Empty) });
            if (canPickFiles) items.Add(new UiItem { Key = "f_pick", Type = "button", Label = "私钥文件", Value = J("选择…"), Icon = UiIconNames.Folder });
            items.Add(new UiItem { Key = "f_passphrase", Type = "password", Label = "私钥口令", Placeholder = Saved(d.KeyPassphrase, "没有口令可不填") });
            items.Add(new UiItem
            {
                Key = "f_sudo", Type = "password", Label = "sudo 密码", Subtitle = "非 root 且 sudo 需要密码时填写",
                Placeholder = Saved(d.SudoPassword, "可不填")
            });
        }
        else
        {
            items.Add(new UiItem { Key = "f_password", Type = "password", Label = "密码", Subtitle = "非 root 用户也用它执行 sudo", Placeholder = Saved(d.Password, "登录密码") });
        }
        items.Add(new UiItem
        {
            Key = "f_config", Type = "input", Label = "配置名", Value = J(d.ConfigName),
            Subtitle = "/opt/easytier/config/<配置名>.conf，服务 easytier@<配置名>"
        });
        if (!string.IsNullOrEmpty(d.HostKey))
        {
            items.Add(new UiItem { Key = "f_hostkey", Type = "status", Label = "主机指纹", Value = J("SHA256:" + d.HostKey) });
        }
        // 服务器设置（编辑已有服务器）：核心更新 / 重装与删除也在这里
        if (!f.IsNew && v.Connected && v.Probe is { IsSystemd: true, CoreVersion: { } ver })
        {
            items.Add(new UiItem
            {
                Key = "f_core", Type = "button", Label = "EasyTier 核心", Subtitle = $"当前 {ShortVersion(ver)}",
                Value = J(UpdateTag(v) is { } tag ? $"更新到 {tag}" : "重新安装"), Icon = UiIconNames.Download
            });
        }
        if (!f.IsNew)
        {
            items.Add(new UiItem
            {
                Key = "f_delete", Type = "button", Label = "删除服务器", Subtitle = "只删除本机保存的连接信息",
                Value = J("删除"), Icon = UiIconNames.Trash, Style = "danger"
            });
        }
        items.Add(new UiItem { Key = "f_test", Type = "button", Label = "测试连接" });
        items.Add(new UiItem { Key = "f_cancel", Type = "button", Label = "取消" });
        items.Add(new UiItem { Key = "f_save", Type = "button", Label = "保存", Primary = true });
        return new UiSection
        {
            Id = OverlayForm, Title = f.IsNew ? "添加服务器" : $"{d.DisplayName} 设置", Icon = f.IsNew ? UiIconNames.Plus : UiIconNames.Settings,
            Overlay = f.IsNew ? "btn_add" : "btn_settings", Items = items
        };
    }

    private static string RestartLabel(RemoteView v) => v.Probe?.IsRunning == true ? "保存并重启" : "保存并启动";

    /// <summary>界面上会变化的值（每次 <c>ui.updateValues</c> 推送）。</summary>
    public static Dictionary<string, object?> BuildValues(RemoteView v, Func<string, bool> hasFeature)
    {
        var values = new Dictionary<string, object?> { [KeySummary] = Summary(v) };
        if (v.Selected is not null) values[KeyState] = State(v);
        if (IsOneRow(v)) AddOneRowValues(v, values);
        if (v.Connected && v.Toml is not null && HasEditor(hasFeature))
        {
            values[KeyConfig] = new Dictionary<string, object?>
            {
                ["toml"] = v.Toml,
                ["logs"] = v.Logs,
                ["hostname"] = v.Probe?.Hostname,
                ["dev_name"] = "核心默认",
                ["busy"] = v.Busy is not null,
                ["restart_label"] = RestartLabel(v),
                // 不显示“保存并重启”：保存后弹出浮层询问是否重启
                ["restart_button"] = false,
                // 服务器不用普通设置那组表单（网络名、Peer 等需要时在“文件编辑”里改）：只显示高级设置与运行日志
                ["tabs"] = new[] { "advanced", "logs" }
            };
        }
        return values;
    }

    public static string Summary(RemoteView v)
    {
        if (v.Servers.Count == 0) return "还没有服务器，点 + 添加后通过 SSH 管理其上的 EasyTier";
        if (v.Selected is not { } s) return "选择一台服务器";
        if (v.Connected && v.Probe is { } p)
        {
            var parts = new List<string> { s.Address };
            if (p.Os.Length > 0) parts.Add(p.Os);
            if (p.Machine.Length > 0) parts.Add(p.Machine);
            return string.Join(" · ", parts);
        }
        return s.Address;
    }

    /// <summary>状态行（<c>activity</c>）。</summary>
    public static object State(RemoteView v)
    {
        var actions = new List<object>();
        void Act(string id, string label, string? style = null) => actions.Add(new { id, label, style, disabled = v.Busy is not null });

        if (v.Busy is not null)
        {
            return new { text = v.Busy, busy = true, progress = v.Progress, actions };
        }
        if (v.Connecting)
        {
            return new { text = $"正在连接 {v.Selected?.Address}…", busy = true, actions };
        }
        if (!v.Connected)
        {
            if (v.Error is null) return new { text = "未连接", sub = "点“连接”后读取服务器上的 EasyTier", actions };
            if (v.HostKeyChanged) Act(ActTrust, "信任新指纹", "danger");
            Act(ActRetry, "重试");
            return new { text = v.Error, severity = "error", actions };
        }

        var p = v.Probe!;
        var sub = new List<string>();
        if (!p.IsSystemd)
        {
            return new { text = "服务器不是 systemd 系统，暂不支持", sub = "目前只支持使用 systemd 的 Linux 发行版", severity = "warning", actions };
        }
        if (p.CoreVersion is null)
        {
            Act(ActInstall, "安装 EasyTier", "accent");
            sub.Add("核心将安装到 /opt/easytier，并注册 systemd 服务 easytier@" + v.Selected?.ConfigName);
            return new { text = "服务器上还没有 EasyTier", sub = string.Join(" · ", sub), severity = "warning", actions };
        }

        string text;
        string severity;
        if (p.IsRunning)
        {
            text = $"运行中 · EasyTier {ShortVersion(p.CoreVersion)}";
            if (v.Node is { } n)
            {
                if (n.Ipv4.Length > 0) text += $" · 虚拟 IP {n.Ipv4.Split('/')[0]}";
                text += $" · {n.PeerCount} 个节点";
            }
            severity = "success";
            Act(ActStop, "停止");
        }
        else
        {
            text = p.Active == "failed" ? $"启动失败 · EasyTier {ShortVersion(p.CoreVersion)}" : $"已停止 · EasyTier {ShortVersion(p.CoreVersion)}";
            severity = p.Active == "failed" ? "error" : "info";
            Act(ActStart, "启动", "accent");
        }
        sub.Add($"服务 easytier@{v.Selected?.ConfigName}");
        if (!v.ConfigExists) sub.Add("服务器上还没有该配置，保存后创建");
        return new { text, sub = string.Join(" · ", sub), severity, actions };
    }
}
