// =====================================================================================
// Linux 剪贴板环境判断（纯函数，可在任意系统上测试）：图形会话类型、命令行工具位置，以及据此选择的实现与界面提示。
// 运行时由 ClipboardPlatform 传入真实的环境变量与文件系统；单元测试传入假的。
// =====================================================================================

using ClipboardShare.Clipboard;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare.Platform.Linux;

public enum LinuxDisplayServer
{
    /// <summary>没有图形会话（DISPLAY 与 WAYLAND_DISPLAY 都为空）。</summary>
    None,
    X11,
    Wayland
}

/// <summary>当前图形会话。</summary>
/// <param name="Kind">会话类型：设置了 WAYLAND_DISPLAY 为 Wayland，否则设置了 DISPLAY 为 X11。</param>
/// <param name="X11Display">DISPLAY 环境变量（Wayland 会话中有值表示可以通过 XWayland 使用 xclip / xsel）。</param>
public sealed record LinuxClipboardSession(LinuxDisplayServer Kind, string? X11Display)
{
    /// <summary>能否连接 X 服务器（X11 会话，或带 XWayland 的 Wayland 会话）。</summary>
    public bool HasX11Display => !string.IsNullOrWhiteSpace(X11Display);

    public static LinuxClipboardSession Detect(Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        string? wayland = Normalize(getEnvironmentVariable("WAYLAND_DISPLAY"));
        string? display = Normalize(getEnvironmentVariable("DISPLAY"));
        string? sessionType = Normalize(getEnvironmentVariable("XDG_SESSION_TYPE"));

        if (wayland is not null) return new LinuxClipboardSession(LinuxDisplayServer.Wayland, display);
        if (display is not null) return new LinuxClipboardSession(LinuxDisplayServer.X11, display);
        // 只有 XDG_SESSION_TYPE=wayland：wl-paste 会连接默认的 wayland-0
        if (string.Equals(sessionType, "wayland", StringComparison.OrdinalIgnoreCase))
        {
            return new LinuxClipboardSession(LinuxDisplayServer.Wayland, null);
        }
        return new LinuxClipboardSession(LinuxDisplayServer.None, null);
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>找到的剪贴板命令行工具（完整路径；未安装为 null）。</summary>
public sealed record LinuxClipboardTools(string? WlPaste, string? WlCopy, string? Xclip, string? Xsel)
{
    public const string WlPasteName = "wl-paste";
    public const string WlCopyName = "wl-copy";
    public const string XclipName = "xclip";
    public const string XselName = "xsel";

    public static LinuxClipboardTools None { get; } = new(null, null, null, null);

    /// <summary>wl-paste 与 wl-copy 都已安装。</summary>
    public bool HasWlClipboard => WlPaste is not null && WlCopy is not null;

    /// <summary>PATH 之外也查找的目录（桌面环境启动的程序 PATH 可能不完整）。</summary>
    public static readonly IReadOnlyList<string> FallbackDirectories = ["/usr/local/bin", "/usr/bin", "/bin"];

    /// <summary>按随包目录、PATH（冒号分隔）与 <see cref="FallbackDirectories"/> 查找各工具。</summary>
    public static LinuxClipboardTools Find(string? pathVariable, Func<string, bool> fileExists, IEnumerable<string>? extraLeadingDirectories = null)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        var leading = (extraLeadingDirectories ?? [])
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim())
            .Where(d => d.StartsWith('/'));
        var directories = leading
            .Concat((pathVariable ?? string.Empty)
                .Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(d => d.StartsWith('/')))
            .Concat(FallbackDirectories)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        string? Locate(string name)
        {
            foreach (var dir in directories)
            {
                string candidate = dir.TrimEnd('/') + "/" + name;
                bool exists;
                try { exists = fileExists(candidate); }
                catch { exists = false; }
                if (exists) return candidate;
            }
            return null;
        }

        return new LinuxClipboardTools(Locate(WlPasteName), Locate(WlCopyName), Locate(XclipName), Locate(XselName));
    }
}

/// <summary>Linux 上访问剪贴板的方式。</summary>
public enum LinuxClipboardMode
{
    Unavailable,

    /// <summary>wl-paste / wl-copy（Wayland）。</summary>
    WlClipboard,

    /// <summary>xclip（X11，或经 XWayland）：文字与图片。</summary>
    Xclip,

    /// <summary>xsel（X11，或经 XWayland）：只有文字。</summary>
    Xsel
}

/// <summary>选择结果。</summary>
/// <param name="Mode">首选方式。</param>
/// <param name="Fallback">首选为 wl-clipboard 但合成器不允许后台读取剪贴板（如 GNOME）时改用的方式。</param>
/// <param name="Capabilities">界面提示（wl-clipboard 的最终能力在启动探测后确定）。</param>
public sealed record LinuxClipboardPlan(LinuxClipboardMode Mode, LinuxClipboardMode Fallback, ClipboardCapabilities Capabilities);

/// <summary>按会话与已安装的工具选择实现，并给出界面提示文案。</summary>
public static class LinuxClipboardPlanner
{
    public static string WlClipboardName => Tr("wl-clipboard（Wayland）", "wl-clipboard (Wayland)");
    public static string XclipName => Tr("xclip（X11）", "xclip (X11)");
    public static string XclipXWaylandName => Tr("xclip（经 XWayland）", "xclip (via XWayland)");
    public static string XselName => Tr("xsel（X11）", "xsel (X11)");
    public static string XselXWaylandName => Tr("xsel（经 XWayland）", "xsel (via XWayland)");

    /// <summary>Wayland 会话的安装命令（GNOME 等不允许后台读取 Wayland 剪贴板的桌面需要 xclip 经 XWayland 读取）。</summary>
    public static string WaylandInstallHint => Tr(
        "Debian / Ubuntu：sudo apt install wl-clipboard xclip；Fedora：sudo dnf install wl-clipboard xclip；Arch：sudo pacman -S wl-clipboard xclip",
        "Debian / Ubuntu: sudo apt install wl-clipboard xclip; Fedora: sudo dnf install wl-clipboard xclip; Arch: sudo pacman -S wl-clipboard xclip");

    /// <summary>X11 会话（或经 XWayland 读取）的安装命令。</summary>
    public static string X11InstallHint => Tr(
        "Debian / Ubuntu：sudo apt install xclip；Fedora：sudo dnf install xclip；Arch：sudo pacman -S xclip",
        "Debian / Ubuntu: sudo apt install xclip; Fedora: sudo dnf install xclip; Arch: sudo pacman -S xclip");

    public static LinuxClipboardPlan Plan(LinuxClipboardSession session, LinuxClipboardTools tools)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(tools);

        switch (session.Kind)
        {
            case LinuxDisplayServer.Wayland:
            {
                var x11Fallback = X11Mode(session, tools);
                if (tools.HasWlClipboard)
                {
                    return new LinuxClipboardPlan(LinuxClipboardMode.WlClipboard, x11Fallback, new ClipboardCapabilities
                    {
                        BackendName = WlClipboardName,
                        CanMonitor = true,
                        CanWrite = true,
                        SupportsImages = true
                    });
                }
                if (x11Fallback == LinuxClipboardMode.Xclip)
                {
                    return new LinuxClipboardPlan(LinuxClipboardMode.Xclip, LinuxClipboardMode.Unavailable, XclipCapabilities(true) with
                    {
                        Notice = Tr("未找到 wl-clipboard，已改用 xclip 通过 XWayland 访问剪贴板，部分只支持 Wayland 的程序复制的内容可能无法同步。",
                            "wl-clipboard wasn't found, so xclip is used through XWayland instead. Content copied in some Wayland-only apps may not sync."),
                        InstallHint = WaylandInstallHint
                    });
                }
                if (x11Fallback == LinuxClipboardMode.Xsel)
                {
                    return new LinuxClipboardPlan(LinuxClipboardMode.Xsel, LinuxClipboardMode.Unavailable, XselCapabilities(true) with
                    {
                        Notice = Tr("未找到 wl-clipboard 与 xclip，已改用 xsel 通过 XWayland 访问剪贴板，只能同步文字，图片不会同步。",
                            "wl-clipboard and xclip weren't found, so xsel is used through XWayland instead. Only text syncs, images don't."),
                        InstallHint = WaylandInstallHint
                    });
                }
                return Unavailable(WlClipboardName,
                    Tr("未找到 wl-clipboard（wl-paste / wl-copy），无法读写剪贴板，复制的内容不会同步，也无法写入收到的内容。",
                        "wl-clipboard (wl-paste / wl-copy) wasn't found, so the clipboard can't be read or written. Copied content won't sync and received content can't be written."),
                    WaylandInstallHint);
            }
            case LinuxDisplayServer.X11:
            {
                var mode = X11Mode(session, tools);
                if (mode == LinuxClipboardMode.Xclip)
                {
                    return new LinuxClipboardPlan(LinuxClipboardMode.Xclip, LinuxClipboardMode.Unavailable, XclipCapabilities(false));
                }
                if (mode == LinuxClipboardMode.Xsel)
                {
                    return new LinuxClipboardPlan(LinuxClipboardMode.Xsel, LinuxClipboardMode.Unavailable, XselCapabilities(false) with
                    {
                        Notice = Tr("未找到 xclip，已改用 xsel，只能同步文字，图片不会同步。", "xclip wasn't found, so xsel is used instead. Only text syncs, images don't."),
                        InstallHint = X11InstallHint
                    });
                }
                return Unavailable(XclipName,
                    Tr("未找到 xclip 或 xsel，无法读写剪贴板，复制的内容不会同步，也无法写入收到的内容。",
                        "Neither xclip nor xsel was found, so the clipboard can't be read or written. Copied content won't sync and received content can't be written."),
                    X11InstallHint);
            }
            default:
                return Unavailable(Tr("Linux 剪贴板", "Linux clipboard"),
                    Tr("未检测到图形界面（DISPLAY 与 WAYLAND_DISPLAY 环境变量均为空），无法访问剪贴板。请在桌面会话中直接启动主程序（不要用 sudo 或其他用户运行）。",
                        "No graphical session was detected (DISPLAY and WAYLAND_DISPLAY are both empty), so the clipboard can't be accessed. Start the main app directly in your desktop session (not with sudo or as another user)."),
                    null);
        }
    }

    /// <summary>
    /// wl-clipboard 启动探测失败后的能力：<paramref name="fallback"/> 为改用的方式；
    /// <paramref name="noDataControl"/> 为 true 表示合成器不支持后台读取剪贴板（data-control 协议），否则为 wl-paste 无法运行（<paramref name="error"/>）。
    /// </summary>
    public static ClipboardCapabilities AfterWaylandProbeFailed(LinuxClipboardMode fallback, bool noDataControl, string? error, bool hasX11Display)
    {
        string reason = noDataControl
            ? Tr("当前桌面（如 GNOME）不允许后台程序直接读取 Wayland 剪贴板", "This desktop (e.g. GNOME) doesn't let background apps read the Wayland clipboard")
            : Tr($"wl-paste 无法运行（{(string.IsNullOrWhiteSpace(error) ? "未知错误" : error.Trim())}）", $"wl-paste can't run ({(string.IsNullOrWhiteSpace(error) ? "unknown error" : error.Trim())})");
        switch (fallback)
        {
            case LinuxClipboardMode.Xclip:
                return XclipCapabilities(true) with { Notice = Tr($"{reason}，已改用 xclip 通过 XWayland 同步剪贴板。", $"{reason}, so xclip is used through XWayland to sync the clipboard.") };
            case LinuxClipboardMode.Xsel:
                return XselCapabilities(true) with
                {
                    Notice = Tr($"{reason}，已改用 xsel 通过 XWayland 同步剪贴板，只能同步文字，图片不会同步。", $"{reason}, so xsel is used through XWayland to sync the clipboard. Only text syncs, images don't."),
                    InstallHint = X11InstallHint
                };
        }

        if (noDataControl)
        {
            // 仍可用 wl-copy 写入收到的内容
            return new ClipboardCapabilities
            {
                BackendName = WlClipboardName,
                CanMonitor = false,
                CanWrite = true,
                SupportsImages = true,
                Problem = hasX11Display
                    ? Tr($"{reason}，本机复制的内容无法自动同步（仍可接收其他设备的内容）。安装 xclip 后可通过 XWayland 读取。",
                        $"{reason}, so what you copy on this device can't sync automatically (you can still receive from other devices). Install xclip to read it through XWayland.")
                    : Tr($"{reason}，本机复制的内容无法自动同步（仍可接收其他设备的内容）。",
                        $"{reason}, so what you copy on this device can't sync automatically (you can still receive from other devices)."),
                InstallHint = hasX11Display ? X11InstallHint : null
            };
        }

        return new ClipboardCapabilities
        {
            BackendName = WlClipboardName,
            Problem = Tr($"{reason}，无法访问剪贴板。", $"{reason}, so the clipboard can't be accessed."),
            InstallHint = WaylandInstallHint
        };
    }

    private static LinuxClipboardMode X11Mode(LinuxClipboardSession session, LinuxClipboardTools tools)
    {
        if (!session.HasX11Display) return LinuxClipboardMode.Unavailable;
        if (tools.Xclip is not null) return LinuxClipboardMode.Xclip;
        if (tools.Xsel is not null) return LinuxClipboardMode.Xsel;
        return LinuxClipboardMode.Unavailable;
    }

    private static ClipboardCapabilities XclipCapabilities(bool viaXWayland) => new()
    {
        BackendName = viaXWayland ? XclipXWaylandName : XclipName,
        CanMonitor = true,
        CanWrite = true,
        SupportsImages = true
    };

    private static ClipboardCapabilities XselCapabilities(bool viaXWayland) => new()
    {
        BackendName = viaXWayland ? XselXWaylandName : XselName,
        CanMonitor = true,
        CanWrite = true,
        SupportsImages = false
    };

    private static LinuxClipboardPlan Unavailable(string name, string problem, string? installHint) =>
        new(LinuxClipboardMode.Unavailable, LinuxClipboardMode.Unavailable, new ClipboardCapabilities
        {
            BackendName = name,
            Problem = problem,
            InstallHint = installHint
        });
}
