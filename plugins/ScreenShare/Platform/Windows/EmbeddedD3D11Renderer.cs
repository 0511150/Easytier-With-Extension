using System.Runtime.InteropServices;
using static EasyTierExt.Contracts.Localization.Lang;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace ScreenShare.Platform.Windows;

/// <summary>
/// 观看端渲染窗口（hwnd 模式）：在宿主给的容器 HWND 里建子窗口（跨进程父子窗口），D3D11 交换链按比例居中显示硬件解码的 NV12 纹理
/// （或 H.264 软件解码的内存 NV12 帧，见 <see cref="PresentNv12Frame"/>）。
/// <list type="bullet">
///   <item>线程：窗口与消息循环在专用 STA 线程上；解码器在网络线程上调用 <see cref="PresentNv12Texture"/> / <see cref="PresentNv12Frame"/>（设备开启多线程保护，绘制都在 _renderLock 内）。
///   光标、远控开关等来自其他线程的状态变化一律投递（PostMessage）到窗口线程处理。</item>
///   <item>远控输入：<see cref="ControlEnabled"/> 时把鼠标 / 键盘消息换算成远控消息（坐标相对画面，含黑边）。窗口类带 CS_DBLCLKS，
///   远控时第二次按下产生的 *BUTTONDBLCLK 当作普通按下发送；未远控时左键双击触发 <see cref="DoubleClicked"/>（切换独立窗口）。</item>
///   <item>远端光标（“使用主控端鼠标”，显示方式见 <see cref="RemoteCursorPolicy"/>）：主控时处理 WM_SETCURSOR，画面内显示由远端形状生成的
///   HCURSOR（CreateIconIndirect，按 shape_id 缓存，释放时 DestroyIcon；远端隐藏时 SetCursor(NULL)），画面外为箭头；只看时系统光标保持箭头，
///   用 D3D11 预乘 alpha 混合在画面上叠加绘制远端光标，光标变化即使没有新视频帧也重绘。形状按画面缩放比例缩放，较长边限制在 16–128 物理像素。</item>
/// </list>
/// 插件进程为 Per-Monitor V2（<see cref="WindowsDpiAwareness"/>），窗口尺寸、鼠标坐标与光标位图都是物理像素。
/// </summary>
public sealed class EmbeddedD3D11Renderer : IWindowsVideoSurface
{
    /// <summary>本机缓存的远端形状上限（共享端每个形状只发一次，超出时丢最旧的）。</summary>
    public const int MaxRemoteShapes = 512;

    /// <summary>生成的 HCURSOR 上限（超出时销毁最早生成的）。</summary>
    public const int MaxCursorHandles = 32;

    private const uint WM_APP_RESIZE = 0x8001;
    private const uint WM_APP_SHUTDOWN = 0x8002;
    private const uint WM_APP_CURSOR = 0x8003;
    private const uint WM_SETCURSOR = 0x0020;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_SYSKEYUP = 0x0105;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_RBUTTONDBLCLK = 0x0206;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MBUTTONUP = 0x0208;
    private const uint WM_MBUTTONDBLCLK = 0x0209;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_XBUTTONDOWN = 0x020B;
    private const uint WM_XBUTTONUP = 0x020C;
    private const uint WM_XBUTTONDBLCLK = 0x020D;
    private const uint WM_MOUSEHWHEEL = 0x020E;
    private const int HTCLIENT = 1;
    private const uint CS_DBLCLKS = 0x0008;
    private const int WS_EX_NOPARENTNOTIFY = 0x00000004;
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_ASYNCWINDOWPOS = 0x4000;

    private static readonly Color4 Background = new(0.05f, 0.05f, 0.06f, 1f);
    private static int s_classCounter;

    // D3DCompile 接收字节数。直接传 UTF-8，避免多字节系统代码页把含中文注释的源码截断。
    private static ReadOnlySpan<byte> ShaderSource => @"
struct VSOut {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};
VSOut VSMain(uint id : SV_VertexID) {
    VSOut o;
    float2 pos[4] = { float2(-1, 1), float2(1, 1), float2(-1, -1), float2(1, -1) };
    float2 uv[4]  = { float2(0, 0), float2(1, 0), float2(0, 1), float2(1, 1) };
    o.pos = float4(pos[id], 0, 1);
    o.uv  = uv[id];
    return o;
}
Texture2D texY  : register(t0);
Texture2D texUV : register(t1);
SamplerState sam0 : register(s0);
float4 PSMain(VSOut i) : SV_TARGET {
    // NV12 -> RGB，BT.601 有限范围，与发送端 BgraToNv12 一致
    float y = (texY.Sample(sam0, i.uv).r - 16.0 / 255.0) * 1.164383;
    float2 c = texUV.Sample(sam0, i.uv).rg - 0.5;
    float3 rgb = float3(y + 1.596027 * c.y,
                        y - 0.391762 * c.x - 0.812968 * c.y,
                        y + 2.017232 * c.x);
    return float4(saturate(rgb), 1);
}
// 叠加光标：t0 上是预乘 alpha 的 B8G8R8A8 光标纹理（视图采样结果已是 RGBA 顺序），由预乘混合状态叠到画面上
float4 PSCursor(VSOut i) : SV_TARGET {
    return texY.Sample(sam0, i.uv);
}"u8;

    internal static Blob CompileShader(string entryPoint, string profile)
    {
        var result = Compiler.Compile(ShaderSource, entryPoint, "shader.hlsl", profile, out var bytecode, out var diagnostics);
        using (diagnostics)
        {
            if (result.Failure)
            {
                bytecode?.Dispose();
                throw new InvalidOperationException(Tr($"{entryPoint} 编译失败（{result}） {diagnostics?.AsString()}", $"{entryPoint} failed to compile ({result}) {diagnostics?.AsString()}"));
            }
        }
        return bytecode;
    }

    private readonly IntPtr _hostSlotHwnd;
    private readonly ManualResetEventSlim _readyEvent = new(false);
    private readonly Thread _uiThread;
    private readonly object _renderLock = new();
    private readonly object _stateLock = new();
    private readonly object _cursorLock = new();

    private IntPtr _hwnd;
    private string? _className;
    private int _winW;
    private int _winH;
    private int _pendingW;
    private int _pendingH;
    private bool _pendingVisible;
    private bool _visible;
    private int _videoW;
    private int _videoH;
    private bool _hasVideoFrame;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGISwapChain1? _swapChain;
    private ID3D11RenderTargetView? _rtv;
    private ID3D11VertexShader? _vs;
    private ID3D11PixelShader? _ps;
    private ID3D11PixelShader? _psCursor;
    private ID3D11SamplerState? _sampler;
    private ID3D11BlendState? _blendPremultiplied;
    private ID3D11RasterizerState? _rsScissor;
    // 硬件解码：解码器纹理复制到这张 NV12 纹理，两个平面各一个 SRV（光标变化时用它重绘）
    private ID3D11Texture2D? _nv12Tex;
    private ID3D11ShaderResourceView? _nv12SrvY;
    private ID3D11ShaderResourceView? _nv12SrvUV;
    // 软件解码帧的 Y / UV 平面（PresentNv12Frame），与 _nv12Tex 二选一，SRV 同样放在 _nv12SrvY / _nv12SrvUV
    private ID3D11Texture2D? _cpuYTex;
    private ID3D11Texture2D? _cpuUVTex;
    // 叠加光标纹理（当前形状 + 显示尺寸）
    private ID3D11Texture2D? _cursorTex;
    private ID3D11ShaderResourceView? _cursorSrv;
    private CursorBitmap? _cursorTexSource;
    private int _cursorTexW;
    private int _cursorTexH;
    private bool _videoSupport;
    private bool _nv12Sampleable;
    private volatile bool _disposed;

    private WndProcDelegate? _wndProc;

    // ---- 光标数据（任意线程写入，_cursorLock）----
    private readonly Dictionary<long, CursorBitmap> _remoteShapes = [];
    private readonly Queue<long> _remoteShapeOrder = new();
    private RemoteCursorState? _remoteCursor;
    private bool _cursorConnected;
    private bool _discardCursorHandles;
    private RemoteCursorDisplay _publishedDisplay = RemoteCursorDisplay.Default;
    private volatile bool _controlEnabled;
    private int _cursorUpdatePosted;

    // ---- 窗口线程专用 ----
    private RemoteCursorDisplay _display = RemoteCursorDisplay.Default;
    private CursorBitmap? _displayShape;
    private readonly Dictionary<long, CursorHandle> _cursorHandles = [];
    private readonly Queue<long> _cursorHandleOrder = new();
    private readonly List<IntPtr> _retiredCursorHandles = [];
    private IntPtr _arrowCursor;
    private IntPtr _currentCursor;
    private int _cursorHandleCount;

    // ---- 叠加光标（_renderLock）----
    private OverlayCursor? _overlay;
    private (int X, int Y, int Width, int Height)? _lastOverlayRect;
    private CursorBitmap? _defaultArrow;

    public event Action<double, double, uint, int>? MouseEvent;
    public event Action<ushort, bool, bool>? KeyEvent;
    public event Action? ControlEscapePressed;

    /// <summary>未远控时左键双击画面（在窗口线程上触发）。</summary>
    public event Action? DoubleClicked;

    public EmbeddedD3D11Renderer(IntPtr hostSlotHwnd, int initialWidth, int initialHeight, bool initialVisible = false)
    {
        _hostSlotHwnd = hostSlotHwnd;
        _winW = Math.Max(1, initialWidth);
        _winH = Math.Max(1, initialHeight);
        _pendingW = _winW;
        _pendingH = _winH;
        _pendingVisible = initialVisible;
        _visible = initialVisible;

        _uiThread = new Thread(UiThreadProc) { IsBackground = true, Name = "屏幕共享 · 观看窗口" };
        _uiThread.SetApartmentState(ApartmentState.STA);
        _uiThread.Start();
        _readyEvent.Wait(TimeSpan.FromSeconds(5));
    }

    /// <summary>远控开关（任意线程设置）；变化后按新状态重新应用光标（主控用系统光标、只看叠加绘制）。</summary>
    public bool ControlEnabled
    {
        get => _controlEnabled;
        set
        {
            if (_controlEnabled == value) return;
            _controlEnabled = value;
            PostCursorUpdate();
        }
    }

    /// <summary>渲染子窗口（诊断 / 测试用；创建失败时为 0）。</summary>
    public IntPtr WindowHandle => _hwnd;

    /// <summary>D3D11 设备与交换链是否就绪。</summary>
    public bool HasDevice => _swapChain is not null;

    private string? _deviceInfo;

    /// <summary>渲染设备的诊断信息（显卡名、特性级别、视频支持、NV12 采样、初始化错误；写入日志用）。</summary>
    public string DeviceDiagnostics => Tr($"设备={(_device is not null ? "有" : "无")} 交换链={(_swapChain is not null ? "有" : "无")} {_deviceInfo}", $"Device={(_device is not null ? "yes" : "no")} Swap chain={(_swapChain is not null ? "yes" : "no")} {_deviceInfo}").TrimEnd();

    /// <summary>窗口线程最近一次应用的光标显示方式（诊断 / 测试用）。</summary>
    public RemoteCursorDisplay CursorDisplay
    {
        get
        {
            lock (_cursorLock)
            {
                return _publishedDisplay;
            }
        }
    }

    /// <summary>当前缓存的、由远端形状生成的 HCURSOR 数量（诊断 / 测试用）。</summary>
    public int CursorHandleCount => Volatile.Read(ref _cursorHandleCount);

    /// <summary>最近一次绘制的叠加光标矩形（客户区像素）；没有绘制时为 null（诊断 / 测试用）。</summary>
    public (int X, int Y, int Width, int Height)? LastOverlayRect
    {
        get
        {
            lock (_renderLock)
            {
                return _lastOverlayRect;
            }
        }
    }

    public void Resize(int width, int height, bool visible)
    {
        if (_hwnd == IntPtr.Zero || _disposed) return;
        lock (_stateLock)
        {
            _pendingW = Math.Max(1, width);
            _pendingH = Math.Max(1, height);
            _pendingVisible = visible;
        }
        PostMessageW(_hwnd, WM_APP_RESIZE, IntPtr.Zero, IntPtr.Zero);
    }

    // ================= 远端光标（任意线程调用，立刻返回） =================

    /// <summary>缓存远端形状（同一 id 再次送达时替换；超过 <see cref="MaxRemoteShapes"/> 时丢最旧的）。</summary>
    public void SetCursorShape(RemoteCursorShape shape)
    {
        if (shape is null || shape.ShapeId < 1 || shape.Width <= 0 || shape.Height <= 0 ||
            shape.Bgra is null || shape.Bgra.Length < shape.Width * shape.Height * 4)
        {
            return;
        }
        var bitmap = new CursorBitmap(shape.ShapeId, shape.Width, shape.Height,
            Math.Clamp(shape.HotspotX, 0, shape.Width - 1), Math.Clamp(shape.HotspotY, 0, shape.Height - 1), shape.Bgra);
        lock (_cursorLock)
        {
            if (!_remoteShapes.ContainsKey(shape.ShapeId))
            {
                _remoteShapeOrder.Enqueue(shape.ShapeId);
                while (_remoteShapeOrder.Count > MaxRemoteShapes && _remoteShapeOrder.TryDequeue(out long oldest))
                {
                    _remoteShapes.Remove(oldest);
                }
            }
            _remoteShapes[shape.ShapeId] = bitmap;
        }
        PostCursorUpdate();
    }

    /// <summary>远端光标状态（null = 已连接但还不知道远端光标）。</summary>
    public void UpdateCursor(RemoteCursorState? state)
    {
        lock (_cursorLock)
        {
            _cursorConnected = true;
            _remoteCursor = state;
        }
        PostCursorUpdate();
    }

    /// <summary>已断开：恢复箭头、不叠加，丢弃形状与生成的 HCURSOR。</summary>
    public void ResetCursor()
    {
        lock (_cursorLock)
        {
            _cursorConnected = false;
            _remoteCursor = null;
            _remoteShapes.Clear();
            _remoteShapeOrder.Clear();
            _discardCursorHandles = true;
        }
        PostCursorUpdate();
    }

    /// <summary>投递一次光标刷新到窗口线程（未处理前的多次变化合并为一次）。</summary>
    private void PostCursorUpdate()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        if (Interlocked.Exchange(ref _cursorUpdatePosted, 1) == 0 &&
            !PostMessageW(_hwnd, WM_APP_CURSOR, IntPtr.Zero, IntPtr.Zero))
        {
            Interlocked.Exchange(ref _cursorUpdatePosted, 0);
        }
    }

    // ================= 硬件解码输出 =================

    /// <summary>供硬件解码器使用的 D3D11 设备（未启用视频支持或无法采样 NV12 时为 0）。</summary>
    public IntPtr DecoderDevice => _videoSupport && _nv12Sampleable && _device is not null ? _device.NativePointer : IntPtr.Zero;

    /// <summary>显卡是否有该 DXVA 解码配置（且能输出 NV12）。</summary>
    public bool SupportsDecoderProfile(Guid profile)
    {
        var device = _device;
        if (DecoderDevice == IntPtr.Zero || device is null) return false;
        return WindowsMediaCapabilities.DeviceSupportsDecoderProfile(device, profile);
    }

    /// <summary>该 DXVA 解码配置能否处理这个尺寸的码流（见 <see cref="WindowsMediaCapabilities.DeviceSupportsDecoderSize"/>；查询不可用时为 true）。</summary>
    public bool SupportsDecoderSize(Guid profile, int width, int height)
    {
        var device = _device;
        if (DecoderDevice == IntPtr.Zero || device is null) return true;
        return WindowsMediaCapabilities.DeviceSupportsDecoderSize(device, profile, width, height);
    }

    public void PresentNv12Texture(IntPtr texture, uint subresource, int width, int height)
    {
        if (_disposed || texture == IntPtr.Zero) return;
        bool sizeChanged = false;
        lock (_renderLock)
        {
            if (_disposed || _device is null || _context is null) return;
            // 这个引用归解码器所有：先 AddRef，包装对象 Dispose 时再 Release
            Marshal.AddRef(texture);
            using var src = new ID3D11Texture2D(texture);
            var srcDesc = src.Description;
            width = Math.Min(width, (int)srcDesc.Width) & ~1;
            height = Math.Min(height, (int)srcDesc.Height) & ~1;
            if (width <= 0 || height <= 0) return;

            if (_nv12Tex is null || _cpuYTex is not null || _videoW != width || _videoH != height)
            {
                ReleaseVideoTexturesLocked();
                sizeChanged = _videoW != width || _videoH != height;
                _videoW = width;
                _videoH = height;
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
                _nv12SrvY = _device.CreateShaderResourceView(_nv12Tex,
                    new ShaderResourceViewDescription(_nv12Tex, ShaderResourceViewDimension.Texture2D, Format.R8_UNorm));
                _nv12SrvUV = _device.CreateShaderResourceView(_nv12Tex,
                    new ShaderResourceViewDescription(_nv12Tex, ShaderResourceViewDimension.Texture2D, Format.R8G8_UNorm));
            }

            _context.CopySubresourceRegion(_nv12Tex, 0, 0, 0, 0, src, subresource, new Box(0, 0, 0, width, height, 1));
            _hasVideoFrame = true;
            DrawFrameLocked();
        }
        if (sizeChanged)
        {
            // 光标的缩放比例随画面尺寸变化
            PostCursorUpdate();
        }
    }

    /// <summary>
    /// 呈现软件解码出的内存 NV12 帧：Y、UV 两个平面分别上传到 R8 / R8G8 纹理（不依赖显卡的 NV12 纹理与视频支持），
    /// 用与硬件解码相同的着色器绘制。<paramref name="data"/> 只在调用期间有效。
    /// </summary>
    public void PresentNv12Frame(IntPtr data, int stride, int planeHeight, int width, int height)
    {
        if (_disposed || data == IntPtr.Zero) return;
        width &= ~1;
        height &= ~1;
        if (width <= 0 || height <= 0 || stride < width || planeHeight < height) return;
        bool sizeChanged = false;
        lock (_renderLock)
        {
            if (_disposed || _device is null || _context is null) return;
            if (_cpuYTex is null || _videoW != width || _videoH != height)
            {
                ReleaseVideoTexturesLocked();
                sizeChanged = _videoW != width || _videoH != height;
                _videoW = width;
                _videoH = height;
                _cpuYTex = _device.CreateTexture2D(PlaneDescription(width, height, Format.R8_UNorm));
                _cpuUVTex = _device.CreateTexture2D(PlaneDescription(width / 2, height / 2, Format.R8G8_UNorm));
                _nv12SrvY = _device.CreateShaderResourceView(_cpuYTex);
                _nv12SrvUV = _device.CreateShaderResourceView(_cpuUVTex);
            }

            // UV 平面紧接在 Y 平面（planeHeight 行，含对齐的填充行）之后，行距与 Y 相同
            _context.UpdateSubresource(_cpuYTex, 0, null, data, (uint)stride, 0);
            _context.UpdateSubresource(_cpuUVTex!, 0, null, data + stride * planeHeight, (uint)stride, 0);
            _hasVideoFrame = true;
            DrawFrameLocked();
        }
        if (sizeChanged)
        {
            PostCursorUpdate();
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

    private void ReleaseVideoTexturesLocked()
    {
        _nv12SrvY?.Dispose();
        _nv12SrvY = null;
        _nv12SrvUV?.Dispose();
        _nv12SrvUV = null;
        _nv12Tex?.Dispose();
        _nv12Tex = null;
        _cpuYTex?.Dispose();
        _cpuYTex = null;
        _cpuUVTex?.Dispose();
        _cpuUVTex = null;
    }

    private void ReleaseCursorTextureLocked()
    {
        _cursorSrv?.Dispose();
        _cursorSrv = null;
        _cursorTex?.Dispose();
        _cursorTex = null;
        _cursorTexSource = null;
    }

    /// <summary>在 _renderLock 内调用：有画面就按比例居中绘制（只看时再叠加远端光标），没有就清屏。</summary>
    private void DrawFrameLocked()
    {
        if (_context is null || _rtv is null || _swapChain is null) return;
        _context.OMSetRenderTargets(_rtv);
        _context.ClearRenderTargetView(_rtv, Background);
        _lastOverlayRect = null;

        if (_hasVideoFrame && _nv12SrvY is not null && _nv12SrvUV is not null)
        {
            var picture = ViewerCursorGeometry.ComputeLetterboxRect(_winW, _winH, _videoW, _videoH);
            _context.RSSetViewport(new Viewport(picture.X, picture.Y, picture.Width, picture.Height, 0f, 1f));
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
            _context.VSSetShader(_vs);
            _context.PSSetShader(_ps);
            _context.PSSetShaderResources(0, [_nv12SrvY, _nv12SrvUV]);
            _context.PSSetSampler(0, _sampler);
            _context.Draw(4, 0);
            DrawCursorOverlayLocked(picture);
        }
        _swapChain.Present(0, PresentFlags.None);
    }

    /// <summary>只看时在画面上叠加远端光标：视口设为光标矩形画一个纹理四边形，预乘 alpha 混合，裁剪到画面区域。</summary>
    private void DrawCursorOverlayLocked(PictureRect picture)
    {
        if (_overlay is not { } overlay || _context is null || _psCursor is null || _blendPremultiplied is null || _rsScissor is null) return;
        var shape = overlay.Shape ?? _defaultArrow;
        if (shape is null) return;

        var (dw, dh) = ViewerCursorGeometry.ComputeCursorSize(shape.Width, shape.Height, picture, _videoW);
        if (!EnsureCursorTextureLocked(shape, dw, dh)) return;
        var rect = ViewerCursorGeometry.ComputeOverlayRect(
            picture, overlay.X, overlay.Y, shape.Width, shape.Height, shape.HotspotX, shape.HotspotY, dw, dh);

        _context.RSSetViewport(new Viewport(rect.X, rect.Y, rect.Width, rect.Height, 0f, 1f));
        _context.RSSetState(_rsScissor);
        _context.RSSetScissorRect(new Vortice.RawRect(
            (int)Math.Floor(picture.X), (int)Math.Floor(picture.Y),
            (int)Math.Ceiling(picture.X + picture.Width), (int)Math.Ceiling(picture.Y + picture.Height)));
        _context.OMSetBlendState(_blendPremultiplied);
        _context.PSSetShader(_psCursor);
        _context.PSSetShaderResource(0, _cursorSrv!);
        _context.PSSetSampler(0, _sampler);
        _context.Draw(4, 0);
        _context.OMSetBlendState(null);
        _context.RSSetState(null);
        _lastOverlayRect = rect;
    }

    /// <summary>按形状与显示尺寸准备叠加纹理（缩放后转预乘 alpha）；形状与尺寸都没变时复用。</summary>
    private unsafe bool EnsureCursorTextureLocked(CursorBitmap shape, int width, int height)
    {
        if (_cursorSrv is not null && ReferenceEquals(_cursorTexSource, shape) && _cursorTexW == width && _cursorTexH == height) return true;
        if (_device is null) return false;
        ReleaseCursorTextureLocked();
        try
        {
            var pixels = CursorBitmaps.Resize(shape.Bgra, shape.Width, shape.Height, width, height);
            CursorBitmaps.Premultiply(pixels);
            fixed (byte* p = pixels)
            {
                _cursorTex = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource
                }, new SubresourceData((IntPtr)p, (uint)(width * 4), 0));
            }
            _cursorSrv = _device.CreateShaderResourceView(_cursorTex);
            _cursorTexSource = shape;
            _cursorTexW = width;
            _cursorTexH = height;
            return true;
        }
        catch
        {
            ReleaseCursorTextureLocked();
            return false;
        }
    }

    // ================= 窗口线程 =================

    private void UiThreadProc()
    {
        try
        {
            _wndProc = WndProc;
            var hInst = GetModuleHandleW(null);
            _arrowCursor = Win32Cursors.LoadSystemCursor(Win32Cursors.IDC_ARROW);
            _className = $"EasyTierScreenShareView_{Environment.ProcessId}_{Interlocked.Increment(ref s_classCounter)}";
            var wc = new WNDCLASSEXW
            {
                cbSize = Marshal.SizeOf<WNDCLASSEXW>(),
                style = CS_DBLCLKS,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = hInst,
                hCursor = _arrowCursor,
                lpszClassName = _className
            };
            RegisterClassExW(ref wc);

            int style = WS_CHILD | (_pendingVisible ? WS_VISIBLE : 0);
            _hwnd = CreateWindowExW(
                WS_EX_NOPARENTNOTIFY,
                _className,
                "",
                style,
                0, 0, _winW, _winH,
                _hostSlotHwnd,
                IntPtr.Zero,
                hInst,
                IntPtr.Zero);

            _defaultArrow = LoadDefaultArrow();
            if (_hwnd != IntPtr.Zero)
            {
                try
                {
                    InitD3D11();
                }
                catch (Exception ex)
                {
                    _deviceInfo += Tr($" 初始化失败={ex.GetType().Name} {ex.Message}", $" Init failed={ex.GetType().Name} {ex.Message}");
                    // 没有可用的 D3D11 设备：窗口照常存在（不能解码，观看前的硬解检查会给出提示）
                    lock (_renderLock)
                    {
                        ReleaseD3DLocked();
                    }
                }
            }
        }
        catch
        {
        }
        finally
        {
            _readyEvent.Set();
        }

        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    /// <summary>叠加时 shape_id = 0 用的本机默认箭头（读系统箭头光标，失败时用内置箭头）。</summary>
    private static CursorBitmap LoadDefaultArrow()
    {
        CursorShapeImage? image = null;
        try
        {
            image = Win32Cursors.ReadShape(Win32Cursors.LoadSystemCursor(Win32Cursors.IDC_ARROW));
        }
        catch
        {
        }
        image ??= WindowsCursorBitmaps.FallbackArrow();
        return new CursorBitmap(0, image.Width, image.Height, image.HotspotX, image.HotspotY, image.Bgra);
    }

    private void InitD3D11()
    {
        // VideoSupport 是 DXVA 硬件解码的前提；个别驱动不支持时退回普通设备（此时不能解码，只能清屏）
        var videoResult = D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
            out _device);
        _videoSupport = videoResult.Success;
        if (!_videoSupport)
        {
            _deviceInfo = Tr($"视频设备创建失败 0x{videoResult.Code:X8}", $"Video device creation failed 0x{videoResult.Code:X8}");
            D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_0, FeatureLevel.Level_10_0],
                out _device).CheckError();
        }
        _context = _device!.ImmediateContext;

        // 解码器在自己的线程里用同一设备，必须开启多线程保护
        using (var multithread = _device.QueryInterfaceOrNull<ID3D11Multithread>())
        {
            multithread?.SetMultithreadProtected(true);
        }
        _nv12Sampleable = _videoSupport && WindowsMediaCapabilities.CanSampleNv12(_device);

        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        try
        {
            _deviceInfo = Tr($"显卡={adapter.Description.Description} 特性级别={_device.FeatureLevel} 视频支持={_videoSupport} NV12采样={_nv12Sampleable}", $"GPU={adapter.Description.Description} Feature level={_device.FeatureLevel} Video support={_videoSupport} NV12 sampling={_nv12Sampleable}") +
                          (_deviceInfo is null ? "" : $" {_deviceInfo}");
        }
        catch
        {
        }
        using var factory = adapter.GetParent<IDXGIFactory2>();

        _swapChain = factory.CreateSwapChainForHwnd(_device, _hwnd, new SwapChainDescription1
        {
            Width = (uint)_winW,
            Height = (uint)_winH,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            SwapEffect = SwapEffect.FlipDiscard
        });

        CreateRtv();

        using var vsBytecode = CompileShader("VSMain", "vs_5_0");
        using var psBytecode = CompileShader("PSMain", "ps_5_0");
        using var psCursorBytecode = CompileShader("PSCursor", "ps_5_0");
        _vs = _device.CreateVertexShader(vsBytecode.AsSpan());
        _ps = _device.CreatePixelShader(psBytecode.AsSpan());
        _psCursor = _device.CreatePixelShader(psCursorBytecode.AsSpan());
        _sampler = _device.CreateSamplerState(SamplerDescription.LinearClamp);
        // 预乘 alpha：out = src + dst × (1 − src.a)
        _blendPremultiplied = _device.CreateBlendState(new BlendDescription(Blend.One, Blend.InverseSourceAlpha));
        var rasterizer = new RasterizerDescription(CullMode.None, FillMode.Solid) { ScissorEnable = true };
        _rsScissor = _device.CreateRasterizerState(rasterizer);

        if (_rtv is not null)
        {
            _context.OMSetRenderTargets(_rtv);
            _context.ClearRenderTargetView(_rtv, Background);
            _swapChain.Present(0, PresentFlags.None);
        }
    }

    private void CreateRtv()
    {
        if (_device is null || _swapChain is null) return;
        using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        _rtv = _device.CreateRenderTargetView(backBuffer);
    }

    private void ApplyPendingResizeOnUiThread()
    {
        int w, h;
        bool vis;
        lock (_stateLock)
        {
            w = _pendingW;
            h = _pendingH;
            vis = _pendingVisible;
        }

        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, w, h, SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
        ShowWindowAsync(_hwnd, vis ? 5 : 0);

        bool sizeChanged;
        lock (_renderLock)
        {
            _visible = vis;
            sizeChanged = w != _winW || h != _winH;
            if (sizeChanged)
            {
                _winW = w;
                _winH = h;
                if (_swapChain is not null)
                {
                    _rtv?.Dispose();
                    _rtv = null;
                    try
                    {
                        _swapChain.ResizeBuffers(2, (uint)_winW, (uint)_winH, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
                    }
                    catch
                    {
                    }
                    CreateRtv();
                }
            }

            if (vis)
            {
                DrawFrameLocked();
            }
        }

        if (sizeChanged)
        {
            // 画面缩放比例变了：主控时的 HCURSOR 尺寸随之更新
            ApplyCursorStateOnUiThread();
        }
    }

    /// <summary>
    /// 窗口线程：按最新的远端光标、远控状态与已收到的形状决定显示方式（<see cref="RemoteCursorPolicy.Resolve"/>），
    /// 主控时准备 HCURSOR 并立刻应用（鼠标不动也更新），只看时更新叠加状态并重绘。
    /// </summary>
    private void ApplyCursorStateOnUiThread()
    {
        Interlocked.Exchange(ref _cursorUpdatePosted, 0);
        if (_disposed || _hwnd == IntPtr.Zero) return;

        RemoteCursorDisplay display;
        CursorBitmap? shape;
        bool discard;
        lock (_cursorLock)
        {
            display = RemoteCursorPolicy.Resolve(_cursorConnected, _controlEnabled, _remoteCursor, _remoteShapes.ContainsKey);
            shape = display.ShapeId > 0 && _remoteShapes.TryGetValue(display.ShapeId, out var known) ? known : null;
            discard = _discardCursorHandles;
            _discardCursorHandles = false;
            _publishedDisplay = display;
        }
        _display = display;
        _displayShape = shape;

        if (discard)
        {
            RetireAllCursorHandles();
        }
        if (display.Mode == RemoteCursorMode.System && shape is not null)
        {
            EnsureCursorHandle(shape);
        }
        if (IsPointerOverWindow())
        {
            ApplySystemCursor();
        }
        DestroyRetiredCursorHandles();

        OverlayCursor? overlay = display.Mode == RemoteCursorMode.Overlay && display.Visible
            ? new OverlayCursor(display.X, display.Y, shape)
            : null;
        lock (_renderLock)
        {
            if (overlay != _overlay)
            {
                _overlay = overlay;
                if (_visible && _hasVideoFrame)
                {
                    DrawFrameLocked();
                }
            }
        }
    }

    /// <summary>窗口线程（WM_SETCURSOR 或状态变化后）：设置画面上的系统光标。</summary>
    private void ApplySystemCursor()
    {
        IntPtr cursor = _arrowCursor;
        var display = _display;
        if (display.Mode == RemoteCursorMode.System)
        {
            bool inside = false;
            if (GetCursorPos(out var pt) && ScreenToClient(_hwnd, ref pt))
            {
                inside = CurrentPicture().Contains(pt.X, pt.Y);
            }
            switch (ViewerCursorGeometry.ResolveSystemCursor(display, inside))
            {
                case SystemCursorChoice.Hidden:
                    cursor = IntPtr.Zero;
                    break;
                case SystemCursorChoice.Remote when _displayShape is { } shape:
                {
                    IntPtr handle = EnsureCursorHandle(shape);
                    if (handle != IntPtr.Zero) cursor = handle;
                    break;
                }
            }
        }
        SetCursor(cursor);
        _currentCursor = cursor;
        DestroyRetiredCursorHandles();
    }

    /// <summary>当前画面矩形（窗口线程读取；尺寸字段是 int，偶尔读到新旧混合值也只影响一次判断）。</summary>
    private PictureRect CurrentPicture() => ViewerCursorGeometry.ComputeLetterboxRect(_winW, _winH, _videoW, _videoH);

    private bool IsPointerOverWindow() => GetCursorPos(out var pt) && WindowFromPoint(pt) == _hwnd;

    /// <summary>为形状生成（或复用）当前显示尺寸的 HCURSOR；尺寸或形状变了时生成新的，旧的稍后销毁。失败返回 0。</summary>
    private IntPtr EnsureCursorHandle(CursorBitmap shape)
    {
        var (w, h) = ViewerCursorGeometry.ComputeCursorSize(shape.Width, shape.Height, CurrentPicture(), _videoW);
        if (_cursorHandles.TryGetValue(shape.Key, out var entry) && ReferenceEquals(entry.Source, shape) && entry.Width == w && entry.Height == h)
        {
            return entry.Handle;
        }

        var (hx, hy) = ViewerCursorGeometry.ScaleHotspot(shape.HotspotX, shape.HotspotY, shape.Width, shape.Height, w, h);
        var pixels = w == shape.Width && h == shape.Height ? shape.Bgra : CursorBitmaps.Resize(shape.Bgra, shape.Width, shape.Height, w, h);
        IntPtr handle;
        try
        {
            handle = Win32Cursors.CreateCursor(pixels, w, h, hx, hy);
        }
        catch
        {
            handle = IntPtr.Zero;
        }
        if (handle == IntPtr.Zero) return IntPtr.Zero;

        if (_cursorHandles.TryGetValue(shape.Key, out var old))
        {
            _retiredCursorHandles.Add(old.Handle);
        }
        else
        {
            _cursorHandleOrder.Enqueue(shape.Key);
            while (_cursorHandleOrder.Count > MaxCursorHandles && _cursorHandleOrder.TryDequeue(out long oldest))
            {
                if (_cursorHandles.Remove(oldest, out var evicted)) _retiredCursorHandles.Add(evicted.Handle);
            }
        }
        _cursorHandles[shape.Key] = new CursorHandle(shape, w, h, handle);
        Volatile.Write(ref _cursorHandleCount, _cursorHandles.Count);
        return handle;
    }

    private void RetireAllCursorHandles()
    {
        foreach (var entry in _cursorHandles.Values)
        {
            _retiredCursorHandles.Add(entry.Handle);
        }
        _cursorHandles.Clear();
        _cursorHandleOrder.Clear();
        Volatile.Write(ref _cursorHandleCount, 0);
    }

    /// <summary>销毁不再使用的 HCURSOR；正在显示的先换回箭头再销毁。</summary>
    private void DestroyRetiredCursorHandles()
    {
        if (_retiredCursorHandles.Count == 0) return;
        foreach (var handle in _retiredCursorHandles)
        {
            if (handle == _currentCursor)
            {
                if (IsPointerOverWindow()) SetCursor(_arrowCursor);
                _currentCursor = _arrowCursor;
            }
            Win32Cursors.Destroy(handle);
        }
        _retiredCursorHandles.Clear();
    }

    private void ReleaseD3DLocked()
    {
        ReleaseVideoTexturesLocked();
        ReleaseCursorTextureLocked();
        _rsScissor?.Dispose();
        _rsScissor = null;
        _blendPremultiplied?.Dispose();
        _blendPremultiplied = null;
        _sampler?.Dispose();
        _sampler = null;
        _psCursor?.Dispose();
        _psCursor = null;
        _ps?.Dispose();
        _ps = null;
        _vs?.Dispose();
        _vs = null;
        _rtv?.Dispose();
        _rtv = null;
        _swapChain?.Dispose();
        _swapChain = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
        _videoSupport = false;
        _nv12Sampleable = false;
    }

    private void CleanupOnUiThread()
    {
        lock (_renderLock)
        {
            _overlay = null;
            ReleaseD3DLocked();
        }

        RetireAllCursorHandles();
        DestroyRetiredCursorHandles();

        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
        if (_className is not null)
        {
            UnregisterClassW(_className, GetModuleHandleW(null));
            _className = null;
        }
        PostQuitMessage(0);
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_APP_RESIZE:
                ApplyPendingResizeOnUiThread();
                return IntPtr.Zero;
            case WM_APP_SHUTDOWN:
                CleanupOnUiThread();
                return IntPtr.Zero;
            case WM_APP_CURSOR:
                ApplyCursorStateOnUiThread();
                return IntPtr.Zero;
            case WM_SETCURSOR:
                if (wParam == hWnd && (lParam.ToInt64() & 0xFFFF) == HTCLIENT && !_disposed)
                {
                    ApplySystemCursor();
                    return new IntPtr(1);
                }
                break;
        }

        if (!_disposed)
        {
            if (msg == WM_LBUTTONDBLCLK && !ControlEnabled)
            {
                // 未远控：双击切换独立窗口；远控时双击照常发给对方（见 HandleControlInput）
                Raise(DoubleClicked);
                return IntPtr.Zero;
            }
            if (ControlEnabled && HandleControlInput(hWnd, msg, wParam, lParam, out var result))
            {
                return result;
            }
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    /// <summary>
    /// 远控时把鼠标 / 键盘消息转成远控消息并吞掉（不交给 DefWindowProc，避免滚轮、右键菜单、X 键的应用命令传到宿主窗口）。
    /// 带 CS_DBLCLKS 后快速的第二次按下以 *BUTTONDBLCLK 送达，这里当作普通按下。
    /// </summary>
    private bool HandleControlInput(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        result = IntPtr.Zero;
        switch (msg)
        {
            case WM_MOUSEMOVE:
                EmitMouse(lParam, RemoteMouseFlags.Move, 0);
                return true;
            case WM_LBUTTONDOWN:
            case WM_LBUTTONDBLCLK:
                SetFocus(hWnd);
                EmitMouse(lParam, RemoteMouseFlags.LeftDown, 0);
                return true;
            case WM_LBUTTONUP:
                EmitMouse(lParam, RemoteMouseFlags.LeftUp, 0);
                return true;
            case WM_RBUTTONDOWN:
            case WM_RBUTTONDBLCLK:
                SetFocus(hWnd);
                EmitMouse(lParam, RemoteMouseFlags.RightDown, 0);
                return true;
            case WM_RBUTTONUP:
                EmitMouse(lParam, RemoteMouseFlags.RightUp, 0);
                return true;
            case WM_MBUTTONDOWN:
            case WM_MBUTTONDBLCLK:
                SetFocus(hWnd);
                EmitMouse(lParam, RemoteMouseFlags.MiddleDown, 0);
                return true;
            case WM_MBUTTONUP:
                EmitMouse(lParam, RemoteMouseFlags.MiddleUp, 0);
                return true;
            case WM_XBUTTONDOWN:
            case WM_XBUTTONDBLCLK:
            case WM_XBUTTONUP:
            {
                int button = (int)((wParam.ToInt64() >> 16) & 0xFFFF); // XBUTTON1 = 1，XBUTTON2 = 2
                if (button is RemoteMouseFlags.XButton1 or RemoteMouseFlags.XButton2)
                {
                    if (msg != WM_XBUTTONUP) SetFocus(hWnd);
                    EmitMouse(lParam, msg == WM_XBUTTONUP ? RemoteMouseFlags.XUp : RemoteMouseFlags.XDown, button);
                }
                result = new IntPtr(1); // X 键消息处理后应返回 TRUE
                return true;
            }
            case WM_MOUSEWHEEL:
            case WM_MOUSEHWHEEL:
            {
                // 滚轮消息的 lParam 是屏幕坐标
                int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                var pt = new POINT { X = (short)(lParam.ToInt64() & 0xFFFF), Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF) };
                ScreenToClient(hWnd, ref pt);
                EmitMouseAt(pt.X, pt.Y, msg == WM_MOUSEWHEEL ? RemoteMouseFlags.Wheel : RemoteMouseFlags.HWheel, delta);
                return true;
            }
            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
            case WM_KEYUP:
            case WM_SYSKEYUP:
            {
                bool isUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;
                int vk = wParam.ToInt32();
                if (!isUp && vk == 0x1B && (GetKeyState(0x11) < 0) && (GetKeyState(0x12) < 0))
                {
                    Raise(ControlEscapePressed);
                    return true;
                }
                long lp = lParam.ToInt64();
                ushort scan = (ushort)((lp >> 16) & 0xFF);
                bool ext = ((lp >> 24) & 1) != 0;
                try
                {
                    KeyEvent?.Invoke(scan, ext, isUp);
                }
                catch
                {
                }
                return true;
            }
        }
        return false;
    }

    private void EmitMouse(IntPtr lParam, uint flags, int data)
    {
        long lp = lParam.ToInt64();
        EmitMouseAt((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF), flags, data);
    }

    private void EmitMouseAt(int px, int py, uint flags, int data)
    {
        var (nx, ny) = ViewerCursorGeometry.ToPicture(CurrentPicture(), px, py, clamp: false);
        try
        {
            MouseEvent?.Invoke(nx, ny, flags, data);
        }
        catch
        {
        }
    }

    /// <summary>在窗口过程里触发事件：异常不得穿过原生回调边界。</summary>
    private static void Raise(Action? handler)
    {
        try
        {
            handler?.Invoke();
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hwnd != IntPtr.Zero)
        {
            PostMessageW(_hwnd, WM_APP_SHUTDOWN, IntPtr.Zero, IntPtr.Zero);
            _uiThread.Join(1000);
        }
    }

    /// <summary>光标位图（BGRA 非预乘；Key 为 shape_id，0 为本机默认箭头）。按引用区分同一 id 的新旧形状。</summary>
    private sealed class CursorBitmap(long key, int width, int height, int hotspotX, int hotspotY, byte[] bgra)
    {
        public long Key { get; } = key;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public int HotspotX { get; } = hotspotX;
        public int HotspotY { get; } = hotspotY;
        public byte[] Bgra { get; } = bgra;
    }

    /// <summary>要叠加绘制的光标：画面内坐标 + 形状（null = 本机默认箭头）。</summary>
    private readonly record struct OverlayCursor(double X, double Y, CursorBitmap? Shape);

    private readonly record struct CursorHandle(CursorBitmap Source, int Width, int Height, IntPtr Handle);

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(int dwEx, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern short GetKeyState(int nVirtKey);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int nExitCode);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG lpMsg);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SetCursor(IntPtr hCursor);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? mod);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int ptX; public int ptY; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WNDCLASSEXW { public int cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra; public int cbWndExtra; public IntPtr hInstance; public IntPtr hIcon; public IntPtr hCursor; public IntPtr hbrBackground; public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm; }
}
