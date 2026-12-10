namespace ScreenShare.Platform;

/// <summary>
/// 屏幕共享的平台实现（由 <see cref="ScreenSharePlatform.Current"/> 按系统选择）：
/// Windows 为 WGC / DXGI + Media Foundation（H.265 / H.264 硬件编码 / D3D11 硬件解码，H.264 可回退到软件编解码）+ WASAPI + D3D11 子窗口；
/// Linux / macOS 基于系统 ffmpeg（H.265 / H.264 硬件编解码，H.264 可回退到 libx264 / ffmpeg 软件编解码）与共享内存 viewport。
/// 协议、分片、码率 / 分辨率策略、远控权限与光标转发都在平台无关的 Streaming/ 与 Program 中，平台实现只负责媒体、光标与输入。
/// </summary>
public interface IScreenSharePlatform
{
    /// <summary>平台名（“Windows” / “Linux” / “macOS”）。</summary>
    string DisplayName { get; }

    /// <summary>
    /// 探测当前能力（可能运行外部程序，耗时数十到数百毫秒）。插件启动与每次进入页面时在后台线程调用并缓存，
    /// 用户装好依赖 / 授权后重新进入页面即可生效。不得抛异常。
    /// H.265 / H.264 都不能编码（硬件与 H.264 软件都不可用）时不能共享（ScreenShareHint / WindowShareHint 说明原因），都不能解码时不能观看（ViewHint 说明原因）。
    /// </summary>
    ScreenShareCapabilities GetCapabilities();

    /// <summary>选源：窗口 / 显示器枚举与缩略图。</summary>
    IScreenSourceProvider Sources { get; }

    /// <summary>远控键鼠注入。</summary>
    IRemoteInputInjector InputInjector { get; }

    /// <summary>Local controls for an authorized remote session, when supported by the platform.</summary>
    IRemoteControlNotice? CreateRemoteControlNotice(VideoCaptureTarget target, Action cancel) => null;

    /// <summary>
    /// 共享端光标采样（采集画面不含光标，光标位置与形状由服务端单独发给观众）。取不到时返回 <see cref="NullCursorSource.Instance"/>。
    /// </summary>
    ICursorSource CursorSource { get; }

    /// <summary>每次开始共享（含参数变化后重启）新建一个视频管线。不支持时返回 <see cref="UnavailableVideoStreamer"/>，不抛异常。</summary>
    IVideoStreamer CreateVideoStreamer(VideoStreamOptions options);

    /// <summary>系统声音采集；不支持时返回 null。</summary>
    ISystemAudioCapturer? CreateAudioCapturer(Action<byte[]> onOpusPacket);

    /// <summary>
    /// 按范围采集声音（共享窗口只录该程序、共享屏幕可不录某些程序）。平台不支持按程序采集时录全部声音（默认实现）。
    /// </summary>
    ISystemAudioCapturer? CreateAudioCapturer(AudioCaptureScope scope, Action<byte[]> onOpusPacket) => CreateAudioCapturer(onOpusPacket);

    /// <summary>按程序采集声音的能力；不支持时为 null（共享窗口也录全部声音、没有“不录制的程序”）。</summary>
    IAppAudioSupport? AppAudio => null;

    /// <summary>观看端声音播放；不支持时返回 <see cref="NullAudioPlayer"/>。</summary>
    IAudioPlayer CreateAudioPlayer();

    /// <summary>
    /// 按宿主 viewport 模式创建观看端：hwnd 模式（Windows）嵌入原生子窗口；shared_memory 模式（Linux / macOS）写共享内存帧，
    /// 并通过 <paramref name="channel"/> 登记帧文件、发送帧与光标通知。当前模式下无法观看时返回 null（不抛异常）。
    /// </summary>
    IVideoViewer? CreateViewer(ViewerHostInfo host, IViewportChannel channel);
}

public interface IRemoteControlNotice : IDisposable
{
    Task<bool> Ready { get; }
    Task Closed => Task.CompletedTask;
}
