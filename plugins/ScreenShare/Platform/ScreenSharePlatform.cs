using System.Runtime.InteropServices;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform;

/// <summary>按当前系统选择屏幕共享实现。</summary>
public static class ScreenSharePlatform
{
    private static readonly Lazy<IScreenSharePlatform> LazyCurrent = new(CreateForCurrentOs, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>当前进程使用的平台实现（首次访问时创建）。</summary>
    public static IScreenSharePlatform Current => LazyCurrent.Value;

    /// <summary>
    /// Windows 目标（net10.0-windows）只包含 Windows 实现；net10.0 目标包含 Linux / macOS 实现。
    /// 其他组合（如在 Windows 上运行 net10.0 构建）返回 <see cref="UnsupportedScreenSharePlatform"/>。
    /// </summary>
    public static IScreenSharePlatform CreateForCurrentOs()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            return new Windows.WindowsScreenSharePlatform();
        }
        return new UnsupportedScreenSharePlatform(RuntimeInformation.OSDescription, Tr("当前安装包是 Windows 版本，请安装与本机系统对应的插件包。", "This package is for Windows. Install the plugin package for this device's system."));
#else
        if (OperatingSystem.IsLinux())
        {
            return new Linux.LinuxScreenSharePlatform();
        }
        if (OperatingSystem.IsMacOS())
        {
            return new MacOS.MacScreenSharePlatform();
        }
        return new UnsupportedScreenSharePlatform(
            RuntimeInformation.OSDescription,
            OperatingSystem.IsWindows()
                ? Tr("当前安装包不含 Windows 实现，请安装 Windows 版插件包。", "This package doesn't include the Windows version. Install the Windows plugin package.")
                : Tr("屏幕共享暂不支持当前系统。", "Screen Share doesn't support this system yet."));
#endif
    }
}

/// <summary>不支持的系统：所有能力不可用，界面显示原因。</summary>
public sealed class UnsupportedScreenSharePlatform(string displayName, string message) : IScreenSharePlatform
{
    public string DisplayName { get; } = displayName;

    public string Message { get; } = message;

    public ScreenShareCapabilities GetCapabilities() => ScreenShareCapabilities.Unsupported(Tr("屏幕共享不可用", "Screen Share unavailable"), Message);

    public IScreenSourceProvider Sources => EmptyScreenSourceProvider.Instance;

    public IRemoteInputInjector InputInjector => NullRemoteInputInjector.Instance;

    public ICursorSource CursorSource => NullCursorSource.Instance;

    public IVideoStreamer CreateVideoStreamer(VideoStreamOptions options) => new UnavailableVideoStreamer(Message);

    public ISystemAudioCapturer? CreateAudioCapturer(Action<byte[]> onOpusPacket) => null;

    public IAudioPlayer CreateAudioPlayer() => new NullAudioPlayer();

    public IVideoViewer? CreateViewer(ViewerHostInfo host, IViewportChannel channel) => null;
}
