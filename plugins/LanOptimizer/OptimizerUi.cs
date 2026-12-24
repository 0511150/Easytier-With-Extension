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

/// <summary>联机优化插件的声明式 UI 构建器（支持新主程序浮层/标签/紧凑列表，并自动降级兼容旧主程序）。</summary>
internal static class OptimizerUi
{
    public const string SectionToolbar = "toolbar";
    public const string SectionHealth = "health";
    public const string SectionAdapters = "adapters";
    public const string SectionFirewall = "firewall_panel";
    public const string SectionSettings = "settings_panel";

    public const string KeyChips = "status_chips";
    public const string KeyStatusSummary = "status_summary";
    public const string KeyPrimaryAdapter = "primary_adapter";
    public const string KeyPrimaryPhysicalAdapter = "primary_physical_adapter";
    public const string KeyApplyAll = "apply_all";
    public const string KeyRestoreAll = "restore_all";
    public const string KeyRefresh = "refresh";
    public const string KeyOpenFirewall = "open_firewall";
    public const string KeyOpenSettings = "open_settings";
    public const string KeyApplyMetrics = "apply_metrics";

    public const string KeyHealthList = "health_list";
    public const string KeyHealthTable = "health_table";
    public const string KeyAdaptersTable = "adapters_table";
    public const string KeyAdapterCountBadge = "adapter_count_badge";

    public const string KeyAddGameExe = "add_game_exe";
    public const string KeyManualGamePath = "manual_game_path";
    public const string KeyAddGameManual = "add_game_manual";
    public const string KeyGameRulesTable = "game_rules_table";

    public const string KeyPrimaryMetric = "primary_metric";
    public const string KeyPhysicalMetric = "physical_metric";
    public const string KeySecondaryPhysicalMetric = "secondary_physical_metric";
    public const string KeyOtherMetric = "other_metric";
    public const string KeyOptimizeIpv6 = "optimize_ipv6";
    public const string KeyAutoGuard = "auto_guard";
    public const string KeyAutoRestoreExit = "auto_restore_exit";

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
        AdapterInfo? primaryPhysicalAdapter = null)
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
            BuildToolbarSection(state, primaryAdapter, effectivePhysical, settings, snapshot, busy, useSectionHeader, useChips),
            BuildHealthSection(healthItems, busy, useItemList),
            BuildAdaptersSection(state, primaryAdapter, effectivePhysical, snapshot, busy, useSectionHeader, useFill)
        };

        if (overlay == ActiveOverlay.Firewall && state.Platform == "windows")
        {
            sections.Add(BuildFirewallSection(state, busy, useOverlay, canPickFiles));
        }
        else if (overlay == ActiveOverlay.Settings)
        {
            sections.Add(BuildSettingsSection(state, settings, busy, useOverlay));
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
        bool useSectionHeader,
        bool useChips)
    {
        var items = new List<UiItem>();

        if (useChips)
        {
            items.Add(new UiItem
            {
                Key = KeyChips,
                Type = "chips",
                Value = UiValues.Json(BuildStatusChips(state, primaryAdapter, primaryPhysicalAdapter, settings, snapshot))
            });
        }
        else
        {
            items.Add(new UiItem
            {
                Key = KeyStatusSummary,
                Type = "status",
                Label = "状态",
                Value = UiValues.Json(BuildPlainStatusSummary(state, primaryAdapter, primaryPhysicalAdapter, settings, snapshot))
            });
        }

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

        items.Add(useSectionHeader
            ? new UiItem
            {
                Key = KeyOpenSettings,
                Type = "icon_button",
                Icon = UiIconNames.Settings,
                Label = "高级调优与设置",
                Disabled = busy
            }
            : new UiItem
            {
                Key = KeyOpenSettings,
                Type = "button",
                Label = "高级调优",
                Disabled = busy
            });

        return new UiSection
        {
            Id = SectionToolbar,
            Compact = true,
            Items = items
        };
    }

    private static UiSection BuildHealthSection(IReadOnlyList<HealthCheckItem> checks, bool busy, bool useItemList)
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
                ["action_label"] = c.ActionLabel ?? ""
            }).ToList();

            return new UiSection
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

        return new UiSection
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
                },
                new UiItem
                {
                    Key = KeyApplyMetrics,
                    Type = "button",
                    Label = "仅优化跃点",
                    Style = UiItemStyles.Accent,
                    Disabled = busy || primaryAdapter is null || AdapterClassifier.NeedsPhysicalSelection(state.Adapters, primaryPhysicalAdapter)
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

    private static UiSection BuildSettingsSection(SystemNetworkState state, OptimizerSettings settings, bool busy, bool useOverlay)
    {
        var items = new List<UiItem>
        {
            new()
            {
                Key = KeyPrimaryMetric,
                Type = "number",
                Label = "联机虚拟网卡跃点（第 1 级）",
                Subtitle = "选中的 EasyTier 虚拟网卡，越低优先级越高（推荐 1）",
                Min = 1,
                Max = 20,
                Step = 1,
                Value = UiValues.Json(settings.PrimaryMetric),
                Disabled = busy
            },
            new()
            {
                Key = KeyPhysicalMetric,
                Type = "number",
                Label = "首选物理网卡跃点（第 2 级）",
                Subtitle = "负责上网出口与 EasyTier 底层隧道，高于联机网卡、低于备用 Wi-Fi（推荐 50）",
                Min = 10,
                Max = 150,
                Step = 5,
                Value = UiValues.Json(settings.PhysicalMetric),
                Disabled = busy
            },
            new()
            {
                Key = KeySecondaryPhysicalMetric,
                Type = "number",
                Label = "备用物理网卡跃点（第 3 级）",
                Subtitle = "未选中的备用 Wi-Fi/以太网，有线在线时不抢出口、断线时自动顶上（推荐 100）",
                Min = 20,
                Max = 500,
                Step = 10,
                Value = UiValues.Json(settings.SecondaryPhysicalMetric),
                Disabled = busy
            },
            new()
            {
                Key = KeyOtherMetric,
                Type = "number",
                Label = "其他虚拟/未选中 EasyTier 跃点（第 4 级）",
                Subtitle = "未选中的其他 EasyTier 及虚拟网卡目标跃点，Clash/VMware 等冲突网卡会自动再 +100",
                Min = 50,
                Max = 9999,
                Step = 10,
                Value = UiValues.Json(settings.OtherMetric),
                Disabled = busy
            },
            new()
            {
                Key = KeyOptimizeIpv6,
                Type = "switch",
                Label = "同步优化 IPv6 跃点",
                Value = UiValues.Json(settings.OptimizeIpv6Metric),
                Disabled = busy
            },
            new()
            {
                Key = KeyAutoGuard,
                Type = "switch",
                Label = "网卡重建后自动守护跃点",
                Subtitle = "EasyTier 网络重启重建 WinTun 网卡时自动重新应用跃点",
                Value = UiValues.Json(settings.AutoGuardMetrics),
                Disabled = busy
            },
            new()
            {
                Key = KeyAutoRestoreExit,
                Type = "switch",
                Label = "退出插件时自动还原修改",
                Subtitle = "停用插件或关闭主程序时恢复修改前的跃点与系统设置",
                Value = UiValues.Json(settings.AutoRestoreOnExit),
                Disabled = busy
            }
        };

        return new UiSection
        {
            Id = SectionSettings,
            Title = "跃点与守护设置",
            Overlay = useOverlay ? KeyOpenSettings : null,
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

        var conflicts = state.Adapters.Where(a => a.Kind == AdapterKind.ConflictVirtual && a.IsUp).ToList();
        if (conflicts.Count > 0)
        {
            bool bypassed = primaryAdapter is not null &&
                            conflicts.All(c => c.Ipv4Metric is int m && m >= settings.OtherMetric) &&
                            (!state.BroadcastRoutes.Supported || state.BroadcastRoutes.EasyTierCidrBypassMatchesPrimary);
            chips.Add(new
            {
                text = bypassed ? "代理 TUN 已绕过" : $"{conflicts.Count} 个冲突网卡",
                severity = bypassed ? "success" : "warning",
                tip = bypassed
                    ? "已调高冲突虚拟网卡跃点并添加 10.0.0.0/8 绕过路由"
                    : "检测到活跃代理 TUN 或虚拟网卡，点击一键绕过可自动跳过 10.0.0.0/8"
            });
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
            ? "未检测到可用网卡"
            : $"主网卡：{primaryAdapter.Name} · {metricStr}{snapStr}";
    }
}
