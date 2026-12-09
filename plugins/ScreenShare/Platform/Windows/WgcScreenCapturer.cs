using System.Runtime.InteropServices;
using static EasyTierExt.Contracts.Localization.Lang;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace ScreenShare.Platform.Windows;

public sealed class WgcScreenCapturer : IScreenCapturer
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDirect3DDevice _winrtDevice;
    private readonly GraphicsCaptureItem _item;
    private readonly Direct3D11CaptureFramePool _framePool;
    private readonly GraphicsCaptureSession _session;
    private readonly IntPtr _targetWindowHwnd;
    private ID3D11Texture2D _copyTexture;
    private bool _hasFrame;
    private int _poolWidth, _poolHeight;
    private volatile bool _targetClosed;
    private bool _disposed;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool IsTargetClosed => _targetClosed || (_targetWindowHwnd != IntPtr.Zero && !WindowEnumerator.IsValidWindow(_targetWindowHwnd));

    public WgcScreenCapturer(ID3D11Device device, IntPtr targetWindowHwnd = default, IntPtr targetMonitorHandle = default)
    {
        _device = device;
        _context = device.ImmediateContext;
        _targetWindowHwnd = targetWindowHwnd;

        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        int hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out IntPtr pInspectable);
        Marshal.ThrowExceptionForHR(hr);
        _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(pInspectable);
        Marshal.Release(pInspectable);

        var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        Guid itemGuid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        IntPtr pItem;
        if (targetWindowHwnd != IntPtr.Zero)
        {
            if (!WindowEnumerator.IsValidWindow(targetWindowHwnd))
            {
                throw new InvalidOperationException(Tr("目标窗口不存在或已关闭。", "The target window does not exist or has been closed."));
            }
            pItem = interop.CreateForWindow(targetWindowHwnd, ref itemGuid);
        }
        else
        {
            IntPtr hMonitor = targetMonitorHandle != IntPtr.Zero && WindowEnumerator.IsValidMonitor(targetMonitorHandle)
                ? targetMonitorHandle
                : MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY);
            pItem = interop.CreateForMonitor(hMonitor, ref itemGuid);
        }

        _item = MarshalInspectable<GraphicsCaptureItem>.FromAbi(pItem);
        Marshal.Release(pItem);
        _item.Closed += (_, _) => _targetClosed = true;

        Width = Math.Max(2, _item.Size.Width);
        Height = Math.Max(2, _item.Size.Height);

        _copyTexture = CreateCopyTexture(Width, Height);

        _poolWidth = Width;
        _poolHeight = Height;
        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winrtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            _item.Size);
        _session = _framePool.CreateCaptureSession(_item);
        // 采集画面不含光标：光标位置与形状由 WindowsCursorSource 单独发送（观看端主控时用本机光标、只看时叠加绘制）。
        // 该属性需要 Windows 10 2004+；更早的系统上设置失败时保持系统默认（画面里会带光标）。
        try
        {
            _session.IsCursorCaptureEnabled = false;
        }
        catch
        {
        }
        _session.StartCapture();
    }

    private ID3D11Texture2D CreateCopyTexture(int width, int height) =>
        _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource
        });

    public bool TryAcquireFrame(out ID3D11Texture2D? gpuTexture)
    {
        gpuTexture = _copyTexture;
        if (_disposed || IsTargetClosed) return false;

        using var frame = _framePool.TryGetNextFrame();
        if (frame is null)
        {
            return _hasFrame;
        }

        var contentSize = frame.ContentSize;
        if (_targetWindowHwnd != IntPtr.Zero && (contentSize.Width < 2 || contentSize.Height < 2)) return false;
        if (contentSize.Width >= 2 && contentSize.Height >= 2 &&
            (contentSize.Width != _poolWidth || contentSize.Height != _poolHeight))
        {
            _framePool.Recreate(
                _winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                contentSize);
            _poolWidth = contentSize.Width;
            _poolHeight = contentSize.Height;
            if (_targetWindowHwnd != IntPtr.Zero)
            {
                _hasFrame = false;
                return false; // Resize frame from the previous pool can be clipped or padded.
            }
        }

        var access = frame.Surface.As<IDirect3DDxgiInterfaceAccess>();
        Guid texGuid = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");
        IntPtr pTex = access.GetInterface(ref texGuid);
        using var srcTex = new ID3D11Texture2D(pTex);

        var desc = srcTex.Description;
        int texW = (int)desc.Width;
        int texH = (int)desc.Height;
        if (_targetWindowHwnd != IntPtr.Zero && (texW != contentSize.Width || texH != contentSize.Height)) return false;
        if (texW >= 2 && texH >= 2 && (texW != Width || texH != Height))
        {
            _copyTexture.Dispose();
            Width = texW;
            Height = texH;
            _copyTexture = CreateCopyTexture(texW, texH);
            gpuTexture = _copyTexture;
        }

        _context.CopyResource(_copyTexture, srcTex);
        _hasFrame = true;
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _session.Dispose(); } catch { }
        try { _framePool.Dispose(); } catch { }
        _copyTexture.Dispose();
        (_winrtDevice as IDisposable)?.Dispose();
    }

    private const uint MONITOR_DEFAULTTOPRIMARY = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", SetLastError = false)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        IntPtr CreateForWindow(IntPtr window, [In] ref Guid iid);
        IntPtr CreateForMonitor(IntPtr monitor, [In] ref Guid iid);
    }

    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        IntPtr GetInterface([In] ref Guid iid);
    }
}
