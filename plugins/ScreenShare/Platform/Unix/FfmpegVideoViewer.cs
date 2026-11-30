using EasyTierExt.Contracts.Ipc;
using ScreenShare.Media;

namespace ScreenShare.Platform.Unix;

/// <summary>
/// ffmpeg 的解码方式（平台实现给出硬件解码，Linux：VAAPI / CUDA；macOS：VideoToolbox），按格式分别给出。
/// <see cref="Hevc"/> / <see cref="H264"/> 为 null 表示本机不能解码该格式：观看端不连接（或请共享端改用另一种格式）并提示。
/// H.264 没有硬件解码时由 <see cref="WithSoftwareH264"/> 补上软件解码（<see cref="FfmpegHardwareDecoder.Software"/>）；H.265 没有软件解码。
/// </summary>
public sealed record FfmpegDecoderOptions(FfmpegHardwareDecoder? Hevc, FfmpegHardwareDecoder? H264 = null)
{
    /// <summary>没有可用的硬件解码。</summary>
    public static FfmpegDecoderOptions None { get; } = new((FfmpegHardwareDecoder?)null);

    /// <summary>能硬解 H.265。</summary>
    public bool SupportsHardware => Hevc is not null;

    /// <summary>该格式的解码方式；不能解码时为 null。</summary>
    public FfmpegHardwareDecoder? For(VideoCodec codec) => codec == VideoCodec.H264 ? H264 : Hevc;

    /// <summary>能解码（硬件或软件）。</summary>
    public bool Supports(VideoCodec codec) => For(codec) is not null;

    /// <summary>能硬件解码。</summary>
    public bool SupportsHardwareFor(VideoCodec codec) => For(codec) is { IsSoftware: false };

    /// <summary>H.264 没有硬件解码、而 ffmpeg 有 h264 解码器时，补上软件解码；其余原样返回。</summary>
    public FfmpegDecoderOptions WithSoftwareH264(FfmpegInfo ffmpeg) =>
        H264 is null && ffmpeg.HasDecoder(FfmpegEncoderProfiles.DecoderName(VideoCodec.H264))
            ? this with { H264 = FfmpegHardwareDecoder.Software }
            : this;
}

/// <summary>
/// shared_memory 模式的观看端：<see cref="SharedMemoryViewportPresenter"/> 呈现（含远端光标与双击）+ <see cref="FfmpegVideoDecoder"/> 硬件解码
/// （H.264 硬件解码不可用时为软件解码）。
/// 输出尺寸按码流等比缩到 <see cref="MaxOutputWidth"/> × <see cref="MaxOutputHeight"/> 以内，控制共享内存与拷贝开销。
/// ffmpeg 与硬件解码方式在每次连接前（<see cref="SupportsHardwareDecoding"/>）重新获取：用户装好驱动 / ffmpeg 后不必重启插件。
/// </summary>
public sealed class FfmpegVideoViewer : IVideoViewer, IViewportInputSink
{
    public const int MaxOutputWidth = 2560;
    public const int MaxOutputHeight = 1600;

    private readonly SharedMemoryViewportPresenter _presenter;
    private readonly Func<FfmpegInfo?> _ffmpegProvider;
    private readonly Func<FfmpegInfo, FfmpegDecoderOptions> _optionsProvider;
    private readonly object _lock = new();
    private FfmpegInfo? _ffmpeg;
    private FfmpegDecoderOptions? _options;

    /// <param name="ffmpegProvider">当前的 ffmpeg（没有时返回 null）。</param>
    /// <param name="optionsProvider">该 ffmpeg 的 H.265 / H.264 硬件解码方式（可以较慢，平台自行缓存），不得抛异常。</param>
    public FfmpegVideoViewer(SharedMemoryViewportPresenter presenter, Func<FfmpegInfo?> ffmpegProvider, Func<FfmpegInfo, FfmpegDecoderOptions> optionsProvider)
    {
        _presenter = presenter;
        _ffmpegProvider = ffmpegProvider;
        _optionsProvider = optionsProvider;
    }

    public FfmpegVideoViewer(SharedMemoryViewportPresenter presenter, FfmpegInfo? ffmpeg, FfmpegDecoderOptions options)
        : this(presenter, () => ffmpeg, _ => options)
    {
    }

    public SharedMemoryViewportPresenter Presenter => _presenter;

    public bool ControlEnabled
    {
        get => _presenter.ControlEnabled;
        set => _presenter.ControlEnabled = value;
    }

    public event Action<double, double, uint, int>? MouseEvent
    {
        add => _presenter.MouseEvent += value;
        remove => _presenter.MouseEvent -= value;
    }

    public event Action<ushort, bool, bool>? KeyEvent
    {
        add => _presenter.KeyEvent += value;
        remove => _presenter.KeyEvent -= value;
    }

    public event Action? ControlEscapePressed
    {
        add => _presenter.ControlEscapePressed += value;
        remove => _presenter.ControlEscapePressed -= value;
    }

    public event Action? DoubleClicked
    {
        add => _presenter.DoubleClicked += value;
        remove => _presenter.DoubleClicked -= value;
    }

    public void Resize(int width, int height, bool visible) => _presenter.Resize(width, height, visible);

    public void HandleViewportInput(EventViewportInputParams input) => _presenter.HandleViewportInput(input);

    public void SetCursorShape(RemoteCursorShape shape) => _presenter.SetCursorShape(shape);

    public void UpdateCursor(RemoteCursorState? state) => _presenter.UpdateCursor(state);

    public void ResetCursor() => _presenter.ResetCursor();

    /// <summary>重新获取 ffmpeg 与硬件解码方式；有 ffmpeg 且平台确认能硬解 H.265 时返回 true。</summary>
    public bool SupportsHardwareDecoding() => SupportsHardwareDecoding(VideoCodec.Hevc);

    /// <summary>重新获取 ffmpeg 与硬件解码方式；有 ffmpeg 且平台确认能硬解 <paramref name="codec"/> 时返回 true。</summary>
    public bool SupportsHardwareDecoding(VideoCodec codec)
    {
        var (ffmpeg, options) = Refresh();
        return ffmpeg is not null && options.SupportsHardwareFor(codec);
    }

    /// <summary>重新获取 ffmpeg 与解码方式；能硬解 <paramref name="codec"/>、或为 H.264 且 ffmpeg 能软件解码时返回 true。</summary>
    public bool SupportsDecoding(VideoCodec codec)
    {
        var (ffmpeg, options) = Refresh();
        return ffmpeg is not null && options.Supports(codec);
    }

    /// <summary>创建 H.265 硬件解码器（强制硬件帧，没有软件回退）；不支持或 ffmpeg 无法启动时返回 null。</summary>
    public IVideoDecoder? CreateDecoder(int width, int height) => CreateDecoder(VideoCodec.Hevc, width, height);

    /// <summary>
    /// 创建 <paramref name="codec"/> 的解码器：能硬解时用硬件解码（强制硬件帧）；H.264 不能硬解时用软件解码。
    /// 不支持或 ffmpeg 无法启动时返回 null。
    /// </summary>
    public IVideoDecoder? CreateDecoder(VideoCodec codec, int width, int height)
    {
        FfmpegInfo? ffmpeg;
        FfmpegDecoderOptions? options;
        lock (_lock)
        {
            ffmpeg = _ffmpeg;
            options = _options;
        }
        if (ffmpeg is null || options is null)
        {
            (ffmpeg, options) = Refresh();
        }
        if (ffmpeg is null || options.For(codec) is not { } hardware) return null;

        var (outW, outH) = ComputeOutputSize(width, height);
        // 宿主按帧尺寸缩放光标，形状按码流尺寸给出：输出比码流小时形状同比例缩小
        _presenter.SetCursorShapeScale((double)outW / Math.Max(2, width));
        try
        {
            return FfmpegVideoDecoder.CreateHardware(ffmpeg.Path, hardware, outW, outH, ffmpeg.Version, _presenter, codec);
        }
        catch
        {
            return null;
        }
    }

    private (FfmpegInfo? Ffmpeg, FfmpegDecoderOptions Options) Refresh()
    {
        FfmpegInfo? ffmpeg;
        try
        {
            ffmpeg = _ffmpegProvider();
        }
        catch
        {
            ffmpeg = null;
        }

        var options = FfmpegDecoderOptions.None;
        if (ffmpeg is not null)
        {
            try
            {
                options = _optionsProvider(ffmpeg) ?? FfmpegDecoderOptions.None;
            }
            catch
            {
                options = FfmpegDecoderOptions.None;
            }
            // 硬件解码优先：只有 H.264 硬解不可用时才补上软件解码
            options = options.WithSoftwareH264(ffmpeg);
        }

        lock (_lock)
        {
            _ffmpeg = ffmpeg;
            _options = options;
        }
        return (ffmpeg, options);
    }

    /// <summary>码流尺寸等比缩到最大输出尺寸以内（宽高取偶数，至少 2）。</summary>
    public static (int Width, int Height) ComputeOutputSize(int streamWidth, int streamHeight)
    {
        streamWidth = Math.Max(2, streamWidth);
        streamHeight = Math.Max(2, streamHeight);
        if (streamWidth <= MaxOutputWidth && streamHeight <= MaxOutputHeight)
        {
            return (Math.Max(2, streamWidth & ~1), Math.Max(2, streamHeight & ~1));
        }
        double scale = Math.Min((double)MaxOutputWidth / streamWidth, (double)MaxOutputHeight / streamHeight);
        return (Math.Max(2, (int)Math.Round(streamWidth * scale) & ~1), Math.Max(2, (int)Math.Round(streamHeight * scale) & ~1));
    }

    public void Dispose() => _presenter.Dispose();
}
