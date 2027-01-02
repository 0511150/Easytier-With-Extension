using System.Net;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using FileSyncPlugin.Engine;
using static EasyTierExt.Contracts.Localization.Lang;

namespace FileSyncPlugin;

internal static class Program
{
    private const string MenuId = "main";
    private const string SettingsFile = "settings.json";

    private static readonly object Lock = new();
    private static readonly SemaphoreSlim SchemaGate = new(1, 1);
    private static readonly SemaphoreSlim ValuesGate = new(1, 1);

    private static PluginHost? _host;
    private static PluginNotifier? _notices;
    private static JsonFileStore _store = null!;
    private static SyncSettings _settings = new();
    private static HashCache _hashCache = null!;
    private static SyncStateStore _stateStore = null!;
    private static SyncLogStore _logs = null!;
    private static SyncTransferManager _transfers = new();
    private static SyncServer _server = null!;

    private static readonly Dictionary<string, SyncEngine> Engines = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, SyncTaskRuntimeState> TaskStates = new(StringComparer.Ordinal);

    private static List<HostNetworkStatus> _networks = [];
    private static List<ServicePeerInfo> _servicePeers = [];

    private static string _activeView = FileSyncUi.ViewTasks;
    private static string? _selectedTaskId;
    private static string _changesFilter = "all";
    private static string _changesSearch = string.Empty;
    private static string _logsFilter = "all";
    private static ActiveSyncOverlay _overlay = ActiveSyncOverlay.None;
    private static TaskDraft? _draft;

    private static int _dirtyValues = 1;
    private static int _dirtySchema;

    private static bool _canPickFolder;
    private static bool _canOpenPath;
    private static bool _hasContainers;
    private static bool _hasOverlay;
    private static bool _hasFill;

    public static async Task Main(string[] args)
    {
        var launch = PluginLaunchArgs.Parse(args, "file-sync");
        _store = new JsonFileStore(launch.DataDirectory, Lock);
        _settings = _store.Load<SyncSettings>(SettingsFile) ?? new SyncSettings();
        _settings.Normalize();
        SaveSettings();

        _hashCache = new HashCache(Path.Combine(launch.DataDirectory, "hash_cache.json"));
        _stateStore = new SyncStateStore(launch.DataDirectory);
        _logs = new SyncLogStore(launch.DataDirectory);
        _logs.Changed += () => Interlocked.Exchange(ref _dirtyValues, 1);

        _selectedTaskId = _settings.Profiles.FirstOrDefault()?.Id;

        _server = new SyncServer(
            getRootDir: GetServerRootFolder,
            getDeviceId: () => _settings.DeviceId,
            getDeviceName: LocalDeviceName,
            isTrustedEasyTierPeer: ip => HostNetworks.IsTrustedPeerAddress(_networks, _servicePeers, ip),
            getIgnoreRules: () => _settings.Profiles.FirstOrDefault(p => p.Id == _selectedTaskId)?.IgnoreRules ?? "debug/, *.tmp",
            getIncludeRules: () => _settings.Profiles.FirstOrDefault(p => p.Id == _selectedTaskId)?.IncludeRules ?? string.Empty,
            _hashCache,
            _transfers,
            _logs);

        _host = new PluginHost(launch, new PluginHostEvents
        {
            NetworksChanged = ev =>
            {
                lock (Lock) _networks = ev.Networks;
                Interlocked.Exchange(ref _dirtyValues, 1);
                return Task.CompletedTask;
            },
            DiscoveryUpdated = ev =>
            {
                lock (Lock) _servicePeers = ev.ServicePeers;
                if (_overlay == ActiveSyncOverlay.TaskEditor) Interlocked.Exchange(ref _dirtySchema, 1);
                return Task.CompletedTask;
            },
            PageOpened = ev =>
            {
                if (ev.MenuId == MenuId) Interlocked.Exchange(ref _dirtyValues, 1);
                return Task.CompletedTask;
            },
            UiAction = PluginHostEvents.ForMenu(MenuId, HandleUiActionAsync),
            NotifyAction = HandleNotifyActionAsync
        });

        await _host.ConnectAsync();
        _notices = new PluginNotifier(_host, (_, _) => { });

        _canPickFolder = _host.HasHostFeature(HostFeatures.PickFolder);
        _canOpenPath = _host.HasHostFeature(HostFeatures.OpenPath);
        _hasContainers = _host.HasUiFeature(UiFeatures.LayoutContainers);
        _hasOverlay = _host.HasUiFeature(UiFeatures.Overlay);
        _hasFill = _host.HasUiFeature(UiFeatures.SectionFill);

        _networks = await _host.GetNetworksAsync();

        if (_host.SupportsGateway)
        {
            try
            {
                await _server.StartGatewayAsync(_host);
            }
            catch (Exception ex)
            {
                _logs.Error(ex.Message, "system");
            }
        }

        await _host.RegisterDiscoveryAsync(0, new
        {
            v = SyncProtocol.Version,
            id = _settings.DeviceId,
            folder = FileSyncUi.FolderLeaf(GetServerRootFolder())
        });
        _servicePeers = await _host.GetServicePeersAsync();

        await RebuildSchemaAsync();

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        _ = Task.Run(async () =>
        {
            try
            {
                while (await timer.WaitForNextTickAsync())
                {
                    long now = Environment.TickCount64;
                    foreach (var task in _settings.Profiles.ToList())
                    {
                        if (!task.AutoSync || task.Target is null) continue;
                        var st = GetOrCreateState(task.Id);
                        if (st.Progress.Running) continue;
                        if (st.LastAutoTick == 0) { st.LastAutoTick = now; continue; }
                        if (now - st.LastAutoTick >= Math.Clamp(task.AutoIntervalSec, 5, 3600) * 1000L)
                        {
                            st.LastAutoTick = now;
                            string tid = task.Id;
                            _ = Task.Run(() => RunTaskAsync(tid, dryRun: false, fromAuto: true));
                        }
                    }

                    bool anyRunning;
                    lock (Lock) anyRunning = TaskStates.Values.Any(s => s.Progress.Running);

                    if (Interlocked.Exchange(ref _dirtySchema, 0) == 1)
                        await Quietly.RunAsync(RebuildSchemaAsync);
                    if (Interlocked.Exchange(ref _dirtyValues, 0) == 1 || anyRunning)
                        await Quietly.RunAsync(RefreshValuesAsync);
                }
            }
            catch (ObjectDisposedException)
            {
            }
        });

        await _host.Exited;

        timer.Dispose();
        lock (Lock)
        {
            foreach (var eng in Engines.Values) eng.Cancel();
        }
        _transfers.DisposeAllHandles();
        _hashCache.SaveIfDirty();
        SaveSettings();
        await _server.DisposeAsync();
        await _host.DisposeAsync();
    }

    // ---------------- 交互事件 ----------------

    private static async Task HandleUiActionAsync(EventUiActionParams ev)
    {
        if (ev.Action == UiOverlay.DismissAction)
        {
            _overlay = ActiveSyncOverlay.None;
            _draft = null;
            await RebuildSchemaAsync();
            return;
        }

        switch (ev.Key)
        {
            case FileSyncUi.KeyNavTabs when ev.Action == "tab" && Str(ev.Value) is { } view:
                _activeView = view;
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyTitleChips when ev.Action == "click" && ev.RowId == "chip_conflicts":
                var conflictTask = TaskStates.Values.FirstOrDefault(s => s.ConflictCount > 0);
                if (conflictTask is not null) _selectedTaskId = conflictTask.TaskId;
                _activeView = FileSyncUi.ViewChanges;
                _changesFilter = "conflict";
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeySyncAll:
                if (HasAnyRunning())
                {
                    lock (Lock) { foreach (var eng in Engines.Values) eng.Cancel(); }
                }
                else
                {
                    foreach (var task in _settings.Profiles.ToList())
                    {
                        string tid = task.Id;
                        _ = Task.Run(() => RunTaskAsync(tid, dryRun: false, fromAuto: false));
                    }
                }
                break;

            case FileSyncUi.KeyAddTask:
                OpenNewTaskOverlay();
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyTasksList when !string.IsNullOrEmpty(ev.RowId):
                await HandleTaskRowActionAsync(ev.Action, ev.RowId);
                break;

            case FileSyncUi.KeyChangesTaskSelect when ev.Action == "change":
                _selectedTaskId = Str(ev.Value);
                _changesFilter = "all";
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyChangesFilter when ev.Action == "click" && ev.RowId is not null:
                _changesFilter = ev.RowId;
                await RefreshValuesAsync();
                break;

            case FileSyncUi.KeyChangesSearch when ev.Action == "change":
                _changesSearch = Str(ev.Value) ?? string.Empty;
                await RefreshValuesAsync();
                break;

            case FileSyncUi.KeyResolveBulk when ev.Action == "menu" && Str(ev.Value) is { } bulkMode:
                await ResolveBulkAsync(bulkMode);
                break;

            case FileSyncUi.KeyRunSelected:
                if (!string.IsNullOrEmpty(_selectedTaskId))
                {
                    string tid = _selectedTaskId;
                    _ = Task.Run(() => RunTaskAsync(tid, dryRun: false, fromAuto: false));
                }
                break;

            case FileSyncUi.KeyChangesList when !string.IsNullOrEmpty(ev.RowId):
                await HandleChangeRowActionAsync(ev.Action, ev.RowId);
                break;

            case FileSyncUi.KeyLogsFilter when ev.Action == "click" && ev.RowId is not null:
                _logsFilter = ev.RowId;
                await RefreshValuesAsync();
                break;

            case FileSyncUi.KeyOpenLogs:
                await OpenPathSafeAsync(_logs.LogDirectory, reveal: false);
                break;

            case FileSyncUi.KeyClearLogs:
                _logs.ClearDisplay();
                await RefreshValuesAsync();
                break;

            // ---- 新建 / 编辑任务浮层 ----
            case FileSyncUi.KeyTaskMode when ev.Action == "change" && _draft is not null:
                _draft.Mode = Str(ev.Value) ?? "et";
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyTaskLocal when _draft is not null:
                if (ev.Action == "pick")
                {
                    if (await PickFolderAsync(Tr("选择本机目录", "Choose local folder")) is { } p)
                    {
                        _draft.LocalFolder = p;
                        await RebuildSchemaAsync();
                    }
                }
                else if (ev.Action == "change") _draft.LocalFolder = Str(ev.Value) ?? string.Empty;
                break;

            case FileSyncUi.KeyTaskTargetLocal when _draft is not null:
                if (ev.Action == "pick")
                {
                    if (await PickFolderAsync(Tr("选择对方目录", "Choose target folder")) is { } p)
                    {
                        _draft.TargetLocalFolder = p;
                        await RebuildSchemaAsync();
                    }
                }
                else if (ev.Action == "change") _draft.TargetLocalFolder = Str(ev.Value) ?? string.Empty;
                break;

            case FileSyncUi.KeyTaskPeer when ev.Action == "change" && _draft is not null:
                _draft.TargetPeerId = Str(ev.Value) ?? string.Empty;
                break;

            case FileSyncUi.KeyTaskDirectHost when ev.Action == "change" && _draft is not null:
                _draft.DirectHost = Str(ev.Value) ?? string.Empty;
                break;

            case FileSyncUi.KeyTaskDirection when ev.Action == "change" && _draft is not null:
                _draft.Direction = FileSyncUi.ParseDirection(Str(ev.Value));
                if (_draft.Direction == SyncDirection.Bidirectional) _draft.DeleteExtra = false;
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyTaskDeleteExtra when ev.Action == "change" && _draft is not null:
                _draft.DeleteExtra = ev.Value is { ValueKind: JsonValueKind.True };
                break;

            case FileSyncUi.KeyTaskAutoSync when ev.Action == "change" && _draft is not null:
                _draft.AutoSync = ev.Value is { ValueKind: JsonValueKind.True };
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyTaskAutoInterval when ev.Action == "change" && _draft is not null && TryInt(ev.Value, out int sec):
                _draft.AutoIntervalSec = Math.Clamp(sec, 5, 3600);
                break;

            case FileSyncUi.KeyTaskAdvanced when ev.Action == "toggle" && _draft is not null:
                _draft.AdvancedExpanded = ev.Value is { ValueKind: JsonValueKind.True };
                break;

            case FileSyncUi.KeyTaskName when ev.Action == "change" && _draft is not null:
                _draft.Name = Str(ev.Value) ?? string.Empty;
                break;

            case FileSyncUi.KeyTaskConflict when ev.Action == "change" && _draft is not null:
                _draft.ConflictPolicy = FileSyncUi.ParseConflictPolicy(Str(ev.Value));
                break;

            case FileSyncUi.KeyTaskIgnore when ev.Action == "change" && _draft is not null:
                _draft.IgnoreRules = Str(ev.Value) ?? string.Empty;
                break;

            case FileSyncUi.KeyTaskInclude when ev.Action == "change" && _draft is not null:
                _draft.IncludeRules = Str(ev.Value) ?? string.Empty;
                break;

            case FileSyncUi.KeyTaskCancel:
                _overlay = ActiveSyncOverlay.None;
                _draft = null;
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyTaskSave:
                await SaveTaskDraftAsync();
                break;
        }
    }

    private static async Task HandleNotifyActionAsync(EventNotifyActionParams ev)
    {
        if (_host is null) return;
        await _host.NavigateToAsync(MenuId);
        if (ev.Action == "conflicts")
        {
            _activeView = FileSyncUi.ViewChanges;
            _changesFilter = "conflict";
            await RebuildSchemaAsync();
        }
    }

    // ---------------- 任务操作 ----------------

    private static async Task HandleTaskRowActionAsync(string action, string taskId)
    {
        var task = _settings.Profiles.FirstOrDefault(p => p.Id == taskId);
        if (task is null) return;
        _selectedTaskId = taskId;

        switch (action)
        {
            case "sync":
                _ = Task.Run(() => RunTaskAsync(taskId, dryRun: false, fromAuto: false));
                break;
            case "preview":
                _activeView = FileSyncUi.ViewChanges;
                _changesFilter = "all";
                _ = Task.Run(() => RunTaskAsync(taskId, dryRun: true, fromAuto: false));
                break;
            case "stop":
                lock (Lock) { if (Engines.TryGetValue(taskId, out var eng)) eng.Cancel(); }
                break;
            case "conflicts":
                _activeView = FileSyncUi.ViewChanges;
                _changesFilter = "conflict";
                await RebuildSchemaAsync();
                break;
            case "inspect":
                _activeView = FileSyncUi.ViewChanges;
                _changesFilter = "all";
                await RebuildSchemaAsync();
                break;
            case "edit":
                OpenEditTaskOverlay(task);
                await RebuildSchemaAsync();
                break;
            case "toggle_auto":
                task.AutoSync = !task.AutoSync;
                GetOrCreateState(taskId).LastAutoTick = Environment.TickCount64;
                SaveSettings();
                await RefreshValuesAsync();
                break;
            case "open_local":
                await OpenPathSafeAsync(task.LocalFolder, reveal: false);
                break;
            case "open_backup":
                string bk = SafeSyncPaths.ResolveInternalDir(task.LocalFolder, SafeSyncPaths.InternalBackupDir);
                Directory.CreateDirectory(bk);
                await OpenPathSafeAsync(bk, reveal: false);
                break;
            case "delete":
                lock (Lock)
                {
                    if (Engines.TryGetValue(taskId, out var eng)) eng.Cancel();
                    Engines.Remove(taskId);
                    TaskStates.Remove(taskId);
                }
                _settings.Profiles.RemoveAll(p => p.Id == taskId);
                if (_selectedTaskId == taskId) _selectedTaskId = _settings.Profiles.FirstOrDefault()?.Id;
                SaveSettings();
                await RebuildSchemaAsync();
                break;
        }
    }

    private static async Task RunTaskAsync(string taskId, bool dryRun, bool fromAuto)
    {
        var task = _settings.Profiles.FirstOrDefault(p => p.Id == taskId);
        if (task is null) return;
        var st = GetOrCreateState(taskId);
        if (st.Progress.Running) return;

        var target = BuildTargetStatic(task.Target);
        if (target is null)
        {
            st.LastError = Tr("目标不可用", "Target unavailable");
            Interlocked.Exchange(ref _dirtyValues, 1);
            if (!fromAuto) _notices?.Show(Tr("目标不可用", "Target unavailable"), UiNotifySeverities.Warning);
            return;
        }

        var engine = GetOrCreateEngine(taskId);
        st.LastError = null;
        st.LastDryRun = dryRun;
        Interlocked.Exchange(ref _dirtySchema, 1);

        var snap = dryRun
            ? await engine.PreviewAsync(task.LocalFolder, target, task.Direction, task.DeleteExtra,
                task.ConflictPolicy, task.IgnoreRules, task.IncludeRules)
            : await engine.SyncAsync(task.LocalFolder, target, task.Direction, task.DeleteExtra,
                task.ConflictPolicy, task.IgnoreRules, task.IncludeRules);

        lock (Lock)
        {
            st.Progress = snap;
            st.Items = [.. engine.Items];
            if (snap.Phase == SyncPhase.Error) st.LastError = snap.ActiveFileSummary;
        }

        if (!dryRun && snap.Phase is SyncPhase.Done or SyncPhase.Error)
        {
            task.LastSyncUtc = DateTime.Now.ToString("MM-dd HH:mm");
            task.LastSummary = Tr($"{snap.CompletedFiles} 文件", $"{snap.CompletedFiles} files");
            if (snap.Phase == SyncPhase.Done) _settings.CurrentLocalFolder = task.LocalFolder;
            SaveSettings();
        }

        if (!fromAuto)
        {
            if (snap.ConflictCount > 0)
            {
                if (_host is not null && _host.HasHostFeature(HostFeatures.NotifyActions))
                {
                    _ = _host.NotifyAsync(
                        Tr($"{snap.ConflictCount} 个冲突", $"{snap.ConflictCount} conflicts"),
                        [new UiNotifyAction { Id = "conflicts", Label = Tr("处理", "Resolve") }],
                        notifyId: taskId,
                        severity: UiNotifySeverities.Warning);
                }
                else
                {
                    _notices?.Show(Tr($"{snap.ConflictCount} 个冲突", $"{snap.ConflictCount} conflicts"), UiNotifySeverities.Warning);
                }
            }
            else if (dryRun)
            {
                _notices?.Show(Tr($"待同步 {snap.TotalFiles} 项", $"{snap.TotalFiles} pending"), UiNotifySeverities.Info);
            }
            else if (snap.Phase == SyncPhase.Done)
            {
                _notices?.Show(Tr("同步完成", "Synced"), UiNotifySeverities.Success);
            }
            else if (snap.Phase == SyncPhase.Error)
            {
                _notices?.Show(Tr("同步失败", "Sync failed"), UiNotifySeverities.Error);
            }
        }

        Interlocked.Exchange(ref _dirtySchema, 1);
    }

    private static async Task ResolveBulkAsync(string mode)
    {
        if (string.IsNullOrEmpty(_selectedTaskId)) return;
        var task = _settings.Profiles.FirstOrDefault(p => p.Id == _selectedTaskId);
        if (task is null) return;
        var res = mode switch
        {
            "keep_local" => ConflictResolution.KeepLocal,
            "keep_remote" => ConflictResolution.KeepRemote,
            _ => ConflictResolution.KeepBoth
        };
        var engine = GetOrCreateEngine(task.Id);
        await engine.ResolveAllConflictsAsync(res);
        var st = GetOrCreateState(task.Id);
        lock (Lock) { st.Items = [.. engine.Items]; st.Progress = engine.Progress; }
        _notices?.Show(Tr("冲突已处理", "Conflicts resolved"), UiNotifySeverities.Success);
        await RebuildSchemaAsync();
    }

    private static async Task HandleChangeRowActionAsync(string action, string relPath)
    {
        if (string.IsNullOrEmpty(_selectedTaskId)) return;
        var task = _settings.Profiles.FirstOrDefault(p => p.Id == _selectedTaskId);
        if (task is null) return;
        var engine = GetOrCreateEngine(task.Id);

        switch (action)
        {
            case "keep_local":
                await engine.ResolveConflictAsync(relPath, ConflictResolution.KeepLocal);
                break;
            case "keep_remote":
                await engine.ResolveConflictAsync(relPath, ConflictResolution.KeepRemote);
                break;
            case "keep_both":
                await engine.ResolveConflictAsync(relPath, ConflictResolution.KeepBoth);
                break;
            case "reveal":
                if (SafeSyncPaths.TryNormalizeRelativePath(relPath, out var norm))
                {
                    string full = SafeSyncPaths.ResolveSafePath(task.LocalFolder, norm);
                    if (File.Exists(full)) await OpenPathSafeAsync(full, reveal: true);
                }
                return;
        }
        var st = GetOrCreateState(task.Id);
        lock (Lock) { st.Items = [.. engine.Items]; st.Progress = engine.Progress; }
        await RebuildSchemaAsync();
    }

    // ---------------- 新建 / 编辑浮层逻辑 ----------------

    private static void OpenNewTaskOverlay()
    {
        var peers = BuildPeerOptions();
        _draft = new TaskDraft
        {
            Mode = peers.Count > 0 ? "et" : "local",
            LocalFolder = _settings.CurrentLocalFolder,
            TargetPeerId = peers.FirstOrDefault()?.Id ?? string.Empty
        };
        _overlay = ActiveSyncOverlay.TaskEditor;
    }

    private static void OpenEditTaskOverlay(SyncProfile task)
    {
        string mode = task.Target?.Kind switch
        {
            SyncTargetKind.LocalFolder => "local",
            SyncTargetKind.DirectEndpoint => "ip",
            _ => "et"
        };
        _draft = new TaskDraft
        {
            EditingTaskId = task.Id,
            Mode = mode,
            Name = task.Name,
            LocalFolder = task.LocalFolder,
            TargetPeerId = task.Target?.Id ?? string.Empty,
            DirectHost = task.Target?.Host ?? string.Empty,
            TargetLocalFolder = task.Target?.LocalPath ?? string.Empty,
            Direction = task.Direction,
            DeleteExtra = task.DeleteExtra,
            AutoSync = task.AutoSync,
            AutoIntervalSec = task.AutoIntervalSec,
            ConflictPolicy = task.ConflictPolicy,
            IgnoreRules = task.IgnoreRules,
            IncludeRules = task.IncludeRules
        };
        _overlay = ActiveSyncOverlay.TaskEditor;
    }

    private static async Task SaveTaskDraftAsync()
    {
        if (_draft is null) return;
        string local = _draft.LocalFolder.Trim();
        if (string.IsNullOrWhiteSpace(local))
        {
            _notices?.Show(Tr("请选择本机目录", "Choose local folder"), UiNotifySeverities.Warning);
            return;
        }

        SyncTarget? target = null;
        if (_draft.Mode == "local")
        {
            string dst = _draft.TargetLocalFolder.Trim();
            try
            {
                SafeSyncPaths.ValidateFolderPair(local, dst);
            }
            catch (Exception ex)
            {
                _notices?.Show(ex.Message, UiNotifySeverities.Warning);
                return;
            }
            target = new SyncTarget
            {
                Kind = SyncTargetKind.LocalFolder,
                Id = $"local:{dst}",
                Label = FileSyncUi.FolderLeaf(dst),
                LocalPath = Path.GetFullPath(dst)
            };
        }
        else if (_draft.Mode == "ip")
        {
            string host = _draft.DirectHost.Trim();
            if (string.IsNullOrEmpty(host))
            {
                _notices?.Show(Tr("请输入 IP 地址", "Enter IP address"), UiNotifySeverities.Warning);
                return;
            }
            // 去掉误输入的端口号，统一经宿主 65000 网关接入
            int colon = host.LastIndexOf(':');
            if (colon > 0 && !host.Contains(']')) host = host[..colon];
            target = new SyncTarget
            {
                Kind = SyncTargetKind.DirectEndpoint,
                Id = $"ip:{host}",
                Label = host,
                Host = host,
                Port = PortGatewayProtocol.Port,
                UseGateway = true
            };
        }
        else
        {
            string devId = _draft.TargetPeerId.StartsWith("et:", StringComparison.Ordinal)
                ? _draft.TargetPeerId["et:".Length..]
                : _draft.TargetPeerId;
            var sp = _servicePeers.FirstOrDefault(p => ServicePeerMeta.DeviceId(p, SyncProtocol.IsValidDeviceId) == devId);
            if (sp is null)
            {
                _notices?.Show(Tr("请选择目标设备", "Choose a target peer"), UiNotifySeverities.Warning);
                return;
            }
            target = new SyncTarget
            {
                Kind = SyncTargetKind.EasyTierPeer,
                Id = $"et:{devId}",
                Label = string.IsNullOrWhiteSpace(sp.Hostname) ? sp.Ipv4 : sp.Hostname,
                Host = sp.Ipv4,
                Port = PortGatewayProtocol.Port,
                UseGateway = true,
                PeerDeviceId = devId,
                NetworkId = sp.NetworkId
            };
        }

        SyncProfile profile;
        bool isNew = string.IsNullOrEmpty(_draft.EditingTaskId);
        if (isNew)
        {
            profile = new SyncProfile();
            _settings.Profiles.Insert(0, profile);
        }
        else
        {
            profile = _settings.Profiles.FirstOrDefault(p => p.Id == _draft.EditingTaskId) ?? new SyncProfile();
            if (!_settings.Profiles.Contains(profile)) _settings.Profiles.Insert(0, profile);
        }

        profile.Name = _draft.Name.Trim();
        profile.LocalFolder = Path.GetFullPath(local);
        profile.Target = target;
        profile.Direction = _draft.Direction;
        profile.DeleteExtra = _draft.Direction != SyncDirection.Bidirectional && _draft.DeleteExtra;
        profile.AutoSync = _draft.AutoSync;
        profile.AutoIntervalSec = Math.Clamp(_draft.AutoIntervalSec, 5, 3600);
        profile.ConflictPolicy = _draft.ConflictPolicy;
        profile.IgnoreRules = _draft.IgnoreRules;
        profile.IncludeRules = _draft.IncludeRules;

        _settings.CurrentLocalFolder = profile.LocalFolder;
        _selectedTaskId = profile.Id;
        SaveSettings();

        _overlay = ActiveSyncOverlay.None;
        _draft = null;
        _activeView = FileSyncUi.ViewTasks;
        await RebuildSchemaAsync();

        if (isNew)
        {
            string tid = profile.Id;
            _ = Task.Run(() => RunTaskAsync(tid, dryRun: false, fromAuto: false));
        }
    }

    // ---------------- 目标解析与渲染 ----------------

    private static ISyncTarget? BuildTargetStatic(SyncTarget? t)
    {
        if (t is null) return null;
        if (t.Kind == SyncTargetKind.LocalFolder && !string.IsNullOrWhiteSpace(t.LocalPath))
            return new LocalFolderSyncTarget(t.LocalPath, _hashCache, _transfers);

        if (t.Kind == SyncTargetKind.EasyTierPeer && !string.IsNullOrWhiteSpace(t.PeerDeviceId))
        {
            var addresses = ServicePeerMeta.OrderByRoute(
                    _servicePeers.Where(p => ServicePeerMeta.DeviceId(p, SyncProtocol.IsValidDeviceId) == t.PeerDeviceId && PortGatewayClient.UsesGateway(p) && IPAddress.TryParse(p.Ipv4, out _)),
                    p => p)
                .Select(p => new SyncPeerAddress(
                    IPAddress.Parse(p.Ipv4),
                    p.GatewayPort,
                    HostNetworks.LocalAddressFor(_networks, p.NetworkId),
                    SyncProtocol.GatewayService))
                .ToList();
            if (addresses.Count == 0 && IPAddress.TryParse(t.Host, out var fallbackIp))
                addresses.Add(new SyncPeerAddress(fallbackIp, PortGatewayProtocol.Port, null, SyncProtocol.GatewayService));

            return new RemotePeerSyncTarget(t.Label, t.StableKey(), addresses, _settings.DeviceId, LocalDeviceName(), _hashCache, _transfers);
        }

        if (t.Kind == SyncTargetKind.DirectEndpoint && !string.IsNullOrWhiteSpace(t.Host))
        {
            IPAddress? ip = IPAddress.TryParse(t.Host, out var parsed) ? parsed : QuietlyTryResolve(t.Host);
            if (ip is null) return null;
            var addr = new SyncPeerAddress(ip, PortGatewayProtocol.Port, null, SyncProtocol.GatewayService);
            return new RemotePeerSyncTarget(t.Label, t.StableKey(), [addr], _settings.DeviceId, LocalDeviceName(), _hashCache, _transfers);
        }

        return null;
    }

    private static List<SyncPeerOption> BuildPeerOptions()
    {
        var list = new List<SyncPeerOption>();
        var grouped = ServicePeerMeta.OrderByRoute(
                _servicePeers.Select(p => (Peer: p, Id: ServicePeerMeta.DeviceId(p, SyncProtocol.IsValidDeviceId)))
                    .Where(x => x.Id is not null && x.Id != _settings.DeviceId && HostNetworks.IsTrustedNetwork(_networks, x.Peer.NetworkId) && PortGatewayClient.UsesGateway(x.Peer)),
                x => x.Peer)
            .GroupBy(x => x.Id!, StringComparer.Ordinal);
        foreach (var g in grouped)
        {
            var first = g.First().Peer;
            string name = string.IsNullOrWhiteSpace(first.Hostname) ? first.Ipv4 : first.Hostname;
            list.Add(new SyncPeerOption($"et:{g.Key}", name, first.Ipv4));
        }
        return list;
    }

    private static SyncEngine GetOrCreateEngine(string taskId)
    {
        lock (Lock)
        {
            if (Engines.TryGetValue(taskId, out var existing)) return existing;
            var eng = new SyncEngine(_hashCache, _stateStore, _logs);
            var st = GetOrCreateStateUnlocked(taskId);
            eng.StateChanged += () =>
            {
                lock (Lock)
                {
                    st.Progress = eng.Progress;
                    st.Items = [.. eng.Items];
                }
                Interlocked.Exchange(ref _dirtyValues, 1);
            };
            Engines[taskId] = eng;
            return eng;
        }
    }

    private static SyncTaskRuntimeState GetOrCreateState(string taskId)
    {
        lock (Lock) return GetOrCreateStateUnlocked(taskId);
    }

    private static SyncTaskRuntimeState GetOrCreateStateUnlocked(string taskId)
    {
        if (TaskStates.TryGetValue(taskId, out var st)) return st;
        st = new SyncTaskRuntimeState { TaskId = taskId };
        TaskStates[taskId] = st;
        return st;
    }

    private static bool HasAnyRunning()
    {
        lock (Lock) return TaskStates.Values.Any(s => s.Progress.Running);
    }

    private static string GetServerRootFolder() =>
        _settings.Profiles.FirstOrDefault(p => p.Id == _selectedTaskId)?.LocalFolder ?? _settings.CurrentLocalFolder;

    private static FileSyncUiModel BuildModel()
    {
        Dictionary<string, SyncTaskRuntimeState> statesSnap;
        lock (Lock) statesSnap = new Dictionary<string, SyncTaskRuntimeState>(TaskStates, StringComparer.Ordinal);
        return new FileSyncUiModel(
            Settings: _settings,
            TaskStates: statesSnap,
            Peers: BuildPeerOptions(),
            Logs: _logs.Snapshot(_logsFilter),
            ActiveView: _activeView,
            SelectedTaskId: _selectedTaskId,
            ChangesFilter: _changesFilter,
            ChangesSearch: _changesSearch,
            LogsFilter: _logsFilter,
            Overlay: _overlay,
            Draft: _draft,
            CanPickFolder: _canPickFolder,
            CanOpenPath: _canOpenPath,
            HasContainers: _hasContainers,
            HasOverlay: _hasOverlay,
            HasFill: _hasFill);
    }

    private static async Task RebuildSchemaAsync()
    {
        if (_host is null) return;
        await SchemaGate.WaitAsync();
        try { await _host.SetSchemaAsync(MenuId, FileSyncUi.BuildPage(BuildModel())); }
        finally { SchemaGate.Release(); }
    }

    private static async Task RefreshValuesAsync()
    {
        if (_host is null) return;
        await ValuesGate.WaitAsync();
        try { await _host.UpdateValuesAsync(MenuId, FileSyncUi.BuildDynamicValues(BuildModel())); }
        finally { ValuesGate.Release(); }
    }

    private static async Task<string?> PickFolderAsync(string title)
    {
        if (_host is null || !_canPickFolder) return null;
        try { return await _host.PickFolderAsync(MenuId, title); }
        catch { return null; }
    }

    private static async Task OpenPathSafeAsync(string path, bool reveal)
    {
        if (_host is null || !_canOpenPath) return;
        try { await _host.OpenPathAsync(MenuId, path, reveal); }
        catch (Exception ex) { _notices?.Show(ex.Message, UiNotifySeverities.Error); }
    }

    private static IPAddress? QuietlyTryResolve(string host)
    {
        try { return Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork); }
        catch { return null; }
    }

    private static string LocalDeviceName() => HostNetworks.LocalName(_networks);
    private static void SaveSettings() => _store.Save(SettingsFile, _settings);
    private static string? Str(JsonElement? el) => el is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    private static bool TryInt(JsonElement? el, out int value)
    {
        value = 0;
        if (el is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out value)) return true;
        if (el is { ValueKind: JsonValueKind.String } s && int.TryParse(s.GetString(), out value)) return true;
        return false;
    }
}
