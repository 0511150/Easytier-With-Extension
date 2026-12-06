// =====================================================================================
// Linux（X11）平台入口：XRandR 显示器（X11DisplayProvider）、XInput2 + 抓取捕获（X11InputCapture）、XTest 注入（XTestInputInjector）。
// 由 MouseSharePlatform.Create() 在 OperatingSystem.IsLinux() 时创建；Windows 上的单元测试也会构造本类，
// 此时不加载任何 X 库（依赖库按缺失处理）。Wayland / 没有图形会话时使用不工作的占位组件（不连接 XWayland：
// 经它注入或抓取对 Wayland 程序无效），界面提示改用 X11 会话，对方切换过来会被退回。
//
// ProbeCapability：会话（Wayland / 没有 DISPLAY 时直接不支持）→ 依赖库 → X 服务器（能否连接、XTEST / XInput 2.2 扩展），
// 规则见 LinuxCapabilities.Evaluate。每 2 秒调用一次：连上 X 服务器后结果不再变化，缓存起来；连不上时每次重试。
// 释放顺序：先释放捕获端（结束输入线程、解除抓取、恢复光标），再释放注入器与显示器提供者（关闭各自的 X 连接）。
// =====================================================================================

using System.Runtime.Versioning;
using static EasyTierExt.Contracts.Localization.Lang;

namespace MouseShare.Platform.Linux;

/// <summary>Linux（X11）平台实现：XRandR 显示器、XInput2 + 抓取捕获、XTest 注入。</summary>
public sealed class LinuxPlatform : IMouseSharePlatform
{
    private readonly LinuxSessionInfo _session;
    private readonly IDisplayProvider _displays;
    private readonly IInputCapture _capture;
    private readonly IIdentifyOverlay _overlay;
    private readonly IInputInjector _injector;
    private readonly object _probeLock = new();
    private PlatformCapability? _cached;

    public LinuxPlatform(LinuxSessionInfo session)
    {
        _session = session;
        if (session.Kind == LinuxSessionKind.X11)
        {
            var capture = new X11InputCapture(session.DisplayName);
            _displays = new X11DisplayProvider(session.DisplayName);
            _capture = capture;
            _overlay = capture;
            _injector = new XTestInputInjector(session.DisplayName);
        }
        else
        {
            // Wayland / 没有图形会话：不连接 XWayland（经它注入或抓取对其他程序无效），对方切换过来会被退回
            var capture = new InertInputCapture();
            _displays = new EmptyDisplayProvider();
            _capture = capture;
            _overlay = capture;
            _injector = new InertInputInjector();
        }
    }

    public LinuxSessionInfo Session => _session;

    public string Name => _session.Kind == LinuxSessionKind.Wayland ? "Linux (Wayland)" : "Linux (X11)";

    public IDisplayProvider Displays => _displays;

    public IInputCapture Capture => _capture;

    public IInputInjector Injector => _injector;

    public IIdentifyOverlay Overlay => _overlay;

    public PlatformCapability ProbeCapability()
    {
        if (LinuxCapabilities.ForSession(_session) is { } blocked) return blocked;
        lock (_probeLock)
        {
            if (_cached is { } cached) return cached;
            try
            {
                IReadOnlyList<string> missing;
                X11ServerInfo? server = null;
                if (OperatingSystem.IsLinux())
                {
                    missing = LinuxCapabilities.FindMissingLibraries(X11Native.IsLibraryLoaded);
                    if (!missing.Contains(LinuxCapabilities.LibX11)) server = QueryServer(_session.DisplayName);
                }
                else
                {
                    // 只在单元测试中出现：不加载任何 X 库，按全部缺失处理
                    missing = LinuxCapabilities.RequiredLibraries;
                }

                var capability = LinuxCapabilities.Evaluate(_session, missing, server);
                // 依赖库只在启动时加载一次、服务器扩展不会变化：连上服务器（或根本没有 libX11）后结果固定
                if (server is { Connected: true } || missing.Contains(LinuxCapabilities.LibX11)) _cached = capability;
                return capability;
            }
            catch (Exception ex)
            {
                return PlatformCapability.Unsupported(Tr("无法检测系统支持情况", "Can't check system support"), ex.Message);
            }
        }
    }

    /// <summary>用一个临时连接查询 X 服务器的扩展。</summary>
    [SupportedOSPlatform("linux")]
    private static X11ServerInfo QueryServer(string? displayName)
    {
        var dpy = X11Native.OpenDisplay(displayName);
        if (dpy == IntPtr.Zero) return X11ServerInfo.NotConnected;
        try
        {
            bool xtest = X11Native.XTestQuery(dpy);
            int major = 0, minor = 0;
            if (X11Native.HasXi && X11Native.QueryExtension(dpy, "XInputExtension", out _))
            {
                major = 2;
                minor = 2;
                if (!X11Native.XIQueryVersion(dpy, ref major, ref minor)) major = minor = 0;
            }
            bool xfixes = X11Native.XFixesMajorVersion(dpy) > 0;
            bool randr = X11Native.XRRVersion(dpy).Major > 0;
            return new X11ServerInfo(true, xtest, major, minor, xfixes, randr);
        }
        finally
        {
            X11Native.CloseDisplay(dpy);
        }
    }

    /// <summary>Linux 上没有可以代为打开的设置页面（切换会话、安装依赖都需要用户自己操作）。</summary>
    public bool TryFixCapability() => false;

    public void Dispose()
    {
        _capture.Dispose();
        (_injector as IDisposable)?.Dispose();
        (_displays as IDisposable)?.Dispose();
    }
}
