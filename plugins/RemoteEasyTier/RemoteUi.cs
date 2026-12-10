using System.Text.Json;
using EasyTierExt.Contracts.Models;
using RemoteEasyTier.Model;
using RemoteEasyTier.Remote;
using static EasyTierExt.Contracts.Localization.Lang;

namespace RemoteEasyTier;

/// <summary>服务器表单（浮层）的草稿：密码类字段只保存本次新输入的明文，留空表示不修改。</summary>
public sealed class ServerForm
{
    public bool IsNew { get; init; }
    public required ServerProfile Draft { get; init; }
    public string? NewPassword { get; set; }
    public string? NewPassphrase { get; set; }
    public string? NewSudoPassword { get; set; }
    /// <summary>私钥文件设了口令（选择文件、打开设置或连接时发现需要口令时设置）：此时才显示“私钥口令”。</summary>
    public bool KeyEncrypted { get; set; }
    /// <summary>非 root 且 sudo 需要密码（连接或测试连接时得知）：此时才显示“sudo 密码”。</summary>
    public bool SudoNeedsPassword { get; set; }

    /// <summary>显示“私钥口令”：私钥有口令，或已保存过口令。</summary>
    public bool ShowPassphrase => KeyEncrypted || !string.IsNullOrEmpty(Draft.KeyPassphrase) || !string.IsNullOrEmpty(NewPassphrase);

    /// <summary>显示“sudo 密码”：sudo 需要密码，或已保存过 sudo 密码。</summary>
    public bool ShowSudoPassword => SudoNeedsPassword || !string.IsNullOrEmpty(Draft.SudoPassword) || !string.IsNullOrEmpty(NewSudoPassword);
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
/// 页面：顶部一行（服务状态标签 + 选择服务器 + 启停 / 添加 / 服务器设置 / 刷新 / 连接，操作都是图标按钮），
/// 下面是与主程序网络配置页相同的配置编辑器（<c>network_config</c>，占满剩余高度）。
/// 连接中、出错、服务器还没装 EasyTier 等情况在顶部一行下面多一行状态（转圈、重试、安装）。
/// 服务器设置（连接信息、断开连接、更新核心、删除）、删除确认与保存配置后的“是否重启”都是浮层。服务启动时总是开启开机自启。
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
        bool titleBar = hasFeature(UiFeatures.TitleBar);
        var sections = new List<UiSection> { Toolbar(v, oneRow, titleBar) };
        if (titleBar && v.Servers.Count == 0)
        {
            sections.Add(new UiSection
            {
                Id = "empty_servers",
                Items = [new UiItem { Key = "empty_servers_hint", Type = "text", Value = J(Summary(v)) }]
            });
        }
        if (!oneRow && v.Selected is not null && (v.Connected || v.Connecting || v.Error is not null))
        {
            sections.Add(new UiSection { Id = "state", Items = [new UiItem { Key = KeyState, Type = "activity" }] });
        }
        if (v.Connected && v.Toml is not null)
        {
            sections.Add(HasEditor(hasFeature)
                ? new UiSection { Id = "config", Fill = true, Items = [new UiItem { Key = KeyConfig, Type = "network_config", Label = v.Selected?.DisplayName ?? Tr("网络配置", "Network Config") }] }
                : new UiSection
                {
                    // 旧主程序没有网络配置编辑器：直接编辑 TOML
                    Id = "config", Title = Tr("网络配置（TOML）", "Network Config (TOML)"),
                    Items =
                    [
                        new UiItem { Key = KeyConfigText, Type = "textarea", Stacked = true, Value = J(v.Toml) },
                        new UiItem { Key = "legacy_save", Type = "button", Label = Tr("保存配置", "Save config") },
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
                Id = OverlayRestart, Title = running ? Tr("重启服务", "Restart service") : Tr("启动服务", "Start service"), Icon = running ? UiIconNames.Restart : UiIconNames.Play, Overlay = "",
                Items =
                [
                    new UiItem
                    {
                        Key = "rs_text", Type = "text",
                        Value = J(running
                            ? Tr("配置已保存，重启服务后生效。现在重启吗？", "Config saved. It takes effect after the service restarts. Restart now?")
                            : Tr("配置已保存。现在启动服务吗？", "Config saved. Start the service now?"))
                    },
                    new UiItem { Key = "rs_later", Type = "button", Label = Tr("稍后", "Later") },
                    new UiItem { Key = "rs_ok", Type = "button", Label = running ? Tr("重启", "Restart") : Tr("启动", "Start"), Primary = true }
                ]
            });
        }
        if (v.Overlay == OverlayDelete && v.Selected is { } del)
        {
            sections.Add(new UiSection
            {
                Id = OverlayDelete, Title = Tr("删除服务器", "Delete server"), Icon = UiIconNames.Trash, Overlay = "btn_settings",
                Items =
                [
                    new UiItem { Key = "del_text", Type = "text", Value = J(Tr($"删除 {del.DisplayName}？只删除本机保存的连接信息，服务器上的 EasyTier 不受影响。", $"Delete {del.DisplayName}? Only the connection info saved on this device is removed. EasyTier on the server is not affected.")) },
                    new UiItem { Key = "del_cancel", Type = "button", Label = Tr("取消", "Cancel") },
                    new UiItem { Key = "del_ok", Type = "button", Label = Tr("删除", "Delete"), Primary = true, Danger = true, Style = "danger" }
                ]
            });
        }
        return new UiPageSchema { Sections = sections };
    }

    /// <summary>已连接且服务器上装好了 EasyTier（systemd）：服务状态与操作都并入顶部一行。</summary>
    public static bool IsOneRow(RemoteView v) =>
        v.Connected && v.Selected is not null && v.Probe is { IsSystemd: true, CoreVersion: not null };

    private static UiSection Toolbar(RemoteView v, bool oneRow, bool titleBar)
    {
        var items = new List<UiItem>();
        if (oneRow || (titleBar && v.Servers.Count > 0)) items.Add(new UiItem { Key = KeyStateChip, Type = "chips" });
        else if (!titleBar) items.Add(new UiItem { Key = KeySummary, Type = "status" });
        if (v.Servers.Count > 0)
        {
            // 下拉只显示名称（地址在悬停提示与状态标签的提示里），一行放得下
            items.Add(new UiItem
            {
                Key = KeyServer, Type = "select", Placeholder = Tr("选择服务器", "Select server"), Value = v.SelectedId is null ? null : J(v.SelectedId),
                Options = v.Servers.Select(s => Opt(s.DisplayName, s.Id)).ToList()
            });
        }
        items.Add(new UiItem { Key = "btn_add", Type = "icon_button", Label = Tr("添加服务器", "Add server"), Icon = UiIconNames.Plus });
        if (v.Selected is not null)
        {
            items.Add(new UiItem { Key = "btn_settings", Type = "icon_button", Label = Tr("服务器设置", "Server settings"), Icon = UiIconNames.Settings });
            if (!v.Connected && !v.Connecting)
                items.Add(new UiItem { Key = "btn_connect", Type = "icon_button", Label = Tr("连接", "Connect"), Icon = UiIconNames.Link, Style = "accent" });
        }
        return new UiSection { Id = "toolbar", Layout = titleBar ? "title" : null, Compact = true, Items = items };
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
            text = Tr($"运行中 · {ShortVersion(p.CoreVersion)}", $"Running · {ShortVersion(p.CoreVersion)}")
                + (v.Node is { } n ? Tr($" · {n.PeerCount} 个节点", n.PeerCount == 1 ? " · 1 peer" : $" · {n.PeerCount} peers") : string.Empty);
            icon = UiIconNames.CheckCircle;
            severity = "success";
        }
        else
        {
            bool failed = p.Active == "failed";
            text = $"{(failed ? Tr("启动失败", "Failed to start") : Tr("已停止", "Stopped"))} · {ShortVersion(p.CoreVersion)}";
            icon = UiIconNames.Warning;
            severity = failed ? "error" : "warning";
        }
        var tip = new List<string> { v.Selected!.Address };
        if (p.Os.Length > 0) tip.Add(p.Os);
        if (p.Machine.Length > 0) tip.Add(p.Machine);
        var lines = new List<string> { string.Join(" · ", tip), Tr($"服务 easytier@{v.Selected.ConfigName} · 开机自启", $"Service easytier@{v.Selected.ConfigName} · Starts at boot") };
        if (!v.ConfigExists) lines.Add(Tr("服务器上还没有该配置，保存后创建", "This config isn't on the server yet. It will be created when you save"));
        values[KeyStateChip] = new[] { new { text, tip = string.Join("\n", lines), icon, severity } };
    }

    /// <summary>核心有新版本时的版本号（如 v2.7.1）；已是最新或不知道时为 null。</summary>
    private static string? UpdateTag(RemoteView v) =>
        v.Probe?.CoreVersion is { } cur && v.LatestTag is { } tag && !CoreRelease.IsSameVersion(cur, tag) ? tag : null;

    private static UiSection FormSection(RemoteView v, ServerForm f, bool canPickFiles)
    {
        var d = f.Draft;
        bool key = d.Auth == ServerProfile.AuthKey;
        string Saved(string? stored, string empty) => string.IsNullOrEmpty(stored) ? empty : Tr("已保存，留空不修改", "Saved. Leave blank to keep it");
        var items = new List<UiItem>
        {
            new() { Key = "f_name", Type = "input", Label = Tr("名称", "Name"), Placeholder = Tr("可选，如 香港 VPS", "Optional, e.g. Hong Kong VPS"), Value = J(d.Name) },
            // 主机与端口合成一栏：不写端口时连接 22
            new()
            {
                Key = "f_host", Type = "input", Label = Tr("主机", "Host"), Placeholder = Tr("IP 或域名，默认端口 22（其他端口写 主机:端口）", "IP or domain, port 22 by default (for another port, use host:port)"),
                Value = J(ServerProfile.FormatHostPort(d.Host, d.Port))
            },
            new() { Key = "f_user", Type = "input", Label = Tr("用户名", "Username"), Value = J(d.User) },
            new()
            {
                Key = "f_auth", Type = "segmented", Label = Tr("认证方式", "Authentication"), Value = J(d.Auth),
                Options = [Opt(Tr("密码", "Password"), ServerProfile.AuthPassword), Opt(Tr("私钥", "Private key"), ServerProfile.AuthKey)]
            }
        };
        if (key)
        {
            // 私钥只能选择文件（按钮显示已选的文件名）；旧主程序不能选文件时才用输入框
            if (canPickFiles)
            {
                items.Add(new UiItem
                {
                    Key = "f_pick", Type = "button", Label = Tr("私钥文件", "Private key file"), Subtitle = string.IsNullOrEmpty(d.KeyPath) ? null : d.KeyPath,
                    Value = J(string.IsNullOrEmpty(d.KeyPath) ? Tr("选择…", "Choose…") : Path.GetFileName(d.KeyPath)), Icon = UiIconNames.Folder
                });
            }
            else
            {
                items.Add(new UiItem { Key = "f_key", Type = "input", Label = Tr("私钥文件", "Private key file"), Placeholder = Tr("如 ~/.ssh/id_ed25519", "e.g. ~/.ssh/id_ed25519"), Value = J(d.KeyPath ?? string.Empty) });
            }
            // 私钥口令与 sudo 密码只在需要时显示（私钥有口令 / sudo 需要密码，或已保存过）
            if (f.ShowPassphrase)
            {
                items.Add(new UiItem { Key = "f_passphrase", Type = "password", Label = Tr("私钥口令", "Key passphrase"), Placeholder = Saved(d.KeyPassphrase, Tr("私钥设了口令", "The private key has a passphrase")) });
            }
            if (f.ShowSudoPassword)
            {
                items.Add(new UiItem
                {
                    Key = "f_sudo", Type = "password", Label = Tr("sudo 密码", "sudo password"), Subtitle = Tr("该用户执行 sudo 需要密码", "This user needs a password for sudo"),
                    Placeholder = Saved(d.SudoPassword, Tr("sudo 密码", "sudo password"))
                });
            }
        }
        else
        {
            items.Add(new UiItem { Key = "f_password", Type = "password", Label = Tr("密码", "Password"), Subtitle = Tr("非 root 用户也用它执行 sudo", "Also used for sudo if the user isn't root"), Placeholder = Saved(d.Password, Tr("登录密码", "Login password")) });
        }
        if (!f.IsNew && v.Selected is not null && (v.Connected || v.Connecting))
        {
            items.Insert(0, new UiItem
            {
                Key = "btn_disconnect", Type = "button", Label = Tr("服务器连接", "Server connection"),
                Value = J(Tr("断开连接", "Disconnect")), Icon = UiIconNames.Unlink
            });
        }
        // 服务器设置（编辑已有服务器）：核心更新 / 重装与删除也在这里
        if (!f.IsNew && v.Connected && v.Probe is { IsSystemd: true, CoreVersion: { } ver })
        {
            items.Add(new UiItem
            {
                Key = "f_core", Type = "button", Label = Tr("EasyTier 核心", "EasyTier core"), Subtitle = Tr($"当前 {ShortVersion(ver)}", $"Current: {ShortVersion(ver)}"),
                Value = J(UpdateTag(v) is { } tag ? Tr($"更新到 {tag}", $"Update to {tag}") : Tr("重新安装", "Reinstall")), Icon = UiIconNames.Download
            });
        }
        if (!f.IsNew)
        {
            items.Add(new UiItem
            {
                Key = "f_delete", Type = "button", Label = Tr("删除服务器", "Delete server"), Subtitle = Tr("只删除本机保存的连接信息", "Only removes the connection info saved on this device"),
                Value = J(Tr("删除", "Delete")), Icon = UiIconNames.Trash, Style = "danger"
            });
        }
        // 底部按钮（新主程序固定在浮层底部，内容在上方滚动）：图标 + 文字
        items.Add(new UiItem { Key = "f_test", Type = "button", Label = Tr("测试连接", "Test connection"), Icon = UiIconNames.Link });
        items.Add(new UiItem { Key = "f_cancel", Type = "button", Label = Tr("取消", "Cancel"), Icon = UiIconNames.Close });
        items.Add(new UiItem { Key = "f_save", Type = "button", Label = Tr("保存", "Save"), Primary = true, Icon = UiIconNames.Check });
        return new UiSection
        {
            Id = OverlayForm, Title = f.IsNew ? Tr("添加服务器", "Add server") : Tr($"{d.DisplayName} 设置", $"{d.DisplayName} settings"), Icon = f.IsNew ? UiIconNames.Plus : UiIconNames.Settings,
            Overlay = f.IsNew ? "btn_add" : "btn_settings", Items = items
        };
    }

    private static string RestartLabel(RemoteView v) => v.Probe?.IsRunning == true ? Tr("保存并重启", "Save and restart") : Tr("保存并启动", "Save and start");

    /// <summary>界面上会变化的值（每次 <c>ui.updateValues</c> 推送）。</summary>
    public static Dictionary<string, object?> BuildValues(RemoteView v, Func<string, bool> hasFeature)
    {
        var values = new Dictionary<string, object?> { [KeySummary] = Summary(v) };
        if (v.Selected is not null) values[KeyState] = State(v);
        if (IsOneRow(v)) AddOneRowValues(v, values);
        else if (hasFeature(UiFeatures.TitleBar) && v.Servers.Count > 0)
        {
            string text = v.Connecting ? Tr("连接中", "Connecting")
                : v.Connected ? Tr("已连接", "Connected")
                : v.Error is not null ? Tr("连接失败", "Connection failed")
                : Tr("未连接", "Disconnected");
            values[KeyStateChip] = new[] { new { text, tip = v.Error ?? Summary(v) } };
        }
        if (v.Connected && v.Toml is not null && HasEditor(hasFeature))
        {
            values[KeyConfig] = new Dictionary<string, object?>
            {
                ["toml"] = v.Toml,
                ["logs"] = v.Logs,
                ["hostname"] = v.Probe?.Hostname,
                ["dev_name"] = Tr("核心默认", "Core default"),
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
        if (v.Servers.Count == 0) return Tr("还没有服务器，点 + 添加后通过 SSH 管理其上的 EasyTier", "No servers yet. Click + to add one and manage its EasyTier over SSH");
        if (v.Selected is not { } s) return Tr("选择一台服务器", "Select a server");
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
            return new { text = Tr($"正在连接 {v.Selected?.Address}…", $"Connecting to {v.Selected?.Address}…"), busy = true, actions };
        }
        if (!v.Connected)
        {
            if (v.Error is null) return new { text = Tr("未连接", "Not connected"), sub = Tr("点“连接”后读取服务器上的 EasyTier", "Click \"Connect\" to read EasyTier on the server"), actions };
            if (v.HostKeyChanged) Act(ActTrust, Tr("信任新指纹", "Trust new fingerprint"), "danger");
            Act(ActRetry, Tr("重试", "Retry"));
            return new { text = v.Error, severity = "error", actions };
        }

        var p = v.Probe!;
        var sub = new List<string>();
        if (!p.IsSystemd)
        {
            return new { text = Tr("服务器不是 systemd 系统，暂不支持", "The server doesn't use systemd, which isn't supported yet"), sub = Tr("目前只支持使用 systemd 的 Linux 发行版", "Only Linux distributions with systemd are supported for now"), severity = "warning", actions };
        }
        if (p.CoreVersion is null)
        {
            Act(ActInstall, Tr("安装 EasyTier", "Install EasyTier"), "accent");
            sub.Add(Tr("核心将安装到 /opt/easytier，并注册 systemd 服务 easytier@", "The core will be installed to /opt/easytier and registered as systemd service easytier@") + v.Selected?.ConfigName);
            return new { text = Tr("服务器上还没有 EasyTier", "EasyTier isn't installed on the server"), sub = string.Join(" · ", sub), severity = "warning", actions };
        }

        string text;
        string severity;
        if (p.IsRunning)
        {
            text = Tr($"运行中 · EasyTier {ShortVersion(p.CoreVersion)}", $"Running · EasyTier {ShortVersion(p.CoreVersion)}");
            if (v.Node is { } n)
            {
                text += Tr($" · {n.PeerCount} 个节点", n.PeerCount == 1 ? " · 1 peer" : $" · {n.PeerCount} peers");
            }
            severity = "success";
        }
        else
        {
            text = p.Active == "failed"
                ? Tr($"启动失败 · EasyTier {ShortVersion(p.CoreVersion)}", $"Failed to start · EasyTier {ShortVersion(p.CoreVersion)}")
                : Tr($"已停止 · EasyTier {ShortVersion(p.CoreVersion)}", $"Stopped · EasyTier {ShortVersion(p.CoreVersion)}");
            severity = p.Active == "failed" ? "error" : "info";
        }
        sub.Add(Tr($"服务 easytier@{v.Selected?.ConfigName}", $"Service easytier@{v.Selected?.ConfigName}"));
        if (!v.ConfigExists) sub.Add(Tr("服务器上还没有该配置，保存后创建", "This config isn't on the server yet. It will be created when you save"));
        return new { text, sub = string.Join(" · ", sub), severity, actions };
    }
}
