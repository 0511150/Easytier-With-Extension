using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using FileSharePlugin.Engine;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 打开 / 关闭浮层面板时页面不重建（不闪烁）、浮层画在主窗口内、按钮文字变化时宽度不缩小、文件分享默认下载到 Easytier_FileShare。
/// </summary>
public class OverlayInPlaceTests
{
    private static UiPageSchema Page(bool settingsOpen, string buttonLabel = "同步设置")
    {
        var sections = new List<UiSection>
        {
            new()
            {
                Id = "top", Compact = true,
                Items = [new UiItem { Key = "btn_settings", Type = "button", Label = buttonLabel }]
            },
            new()
            {
                Id = "history", Title = "历史",
                Items = [new UiItem { Key = "t", Type = "text", Value = JsonSerializer.SerializeToElement("内容") }]
            }
        };
        if (settingsOpen)
        {
            sections.Add(new UiSection
            {
                Id = "settings", Title = "同步设置", Overlay = "btn_settings",
                Items = [new UiItem { Key = "sw", Type = "switch", Label = "开关" }]
            });
        }
        return new UiPageSchema { Sections = sections };
    }

    private static void Settle(Window w)
    {
        for (int i = 0; i < 4; i++) { Dispatcher.UIThread.RunJobs(); w.UpdateLayout(); }
    }

    private static UiPageSchema SplitPanelPage(int? tiles)
    {
        var page = new UiPageSchema
        {
            Sections = [new UiSection { Id = "top", Compact = true, Items = [new UiItem { Key = "btn_panel", Type = "button", Label = "共享屏幕" }] }]
        };
        if (tiles is { } n) page.Sections.Add(SplitPanel(n));
        return page;
    }

    private static UiSection SplitPanel(int tiles) => new UiSection
            {
                Id = "panel", Title = "共享屏幕", Layout = "split", Overlay = "btn_panel",
                Tabs = [new UiTab { Id = "window", Label = "程序" }, new UiTab { Id = "screen", Label = "屏幕" }],
                Items =
                [
                    new UiItem { Key = "refresh", Type = "icon_button", Icon = UiIconNames.Refresh, Label = "刷新", Column = "left" },
                    new UiItem
                    {
                        Key = "tiles", Type = "tile_grid", Tab = "window", Column = "left", Selectable = true, Min = 150,
                        Value = JsonSerializer.SerializeToElement(Enumerable.Range(0, tiles).Select(i => new { id = $"{i}", title = $"程序 {i}", placeholder = $"程序 {i}" }))
                    },
                    new UiItem { Key = "fps", Type = "segmented", Label = "帧率", Column = "right", Stacked = true, Value = JsonSerializer.SerializeToElement(15),
                        Options = [new() { Label = "15 FPS", Value = JsonSerializer.SerializeToElement(15) }, new() { Label = "30 FPS", Value = JsonSerializer.SerializeToElement(30) }] },
                    new UiItem { Key = "audio", Type = "switch", Label = "共享声音", Column = "right" },
                    new UiItem { Key = "go", Type = "button", Label = "开始共享", Primary = true, Column = "right" }
                ]
            };

    /// <summary>左右分栏的浮层（选源 + 设置）：缩略图多时只有左栏滚动，右栏不动；内容少时卡片按内容收缩。</summary>
    [AvaloniaFact]
    public void SplitOverlay_ScrollsLeftColumnOnly_AndShrinksToContent()
    {
        var window = new Window { Width = 1100, Height = 640 };
        var host = new Grid();
        window.Content = host;
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport) { OverlayHost = host };
        host.Children.Insert(0, renderer.Render("p", "m", SplitPanelPage(null), null));
        window.Show();
        Settle(window);

        Assert.True(renderer.TryUpdateOverlaysOnly("p", "m", SplitPanelPage(20), null));
        Settle(window);
        var popup = Assert.Single(renderer.Overlays).Value;
        var card = Assert.IsType<Border>(Assert.IsType<Border>(popup.Child).Child);
        var descendants = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(card).ToList();
        var split = descendants.OfType<ResponsiveSplit>().Single();
        Assert.True(split.IsTwoColumns);
        Assert.True(card.Bounds.Height <= card.MaxHeight + 0.5, $"{card.Bounds.Height} > {card.MaxHeight}");
        // 卡片本身没有滚动区：滚动的只有左栏缩略图区（和右栏上部，内容不高时不滚）
        Assert.IsNotType<ScrollViewer>(card.Child);
        var scrollers = descendants.OfType<ScrollViewer>().ToList();
        var left = scrollers.Where(s => s.Extent.Height > s.Viewport.Height + 1).ToList();
        var leftScroller = Assert.Single(left);
        Assert.Contains(split.Children[0], Avalonia.VisualTree.VisualExtensions.GetVisualAncestors(leftScroller));
        // 右栏的“开始共享”始终可见（在卡片内）
        var go = descendants.OfType<Button>().Single(b => b.Content is TextBlock { Text: "开始共享" } || b.Content as string == "开始共享");
        var goBottom = Avalonia.VisualExtensions.TranslatePoint(go, new Avalonia.Point(0, go.Bounds.Height), card)!.Value.Y;
        Assert.True(goBottom <= card.Bounds.Height, $"开始共享在卡片外：{goBottom} > {card.Bounds.Height}");
        if (AvaloniaTestApp.ShotDirectory is { } shots)
        {
            Directory.CreateDirectory(shots);
            leftScroller.Offset = new Avalonia.Vector(0, 200);
            for (int i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); window.UpdateLayout(); }
            Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window)?.Save(Path.Combine(shots, "split-overlay-scroll.png"));
        }

        // 缩略图少：卡片按内容收缩，不撑满最大高度
        Assert.True(renderer.TryUpdateOverlaysOnly("p", "m", SplitPanelPage(null), null));
        Settle(window);
        Assert.True(renderer.TryUpdateOverlaysOnly("p", "m", SplitPanelPage(2), null));
        Settle(window);
        var card2 = Assert.IsType<Border>(Assert.IsType<Border>(Assert.Single(renderer.Overlays).Value.Child).Child);
        Assert.True(card2.Bounds.Height < card2.MaxHeight - 40, $"{card2.Bounds.Height} vs {card2.MaxHeight}");
        window.Close();
    }

    [AvaloniaFact]
    public void OpeningAndClosingPanel_KeepsPage_NoDismissSent()
    {
        var window = new Window { Width = 900, Height = 700 };
        var host = new Grid();
        window.Content = host;
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var actions = new List<EventUiActionParams>();
        var renderer = new DeclarativePluginRenderer((_, _, a) => { actions.Add(a); return Task.CompletedTask; }, viewport) { OverlayHost = host };
        var page = renderer.Render("p", "m", Page(false), null);
        host.Children.Insert(0, page);
        window.Show();
        Settle(window);

        // 打开面板：页面控件不变，只多出一个画在窗口内的浮层
        Assert.True(renderer.TryUpdateOverlaysOnly("p", "m", Page(true), null));
        Settle(window);
        Assert.Same(page, host.Children[0]);
        var popup = Assert.Single(renderer.Overlays).Value;
        Assert.True(popup.IsOpen);
        Assert.True(popup.ShouldUseOverlayLayer);
        Assert.True(popup.IsLightDismissEnabled);

        // 含输入框的表单浮层（如添加服务器）：关闭轻触消失，防止失焦/选文件时意外关闭，并提供显式关闭按钮
        var formPage = new UiPageSchema
        {
            Sections =
            [
                new() { Id = "top", Compact = true, Items = [new UiItem { Key = "btn_settings", Type = "button", Label = "同步设置" }] },
                new() { Id = "history", Title = "历史", Items = [new UiItem { Key = "t", Type = "text", Value = JsonSerializer.SerializeToElement("内容") }] },
                new()
                {
                    Id = "server_form", Title = "添加服务器", Overlay = "btn_settings",
                    Items =
                    [
                        new UiItem { Key = "f_host", Type = "input", Label = "主机" },
                        new UiItem { Key = "f_cancel", Type = "button", Label = "取消" }
                    ]
                }
            ]
        };
        Assert.True(renderer.TryUpdateOverlaysOnly("p", "m", formPage, null));
        Settle(window);
        var formPopup = Assert.Single(renderer.Overlays).Value;
        Assert.True(formPopup.IsOpen);
        Assert.False(formPopup.IsLightDismissEnabled);
        var closeBtn = Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(formPopup.Child!).OfType<Button>()
            .Single(b => Equals(b.Tag, DeclarativePluginRenderer.OverlayCloseButtonTag));
        closeBtn.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Settle(window);
        Assert.False(formPopup.IsOpen);
        Assert.Contains(actions, a => a.Key == "server_form" && a.Action == UiOverlay.DismissAction);
        actions.Clear();

        // 切回普通面板并测试关闭不回传 dismiss
        Assert.True(renderer.TryUpdateOverlaysOnly("p", "m", Page(true), null));
        Settle(window);

        // 关闭面板：浮层移除，不回传 dismiss
        Assert.True(renderer.TryUpdateOverlaysOnly("p", "m", Page(false), null));
        Settle(window);
        Assert.Same(page, host.Children[0]);
        Assert.Empty(renderer.Overlays);
        Assert.DoesNotContain(actions, a => a.Action == UiOverlay.DismissAction);

        // 只有控件的值变了：原地更新值，页面不重建
        var changed = Page(true);
        changed.Sections[1].Items[0].Value = JsonSerializer.SerializeToElement("新内容");
        Assert.True(renderer.TryUpdateOverlaysOnly("p", "m", changed, null));
        Settle(window);
        Assert.Same(page, host.Children[0]);
        Assert.Contains(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(page).OfType<TextBlock>(), t => t.Text == "新内容");
        Assert.True(renderer.TryUpdateOverlaysOnly("p", "m", Page(false), null));

        // 页面本身变了（按钮文字不同）：需要整页重建
        Assert.False(renderer.TryUpdateOverlaysOnly("p", "m", Page(true, "收起设置"), null));
        // 其他页面：需要整页重建
        Assert.False(renderer.TryUpdateOverlaysOnly("p", "other", Page(true), null));
        window.Close();
    }

    [AvaloniaFact]
    public void ButtonLabelChange_NeverShrinksWidth()
    {
        var window = new Window { Width = 900, Height = 400 };
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport);
        var schema = new UiPageSchema
        {
            Sections = [new UiSection { Id = "s", Compact = true, Items = [new UiItem { Key = "btn_width_test", Type = "button", Label = "一个比较长的按钮文字" }] }]
        };
        window.Content = renderer.Render("p-width", "m", schema, null);
        window.Show();
        Settle(window);
        var btn = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Button>().Single();
        double wide = btn.Bounds.Width;

        renderer.ApplyValues(new Dictionary<string, JsonElement> { ["btn_width_test"] = JsonSerializer.SerializeToElement("短") });
        Settle(window);
        Assert.True(btn.Bounds.Width >= wide - 0.5, $"{btn.Bounds.Width} < {wide}");
        window.Close();
    }

    [AvaloniaFact]
    public void CompactToolbar_IconButton_HasNoLabel_AndSitsInOneRowWithButtons()
    {
        var window = new Window { Width = 1300, Height = 400 };
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport);
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "overview", Compact = true,
                    Items =
                    [
                        new UiItem { Key = "status", Type = "status", Value = JsonSerializer.SerializeToElement("本机 · 已共享 1 台") },
                        new UiItem { Key = "btn_devices", Type = "button", Label = "管理设备" },
                        new UiItem { Key = "btn_settings", Type = "icon_button", Icon = UiIconNames.Settings, Label = "同步设置" }
                    ]
                }
            ]
        };
        window.Content = renderer.Render("p-toolbar", "m", schema, null);
        window.Show();
        Settle(window);

        var all = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).ToList();
        // “同步设置”只是悬停提示，页面上没有这行文字
        Assert.DoesNotContain(all.OfType<TextBlock>(), t => t.Text == "同步设置");
        var buttons = all.OfType<Button>().ToList();
        Assert.Equal(2, buttons.Count);
        var devices = buttons.Single(b => ToolTip.GetTip(b) is null);
        var settings = buttons.Single(b => (ToolTip.GetTip(b) as string) == "同步设置");
        // 两个按钮在同一行：垂直中心对齐，图标按钮在文字按钮右侧
        var pd = Avalonia.VisualExtensions.TranslatePoint(devices, new Avalonia.Point(0, devices.Bounds.Height / 2), window)!.Value;
        var ps = Avalonia.VisualExtensions.TranslatePoint(settings, new Avalonia.Point(0, settings.Bounds.Height / 2), window)!.Value;
        Assert.True(Math.Abs(pd.Y - ps.Y) < 4, $"{pd.Y} vs {ps.Y}");
        Assert.True(ps.X > pd.X);
        window.Close();
    }

    [AvaloniaFact]
    public void Buttons_NoDuplicateLabel_AndAdjacentButtonsShareOneRow()
    {
        var window = new Window { Width = 700, Height = 500 };
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport);
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "s", Title = "分享 2 个文件",
                    Items =
                    [
                        new UiItem { Key = "clear", Type = "button", Label = "清空历史" },
                        new UiItem { Key = "cancel", Type = "button", Label = "取消" },
                        new UiItem { Key = "ok", Type = "button", Label = "分享", Primary = true }
                    ]
                }
            ]
        };
        window.Content = renderer.Render("p-btnrow", "m", schema, null);
        window.Show();
        Settle(window);

        var texts = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<TextBlock>().Select(t => t.Text).ToList();
        // 每个按钮的文字只出现一次（按钮自己），左侧不再重复一遍
        Assert.Single(texts, t => t == "清空历史");
        Assert.Single(texts, t => t == "取消");
        Assert.Single(texts, t => t == "分享");

        var buttons = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Button>().ToList();
        Button B(string text) => buttons.Single(b => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(b).OfType<TextBlock>().Any(t => t.Text == text));
        var cancel = B("取消");
        var ok = B("分享");
        var pc = Avalonia.VisualExtensions.TranslatePoint(cancel, new Avalonia.Point(0, 0), window)!.Value;
        var po = Avalonia.VisualExtensions.TranslatePoint(ok, new Avalonia.Point(0, 0), window)!.Value;
        // “取消 | 分享”同一行、等宽，分享在右
        Assert.True(Math.Abs(pc.Y - po.Y) < 1, $"{pc.Y} vs {po.Y}");
        Assert.True(po.X > pc.X);
        Assert.True(Math.Abs(cancel.Bounds.Width - ok.Bounds.Width) < 1);
        Assert.Equal(cancel.Bounds.Height, ok.Bounds.Height, 0.5);
        window.Close();
    }

    [Fact]
    public void FileShare_DropZoneIsOverlay_AndAudienceDefaultsToEveryone()
    {
        var closed = FileSharePlugin.FileShareUi.BuildPage(new FileSharePlugin.FileSharePageModel(
            true, [], [], false, 0, null, true, [], true, "D:\\dl", CanToggleDrop: true, DropOpen: false, DropOverlay: true));
        // 拖放区不在文件卡片里
        Assert.DoesNotContain(closed.Sections.SelectMany(s => s.Items), i => i.Type == "drop_zone");
        var open = FileSharePlugin.FileShareUi.BuildPage(new FileSharePlugin.FileSharePageModel(
            true, [], [], false, 0, null, true, [], true, "D:\\dl", CanToggleDrop: true, DropOpen: true, DropOverlay: true));
        var panel = open.Sections.Single(s => s.Id == FileSharePlugin.FileShareUi.DropPanelId);
        Assert.Equal("btn_add", panel.Overlay);
        Assert.Equal("drop_zone", Assert.Single(panel.Items).Type);
        Assert.Single(open.Sections.Where(s => s.Id == "files").SelectMany(s => s.Items), i => i.Type == "file_list");

        // 分享对象：所有人 / 指定用户
        var pending = FileSharePlugin.FileShareUi.BuildPage(new FileSharePlugin.FileSharePageModel(
            true, [], [], true, 2, null, true, [], true, "D:\\dl", DropOverlay: true));
        var audience = pending.Sections.Single(s => s.Id == "settings").Items.Single(i => i.Key == "new_audience");
        Assert.Equal(["所有人", "指定用户"], audience.Options!.Select(o => o.Label));
        Assert.Equal("all", audience.Value!.Value.GetString());
    }

    [Fact]
    public void ScreenShare_AllowRemoteControl_IsOffByDefault_AndNeverSaved()
    {
        var on = new ScreenShare.Streaming.ShareSettings { AllowRemoteControl = true };
        Assert.DoesNotContain("allow_control", JsonSerializer.Serialize(on));
        var loaded = JsonSerializer.Deserialize<ScreenShare.Streaming.ShareSettings>("{\"allow_control\":true}")!;
        Assert.False(loaded.AllowRemoteControl);
    }

    [Fact]
    public void FileShare_DefaultDownloadDirectory_IsSubfolderOfDownloads()
    {
        string def = SafeFileNames.DefaultDownloadDirectory();
        Assert.Equal(SafeFileNames.DefaultFolderName, Path.GetFileName(def));
        Assert.Equal("Easytier_FileShare", SafeFileNames.DefaultFolderName);
        Assert.Equal(SafeFileNames.SystemDownloadsDirectory(), Path.GetDirectoryName(def));
        // 旧版本保存的“下载”文件夹本身会被改为默认子目录；用户选的其他目录不变
        Assert.True(SafeFileNames.IsBareSystemDownloads(SafeFileNames.SystemDownloadsDirectory()));
        Assert.True(SafeFileNames.IsBareSystemDownloads(SafeFileNames.SystemDownloadsDirectory() + Path.DirectorySeparatorChar));
        Assert.False(SafeFileNames.IsBareSystemDownloads(def));
        Assert.False(SafeFileNames.IsBareSystemDownloads(Path.GetTempPath()));
    }
}
