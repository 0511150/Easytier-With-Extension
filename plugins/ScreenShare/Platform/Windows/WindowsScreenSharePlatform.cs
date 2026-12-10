namespace ScreenShare.Platform.Windows;

/// <summary>
/// Windows 实现：WGC 采集窗口 / 显示器（失败时 DXGI 桌面复制，采集画面都不含光标），Media Foundation H.265 硬件编码与 D3D11 硬件解码，
/// WASAPI 回环采集与播放，SendInput 注入，GetCursorInfo 光标采样。观看端优先用 shared_texture 模式（画面写入共享纹理、宿主显示），
/// 旧主程序或渲染后端不支持时为 hwnd 模式（D3D11 子窗口嵌入宿主 HWND）；shared_memory 模式的宿主不提供观看端（CreateViewer 返回 null）。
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

    public IRemoteControlNotice CreateRemoteControlNotice(VideoCaptureTarget target, Action cancel) =>
        new WindowsRemoteControlNotice(target, cancel);

    public ICursorSource CursorSource { get; } = new WindowsCursorSource();

    public IVideoStreamer CreateVideoStreamer(VideoStreamOptions options) => new WindowsVideoStreamer(options);

    public ISystemAudioCapturer? CreateAudioCapturer(Action<byte[]> onOpusPacket) => new WasapiLoopbackOpusCapturer(onOpusPacket);

    /// <summary>
    /// 共享窗口：只录该窗口所属程序（含子进程）的声音；共享屏幕且有不录制的程序：其余程序各采集一路再混音；否则录全部声音。
    /// 系统早于 Windows 10 2004 时都录全部声音。
    /// </summary>
    public ISystemAudioCapturer? CreateAudioCapturer(AudioCaptureScope scope, Action<byte[]> onOpusPacket)
    {
        if (AppAudioNative.Supported)
        {
            if (scope.WindowId != 0)
            {
                _ = AppAudioNative.GetWindowThreadProcessId(new IntPtr(scope.WindowId), out uint pid);
                if (pid != 0 && pid != (uint)Environment.ProcessId) return new ProcessLoopbackOpusCapturer((int)pid, onOpusPacket);
            }
            else if (scope.ExcludedApps.Any(n => AppAudioNames.Normalize(n).Length > 0))
            {
                return new ExcludingAppAudioCapturer(scope.ExcludedApps, onOpusPacket);
            }
        }
        return new WasapiLoopbackOpusCapturer(onOpusPacket);
    }

    public IAppAudioSupport? AppAudio { get; } = AppAudioNative.Supported ? new WindowsAppAudioSupport() : null;

    public IAudioPlayer CreateAudioPlayer() => new WasapiOpusPlayer();

    public IVideoViewer? CreateViewer(ViewerHostInfo host, IViewportChannel channel)
    {
        if (host.IsSharedTexture)
        {
            var presenter = SharedTextureViewportPresenter.TryCreate(channel, host, out string? error);
            if (presenter is null)
            {
                ScreenShare.Streaming.ShareLog.Write($"共享纹理呈现面创建失败：{error}");
                return null;
            }
            return new WindowsVideoViewer(presenter);
        }
        if (host.IsSharedMemory || host.Hwnd == 0)
        {
            return null;
        }
        return new WindowsVideoViewer(new EmbeddedD3D11Renderer(new IntPtr(host.Hwnd), host.Width, host.Height, host.Visible));
    }
}
