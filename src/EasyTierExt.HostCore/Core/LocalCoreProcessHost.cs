using System.Diagnostics;
using System.Text;
using EasyTierExt.HostCore.Platform;

namespace EasyTierExt.HostCore.Core;

/// <summary>
/// 以当前进程的权限直接启动 easytier-core：Windows（主程序以管理员运行）、已是 root 的 Unix 进程、
/// 以及核心带 cap_net_admin 文件能力的 Linux。进程交给 <see cref="IChildProcessGuard"/> 托管。
/// </summary>
public sealed class LocalCoreProcessHost : ICoreProcessHost
{
    public const string DefaultDescription = "本机直接启动";

    private readonly IChildProcessGuard _guard;

    public LocalCoreProcessHost(string coreDirectory, IChildProcessGuard guard, string? description = null)
    {
        ArgumentNullException.ThrowIfNull(coreDirectory);
        ArgumentNullException.ThrowIfNull(guard);
        CoreDirectory = coreDirectory;
        CoreExePath = Path.Combine(coreDirectory, PlatformInfo.CoreExeName);
        CliExePath = Path.Combine(coreDirectory, PlatformInfo.CliExeName);
        Description = string.IsNullOrWhiteSpace(description) ? DefaultDescription : description;
        _guard = guard;
    }

    public string CoreDirectory { get; }
    public string CoreExePath { get; }
    public string CliExePath { get; }
    public bool IsCoreAvailable => File.Exists(CoreExePath) && File.Exists(CliExePath);
    public string Description { get; }

    public Task<ICoreProcess> StartAsync(CoreLaunchRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        TryEnsureExecutable(CoreExePath);
        var proc = new Process { StartInfo = CreateStartInfo(CoreExePath, request.ConfigPath, request.RpcPort, request.DevName) };
        if (!proc.Start())
        {
            proc.Dispose();
            throw new InvalidOperationException("无法启动核心进程");
        }

        _guard.AssignProcess(proc);
        return Task.FromResult<ICoreProcess>(LocalCoreProcess.Attach(proc, request.OnOutput, request.OnExited));
    }

    /// <summary>核心命令行（与 2.0 之前的 EasyTierManager 一致）：<c>-c &lt;配置&gt; -r 127.0.0.1:&lt;端口&gt; [--dev-name &lt;名称&gt;] --disable-env-parsing</c>。</summary>
    public static IReadOnlyList<string> BuildArguments(string configPath, int rpcPort, string? devName)
    {
        var args = new List<string>
        {
            "-c",
            configPath,
            "-r",
            $"127.0.0.1:{rpcPort}"
        };
        if (!string.IsNullOrEmpty(devName))
        {
            args.Add("--dev-name");
            args.Add(devName);
        }
        // 密钥等取值可能包含 $，不做环境变量展开
        args.Add("--disable-env-parsing");
        return args;
    }

    /// <summary>启动核心的 <see cref="ProcessStartInfo"/>：工作目录为核心目录，以 UTF-8 重定向 stdout / stderr。</summary>
    public static ProcessStartInfo CreateStartInfo(string coreExePath, string configPath, int rpcPort, string? devName)
    {
        var psi = new ProcessStartInfo
        {
            FileName = coreExePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(coreExePath)!
        };
        foreach (var arg in BuildArguments(configPath, rpcPort, devName))
        {
            psi.ArgumentList.Add(arg);
        }
        return psi;
    }

    internal static void TryEnsureExecutable(string path)
    {
        try
        {
            PlatformInfo.EnsureExecutable(path);
        }
        catch
        {
            // 没有权限修改（例如安装在只读目录）时交给后续启动报错
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// 包装一个已启动的核心进程：逐行读取 stdout / stderr 并回调，进程退出且输出读完（最多再等 2 秒）后回调一次退出。
/// 回调串行执行，退出回调之后不再回调输出。
/// </summary>
internal sealed class LocalCoreProcess : ICoreProcess
{
    private static readonly TimeSpan OutputDrainTimeout = TimeSpan.FromSeconds(2);

    private readonly Process _process;
    private readonly Action<string, bool>? _onOutput;
    private readonly Action<int>? _onExited;
    private readonly object _callbackLock = new();
    private readonly TaskCompletionSource<int> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _exited;
    private bool _exitNotified;

    private LocalCoreProcess(Process process, Action<string, bool>? onOutput, Action<int>? onExited)
    {
        _process = process;
        _onOutput = onOutput;
        _onExited = onExited;
        Id = process.Id;
    }

    /// <summary>开始读取输出并监视退出。<paramref name="process"/> 必须已启动；未重定向的流不读取。</summary>
    public static LocalCoreProcess Attach(Process process, Action<string, bool>? onOutput, Action<int>? onExited)
    {
        var core = new LocalCoreProcess(process, onOutput, onExited);
        core.Begin();
        return core;
    }

    public int Id { get; }

    public bool HasExited
    {
        get
        {
            if (_exited || _completion.Task.IsCompleted)
            {
                return true;
            }
            try
            {
                return _process.HasExited;
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>退出回调完成后结束，结果为退出码。</summary>
    public Task<int> Completion => _completion.Task;

    public async Task StopAsync(TimeSpan timeout)
    {
        if (!_completion.Task.IsCompleted)
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        }
        try
        {
            await _completion.Task.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private void Begin()
    {
        var pumps = new List<Task>(2);
        var startInfo = _process.StartInfo;
        if (startInfo.RedirectStandardOutput)
        {
            var reader = _process.StandardOutput;
            pumps.Add(Task.Run(() => PumpAsync(reader, isError: false)));
        }
        if (startInfo.RedirectStandardError)
        {
            var reader = _process.StandardError;
            pumps.Add(Task.Run(() => PumpAsync(reader, isError: true)));
        }
        _ = Task.Run(() => MonitorAsync(Task.WhenAll(pumps)));
    }

    private async Task PumpAsync(StreamReader reader, bool isError)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length > 0)
                {
                    EmitOutput(line, isError);
                }
            }
        }
        catch
        {
            // 进程被结束或句柄已释放
        }
    }

    private async Task MonitorAsync(Task pumps)
    {
        try
        {
            await _process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch
        {
        }
        _exited = true;

        try
        {
            await pumps.WaitAsync(OutputDrainTimeout).ConfigureAwait(false);
        }
        catch
        {
            // 孙进程仍占用管道时不无限等待
        }

        int code = -1;
        try
        {
            code = _process.ExitCode;
        }
        catch
        {
        }

        NotifyExited(code);
        try
        {
            _process.Dispose();
        }
        catch
        {
        }
    }

    private void EmitOutput(string line, bool isError)
    {
        lock (_callbackLock)
        {
            if (_exitNotified)
            {
                return;
            }
            try
            {
                _onOutput?.Invoke(line, isError);
            }
            catch
            {
            }
        }
    }

    private void NotifyExited(int code)
    {
        lock (_callbackLock)
        {
            if (_exitNotified)
            {
                return;
            }
            _exitNotified = true;
            try
            {
                _onExited?.Invoke(code);
            }
            catch
            {
            }
        }
        _completion.TrySetResult(code);
    }
}
