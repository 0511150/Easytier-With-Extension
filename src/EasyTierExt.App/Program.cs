using System.Runtime.InteropServices;
using Avalonia;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Core;

namespace EasyTierExt.App;

internal static partial class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // 被提权启动的特权助手（Linux pkexec / macOS osascript）：不初始化界面
        if (CoreHelperEntry.IsHelperInvocation(args))
        {
            return CoreHelperEntry.Run(args);
        }

        // Windows：清单为 asInvoker，界面初始化之前先取得管理员权限（免 UAC 计划任务或 runas），当前进程随即退出
        if (OperatingSystem.IsWindows() && EnsureElevatedOnWindows(args) is { } exitCode)
        {
            return exitCode;
        }

        App.IsAutoStartLaunch = args.Any(a => string.Equals(a, AutoStartService.AutoStartArg, StringComparison.OrdinalIgnoreCase));
        App.IsUiGallery = args.Any(a => string.Equals(a, App.UiGalleryArg, StringComparison.OrdinalIgnoreCase));
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>已是管理员时返回 null（继续启动）；否则重新以管理员启动并返回本进程的退出码。</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static int? EnsureElevatedOnWindows(string[] args)
    {
        // 界面组件预览（开发用）不需要管理员
        if (args.Any(a => string.Equals(a, App.UiGalleryArg, StringComparison.OrdinalIgnoreCase))) return null;

        bool elevated;
        try
        {
            elevated = ElevatedLaunchService.IsElevated();
        }
        catch
        {
            return null;
        }
        if (elevated) return null;

        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return null;
        bool relaunched = args.Any(a => string.Equals(a, ElevatedLaunchService.ElevatedLaunchArg, StringComparison.OrdinalIgnoreCase));
        var otherArgs = args.Where(a => !string.Equals(a, ElevatedLaunchService.ElevatedLaunchArg, StringComparison.OrdinalIgnoreCase)).ToList();

        bool taskMatches = false;
        if (!relaunched && otherArgs.Count == 0)
        {
            try { taskMatches = ElevatedLaunchService.TaskMatches(exe); } catch { }
        }

        switch (ElevatedLaunchService.Decide(false, relaunched, otherArgs.Count > 0, taskMatches))
        {
            case StartupElevation.RunTask:
                if (ElevatedLaunchService.TryRunTask()) return 0;
                goto case StartupElevation.RunAs;
            case StartupElevation.RunAs:
                if (ElevatedLaunchService.RelaunchElevated(exe, otherArgs)) return 0;
                ShowMessage(ElevatedLaunchService.NeedAdminMessage);
                return 1;
            case StartupElevation.Fail:
                ShowMessage(ElevatedLaunchService.NeedAdminMessage);
                return 1;
            default:
                return null;
        }
    }

    private static void ShowMessage(string text)
    {
        try
        {
            MessageBoxW(IntPtr.Zero, text, "EasyTier with Extension", 0x30 /* MB_ICONWARNING */);
        }
        catch
        {
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new MacOSPlatformOptions { ShowInDock = true })
            .LogToTrace();
}
