using System.Net.Sockets;
using RemoteEasyTier.Remote;
using Renci.SshNet;
using Renci.SshNet.Common;
using static EasyTierExt.Contracts.Localization.Lang;

namespace RemoteEasyTier.Ssh;

/// <summary>SSH 连接参数（已解密的密码与私钥口令）。</summary>
public sealed record SshTarget
{
    public required string Host { get; init; }
    public int Port { get; init; } = 22;
    public required string User { get; init; }
    /// <summary>密码认证的密码；为空时用私钥。</summary>
    public string? Password { get; init; }
    public string? KeyPath { get; init; }
    public string? KeyPassphrase { get; init; }
    /// <summary>已信任的主机指纹（SHA256 base64）；为空时首次连接信任并返回指纹。</summary>
    public string? TrustedFingerprint { get; init; }
}

/// <summary>主机指纹与已信任的不同（可能是服务器重装，也可能是中间人）。</summary>
public sealed class HostKeyMismatchException(string actual, bool knownHosts = false) : Exception(knownHosts
    ? Tr($"服务器的主机指纹（SHA256:{actual}）与 ~/.ssh/known_hosts 中的记录不符，为安全起见已拒绝连接",
        $"The server's host fingerprint (SHA256:{actual}) doesn't match ~/.ssh/known_hosts. The connection was refused for safety")
    : Tr($"服务器的主机指纹已改变（SHA256:{actual}），为安全起见已拒绝连接",
        $"The server's host fingerprint has changed (SHA256:{actual}). The connection was refused for safety"))
{
    public string Actual { get; } = actual;

    /// <summary>与 ~/.ssh/known_hosts 不符（不能在插件里改为信任，需要先更新 known_hosts）。</summary>
    public bool FromKnownHosts { get; } = knownHosts;
}

/// <summary>基于 SSH.NET 的 <see cref="IRemoteShell"/>。</summary>
public sealed class SshNetShell : IRemoteShell
{
    private readonly SshClient _client;

    private SshNetShell(SshClient client, string fingerprint, bool knownHostsMatch)
    {
        _client = client;
        Fingerprint = fingerprint;
        KnownHostsMatch = knownHostsMatch;
    }

    /// <summary>本次连接的主机指纹（SHA256 base64）。</summary>
    public string Fingerprint { get; }

    /// <summary>主机公钥与 ~/.ssh/known_hosts 中的记录一致（OpenSSH 已验证过该主机）。</summary>
    public bool KnownHostsMatch { get; }

    /// <summary>连接并认证；主机指纹与 <see cref="SshTarget.TrustedFingerprint"/> 不同时抛出 <see cref="HostKeyMismatchException"/>。</summary>
    public static async Task<SshNetShell> ConnectAsync(SshTarget target, CancellationToken ct)
    {
        var methods = new List<AuthenticationMethod>();
        if (!string.IsNullOrEmpty(target.KeyPath))
        {
            PrivateKeyFile key;
            try
            {
                key = string.IsNullOrEmpty(target.KeyPassphrase) ? new PrivateKeyFile(target.KeyPath) : new PrivateKeyFile(target.KeyPath, target.KeyPassphrase);
            }
            catch (Exception ex) when (ex is SshException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                throw new RemoteOperationException(Tr($"无法读取私钥：{ex.Message}", $"Can't read the private key: {ex.Message}"));
            }
            methods.Add(new PrivateKeyAuthenticationMethod(target.User, key));
        }
        if (!string.IsNullOrEmpty(target.Password))
        {
            methods.Add(new PasswordAuthenticationMethod(target.User, target.Password));
            // 只开放 keyboard-interactive 的服务器：每个提示都回答密码
            var kbd = new KeyboardInteractiveAuthenticationMethod(target.User);
            kbd.AuthenticationPrompt += (_, e) =>
            {
                foreach (var p in e.Prompts) p.Response = target.Password;
            };
            methods.Add(kbd);
        }
        if (methods.Count == 0) throw new RemoteOperationException(Tr("请填写密码或选择私钥", "Enter a password or choose a private key"));

        var info = new ConnectionInfo(target.Host, target.Port, target.User, [.. methods]) { Timeout = TimeSpan.FromSeconds(15) };
        var client = new SshClient(info);
        string? fingerprint = null;
        bool mismatch = false;
        var known = KnownHostResult.Unknown;
        client.HostKeyReceived += (_, e) =>
        {
            fingerprint = e.FingerPrintSHA256;
            // 与 OpenSSH 兼容：known_hosts 有记录时必须一致；插件自己记住的指纹也必须一致
            known = KnownHosts.CheckDefault(target.Host, target.Port, e.HostKey);
            mismatch = known == KnownHostResult.Mismatch
                || (!string.IsNullOrEmpty(target.TrustedFingerprint) && !string.Equals(target.TrustedFingerprint, fingerprint, StringComparison.Ordinal));
            e.CanTrust = !mismatch;
        };
        try
        {
            await client.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            client.Dispose();
            if (mismatch && fingerprint is not null) throw new HostKeyMismatchException(fingerprint, known == KnownHostResult.Mismatch);
            throw ex switch
            {
                SshAuthenticationException => new RemoteOperationException(Tr("认证失败：用户名、密码或私钥不正确", "Authentication failed: wrong username, password or private key")),
                SocketException se => new RemoteOperationException(Tr($"无法连接 {target.Host}:{target.Port}：{se.Message}", $"Can't connect to {target.Host}:{target.Port}: {se.Message}")),
                SshOperationTimeoutException or TimeoutException => new RemoteOperationException(Tr($"连接 {target.Host}:{target.Port} 超时", $"Connection to {target.Host}:{target.Port} timed out")),
                OperationCanceledException => ex,
                _ => new RemoteOperationException(Tr($"连接失败：{ex.Message}", $"Connection failed: {ex.Message}"))
            };
        }
        client.KeepAliveInterval = TimeSpan.FromSeconds(30);
        return new SshNetShell(client, fingerprint ?? string.Empty, known == KnownHostResult.Match);
    }

    public bool IsConnected => _client.IsConnected;

    public Task<RemoteResult> RunAsync(string command, byte[]? stdin = null, CancellationToken ct = default) => Task.Run(() =>
    {
        using var cmd = _client.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromMinutes(5);
        using var reg = ct.Register(() =>
        {
            try { cmd.CancelAsync(); } catch (Exception) { }
        });
        var async = cmd.BeginExecute();
        if (stdin is not null)
        {
            using var input = cmd.CreateInputStream();
            input.Write(stdin, 0, stdin.Length);
        }
        cmd.EndExecute(async);
        ct.ThrowIfCancellationRequested();
        return new RemoteResult(cmd.ExitStatus ?? -1, cmd.Result ?? string.Empty, cmd.Error ?? string.Empty);
    }, ct);

    public ValueTask DisposeAsync()
    {
        try
        {
            if (_client.IsConnected) _client.Disconnect();
        }
        catch (Exception)
        {
            // 连接已断开
        }
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}
