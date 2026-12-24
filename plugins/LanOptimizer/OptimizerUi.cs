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

/// <summary>联机优化插件的声明式 UI 构建器（支持新主程序浮层/标签/紧凑列表，并自动降级兼容旧主程序）。</summary>
internal static class OptimizerUi
{
    public const string SectionToolbar = "toolbar";
    public const string SectionHealth = "health";
    public const string SectionAdapters = "adapters";
    public const string SectionFirewall = "firewall_panel";

    public const string KeyChips = "status_chips";
    public const string KeyStatusSummary = "status_summary";
    public const string KeyPrimaryAdapter = "primary_adapter";
    public const string KeyPrimaryPhysicalAdapter = "primary_physical_adapter";
    public const string KeyApplyAll = "apply_all";
    public const string KeyRestoreAll = "restore_all";
    public const string KeyRefresh = "refresh";
    public const string KeyOpenFirewall = "open_firewall";
    public const string KeyToggleHealthDetails = "toggle_health_details";

    public const string KeyHealthSummary = "health_summary";
    public const string KeyHealthList = "health_list";
    public const string KeyHealthTable = "health_table";
    public const string KeyAdaptersTable = "adapters_table";
    public const string KeyAdapterCountBadge = "adapter_count_badge";

    public const string KeyAddGameExe = "add_game_exe";
    public const string KeyManualGamePath = "manual_game_path";
    public const string KeyAddGameManual = "add_game_manual";
    public const string KeyGameRulesTable = "game_rules_table";

    public const string ActionSetPrimary = "set_primary";
    public const string ActionSetPrimaryPhysical = "set_primary_physical";
    public const string ActionRemoveGame = "remove_game";
    public const string ActionHealthFix = "fix";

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
        bool healthExpanded = false)
    {
        bool useSectionHeader = hasUiFeature(UiFeatures.SectionHeader);
        bool useChips = hasUiFeature(UiFeatures.Chips);
        bool useItemList = hasUiFeature(UiFeatures.ItemList);
        bool useOverlay = hasUiFeature(UiFeatures.Overlay);
        bool useFill = hasUiFeature(UiFeatures.SectionFill);

        var effectivePhysical = primaryPhysicalAdapter
            ?? AdapterClassifier.ResolvePrimaryPhysicalAdapter(state.Adapters, settings.PreferredPhysicalAdapterId);
        if (primaryAdapter is not null && effectivePhysical is not null &&
            primaryAdapter.InterfaceIndex == effectivePhysical.InterfaceIndex &&
            string.Equals(primaryAdapter.Id, effectivePhysical.Id, StringComparison.OrdinalIgnoreCase))
        {
            effectivePhysical = null;
        }

        var healthItems = AdapterClassifier.BuildHealthChecks(state, primaryAdapter, settings, effectivePhysical);

        var sections = new List<UiSection>
        {
            BuildToolbarSection(state, primaryAdapter, effectivePhysical, settings, snapshot, busy, useSectionHeader),
            BuildHealthSection(state, primaryAdapter, effectivePhysical, settings, snapshot, healthItems, busy, useItemList, useSectionHeader, useChips, healthExpanded),
            BuildAdaptersSection(state, primaryAdapter, effectivePhysical, snapshot, busy, useSectionHeader, useFill)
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
        OptimizerSettings settings,
        OptimizerSnapshot snapshot,
        bool busy,
        bool useSectionHeader)
    {
        var items = new List<UiItem>();

        // 1. 联机虚拟网卡下拉框（直接显示 EasyTier 备注网络名；2 个及以上且未选时显示提示项，不自动选择）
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
            Label = "",
            Placeholder = "联机网络",
            Value = UiValues.Json(primaryAdapter?.Id ?? ""),
            Options = adapterOptions,
            Disabled = busy || primaryPool.Count == 0
        });

        // 2. 首选物理网卡下拉框（直接显示网卡名；2 张及以上且未选时显示提示项，不自动选择）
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
                Label = "",
                Placeholder = "首选物理网卡",
                Value = UiValues.Json(primaryPhysicalAdapter?.Id ?? ""),
                Options = physicalOptions,
                Disabled = busy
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
                Label = "刷新联机体检",
                Disabled = busy
            }
            : new UiItem
            {
                Key = KeyRefresh,
                Type = "button",
                Label = "刷新",
                Disabled = busy
            });

        // Layout = "title"：主程序直接把操作控件放进窗口标题栏那一行，零垂直占位
        return new UiSection
        {
            Id = SectionToolbar,
            Layout = "title",
            Compact = true,
            Items = items
        };
    }

    private static UiSection BuildHealthSection(
        SystemNetworkState state,
        AdapterInfo? primaryAdapter,
        AdapterInfo? primaryPhysicalAdapter,
        OptimizerSettings settings,
        OptimizerSnapshot snapshot,
        IReadOnlyList<HealthCheckItem> checks,
        bool busy,
        bool useItemList,
        bool useSectionHeader,
        bool useChips,
        bool expanded)
    {
        int okCount = checks.Count(c => c.Tone == "success");
        var pending = checks.Where(c => c.Tone != "success").ToList();

        var headerItems = new List<UiItem>();
        if (useChips)
        {
            headerItems.Add(new UiItem
            {
                Key = KeyChips,
                Type = "chips",
                Value = UiValues.Json(BuildStatusChips(state, primaryAdapter, primaryPhysicalAdapter, settings, snapshot))
            });
        }
        var toggleBtn = new UiItem
        {
            Key = KeyToggleHealthDetails,
            Type = "button",
            Label = expanded ? "收起详情" : $"展开详情 ({okCount}/{checks.Count})",
            Disabled = busy
        };
        headerItems.Add(toggleBtn);

        if (!expanded)
        {
            string summary = pending.Count == 0
                ? $"全部 {checks.Count} 项联机优化已就绪"
                : $"有 {pending.Count} 项待优化：{string.Join("、", pending.Select(p => p.Title))}";

            var collapsed = new UiSection
            {
                Id = SectionHealth,
                Title = "联机体检",
                Compact = true,
                Items = useSectionHeader
                    ? []
                    :
                    [
                        new UiItem
                        {
                            Key = KeyHealthSummary,
                            Type = "status",
                            Value = UiValues.Json(summary)
                        },
                        toggleBtn
                    ]
            };
            if (useSectionHeader)
                collapsed.HeaderItems = headerItems;
            return collapsed;
        }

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
                ["action_label"] = c.ActionLabel ?? ""
            }).ToList();

            var sec = new UiSection
            {
                Id = SectionHealth,
                Title = "联机体检",
                Items =
                [
                    new UiItem
                    {
                        Key = KeyHealthList,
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
                            }
                        ],
                        Disabled = busy
                    }
                ]
            };
            if (useSectionHeader)
                sec.HeaderItems = headerItems;
            else
                sec.Items.Insert(0, toggleBtn);
            return sec;
        }

        // 旧主程序降级为表格
        var tableRows = checks.Select(c => new Dictionary<string, JsonElement>
        {
            ["row_id"] = UiValues.Json(c.Id),
            ["item"] = UiValues.Json(c.Title),
            ["status"] = UiValues.Json(c.StatusText),
            ["detail"] = UiValues.Json(c.Subtitle),
            ["has_action"] = UiValues.Json(!string.IsNullOrEmpty(c.ActionId) ? "true" : "false")
        }).ToList();

        var tableSec = new UiSection
        {
            Id = SectionHealth,
            Title = "联机体检",
            Items =
            [
                new UiItem
                {
                    Key = KeyHealthTable,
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
                        }
                    ],
                    Disabled = busy
                }
            ]
        };
        if (useSectionHeader)
            tableSec.HeaderItems = headerItems;
        else
            tableSec.Items.Insert(0, toggleBtn);
        return tableSec;
    }

    private static UiSection BuildAdaptersSection(
        SystemNetworkState state,
        AdapterInfo? primaryAdapter,
        AdapterInfo? primaryPhysicalAdapter,
        OptimizerSnapshot snapshot,
        bool busy,
        bool useSectionHeader,
        bool useFill)
    {
        bool hasEasyTier = state.Adapters.Any(a => a.Kind == AdapterKind.EasyTier);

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
                AdapterKind.Physical => a.IsWireless ? "物理网卡 (Wi-Fi)" : "物理网卡 (有线)",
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

            bool isBlacklisted = AdapterClassifier.IsPrimaryBlacklisted(a);
            bool canSelectPrimary = !isPrimary && !isBlacklisted && (a.Kind == AdapterKind.EasyTier || !hasEasyTier);
            bool canSelectPhysical = !isPrimaryPhysical && !isPrimary && !isBlacklisted && a.Kind == AdapterKind.Physical;

            return new Dictionary<string, JsonElement>
            {
                ["row_id"] = UiValues.Json(a.Id),
                ["name"] = UiValues.Json(nameText),
                ["kind"] = UiValues.Json(kindText),
                ["ipv4"] = UiValues.Json(a.PrimaryIpv4),
                ["metric"] = UiValues.Json(metricText),
                ["category"] = UiValues.Json(catText),
                ["can_select"] = UiValues.Json(canSelectPrimary ? "true" : "false"),
                ["can_select_physical"] = UiValues.Json(canSelectPhysical ? "true" : "false")
            };
        }).ToList();

        var section = new UiSection
        {
            Id = SectionAdapters,
            Title = "网卡跃点与状态",
            Fill = useFill,
            Items =
            [
                new UiItem
                {
                    Key = KeyAdaptersTable,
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
                    RowActions =
                    [
                        new UiRowAction
                        {
                            Id = ActionSetPrimary,
                            Label = "设为联机网卡",
                            WhenKey = "can_select",
                            WhenEquals = UiValues.Json("true")
                        },
                        new UiRowAction
                        {
                            Id = ActionSetPrimaryPhysical,
                            Label = "设为首选物理",
                            WhenKey = "can_select_physical",
                            WhenEquals = UiValues.Json("true")
                        }
                    ],
                    Disabled = busy
                }
            ]
        };

        if (useSectionHeader)
        {
            string badgeText = snapshot.HasAnyChanges ? $"共 {state.Adapters.Count} 张 · 已保存还原快照" : $"共 {state.Adapters.Count} 张网卡";
            section.HeaderItems =
            [
                new UiItem
                {
                    Key = KeyAdapterCountBadge,
                    Type = "badge",
                    Severity = snapshot.HasAnyChanges ? "success" : "info",
                    Value = UiValues.Json(badgeText)
                }
            ];
        }

        return section;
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

    private static List<object> BuildStatusChips(
        SystemNetworkState state,
        AdapterInfo? primaryAdapter,
        AdapterInfo? primaryPhysicalAdapter,
        OptimizerSettings settings,
        OptimizerSnapshot snapshot)
    {
        var chips = new List<object>();

        bool metricOk = AdapterClassifier.IsMetricOptimized(state.Adapters, primaryAdapter, primaryPhysicalAdapter, settings);
        string physTip = primaryPhysicalAdapter is not null ? $" · 首选物理：{primaryPhysicalAdapter.Name}" : "";
        chips.Add(new
        {
            text = metricOk ? $"跃点已优化 (#{primaryAdapter?.Ipv4Metric})" : "跃点待优化",
            severity = metricOk ? "success" : "warning",
            tip = primaryAdapter is null ? "未检测到联机网卡" : $"联机网络：{primaryAdapter.DisplayName}{physTip}"
        });

        if (state.Platform == "windows")
        {
            bool isPriv = string.Equals(primaryAdapter?.NetworkCategory, "Private", StringComparison.OrdinalIgnoreCase);
            bool needSmb = state.SmbBlockSupported &&
                           (primaryAdapter?.Kind == AdapterKind.EasyTier ||
                            state.Adapters.Any(a => a.Kind == AdapterKind.EasyTier));
            bool privAndIsolated = isPriv && (!needSmb || state.SmbBlockedOnEasyTier);
            chips.Add(new
            {
                text = privAndIsolated ? "专用 · 已隔离" : (isPriv ? "未隔离共享" : "公用网络"),
                severity = privAndIsolated ? "success" : "warning",
                tip = privAndIsolated
                    ? "已设为专用网络并仅对 EasyTier 拦截文件/打印机共享"
                    : isPriv
                        ? "已为专用网络（可能由主程序信任网络开启），但尚未拦截虚拟网文件/打印机共享"
                        : "建议切换为专用网络并自动拦截虚拟网文件/打印机共享"
            });

            chips.Add(new
            {
                text = state.Discovery.IsHealthy ? "网络发现正常" : "网络发现需修复",
                severity = state.Discovery.IsHealthy ? "success" : "warning",
                tip = "包含 FDResPub / SSDP 服务、网络发现防火墙组与 ICMPv4 Ping"
            });
        }

        var nonProxyConflicts = state.Adapters
            .Where(a => a.Kind == AdapterKind.ConflictVirtual && a.IsUp && !AdapterClassifier.IsPrimaryBlacklisted(a))
            .ToList();
        if (nonProxyConflicts.Count > 0)
        {
            bool raised = nonProxyConflicts.All(c => c.Ipv4Metric is int m && m >= settings.OtherMetric);
            if (!raised)
            {
                chips.Add(new
                {
                    text = $"{nonProxyConflicts.Count} 个冲突网卡",
                    severity = "warning",
                    tip = "检测到活跃虚拟网卡（如 VMware/VPN），建议调高跃点"
                });
            }
        }

        if (snapshot.HasAnyChanges)
        {
            chips.Add(new
            {
                text = "可一键还原",
                severity = "info",
                tip = "已保存修改前的系统网络快照"
            });
        }

        return chips;
    }

    private static string BuildPlainStatusSummary(
        SystemNetworkState state,
        AdapterInfo? primaryAdapter,
        AdapterInfo? primaryPhysicalAdapter,
        OptimizerSettings settings,
        OptimizerSnapshot snapshot)
    {
        bool metricOk = AdapterClassifier.IsMetricOptimized(state.Adapters, primaryAdapter, primaryPhysicalAdapter, settings);
        string metricStr = metricOk ? $"跃点已优化(#{primaryAdapter?.Ipv4Metric})" : "跃点待优化";
        string snapStr = snapshot.HasAnyChanges ? " · 已保存还原快照" : "";
        return primaryAdapter is null
            ? "未检测到联机网络"
            : $"联机网络：{primaryAdapter.DisplayName} · {metricStr}{snapStr}";
    }
}
