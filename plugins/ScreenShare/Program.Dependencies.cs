using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit.Setup;
using ScreenShare.Platform.Linux;
using ScreenShare.Platform.Unix;
using ScreenShare.Streaming;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare;

// Linux / macOS 运行依赖：检测缺少的 ffmpeg、VA-API 驱动、render 组权限、X11 扩展库，设置页给出“一键安装”。
internal static partial class Program
{
    private static DependencyCheck _deps = DependencyCheck.None;
    private static int _installingDeps;

    /// <summary>检测本机缺少的系统组件（Windows 不需要）。</summary>
    private static DependencyCheck CheckDependencies()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                bool ffmpeg = FfmpegToolchain.Shared.Get() is not null;
                return SystemDependencyProbe.ScreenShareLinux(SystemView.Real, ffmpeg, LinuxSession.Current == LinuxDisplayServer.X11);
            }
            if (OperatingSystem.IsMacOS())
            {
                return SystemDependencyProbe.ScreenShareMac(FfmpegToolchain.Shared.Get() is not null);
            }
        }
        catch
        {
            // 检测失败不影响使用，只是不给出一键安装
        }
        return DependencyCheck.None;
    }

    /// <summary>设置页右栏的依赖提示与“一键安装”按钮；没有缺少的组件时不显示。</summary>
    private static void AddDependencyItems(List<UiItem> rightItems)
    {
        if (!_deps.HasFixable && _deps.Notes.Count == 0) return;
        string text = _deps.HasFixable ? _deps.Describe() : string.Join(" ", _deps.Notes);
        rightItems.Add(new UiItem
        {
            Key = "deps_status",
            Type = "status",
            Column = "right",
            Label = Tr("运行依赖", "Dependencies"),
            Value = JsonSerializer.SerializeToElement(text)
        });
        if (_deps.HasFixable)
        {
            rightItems.Add(new UiItem
            {
                Key = "btn_install_deps",
                Type = "button",
                Column = "right",
                Label = Tr("一键安装", "Install")
            });
        }
    }

    /// <summary>执行安装（Linux 弹一次系统授权窗口），完成后重新检测能力并刷新页面。</summary>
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

            FfmpegToolchain.Shared.Refresh(force: true);
            _deps = await Task.Run(CheckDependencies);
            await RefreshCapabilitiesAsync();
            // 能力没变时页面不会重建，这里单独刷新依赖状态
            await SetDependencyStatusAsync(result.Success ? ScreenShareUi.OneLine(result.Message) : result.Message, installing: false);
            if (result.Success)
            {
                await RebuildMainSchemaAsync();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _installingDeps, 0);
        }
    }

    private static async Task SetDependencyStatusAsync(string text, bool installing)
    {
        if (_ipc is null || _inViewerMode) return;
        try
        {
            await _ipc.SendRequestAsync<object>(IpcMethods.UiUpdateValues, new UiUpdateValuesParams
            {
                MenuId = MainMenuId,
                Values = new Dictionary<string, JsonElement>
                {
                    ["deps_status"] = JsonSerializer.SerializeToElement(text),
                    ["btn_install_deps"] = JsonSerializer.SerializeToElement(new { label = installing ? Tr("正在安装…", "Installing…") : Tr("一键安装", "Install"), disabled = installing })
                }
            });
        }
        catch
        {
            // 页面已关闭
        }
    }
}
