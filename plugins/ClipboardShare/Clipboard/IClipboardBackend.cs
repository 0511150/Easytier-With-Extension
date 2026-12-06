using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare.Clipboard;

/// <summary>
/// 系统剪贴板的平台实现：监听本机复制、读取当前内容、写入文字或 PNG 图片。
/// Windows 为剪贴板格式监听（<c>Platform/Windows</c>），Linux 为 wl-clipboard / xclip / xsel 命令行，macOS 为 NSPasteboard。
/// 本插件自己写入的内容不会再触发 <see cref="Copied"/>。
/// </summary>
public interface IClipboardBackend : IDisposable
{
    /// <summary>当前实现的能力与问题说明。<see cref="Start"/> 之后才是最终结果（Linux 会在启动时探测合成器是否支持后台监听）。</summary>
    ClipboardCapabilities Capabilities { get; }

    /// <summary>是否正在监听本机复制。</summary>
    bool IsRunning { get; }

    /// <summary>用户复制了新内容（只含 Text 或 Png）。在线程池上触发。</summary>
    event Action<ClipboardContent>? Copied;

    /// <summary>复制的内容不会同步（如文件）。参数为原因。</summary>
    event Action<string>? Skipped;

    /// <summary>开始监听。最多阻塞几秒（等待监听线程就绪）；失败时不抛异常，<see cref="IsRunning"/> 为 false。</summary>
    void Start();

    /// <summary>读取剪贴板当前的文字或 PNG 图片；没有可同步的内容时返回 null。</summary>
    Task<ClipboardContent?> ReadAsync();

    /// <summary>写入文字。</summary>
    Task WriteTextAsync(string text);

    /// <summary>写入 PNG 图片（平台需要时同时写入兼容格式，如 Windows 的 CF_DIB、macOS 的 TIFF）。</summary>
    Task WriteImageAsync(byte[] png);
}

/// <summary>剪贴板实现的能力描述，供界面提示。</summary>
public sealed record ClipboardCapabilities
{
    /// <summary>实现名称，如“Windows 剪贴板”“wl-clipboard（Wayland）”“xclip（X11）”“NSPasteboard”。</summary>
    public required string BackendName { get; init; }

    /// <summary>能否监听本机复制。</summary>
    public bool CanMonitor { get; init; }

    /// <summary>能否写入剪贴板。</summary>
    public bool CanWrite { get; init; }

    /// <summary>能否读写图片（xsel 只支持文字）。</summary>
    public bool SupportsImages { get; init; }

    /// <summary>变化由系统通知（否则为定时轮询）。</summary>
    public bool EventDriven { get; init; }

    /// <summary>影响使用的问题（如缺少命令行工具、合成器不支持后台读取）；没有问题时为 null。</summary>
    public string? Problem { get; init; }

    /// <summary>不影响基本使用的提示（如只能同步文字、改用了备用方式）；没有时为 null。</summary>
    public string? Notice { get; init; }

    /// <summary>安装缺少的工具的命令；不需要时为 null。</summary>
    public string? InstallHint { get; init; }

    /// <summary>需要在界面上提示（有问题或提示）。</summary>
    public bool HasAttention => Problem is not null || Notice is not null;

    /// <summary>界面上是否提供“重新检测”（安装缺少的工具后无需重启插件）。</summary>
    public bool CanRetry => Problem is not null || InstallHint is not null;

    /// <summary>
    /// 界面顶部“系统支持”中的提示：问题按影响程度为 error（完全不可用）或 warning（只能单向使用），提示为 info；
    /// 安装命令附在第一条提示后。没有需要提示的内容时为空列表。
    /// </summary>
    public IReadOnlyList<ClipboardAlert> GetAlerts()
    {
        var alerts = new List<ClipboardAlert>();
        string hint = InstallHint is null ? string.Empty : Tr($"安装方法：{InstallHint}。安装后点“重新检测”。", $" To install: {InstallHint}. Then click \"Check again\".");
        if (Problem is not null)
        {
            string title = CanMonitor && !CanWrite ? Tr("无法写入剪贴板", "Can't write to the clipboard")
                : CanWrite && !CanMonitor ? Tr("无法监听本机复制", "Can't detect copies on this device")
                : Tr("无法访问剪贴板", "Can't access the clipboard");
            string severity = CanMonitor || CanWrite ? ClipboardAlert.SeverityWarning : ClipboardAlert.SeverityError;
            alerts.Add(new ClipboardAlert(title, Problem + hint, severity));
            hint = string.Empty;
        }
        if (Notice is not null)
        {
            alerts.Add(new ClipboardAlert(Tr("剪贴板工具", "Clipboard tool"), Notice + hint, ClipboardAlert.SeverityInfo));
        }
        return alerts;
    }
}

/// <summary>“系统支持”中的一条提示（对应界面的 alert 项）。</summary>
public sealed record ClipboardAlert(string Title, string Message, string Severity)
{
    public const string SeverityInfo = "info";
    public const string SeverityWarning = "warning";
    public const string SeverityError = "error";
}
