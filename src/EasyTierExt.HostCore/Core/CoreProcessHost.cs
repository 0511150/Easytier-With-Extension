namespace EasyTierExt.HostCore.Core;

/// <summary>启动一个 easytier-core 实例所需的参数。</summary>
public sealed class CoreLaunchRequest
{
    public required string NetworkId { get; init; }

    /// <summary>运行时 TOML 配置文件的完整路径（由主程序写入数据目录）。</summary>
    public required string ConfigPath { get; init; }

    /// <summary>核心 RPC 监听端口（固定绑定 127.0.0.1）。</summary>
    public required int RpcPort { get; init; }

    /// <summary>TUN 网卡名；为 null 时不传 --dev-name（macOS 由系统分配 utunN）。</summary>
    public string? DevName { get; init; }

    /// <summary>核心输出的一行日志；第二个参数为 true 表示来自 stderr。可能在任意线程回调。</summary>
    public Action<string, bool>? OnOutput { get; init; }

    /// <summary>核心进程退出（参数为退出码）。可能在任意线程回调，且最多回调一次。</summary>
    public Action<int>? OnExited { get; init; }
}

/// <summary>一个已启动的核心实例。</summary>
public interface ICoreProcess
{
    int Id { get; }
    bool HasExited { get; }

    /// <summary>结束核心进程（含子进程），最多等待 <paramref name="timeout"/>。</summary>
    Task StopAsync(TimeSpan timeout);
}

/// <summary>
/// 负责以足够权限启动 easytier-core：
/// Windows 与已是 root 的 Unix 进程直接启动；普通权限的 Linux / macOS 经特权助手（pkexec / osascript 提权一次）启动。
/// 状态查询（easytier-cli 访问 127.0.0.1 RPC）与配置检查不需要特权，始终由主程序直接执行。
/// </summary>
public interface ICoreProcessHost : IAsyncDisposable
{
    string CoreExePath { get; }
    string CliExePath { get; }
    bool IsCoreAvailable { get; }

    /// <summary>启动方式说明，写入核心日志，例如“本机直接启动”或“特权助手（pkexec）”。</summary>
    string Description { get; }

    Task<ICoreProcess> StartAsync(CoreLaunchRequest request, CancellationToken ct = default);

    /// <summary>
    /// 提前准备启动环境：经特权助手启动时在此刻建立连接（弹出管理员授权），而不是等第一次启动网络。
    /// 默认空操作（直接启动 / 常驻助手可直连）。失败时抛出异常，之后启动网络仍会重新尝试。
    /// </summary>
    Task PrepareAsync(CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary><see cref="EasyTierManager.PrepareCoreHostAsync"/> 的结果：<see cref="Ready"/> 为 false 表示授权被拒绝或失败（应用继续可用）。</summary>
public sealed record CoreHostPrepareResult(bool Ready, string Message);
