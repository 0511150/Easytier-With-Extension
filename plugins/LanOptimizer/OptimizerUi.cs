using System.Text.Json;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using LanOptimizer.Engine;

namespace LanOptimizer;

internal enum ActiveOverlay
{
    None,
    Firewall,
    Settings
}

/// <summary>
/// 联机优化插件声明式 UI 构建器：
/// - 标题栏（Layout="title"）：状态 chip「优化: x/x」+「游戏网络：XX 通过 YY 访问」+ 操作按钮 + 右对齐双网卡选择器；
/// - 主卡片分三个页签（Tabs）：
///   1. 「网络总览」：面向当前选中游戏网络（如 MC）的玩家连接 Dashboard（P2P 直连 / 中继节点 / 实时延迟图谱）；
///   2. 「优化项目」：4 张精简状态卡片（无副标题小字）+ 逐项优化与恢复列表；
///   3. 「网卡状态」：本机网卡与跃点流量拓扑图 + 网卡跃点与状态表。
/// </summary>
internal static class OptimizerUi
{
    public const string SectionToolbar = "toolbar";
    public const string SectionMain = "main_tabs";
    public const string SectionFirewall = "firewall_panel";
    public const string SectionSettings = "settings_panel";

    public const string TabDashboard = "dashboard";
    public const string TabHealth = "health";
    public const string TabAdapters = "adapters";

    public const string KeyChips = "status_chips";
    public const string KeyPrimaryAdapter = "primary_adapter";
    public const string KeyPrimaryPhysicalAdapter = "primary_physical_adapter";
    public const string KeyApplyAll = "apply_all";
    public const string KeyRestoreAll = "restore_all";
    public const string KeyRefresh = "refresh";
    public const string KeyOpenFirewall = "open_firewall";
    public const string KeyOpenSettings = "open_settings";

    public const string KeySettingPrimaryMetric = "setting_primary_metric";
    public const string KeySettingPhysicalMetric = "setting_physical_metric";
    public const string KeySettingSecondaryPhysicalMetric = "setting_secondary_physical_metric";
    public const string KeySettingOtherMetric = "setting_other_metric";
    public const string KeySettingIpv6 = "setting_ipv6";

    public const string KeyGameStats = "game_stats";
    public const string KeyGameCanvas = "game_canvas";
    public const string KeyHealthStats = "health_stats";
    public const string KeyTopologyCanvas = "topology_canvas";
    public const string KeyHealthList = "health_list";
    public const string KeyHealthTable = "health_table";
    public const string KeyAdaptersTable = "adapters_table";

    public const string KeyAddGameExe = "add_game_exe";
    public const string KeyManualGamePath = "manual_game_path";
    public const string KeyAddGameManual = "add_game_manual";
    public const string KeyGameRulesTable = "game_rules_table";

    public const string ActionRemoveGame = "remove_game";
    public const string ActionHealthFix = "fix";
    public const string ActionHealthRestore = "restore";

    public static UiPageSchema BuildSchema(
        SystemNetworkState state,
        AdapterInfo? primaryAdapter,
        OptimizerSettings settings,
        OptimizerSnapshot snapshot,
        ActiveOverlay overlay,
        bool busy,
        Func<string, bool> hasUiFeature,
        bool canPickFiles,
        AdapterInfo? primaryPhysicalAdapter = null,
        string activeTab = TabDashboard,
        IReadOnlyList<HostNetworkStatus>? networks = null,
        IReadOnlyList<HostPeerInfo>? peers = null)
    {
        bool useSectionHeader = hasUiFeature(UiFeatures.SectionHeader);
        bool useChips = hasUiFeature(UiFeatures.Chips);
        bool useItemList = hasUiFeature(UiFeatures.ItemList);
        bool useOverlay = hasUiFeature(UiFeatures.Overlay);
        bool useFill = hasUiFeature(UiFeatures.SectionFill);
        bool useTabs = hasUiFeature(UiFeatures.SectionTabs);
        bool useCanvas = hasUiFeature(UiFeatures.Canvas);

        var effectivePhysical = primaryPhysicalAdapter
            ?? AdapterClassifier.ResolvePrimaryPhysicalAdapter(state.Adapters, settings.PreferredPhysicalAdapterId);
        if (primaryAdapter is not null && effectivePhysical is not null &&
            primaryAdapter.InterfaceIndex == effectivePhysical.InterfaceIndex &&
            string.Equals(primaryAdapter.Id, effectivePhysical.Id, StringComparison.OrdinalIgnoreCase))
        {
            effectivePhysical = null;
        }

        var healthItems = AdapterClassifier.BuildHealthChecks(state, primaryAdapter, settings, effectivePhysical, snapshot);
        string resolvedTab = activeTab is TabDashboard or TabHealth or TabAdapters ? activeTab : TabDashboard;

        var selectedNetwork = GameDashboardBuilder.ResolveSelectedNetwork(networks ?? [], primaryAdapter);
        var remotePeers = GameDashboardBuilder.GetRemotePeers(peers ?? [], selectedNetwork);

        var sections = new List<UiSection>
        {
            BuildToolbarSection(state, primaryAdapter, effectivePhysical, healthItems, snapshot, busy, useSectionHeader, useChips),
            BuildMainTabbedSection(state, primaryAdapter, effectivePhysical, settings, healthItems, selectedNetwork, remotePeers, busy, useItemList, useFill, useTabs, useCanvas, resolvedTab)
        };

        if (overlay == ActiveOverlay.Firewall && state.Platform == "windows")
        {
            sections.Add(BuildFirewallSection(state, busy, useOverlay, canPickFiles));
        }
        else if (overlay == ActiveOverlay.Settings)
        {
            sections.Add(BuildSettingsSection(settings, busy, useOverlay));
        }

        return new UiPageSchema { Sections = sections };
    }

    private static UiSection BuildToolbarSection(
        SystemNetworkState state,
        AdapterInfo? primaryAdapter,
        AdapterInfo? primaryPhysicalAdapter,
        IReadOnlyList<HealthCheckItem> checks,
        OptimizerSnapshot snapshot,
        bool busy,
        bool useSectionHeader,
        bool useChips)
    {
        var items = new List<UiItem>();

        // 标题栏左侧状态：单个汇总 chip「优化: x/x」
        if (useChips)
        {
            int okCount = checks.Count(c => c.Tone == "success");
            int total = checks.Count;
            bool allOk = total > 0 && okCount == total;
            var pending = checks.Where(c => c.Tone != "success").Select(c => c.Title).ToList();
            string tip = allOk
                ? $"全部 {total} 项联机优化已就绪" + (snapshot.HasAnyChanges ? "（已保存还原快照）" : "")
                : $"待优化：{string.Join("、", pending)}";

            items.Add(new UiItem
            {
                Key = KeyChips,
                Type = "chips",
                Value = UiValues.Json(new[]
                {
                    new
                    {
                        text = $"优化: {okCount}/{total}",
                        severity = allOk ? "success" : "warning",
                        tip
                    }
                })
            });
        }

        // 靠左对齐（紧接「优化: x/x」右侧）：游戏网络：[MC ▼] 通过 [以太网 3 ▼] 访问
        // 下拉选项保持纯名称，不把前缀文字写进选项里
        var easyTierCandidates = state.Adapters
            .Where(a => a.Kind == AdapterKind.EasyTier && !AdapterClassifier.IsPrimaryBlacklisted(a))
            .ToList();
        var primaryPool = easyTierCandidates.Count > 0
            ? easyTierCandidates
            : state.Adapters.Where(a => !AdapterClassifier.IsPrimaryBlacklisted(a)).ToList();

        var adapterOptions = new List<UiSelectOption>();
        if (primaryPool.Count == 0)
        {
            adapterOptions.Add(UiValues.Option("未检测到网络", ""));
        }
        else
        {
            if (primaryAdapter is null)
                adapterOptions.Add(UiValues.Option("请选择", ""));
            adapterOptions.AddRange(primaryPool.Select(a => UiValues.Option(a.DisplayName, a.Id)));
        }

        items.Add(new UiItem
        {
            Key = "lbl_game_net",
            Type = "text",
            Column = "left",
            Label = "游戏网络："
        });

        items.Add(new UiItem
        {
            Key = KeyPrimaryAdapter,
            Type = "select",
            Column = "left",
            Label = "选择游戏网络",
            Placeholder = "联机网络",
            Value = UiValues.Json(primaryAdapter?.Id ?? ""),
            Options = adapterOptions,
            Disabled = busy || primaryPool.Count == 0
        });

        var physicalPool = state.Adapters
            .Where(a => a.Kind == AdapterKind.Physical && !AdapterClassifier.IsPrimaryBlacklisted(a))
            .ToList();
        bool showPhysicalPicker = physicalPool.Count > 0 &&
            !(physicalPool.Count == 1 && primaryAdapter is not null &&
              string.Equals(physicalPool[0].Id, primaryAdapter.Id, StringComparison.OrdinalIgnoreCase));
        if (showPhysicalPicker)
        {
            var physicalOptions = new List<UiSelectOption>();
            if (primaryPhysicalAdapter is null)
                physicalOptions.Add(UiValues.Option("请选择", ""));
            physicalOptions.AddRange(physicalPool.Select(a => UiValues.Option(a.Name, a.Id)));

            items.Add(new UiItem
            {
                Key = "lbl_via",
                Type = "text",
                Column = "left",
                Label = "通过"
            });

            items.Add(new UiItem
            {
                Key = KeyPrimaryPhysicalAdapter,
                Type = "select",
                Column = "left",
                Label = "选择出口物理网卡",
                Placeholder = "首选物理网卡",
                Value = UiValues.Json(primaryPhysicalAdapter?.Id ?? ""),
                Options = physicalOptions,
                Disabled = busy
            });

            items.Add(new UiItem
            {
                Key = "lbl_access",
                Type = "text",
                Column = "left",
                Label = "访问"
            });
        }

        bool needsPhysical = AdapterClassifier.NeedsPhysicalSelection(state.Adapters, primaryPhysicalAdapter);
        items.Add(new UiItem
        {
            Key = KeyApplyAll,
            Type = "button",
            Label = busy ? "处理中…" : "一键优化",
            Style = UiItemStyles.Accent,
            Disabled = busy || primaryAdapter is null || needsPhysical
        });

        items.Add(new UiItem
        {
            Key = KeyRestoreAll,
            Type = "button",
            Label = "一键还原",
            Danger = snapshot.HasAnyChanges,
            Style = snapshot.HasAnyChanges ? UiItemStyles.Danger : null,
            Disabled = busy || !snapshot.HasAnyChanges
        });

        if (state.Platform == "windows")
        {
            items.Add(new UiItem
            {
                Key = KeyOpenFirewall,
                Type = "button",
                Label = state.GameFirewallRules.Count > 0 ? $"游戏放行 ({state.GameFirewallRules.Count})" : "游戏放行",
                Disabled = busy
            });
        }

        items.Add(useSectionHeader
            ? new UiItem
            {
                Key = KeyOpenSettings,
                Type = "icon_button",
                Icon = UiIconNames.Settings,
                Label = "高级设置",
                Disabled = busy
            }
            : new UiItem
            {
                Key = KeyOpenSettings,
                Type = "button",
                Label = "设置",
                Disabled = busy
            });

        return new UiSection
        {
            Id = SectionToolbar,
            Layout = "title",
            Compact = true,
            Items = items
        };
    }

    private static UiSection BuildMainTabbedSection(
        SystemNetworkState state,
        AdapterInfo? primaryAdapter,
        AdapterInfo? primaryPhysicalAdapter,
        OptimizerSettings settings,
        IReadOnlyList<HealthCheckItem> checks,
        HostNetworkStatus? selectedNetwork,
        IReadOnlyList<HostPeerInfo> remotePeers,
        bool busy,
        bool useItemList,
        bool useFill,
        bool useTabs,
        bool useCanvas,
        string activeTab)
    {
        int pendingCount = checks.Count(c => c.Tone != "success");
        var items = new List<UiItem>();

        // --- Tab 1: 网络总览 (当前游戏网络的玩家连接 Dashboard) ---
        items.Add(new UiItem
        {
            Key = KeyGameStats,
            Tab = TabDashboard,
            Type = "stats",
            Value = UiValues.Json(GameDashboardBuilder.BuildGameStats(selectedNetwork, remotePeers, primaryAdapter, primaryPhysicalAdapter))
        });

        if (useCanvas)
        {
            items.Add(new UiItem
            {
                Key = KeyGameCanvas,
                Tab = TabDashboard,
                Type = "canvas",
                Value = UiValues.Json(GameDashboardBuilder.BuildCanvas(selectedNetwork, remotePeers, primaryAdapter, primaryPhysicalAdapter))
            });
        }

        // --- Tab 2: 优化项目 (精简汇总卡片无副标题小字 + 逐项优化/恢复列表) ---
        items.Add(new UiItem
        {
            Key = KeyHealthStats,
            Tab = TabHealth,
            Type = "stats",
            Value = UiValues.Json(BuildHealthStats(state, primaryAdapter, primaryPhysicalAdapter, settings))
        });
        items.Add(BuildHealthItem(checks, busy, useItemList, TabHealth));

        // --- Tab 3: 网卡状态 (本机网卡拓扑图 + 网卡跃点与状态表) ---
        if (useCanvas)
        {
            items.Add(new UiItem
            {
                Key = KeyTopologyCanvas,
                Tab = TabAdapters,
                Type = "canvas",
                Value = UiValues.Json(NetworkTopologyBuilder.BuildCanvas(state, primaryAdapter, primaryPhysicalAdapter, settings))
            });
        }
        items.Add(BuildAdaptersTableItem(state, primaryAdapter, primaryPhysicalAdapter, busy, TabAdapters));

        var section = new UiSection
        {
            Id = SectionMain,
            Fill = false,
            Items = items
        };

        if (useTabs)
        {
            section.Tabs =
            [
                new UiTab { Id = TabDashboard, Label = "网络总览", Badge = remotePeers.Count > 0 ? remotePeers.Count.ToString() : null },
                new UiTab { Id = TabHealth, Label = "优化项目", Badge = pendingCount > 0 ? pendingCount.ToString() : null },
                new UiTab { Id = TabAdapters, Label = "网卡状态", Badge = state.Adapters.Count > 0 ? state.Adapters.Count.ToString() : null }
            ];
            section.ActiveTab = activeTab;
        }
        else
        {
            section.Title = "联机优化";
        }

        return section;
    }

    private static List<object> BuildHealthStats(
        SystemNetworkState state,
        AdapterInfo? primary,
        AdapterInfo? primaryPhys,
        OptimizerSettings settings)
    {
        bool metricOk = AdapterClassifier.IsMetricOptimized(state.Adapters, primary, primaryPhys, settings);
        bool privOk = primary is not null &&
                      string.Equals(primary.NetworkCategory, "Private", StringComparison.OrdinalIgnoreCase) &&
                      (!state.SmbBlockSupported || state.SmbBlockedOnEasyTier);
        bool routeOk = !state.BroadcastRoutes.Supported ||
                       (state.BroadcastRoutes.BroadcastMatchesPrimary && state.BroadcastRoutes.MulticastMatchesPrimary);

        var proxyTuns = state.Adapters.Where(a => a.IsUp && AdapterClassifier.IsPrimaryBlacklisted(a)).ToList();

        return
        [
            new
            {
                label = "联机网络",
                value = primary?.DisplayName ?? "待选择",
                severity = primary is not null && metricOk && privOk ? "success" : "warning"
            },
            new
            {
                label = "首选物理出口",
                value = primaryPhys?.Name ?? "待选择",
                severity = primaryPhys is not null ? "info" : "warning"
            },
            new
            {
                label = "广播 / 组播路由",
                value = routeOk ? "已定向主通道" : "未绑定",
                severity = routeOk && state.Discovery.IsHealthy ? "success" : "warning"
            },
            new
            {
                label = "代理 TUN 共存",
                value = proxyTuns.Count > 0 ? string.Join(" / ", proxyTuns.Take(2).Select(p => p.Name)) : "无冲突",
                severity = "success"
            }
        ];
    }

    private static UiItem BuildHealthItem(IReadOnlyList<HealthCheckItem> checks, bool busy, bool useItemList, string tabId)
    {
        if (useItemList)
        {
            var rows = checks.Select(c => new Dictionary<string, object?>
            {
                ["id"] = c.Id,
                ["title"] = c.Title,
                ["subtitle"] = c.Subtitle,
                ["dot"] = c.Tone,
                ["status"] = new { text = c.StatusText, tone = c.Tone },
                ["has_action"] = !string.IsNullOrEmpty(c.ActionId) ? "true" : "false",
                ["has_restore"] = c.CanRestore ? "true" : "false"
            }).ToList();

            return new UiItem
            {
                Key = KeyHealthList,
                Tab = tabId,
                Type = "item_list",
                Placeholder = "正在检测本机联机环境…",
                Value = UiValues.Json(rows),
                RowActions =
                [
                    new UiRowAction
                    {
                        Id = ActionHealthFix,
                        Label = "优化",
                        WhenKey = "has_action",
                        WhenEquals = UiValues.Json("true")
                    },
                    new UiRowAction
                    {
                        Id = ActionHealthRestore,
                        Label = "恢复",
                        WhenKey = "has_restore",
                        WhenEquals = UiValues.Json("true")
                    }
                ],
                Disabled = busy
            };
        }

        var tableRows = checks.Select(c => new Dictionary<string, JsonElement>
        {
            ["row_id"] = UiValues.Json(c.Id),
            ["item"] = UiValues.Json(c.Title),
            ["status"] = UiValues.Json(c.StatusText),
            ["detail"] = UiValues.Json(c.Subtitle),
            ["has_action"] = UiValues.Json(!string.IsNullOrEmpty(c.ActionId) ? "true" : "false"),
            ["has_restore"] = UiValues.Json(c.CanRestore ? "true" : "false")
        }).ToList();

        return new UiItem
        {
            Key = KeyHealthTable,
            Tab = tabId,
            Type = "table",
            Columns =
            [
                new UiTableColumn { Key = "item", Label = "检查项" },
                new UiTableColumn { Key = "status", Label = "状态" },
                new UiTableColumn { Key = "detail", Label = "说明" }
            ],
            Rows = tableRows,
            RowActions =
            [
                new UiRowAction
                {
                    Id = ActionHealthFix,
                    Label = "优化",
                    WhenKey = "has_action",
                    WhenEquals = UiValues.Json("true")
                },
                new UiRowAction
                {
                    Id = ActionHealthRestore,
                    Label = "恢复",
                    WhenKey = "has_restore",
                    WhenEquals = UiValues.Json("true")
                }
            ],
            Disabled = busy
        };
    }

    private static UiItem BuildAdaptersTableItem(
        SystemNetworkState state,
        AdapterInfo? primaryAdapter,
        AdapterInfo? primaryPhysicalAdapter,
        bool busy,
        string tabId)
    {
        var rows = state.Adapters.Select(a =>
        {
            bool isPrimary = primaryAdapter is not null &&
                             string.Equals(a.Id, primaryAdapter.Id, StringComparison.OrdinalIgnoreCase);
            bool isPrimaryPhysical = primaryPhysicalAdapter is not null &&
                                     string.Equals(a.Id, primaryPhysicalAdapter.Id, StringComparison.OrdinalIgnoreCase);

            string nameText = isPrimary
                ? $"★ {a.DisplayName}"
                : isPrimaryPhysical
                    ? $"◆ {a.DisplayName}"
                    : a.DisplayName;

            string kindText = a.Kind switch
            {
                AdapterKind.ConflictVirtual when !string.IsNullOrWhiteSpace(a.ConflictReason) => $"⚠ {a.ConflictReason}",
                AdapterKind.Physical => a.IsWireless ? "物理网卡 (无线)" : "物理网卡 (有线)",
                _ => a.KindLabel
            };

            string metricText = a.Ipv4Metric.HasValue
                ? $"{a.Ipv4Metric}" + (a.Ipv4AutomaticMetric == true ? " (自动)" : a.Ipv4AutomaticMetric == false ? " (手动)" : "")
                : "-";

            string catText = a.NetworkCategory switch
            {
                "Private" => "专用",
                "Public" => "公用",
                "DomainAuthenticated" => "域",
                _ => a.IsUp ? "已连接" : "已断开"
            };

            return new Dictionary<string, JsonElement>
            {
                ["row_id"] = UiValues.Json(a.Id),
                ["name"] = UiValues.Json(nameText),
                ["kind"] = UiValues.Json(kindText),
                ["ipv4"] = UiValues.Json(a.PrimaryIpv4),
                ["metric"] = UiValues.Json(metricText),
                ["category"] = UiValues.Json(catText)
            };
        }).ToList();

        return new UiItem
        {
            Key = KeyAdaptersTable,
            Tab = tabId,
            Type = "table",
            Placeholder = "未检测到网络适配器",
            Columns =
            [
                new UiTableColumn { Key = "name", Label = "网卡名称" },
                new UiTableColumn { Key = "kind", Label = "类型" },
                new UiTableColumn { Key = "ipv4", Label = "IPv4 地址" },
                new UiTableColumn { Key = "metric", Label = "IPv4 跃点" },
                new UiTableColumn { Key = "category", Label = "网络状态" }
            ],
            Rows = rows,
            Disabled = busy
        };
    }

    private static UiSection BuildFirewallSection(SystemNetworkState state, bool busy, bool useOverlay, bool canPickFiles)
    {
        var items = new List<UiItem>();

        if (canPickFiles)
        {
            items.Add(new UiItem
            {
                Key = KeyAddGameExe,
                Type = "button",
                Label = "选择游戏程序 (.exe) 放行",
                Icon = UiIconNames.Plus,
                Style = UiItemStyles.Accent,
                Disabled = busy
            });
        }
        else
        {
            items.Add(new UiItem
            {
                Key = KeyManualGamePath,
                Type = "input",
                Label = "游戏程序路径",
                Placeholder = @"例如 C:\Games\MyGame\game.exe",
                Disabled = busy
            });
            items.Add(new UiItem
            {
                Key = KeyAddGameManual,
                Type = "button",
                Label = "添加到防火墙放行",
                Style = UiItemStyles.Accent,
                Disabled = busy
            });
        }

        var rows = state.GameFirewallRules.Select(r => new Dictionary<string, JsonElement>
        {
            ["row_id"] = UiValues.Json(r.RuleName),
            ["name"] = UiValues.Json(r.DisplayName),
            ["program"] = UiValues.Json(r.ProgramPath)
        }).ToList();

        items.Add(new UiItem
        {
            Key = KeyGameRulesTable,
            Type = "table",
            Placeholder = "暂未添加游戏放行规则，点击上方按钮选择游戏 .exe",
            Columns =
            [
                new UiTableColumn { Key = "name", Label = "规则名称" },
                new UiTableColumn { Key = "program", Label = "程序路径" }
            ],
            Rows = rows,
            RowActions =
            [
                new UiRowAction { Id = ActionRemoveGame, Label = "移除" }
            ],
            Disabled = busy
        });

        return new UiSection
        {
            Id = SectionFirewall,
            Title = "游戏防火墙放行",
            Overlay = useOverlay ? KeyOpenFirewall : null,
            Items = items
        };
    }

    private static UiSection BuildSettingsSection(OptimizerSettings settings, bool busy, bool useOverlay)
    {
        return new UiSection
        {
            Id = SectionSettings,
            Title = "跃点与高级设置",
            Overlay = useOverlay ? KeyOpenSettings : null,
            Items =
            [
                new UiItem
                {
                    Key = KeySettingPrimaryMetric,
                    Type = "number",
                    Label = "联机虚拟网卡跃点",
                    Subtitle = "越低优先级越高（默认 1）",
                    Min = 1,
                    Max = 20,
                    Step = 1,
                    Value = UiValues.Json(settings.PrimaryMetric),
                    Disabled = busy
                },
                new UiItem
                {
                    Key = KeySettingPhysicalMetric,
                    Type = "number",
                    Label = "首选物理网卡跃点",
                    Subtitle = "默认 50，高于联机虚拟网卡、低于备用物理网卡",
                    Min = 10,
                    Max = 150,
                    Step = 5,
                    Value = UiValues.Json(settings.PhysicalMetric),
                    Disabled = busy
                },
                new UiItem
                {
                    Key = KeySettingSecondaryPhysicalMetric,
                    Type = "number",
                    Label = "备用物理网卡跃点",
                    Subtitle = "默认 100，用于未选中的备用有线/无线网卡",
                    Min = 20,
                    Max = 500,
                    Step = 10,
                    Value = UiValues.Json(settings.SecondaryPhysicalMetric),
                    Disabled = busy
                },
                new UiItem
                {
                    Key = KeySettingOtherMetric,
                    Type = "number",
                    Label = "其他虚拟网卡跃点",
                    Subtitle = "默认 200，用于未选中的 EasyTier 及其他虚拟网卡（不改代理 TUN）",
                    Min = 50,
                    Max = 9999,
                    Step = 10,
                    Value = UiValues.Json(settings.OtherMetric),
                    Disabled = busy
                },
                new UiItem
                {
                    Key = KeySettingIpv6,
                    Type = "switch",
                    Label = "同步优化 IPv6 跃点",
                    Subtitle = "防止支持 IPv6 的游戏按 IPv6 跃点选错网卡",
                    Value = UiValues.Json(settings.OptimizeIpv6Metric),
                    Disabled = busy
                }
            ]
        };
    }
}
