using System.Diagnostics;
using static EasyTierExt.Contracts.Localization.Lang;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace ScreenShare.Platform.Windows;

/// <summary>Windows 观看端的呈现面：解码器在它的 D3D11 设备上输出 NV12 纹理（或软件解码的内存帧），由它显示。</summary>
public interface IWindowsVideoSurface : IViewerPresenter, IVideoFrameSink
{
    /// <summary>给 Media Foundation 解码器用的 D3D11 设备（ID3D11Device*）；不能硬件解码时为 0。</summary>
    IntPtr DecoderDevice { get; }

    /// <summary>显卡是否有该 DXVA 解码配置（且能输出 NV12）。</summary>
    bool SupportsDecoderProfile(Guid profile);

    /// <summary>该 DXVA 解码配置能否处理这个尺寸的码流。</summary>
    bool SupportsDecoderSize(Guid profile, int width, int height);

    /// <summary>设备信息（诊断日志用）。</summary>
    string DeviceDiagnostics { get; }
}

/// <summary>
/// shared_texture 模式的观看端呈现面（Windows，主程序 2.2.0 起）：在宿主给的显卡（LUID）上创建 D3D11 设备，供 Media Foundation 硬件解码；
/// 解出的 NV12 用着色器转成 BGRA，写入带 keyed mutex 的共享纹理（码流尺寸），宿主零拷贝导入后负责缩放、光标与输入
/// （光标与输入见 <see cref="HostViewportPresenter"/>）。
/// <para>
/// 同步：AcquireSync(0) → 复制 → ReleaseSync(1) → ui.viewportFrame；宿主取用后 ReleaseSync(0)。宿主还没取走上一帧时不等待：
/// 画面先留在私有的 BGRA 纹理里，定时重试，新帧到达时直接覆盖。宿主长时间（<see cref="StallTimeout"/>）不取用（如独立窗口最小化后重建了画面），
/// 换一张新纹理重新登记。
/// </para>
/// </summary>
public sealed class SharedTextureViewportPresenter : HostViewportPresenter, IWindowsVideoSurface
{
    /// <summary>宿主多久没取走帧就换新纹理重新登记。</summary>
    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(2);

    private const int RetryIntervalMs = 4;

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11SamplerState _sampler;
    private readonly bool _videoSupport;
    private readonly bool _nv12Sampleable;
    private readonly string _deviceInfo;

    // 以下字段在 FrameLock 内访问
    private ID3D11Texture2D? _nv12Tex;
    private ID3D11Texture2D? _cpuYTex;
    private ID3D11Texture2D? _cpuUVTex;
    private ID3D11ShaderResourceView? _srvY;
    private ID3D11ShaderResourceView? _srvUV;
    private ID3D11Texture2D? _frame;
    private ID3D11RenderTargetView? _frameRtv;
    private int _videoW;
    private int _videoH;
    private bool _hasFrame;
    private bool _publishPending;
    private long _pendingSince;
    private long _textureCounter;
    private Timer? _retryTimer;
    private bool _retryScheduled;

    private SharedTextureViewportPresenter(IViewportChannel channel, ViewerHostInfo host, ID3D11Device device, bool videoSupport, string deviceInfo)
        : base(channel, host.Visible, host.SupportsCursor)
    {
        _device = device;
        _context = device.ImmediateContext;
        _videoSupport = videoSupport;
        _deviceInfo = deviceInfo;
        // 解码器在自己的线程里用同一设备，必须开启多线程保护
        using (var multithread = _device.QueryInterfaceOrNull<ID3D11Multithread>())
        {
            multithread?.SetMultithreadProtected(true);
        }
        _nv12Sampleable = _videoSupport && WindowsMediaCapabilities.CanSampleNv12(_device);

        using var vsBytecode = EmbeddedD3D11Renderer.CompileShader("VSMain", "vs_5_0");
        using var psBytecode = EmbeddedD3D11Renderer.CompileShader("PSMain", "ps_5_0");
        _vs = _device.CreateVertexShader(vsBytecode.AsSpan());
        _ps = _device.CreatePixelShader(psBytecode.AsSpan());
        _sampler = _device.CreateSamplerState(SamplerDescription.LinearClamp);
    }

    /// <summary>
    /// 在 <paramref name="host"/> 给的显卡上创建呈现面；显卡找不到或设备创建失败时返回 null（<paramref name="error"/> 为原因），
    /// 观看端改用 hwnd 模式。
    /// </summary>
    public static SharedTextureViewportPresenter? TryCreate(IViewportChannel channel, ViewerHostInfo host, out string? error)
    {
        error = null;
        IDXGIAdapter1? adapter = null;
        try
        {
            if (host.AdapterLuid is { } luid)
            {
                adapter = FindAdapter(luid);
                if (adapter is null)
                {
                    error = Tr($"找不到主程序所用的显卡（LUID {luid:X16}）", $"Could not find the GPU used by the main app (LUID {luid:X16})");
                    return null;
                }
            }

            string adapterName = Tr("默认显卡", "default GPU");
            try
            {
                if (adapter is not null) adapterName = adapter.Description1.Description;
            }
            catch
            {
            }

            // VideoSupport 是 DXVA 硬件解码的前提；个别驱动不支持时退回普通设备（只能软件解码）
            var driverType = adapter is null ? DriverType.Hardware : DriverType.Unknown;
            var result = D3D11.D3D11CreateDevice(adapter, driverType,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out ID3D11Device? device);
            bool video = result.Success && device is not null;
            if (!video)
            {
                result = D3D11.D3D11CreateDevice(adapter, driverType, DeviceCreationFlags.BgraSupport,
                    [FeatureLevel.Level_11_0, FeatureLevel.Level_10_0], out device);
                if (result.Failure || device is null)
                {
                    error = Tr($"D3D11 设备创建失败 0x{result.Code:X8}", $"D3D11 device creation failed 0x{result.Code:X8}");
                    return null;
                }
            }
            string info = Tr($"共享纹理 显卡={adapterName} 特性级别={device!.FeatureLevel} 视频支持={video}", $"Shared texture GPU={adapterName} Feature level={device!.FeatureLevel} Video support={video}");
            SharedTextureViewportPresenter presenter;
            try
            {
                presenter = new SharedTextureViewportPresenter(channel, host, device, video, info);
            }
            catch
            {
                device.Dispose();
                throw;
            }
            // 主程序所用的显卡不能硬件解码、而默认显卡可以（如主程序跑在软件渲染上）：改用 hwnd 模式，保住硬件解码
            if (presenter.DecoderDevice == IntPtr.Zero && adapter is not null && DefaultAdapterCanDecode())
            {
                presenter.Dispose();
                error = Tr($"主程序所用的显卡（{adapterName}）不能硬件解码", $"The GPU used by the main app ({adapterName}) cannot hardware-decode");
                return null;
            }
            return presenter;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name} {ex.Message}";
            return null;
        }
        finally
        {
            adapter?.Dispose();
        }
    }

    /// <summary>默认硬件显卡能否硬件解码（视频设备、NV12 采样且有 H.265 或 H.264 的 DXVA 解码配置；hwnd 模式的渲染器用它解码）。</summary>
    private static bool DefaultAdapterCanDecode()
    {
        try
        {
            var result = D3D11.D3D11CreateDevice(null, DriverType.Hardware,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out ID3D11Device? device);
            if (result.Failure || device is null) return false;
            using (device)
            {
                return WindowsMediaCapabilities.CanSampleNv12(device) &&
                       (WindowsMediaCapabilities.DeviceSupportsDecoderProfile(device, WindowsMediaCapabilities.DecoderProfileOf(ScreenShare.Media.VideoCodec.Hevc)) ||
                        WindowsMediaCapabilities.DeviceSupportsDecoderProfile(device, WindowsMediaCapabilities.DecoderProfileOf(ScreenShare.Media.VideoCodec.H264)));
            }
        }
        catch
        {
            return false;
        }
    }

    private static IDXGIAdapter1? FindAdapter(long luid)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
        {
            var desc = adapter.Description1;
            long value = ((long)desc.Luid.HighPart << 32) | desc.Luid.LowPart;
            if (value == luid) return adapter;
            adapter.Dispose();
        }
        return null;
    }

    public IntPtr DecoderDevice => _videoSupport && _nv12Sampleable && !IsDisposed ? _device.NativePointer : IntPtr.Zero;

    public bool SupportsDecoderProfile(Guid profile) =>
        DecoderDevice != IntPtr.Zero && WindowsMediaCapabilities.DeviceSupportsDecoderProfile(_device, profile);

    public bool SupportsDecoderSize(Guid profile, int width, int height) =>
        DecoderDevice == IntPtr.Zero || WindowsMediaCapabilities.DeviceSupportsDecoderSize(_device, profile, width, height);

    public string DeviceDiagnostics => Tr($"{_deviceInfo} NV12采样={_nv12Sampleable}", $"{_deviceInfo} NV12 sampling={_nv12Sampleable}");

    /// <summary>已转换的帧（诊断 / 测试用）。</summary>
    public long FramesConverted { get; private set; }

    public void PresentNv12Texture(IntPtr texture, uint subresource, int width, int height)
    {
        if (texture == IntPtr.Zero) return;
        lock (FrameLock)
        {
            if (IsDisposed) return;
            // 这个引用归解码器所有：先 AddRef，包装对象 Dispose 时再 Release
            Marshal.AddRef(texture);
            using var src = new ID3D11Texture2D(texture);
            var srcDesc = src.Description;
            width = Math.Min(width, (int)srcDesc.Width) & ~1;
            height = Math.Min(height, (int)srcDesc.Height) & ~1;
            if (width <= 0 || height <= 0) return;

            if (_nv12Tex is null || _videoW != width || _videoH != height)
            {
                ReleaseInputLocked();
                _nv12Tex = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.NV12,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource
                });
                _srvY = _device.CreateShaderResourceView(_nv12Tex,
                    new ShaderResourceViewDescription(_nv12Tex, ShaderResourceViewDimension.Texture2D, Format.R8_UNorm));
                _srvUV = _device.CreateShaderResourceView(_nv12Tex,
                    new ShaderResourceViewDescription(_nv12Tex, ShaderResourceViewDimension.Texture2D, Format.R8G8_UNorm));
            }
            _context.CopySubresourceRegion(_nv12Tex, 0, 0, 0, 0, src, subresource, new Box(0, 0, 0, width, height, 1));
            ConvertAndPublishLocked(width, height);
        }
    }

    public void PresentNv12Frame(IntPtr data, int stride, int planeHeight, int width, int height)
    {
        if (data == IntPtr.Zero) return;
        width &= ~1;
        height &= ~1;
        if (width <= 0 || height <= 0 || stride < width || planeHeight < height) return;
        lock (FrameLock)
        {
            if (IsDisposed) return;
            if (_cpuYTex is null || _videoW != width || _videoH != height)
            {
                ReleaseInputLocked();
                _cpuYTex = _device.CreateTexture2D(PlaneDescription(width, height, Format.R8_UNorm));
                _cpuUVTex = _device.CreateTexture2D(PlaneDescription(width / 2, height / 2, Format.R8G8_UNorm));
                _srvY = _device.CreateShaderResourceView(_cpuYTex);
                _srvUV = _device.CreateShaderResourceView(_cpuUVTex);
            }
            // UV 平面紧接在 Y 平面（planeHeight 行，含对齐的填充行）之后，行距与 Y 相同
            _context.UpdateSubresource(_cpuYTex, 0, null, data, (uint)stride, 0);
            _context.UpdateSubresource(_cpuUVTex!, 0, null, data + stride * planeHeight, (uint)stride, 0);
            ConvertAndPublishLocked(width, height);
        }

        static Texture2DDescription PlaneDescription(int w, int h, Format format) => new()
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource
        };
    }

    /// <summary>NV12 → 私有 BGRA 纹理（码流尺寸），再尝试写入共享纹理。</summary>
    private void ConvertAndPublishLocked(int width, int height)
    {
        _videoW = width;
        _videoH = height;
        if (_frame is null || (int)_frame.Description.Width != width || (int)_frame.Description.Height != height)
        {
            _frameRtv?.Dispose();
            _frame?.Dispose();
            _frame = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource
            });
            _frameRtv = _device.CreateRenderTargetView(_frame);
        }

        _context.OMSetRenderTargets(_frameRtv!);
        _context.RSSetViewport(new Viewport(0, 0, width, height, 0f, 1f));
        _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        _context.VSSetShader(_vs);
        _context.PSSetShader(_ps);
        _context.PSSetShaderResources(0, [_srvY!, _srvUV!]);
        _context.PSSetSampler(0, _sampler);
        _context.Draw(4, 0);
        _context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
        _hasFrame = true;
        FramesConverted++;

        if (!_publishPending)
        {
            _publishPending = true;
            _pendingSince = Stopwatch.GetTimestamp();
        }
        PublishLocked();
    }

    /// <summary>把私有纹理里的最新帧写入共享纹理（尺寸不符或还没有时新建并登记）；宿主还没取走上一帧时稍后重试。</summary>
    private void PublishLocked()
    {
        if (!_publishPending || !_hasFrame || IsDisposed || _frame is null) return;
        int width = _videoW;
        int height = _videoH;
        bool done = PresentFrame<SharedTextureSurface>(
            s => s.Width == width && s.Height == height,
            () => SharedTextureSurface.Create(_device, ++_textureCounter, width, height),
            s => s.TryPublish(_context, _frame, Channel));
        if (done)
        {
            _publishPending = false;
            return;
        }
        if (!IsVisible) return;

        // 宿主长时间不取用：换新纹理重新登记（宿主丢了这张纹理，或最后一帧的通知丢失）
        if (CurrentSurface is SharedTextureSurface { Attached: true } &&
            Stopwatch.GetElapsedTime(_pendingSince) > StallTimeout)
        {
            ResetSurfaceLocked();
            _pendingSince = Stopwatch.GetTimestamp();
        }
        ScheduleRetryLocked();
    }

    private void ScheduleRetryLocked()
    {
        if (_retryScheduled || IsDisposed) return;
        _retryScheduled = true;
        _retryTimer ??= new Timer(_ => Retry(), null, Timeout.Infinite, Timeout.Infinite);
        _retryTimer.Change(RetryIntervalMs, Timeout.Infinite);
    }

    private void Retry()
    {
        lock (FrameLock)
        {
            _retryScheduled = false;
            PublishLocked();
        }
    }

    /// <summary>重新可见：旧纹理已丢弃，把最近一帧写入新纹理（静止画面不会有新帧到达）。</summary>
    protected override void OnBecameVisibleLocked()
    {
        if (!_hasFrame) return;
        _publishPending = true;
        _pendingSince = Stopwatch.GetTimestamp();
        ScheduleRetryLocked();
    }

    private void ReleaseInputLocked()
    {
        _srvY?.Dispose();
        _srvY = null;
        _srvUV?.Dispose();
        _srvUV = null;
        _nv12Tex?.Dispose();
        _nv12Tex = null;
        _cpuYTex?.Dispose();
        _cpuYTex = null;
        _cpuUVTex?.Dispose();
        _cpuUVTex = null;
    }

    protected override void OnDisposedLocked()
    {
        _retryTimer?.Dispose();
        _retryTimer = null;
        ReleaseInputLocked();
        _frameRtv?.Dispose();
        _frameRtv = null;
        _frame?.Dispose();
        _frame = null;
        _sampler.Dispose();
        _ps.Dispose();
        _vs.Dispose();
        _context.ClearState();
        _context.Flush();
        _context.Dispose();
        _device.Dispose();
    }

    /// <summary>一张登记给宿主的共享纹理。</summary>
    private sealed class SharedTextureSurface : IHostViewportSurface
    {
        private readonly ID3D11Texture2D _texture;
        private readonly IDXGIKeyedMutex _mutex;
        private readonly long _handle;
        private long _seq;

        private SharedTextureSurface(long id, int width, int height, ID3D11Texture2D texture, IDXGIKeyedMutex mutex, long handle)
        {
            Id = id;
            Width = width;
            Height = height;
            _texture = texture;
            _mutex = mutex;
            _handle = handle;
        }

        public long Id { get; }
        public int Width { get; }
        public int Height { get; }

        /// <summary>宿主已导入（登记完成后才会写帧）。</summary>
        public bool Attached { get; private set; }

        public bool CanReattach => false;

        public static SharedTextureSurface Create(ID3D11Device device, long id, int width, int height)
        {
            var texture = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                MiscFlags = ResourceOptionFlags.SharedKeyedMutex
            });
            try
            {
                var mutex = texture.QueryInterface<IDXGIKeyedMutex>();
                using var resource = texture.QueryInterface<IDXGIResource>();
                long handle = resource.SharedHandle.ToInt64();
                if (handle == 0)
                {
                    mutex.Dispose();
                    throw new InvalidOperationException(Tr("共享纹理没有共享句柄", "The shared texture has no shared handle"));
                }
                return new SharedTextureSurface(id, width, height, texture, mutex, handle);
            }
            catch
            {
                texture.Dispose();
                throw;
            }
        }

        public async Task AttachAsync(IViewportChannel channel)
        {
            await channel.AttachTextureAsync(Id, _handle, Width, Height).ConfigureAwait(false);
            Attached = true;
        }

        /// <summary>宿主已取走上一帧（拿得到 key 0）时复制并通知；拿不到返回 false，不等待。</summary>
        public bool TryPublish(ID3D11DeviceContext context, ID3D11Texture2D source, IViewportChannel channel)
        {
            // 0 = 成功；WAIT_TIMEOUT（0x102）/ WAIT_ABANDONED（0x80）都是“成功码”，Vortice 的包装看不到，直接调用
            if (AcquireSync(_mutex.NativePointer, 0, 0) != 0) return false;
            try
            {
                context.CopyResource(_texture, source);
            }
            finally
            {
                _mutex.ReleaseSync(1);
            }
            context.Flush();
            channel.NotifyTextureFrame(Id, ++_seq, Width, Height);
            return true;
        }

        public void Dispose()
        {
            _mutex.Dispose();
            _texture.Dispose();
        }

        /// <summary>IDXGIKeyedMutex::AcquireSync（vtable 第 8 项：IUnknown 3 + IDXGIObject 4 + IDXGIDeviceSubObject 1），返回原始 HRESULT。</summary>
        private static unsafe int AcquireSync(IntPtr mutex, ulong key, uint milliseconds)
        {
            var vtable = *(IntPtr**)mutex;
            return ((delegate* unmanaged[Stdcall]<IntPtr, ulong, uint, int>)vtable[8])(mutex, key, milliseconds);
        }
    }
}
