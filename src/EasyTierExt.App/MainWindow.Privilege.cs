using Avalonia.Controls;
using Avalonia.Media;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Core;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

/// <summary>
/// 免重复授权（<see cref="ClientConfig.PersistentPrivilege"/>）：Windows 登记 / 删除“免 UAC 启动”计划任务（见 <see cref="ElevatedLaunchService"/>）。
/// 程序启动时（此时已是管理员）按设置同步一次；设置页开关立即生效。
/// </summary>
public sealed partial class MainWindow
{
    private ToggleSwitch? _persistentPrivilegeSwitch;

    private string CoreDirectory => Path.Combine(_baseDir, "core");

    /// <summary>
    /// 启动时尽早取得权限。Windows：此时已是管理员，按设置登记或删除计划任务（后台执行，失败不打扰用户：下次启动照常弹 UAC）。
    /// Linux / macOS：在自动启动网络之前授权——开启“免重复授权”时 Linux 为核心 setcap、macOS 安装常驻助手（各只询问一次），
    /// 否则立即启动一次性特权助手（每次运行询问一次）。用户拒绝时不报错，启动网络时会再询问。
    /// </summary>
    private async Task SyncPersistentPrivilegeAtStartupAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                await CorePrivilegeSetup.PrepareAtStartupAsync(_config.PersistentPrivilege, CoreDirectory);
                await _etManager.PrepareCoreHostAsync();
            }
            catch
            {
                // 提前授权失败不影响启动：启动网络时按原流程询问
            }
            return;
        }
        bool enabled = _config.PersistentPrivilege;
        _ = Task.Run(() =>
        {
            try
            {
                if (!ElevatedLaunchService.IsElevated()) return;
                var exe = Environment.ProcessPath;
                if (enabled && !string.IsNullOrEmpty(exe)) ElevatedLaunchService.EnsureTask(exe);
                else if (!enabled) ElevatedLaunchService.RemoveTask();
            }
            catch
            {
            }
        });
    }

    private async Task ApplyPersistentPrivilegeAsync(bool enabled)
    {
        string? error = null;
        if (OperatingSystem.IsWindows())
        {
            error = await Task.Run(() =>
            {
                try
                {
                    var exe = Environment.ProcessPath;
                    if (enabled && !string.IsNullOrEmpty(exe)) ElevatedLaunchService.EnsureTask(exe);
                    else if (!enabled) ElevatedLaunchService.RemoveTask();
                    return null;
                }
                catch (Exception ex)
                {
                    return ex.Message;
                }
            });
        }
        else if (CorePrivilegeSetup.IsPersistentSupported)
        {
            // 开启：立即授权一次（Linux setcap / macOS 安装常驻助手）；关闭：撤销（同样询问一次）
            try
            {
                if (enabled)
                {
                    var result = await CorePrivilegeSetup.PrepareAtStartupAsync(true, CoreDirectory);
                    // 仍需每次经一次性助手提权，说明没有装上（用户取消授权或失败）
                    if (result.Mode == CoreLaunchMode.Helper) error = result.Message;
                }
                else if (CorePrivilegeSetup.IsPersistentInstalled(CoreDirectory))
                {
                    var result = await CorePrivilegeSetup.UninstallPersistentAsync(CoreDirectory);
                    if (!result.Success) error = result.Message;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
        }

        if (error is null)
        {
            _config.PersistentPrivilege = enabled;
            _configStore.Save(_config);
            return;
        }

        if (_persistentPrivilegeSwitch is { } sw && sw.IsChecked != _config.PersistentPrivilege)
        {
            sw.IsChecked = _config.PersistentPrivilege;
        }
        await ShowMessageAsync(Tr("设置失败", "Couldn't change the setting"), error);
    }

    private static string PersistentPrivilegeDescription() =>
        OperatingSystem.IsWindows()
            ? Tr("开启后只在第一次启动时弹出“用户账户控制”，之后经计划任务以管理员身份启动，不再弹出。关闭则每次启动都弹出一次。",
                "When on, User Account Control asks only on the first start; after that the app starts as administrator through Task Scheduler. When off, it asks on every start.")
            : OperatingSystem.IsLinux()
                ? Tr("开启后第一次启动时授权一次，为 EasyTier 核心设置网卡管理能力（setcap），之后不再询问（程序更新后会再询问一次）。关闭则每次启动询问一次。",
                    "When on, you authorize once on the first start to give the EasyTier core network admin capability (setcap); after that you won't be asked again (once more after app updates). When off, you're asked on every start.")
                : Tr("开启后第一次启动时输入一次管理员密码，安装常驻的特权助手，之后不再询问（程序更新后会再询问一次）。关闭会卸载该助手，之后每次启动询问一次。",
                    "When on, you enter your admin password once on the first start to install a privileged helper; after that you won't be asked again (once more after app updates). Turning it off removes the helper, and you're asked on every start.");

    private Control CreatePersistentPrivilegeRow()
    {
        var sw = new ToggleSwitch
        {
            IsChecked = _config.PersistentPrivilege,
            OnContent = Tr("开启", "On"),
            OffContent = Tr("关闭", "Off"),
            MinWidth = 0
        };
        _persistentPrivilegeSwitch = sw;
        sw.IsCheckedChanged += (_, _) =>
        {
            if (!ReferenceEquals(_persistentPrivilegeSwitch, sw)) return;
            bool enabled = sw.IsChecked == true;
            if (enabled == _config.PersistentPrivilege) return;
            _ = ApplyPersistentPrivilegeAsync(enabled);
        };
        return OptionRow(Tr("免重复授权", "Remember admin authorization"), sw, PersistentPrivilegeDescription());
    }
}
