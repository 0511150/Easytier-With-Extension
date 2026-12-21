using System.Runtime.InteropServices;
using Avalonia;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Core;
using EasyTierExt.HostCore.Plugins;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App;

internal static partial class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // 共享 .NET 运行时插件子进程：不初始化界面、不抢单实例锁、不触发 UAC
        if (PluginRunnerEntry.IsRunnerInvocation(args))
        {
            return PluginRunnerEntry.Run(args);
        }

        // 被提权启动的特权助手（Linux pkexec / macOS osascript）：不初始化界面
        if (CoreHelperEntry.IsHelperInvocation(args))
        {
            return CoreHelperEntry.Run(args);
        }

        // 切换语言后的重启（3.0.3 起）：等旧进程退出（释放单实例锁）后再继续
        WaitForPreviousInstance(args);

        App.IsAutoStartLaunch = args.Any(a => string.Equals(a, AutoStartService.AutoStartArg, StringComparison.OrdinalIgnoreCase));
        App.IsUiGallery = args.Any(a => string.Equals(a, App.UiGalleryArg, StringComparison.OrdinalIgnoreCase));
        App.ReconnectNetworkIds = MainWindow.ParseReconnectNetworksArg(args);
        string dataRoot = ClientConfigStore.GetDefaultAppDataRoot();
        // 界面语言在创建任何界面之前确定，插件进程经环境变量继承
        EasyTierExt.Contracts.Localization.Lang.Set(ClientConfigStore.ReadLanguageSetting(dataRoot));

        // 已有实例在运行：先唤醒它再退出（Windows 上不必再弹 UAC）
        if (!App.IsUiGallery && SingleInstanceGuard.IsHeldByAnother(dataRoot)
            && (App.IsAutoStartLaunch || SingleInstanceGuard.TrySignalExisting(dataRoot, TimeSpan.FromSeconds(2))))
        {
            return 0;
        }

        // Windows：清单为 asInvoker，界面初始化之前先取得管理员权限（免 UAC 计划任务或 runas），当前进程随即退出
        if (OperatingSystem.IsWindows() && EnsureElevatedOnWindows(args) is { } exitCode)
        {
            return exitCode;
        }

        if (!App.IsUiGallery && AcquireSingleInstance(dataRoot) is { } busyExitCode)
        {
            return busyExitCode;
        }
        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            InstanceGuard?.Dispose();
        }
    }

    /// <summary><c>--wait-pid &lt;pid&gt;</c>：最多等 20 秒，直到该进程退出。</summary>
    private static void WaitForPreviousInstance(string[] args)
    {
        int i = Array.IndexOf(args, MainWindow.WaitPidArg);
        if (i < 0 || i + 1 >= args.Length || !int.TryParse(args[i + 1], out var pid)) return;
        try
        {
            using var previous = System.Diagnostics.Process.GetProcessById(pid);
            previous.WaitForExit(TimeSpan.FromSeconds(20));
        }
        catch
        {
            // 已经退出
        }
    }

    /// <summary>本进程持有的单实例锁（界面启动后监听其他实例的唤醒请求）；无法加锁时为 null。</summary>
    internal static SingleInstanceGuard? InstanceGuard { get; private set; }

    /// <summary>
    /// 取得单实例锁，成功返回 null 继续启动。已有实例时：开机自启直接退出；否则唤醒它的主窗口后退出，
    /// 对方没有响应（例如更新后旧进程正在退出）时最多等 10 秒锁释放，仍不行就提示“已在运行”。
    /// </summary>
    private static int? AcquireSingleInstance(string dataRoot)
    {
        try
        {
            InstanceGuard = SingleInstanceGuard.TryAcquire(dataRoot);
            if (InstanceGuard is not null) return null;
            if (App.IsAutoStartLaunch) return 0;
            if (SingleInstanceGuard.TrySignalExisting(dataRoot, TimeSpan.FromSeconds(2))) return 0;
            InstanceGuard = SingleInstanceGuard.TryAcquire(dataRoot, TimeSpan.FromSeconds(10));
            if (InstanceGuard is not null) return null;
        }
        catch
        {
            // 锁文件无法访问：无法判断是否已在运行，放行启动
            return null;
        }

        if (OperatingSystem.IsWindows()) ShowMessage(AlreadyRunningText);
        else Console.Error.WriteLine(AlreadyRunningText);
        return 1;
    }

    /// <summary>“已在运行”提示（中文与 <see cref="SingleInstanceGuard.AlreadyRunningMessage"/> 相同）。</summary>
    private static string AlreadyRunningText => Tr(SingleInstanceGuard.AlreadyRunningMessage,
        "EasyTier with Extension is already running. Open the main window from the tray or menu bar icon.");

    /// <summary>需要管理员权限的提示（中文与 <see cref="ElevatedLaunchService.NeedAdminMessage"/> 相同）。</summary>
    private static string NeedAdminText => Tr(ElevatedLaunchService.NeedAdminMessage,
        "EasyTier with Extension needs administrator rights to create the virtual network adapter and start the EasyTier core.\n" +
        "Choose \"Yes\" in the User Account Control window, or right-click the app and choose \"Run as administrator\".");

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
                ShowMessage(NeedAdminText);
                return 1;
            case StartupElevation.Fail:
                ShowMessage(NeedAdminText);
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
