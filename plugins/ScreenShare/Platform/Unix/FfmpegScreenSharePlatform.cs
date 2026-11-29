namespace ScreenShare.Platform.Unix;

/// <summary>
/// Linux / macOS 平台实现的公共基类：视频编码（<see cref="FfmpegVideoStreamer"/>，只用 H.265 / H.264 硬件编码）、硬件解码与 shared_memory 呈现
/// （<see cref="FfmpegVideoViewer"/>，含远端光标与双击）、声音采集 / 播放（<see cref="FfmpegAudioCapturer"/> / <see cref="FfmpegOpusAudioPlayer"/>）都已在这里接好。
/// 派生类只提供平台相关的部分：选源、采集参数（<see cref="CaptureBackend"/>）、键鼠注入、光标采样（<see cref="CursorSource"/>）、
/// 声音设备参数、H.265 / H.264 硬件解码方式与能力描述。
/// </summary>
public abstract class FfmpegScreenSharePlatform : IScreenSharePlatform
{
    protected FfmpegScreenSharePlatform(FfmpegToolchain toolchain)
    {
        Toolchain = toolchain;
    }

    /// <summary>ffmpeg 查找与探测（进程内共享，<see cref="FfmpegToolchain.Refresh"/> 重新探测）。</summary>
    public FfmpegToolchain Toolchain { get; }

    public abstract string DisplayName { get; }

    public abstract IScreenSourceProvider Sources { get; }

    public abstract IRemoteInputInjector InputInjector { get; }

    /// <summary>共享端光标采样；派生类不提供时观众看不到远端光标形状（主控显示本机箭头）。</summary>
    public virtual ICursorSource CursorSource => NullCursorSource.Instance;

    /// <summary>采集后端：生成 ffmpeg 采集输入参数（不含光标）、目标尺寸与 H.265 硬件编码器偏好。</summary>
    protected abstract IFfmpegCaptureBackend CaptureBackend { get; }

    /// <summary>
    /// 探测能力（在后台线程调用）。实现应先 <c>Toolchain.Refresh()</c>，缺少 ffmpeg 时用
    /// <see cref="UnixDependencyHints.FfmpegMissingNotice"/>；没有 H.265 / H.264 硬件编码器时不能共享、没有 H.265 / H.264 硬件解码时不能观看（<see cref="ScreenShareCapabilities.EncodeCodecs"/> / <see cref="ScreenShareCapabilities.DecodeCodecs"/>），
    /// Wayland、权限等限制同样以 hint + notice 说明。
    /// </summary>
    public abstract ScreenShareCapabilities GetCapabilities();

    /// <summary>系统声音采集的 ffmpeg 输入参数（含 -i）；不支持时返回 null。</summary>
    protected abstract IReadOnlyList<string>? GetAudioCaptureInputArgs(FfmpegInfo ffmpeg);

    /// <summary>声音播放的 ffmpeg 输出参数（输出格式与设备名）；不支持时返回 null。</summary>
    protected abstract IReadOnlyList<string>? GetAudioPlaybackOutputArgs(FfmpegInfo ffmpeg);

    /// <summary>
    /// H.265 / H.264 硬件解码方式（观看端每次连接前调用，可以较慢，实现自行缓存）；没有可用硬件解码时返回 <see cref="FfmpegDecoderOptions.None"/>。
    /// </summary>
    protected abstract FfmpegDecoderOptions GetDecoderOptions(FfmpegInfo ffmpeg);

    public virtual IVideoStreamer CreateVideoStreamer(VideoStreamOptions options)
    {
        if (Toolchain.Get() is null)
        {
            return new UnavailableVideoStreamer(UnixDependencyHints.FfmpegMissing(OperatingSystem.IsMacOS()));
        }
        return new FfmpegVideoStreamer(Toolchain, CaptureBackend, options);
    }

    public virtual ISystemAudioCapturer? CreateAudioCapturer(Action<byte[]> onOpusPacket)
    {
        var ffmpeg = Toolchain.Get();
        if (ffmpeg is null) return null;
        var input = SafeGet(() => GetAudioCaptureInputArgs(ffmpeg));
        return input is { Count: > 0 } ? new FfmpegAudioCapturer(ffmpeg.Path, input, onOpusPacket) : null;
    }

    public virtual IAudioPlayer CreateAudioPlayer()
    {
        var ffmpeg = Toolchain.Get();
        if (ffmpeg is null) return new NullAudioPlayer();
        var output = SafeGet(() => GetAudioPlaybackOutputArgs(ffmpeg));
        return output is { Count: > 0 } ? new FfmpegOpusAudioPlayer(ffmpeg.Path, output) : new NullAudioPlayer();
    }

    /// <summary>Linux / macOS 宿主只提供 shared_memory 模式；hwnd 模式返回 null。宿主声明了 cursor 能力时由呈现面发送 ui.viewportCursor。</summary>
    public virtual IVideoViewer? CreateViewer(ViewerHostInfo host, IViewportChannel channel)
    {
        if (!host.IsSharedMemory) return null;
        var presenter = new SharedMemoryViewportPresenter(channel, initiallyVisible: host.Visible, hostSupportsCursor: host.SupportsCursor);
        return new FfmpegVideoViewer(
            presenter,
            () => Toolchain.Get(),
            ffmpeg => SafeGet(() => GetDecoderOptions(ffmpeg)) ?? FfmpegDecoderOptions.None);
    }

    private static T? SafeGet<T>(Func<T?> getter) where T : class
    {
        try
        {
            return getter();
        }
        catch
        {
            return null;
        }
    }
}
