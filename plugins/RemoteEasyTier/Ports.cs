using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using RemoteEasyTier.Remote;
using RemoteEasyTier.Ssh;
using static EasyTierExt.Contracts.Localization.Lang;

namespace RemoteEasyTier;

/// <summary>插件对宿主的需求（真实实现经 <see cref="PluginHost"/>，测试用假宿主）。</summary>
public interface IHostPort
{
    bool HasUiFeature(string feature);
    bool CanPickFiles { get; }
    Task SetSchemaAsync(UiPageSchema schema);
    Task UpdateValuesAsync(IReadOnlyDictionary<string, object?> values);
    Task NotifyAsync(string text, string severity);
    Task<string?> PickFileAsync(string title);
}

/// <summary>建立 SSH 连接（测试用假连接）。</summary>
public interface IShellConnector
{
    /// <summary>连接并返回连接与本次的主机指纹；指纹与已信任的不同时抛出 <see cref="HostKeyMismatchException"/>。</summary>
    /// <remarks>KnownHostsMatch：主机公钥与 ~/.ssh/known_hosts 中的记录一致。</remarks>
    Task<(IRemoteShell Shell, string Fingerprint, bool KnownHostsMatch)> ConnectAsync(SshTarget target, CancellationToken ct);
}

/// <summary>EasyTier 发布包（测试用假实现）。</summary>
public interface IReleaseSource
{
    Task<string> GetLatestTagAsync(CancellationToken ct);

    /// <summary>下载并解压，返回 easytier-core 与 easytier-cli 的内容。</summary>
    Task<(byte[] Core, byte[] Cli)> GetBinariesAsync(string arch, string tag, IProgress<double>? progress, CancellationToken ct);
}

internal sealed class PluginHostPort(PluginHost host, string menuId) : IHostPort
{
    public bool HasUiFeature(string feature) => host.HasUiFeature(feature);
    public bool CanPickFiles => host.HasHostFeature(EasyTierExt.Contracts.Ipc.HostFeatures.PickFiles);
    public Task SetSchemaAsync(UiPageSchema schema) => host.SetSchemaAsync(menuId, schema);
    public Task UpdateValuesAsync(IReadOnlyDictionary<string, object?> values) => host.UpdateValuesAsync(menuId, values);
    public Task NotifyAsync(string text, string severity) => host.NotifyAsync(text, severity);

    public async Task<string?> PickFileAsync(string title) =>
        (await host.PickFilesAsync(menuId, title, allowMultiple: false).ConfigureAwait(false)).FirstOrDefault();
}

internal sealed class SshConnector : IShellConnector
{
    public async Task<(IRemoteShell Shell, string Fingerprint, bool KnownHostsMatch)> ConnectAsync(SshTarget target, CancellationToken ct)
    {
        var shell = await SshNetShell.ConnectAsync(target, ct).ConfigureAwait(false);
        return (shell, shell.Fingerprint, shell.KnownHostsMatch);
    }
}

internal sealed class GitHubReleaseSource(string cacheDir) : IReleaseSource
{
    public Task<string> GetLatestTagAsync(CancellationToken ct) => CoreRelease.GetLatestTagAsync(ct);

    public async Task<(byte[] Core, byte[] Cli)> GetBinariesAsync(string arch, string tag, IProgress<double>? progress, CancellationToken ct)
    {
        var zip = await CoreRelease.DownloadAsync(arch, tag, cacheDir, progress, ct).ConfigureAwait(false);
        try
        {
            await using var stream = File.OpenRead(zip);
            return CoreRelease.Extract(stream);
        }
        catch (InvalidDataException)
        {
            // 缓存的包损坏：删除，下次重新下载
            File.Delete(zip);
            throw new RemoteOperationException(Tr("发布包已损坏，请重试", "The release package is corrupted. Please try again"));
        }
    }
}
