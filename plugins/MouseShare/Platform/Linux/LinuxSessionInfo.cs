// =====================================================================================
// Linux 图形会话检测（已完成，纯函数，mouseshare-linux 直接使用，不需要修改）。
//
// 共享鼠标在 Linux 上只支持 X11（Xorg）会话：全局读取光标 / 键盘（XInput2、XGrabPointer / XGrabKeyboard）
// 与模拟输入（XTest）在 Wayland 下对其他程序无效（XWayland 只能看到 X11 客户端），因此 Wayland 会话直接判为不支持，
// 即使同时设置了 DISPLAY（XWayland）也一样。
// 插件由主程序启动并继承其环境变量（DISPLAY、XDG_SESSION_TYPE、WAYLAND_DISPLAY、XAUTHORITY）。
// =====================================================================================

namespace MouseShare.Platform.Linux;

public enum LinuxSessionKind
{
    /// <summary>X11（Xorg）会话，可以使用。</summary>
    X11,

    /// <summary>Wayland 会话，不支持。</summary>
    Wayland,

    /// <summary>没有图形会话（DISPLAY 为空）。</summary>
    None
}

/// <summary>当前 Linux 图形会话。</summary>
/// <param name="Kind">会话类型。</param>
/// <param name="DisplayName">X11 显示名（DISPLAY，如 <c>:0</c>），传给 XOpenDisplay；null 表示未设置。</param>
/// <param name="SessionType">XDG_SESSION_TYPE 原值（小写），诊断用。</param>
public sealed record LinuxSessionInfo(LinuxSessionKind Kind, string? DisplayName, string? SessionType)
{
    /// <summary>
    /// 按环境变量判断会话类型：
    /// XDG_SESSION_TYPE=wayland → Wayland；=x11 → 有 DISPLAY 时为 X11，否则 None；
    /// 未设置或其他值时：有 WAYLAND_DISPLAY → Wayland，有 DISPLAY → X11，否则 None。
    /// </summary>
    public static LinuxSessionInfo Detect(Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        string? type = Normalize(getEnvironmentVariable("XDG_SESSION_TYPE"))?.ToLowerInvariant();
        string? display = Normalize(getEnvironmentVariable("DISPLAY"));
        string? wayland = Normalize(getEnvironmentVariable("WAYLAND_DISPLAY"));

        LinuxSessionKind kind = type switch
        {
            "wayland" => LinuxSessionKind.Wayland,
            "x11" => display is null ? LinuxSessionKind.None : LinuxSessionKind.X11,
            _ when wayland is not null => LinuxSessionKind.Wayland,
            _ when display is not null => LinuxSessionKind.X11,
            _ => LinuxSessionKind.None
        };
        return new LinuxSessionInfo(kind, display, type);
    }

    private static string? Normalize(string? value)
    {
        var v = value?.Trim();
        return string.IsNullOrEmpty(v) ? null : v;
    }
}
