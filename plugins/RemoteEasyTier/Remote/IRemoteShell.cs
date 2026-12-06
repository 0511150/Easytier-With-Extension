using static EasyTierExt.Contracts.Localization.Lang;

namespace RemoteEasyTier.Remote;

/// <summary>一条远程命令的结果。</summary>
public sealed record RemoteResult(int ExitCode, string Stdout, string Stderr)
{
    public bool Ok => ExitCode == 0;

    /// <summary>失败原因：标准错误优先，其次标准输出，都没有时写退出码。</summary>
    public string ErrorText =>
        Stderr.Trim() is { Length: > 0 } e ? e
        : Stdout.Trim() is { Length: > 0 } o ? o
        : Tr($"退出码 {ExitCode}", $"Exit code {ExitCode}");
}

/// <summary>远程执行命令的连接（SSH 实现为 <see cref="Ssh.SshNetShell"/>，测试用假连接）。</summary>
public interface IRemoteShell : IAsyncDisposable
{
    /// <summary>执行一条命令（由远端登录 shell 解析），<paramref name="stdin"/> 写入后关闭标准输入。</summary>
    Task<RemoteResult> RunAsync(string command, byte[]? stdin = null, CancellationToken ct = default);
}
