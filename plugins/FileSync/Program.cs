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
    private static FileTransferQueue _transferQueue = null!;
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
    private static NewFolderDraft? _mkdirDraft;

    private static readonly FilePaneState _localPane = new();
    private static readonly FilePaneState _remotePane = new();
    private static string? _transferPeerId;
    private static bool _localPaneInitialized;

    private static int _dirtyValues = 1;
    private static int _dirtySchema;

    private static bool _canPickFolder;
    private static bool _canOpenPath;
    private static bool _hasContainers;
    private static bool _hasOverlay;
    private static bool _hasFill;
    private static bool _hasFileBrowser;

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

        _transferQueue = new FileTransferQueue(_hashCache, _transfers, _logs);
        _transferQueue.Changed += () => Interlocked.Exchange(ref _dirtyValues, 1);
        _transferQueue.JobCompleted += (dir, peerId, destDir) =>
        {
            if (_activeView != FileSyncUi.ViewTransfer) return;
            if (dir == DirectTransferDirection.Download && PathsEqual(_localPane.CurrentPath, destDir))
                LoadLocalPane(_localPane.CurrentPath, pushHistory: false);
            else if (dir == DirectTransferDirection.Upload && _transferPeerId == peerId && PathsEqual(_remotePane.CurrentPath, destDir))
                _ = LoadRemotePaneAsync(_remotePane.CurrentPath, pushHistory: false);
            Interlocked.Exchange(ref _dirtySchema, 1);
        };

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
                if (_activeView == FileSyncUi.ViewTransfer)
                {
                    var peers = BuildPeerOptions();
                    if (string.IsNullOrEmpty(_transferPeerId) && peers.Count > 0)
                    {
                        _transferPeerId = peers[0].Id;
                        _ = LoadRemotePaneAsync(null, pushHistory: false, resetHistory: true);
                    }
                    Interlocked.Exchange(ref _dirtySchema, 1);
                }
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
        _hasFileBrowser = _host.HasUiFeature(UiFeatures.FileBrowser);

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
                    lock (Lock) anyRunning = TaskStates.Values.Any(s => s.Progress.Running) || _transferQueue.HasActive;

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
        _transferQueue.CancelAllAndWait();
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
            _mkdirDraft = null;
            await RebuildSchemaAsync();
            return;
        }

        switch (ev.Key)
        {
            case FileSyncUi.KeyNavTabs when ev.Action == "tab" && Str(ev.Value) is { } view:
                _activeView = view;
                if (view == FileSyncUi.ViewTransfer) EnsureTransferInitialized();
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

            // ---- 双栏文件传输 ----
            case FileSyncUi.KeyLocalBrowser:
                await HandleNativeBrowserActionAsync(_localPane, isRemote: false, ev.Action, ev.RowId, ev.Value);
                break;

            case FileSyncUi.KeyRemoteBrowser:
                await HandleNativeBrowserActionAsync(_remotePane, isRemote: true, ev.Action, ev.RowId, ev.Value);
                break;

            case FileSyncUi.KeyXferPeer when ev.Action == "change":
                _transferPeerId = Str(ev.Value);
                _remotePane.BackHistory.Clear();
                _remotePane.SelectedNames.Clear();
                _remotePane.Page = 0;
                _ = LoadRemotePaneAsync(null, pushHistory: false, resetHistory: true);
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyLocalBack when _localPane.BackHistory.Count > 0:
                LoadLocalPane(_localPane.BackHistory.Pop(), pushHistory: false);
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyLocalUp when _localPane.ParentPath is not null:
                LoadLocalPane(_localPane.ParentPath, pushHistory: true);
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyLocalRefresh:
                _localPane.Roots = LocalFileBrowser.GetRoots();
                LoadLocalPane(_localPane.CurrentPath, pushHistory: false);
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyLocalRoots when ev.Action == "menu" && Str(ev.Value) is { } lroot:
                LoadLocalPane(lroot, pushHistory: true);
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyLocalPath when ev.Action == "change":
            {
                string p = (Str(ev.Value) ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(p) && OperatingSystem.IsWindows())
                {
                    LoadLocalPane(string.Empty, pushHistory: true);
                    await RebuildSchemaAsync();
                }
                else if (Directory.Exists(p))
                {
                    LoadLocalPane(p, pushHistory: true);
                    await RebuildSchemaAsync();
                }
                break;
            }

            case FileSyncUi.KeyLocalFiles when !string.IsNullOrEmpty(ev.RowId):
                await HandlePaneItemActionAsync(_localPane, isRemote: false, ev.Action, ev.RowId, ev.Value);
                break;

            case FileSyncUi.KeyLocalSelectAll:
                ToggleSelectAll(_localPane);
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyLocalPrev:
                if (_localPane.Page > 0) _localPane.Page--;
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyLocalNext:
                _localPane.Page++;
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyLocalMkdir when !string.IsNullOrWhiteSpace(_localPane.CurrentPath):
                _mkdirDraft = new NewFolderDraft { IsRemote = false, ParentPath = _localPane.CurrentPath };
                _overlay = ActiveSyncOverlay.NewFolder;
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyRemoteBack when _remotePane.BackHistory.Count > 0:
                await LoadRemotePaneAsync(_remotePane.BackHistory.Pop(), pushHistory: false);
                break;

            case FileSyncUi.KeyRemoteUp when _remotePane.ParentPath is not null:
                await LoadRemotePaneAsync(_remotePane.ParentPath, pushHistory: true);
                break;

            case FileSyncUi.KeyRemoteRefresh:
                await LoadRemotePaneAsync(_remotePane.CurrentPath, pushHistory: false, reloadRoots: true);
                break;

            case FileSyncUi.KeyRemoteRoots when ev.Action == "menu" && Str(ev.Value) is { } rroot:
                await LoadRemotePaneAsync(rroot, pushHistory: true);
                break;

            case FileSyncUi.KeyRemotePath when ev.Action == "change":
            {
                string rp = (Str(ev.Value) ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(rp) || rp.StartsWith('/') || (rp.Length >= 3 && char.IsAsciiLetter(rp[0]) && rp[1] == ':' && rp[2] is '\\' or '/'))
                    await LoadRemotePaneAsync(rp, pushHistory: true);
                break;
            }

            case FileSyncUi.KeyRemoteFiles when !string.IsNullOrEmpty(ev.RowId):
                await HandlePaneItemActionAsync(_remotePane, isRemote: true, ev.Action, ev.RowId, ev.Value);
                break;

            case FileSyncUi.KeyRemoteSelectAll:
                ToggleSelectAll(_remotePane);
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyRemotePrev:
                if (_remotePane.Page > 0) _remotePane.Page--;
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyRemoteNext:
                _remotePane.Page++;
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyRemoteMkdir when !string.IsNullOrWhiteSpace(_remotePane.CurrentPath):
                _mkdirDraft = new NewFolderDraft { IsRemote = true, ParentPath = _remotePane.CurrentPath };
                _overlay = ActiveSyncOverlay.NewFolder;
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyMkdirName when ev.Action == "change" && _mkdirDraft is not null:
                _mkdirDraft.Name = Str(ev.Value) ?? string.Empty;
                break;

            case FileSyncUi.KeyMkdirCancel:
                _overlay = ActiveSyncOverlay.None;
                _mkdirDraft = null;
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyMkdirConfirm:
                await ConfirmMkdirAsync();
                break;

            case FileSyncUi.KeyXferSendToRemote:
                EnqueueSelected(DirectTransferDirection.Upload);
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyXferSendToLocal:
                EnqueueSelected(DirectTransferDirection.Download);
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyXferPauseAll:
                _transferQueue.PauseAll();
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyXferResumeAll:
                _transferQueue.ResumeAll();
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyXferCancelAll:
                _transferQueue.CancelAll();
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyXferClearDone:
                _transferQueue.ClearCompleted();
                await RebuildSchemaAsync();
                break;

            case FileSyncUi.KeyXferList when !string.IsNullOrEmpty(ev.RowId):
                switch (ev.Action)
                {
                    case "pause": _transferQueue.Pause(ev.RowId); break;
                    case "resume": _transferQueue.Resume(ev.RowId); break;
                    case "cancel": _transferQueue.Cancel(ev.RowId); break;
                    case "remove": _transferQueue.Remove(ev.RowId); break;
                }
                await RebuildSchemaAsync();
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
        string mode = task.Target?.Kind == SyncTargetKind.LocalFolder ? "local" : "et";
        _draft = new TaskDraft
        {
            EditingTaskId = task.Id,
            Mode = mode,
            Name = task.Name,
            LocalFolder = task.LocalFolder,
            TargetPeerId = task.Target?.Id ?? string.Empty,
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
            var addresses = BuildPeerAddresses(t.PeerDeviceId);
            if (addresses.Count == 0 && IPAddress.TryParse(t.Host, out var fallbackIp))
                addresses.Add(new SyncPeerAddress(fallbackIp, PortGatewayProtocol.Port, null, SyncProtocol.GatewayService));

            return new RemotePeerSyncTarget(t.Label, t.StableKey(), addresses, _settings.DeviceId, LocalDeviceName(), _hashCache, _transfers);
        }

        return null;
    }

    private static List<SyncPeerAddress> BuildPeerAddresses(string peerIdOrDevId)
    {
        string devId = peerIdOrDevId.StartsWith("et:", StringComparison.Ordinal)
            ? peerIdOrDevId["et:".Length..]
            : peerIdOrDevId;
        return ServicePeerMeta.OrderByRoute(
                _servicePeers.Where(p => ServicePeerMeta.DeviceId(p, SyncProtocol.IsValidDeviceId) == devId && PortGatewayClient.UsesGateway(p) && IPAddress.TryParse(p.Ipv4, out _)),
                p => p)
            .Select(p => new SyncPeerAddress(
                IPAddress.Parse(p.Ipv4),
                p.GatewayPort,
                HostNetworks.LocalAddressFor(_networks, p.NetworkId),
                SyncProtocol.GatewayService))
            .ToList();
    }

    private static void EnsureTransferInitialized()
    {
        if (!_localPaneInitialized)
        {
            _localPaneInitialized = true;
            _localPane.Roots = LocalFileBrowser.GetRoots();
            LoadLocalPane(LocalFileBrowser.GetDefaultPath(), pushHistory: false);
        }
        var peers = BuildPeerOptions();
        if ((string.IsNullOrEmpty(_transferPeerId) || peers.All(p => p.Id != _transferPeerId)) && peers.Count > 0)
        {
            _transferPeerId = peers[0].Id;
            _ = LoadRemotePaneAsync(null, pushHistory: false, resetHistory: true);
        }
    }

    private static void LoadLocalPane(string? path, bool pushHistory)
    {
        try
        {
            string prev = _localPane.CurrentPath;
            var res = LocalFileBrowser.ListDirectory(path);
            if (pushHistory && !PathsEqual(prev, res.CurrentPath))
                _localPane.BackHistory.Push(prev);
            _localPane.CurrentPath = res.CurrentPath;
            _localPane.ParentPath = res.ParentPath;
            _localPane.Entries = res.Entries;
            _localPane.SelectedNames.Clear();
            _localPane.Page = 0;
            _localPane.Error = null;
        }
        catch (Exception ex)
        {
            _localPane.Error = ex.Message;
            _localPane.Entries = [];
            _notices?.Show(ex.Message, UiNotifySeverities.Warning);
        }
    }

    private static async Task LoadRemotePaneAsync(string? path, bool pushHistory, bool resetHistory = false, bool reloadRoots = false)
    {
        if (string.IsNullOrEmpty(_transferPeerId))
        {
            _remotePane.CurrentPath = string.Empty;
            _remotePane.ParentPath = null;
            _remotePane.Entries = [];
            _remotePane.Roots = [];
            _remotePane.Error = null;
            return;
        }

        string peerId = _transferPeerId;
        var addrs = BuildPeerAddresses(peerId);
        if (addrs.Count == 0)
        {
            _remotePane.Error = Tr("设备离线", "Peer offline");
            _remotePane.Entries = [];
            Interlocked.Exchange(ref _dirtySchema, 1);
            return;
        }

        _remotePane.Loading = true;
        _remotePane.Error = null;
        Interlocked.Exchange(ref _dirtySchema, 1);

        try
        {
            string peerLabel = BuildPeerOptions().FirstOrDefault(p => p.Id == peerId)?.Label ?? peerId;
            var client = new RemotePeerSyncTarget(peerLabel, peerId, addrs, _settings.DeviceId, LocalDeviceName(), _hashCache, _transfers);

            string? targetPath = path;
            if (resetHistory || reloadRoots || _remotePane.Roots.Count == 0)
            {
                var (defPath, roots) = await client.FsRootsAsync(CancellationToken.None);
                if (_transferPeerId != peerId) return;
                _remotePane.Roots = roots;
                if (targetPath is null) targetPath = defPath;
            }

            string prev = _remotePane.CurrentPath;
            var res = await client.FsListAsync(targetPath, CancellationToken.None);
            if (_transferPeerId != peerId) return;
            if (pushHistory && !resetHistory && !PathsEqual(prev, res.CurrentPath))
                _remotePane.BackHistory.Push(prev);
            if (resetHistory) _remotePane.BackHistory.Clear();
            _remotePane.CurrentPath = res.CurrentPath;
            _remotePane.ParentPath = res.ParentPath;
            _remotePane.Entries = res.Entries;
            _remotePane.SelectedNames.Clear();
            _remotePane.Page = 0;
            _remotePane.Error = null;
        }
        catch (Exception ex)
        {
            if (_transferPeerId != peerId) return;
            _remotePane.Error = ex.Message;
            _remotePane.Entries = [];
        }
        finally
        {
            if (_transferPeerId == peerId)
            {
                _remotePane.Loading = false;
                await Quietly.RunAsync(RebuildSchemaAsync);
            }
        }
    }

    private static async Task HandleNativeBrowserActionAsync(FilePaneState pane, bool isRemote, string action, string? rowId, JsonElement? value)
    {
        switch (action)
        {
            case "back":
                if (pane.BackHistory.Count == 0) return;
                pane.RenamingName = null;
                if (isRemote) await LoadRemotePaneAsync(pane.BackHistory.Pop(), pushHistory: false);
                else { LoadLocalPane(pane.BackHistory.Pop(), pushHistory: false); await RebuildSchemaAsync(); }
                break;

            case "up":
                if (pane.ParentPath is null) return;
                pane.RenamingName = null;
                if (isRemote) await LoadRemotePaneAsync(pane.ParentPath, pushHistory: true);
                else { LoadLocalPane(pane.ParentPath, pushHistory: true); await RebuildSchemaAsync(); }
                break;

            case "refresh":
                pane.RenamingName = null;
                if (isRemote) await LoadRemotePaneAsync(pane.CurrentPath, pushHistory: false, reloadRoots: true);
                else { pane.Roots = LocalFileBrowser.GetRoots(); LoadLocalPane(pane.CurrentPath, pushHistory: false); await RebuildSchemaAsync(); }
                break;

            case "navigate":
            {
                string target = Str(value) ?? string.Empty;
                pane.RenamingName = null;
                if (isRemote) await LoadRemotePaneAsync(target, pushHistory: true);
                else { LoadLocalPane(target, pushHistory: true); await RebuildSchemaAsync(); }
                break;
            }

            case "peer" when isRemote:
                _transferPeerId = Str(value);
                _remotePane.BackHistory.Clear();
                _remotePane.SelectedNames.Clear();
                _remotePane.RenamingName = null;
                _remotePane.Page = 0;
                _ = LoadRemotePaneAsync(null, pushHistory: false, resetHistory: true);
                await RebuildSchemaAsync();
                break;

            case "open" when !string.IsNullOrEmpty(rowId):
            {
                var entry = pane.Entries.FirstOrDefault(e => e.Name == rowId && e.IsDir);
                if (entry is null) return;
                pane.RenamingName = null;
                if (isRemote) await LoadRemotePaneAsync(entry.FullPath, pushHistory: true);
                else { LoadLocalPane(entry.FullPath, pushHistory: true); await RebuildSchemaAsync(); }
                break;
            }

            case "toggle_select" when !string.IsNullOrEmpty(rowId):
            {
                bool on = value is { ValueKind: JsonValueKind.True };
                if (on) pane.SelectedNames.Add(rowId);
                else pane.SelectedNames.Remove(rowId);
                await RebuildSchemaAsync();
                break;
            }

            case "select_all":
            {
                bool on = value is { ValueKind: JsonValueKind.True };
                if (on) { foreach (var e in pane.Entries) pane.SelectedNames.Add(e.Name); }
                else pane.SelectedNames.Clear();
                await RebuildSchemaAsync();
                break;
            }

            case "send":
                EnqueueSelected(isRemote ? DirectTransferDirection.Download : DirectTransferDirection.Upload);
                await RebuildSchemaAsync();
                break;

            case "mkdir" when !string.IsNullOrWhiteSpace(pane.CurrentPath):
                try
                {
                    string createdName;
                    if (isRemote)
                    {
                        if (CreateRemoteClient() is not { } client) return;
                        (createdName, _) = await client.FsCreateUniqueFolderAsync(pane.CurrentPath, CancellationToken.None);
                        await LoadRemotePaneAsync(pane.CurrentPath, pushHistory: false);
                    }
                    else
                    {
                        (createdName, _) = LocalFileBrowser.CreateUniqueFolder(pane.CurrentPath);
                        LoadLocalPane(pane.CurrentPath, pushHistory: false);
                    }
                    pane.RenamingName = createdName;
                    await RebuildSchemaAsync();
                }
                catch (Exception ex)
                {
                    _notices?.Show(ex.Message, UiNotifySeverities.Error);
                }
                break;

            case "rename_start" when !string.IsNullOrEmpty(rowId):
                pane.RenamingName = rowId;
                await RebuildSchemaAsync();
                break;

            case "rename_cancel":
                pane.RenamingName = null;
                await RebuildSchemaAsync();
                break;

            case "rename_commit" when !string.IsNullOrEmpty(rowId):
            {
                string newName = (Str(value) ?? string.Empty).Trim();
                pane.RenamingName = null;
                if (string.IsNullOrEmpty(newName) || newName == rowId)
                {
                    await RebuildSchemaAsync();
                    return;
                }
                try
                {
                    if (isRemote)
                    {
                        if (CreateRemoteClient() is not { } client) return;
                        await client.FsRenameAsync(pane.CurrentPath, rowId, newName, CancellationToken.None);
                        await LoadRemotePaneAsync(pane.CurrentPath, pushHistory: false);
                    }
                    else
                    {
                        LocalFileBrowser.RenameItem(pane.CurrentPath, rowId, newName);
                        LoadLocalPane(pane.CurrentPath, pushHistory: false);
                        await RebuildSchemaAsync();
                    }
                }
                catch (Exception ex)
                {
                    _notices?.Show(ex.Message, UiNotifySeverities.Error);
                    await RebuildSchemaAsync();
                }
                break;
            }

            case "delete" when !string.IsNullOrEmpty(rowId):
                try
                {
                    if (isRemote)
                    {
                        if (CreateRemoteClient() is not { } client) return;
                        await client.FsDeleteAsync(pane.CurrentPath, rowId, CancellationToken.None);
                        pane.SelectedNames.Remove(rowId);
                        await LoadRemotePaneAsync(pane.CurrentPath, pushHistory: false);
                    }
                    else
                    {
                        LocalFileBrowser.DeleteItem(pane.CurrentPath, rowId);
                        pane.SelectedNames.Remove(rowId);
                        LoadLocalPane(pane.CurrentPath, pushHistory: false);
                        await RebuildSchemaAsync();
                    }
                }
                catch (Exception ex)
                {
                    _notices?.Show(ex.Message, UiNotifySeverities.Error);
                }
                break;
        }
    }

    private static RemotePeerSyncTarget? CreateRemoteClient()
    {
        if (string.IsNullOrEmpty(_transferPeerId)) return null;
        var addrs = BuildPeerAddresses(_transferPeerId);
        if (addrs.Count == 0) return null;
        string peerLabel = BuildPeerOptions().FirstOrDefault(p => p.Id == _transferPeerId)?.Label ?? _transferPeerId;
        return new RemotePeerSyncTarget(peerLabel, _transferPeerId, addrs, _settings.DeviceId, LocalDeviceName(), _hashCache, _transfers);
    }

    private static async Task HandlePaneItemActionAsync(FilePaneState pane, bool isRemote, string action, string itemName, JsonElement? value)
    {
        if (action == "select")
        {
            if (string.IsNullOrWhiteSpace(pane.CurrentPath))
            {
                var drive = pane.Entries.FirstOrDefault(e => e.Name == itemName && e.IsDir);
                if (drive is null) return;
                if (isRemote)
                    await LoadRemotePaneAsync(drive.FullPath, pushHistory: true);
                else
                {
                    LoadLocalPane(drive.FullPath, pushHistory: true);
                    await RebuildSchemaAsync();
                }
                return;
            }
            if (!pane.SelectedNames.Add(itemName))
                pane.SelectedNames.Remove(itemName);
            await RebuildSchemaAsync();
        }
        else if (action == "open")
        {
            var entry = pane.Entries.FirstOrDefault(e => e.Name == itemName && e.IsDir);
            if (entry is null) return;
            if (isRemote)
                await LoadRemotePaneAsync(entry.FullPath, pushHistory: true);
            else
            {
                LoadLocalPane(entry.FullPath, pushHistory: true);
                await RebuildSchemaAsync();
            }
        }
    }

    private static void ToggleSelectAll(FilePaneState pane)
    {
        if (pane.Entries.Count == 0) return;
        bool allSelected = pane.Entries.All(e => pane.SelectedNames.Contains(e.Name));
        if (allSelected) pane.SelectedNames.Clear();
        else
        {
            foreach (var e in pane.Entries) pane.SelectedNames.Add(e.Name);
        }
    }

    private static async Task ConfirmMkdirAsync()
    {
        if (_mkdirDraft is null) return;
        string name = _mkdirDraft.Name.Trim();
        if (string.IsNullOrEmpty(name))
        {
            _notices?.Show(Tr("请输入文件夹名称", "Enter folder name"), UiNotifySeverities.Warning);
            return;
        }

        try
        {
            if (_mkdirDraft.IsRemote)
            {
                if (string.IsNullOrEmpty(_transferPeerId)) return;
                var addrs = BuildPeerAddresses(_transferPeerId);
                string peerLabel = BuildPeerOptions().FirstOrDefault(p => p.Id == _transferPeerId)?.Label ?? _transferPeerId;
                var client = new RemotePeerSyncTarget(peerLabel, _transferPeerId, addrs, _settings.DeviceId, LocalDeviceName(), _hashCache, _transfers);
                await client.FsMkdirAsync(_mkdirDraft.ParentPath, name, CancellationToken.None);
                _overlay = ActiveSyncOverlay.None;
                _mkdirDraft = null;
                await LoadRemotePaneAsync(_remotePane.CurrentPath, pushHistory: false);
            }
            else
            {
                LocalFileBrowser.CreateDirectory(_mkdirDraft.ParentPath, name);
                _overlay = ActiveSyncOverlay.None;
                _mkdirDraft = null;
                LoadLocalPane(_localPane.CurrentPath, pushHistory: false);
                await RebuildSchemaAsync();
            }
        }
        catch (Exception ex)
        {
            _notices?.Show(ex.Message, UiNotifySeverities.Error);
        }
    }

    private static void EnqueueSelected(DirectTransferDirection direction)
    {
        if (string.IsNullOrEmpty(_transferPeerId)) return;
        var addrs = BuildPeerAddresses(_transferPeerId);
        if (addrs.Count == 0)
        {
            _notices?.Show(Tr("设备离线", "Peer offline"), UiNotifySeverities.Warning);
            return;
        }

        var srcPane = direction == DirectTransferDirection.Upload ? _localPane : _remotePane;
        var dstPane = direction == DirectTransferDirection.Upload ? _remotePane : _localPane;
        if (string.IsNullOrWhiteSpace(dstPane.CurrentPath))
        {
            _notices?.Show(Tr("请先进入目标目录", "Open a destination folder first"), UiNotifySeverities.Warning);
            return;
        }

        var selected = srcPane.Entries.Where(e => srcPane.SelectedNames.Contains(e.Name)).ToList();
        if (selected.Count == 0) return;

        string peerName = BuildPeerOptions().FirstOrDefault(p => p.Id == _transferPeerId)?.Label ?? _transferPeerId;
        string myName = LocalDeviceName();
        foreach (var item in selected)
        {
            _transferQueue.Enqueue(direction, _transferPeerId, peerName, addrs, _settings.DeviceId, myName, item, dstPane.CurrentPath);
        }
        srcPane.SelectedNames.Clear();
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(
            a.TrimEnd('/', '\\'),
            b.TrimEnd('/', '\\'),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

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
            HasFill: _hasFill,
            HasFileBrowser: _hasFileBrowser,
            LocalDeviceName: LocalDeviceName(),
            LocalPane: _localPane,
            RemotePane: _remotePane,
            TransferPeerId: _transferPeerId,
            Transfers: _transferQueue.Snapshot(),
            MkdirDraft: _mkdirDraft);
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
