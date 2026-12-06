using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Native;

/// <summary>
/// shared_texture 模式是否可用：主窗口显示后取合成器的 GPU 互操作，确认能导入 D3D11 全局共享句柄纹理并用 keyed mutex 同步
/// （Windows 上 Avalonia 默认的 ANGLE / D3D11 渲染支持）。设置环境变量 <c>EASYTIER_VIEWPORT_SHARED_TEXTURE=0</c> 可强制关闭。
/// </summary>
internal static class SharedTextureSupport
{
    private static Compositor? s_compositor;
    private static ICompositionGpuInterop? s_interop;

    /// <summary>可以向插件提供 shared_texture 模式。</summary>
    public static bool IsAvailable => Interop is not null;

    /// <summary>合成器（Win32 上所有窗口共用一个，弹出到独立窗口后仍有效）。</summary>
    public static Compositor? Compositor => IsAvailable ? s_compositor : null;

    public static ICompositionGpuInterop? Interop => s_interop is { IsLost: false } interop ? interop : null;

    /// <summary>渲染所用显卡的 LUID（低 32 位 + 高 32 位），插件据此在同一块显卡上创建 D3D11 设备；取不到时为 null。</summary>
    public static long? AdapterLuid => Interop?.DeviceLuid is { Length: 8 } luid ? BitConverter.ToInt64(luid, 0) : null;

    /// <summary>探测结果说明（写日志用）。</summary>
    public static string Diagnostics { get; private set; } = "未探测";

    /// <summary>主窗口打开后调用一次（UI 线程）。</summary>
    public static async Task ProbeAsync(Visual root)
    {
        if (!OperatingSystem.IsWindows())
        {
            Diagnostics = "非 Windows";
            return;
        }
        if (Environment.GetEnvironmentVariable("EASYTIER_VIEWPORT_SHARED_TEXTURE") == "0")
        {
            Diagnostics = "已被环境变量关闭";
            return;
        }
        try
        {
            if (ElementComposition.GetElementVisual(root)?.Compositor is not { } compositor)
            {
                Diagnostics = "没有合成器";
                return;
            }
            var interop = await compositor.TryGetCompositionGpuInterop();
            if (interop is null)
            {
                Diagnostics = "渲染后端不支持 GPU 互操作";
                return;
            }
            const string handleType = KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle;
            bool handles = interop.SupportedImageHandleTypes.Contains(handleType);
            var sync = handles ? interop.GetSynchronizationCapabilities(handleType) : default;
            bool keyedMutex = sync.HasFlag(CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex);
            Diagnostics = $"图像句柄=[{string.Join(",", interop.SupportedImageHandleTypes)}] 同步={sync} LUID={(interop.DeviceLuid is { } l ? Convert.ToHexString(l) : "无")}";
            if (handles && keyedMutex)
            {
                s_compositor = compositor;
                s_interop = interop;
            }
        }
        catch (Exception ex)
        {
            Diagnostics = $"探测失败：{ex.GetType().Name} {ex.Message}";
        }
    }

    /// <summary>测试用：清除探测结果。</summary>
    internal static void ResetForTests()
    {
        s_compositor = null;
        s_interop = null;
        Diagnostics = "未探测";
    }
}

/// <summary>
/// shared_texture 模式的画面层：导入插件创建的 D3D11 共享纹理（B8G8R8A8，带 keyed mutex），用合成器的表面视觉零拷贝显示，
/// 按比例居中、黑底。同步约定：插件 AcquireSync(0) → 写入 → ReleaseSync(1) → 发 ui.viewportFrame；宿主 AcquireSync(1) → 复制 → ReleaseSync(0)。
/// 每条帧通知对应一次宿主取用（同一时刻最多一帧待取），否则插件拿不到 key 0、宿主会一直等 key 1。
/// 光标、输入与“等待画面...”由叠在上面的 <see cref="SharedMemoryViewportControl"/>（externalFrames）负责。
/// </summary>
internal sealed class SharedTextureViewportView : Control
{
    private readonly object _lock = new();
    // 以下字段在 _lock 下读写（任意线程写入帧通知）
    private bool _pending;
    private long _textureId = -1;
    private int _scheduled;

    // 以下字段只在 UI 线程访问
    private CompositionSurfaceVisual? _visual;
    private CompositionDrawingSurface? _surface;
    private ICompositionImportedGpuImage? _image;
    private PixelSize _imageSize;
    private int _generation;
    private bool _inFlight;
    // 登记请求的先后：导入较慢的旧纹理不能覆盖已经换上的新纹理
    private long _attachRequests;
    private long _appliedAttach;
    private bool _childSet;

    public SharedTextureViewportView()
    {
        ClipToBounds = true;
        IsHitTestVisible = false;
    }

    /// <summary>首帧已显示（每次换纹理后重新计算）。</summary>
    public bool HasFrame { get; private set; }

    /// <summary>当前纹理的像素尺寸；没有纹理时为 null。</summary>
    public PixelSize? TextureSize => _image is null ? null : _imageSize;

    /// <summary>已完成的取用次数（诊断 / 测试用）。</summary>
    public long FramesShown { get; private set; }

    public override void Render(DrawingContext context) => context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));

    /// <summary>
    /// 导入插件登记的纹理（UI 线程），替换旧纹理；导入失败时抛出异常（插件收到错误响应）。
    /// <paramref name="textureId"/> 由插件指定，帧通知带同一个 id，旧纹理迟到的通知据此忽略。
    /// 返回 false 表示更晚的登记已先完成、这张纹理被丢弃。
    /// </summary>
    public async Task<bool> AttachAsync(long textureId, long handle, int width, int height)
    {
        Dispatcher.UIThread.VerifyAccess();
        var interop = SharedTextureSupport.Interop ?? throw new NotSupportedException(Tr("主程序当前的渲染方式不支持共享纹理画面。", "The app's current renderer doesn't support shared texture video."));
        if (handle == 0 || width <= 0 || height <= 0)
        {
            throw new ArgumentException(Tr("共享纹理参数无效。", "Invalid shared texture parameters."));
        }
        long request = ++_attachRequests;
        var image = interop.ImportImage(
            new PlatformHandle(new IntPtr(handle), KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle),
            new PlatformGraphicsExternalImageProperties
            {
                Width = width,
                Height = height,
                Format = PlatformGraphicsExternalImageFormat.B8G8R8A8UNorm,
                // D3D 纹理第一行在上；缺省按 OpenGL（第一行在下）处理会上下颠倒
                TopLeftOrigin = true
            });
        try
        {
            await image.ImportCompleted;
            if (image.IsLost) throw new InvalidOperationException(Tr("共享纹理导入后不可用。", "The shared texture is unusable after import."));
        }
        catch (Exception ex)
        {
            _ = image.DisposeAsync();
            throw new InvalidOperationException(Tr($"无法导入共享纹理：{ex.Message}", $"Can't import the shared texture: {ex.Message}"), ex);
        }

        if (request < _appliedAttach)
        {
            // 更晚的登记已经先导入完成：这张纹理已过时
            _ = image.DisposeAsync();
            return false;
        }
        _appliedAttach = request;
        ReleaseImage();
        _image = image;
        _imageSize = new PixelSize(width, height);
        _generation++;
        _inFlight = false;
        HasFrame = false;
        lock (_lock)
        {
            _pending = false;
            _textureId = textureId;
        }
        EnsureVisual();
        UpdateVisualLayout();
        return true;
    }

    /// <summary>插件写好了一帧（任意线程）。id 不是当前纹理的通知忽略；待取的帧最多一帧。</summary>
    public void NotifyFrame(long textureId)
    {
        lock (_lock)
        {
            if (textureId != _textureId) return;
            _pending = true;
        }
        if (Interlocked.Exchange(ref _scheduled, 1) == 0)
        {
            Dispatcher.UIThread.Post(Pump, DispatcherPriority.Render);
        }
    }

    /// <summary>插件已停止（UI 线程）：释放纹理，回到黑底。</summary>
    public void Detach()
    {
        Dispatcher.UIThread.VerifyAccess();
        ReleaseImage();
        _generation++;
        _inFlight = false;
        HasFrame = false;
        lock (_lock)
        {
            _pending = false;
            _textureId = -1;
        }
        if (_visual is not null) _visual.Visible = false;
    }

    private void Pump()
    {
        Interlocked.Exchange(ref _scheduled, 0);
        if (_inFlight || _image is not { } image || _surface is not { } surface) return;
        lock (_lock)
        {
            if (!_pending) return;
            _pending = false;
        }

        _inFlight = true;
        int generation = _generation;
        Task task;
        try
        {
            task = surface.UpdateWithKeyedMutexAsync(image, 1, 0);
        }
        catch
        {
            _inFlight = false;
            return;
        }
        task.ContinueWith(
            t => Dispatcher.UIThread.Post(() => OnUpdated(generation, t.IsCompletedSuccessfully)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void OnUpdated(int generation, bool success)
    {
        if (generation != _generation) return;
        _inFlight = false;
        if (success)
        {
            FramesShown++;
            if (!HasFrame)
            {
                HasFrame = true;
                if (_visual is not null) _visual.Visible = true;
            }
        }
        Pump();
    }

    private void EnsureVisual()
    {
        if (_visual is null)
        {
            var compositor = SharedTextureSupport.Compositor ?? ElementComposition.GetElementVisual(this)?.Compositor;
            if (compositor is null) return;
            _surface = compositor.CreateDrawingSurface();
            _visual = compositor.CreateSurfaceVisual();
            _visual.Surface = _surface;
            _visual.Visible = HasFrame;
        }
        if (!_childSet)
        {
            ElementComposition.SetElementChildVisual(this, _visual);
            _childSet = true;
        }
    }

    private void UpdateVisualLayout()
    {
        if (_visual is null) return;
        if (_image is null)
        {
            _visual.Visible = false;
            return;
        }
        var rect = ViewportGeometry.FitImage(Bounds.Size, _imageSize.Width, _imageSize.Height);
        _visual.Offset = new Avalonia.Vector3D(rect.X, rect.Y, 0);
        _visual.Size = new Vector(Math.Max(0, rect.Width), Math.Max(0, rect.Height));
    }

    private void ReleaseImage()
    {
        var old = _image;
        _image = null;
        if (old is not null)
        {
            _ = old.DisposeAsync().AsTask().ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_image is not null) EnsureVisual();
        UpdateVisualLayout();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateVisualLayout();
    }

    /// <summary>控制器释放时调用（UI 线程）。</summary>
    public void Close()
    {
        Detach();
        if (_childSet)
        {
            ElementComposition.SetElementChildVisual(this, null);
            _childSet = false;
        }
        _surface?.Dispose();
        _surface = null;
        _visual = null;
    }
}
