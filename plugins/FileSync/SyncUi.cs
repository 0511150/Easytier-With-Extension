using System.Text.Json;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using FileSyncPlugin.Engine;
using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSyncPlugin;

public enum ActiveSyncOverlay
{
    None,
    TaskEditor
}

public sealed record SyncPeerOption(
    string Id,
    string Label,
    string Address);

public sealed record FileSyncUiModel(
    SyncSettings Settings,
    IReadOnlyDictionary<string, SyncTaskRuntimeState> TaskStates,
    IReadOnlyList<SyncPeerOption> Peers,
    IReadOnlyList<SyncLogEntry> Logs,
    string ActiveView,
    string? SelectedTaskId,
    string ChangesFilter,
    string ChangesSearch,
    string LogsFilter,
    ActiveSyncOverlay Overlay,
    TaskDraft? Draft,
    bool CanPickFolder,
    bool CanOpenPath,
    bool HasContainers,
    bool HasOverlay,
    bool HasFill);

/// <summary>
/// FileSync v3 极简用户友好 UI：
/// - 顶栏：3 个导航页签（同步 / 变更 / 日志）+ 动态状态胶囊（仅同步中或有冲突时出现）+ 右侧 2–3 个简洁控件；
/// - 严禁显示任何端口号（统一走宿主网关 65000，对用户完全透明）；
/// - 零解释性废话：只展示名称、大小、方向/状态、进度与必要操作；
/// - 极简按钮：每任务行仅 1 个主按钮 + ⋯ 菜单；非冲突文件行 0 按钮。
/// </summary>
public static class FileSyncUi
{
    public const string SectionTitle = "title_bar";
    public const string SectionWorkspace = "workspace";
    public const string SectionTaskOverlay = "overlay_task";

    public const string ViewTasks = "tasks";
    public const string ViewChanges = "changes";
    public const string ViewLogs = "logs";

    // 顶栏
    public const string KeyNavTabs = "nav_tabs";
    public const string KeyTitleChips = "title_chips";
    public const string KeySyncAll = "btn_sync_all";
    public const string KeyAddTask = "btn_add_task";

    // 同步列表
    public const string KeyTasksList = "tasks_list";

    // 变更明细
    public const string KeyChangesTaskSelect = "changes_task_select";
    public const string KeyChangesFilter = "changes_filter";
    public const string KeyChangesSearch = "changes_search";
    public const string KeyResolveBulk = "btn_resolve_bulk";
    public const string KeyRunSelected = "btn_run_selected";
    public const string KeyChangesList = "changes_list";

    // 日志
    public const string KeyLogsFilter = "logs_filter";
    public const string KeyOpenLogs = "btn_open_logs";
    public const string KeyClearLogs = "btn_clear_logs";
    public const string KeyLogsList = "logs_list";

    // 新建 / 编辑任务浮层
    public const string KeyTaskMode = "task_mode";
    public const string KeyTaskLocal = "task_local";
    public const string KeyTaskPeer = "task_peer";
    public const string KeyTaskDirectHost = "task_direct_host";
    public const string KeyTaskTargetLocal = "task_target_local";
    public const string KeyTaskDirection = "task_direction";
    public const string KeyTaskDeleteExtra = "task_delete_extra";
    public const string KeyTaskAutoSync = "task_auto_sync";
    public const string KeyTaskAutoInterval = "task_auto_interval";
    public const string KeyTaskAdvanced = "task_advanced";
    public const string KeyTaskName = "task_name";
    public const string KeyTaskConflict = "task_conflict";
    public const string KeyTaskIgnore = "task_ignore";
    public const string KeyTaskInclude = "task_include";
    public const string KeyTaskCancel = "btn_task_cancel";
    public const string KeyTaskSave = "btn_task_save";

    public static UiPageSchema BuildPage(FileSyncUiModel m)
    {
        var sections = new List<UiSection>
        {
            BuildTitleBar(m),
            m.ActiveView switch
            {
                ViewChanges => BuildChangesView(m),
                ViewLogs => BuildLogsView(m),
                _ => BuildTasksView(m)
            }
        };

        if (m.Overlay == ActiveSyncOverlay.TaskEditor && m.Draft is not null)
            sections.Add(BuildTaskOverlay(m, m.Draft));

        return new UiPageSchema { Sections = sections };
    }

    public static Dictionary<string, object?> BuildDynamicValues(FileSyncUiModel m)
    {
        var values = new Dictionary<string, object?>
        {
            [KeyTitleChips] = BuildTitleChips(m),
            [KeyNavTabs] = m.ActiveView
        };

        if (m.ActiveView == ViewTasks)
        {
            values[KeyTasksList] = BuildTaskRows(m);
        }
        else if (m.ActiveView == ViewChanges)
        {
            values[KeyChangesFilter] = BuildChangesFilterChips(m);
            values[KeyChangesList] = BuildChangesRows(m);
        }
        else if (m.ActiveView == ViewLogs)
        {
            values[KeyLogsFilter] = BuildLogsFilterChips(m);
            values[KeyLogsList] = BuildLogRows(m);
        }

        return values;
    }

    // ---------------- 顶栏 ----------------

    private static UiSection BuildTitleBar(FileSyncUiModel m)
    {
        bool anyRunning = HasAnyRunning(m);
        var items = new List<UiItem>
        {
            new()
            {
                Key = KeyNavTabs,
                Type = "tabs",
                Column = "left",
                ActiveTab = m.ActiveView,
                Options =
                [
                    UiValues.Option(Tr("同步", "Sync"), ViewTasks),
                    UiValues.Option(Tr("变更", "Changes"), ViewChanges),
                    UiValues.Option(Tr("日志", "Logs"), ViewLogs)
                ]
            },
            new()
            {
                Key = KeyTitleChips,
                Type = "chips",
                Column = "left",
                Value = J(BuildTitleChips(m))
            }
        };

        if (m.Settings.Profiles.Count > 0 || anyRunning)
        {
            items.Add(new UiItem
            {
                Key = KeySyncAll,
                Type = "icon_button",
                Icon = anyRunning ? UiIconNames.Stop : UiIconNames.Play,
                Severity = anyRunning ? "error" : null,
                Label = anyRunning ? Tr("停止", "Stop") : Tr("全部同步", "Sync all")
            });
        }

        items.Add(new UiItem
        {
            Key = KeyAddTask,
            Type = "button",
            Label = Tr("新建同步", "New sync"),
            Icon = UiIconNames.Plus,
            Style = UiItemStyles.Accent
        });

        return new UiSection
        {
            Id = SectionTitle,
            Layout = "title",
            Items = items
        };
    }

    // ---------------- 视图 1：同步任务 ----------------

    private static UiSection BuildTasksView(FileSyncUiModel m) => new()
    {
        Id = SectionWorkspace,
        Fill = m.HasFill,
        Layout = "flat",
        Items =
        [
            new UiItem
            {
                Key = KeyTasksList,
                Type = "file_list",
                Style = UiItemStyles.NoBottomBorder,
                Placeholder = Tr("暂无同步任务，点击右上角“新建同步”添加", "No sync tasks yet. Click New sync to add one"),
                Value = J(BuildTaskRows(m))
            }
        ]
    };

    // ---------------- 视图 2：变更明细 ----------------

    private static UiSection BuildChangesView(FileSyncUiModel m)
    {
        var task = ResolveSelectedTask(m);
        var state = task is not null && m.TaskStates.TryGetValue(task.Id, out var st) ? st : null;
        int conflicts = state?.ConflictCount ?? 0;
        int pending = state?.PendingCount ?? 0;
        bool running = state?.Progress.Running ?? false;

        var barItems = new List<UiItem>();
        if (m.Settings.Profiles.Count > 1)
        {
            barItems.Add(new UiItem
            {
                Key = KeyChangesTaskSelect,
                Type = "select",
                Label = Tr("任务", "Task"),
                Width = 165,
                Value = J(task?.Id ?? string.Empty),
                Options = m.Settings.Profiles.Select(p => UiValues.Option(TaskDisplayName(p), p.Id)).ToList()
            });
        }
        barItems.Add(new UiItem { Key = KeyChangesFilter, Type = "chips", Value = J(BuildChangesFilterChips(m)) });
        barItems.Add(new UiItem { Key = "sp_chg", Type = "spacer" });
        barItems.Add(new UiItem
        {
            Key = KeyChangesSearch,
            Type = "input",
            Style = UiItemStyles.Search,
            Width = 140,
            Placeholder = Tr("搜索", "Search"),
            Value = J(m.ChangesSearch)
        });

        if (conflicts > 0 && !running)
        {
            barItems.Add(new UiItem
            {
                Key = KeyResolveBulk,
                Type = "button",
                Label = Tr("批量处理", "Resolve all"),
                Style = UiItemStyles.Accent,
                Menu = J(new object[]
                {
                    new { id = "keep_local", label = Tr("全部留本机", "Keep all local") },
                    new { id = "keep_remote", label = Tr("全部留对方", "Keep all remote") },
                    new { id = "keep_both", label = Tr("全部留双方", "Keep both copies") }
                })
            });
        }
        else if (pending > 0 && !running)
        {
            barItems.Add(new UiItem
            {
                Key = KeyRunSelected,
                Type = "button",
                Label = Tr("同步", "Sync"),
                Icon = UiIconNames.Play,
                Style = UiItemStyles.Accent
            });
        }

        var items = new List<UiItem>();
        if (m.HasContainers)
            items.Add(new UiItem { Key = "changes_bar", Type = "row", Align = "between", Items = barItems });
        else
            items.AddRange(barItems.Where(i => i.Type != "spacer"));

        items.Add(new UiItem
        {
            Key = KeyChangesList,
            Type = "file_list",
            Style = UiItemStyles.NoBottomBorder,
            Placeholder = Tr("暂无变更", "No changes"),
            Value = J(BuildChangesRows(m))
        });

        return new UiSection
        {
            Id = SectionWorkspace,
            Fill = m.HasFill,
            Layout = "flat",
            Items = items
        };
    }

    // ---------------- 视图 3：日志 ----------------

    private static UiSection BuildLogsView(FileSyncUiModel m)
    {
        var barItems = new List<UiItem>
        {
            new() { Key = KeyLogsFilter, Type = "chips", Value = J(BuildLogsFilterChips(m)) },
            new() { Key = "sp_logs", Type = "spacer" }
        };
        if (m.CanOpenPath)
        {
            barItems.Add(new UiItem
            {
                Key = KeyOpenLogs,
                Type = "icon_button",
                Icon = UiIconNames.External,
                Label = Tr("打开日志目录", "Open logs folder")
            });
        }
        barItems.Add(new UiItem
        {
            Key = KeyClearLogs,
            Type = "icon_button",
            Icon = UiIconNames.Trash,
            Label = Tr("清空显示", "Clear view")
        });

        var items = new List<UiItem>();
        if (m.HasContainers)
            items.Add(new UiItem { Key = "logs_bar", Type = "row", Align = "between", Items = barItems });
        else
            items.AddRange(barItems.Where(i => i.Type != "spacer"));

        items.Add(new UiItem
        {
            Key = KeyLogsList,
            Type = "item_list",
            Style = UiItemStyles.Inline,
            Placeholder = Tr("暂无日志", "No logs"),
            Value = J(BuildLogRows(m))
        });

        return new UiSection
        {
            Id = SectionWorkspace,
            Fill = m.HasFill,
            Layout = "flat",
            Items = items
        };
    }

    // ---------------- 新建 / 编辑任务浮层 ----------------

    private static UiSection BuildTaskOverlay(FileSyncUiModel m, TaskDraft d)
    {
        bool isEdit = !string.IsNullOrEmpty(d.EditingTaskId);
        var items = new List<UiItem>
        {
            new()
            {
                Key = KeyTaskMode,
                Type = "segmented",
                Label = Tr("目标类型", "Target"),
                Value = J(d.Mode),
                Options =
                [
                    UiValues.Option(Tr("组网设备", "Peer"), "et"),
                    UiValues.Option(Tr("IP 地址", "IP address"), "ip"),
                    UiValues.Option(Tr("本地目录", "Local folder"), "local")
                ]
            },
            m.CanPickFolder
                ? new UiItem
                {
                    Key = KeyTaskLocal,
                    Type = "path",
                    Label = Tr("本机目录", "Local folder"),
                    Value = J(string.IsNullOrWhiteSpace(d.LocalFolder) ? Tr("未选择", "None") : d.LocalFolder),
                    RowActions = [new UiRowAction { Id = "pick", Label = Tr("选择", "Browse"), Style = UiItemStyles.Link }]
                }
                : new UiItem
                {
                    Key = KeyTaskLocal,
                    Type = "input",
                    Label = Tr("本机目录", "Local folder"),
                    Placeholder = @"C:\path\to\folder",
                    Value = J(d.LocalFolder)
                }
        };

        if (d.Mode == "local")
        {
            items.Add(m.CanPickFolder
                ? new UiItem
                {
                    Key = KeyTaskTargetLocal,
                    Type = "path",
                    Label = Tr("对方目录", "Target folder"),
                    Value = J(string.IsNullOrWhiteSpace(d.TargetLocalFolder) ? Tr("未选择", "None") : d.TargetLocalFolder),
                    RowActions = [new UiRowAction { Id = "pick", Label = Tr("选择", "Browse"), Style = UiItemStyles.Link }]
                }
                : new UiItem
                {
                    Key = KeyTaskTargetLocal,
                    Type = "input",
                    Label = Tr("对方目录", "Target folder"),
                    Placeholder = @"D:\path\to\target",
                    Value = J(d.TargetLocalFolder)
                });
        }
        else if (d.Mode == "ip")
        {
            items.Add(new UiItem
            {
                Key = KeyTaskDirectHost,
                Type = "input",
                Label = Tr("IP 地址", "IP address"),
                Placeholder = "10.126.126.5",
                Value = J(d.DirectHost)
            });
        }
        else
        {
            var peerOpts = m.Peers.Count == 0
                ? new List<UiSelectOption> { UiValues.Option(Tr("暂无在线设备", "No online peers"), string.Empty) }
                : m.Peers.Select(p => UiValues.Option($"{p.Label} ({p.Address})", p.Id)).ToList();
            string selectedPeer = !string.IsNullOrEmpty(d.TargetPeerId)
                ? d.TargetPeerId
                : (m.Peers.FirstOrDefault()?.Id ?? string.Empty);

            items.Add(new UiItem
            {
                Key = KeyTaskPeer,
                Type = "select",
                Label = Tr("目标设备", "Peer"),
                Value = J(selectedPeer),
                Options = peerOpts
            });
        }

        items.Add(new UiItem
        {
            Key = KeyTaskDirection,
            Type = "segmented",
            Label = Tr("方向", "Direction"),
            Value = J(DirectionKey(d.Direction)),
            Options =
            [
                UiValues.Option(Tr("↔ 双向", "↔ Two-way"), "both"),
                UiValues.Option(Tr("→ 推送", "→ Push"), "push"),
                UiValues.Option(Tr("← 拉取", "← Pull"), "pull")
            ]
        });

        if (d.Direction != SyncDirection.Bidirectional)
        {
            items.Add(new UiItem
            {
                Key = KeyTaskDeleteExtra,
                Type = "checkbox",
                Label = Tr("删除多余文件（先备份）", "Delete extras (backup first)"),
                Value = J(d.DeleteExtra)
            });
        }

        items.Add(new UiItem
        {
            Key = KeyTaskAutoSync,
            Type = "switch",
            Label = Tr("自动同步", "Auto-sync"),
            Value = J(d.AutoSync)
        });

        if (d.AutoSync)
        {
            items.Add(new UiItem
            {
                Key = KeyTaskAutoInterval,
                Type = "number",
                Label = Tr("间隔", "Interval"),
                Unit = "s",
                Min = 5,
                Max = 3600,
                Step = 5,
                Value = J(d.AutoIntervalSec)
            });
        }

        var advChildren = new List<UiItem>
        {
            new()
            {
                Key = KeyTaskName,
                Type = "input",
                Label = Tr("名称", "Name"),
                Placeholder = Tr("留空自动命名", "Auto"),
                Value = J(d.Name)
            },
            new()
            {
                Key = KeyTaskConflict,
                Type = "segmented",
                Label = Tr("冲突处理", "Conflicts"),
                Value = J(ConflictPolicyKey(d.ConflictPolicy)),
                Options =
                [
                    UiValues.Option(Tr("报出", "Report"), "report"),
                    UiValues.Option(Tr("留双方", "Keep both"), "both"),
                    UiValues.Option(Tr("较新", "Newer"), "newer")
                ]
            },
            new()
            {
                Key = KeyTaskIgnore,
                Type = "input",
                Label = Tr("忽略规则", "Ignore"),
                Placeholder = "debug/, *.tmp",
                Value = J(d.IgnoreRules)
            },
            new()
            {
                Key = KeyTaskInclude,
                Type = "input",
                Label = Tr("仅同步", "Include"),
                Placeholder = "*.md",
                Value = J(d.IncludeRules)
            }
        };

        if (m.HasContainers)
        {
            items.Add(new UiItem
            {
                Key = KeyTaskAdvanced,
                Type = "collapsible",
                Label = Tr("高级选项", "Advanced"),
                Value = J(d.AdvancedExpanded),
                Items = advChildren
            });
        }
        else
        {
            items.AddRange(advChildren);
        }

        items.Add(new UiItem { Key = KeyTaskCancel, Type = "button", Label = Tr("取消", "Cancel") });
        items.Add(new UiItem { Key = KeyTaskSave, Type = "button", Label = Tr("保存", "Save"), Primary = true });

        return new UiSection
        {
            Id = SectionTaskOverlay,
            Title = isEdit ? Tr("编辑同步", "Edit sync") : Tr("新建同步", "New sync"),
            Icon = isEdit ? UiIconNames.Edit : UiIconNames.Plus,
            Overlay = m.HasOverlay ? string.Empty : null,
            Items = items
        };
    }

    // ---------------- 数据构建（零废话、零端口、零超参数） ----------------

    private static List<object> BuildTitleChips(FileSyncUiModel m)
    {
        var chips = new List<object>();
        if (GetRunningState(m) is { } running)
        {
            var p = running.Progress;
            int pct = p.TotalBytes > 0 ? (int)Math.Clamp(p.TransferredBytes * 100 / p.TotalBytes, 0, 100) : 0;
            string text = p.SpeedBytesPerSec > 0
                ? $"{pct}% · {SyncEngine.FormatBytes((long)p.SpeedBytesPerSec)}/s"
                : $"{pct}%";
            chips.Add(new { text, severity = "info", pill = true });
        }

        int totalConflicts = m.TaskStates.Values.Sum(s => s.ConflictCount);
        if (totalConflicts > 0)
        {
            chips.Add(new
            {
                id = "chip_conflicts",
                text = Tr($"{totalConflicts} 冲突", totalConflicts == 1 ? "1 conflict" : $"{totalConflicts} conflicts"),
                severity = "warning",
                pill = true
            });
        }

        return chips;
    }

    private static List<Dictionary<string, object?>> BuildTaskRows(FileSyncUiModel m)
    {
        var rows = new List<Dictionary<string, object?>>();
        foreach (var task in m.Settings.Profiles)
        {
            m.TaskStates.TryGetValue(task.Id, out var st);
            var prog = st?.Progress;
            bool running = prog?.Running ?? false;
            int conflicts = st?.ConflictCount ?? 0;

            string icon = task.Target?.Kind == SyncTargetKind.LocalFolder ? UiIconNames.Folder : UiIconNames.Network;
            string title = TaskDisplayName(task);

            var sub = new List<string> { ShortPath(task.LocalFolder, 44) };
            if (task.AutoSync) sub.Add($"{task.AutoIntervalSec}s");
            if (!string.IsNullOrWhiteSpace(task.LastSummary)) sub.Add(task.LastSummary);

            object status;
            double? rowProgress = null;
            var actions = new List<object>();

            if (running && prog is not null)
            {
                int pct = prog.TotalBytes > 0 ? (int)Math.Clamp(prog.TransferredBytes * 100 / prog.TotalBytes, 0, 100) : 0;
                rowProgress = pct;
                string txt = prog.SpeedBytesPerSec > 0
                    ? $"{pct}% · {SyncEngine.FormatBytes((long)prog.SpeedBytesPerSec)}/s"
                    : $"{pct}%";
                status = new { text = txt, tone = UiTones.Accent };
                actions.Add(new { id = "stop", label = Tr("停止", "Stop"), style = UiItemStyles.Danger });
            }
            else if (conflicts > 0)
            {
                status = new { text = Tr($"{conflicts} 冲突", conflicts == 1 ? "1 conflict" : $"{conflicts} conflicts"), tone = UiTones.Warning };
                actions.Add(new { id = "conflicts", label = Tr("处理", "Resolve"), style = UiItemStyles.Accent });
            }
            else if (prog?.Phase == SyncPhase.Error || !string.IsNullOrEmpty(st?.LastError))
            {
                status = new { text = st?.LastError ?? Tr("失败", "Failed"), tone = UiTones.Error };
                actions.Add(new { id = "sync", label = Tr("重试", "Retry"), style = UiItemStyles.Accent });
            }
            else if (prog?.Phase == SyncPhase.Done && st is { LastDryRun: false })
            {
                status = new { text = Tr("已同步", "Synced"), tone = UiTones.Success };
                actions.Add(new { id = "sync", label = Tr("同步", "Sync"), style = UiItemStyles.Outline });
            }
            else
            {
                status = new { text = Tr("未同步", "Idle"), tone = UiTones.Muted };
                actions.Add(new { id = "sync", label = Tr("同步", "Sync"), style = UiItemStyles.Outline });
            }

            var menu = new List<object>
            {
                new { id = "preview", label = Tr("预览", "Preview") },
                new { id = "inspect", label = Tr("变更明细", "Changes") },
                new { id = "edit", label = Tr("编辑", "Edit") },
                new { id = "toggle_auto", label = Tr("自动同步", "Auto-sync"), @checked = task.AutoSync }
            };
            if (m.CanOpenPath)
            {
                menu.Add(new { id = "open_local", label = Tr("打开目录", "Open folder") });
                menu.Add(new { id = "open_backup", label = Tr("打开备份", "Open backups") });
            }
            menu.Add(new { separator = true });
            menu.Add(new { id = "delete", label = Tr("删除", "Delete"), danger = true });

            rows.Add(new Dictionary<string, object?>
            {
                ["id"] = task.Id,
                ["icon"] = icon,
                ["title"] = title,
                ["subtitle"] = string.Join(" · ", sub),
                ["status"] = status,
                ["progress"] = rowProgress,
                ["actions"] = actions,
                ["menu"] = menu
            });
        }
        return rows;
    }

    private static List<object> BuildChangesFilterChips(FileSyncUiModel m)
    {
        var items = ResolveSelectedItems(m);
        var chips = new List<object>
        {
            new { id = "all", text = Tr($"全部 {items.Count}", $"All {items.Count}"), severity = m.ChangesFilter == "all" ? "info" : null, pill = true }
        };

        void AddIfNonZero(string id, string label, int count, string? warnSev = null)
        {
            if (count <= 0 && m.ChangesFilter != id) return;
            chips.Add(new
            {
                id,
                text = $"{label} {count}",
                severity = m.ChangesFilter == id ? (warnSev ?? "info") : warnSev,
                pill = true
            });
        }

        AddIfNonZero("conflict", Tr("冲突", "Conflicts"), items.Count(i => i.Status == SyncItemStatus.Conflict || i.Action == SyncActionKind.Conflict), "warning");
        AddIfNonZero("upload", Tr("上传", "Upload"), items.Count(i => i.Action == SyncActionKind.Upload));
        AddIfNonZero("download", Tr("下载", "Download"), items.Count(i => i.Action == SyncActionKind.Download));
        AddIfNonZero("delete", Tr("删除", "Delete"), items.Count(i => i.Action is SyncActionKind.DeleteLocal or SyncActionKind.DeleteRemote));
        AddIfNonZero("skip", Tr("一致", "Same"), items.Count(i => i.Action == SyncActionKind.Skip));
        return chips;
    }

    private static List<Dictionary<string, object?>> BuildChangesRows(FileSyncUiModel m)
    {
        var task = ResolveSelectedTask(m);
        IEnumerable<SyncPlanItem> filtered = ResolveSelectedItems(m);

        filtered = m.ChangesFilter switch
        {
            "upload" => filtered.Where(i => i.Action == SyncActionKind.Upload),
            "download" => filtered.Where(i => i.Action == SyncActionKind.Download),
            "conflict" => filtered.Where(i => i.Status == SyncItemStatus.Conflict || i.Action == SyncActionKind.Conflict),
            "delete" => filtered.Where(i => i.Action is SyncActionKind.DeleteLocal or SyncActionKind.DeleteRemote),
            "skip" => filtered.Where(i => i.Action == SyncActionKind.Skip),
            _ => filtered
        };

        if (!string.IsNullOrWhiteSpace(m.ChangesSearch))
        {
            string q = m.ChangesSearch.Trim();
            filtered = filtered.Where(i => i.RelPath.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        var ordered = filtered
            .OrderBy(i => i.Status switch
            {
                SyncItemStatus.Conflict => 0,
                SyncItemStatus.Failed => 1,
                SyncItemStatus.Running => 2,
                SyncItemStatus.Pending => 3,
                SyncItemStatus.Done => 4,
                _ => 5
            })
            .ThenBy(i => i.RelPath, StringComparer.Ordinal)
            .Take(400);

        var rows = new List<Dictionary<string, object?>>();
        foreach (var item in ordered)
        {
            var actions = new List<object>();
            var menu = new List<object>();
            string tone;
            string statusText;

            if (item.Status == SyncItemStatus.Conflict)
            {
                tone = UiTones.Warning;
                statusText = Tr("冲突", "Conflict");
                actions.Add(new { id = "keep_local", label = Tr("留本机", "Local"), style = UiItemStyles.Outline });
                actions.Add(new { id = "keep_remote", label = Tr("留对方", "Remote"), style = UiItemStyles.Accent });
                menu.Add(new { id = "keep_both", label = Tr("保留双方", "Keep both") });
            }
            else if (item.Status == SyncItemStatus.Running)
            {
                tone = UiTones.Accent;
                int pct = item.Progress is { } pr ? (int)Math.Round(pr) : 0;
                statusText = item.ActiveChunks > 1
                    ? Tr($"{pct}% · {item.ActiveChunks}路", $"{pct}% · {item.ActiveChunks}x")
                    : $"{pct}%";
            }
            else if (item.Status == SyncItemStatus.Failed)
            {
                tone = UiTones.Error;
                statusText = item.Error ?? Tr("失败", "Failed");
            }
            else if (item.Status == SyncItemStatus.Done)
            {
                tone = UiTones.Success;
                statusText = Tr("已完成", "Done");
            }
            else if (item.Action == SyncActionKind.Skip)
            {
                tone = UiTones.Muted;
                statusText = Tr("一致", "Same");
            }
            else
            {
                tone = UiTones.Accent;
                statusText = item.Action switch
                {
                    SyncActionKind.Upload => Tr("待上传", "Upload"),
                    SyncActionKind.Download => Tr("待下载", "Download"),
                    SyncActionKind.DeleteLocal => Tr("待删本机", "Delete local"),
                    SyncActionKind.DeleteRemote => Tr("待删对方", "Delete remote"),
                    _ => Tr("待处理", "Pending")
                };
            }

            if (m.CanOpenPath && task is not null && item.LocalFile is not null)
                menu.Add(new { id = "reveal", label = Tr("打开位置", "Show in folder") });

            // 只展示大小与续传字节，零解释性文本
            var sub = new List<string>();
            if (item.TotalBytes > 0) sub.Add(SyncEngine.FormatBytes(item.TotalBytes));
            if (item.ResumedBytes > 0) sub.Add(Tr($"续传 {SyncEngine.FormatBytes(item.ResumedBytes)}", $"Resumed {SyncEngine.FormatBytes(item.ResumedBytes)}"));

            rows.Add(new Dictionary<string, object?>
            {
                ["id"] = item.RelPath,
                ["icon"] = UiFileKinds.ForFileName(item.RelPath),
                ["title"] = item.RelPath,
                ["subtitle"] = string.Join(" · ", sub),
                ["status"] = new { text = statusText, tone },
                ["progress"] = item.Status == SyncItemStatus.Running ? item.Progress : null,
                ["actions"] = actions,
                ["menu"] = menu.Count > 0 ? menu : null
            });
        }
        return rows;
    }

    private static List<object> BuildLogsFilterChips(FileSyncUiModel m) =>
    [
        new { id = "all", text = Tr("全部", "All"), severity = m.LogsFilter == "all" ? "info" : null, pill = true },
        new { id = "error", text = Tr("冲突与错误", "Issues"), severity = m.LogsFilter == "error" ? "warning" : null, pill = true }
    ];

    private static List<Dictionary<string, object?>> BuildLogRows(FileSyncUiModel m)
    {
        var rows = new List<Dictionary<string, object?>>();
        foreach (var entry in m.Logs.Take(200))
        {
            rows.Add(new Dictionary<string, object?>
            {
                ["id"] = $"{entry.Timestamp.ToUnixTimeMilliseconds()}-{rows.Count}",
                ["title"] = $"[{entry.Timestamp:HH:mm:ss}] {entry.Message}",
                ["subtitle"] = entry.Detail ?? string.Empty,
                ["tip"] = string.IsNullOrWhiteSpace(entry.Detail) ? entry.Message : $"{entry.Message}\n{entry.Detail}",
                ["dot"] = entry.Level switch { "success" => "success", "warning" => "warning", "error" => "error", _ => "muted" }
            });
        }
        return rows;
    }

    // ---------------- 辅助方法 ----------------

    public static string TaskDisplayName(SyncProfile task)
    {
        if (!string.IsNullOrWhiteSpace(task.Name)) return task.Name;
        string target = task.Target?.Label ?? Tr("未设目标", "No target");
        return $"{FolderLeaf(task.LocalFolder)} {DirectionArrow(task.Direction)} {target}";
    }

    private static bool HasAnyRunning(FileSyncUiModel m) => m.TaskStates.Values.Any(s => s.Progress.Running);

    private static SyncTaskRuntimeState? GetRunningState(FileSyncUiModel m) =>
        m.TaskStates.Values.FirstOrDefault(s => s.Progress.Running);

    private static SyncProfile? ResolveSelectedTask(FileSyncUiModel m)
    {
        if (!string.IsNullOrEmpty(m.SelectedTaskId))
        {
            var found = m.Settings.Profiles.FirstOrDefault(p => p.Id == m.SelectedTaskId);
            if (found is not null) return found;
        }
        return m.Settings.Profiles.FirstOrDefault();
    }

    private static IReadOnlyList<SyncPlanItem> ResolveSelectedItems(FileSyncUiModel m)
    {
        var task = ResolveSelectedTask(m);
        if (task is null) return [];
        return m.TaskStates.TryGetValue(task.Id, out var st) ? st.Items : [];
    }

    public static string DirectionKey(SyncDirection dir) => dir switch
    {
        SyncDirection.Push => "push",
        SyncDirection.Pull => "pull",
        _ => "both"
    };

    public static SyncDirection ParseDirection(string? key) => key switch
    {
        "push" => SyncDirection.Push,
        "pull" => SyncDirection.Pull,
        _ => SyncDirection.Bidirectional
    };

    public static string DirectionArrow(SyncDirection dir) => dir switch
    {
        SyncDirection.Push => "→",
        SyncDirection.Pull => "←",
        _ => "↔"
    };

    public static string ConflictPolicyKey(ConflictPolicy policy) => policy switch
    {
        ConflictPolicy.KeepBoth => "both",
        ConflictPolicy.NewerWithBackup => "newer",
        _ => "report"
    };

    public static ConflictPolicy ParseConflictPolicy(string? key) => key switch
    {
        "both" => ConflictPolicy.KeepBoth,
        "newer" => ConflictPolicy.NewerWithBackup,
        _ => ConflictPolicy.Report
    };

    public static string FolderLeaf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Tr("未选择", "None");
        try
        {
            string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leaf = Path.GetFileName(trimmed);
            return string.IsNullOrEmpty(leaf) ? path : leaf;
        }
        catch { return path; }
    }

    public static string ShortPath(string? path, int maxLen = 44)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        if (path.Length <= maxLen) return path;
        int head = Math.Max(10, maxLen / 2 - 2);
        int tail = Math.Max(10, maxLen - head - 1);
        return $"{path[..head]}…{path[^tail..]}";
    }

    private static JsonElement J<T>(T value) => UiValues.Json(value);
}
