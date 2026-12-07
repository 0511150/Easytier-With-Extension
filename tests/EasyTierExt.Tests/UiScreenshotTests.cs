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
        for (int i = 0; i < 20; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); window.UpdateLayout(); System.Threading.Thread.Sleep(30); }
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
                    Items =
                    [
                        new UiItem
                        {
                            Key = "history", Type = "card_list",
                            RowActions =
                            [
                                new UiRowAction { Id = "copy", Label = "复制", Icon = UiIconNames.Copy, Style = UiItemStyles.Icon },
                                new UiRowAction { Id = "delete", Label = "删除", Icon = UiIconNames.Trash, Style = UiItemStyles.Icon }
                            ],
                            Value = JsonSerializer.SerializeToElement(new
                            {
                                legend = Array.Empty<object>(),
                                cards = new object[]
                                {
                                    new { id = "c1", accent = "#10B981", title = "文本 · 12 字", subtitle = "本机 · 14:03:22", text = "复制的一段文字内容" },
                                    new { id = "c2", accent = "#6B7280", title = "文本 · 30 字", subtitle = "来自 laptop · 13:58:10", text = "另一段文字" }
                                }
                            })
                        }
                    ]
                }
            ]
        }, 1300, 520);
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
    public void MainWindow_Overview()
    {
        if (AvaloniaTestApp.ShotDirectory is not { } dir) return;
        Directory.CreateDirectory(dir);
        var data = Path.Combine(Path.GetTempPath(), $"et_shot_{Guid.NewGuid():N}");
        var main = new EasyTierExt.App.MainWindow(new EasyTierExt.App.MainWindowOptions { DataRootDirectory = data, StartBackgroundServices = false })
        {
            Width = 1140, Height = 740
        };
        main.Show();
        main.NavigateTo("core:overview");
        for (int i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); main.UpdateLayout(); }
        main.CaptureRenderedFrame()?.Save(Path.Combine(dir, "main-overview.png"));
        main.Close();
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
        var status = ScreenShare.Streaming.ScreenShareUi.StatusChips(null, true, true, null, 1, null, 30, 8, 0, null);
        var (top, details) = ScreenShare.Streaming.ScreenShareUi.SplitForPanel(status);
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
    public void ScreenShareAutoBitrateChips()
    {
        // 共享端：所选 16、自动降到 8；观看端顶栏：观看对象、分辨率与“自动 8 Mbps”
        var status = ScreenShare.Streaming.ScreenShareUi.StatusChips(null, true, true, null, 1, null, 30, 16, 1, null, effectiveMbps: 8);
        var (top, _) = ScreenShare.Streaming.ScreenShareUi.SplitForPanel(status);
        var viewer = new List<ScreenShare.Streaming.ScreenShareUi.Chip>
        {
            new("GAMING", "正在观看", UiIconNames.Monitor),
            new("1920x1080@60", "分辨率与帧率"),
            ScreenShare.Streaming.ScreenShareUi.AutoBitrateChip(16, 8)!
        };
        Shot("screen-share-auto-bitrate", new UiPageSchema
        {
            Sections =
            [
                new UiSection { Id = "share", Title = "共享端", Compact = true, Items = [new UiItem { Key = "share_status", Type = "chips", Value = J(top) }] },
                new UiSection { Id = "view", Title = "观看端顶栏", Compact = true, Items = [new UiItem { Key = "viewer_status", Type = "chips", Value = J(viewer) }] }
            ]
        }, 900, 260);

        // 码率下拉选“自定义…”：下拉下方弹出输入框
        var toolbar = ScreenShare.Streaming.ScreenShareUi.BuildViewerSchema(supportsPopout: false, 30, viewportMessage: true);
        toolbar.Sections.RemoveAll(s => s.Items.Any(i => i.Type == "viewport"));
        toolbar.Sections.Add(ScreenShare.Streaming.ScreenShareUi.BitrateEditorSection(30));
        Shot("screen-share-custom-bitrate", toolbar, 900, 320);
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

    /// <summary>屏幕共享“不录制”的程序列表：单行、宽度够时两列（inline_grid）。</summary>
    [AvaloniaFact]
    public void ScreenShareAudioAppsGrid()
    {
        var actions = new List<UiRowAction>
        {
            new() { Id = "exclude", Label = "不录制", WhenKey = "ra", WhenEquals = J("in") },
            new() { Id = "include", Label = "恢复录制", WhenKey = "ra", WhenEquals = J("out") }
        };
        var rows = new object[]
        {
            new { id = "oopz", title = "oopz", subtitle = "不录制 · 正在播放", dot = "error", ra = "out" },
            new { id = "steam", title = "Steam", dot = "muted", ra = "in" },
            new { id = "chrome", title = "Google Chrome", subtitle = "正在播放", dot = "success", ra = "in" },
            new { id = "spotify", title = "Spotify", dot = "muted", ra = "in" },
            new { id = "discord", title = "Discord", dot = "muted", ra = "in" }
        };
        Shot("screenshare-audio-apps-grid", new UiPageSchema
        {
            Sections = [new UiSection { Id = "audio", Title = "共享声音", Items = [new UiItem { Key = "audio_apps", Type = "item_list", Style = UiItemStyles.InlineGrid, RowActions = actions, Value = J(rows) }] }]
        }, 760, 300);
    }

    /// <summary>把 MCP 共享端到端测试存下的页面（MCP_SHARE_SHOTS 目录里的 *.schema.json 与 *.values.json）用真实渲染器画成 PNG。</summary>
    [AvaloniaFact]
    public void McpShareE2ESnapshots()
    {
        if (AvaloniaTestApp.ShotDirectory is not { } dir || Environment.GetEnvironmentVariable("MCP_SHARE_SHOTS") is not { Length: > 0 } src || !Directory.Exists(src)) return;
        Directory.CreateDirectory(dir);
        foreach (var schemaFile in Directory.GetFiles(src, "*.schema.json"))
        {
            string name = Path.GetFileName(schemaFile)[..^".schema.json".Length];
            var schema = JsonSerializer.Deserialize<UiPageSchema>(File.ReadAllText(schemaFile), EasyTierExt.Contracts.Ipc.IpcJsonContext.Options)!;
            var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(Path.Combine(src, name + ".values.json")))!;
            var window = new Window { Width = 1000, Height = 640, Background = new SolidColorBrush(Color.Parse("#141416")) };
            using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
            var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport);
            window.Content = new Border { Padding = new Avalonia.Thickness(20), Child = renderer.Render("shot-mcp-" + name, "m", schema, null) };
            window.Show();
            renderer.ApplyValues(values);
            for (int i = 0; i < 20; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); window.UpdateLayout(); System.Threading.Thread.Sleep(30); }
            window.CaptureRenderedFrame()?.Save(Path.Combine(dir, "mcp-e2e-" + name + ".png"));
            window.Close();
        }
    }

    /// <summary>MCP 共享：勾选列列头为应用图标、“⋯”在行最右侧；设置里的应用多选一排多个；共享设备为紧凑列表（无横向滚动条）。</summary>
    [AvaloniaFact]
    public void McpSharePage()
    {
        string iconDir = Path.Combine(SecurityHardeningTests.FindRepoRoot(), "plugins", "McpShare", "Assets", "Apps");
        string? Icon(string id) => File.Exists(Path.Combine(iconDir, id + ".png")) ? Convert.ToBase64String(File.ReadAllBytes(Path.Combine(iconDir, id + ".png"))) : null;
        var apps = new (string Id, string Name, string Badge)[]
        {
            ("claude", "Claude Code", "CC"), ("codex", "Codex", "Cx"), ("kimi", "Kimi Code", "Ki"), ("minimax", "MiniMax Code", "MM"),
            ("grok", "Grok Build", "Gk"), ("opencode", "OpenCode", "OC")
        };
        var columns = apps.Select(a => new UiTableColumn { Key = a.Id, Label = a.Name, Badge = a.Badge, Image = Icon(a.Id) }).ToList();
        object Checks(params string[] on) => apps.ToDictionary(a => a.Id, a => on.Contains(a.Id));
        var more = new UiRowAction { Id = "more", Label = "更多", Icon = UiIconNames.More, Style = UiItemStyles.Icon, Menu = J(Array.Empty<object>()) };
        var login = new UiRowAction { Id = "login", Label = "登录", Style = UiItemStyles.Link, WhenKey = "login", WhenEquals = J(true) };
        var rows = new object[]
        {
            new { id = "l:unity", title = "unity", subtitle = "12 个工具", dot = UiTones.Success, addr = "10.10.0.1:65001", checks = Checks("claude", "codex") },
            new { id = "l:fs", title = "filesystem", subtitle = "14 个工具", dot = UiTones.Success, addr = "10.10.0.1:65002", checks = Checks("claude", "codex", "gemini", "vscode") },
            new { id = "l:notion", title = "notion", subtitle = "", dot = UiTones.Warning, addr = "10.10.0.1:65004", checks = Checks("claude"), login = true },
            new { id = "r:gaming", title = "blender", subtitle = "GAMING · 8 个工具", dot = UiTones.Accent, addr = "10.10.0.9:65003", checks = Checks() },
            new { id = "c:gh", title = "GitHub CLI 2.62.0", subtitle = "2 个工具", dot = UiTones.Success, addr = "10.10.0.1:65010" },
            new { id = "c:wrangler", title = "Wrangler 4.20.0", subtitle = "2 个工具", dot = UiTones.Success, addr = "255.255.255.255:65535" }
        };
        Shot("mcp-share-list", new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "list", Fill = true,
                    Items = [new UiItem { Key = "rows", Type = "item_list", Style = UiItemStyles.Inline, Columns = columns, RowActions = [login, more], Value = J(rows) }]
                }
            ]
        }, 1100, 420);

        Shot("mcp-share-settings-devices", new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "settings", Title = "设置",
                    Items =
                    [
                        new UiItem { Key = "st_port_start", Type = "number", Label = "组网端口段起始", Value = J(65001), Min = 1024, Max = 65535, Step = 1 },
                        new UiItem
                        {
                            Key = "st_apps", Type = "checklist", Label = "列表中显示的应用", Stacked = true, Value = J(new[] { "claude", "codex", "gemini" }),
                            Options = apps.Select((a, i) => new UiSelectOption { Label = a.Name + (i >= 3 ? "（未安装）" : ""), Value = J(a.Id) }).ToList()
                        }
                    ]
                },
                new UiSection
                {
                    Id = "devices", Title = "共享设备",
                    Items =
                    [
                        new UiItem
                        {
                            Key = "devices", Type = "item_list", Style = UiItemStyles.Inline,
                            RowActions =
                            [
                                new() { Id = "share", Label = "共享", WhenKey = "can_share", WhenEquals = J(true) },
                                new() { Id = "unpair", Label = "取消共享", WhenKey = "can_unpair", WhenEquals = J(true) }
                            ],
                            Value = J(new object[]
                            {
                                new { id = "d1", title = "GAMING", subtitle = "10.10.10.10 · Minecraft", status = "对方信任该网络 · 可使用对方的服务", dot = UiTones.Success, can_share = true },
                                new { id = "d2", title = "OFFICE-PC", subtitle = "10.10.10.12 · Minecraft", status = "双向共享", dot = UiTones.Success, can_unpair = true },
                                new { id = "d3", title = "LAPTOP", status = "离线", dot = UiTones.Muted, can_unpair = true }
                            })
                        }
                    ]
                }
            ]
        }, 640, 560);

        // 设备浮层：只有“接受”一列，数量在徽标左边、同一行
        Shot("mcp-share-devices-accept", new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "devices", Title = "设备", Icon = UiIconNames.Monitor,
                    Items =
                    [
                        new UiItem
                        {
                            Key = "devices_table", Type = "item_list", Style = UiItemStyles.Inline,
                            Columns = [new UiTableColumn { Key = "accept", Label = "接受", Badge = "接受", Color = "#22C55E" }],
                            Value = J(new object[]
                            {
                                new { id = "d1", title = "Gaming", subtitle = "Private · 可以使用对方的 MCP", dot = UiTones.Success, checks = new { accept = true } },
                                new { id = "d2", title = "Laptop", subtitle = "离线 · 未接受", dot = UiTones.Muted, checks = new { accept = false } }
                            })
                        }
                    ]
                }
            ]
        }, 640, 240);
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

    [AvaloniaFact]
    public void GenericComponents()
    {
        static JsonElement J(object v) => JsonSerializer.SerializeToElement(v);
        string img = Convert.ToBase64String(GenericComponentsTests.Png(160, 90, Color.Parse("#334155")));
        Shot("generic-components", new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "picker", Title = "共享屏幕", Layout = "split",
                    Tabs = [new UiTab { Id = "window", Label = "程序" }, new UiTab { Id = "fullscreen", Label = "屏幕", Badge = "2" }],
                    Items =
                    [
                        new UiItem { Key = "refresh", Type = "icon_button", Icon = UiIconNames.Refresh, Label = "刷新", Column = "left" },
                        new UiItem
                        {
                            Key = "win", Type = "tile_grid", Tab = "window", Column = "left", Selectable = true, Min = 150,
                            Value = J(new object[]
                            {
                                new { id = "1", title = "记事本", subtitle = "进程: notepad", image = img, selected = true },
                                new { id = "2", title = "浏览器", subtitle = "进程: msedge", image = img },
                                new { id = "3", title = "终端", placeholder = "终端" }
                            })
                        },
                        new UiItem { Key = "fps", Type = "select", Label = "帧率", Column = "right", Options = [new UiSelectOption { Label = "60 FPS", Value = J(60) }], Value = J(60) },
                        new UiItem { Key = "go", Type = "button", Label = "开始共享", Primary = true }
                    ]
                },
                new UiSection
                {
                    Id = "tree", Title = "网络拓扑",
                    Items =
                    [
                        new UiItem
                        {
                            Key = "t", Type = "tree",
                            Value = J(new object[]
                            {
                                new
                                {
                                    id = "net", title = "家庭网络", subtitle = "3 个节点", icon = UiIconNames.Wifi, expanded = true,
                                    children = new object[]
                                    {
                                        new { id = "pc", title = "台式机", subtitle = "10.10.10.2", icon = UiIconNames.Monitor, status = "在线", tone = "success", selected = true,
                                              actions = new object[] { new { id = "ping", label = "测速" } }, menu = new object[] { new { id = "rm", label = "移除" } } },
                                        new { id = "nas", title = "NAS", subtitle = "10.10.10.5", icon = UiIconNames.Folder, status = "离线", tone = "error" }
                                    }
                                },
                                new { id = "work", title = "公司网络", icon = UiIconNames.Link, children = new object[] { new { id = "x", title = "x" } } }
                            })
                        }
                    ]
                },
                new UiSection
                {
                    Id = "canvas", Title = "自绘画布 / 柱状图",
                    Items =
                    [
                        new UiItem
                        {
                            Key = "cv", Type = "canvas",
                            Value = J(new
                            {
                                width = 600, height = 160, max_height = 200,
                                shapes = new object[]
                                {
                                    new { type = "line", points = new[] { new[] { 140, 80 }, new[] { 300, 80 } }, stroke = "#22C55E", stroke_width = 3, arrow = true },
                                    new { type = "line", points = new[] { new[] { 360, 80 }, new[] { 460, 80 } }, stroke = "#9CA3AF", dash = new[] { 6, 4 } },
                                    new { type = "rect", id = "a", x = 20, y = 50, w = 120, h = 60, radius = 10, fill = "#1E293B", stroke = "#7C5CFF", stroke_width = 2 },
                                    new { type = "text", x = 80, y = 80, text = "本机", align = "center", bold = true },
                                    new { type = "circle", id = "b", x = 330, y = 80, r = 30, fill = "#0F766E" },
                                    new { type = "text", x = 330, y = 80, text = "中继", align = "center", size = 12 },
                                    new { type = "image", id = "c", x = 460, y = 45, w = 120, h = 70, radius = 8, src = img }
                                }
                            })
                        },
                        new UiItem
                        {
                            Key = "c", Type = "chart", Label = "每日流量",
                            Value = J(new
                            {
                                x_labels = new[] { "周一", "周二", "周三", "周四", "周五" },
                                y_format = "Bps",
                                series = new object[]
                                {
                                    new { name = "上传", kind = "bar", color = "#7C5CFF", points = new[] { new[] { 0.0, 3e6 }, new[] { 1.0, 5e6 }, new[] { 2.0, 2e6 }, new[] { 3.0, 8e6 }, new[] { 4.0, 4e6 } } },
                                    new { name = "下载", kind = "bar", color = "#22C55E", points = new[] { new[] { 0.0, 6e6 }, new[] { 1.0, 2e6 }, new[] { 2.0, 7e6 }, new[] { 3.0, 3e6 }, new[] { 4.0, 5e6 } } }
                                }
                            })
                        }
                    ]
                }
            ]
        }, 1100, 1250);
    }

    [AvaloniaFact]
    public void ScreenShareViewerTitleBar() => RenderViewerShot(onPicture: false, "screenshare-viewer-titlebar.png");

    /// <summary>主程序 2.2.5 起：观看对象、分辨率、解码方式叠在画面左上角，顶栏只留控件。</summary>
    [AvaloniaFact]
    public void ScreenShareViewerChipsOnPicture() => RenderViewerShot(onPicture: true, "screenshare-viewer-chips-on-picture.png");

    private static void RenderViewerShot(bool onPicture, string file)
    {
        if (AvaloniaTestApp.ShotDirectory is not { } dir) return;
        static JsonElement J(object v) => JsonSerializer.SerializeToElement(v);
        Directory.CreateDirectory(dir);
        var window = new Window { Width = 1280, Height = 620, Background = new SolidColorBrush(Color.Parse("#141416")) };
        using var viewport = onPicture
            ? new ViewportHostController(window, (_, _) => Task.CompletedTask, null, ViewportHostMode.SharedTexture)
            : new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport) { TitleBarSupported = true };
        var page = renderer.Render("shot-ssv", "main", ScreenShare.Streaming.ScreenShareUi.BuildViewerTitleBarSchema(2, 5, chipsOnViewport: onPicture), new Dictionary<string, JsonElement>
        {
            ["viewer_status"] = J(new object[] { new { text = "test (10.10.10.254)", tip = "正在观看", icon = UiIconNames.Monitor }, new { text = "2560x1600@30", tip = "分辨率与帧率" } }),
            ["viewer_codec"] = J(new object[] { new { text = "H.265 硬解", tip = "H.265 硬解" } }),
            ["btn_mute"] = J(false),
            ["btn_control"] = J(true),
            ["main_canvas"] = J(new { message = "正在等待画面..." })
        });

        // 模拟主窗口顶栏：页面标题 + 状态胶囊 + 插件小标签与控件
        var pill = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#232329")), CornerRadius = new Avalonia.CornerRadius(10), Padding = new Avalonia.Thickness(10, 4),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Child = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6,
                Children =
                {
                    new Avalonia.Controls.Shapes.Ellipse { Width = 8, Height = 8, Fill = new SolidColorBrush(Color.Parse("#22C55E")), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center },
                    new TextBlock { Text = "在线网络: 1", FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#D1D5DB")) }
                }
            }
        };
        var bar = new Border
        {
            Height = 46, Background = new SolidColorBrush(Color.Parse("#161619")), BorderBrush = new SolidColorBrush(Color.Parse("#28282E")), BorderThickness = new Avalonia.Thickness(0, 0, 0, 1),
            Child = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Children =
                {
                    new TextBlock { Text = "屏幕共享", FontSize = 14.5, FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(Color.Parse("#F3F4F6")), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Margin = new Avalonia.Thickness(20, 0, 12, 0) },
                    pill,
                    renderer.TitleBarContent!
                }
            }
        };
        var grid = new Grid { RowDefinitions = new RowDefinitions("46,*") };
        var body = new Border { Padding = new Avalonia.Thickness(20), Child = page };
        Grid.SetRow(body, 1);
        grid.Children.Add(bar);
        grid.Children.Add(body);
        window.Content = grid;
        window.Show();
        for (int i = 0; i < 20; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); window.UpdateLayout(); System.Threading.Thread.Sleep(30); }
        window.CaptureRenderedFrame()?.Save(Path.Combine(dir, file));
        window.Close();
    }
}
