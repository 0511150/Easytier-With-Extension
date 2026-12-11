using System.Net;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using PeerSpeedTest.Engine;
using static EasyTierExt.Contracts.Localization.Lang;

namespace PeerSpeedTest;

internal static class Program
{
    private const string MainMenuId = "main";
    private const int MaxHistory = 200;
    private const int PingCount = 20;
    private const int PingIntervalMs = 50;

    private static readonly object StateLock = new();

    private static SpeedSettings _settings = new();
    private static List<HistoryEntry> _history = [];
    private static JsonFileStore _store = null!;

    private static PluginHost? _host;
    /// <summary>临时反馈（连接宿主后创建）：主程序支持时取消 / 失败的结果改为顶栏通知。</summary>
    private static PluginNotifier? _notices;
    private static SpeedTestServer? _server;
    private static List<HostNetworkStatus> _networks = [];
    private static List<ServicePeerInfo> _servicePeers = [];
    private static readonly Dictionary<string, string> LastResults = new(StringComparer.Ordinal);

    // 测速任务生命周期（状态机）与纯界面状态分开：折叠曲线、展开记录、切换页面都不会影响后台测速
    private static readonly SpeedTestStateMachine Machine = new();
    private static CancellationTokenSource? _runCts;
    private static bool? _curveExpanded;
    private static string? _expandedHistoryId;

    // 界面推送：新主程序只推送变化的值；旧主程序在结构变化时重新提交 Schema
    private static bool _modern;
    private static bool _titleBarTools;

    /// <summary>“测速记录”浮层是否打开（新布局）。</summary>
    private static bool _historyOpen;
    private static readonly SemaphoreSlim RenderGate = new(1, 1);
    private static int _renderQueued;
    private static readonly Dictionary<string, string> Pushed = new(StringComparer.Ordinal);
    private static string? _legacySignature;

    // 他人发来的测速请求
    private static readonly ConsentPrompt<ConsentRequest> Consent = new(
        RebuildSchemaAsync,
        // 主程序支持全局浮层时请求直接弹在当前页面上，不跳转
        () => _host!.HasUiFeature(UiFeatures.GlobalOverlay) ? Task.CompletedTask : _host.NavigateToAsync(MainMenuId),
        text => UpdateValuesAsync(new() { [ConsentPrompt<ConsentRequest>.StatusKey] = text }),
        (r, left) => Tr($"{SpeedTestUi.Who(r.Hostname, r.RemoteIp)} 请求与你测速：上传 15 秒 + 下载 15 秒 · {left} 秒后自动拒绝",
            $"{SpeedTestUi.Who(r.Hostname, r.RemoteIp)} wants to run a speed test with you: 15 s upload + 15 s download · Auto-declines in {left} s"),
        StateLock);

    public static async Task Main(string[] args)
    {
        var launch = PluginLaunchArgs.Parse(args, "peer-speedtest");
        _store = new JsonFileStore(launch.DataDirectory, StateLock);
        _settings = _store.Load<SpeedSettings>("settings.json") ?? new SpeedSettings();
        _settings.Normalize();
        _history = _store.Load<List<HistoryEntry>>("history.json") ?? [];
        if (AssignHistoryIds(_history)) _store.Save("history.json", _history);

        _host = new PluginHost(launch, new PluginHostEvents
        {
            NetworksChanged = ev =>
            {
                _networks = ev.Networks;
                ApplyServerBindings();
                RequestRender();
                return Task.CompletedTask;
            },
            DiscoveryUpdated = ev =>
            {
                _servicePeers = ev.ServicePeers;
                RequestRender();
                return Task.CompletedTask;
            },
            UiAction = PluginHostEvents.ForMenu(MainMenuId, HandleUiActionAsync)
        });
        await _host.ConnectAsync();
        _notices = new PluginNotifier(_host, (_, _) => { });
        _modern = SpeedTestUi.SupportsModern(_host.HasUiFeature);
        _titleBarTools = _modern && _host.HasUiFeature(UiFeatures.TitleControls);
        _networks = await _host.GetNetworksAsync();

        // 自己正在测速或已有待确认请求时直接拒绝，避免两路测速互相干扰
        // 来自本机信任网络（高级设置“完全信任该网络”）的请求直接同意，不弹确认
        _server = new SpeedTestServer((request, ct) =>
            TrustedPairing.Decide(_networks, request.RemoteIp, auto: false) == PairRequestDecision.AutoAccept
                ? Task.FromResult(!Machine.IsActive)
                : Consent.AskAsync(request, TimeSpan.FromMilliseconds(SpeedProtocol.ConsentTimeoutMs), ct, canAsk: () => !Machine.IsActive),
            legacyListeners: !_host.SupportsGateway || PortGatewayProtocol.LegacyPortsEnabled);
        _server.ActivityChanged += RequestRender;
        // 先登记统一端口网关，再登记发现（发现广播里的 gw 以网关登记为准）
        if (_host.SupportsGateway) await _server.StartGatewayAsync(_host);
        ApplyServerBindings();

        await RebuildSchemaAsync();
        await _host.RegisterDiscoveryAsync(SpeedProtocol.DefaultPort, new Dictionary<string, object>
        {
            ["v"] = SpeedProtocol.Version,
            [SpeedProtocol.MetaMaxStreams] = SpeedProtocol.MaxStreams
        });
        _servicePeers = await _host.GetServicePeersAsync();
        RequestRender();

        await _host.Exited;

        lock (StateLock) _runCts?.Cancel();
        Consent.Cancel();
        await _server.DisposeAsync();
        await _host.DisposeAsync();
    }

    private static bool AssignHistoryIds(List<HistoryEntry> history)
    {
        bool changed = false;
        foreach (var h in history.Where(h => string.IsNullOrEmpty(h.Id)))
        {
            h.Id = Guid.NewGuid().ToString("N")[..12];
            changed = true;
        }
        return changed;
    }

    // ---------------- 用户操作 ----------------

    private static async Task HandleUiActionAsync(EventUiActionParams ev)
    {
        if (Consent.TryHandleAction(ev.Key, ev.Action)) return;
        switch (ev.Key)
        {
            // 节点行“单线程 / 多线程”按钮：直接按对应线程数开始测速
            case SpeedTestUi.KeyPeers when ev.Action is SpeedTestUi.ActionTestSingle or SpeedTestUi.ActionTestMulti && !string.IsNullOrEmpty(ev.RowId):
            {
                var peer = _servicePeers.FirstOrDefault(p => RowId(p) == ev.RowId);
                if (peer is null) break;
                StartTest(peer, ev.Action == SpeedTestUi.ActionTestSingle ? 1 : SpeedProtocol.MaxStreams);
                break;
            }
            // 旧主程序（表格行“测速”）：进入页面内的配置行
            case SpeedTestUi.KeyPeers or SpeedTestUi.KeyPeersTable when ev.Action == SpeedTestUi.ActionTest && !string.IsNullOrEmpty(ev.RowId):
            {
                var peer = _servicePeers.FirstOrDefault(p => RowId(p) == ev.RowId);
                if (peer is null) break;
                int? streams = ParseStreams(ev.Value);
                if (streams is { } n) StartTest(peer, n);
                else Configure(peer);
                break;
            }
            case SpeedTestUi.KeyTask:
                HandleTaskAction(ev.Action);
                break;
            case SpeedTestUi.KeyIncoming when ev.Action == SpeedTestUi.TaskAbort:
                _server?.AbortSession();
                break;
            case SpeedTestUi.KeyMetrics when ev.Action == SpeedTestUi.TaskToggleChart:
            case SpeedTestUi.KeyToggleChart:
                ToggleChart();
                break;
            case SpeedTestUi.KeyHistory when ev.Action == SpeedTestUi.ActionToggle && !string.IsNullOrEmpty(ev.RowId):
                lock (StateLock) _expandedHistoryId = _expandedHistoryId == ev.RowId ? null : ev.RowId;
                break;
            case SpeedTestUi.KeyStreams when ParseStreams(ev.Value) is { } chosen:
                lock (StateLock) _settings.Streams = chosen;
                _store.Save("settings.json", _settings);
                break;
            case SpeedTestUi.KeyStart:
                StartConfigured(_settings.Streams);
                break;
            case SpeedTestUi.KeyCancel:
                // 旧布局的“取消 / 停止测速 / 中止被测速”共用一个按钮
                if (!CancelOwn()) _server?.AbortSession();
                break;
            case SpeedTestUi.KeyDismiss:
                lock (StateLock) Machine.Dismiss();
                break;
            case SpeedTestUi.KeyHistoryButton when _modern:
                _historyOpen = !_historyOpen;
                await RebuildSchemaAsync();
                return;
            case SpeedTestUi.SectionHistory when ev.Action == UiOverlay.DismissAction:
                if (!_historyOpen) return;
                _historyOpen = false;
                await RebuildSchemaAsync();
                return;
            case SpeedTestUi.KeyRefresh:
                _servicePeers = await _host!.GetServicePeersAsync();
                break;
            case SpeedTestUi.KeyClearHistory:
                lock (StateLock)
                {
                    _history.Clear();
                    _expandedHistoryId = null;
                }
                _store.Save("history.json", _history);
                break;
        }
        RequestRender();
    }

    private static void HandleTaskAction(string action)
    {
        if (action.StartsWith(SpeedTestUi.TaskStreamsPrefix, StringComparison.Ordinal) &&
            int.TryParse(action.AsSpan(SpeedTestUi.TaskStreamsPrefix.Length), out int n))
        {
            StartConfigured(n);
            return;
        }
        switch (action)
        {
            case SpeedTestUi.TaskCancel or SpeedTestUi.TaskStop:
                CancelOwn();
                break;
            case SpeedTestUi.TaskDismiss:
                lock (StateLock) Machine.Dismiss();
                break;
            case SpeedTestUi.TaskRetry:
            {
                ServicePeerInfo? peer;
                int streams;
                lock (StateLock)
                {
                    peer = Machine.Target is { } t ? _servicePeers.FirstOrDefault(p => RowId(p) == t.PeerId) : null;
                    streams = Machine.RequestedStreams > 0 ? Machine.RequestedStreams : _settings.Streams;
                }
                if (peer is not null) StartTest(peer, streams);
                break;
            }
        }
    }

    private static int? ParseStreams(JsonElement? value) => value switch
    {
        { ValueKind: JsonValueKind.Number } v when v.TryGetInt32(out int n) => SpeedTestStateMachine.NormalizeStreams(n),
        { ValueKind: JsonValueKind.String } s when int.TryParse(s.GetString(), out int n) => SpeedTestStateMachine.NormalizeStreams(n),
        _ => null
    };

    private static void ToggleChart()
    {
        lock (StateLock)
        {
            bool visible = SpeedTestUi.ChartVisible(BuildModel(DateTime.Now));
            _curveExpanded = !visible;
        }
    }

    // ---------------- 发起方：测速流程 ----------------

    private static bool BusyElsewhere => Consent.IsPending || _server?.CurrentSession is not null;

    private static SpeedTestTarget ToTarget(ServicePeerInfo p) => new(
        RowId(p), p.Hostname, p.Ipv4, p.RouteType, p.NetworkName, SpeedFormat.Latency(p.LatencyMs), MaxStreams(p));

    /// <summary>对端声明的线程上限（<c>meta.max_streams</c>）；v2 对端没有该字段时按 8 线程（服务端最多同时 32 条数据连接）。</summary>
    internal static int MaxStreams(ServicePeerInfo p) =>
        p.Meta.ValueKind == JsonValueKind.Object && p.Meta.TryGetProperty(SpeedProtocol.MetaMaxStreams, out var v) &&
        v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)
            ? Math.Clamp(n, 1, SpeedProtocol.MaxStreams)
            : SpeedProtocol.MaxStreams;

    private static bool Compatible(ServicePeerInfo p) => ServicePeerMeta.Version(p, fallback: 1) >= SpeedProtocol.Version;

    private static void Configure(ServicePeerInfo peer)
    {
        if (!Compatible(peer) || BusyElsewhere) return;
        lock (StateLock) Machine.Configure(ToTarget(peer));
    }

    private static void StartTest(ServicePeerInfo peer, int streams)
    {
        if (!Compatible(peer) || BusyElsewhere) return;
        lock (StateLock)
        {
            if (!Machine.Configure(ToTarget(peer))) return;
        }
        StartConfigured(streams);
    }

    /// <summary>从配置状态开始测速：记住线程选择，把耗时的测速放到后台（不占用 IPC 事件处理，“停止”随时可用）。</summary>
    private static void StartConfigured(int streams)
    {
        int runId;
        SpeedTestTarget target;
        CancellationToken token;
        lock (StateLock)
        {
            if (BusyElsewhere)
            {
                Machine.CancelConfigure();
                return;
            }
            if (Machine.Target is not { } t || Machine.Start(streams, DateTime.Now) is not { } id) return;
            runId = id;
            target = t;
            _settings.Streams = Machine.RequestedStreams;
            _curveExpanded = null;
            _runCts?.Dispose();
            _runCts = new CancellationTokenSource();
            token = _runCts.Token;
        }
        _store.Save("settings.json", _settings);
        var peer = _servicePeers.FirstOrDefault(p => RowId(p) == target.PeerId);
        _ = Task.Run(() => RunTestAsync(peer, target, runId, Machine.Streams, token));
        _ = Task.Run(() => PendingTickerAsync(runId, token));
    }

    /// <summary>取消本机的测速（配置中则放弃配置）。没有本机测速时返回 false。</summary>
    private static bool CancelOwn()
    {
        lock (StateLock)
        {
            if (Machine.Phase == SpeedTestPhase.Configuring) return Machine.CancelConfigure();
            if (!Machine.IsActive) return false;
            Machine.Cancel();
            _runCts?.Cancel();
            return true;
        }
    }

    /// <summary>等待同意期间每秒刷新倒计时，并做兜底超时检查。</summary>
    private static async Task PendingTickerAsync(int runId, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            lock (StateLock)
            {
                if (Machine.RunId != runId || Machine.Phase != SpeedTestPhase.Pending) return;
                if (Machine.CheckTimeout(DateTime.Now)) _runCts?.Cancel();
            }
            RequestRender();
        }
    }

    private static async Task RunTestAsync(ServicePeerInfo? peer, SpeedTestTarget target, int runId, int streams, CancellationToken ct)
    {
        var entry = new HistoryEntry
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Time = DateTime.Now,
            NetworkName = target.NetworkName,
            Hostname = target.Hostname,
            Ipv4 = target.Ipv4,
            RouteType = target.RouteType,
            Streams = streams
        };
        var upSamples = new List<SpeedSample>();
        var downSamples = new List<SpeedSample>();

        RequestRender();
        bool accepted = false;
        try
        {
            if (!IPAddress.TryParse(target.Ipv4, out var ip))
                throw new SpeedTestException(Tr("对方虚拟 IP 无效", "Invalid virtual IP for the other device"));
            var network = _networks.FirstOrDefault(n => n.NetworkId == peer?.NetworkId);
            IPAddress? local = HostNetworks.ParseAddress(network?.Ipv4);
            string myName = string.IsNullOrWhiteSpace(network?.Hostname) ? Environment.MachineName : network!.Hostname;

            await using var client = new SpeedTestClient(ip,
                peer is null ? SpeedProtocol.DefaultPort : PortGatewayClient.ResolvePort(peer, SpeedProtocol.DefaultPort),
                local,
                peer is null ? null : PortGatewayClient.ResolveService(peer, SpeedTestServer.GatewayService));
            await client.RequestSessionAsync(myName, ct);
            accepted = true;
            lock (StateLock) Machine.Accept(runId);
            RequestRender();

            var ping = await client.PingAsync(PingCount, PingIntervalMs, ct);
            if (ping.Received == 0) throw new SpeedTestException(Tr("延迟测试无响应", "No response to the latency test"));
            lock (StateLock) Machine.SetPing(runId, ping);
            entry.PingMs = ping.AvgMs;
            entry.JitterMs = ping.JitterMs;

            Advance(runId, SpeedTestStage.Upload);
            var up = await client.UploadAsync(streams, SpeedProtocol.PhaseDurationMs, s => OnSample(runId, SpeedTestStage.Upload, upSamples, s), ct);
            lock (StateLock) Machine.SetUpload(runId, up);
            entry.UpMbps = up.AverageBps / 1e6;
            entry.SentBytes = up.TotalBytes;

            Advance(runId, SpeedTestStage.Download);
            var down = await client.DownloadAsync(streams, SpeedProtocol.PhaseDurationMs, s => OnSample(runId, SpeedTestStage.Download, downSamples, s), ct);
            lock (StateLock) Machine.SetDownload(runId, down);
            entry.DownMbps = down.AverageBps / 1e6;
            entry.ReceivedBytes = down.TotalBytes;

            lock (StateLock) Machine.Complete(runId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (StateLock)
            {
                // 用户取消时状态机已是“已取消”；兜底超时时已是“失败”
                if (Machine.RunId == runId && Machine.IsActive) Machine.Cancel(runId);
                entry.Error = Machine.RunId == runId && Machine.Phase == SpeedTestPhase.Failed ? Machine.Message : Tr("已取消", "Canceled");
            }
        }
        catch (SpeedTestException ex)
        {
            entry.Error = ex.Message;
            lock (StateLock)
            {
                if (ex.IsTimeout && !accepted) Machine.Timeout(runId, ex.Message);
                else Machine.Fail(runId, ex.Message);
            }
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidDataException or TimeoutException)
        {
            entry.Error = Tr("连接中断", "Connection lost");
            lock (StateLock) Machine.Fail(runId, entry.Error);
        }

        // 只保存实际采到的数据：失败 / 取消时保留已经采到的部分，没有采样的方向不保存
        entry.UpCurve = HistoryEntry.ToCurve(upSamples);
        entry.DownCurve = HistoryEntry.ToCurve(downSamples);

        lock (StateLock)
        {
            _history.Insert(0, entry);
            if (_history.Count > MaxHistory) _history.RemoveRange(MaxHistory, _history.Count - MaxHistory);
            for (int i = HistoryEntry.MaxCurves; i < _history.Count; i++)
            {
                _history[i].UpCurve = null;
                _history[i].DownCurve = null;
            }
            LastResults[target.PeerId] = entry.Summary();
        }
        _store.Save("history.json", _history);
        NotifyOutcome(runId);
        RequestRender();
    }

    /// <summary>
    /// 主程序支持 <c>ui.notify</c> 时：已取消 / 失败 / 等待超时弹出一行通知并回到空闲（记录里仍有这一次的结果）；
    /// 旧主程序上保持原来的结果行（带“重试 / 关闭”）。
    /// </summary>
    private static void NotifyOutcome(int runId)
    {
        if (_notices is not { Enabled: true } notices) return;
        (string Text, string Severity)? notice;
        lock (StateLock)
        {
            if (Machine.RunId != runId) return;
            notice = SpeedTestUi.OutcomeNotice(Machine.Snapshot());
            if (notice is null) return;
            Machine.Dismiss();
        }
        notices.Show(notice.Value.Text, notice.Value.Severity);
    }

    private static void Advance(int runId, SpeedTestStage stage)
    {
        lock (StateLock) Machine.Advance(runId, stage);
        RequestRender();
    }

    private static void OnSample(int runId, SpeedTestStage stage, List<SpeedSample> own, SpeedSample sample)
    {
        own.Add(sample);
        lock (StateLock) Machine.AddSample(runId, stage, sample);
        RequestRender();
    }

    // ---------------- 服务端 ----------------

    private static void ApplyServerBindings()
    {
        _server?.SetBindAddresses(HostNetworks.RunningAddresses(_networks));
    }

    // ---------------- 界面 ----------------

    private static SpeedPageModel BuildModel(DateTime now)
    {
        // 调用方持有 StateLock
        var peers = _servicePeers
            .OrderBy(p => p.NetworkName, StringComparer.CurrentCulture)
            .ThenBy(p => p.Hostname, StringComparer.CurrentCulture)
            .Select(p => new PeerView(RowId(p), p.NetworkName, p.Hostname, p.Ipv4, p.RouteType, SpeedFormat.Latency(p.LatencyMs),
                Compatible(p), MaxStreams(p), LastResults.GetValueOrDefault(RowId(p))))
            .ToList();

        IncomingView? incoming = _server?.CurrentSession is { } s ? new IncomingView(s.Hostname, s.RemoteIp.ToString()) : null;
        string? notice = _server?.LastBindError is { } err ? Tr($"本机测速服务异常：{err}", $"Speed test service error on this device: {err}")
            : (_server?.ListeningCount ?? 0) == 0 ? Tr("暂无在线虚拟网络", "No network online") : null;

        return new SpeedPageModel(Machine.Snapshot(), peers, incoming, BusyElsewhere, notice, _history.ToList(),
            _curveExpanded, _expandedHistoryId, _settings.Streams, now, _historyOpen, _titleBarTools);
    }

    /// <summary>请求刷新界面：多次请求合并为一次，按顺序执行。</summary>
    private static void RequestRender()
    {
        if (Interlocked.Exchange(ref _renderQueued, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await RenderGate.WaitAsync();
            try
            {
                Interlocked.Exchange(ref _renderQueued, 0);
                await Quietly.RunAsync(RenderNowAsync);
            }
            finally
            {
                RenderGate.Release();
            }
        });
    }

    private static async Task RenderNowAsync()
    {
        if (_host is not { IsConnected: true }) return;
        SpeedPageModel model;
        lock (StateLock) model = BuildModel(DateTime.Now);

        if (!_modern)
        {
            string signature = SpeedTestUi.StructureSignature(model);
            if (signature != _legacySignature)
            {
                _legacySignature = signature;
                await _host.SetSchemaAsync(MainMenuId, SpeedTestUi.BuildSchema(model, false, Consent.BuildSection(Tr("测速请求", "Speed test request"))));
                Pushed.Clear();
            }
        }
        await PushValuesAsync(SpeedTestUi.BuildValues(model, _modern));
    }

    private static async Task PushValuesAsync(Dictionary<string, object?> values)
    {
        var changed = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            string json = JsonSerializer.Serialize(value);
            if (Pushed.TryGetValue(key, out var old) && old == json) continue;
            Pushed[key] = json;
            changed[key] = value;
        }
        if (changed.Count > 0) await UpdateValuesAsync(changed);
    }

    /// <summary>重新提交整页 Schema（启动、对端请求确认出现 / 消失时）。</summary>
    private static async Task RebuildSchemaAsync()
    {
        if (_host is not { IsConnected: true }) return;
        await RenderGate.WaitAsync();
        try
        {
            SpeedPageModel model;
            lock (StateLock) model = BuildModel(DateTime.Now);
            _legacySignature = SpeedTestUi.StructureSignature(model);
            await _host.SetSchemaAsync(MainMenuId, SpeedTestUi.BuildSchema(model, _modern, Consent.BuildSection(Tr("测速请求", "Speed test request"))));
            Pushed.Clear();
            await PushValuesAsync(SpeedTestUi.BuildValues(model, _modern));
        }
        finally
        {
            RenderGate.Release();
        }
    }

    private static Task UpdateValuesAsync(Dictionary<string, object?> values) =>
        _host?.UpdateValuesAsync(MainMenuId, values) ?? Task.CompletedTask;

    private static string RowId(ServicePeerInfo p) => $"{p.NetworkId}|{p.Ipv4}";
}
