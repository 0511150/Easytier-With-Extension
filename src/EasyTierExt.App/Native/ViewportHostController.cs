using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.Contracts.Ipc;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.App.Native;

/// <summary>viewport 嵌入方式。</summary>
internal enum ViewportHostMode
{
    /// <summary>Windows：宿主为每个槽位创建原生子窗口，插件把自己的窗口 SetParent 进来。</summary>
    Hwnd,

    /// <summary>Linux / macOS：插件把帧写入共享内存，宿主在控件里绘制并转发键鼠输入。</summary>
    SharedMemory,

    /// <summary>Windows（插件请求、渲染后端支持时）：插件把帧写入 D3D11 共享纹理，宿主零拷贝显示并转发键鼠输入。</summary>
    SharedTexture
}

/// <summary>
/// 插件 viewport 槽位管理。Windows：为每个 (plugin, menu) 创建原生子窗口（HWND 模式）并跟随占位控件定位；
/// Linux / macOS：shared_memory 模式，读取插件写入的共享内存帧并在控件内绘制，同时把键鼠输入转发给插件。
/// 每个槽位在页面上是一个固定的包装控件（<see cref="ViewportSlotHost"/>）；画面可以弹出到独立窗口
/// （<see cref="ViewportPopoutWindow"/>），弹出期间包装控件显示占位卡片。
/// </summary>
public sealed class ViewportHostController : IDisposable
{
    internal static string NoViewportMessage => Tr("该菜单没有可弹出的画面。", "This menu has no video to pop out.");
    internal static string ExitingMessage => Tr("主程序正在退出，无法弹出独立窗口。", "The app is quitting, so the window can't be popped out.");

    private static readonly string[] HostFeatures = [ViewportFeatures.Popout, ViewportFeatures.Cursor];

    private readonly Window _window;
    private readonly Func<string, EventViewportChangedParams, Task> _notifyPlugin;
    private readonly Func<string, EventViewportPopoutChangedParams, Task>? _notifyPopout;
    private readonly ViewportInputQueue? _inputQueue;
    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    // 以下字段只在界面线程访问
    private string? _activeKey;
    /// <summary>页面已分离到独立窗口（PluginPageWindow）的槽位：不受主窗口切换页面影响，始终跟随所在窗口显示。</summary>
    private readonly HashSet<string> _detachedKeys = new(StringComparer.Ordinal);
    private volatile bool _disposed;

    public ViewportHostController(
        Window window,
        Func<string, EventViewportChangedParams, Task> notifyPlugin,
        Func<string, EventViewportInputParams, Task>? sendInput = null,
        Func<string, EventViewportPopoutChangedParams, Task>? notifyPopout = null)
        : this(window, notifyPlugin, sendInput, OperatingSystem.IsWindows() ? ViewportHostMode.Hwnd : ViewportHostMode.SharedMemory, notifyPopout)
    {
    }

    /// <summary>指定嵌入方式（测试用：在 Windows 上验证 shared_memory 路径）。</summary>
    internal ViewportHostController(
        Window window,
        Func<string, EventViewportChangedParams, Task> notifyPlugin,
        Func<string, EventViewportInputParams, Task>? sendInput,
        ViewportHostMode mode,
        Func<string, EventViewportPopoutChangedParams, Task>? notifyPopout = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(notifyPlugin);
        _window = window;
        _notifyPlugin = notifyPlugin;
        _notifyPopout = notifyPopout;
        Mode = mode;
        if (sendInput is not null)
        {
            _inputQueue = new ViewportInputQueue(sendInput);
        }
        _window.ScalingChanged += OnWindowScalingChanged;
    }

    /// <summary>平台默认的嵌入方式（插件没有指定 modes 时使用）。</summary>
    internal ViewportHostMode Mode { get; }

    /// <summary>shared_texture 是否可用（测试可替换）。</summary>
    internal Func<bool> SharedTextureAvailable { get; set; } = () => SharedTextureSupport.IsAvailable;

    /// <summary>
    /// 按插件给出的方式（按偏好排序）选本机支持的第一个：hwnd 只在 Windows；shared_texture 只在 Windows 且渲染后端支持；
    /// shared_memory 各平台都支持。没有给出或都不支持时用平台默认。
    /// </summary>
    internal ViewportHostMode ResolveMode(IReadOnlyList<string>? modes)
    {
        if (modes is null) return Mode;
        foreach (var mode in modes)
        {
            switch (mode)
            {
                case ViewportModes.Hwnd when Mode == ViewportHostMode.Hwnd:
                    return ViewportHostMode.Hwnd;
                case ViewportModes.SharedTexture when Mode == ViewportHostMode.Hwnd && SharedTextureAvailable():
                    return ViewportHostMode.SharedTexture;
                case ViewportModes.SharedMemory:
                    return ViewportHostMode.SharedMemory;
            }
        }
        return Mode;
    }

    /// <summary>槽位换用了另一种嵌入方式（界面线程；参数为插件 id、菜单 id）。</summary>
    internal event Action<string, string>? SlotModeChanged;

    /// <summary>槽位当前的嵌入方式。</summary>
    internal ViewportHostMode? GetSlotMode(string pluginId, string menuId) =>
        _slots.TryGetValue(MakeKey(pluginId, menuId), out var slot) ? slot.Mode : null;

    /// <summary>ui.getViewportHost：返回槽位信息（Windows 为 HWND，其他平台 mode = shared_memory）与宿主能力。</summary>
    public UiGetViewportHostResult GetOrCreateHost(string pluginId, string menuId) => GetOrCreateHost(pluginId, menuId, null);

    /// <summary>ui.getViewportHost（界面线程）：按插件能用的方式选定嵌入方式（与槽位当前方式不同时换用），返回槽位信息与宿主能力。</summary>
    public UiGetViewportHostResult GetOrCreateHost(string pluginId, string menuId, IReadOnlyList<string>? modes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var slot = GetOrAddSlot(pluginId, menuId);
        SwitchMode(slot, ResolveMode(modes));

        if (slot.Mode == ViewportHostMode.SharedTexture)
        {
            return new UiGetViewportHostResult
            {
                Hwnd = 0,
                Width = Math.Max(1, slot.Width),
                Height = Math.Max(1, slot.Height),
                Mode = ViewportModes.SharedTexture,
                Features = [.. HostFeatures],
                AdapterLuid = SharedTextureSupport.AdapterLuid
            };
        }

        if (slot.Mode == ViewportHostMode.Hwnd)
        {
            EnsureNativeWindow(slot);
            return new UiGetViewportHostResult
            {
                Hwnd = slot.Hwnd.ToInt64(),
                Width = Math.Max(1, slot.Width),
                Height = Math.Max(1, slot.Height),
                Mode = ViewportModes.Hwnd,
                Features = [.. HostFeatures]
            };
        }

        return new UiGetViewportHostResult
        {
            Hwnd = 0,
            Width = Math.Max(1, slot.Width),
            Height = Math.Max(1, slot.Height),
            Mode = ViewportModes.SharedMemory,
            Features = [.. HostFeatures]
        };
    }

    /// <summary>
    /// 为插件页面取得槽位的包装控件（渲染器把它放进布局；同一槽位始终返回同一个实例）。
    /// 同一时刻只有最近创建的未弹出槽位可见；已弹出到独立窗口的槽位不受影响。
    /// </summary>
    public Control CreateViewportElement(string pluginId, string menuId)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_disposed)
        {
            // 程序正在退出：给一个不关联任何槽位的空占位，避免渲染流程抛异常
            return new HwndViewportPlaceholder(pluginId, menuId);
        }

        var slot = GetOrAddSlot(pluginId, menuId);
        var host = EnsureHost(slot);
        ReleaseFromPreviousLayout(slot, host);
        if (!_detachedKeys.Contains(slot.Key))
        {
            // 主窗口的页面：同一时刻只显示这一个槽位（分离窗口里的槽位不受影响）
            _activeKey = slot.Key;
            HideAllExcept(slot.Key);
        }
        UpdateSlot(slot);
        return host;
    }

    /// <summary>
    /// 插件页面分离到独立窗口 / 收回（界面线程）。分离后该槽位不再随主窗口切换页面而隐藏；
    /// 收回（窗口关闭前调用）时 HWND 模式先把槽位子窗口挂回主窗口并隐藏，避免随页面窗口销毁而连带销毁插件的画面窗口。
    /// </summary>
    public void SetPageDetached(string pluginId, string menuId, bool detached)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_disposed)
        {
            return;
        }
        var key = MakeKey(pluginId ?? string.Empty, menuId ?? string.Empty);
        if (detached)
        {
            _detachedKeys.Add(key);
            if (_activeKey == key)
            {
                _activeKey = null;
            }
            return;
        }
        if (!_detachedKeys.Remove(key) || !_slots.TryGetValue(key, out var slot) || slot.Popout is not null)
        {
            return;
        }
        HideNative(slot);
        if (slot.Hwnd != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            var main = GetParentHwnd();
            if (main != IntPtr.Zero && main != slot.ParentHwnd && Win32Interop.Reparent(slot.Hwnd, main))
            {
                slot.ParentHwnd = main;
            }
        }
        SetHidden(slot);
    }

    /// <summary>页面是否已分离到独立窗口。</summary>
    public bool IsPageDetached(string pluginId, string menuId) => _detachedKeys.Contains(MakeKey(pluginId, menuId));

    /// <summary>按画面元素当前的位置与缩放重新定位槽位（所在窗口缩放比例变化时）。</summary>
    public void RefreshSlot(string pluginId, string menuId)
    {
        if (!_disposed && _slots.TryGetValue(MakeKey(pluginId, menuId), out var slot))
        {
            UpdateSlot(slot);
        }
    }

    /// <summary>
    /// 画面区域显示居中提示时暂时隐藏原生画面（HWND 模式的子窗口盖在界面之上，不隐藏就挡住提示；画面还没出来时它是透明的）。
    /// 只影响原生窗口的显示，不通知插件：插件照常解码与绘制，取消提示后立即可见。
    /// </summary>
    public void SetNativeSuppressed(string pluginId, string menuId, bool suppressed)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_disposed || !_slots.TryGetValue(MakeKey(pluginId, menuId), out var slot) || slot.NativeSuppressed == suppressed)
        {
            return;
        }
        slot.NativeSuppressed = suppressed;
        if (suppressed)
        {
            HideNative(slot);
        }
        else
        {
            UpdateSlot(slot);
        }
    }

    /// <summary>原生画面是否因居中提示而隐藏（测试用）。</summary>
    internal bool IsNativeSuppressed(string pluginId, string menuId) =>
        _slots.TryGetValue(MakeKey(pluginId, menuId), out var slot) && slot.NativeSuppressed;

    /// <summary>离开插件页面时隐藏全部未弹出的槽位并通知插件 visible = false（独立窗口里的画面继续显示）。</summary>
    public void HideAll()
    {
        if (_disposed)
        {
            return;
        }
        _activeKey = null;
        HideAllExcept(null);
    }

    /// <summary>ui.attachViewportSurface：打开插件登记的共享内存帧文件。文件无效时抛出异常（插件收到错误响应）。</summary>
    public Task AttachSurfaceAsync(string pluginId, string menuId, string path)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return Dispatcher.UIThread.InvokeAsync(() => AttachSurfaceCore(pluginId, menuId, path)).GetTask();
        }
        try
        {
            AttachSurfaceCore(pluginId, menuId, path);
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }
    }

    /// <summary>ui.attachViewportTexture（任意线程）：导入插件登记的共享纹理，导入完成后返回；失败时抛出异常（插件收到错误响应）。</summary>
    public Task AttachTextureAsync(string pluginId, UiAttachViewportTextureParams texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return Dispatcher.UIThread.InvokeAsync(() => AttachTextureCoreAsync(pluginId, texture));
        }
        return AttachTextureCoreAsync(pluginId, texture);
    }

    private async Task AttachTextureCoreAsync(string pluginId, UiAttachViewportTextureParams texture)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var slot = GetOrAddSlot(pluginId, texture.MenuId);
        if (slot.Mode != ViewportHostMode.SharedTexture)
        {
            throw new NotSupportedException(Tr("该 viewport 不是 shared_texture 模式（请先用 ui.getViewportHost 请求该模式）。", "This viewport is not in shared_texture mode (request it with ui.getViewportHost first)."));
        }
        EnsureElement(slot);
        var view = slot.TextureView ?? throw new InvalidOperationException(NoViewportMessage);
        bool applied = await view.AttachAsync(texture.TextureId, texture.Handle, texture.Width, texture.Height);
        if (!applied || !ReferenceEquals(slot.TextureView, view))
        {
            // 更晚的登记已先完成，或导入期间槽位换了方式
            return;
        }
        // 与 attachViewportSurface 一样：清空光标形状缓存，按新尺寸计算光标与输入坐标
        slot.Surface?.SetExternalFrame(new PixelSize(texture.Width, texture.Height));
    }

    /// <summary>ui.viewportFrame：插件写好一帧。可在任意线程调用。</summary>
    public void OnFrame(string pluginId, string menuId, UiViewportFrameParams frame)
    {
        if (_disposed || frame is null)
        {
            return;
        }
        if (!_slots.TryGetValue(MakeKey(pluginId, menuId), out var slot))
        {
            return;
        }
        if (slot.TextureView is { } view)
        {
            view.NotifyFrame(frame.TextureId);
        }
        else if (slot.Surface is { } surface)
        {
            surface.NotifyFrame(frame.Slot, frame.Seq);
        }
    }

    /// <summary>ui.viewportCursor：插件更新光标（只对 shared_memory / shared_texture 模式生效，hwnd 模式忽略）。可在任意线程调用。</summary>
    public void OnCursor(string pluginId, UiViewportCursorParams cursor)
    {
        if (_disposed || cursor is null)
        {
            return;
        }
        if (_slots.TryGetValue(MakeKey(pluginId, cursor.MenuId), out var slot) && slot.Surface is { } surface)
        {
            surface.EnqueueCursor(cursor);
        }
    }

    /// <summary>ui.setViewportPopout（任意线程）：切到界面线程执行 <see cref="SetPopout"/>。</summary>
    public Task<bool> SetPopoutAsync(string pluginId, string menuId, bool poppedOut, string? title)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return Dispatcher.UIThread.InvokeAsync(() => SetPopout(pluginId, menuId, poppedOut, title)).GetTask();
        }
        try
        {
            return Task.FromResult(SetPopout(pluginId, menuId, poppedOut, title));
        }
        catch (Exception ex)
        {
            return Task.FromException<bool>(ex);
        }
    }

    /// <summary>
    /// ui.setViewportPopout（界面线程）：弹出到独立窗口或收回到页面，返回处理后的实际状态。重复请求幂等
    /// （已弹出时再次弹出只更新标题并激活窗口）。每次状态变化都会通知插件 event.viewportPopoutChanged。
    /// 该菜单还没有 viewport 槽位（插件既没有取过槽位、页面也没有显示过画面）时抛出异常。
    /// </summary>
    public bool SetPopout(string pluginId, string menuId, bool poppedOut, string? title)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_disposed)
        {
            return poppedOut ? throw new InvalidOperationException(ExitingMessage) : false;
        }
        if (!_slots.TryGetValue(MakeKey(pluginId ?? string.Empty, menuId ?? string.Empty), out var slot))
        {
            return poppedOut ? throw new InvalidOperationException(NoViewportMessage) : false;
        }

        if (poppedOut)
        {
            PopOut(slot, title);
            return true;
        }
        RestoreFromPopout(slot, notify: true, closeWindow: true);
        return false;
    }

    /// <summary>
    /// 插件已停止或退出（界面线程）：关闭它的全部独立窗口（不通知插件），释放共享内存帧文件的映射与画面位图、把光标恢复为默认
    /// （槽位保留，插件重新启动后照常登记新的帧文件）。
    /// </summary>
    public void OnPluginStopped(string pluginId)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_disposed || string.IsNullOrEmpty(pluginId))
        {
            return;
        }
        foreach (var slot in _slots.Values)
        {
            if (!string.Equals(slot.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            RestoreFromPopout(slot, notify: false, closeWindow: true);
            slot.Surface?.DetachSurface();
            slot.TextureView?.Detach();
        }
    }

    /// <summary>槽位当前的共享内存画面控件（测试用）。</summary>
    internal SharedMemoryViewportControl? GetSurfaceControl(string pluginId, string menuId) =>
        _slots.TryGetValue(MakeKey(pluginId, menuId), out var slot) ? slot.Surface : null;

    /// <summary>槽位当前的独立窗口（测试用）。</summary>
    internal ViewportPopoutWindow? GetPopoutWindow(string pluginId, string menuId) =>
        _slots.TryGetValue(MakeKey(pluginId, menuId), out var slot) ? slot.Popout : null;

    /// <summary>槽位当前的真实画面元素（测试用）。</summary>
    internal Control? GetElement(string pluginId, string menuId) =>
        _slots.TryGetValue(MakeKey(pluginId, menuId), out var slot) ? slot.Element : null;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _inputQueue?.Dispose();

        if (Dispatcher.UIThread.CheckAccess())
        {
            ReleaseAll();
        }
        else
        {
            // 子窗口只能由创建它的界面线程销毁，位图、控件与独立窗口也属于界面线程
            Dispatcher.UIThread.Post(ReleaseAll);
        }
    }

    private void ReleaseAll()
    {
        _window.ScalingChanged -= OnWindowScalingChanged;
        _activeKey = null;
        foreach (var slot in _slots.Values)
        {
            var popout = DetachPopout(slot);
            popout?.TakeElement();

            if (slot.Element is { } element && slot.Subscribed)
            {
                element.LayoutUpdated -= slot.LayoutHandler;
                element.AttachedToVisualTree -= slot.AttachedHandler;
                element.DetachedFromVisualTree -= slot.DetachedHandler;
                slot.Subscribed = false;
            }
            if (slot.Hwnd != IntPtr.Zero)
            {
                if (OperatingSystem.IsWindows())
                {
                    Win32Interop.Destroy(slot.Hwnd);
                }
                slot.Hwnd = IntPtr.Zero;
            }
            try
            {
                slot.Surface?.Close();
                slot.TextureView?.Close();
            }
            catch
            {
            }
            if (popout is not null)
            {
                // 槽位子窗口已先销毁：关闭独立窗口时不会再连带插件的画面窗口
                try
                {
                    popout.Close();
                }
                catch
                {
                }
            }
        }
        _slots.Clear();
    }

    #region 槽位

    private static string MakeKey(string pluginId, string menuId) => $"{pluginId}|{menuId}";

    private Slot GetOrAddSlot(string pluginId, string menuId)
    {
        pluginId ??= string.Empty;
        menuId ??= string.Empty;
        return _slots.GetOrAdd(MakeKey(pluginId, menuId), key => new Slot(key, pluginId, menuId) { Mode = Mode });
    }

    /// <summary>
    /// 插件换用另一种嵌入方式（界面线程）：收回独立窗口，换掉画面元素——旧的共享内存 / 纹理画面作废，原生子窗口隐藏（保留以便换回）。
    /// </summary>
    private void SwitchMode(Slot slot, ViewportHostMode mode)
    {
        if (slot.Mode == mode)
        {
            return;
        }
        RestoreFromPopout(slot, notify: true, closeWindow: true);
        if (slot.Element is { } old)
        {
            if (slot.Subscribed)
            {
                old.LayoutUpdated -= slot.LayoutHandler;
                old.AttachedToVisualTree -= slot.AttachedHandler;
                old.DetachedFromVisualTree -= slot.DetachedHandler;
                slot.Subscribed = false;
            }
            DetachFromParent(old);
        }
        HideNative(slot);
        try
        {
            slot.Surface?.Close();
            slot.TextureView?.Close();
        }
        catch
        {
        }
        slot.Surface = null;
        slot.TextureView = null;
        slot.Element = null;
        slot.Mode = mode;
        SlotModeChanged?.Invoke(slot.PluginId, slot.MenuId);
        // 新画面元素排列后重新通知插件尺寸与可见性
        slot.Visible = false;
        if (slot.Host is { } host)
        {
            host.ShowElement(EnsureElement(slot));
        }
    }

    /// <summary>Windows：按需在主窗口下创建子窗口（主窗口句柄可用后才能创建）。</summary>
    private void EnsureNativeWindow(Slot slot)
    {
        if (slot.Hwnd != IntPtr.Zero || !OperatingSystem.IsWindows())
        {
            return;
        }
        var parent = GetParentHwnd();
        if (parent != IntPtr.Zero)
        {
            slot.Hwnd = Win32Interop.CreateViewportChildWindow(parent);
            slot.ParentHwnd = slot.Hwnd != IntPtr.Zero ? parent : IntPtr.Zero;
        }
    }

    private IntPtr GetParentHwnd() => GetTopLevelHwnd(_window);

    private static IntPtr GetTopLevelHwnd(TopLevel topLevel)
    {
        try
        {
            var handle = topLevel.TryGetPlatformHandle();
            if (handle is not null && handle.Handle != IntPtr.Zero &&
                string.Equals(handle.HandleDescriptor, "HWND", StringComparison.OrdinalIgnoreCase))
            {
                return handle.Handle;
            }
        }
        catch
        {
        }
        return IntPtr.Zero;
    }

    private SharedMemoryViewportControl EnsureSurfaceControl(Slot slot)
    {
        if (slot.Surface is { } existing)
        {
            return existing;
        }

        Action<EventViewportInputParams>? send = null;
        if (_inputQueue is { } queue)
        {
            string pluginId = slot.PluginId;
            send = input => queue.Enqueue(pluginId, input);
        }
        if (slot.Mode == ViewportHostMode.SharedTexture)
        {
            // 下层显示纹理，上层透明控件负责光标叠加与输入
            var view = new SharedTextureViewportView();
            var overlay = new SharedMemoryViewportControl(slot.PluginId, slot.MenuId, send, externalFrames: true);
            slot.Element = new Panel { Children = { view, overlay } };
            slot.TextureView = view;
            slot.Surface = overlay;
            return overlay;
        }
        var control = new SharedMemoryViewportControl(slot.PluginId, slot.MenuId, send);
        slot.Element = control;
        slot.Surface = control;
        return control;
    }

    /// <summary>槽位的真实画面元素（HWND 占位控件或共享内存画面控件），并订阅其布局与可视树变化。</summary>
    private Control EnsureElement(Slot slot)
    {
        Control element;
        if (slot.Mode == ViewportHostMode.Hwnd)
        {
            EnsureNativeWindow(slot);
            element = slot.Element ??= new HwndViewportPlaceholder(slot.PluginId, slot.MenuId);
        }
        else
        {
            EnsureSurfaceControl(slot);
            element = slot.Element!;
        }
        SubscribeElement(slot, element);
        return element;
    }

    /// <summary>槽位的包装控件：首次创建时把画面元素放进去（已弹出则显示占位卡片）。</summary>
    private ViewportSlotHost EnsureHost(Slot slot)
    {
        var element = EnsureElement(slot);
        if (slot.Host is { } existing)
        {
            return existing;
        }

        var host = new ViewportSlotHost(slot.PluginId, slot.MenuId);
        host.RestoreRequested += (_, _) =>
        {
            if (!_disposed)
            {
                RestoreFromPopout(slot, notify: true, closeWindow: true);
            }
        };
        slot.Host = host;
        host.AttachedToVisualTree += (_, _) =>
        {
            if (TopLevel.GetTopLevel(host) is { } top) slot.LastTopLevel = new WeakReference<TopLevel>(top);
        };
        if (slot.Popout is null)
        {
            DetachFromParent(element);
            host.ShowElement(element);
        }
        else
        {
            host.ShowPlaceholder();
        }
        return host;
    }

    /// <summary>
    /// 槽位控件要放进新的页面布局（可能在另一个窗口，如右键“在新窗口中打开”）：先从旧父元素取下，
    /// 再让它原来所在的窗口立即完成一轮布局，把已脱离的槽位移出那个窗口的布局队列。
    /// 否则新窗口接手后，原窗口下一次布局仍会处理它并抛出“Attempt to call InvalidateArrange on wrong LayoutManager”，主程序闪退。
    /// </summary>
    private static void ReleaseFromPreviousLayout(Slot slot, ViewportSlotHost host)
    {
        var previous = TopLevel.GetTopLevel(host);
        if (previous is null && slot.LastTopLevel?.TryGetTarget(out var last) == true) previous = last;
        DetachFromParent(host);
        FlushLayout(previous);
    }

    /// <summary>控件刚从 <paramref name="previous"/> 窗口取下、要放进别的窗口：让原窗口立即完成布局（见 <see cref="ReleaseFromPreviousLayout"/>）。</summary>
    private static void FlushLayout(TopLevel? previous)
    {
        if (previous is null) return;
        try
        {
            previous.UpdateLayout();
        }
        catch
        {
            // 原窗口已关闭：没有待处理的布局
        }
    }

    private void AttachSurfaceCore(string pluginId, string menuId, string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException(Tr("缺少 viewport 共享内存文件路径。", "Missing the viewport shared memory file path."), nameof(path));
        }

        var slot = GetOrAddSlot(pluginId, menuId);
        if (slot.Mode != ViewportHostMode.SharedMemory)
        {
            throw new NotSupportedException(Tr("该 viewport 不是 shared_memory 模式，不支持共享内存画面。", "This viewport is not in shared_memory mode and doesn't support shared memory video."));
        }
        var reader = ViewportSharedBuffer.OpenReader(path);
        try
        {
            // 替换帧文件时控件会释放旧的映射（并清空光标形状缓存：插件会重新附带形状）
            EnsureSurfaceControl(slot).AttachSurface(reader);
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    private void SubscribeElement(Slot slot, Control element)
    {
        if (slot.Subscribed)
        {
            return;
        }
        slot.LayoutHandler = (_, _) => UpdateSlot(slot);
        slot.AttachedHandler = (_, _) => UpdateSlot(slot);
        slot.DetachedHandler = (_, _) => OnElementDetached(slot);
        element.LayoutUpdated += slot.LayoutHandler;
        element.AttachedToVisualTree += slot.AttachedHandler;
        element.DetachedFromVisualTree += slot.DetachedHandler;
        slot.Subscribed = true;
    }

    private void OnElementDetached(Slot slot)
    {
        // 页面重绘或弹出 / 收回时同一个控件会先移出再放回界面：推迟到布局之后再判断，避免子窗口闪烁、插件收到多余的隐藏通知
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || slot.Element is not { } element)
            {
                return;
            }
            if (element.GetVisualRoot() is null)
            {
                SetHidden(slot);
            }
        }, DispatcherPriority.Background);
    }

    private void OnWindowScalingChanged(object? sender, EventArgs e)
    {
        if (_activeKey is { } key && _slots.TryGetValue(key, out var slot) && slot.Popout is null)
        {
            UpdateSlot(slot);
        }
    }

    /// <summary>隐藏除 <paramref name="activeKey"/> 之外的未弹出槽位（独立窗口里的槽位不受页面切换影响）。</summary>
    private void HideAllExcept(string? activeKey)
    {
        foreach (var (key, slot) in _slots)
        {
            if (key != activeKey && slot.Popout is null && !_detachedKeys.Contains(key))
            {
                SetHidden(slot);
            }
        }
    }

    private void SetHidden(Slot slot)
    {
        HideNative(slot);
        if (slot.Visible)
        {
            slot.Visible = false;
            Notify(slot, visible: false);
        }
    }

    private static void HideNative(Slot slot)
    {
        if (slot.NativeShown)
        {
            slot.NativeShown = false;
            if (slot.Hwnd != IntPtr.Zero && OperatingSystem.IsWindows())
            {
                Win32Interop.Hide(slot.Hwnd);
            }
        }
    }

    /// <summary>
    /// 跟随画面元素更新槽位：可见性或尺寸（HWND 模式还有位置）变化时通知插件 event.viewportChanged（物理像素）。
    /// 位置、缩放与 HWND 父窗口都按元素<b>所在的 TopLevel</b>（主窗口或独立窗口）计算。
    /// </summary>
    private void UpdateSlot(Slot slot)
    {
        if (_disposed || slot.Element is not { } element)
        {
            return;
        }
        var popout = slot.Popout;
        if (popout is null && _activeKey != slot.Key && !_detachedKeys.Contains(slot.Key))
        {
            return;
        }
        if (TopLevel.GetTopLevel(element) is not { } topLevel)
        {
            return;
        }
        if (popout is not null && !ReferenceEquals(topLevel, popout))
        {
            // 元素正在移入独立窗口
            return;
        }
        if (!element.IsArrangeValid)
        {
            // 尚未完成排列：等 LayoutUpdated 后按实际尺寸处理
            return;
        }
        if (!element.IsEffectivelyVisible)
        {
            SetHidden(slot);
            return;
        }

        double scale = topLevel.RenderScaling;
        var size = ViewportGeometry.ToPhysicalSize(element.Bounds.Size, scale);

        if (slot.Mode == ViewportHostMode.Hwnd)
        {
            // 子窗口坐标为所在顶层窗口客户区的物理像素
            if (element.TranslatePoint(default, topLevel) is not { } origin)
            {
                return;
            }

            EnsureNativeWindow(slot);
            bool reparented = false;
            if (slot.Hwnd != IntPtr.Zero && OperatingSystem.IsWindows())
            {
                var parent = GetTopLevelHwnd(topLevel);
                if (parent == IntPtr.Zero)
                {
                    return;
                }
                if (parent != slot.ParentHwnd)
                {
                    HideNative(slot);
                    if (!Win32Interop.Reparent(slot.Hwnd, parent))
                    {
                        return;
                    }
                    slot.ParentHwnd = parent;
                    reparented = true;
                }
            }

            var position = ViewportGeometry.ToPhysicalPoint(origin, scale);
            bool changed = !slot.Visible || slot.Width != size.Width || slot.Height != size.Height ||
                           slot.X != position.X || slot.Y != position.Y;
            bool place = changed || reparented || !slot.NativeShown;
            slot.X = position.X;
            slot.Y = position.Y;
            slot.Width = size.Width;
            slot.Height = size.Height;
            slot.Visible = true;

            if (slot.NativeSuppressed)
            {
                // 正在显示居中提示：原生画面保持隐藏，下次取消提示时按最新位置显示
                HideNative(slot);
            }
            else if (place && slot.Hwnd != IntPtr.Zero && OperatingSystem.IsWindows())
            {
                Win32Interop.PlaceAndShow(slot.Hwnd, position.X, position.Y, size.Width, size.Height);
                slot.NativeShown = true;
            }
            if (changed)
            {
                Notify(slot, visible: true);
            }
            return;
        }

        bool sizeChanged = !slot.Visible || slot.Width != size.Width || slot.Height != size.Height;
        slot.Width = size.Width;
        slot.Height = size.Height;
        slot.Visible = true;
        if (sizeChanged)
        {
            Notify(slot, visible: true);
        }
    }

    private void Notify(Slot slot, bool visible)
    {
        var args = new EventViewportChangedParams
        {
            MenuId = slot.MenuId,
            Visible = visible,
            Width = slot.Width,
            Height = slot.Height
        };
        Observe(() => _notifyPlugin(slot.PluginId, args));
    }

    private void NotifyPopout(Slot slot, bool poppedOut)
    {
        if (_notifyPopout is not { } notify)
        {
            return;
        }
        var args = new EventViewportPopoutChangedParams { MenuId = slot.MenuId, PoppedOut = poppedOut };
        Observe(() => notify(slot.PluginId, args));
    }

    private static void Observe(Func<Task> send)
    {
        try
        {
            var task = send();
            task?.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch
        {
            // 插件未运行或管道已断开：通知丢弃即可
        }
    }

    #endregion

    #region 独立窗口

    private void PopOut(Slot slot, string? title)
    {
        if (slot.Popout is { } existing)
        {
            if (title is not null)
            {
                existing.UpdateTitle(title);
            }
            ActivateWindow(existing);
            return;
        }

        if (slot.Mode == ViewportHostMode.Hwnd)
        {
            EnsureNativeWindow(slot);
            if (slot.Hwnd == IntPtr.Zero)
            {
                // 没有原生槽位窗口（主窗口句柄不可用），插件画面无处可挂
                throw new InvalidOperationException(NoViewportMessage);
            }
        }

        var host = EnsureHost(slot);
        var element = slot.Element ?? throw new InvalidOperationException(NoViewportMessage);
        var frameSize = slot.Surface?.FrameSize;
        var size = ViewportGeometry.ComputePopoutSize(frameSize?.Width ?? 0, frameSize?.Height ?? 0, GetWorkingArea());
        var window = new ViewportPopoutWindow(slot.PluginId, slot.MenuId, title, size);

        // HWND 模式：先隐藏原生子窗口，等独立窗口完成布局后再挂接并定位（UpdateSlot）
        HideNative(slot);
        host.ShowPlaceholder();
        var elementWindow = TopLevel.GetTopLevel(element);
        DetachFromParent(element);
        FlushLayout(elementWindow);
        window.SetElement(element);

        slot.Popout = window;
        slot.PopoutClosingHandler = (_, e) => OnPopoutClosing(slot, window, e);
        slot.PopoutClosedHandler = (_, _) => OnPopoutClosed(slot, window);
        slot.PopoutScalingHandler = (_, _) => UpdateSlot(slot);
        window.Closing += slot.PopoutClosingHandler;
        window.Closed += slot.PopoutClosedHandler;
        window.ScalingChanged += slot.PopoutScalingHandler;

        try
        {
            window.Show();
        }
        catch
        {
            DetachPopout(slot);
            window.TakeElement();
            host.ShowElement(element);
            throw;
        }

        NotifyPopout(slot, poppedOut: true);
        UpdateSlot(slot);
    }

    private void OnPopoutClosing(Slot slot, ViewportPopoutWindow window, WindowClosingEventArgs e)
    {
        if (!ReferenceEquals(slot.Popout, window) || e.Cancel)
        {
            return;
        }
        // 用户关闭独立窗口：收回到页面并通知插件（应用 / 系统关闭时插件也在退出，不再通知）
        bool notify = !_disposed &&
                      e.CloseReason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown);
        RestoreFromPopout(slot, notify, closeWindow: false);
    }

    private void OnPopoutClosed(Slot slot, ViewportPopoutWindow window)
    {
        // Closing 未触发（窗口被直接销毁）时的兜底
        if (ReferenceEquals(slot.Popout, window))
        {
            RestoreFromPopout(slot, notify: !_disposed, closeWindow: false);
        }
    }

    /// <summary>
    /// 把画面从独立窗口收回到页面的包装控件：HWND 模式先把槽位子窗口挂回主窗口（独立窗口销毁时会连带销毁其子窗口），
    /// 页面仍显示该槽位时按页面位置重新定位，否则只隐藏。没有弹出时什么也不做。
    /// </summary>
    private void RestoreFromPopout(Slot slot, bool notify, bool closeWindow)
    {
        var window = DetachPopout(slot);
        if (window is null)
        {
            return;
        }

        var element = window.TakeElement() ?? slot.Element;

        if (slot.Hwnd != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            HideNative(slot);
            if (!Win32Interop.Exists(slot.Hwnd))
            {
                // 子窗口已随独立窗口销毁（兜底路径）：下次需要时重建
                slot.Hwnd = IntPtr.Zero;
                slot.ParentHwnd = IntPtr.Zero;
            }
            else
            {
                var main = GetParentHwnd();
                if (main != IntPtr.Zero && main != slot.ParentHwnd && Win32Interop.Reparent(slot.Hwnd, main))
                {
                    slot.ParentHwnd = main;
                }
            }
        }

        if (slot.Host is { } host && element is not null)
        {
            var elementWindow = TopLevel.GetTopLevel(element);
            DetachFromParent(element);
            FlushLayout(elementWindow);
            host.ShowElement(element);
        }

        if (notify)
        {
            NotifyPopout(slot, poppedOut: false);
        }

        if (closeWindow)
        {
            try
            {
                window.Close();
            }
            catch
            {
            }
        }

        if ((_activeKey == slot.Key || _detachedKeys.Contains(slot.Key)) && slot.Host?.GetVisualRoot() is not null)
        {
            // 页面仍显示该槽位：画面回到包装控件后按页面布局重新定位与通知
            UpdateSlot(slot);
        }
        else
        {
            SetHidden(slot);
        }
    }

    /// <summary>解除槽位与独立窗口的关联（取消事件订阅），返回原来的窗口。</summary>
    private static ViewportPopoutWindow? DetachPopout(Slot slot)
    {
        if (slot.Popout is not { } window)
        {
            return null;
        }
        slot.Popout = null;
        if (slot.PopoutClosingHandler is { } closing)
        {
            window.Closing -= closing;
        }
        if (slot.PopoutClosedHandler is { } closed)
        {
            window.Closed -= closed;
        }
        if (slot.PopoutScalingHandler is { } scaling)
        {
            window.ScalingChanged -= scaling;
        }
        slot.PopoutClosingHandler = null;
        slot.PopoutClosedHandler = null;
        slot.PopoutScalingHandler = null;
        return window;
    }

    private static void ActivateWindow(Window window)
    {
        try
        {
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }
            window.Activate();
        }
        catch
        {
        }
    }

    /// <summary>主窗口所在屏幕的工作区（DIP）；拿不到时为 null。</summary>
    private Size? GetWorkingArea()
    {
        try
        {
            var screens = _window.Screens;
            var screen = screens.ScreenFromWindow(_window) ?? screens.Primary;
            if (screen is null)
            {
                return null;
            }
            double scaling = screen.Scaling > 0 ? screen.Scaling : 1;
            return new Size(screen.WorkingArea.Width / scaling, screen.WorkingArea.Height / scaling);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>控件可能还挂在别的父元素上（页面重绘、跨窗口移动），放进新父元素前先取下。</summary>
    private static void DetachFromParent(Control control)
    {
        switch (control.Parent)
        {
            case Decorator decorator when ReferenceEquals(decorator.Child, control):
                decorator.Child = null;
                break;
            case Panel panel:
                panel.Children.Remove(control);
                break;
            case ContentControl contentControl when ReferenceEquals(contentControl.Content, control):
                contentControl.Content = null;
                break;
        }
    }

    #endregion

    private sealed class Slot(string key, string pluginId, string menuId)
    {
        private volatile SharedMemoryViewportControl? _surface;
        private volatile SharedTextureViewportView? _textureView;

        public string Key { get; } = key;

        /// <summary>嵌入方式（界面线程修改）。</summary>
        public ViewportHostMode Mode { get; set; }

        /// <summary>shared_texture 模式的纹理画面层（帧通知可能来自任意线程读取）。</summary>
        public SharedTextureViewportView? TextureView
        {
            get => _textureView;
            set => _textureView = value;
        }
        public string PluginId { get; } = pluginId;
        public string MenuId { get; } = menuId;

        /// <summary>HWND 模式的子窗口（界面线程创建与销毁）。</summary>
        public IntPtr Hwnd { get; set; }

        /// <summary>HWND 模式子窗口当前的父窗口（主窗口或独立窗口）。</summary>
        public IntPtr ParentHwnd { get; set; }

        /// <summary>真实画面元素（HWND 模式为占位控件，shared_memory 模式即画面控件）。</summary>
        public Control? Element { get; set; }

        /// <summary>页面上的包装控件（同一槽位始终同一个实例）。</summary>
        public ViewportSlotHost? Host { get; set; }

        /// <summary>槽位控件最近一次所在的窗口（换到别的窗口前先让它完成布局）。</summary>
        public WeakReference<TopLevel>? LastTopLevel { get; set; }

        /// <summary>画面所在的独立窗口；未弹出时为 null。</summary>
        public ViewportPopoutWindow? Popout { get; set; }

        public EventHandler<WindowClosingEventArgs>? PopoutClosingHandler { get; set; }
        public EventHandler? PopoutClosedHandler { get; set; }
        public EventHandler? PopoutScalingHandler { get; set; }

        /// <summary>shared_memory 模式的画面控件；帧通知可能来自任意线程读取。</summary>
        public SharedMemoryViewportControl? Surface
        {
            get => _surface;
            set => _surface = value;
        }

        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; } = 1;
        public int Height { get; set; } = 1;

        /// <summary>插件视角的可见性（最近一次通知的 visible）。</summary>
        public bool Visible { get; set; }

        /// <summary>原生子窗口当前是否已显示。</summary>
        public bool NativeShown { get; set; }

        /// <summary>插件要求在画面区域显示居中提示：原生子窗口暂时隐藏（插件不知情，照常认为画面可见）。</summary>
        public bool NativeSuppressed { get; set; }

        public bool Subscribed { get; set; }
        public EventHandler? LayoutHandler { get; set; }
        public EventHandler<VisualTreeAttachmentEventArgs>? AttachedHandler { get; set; }
        public EventHandler<VisualTreeAttachmentEventArgs>? DetachedHandler { get; set; }
    }
}

/// <summary>HWND 模式的 viewport 占位控件：本身不绘制内容，插件画面由覆盖在其上方的原生子窗口显示。</summary>
internal sealed class HwndViewportPlaceholder : Control
{
    public HwndViewportPlaceholder(string pluginId, string menuId)
    {
        PluginId = pluginId;
        MenuId = menuId;
    }

    public string PluginId { get; }

    public string MenuId { get; }
}
