using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using EasyTierExt.PluginKit.Setup;
using MouseShare.Platform.Linux;
using static EasyTierExt.Contracts.Localization.Lang;

namespace MouseShare;

// Linux 运行依赖：X11 会话下检测缺少的 libXtst / libXi / libXrandr / libXfixes，页面上给出“一键安装”。
// Wayland 会话本身不支持（见“系统支持”提示），装这些库也没有用，不检测；Windows / macOS 不需要。
internal static partial class Program
{
    private const string DepsStatusKey = "deps_status";
    private const string DepsInstallKey = "btn_install_deps";

    private static DependencyCheck _deps = DependencyCheck.None;
    private static int _installingDeps;

    /// <summary>检测本机缺少的系统组件（只在 Linux X11 会话上检测）。</summary>
    private static DependencyCheck CheckDependencies()
    {
        try
        {
            if (OperatingSystem.IsLinux() && LinuxSessionInfo.Detect(Environment.GetEnvironmentVariable).Kind == LinuxSessionKind.X11)
            {
                return SystemDependencyProbe.MouseShareLinux(SystemView.Real);
            }
        }
        catch
        {
            // 检测失败不影响使用，只是不给出一键安装
        }
        return DependencyCheck.None;
    }

    /// <summary>“运行依赖”一节；没有缺少的组件时为 null。</summary>
    private static UiSection? BuildDependencySection()
    {
        var deps = _deps;
        if (!deps.HasFixable && deps.Notes.Count == 0) return null;
        var items = new List<UiItem>
        {
            new() { Key = DepsStatusKey, Type = "status", Label = Tr("运行依赖", "Dependencies"), Value = J(deps.HasFixable ? deps.Describe() : string.Join(" ", deps.Notes)) }
        };
        if (deps.HasFixable) items.Add(new UiItem { Key = DepsInstallKey, Type = "button", Label = Tr("一键安装", "Install") });
        return new UiSection { Id = "dependencies", Title = Tr("运行依赖", "Dependencies"), Items = items };
    }

    /// <summary>执行安装（弹一次系统授权窗口），完成后重新检测并刷新页面。</summary>
    private static async Task InstallDependenciesAsync()
    {
        if (Interlocked.Exchange(ref _installingDeps, 1) == 1) return;
        try
        {
            var plan = SystemDependencyInstaller.PlanForCurrentPlatform(_deps.Missing, _deps.AddToGroups);
            if (!plan.CanRun)
            {
                await SetDependencyStatusAsync(string.Join(" ", plan.Manual), installing: false);
                return;
            }
            await SetDependencyStatusAsync(Tr($"正在安装：{plan.Summary}…", $"Installing: {plan.Summary}…"), installing: true);

            long lastPush = 0;
            var result = await SystemDependencyInstaller.RunAsync(plan, line =>
            {
                // 输出很多，最多每 0.5 秒刷新一次
                long now = Environment.TickCount64;
                if (now - Interlocked.Read(ref lastPush) < 500) return;
                Interlocked.Exchange(ref lastPush, now);
                _ = SetDependencyStatusAsync(Tr("正在安装：", "Installing: ") + (line.Length > 80 ? line[..80] + "…" : line), installing: true);
            });

            _deps = await Task.Run(CheckDependencies);
            await RefreshCapabilityAsync();
            await Quietly.RunAsync(RebuildSchemaAsync);
            // 仍有缺少的组件时页面上还有这一节，显示安装结果
            if (_deps.HasFixable || !result.Success) await SetDependencyStatusAsync(OneLine(result.Message), installing: false);
            else SetNotice(Tr("运行依赖已安装", "Dependencies installed"), UiNotifySeverities.Success);
        }
        finally
        {
            Interlocked.Exchange(ref _installingDeps, 0);
        }
    }

    private static Task SetDependencyStatusAsync(string text, bool installing) =>
        Quietly.RunAsync(() => UpdateValuesAsync(new()
        {
            [DepsStatusKey] = text,
            [DepsInstallKey] = new { label = installing ? Tr("正在安装…", "Installing…") : Tr("一键安装", "Install"), disabled = installing }
        }));

    private static string OneLine(string text) => string.Join(" ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
