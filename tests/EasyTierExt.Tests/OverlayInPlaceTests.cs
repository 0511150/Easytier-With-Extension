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
