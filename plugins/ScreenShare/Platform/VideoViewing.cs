using EasyTierExt.Contracts.Ipc;
using ScreenShare.Media;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform;

/// <summary>
/// 观看端呈现面：显示解码后的画面与远端光标，并在远控时把用户在画面上的键鼠操作转成远控消息。
/// 事件参数即 TCP 39600 上 <c>mouse</c> / <c>key</c> 消息的字段：
/// <list type="bullet">
///   <item><see cref="MouseEvent"/>(x, y, flags, mouseData)：x / y 是相对视频画面（编码输出尺寸，含黑边）的归一化坐标 0~1；
///   flags 为 Windows MOUSEEVENTF_* 位（见 <see cref="RemoteMouseFlags"/>，不含 ABSOLUTE）；mouseData 为滚轮增量（120 = 一格）或 X 键序号。</item>
///   <item><see cref="KeyEvent"/>(scanCode, extended, keyUp)：PC/AT Set-1 扫描码，E0 前缀键 extended = true。</item>
///   <item><see cref="ControlEscapePressed"/>：用户按下 Ctrl + Alt + Esc，要求释放远控（该组合键本身不发给对方）。</item>
///   <item><see cref="DoubleClicked"/>：未远控时用户在画面上左键双击（切换独立窗口）；远控时双击照常作为鼠标消息发给对方，不触发本事件。</item>
/// </list>
/// 只有 <see cref="ControlEnabled"/> 为 true 时才触发鼠标与键盘事件。事件可在任意线程触发。
/// <para>
/// 光标（“使用主控端鼠标”）：<see cref="SetCursorShape"/> / <see cref="UpdateCursor"/> / <see cref="ResetCursor"/> 由 ScreenShareClient
/// 在网络线程上调用（不得阻塞），显示方式按 <see cref="RemoteCursorPolicy.Resolve"/>：<see cref="ControlEnabled"/> 为 true（主控）时
/// 画面区域内的系统光标换成远端形状；为 false（只看）时系统光标保持箭头、在画面上叠加绘制远端光标。
/// <see cref="ControlEnabled"/> 变化后实现必须按新状态重新应用光标。光标变化即使没有新视频帧也要立即生效。
/// </para>
/// </summary>
public interface IViewerPresenter : IDisposable
{
    bool ControlEnabled { get; set; }

    event Action<double, double, uint, int>? MouseEvent;

    event Action<ushort, bool, bool>? KeyEvent;

    event Action? ControlEscapePressed;

    /// <summary>未远控时左键双击画面（ScreenShare 据此切换独立窗口）。</summary>
    event Action? DoubleClicked;

    /// <summary>宿主 viewport 尺寸（物理像素）或可见性变化。</summary>
    void Resize(int width, int height, bool visible);

    /// <summary>
    /// 共享端发来的光标形状（cursor_shape，已校验并解码）。共享端对每位观众每个 shape_id 只发一次，实现应缓存
    /// （同一 id 再次送达时替换）；断开时由 <see cref="ResetCursor"/> 清空。
    /// </summary>
    void SetCursorShape(RemoteCursorShape shape);

    /// <summary>
    /// 共享端光标状态（cursor 消息，坐标相对编码画面含黑边）。<paramref name="state"/> 为 null 表示已连接、但共享端还没有发来光标
    /// （或其平台取不到光标）：主控显示本机默认箭头，只看不叠加。
    /// </summary>
    void UpdateCursor(RemoteCursorState? state);

    /// <summary>已断开：恢复本机默认光标、不叠加，丢弃全部形状。</summary>
    void ResetCursor();
}

/// <summary>
/// 一路解码器（硬件优先，H.264 可为软件解码），由 <see cref="IVideoViewer.CreateDecoder"/> 创建，解出的画面直接交给所属的呈现面。
/// </summary>
public interface IVideoDecoder : IDisposable
{
    /// <summary>软件解码（CPU）：没有可用的 H.264 硬件解码时的回退。状态行据此显示“H.264 软件解码”。</summary>
    bool IsSoftware => false;

    /// <summary>
    /// 解码器已不可用（如解码子进程退出、硬件帧下载失败、输入积压溢出）：观看端会丢弃它并重建（最多 3 次），仍失败则断开。
    /// 同步解码器（Windows）可以恒为 false：观看端另外按“连续多帧没有输出”判定故障。
    /// </summary>
    bool IsFaulted { get; }

    /// <summary>
    /// 送入一个完整访问单元（H.265 Annex B）。返回自上次调用以来呈现的帧数：同步解码器返回本次解出的帧数，
    /// 异步解码器（子进程）返回期间输出的帧数。不得长时间阻塞（在网络接收线程上调用）。
    /// </summary>
    int Decode(byte[] annexB, long ptsHns);
}

/// <summary>观看端视频：呈现面 + H.265 硬件解码器工厂。由 <see cref="IScreenSharePlatform.CreateViewer"/> 按宿主 viewport 模式创建。</summary>
public interface IVideoViewer : IViewerPresenter
{
    /// <summary>
    /// 本机能否硬件解码 H.265。观看端每次连接前调用（可能较慢，Windows 会实际创建一次解码器探测），不支持时不连接，
    /// 提示“本机不支持 H.265 硬件解码，无法观看。”。实现可以缓存，但应允许用户装好驱动后重新进入页面即生效。
    /// </summary>
    bool SupportsHardwareDecoding();

    /// <summary>
    /// 创建 H.265 <b>硬件</b>解码器（没有软件回退）；失败返回 null（观看端按解码器故障重建）。
    /// 显卡明确不支持这路码流（如分辨率超出硬解上限）、重建也没有用时抛出 <see cref="VideoDecoderUnsupportedException"/>，
    /// 观看端随即断开并显示其中的说明。其他异常按返回 null 处理。
    /// <paramref name="width"/> × <paramref name="height"/> 为当前码流尺寸（welcome / video_config），尺寸变化时观看端会重建解码器。
    /// </summary>
    IVideoDecoder? CreateDecoder(int width, int height);

    /// <summary>本机能否硬件解码 <paramref name="codec"/>（规则同 <see cref="SupportsHardwareDecoding()"/>）。实现应覆盖本成员；默认只支持 H.265。</summary>
    bool SupportsHardwareDecoding(VideoCodec codec) => codec == VideoCodec.Hevc && SupportsHardwareDecoding();

    /// <summary>
    /// 本机能否解码 <paramref name="codec"/>（硬件，或 H.264 的软件回退）。观看端据此填写 hello 的 decoders。默认同 <see cref="SupportsHardwareDecoding(VideoCodec)"/>。
    /// </summary>
    bool SupportsDecoding(VideoCodec codec) => SupportsHardwareDecoding(codec);

    /// <summary>
    /// 创建 <paramref name="codec"/> 的解码器（规则同 <see cref="CreateDecoder(int, int)"/>）：硬件优先，H.264 硬件解码不可用时实现可返回软件解码器。
    /// 实现应覆盖本成员；默认只支持 H.265。
    /// </summary>
    IVideoDecoder? CreateDecoder(VideoCodec codec, int width, int height) => codec == VideoCodec.Hevc ? CreateDecoder(width, height) : null;

    /// <summary>硬件解码检查的诊断说明（设备信息与各格式不可用的原因，写入日志用）；实现可不提供。</summary>
    string? DescribeHardwareDecoding() => null;
}

/// <summary>
/// 显卡的硬件解码明确不支持当前码流（如分辨率超出硬解上限）。<see cref="Exception.Message"/> 为给用户看的中文说明。
/// </summary>
public sealed class VideoDecoderUnsupportedException(string message) : Exception(message);

/// <summary>shared_memory 模式的观看端额外接收宿主转发的 viewport 键鼠输入（event.viewportInput）。</summary>
public interface IViewportInputSink
{
    void HandleViewportInput(EventViewportInputParams input);
}

/// <summary>接收 BGRA 帧的呈现面（shared_memory 模式；ffmpeg 解码器的输出端）。</summary>
public interface IBgraFrameSink
{
    /// <summary>呈现一帧 BGRA8（每像素 4 字节，B、G、R、A 顺序），可在任意线程调用。</summary>
    void PresentBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride);
}

/// <summary>ui.getViewportHost 的结果加上调用方期望的初始尺寸 / 可见性。</summary>
/// <param name="Mode">"hwnd"（Windows 子窗口嵌入）、"shared_texture"（Windows D3D11 共享纹理，宿主显示）或 "shared_memory"（共享内存帧）。</param>
/// <param name="Hwnd">hwnd 模式下的宿主容器 HWND；其他模式为 0。</param>
/// <param name="Features">宿主声明的 viewport 扩展能力（<see cref="ViewportFeatures"/>）；旧宿主为空。</param>
/// <param name="AdapterLuid">shared_texture 模式：宿主渲染所用显卡的 LUID（插件在同一块显卡上创建设备）。</param>
public sealed record ViewerHostInfo(string Mode, long Hwnd, int Width, int Height, bool Visible, IReadOnlyList<string>? Features = null, long? AdapterLuid = null)
{
    public bool IsSharedMemory => string.Equals(Mode, ViewportModes.SharedMemory, StringComparison.OrdinalIgnoreCase);

    public bool IsSharedTexture => string.Equals(Mode, ViewportModes.SharedTexture, StringComparison.OrdinalIgnoreCase);

    /// <summary>宿主支持 ui.setViewportPopout / event.viewportPopoutChanged（独立窗口）。</summary>
    public bool SupportsPopout => HasFeature(ViewportFeatures.Popout);

    /// <summary>宿主支持 ui.viewportCursor（只对 shared_memory 模式有意义）。</summary>
    public bool SupportsCursor => HasFeature(ViewportFeatures.Cursor);

    public bool HasFeature(string feature) => Features is { } list && list.Contains(feature, StringComparer.Ordinal);

    public static ViewerHostInfo From(UiGetViewportHostResult host, int minWidth, int minHeight, bool visible) => new(
        string.IsNullOrWhiteSpace(host.Mode) ? ViewportModes.Hwnd : host.Mode,
        host.Hwnd,
        Math.Max(minWidth, host.Width),
        Math.Max(minHeight, host.Height),
        visible,
        host.Features is { } features ? [.. features] : [],
        host.AdapterLuid);
}

/// <summary>
/// shared_memory 模式下插件到宿主的通道（Program 用 IPC 实现：ui.attachViewportSurface 请求，ui.viewportFrame 与 ui.viewportCursor 通知）。
/// </summary>
public interface IViewportChannel
{
    /// <summary>登记共享内存帧文件（<see cref="ViewportSharedBuffer.CreateWriter"/> 创建的绝对路径）。宿主处理完成后清空它的光标形状缓存。</summary>
    Task AttachSurfaceAsync(string path);

    /// <summary>通知宿主某个槽位写好了一帧（不等待响应，不得阻塞）。</summary>
    void NotifyFrame(int slot, long seq, int width, int height);

    /// <summary>发送 ui.viewportCursor（不等待响应，不得阻塞；只在宿主声明了 cursor 能力时调用）。<see cref="UiViewportCursorParams.MenuId"/> 由通道填写。</summary>
    void SendCursor(UiViewportCursorParams cursor);

    /// <summary>shared_texture 模式：登记共享纹理（ui.attachViewportTexture），宿主导入完成后返回。</summary>
    Task AttachTextureAsync(long textureId, long handle, int width, int height) =>
        Task.FromException(new NotSupportedException(Tr("通道不支持共享纹理。", "This channel doesn't support shared textures.")));

    /// <summary>shared_texture 模式：纹理写好了一帧（ui.viewportFrame 带 texture_id；不等待响应，不得阻塞）。</summary>
    void NotifyTextureFrame(long textureId, long seq, int width, int height)
    {
    }
}
