using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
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
        for (int i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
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
                        new UiItem { Key = "btn_devices", Type = "button", Label = "管理设备" },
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
