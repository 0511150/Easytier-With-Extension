namespace ScreenShare.Platform.Windows;

/// <summary>
/// Windows 实现：WGC 采集窗口 / 显示器（失败时 DXGI 桌面复制，采集画面都不含光标），Media Foundation H.265 硬件编码与 D3D11 硬件解码，
/// WASAPI 回环采集与播放，SendInput 注入，GetCursorInfo 光标采样，观看端 D3D11 子窗口嵌入宿主 HWND。
/// Windows 主程序固定为 hwnd 模式；遇到 shared_memory 模式的宿主时不提供观看端（CreateViewer 返回 null，界面提示不支持）。
/// </summary>
public sealed class WindowsScreenSharePlatform : IScreenSharePlatform
{
    public WindowsScreenSharePlatform()
    {
        // 插件进程启动时（Program.Main 取 ScreenSharePlatform.Current，早于创建任何窗口）切到 Per-Monitor V2，
        // 光标坐标、远控注入与渲染子窗口才都是物理像素；测试宿主等其他进程不改（见 WindowsDpiAwareness）
        if (WindowsDpiAwareness.IsPluginProcess())
        {
            IsPerMonitorDpiAware = WindowsDpiAwareness.EnsurePerMonitorV2();
        }
        else
        {
            IsPerMonitorDpiAware = WindowsDpiAwareness.IsPerMonitorV2();
        }
    }

    public string DisplayName => "Windows";

    /// <summary>进程是否为 Per-Monitor DPI 感知（诊断用）。</summary>
    public bool IsPerMonitorDpiAware { get; }

    /// <summary>能否共享 = 有可用的 H.265 或 H.264 硬件编码器；能否观看 = 显卡支持 HEVC Main 或 H.264 D3D11 硬件解码（见 <see cref="WindowsMediaCapabilities"/>）。</summary>
    public ScreenShareCapabilities GetCapabilities() =>
        WindowsMediaCapabilities.Build(
            WindowsMediaCapabilities.ProbeHevcEncoder(), WindowsMediaCapabilities.ProbeHevcDecoder(),
            WindowsMediaCapabilities.ProbeH264Encoder(), WindowsMediaCapabilities.ProbeH264Decoder());

    public IScreenSourceProvider Sources { get; } = new WindowsScreenSourceProvider();

    public IRemoteInputInjector InputInjector { get; } = new WindowsRemoteInputInjector();

    public ICursorSource CursorSource { get; } = new WindowsCursorSource();

    public IVideoStreamer CreateVideoStreamer(VideoStreamOptions options) => new WindowsVideoStreamer(options);

    public ISystemAudioCapturer? CreateAudioCapturer(Action<byte[]> onOpusPacket) => new WasapiLoopbackOpusCapturer(onOpusPacket);

    public IAudioPlayer CreateAudioPlayer() => new WasapiOpusPlayer();

    public IVideoViewer? CreateViewer(ViewerHostInfo host, IViewportChannel channel)
    {
        if (host.IsSharedMemory || host.Hwnd == 0)
        {
            return null;
        }
        return new WindowsVideoViewer(new EmbeddedD3D11Renderer(new IntPtr(host.Hwnd), host.Width, host.Height, host.Visible));
    }
}
