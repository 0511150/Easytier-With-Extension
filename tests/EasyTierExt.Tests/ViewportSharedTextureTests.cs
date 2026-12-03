using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// shared_texture viewport 的宿主端：按插件给出的方式选定嵌入方式、换用方式时替换画面元素、画面层与上层透明控件（光标 / 输入）的组合，
/// 以及协议字段。真实的纹理导入需要 GPU 合成器（无头测试里不可用），由插件端的 D3D11 测试与真机验证覆盖。
/// </summary>
public class ViewportSharedTextureTests
{
    private const string PluginId = "st-plug";
    private const string MenuId = "main";

    private static ViewportHostController NewController(Window window, ViewportHostMode mode, bool textureAvailable) =>
        new(window, (_, _) => Task.CompletedTask, null, mode) { SharedTextureAvailable = () => textureAvailable };

    [AvaloniaFact]
    public void ResolveMode_PicksFirstSupportedMode()
    {
        var window = new Window();
        using var windows = NewController(window, ViewportHostMode.Hwnd, textureAvailable: false);
        Assert.Equal(ViewportHostMode.Hwnd, windows.ResolveMode(null));
        Assert.Equal(ViewportHostMode.Hwnd, windows.ResolveMode([ViewportModes.SharedTexture, ViewportModes.Hwnd]));
        Assert.Equal(ViewportHostMode.SharedMemory, windows.ResolveMode([ViewportModes.SharedMemory]));
        Assert.Equal(ViewportHostMode.Hwnd, windows.ResolveMode(["unknown"]));

        windows.SharedTextureAvailable = () => true;
        Assert.Equal(ViewportHostMode.SharedTexture, windows.ResolveMode([ViewportModes.SharedTexture, ViewportModes.Hwnd]));
        Assert.Equal(ViewportHostMode.Hwnd, windows.ResolveMode([ViewportModes.Hwnd, ViewportModes.SharedTexture]));

        // Linux / macOS：hwnd 与 shared_texture 都不支持，退回平台默认
        using var unix = NewController(window, ViewportHostMode.SharedMemory, textureAvailable: true);
        Assert.Equal(ViewportHostMode.SharedMemory, unix.ResolveMode([ViewportModes.SharedTexture, ViewportModes.Hwnd]));
        window.Close();
    }

    [AvaloniaFact]
    public void SharedTexture_HostResult_And_LayeredElement()
    {
        var window = new Window { Width = 640, Height = 400 };
        using var controller = NewController(window, ViewportHostMode.Hwnd, textureAvailable: true);

        var host = controller.GetOrCreateHost(PluginId, MenuId, [ViewportModes.SharedTexture, ViewportModes.Hwnd]);
        Assert.Equal(ViewportModes.SharedTexture, host.Mode);
        Assert.Equal(0, host.Hwnd);
        Assert.Equal([ViewportFeatures.Popout, ViewportFeatures.Cursor], host.Features!);

        // 页面元素：下层纹理画面、上层透明的光标 / 输入控件
        var slotHost = Assert.IsType<ViewportSlotHost>(controller.CreateViewportElement(PluginId, MenuId));
        var panel = Assert.IsType<Panel>(slotHost.Child);
        Assert.IsType<SharedTextureViewportView>(panel.Children[0]);
        var overlay = Assert.IsType<SharedMemoryViewportControl>(panel.Children[1]);
        Assert.True(overlay.ExternalFrames);
        Assert.Same(overlay, controller.GetSurfaceControl(PluginId, MenuId));
        Assert.Same(panel, controller.GetElement(PluginId, MenuId));
        Assert.Null(overlay.FrameSize);

        // 共享内存帧文件不适用于该槽位
        var attach = controller.AttachSurfaceAsync(PluginId, MenuId, Path.Combine(Path.GetTempPath(), "none.etvp"));
        Assert.True(attach.IsFaulted);
        Assert.IsType<NotSupportedException>(attach.Exception!.InnerException);

        // 无头测试没有 GPU 互操作：导入纹理报错（插件收到错误响应），不影响槽位
        var texture = controller.AttachTextureAsync(PluginId, new UiAttachViewportTextureParams { MenuId = MenuId, TextureId = 1, Handle = 0x40, Width = 64, Height = 36 });
        Assert.True(texture.IsFaulted);
        Assert.IsType<NotSupportedException>(texture.Exception!.InnerException);

        // 光标通知转给上层控件
        controller.OnCursor(PluginId, new UiViewportCursorParams { MenuId = MenuId, Mode = ViewportCursorModes.Overlay, Visible = true, X = 0.5, Y = 0.5 });
        overlay.ProcessPendingCursor();
        Assert.Equal(ViewportCursorModes.Overlay, overlay.CursorMode);

        // 旧纹理迟到的帧通知被忽略（没有纹理时不会去取用）
        controller.OnFrame(PluginId, MenuId, new UiViewportFrameParams { MenuId = MenuId, TextureId = 99, Seq = 1, Width = 64, Height = 36 });
        window.Close();
    }

    [AvaloniaFact]
    public void AttachTexture_RequiresSharedTextureMode()
    {
        var window = new Window();
        using var controller = NewController(window, ViewportHostMode.Hwnd, textureAvailable: true);
        controller.GetOrCreateHost(PluginId, MenuId);
        var texture = controller.AttachTextureAsync(PluginId, new UiAttachViewportTextureParams { MenuId = MenuId, TextureId = 1, Handle = 0x40, Width = 8, Height = 8 });
        Assert.True(texture.IsFaulted);
        Assert.Contains("shared_texture", texture.Exception!.InnerException!.Message);
        window.Close();
    }

    [AvaloniaFact]
    public void SwitchingModes_ReplacesTheSlotElement()
    {
        var window = new Window { Width = 640, Height = 400 };
        using var controller = NewController(window, ViewportHostMode.Hwnd, textureAvailable: true);

        // 旧插件（不带 modes）：hwnd
        Assert.Equal(ViewportModes.Hwnd, controller.GetOrCreateHost(PluginId, MenuId).Mode);
        var slotHost = Assert.IsType<ViewportSlotHost>(controller.CreateViewportElement(PluginId, MenuId));
        Assert.IsType<HwndViewportPlaceholder>(slotHost.Child);

        // 新插件改用 shared_texture：同一个包装控件换成分层画面
        Assert.Equal(ViewportModes.SharedTexture, controller.GetOrCreateHost(PluginId, MenuId, [ViewportModes.SharedTexture]).Mode);
        Assert.Equal(ViewportHostMode.SharedTexture, controller.GetSlotMode(PluginId, MenuId));
        Assert.IsType<Panel>(slotHost.Child);
        Assert.Same(slotHost, controller.CreateViewportElement(PluginId, MenuId));

        // 再换成 shared_memory：普通的共享内存画面控件
        Assert.Equal(ViewportModes.SharedMemory, controller.GetOrCreateHost(PluginId, MenuId, [ViewportModes.SharedMemory]).Mode);
        var surface = Assert.IsType<SharedMemoryViewportControl>(slotHost.Child);
        Assert.False(surface.ExternalFrames);
        Assert.Same(surface, controller.GetSurfaceControl(PluginId, MenuId));

        // 回到 hwnd：占位控件，没有画面控件
        controller.GetOrCreateHost(PluginId, MenuId, [ViewportModes.Hwnd]);
        Assert.IsType<HwndViewportPlaceholder>(slotHost.Child);
        Assert.Null(controller.GetSurfaceControl(PluginId, MenuId));
        window.Close();
    }

    [AvaloniaFact]
    public void ExternalFrameOverlay_UsesTextureSize_ForImageRectAndCursor()
    {
        var overlay = new SharedMemoryViewportControl(PluginId, MenuId, null, externalFrames: true);
        var window = new Window { Width = 800, Height = 600, Content = overlay };
        window.Show();
        Assert.Null(overlay.FrameSize);
        Assert.Equal(default, overlay.ImageRect);

        overlay.SetExternalFrame(new PixelSize(1600, 900));
        Assert.Equal(new PixelSize(1600, 900), overlay.FrameSize);
        // 800×600 里按 16:9 居中：上下各留 75
        var rect = overlay.ImageRect;
        Assert.Equal(800, rect.Width, 3);
        Assert.Equal(450, rect.Height, 3);
        Assert.Equal(75, rect.Y, 3);

        overlay.EnqueueCursor(new UiViewportCursorParams { MenuId = MenuId, Mode = ViewportCursorModes.Overlay, Visible = true, X = 0.5, Y = 0.5 });
        overlay.ProcessPendingCursor();
        var cursor = overlay.GetOverlayCursorRect();
        Assert.NotNull(cursor);
        Assert.Equal(400, cursor!.Value.X, 3);
        Assert.Equal(300, cursor.Value.Y, 3);

        // 插件停止：回到“等待画面...”
        overlay.DetachSurface();
        Assert.Null(overlay.FrameSize);
        Assert.Throws<InvalidOperationException>(() => new SharedMemoryViewportControl(PluginId, MenuId, null).SetExternalFrame(new PixelSize(8, 8)));
        window.Close();
    }

    [Fact]
    public void ProtocolFields_AreSnakeCase_AndOptional()
    {
        var request = JsonSerializer.Serialize(new UiGetViewportHostParams { MenuId = "m", Modes = [ViewportModes.SharedTexture, ViewportModes.Hwnd] }, IpcJsonContext.Options);
        Assert.Contains("\"modes\":[\"shared_texture\",\"hwnd\"]", request);
        Assert.Null(JsonSerializer.Deserialize<UiGetViewportHostParams>("""{"menu_id":"m"}""", IpcJsonContext.Options)!.Modes);

        var result = JsonSerializer.Serialize(new UiGetViewportHostResult { Mode = ViewportModes.SharedTexture, AdapterLuid = 0x1234 }, IpcJsonContext.Options);
        Assert.Contains("\"adapter_luid\":4660", result);
        Assert.Null(JsonSerializer.Deserialize<UiGetViewportHostResult>("""{"mode":"hwnd"}""", IpcJsonContext.Options)!.AdapterLuid);

        var attach = JsonSerializer.Serialize(new UiAttachViewportTextureParams { MenuId = "m", TextureId = 3, Handle = 0x40, Width = 2, Height = 2 }, IpcJsonContext.Options);
        Assert.Contains("\"texture_id\":3", attach);
        Assert.Contains("\"handle\":64", attach);

        // 共享内存模式的旧插件不带 texture_id：为 0
        Assert.Equal(0, JsonSerializer.Deserialize<UiViewportFrameParams>("""{"menu_id":"m","slot":1,"seq":2,"width":4,"height":4}""", IpcJsonContext.Options)!.TextureId);
    }
}
