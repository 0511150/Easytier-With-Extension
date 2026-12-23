using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>主程序 2.1.0 的通用组件：分组页签、可选中缩略图网格、图片资源、图表类型、树形列表、自绘画布、带按钮的通知。</summary>
public class GenericComponentsTests
{
    internal sealed class Harness : IDisposable
    {
        public readonly Window Window;
        public readonly ViewportHostController Viewport;
        public readonly DeclarativePluginRenderer Renderer;
        public readonly List<EventUiActionParams> Actions = [];
        public Control Root = null!;

        public Harness(double width = 900, double height = 600)
        {
            Window = new Window { Width = width, Height = height };
            Viewport = new ViewportHostController(Window, (_, _) => Task.CompletedTask);
            Renderer = new DeclarativePluginRenderer((_, _, a) => { Actions.Add(a); return Task.CompletedTask; }, Viewport);
        }

        public Control Render(UiPageSchema schema, string pluginId = "p", Dictionary<string, JsonElement>? cached = null)
        {
            Root = Renderer.Render(pluginId, "m", schema, cached);
            Window.Content = Root;
            Window.Show();
            Pump();
            return Root;
        }

        public void Pump(int rounds = 3)
        {
            for (int i = 0; i < rounds; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Window.UpdateLayout(); }
        }

        public void Click(Control target)
        {
            var p = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), Window)!.Value;
            Window.MouseDown(p, MouseButton.Left);
            Window.MouseUp(p, MouseButton.Left);
            Pump();
        }

        public IEnumerable<T> All<T>() where T : Visual => Root.GetVisualDescendants().OfType<T>();

        public void Dispose()
        {
            Window.Close();
            Viewport.Dispose();
        }
    }

    private static JsonElement J(object v) => JsonSerializer.SerializeToElement(v);

    // ---------------- 分组页签 ----------------

    private static UiPageSchema TabsSchema(string layout = "", string? activeTab = null) => new()
    {
        Sections =
        [
            new UiSection
            {
                Id = "panel", Title = "选源", Layout = layout, ActiveTab = activeTab,
                Tabs = [new UiTab { Id = "a", Label = "程序" }, new UiTab { Id = "b", Label = "屏幕", Badge = "2" }],
                Items =
                [
                    new UiItem { Key = "refresh", Type = "icon_button", Icon = UiIconNames.Refresh, Label = "刷新", Column = "left" },
                    new UiItem { Key = "ta", Type = "text", Tab = "a", Column = "left", Value = J("A 的内容") },
                    new UiItem { Key = "tb", Type = "text", Tab = "b", Column = "left", Value = J("B 的内容") },
                    new UiItem { Key = "ok", Type = "button", Label = "确定", Primary = true }
                ]
            }
        ]
    };

    [AvaloniaFact]
    public void IconButton_BusyShowsSpinnerAndRestoresIcon()
    {
        using var h = new Harness();
        h.Render(new UiPageSchema
        {
            Sections = [new UiSection { Id = "bar", Compact = true, Items = [new UiItem { Key = "refresh", Type = "icon_button", Icon = UiIconNames.Refresh, Label = "刷新", Column = "left" }] }]
        });
        var btn = h.All<Button>().Single(b => ToolTip.GetTip(b) as string == "刷新");
        Assert.True(btn.IsEnabled);
        // 刷新中：转圈、不可点、提示换成“正在刷新…”
        h.Renderer.ApplyValues(new Dictionary<string, JsonElement> { ["refresh"] = J(new { busy = true, disabled = true, label = "正在刷新…" }) });
        h.Pump();
        Assert.IsType<BusySpinner>(btn.Content);
        Assert.False(btn.IsEnabled);
        Assert.Equal("正在刷新…", ToolTip.GetTip(btn));
        // 读取期间只改 disabled 不会提前恢复可点
        h.Renderer.ApplyValues(new Dictionary<string, JsonElement> { ["refresh"] = J(new { disabled = false }) });
        h.Pump();
        Assert.False(btn.IsEnabled);
        h.Renderer.ApplyValues(new Dictionary<string, JsonElement> { ["refresh"] = J(new { busy = false, disabled = false, label = "刷新" }) });
        h.Pump();
        Assert.IsNotType<BusySpinner>(btn.Content);
        Assert.NotNull(btn.Content);
        Assert.True(btn.IsEnabled);
    }

    private static bool TextVisible(Harness h, string text) =>
        h.All<TextBlock>().Any(t => t.Text == text && t.IsEffectivelyVisible);

    private static Button TabButton(Harness h, string id) =>
        h.All<Button>().Single(b => (b.Tag as string) == DeclarativePluginRenderer.TabButtonTagPrefix + id);

    [AvaloniaFact]
    public void Tabs_SwitchLocallyRaiseActionAndFollowUpdates()
    {
        using var h = new Harness();
        h.Render(TabsSchema());
        Assert.True(TextVisible(h, "A 的内容"));
        Assert.False(TextVisible(h, "B 的内容"));
        // 不带 tab 的主按钮始终显示；页签行前的图标按钮排在页签行右侧
        Assert.True(TextVisible(h, "确定"));
        Assert.Contains(h.All<Button>(), b => ToolTip.GetTip(b) as string == "刷新");
        Assert.True(TextVisible(h, "2"));

        TabButton(h, "b").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        h.Pump();
        Assert.True(TextVisible(h, "B 的内容"));
        Assert.False(TextVisible(h, "A 的内容"));
        var a = Assert.Single(h.Actions);
        Assert.Equal(("panel", "tab", "b"), (a.Key, a.Action, a.Value?.GetString()));

        // 插件切换页签、更新计数小标签（不回传操作）
        h.Renderer.ApplyValues(new Dictionary<string, JsonElement>
        {
            [UiTabsKey.Key("panel")] = J("a"),
            [UiTabsKey.BadgeKey("panel", "b")] = J("")
        });
        h.Pump();
        Assert.True(TextVisible(h, "A 的内容"));
        Assert.False(TextVisible(h, "2"));
        Assert.Single(h.Actions);
    }

    [AvaloniaFact]
    public void Tabs_RememberUserChoiceAcrossRenderUnlessPluginGivesActiveTab()
    {
        using var h = new Harness();
        h.Render(TabsSchema());
        TabButton(h, "b").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        h.Render(TabsSchema());
        Assert.True(TextVisible(h, "B 的内容"));
        h.Render(TabsSchema(activeTab: "a"));
        Assert.True(TextVisible(h, "A 的内容"));
    }

    [AvaloniaFact]
    public void Tabs_InSplitLayoutApplyToLeftColumnOnly()
    {
        using var h = new Harness(1000, 600);
        h.Render(TabsSchema(layout: "split"));
        Assert.True(TextVisible(h, "A 的内容"));
        Assert.False(TextVisible(h, "B 的内容"));
        Assert.True(TextVisible(h, "确定"));
        TabButton(h, "b").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        h.Pump();
        Assert.True(TextVisible(h, "B 的内容"));
    }

    // ---------------- 可选中缩略图网格 ----------------

    [AvaloniaFact]
    public void TileGrid_SelectableHighlightsAndRaisesSelect()
    {
        using var h = new Harness(900, 600);
        var tiles = new object[]
        {
            new { id = "w1", title = "记事本", subtitle = "进程: notepad" },
            new { id = "w2", title = "浏览器", selected = true },
            new { id = "w3", title = "终端" }
        };
        h.Render(new UiPageSchema
        {
            Sections = [new UiSection { Id = "s", Items = [new UiItem { Key = "g", Type = "tile_grid", Selectable = true, Min = 150, Value = J(tiles) }] }]
        });
        var borders = h.All<Border>().Where(b => b.Tag is "w1" or "w2" or "w3").ToDictionary(b => (string)b.Tag!);
        Assert.Equal(3, borders.Count);
        Assert.Equal(2, borders["w2"].BorderThickness.Left);
        Assert.Equal(1, borders["w1"].BorderThickness.Left);
        // min = 150：900 宽时自动多于两栏（三格同一行）
        Assert.Equal(borders["w1"].Bounds.Y, borders["w3"].Bounds.Y);
        Assert.Contains(h.All<TextBlock>(), t => t.Text == "记事本" && (t.Tag as string) == DeclarativePluginRenderer.TileTitleTag);

        h.Click(borders["w1"]);
        Assert.Equal(2, borders["w1"].BorderThickness.Left);
        Assert.Equal(1, borders["w2"].BorderThickness.Left);
        var a = Assert.Single(h.Actions);
        Assert.Equal(("g", "select", "w1"), (a.Key, a.Action, a.RowId));

        // 刷新列表时（插件没有标 selected）保留用户的选中项
        h.Renderer.ApplyValues(new Dictionary<string, JsonElement> { ["g"] = J(new object[] { new { id = "w1", title = "记事本" }, new { id = "w3", title = "终端" } }) });
        h.Pump();
        var w1 = h.All<Border>().Single(b => (b.Tag as string) == "w1");
        Assert.Equal(2, w1.BorderThickness.Left);
    }

    // ---------------- 图片资源 ----------------

    internal static byte[] Png(int w, int h, Color color)
    {
        using var bmp = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = bmp.Lock())
        {
            int v = color.A << 24 | color.R << 16 | color.G << 8 | color.B;
            var pixels = Enumerable.Repeat(v, fb.RowBytes / 4 * h).ToArray();
            System.Runtime.InteropServices.Marshal.Copy(pixels, 0, fb.Address, pixels.Length);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms);
        return ms.ToArray();
    }

    private static async Task WaitFor(Harness h, Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++)
        {
            h.Pump(1);
            await Task.Delay(20);
        }
        h.Pump();
    }

    [AvaloniaFact]
    public async Task Assets_ImageResolvesAssetRefAndReloadsOnReplace()
    {
        string plugin = "asset-test-" + Guid.NewGuid().ToString("N");
        try
        {
            PluginAssetStore.Shared.Put(plugin, [("logo", Png(8, 4, Colors.Red))]);
            // 图片解码需要真实绘制（Skia，设置 EASYTIER_UI_SHOTS 时）；无头桩绘制只检查资源存取
            if (AvaloniaTestApp.ShotDirectory is not null) await CheckImageReload(plugin);

            // 每个插件最多 512 个资源，超出时丢弃最早上传的
            PluginAssetStore.Shared.Put(plugin, Enumerable.Range(0, UiPutAssetsParams.MaxAssetsPerPlugin).Select(i => ($"a{i}", new byte[] { 1 })).ToList());
            Assert.False(PluginAssetStore.Shared.Contains(plugin, "logo"));
            Assert.Equal(UiPutAssetsParams.MaxAssetsPerPlugin, PluginAssetStore.Shared.Count(plugin));
        }
        finally
        {
            PluginAssetStore.Shared.Remove(plugin, null);
        }
        Assert.Equal(0, PluginAssetStore.Shared.Count(plugin));
    }

    private static async Task CheckImageReload(string plugin)
    {
        {
            using var h = new Harness();
            h.Render(new UiPageSchema
            {
                Sections = [new UiSection { Id = "s", Items = [new UiItem { Key = "img", Type = "image", Value = J(UiAssetRef.Of("logo")) }] }]
            }, plugin);
            var image = h.All<Image>().Single();
            await WaitFor(h, () => image.Source is not null);
            Assert.Equal(8, ((Bitmap)image.Source!).PixelSize.Width);

            // 同 id 重新上传：引用处自动刷新
            PluginAssetStore.Shared.Put(plugin, [("logo", Png(16, 4, Colors.Blue))]);
            await WaitFor(h, () => image.Source is Bitmap { PixelSize.Width: 16 });
            Assert.Equal(16, ((Bitmap)image.Source!).PixelSize.Width);
        }
    }

    [AvaloniaFact]
    public async Task Images_AllTilesAndCanvasImagesLoad()
    {
        if (AvaloniaTestApp.ShotDirectory is null) return; // 需要真实绘制（Skia）才能解码图片
        string plugin = "img-test-" + Guid.NewGuid().ToString("N");
        string b64 = Convert.ToBase64String(Png(32, 18, Colors.Gray));
        try
        {
            PluginAssetStore.Shared.Put(plugin, [("t3", Png(32, 18, Colors.Green))]);
            using var h = new Harness(900, 700);
            h.Render(new UiPageSchema
            {
                Sections =
                [
                    new UiSection
                    {
                        Id = "s",
                        Items =
                        [
                            new UiItem
                            {
                                Key = "g", Type = "tile_grid", Min = 150,
                                Value = J(new object[] { new { id = "1", image = b64 }, new { id = "2", image = b64 }, new { id = "3", image = UiAssetRef.Of("t3") } })
                            },
                            new UiItem
                            {
                                Key = "cv", Type = "canvas",
                                Value = J(new { width = 200, height = 100, shapes = new object[] { new { type = "image", x = 0, y = 0, w = 100, h = 50, src = b64 }, new { type = "image", x = 100, y = 0, w = 100, h = 50, src = UiAssetRef.Of("t3") } } })
                            }
                        ]
                    }
                ]
            }, plugin);
            var canvas = h.All<PluginCanvasView>().Single();
            await WaitFor(h, () => h.All<Image>().All(i => i.Source is not null) && canvas.LoadedImages == 2);
            Assert.Equal(3, h.All<Image>().Count(i => i.Source is not null));
            Assert.Equal(2, canvas.LoadedImages);

            // 画布上的图片确实画出来了（左半为灰色图片，不是占位底色）
            h.Pump();
            var (scale, ox, oy) = canvas.Transform();
            var at = canvas.TranslatePoint(new Point(ox + 50 * scale, oy + 25 * scale), h.Window)!.Value;
            using var frame = h.Window.CaptureRenderedFrame()!;
            var pixel = new byte[4];
            var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(4);
            try
            {
                frame.CopyPixels(new PixelRect((int)at.X, (int)at.Y, 1, 1), buffer, 4, 4);
                System.Runtime.InteropServices.Marshal.Copy(buffer, pixel, 0, 4);
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
            }
            Assert.InRange(pixel[0], 110, 150); // Colors.Gray = 128
        }
        finally
        {
            PluginAssetStore.Shared.Remove(plugin, null);
        }
    }

    [Fact]
    public void Assets_IdValidationAndRefParsing()
    {
        Assert.True(UiAsset.IsValidId("win:123"));
        Assert.True(UiAsset.IsValidId("thumb_a-1.png"));
        Assert.False(UiAsset.IsValidId("a/b"));
        Assert.False(UiAsset.IsValidId(""));
        Assert.False(UiAsset.IsValidId(new string('a', 129)));
        Assert.True(UiAssetRef.TryParse("asset:win:1", out var id));
        Assert.Equal("win:1", id);
        Assert.False(UiAssetRef.TryParse("iVBORw0KGgo=", out _));
        Assert.False(UiAssetRef.TryParse("asset:", out _));
    }

    // ---------------- 图表类型 ----------------

    [AvaloniaFact]
    public void Chart_BarSeriesDrawsBarsWithCategoryLabels()
    {
        using var h = new Harness(800, 500);
        var value = new
        {
            x_labels = new[] { "周一", "周二", "周三" },
            y_max = 100,
            series = new object[]
            {
                new { name = "上传", kind = "bar", points = new[] { new[] { 0.0, 10 }, new[] { 1.0, 50 }, new[] { 2.0, 200 } } },
                new { name = "下载", kind = "area", points = new[] { new[] { 0.0, 20 }, new[] { 1.0, 30 }, new[] { 2.0, 40 } } }
            }
        };
        h.Render(new UiPageSchema
        {
            Sections = [new UiSection { Id = "s", Items = [new UiItem { Key = "c", Type = "chart", Label = "流量", Value = J(value) }] }]
        });
        var bars = h.All<Rectangle>().ToList();
        Assert.Equal(3, bars.Count);
        // y_max 固定纵轴：超出的柱子截到顶部，不会超过绘图区
        Assert.True(bars.Max(b => b.Height) <= 210);
        var texts = h.All<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("周一", texts);
        Assert.Contains("周三", texts);
    }

    // ---------------- 树形列表 ----------------

    [AvaloniaFact]
    public void Tree_ToggleSelectAndActions()
    {
        using var h = new Harness(800, 500);
        var nodes = new object[]
        {
            new
            {
                id = "net", title = "家庭网络", subtitle = "3 个节点", icon = UiIconNames.Wifi,
                children = new object[]
                {
                    new { id = "pc", title = "台式机", status = "在线", tone = "success", actions = new object[] { new { id = "ping", label = "测速" } } }
                }
            },
            new { id = "lone", title = "单独节点" }
        };
        h.Render(new UiPageSchema
        {
            Sections = [new UiSection { Id = "s", Items = [new UiItem { Key = "t", Type = "tree", Value = J(nodes) }] }]
        });
        Assert.True(TextVisible(h, "家庭网络"));
        Assert.False(TextVisible(h, "台式机"));

        var toggle = h.All<Button>().Single(b => (b.Tag as string) == DeclarativePluginRenderer.TreeToggleTag);
        toggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        h.Pump();
        Assert.True(TextVisible(h, "台式机"));
        var a = Assert.Single(h.Actions);
        Assert.Equal(("t", "toggle", "net", true), (a.Key, a.Action, a.RowId, a.Value?.GetBoolean()));

        // 插件刷新数据时保留展开状态
        h.Renderer.ApplyValues(new Dictionary<string, JsonElement> { ["t"] = J(nodes) });
        h.Pump();
        Assert.True(TextVisible(h, "台式机"));

        var ping = h.All<Button>().Single(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "测速") || b.Content as string == "测速");
        ping.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(("t", "ping", "pc"), (h.Actions[^1].Key, h.Actions[^1].Action, h.Actions[^1].RowId));

        var row = h.All<Border>().Single(b => (b.Tag as string) == DeclarativePluginRenderer.TreeRowTagPrefix + "lone");
        h.Click(row);
        Assert.Equal(("t", "select", "lone"), (h.Actions[^1].Key, h.Actions[^1].Action, h.Actions[^1].RowId));
    }

    // ---------------- 自绘画布 ----------------

    [AvaloniaFact]
    public void Canvas_ClickAndDragRaiseEventsInLogicalCoordinates()
    {
        using var h = new Harness(820, 600);
        var value = new
        {
            width = 400,
            height = 200,
            shapes = new object[]
            {
                new { type = "rect", id = "box", x = 20, y = 20, w = 100, h = 60, fill = "#3B82F6", draggable = true, tip = "可拖动" },
                new { type = "circle", id = "dot", x = 300, y = 100, r = 30, fill = "#10B981" },
                new { type = "line", points = new[] { new[] { 120, 50 }, new[] { 270, 100 } }, stroke = "#9CA3AF", arrow = true },
                new { type = "text", x = 200, y = 180, text = "拓扑", align = "center" },
                new { type = "unknown", x = 1 }
            }
        };
        h.Render(new UiPageSchema
        {
            Sections = [new UiSection { Id = "s", Items = [new UiItem { Key = "cv", Type = "canvas", Value = J(value) }] }]
        });
        var canvas = h.All<PluginCanvasView>().Single();
        Assert.Equal(4, canvas.Shapes.Count);
        var (scale, ox, oy) = canvas.Transform();
        Assert.True(scale > 1);
        Point ToWindow(double x, double y) => canvas.TranslatePoint(new Point(ox + x * scale, oy + y * scale), h.Window)!.Value;

        // 点击圆形：回传 click + 逻辑坐标
        var dot = ToWindow(300, 100);
        h.Window.MouseDown(dot, MouseButton.Left);
        h.Window.MouseUp(dot, MouseButton.Left);
        var click = Assert.Single(h.Actions);
        Assert.Equal(("cv", "click", "dot"), (click.Key, click.Action, click.RowId));
        Assert.InRange(click.Value!.Value.GetProperty("x").GetDouble(), 299, 301);

        // 拖动矩形：宿主跟手移动，松开后回传 drag_end 与新位置
        var start = ToWindow(70, 50);
        h.Window.MouseDown(start, MouseButton.Left);
        h.Window.MouseMove(ToWindow(120, 80), RawInputModifiers.LeftMouseButton);
        h.Window.MouseMove(ToWindow(170, 110), RawInputModifiers.LeftMouseButton);
        h.Window.MouseUp(ToWindow(170, 110), MouseButton.Left);
        var drag = h.Actions[^1];
        Assert.Equal(("drag_end", "box"), (drag.Action, drag.RowId));
        Assert.InRange(drag.Value!.Value.GetProperty("x").GetDouble(), 118, 122);
        Assert.InRange(drag.Value!.Value.GetProperty("y").GetDouble(), 78, 82);
        Assert.InRange(canvas.Shapes[0].X, 118, 122);

        // 点空白处：row_id 为空
        var empty = ToWindow(200, 20);
        h.Window.MouseDown(empty, MouseButton.Left);
        h.Window.MouseUp(empty, MouseButton.Left);
        Assert.Null(h.Actions[^1].RowId);
        Assert.Equal("click", h.Actions[^1].Action);
    }

    [Fact]
    public void Canvas_HitTestLineUsesDistance()
    {
        var shape = PluginCanvasView.CanvasShape.Parse(J(new { type = "line", id = "l", x1 = 0, y1 = 0, x2 = 100, y2 = 0, stroke_width = 2 }))!;
        Assert.True(shape.Contains(new Point(50, 3), 4));
        Assert.False(shape.Contains(new Point(50, 20), 4));
        Assert.Null(PluginCanvasView.CanvasShape.Parse(J(new { type = "polygon" })));
    }

    // ---------------- 带按钮的通知、屏幕标签 ----------------

    [AvaloniaFact]
    public void Notification_ActionButtonsDismissAndReportId()
    {
        var window = new Window { Width = 600, Height = 100 };
        var bar = new TopBarNotification();
        window.Content = bar;
        window.Show();
        string? clicked = null;
        bar.Show("p", "文件共享", "已下载 a.zip", UiNotifySeverities.Success, TimeSpan.FromSeconds(6),
            [new UiNotifyAction { Id = "open", Label = "打开" }, new UiNotifyAction { Id = "reveal", Label = "位置" }], id => clicked = id);
        var buttons = bar.ActionButtons.ToList();
        Assert.Equal(2, buttons.Count);
        Assert.All(buttons, b => Assert.Equal(TopBarNotification.ActionButtonTag, b.Tag));
        buttons[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("reveal", clicked);
        Assert.False(bar.IsShowing);

        // 普通通知不带按钮
        bar.Show("p", "文件共享", "已刷新", UiNotifySeverities.Info, TimeSpan.FromSeconds(2));
        Assert.Empty(bar.ActionButtons);
        window.Close();
    }

    [Fact]
    public void PluginManager_SanitizesNotifyActionsAndScreenLabels()
    {
        var actions = PluginManager.SanitizeNotifyActions(
        [
            new UiNotifyAction { Id = "open", Label = "打开这个很长很长很长的文件名称" },
            new UiNotifyAction { Id = "", Label = "空 id" },
            new UiNotifyAction { Id = "b", Label = "  " },
            new UiNotifyAction { Id = "c", Label = "三" },
            new UiNotifyAction { Id = "d", Label = "四" }
        ]);
        Assert.Equal(UiNotifyParams.MaxActions, actions.Count);
        Assert.Equal("open", actions[0].Id);
        Assert.True(actions[0].Label.Length <= 12);

        var labels = PluginManager.SanitizeScreenLabels(
        [
            new UiScreenLabel { Text = "1", X = 0, Y = 0, W = 1920, H = 1080 },
            new UiScreenLabel { Text = "2", X = 0, Y = 0, W = 0, H = 0 },
            new UiScreenLabel { Text = "", Display = 0 },
            new UiScreenLabel { Text = "3", Display = 99 }
        ]);
        Assert.Equal("1", labels[0].Text);
        Assert.Equal(1920, labels[0].W);
        Assert.DoesNotContain(labels, l => l.Text.Length == 0);
        Assert.DoesNotContain(labels, l => l.W is 0);
    }

    // ---------------- 顶栏小标签、图标开关 ----------------

    private static UiPageSchema TitleSchema() => new()
    {
        Sections =
        [
            new UiSection
            {
                Id = "title", Layout = "title",
                Items =
                [
                    new UiItem { Key = "st", Type = "chips", Value = J(new[] { new { text = "未开启" }, new { text = "就绪" } }) },
                    new UiItem { Key = "caps", Type = "chips", Value = J(new[] { new { text = "H.264 SW", tip = "共享：H.264 软件编码" } }) },
                    new UiItem { Key = "ignored", Type = "text", Value = J("只允许 chips") }
                ]
            },
            new UiSection { Id = "body", Title = "页面", Items = [new UiItem { Key = "t", Type = "text", Value = J("正文") }] }
        ]
    };

    [AvaloniaFact]
    public void TitleChips_GoToTitleBarWithThinSeparators()
    {
        using var h = new Harness();
        var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, h.Viewport) { TitleBarSupported = true };
        var page = renderer.Render("p", "m", TitleSchema(), null);
        var title = Assert.IsAssignableFrom<Control>(renderer.TitleBarStatus);
        h.Window.Content = new StackPanel { Children = { title, page } };
        h.Window.Show();
        h.Pump();

        var titleTexts = title.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Equal(["未开启", "就绪", "H.264 SW"], titleTexts);
        // 页面里不再出现这些标签，非 chips 的控件被忽略
        Assert.DoesNotContain(page.GetVisualDescendants().OfType<TextBlock>(), t => t.Text is "未开启" or "H.264 SW" or "只允许 chips");
        var seps = title.GetVisualDescendants().OfType<Border>().Where(b => (b.Tag as string) == DeclarativePluginRenderer.TitleSeparatorTag).ToList();
        Assert.Equal(2, seps.Count);
        Assert.All(seps, s => Assert.True(s.IsVisible && s.Bounds.Width <= 1));

        // 刷新：清空第一组时连同它的竖线隐藏
        renderer.ApplyValues(new Dictionary<string, JsonElement> { ["st"] = J(Array.Empty<object>()) });
        h.Pump();
        Assert.Equal(["H.264 SW"], title.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList());
        Assert.Equal(1, seps.Count(s => s.IsVisible));
    }

    [AvaloniaFact]
    public void McpFilter_FitsSelectedTextAndMenuItems()
    {
        foreach (var (width, labels) in new[] { (92, new[] { "全部", "本机", "组网" }), (144, new[] { "All", "Local", "Network" }) })
        {
            using var h = new Harness();
            var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, h.Viewport) { TitleBarSupported = true };
            var filter = new UiItem
            {
                Key = "tab", Type = "select", Value = J(1), Width = width,
                Options = labels.Select((label, i) => new UiSelectOption { Label = label, Value = J(i), Tone = "info" }).ToList()
            };
            renderer.Render("p", "m", new UiPageSchema
            {
                Sections = [new UiSection { Id = "toolbar", Layout = "title", Items = [filter] }]
            }, null);
            var bar = Assert.IsAssignableFrom<Control>(renderer.TitleBarContent);
            h.Window.Content = bar;
            h.Window.Show();
            h.Pump();
            var combo = Assert.Single(bar.GetVisualDescendants().OfType<ComboBox>());
            Assert.Equal(width, combo.Bounds.Width);
            foreach (var item in combo.Items.OfType<ComboBoxItem>())
            {
                var label = new TextBlock { Text = (string)item.Content!, FontSize = combo.FontSize };
                label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Assert.True(label.DesiredSize.Width + combo.Padding.Left + combo.Padding.Right + 32 <= width, $"{label.Text}: {label.DesiredSize.Width} in {width}");
                Assert.True(label.DesiredSize.Height <= combo.Bounds.Height);
                Assert.True(label.DesiredSize.Width + item.Padding.Left + item.Padding.Right <= width);
            }
        }
    }

    [AvaloniaFact]
    public void FecSetting_HasOnlyLocalizedTitleAndSwitch()
    {
        var form = NetworkConfigForms.BuildGeneralForm(() => "", _ => { }, "host");
        var row = form.Children.OfType<Grid>().Single(g => g.Children.Any(c => Equals(c.Tag, NetworkConfigForms.FecSwitchTag)));
        Assert.Equal("前向纠错", Assert.IsType<TextBlock>(row.Children[0]).Text);
        Assert.Equal(2, row.Children.Count);
    }

    [AvaloniaFact]
    public void GeneralProtocolCombo_ShowsUdpKcpQuic_IndependentOfPeerProtocolCombo()
    {
        string toml = """
            instance_name = "n1"
            dhcp = true

            [network_identity]
            network_name = "demo"
            network_secret = "sec"

            [[peer]]
            uri = "wss://lan.05s.us:443"

            [flags]
            use_smoltcp = true
            bind_device = true
            """;

        var form = NetworkConfigForms.BuildGeneralForm(() => toml, updated => toml = updated, "host");
        var peerCombo = form.GetLogicalDescendants().OfType<ComboBox>().Single(c => Equals(c.Tag, NetworkConfigForms.PeerProtocolComboTag));
        var protoCombo = form.GetLogicalDescendants().OfType<ComboBox>().Single(c => Equals(c.Tag, NetworkConfigForms.ProtocolComboTag));
        var fecSwitch = form.GetLogicalDescendants().OfType<ToggleSwitch>().Single(s => Equals(s.Tag, NetworkConfigForms.FecSwitchTag));

        // 独立“协议”下拉明确显示 UDP / KCP / QUIC（不再显示 Default），并保持与 Peer 协议下拉相互独立
        Assert.Equal(["UDP", "KCP", "QUIC"], protoCombo.Items.OfType<ComboBoxItem>().Select(i => (string)i.Content!));
        Assert.Equal([NetworkFormValues.ProtocolUdp, NetworkFormValues.ProtocolKcp, NetworkFormValues.ProtocolQuic],
            protoCombo.Items.OfType<ComboBoxItem>().Select(i => (string)i.Tag!));
        Assert.Equal(["TCP", "UDP", "QUIC", "WS", "WSS", "FakeTCP"],
            peerCombo.Items.OfType<ComboBoxItem>().Select(i => (string)i.Content!));
        Assert.Contains("UDP", Assert.IsType<string>(ToolTip.GetTip(protoCombo)));
        Assert.Contains("UDP", Assert.IsType<string>(ToolTip.GetTip(fecSwitch)));

        // 旧配置未启用 KCP/QUIC 代理时默认选中 UDP，同时 Peer 协议保持 WSS
        Assert.Equal(0, protoCombo.SelectedIndex);
        Assert.Equal("UDP", (protoCombo.SelectedItem as ComboBoxItem)?.Content);
        Assert.Equal("WSS", (peerCombo.SelectedItem as ComboBoxItem)?.Content);

        // 切换独立协议到 QUIC 并开启 FEC，Peer 地址协议保持 wss:// 不变
        protoCombo.SelectedIndex = 2;
        fecSwitch.IsChecked = true;
        Assert.Contains("enable_quic_proxy = true", toml);
        Assert.Contains("enable_udp_fec = true", toml);
        Assert.Contains("enable_udp_fec_quic = true", toml);
        Assert.Contains("uri = \"wss://lan.05s.us:443\"", toml);

        // 切换 Peer 地址协议到 UDP 时，仅改写 Peer URI，不改变独立“协议”（仍为 QUIC）
        peerCombo.SelectedIndex = 1;
        Assert.Equal("UDP", (peerCombo.SelectedItem as ComboBoxItem)?.Content);
        Assert.Equal(2, protoCombo.SelectedIndex);
        Assert.Contains("uri = \"udp://lan.05s.us:443\"", toml);
        Assert.Contains("enable_quic_proxy = true", toml);

        // 将独立“协议”切回 UDP：移除 QUIC 代理与 QUIC FEC，保留 enable_udp_fec
        protoCombo.SelectedIndex = 0;
        Assert.DoesNotContain("enable_quic_proxy", toml);
        Assert.DoesNotContain("enable_kcp_proxy", toml);
        Assert.Contains("enable_udp_fec = true", toml);
        Assert.DoesNotContain("enable_udp_fec_quic", toml);
        Assert.Contains("uri = \"udp://lan.05s.us:443\"", toml);
    }

    [AvaloniaFact]
    public void PeerAddressRows_CanAddAndDeleteToZero_SwitchesToServerModeAndManagesListeners()
    {
        NetworkConfigForms.ResetInvalidFields();
        string toml = """
            instance_name = "n1"
            dhcp = true
            listeners = []

            [network_identity]
            network_name = "demo"
            network_secret = "sec"

            [[peer]]
            uri = "tcp://lan.05s.us:11010"

            [flags]
            use_smoltcp = true
            bind_device = true
            """;

        var form = NetworkConfigForms.BuildGeneralForm(() => toml, updated => toml = updated, "host");
        var serverListenerRow = form.GetLogicalDescendants().OfType<Grid>().Single(g => Equals(g.Tag, NetworkConfigForms.ServerListenerRowTag));
        Assert.False(serverListenerRow.IsVisible);
        Assert.DoesNotContain(form.GetLogicalDescendants().OfType<Border>(), b => Equals(b.Tag, NetworkConfigForms.ServerModeBadgeTag));

        // 点“+”添加第二条 Peer，支持为不同条目选择不同协议
        var addPeerBtn = form.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Tag, NetworkConfigForms.PeerAddButtonTag));
        addPeerBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var peerCombos = form.GetLogicalDescendants().OfType<ComboBox>().Where(c => Equals(c.Tag, NetworkConfigForms.PeerProtocolComboTag)).ToList();
        var peerBoxes = form.GetLogicalDescendants().OfType<TextBox>().Where(t => Equals(t.Tag, NetworkConfigForms.PeerHostBoxTag)).ToList();
        Assert.Equal(2, peerCombos.Count);
        Assert.Equal(2, peerBoxes.Count);
        peerCombos[1].SelectedIndex = 1; // UDP
        peerBoxes[1].Text = "1.2.3.4:12345";
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("uri = \"tcp://lan.05s.us:11010\"", toml);
        Assert.Contains("uri = \"udp://1.2.3.4:12345\"", toml);

        // 逐条删空 Peer -> 自动变为服务器模式并默认开放 TCP 默认端口
        while (form.GetLogicalDescendants().OfType<Button>().FirstOrDefault(b => Equals(b.Tag, NetworkConfigForms.PeerDeleteButtonTag)) is { } delBtn)
        {
            delBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(serverListenerRow.IsVisible);
        Assert.Single(form.GetLogicalDescendants().OfType<Border>(), b => Equals(b.Tag, NetworkConfigForms.ServerModeBadgeTag));
        Assert.DoesNotContain("[[peer]]", toml);
        Assert.Equal(["tcp://0.0.0.0:11010"], AdvancedNetworkConfig.GetList(toml, "listeners"));

        // 仅切协议（端口留空）即自动开放该协议默认端口，并更新占位提示
        var lCombo = form.GetLogicalDescendants().OfType<ComboBox>().Single(c => Equals(c.Tag, NetworkConfigForms.ListenerProtocolComboTag));
        var lPort = form.GetLogicalDescendants().OfType<TextBox>().Single(t => Equals(t.Tag, NetworkConfigForms.ListenerPortBoxTag));
        Assert.Equal("", lPort.Text);
        Assert.Equal("默认 11010", lPort.Watermark);
        lCombo.SelectedIndex = 2; // QUIC (默认 11012)
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("默认 11012", lPort.Watermark);
        Assert.Equal(["quic://0.0.0.0:11012"], AdvancedNetworkConfig.GetList(toml, "listeners"));

        // 支持填写固定端口，并点“+”再添加一条监听（自动推荐尚未使用的 TCP）
        lPort.Text = "23456";
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(["quic://0.0.0.0:23456"], AdvancedNetworkConfig.GetList(toml, "listeners"));
        var addListenerBtn = form.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Tag, NetworkConfigForms.ListenerAddButtonTag));
        addListenerBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(["quic://0.0.0.0:23456", "tcp://0.0.0.0:11010"], AdvancedNetworkConfig.GetList(toml, "listeners"));

        // 端口非法时标红阻断保存，修正后恢复
        var portBoxes = form.GetLogicalDescendants().OfType<TextBox>().Where(t => Equals(t.Tag, NetworkConfigForms.ListenerPortBoxTag)).ToList();
        portBoxes[1].Text = "abc";
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, NetworkConfigForms.InvalidFieldCount);
        portBoxes[1].Text = "11015";
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, NetworkConfigForms.InvalidFieldCount);
        Assert.Equal(["quic://0.0.0.0:23456", "tcp://0.0.0.0:11015"], AdvancedNetworkConfig.GetList(toml, "listeners"));

        // 也可删空所有监听端口，写 listeners = []
        while (form.GetLogicalDescendants().OfType<Button>().FirstOrDefault(b => Equals(b.Tag, NetworkConfigForms.ListenerDeleteButtonTag)) is { } delL)
        {
            delL.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        }
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(AdvancedNetworkConfig.GetList(toml, "listeners"));
        Assert.Contains("listeners = []", toml);
    }

    [AvaloniaFact]
    public void ServerMode_AutoAddedListenerClearsWhenAddingPeerBack_AndSyncsWithAdvancedTab()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"et_srv_mode_{Guid.NewGuid():N}");
        const string clientToml = """
            instance_name = "c1"
            dhcp = true
            listeners = []

            [network_identity]
            network_name = "demo"
            network_secret = "sec"

            [[peer]]
            uri = "tcp://lan.05s.us:11010"

            [flags]
            use_smoltcp = true
            bind_device = true
            """;
        var main = NetworkAdvancedUiTests.OpenConfigPage(dir, clientToml);
        try
        {
            if (AvaloniaTestApp.ShotDirectory is { } shotDir)
            {
                Directory.CreateDirectory(shotDir);
                main.CaptureRenderedFrame()?.Save(System.IO.Path.Combine(shotDir, "general-client-mode.png"));
            }

            // 1. 删空 Peer 自动进入服务器模式（自动加默认 tcp://0.0.0.0:11010），立即点“+”加回 Peer 时不残留隐藏的 11010 监听
            main.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Tag, NetworkConfigForms.PeerDeleteButtonTag))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            NetworkAdvancedUiTests.Pump(main);
            Assert.True(main.GetLogicalDescendants().OfType<Grid>().Single(g => Equals(g.Tag, NetworkConfigForms.ServerListenerRowTag)).IsVisible);

            main.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Tag, NetworkConfigForms.PeerAddButtonTag))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            NetworkAdvancedUiTests.Pump(main);
            Assert.False(main.GetLogicalDescendants().OfType<Grid>().Single(g => Equals(g.Tag, NetworkConfigForms.ServerListenerRowTag)).IsVisible);
            main.SelectNetworkConfigTab(EasyTierExt.App.MainWindow.NetworkTabAdvanced);
            NetworkAdvancedUiTests.Pump(main);
            Assert.DoesNotContain("tcp://0.0.0.0:11010", main.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));

            // 2. 再切回普通设置删空 Peer -> 进入服务器模式并添加第二个端口，切到高级设置立即可见
            main.SelectNetworkConfigTab(EasyTierExt.App.MainWindow.NetworkTabGeneral);
            NetworkAdvancedUiTests.Pump(main);
            main.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Tag, NetworkConfigForms.PeerDeleteButtonTag))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            NetworkAdvancedUiTests.Pump(main);
            main.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Tag, NetworkConfigForms.ListenerAddButtonTag))
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            NetworkAdvancedUiTests.Pump(main);

            var visibleListenerCombos = main.GetVisualDescendants().OfType<ComboBox>()
                .Where(c => Equals(c.Tag, NetworkConfigForms.ListenerProtocolComboTag))
                .ToList();
            Assert.Equal(2, visibleListenerCombos.Count);
            Assert.True(visibleListenerCombos[0].Bounds.Height > 0 && visibleListenerCombos[1].Bounds.Height > 0);
            Assert.True(visibleListenerCombos[1].TranslatePoint(new Point(0, 0), main)!.Value.Y >
                        visibleListenerCombos[0].TranslatePoint(new Point(0, 0), main)!.Value.Y);

            if (AvaloniaTestApp.ShotDirectory is { } shotDir2)
            {
                main.CaptureRenderedFrame()?.Save(System.IO.Path.Combine(shotDir2, "general-server-mode.png"));
            }

            main.SelectNetworkConfigTab(EasyTierExt.App.MainWindow.NetworkTabAdvanced);
            NetworkAdvancedUiTests.Pump(main);
            var advTexts = main.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("tcp://0.0.0.0:11010", advTexts);
            Assert.Contains("udp://0.0.0.0:11010", advTexts);
        }
        finally
        {
            main.Close();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [AvaloniaFact]
    public void TitleControls_GoToTitleBarInOrder()
    {
        using var h = new Harness();
        var events = new List<(string Key, string Action)>();
        var renderer = new DeclarativePluginRenderer((_, _, a) => { events.Add((a.Key, a.Action)); return Task.CompletedTask; }, h.Viewport) { TitleBarSupported = true };
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "title", Layout = "title",
                    Items =
                    [
                        new UiItem { Key = "st", Type = "chips", Value = J(new[] { new { text = "test" } }) },
                        new UiItem { Key = "codec", Type = "chips", Value = J(new[] { new { text = "H.265 硬解" } }) },
                        new UiItem { Key = "rate", Type = "select", Label = "码率", Value = J(8), Options = [new() { Label = "2 Mbps", Value = J(2) }, new() { Label = "8 Mbps", Value = J(8) }] },
                        new UiItem { Key = "mute", Type = "switch", Icon = UiIconNames.Volume, Label = "声音", Value = J(false) },
                        new UiItem { Key = "ctl", Type = "switch", Icon = UiIconNames.Mouse, Label = "远控", Value = J(true) },
                        new UiItem { Key = "leave", Type = "button", Label = "离开", Danger = true },
                        new UiItem { Key = "ignored", Type = "textarea", Label = "不支持的控件" }
                    ]
                },
                new UiSection { Id = "body", Title = "页面", Items = [new UiItem { Key = "t", Type = "text", Value = J("正文") }] }
            ]
        };
        var page = renderer.Render("p", "m", schema, null);
        var title = Assert.IsAssignableFrom<Control>(renderer.TitleBarContent);
        var status = Assert.IsAssignableFrom<Control>(renderer.TitleBarStatus);
        var bar = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { status, title } };
        h.Window.Content = new StackPanel { Children = { bar, page } };
        h.Window.Show();
        h.Pump();

        Assert.Equal(2, status.GetVisualDescendants().OfType<Border>().Count(b => (b.Tag as string) == DeclarativePluginRenderer.TitleSeparatorTag && b.IsVisible));
        Assert.DoesNotContain(title.GetVisualDescendants().OfType<Border>(), b => (b.Tag as string) == DeclarativePluginRenderer.TitleSeparatorTag && b.IsVisible);
        var combo = Assert.Single(title.GetVisualDescendants().OfType<ComboBox>());
        Assert.Equal("码率", ToolTip.GetTip(combo));
        Assert.Equal(DeclarativePluginRenderer.TitleControlHeight, combo.Bounds.Height, 1);
        var toggles = title.GetVisualDescendants().OfType<Button>().Where(b => (b.Tag as string) == DeclarativePluginRenderer.IconToggleTag).ToList();
        Assert.Equal(["开启声音", "关闭远控"], toggles.Select(t => ToolTip.GetTip(t) as string).ToList());
        var leave = title.GetVisualDescendants().OfType<Button>().Single(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "离开"));
        // 顺序：小标签 → 下拉 → 图标开关 → 离开
        double X(Control c) => c.TranslatePoint(default, h.Window)!.Value.X;
        var codecChip = status.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "H.265 硬解");
        Assert.True(X(codecChip) < X(combo) && X(combo) < X(toggles[0]) && X(toggles[1]) < X(leave));
        Assert.DoesNotContain(page.GetVisualDescendants().OfType<TextBlock>(), t => t.Text is "离开" or "不支持的控件");
        Assert.Empty(page.GetVisualDescendants().OfType<ComboBox>());

        // 事件与刷新：图标开关回传 change，值更新后换提示
        toggles[0].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        h.Pump();
        Assert.Contains(("mute", "change"), events);
        renderer.ApplyValues(new Dictionary<string, JsonElement> { ["ctl"] = J(false) });
        h.Pump();
        Assert.Equal("开启远控", ToolTip.GetTip(toggles[1]));
    }

    [AvaloniaFact]
    public void TitleChips_WithoutTitleBarShowAtPageTop()
    {
        using var h = new Harness();
        h.Render(TitleSchema());
        Assert.Null(h.Renderer.TitleBarContent);
        Assert.True(TextVisible(h, "H.264 SW"));
        Assert.True(TextVisible(h, "正文"));
    }

    [AvaloniaFact]
    public void IconToggles_ShareRowWithSegmentedAndShowCrossWhenOff()
    {
        using var h = new Harness(700, 400);
        h.Render(new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "s",
                    Items =
                    [
                        new UiItem { Key = "fps", Type = "segmented", Label = "FPS", Value = J(30), Options = [new() { Label = "15", Value = J(15) }, new() { Label = "30", Value = J(30) }, new() { Label = "60", Value = J(60) }] },
                        new UiItem { Key = "audio", Type = "switch", Icon = UiIconNames.Volume, Label = "共享声音", Value = J(true) },
                        new UiItem { Key = "control", Type = "switch", Icon = UiIconNames.Mouse, Label = "远控", Value = J(false) },
                        new UiItem { Key = "locked", Type = "switch", Icon = UiIconNames.Mouse, Label = "远控", Disabled = true, Subtitle = "缺少辅助功能权限", Value = J(false) }
                    ]
                }
            ]
        });
        var toggles = h.All<Button>().Where(b => (b.Tag as string) == DeclarativePluginRenderer.IconToggleTag).ToList();
        Assert.Equal(3, toggles.Count);
        static bool HasCross(Button b) => b.GetVisualDescendants().OfType<Canvas>().Any(c => (c.Tag as string) == DeclarativePluginRenderer.IconToggleCrossTag);
        Assert.False(HasCross(toggles[0]));
        Assert.True(HasCross(toggles[1]));
        Assert.Equal("关闭共享声音", ToolTip.GetTip(toggles[0]));
        Assert.Equal("开启远控", ToolTip.GetTip(toggles[1]));
        Assert.Equal("缺少辅助功能权限", ToolTip.GetTip(toggles[2]));
        Assert.False(toggles[2].IsEnabled);

        // 帧率与图标开关在同一行：FPS 在左、图标在右
        var seg = h.All<Button>().Single(b => b.Content is TextBlock { Text: "15" });
        var segY = seg.TranslatePoint(default, h.Window)!.Value;
        var toggleY = toggles[0].TranslatePoint(default, h.Window)!.Value;
        Assert.InRange(Math.Abs(segY.Y - toggleY.Y), 0, 6);
        Assert.True(toggleY.X > segY.X);

        toggles[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        h.Pump();
        Assert.False(HasCross(toggles[1]));
        Assert.Equal("关闭远控", ToolTip.GetTip(toggles[1]));
        var a = Assert.Single(h.Actions);
        Assert.Equal(("control", "change", true), (a.Key, a.Action, a.Value?.GetBoolean()));

        // 插件刷新值
        h.Renderer.ApplyValues(new Dictionary<string, JsonElement> { ["audio"] = J(false) });
        Assert.True(HasCross(toggles[0]));
    }
}
