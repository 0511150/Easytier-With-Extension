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
/// 页面：上方状态与工具栏（本机 / 组网 / 命令行 切换、搜索），下方占满剩余高度的列表；添加、编辑、访问设置、工具列表、设置、调用记录都是浮层，
/// 对端访问请求为全局浮层。
/// </summary>
internal sealed partial class McpShareApp
{
    private const string TabLocal = "local";
    private const string TabNetwork = "network";
    private const string TabCli = "cli";

    private const string KeyRows = "rows";
    private const string KeySummary = "summary";

    private string _tab = TabLocal;
    private string _search = string.Empty;
    /// <summary>当前打开的浮层：edit / addcli / access / tools / settings / audit；没有时为 null。</summary>
    private string? _overlay;
    private EditState? _edit;
    private string? _accessServiceId;
    private (string Title, List<McpToolInfo> Tools)? _toolsView;
    private string _addCliPath = string.Empty;
    private string _lastValues = string.Empty;

    private sealed class EditState
    {
        public bool IsNew { get; init; }
        public string Kind { get; set; } = "http";
        public string Name { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string Headers { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public string Args { get; set; } = string.Empty;
        public string Env { get; set; } = string.Empty;
        public string Cwd { get; set; } = string.Empty;
        public List<string> Apps { get; set; } = [];
        public bool Publish { get; set; }
    }

    private static JsonElement J<T>(T value) => UiValues.Json(value);

    private static UiSelectOption Opt(string label, string value) => UiValues.Option(label, value);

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
        var sections = new List<UiSection>
        {
            // 顶部一行：状态在左，视图切换与按钮在右（紧凑工具栏里不带标签的下拉框与按钮同一行）
            new()
            {
                Id = "toolbar",
                Compact = true,
                Items =
                [
                    new UiItem { Key = KeySummary, Type = "status" },
                    new UiItem
                    {
                        Key = "tab", Type = "select", Value = J(_tab), Placeholder = "切换视图",
                        Options = [Opt("本机 MCP", TabLocal), Opt("组网内的 MCP", TabNetwork), Opt("命令行工具", TabCli)]
                    },
                    new UiItem { Key = "btn_refresh", Type = "icon_button", Label = "刷新", Icon = UiIconNames.Refresh },
                    new UiItem { Key = "btn_settings", Type = "icon_button", Label = "设置", Icon = UiIconNames.Settings },
                    .. _tab == TabCli
                        ? new[] { new UiItem { Key = "btn_audit", Type = "button", Label = "调用记录", Icon = UiIconNames.Document } }
                        : [],
                    .. _tab == TabNetwork
                        ? Array.Empty<UiItem>()
                        : [new UiItem { Key = "btn_add", Type = "button", Label = "添加", Icon = UiIconNames.Plus, Style = UiItemStyles.Accent }]
                ]
            },
            new()
            {
                Id = "list",
                Fill = true,
                Items =
                [
                    new UiItem { Key = "search", Type = "input", Placeholder = "搜索名称、命令或地址", Value = J(_search) },
                    new UiItem { Key = KeyRows, Type = "item_list", Placeholder = Placeholder(), RowActions = RowActions() }
                ]
            }
        };
        if (OverlaySection() is { } overlay) sections.Add(overlay);
        if (_consent.BuildSection("MCP 访问请求") is { } consent) sections.Add(consent);
        return sections;
    }

    private string Placeholder() => _tab switch
    {
        TabNetwork => "组网内还没有其他设备运行 MCP 共享",
        TabCli => "没有检测到命令行工具，可点“添加”指定可执行文件",
        _ => "各 AI 应用里还没有 MCP，可点“添加”"
    };

    private List<UiRowAction> RowActions()
    {
        UiRowAction When(string id, string label, string key, string value, string? style = null) =>
            new() { Id = id, Label = label, WhenKey = key, WhenEquals = J(value), Style = style };
        var more = new UiRowAction { Id = "more", Label = "更多", Icon = UiIconNames.More, Menu = J(Array.Empty<object>()) };
        return _tab switch
        {
            TabNetwork =>
            [
                When("request", "申请", "ra", "request", UiItemStyles.Accent),
                new UiRowAction { Id = "apps", Label = "应用", WhenKey = "ra", WhenEquals = J("granted"), Menu = J(Array.Empty<object>()) },
                more
            ],
            TabCli =>
            [
                When("publish", "发布", "pa", "publish", UiItemStyles.Outline),
                When("unpublish", "停止发布", "pa", "unpublish", UiItemStyles.Link),
                more
            ],
            _ =>
            [
                When("publish", "发布", "pa", "publish", UiItemStyles.Outline),
                When("unpublish", "停止发布", "pa", "unpublish", UiItemStyles.Link),
                new UiRowAction { Id = "apps", Label = "应用", Menu = J(Array.Empty<object>()) },
                more
            ]
        };
    }

    private UiSection? OverlaySection() => _overlay switch
    {
        "edit" when _edit is not null => EditSection(_edit),
        "addcli" => new UiSection
        {
            Id = "addcli",
            Title = "添加命令行工具",
            Overlay = "btn_add",
            Items =
            [
                new UiItem { Key = "cli_path", Type = "input", Label = "可执行文件", Placeholder = "完整路径，或 PATH 中的命令名", Value = J(_addCliPath), Stacked = true },
                .. _host.HasHostFeature(HostFeatures.PickFiles)
                    ? new[] { new UiItem { Key = "cli_pick", Type = "button", Label = "选择文件" } }
                    : [],
                new UiItem { Key = "cli_add", Type = "button", Label = "添加", Primary = true }
            ]
        },
        "access" when _accessServiceId is not null => AccessSection(_accessServiceId),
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
            items.Add(new UiItem { Key = "ed_kind", Type = "segmented", Value = J(e.Kind), Options = [Opt("HTTP", "http"), Opt("stdio 命令", "stdio")] });
        }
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
        items.Add(new UiItem
        {
            Key = "ed_apps", Type = "checklist", Label = "写入应用", Value = J(e.Apps), Stacked = true,
            Options = _adapters.Select(a => Opt(a.Name, a.Id)).ToList()
        });
        items.Add(new UiItem { Key = "ed_publish", Type = "switch", Label = "发布到组网", Value = J(e.Publish) });
        items.Add(new UiItem { Key = "ed_cancel", Type = "button", Label = "取消" });
        items.Add(new UiItem { Key = "ed_save", Type = "button", Label = "保存", Primary = true });
        return new UiSection { Id = "edit", Title = e.IsNew ? "添加 MCP" : $"编辑 {e.Name}", Icon = UiIconNames.Edit, Overlay = e.IsNew ? "btn_add" : string.Empty, Items = items };
    }

    private UiSection? AccessSection(string serviceId)
    {
        LocalService? s;
        List<(string Key, string Label)> devices;
        lock (_lock)
        {
            s = _settings.Services.FirstOrDefault(x => x.Id == serviceId);
            devices = KnownDevicesLocked();
        }
        if (s is null) return null;
        var items = new List<UiItem>
        {
            new()
            {
                Key = "ac_mode", Type = "radio", Label = "谁可以使用", Value = J(s.Access), Stacked = true,
                Options = [Opt("每台设备首次需我同意", AccessModes.Ask), Opt("组网内所有设备", AccessModes.All), Opt("只允许下面勾选的设备", AccessModes.List)]
            },
            new()
            {
                Key = "ac_devices", Type = "checklist", Label = s.Access == AccessModes.List ? "允许的设备" : "预先允许的设备", Value = J(s.AllowedDevices), Stacked = true,
                Options = devices.Select(d => Opt(d.Label, d.Key)).ToList()
            },
            new() { Key = "ac_port", Type = "number", Label = "端口", Value = J(s.Port), Min = 1, Max = 65535, Step = 1 },
            new()
            {
                Key = "ac_grants", Type = "item_list", Placeholder = "还没有同意过的设备",
                RowActions = [new UiRowAction { Id = "revoke", Label = "撤销", Style = UiItemStyles.Link }]
            },
            new() { Key = "ac_done", Type = "button", Label = "完成", Primary = true }
        };
        return new UiSection { Id = "access", Title = $"访问设置 · {s.Name}", Icon = UiIconNames.Settings, Overlay = string.Empty, Items = items };
    }

    private UiSection SettingsSection()
    {
        List<(string Key, string Label)> devices;
        List<string> managers;
        lock (_lock)
        {
            devices = KnownDevicesLocked();
            managers = [.. _settings.Managers];
        }
        return new UiSection
        {
            Id = "settings",
            Title = "设置",
            Overlay = "btn_settings",
            Items =
            [
                new UiItem { Key = "st_info", Type = "key_value" },
                new UiItem
                {
                    Key = "st_managers", Type = "checklist", Label = "允许这些设备启停本机的发布", Value = J(managers), Stacked = true,
                    Options = devices.Select(d => Opt(d.Label, d.Key)).ToList()
                },
                new UiItem { Key = "st_rescan", Type = "button", Label = "重新检测命令行工具" }
            ]
        };
    }

    /// <summary>可选的设备：在线的本插件设备、组网节点，以及授权 / 管理里已有的设备。</summary>
    private List<(string Key, string Label)> KnownDevicesLocked()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var d in _remotes.Values) map[DeviceKeys.ForId(d.Id)] = $"{d.Name}（{d.Ip}）";
        foreach (var p in _peers.Values.SelectMany(l => l).Where(p => !p.IsSelf))
        {
            var ip = HostNetworks.StripPrefix(p.Ipv4);
            if (string.IsNullOrEmpty(ip) || DeviceIdForIpLocked(ip) is not null) continue;
            map[DeviceKeys.ForIp(ip)] = $"{(p.Hostname.Length > 0 ? p.Hostname : ip)}（{ip}，未装插件）";
        }
        foreach (var g in _settings.Grants) map.TryAdd(g.DeviceKey, g.DeviceName);
        foreach (var m in _settings.Managers) map.TryAdd(m, m);
        foreach (var s in _settings.Services) foreach (var k in s.AllowedDevices) map.TryAdd(k, k);
        return map.Select(kv => (kv.Key, kv.Value)).OrderBy(x => x.Value, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private string? DeviceIdForIpLocked(string ip) =>
        _servicePeers.Where(p => HostNetworks.StripPrefix(p.Ipv4) == ip)
            .Select(p => ServicePeerMeta.DeviceId(p, CatalogProtocol.IsValidDeviceId)).FirstOrDefault(id => id is not null);

    // ---------------- 值 ----------------

    private async Task RefreshValuesAsync(bool force)
    {
        var values = new Dictionary<string, object?>
        {
            [KeySummary] = SummaryText(),
            [KeyRows] = _tab switch { TabNetwork => NetworkRows(), TabCli => CliRows(), _ => LocalRowValues() }
        };
        if (_overlay == "access" && _accessServiceId is not null) values["ac_grants"] = GrantRows(_accessServiceId);
        if (_overlay == "settings") values["st_info"] = SettingsInfo();
        if (_overlay == "audit") values["audit_list"] = AuditRows();
        var json = JsonSerializer.Serialize(values);
        if (!force && json == _lastValues) return;
        _lastValues = json;
        await _host.UpdateValuesAsync(MenuId, values);
    }

    private string SummaryText()
    {
        int local = LocalRows().Count;
        int published;
        int remote;
        lock (_lock)
        {
            published = _settings.Services.Count(s => s.Published);
            remote = _remotes.Values.Where(d => d.Online).Sum(d => d.Catalog?.Services.Count ?? 0);
        }
        return $"本机 {local} · 已发布 {published} · 组网 {remote}";
    }

    private bool Matches(params string?[] fields)
    {
        if (_search.Length == 0) return true;
        return fields.Any(f => f is not null && f.Contains(_search, StringComparison.OrdinalIgnoreCase));
    }

    private string AppNames(IEnumerable<string> ids) =>
        string.Join("、", _adapters.Where(a => ids.Contains(a.Id)).Select(a => a.Name));

    private List<object> LocalRowValues()
    {
        var list = new List<object>();
        foreach (var row in LocalRows())
        {
            var def = row.Definition;
            if (!Matches(row.Name, def.Summary(), AppNames(row.Apps))) continue;
            var parts = new List<string>();
            string tone = UiTones.Muted;
            string dot = "muted";
            var s = row.Service;
            if (s is { Published: true })
            {
                var st = _gateway.StatusOf(s.Id);
                if (st is { Direct: true }) parts.Add($"已直接可达 :{s.Port}");
                else if (st is { Running: true }) parts.Add($"已发布 :{s.Port}" + (st.Sessions > 0 ? $" · {st.Sessions} 连接" : string.Empty));
                else
                {
                    parts.Add("发布失败：" + (st?.Error ?? "未监听"));
                    tone = UiTones.Error;
                }
            }
            string key = "l:" + row.Name;
            if (_probing.ContainsKey(key)) parts.Add("检测中…");
            else if (_probes.TryGetValue(key, out var p))
            {
                if (p.Ok)
                {
                    parts.Add($"{p.Tools.Count} 工具 · {p.LatencyMs} ms");
                    dot = "success";
                    if (tone == UiTones.Muted) tone = UiTones.Success;
                }
                else
                {
                    parts.Add(Shorten(p.Error ?? "连接失败", 30));
                    dot = "error";
                    tone = UiTones.Error;
                }
            }
            if (row.Conflict) parts.Add("各应用定义不同");
            string apps = row.Apps.Count == 0 ? "未写入应用" : AppNames(row.Apps);
            list.Add(new Dictionary<string, object?>
            {
                ["id"] = "l:" + row.Name,
                ["title"] = row.Name,
                ["subtitle"] = $"{TransportLabel(def)} · {Shorten(def.Summary(), 90)} · {apps}",
                ["dot"] = dot,
                ["status"] = new { text = string.Join(" · ", parts), tone },
                ["pa"] = s is { Published: true } ? "unpublish" : "publish",
                ["menus"] = new Dictionary<string, object>
                {
                    ["apps"] = AppsMenu(row.Apps),
                    ["more"] = LocalMoreMenu(row)
                }
            });
        }
        return list;
    }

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

    private object[] LocalMoreMenu(LocalRow row)
    {
        var items = new List<object>
        {
            new { id = "probe", label = "检测连接" },
            new { id = "tools", label = "查看工具" },
            new { id = "edit", label = "编辑" }
        };
        if (row.Service is not null) items.Add(new { id = "access", label = "访问设置" });
        items.Add(new { separator = true });
        items.Add(new { id = "delete", label = row.Apps.Count > 0 ? "从所有应用删除" : "删除" });
        return [.. items];
    }

    private List<object> NetworkRows()
    {
        var list = new List<object>();
        List<RemoteDevice> devices;
        lock (_lock) devices = _remotes.Values.Where(d => d.Online).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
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
                    ["dot"] = d.Error is null ? "muted" : "error",
                    ["status"] = new { text = d.Error is null ? "读取中…" : "目录读取失败：" + Shorten(d.Error, 30), tone = d.Error is null ? UiTones.Muted : UiTones.Error },
                    ["ra"] = "none",
                    ["menus"] = new Dictionary<string, object> { ["more"] = Array.Empty<object>() }
                });
                continue;
            }
            foreach (var s in doc.Services)
            {
                if (!Matches(s.Name, d.Name, d.Ip, s.ServerName)) continue;
                Mount? mount;
                lock (_lock) mount = _settings.Mounts.FirstOrDefault(m => m.Key == Mount.RemoteKey(d.Id, s.Id));
                string entry = RemoteEntryName(d, s);
                var inApps = AppsContaining(entry);
                var (statusText, tone, dot) = s switch
                {
                    { Running: false } => ("未运行" + (s.Error is null ? string.Empty : "：" + Shorten(s.Error, 24)), UiTones.Error, "error"),
                    { Access: CatalogAccess.Granted } => ((s.ToolCount is { } n ? $"{n} 工具" : "可使用") + (s.Sessions > 0 ? $" · {s.Sessions} 连接" : string.Empty), UiTones.Success, "success"),
                    { Access: CatalogAccess.Ask } => ("需对方同意", UiTones.Warning, "warning"),
                    _ => ("无权限", UiTones.Error, "error")
                };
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
                    ["ra"] = s.Access == CatalogAccess.Granted ? "granted" : s.Access == CatalogAccess.Ask ? "request" : "none",
                    ["menus"] = new Dictionary<string, object>
                    {
                        ["apps"] = AppsMenu(inApps),
                        ["more"] = RemoteMoreMenu(doc, s, mount)
                    }
                });
            }
            foreach (var c in doc.Clis.Where(c => !c.Published))
            {
                if (!Matches(c.DisplayName, c.Name, d.Name)) continue;
                list.Add(new Dictionary<string, object?>
                {
                    ["id"] = $"rc:{d.Id}/{c.Name}",
                    ["title"] = c.DisplayName + (c.Version.Length > 0 ? " " + c.Version : string.Empty),
                    ["subtitle"] = $"{d.Name} · 命令行工具 · 未发布",
                    ["dot"] = "muted",
                    ["status"] = new { text = doc.CanManage ? "可远程发布" : string.Empty, tone = UiTones.Muted },
                    ["ra"] = "none",
                    ["menus"] = new Dictionary<string, object>
                    {
                        ["more"] = doc.CanManage ? new object[] { new { id = "rpublish", label = "在该设备上发布" } } : [new { label = "需要对方授予管理权限", disabled = true }]
                    }
                });
            }
        }
        return list;
    }

    private static string KindLabel(string kind) => kind switch { "cli" => "命令行工具", "stdio" => "stdio", _ => "http" };

    private HashSet<string> AppsContaining(string entryName)
    {
        lock (_lock)
        {
            return _apps.Where(kv => kv.Value.Entries.Any(e => e.Name == entryName)).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        }
    }

    private static object[] RemoteMoreMenu(CatalogDocument doc, CatalogService s, Mount? mount)
    {
        var items = new List<object> { new { id = "tools", label = "查看工具", disabled = s.Tools is null } };
        if (s.Access == CatalogAccess.Granted)
        {
            items.Add(mount is null ? new { id = "mount", label = $"挂载到 127.0.0.1:{s.Port}" } : new { id = "unmount", label = "取消挂载" });
            items.Add(new { id = "copyurl", label = "复制地址到搜索框" });
        }
        if (doc.CanManage)
        {
            items.Add(new { separator = true });
            items.Add(new { id = "runpublish", label = "在该设备上停止发布" });
        }
        return [.. items];
    }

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
            if (!Matches(c.DisplayName, c.Name, c.Path)) continue;
            var s = services.FirstOrDefault(x => PathEquals(x.CliPath, c.Path));
            string text;
            string tone = UiTones.Muted;
            string dot = "muted";
            if (s is { Published: true })
            {
                var st = _gateway.StatusOf(s.Id);
                if (st is { Running: true })
                {
                    text = $"已发布 :{s.Port}" + (st.Sessions > 0 ? $" · {st.Sessions} 会话" : string.Empty);
                    tone = UiTones.Success;
                    dot = "success";
                }
                else
                {
                    text = "发布失败：" + (st?.Error ?? "未监听");
                    tone = UiTones.Error;
                    dot = "error";
                }
            }
            else
            {
                text = "未发布";
            }
            var more = new List<object>();
            if (s is not null) more.Add(new { id = "access", label = "访问设置" });
            more.Add(new { id = "tools", label = "查看工具" });
            more.Add(new { separator = true });
            more.Add(c.Custom ? new { id = "remove", label = "移除" } : new { id = "hide", label = "不再显示" });
            list.Add(new Dictionary<string, object?>
            {
                ["id"] = "c:" + c.Name,
                ["title"] = c.DisplayName + (c.Version.Length > 0 ? " " + c.Version : string.Empty),
                ["subtitle"] = c.Path,
                ["dot"] = dot,
                ["status"] = new { text, tone },
                ["pa"] = s is { Published: true } ? "unpublish" : "publish",
                ["menus"] = new Dictionary<string, object> { ["more"] = more }
            });
        }
        if (scanning && list.Count == 0)
        {
            list.Add(new Dictionary<string, object?> { ["id"] = "scan", ["title"] = "正在检测命令行工具…", ["dot"] = "muted", ["pa"] = "none" });
        }
        return list;
    }

    private List<object> GrantRows(string serviceId)
    {
        lock (_lock)
        {
            return _settings.Grants.Where(g => g.ServiceId == serviceId)
                .Select(g => (object)new { id = g.DeviceKey, title = g.DeviceName, subtitle = $"{g.GrantedAt:yyyy-MM-dd HH:mm} 同意", dot = "success" })
                .ToList();
        }
    }

    private List<object> SettingsInfo()
    {
        var info = new List<object>
        {
            new { label = "本机", value = SelfName },
            new { label = "设备 ID", value = _deviceId[..8] },
            new { label = "目录端口", value = _gateway.CatalogError is { } err ? $"{CatalogProtocol.Port}（{err}）" : CatalogProtocol.Port.ToString() }
        };
        return info;
    }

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

    private static List<string> StrList(JsonElement? v) =>
        v is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList() : [];

    private async Task CloseOverlayAsync()
    {
        _overlay = null;
        _edit = null;
        _accessServiceId = null;
        _toolsView = null;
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
            case "tab" when Str(ev.Value) is { } tab && tab != _tab:
                _tab = tab;
                _overlay = null;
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
                if (_tab == TabCli) Quietly.Fire(ScanClisAsync);
                Quietly.Fire(() => RefreshRemotesAsync(onlyChanged: false));
                await RefreshValuesAsync(force: true);
                return;
            case "btn_settings":
                _overlay = _overlay == "settings" ? null : "settings";
                await RebuildSchemaAsync();
                return;
            case "btn_audit":
                _overlay = _overlay == "audit" ? null : "audit";
                await RebuildSchemaAsync();
                return;
            case "audit_clear":
                lock (_lock) _audit.Clear();
                await RefreshValuesAsync(force: true);
                return;
            case "btn_add":
                if (_tab == TabCli)
                {
                    _overlay = _overlay == "addcli" ? null : "addcli";
                }
                else
                {
                    _edit = new EditState { IsNew = true, Kind = "http", Apps = ["claude"] };
                    _overlay = _overlay == "edit" ? null : "edit";
                }
                await RebuildSchemaAsync();
                return;
            case KeyRows when ev.RowId is { } rowId:
                await HandleRowAsync(ev.Action, rowId, Str(ev.Value));
                return;
        }
        if (ev.Key.StartsWith("ed_", StringComparison.Ordinal) && _edit is not null)
        {
            await HandleEditAsync(ev);
            return;
        }
        if (ev.Key.StartsWith("cli_", StringComparison.Ordinal))
        {
            await HandleAddCliAsync(ev);
            return;
        }
        if (ev.Key.StartsWith("ac_", StringComparison.Ordinal) && _accessServiceId is not null)
        {
            await HandleAccessAsync(ev);
            return;
        }
        switch (ev.Key)
        {
            case "st_managers":
                lock (_lock) _settings.Managers = StrList(ev.Value);
                SaveSettings();
                return;
            case "st_rescan":
                Quietly.Fire(ScanClisAsync);
                await NotifyAsync("正在重新检测命令行工具");
                return;
        }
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
                    var st = row.Service is null ? null : _gateway.StatusOf(row.Service.Id);
                    LocalService? s;
                    lock (_lock) s = _settings.Services.FirstOrDefault(x => x.Kind != ServiceKind.Cli && x.Name == row.Name);
                    st = s is null ? null : _gateway.StatusOf(s.Id);
                    await NotifyAsync(st is { Running: true } ? $"已发布 {row.Name} :{s!.Port}" : $"{row.Name} 发布失败：{st?.Error ?? "未监听"}",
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
                    case "access" when row.Service is not null:
                        _accessServiceId = row.Service.Id;
                        _overlay = "access";
                        await RebuildSchemaAsync();
                        return;
                    case "delete":
                        foreach (var app in row.Apps.ToList()) RemoveFromApp(app, row.Name);
                        lock (_lock)
                        {
                            if (row.Service is not null)
                            {
                                _settings.Services.RemoveAll(s => s.Id == row.Service.Id);
                                _settings.Grants.RemoveAll(g => g.ServiceId == row.Service.Id);
                            }
                        }
                        SaveSettings();
                        await SyncGatewayAsync();
                        await NotifyAsync(row.Apps.Count > 0 ? $"已删除 {row.Name}（原配置已备份为 .etbak）" : $"已删除 {row.Name}");
                        return;
                }
                return;
        }
    }

    private EditState EditFrom(LocalRow row)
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
            Apps = [.. row.Apps],
            Publish = row.Service?.Published ?? false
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
            case "ed_apps": e.Apps = StrList(ev.Value); return;
            case "ed_publish" when ev.Value is { ValueKind: JsonValueKind.True or JsonValueKind.False } b: e.Publish = b.GetBoolean(); return;
            case "ed_cancel":
                await CloseOverlayAsync();
                return;
            case "ed_save":
                await SaveEditAsync(e);
                return;
        }
    }

    private static IEnumerable<string> Lines(string text) =>
        text.Replace("\r", string.Empty).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);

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

        var existing = rows.FirstOrDefault(r => r.Name == e.Name);
        var before = existing?.Apps ?? new HashSet<string>();
        foreach (var app in e.Apps) WriteToApp(app, e.Name, def, "copy");
        foreach (var app in before.Where(a => !e.Apps.Contains(a))) RemoveFromApp(app, e.Name);

        lock (_lock)
        {
            var s = _settings.Services.FirstOrDefault(x => x.Kind != ServiceKind.Cli && x.Name == e.Name);
            if (s is null && (e.Publish || e.Apps.Count == 0))
            {
                s = new LocalService
                {
                    Id = ServiceIds.Unique(ServiceIds.FromName(e.Name), id => _settings.Services.Any(x => x.Id == id)),
                    Name = e.Name
                };
                _settings.Services.Add(s);
            }
            if (s is not null)
            {
                s.Definition = def.Clone();
                s.Kind = def.IsRemote ? ServiceKind.Http : ServiceKind.Stdio;
                if (!e.Publish) s.Published = false;
            }
        }
        string? publishError = null;
        if (e.Publish)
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

    private async Task HandleAddCliAsync(EventUiActionParams ev)
    {
        switch (ev.Key)
        {
            case "cli_path":
                _addCliPath = (Str(ev.Value) ?? string.Empty).Trim().Trim('"');
                return;
            case "cli_pick":
                var picked = await _host.PickFilesAsync(MenuId, "选择命令行工具", allowMultiple: false);
                if (picked.Length == 0) return;
                _addCliPath = picked[0];
                await RebuildSchemaAsync();
                return;
            case "cli_add":
                if (_addCliPath.Length == 0)
                {
                    await NotifyAsync("请填写可执行文件", UiNotifySeverities.Warning);
                    return;
                }
                var resolved = ProcessLauncher.Resolve(_addCliPath);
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
                _addCliPath = string.Empty;
                await CloseOverlayAsync();
                await ScanClisAsync();
                await NotifyAsync($"已添加 {Path.GetFileName(resolved)}", UiNotifySeverities.Success);
                return;
        }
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
                await NotifyAsync(st is { Running: true } ? $"已发布 {cli.DisplayName} :{s!.Port}" : $"发布失败：{st?.Error ?? "未监听"}",
                    st is { Running: true } ? UiNotifySeverities.Success : UiNotifySeverities.Error);
                return;
            case "unpublish" when s is not null:
                SetPublished(s.Id, false);
                await SyncGatewayAsync();
                await NotifyAsync($"已停止发布 {cli.DisplayName}");
                return;
            case "more":
                switch (menuItem)
                {
                    case "access" when s is not null:
                        _accessServiceId = s.Id;
                        _overlay = "access";
                        await RebuildSchemaAsync();
                        return;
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
                var reply = await CatalogClient.ManageAsync(device.Ip, _deviceId, SelfName, LocalBindFor(device), "publish", "cli:" + itemId, _cts.Token);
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
            case "request":
                await NotifyAsync($"已向 {device.Name} 申请使用 {service.Name}");
                _ = Task.Run(async () =>
                {
                    var reply = await CatalogClient.RequestAccessAsync(device.Ip, _deviceId, SelfName, LocalBindFor(device), service.Id, _cts.Token);
                    await NotifyAsync(reply.Ok ? $"{device.Name} 同意了 {service.Name}" : $"{service.Name}：{reply.Message}",
                        reply.Ok ? UiNotifySeverities.Success : UiNotifySeverities.Warning);
                    await RefreshRemotesAsync(onlyChanged: false);
                });
                return;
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
                        var reply = await CatalogClient.ManageAsync(device.Ip, _deviceId, SelfName, LocalBindFor(device), "unpublish", service.Id, _cts.Token);
                        await NotifyAsync(reply.Ok ? $"已在 {device.Name} 上停止发布 {service.Name}" : $"操作失败：{reply.Message}",
                            reply.Ok ? UiNotifySeverities.Success : UiNotifySeverities.Error);
                        await RefreshRemotesAsync(onlyChanged: false);
                        return;
                }
                return;
        }
    }

    private async Task HandleAccessAsync(EventUiActionParams ev)
    {
        var id = _accessServiceId!;
        switch (ev.Key)
        {
            case "ac_mode" when Str(ev.Value) is { } mode:
                lock (_lock)
                {
                    if (_settings.Services.FirstOrDefault(s => s.Id == id) is { } s) s.Access = AccessModes.Normalize(mode);
                }
                SaveSettings();
                await RebuildSchemaAsync();
                return;
            case "ac_devices":
                lock (_lock)
                {
                    if (_settings.Services.FirstOrDefault(s => s.Id == id) is { } s) s.AllowedDevices = StrList(ev.Value);
                }
                SaveSettings();
                return;
            case "ac_port" when ev.Value is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out int port) && port is > 0 and <= 65535:
                bool taken;
                lock (_lock) taken = port == CatalogProtocol.Port || _settings.Services.Any(s => s.Id != id && s.Published && s.Port == port);
                if (taken)
                {
                    await NotifyAsync("端口已被其他服务使用", UiNotifySeverities.Warning);
                    return;
                }
                lock (_lock)
                {
                    if (_settings.Services.FirstOrDefault(s => s.Id == id) is { } s) s.Port = port;
                }
                SaveSettings();
                await SyncGatewayAsync();
                return;
            case "ac_grants" when ev.Action == "revoke" && ev.RowId is { } key:
                lock (_lock) _settings.Grants.RemoveAll(g => g.ServiceId == id && g.DeviceKey == key);
                SaveSettings();
                await RefreshValuesAsync(force: true);
                return;
            case "ac_done":
                await CloseOverlayAsync();
                return;
        }
    }
}
