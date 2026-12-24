using System.Text.Json;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using LanOptimizer.Engine;

namespace LanOptimizer;

internal enum ActiveOverlay
{
    None,
    Firewall
}

/// <summary>
/// 联机优化插件声明式 UI 构建器：
/// - 标题栏（Layout="title"）：单个汇总状态 chip「优化 (x/x)」 + 双网卡选择器 + 一键优化 / 一键还原 / 游戏放行 / 刷新；
/// - 主卡片分三个页签（Tabs）：「网络总览（拓扑地图 Dashboard）」「联机体检（逐项优化与恢复）」「网卡状态（跃点与状态表）」。
/// </summary>
internal static class OptimizerUi
{
    public const string SectionToolbar = "toolbar";
    public const string SectionMain = "main_tabs";
    public const string SectionFirewall = "firewall_panel";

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

    public const string KeyDashboardStats = "dashboard_stats";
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
        string activeTab = TabDashboard)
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

        var sections = new List<UiSection>
        {
            BuildToolbarSection(state, primaryAdapter, effectivePhysical, healthItems, snapshot, busy, useSectionHeader, useChips),
            BuildMainTabbedSection(state, primaryAdapter, effectivePhysical, settings, healthItems, busy, useItemList, useFill, useTabs, useCanvas, resolvedTab)
        };

        if (overlay == ActiveOverlay.Firewall && state.Platform == "windows")
        {
            sections.Add(BuildFirewallSection(state, busy, useOverlay, canPickFiles));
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

        // 标题栏状态：精简 chip「优化: x/x」 + 当前游戏网络路径「游戏网络：MC 通过 以太网 3 访问」
        if (useChips)
        {
            int okCount = checks.Count(c => c.Tone == "success");
            int total = checks.Count;
            bool allOk = total > 0 && okCount == total;
            var pending = checks.Where(c => c.Tone != "success").Select(c => c.Title).ToList();
            string tip = allOk
                ? $"全部 {total} 项联机优化已就绪" + (snapshot.HasAnyChanges ? "（已保存还原快照）" : "")
                : $"待优化：{string.Join("、", pending)}";

            var chipList = new List<object>
            {
                new
                {
                    text = $"优化: {okCount}/{total}",
                    severity = allOk ? "success" : "warning",
                    tip
                }
            };

            if (primaryAdapter is not null && primaryPhysicalAdapter is not null)
            {
                chipList.Add(new
                {
                    text = $"游戏网络：{primaryAdapter.DisplayName} 通过 {primaryPhysicalAdapter.Name} 访问",
                    severity = "info",
                    tip = $"联机虚拟网卡：{primaryAdapter.DisplayName}（跃点 {primaryAdapter.Ipv4Metric?.ToString() ?? "-"}）→ 首选物理出口：{primaryPhysicalAdapter.Name}（跃点 {primaryPhysicalAdapter.Ipv4Metric?.ToString() ?? "-"}）"
                });
            }
            else if (primaryAdapter is not null)
            {
                chipList.Add(new
                {
                    text = $"游戏网络：{primaryAdapter.DisplayName}",
                    severity = "info",
                    tip = $"当前联机网络：{primaryAdapter.DisplayName}"
                });
            }

            items.Add(new UiItem
            {
                Key = KeyChips,
                Type = "chips",
                Value = UiValues.Json(chipList)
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
                Key = KeyRefresh,
                Type = "icon_button",
                Icon = UiIconNames.Refresh,
                Label = "刷新状态",
                Disabled = busy
            }
            : new UiItem
            {
                Key = KeyRefresh,
                Type = "button",
                Label = "刷新",
                Disabled = busy
            });

        // 网卡选择器靠右排列（紧贴顶栏最右侧）
        var easyTierCandidates = state.Adapters
            .Where(a => a.Kind == AdapterKind.EasyTier && !AdapterClassifier.IsPrimaryBlacklisted(a))
            .ToList();
        var primaryPool = easyTierCandidates.Count > 0
            ? easyTierCandidates
            : state.Adapters.Where(a => !AdapterClassifier.IsPrimaryBlacklisted(a)).ToList();

        var adapterOptions = new List<UiSelectOption>();
        if (primaryPool.Count == 0)
        {
            adapterOptions.Add(UiValues.Option("未检测到 EasyTier 网络", ""));
        }
        else
        {
            if (primaryAdapter is null)
                adapterOptions.Add(UiValues.Option("请选择联机网络", ""));
            adapterOptions.AddRange(primaryPool.Select(a => UiValues.Option(a.DisplayName, a.Id)));
        }

        items.Add(new UiItem
        {
            Key = KeyPrimaryAdapter,
            Type = "select",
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
                physicalOptions.Add(UiValues.Option("请选择物理网卡", ""));
            physicalOptions.AddRange(physicalPool.Select(a => UiValues.Option(a.Name, a.Id)));

            items.Add(new UiItem
            {
                Key = KeyPrimaryPhysicalAdapter,
                Type = "select",
                Label = "选择出口物理网卡",
                Placeholder = "首选物理网卡",
                Value = UiValues.Json(primaryPhysicalAdapter?.Id ?? ""),
                Options = physicalOptions,
                Disabled = busy
            });
        }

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
        bool busy,
        bool useItemList,
        bool useFill,
        bool useTabs,
        bool useCanvas,
        string activeTab)
    {
        int pendingCount = checks.Count(c => c.Tone != "success");
        var items = new List<UiItem>();

        // --- Tab 1: 网络总览 (Dashboard + 拓扑地图) ---
        items.Add(new UiItem
        {
            Key = KeyDashboardStats,
            Tab = TabDashboard,
            Type = "stats",
            Value = UiValues.Json(BuildDashboardStats(state, primaryAdapter, primaryPhysicalAdapter, settings))
        });

        if (useCanvas)
        {
            items.Add(new UiItem
            {
                Key = KeyTopologyCanvas,
                Tab = TabDashboard,
                Type = "canvas",
                Value = UiValues.Json(NetworkTopologyBuilder.BuildCanvas(state, primaryAdapter, primaryPhysicalAdapter, settings))
            });
        }

        // --- Tab 2: 联机体检 ---
        items.Add(BuildHealthItem(checks, busy, useItemList, TabHealth));

        // --- Tab 3: 网卡状态 ---
        items.Add(BuildAdaptersTableItem(state, primaryAdapter, primaryPhysicalAdapter, busy, TabAdapters));

        var section = new UiSection
        {
            Id = SectionMain,
            Fill = useFill,
            Items = items
        };

        if (useTabs)
        {
            section.Tabs =
            [
                new UiTab { Id = TabDashboard, Label = "网络总览" },
                new UiTab { Id = TabHealth, Label = "联机体检", Badge = pendingCount > 0 ? pendingCount.ToString() : null },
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

    private static List<object> BuildDashboardStats(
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
                sub = primary is null
                    ? "请在标题栏选择联机网络"
                    : $"{primary.PrimaryIpv4} · 跃点 {primary.Ipv4Metric?.ToString() ?? "-"}" + (privOk ? " · 专用已隔离" : ""),
                severity = primary is not null && metricOk && privOk ? "success" : "warning"
            },
            new
            {
                label = "首选物理出口",
                value = primaryPhys?.Name ?? "待选择",
                sub = primaryPhys is null
                    ? "请在标题栏选择物理网卡"
                    : $"{(primaryPhys.IsWireless ? "无线" : "有线")} · {primaryPhys.PrimaryIpv4} · 跃点 {primaryPhys.Ipv4Metric?.ToString() ?? "-"}",
                severity = primaryPhys is not null ? "info" : "warning"
            },
            new
            {
                label = "广播 / 组播路由",
                value = routeOk ? "已定向主通道" : "未绑定",
                sub = state.Discovery.IsHealthy ? "网络发现与 Ping 正常" : "网络发现 / Ping 需修复",
                severity = routeOk && state.Discovery.IsHealthy ? "success" : "warning"
            },
            new
            {
                label = "代理 TUN 共存",
                value = proxyTuns.Count > 0 ? string.Join(" / ", proxyTuns.Take(2).Select(p => p.Name)) : "无冲突",
                sub = proxyTuns.Count > 0 ? "已保留原跃点 · 互不干扰" : "未检测到代理 TUN 网卡",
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
}
