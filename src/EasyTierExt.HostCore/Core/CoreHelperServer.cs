using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.HostCore.Platform;

namespace EasyTierExt.HostCore.Core;

/// <summary>特权助手的可注入部分（测试用）；默认值即正式运行时的行为。</summary>
public sealed class CoreHelperServerOptions
{
    /// <summary>正式运行时的核心路径：助手程序目录下的 core/easytier-core，不接受来自 socket 的路径。</summary>
    public static string DefaultCoreExePath => Path.Combine(AppContext.BaseDirectory, "core", PlatformInfo.CoreExeName);

    public string CoreExePath { get; init; } = DefaultCoreExePath;

    /// <summary>启动核心进程；参数为按核心命令行构造好的 <see cref="ProcessStartInfo"/>。</summary>
    public Func<ProcessStartInfo, Process?> StartProcess { get; init; } = Process.Start;

    /// <summary>检查主程序（--parent-pid）是否仍在运行。</summary>
    public Func<int, bool> IsParentAlive { get; init; } = CoreNative.IsProcessAlive;

    public TimeSpan ParentCheckInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>决定网卡名校验规则的平台标识。</summary>
    public string TargetRid { get; init; } = PlatformInfo.Rid;

    /// <summary>托管核心进程；为 null 时按当前平台创建并在退出时释放。</summary>
    public IChildProcessGuard? ChildProcessGuard { get; init; }

    /// <summary>等待主程序应答 helper.hello 的时间。</summary>
    public TimeSpan HelloTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 常驻守护进程模式（macOS LaunchDaemon）下的版本号：非 null 时本服务处理 <c>daemon.hello</c> 并在应答里带上该版本。
    /// 仅由 <see cref="CoreDaemon"/> 设置。
    /// </summary>
    public string? DaemonVersion { get; init; }

    /// <summary>守护进程服务的用户 uid（<c>daemon.hello</c> 应答里回报）。</summary>
    public uint DaemonUid { get; init; }

    /// <summary>
    /// 私有配置目录的父目录。非 null 时，助手启动后在其下新建 0700 目录，core.start 时把主程序随请求发来的配置内容
    /// （<see cref="CoreStartParams.ConfigText"/>）写入该目录，再让核心读取这份副本，而不是让以 root 运行的核心
    /// 按用户可控的路径打开文件（校验与打开之间路径可能被换成指向 root 专属文件的符号链接，核心的解析错误会带出文件内容）。
    /// 默认值见 <see cref="DefaultPrivateDirectoryRoot"/>；为 null 时按路径传给核心（非 root 运行与测试）。
    /// </summary>
    public string? PrivateDirectoryRoot { get; init; } = DefaultPrivateDirectoryRoot();

    /// <summary>
    /// 以 root 运行的 Linux / macOS 助手：/run（Linux）或 /var/run（macOS）中第一个存在且其他用户不可写的目录；
    /// 其余情况（Windows、非 root、找不到合适目录）为 null。
    /// </summary>
    public static string? DefaultPrivateDirectoryRoot()
    {
        if (OperatingSystem.IsWindows() || !Environment.IsPrivilegedProcess)
        {
            return null;
        }
        foreach (var candidate in new[] { "/run", "/var/run" })
        {
            try
            {
                var info = new DirectoryInfo(candidate);
                if (info.Exists && (File.GetUnixFileMode(candidate) & UnixFileMode.OtherWrite) == 0)
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }
        return null;
    }
}

/// <summary>
/// 特权助手（root）：连接主程序监听的 socket，出示令牌，按请求启动 / 停止 easytier-core 并转发输出与退出。
/// 连接断开、收到 helper.shutdown、主程序进程消失或收到终止信号时结束全部核心并退出。
/// </summary>
public sealed class CoreHelperServer
{
    public const int ExitOk = 0;
    public const int ExitInvalidArguments = 1;
    public const int ExitConnectFailed = 2;
    public const int ExitRejected = 3;

    private static readonly TimeSpan StopAllTimeout = TimeSpan.FromSeconds(3);

    private readonly CoreHelperArguments? _args;
    private readonly string? _token;
    private readonly CoreHelperServerOptions _options;
    private readonly object _lock = new();
    private readonly Dictionary<string, CoreInstance> _instances = new(StringComparer.Ordinal);
    private readonly Channel<Outbound> _outbound = Channel.CreateUnbounded<Outbound>(new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource<bool> _helloAccepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string> _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private JsonRpcPipeConnection? _connection;
    private IChildProcessGuard? _guard;
    private bool _shuttingDown;
    private long _seq;
    private string? _stopReason;
    private string? _privateDirectory;
    private long _configSeq;

    public CoreHelperServer(CoreHelperArguments arguments, string token, CoreHelperServerOptions? options = null)
    {
        _args = arguments ?? throw new ArgumentNullException(nameof(arguments));
        _token = token ?? throw new ArgumentNullException(nameof(token));
        _options = options ?? new CoreHelperServerOptions();
    }

    /// <summary>
    /// 守护进程模式：服务一个已连接的 socket（对端身份已由 <see cref="CoreDaemon"/> 校验），不做令牌握手、不监视父进程。
    /// 用 <see cref="ServeAsync"/> 运行。核心配置只接受请求里的 <c>config_text</c>（写入私有目录），不按路径读取用户文件。
    /// </summary>
    public CoreHelperServer(CoreHelperServerOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _helloAccepted.TrySetResult(true);
    }

    /// <summary>结束原因：disconnected / shutdown / parent-exited / signal / rejected。</summary>
    public string? StopReason
    {
        get
        {
            lock (_lock)
            {
                return _stopReason;
            }
        }
    }

    /// <summary>本次运行的私有配置目录（见 <see cref="CoreHelperServerOptions.PrivateDirectoryRoot"/>）；未启用时为 null。</summary>
    public string? PrivateDirectory => _privateDirectory;

    /// <summary>运行直到结束条件出现，返回进程退出码。</summary>
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        _privateDirectory = CreatePrivateDirectory(_options.PrivateDirectoryRoot);
        try
        {
            return await RunCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (_privateDirectory is not null)
            {
                CorePrivateFiles.TryDeleteDirectory(_privateDirectory);
            }
        }
    }

    /// <summary>
    /// 守护进程模式：在已连接的 <paramref name="socket"/> 上提供服务，直到对端断开、收到 helper.shutdown 或 <paramref name="ct"/> 取消；
    /// 结束时停止本连接启动的全部核心并释放 socket。返回 <see cref="ExitOk"/>。
    /// </summary>
    public async Task<int> ServeAsync(Socket socket, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(socket);
        _privateDirectory = CreatePrivateDirectory(_options.PrivateDirectoryRoot);
        try
        {
            return await RunSessionAsync(socket, daemonMode: true, ct).ConfigureAwait(false);
        }
        finally
        {
            if (_privateDirectory is not null)
            {
                CorePrivateFiles.TryDeleteDirectory(_privateDirectory);
            }
        }
    }

    /// <summary>在 <paramref name="root"/> 下新建随机命名的 0700 目录；root 为 null 或创建失败时返回 null（退回按路径传给核心）。</summary>
    private static string? CreatePrivateDirectory(string? root)
    {
        if (string.IsNullOrEmpty(root))
        {
            return null;
        }
        try
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                var dir = Path.Combine(root, PrivateDirectoryPrefix + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)));
                if (Directory.Exists(dir) || File.Exists(dir))
                {
                    continue;
                }
                CorePrivateFiles.CreateDirectory(dir, enforceMode: true);
                if (CoreHelperValidation.IsLink(new DirectoryInfo(dir)))
                {
                    continue;
                }
                return dir;
            }
        }
        catch (Exception ex)
        {
            WriteError($"无法创建私有配置目录，改为按路径传递配置文件：{ex.Message}");
        }
        return null;
    }

    /// <summary>私有配置目录名前缀（其后为 32 位十六进制随机数）。</summary>
    public const string PrivateDirectoryPrefix = "etext-helper-";

    private async Task<int> RunCoreAsync(CancellationToken ct)
    {
        Socket socket;
        try
        {
            socket = await ConnectWithRetryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            WriteError($"无法连接主程序：{ex.Message}");
            return ExitConnectFailed;
        }
        return await RunSessionAsync(socket, daemonMode: false, ct).ConfigureAwait(false);
    }

    private async Task<int> RunSessionAsync(Socket socket, bool daemonMode, CancellationToken ct)
    {
        bool ownsGuard = _options.ChildProcessGuard is null;
        _guard = _options.ChildProcessGuard ?? ChildProcessGuard.CreateForCurrentPlatform();
        var stream = new NetworkStream(socket, ownsSocket: false);
        var connection = new JsonRpcPipeConnection(stream);
        _connection = connection;
        connection.Disconnected += () => RequestStop("disconnected");
        var writer = Task.Run(WriterLoopAsync);
        connection.Start(HandleRequestAsync, HandleNotificationAsync);

        using var watchdogCts = new CancellationTokenSource();
        int exitCode = ExitOk;
        try
        {
            bool accepted;
            if (daemonMode)
            {
                // 对端已由守护进程按 uid 校验：直接服务，直到断开 / 关闭 / 取消
                using var daemonReg = ct.Register(() => RequestStop("signal"));
                await _stop.Task.ConfigureAwait(false);
                return exitCode;
            }
            try
            {
                var hello = await connection.SendRequestAsync<HelperOkResult>(CoreHelperProtocol.HelperHello, new HelperHelloParams
                {
                    Token = _token!,
                    Pid = Environment.ProcessId
                }, ct).WaitAsync(_options.HelloTimeout, ct).ConfigureAwait(false);
                accepted = hello?.Ok == true;
            }
            catch (Exception ex)
            {
                WriteError($"主程序拒绝了特权助手：{HelperCoreProcessHost.TranslateError(ex).Message}");
                accepted = false;
            }

            _helloAccepted.TrySetResult(accepted);
            if (!accepted)
            {
                exitCode = ExitRejected;
                RequestStop("rejected");
            }
            else
            {
                _ = Task.Run(() => ParentWatchdogAsync(watchdogCts.Token));
                using var reg = ct.Register(() => RequestStop("signal"));
                await _stop.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            watchdogCts.Cancel();
            await StopAllCoresAsync().ConfigureAwait(false);
            _outbound.Writer.TryComplete();
            try
            {
                await writer.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
            try { socket.Shutdown(SocketShutdown.Both); } catch { }
            try { await connection.DisposeAsync().ConfigureAwait(false); } catch { }
            try { stream.Dispose(); } catch { }
            try { socket.Dispose(); } catch { }
            if (ownsGuard)
            {
                try { _guard.Dispose(); } catch { }
            }
        }
        return exitCode;
    }

    private async Task<Socket> ConnectWithRetryAsync(CancellationToken ct)
    {
        var endpoint = new UnixDomainSocketEndPoint(_args!.SocketPath);
        for (int attempt = 1; ; attempt++)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
                return socket;
            }
            catch (SocketException) when (attempt < 5)
            {
                socket.Dispose();
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    private void RequestStop(string reason)
    {
        MarkStopReason(reason);
        _stop.TrySetResult(reason);
    }

    private void MarkStopReason(string reason)
    {
        lock (_lock)
        {
            _stopReason ??= reason;
        }
    }

    private async Task ParentWatchdogAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_options.ParentCheckInterval, ct).ConfigureAwait(false);
                bool alive;
                try
                {
                    alive = _options.IsParentAlive(_args!.ParentPid);
                }
                catch
                {
                    alive = true;
                }
                if (!alive)
                {
                    RequestStop("parent-exited");
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<object?> HandleRequestAsync(string method, JsonElement? @params)
    {
        // 主程序在应答 hello 的同时就可能发来请求：等本端确认鉴权结果
        bool accepted;
        try
        {
            accepted = await _helloAccepted.Task.WaitAsync(_options.HelloTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            accepted = false;
        }
        if (!accepted)
        {
            throw new InvalidOperationException("特权助手尚未完成鉴权");
        }

        switch (method)
        {
            case CoreHelperProtocol.DaemonHello when _options.DaemonVersion is not null:
                return new DaemonHelloResult { Ok = true, Version = _options.DaemonVersion, Uid = _options.DaemonUid };
            case CoreHelperProtocol.CoreStart:
                return StartCore(CoreHelperProtocol.ParseParams<CoreStartParams>(@params));
            case CoreHelperProtocol.CoreStop:
                return await StopCoreAsync(CoreHelperProtocol.ParseParams<CoreStopParams>(@params)).ConfigureAwait(false);
            case CoreHelperProtocol.HelperShutdown:
                // 主程序收到应答后会立即断开：先记下真正的结束原因
                MarkStopReason("shutdown");
                await StopAllCoresAsync().ConfigureAwait(false);
                // 先让应答写出，再结束连接
                _ = Task.Run(async () =>
                {
                    await Task.Delay(200).ConfigureAwait(false);
                    RequestStop("shutdown");
                });
                return new HelperOkResult { Ok = true };
            default:
                throw new InvalidOperationException($"不支持的请求：{method}");
        }
    }

    private Task HandleNotificationAsync(string method, JsonElement? @params)
    {
        if (string.Equals(method, CoreHelperProtocol.HelperShutdown, StringComparison.Ordinal) &&
            _helloAccepted.Task.IsCompletedSuccessfully && _helloAccepted.Task.Result)
        {
            RequestStop("shutdown");
        }
        return Task.CompletedTask;
    }

    private CoreStartResult StartCore(CoreStartParams request)
    {
        if (CoreHelperValidation.ValidateNetworkId(request.NetworkId) is { } idError)
        {
            throw new InvalidOperationException(idError);
        }
        if (CoreHelperValidation.ValidateRpcPort(request.RpcPort) is { } portError)
        {
            throw new InvalidOperationException(portError);
        }
        if (CoreHelperValidation.ValidateDevName(request.DevName, _options.TargetRid) is { } devError)
        {
            throw new InvalidOperationException(devError);
        }
        var configPath = string.Empty;
        var privateDirectory = _privateDirectory;
        if (_args is not null)
        {
            if (CoreHelperValidation.ValidateConfigPath(request.ConfigPath, _args.DataRoot, out configPath) is { } pathError)
            {
                throw new InvalidOperationException(pathError);
            }
        }
        else if (privateDirectory is null)
        {
            // 守护进程模式不按用户给的路径读取文件：没有私有目录就不能启动
            throw new InvalidOperationException("常驻特权助手没有可用的私有配置目录，无法启动核心");
        }
        if (privateDirectory is not null && CoreHelperValidation.ValidateConfigText(request.ConfigText) is { } textError)
        {
            throw new InvalidOperationException(textError);
        }
        var coreExePath = _options.CoreExePath;
        if (!File.Exists(coreExePath))
        {
            throw new InvalidOperationException($"找不到核心程序: {coreExePath}");
        }

        var networkId = request.NetworkId;
        var instance = new CoreInstance(networkId);
        lock (_lock)
        {
            if (_shuttingDown)
            {
                throw new InvalidOperationException("特权助手正在退出");
            }
            if (_instances.ContainsKey(networkId))
            {
                throw new InvalidOperationException($"网络 {networkId} 的核心仍在运行");
            }
            _instances[networkId] = instance;
        }

        Process? proc = null;
        try
        {
            if (privateDirectory is not null)
            {
                // 核心读取的是助手写入私有目录的副本（内容来自主程序），不再按用户目录里的路径打开文件
                var copy = Path.Combine(privateDirectory, $"{networkId}-{Interlocked.Increment(ref _configSeq)}.toml");
                CorePrivateFiles.WriteAllText(copy, request.ConfigText!);
                instance.PrivateConfigPath = copy;
                configPath = copy;
            }
            LocalCoreProcessHost.TryEnsureExecutable(coreExePath);
            var psi = LocalCoreProcessHost.CreateStartInfo(coreExePath, configPath, request.RpcPort,
                string.IsNullOrEmpty(request.DevName) ? null : request.DevName);
            proc = _options.StartProcess(psi) ?? throw new InvalidOperationException("无法启动核心进程");
            _guard!.AssignProcess(proc);
            int pid = proc.Id;
            instance.Pid = pid;
            instance.Core = LocalCoreProcess.Attach(proc,
                (line, isError) => Enqueue(CoreHelperProtocol.CoreOutput, new CoreOutputNotification
                {
                    NetworkId = networkId,
                    Pid = pid,
                    Line = line,
                    IsError = isError
                }, null),
                exitCode => OnCoreExited(instance, exitCode));
            return new CoreStartResult { Pid = pid };
        }
        catch
        {
            lock (_lock)
            {
                if (_instances.TryGetValue(networkId, out var current) && ReferenceEquals(current, instance))
                {
                    _instances.Remove(networkId);
                }
            }
            if (proc is not null && instance.Core is null)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                proc.Dispose();
            }
            if (instance.PrivateConfigPath is { } copy)
            {
                CorePrivateFiles.TryDelete(copy);
            }
            throw;
        }
    }

    private void OnCoreExited(CoreInstance instance, int exitCode)
    {
        if (instance.PrivateConfigPath is { } copy)
        {
            CorePrivateFiles.TryDelete(copy);
        }
        Enqueue(CoreHelperProtocol.CoreExited, new CoreExitedNotification
        {
            NetworkId = instance.NetworkId,
            Pid = instance.Pid,
            ExitCode = exitCode
        }, instance.ExitWritten);
        lock (_lock)
        {
            if (_instances.TryGetValue(instance.NetworkId, out var current) && ReferenceEquals(current, instance))
            {
                _instances.Remove(instance.NetworkId);
            }
        }
    }

    private async Task<HelperOkResult> StopCoreAsync(CoreStopParams request)
    {
        if (CoreHelperValidation.ValidateNetworkId(request.NetworkId) is { } idError)
        {
            throw new InvalidOperationException(idError);
        }
        CoreInstance? instance;
        lock (_lock)
        {
            _instances.TryGetValue(request.NetworkId, out instance);
        }
        if (instance?.Core is { } core)
        {
            var timeout = TimeSpan.FromMilliseconds(request.TimeoutMs is > 0 and <= 30000 ? request.TimeoutMs : 3000);
            await core.StopAsync(timeout).ConfigureAwait(false);
            // core.exited 先于本应答写出，主程序据此确认实例已结束
            try
            {
                await instance.ExitWritten.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }
        return new HelperOkResult { Ok = true };
    }

    private async Task StopAllCoresAsync()
    {
        List<CoreInstance> all;
        lock (_lock)
        {
            _shuttingDown = true;
            all = [.. _instances.Values];
        }
        await Task.WhenAll(all.Select(async instance =>
        {
            if (instance.Core is { } core)
            {
                await core.StopAsync(StopAllTimeout).ConfigureAwait(false);
                try
                {
                    await instance.ExitWritten.Task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
            }
        })).ConfigureAwait(false);
    }

    private void Enqueue(string method, CoreHelperNotification payload, TaskCompletionSource? written)
    {
        if (!_outbound.Writer.TryWrite(new Outbound(method, payload, written)))
        {
            written?.TrySetResult();
        }
    }

    /// <summary>唯一的通知写出者：按入队顺序编号并写出。</summary>
    private async Task WriterLoopAsync()
    {
        await foreach (var item in _outbound.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            item.Payload.Seq = ++_seq;
            try
            {
                if (_connection is { } connection)
                {
                    await connection.SendNotificationAsync(item.Method, item.Payload).ConfigureAwait(false);
                }
            }
            catch
            {
                // 连接已断开：丢弃
            }
            item.Written?.TrySetResult();
        }
    }

    private static void WriteError(string message)
    {
        try
        {
            Console.Error.WriteLine($"[core-helper] {message}");
        }
        catch
        {
        }
    }

    private sealed record Outbound(string Method, CoreHelperNotification Payload, TaskCompletionSource? Written);

    private sealed class CoreInstance(string networkId)
    {
        public string NetworkId { get; } = networkId;
        public int Pid { get; set; }
        public LocalCoreProcess? Core { get; set; }
        public string? PrivateConfigPath { get; set; }
        public TaskCompletionSource ExitWritten { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
