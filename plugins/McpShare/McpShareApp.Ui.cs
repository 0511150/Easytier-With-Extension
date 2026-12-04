using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using McpShare.Cli;
using McpShare.Mcp;
using McpShare.Model;
using McpShare.Net;

namespace McpShare;

/// <summary>
/// 页面：上方一行工具栏（状态、本机 / 组网切换、搜索、按钮），下方占满剩余高度的列表（MCP 与命令行工具在同一个列表里）；
/// 添加 / 编辑、工具列表、共享设备、调用记录都是浮层，对端共享请求为全局浮层。
/// </summary>
internal sealed partial class McpShareApp
{
    private const string TabLocal = "local";
    private const string TabNetwork = "network";

    private const string KeyRows = "rows";
    private const string KeySummary = "summary";
    private const string KeyDevices = "devices_table";

    /// <summary>本机、组网在切换框与列表里的颜色。</summary>
    private const string ToneLocal = UiTones.Success;
    private const string ToneNetwork = UiTones.Accent;

    private string _tab = TabLocal;
    private string _search = string.Empty;
    /// <summary>当前打开的浮层：edit / tools / devices / audit / settings；没有时为 null。</summary>
    private string? _overlay;
    private EditState? _edit;
    private (string Title, List<McpToolInfo> Tools)? _toolsView;
    private string _lastValues = string.Empty;

    private sealed class EditState
    {
        public bool IsNew { get; init; }
        /// <summary>http / stdio / cli。</summary>
        public string Kind { get; set; } = "http";
        public string Name { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string Headers { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public string Args { get; set; } = string.Empty;
        public string Env { get; set; } = string.Empty;
        public string Cwd { get; set; } = string.Empty;
        public string CliPath { get; set; } = string.Empty;
        /// <summary>编辑已有 MCP 时它所在的应用（保存后写回这些应用）。</summary>
        public List<string> Apps { get; set; } = [];
    }

    private static JsonElement J<T>(T value) => UiValues.Json(value);

    private static UiSelectOption Opt(string label, string value, string? tone = null) =>
        new() { Label = label, Value = UiValues.Json(value), Tone = tone };

    // ---------------- Schema ----------------

    private async Task RebuildSchemaAsync()
    {
        var schema = new UiPageSchema { Sections = BuildSections() };
        await _host.SetSchemaAsync(MenuId, schema);
        _lastValues = string.Empty;
        await RefreshValuesAsync(force: true);
    }

    private List<UiSection> BuildSections()
    {
        bool local = _tab == TabLocal;
        var sections = new List<UiSection>
        {
            // 一行工具栏：状态在左；本机 / 组网（两个字宽、按颜色区分）、搜索与按钮在右
            new()
            {
                Id = "toolbar",
                Compact = true,
                Items =
                [
                    new UiItem { Key = KeySummary, Type = "status" },
                    new UiItem
                    {
                        Key = "tab", Type = "select", Value = J(_tab), Placeholder = "本机 / 组网", Width = 76,
                        Options = [Opt("本机", TabLocal, ToneLocal), Opt("组网", TabNetwork, ToneNetwork)]
                    },
                    new UiItem { Key = "search", Type = "input", Placeholder = "搜索", Value = J(_search), Width = 160 },
                    new UiItem { Key = "btn_refresh", Type = "icon_button", Label = "刷新", Icon = UiIconNames.Refresh },
                    new UiItem { Key = "btn_settings", Type = "icon_button", Label = "设置（发布端口段）", Icon = UiIconNames.Settings },
                    .. local
                        ? new[] { new UiItem { Key = "btn_audit", Type = "icon_button", Label = "命令行调用记录", Icon = UiIconNames.Document } }
                        : [],
                    new UiItem { Key = "btn_devices", Type = "button", Label = "设备", Icon = UiIconNames.User },
                    .. local
                        ? new[] { new UiItem { Key = "btn_add", Type = "button", Label = "添加", Icon = UiIconNames.Plus, Style = UiItemStyles.Accent } }
                        : []
                ]
            },
            new()
            {
                Id = "list",
                Fill = true,
                Items = [new UiItem { Key = KeyRows, Type = "item_list", Style = UiItemStyles.Inline, Placeholder = Placeholder(), RowActions = RowActions() }]
            }
        };
        if (OverlaySection() is { } overlay) sections.Add(overlay);
        if (_consent.BuildSection("MCP 共享请求") is { } consent) sections.Add(consent);
        return sections;
    }

    private string Placeholder()
    {
        if (_tab == TabLocal) return "各 AI 应用里还没有 MCP，也没有检测到命令行工具，可点“添加”";
        bool anyShared;
        lock (_lock) anyShared = _settings.Paired.Count > 0 || _networks.Any(n => n.Running && n.Trusted);
        return anyShared ? "共享的设备还没有发布 MCP 或命令行工具" : "还没有与其他设备共享，点“设备”选择要共享的设备";
    }

    /// <summary>行操作：“应用”菜单与“更多”菜单（发布 / 停止发布也在“更多”里）。</summary>
    private static List<UiRowAction> RowActions() =>
    [
        new UiRowAction { Id = "apps", Label = "应用", WhenKey = "ra", WhenEquals = J("apps"), Menu = J(Array.Empty<object>()) },
        new UiRowAction { Id = "more", Label = "更多", Icon = UiIconNames.More, Menu = J(Array.Empty<object>()) }
    ];

    private UiSection? OverlaySection() => _overlay switch
    {
        "edit" when _edit is not null => EditSection(_edit),
        "tools" when _toolsView is not null => new UiSection
        {
            Id = "tools",
            Title = _toolsView.Value.Title,
            Overlay = string.Empty,
            Items =
            [
                new UiItem
                {
                    Key = "tools_list", Type = "item_list", Placeholder = "没有工具",
                    Value = J(_toolsView.Value.Tools.Select(t => new { id = t.Name, title = t.Name, subtitle = Shorten(t.Description ?? string.Empty, 160) }).ToList())
                }
            ]
        },
        "devices" => DevicesSection(),
        "settings" => SettingsSection(),
        "audit" => new UiSection
        {
            Id = "audit",
            Title = "命令行调用记录",
            Overlay = "btn_audit",
            HeaderItems = [new UiItem { Key = "audit_clear", Type = "button", Label = "清空" }],
            Items = [new UiItem { Key = "audit_list", Type = "item_list", Placeholder = "还没有调用" }]
        },
        _ => null
    };

    private UiSection EditSection(EditState e)
    {
        var items = new List<UiItem>();
        if (e.IsNew)
        {
            items.Add(new UiItem { Key = "ed_kind", Type = "segmented", Value = J(e.Kind), Options = [Opt("HTTP", "http"), Opt("stdio", "stdio"), Opt("命令行", "cli")] });
        }
        if (e.Kind == "cli")
        {
            items.Add(new UiItem { Key = "ed_clipath", Type = "input", Label = "可执行文件", Placeholder = "完整路径，或 PATH 中的命令名", Value = J(e.CliPath), Stacked = true });
            if (_host.HasHostFeature(HostFeatures.PickFiles)) items.Add(new UiItem { Key = "ed_clipick", Type = "button", Label = "选择文件" });
        }
        else
        {
            items.Add(new UiItem { Key = "ed_name", Type = "input", Label = "名称", Value = J(e.Name), Placeholder = "如 unity", Disabled = !e.IsNew });
            if (e.Kind == "http")
            {
                items.Add(new UiItem { Key = "ed_url", Type = "input", Label = "地址", Value = J(e.Url), Placeholder = "http://127.0.0.1:65001/mcp" });
                items.Add(new UiItem { Key = "ed_headers", Type = "textarea", Label = "请求头（每行 名称: 值）", Value = J(e.Headers) });
            }
            else
            {
                items.Add(new UiItem { Key = "ed_cmd", Type = "input", Label = "命令", Value = J(e.Command), Placeholder = "如 npx" });
                items.Add(new UiItem { Key = "ed_args", Type = "textarea", Label = "参数（每行一个）", Value = J(e.Args) });
                items.Add(new UiItem { Key = "ed_env", Type = "textarea", Label = "环境变量（每行 名称=值）", Value = J(e.Env) });
                items.Add(new UiItem { Key = "ed_cwd", Type = "input", Label = "工作目录", Value = J(e.Cwd), Placeholder = "可选" });
            }
        }
        items.Add(new UiItem { Key = "ed_cancel", Type = "button", Label = "取消" });
        items.Add(new UiItem { Key = "ed_save", Type = "button", Label = e.IsNew ? "添加" : "保存", Primary = true });
        return new UiSection { Id = "edit", Title = e.IsNew ? "添加" : $"编辑 {e.Name}", Icon = UiIconNames.Edit, Overlay = e.IsNew ? "btn_add" : string.Empty, Items = items };
    }

    private UiSection DevicesSection() => new()
    {
        Id = "devices",
        Title = "共享设备",
        Overlay = "btn_devices",
        Items =
        [
            new UiItem
            {
                Key = KeyDevices,
                Type = "table",
                Placeholder = "组网内还没有其他设备运行 MCP 共享（双方都需要安装并启用本插件）",
                Columns =
                [
                    new() { Key = "name", Label = "设备" },
                    new() { Key = "ipv4", Label = "虚拟 IP" },
                    new() { Key = "network", Label = "所属网络" },
                    new() { Key = "state", Label = "状态" }
                ],
                RowActions =
                [
                    new() { Id = "share", Label = "共享", WhenKey = "can_share", WhenEquals = J(true) },
                    new() { Id = "pause", Label = "暂停", WhenKey = "can_pause", WhenEquals = J(true) },
                    new() { Id = "resume", Label = "恢复", WhenKey = "can_resume", WhenEquals = J(true) },
                    new() { Id = "unpair", Label = "取消共享", WhenKey = "can_unpair", WhenEquals = J(true) }
                ]
            }
        ]
    };

    private UiSection SettingsSection()
    {
        int start, end;
        lock (_lock)
        {
            start = _settings.PortStart;
            end = _settings.PortEnd;
        }
        return new UiSection
        {
            Id = "settings",
            Title = "设置",
            Overlay = "btn_settings",
            Items =
            [
                new UiItem { Key = "st_port_start", Type = "number", Label = "发布端口段起始", Value = J(start), Min = 1024, Max = 65535, Step = 1 },
                new UiItem { Key = "st_port_end", Type = "number", Label = "发布端口段结束", Value = J(end), Min = 1024, Max = 65535, Step = 1 },
                new UiItem { Key = "st_info", Type = "key_value" }
            ]
        };
    }

    // ---------------- 值 ----------------

    private async Task RefreshValuesAsync(bool force)
    {
        var values = new Dictionary<string, object?>
        {
            [KeySummary] = SummaryText(),
            [KeyRows] = _tab == TabNetwork ? NetworkRows() : LocalRowValues()
        };
        if (_overlay == "devices") values[KeyDevices] = DeviceRows();
        if (_overlay == "settings") values["st_info"] = SelfInfo();
        if (_overlay == "audit") values["audit_list"] = AuditRows();
        var json = JsonSerializer.Serialize(values);
        if (!force && json == _lastValues) return;
        _lastValues = json;
        await _host.UpdateValuesAsync(MenuId, values);
    }

    private string SummaryText()
    {
        int local = LocalRows().Count;
        int remote;
        int shared;
        lock (_lock)
        {
            local += _clis.Count;
            remote = _remotes.Values.Where(d => d.Online && d.Catalog is { State: CatalogShareState.Shared })
                .Sum(d => d.Catalog!.Services.Count);
            shared = _settings.Paired.Count;
        }
        return $"本机 {local} · 组网 {remote} · 共享 {shared} 台";
    }

    private bool Matches(params string?[] fields)
    {
        if (_search.Length == 0) return true;
        return fields.Any(f => f is not null && f.Contains(_search, StringComparison.OrdinalIgnoreCase));
    }

    private string AppNames(IEnumerable<string> ids) =>
        string.Join("、", _adapters.Where(a => ids.Contains(a.Id)).Select(a => a.Name));

    /// <summary>本机在组网里的虚拟 IP（第一个运行中的网络）。</summary>
    private string SelfIp()
    {
        lock (_lock) return HostNetworks.RunningAddresses(_networks).FirstOrDefault()?.ToString() ?? "-";
    }

    /// <summary>发布状态文字（“已发布：IP，端口：P”）：(文字, 颜色, 圆点)。</summary>
    private (string Text, string Tone, string Dot) PublishStatus(LocalService? s)
    {
        if (s is not { Published: true }) return ("未发布", UiTones.Muted, "muted");
        var st = _gateway.StatusOf(s.Id);
        if (st is { Direct: true }) return ($"已直接可达：{SelfIp()}，端口：{s.Port}", ToneLocal, "success");
        if (st is { Running: true }) return ($"已发布：{SelfIp()}，端口：{s.Port}", ToneLocal, "success");
        return ("发布失败：" + (st?.Error ?? "未监听"), UiTones.Error, "error");
    }

    private List<object> LocalRowValues()
    {
        var list = new List<object>();
        foreach (var row in LocalRows())
        {
            var def = row.Definition;
            if (!Matches(row.Name, def.Summary(), AppNames(row.Apps))) continue;
            var (text, tone, dot) = PublishStatus(row.Service);
            if (!CanPublish(def)) text = "其他设备可直接访问";
            string key = "l:" + row.Name;
            var extra = new List<string>();
            if (_probing.ContainsKey(key)) extra.Add("检测中…");
            else if (_probes.TryGetValue(key, out var p))
            {
                if (p.Ok) extra.Add($"{p.Tools.Count} 工具 · {p.LatencyMs} ms");
                else
                {
                    // 连接失败时状态显示原因
                    text = Shorten(p.Error ?? "连接失败", 30);
                    dot = "error";
                    tone = UiTones.Error;
                }
            }
            if (row.Conflict) extra.Add("各应用定义不同");
            string apps = row.Apps.Count == 0 ? "未写入应用" : AppNames(row.Apps);
            list.Add(new Dictionary<string, object?>
            {
                ["id"] = key,
                ["title"] = row.Name,
                ["subtitle"] = string.Join(" · ", new[] { TransportLabel(def), Shorten(def.Summary(), 90), apps }.Concat(extra)),
                ["dot"] = dot,
                ["status"] = new { text, tone },
                ["ra"] = "apps",
                ["menus"] = new Dictionary<string, object>
                {
                    ["apps"] = AppsMenu(row.Apps),
                    ["more"] = LocalMoreMenu(row)
                }
            });
        }
        list.AddRange(CliRows());
        return list;
    }

    private static bool CanPublish(McpDefinition def) =>
        !def.IsRemote || (Uri.TryCreate(def.Url, UriKind.Absolute, out var u) && u.Scheme == "http");

    private static string TransportLabel(McpDefinition d) => d.Transport switch
    {
        McpTransport.Http => "http",
        McpTransport.Sse => "sse",
        _ => "stdio"
    };

    private object[] AppsMenu(IReadOnlySet<string> present)
    {
        var items = new List<object> { new { label = "写入到应用", disabled = true }, new { separator = true } };
        foreach (var a in _adapters)
        {
            AppState? st;
            lock (_lock) _apps.TryGetValue(a.Id, out st);
            string label = a.Name + (st?.Error is not null ? "（配置读取失败）" : st is { Installed: false } ? "（未安装）" : string.Empty);
            items.Add(new { id = "app:" + a.Id, label, @checked = present.Contains(a.Id), disabled = st?.Error is not null });
        }
        return [.. items];
    }

    /// <summary>“更多”菜单顶部的发布 / 停止发布。</summary>
    private static object? PublishMenuItem(bool published, bool canPublish) =>
        published ? new { id = "unpublish", label = "停止发布" } : canPublish ? new { id = "publish", label = "发布到组网" } : null;

    private static object[] LocalMoreMenu(LocalRow row) =>
    [
        .. PublishMenuItem(row.Service is { Published: true }, CanPublish(row.Definition)) is { } pub ? new[] { pub, new { separator = true } } : Array.Empty<object>(),
        new { id = "probe", label = "检测连接" },
        new { id = "tools", label = "查看工具" },
        new { id = "edit", label = "编辑" },
        new { separator = true },
        new { id = "delete", label = row.Apps.Count > 0 ? "从所有应用删除" : "删除" }
    ];

    private List<object> CliRows()
    {
        var list = new List<object>();
        List<CliInfo> clis;
        List<LocalService> services;
        bool scanning;
        lock (_lock)
        {
            clis = [.. _clis];
            services = _settings.Services.Where(s => s.Kind == ServiceKind.Cli).ToList();
            scanning = _cliScanning;
        }
        foreach (var c in clis)
        {
            if (!Matches(c.DisplayName, c.Name, c.Path, "命令行")) continue;
            var s = services.FirstOrDefault(x => PathEquals(x.CliPath, c.Path));
            var (text, tone, dot) = PublishStatus(s);
            list.Add(new Dictionary<string, object?>
            {
                ["id"] = "c:" + c.Name,
                ["title"] = c.DisplayName + (c.Version.Length > 0 ? " " + c.Version : string.Empty),
                ["subtitle"] = "命令行 · " + c.Path,
                ["dot"] = dot,
                ["status"] = new { text, tone },
                ["ra"] = "none",
                ["menus"] = new Dictionary<string, object>
                {
                    ["more"] = new object[]
                    {
                        PublishMenuItem(s is { Published: true }, true)!,
                        new { separator = true },
                        new { id = "tools", label = "查看工具" },
                        new { separator = true },
                        c.Custom ? new { id = "remove", label = "移除" } : new { id = "hide", label = "不再显示" }
                    }
                }
            });
        }
        if (scanning && clis.Count == 0)
        {
            list.Add(new Dictionary<string, object?> { ["id"] = "scan", ["title"] = "正在检测命令行工具…", ["dot"] = "muted", ["ra"] = "none" });
        }
        return list;
    }

    private List<object> NetworkRows()
    {
        var list = new List<object>();
        List<RemoteDevice> devices;
        lock (_lock)
        {
            devices = _remotes.Values.Where(d => d.Online && d.Version == CatalogProtocol.Version)
                .Where(d => d.Catalog is { State: CatalogShareState.Shared } || (d.Error is not null && _settings.Paired.Any(p => p.DeviceId == d.Id)))
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        foreach (var d in devices)
        {
            var doc = d.Catalog;
            if (doc is null)
            {
                if (!Matches(d.Name, d.Ip)) continue;
                list.Add(new Dictionary<string, object?>
                {
                    ["id"] = "d:" + d.Id,
                    ["title"] = d.Name,
                    ["subtitle"] = d.Ip,
                    ["dot"] = "error",
                    ["status"] = new { text = "读取失败：" + Shorten(d.Error ?? string.Empty, 30), tone = UiTones.Error },
                    ["ra"] = "none",
                    ["menus"] = new Dictionary<string, object> { ["more"] = Array.Empty<object>() }
                });
                continue;
            }
            foreach (var s in doc.Services)
            {
                if (!Matches(s.Name, d.Name, d.Ip, s.ServerName, KindLabel(s.Kind))) continue;
                Mount? mount;
                lock (_lock) mount = _settings.Mounts.FirstOrDefault(m => m.Key == Mount.RemoteKey(d.Id, s.Id));
                string entry = RemoteEntryName(d, s);
                var inApps = AppsContaining(entry);
                var (statusText, tone, dot) = s.Running
                    ? ((s.ToolCount is { } n ? $"{n} 工具" : "可使用") + (s.Sessions > 0 ? $" · {s.Sessions} 连接" : string.Empty), ToneNetwork, "accent")
                    : ("未运行" + (s.Error is null ? string.Empty : "：" + Shorten(s.Error, 24)), UiTones.Error, "error");
                var subtitle = $"{d.Name} · {KindLabel(s.Kind)} · {d.Ip}:{s.Port}{s.Path}";
                if (mount is not null) subtitle += $" · 已挂载 127.0.0.1:{mount.LocalPort}";
                if (inApps.Count > 0) subtitle += " · " + AppNames(inApps);
                list.Add(new Dictionary<string, object?>
                {
                    ["id"] = $"r:{d.Id}/{s.Id}",
                    ["title"] = s.Name,
                    ["subtitle"] = subtitle,
                    ["dot"] = dot,
                    ["status"] = new { text = statusText, tone },
                    ["ra"] = "apps",
                    ["menus"] = new Dictionary<string, object>
                    {
                        ["apps"] = AppsMenu(inApps),
                        ["more"] = RemoteMoreMenu(doc, s, mount)
                    }
                });
            }
            foreach (var c in doc.Clis.Where(c => !c.Published))
            {
                if (!Matches(c.DisplayName, c.Name, d.Name, "命令行")) continue;
                list.Add(new Dictionary<string, object?>
                {
                    ["id"] = $"rc:{d.Id}/{c.Name}",
                    ["title"] = c.DisplayName + (c.Version.Length > 0 ? " " + c.Version : string.Empty),
                    ["subtitle"] = $"{d.Name} · 命令行 · 未发布",
                    ["dot"] = "muted",
                    ["status"] = new { text = string.Empty, tone = UiTones.Muted },
                    ["ra"] = "none",
                    ["menus"] = new Dictionary<string, object>
                    {
                        ["more"] = doc.CanManage ? new object[] { new { id = "rpublish", label = "在该设备上发布" } } : []
                    }
                });
            }
        }
        return list;
    }

    private static string KindLabel(string kind) => kind switch { "cli" => "命令行", "stdio" => "stdio", _ => "http" };

    private HashSet<string> AppsContaining(string entryName)
    {
        lock (_lock)
        {
            return _apps.Where(kv => kv.Value.Entries.Any(e => e.Name == entryName)).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        }
    }

    private static object[] RemoteMoreMenu(CatalogDocument doc, CatalogService s, Mount? mount)
    {
        var items = new List<object>
        {
            new { id = "tools", label = "查看工具", disabled = s.Tools is null },
            mount is null ? new { id = "mount", label = $"挂载到 127.0.0.1:{s.Port}" } : new { id = "unmount", label = "取消挂载" },
            new { id = "copyurl", label = "复制地址到搜索框" }
        };
        if (doc.CanManage)
        {
            items.Add(new { separator = true });
            items.Add(new { id = "runpublish", label = "在该设备上停止发布" });
        }
        return [.. items];
    }

    /// <summary>“共享设备”表：组网内运行本插件的设备，以及离线的已共享设备。</summary>
    private List<Dictionary<string, object?>> DeviceRows()
    {
        var rows = new List<Dictionary<string, object?>>();
        lock (_lock)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in _remotes.Values.Where(d => d.Online).OrderBy(d => d.Name, StringComparer.CurrentCulture))
            {
                seen.Add(d.Id);
                var paired = _settings.Paired.FirstOrDefault(p => p.DeviceId == d.Id);
                bool compatible = d.Version == CatalogProtocol.Version;
                bool busy = _pairing.Contains(d.Id);
                bool trusted = HostNetworks.IsTrustedNetwork(_networks, d.NetworkId);
                string remoteState = d.Catalog?.State ?? string.Empty;
                rows.Add(new Dictionary<string, object?>
                {
                    ["row_id"] = d.Id,
                    ["name"] = d.Name,
                    ["ipv4"] = d.Ip,
                    ["network"] = d.NetworkName.Length > 0 ? d.NetworkName : "-",
                    ["state"] = DeviceStateText(d, paired, compatible, busy, trusted, _autoPairTried.Contains(d.Id)),
                    ["can_share"] = compatible && !busy && (paired is null || remoteState == CatalogShareState.None),
                    ["can_pause"] = paired is { Paused: false },
                    ["can_resume"] = paired is { Paused: true },
                    ["can_unpair"] = paired is not null && !busy
                });
            }
            foreach (var p in _settings.Paired.Where(p => !seen.Contains(p.DeviceId)).OrderBy(p => p.Name, StringComparer.CurrentCulture))
            {
                rows.Add(new Dictionary<string, object?>
                {
                    ["row_id"] = p.DeviceId,
                    ["name"] = p.Name,
                    ["ipv4"] = "-",
                    ["network"] = "-",
                    ["state"] = p.Paused ? "离线 · 已暂停" : "离线",
                    ["can_pause"] = !p.Paused,
                    ["can_resume"] = p.Paused,
                    ["can_unpair"] = true
                });
            }
        }
        return rows;
    }

    private static string DeviceStateText(RemoteDevice d, PairedDevice? paired, bool compatible, bool busy, bool trusted, bool autoTried)
    {
        if (!compatible) return "插件版本不兼容";
        if (busy) return "等待对方同意…";
        string remote = d.Catalog?.State ?? string.Empty;
        if (paired is null)
        {
            if (remote == CatalogShareState.Shared) return d.Catalog!.Trusted ? "对方信任该网络 · 可使用对方的服务" : "可使用对方的服务";
            if (d.Error is not null) return "未共享 · " + Shorten(d.Error, 20);
            return trusted ? autoTried ? "未共享 · 对方没有信任该网络" : "信任网络 · 正在自动共享" : "未共享";
        }
        if (remote == CatalogShareState.None && d.Catalog is not null) return "对方已取消共享";
        if (paired.Paused) return remote == CatalogShareState.Paused ? "双方都已暂停" : "已暂停 · 仍可使用对方的服务";
        if (remote == CatalogShareState.Paused) return "对方已暂停";
        if (d.Error is not null) return "共享中 · " + Shorten(d.Error, 20);
        return "双向共享";
    }

    private List<object> SelfInfo() =>
    [
        new { label = "本机", value = SelfName },
        new { label = "设备 ID", value = _deviceId[..8] },
        new { label = "目录端口", value = _gateway.CatalogError is { } err ? $"{CatalogProtocol.Port}（{err}）" : CatalogProtocol.Port.ToString() }
    ];

    private List<object> AuditRows()
    {
        lock (_lock)
        {
            return _audit.AsEnumerable().Reverse().Take(100).Select((a, i) => (object)new
            {
                id = i.ToString(),
                title = $"{a.Cli} {string.Join(' ', a.Args.Select(x => x.Contains(' ') ? "\"" + x + "\"" : x))}",
                subtitle = $"{a.Time:MM-dd HH:mm:ss} · {a.Device}（{a.RemoteIp}）· {a.DurationMs} ms",
                dot = a.ExitCode == 0 && !a.TimedOut ? "success" : "error",
                status = new { text = a.TimedOut ? "超时" : $"退出码 {a.ExitCode}", tone = a.ExitCode == 0 && !a.TimedOut ? UiTones.Muted : UiTones.Error }
            }).ToList();
        }
    }

    // ---------------- 操作 ----------------

    private async Task HandleUiActionAsync(EventUiActionParams ev)
    {
        if (_consent.TryHandleAction(ev.Key, ev.Action)) return;
        await _uiGate.WaitAsync();
        try
        {
            await HandleUiActionCoreAsync(ev);
        }
        catch (Exception ex)
        {
            await NotifyAsync(Shorten(ex.Message, 60), UiNotifySeverities.Error);
        }
        finally
        {
            _uiGate.Release();
        }
    }

    private static string? Str(JsonElement? v) => v is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;

    private async Task CloseOverlayAsync()
    {
        _overlay = null;
        _edit = null;
        _toolsView = null;
        await RebuildSchemaAsync();
    }

    private async Task ToggleOverlayAsync(string name)
    {
        _overlay = _overlay == name ? null : name;
        await RebuildSchemaAsync();
    }

    private async Task HandleUiActionCoreAsync(EventUiActionParams ev)
    {
        if (ev.Action == UiOverlay.DismissAction && ev.Key == _overlay)
        {
            await CloseOverlayAsync();
            return;
        }
        switch (ev.Key)
        {
            case "tab" when Str(ev.Value) is { } tab && tab != _tab && tab is TabLocal or TabNetwork:
                _tab = tab;
                if (_overlay is "edit" or "audit") _overlay = null;
                await RebuildSchemaAsync();
                if (tab == TabNetwork) Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: false));
                return;
            case "search":
                _search = (Str(ev.Value) ?? string.Empty).Trim();
                await RefreshValuesAsync(force: true);
                return;
            case "btn_refresh":
                foreach (var a in _adapters) ReloadApp(a.Id);
                ProbeHttpRows();
                Quietly.Fire(ScanClisAsync);
                Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: false));
                await RefreshValuesAsync(force: true);
                return;
            case "btn_devices":
                await ToggleOverlayAsync("devices");
                if (_overlay == "devices") Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: false));
                return;
            case "btn_audit":
                await ToggleOverlayAsync("audit");
                return;
            case "btn_settings":
                await ToggleOverlayAsync("settings");
                return;
            case "st_port_start" or "st_port_end" when ev.Value is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var d):
                await SetPortRangeAsync(ev.Key == "st_port_start", (int)d);
                return;
            case "audit_clear":
                lock (_lock) _audit.Clear();
                await RefreshValuesAsync(force: true);
                return;
            case "btn_add":
                _edit = _overlay == "edit" ? null : new EditState { IsNew = true, Kind = "http" };
                await ToggleOverlayAsync("edit");
                return;
            case KeyRows when ev.RowId is { } rowId:
                await HandleRowAsync(ev.Action, rowId, Str(ev.Value));
                return;
            case KeyDevices when ev.RowId is { } deviceId:
                await HandleDeviceAsync(ev.Action, deviceId);
                return;
        }
        if (ev.Key.StartsWith("ed_", StringComparison.Ordinal) && _edit is not null)
        {
            await HandleEditAsync(ev);
        }
    }

    private async Task HandleDeviceAsync(string action, string deviceId)
    {
        RemoteDevice? device;
        lock (_lock) _remotes.TryGetValue(deviceId, out device);
        switch (action)
        {
            case "share" when device is { Online: true }:
                Quietly.Fire(() => PairWithAsync(device, auto: false));
                break;
            case "pause":
                SetPaused(deviceId, true);
                break;
            case "resume":
                SetPaused(deviceId, false);
                break;
            case "unpair":
                await UnpairWithAsync(deviceId);
                break;
        }
        MarkDirty();
    }

    private async Task HandleRowAsync(string action, string rowId, string? menuItem)
    {
        if (rowId.StartsWith("l:", StringComparison.Ordinal))
        {
            var row = LocalRows().FirstOrDefault(r => r.Name == rowId[2..]);
            if (row is not null) await HandleLocalRowAsync(action, row, menuItem);
        }
        else if (rowId.StartsWith("r:", StringComparison.Ordinal) || rowId.StartsWith("rc:", StringComparison.Ordinal))
        {
            await HandleRemoteRowAsync(action, rowId, menuItem);
        }
        else if (rowId.StartsWith("c:", StringComparison.Ordinal))
        {
            CliInfo? cli;
            lock (_lock) cli = _clis.FirstOrDefault(c => c.Name == rowId[2..]);
            if (cli is not null) await HandleCliRowAsync(action, cli, menuItem);
        }
        MarkDirty();
    }

    private async Task HandleLocalRowAsync(string action, LocalRow row, string? menuItem)
    {
        switch (action)
        {
            case "publish":
                if (PublishRow(row) is { } error) await NotifyAsync(error, UiNotifySeverities.Warning);
                else
                {
                    await SyncGatewayAsync();
                    LocalService? s;
                    lock (_lock) s = _settings.Services.FirstOrDefault(x => x.Kind != ServiceKind.Cli && x.Name == row.Name);
                    var st = s is null ? null : _gateway.StatusOf(s.Id);
                    await NotifyAsync(st is { Running: true } ? $"已发布 {row.Name}，端口：{s!.Port}" : $"{row.Name} 发布失败：{st?.Error ?? "未监听"}",
                        st is { Running: true } ? UiNotifySeverities.Success : UiNotifySeverities.Error);
                }
                return;
            case "unpublish" when row.Service is not null:
                SetPublished(row.Service.Id, false);
                await SyncGatewayAsync();
                await NotifyAsync($"已停止发布 {row.Name}");
                return;
            case "apps" when menuItem is not null && menuItem.StartsWith("app:", StringComparison.Ordinal):
                var appId = menuItem[4..];
                var appName = _adapters.FirstOrDefault(a => a.Id == appId)?.Name ?? appId;
                if (row.Apps.Contains(appId))
                {
                    if (RemoveFromApp(appId, row.Name)) await NotifyAsync($"已从 {appName} 移除 {row.Name}");
                }
                else if (WriteToApp(appId, row.Name, row.Definition, "copy"))
                {
                    await NotifyAsync($"已写入 {appName}：{row.Name}", UiNotifySeverities.Success);
                }
                SaveSettings();
                return;
            case "more" when menuItem is "publish" or "unpublish":
                await HandleLocalRowAsync(menuItem, row, null);
                return;
            case "more":
                switch (menuItem)
                {
                    case "probe":
                        ProbeRow(row, notify: true);
                        return;
                    case "tools":
                        if (_probes.TryGetValue("l:" + row.Name, out var p) && p.Ok)
                        {
                            _toolsView = ($"{row.Name} 的工具（{p.Tools.Count}）", p.Tools.ToList());
                            _overlay = "tools";
                            await RebuildSchemaAsync();
                        }
                        else
                        {
                            ProbeRow(row, notify: true);
                        }
                        return;
                    case "edit":
                        _edit = EditFrom(row);
                        _overlay = "edit";
                        await RebuildSchemaAsync();
                        return;
                    case "delete":
                        foreach (var app in row.Apps.ToList()) RemoveFromApp(app, row.Name);
                        lock (_lock)
                        {
                            if (row.Service is not null) _settings.Services.RemoveAll(s => s.Id == row.Service.Id);
                        }
                        SaveSettings();
                        await SyncGatewayAsync();
                        await NotifyAsync(row.Apps.Count > 0 ? $"已删除 {row.Name}（原配置已备份为 .etbak）" : $"已删除 {row.Name}");
                        return;
                }
                return;
        }
    }

    private static EditState EditFrom(LocalRow row)
    {
        var d = row.Definition;
        return new EditState
        {
            IsNew = false,
            Kind = d.IsRemote ? "http" : "stdio",
            Name = row.Name,
            Url = d.Url ?? string.Empty,
            Headers = string.Join('\n', d.Headers.Select(kv => $"{kv.Key}: {kv.Value}")),
            Command = d.Command ?? string.Empty,
            Args = string.Join('\n', d.Args),
            Env = string.Join('\n', d.Env.Select(kv => $"{kv.Key}={kv.Value}")),
            Cwd = d.Cwd ?? string.Empty,
            Apps = [.. row.Apps]
        };
    }

    private async Task HandleEditAsync(EventUiActionParams ev)
    {
        var e = _edit!;
        switch (ev.Key)
        {
            case "ed_kind" when Str(ev.Value) is { } kind && kind != e.Kind:
                e.Kind = kind;
                await RebuildSchemaAsync();
                return;
            case "ed_name": e.Name = (Str(ev.Value) ?? string.Empty).Trim(); return;
            case "ed_url": e.Url = (Str(ev.Value) ?? string.Empty).Trim(); return;
            case "ed_headers": e.Headers = Str(ev.Value) ?? string.Empty; return;
            case "ed_cmd": e.Command = (Str(ev.Value) ?? string.Empty).Trim(); return;
            case "ed_args": e.Args = Str(ev.Value) ?? string.Empty; return;
            case "ed_env": e.Env = Str(ev.Value) ?? string.Empty; return;
            case "ed_cwd": e.Cwd = (Str(ev.Value) ?? string.Empty).Trim(); return;
            case "ed_clipath": e.CliPath = (Str(ev.Value) ?? string.Empty).Trim().Trim('"'); return;
            case "ed_clipick":
                var picked = await _host.PickFilesAsync(MenuId, "选择命令行工具", allowMultiple: false);
                if (picked.Length == 0) return;
                e.CliPath = picked[0];
                await RebuildSchemaAsync();
                return;
            case "ed_cancel":
                await CloseOverlayAsync();
                return;
            case "ed_save":
                if (e.Kind == "cli") await AddCliAsync(e);
                else await SaveEditAsync(e);
                return;
        }
    }

    private static IEnumerable<string> Lines(string text) =>
        text.Replace("\r", string.Empty).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);

    /// <summary>
    /// 保存添加 / 编辑：新加的 MCP 只记录在本插件里并发布（不写入任何应用，需要时用“应用”菜单写入）；
    /// 编辑已有的 MCP 时写回它所在的应用。
    /// </summary>
    private async Task SaveEditAsync(EditState e)
    {
        if (e.Name.Length == 0)
        {
            await NotifyAsync("请填写名称", UiNotifySeverities.Warning);
            return;
        }
        var rows = LocalRows();
        if (e.IsNew && rows.Any(r => r.Name == e.Name))
        {
            await NotifyAsync("已有同名 MCP", UiNotifySeverities.Warning);
            return;
        }
        McpDefinition def;
        if (e.Kind == "http")
        {
            if (!Uri.TryCreate(e.Url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
            {
                await NotifyAsync("地址应以 http:// 或 https:// 开头", UiNotifySeverities.Warning);
                return;
            }
            def = McpDefinition.ForUrl(e.Url);
            foreach (var line in Lines(e.Headers))
            {
                int colon = line.IndexOf(':');
                if (colon > 0) def.Headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }
        else
        {
            if (e.Command.Length == 0)
            {
                await NotifyAsync("请填写命令", UiNotifySeverities.Warning);
                return;
            }
            def = McpDefinition.ForCommand(e.Command, Lines(e.Args));
            foreach (var line in Lines(e.Env))
            {
                int eq = line.IndexOf('=');
                if (eq > 0) def.Env[line[..eq].Trim()] = line[(eq + 1)..];
            }
            def.Cwd = e.Cwd.Length > 0 ? e.Cwd : null;
        }

        foreach (var app in e.Apps) WriteToApp(app, e.Name, def, "copy");
        bool published = true;
        lock (_lock)
        {
            var s = _settings.Services.FirstOrDefault(x => x.Kind != ServiceKind.Cli && x.Name == e.Name);
            if (s is null)
            {
                s = new LocalService
                {
                    Id = ServiceIds.Unique(ServiceIds.FromName(e.Name), id => _settings.Services.Any(x => x.Id == id)),
                    Name = e.Name
                };
                _settings.Services.Add(s);
            }
            s.Definition = def.Clone();
            s.Kind = def.IsRemote ? ServiceKind.Http : ServiceKind.Stdio;
            published = s.Published && CanPublish(def);
        }
        string? publishError = null;
        if (published)
        {
            var row = LocalRows().FirstOrDefault(r => r.Name == e.Name);
            publishError = row is null ? "找不到该 MCP" : PublishRow(row);
        }
        SaveSettings();
        await SyncGatewayAsync();
        _overlay = null;
        _edit = null;
        await RebuildSchemaAsync();
        await NotifyAsync(publishError is null ? $"已保存 {e.Name}" : $"已保存，发布失败：{publishError}",
            publishError is null ? UiNotifySeverities.Success : UiNotifySeverities.Warning);
        var saved = LocalRows().FirstOrDefault(r => r.Name == e.Name);
        if (saved is not null) ProbeRow(saved);
    }

    private async Task AddCliAsync(EditState e)
    {
        if (e.CliPath.Length == 0)
        {
            await NotifyAsync("请填写可执行文件", UiNotifySeverities.Warning);
            return;
        }
        var resolved = ProcessLauncher.Resolve(e.CliPath);
        if (resolved is null)
        {
            await NotifyAsync("找不到该程序", UiNotifySeverities.Warning);
            return;
        }
        lock (_lock)
        {
            if (!_settings.CustomClis.Any(c => PathEquals(c, resolved))) _settings.CustomClis.Add(resolved);
        }
        SaveSettings();
        await CloseOverlayAsync();
        await ScanClisAsync();
        await SyncGatewayAsync();
        await NotifyAsync($"已添加 {Path.GetFileName(resolved)}", UiNotifySeverities.Success);
    }

    private async Task HandleCliRowAsync(string action, CliInfo cli, string? menuItem)
    {
        LocalService? s;
        lock (_lock) s = _settings.Services.FirstOrDefault(x => x.Kind == ServiceKind.Cli && PathEquals(x.CliPath, cli.Path));
        switch (action)
        {
            case "publish":
                if (PublishCli(cli) is { } error)
                {
                    await NotifyAsync(error, UiNotifySeverities.Warning);
                    return;
                }
                await SyncGatewayAsync();
                lock (_lock) s = _settings.Services.FirstOrDefault(x => x.Kind == ServiceKind.Cli && PathEquals(x.CliPath, cli.Path));
                var st = s is null ? null : _gateway.StatusOf(s.Id);
                await NotifyAsync(st is { Running: true } ? $"已发布 {cli.DisplayName}，端口：{s!.Port}" : $"发布失败：{st?.Error ?? "未监听"}",
                    st is { Running: true } ? UiNotifySeverities.Success : UiNotifySeverities.Error);
                return;
            case "unpublish" when s is not null:
                SetPublished(s.Id, false);
                await SyncGatewayAsync();
                await NotifyAsync($"已停止发布 {cli.DisplayName}");
                return;
            case "more" when menuItem is "publish" or "unpublish":
                await HandleCliRowAsync(menuItem, cli, null);
                return;
            case "more":
                switch (menuItem)
                {
                    case "tools":
                        var target = new CliTarget(cli.Name, cli.DisplayName, cli.Path, cli.Version, cli.Description, null, SelfName);
                        _toolsView = ($"{cli.DisplayName} 的工具", CliBackend.ToolDefinitions(target)
                            .Select(t => new McpToolInfo(JsonRpc.GetString(t, "name") ?? string.Empty, JsonRpc.GetString(t, "description"))).ToList());
                        _overlay = "tools";
                        await RebuildSchemaAsync();
                        return;
                    case "remove":
                        lock (_lock)
                        {
                            _settings.CustomClis.RemoveAll(c => PathEquals(c, cli.Path));
                            if (s is not null) _settings.Services.Remove(s);
                            _clis.RemoveAll(c => c.Name == cli.Name);
                        }
                        SaveSettings();
                        await SyncGatewayAsync();
                        return;
                    case "hide":
                        lock (_lock)
                        {
                            if (!_settings.HiddenClis.Contains(cli.Name)) _settings.HiddenClis.Add(cli.Name);
                            if (s is not null) s.Published = false;
                            _clis.RemoveAll(c => c.Name == cli.Name);
                        }
                        SaveSettings();
                        await SyncGatewayAsync();
                        await NotifyAsync($"已隐藏 {cli.DisplayName}，重新检测后不再列出");
                        return;
                }
                return;
        }
    }

    private async Task HandleRemoteRowAsync(string action, string rowId, string? menuItem)
    {
        bool isCli = rowId.StartsWith("rc:", StringComparison.Ordinal);
        var rest = rowId[(isCli ? 3 : 2)..];
        int slash = rest.IndexOf('/');
        if (slash <= 0) return;
        string deviceId = rest[..slash], itemId = rest[(slash + 1)..];
        RemoteDevice? device;
        lock (_lock) _remotes.TryGetValue(deviceId, out device);
        if (device?.Catalog is not { } doc) return;

        if (isCli)
        {
            if (action == "more" && menuItem == "rpublish")
            {
                var reply = await CatalogClient.ManageAsync(device.Ip, _deviceId, SelfName, LocalBindFor(device), KeyFor(device.Id), "publish", "cli:" + itemId, _cts.Token);
                var cliName = doc.Clis.FirstOrDefault(c => c.Name == itemId)?.DisplayName ?? itemId;
                await NotifyAsync(reply.Ok ? $"已在 {device.Name} 上发布 {cliName}" : $"发布失败：{reply.Message}", reply.Ok ? UiNotifySeverities.Success : UiNotifySeverities.Error);
                await RefreshRemotesAsync(onlyChanged: false);
            }
            return;
        }

        var service = doc.Services.FirstOrDefault(s => s.Id == itemId);
        if (service is null) return;
        string entry = RemoteEntryName(device, service);
        switch (action)
        {
            case "apps" when menuItem is not null && menuItem.StartsWith("app:", StringComparison.Ordinal):
                var appId = menuItem[4..];
                var appName = _adapters.FirstOrDefault(a => a.Id == appId)?.Name ?? appId;
                if (AppsContaining(entry).Contains(appId))
                {
                    if (RemoveFromApp(appId, entry)) await NotifyAsync($"已从 {appName} 移除 {entry}");
                }
                else
                {
                    var mount = EnsureMount(device, service);
                    if (mount is null)
                    {
                        await NotifyAsync("没有可用的本机端口", UiNotifySeverities.Error);
                        return;
                    }
                    SaveSettings();
                    await SyncGatewayAsync();
                    if (WriteToApp(appId, entry, McpDefinition.ForUrl(mount.LocalUrl), $"remote:{device.Id}/{service.Id}"))
                    {
                        await NotifyAsync($"已写入 {appName}：{entry}", UiNotifySeverities.Success);
                    }
                }
                SaveSettings();
                return;
            case "more":
                switch (menuItem)
                {
                    case "tools" when service.Tools is not null:
                        _toolsView = ($"{service.Name} 的工具（{service.Tools.Count}）", service.Tools.Select(t => new McpToolInfo(t.Name, t.Description)).ToList());
                        _overlay = "tools";
                        await RebuildSchemaAsync();
                        return;
                    case "mount":
                        var m = EnsureMount(device, service);
                        if (m is null)
                        {
                            await NotifyAsync("没有可用的本机端口", UiNotifySeverities.Error);
                            return;
                        }
                        SaveSettings();
                        await SyncGatewayAsync();
                        var ms = _gateway.MountStatusOf(m.Key);
                        await NotifyAsync(ms is { Listening: true } ? $"已挂载到 {m.LocalUrl}" : $"挂载失败：{ms?.Error ?? "未监听"}",
                            ms is { Listening: true } ? UiNotifySeverities.Success : UiNotifySeverities.Error);
                        return;
                    case "unmount":
                        lock (_lock) _settings.Mounts.RemoveAll(x => x.Key == Mount.RemoteKey(device.Id, service.Id));
                        SaveSettings();
                        await SyncGatewayAsync();
                        await NotifyAsync($"已取消挂载 {service.Name}");
                        return;
                    case "copyurl":
                        Mount? mounted;
                        lock (_lock) mounted = _settings.Mounts.FirstOrDefault(x => x.Key == Mount.RemoteKey(device.Id, service.Id));
                        _search = mounted?.LocalUrl ?? $"http://{device.Ip}:{service.Port}{service.Path}";
                        await RebuildSchemaAsync();
                        return;
                    case "runpublish":
                        var reply = await CatalogClient.ManageAsync(device.Ip, _deviceId, SelfName, LocalBindFor(device), KeyFor(device.Id), "unpublish", service.Id, _cts.Token);
                        await NotifyAsync(reply.Ok ? $"已在 {device.Name} 上停止发布 {service.Name}" : $"操作失败：{reply.Message}",
                            reply.Ok ? UiNotifySeverities.Success : UiNotifySeverities.Error);
                        await RefreshRemotesAsync(onlyChanged: false);
                        return;
                }
                return;
        }
    }

    /// <summary>修改发布端口段：段外的服务重新分配端口并重新监听。</summary>
    private async Task SetPortRangeAsync(bool isStart, int value)
    {
        int start, end;
        lock (_lock)
        {
            start = isStart ? value : _settings.PortStart;
            end = isStart ? _settings.PortEnd : value;
        }
        if (start is < 1024 or > 65535 || end is < 1024 or > 65535 || start > end)
        {
            await NotifyAsync("端口段应在 1024–65535 之间，且起始不大于结束", UiNotifySeverities.Warning);
            await RebuildSchemaAsync();
            return;
        }
        lock (_lock)
        {
            if (_settings.PortStart == start && _settings.PortEnd == end) return;
            _settings.PortStart = start;
            _settings.PortEnd = end;
        }
        SaveSettings();
        EnsurePortsInRange();
        await SyncGatewayAsync();
        await NotifyAsync($"发布端口段：{start}–{end}（{CatalogProtocol.Port} 保留给插件）");
    }
}
