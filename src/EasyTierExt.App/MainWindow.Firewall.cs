using EasyTierExt.HostCore.Platform;

namespace EasyTierExt.App;

/// <summary>
/// Windows 防火墙放行（见 <see cref="WindowsFirewall"/>）：启动时放行主程序与 easytier-core，插件在每次启动前放行，
/// 避免它们第一次监听时逐个弹出系统防火墙提示与管理员授权。只处理没处理过的程序，之后启动不再执行。
/// </summary>
public sealed partial class MainWindow
{
    private readonly WindowsFirewall _firewall;

    private async Task PrepareFirewallAsync()
    {
        if (!OperatingSystem.IsWindows()) return;

        var firewall = _firewall;
        _pluginManager.BeforeLaunchProgram = (exe, name) => firewall.EnsureAllowedAsync([(exe, "插件 " + name)]);

        var programs = new List<(string, string)>
        {
            (Path.Combine(_baseDir, "core", PlatformInfo.CoreExeName), "EasyTier 核心")
        };
        if (Environment.ProcessPath is { Length: > 0 } self) programs.Add((self, "主程序"));
        await firewall.EnsureAllowedAsync(programs);
    }
}
