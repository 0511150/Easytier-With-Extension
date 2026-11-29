using MouseShare.Platform.Linux;
using MouseShare.Platform.MacOS;
#if WINDOWS
using MouseShare.Platform.Windows;
#endif

namespace MouseShare.Platform;

public enum PlatformKind
{
    Windows,
    Linux,
    MacOS,
    Unsupported
}

/// <summary>按当前系统创建平台实现。</summary>
public static class MouseSharePlatform
{
    /// <summary>当前构建是否包含 Windows 实现（只有 net10.0-windows 目标编译 Platform/Windows/**）。</summary>
    public static bool HasWindowsImplementation =>
#if WINDOWS
        true;
#else
        false;
#endif

    /// <summary>选择平台实现（纯函数，便于测试）。</summary>
    public static PlatformKind ResolveKind(bool isWindows, bool isLinux, bool isMacOS, bool hasWindowsImplementation)
    {
        if (isWindows) return hasWindowsImplementation ? PlatformKind.Windows : PlatformKind.Unsupported;
        if (isLinux) return PlatformKind.Linux;
        if (isMacOS) return PlatformKind.MacOS;
        return PlatformKind.Unsupported;
    }

    /// <summary>
    /// 创建当前系统的平台实现。必须在插件启动的最开始调用（Windows 在这里把进程设为 Per-Monitor V2 DPI 感知，
    /// 之后的显示器枚举、钩子坐标与光标定位都使用物理像素）。不抛异常：初始化失败时返回只给出提示的实现。
    /// </summary>
    public static IMouseSharePlatform Create()
    {
        var kind = ResolveKind(OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), OperatingSystem.IsMacOS(), HasWindowsImplementation);
        try
        {
            switch (kind)
            {
#if WINDOWS
                case PlatformKind.Windows:
                    return new WindowsPlatform();
#endif
                case PlatformKind.Linux:
                    return new LinuxPlatform(LinuxSessionInfo.Detect(Environment.GetEnvironmentVariable));
                case PlatformKind.MacOS:
                    return new MacPlatform();
            }
        }
        catch (Exception ex)
        {
            return new UnsupportedPlatform(kind.ToString(), $"初始化键鼠共享失败：{ex.Message}");
        }

        return OperatingSystem.IsWindows()
            ? new UnsupportedPlatform("Windows", "当前安装的是 Linux / macOS 版本的共享鼠标，请在插件中心重新安装 Windows 版。")
            : new UnsupportedPlatform("Unknown", "共享鼠标只支持 Windows、Linux（X11 会话）与 macOS。");
    }
}
