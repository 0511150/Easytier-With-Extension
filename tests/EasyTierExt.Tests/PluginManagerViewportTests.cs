using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// viewport 的宿主端 IPC：ui.attachViewportSurface 的校验与 ui.viewportFrame 通知的转发，
/// ui.setViewportPopout / event.viewportPopoutChanged 的路由与校验，ui.viewportCursor 的校验与按序转发，以及插件停止的回调。
/// </summary>
public class PluginManagerViewportTests
{
    private const string PluginId = "vp-plug";

    private sealed class RecordingBridge : IHostUiBridge
    {
        public ConcurrentQueue<(string PluginId, string MenuId, string Path)> Attached { get; } = new();
        public ConcurrentQueue<(string PluginId, string MenuId, UiViewportFrameParams Frame)> Frames { get; } = new();
        public TaskCompletionSource<UiViewportFrameParams> FrameSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnPluginMenusChanged() { }
        public void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema) { }
        public void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values) { }
        public ConcurrentQueue<(string PluginId, string MenuId)> Navigations { get; } = new();
        public ConcurrentQueue<(string PluginId, string MenuId)> ViewportHostRequests { get; } = new();

        public void OnPluginNavigateRequested(string pluginId, string menuId) => Navigations.Enqueue((pluginId, menuId));

        public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId)
        {
            ViewportHostRequests.Enqueue((pluginId, menuId));
            return Task.FromResult(new UiGetViewportHostResult { Hwnd = 0, Width = 640, Height = 360, Mode = ViewportModes.SharedMemory });
        }

        public ConcurrentQueue<string[]?> RequestedModes { get; } = new();
        public ConcurrentQueue<(string PluginId, UiAttachViewportTextureParams Texture)> Textures { get; } = new();

        public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId, IReadOnlyList<string>? modes)
        {
            RequestedModes.Enqueue(modes?.ToArray());
            return GetViewportHostAsync(pluginId, menuId);
        }

        public Task AttachViewportTextureAsync(string pluginId, UiAttachViewportTextureParams texture)
        {
            Textures.Enqueue((pluginId, texture));
            return Task.CompletedTask;
        }

        public Task AttachViewportSurfaceAsync(string pluginId, string menuId, string path)
        {
            Attached.Enqueue((pluginId, menuId, path));
            return Task.CompletedTask;
        }

        public void OnViewportFrame(string pluginId, string menuId, UiViewportFrameParams frame)
        {
            Frames.Enqueue((pluginId, menuId, frame));
            FrameSeen.TrySetResult(frame);
        }

        public ConcurrentQueue<(string PluginId, string MenuId, bool PoppedOut, string? Title)> PopoutRequests { get; } = new();
        public ConcurrentQueue<(string PluginId, UiViewportCursorParams Cursor)> Cursors { get; } = new();
        public ConcurrentQueue<string> Stopped { get; } = new();

        public Task<bool> SetViewportPopoutAsync(string pluginId, string menuId, bool poppedOut, string? title)
        {
            PopoutRequests.Enqueue((pluginId, menuId, poppedOut, title));
            return menuId == NoViewportMenu
                ? Task.FromException<bool>(new InvalidOperationException("该菜单没有可弹出的画面。"))
                : Task.FromResult(poppedOut);
        }

        public void OnViewportCursor(string pluginId, UiViewportCursorParams cursor) => Cursors.Enqueue((pluginId, cursor));

        public void OnPluginStopped(string pluginId) => Stopped.Enqueue(pluginId);
    }

    private const string NoViewportMenu = "no-viewport";

    /// <summary>已启动管道并以外部客户端身份连上（尚未握手）的 PluginManager。</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _temp;
        private readonly UnixChildProcessGuard _guard;
        private readonly DiscoveryService _discovery;
        private readonly NamedPipeClientStream _client;

        private Harness(string temp, UnixChildProcessGuard guard, DiscoveryService discovery, PluginManager manager, NamedPipeClientStream client, JsonRpcPipeConnection connection, RecordingBridge bridge)
        {
            _temp = temp;
            _guard = guard;
            _discovery = discovery;
            Manager = manager;
            _client = client;
            Connection = connection;
            Bridge = bridge;
        }

        public PluginManager Manager { get; }
        public JsonRpcPipeConnection Connection { get; }
        public RecordingBridge Bridge { get; }
        public ConcurrentQueue<(string Method, JsonElement? Params)> HostNotifications { get; } = new();

        public static async Task<Harness> StartAsync(string token)
        {
            var temp = Path.Combine(Path.GetTempPath(), $"et_vp_ipc_{Guid.NewGuid():N}");
            Directory.CreateDirectory(temp);
            var bridge = new RecordingBridge();
            var guard = new UnixChildProcessGuard(null, registerSignalHandlers: false);
            var networks = new List<HostNetworkStatus>();
            var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
            var pipeName = $"et_vp_{Guid.NewGuid():N}"[..20];
            var pm = new PluginManager(guard, () => networks, _ => [], discovery, bridge, pipeName, temp);
            pm.StartServer();
            pm.SetInstalledPlugins([new InstalledPluginInfo
            {
                Manifest = new PluginManifest
                {
                    Id = PluginId,
                    Name = "画面",
                    Entry = "Vp.exe",
                    Platforms = [.. PluginPlatforms.Official],
                    Menus = [new PluginMenuSpec { Id = "main", Title = "画面 - 主页" }, new PluginMenuSpec { Id = NoViewportMenu, Title = "设置" }]
                },
                DirectoryPath = temp,
                Enabled = true
            }]);
            pm.RegisterExpectedTokenForExternalClient(PluginId, token);

            var client = new NamedPipeClientStream(".", PipeEndpoint.NormalizeName(pm.PipeFullName), PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(5000);
            var conn = new JsonRpcPipeConnection(client);
            var harness = new Harness(temp, guard, discovery, pm, client, conn, bridge);
            // 插件侧同样可以让 event.viewportPopoutChanged 按到达顺序处理
            conn.Start(null, (method, @params) =>
            {
                harness.HostNotifications.Enqueue((method, @params?.Clone()));
                return Task.CompletedTask;
            }, orderedNotifications: [IpcMethods.EventViewportPopoutChanged]);
            await conn.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams { PluginId = PluginId, Token = token });
            return harness;
        }

        /// <summary>插件侧断开管道（模拟插件崩溃）。</summary>
        public async Task DisconnectAsync()
        {
            await Connection.DisposeAsync();
            await _client.DisposeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Connection.DisposeAsync();
            await _client.DisposeAsync();
            await Manager.DisposeAsync();
            await _discovery.DisposeAsync();
            _guard.Dispose();
            try { Directory.Delete(_temp, true); } catch { }
        }
    }

    [Fact]
    public async Task GetViewportHost_And_NavigateTo_OnlyAcceptDeclaredMenus()
    {
        await using var h = await Harness.StartAsync("tok-menus");
        var conn = h.Connection;

        // 未在清单中声明的菜单：不创建槽位、不跳转
        var hostError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            conn.SendRequestAsync<UiGetViewportHostResult>(IpcMethods.UiGetViewportHost, new UiGetViewportHostParams { MenuId = "undeclared-1" }));
        Assert.Contains("不属于", hostError.Message);
        var navError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            conn.SendRequestAsync<JsonElement>(IpcMethods.UiNavigateTo, new UiNavigateToParams { MenuId = "undeclared-2" }));
        Assert.Contains("不属于", navError.Message);
        Assert.Empty(h.Bridge.ViewportHostRequests);
        Assert.Empty(h.Bridge.Navigations);

        // 声明过的菜单照常
        var host = await conn.SendRequestAsync<UiGetViewportHostResult>(IpcMethods.UiGetViewportHost, new UiGetViewportHostParams { MenuId = "main" });
        Assert.Equal(640, host!.Width);
        await conn.SendRequestAsync<JsonElement>(IpcMethods.UiNavigateTo, new UiNavigateToParams { MenuId = NoViewportMenu });
        Assert.Equal([(PluginId, "main")], h.Bridge.ViewportHostRequests);
        Assert.Equal([(PluginId, NoViewportMenu)], h.Bridge.Navigations);
    }

    [Fact]
    public async Task GetViewportHost_PassesModes_AndAttachViewportTexture_IsValidated()
    {
        await using var h = await Harness.StartAsync("tok-texture");
        var conn = h.Connection;

        // modes 原样（去掉空项）传给界面层；不带 modes 的旧插件为 null
        await conn.SendRequestAsync<UiGetViewportHostResult>(IpcMethods.UiGetViewportHost,
            new UiGetViewportHostParams { MenuId = "main", Modes = [ViewportModes.SharedTexture, "", ViewportModes.Hwnd] });
        await conn.SendRequestAsync<UiGetViewportHostResult>(IpcMethods.UiGetViewportHost, new UiGetViewportHostParams { MenuId = "main" });
        Assert.Equal([[ViewportModes.SharedTexture, ViewportModes.Hwnd], null], h.Bridge.RequestedModes.ToArray());

        async Task<string> AttachError(UiAttachViewportTextureParams p)
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                conn.SendRequestAsync<JsonElement>(IpcMethods.UiAttachViewportTexture, p));
            return ex.Message;
        }
        Assert.Contains("不属于", await AttachError(new() { MenuId = "other", TextureId = 1, Handle = 0x40, Width = 8, Height = 8 }));
        Assert.Contains("无效", await AttachError(new() { MenuId = "main", TextureId = 1, Handle = 0, Width = 8, Height = 8 }));
        Assert.Contains("无效", await AttachError(new() { MenuId = "main", TextureId = 0, Handle = 0x40, Width = 8, Height = 8 }));
        Assert.Contains("无效", await AttachError(new() { MenuId = "main", TextureId = 1, Handle = 0x40, Width = 0, Height = 8 }));
        Assert.Contains("无效", await AttachError(new() { MenuId = "main", TextureId = 1, Handle = 0x40, Width = 8, Height = PluginManager.MaxViewportTextureSize + 1 }));
        Assert.Empty(h.Bridge.Textures);

        var ok = await conn.SendRequestAsync<JsonElement>(IpcMethods.UiAttachViewportTexture,
            new UiAttachViewportTextureParams { MenuId = "main", TextureId = 7, Handle = 0x40, Width = 1280, Height = 720 });
        Assert.True(ok.GetProperty("ok").GetBoolean());
        var (pluginId, texture) = Assert.Single(h.Bridge.Textures);
        Assert.Equal(PluginId, pluginId);
        Assert.Equal((7L, 0x40L, 1280, 720), (texture.TextureId, texture.Handle, texture.Width, texture.Height));

        // 帧通知带 texture_id 转发（slot 填 0）
        await conn.SendNotificationAsync(IpcMethods.UiViewportFrame,
            new UiViewportFrameParams { MenuId = "main", TextureId = 7, Slot = 0, Seq = 1, Width = 1280, Height = 720 });
        var frame = await h.Bridge.FrameSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(7, frame.TextureId);
    }

    [Fact]
    public async Task SetViewportPopout_ValidatesMenu_SanitizesTitle_AndReturnsState()
    {
        await using var h = await Harness.StartAsync("tok-popout");
        var conn = h.Connection;

        async Task<string> PopoutError(UiSetViewportPopoutParams p)
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                conn.SendRequestAsync<UiSetViewportPopoutResult>(IpcMethods.UiSetViewportPopout, p));
            return ex.Message;
        }

        Assert.Contains("不属于", await PopoutError(new UiSetViewportPopoutParams { MenuId = "other-menu", PoppedOut = true }));
        Assert.Contains("不属于", await PopoutError(new UiSetViewportPopoutParams { MenuId = "", PoppedOut = true }));
        Assert.Empty(h.Bridge.PopoutRequests);

        var result = await conn.SendRequestAsync<UiSetViewportPopoutResult>(IpcMethods.UiSetViewportPopout,
            new UiSetViewportPopoutParams { MenuId = "main", PoppedOut = true, Title = "  屏幕共享\u0007 - ‮对方\n" + new string('长', 300) });
        Assert.True(result!.PoppedOut);
        var request = Assert.Single(h.Bridge.PopoutRequests);
        Assert.Equal((PluginId, "main", true), (request.PluginId, request.MenuId, request.PoppedOut));
        Assert.StartsWith("屏幕共享 - 对方 长", request.Title);
        Assert.Equal(UiSetViewportPopoutParams.MaxTitleLength, request.Title!.Length);
        Assert.DoesNotContain(request.Title, char.IsControl);

        var restored = await conn.SendRequestAsync<UiSetViewportPopoutResult>(IpcMethods.UiSetViewportPopout,
            new UiSetViewportPopoutParams { MenuId = "main", PoppedOut = false, Title = "\u0001\u0002" });
        Assert.False(restored!.PoppedOut);
        Assert.Equal(("main", false, (string?)null), (h.Bridge.PopoutRequests.Last().MenuId, h.Bridge.PopoutRequests.Last().PoppedOut, h.Bridge.PopoutRequests.Last().Title));

        // 宿主侧错误（该菜单没有 viewport 槽位）原样返回给插件
        Assert.Contains("没有可弹出的画面", await PopoutError(new UiSetViewportPopoutParams { MenuId = NoViewportMenu, PoppedOut = true }));

        // 宿主 → 插件：状态变化通知
        await h.Manager.SendViewportPopoutChangedAsync(PluginId, "main", true);
        await h.Manager.SendViewportPopoutChangedAsync(PluginId, "main", false);
        await WaitUntilAsync(() => h.HostNotifications.Count(n => n.Method == IpcMethods.EventViewportPopoutChanged) >= 2);
        var changes = h.HostNotifications
            .Where(n => n.Method == IpcMethods.EventViewportPopoutChanged)
            .Select(n => n.Params!.Value.Deserialize<EventViewportPopoutChangedParams>(IpcJsonContext.Options)!)
            .ToArray();
        Assert.Equal([("main", true), ("main", false)], changes.Select(c => (c.MenuId, c.PoppedOut)));

        // 未运行的插件：静默忽略
        await h.Manager.SendViewportPopoutChangedAsync("not.running", "main", true);

        // 停止插件：通知界面层关闭它的独立窗口
        await h.Manager.StopPluginAsync(PluginId);
        Assert.Contains(PluginId, h.Bridge.Stopped);
    }

    [Fact]
    public async Task ViewportCursor_InvalidNotificationsIgnored_ValidOnesArriveInOrder()
    {
        await using var h = await Harness.StartAsync("tok-cursor");
        var conn = h.Connection;

        UiViewportCursorParams Valid(int i) => new()
        {
            MenuId = "main",
            Mode = i % 2 == 0 ? ViewportCursorModes.System : ViewportCursorModes.Overlay,
            Visible = true,
            X = i / 100.0,
            Y = 0.5,
            ShapeId = 1,
            Shape = i == 0 ? new ViewportCursorShape { Width = 16, Height = 16, HotspotX = 1, HotspotY = 1, Png = CursorTestPng.Base64(16, 16) } : null
        };

        // 非法：模式未知、shape_id 为负、形状尺寸 / 热点越界、PNG 过大、菜单不属于该插件
        await conn.SendNotificationAsync(IpcMethods.UiViewportCursor, new UiViewportCursorParams { MenuId = "main", Mode = "weird" });
        await conn.SendNotificationAsync(IpcMethods.UiViewportCursor, new UiViewportCursorParams { MenuId = "main", ShapeId = -1 });
        await conn.SendNotificationAsync(IpcMethods.UiViewportCursor, new UiViewportCursorParams
        {
            MenuId = "main", ShapeId = 2, Shape = new ViewportCursorShape { Width = 0, Height = 16, Png = "AA==" }
        });
        await conn.SendNotificationAsync(IpcMethods.UiViewportCursor, new UiViewportCursorParams
        {
            MenuId = "main", ShapeId = 2, Shape = new ViewportCursorShape { Width = 16, Height = 16, HotspotX = 16, Png = "AA==" }
        });
        await conn.SendNotificationAsync(IpcMethods.UiViewportCursor, new UiViewportCursorParams
        {
            MenuId = "main", ShapeId = 2, Shape = new ViewportCursorShape { Width = 16, Height = 16, Png = new string('A', ViewportCursorShape.MaxPngBase64Length + 4) }
        });
        await conn.SendNotificationAsync(IpcMethods.UiViewportCursor, new UiViewportCursorParams { MenuId = "other", Mode = ViewportCursorModes.System });
        // 坐标为非有限值的 JSON（System.Text.Json 默认无法写出 NaN，按字符串数字发送）
        await conn.SendNotificationAsync(IpcMethods.UiViewportCursor, JsonDocument.Parse("""{"menu_id":"main","mode":"system","x":"NaN","y":0}""").RootElement);
        await conn.SendNotificationAsync(IpcMethods.UiViewportCursor, JsonDocument.Parse("""{"menu_id":"main","mode":["system"]}""").RootElement);

        const int count = 40;
        for (int i = 0; i < count; i++)
        {
            await conn.SendNotificationAsync(IpcMethods.UiViewportCursor, Valid(i));
        }
        await WaitUntilAsync(() => h.Bridge.Cursors.Count >= count);
        await Task.Delay(200);

        var received = h.Bridge.Cursors.ToArray();
        Assert.Equal(count, received.Length);
        Assert.All(received, r => Assert.Equal(PluginId, r.PluginId));
        Assert.All(received, r => Assert.Equal("main", r.Cursor.MenuId));
        // 按发送顺序到达（宿主按到达顺序处理光标通知）
        Assert.Equal(Enumerable.Range(0, count).Select(i => i / 100.0), received.Select(r => r.Cursor.X));
        Assert.NotNull(received[0].Cursor.Shape);
        Assert.Equal(16, received[0].Cursor.Shape!.Width);
        Assert.All(received.Skip(1), r => Assert.Null(r.Cursor.Shape));
    }

    [Fact]
    public async Task PipeDisconnect_NotifiesBridgeThatPluginStopped()
    {
        await using var h = await Harness.StartAsync("tok-disconnect");
        Assert.Empty(h.Bridge.Stopped);
        await h.DisconnectAsync();
        await WaitUntilAsync(() => h.Bridge.Stopped.Contains(PluginId));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("等待条件超时。");
            }
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task AttachSurface_ValidatesMenuAndPath_AndFramesReachBridge()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"et_vp_ipc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        var bridge = new RecordingBridge();
        using var guard = new UnixChildProcessGuard(null, registerSignalHandlers: false);
        var networks = new List<HostNetworkStatus>();
        await using var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
        var pipeName = $"et_vp_{Guid.NewGuid():N}"[..20];

        try
        {
            await using var pm = new PluginManager(guard, () => networks, _ => [], discovery, bridge, pipeName, temp);
            Assert.Equal(PipeEndpoint.ToArgument(pipeName), pm.PipeFullName);
            pm.StartServer();
            pm.SetInstalledPlugins([new InstalledPluginInfo
            {
                Manifest = new PluginManifest
                {
                    Id = PluginId,
                    Name = "画面",
                    Entry = "Vp.exe",
                    Platforms = [.. PluginPlatforms.Official],
                    Menus = [new PluginMenuSpec { Id = "main", Title = "画面 - 主页" }]
                },
                DirectoryPath = temp,
                Enabled = true
            }]);
            const string token = "tok-123";
            pm.RegisterExpectedTokenForExternalClient(PluginId, token);

            await using var client = new NamedPipeClientStream(".", PipeEndpoint.NormalizeName(pm.PipeFullName), PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(5000);
            await using var conn = new JsonRpcPipeConnection(client);
            conn.Start(null, null);

            // 握手前的通知被忽略
            await conn.SendNotificationAsync(IpcMethods.UiViewportFrame, new UiViewportFrameParams { MenuId = "main", Slot = 0, Seq = 1, Width = 4, Height = 4 });
            // 宿主并发处理收到的各条消息：稍等，确保这条通知在握手之前处理完
            await Task.Delay(300);
            await conn.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams { PluginId = PluginId, Token = token });

            var host = await conn.SendRequestAsync<UiGetViewportHostResult>(IpcMethods.UiGetViewportHost, new UiGetViewportHostParams { MenuId = "main" });
            Assert.Equal(ViewportModes.SharedMemory, host!.Mode);

            var framePath = Path.Combine(temp, "frame.bin");
            using var writer = ViewportSharedBuffer.CreateWriter(framePath, 8, 8);

            async Task<string> AttachError(string menuId, string path)
            {
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    conn.SendRequestAsync<JsonElement>(IpcMethods.UiAttachViewportSurface, new UiAttachViewportSurfaceParams { MenuId = menuId, Path = path }));
                return ex.Message;
            }

            Assert.Contains("不属于", await AttachError("other-menu", framePath));
            Assert.Contains("绝对路径", await AttachError("main", "frame.bin"));
            Assert.Contains("绝对路径", await AttachError("main", ""));
            Assert.Contains("普通文件", await AttachError("main", Path.Combine(temp, "missing.bin")));
            Assert.Contains("普通文件", await AttachError("main", temp));
            var small = Path.Combine(temp, "small.bin");
            File.WriteAllBytes(small, new byte[16]);
            Assert.Contains("普通文件", await AttachError("main", small));
            Assert.Empty(bridge.Attached);

            var ok = await conn.SendRequestAsync<JsonElement>(IpcMethods.UiAttachViewportSurface, new UiAttachViewportSurfaceParams { MenuId = "main", Path = framePath });
            Assert.True(ok.GetProperty("ok").GetBoolean());
            var attached = Assert.Single(bridge.Attached);
            Assert.Equal((PluginId, "main", Path.GetFullPath(framePath)), attached);

            // 非法通知被忽略：槽位越界、seq 非正、尺寸非法、菜单不属于该插件
            await conn.SendNotificationAsync(IpcMethods.UiViewportFrame, new UiViewportFrameParams { MenuId = "main", Slot = 3, Seq = 1, Width = 4, Height = 4 });
            await conn.SendNotificationAsync(IpcMethods.UiViewportFrame, new UiViewportFrameParams { MenuId = "main", Slot = 0, Seq = 0, Width = 4, Height = 4 });
            await conn.SendNotificationAsync(IpcMethods.UiViewportFrame, new UiViewportFrameParams { MenuId = "main", Slot = 0, Seq = 1, Width = 0, Height = 4 });
            await conn.SendNotificationAsync(IpcMethods.UiViewportFrame, new UiViewportFrameParams { MenuId = "other", Slot = 0, Seq = 1, Width = 4, Height = 4 });

            var (slot, seq) = writer.WriteFrame(new byte[8 * 8 * 4], 8, 8, 32);
            await conn.SendNotificationAsync(IpcMethods.UiViewportFrame, new UiViewportFrameParams { MenuId = "main", Slot = slot, Seq = seq, Width = 8, Height = 8 });
            var frame = await bridge.FrameSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(300);

            var received = Assert.Single(bridge.Frames);
            Assert.Equal(PluginId, received.PluginId);
            Assert.Equal("main", received.MenuId);
            Assert.Equal((slot, seq, 8, 8), (frame.Slot, frame.Seq, frame.Width, frame.Height));
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    [Theory]
    [InlineData(0, 1, 1, 1, true)]
    [InlineData(2, 5, 640, 360, true)]
    [InlineData(-1, 1, 1, 1, false)]
    [InlineData(3, 1, 1, 1, false)]
    [InlineData(0, 0, 1, 1, false)]
    [InlineData(0, 1, 0, 1, false)]
    [InlineData(0, 1, 1, -2, false)]
    public void IsValidViewportFrame(int slot, long seq, int width, int height, bool expected)
    {
        Assert.Equal(expected, PluginManager.IsValidViewportFrame(new UiViewportFrameParams { MenuId = "m", Slot = slot, Seq = seq, Width = width, Height = height }));
        Assert.False(PluginManager.IsValidViewportFrame(new UiViewportFrameParams { MenuId = "", Slot = 0, Seq = 1, Width = 1, Height = 1 }));
    }
}
