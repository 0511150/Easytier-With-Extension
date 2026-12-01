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
