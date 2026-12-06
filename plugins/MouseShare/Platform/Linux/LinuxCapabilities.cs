// =====================================================================================
// Linux 能力判断与界面提示（纯函数，可在任意系统上测试）。
// LinuxPlatform.ProbeCapability 按“会话 → 依赖库 → X 服务器（连接与扩展）”的顺序组合这里的提示。
// 文案风格：标题短句，内容说明原因与解决办法，中文全角标点。
// =====================================================================================

using static EasyTierExt.Contracts.Localization.Lang;

namespace MouseShare.Platform.Linux;

/// <summary>
/// 打开 X 连接后查询到的服务器能力。
/// </summary>
/// <param name="Connected">XOpenDisplay 是否成功。</param>
/// <param name="HasXTest">服务器启用了 XTEST 扩展（注入键鼠）。</param>
/// <param name="XInputMajor">协商后的 XInput 主版本（不支持时为 0）。</param>
/// <param name="XInputMinor">协商后的 XInput 次版本。</param>
/// <param name="HasXFixes">服务器启用了 XFIXES 扩展（隐藏光标、点击穿透的识别浮层）。</param>
/// <param name="HasRandR">服务器启用了 RANDR 扩展（多显示器几何）。</param>
public sealed record X11ServerInfo(bool Connected, bool HasXTest, int XInputMajor, int XInputMinor, bool HasXFixes, bool HasRandR)
{
    /// <summary>无法连接时的结果。</summary>
    public static X11ServerInfo NotConnected { get; } = new(false, false, 0, 0, false, false);

    /// <summary>
    /// 是否支持全局读取原始键鼠事件并区分来源设备：需要 XInput 2.2 及以上
    /// （libXi 只在协商版本 ≥ 2.2 时填写原始事件的 sourceid，过滤本插件 XTest 注入的事件依赖它）。
    /// </summary>
    public bool SupportsRawInput => XInputMajor > 2 || (XInputMajor == 2 && XInputMinor >= 2);
}

/// <summary>Linux 上的能力判断与界面提示文案。</summary>
public static class LinuxCapabilities
{
    public const string LibX11 = "libX11.so.6";
    public const string LibXtst = "libXtst.so.6";
    public const string LibXi = "libXi.so.6";
    public const string LibXfixes = "libXfixes.so.3";
    public const string LibXrandr = "libXrandr.so.2";

    /// <summary>X11 实现依赖的系统库（Xlib、XTest 注入、XInput2 原始事件、XFixes 隐藏光标、XRandR 显示器）。</summary>
    public static readonly IReadOnlyList<string> RequiredLibraries = [LibX11, LibXtst, LibXi, LibXfixes, LibXrandr];

    /// <summary>会话不可用时的能力描述；X11 会话返回 null。</summary>
    public static PlatformCapability? ForSession(LinuxSessionInfo session) => session.Kind switch
    {
        LinuxSessionKind.Wayland => PlatformCapability.Unsupported(
            Tr("需要 X11 会话", "X11 session required"),
            Tr("当前是 Wayland 会话，系统不允许普通程序全局读取或模拟键盘鼠标，共享鼠标无法工作。" +
               "请注销后在登录界面选择 X11 会话（如“Ubuntu on Xorg”“GNOME on Xorg”“Plasma (X11)”）再重新登录。",
               "This is a Wayland session, which doesn't let regular apps read or simulate the keyboard and mouse globally, so Mouse Share can't work. " +
               "Log out, choose an X11 session on the login screen (e.g. \"Ubuntu on Xorg\", \"GNOME on Xorg\", \"Plasma (X11)\") and log in again.")),
        LinuxSessionKind.None => PlatformCapability.Unsupported(
            Tr("未检测到图形界面", "No graphical session detected"),
            Tr("未检测到 X11 显示（DISPLAY 环境变量为空），共享鼠标需要在 X11 图形会话中运行。",
               "No X11 display was detected (DISPLAY is empty). Mouse Share needs to run in an X11 graphical session.")),
        _ => null
    };

    /// <summary>返回加载失败的依赖库（按 <see cref="RequiredLibraries"/> 顺序）。</summary>
    public static IReadOnlyList<string> FindMissingLibraries(Func<string, bool> tryLoad, IEnumerable<string>? libraries = null)
    {
        ArgumentNullException.ThrowIfNull(tryLoad);
        var missing = new List<string>();
        foreach (var lib in libraries ?? RequiredLibraries)
        {
            bool ok;
            try { ok = tryLoad(lib); }
            catch { ok = false; }
            if (!ok) missing.Add(lib);
        }
        return missing;
    }

    /// <summary>缺少依赖库时的提示。</summary>
    public static PlatformIssue MissingLibrariesIssue(IReadOnlyList<string> missing) => new(
        Tr("缺少 X11 依赖库", "Missing X11 libraries"),
        Tr($"无法加载 {string.Join("、", missing)}。" +
           "Debian / Ubuntu：sudo apt install libx11-6 libxtst6 libxi6 libxfixes3 libxrandr2；" +
           "Fedora：sudo dnf install libX11 libXtst libXi libXfixes libXrandr；" +
           "Arch：sudo pacman -S libx11 libxtst libxi libxfixes libxrandr。安装后重新启用本插件。",
           $"Can't load {string.Join(", ", missing)}. " +
           "Debian / Ubuntu: sudo apt install libx11-6 libxtst6 libxi6 libxfixes3 libxrandr2; " +
           "Fedora: sudo dnf install libX11 libXtst libXi libXfixes libXrandr; " +
           "Arch: sudo pacman -S libx11 libxtst libxi libxfixes libxrandr. Then enable this plugin again."));

    /// <summary>无法连接 X 服务器（DISPLAY / XAUTHORITY 不对，或以其他用户身份运行）。</summary>
    public static PlatformIssue DisplayUnavailableIssue(string? displayName) => new(
        Tr("无法连接 X11 显示", "Can't connect to the X11 display"),
        Tr($"无法打开 X11 显示 {(string.IsNullOrEmpty(displayName) ? "（默认）" : displayName)}，共享鼠标无法读取或模拟键鼠。" +
           "请确认主程序由当前登录的用户在图形会话中直接启动（不要用 sudo 或其他用户运行），" +
           "且 DISPLAY、XAUTHORITY 环境变量正确；修正后重新启用本插件。",
           $"Can't open X11 display {(string.IsNullOrEmpty(displayName) ? "(default)" : displayName)}, so Mouse Share can't read or simulate the keyboard and mouse. " +
           "Make sure the main app was started directly by the logged-in user in the graphical session (not with sudo or as another user) " +
           "and that DISPLAY and XAUTHORITY are correct. Then enable this plugin again."));

    /// <summary>服务器没有 XTEST 扩展：不能被控制。</summary>
    public static PlatformIssue XTestUnavailableIssue(bool canControlOthers) => new(
        Tr("无法模拟键鼠", "Can't simulate keyboard and mouse"),
        Tr("X 服务器未启用 XTEST 扩展，本机无法被其他电脑控制" + (canControlOthers ? "（仍可以控制其他电脑）" : string.Empty) + "。" +
           "请检查 Xorg 配置中是否禁用了 XTEST（Option \"XTEST\" \"Disable\"）。",
           "The X server doesn't have the XTEST extension enabled, so other computers can't control this device" + (canControlOthers ? " (you can still control other computers)" : string.Empty) + ". " +
           "Check whether XTEST is disabled in your Xorg config (Option \"XTEST\" \"Disable\")."),
        canControlOthers ? PlatformIssue.SeverityWarning : PlatformIssue.SeverityError);

    /// <summary>XInput 版本过旧或不可用：不能控制其他电脑。</summary>
    public static PlatformIssue XInputUnavailableIssue(X11ServerInfo server, bool canBeControlled) => new(
        Tr("无法读取全局键鼠", "Can't read global keyboard and mouse input"),
        Tr((server.XInputMajor > 0
                ? $"X 服务器的 XInput 版本为 {server.XInputMajor}.{server.XInputMinor}，需要 2.2 及以上"
                : "X 服务器未启用 XInput 扩展") +
            "，本机无法控制其他电脑" + (canBeControlled ? "（仍可以被其他电脑控制）" : string.Empty) + "。请升级 Xorg 后重新启用本插件。",
            (server.XInputMajor > 0
                ? $"The X server has XInput {server.XInputMajor}.{server.XInputMinor}, but 2.2 or later is needed"
                : "The X server doesn't have the XInput extension enabled") +
            ", so this device can't control other computers" + (canBeControlled ? " (other computers can still control it)" : string.Empty) + ". Upgrade Xorg, then enable this plugin again."),
        canBeControlled ? PlatformIssue.SeverityWarning : PlatformIssue.SeverityError);

    /// <summary>
    /// 组合能力描述：
    /// <list type="number">
    /// <item>会话不是 X11 → <see cref="ForSession"/>；</item>
    /// <item>缺少 libX11 → 完全不可用；</item>
    /// <item>无法连接 X 服务器（<paramref name="server"/> 为 null 或未连接）→ 完全不可用；</item>
    /// <item>能否被控制 = libXtst 与 XTEST 扩展都可用；能否控制其他电脑 = libXi 可用且 XInput ≥ 2.2；</item>
    /// <item>只缺 libXfixes / libXrandr 时功能完整但给出警告（光标改用空白光标隐藏、只识别为一块屏幕）。</item>
    /// </list>
    /// 两项都不可用时提示为 error，只缺一项时为 warning。
    /// </summary>
    public static PlatformCapability Evaluate(LinuxSessionInfo session, IReadOnlyList<string> missingLibraries, X11ServerInfo? server)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(missingLibraries);
        if (ForSession(session) is { } blocked) return blocked;

        if (missingLibraries.Contains(LibX11))
            return new PlatformCapability(false, false, [MissingLibrariesIssue(missingLibraries)]);
        if (server is not { Connected: true })
            return new PlatformCapability(false, false, [DisplayUnavailableIssue(session.DisplayName)]);

        bool injectLibs = !missingLibraries.Contains(LibXtst);
        bool captureLibs = !missingLibraries.Contains(LibXi);
        bool canBeControlled = injectLibs && server.HasXTest;
        bool canControlOthers = captureLibs && server.SupportsRawInput;

        var issues = new List<PlatformIssue>();
        if (missingLibraries.Count > 0)
        {
            var severity = canBeControlled || canControlOthers ? PlatformIssue.SeverityWarning : PlatformIssue.SeverityError;
            issues.Add(MissingLibrariesIssue(missingLibraries) with { Severity = severity });
        }
        if (captureLibs && !server.SupportsRawInput) issues.Add(XInputUnavailableIssue(server, canBeControlled));
        if (injectLibs && !server.HasXTest) issues.Add(XTestUnavailableIssue(canControlOthers));

        return issues.Count == 0 ? PlatformCapability.Full : new PlatformCapability(canControlOthers, canBeControlled, issues);
    }
}
