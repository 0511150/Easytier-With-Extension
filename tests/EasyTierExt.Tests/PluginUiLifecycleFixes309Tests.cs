using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 3.0.9 UI 生命周期与渲染修复单元测试：
/// 1. 切页离开带浮层的插件页面时静默关闭浮层、不向插件回传 dismiss；
/// 2. 分组页签记忆跨 DeclarativePluginRenderer 重建保留（含动态 tab:&lt;id&gt; 切换）；
/// 3. 普通 button 经对象缓存值 { label, disabled, danger, style } 重建后完整恢复；
/// 4. PluginAssetStore.Bind 换绑同一控件后旧资源更新不再误触发回调，插件退出时安全释放解码位图；
/// 5. 插件崩溃关闭独立窗口 &amp; 热重启延迟到达的 OnPluginStopped 不误清运行中资源；
/// 6. 分离到独立窗口的插件页允许 OpenPathAsync，ViewportPopoutWindow 收回与焦点恢复。
/// </summary>
public sealed class PluginUiLifecycleFixes309Tests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"et_ui309_test_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dataDir))
            {
                Directory.Delete(_dataDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static void Settle(Window? window = null, int rounds = 4)
    {
        for (int i = 0; i < rounds; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            window?.UpdateLayout();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static JsonElement J(object value) => JsonSerializer.SerializeToElement(value);

    private MainWindow CreateMainWindow() =>
        new(new MainWindowOptions { DataRootDirectory = _dataDir, StartBackgroundServices = false });

    private static PluginManager GetPluginManager(MainWindow window) =>
        (PluginManager)typeof(MainWindow).GetField("_pluginManager", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;

    private static async Task<(PluginManager Pm, JsonRpcPipeConnection Conn, ConcurrentQueue<EventUiActionParams> Actions, Func<Task> Disconnect)>
        ConnectFakePluginAsync(MainWindow main, string pluginId, string menuId)
    {
        var pm = GetPluginManager(main);
        pm.StartServer();
        pm.SetInstalledPlugins([new InstalledPluginInfo
        {
            Manifest = new PluginManifest
            {
                Id = pluginId,
                Name = "测试插件",
                Entry = "Fake.exe",
                Platforms = [.. PluginPlatforms.Official],
                Menus = [new PluginMenuSpec { Id = menuId, Title = "主页" }]
            },
            DirectoryPath = Path.GetTempPath(),
            Enabled = true
        }]);
        pm.RegisterExpectedTokenForExternalClient(pluginId, "tok-309");

        var client = new NamedPipeClientStream(".", PipeEndpoint.NormalizeName(pm.PipeFullName), PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        var conn = new JsonRpcPipeConnection(client);
        var actions = new ConcurrentQueue<EventUiActionParams>();
        conn.Start(null, (method, param) =>
        {
            if (method == IpcMethods.EventUiAction && param is { } el)
            {
                var action = el.Deserialize<EventUiActionParams>();
                if (action is not null) actions.Enqueue(action);
            }
            return Task.CompletedTask;
        });

        await conn.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams
        {
            PluginId = pluginId,
            Token = "tok-309"
        });

        return (pm, conn, actions, async () =>
        {
            await conn.DisposeAsync();
            await client.DisposeAsync();
        });
    }

    private static byte[] CreateValidPngBytes(Color color) => GenericComponentsTests.Png(4, 4, color);

    // ---------------- 1. 切页静默关闭浮层 ----------------

    [AvaloniaFact]
    public async Task NavigatingAwayFromPluginPageWithOpenOverlay_ClosesSilentlyWithoutSendingDismiss()
    {
        var main = CreateMainWindow();
        main.Show();
        Func<Task>? disconnect = null;
        try
        {
            Settle(main);
            const string pluginId = "overlay.nav.309";
            const string menuId = "main";
            var (_, conn, actions, disc) = await ConnectFakePluginAsync(main, pluginId, menuId);
            disconnect = disc;

            var schema = new UiPageSchema
            {
                Sections =
                [
                    new UiSection
                    {
                        Id = "top", Compact = true,
                        Items = [new UiItem { Key = "btn_open", Type = "button", Label = "打开浮层" }]
                    },
                    new UiSection
                    {
                        Id = "settings", Title = "设置面板", Overlay = "btn_open",
                        Items = [new UiItem { Key = "sw", Type = "switch", Label = "启用" }]
                    }
                ]
            };

            await conn.SendRequestAsync<object?>(IpcMethods.UiSetSchema, new UiSetSchemaParams
            {
                MenuId = menuId,
                Schema = schema
            });
            main.NavigateTo($"plugin:{pluginId}:{menuId}");
            Settle(main);

            var popup = Assert.Single(main.ContentHost.Children.OfType<Popup>());
            Assert.True(popup.IsOpen);

            // 切换到核心页面：浮层必须静默关闭，且不能向插件回传 dismiss
            main.NavigateTo("core:overview");
            Settle(main);
            await Task.Delay(50);
            Settle(main);

            Assert.False(popup.IsOpen);
            Assert.Empty(main.ContentHost.Children.OfType<Popup>());
            Assert.DoesNotContain(actions, a => a.Action == UiOverlay.DismissAction);
        }
        finally
        {
            if (disconnect is not null) await disconnect();
            await main.ShutdownAndExitAsync();
        }
    }

    // ---------------- 2. 分组页签记忆跨渲染器实例保留 ----------------

    [AvaloniaFact]
    public void SectionTabs_SelectedTabPersistsAcrossNewRendererInstances()
    {
        var window = new Window { Width = 900, Height = 600 };
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        string pluginId = $"tabs-mem-{Guid.NewGuid():N}";
        const string menuId = "main";

        static UiPageSchema MakeSchema(string? activeTab = null) => new()
        {
            Sections =
            [
                new UiSection
                {
                    Id = "sec", Title = "分组", ActiveTab = activeTab,
                    Tabs = [new UiTab { Id = "t1", Label = "页签一" }, new UiTab { Id = "t2", Label = "页签二" }],
                    Items =
                    [
                        new UiItem { Key = "v1", Type = "text", Tab = "t1", Value = J("内容一") },
                        new UiItem { Key = "v2", Type = "text", Tab = "t2", Value = J("内容二") }
                    ]
                }
            ]
        };

        // 第一个渲染器：用户点击切换到 t2
        var r1 = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport);
        var root1 = r1.Render(pluginId, menuId, MakeSchema(), null);
        window.Content = root1;
        window.Show();
        Settle(window);

        var tab2Btn = root1.GetVisualDescendants().OfType<Button>()
            .Single(b => Equals(b.Tag, DeclarativePluginRenderer.TabButtonTagPrefix + "t2"));
        tab2Btn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Settle(window);

        Assert.True(root1.GetVisualDescendants().OfType<Control>()
            .Single(c => Equals(c.Tag, DeclarativePluginRenderer.TabPanelTagPrefix + "t2")).IsVisible);
        Assert.False(root1.GetVisualDescendants().OfType<Control>()
            .Single(c => Equals(c.Tag, DeclarativePluginRenderer.TabPanelTagPrefix + "t1")).IsVisible);

        // 模拟切页返回 / 整页重建：全新的 DeclarativePluginRenderer 实例仍记住 t2
        var r2 = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport);
        var root2 = r2.Render(pluginId, menuId, MakeSchema(), null);
        window.Content = root2;
        Settle(window);

        Assert.True(root2.GetVisualDescendants().OfType<Control>()
            .Single(c => Equals(c.Tag, DeclarativePluginRenderer.TabPanelTagPrefix + "t2")).IsVisible);
        Assert.False(root2.GetVisualDescendants().OfType<Control>()
            .Single(c => Equals(c.Tag, DeclarativePluginRenderer.TabPanelTagPrefix + "t1")).IsVisible);

        // 插件通过 ui.updateValues 下发 tab:<sectionId> 切换回 t1，再建第三个渲染器也记住 t1
        r2.ApplyValues(new Dictionary<string, JsonElement> { [UiTabsKey.Key("sec")] = J("t1") });
        Settle(window);

        var r3 = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport);
        var root3 = r3.Render(pluginId, menuId, MakeSchema(), null);
        window.Content = root3;
        Settle(window);

        Assert.True(root3.GetVisualDescendants().OfType<Control>()
            .Single(c => Equals(c.Tag, DeclarativePluginRenderer.TabPanelTagPrefix + "t1")).IsVisible);
        Assert.False(root3.GetVisualDescendants().OfType<Control>()
            .Single(c => Equals(c.Tag, DeclarativePluginRenderer.TabPanelTagPrefix + "t2")).IsVisible);

        // Schema 显式指定 ActiveTab 时优先于静态记忆
        var r4 = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport);
        var root4 = r4.Render(pluginId, menuId, MakeSchema(activeTab: "t2"), null);
        window.Content = root4;
        Settle(window);

        Assert.True(root4.GetVisualDescendants().OfType<Control>()
            .Single(c => Equals(c.Tag, DeclarativePluginRenderer.TabPanelTagPrefix + "t2")).IsVisible);

        window.Close();
    }

    // ---------------- 3. 普通 button 对象格式缓存值恢复 ----------------

    [AvaloniaFact]
    public void PlainButton_RestoresObjectCachedValueOnNewRenderer()
    {
        var window = new Window { Width = 900, Height = 500 };
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport);

        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "sec", Title = "按钮恢复",
                    Items =
                    [
                        new UiItem { Key = "btn_danger", Type = "button", Label = "初始危险", Disabled = false, Danger = false },
                        new UiItem { Key = "btn_success", Type = "button", Label = "初始成功", Disabled = false }
                    ]
                }
            ]
        };

        var cached = new Dictionary<string, JsonElement>
        {
            ["btn_danger"] = J(new { label = "已停用危险", disabled = true, danger = true, style = "accent" }),
            ["btn_success"] = J(new { label = "已就绪", disabled = false, style = UiItemStyles.Success })
        };

        var root = renderer.Render("btn-restore-309", "m", schema, cached);
        window.Content = root;
        window.Show();
        Settle(window);

        var buttons = root.GetVisualDescendants().OfType<Button>().ToList();
        var dangerBtn = buttons.Single(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "已停用危险"));
        var successBtn = buttons.Single(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "已就绪"));

        Assert.False(dangerBtn.IsEnabled);
        var dangerBg = Assert.IsType<SolidColorBrush>(dangerBtn.Background);
        Assert.Equal(DeclarativePluginRenderer.ButtonFill(danger: true, style: "accent", primary: false), dangerBg.Color);

        Assert.True(successBtn.IsEnabled);
        var successBg = Assert.IsType<SolidColorBrush>(successBtn.Background);
        Assert.Equal(DeclarativePluginRenderer.ButtonFill(danger: false, style: UiItemStyles.Success, primary: false), successBg.Color);

        window.Close();
    }

    // ---------------- 4. PluginAssetStore.Bind 换绑 & 退出位图清理 ----------------

    [AvaloniaFact]
    public async Task AssetStore_RebindingControlDropsOldBinding_AndRemoveAllDisposesBitmaps()
    {
        var store = new PluginAssetStore();
        const string pluginId = "asset-rebind-309";
        byte[] pngA = CreateValidPngBytes(Colors.Red);
        byte[] pngB = CreateValidPngBytes(Colors.Green);

        store.Put(pluginId, [("a", pngA), ("b", pngB)]);
        var target = new Image();
        int hitsA = 0;
        int hitsB = 0;

        store.Bind(pluginId, "a", target, () => hitsA++);
        store.Bind(pluginId, "b", target, () => hitsB++);

        // 更新旧资源 a：不再触发旧回调或当前回调
        store.Put(pluginId, [("a", CreateValidPngBytes(Colors.Blue))]);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, hitsA);
        Assert.Equal(0, hitsB);

        // 更新当前绑定的资源 b：正常触发一次
        store.Put(pluginId, [("b", CreateValidPngBytes(Colors.Yellow))]);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, hitsA);
        Assert.Equal(1, hitsB);

        // 删除超过 4 个资源（覆盖 DropDecodedLocked 的 HashSet 分支）并验证 Remove(pluginId, null) 安全清理
        var batch = Enumerable.Range(0, 6).Select(i => ($"k{i}", CreateValidPngBytes(Colors.White))).ToList();
        store.Put(pluginId, batch);
        var bitmaps = new List<Bitmap>();
        foreach (var (id, _) in batch)
        {
            var bmp = await store.LoadAsync(pluginId, id);
            if (bmp is not null) bitmaps.Add(bmp);
        }

        store.Remove(pluginId, null);
        Assert.Equal(0, store.Count(pluginId));
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(30);
        Dispatcher.UIThread.RunJobs();

        // 若当前测试环境解码了位图（Skia），Remove(pluginId, null) 应在 Background 优先级将其 Dispose
        foreach (var bmp in bitmaps)
        {
            Assert.ThrowsAny<Exception>(() => _ = bmp.PixelSize);
        }
    }

    // ---------------- 5. 插件崩溃关闭独立窗口 & 热重启防误清 ----------------

    [AvaloniaFact]
    public async Task OnPluginStopped_ClosesDetachedWindowsWhenStopped_AndSkipsCleanupIfRestarted()
    {
        var main = CreateMainWindow();
        main.Show();
        Func<Task>? disconnect = null;
        const string pluginId = "lifecycle.309";
        const string menuId = "main";
        try
        {
            Settle(main);

            // 场景 A：插件已停止（GetRunningDuration 为 null），OnPluginStopped 必须关闭已分离的 PluginPageWindow
            var detached = main.OpenPluginWindow(pluginId, menuId);
            Settle(main);
            Assert.Single(main.PluginWindows);

            bool closed = false;
            detached.Closed += (_, _) => closed = true;

            main.OnPluginStopped(pluginId);
            Settle(main);

            Assert.True(closed);
            Assert.Empty(main.PluginWindows);

            // 场景 B：插件仍在运行（模拟停用后立刻热重启，旧实例 UI 回调延迟到达），不能关闭新实例的独立窗口与新资产
            var (_, conn, _, disc) = await ConnectFakePluginAsync(main, pluginId, menuId);
            disconnect = disc;
            var pm = GetPluginManager(main);
            Assert.NotNull(pm.GetRunningDuration(pluginId));

            var restartedWindow = main.OpenPluginWindow(pluginId, menuId);
            Settle(main);
            Assert.Single(main.PluginWindows);

            // 投递 OnPluginStopped；在 UI 队列尚未执行前新实例写入资产（模拟同步 Remove 后新实例写入资产、延迟 UI 回调随后执行）
            main.OnPluginStopped(pluginId);
            PluginAssetStore.Shared.Put(pluginId, [("fresh", CreateValidPngBytes(Colors.Cyan))]);
            Settle(main);

            // 运行中时 UI 回调跳过清理：独立窗口仍然保留且未关闭，新实例资产也未受影响
            Assert.Single(main.PluginWindows);
            Assert.Same(restartedWindow, main.PluginWindows.Values.Single());
            Assert.True(PluginAssetStore.Shared.Contains(pluginId, "fresh"));
        }
        finally
        {
            PluginAssetStore.Shared.Remove(pluginId, null);
            if (disconnect is not null) await disconnect();
            await main.ShutdownAndExitAsync();
        }
    }

    // ---------------- 6. 分离窗口 OpenPathAsync 与 ViewportPopoutWindow 收回/聚焦 ----------------

    [AvaloniaFact]
    public async Task DetachedPluginWindow_AllowsOpenPath_AndPopoutRestoresToDetachedWindow()
    {
        var main = CreateMainWindow();
        main.Show();
        try
        {
            Settle(main);
            const string pluginId = "detached.ops.309";
            const string menuId = "main";

            // 未打开也未分离时拒绝 OpenPathAsync
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                main.OpenPathAsync(pluginId, menuId, Path.Combine(_dataDir, "missing-file.txt"), reveal: false));

            // 分离到独立窗口后允许 OpenPathAsync（绕过“不在当前页面”拦截，进入 PlatformShell.OpenPath 对缺失路径抛出 FileNotFoundException）
            var pageWindow = main.OpenPluginWindow(pluginId, menuId);
            Settle(main);
            Assert.NotEqual($"plugin:{pluginId}:{menuId}", main.ActiveRoute);
            await Assert.ThrowsAsync<FileNotFoundException>(() =>
                main.OpenPathAsync(pluginId, menuId, Path.Combine(_dataDir, "missing-file.txt"), reveal: false));
            pageWindow.Close();
            Settle(main);
        }
        finally
        {
            await main.ShutdownAndExitAsync();
        }

        // ViewportHostController: 页面已分离到独立窗口时，弹出 ViewportPopoutWindow 后再收回，应保持 visible = true
        var hostMain = new Window { Width = 800, Height = 600 };
        var detachedPageWin = new Window { Width = 900, Height = 600 };
        var events = new List<EventViewportChangedParams>();
        using var controller = new ViewportHostController(hostMain, (_, a) => { events.Add(a); return Task.CompletedTask; }, null, ViewportHostMode.SharedMemory);
        hostMain.Show();
        controller.SetPageDetached("vp-plug", "main", true);
        detachedPageWin.Content = controller.CreateViewportElement("vp-plug", "main");
        detachedPageWin.Show();
        Settle(detachedPageWin);

        Assert.True(controller.SetPopout("vp-plug", "main", true, "独立画面"));
        var popout = controller.GetPopoutWindow("vp-plug", "main")!;
        Settle(popout);

        events.Clear();
        Assert.False(controller.SetPopout("vp-plug", "main", false, null));
        Settle(detachedPageWin);

        Assert.Contains(events, e => e.MenuId == "main" && e.Visible);
        Assert.False(events.Last(e => e.MenuId == "main").Visible == false);

        detachedPageWin.Close();
        hostMain.Close();
    }

    [AvaloniaFact]
    public void ViewportPopoutWindow_FocusesNestedSharedMemoryControlInSharedTextureMode()
    {
        var main = new Window { Width = 800, Height = 600 };
        using var controller = new ViewportHostController(main, (_, _) => Task.CompletedTask, null, ViewportHostMode.SharedTexture);
        main.Content = controller.CreateViewportElement("tex-plug", "main");
        main.Show();
        Settle(main);

        Assert.True(controller.SetPopout("tex-plug", "main", true, "纹理画面"));
        var popout = controller.GetPopoutWindow("tex-plug", "main")!;
        Settle(popout);

        var panel = Assert.IsType<Panel>(popout.Element);
        var nested = Assert.Single(panel.Children.OfType<SharedMemoryViewportControl>());
        Assert.True(nested.IsFocused);

        popout.Close();
        main.Close();
    }
}
