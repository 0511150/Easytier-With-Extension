using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace EasyTierExt.App;

public partial class App : Application
{
    /// <summary>--ui-gallery：只打开声明式控件预览窗口，供插件开发者查看效果。</summary>
    public const string UiGalleryArg = "--ui-gallery";

    public static bool IsAutoStartLaunch { get; set; }
    public static bool IsUiGallery { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (IsUiGallery)
            {
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
                desktop.MainWindow = new Controls.UiGalleryWindow();
            }
            else
            {
                // 关闭窗口默认最小化到托盘，只有托盘菜单“退出”才结束进程
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var window = new MainWindow(IsAutoStartLaunch);
                if (!IsAutoStartLaunch || !window.CanHideToTray)
                {
                    // 设为 MainWindow 后由生命周期负责首次显示；开机自启时只驻留托盘
                    // （系统没有托盘时仍显示窗口，否则程序将无法再被打开）
                    desktop.MainWindow = window;
                }
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
