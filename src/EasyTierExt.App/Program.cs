using Avalonia;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Core;

namespace EasyTierExt.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // 被提权启动的特权助手（Linux pkexec / macOS osascript）：不初始化界面
        if (CoreHelperEntry.IsHelperInvocation(args))
        {
            return CoreHelperEntry.Run(args);
        }

        App.IsAutoStartLaunch = args.Any(a => string.Equals(a, AutoStartService.AutoStartArg, StringComparison.OrdinalIgnoreCase));
        App.IsUiGallery = args.Any(a => string.Equals(a, App.UiGalleryArg, StringComparison.OrdinalIgnoreCase));
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new MacOSPlatformOptions { ShowInDock = true })
            .LogToTrace();
}
