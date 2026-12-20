using System.Runtime.CompilerServices;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.Tests;

/// <summary>
/// 已发布插件冒烟测试（Published*SmokeTest）的公共部分。
/// 打包脚本把当前平台的各插件发布到 <c>&lt;root&gt;/plugins/&lt;id&gt;/</c> 并通过环境变量 <c>EASYTIER_SMOKE_PLUGIN_ROOT</c> 传入；
/// 未发布时冒烟测试直接通过（不运行）。
/// </summary>
internal static class PublishedPluginSmoke
{
    public const string RootEnvironmentVariable = "EASYTIER_SMOKE_PLUGIN_ROOT";
    public const string HostRunnerEnvironmentVariable = "EASYTIER_SMOKE_HOST_RUNNER";

    /// <summary>
    /// 宿主管道名。保持简短：Unix 上套接字路径为 $TMPDIR/CoreFxPipe_&lt;name&gt;，
    /// macOS 的 $TMPDIR 本身就有约 50 个字符，而套接字路径上限是 104 字节。
    /// </summary>
    public static string NewPipeName() => $"et_smoke_{Guid.NewGuid():N}"[..25];

    /// <summary>插件根目录：优先环境变量，否则为仓库下的 dist。</summary>
    public static string ResolvePluginRoot([CallerFilePath] string callerPath = "")
    {
        var envRoot = Environment.GetEnvironmentVariable(RootEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(envRoot) && Directory.Exists(envRoot)) return envRoot;
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(callerPath)!, "..", "..", "dist"));
    }

    /// <summary>共享运行时插件的宿主启动器：优先环境变量（已发布的 EasyTierClient），否则回退到 dotnet。</summary>
    public static string ResolveHostRunner([CallerFilePath] string callerPath = "")
    {
        var envRunner = Environment.GetEnvironmentVariable(HostRunnerEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(envRunner) && File.Exists(envRunner)) return envRunner;
        var exeName = OperatingSystem.IsWindows() ? "EasyTierClient.exe" : "EasyTierClient";
        var distClient = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(callerPath)!, "..", "..", "dist", PluginPlatforms.CurrentRid, exeName));
        if (File.Exists(distClient)) return distClient;
        return "dotnet";
    }

    /// <summary>
    /// 当前平台已发布的入口程序路径：清单 <c>entry</c> 写 <c>X.exe</c>，Linux / macOS 上实际文件为 <c>X</c>
    /// （与 PluginManager 一样经 <see cref="PluginPlatforms.ResolveEntryFileName"/> 换算）。未发布时返回 null。
    /// </summary>
    public static string? FindPublishedEntry(string root, string pluginId, string manifestEntry)
    {
        var path = Path.Combine(root, "plugins", pluginId, PluginPlatforms.ResolveEntryFileName(manifestEntry, PluginPlatforms.CurrentRid));
        return File.Exists(path) ? path : null;
    }
}
