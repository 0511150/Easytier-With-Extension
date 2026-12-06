using ScreenShare.Media;
using static EasyTierExt.Contracts.Localization.Lang;

namespace ScreenShare.Platform.Windows;

/// <summary>
/// Windows 观看端：Media Foundation H.265 / H.264 D3D11（DXVA）硬件解码，画面留在显存；H.264 硬件解码不可用时回退到软件解码（内存 NV12 帧）。
/// 呈现面有两种：
/// <list type="bullet">
///   <item>shared_texture 模式（主程序 2.2.0 起）：<see cref="SharedTextureViewportPresenter"/> 把画面写入共享纹理，宿主显示并负责光标、输入与独立窗口。</item>
///   <item>hwnd 模式：<see cref="EmbeddedD3D11Renderer"/> 子窗口嵌入宿主，远端光标（主控时 WM_SETCURSOR 跟随远端形状、只看时 D3D11 叠加绘制）与双击都在渲染器里实现。</item>
/// </list>
/// </summary>
public sealed class WindowsVideoViewer : IVideoViewer, IViewportInputSink
{
    private readonly IWindowsVideoSurface _renderer;

    public WindowsVideoViewer(IWindowsVideoSurface renderer)
    {
        _renderer = renderer;
    }

    public IWindowsVideoSurface Renderer => _renderer;

    /// <summary>shared_texture 模式：宿主转发的键鼠输入（hwnd 模式的渲染窗口自己收输入，忽略）。</summary>
    public void HandleViewportInput(EasyTierExt.Contracts.Ipc.EventViewportInputParams input)
    {
        if (_renderer is IViewportInputSink sink) sink.HandleViewportInput(input);
    }

    public bool ControlEnabled
    {
        get => _renderer.ControlEnabled;
        set => _renderer.ControlEnabled = value;
    }

    public event Action<double, double, uint, int>? MouseEvent
    {
        add => _renderer.MouseEvent += value;
        remove => _renderer.MouseEvent -= value;
    }

    public event Action<ushort, bool, bool>? KeyEvent
    {
        add => _renderer.KeyEvent += value;
        remove => _renderer.KeyEvent -= value;
    }

    public event Action? ControlEscapePressed
    {
        add => _renderer.ControlEscapePressed += value;
        remove => _renderer.ControlEscapePressed -= value;
    }

    /// <summary>未远控时左键双击渲染窗口（CS_DBLCLKS / WM_LBUTTONDBLCLK）。</summary>
    public event Action? DoubleClicked
    {
        add => _renderer.DoubleClicked += value;
        remove => _renderer.DoubleClicked -= value;
    }

    public void Resize(int width, int height, bool visible) => _renderer.Resize(width, height, visible);

    public void SetCursorShape(RemoteCursorShape shape) => _renderer.SetCursorShape(shape);

    public void UpdateCursor(RemoteCursorState? state) => _renderer.UpdateCursor(state);

    public void ResetCursor() => _renderer.ResetCursor();

    /// <summary>显卡有 HEVC Main 解码配置、且系统 H.265 解码器确实接受渲染端的 D3D11 设备时才算支持。</summary>
    public bool SupportsHardwareDecoding() => SupportsHardwareDecoding(VideoCodec.Hevc);

    /// <summary>显卡有该格式的 DXVA 解码配置（H.265 为 HEVC Main，H.264 为 VLD_NOFGT）、且系统解码器接受渲染端的 D3D11 设备时才算支持。</summary>
    public bool SupportsHardwareDecoding(VideoCodec codec) =>
        _renderer.SupportsDecoderProfile(WindowsMediaCapabilities.DecoderProfileOf(codec)) &&
        MfVideoDecoder.ProbeD3D11(_renderer.DecoderDevice, codec);

    /// <summary>能否解码 <paramref name="codec"/>：硬件解码，或 H.264 的软件解码（Microsoft H.264 解码器，输出内存帧）。</summary>
    public bool SupportsDecoding(VideoCodec codec) =>
        SupportsHardwareDecoding(codec) ||
        (codec == VideoCodecs.SoftwareCodec && WindowsMediaCapabilities.ProbeH264SoftwareDecoder().Supported);

    /// <summary>H.265 硬件解码器（见 <see cref="CreateDecoder(VideoCodec, int, int)"/>）。</summary>
    public IVideoDecoder? CreateDecoder(int width, int height) => CreateDecoder(VideoCodec.Hevc, width, height);

    /// <summary>
    /// 先创建 D3D11 硬件解码器；设备不可用、显卡没有该格式的解码配置或解码器不接受 D3D11 时：H.264 改用软件解码器，H.265 返回 null。
    /// H.265 码流分辨率超出显卡的硬解上限时抛出 <see cref="VideoDecoderUnsupportedException"/>（重建也没用，观看端断开并说明原因；
    /// 也避免系统解码器在 DXVA 建不起来时悄悄改用软件解码）；H.264 超出上限时直接用软件解码。
    /// </summary>
    public IVideoDecoder? CreateDecoder(VideoCodec codec, int width, int height)
    {
        IntPtr device = _renderer.DecoderDevice;
        var profile = WindowsMediaCapabilities.DecoderProfileOf(codec);
        bool software = codec == VideoCodecs.SoftwareCodec;
        if (device != IntPtr.Zero && _renderer.SupportsDecoderProfile(profile))
        {
            if (_renderer.SupportsDecoderSize(profile, width, height))
            {
                try
                {
                    return new MfDecoderAdapter(MfVideoDecoder.Create(width, height, device, codec), _renderer);
                }
                catch
                {
                }
            }
            else if (!software)
            {
                throw new VideoDecoderUnsupportedException(string.Format(WindowsMediaCapabilities.DecoderSizeUnsupportedMessageFor(codec), width, height));
            }
        }
        if (!software) return null;
        try
        {
            return new MfDecoderAdapter(MfVideoDecoder.CreateSoftware(width, height, codec), _renderer);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>渲染设备信息，以及 H.265 / H.264 各自卡在哪一步：没有解码设备、显卡没有解码配置，或系统解码器不接受该设备（附异常说明）。</summary>
    public string DescribeHardwareDecoding()
    {
        var parts = new List<string> { _renderer.DeviceDiagnostics };
        foreach (var codec in new[] { VideoCodec.Hevc, VideoCodec.H264 })
        {
            var profile = WindowsMediaCapabilities.DecoderProfileOf(codec);
            string result;
            try
            {
                result = _renderer.DecoderDevice == IntPtr.Zero ? Tr("没有解码设备", "no decoding device")
                    : !_renderer.SupportsDecoderProfile(profile) ? Tr("显卡没有解码配置", "GPU has no decoder profile")
                    : MfVideoDecoder.ProbeD3D11Error(_renderer.DecoderDevice, codec) is { } error ? Tr($"解码器不可用：{error}", $"decoder unavailable: {error}")
                    : Tr("可用", "available");
            }
            catch (Exception ex)
            {
                result = Tr($"检查出错：{ex.GetType().Name} {ex.Message}", $"check failed: {ex.GetType().Name} {ex.Message}");
            }
            parts.Add($"{VideoCodecs.WireName(codec)} {result}");
        }
        return string.Join("；", parts);
    }

    public void Dispose() => _renderer.Dispose();
}

/// <summary>Media Foundation 解码器 → <see cref="IVideoDecoder"/>，解出的显存纹理 / 内存帧交给 <see cref="IVideoFrameSink"/>。</summary>
internal sealed class MfDecoderAdapter(MfVideoDecoder decoder, IVideoFrameSink sink) : IVideoDecoder
{
    public bool IsSoftware => decoder.IsSoftware;

    /// <summary>同步解码器：故障表现为不出帧，由观看端按“连续多帧没有输出”判定。</summary>
    public bool IsFaulted => false;

    public int Decode(byte[] annexB, long ptsHns) => decoder.Decode(annexB, ptsHns, sink);

    public void Dispose() => decoder.Dispose();
}
