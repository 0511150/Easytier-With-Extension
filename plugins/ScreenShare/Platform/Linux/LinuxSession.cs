// ============================================================================================
// Linux 会话类型检测（纯函数）与当前进程的会话 / DISPLAY 读取。
// ============================================================================================

namespace ScreenShare.Platform.Linux;

public enum LinuxDisplayServer
{
    /// <summary>无法判断（无图形会话，如 SSH / 服务）。</summary>
    Unknown,

    /// <summary>X11 / Xorg：可以 x11grab 采集与 XTest 注入。</summary>
    X11,

    /// <summary>Wayland：普通程序不能直接采集全局屏幕或注入键鼠。</summary>
    Wayland
}

public static class LinuxSession
{
    /// <summary>
    /// 按环境变量判断会话类型：XDG_SESSION_TYPE 优先；没有时 WAYLAND_DISPLAY 表示 Wayland（同时存在的 DISPLAY 只是 XWayland 兼容层），
    /// 只有 DISPLAY 表示 X11。
    /// </summary>
    public static LinuxDisplayServer Detect(string? xdgSessionType, string? waylandDisplay, string? display)
    {
        var type = xdgSessionType?.Trim().ToLowerInvariant();
        if (type == "wayland") return LinuxDisplayServer.Wayland;
        if (type == "x11") return LinuxDisplayServer.X11;
        if (!string.IsNullOrWhiteSpace(waylandDisplay)) return LinuxDisplayServer.Wayland;
        if (!string.IsNullOrWhiteSpace(display)) return LinuxDisplayServer.X11;
        return LinuxDisplayServer.Unknown;
    }

    /// <summary>当前进程所在的会话类型（读取环境变量，每次调用都重新判断）。</summary>
    public static LinuxDisplayServer Current => Detect(
        Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"),
        Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"),
        Environment.GetEnvironmentVariable("DISPLAY"));

    /// <summary>当前的 X 显示名（DISPLAY 环境变量，如 “:0”）；未设置时为 null。</summary>
    public static string? DisplayVariable
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("DISPLAY")?.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }
    }

    /// <summary>
    /// 能否按 X11 方式采集与注入（纯函数）：不是 Wayland 会话且有 X 显示名。
    /// Wayland 会话里的 DISPLAY 只是 XWayland 兼容层，看不到原生 Wayland 窗口，也控制不了它们，因此不使用。
    /// </summary>
    public static bool IsX11Usable(LinuxDisplayServer session, string? display) =>
        session != LinuxDisplayServer.Wayland && !string.IsNullOrWhiteSpace(display);

    /// <summary>当前进程能否按 X11 方式采集与注入（见 <see cref="IsX11Usable"/>）。</summary>
    public static bool CanUseX11 => IsX11Usable(Current, DisplayVariable);
}
