using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Native;

/// <summary>
/// 系统托盘图标（Avalonia TrayIcon）：单击图标显示主窗口，菜单提供“打开主窗口”、“开机自启动”、“重启软件”与“彻底退出”。
/// Windows 为通知区域图标，macOS 为菜单栏图标，Linux 通过 StatusNotifierItem（D-Bus）显示。
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const string ToolTip = "EasyTier with Extension";

    /// <summary>窗口 / 任务栏 / Dock 图标的像素尺寸。</summary>
    private const int AppIconPixelSize = 256;

    private static readonly TimeSpan LinuxProbeTimeout = TimeSpan.FromSeconds(2);

    private static readonly Color AccentColor = Color.FromRgb(0x7C, 0x5C, 0xFF);
    private static readonly Color RingColor = Color.FromRgb(0xF3, 0xF4, 0xF6);

    private readonly Func<bool> _isAutoStartEnabled;
    private readonly Application? _application;
    private readonly TrayIcon? _trayIcon;
    private readonly NativeMenuItem? _autoStartItem;
    private readonly TrayAvailabilityMonitor? _linuxAvailability;
    private volatile bool _disposed;

    public TrayIconService(Action onShow, Func<bool> isAutoStartEnabled, Action onToggleAutoStart, Action onExit, Action? onRestart = null)
    {
        ArgumentNullException.ThrowIfNull(onShow);
        ArgumentNullException.ThrowIfNull(isAutoStartEnabled);
        ArgumentNullException.ThrowIfNull(onToggleAutoStart);
        ArgumentNullException.ThrowIfNull(onExit);
        _isAutoStartEnabled = isAutoStartEnabled;

        if (OperatingSystem.IsLinux())
        {
            // 启动时同步检测一次：开机自启时据此决定是否只驻留托盘；之后的检测都在后台线程上进行
            _linuxAvailability = new TrayAvailabilityMonitor(ProbeLinuxTray, ProbeLinuxTray());
        }

        _application = Application.Current;
        if (_application is null)
        {
            return;
        }

        try
        {
            var showItem = new NativeMenuItem(Tr("打开主窗口", "Open main window"));
            showItem.Click += (_, _) => onShow();

            var autoStartItem = new NativeMenuItem(Tr("开机自启动", "Start at login"))
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = ReadAutoStartState()
            };
            autoStartItem.Click += (_, _) =>
            {
                onToggleAutoStart();
                // 部分平台点击勾选项时会自行翻转勾选：先按当前配置复原，切换真正生效后由主窗口调用 UpdateAutoStartState 刷新
                UpdateAutoStartState();
            };

            var exitItem = new NativeMenuItem(Tr("彻底退出", "Quit"));
            exitItem.Click += (_, _) => onExit();

            var menu = new NativeMenu();
            menu.Add(showItem);
            menu.Add(autoStartItem);
            menu.Add(new NativeMenuItemSeparator());
            if (onRestart is not null)
            {
                var restartItem = new NativeMenuItem(Tr("重启软件", "Restart"));
                restartItem.Click += (_, _) => onRestart();
                menu.Add(restartItem);
            }
            menu.Add(exitItem);
            // 与原版一样，弹出菜单时读取最新的开机自启动状态
            menu.Opening += (_, _) => UpdateAutoStartState();

            var trayIcon = new TrayIcon
            {
                ToolTipText = ToolTip,
                Menu = menu
            };
            try
            {
                trayIcon.Icon = CreateIcon(GetTrayIconPixelSize());
            }
            catch
            {
                // 渲染子系统无法绘制图标时仍保留托盘菜单
            }
            trayIcon.Clicked += (_, _) => onShow();

            var icons = TrayIcon.GetIcons(_application);
            if (icons is null)
            {
                icons = new TrayIcons();
                TrayIcon.SetIcons(_application, icons);
            }
            icons.Add(trayIcon);
            trayIcon.IsVisible = true;

            _trayIcon = trayIcon;
            _autoStartItem = autoStartItem;
        }
        catch
        {
            // 托盘不可用（例如无界面环境）：IsAvailable 返回 false，主窗口关闭时直接退出
            _trayIcon = null;
            _autoStartItem = null;
        }
    }

    /// <summary>托盘菜单（测试用）。</summary>
    internal NativeMenu? Menu => _trayIcon?.Menu;

    /// <summary>托盘菜单里“开机自启动”的勾选状态与 isAutoStartEnabled() 同步。</summary>
    public void UpdateAutoStartState()
    {
        if (_disposed || _autoStartItem is null)
        {
            return;
        }
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(UpdateAutoStartState);
            return;
        }

        bool enabled = ReadAutoStartState();
        if (_autoStartItem.IsChecked != enabled)
        {
            _autoStartItem.IsChecked = enabled;
        }
    }

    /// <summary>
    /// 系统托盘是否可用（Linux 部分桌面没有托盘时，关闭窗口应直接退出而不是隐藏）。不阻塞：
    /// Linux 上返回最近一次检测的结果（启动时检测一次，之后由 <see cref="CheckAvailabilityAsync"/> 在后台刷新）。
    /// </summary>
    public bool IsAvailable
    {
        get
        {
            if (_disposed || _trayIcon is null)
            {
                return false;
            }
            // Linux：托盘依赖会话 D-Bus 上的 org.kde.StatusNotifierWatcher（KDE、XFCE、装了 AppIndicator 扩展的 GNOME 等）
            return _linuxAvailability?.Current ?? true;
        }
    }

    /// <summary>
    /// 重新检测托盘是否可用，结果同时写入 <see cref="IsAvailable"/>。Linux 上在后台线程查询会话总线
    /// （托盘宿主可能在运行中消失或出现，两种变化都会刷新）；其他平台立即完成。任务不会以异常结束。
    /// </summary>
    public Task<bool> CheckAvailabilityAsync()
    {
        if (_disposed || _trayIcon is null)
        {
            return Task.FromResult(false);
        }
        if (_linuxAvailability is null)
        {
            return Task.FromResult(true);
        }
        return _linuxAvailability.RefreshAsync();
    }

    [SupportedOSPlatform("linux")]
    private static bool ProbeLinuxTray() => LinuxStatusNotifier.IsWatcherAvailable(LinuxProbeTimeout);

    /// <summary>程序图标（与托盘图标同一图形），供主窗口与独立对话框复用。需在界面线程调用。</summary>
    public static WindowIcon CreateAppIcon() => CreateIcon(AppIconPixelSize);

    /// <summary>托盘图标像素尺寸：Windows 与原版一致为 32，其他平台用 64 以适配高分屏菜单栏 / 面板。</summary>
    private static int GetTrayIconPixelSize() => OperatingSystem.IsWindows() ? 32 : 64;

    private static WindowIcon CreateIcon(int pixelSize) => new(RenderIconBitmap(pixelSize));

    /// <summary>
    /// 在代码中绘制图标（不依赖外部资源文件）：紫色圆形底 + 浅灰圆环，与原版托盘图标的图形与配色一致。
    /// 原版按 32×32 栅格逐像素绘制（外圆半径 14，圆环半径 7~10），这里按尺寸等比缩放。
    /// </summary>
    internal static RenderTargetBitmap RenderIconBitmap(int pixelSize)
    {
        if (pixelSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pixelSize));
        }

        var bitmap = new RenderTargetBitmap(new PixelSize(pixelSize, pixelSize), new Vector(96, 96));
        try
        {
            using var context = bitmap.CreateDrawingContext(true);
            double unit = pixelSize / 32.0;
            var center = new Point(pixelSize / 2.0, pixelSize / 2.0);
            context.DrawEllipse(new SolidColorBrush(AccentColor), null, center, 14 * unit, 14 * unit);
            context.DrawEllipse(null, new Pen(new SolidColorBrush(RingColor), 3 * unit), center, 8.5 * unit, 8.5 * unit);
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
        return bitmap;
    }

    private bool ReadAutoStartState()
    {
        try
        {
            return _isAutoStartEnabled();
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        var trayIcon = _trayIcon;
        if (trayIcon is null)
        {
            return;
        }
        if (Dispatcher.UIThread.CheckAccess())
        {
            RemoveTrayIcon(trayIcon);
        }
        else
        {
            Dispatcher.UIThread.Post(() => RemoveTrayIcon(trayIcon));
        }
    }

    private void RemoveTrayIcon(TrayIcon trayIcon)
    {
        try
        {
            trayIcon.IsVisible = false;
        }
        catch
        {
        }

        bool removed = false;
        try
        {
            if (_application is not null && TrayIcon.GetIcons(_application) is { } icons)
            {
                // 从 TrayIcons 集合移除时 Avalonia 会释放该托盘图标；不在集合里时才自行释放，避免重复释放原生对象
                removed = icons.Remove(trayIcon);
            }
        }
        catch
        {
        }

        if (!removed)
        {
            try
            {
                trayIcon.Dispose();
            }
            catch
            {
            }
        }
    }
}
