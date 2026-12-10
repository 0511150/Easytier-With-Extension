using EasyTierExt.Contracts.Ipc;
using ClipboardShare.Platform.Linux;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using EasyTierExt.PluginKit.Setup;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare;

// Linux 运行依赖：Wayland 会话检测 wl-clipboard，X11 会话检测 xclip（已有 xsel 也可以），同步设置里给出“一键安装”。
// 没有图形会话时不检测；Windows / macOS 不需要。
internal static partial class Program
{
    private const string DepsStatusKey = "deps_status";
    private const string DepsInstallKey = "btn_install_deps";

    private static DependencyCheck _deps = DependencyCheck.None;
    private static int _installingDeps;

    /// <summary>检测本机缺少的系统组件（只在 Linux 图形会话上检测，会话类型与剪贴板实现的判断一致）。</summary>
    private static DependencyCheck CheckDependencies()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var session = LinuxClipboardSession.Detect(Environment.GetEnvironmentVariable);
                if (session.Kind == LinuxDisplayServer.None) return DependencyCheck.None;
                return SystemDependencyProbe.ClipboardLinux(
                    session.Kind == LinuxDisplayServer.Wayland,
                    name => BundledNative.FindTool(name) ?? SystemDependencyInstaller.FindExecutable(name));
            }
        }
        catch
        {
            // 检测失败不影响使用，只是不给出一键安装
        }
        return DependencyCheck.None;
    }

    /// <summary>同步设置中的依赖提示与“一键安装”按钮；没有缺少的组件时不添加。</summary>
    private static void AddDependencyItems(List<UiItem> items)
    {
        var deps = _deps;
        if (!deps.HasFixable && deps.Notes.Count == 0) return;
        items.Add(new UiItem { Key = DepsStatusKey, Type = "status", Label = Tr("运行依赖", "Dependencies"), Value = J(deps.HasFixable ? deps.Describe() : string.Join(" ", deps.Notes)) });
        if (deps.HasFixable) items.Add(new UiItem { Key = DepsInstallKey, Type = "button", Label = Tr("一键安装", "Install") });
    }

    /// <summary>执行安装（弹一次系统授权窗口），完成后重新检测剪贴板工具并刷新页面。</summary>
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
            // 重新创建剪贴板实现（与“重新检测”相同），并重建页面
            await RetryClipboardAsync();
            await Quietly.RunAsync(RebuildSchemaAsync);
            if (_deps.HasFixable || !result.Success) await SetDependencyStatusAsync(OneLine(result.Message), installing: false);
            else SetActivity(Tr("运行依赖已安装", "Dependencies installed"), UiNotifySeverities.Success);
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
