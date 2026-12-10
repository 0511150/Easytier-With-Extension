using ClipboardShare.Platform.Linux;
using ClipboardShare.Platform.MacOS;
using EasyTierExt.PluginKit.Imaging;
using EasyTierExt.PluginKit.Setup;
#if WINDOWS
using ClipboardShare.Platform.Windows;
#endif

using static EasyTierExt.Contracts.Localization.Lang;

namespace ClipboardShare.Clipboard;

public enum ClipboardPlatformKind
{
    Windows,
    Linux,
    MacOS,
    Unsupported
}

/// <summary>按当前系统创建剪贴板实现，以及与平台相关的图片处理。</summary>
public static class ClipboardPlatform
{
    /// <summary>当前构建是否包含 Windows 实现（只有 net10.0-windows 目标编译 Platform/Windows/**）。</summary>
    public static bool HasWindowsImplementation =>
#if WINDOWS
        true;
#else
        false;
#endif

    /// <summary>选择平台实现（纯函数，便于测试）。</summary>
    public static ClipboardPlatformKind ResolveKind(bool isWindows, bool isLinux, bool isMacOS, bool hasWindowsImplementation)
    {
        if (isWindows) return hasWindowsImplementation ? ClipboardPlatformKind.Windows : ClipboardPlatformKind.Unsupported;
        if (isLinux) return ClipboardPlatformKind.Linux;
        if (isMacOS) return ClipboardPlatformKind.MacOS;
        return ClipboardPlatformKind.Unsupported;
    }

    /// <summary>创建当前系统的剪贴板实现（尚未 Start）。不抛异常：无法使用时返回只给出原因的实现。</summary>
    public static IClipboardBackend CreateBackend()
    {
        var kind = ResolveKind(OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), OperatingSystem.IsMacOS(), HasWindowsImplementation);
        try
        {
            switch (kind)
            {
#if WINDOWS
                case ClipboardPlatformKind.Windows:
                    return new WindowsClipboardBackend();
#endif
                case ClipboardPlatformKind.Linux:
                    return CreateLinuxBackend(Environment.GetEnvironmentVariable, File.Exists, bundledBinDirectory: BundledNative.BinDirectory);
                case ClipboardPlatformKind.MacOS:
                    return new MacPasteboardBackend();
            }
        }
        catch (Exception ex)
        {
            return new UnavailableClipboardBackend(kind.ToString(), Tr($"初始化剪贴板失败：{ex.Message}", $"Failed to set up the clipboard: {ex.Message}"));
        }

        return OperatingSystem.IsWindows()
            ? new UnavailableClipboardBackend("Windows", Tr("当前安装的是 Linux / macOS 版本的剪贴板共享，请在插件中心重新安装 Windows 版。", "The Linux / macOS build of Clipboard Share is installed. Reinstall the Windows build from the Plugin Center."))
            : new UnavailableClipboardBackend("Unknown", Tr("剪贴板共享只支持 Windows、Linux 与 macOS。", "Clipboard Share only supports Windows, Linux and macOS."));
    }

    /// <summary>按会话与已安装的工具创建 Linux 实现（优先使用插件自带工具，缺少时返回只给出安装方法的实现）。</summary>
    public static IClipboardBackend CreateLinuxBackend(Func<string, string?> getEnvironmentVariable, Func<string, bool> fileExists,
        IClipboardCommandRunner? runner = null, string? bundledBinDirectory = null)
    {
        var session = LinuxClipboardSession.Detect(getEnvironmentVariable);
        var tools = LinuxClipboardTools.Find(getEnvironmentVariable("PATH"), fileExists,
            string.IsNullOrWhiteSpace(bundledBinDirectory) ? null : [bundledBinDirectory]);
        var plan = LinuxClipboardPlanner.Plan(session, tools);
        return plan.Mode == LinuxClipboardMode.Unavailable
            ? new UnavailableClipboardBackend(plan.Capabilities)
            : new LinuxClipboardBackend(plan, session, tools, runner);
    }

    /// <summary>
    /// 生成不超过 360 × 200 的 PNG 缩略图（base64），用于历史卡片：三个平台都用托管的 <see cref="PngCodec"/>。
    /// </summary>
    public static Task<string> ThumbnailBase64Async(byte[] png) => Task.Run(() => PngCodec.ThumbnailBase64(png));
}
