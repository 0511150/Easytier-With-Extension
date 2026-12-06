using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace RemoteEasyTier.Remote;

/// <summary>远程操作失败（消息可直接显示给用户）。</summary>
public sealed class RemoteOperationException(string message) : Exception(message);

/// <summary>
/// 管理一台服务器上的一个 EasyTier 配置（<c>easytier@&lt;名称&gt;</c>）：命令由 <see cref="RemoteCommands"/> 生成，
/// 需要特权的按 <see cref="Privilege"/> 加 sudo。
/// </summary>
public sealed class RemoteEasyTierClient(IRemoteShell shell, string configName, PrivilegeMode privilege, string? sudoPassword)
{
    public IRemoteShell Shell { get; } = shell;
    public string ConfigName { get; } = RemoteCommands.IsValidConfigName(configName) ? configName : throw new ArgumentException(Tr($"配置名无效：{configName}", $"Invalid config name: {configName}"));
    public PrivilegeMode Privilege { get; } = privilege;

    /// <summary>探测系统与服务状态（不需要特权）。</summary>
    public static async Task<RemoteProbe> ProbeAsync(IRemoteShell shell, string configName, CancellationToken ct = default)
    {
        var (cmd, _) = RemoteCommands.Wrap(RemoteCommands.ProbeScript(configName), false, PrivilegeMode.Root, null);
        var r = await shell.RunAsync(cmd, null, ct).ConfigureAwait(false);
        if (!r.Ok) throw new RemoteOperationException(Tr($"无法读取服务器信息：{r.ErrorText}", $"Can't read server info: {r.ErrorText}"));
        return RemoteCommands.ParseProbe(r.Stdout);
    }

    public Task<RemoteProbe> ProbeAsync(CancellationToken ct = default) => ProbeAsync(Shell, ConfigName, ct);

    /// <summary>读取配置文件；服务器上还没有时为 null。</summary>
    public async Task<string?> ReadConfigAsync(CancellationToken ct = default)
    {
        var r = await RunAsync(RemoteCommands.ReadConfigScript(ConfigName), true, null, ct).ConfigureAwait(false);
        if (r.ExitCode == RemoteCommands.ExitNoConfig) return null;
        if (!r.Ok) throw Fail(Tr("读取配置失败", "Failed to read config"), r);
        return r.Stdout;
    }

    /// <summary>写入配置（服务器上已安装核心时先由核心检查）。</summary>
    public async Task WriteConfigAsync(string toml, CancellationToken ct = default)
    {
        var tmp = await UploadAsync(Encoding.UTF8.GetBytes(toml), ct).ConfigureAwait(false);
        var r = await RunAsync(RemoteCommands.WriteConfigScript(ConfigName, tmp), true, null, ct).ConfigureAwait(false);
        if (r.ExitCode == RemoteCommands.ExitBadConfig) throw new RemoteOperationException(Tr($"EasyTier 核心无法解析该配置：{r.ErrorText}", $"The EasyTier core can't parse this config: {r.ErrorText}"));
        if (!r.Ok) throw Fail(Tr("写入配置失败", "Failed to write config"), r);
    }

    /// <summary>安装或更新核心，返回安装后的版本。</summary>
    public async Task<string> InstallCoreAsync(byte[] core, byte[] cli, CancellationToken ct = default)
    {
        var tmpCore = await UploadAsync(core, ct).ConfigureAwait(false);
        var tmpCli = await UploadAsync(cli, ct).ConfigureAwait(false);
        var r = await RunAsync(RemoteCommands.InstallCoreScript(tmpCore, tmpCli), true, null, ct).ConfigureAwait(false);
        if (!r.Ok) throw Fail(Tr("安装核心失败", "Failed to install core"), r);
        return RemoteCommands.ParseVersion(r.Stdout.Trim().Split('\n').LastOrDefault() ?? string.Empty);
    }

    /// <summary>启动、停止、重启、开机自启（enable / disable）。</summary>
    public async Task ServiceAsync(string verb, CancellationToken ct = default)
    {
        var r = await RunAsync(RemoteCommands.ServiceScript(ConfigName, verb), true, null, ct).ConfigureAwait(false);
        if (!r.Ok) throw Fail(Tr("服务操作失败", "Service action failed"), r);
    }

    public async Task<string> LogsAsync(CancellationToken ct = default)
    {
        var r = await RunAsync(RemoteCommands.LogsScript(ConfigName), true, null, ct).ConfigureAwait(false);
        if (!r.Ok) throw Fail(Tr("读取日志失败", "Failed to read logs"), r);
        return r.Stdout.Replace("\r\n", "\n").TrimEnd();
    }

    public async Task<RemoteNodeStatus?> NodeStatusAsync(int rpcPort, CancellationToken ct = default)
    {
        var r = await RunAsync(RemoteCommands.NodeStatusScript(rpcPort), false, null, ct).ConfigureAwait(false);
        return RemoteCommands.ParseNodeStatus(r.Stdout);
    }

    /// <summary>以当前用户上传到临时文件（0600），返回远程路径。</summary>
    private async Task<string> UploadAsync(byte[] data, CancellationToken ct)
    {
        var r = await RunAsync(RemoteCommands.UploadScript, false, data, ct).ConfigureAwait(false);
        var path = r.Stdout.Trim();
        if (!r.Ok || !path.StartsWith("/tmp/etx-upload.", StringComparison.Ordinal) || path.Contains('\n'))
            throw Fail(Tr("上传文件失败", "Failed to upload file"), r);
        return path;
    }

    private Task<RemoteResult> RunAsync(string script, bool privileged, byte[]? data, CancellationToken ct)
    {
        var (cmd, stdin) = RemoteCommands.Wrap(script, privileged, Privilege, sudoPassword);
        if (stdin is not null && data is not null) throw new InvalidOperationException(Tr("需要 sudo 密码的命令不能同时写入数据", "A command that needs the sudo password can't also take input data"));
        return Shell.RunAsync(cmd, data ?? (stdin is null ? null : Encoding.UTF8.GetBytes(stdin)), ct);
    }

    private static RemoteOperationException Fail(string what, RemoteResult r)
    {
        var text = r.ErrorText;
        if (text.Contains("incorrect password", StringComparison.OrdinalIgnoreCase) || text.Contains("Sorry, try again", StringComparison.Ordinal)
            || text.Contains("a password is required", StringComparison.OrdinalIgnoreCase))
            return new RemoteOperationException(Tr($"{what}：sudo 密码不正确或需要密码", $"{what}: the sudo password is wrong or required"));
        if (text.Contains("not in the sudoers", StringComparison.OrdinalIgnoreCase))
            return new RemoteOperationException(Tr($"{what}：该用户没有 sudo 权限", $"{what}: this user has no sudo permission"));
        return new RemoteOperationException(Tr($"{what}：{text}", $"{what}: {text}"));
    }
}
