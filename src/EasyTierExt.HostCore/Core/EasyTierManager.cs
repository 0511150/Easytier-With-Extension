using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Platform;

namespace EasyTierExt.HostCore.Core;

public sealed class EasyTierManager : IAsyncDisposable
{
    private readonly string _coreExePath;
    private readonly string _cliExePath;
    private readonly string _runtimeConfigDir;
    private readonly IChildProcessGuard _jobObject;
    private readonly ICoreProcessHost _coreHost;
    private readonly bool _ownsCoreHost;
    private readonly ConcurrentDictionary<string, RunningInstance> _instances = new();
    private readonly ConcurrentDictionary<string, Queue<string>> _logs = new();
    private readonly object _portLock = new();
    private int _nextRpcPort = 15890;
    private bool _disposed;

    public event Action<List<HostNetworkStatus>>? NetworksChanged;
    public event Action<string, List<HostPeerInfo>>? PeersUpdated;
    public event Action<string, string>? LogAppended;

    /// <summary>核心不是因为用户停止而退出（配置错误、端口被占、崩溃、特权助手断开等）。在核心回调线程上触发。</summary>
    public event Action<UnexpectedCoreExit>? CoreExitedUnexpectedly;

    /// <param name="baseDirectory">程序目录（核心默认位于其下的 core 目录）。</param>
    /// <param name="jobObject">托管由主程序直接启动的子进程（配置检查、直接启动的核心）。</param>
    /// <param name="coreDirOverride">核心目录（测试用）。</param>
    /// <param name="dataRootDirectory">数据目录：运行时配置写入其下的 config/networks，特权助手的 socket 位于其下的 run。</param>
    /// <param name="coreHost">启动核心的方式；为 null 时按平台与权限选择（<see cref="CoreProcessHosts.CreateForCurrentPlatform"/>），并随本对象释放。</param>
    public EasyTierManager(
        string baseDirectory,
        IChildProcessGuard jobObject,
        string? coreDirOverride = null,
        string? dataRootDirectory = null,
        ICoreProcessHost? coreHost = null)
    {
        var coreDir = coreDirOverride ?? Path.Combine(baseDirectory, "core");
        var dataRoot = dataRootDirectory ?? baseDirectory;
        _runtimeConfigDir = Path.Combine(dataRoot, "config", "networks");
        _jobObject = jobObject;
        _ownsCoreHost = coreHost is null;
        _coreHost = coreHost ?? CoreProcessHosts.CreateForCurrentPlatform(coreDir, dataRoot, jobObject);
        _coreExePath = _coreHost.CoreExePath;
        _cliExePath = _coreHost.CliExePath;
    }

    public bool IsCoreAvailable => _coreHost.IsCoreAvailable;

    /// <summary>核心的启动方式，例如“本机直接启动”或“特权助手（pkexec）”。</summary>
    public string CoreLaunchDescription => _coreHost.Description;

    /// <summary>
    /// 启动时调用：提前让核心启动环境就绪。经特权助手启动时此刻就弹出管理员授权（而不是等第一次启动网络）；
    /// 直接启动与常驻助手可直连的情况几乎是空操作。授权被拒绝或失败不会抛异常，返回的 <see cref="CoreHostPrepareResult.Message"/>
    /// 说明原因，之后启动网络仍会重新尝试授权。
    /// </summary>
    public async Task<CoreHostPrepareResult> PrepareCoreHostAsync(CancellationToken ct = default)
    {
        try
        {
            await _coreHost.PrepareAsync(ct).ConfigureAwait(false);
            var note = _coreHost is HelperCoreProcessHost { DaemonFailure: { } failure }
                ? $"常驻特权助手不可用（{failure}），已改用{_coreHost.Description}。"
                : $"核心启动方式：{_coreHost.Description}。";
            return new CoreHostPrepareResult(true, note);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new CoreHostPrepareResult(false, $"未能获得管理员权限：{ex.Message}（启动网络时会再次询问）");
        }
    }

    public IReadOnlyList<string> GetLogs(string networkId)
    {
        if (!_logs.TryGetValue(networkId, out var q))
        {
            return [];
        }
        lock (q)
        {
            return [.. q];
        }
    }

    public void ClearLogs(string networkId)
    {
        if (_logs.TryGetValue(networkId, out var q))
        {
            lock (q)
            {
                q.Clear();
            }
        }
    }

    public List<HostNetworkStatus> GetNetworkStatuses(IEnumerable<NetworkProfile> profiles)
    {
        var list = new List<HostNetworkStatus>();
        foreach (var profile in profiles)
        {
            if (_instances.TryGetValue(profile.NetworkId, out var inst) && inst.IsRunning)
            {
                list.Add(inst.ToStatus());
            }
            else
            {
                list.Add(new HostNetworkStatus
                {
                    NetworkId = profile.NetworkId,
                    NetworkName = profile.NetworkName,
                    DisplayName = profile.DisplayName,
                    Running = false,
                    Hostname = profile.Hostname
                });
            }
        }
        return list;
    }

    public List<HostPeerInfo> GetPeers(string? networkId = null, bool includeSelf = false)
    {
        var result = new List<HostPeerInfo>();
        if (!string.IsNullOrWhiteSpace(networkId))
        {
            if (_instances.TryGetValue(networkId, out var inst))
            {
                result.AddRange(inst.GetPeersSnapshot().Where(p => includeSelf || !p.IsSelf));
            }
            return includeSelf ? [.. result.OrderByDescending(p => p.IsSelf)] : result;
        }

        foreach (var inst in _instances.Values)
        {
            result.AddRange(inst.GetPeersSnapshot().Where(p => includeSelf || !p.IsSelf));
        }
        return includeSelf ? [.. result.OrderByDescending(p => p.IsSelf)] : result;
    }

    public async Task StartNetworkAsync(NetworkProfile profile, Func<IReadOnlyList<NetworkProfile>> allProfilesProvider)
    {
        if (!IsCoreAvailable)
        {
            throw new FileNotFoundException($"找不到核心程序: {_coreExePath}");
        }

        NetworkConfigToml.EnsureGenerated(profile);
        ThrowIfConflicts(profile);

        await StopNetworkAsync(profile.NetworkId, allProfilesProvider);

        // 状态查询始终由主程序直接执行 easytier-cli
        LocalCoreProcessHost.TryEnsureExecutable(_cliExePath);
        var rpcPort = AllocateFreeTcpPort();
        var devName = NetworkConfigToml.ResolveRuntimeDeviceName(
            profile.ConfigToml,
            [.. _instances.Values.Select(i => i.DevName).OfType<string>()]);
        var configPath = WriteRuntimeConfig(profile, devName);

        var networkId = profile.NetworkId;
        var inst = new RunningInstance(profile, rpcPort, devName, new CancellationTokenSource());

        if (_coreHost is HelperCoreProcessHost { RequiresElevationPrompt: true })
        {
            AppendLog(networkId, $"[Host] 正在通过{_coreHost.Description}请求管理员授权以启动核心…");
        }

        ICoreProcess core;
        try
        {
            // 输出与退出回调先暂存，等“启动实例”日志写入后再按顺序处理
            core = await _coreHost.StartAsync(new CoreLaunchRequest
            {
                NetworkId = networkId,
                ConfigPath = configPath,
                RpcPort = rpcPort,
                DevName = devName,
                OnOutput = (line, isError) => inst.Post(() => AppendLog(networkId, isError ? $"[ERR] {line}" : line)),
                OnExited = exitCode => inst.Post(() => OnCoreExited(inst, exitCode, allProfilesProvider))
            });
        }
        catch (Exception ex)
        {
            inst.CancelPolling();
            inst.Cts.Dispose();
            DeleteRuntimeConfig(networkId);
            AppendLog(networkId, $"[Host] 启动实例失败：{ex.Message}");
            throw;
        }

        inst.Core = core;
        _instances[networkId] = inst;

        AppendLog(networkId, FormatStartLogLine(profile.DisplayName, devName, rpcPort, core.Id, _coreHost.Description, OperatingSystem.IsWindows()));
        inst.OpenGate();

        _ = Task.Run(() => PollLoopAsync(inst, allProfilesProvider));
        NetworksChanged?.Invoke(GetNetworkStatuses(allProfilesProvider()));
    }

    /// <summary>
    /// 与正在运行的其他网络冲突（虚拟 IP、网段、监听端口）时不启动：记日志并抛出 <see cref="NetworkStartConflictException"/>。
    /// 正在运行的同一网络保持不动，配置也不改，由用户决定怎么改。
    /// </summary>
    private void ThrowIfConflicts(NetworkProfile profile)
    {
        var running = _instances.Values
            .Where(i => i.Profile.NetworkId != profile.NetworkId && i.IsRunning)
            .Select(i => new NetworkStartConflicts.RunningNetwork(i.Profile.DisplayName, i.StartedConfigToml, i.Cidr));
        var conflicts = NetworkStartConflicts.Find(profile.ConfigToml, running);
        if (conflicts.Count == 0) return;
        foreach (var c in conflicts) AppendLog(profile.NetworkId, $"[Host] 未启动：{c}");
        throw new NetworkStartConflictException(profile.DisplayName, conflicts);
    }

    /// <summary>
    /// 核心启动成功时写入日志的一行。Windows 与 2.0 之前的文字一致（核心总是本机直接启动）；
    /// Linux / macOS 另外注明启动方式（直接启动 / 特权助手），网卡由系统分配时写“系统分配”。
    /// </summary>
    public static string FormatStartLogLine(string displayName, string? devName, int rpcPort, int pid, string launchDescription, bool isWindows) =>
        isWindows
            ? $"[Host] 启动实例 {displayName} (网卡 {devName ?? "系统分配"}, RPC 127.0.0.1:{rpcPort}, PID={pid})"
            : $"[Host] 启动实例 {displayName} (网卡 {devName ?? "系统分配"}, RPC 127.0.0.1:{rpcPort}, PID={pid}, 启动方式 {launchDescription})";

    private void OnCoreExited(RunningInstance inst, int exitCode, Func<IReadOnlyList<NetworkProfile>> allProfilesProvider)
    {
        var networkId = inst.Profile.NetworkId;
        AppendLog(networkId, $"[Host] 核心进程已退出 (Code={exitCode})");
        inst.CancelPolling();
        // 只移除本实例：同一网络可能已经重新启动。移除成功说明不是用户停止的（停止时先移除实例）
        bool unexpected = _instances.TryRemove(new KeyValuePair<string, RunningInstance>(networkId, inst));
        if (unexpected) DeleteRuntimeConfig(networkId);
        NetworksChanged?.Invoke(GetNetworkStatuses(allProfilesProvider()));
        PeersUpdated?.Invoke(networkId, []);
        if (unexpected && !_disposed)
        {
            var recent = GetLogs(networkId).TakeLast(UnexpectedExitLogLines + 1).SkipLast(1).ToList();
            CoreExitedUnexpectedly?.Invoke(new UnexpectedCoreExit(networkId, inst.Profile.DisplayName, exitCode, recent));
        }
    }

    /// <summary><see cref="UnexpectedCoreExit.RecentLogs"/> 的行数。</summary>
    public const int UnexpectedExitLogLines = 8;

    public async Task StopNetworkAsync(string networkId, Func<IReadOnlyList<NetworkProfile>> allProfilesProvider)
    {
        // 核心只在启动时读取该文件，停止后不把密钥留在磁盘上
        DeleteRuntimeConfig(networkId);
        if (!_instances.TryRemove(networkId, out var inst))
        {
            return;
        }

        inst.CancelPolling();
        try
        {
            if (inst.Core is { HasExited: false } core)
            {
                await core.StopAsync(TimeSpan.FromSeconds(3));
            }
        }
        catch
        {
        }
        finally
        {
            inst.Cts.Dispose();
        }

        AppendLog(networkId, "[Host] 实例已停止");
        NetworksChanged?.Invoke(GetNetworkStatuses(allProfilesProvider()));
        PeersUpdated?.Invoke(networkId, []);
    }

    private async Task PollLoopAsync(RunningInstance inst, Func<IReadOnlyList<NetworkProfile>> allProfilesProvider)
    {
        var token = inst.Token;
        while (!token.IsCancellationRequested && inst.IsRunning)
        {
            try
            {
                var nodeJson = await RunCliJsonAsync(inst.RpcPort, ["node", "info"], token);
                var peersJson = await RunCliJsonAsync(inst.RpcPort, ["peer", "list"], token);

                bool networkChanged = false;
                if (!string.IsNullOrWhiteSpace(nodeJson))
                {
                    var nodeInfo = JsonSerializer.Deserialize<CliNodeInfoDto>(nodeJson);
                    if (nodeInfo is not null)
                    {
                        var cidr = nodeInfo.Ipv4Addr ?? string.Empty;
                        var ipv4 = cidr.Contains('/') ? cidr.Split('/')[0] : cidr;
                        var host = string.IsNullOrWhiteSpace(nodeInfo.Hostname) ? inst.Profile.Hostname : nodeInfo.Hostname;
                        if (inst.Ipv4 != ipv4 || inst.Cidr != cidr || inst.Hostname != host)
                        {
                            inst.Ipv4 = ipv4;
                            inst.Cidr = cidr;
                            inst.Hostname = host;
                            networkChanged = true;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(peersJson))
                {
                    var rawPeers = JsonSerializer.Deserialize<List<CliPeerDto>>(peersJson) ?? [];
                    var parsedPeers = new List<HostPeerInfo>();
                    foreach (var p in rawPeers)
                    {
                        bool isSelf = string.Equals(p.Cost, "Local", StringComparison.OrdinalIgnoreCase);

                        var peerIpv4 = (p.Ipv4 ?? string.Empty).Split('/')[0];
                        if (isSelf && string.IsNullOrWhiteSpace(peerIpv4))
                        {
                            peerIpv4 = inst.Ipv4;
                        }

                        var hostName = string.IsNullOrWhiteSpace(p.Hostname)
                            ? (isSelf ? inst.Hostname : "-")
                            : p.Hostname;

                        var routeType = isSelf
                            ? "local"
                            : ((p.Cost ?? string.Empty).Contains("p2p", StringComparison.OrdinalIgnoreCase) ? "p2p" : "relay");

                        parsedPeers.Add(new HostPeerInfo
                        {
                            NetworkId = inst.Profile.NetworkId,
                            NetworkName = inst.Profile.NetworkName,
                            PeerId = p.Id ?? string.Empty,
                            Hostname = hostName,
                            Ipv4 = peerIpv4,
                            RouteType = routeType,
                            LatencyMs = p.LatMs ?? "-",
                            LossRate = p.LossRate ?? "-",
                            NatType = p.NatType ?? "-",
                            TunnelProto = p.TunnelProto ?? "-",
                            RxBytes = p.RxBytes ?? "-",
                            TxBytes = p.TxBytes ?? "-",
                            IsSelf = isSelf
                        });
                    }

                    if (!parsedPeers.Any(x => x.IsSelf))
                    {
                        parsedPeers.Insert(0, new HostPeerInfo
                        {
                            NetworkId = inst.Profile.NetworkId,
                            NetworkName = inst.Profile.NetworkName,
                            Hostname = inst.Hostname,
                            Ipv4 = inst.Ipv4,
                            RouteType = "local",
                            IsSelf = true
                        });
                    }

                    if (inst.UpdatePeers(parsedPeers, out bool peerCountChanged))
                    {
                        if (peerCountChanged)
                        {
                            networkChanged = true;
                        }
                        PeersUpdated?.Invoke(inst.Profile.NetworkId, parsedPeers.Where(x => !x.IsSelf).ToList());
                    }
                }

                if (networkChanged)
                {
                    NetworksChanged?.Invoke(GetNetworkStatuses(allProfilesProvider()));
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }

            try
            {
                await Task.Delay(2000, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<string?> RunCliJsonAsync(int rpcPort, string[] subArgs, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _cliExePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add($"127.0.0.1:{rpcPort}");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("json");
        foreach (var arg in subArgs)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return null;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(3000);
        var output = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        await proc.WaitForExitAsync(timeoutCts.Token);
        return proc.ExitCode == 0 ? output : null;
    }

    /// <summary>写入运行时配置：按平台调整网卡名（见 <see cref="NetworkConfigToml.PrepareRuntimeToml"/>），Unix 上文件权限为 0600。</summary>
    private string WriteRuntimeConfig(NetworkProfile profile, string? devName)
    {
        CorePrivateFiles.CreateDirectory(_runtimeConfigDir, enforceMode: false);
        var path = Path.Combine(_runtimeConfigDir, $"{profile.NetworkId}.toml");
        CorePrivateFiles.WriteAllText(path, NetworkConfigToml.PrepareRuntimeToml(profile.ConfigToml, devName));
        return path;
    }

    private void DeleteRuntimeConfig(string networkId)
    {
        try { File.Delete(Path.Combine(_runtimeConfigDir, $"{networkId}.toml")); } catch { }
    }

    /// <summary>由核心检查配置语法（不需要特权，始终由主程序直接执行）；核心缺失时跳过。</summary>
    public async Task<bool> CheckConfigAsync(string toml)
    {
        if (!IsCoreAvailable) return true;

        CorePrivateFiles.CreateDirectory(_runtimeConfigDir, enforceMode: false);
        var path = Path.Combine(_runtimeConfigDir, $"check-{Guid.NewGuid():N}.tmp");
        try
        {
            await CorePrivateFiles.WriteAllTextAsync(path, toml);
            LocalCoreProcessHost.TryEnsureExecutable(_coreExePath);
            var psi = new ProcessStartInfo { FileName = _coreExePath, UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(path);
            psi.ArgumentList.Add("--disable-env-parsing");
            psi.ArgumentList.Add("--check-config");

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动核心检查配置");
            _jobObject.AssignProcess(proc);
            try
            {
                await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                proc.Kill(entireProcessTree: true);
                throw new TimeoutException("核心检查配置超时");
            }
            return proc.ExitCode == 0;
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    /// <summary>没有虚拟 IP 的远端节点（公共/中继服务器）不在节点列表中展示。</summary>
    public static bool IsVisiblePeer(HostPeerInfo peer) =>
        peer.IsSelf || (!string.IsNullOrWhiteSpace(peer.Ipv4) && peer.Ipv4 is not ("-" or "0.0.0.0"));

    private int AllocateFreeTcpPort()
    {
        lock (_portLock)
        {
            for (int i = 0; i < 200; i++)
            {
                int candidate = _nextRpcPort++;
                if (_nextRpcPort > 19000) _nextRpcPort = 15890;
                try
                {
                    using var listener = new TcpListener(IPAddress.Loopback, candidate);
                    listener.Start();
                    listener.Stop();
                    return candidate;
                }
                catch
                {
                }
            }
            return 0;
        }
    }

    private void AppendLog(string networkId, string line)
    {
        var q = _logs.GetOrAdd(networkId, _ => new Queue<string>());
        var formatted = $"[{DateTime.Now:HH:mm:ss}] {line}";
        lock (q)
        {
            q.Enqueue(formatted);
            while (q.Count > 400)
            {
                q.Dequeue();
            }
        }
        LogAppended?.Invoke(networkId, formatted);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var id in _instances.Keys.ToList())
        {
            await StopNetworkAsync(id, () => []);
        }
        if (_ownsCoreHost)
        {
            await _coreHost.DisposeAsync();
        }
    }

    private sealed class RunningInstance
    {
        private readonly object _peerLock = new();
        private readonly object _gate = new();
        private List<Action>? _deferred = [];
        private List<HostPeerInfo> _peers = [];
        private string _lastPeersSignature = string.Empty;
        private int _lastRemotePeerCount = -1;

        public RunningInstance(NetworkProfile profile, int rpcPort, string? devName, CancellationTokenSource cts)
        {
            Profile = profile;
            RpcPort = rpcPort;
            DevName = devName;
            Cts = cts;
            Token = cts.Token;
            StartTimeUtc = DateTime.UtcNow;
            Hostname = profile.Hostname;
            StartedConfigToml = profile.ConfigToml;
            _peers =
            [
                new HostPeerInfo
                {
                    NetworkId = profile.NetworkId,
                    NetworkName = profile.NetworkName,
                    Hostname = profile.Hostname,
                    Ipv4 = string.Empty,
                    RouteType = "local",
                    IsSelf = true
                }
            ];
        }

        public NetworkProfile Profile { get; }

        /// <summary>启动时的配置。之后保存的修改要重新连接才生效，冲突检查按实际运行的配置。</summary>
        public string StartedConfigToml { get; }

        /// <summary>核心启动成功后赋值。</summary>
        public ICoreProcess? Core { get; set; }
        public int RpcPort { get; }

        /// <summary>传给核心的网卡名；为 null 时由系统分配（macOS）。</summary>
        public string? DevName { get; }
        public CancellationTokenSource Cts { get; }
        public CancellationToken Token { get; }
        public DateTime StartTimeUtc { get; }
        public string Ipv4 { get; set; } = string.Empty;
        public string Cidr { get; set; } = string.Empty;
        public string Hostname { get; set; }

        public bool IsRunning => Core is { HasExited: false };

        public void CancelPolling()
        {
            try
            {
                Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>处理核心回调：<see cref="OpenGate"/> 之前暂存，之后按到达顺序串行执行。</summary>
        public void Post(Action action)
        {
            lock (_gate)
            {
                if (_deferred is not null)
                {
                    _deferred.Add(action);
                    return;
                }
                Run(action);
            }
        }

        public void OpenGate()
        {
            lock (_gate)
            {
                var pending = _deferred;
                _deferred = null;
                if (pending is null)
                {
                    return;
                }
                foreach (var action in pending)
                {
                    Run(action);
                }
            }
        }

        private static void Run(Action action)
        {
            try
            {
                action();
            }
            catch
            {
            }
        }

        public List<HostPeerInfo> GetPeersSnapshot()
        {
            lock (_peerLock)
            {
                return [.. _peers];
            }
        }

        public bool UpdatePeers(List<HostPeerInfo> peers, out bool peerCountChanged)
        {
            var sig = string.Join('|', peers.Select(p =>
                $"{p.IsSelf}:{p.PeerId}:{p.Hostname}:{p.Ipv4}:{p.RouteType}:{p.LatencyMs}:{p.LossRate}:{p.NatType}"));
            int remoteCount = peers.Count(p => !p.IsSelf);
            lock (_peerLock)
            {
                _peers = peers;
                peerCountChanged = remoteCount != _lastRemotePeerCount;
                _lastRemotePeerCount = remoteCount;

                if (sig == _lastPeersSignature)
                {
                    return false;
                }
                _lastPeersSignature = sig;
                return true;
            }
        }

        public HostNetworkStatus ToStatus()
        {
            int count;
            lock (_peerLock)
            {
                count = _peers.Count(p => !p.IsSelf);
            }
            return new HostNetworkStatus
            {
                NetworkId = Profile.NetworkId,
                NetworkName = Profile.NetworkName,
                DisplayName = Profile.DisplayName,
                Running = IsRunning,
                Ipv4 = Ipv4,
                Cidr = Cidr,
                Hostname = Hostname,
                PeerCount = count,
                UptimeSec = (long)(DateTime.UtcNow - StartTimeUtc).TotalSeconds
            };
        }
    }

    private sealed class CliNodeInfoDto
    {
        [JsonPropertyName("ipv4_addr")]
        public string? Ipv4Addr { get; set; }

        [JsonPropertyName("hostname")]
        public string? Hostname { get; set; }
    }

    private sealed class CliPeerDto
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("ipv4")]
        public string? Ipv4 { get; set; }

        [JsonPropertyName("cidr")]
        public string? Cidr { get; set; }

        [JsonPropertyName("hostname")]
        public string? Hostname { get; set; }

        [JsonPropertyName("cost")]
        public string? Cost { get; set; }

        [JsonPropertyName("lat_ms")]
        public string? LatMs { get; set; }

        [JsonPropertyName("loss_rate")]
        public string? LossRate { get; set; }

        [JsonPropertyName("rx_bytes")]
        public string? RxBytes { get; set; }

        [JsonPropertyName("tx_bytes")]
        public string? TxBytes { get; set; }

        [JsonPropertyName("tunnel_proto")]
        public string? TunnelProto { get; set; }

        [JsonPropertyName("nat_type")]
        public string? NatType { get; set; }
    }
}

/// <summary>核心意外退出：网络、退出码与退出前的最后几行日志（不含“核心进程已退出”这一行）。</summary>
public sealed record UnexpectedCoreExit(string NetworkId, string DisplayName, int ExitCode, IReadOnlyList<string> RecentLogs);
