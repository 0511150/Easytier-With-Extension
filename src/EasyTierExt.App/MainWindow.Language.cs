using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Localization;
using EasyTierExt.Contracts.Models;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

/// <summary>
/// 界面语言（3.0.3 起）：客户端设置里选择“跟随系统 / 简体中文 / English”。语言在启动时确定（<see cref="Program"/>），
/// 切换后重启界面生效：核心继续运行，新界面接管（与在线更新后的重启相同）；插件随主程序重启，按新语言显示。
/// </summary>
public partial class MainWindow
{
    /// <summary>语言选择框（测试用）。</summary>
    internal const string LanguageComboTag = "language-combo";

    /// <summary>新进程等待旧进程退出的参数：<c>--wait-pid &lt;pid&gt;</c>。</summary>
    internal const string WaitPidArg = "--wait-pid";

    /// <summary>完整重启软件后需要自动恢复连接的网络 ID 列表：<c>--reconnect-networks &lt;id1,id2,...&gt;</c>。</summary>
    internal const string ReconnectNetworksArg = "--reconnect-networks";

    /// <summary>切换语言后重启（测试中替换，不真正重启）。</summary>
    internal Func<Task>? RestartForLanguageOverride { get; set; }

    /// <summary>托盘“重启软件”完整重启（测试中替换，不真正重启）。</summary>
    internal Func<Task>? RestartAppOverride { get; set; }

    internal static List<string> ParseReconnectNetworksArg(string[] args)
    {
        int i = Array.IndexOf(args, ReconnectNetworksArg);
        if (i < 0 || i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
        {
            return [];
        }
        return args[i + 1]
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static readonly (string Value, string Label)[] LanguageOptions =
    [
        (En, "English"),
        (Zh, "简体中文"),
        (Auto, "Follow System / 跟随系统")
    ];

    /// <summary>侧栏底部常驻语言切换条（EN / 中文），让中英切换在任意页面都一眼可见。</summary>
    private void InitializeSidebarLanguageSwitcher()
    {
        if (SidebarLanguageHost is null) return;

        var container = new Border
        {
            Background = RgbBrush(24, 24, 28),
            BorderBrush = RgbBrush(46, 46, 54),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(3)
        };
        ToolTip.SetTip(container, "Switch language / 切换语言");

        var grid = new Grid { ColumnSpacing = 2 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (UiIcons.Create(UiIconNames.Globe, 13, RgbBrush(156, 163, 175)) is { } globe)
        {
            globe.Margin = new Thickness(5, 0, 4, 0);
            globe.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(globe, 0);
            grid.Children.Add(globe);
        }

        Border MakePill(string text, string targetLang, bool active)
        {
            var pill = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 4),
                Background = active ? RgbBrush(55, 43, 92) : Brushes.Transparent,
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new TextBlock
                {
                    Text = text,
                    FontSize = 11.5,
                    FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
                    Foreground = active ? RgbBrush(233, 213, 255) : RgbBrush(156, 163, 175),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            pill.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(pill).Properties.IsLeftButtonPressed) return;
                if (active) return;
                _ = ApplyLanguageAsync(targetLang);
            };
            return pill;
        }

        var enPill = MakePill("EN", En, IsEnglish);
        var zhPill = MakePill("中文", Zh, !IsEnglish);
        Grid.SetColumn(enPill, 1);
        Grid.SetColumn(zhPill, 2);
        grid.Children.Add(enPill);
        grid.Children.Add(zhPill);

        container.Child = grid;
        SidebarLanguageHost.Child = container;
    }

    private Control CreateLanguageRow()
    {
        var combo = new ComboBox { MinWidth = 180, Tag = LanguageComboTag };
        foreach (var (_, label) in LanguageOptions) combo.Items.Add(label);
        string current = _config.EffectiveLanguage;
        int index = Array.FindIndex(LanguageOptions, o => string.Equals(o.Value, current, StringComparison.OrdinalIgnoreCase));
        combo.SelectedIndex = index < 0 ? 0 : index;
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex < 0) return;
            string value = LanguageOptions[combo.SelectedIndex].Value;
            if (string.Equals(value, _config.EffectiveLanguage, StringComparison.OrdinalIgnoreCase)) return;
            _ = ApplyLanguageAsync(value);
        };
        // 标题始终中英并列：选错语言后也能找回来
        return OptionRow("语言 / Language", combo, Tr("切换后重启界面生效，网络不会断开。", "Takes effect after the app restarts. Your networks stay connected."));
    }

    private async Task ApplyLanguageAsync(string value)
    {
        _config.Language = value;
        SaveConfig();
        if (Resolve(value) == Current) return;
        bool restart = await ConfirmInWindowAsync(
            Tr("切换语言", "Switch language"),
            Resolve(value) == En
                ? "Restart the app now to switch to English? Your networks stay connected."
                : "现在重启界面切换到简体中文吗？网络不会断开。",
            Resolve(value) == En ? "Restart now" : "立即重启");
        if (!restart)
        {
            ShowNotification(Tr("下次启动时切换语言", "The language changes the next time the app starts"));
            return;
        }
        await RestartForLanguageAsync();
    }

    /// <summary>重启界面：核心继续运行（新界面接管），插件随之重启。新进程等本进程退出后再启动。</summary>
    private async Task RestartForLanguageAsync()
    {
        if (RestartForLanguageOverride is { } over)
        {
            await over();
            return;
        }
        await RestartSelfProcessAsync(keepCoresRunning: true);
    }

    /// <summary>
    /// 完整重启整个软件（托盘“重启软件”）：彻底停止全部插件、统一端口网关、发现服务与 EasyTier 核心进程后重新启动；
    /// 重启前正在连接的网络会通过 <see cref="ReconnectNetworksArg"/> 在新进程启动时自动恢复连接。
    /// </summary>
    internal async Task RestartApplicationAsync()
    {
        if (RestartAppOverride is { } over)
        {
            await over();
            return;
        }
        await RestartSelfProcessAsync(keepCoresRunning: false);
    }

    private async Task RestartSelfProcessAsync(bool keepCoresRunning)
    {
        if (_isExitingForReal && _servicesDisposed)
        {
            return;
        }
        if (Environment.ProcessPath is not { Length: > 0 } exe)
        {
            ShowNotification(Tr("无法自动重启，请手动重新打开程序", "Couldn't restart automatically. Please reopen the app."), EasyTierExt.Contracts.Ipc.UiNotifySeverities.Error);
            return;
        }

        List<string> runningNetworkIds = [];
        if (!keepCoresRunning)
        {
            runningNetworkIds = _config.Networks
                .Where(n => _etManager.IsNetworkRunning(n.NetworkId))
                .Select(n => n.NetworkId)
                .ToList();
        }

        _isExitingForReal = true;
        if (keepCoresRunning)
        {
            _etManager.KeepCoresRunningOnDispose();
        }
        await DisposeServicesAsync();
        try
        {
            var psi = new ProcessStartInfo { FileName = exe, UseShellExecute = false };
            psi.ArgumentList.Add(WaitPidArg);
            psi.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (runningNetworkIds.Count > 0)
            {
                psi.ArgumentList.Add(ReconnectNetworksArg);
                psi.ArgumentList.Add(string.Join(",", runningNetworkIds));
            }
            Process.Start(psi);
        }
        catch
        {
            // 启动失败：照常退出，避免旧实例僵死
        }
        Close();
        ExitApplication();
    }
}
