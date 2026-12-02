using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Models;
using PeerSpeedTest;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 人工查看用的页面截图：仅在设置 <c>EASYTIER_UI_SHOTS</c>（输出目录）时运行，平时直接返回。
/// </summary>
public class UiScreenshotTests
{
    private static void Shot(string name, UiPageSchema schema, double width = 1100, double height = 700)
    {
        if (AvaloniaTestApp.ShotDirectory is not { } dir) return;
        Directory.CreateDirectory(dir);
        var window = new Window { Width = width, Height = height, Background = new SolidColorBrush(Color.Parse("#141416")) };
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport);
        window.Content = new Border { Padding = new Avalonia.Thickness(20), Child = renderer.Render("shot-" + name, "m", schema, null) };
        window.Show();
        // 缩略图在后台解码：多跑几轮等它回到界面线程
        for (int i = 0; i < 10; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); System.Threading.Thread.Sleep(30); }
        window.CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png"));
        window.Close();
    }

    [AvaloniaFact]
    public void ClipboardShareToolbar()
    {
        Shot("clipboard-toolbar", new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "overview", Compact = true,
                    Items =
                    [
                        new UiItem { Key = "status", Type = "status", Value = JsonSerializer.SerializeToElement("OSAKASTAR · 已共享 1 台 · 正在同步 0 台") },
                        new UiItem { Key = "btn_toggle", Type = "icon_button", Icon = UiIconNames.Wifi, Severity = "success", Label = "同步已开启 · 点击关闭" },
                        new UiItem { Key = "btn_devices", Type = "icon_button", Icon = UiIconNames.Monitor, Label = "管理设备" },
                        new UiItem { Key = "btn_settings", Type = "icon_button", Icon = UiIconNames.Settings, Label = "同步设置" }
                    ]
                },
                new UiSection
                {
                    Id = "history", Title = "剪贴板历史", Fill = true,
                    Items = [new UiItem { Key = "t", Type = "text", Value = JsonSerializer.SerializeToElement("（历史列表）") }]
                }
            ]
        }, 1300, 360);
    }

    [AvaloniaFact]
    public void Gallery() => Shot("gallery", UiGalleryWindow.BuildSchema(), 1100, 2600);

    private static JsonElement J<T>(T v) => JsonSerializer.SerializeToElement(v);

    [AvaloniaFact]
    public void MouseSharePage()
    {
        Shot("mouse-share", new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "overview", Compact = true,
                    Items =
                    [
                        new UiItem { Key = "status", Type = "status", Value = J("OSAKASTAR · 已配对 1 台 · 正在共享") },
                        new UiItem { Key = "btn_toggle", Type = "icon_button", Icon = UiIconNames.Wifi, Severity = "success", Label = "共享已开启 · 点击暂停" },
                        new UiItem { Key = "btn_devices", Type = "icon_button", Icon = UiIconNames.Monitor, Label = "管理设备" }
                    ]
                },
                new UiSection
                {
                    Id = "arrange", Title = "屏幕排列", Fill = true,
                    HeaderItems = [new UiItem { Key = "btn_identify", Type = "button", Label = "识别" }],
                    Items =
                    [
                        new UiItem
                        {
                            Key = "layout", Type = "screen_layout",
                            Value = J(new
                            {
                                selected = "a:1",
                                screens = new object[]
                                {
                                    new { id = "b:1", group = "b", x = -2560, y = 0, w = 2560, h = 1440, number = "2", title = "GAMING", subtitle = "2560 × 1440", tone = "peer" },
                                    new { id = "a:1", group = "a", x = 0, y = 0, w = 2880, h = 1800, number = "1", title = "OSAKASTAR", subtitle = "本机 · 2880 × 1800", tone = "self", active = true }
                                }
                            })
                        },
                        new UiItem { Key = "arrange_hint", Type = "text", Value = J("拖动矩形调整位置；右键显示器可设置它的大小") }
                    ]
                }
            ]
        }, 1300, 760);
        // 暂停状态的图标
        Shot("mouse-share-paused", new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "overview", Compact = true,
                    Items =
                    [
                        new UiItem { Key = "status", Type = "status", Value = J("OSAKASTAR · 已暂停") },
                        new UiItem { Key = "btn_toggle", Type = "icon_button", Icon = UiIconNames.WifiOff, Severity = "error", Label = "共享已暂停 · 点击恢复" },
                        new UiItem { Key = "btn_devices", Type = "icon_button", Icon = UiIconNames.Monitor, Label = "管理设备" }
                    ]
                }
            ]
        }, 900, 140);
    }

    [AvaloniaFact]
    public void FileSharePages()
    {
        var pending = FileSharePlugin.FileShareUi.BuildPage(new FileSharePlugin.FileSharePageModel(
            true, [], [], true, 2, null, true, [], true, "C:\\Users\\me\\Downloads\\Easytier_FileShare", DropOverlay: true));
        // 浮层内容按普通区块画出来查看
        var settings = pending.Sections.Single(s => s.Id == "settings");
        settings.Overlay = null;
        Shot("file-share-pending", new UiPageSchema { Sections = [settings] }, 520, 260);

        var page = FileSharePlugin.FileShareUi.BuildPage(new FileSharePlugin.FileSharePageModel(
            true, [], [], false, 0, null, true, [], true, "C:\\Users\\me\\Downloads\\Easytier_FileShare", CanToggleDrop: true, DropOverlay: true));
        Shot("file-share", page, 1200, 600);
    }

    [AvaloniaFact]
    public void DetachedPluginWindow_AtMinimumSize()
    {
        if (AvaloniaTestApp.ShotDirectory is not { } dir) return;
        Directory.CreateDirectory(dir);
        var owner = new Window();
        using var viewport = new ViewportHostController(owner, (_, _) => Task.CompletedTask);
        var window = new EasyTierExt.App.PluginPageWindow("file-share", "main", "文件分享", (_, _) => Task.CompletedTask, viewport)
        {
            Width = EasyTierExt.App.PluginPageWindow.MinimumSize.Width,
            Height = EasyTierExt.App.PluginPageWindow.MinimumSize.Height
        };
        window.Show();
        window.ShowSchema(FileSharePlugin.FileShareUi.BuildPage(new FileSharePlugin.FileSharePageModel(
            true, [], [], false, 0, null, true, [], true, "C:\\Users\\me\\Downloads\\Easytier_FileShare", CanToggleDrop: true, DropOverlay: true)), null);
        window.Notification.Show("plugin:file-share", "文件分享", "已分享 2 个文件", "success", TimeSpan.FromSeconds(30));
        for (int i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        window.CaptureRenderedFrame()?.Save(Path.Combine(dir, "plugin-window-min.png"));
        window.Close();
    }

    [AvaloniaFact]
    public void MainWindow_NetworkConfig()
    {
        if (AvaloniaTestApp.ShotDirectory is not { } dir) return;
        Directory.CreateDirectory(dir);
        var data = Path.Combine(Path.GetTempPath(), $"et_shot_{Guid.NewGuid():N}");
        var main = new EasyTierExt.App.MainWindow(new EasyTierExt.App.MainWindowOptions { DataRootDirectory = data, StartBackgroundServices = false })
        {
            Width = 1140, Height = 740
        };
        main.Show();
        main.NavigateTo("core:quick");
        for (int i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); main.UpdateLayout(); }
        main.CaptureRenderedFrame()?.Save(Path.Combine(dir, "main-network-config.png"));

        // 顶栏通知与对端请求（全局浮层）在同一位置
        main.ShowNotification("已保存配置", "success", 30000);
        for (int i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); main.UpdateLayout(); }
        System.Threading.Thread.Sleep(300);
        for (int i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        main.CaptureRenderedFrame()?.Save(Path.Combine(dir, "main-notification.png"));
        main.OnPluginSchemaUpdated("demo", "main", new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "req", Title = "测速请求", Overlay = string.Empty, Global = true,
                    Items =
                    [
                        new UiItem { Key = "req_text", Type = "status", Value = J("GAMING（10.10.10.10）请求与你测速：上传 15 秒 + 下载 15 秒 · 15 秒后自动拒绝") },
                        new UiItem { Key = "req_ok", Type = "button", Label = "同意", Style = "success" },
                        new UiItem { Key = "req_no", Type = "button", Label = "拒绝", Danger = true }
                    ]
                }
            ]
        });
        for (int i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); main.UpdateLayout(); }
        main.CaptureRenderedFrame()?.Save(Path.Combine(dir, "main-request-overlay.png"));
        main.Close();
        try { Directory.Delete(data, true); } catch { }
    }

    [AvaloniaFact]
    public void ScreenShareTopAndPanelChips()
    {
        var caps = ScreenShare.Streaming.ScreenShareUi.CapabilityChips(new ScreenShare.Platform.ScreenShareCapabilities
        {
            EncodeCodecs = [ScreenShare.Media.VideoCodec.Hevc, ScreenShare.Media.VideoCodec.H264],
            DecodeCodecs = [ScreenShare.Media.VideoCodec.Hevc, ScreenShare.Media.VideoCodec.H264]
        });
        var status = ScreenShare.Streaming.ScreenShareUi.StatusChips(null, true, true, null, 1, null, 30, 8, 0, null);
        var (top, details) = ScreenShare.Streaming.ScreenShareUi.SplitForPanel(status, caps);
        var page = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "top", Compact = true,
                    Items =
                    [
                        new UiItem { Key = "share_status", Type = "chips", Value = J(top) },
                        new UiItem { Key = "btn_share_panel", Type = "button", Label = "共享屏幕", Icon = UiIconNames.Monitor, Style = UiItemStyles.Accent }
                    ]
                },
                new UiSection
                {
                    Id = "sharing_settings", Title = "共享设置",
                    Items =
                    [
                        new UiItem
                        {
                            Key = "fps", Type = "segmented", Label = "帧率", Value = J(30),
                            Options = [new() { Label = "15 FPS", Value = J(15) }, new() { Label = "30 FPS", Value = J(30) }, new() { Label = "60 FPS", Value = J(60) }]
                        },
                        new UiItem { Key = "share_audio", Type = "switch", Label = "共享声音", Value = J(false) },
                        new UiItem { Key = "allow_control", Type = "switch", Label = "允许远控", Value = J(false) }
                    ]
                },
                new UiSection
                {
                    Id = "peers", Title = "正在共享的节点", Fill = true,
                    Items = [new UiItem { Key = "peers_grid", Type = "tile_grid", Placeholder = "暂无节点在共享屏幕", Value = J(Array.Empty<object>()) }]
                },
                new UiSection
                {
                    Id = "share_panel", Title = "共享屏幕", Overlay = "btn_share_panel",
                    Items =
                    [
                        new UiItem { Key = "share_audio", Type = "switch", Label = "共享声音", Value = J(true) },
                        new UiItem { Key = "share_details", Type = "chips", Value = J(details) },
                        new UiItem { Key = "btn_toggle_share", Type = "button", Primary = true, Danger = true, Label = "停止共享" }
                    ]
                }
            ]
        };
        Shot("screen-share-top-and-panel", page, 1000, 520);
        // 共享中、浮层收起：页面上的“共享设置”
        page.Sections.RemoveAll(s => s.Id == "share_panel");
        Shot("screen-share-sharing-settings", page, 1000, 620);
    }

    [AvaloniaFact]
    public void ScreenSharePeersWithSelf()
    {
        if (AvaloniaTestApp.ShotDirectory is null) return;
        // 一张渐变图当作缩略图
        var src = new Border
        {
            Width = 384, Height = 216,
            Background = new LinearGradientBrush
            {
                StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
                EndPoint = new Avalonia.RelativePoint(1, 1, Avalonia.RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#1E3A8A"), 0), new GradientStop(Color.Parse("#7C3AED"), 1) }
            }
        };
        src.Measure(new Avalonia.Size(384, 216));
        src.Arrange(new Avalonia.Rect(0, 0, 384, 216));
        using var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(384, 216));
        rtb.Render(src);
        using var ms = new MemoryStream();
        rtb.Save(ms);
        string img = Convert.ToBase64String(ms.ToArray());

        var tiles = new object[]
        {
            ScreenShare.Streaming.ScreenShareUi.SelfTile("OSAKASTAR", "显示器 1（2880×1800）", img, true),
            ScreenShare.Streaming.ScreenShareUi.PeerTile("n|10.10.10.10", "GAMING", "10.10.10.10", "显示器 1", null, true, true, null, fetched: true)
        };
        // 只有一人共享：仍按两栏，缩略图只占左栏
        Shot("screen-share-single", new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "peers", Title = "正在共享的节点", Fill = true,
                    Items = [new UiItem { Key = "peers_grid", Type = "tile_grid", Placeholder = "暂无节点在共享屏幕", Value = J(new[] { tiles[1] }) }]
                }
            ]
        }, 1000, 520);
        Shot("screen-share-self", new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "peers", Title = "正在共享的节点", Fill = true,
                    Items = [new UiItem { Key = "peers_grid", Type = "tile_grid", Placeholder = "暂无节点在共享屏幕", Value = J(tiles) }]
                }
            ]
        }, 1000, 520);
    }

    [AvaloniaFact]
    public void MainWindow_AdvancedSettings()
    {
        if (AvaloniaTestApp.ShotDirectory is not { } dir) return;
        Directory.CreateDirectory(dir);
        var data = Path.Combine(Path.GetTempPath(), $"et_shot_{Guid.NewGuid():N}");
        var main = NetworkAdvancedUiTests.OpenConfigPage(data, NetworkAdvancedUiTests.SampleToml, height: 740);
        foreach (var tab in new[] { "普通设置", "高级设置", "运行日志" })
        {
            main.SelectNetworkConfigTab(tab);
            NetworkAdvancedUiTests.Pump(main);
            main.CaptureRenderedFrame()?.Save(Path.Combine(dir, $"main-config-tab-{tab}.png"));
            if (tab == "高级设置")
            {
                // 高级设置底部：访问控制、端口转发
                foreach (var sv in main.GetVisualDescendants().OfType<ScrollViewer>()) sv.ScrollToEnd();
                NetworkAdvancedUiTests.Pump(main);
                main.CaptureRenderedFrame()?.Save(Path.Combine(dir, "main-config-tab-高级设置-底部.png"));
            }
        }
        main.SelectNetworkConfigTab("普通设置");
        NetworkAdvancedUiTests.Pump(main);

        main.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, EasyTierExt.App.MainWindow.FileEditButtonTag))
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        NetworkAdvancedUiTests.Pump(main);
        var editor = main.OwnedWindows.OfType<EasyTierExt.App.TomlEditorWindow>().Single();
        for (int i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); editor.UpdateLayout(); }
        editor.CaptureRenderedFrame()?.Save(Path.Combine(dir, "file-edit-window.png"));
        editor.Close();
        main.Close();
        try { Directory.Delete(data, true); } catch { }
    }

    [AvaloniaFact]
    public void MainWindow_SourceManagerPopover()
    {
        if (AvaloniaTestApp.ShotDirectory is not { } dir) return;
        Directory.CreateDirectory(dir);
        var data = Path.Combine(Path.GetTempPath(), $"et_shot_{Guid.NewGuid():N}");
        var main = new EasyTierExt.App.MainWindow(new EasyTierExt.App.MainWindowOptions { DataRootDirectory = data, StartBackgroundServices = false }) { Width = 1140, Height = 740 };
        main.Show();
        main.NavigateTo("market:main");
        NetworkAdvancedUiTests.Pump(main);
        main.GetVisualDescendants().OfType<Button>().First(b => ToolTip.GetTip(b) as string == "来源管理")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        for (int i = 0; i < 10; i++) { Dispatcher.UIThread.RunJobs(); main.UpdateLayout(); System.Threading.Thread.Sleep(30); }
        main.CaptureRenderedFrame()?.Save(Path.Combine(dir, "source-manager-popover.png"));
        main.Close();
        try { Directory.Delete(data, true); } catch { }
    }

    [AvaloniaFact]
    public void MainWindow_PluginStopped()
    {
        if (AvaloniaTestApp.ShotDirectory is not { } dir) return;
        Directory.CreateDirectory(dir);
        var data = Path.Combine(Path.GetTempPath(), $"et_shot_{Guid.NewGuid():N}");
        var main = new EasyTierExt.App.MainWindow(new EasyTierExt.App.MainWindowOptions { DataRootDirectory = data, StartBackgroundServices = false }) { Width = 1140, Height = 740 };
        main.Show();
        main.NavigateTo("plugin:screen-share:main");
        NetworkAdvancedUiTests.Pump(main);
        main.CaptureRenderedFrame()?.Save(Path.Combine(dir, "plugin-stopped.png"));
        main.Close();
        try { Directory.Delete(data, true); } catch { }
    }

    [AvaloniaFact]
    public void ScreenShareViewerWaiting()
    {
        var schema = ScreenShare.Streaming.ScreenShareUi.BuildViewerSchema(false, 2, viewportMessage: true);
        schema.Sections[0].Items[0].Value = J("正在观看: test (10.10.10.254) (2560x1600@60fps)");
        schema.Sections[1].Items[0].Value = J(new { message = ScreenShare.Streaming.ScreenShareProtocol.NoVideoYetCenterMessage });
        Shot("screen-share-viewer-waiting", schema, 1100, 700);
    }

    [AvaloniaFact]
    public void ClipboardHistoryHeader()
    {
        Shot("clipboard-history", new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "history", Title = "剪贴板历史", Fill = true,
                    HeaderItems = [new UiItem { Key = "btn_clear", Type = "button", Label = "清空历史" }],
                    Items = [new UiItem { Key = "history", Type = "card_list", Placeholder = "暂无记录，复制文字或图片后会显示在这里", Value = J(new { legend = Array.Empty<object>(), cards = Array.Empty<object>() }) }]
                }
            ]
        }, 1200, 300);
    }
}
