using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>画面上的小标签（viewport_overlay）、屏幕共享观看页把小标签放到画面上、主窗口顶栏只有“最小化”。</summary>
public sealed class ViewportOverlayTests
{
    private static JsonElement J(object v) => JsonSerializer.SerializeToElement(v);

    private static UiPageSchema OverlaySchema() => new()
    {
        Sections =
        [
            new UiSection
            {
                Id = "canvas",
                Items =
                [
                    new UiItem { Key = "main_canvas", Type = "viewport" },
                    new UiItem { Key = "chips_a", Type = "chips", Style = UiItemStyles.Overlay, Value = J(new[] { new { text = "test (10.10.10.254)" } }) },
                    new UiItem { Key = "chips_b", Type = "chips", Style = UiItemStyles.Overlay, Value = J(new[] { new { text = "H.265 硬解" } }) }
                ]
            }
        ]
    };

    private static (Window Window, ViewportHostController Viewport, DeclarativePluginRenderer Renderer, Control Page) Show(ViewportHostMode mode, UiPageSchema schema)
    {
        var window = new Window { Width = 900, Height = 600 };
        var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask, null, mode);
        var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport);
        var page = renderer.Render("p", "main", schema, null);
        window.Content = page;
        window.Show();
        for (int i = 0; i < 5; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        return (window, viewport, renderer, page);
    }

    private static Border OverlayOf(Control page) =>
        page.GetVisualDescendants().OfType<Border>().Single(b => Equals(b.Tag, DeclarativePluginRenderer.ViewportOverlayTag));

    /// <summary>叠在画面层上：与居中提示层同属画面的层叠网格。</summary>
    private static bool OnPicture(Border overlay) =>
        overlay.Parent is Grid g && g.Children.OfType<Border>().Any(b => Equals(b.Tag, DeclarativePluginRenderer.ViewportMessageTag));

    [AvaloniaFact]
    public void HostRenderedViewport_ChipsOverlayPicture_TwoThirdsOpaque_NotHitTestable()
    {
        var (window, viewport, _, page) = Show(ViewportHostMode.SharedMemory, OverlaySchema());
        var overlay = OverlayOf(page);
        Assert.True(OnPicture(overlay));
        Assert.Equal(0.67, overlay.Opacity, 2);
        Assert.False(overlay.IsHitTestVisible); // 不挡远控键鼠
        Assert.Equal(2, overlay.GetVisualDescendants().OfType<TextBlock>().Count(t => t.Text is "test (10.10.10.254)" or "H.265 硬解"));
        window.Close();
        viewport.Dispose();
    }

    [AvaloniaFact]
    public void NativeChildViewport_ChipsAbovePicture_ThenMoveOntoPictureWhenModeChanges()
    {
        var (window, viewport, _, page) = Show(ViewportHostMode.Hwnd, OverlaySchema());
        var overlay = OverlayOf(page);
        Assert.False(OnPicture(overlay)); // 原生子窗口会盖住叠加层：排在画面上方
        Assert.Equal(1, overlay.Opacity);

        // 插件改用宿主绘制的嵌入方式：小标签移到画面上
        viewport.GetOrCreateHost("p", "main", [ViewportModes.SharedMemory]);
        Dispatcher.UIThread.RunJobs();
        Assert.True(OnPicture(OverlayOf(page)));
        Assert.Equal(0.67, OverlayOf(page).Opacity, 2);
        window.Close();
        viewport.Dispose();
    }

    [AvaloniaFact]
    public void ChipValuesUpdate_OnOverlay()
    {
        var (window, viewport, renderer, page) = Show(ViewportHostMode.SharedMemory, OverlaySchema());
        renderer.ApplyValues(new Dictionary<string, JsonElement> { ["chips_a"] = J(new[] { new { text = "1920x1080@60" } }) });
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(OverlayOf(page).GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "1920x1080@60");
        window.Close();
        viewport.Dispose();
    }

    [AvaloniaFact]
    public void ScreenShareViewer_StatusFollowsImageEdgeWithoutMeasuringOrInterceptingInput()
    {
        var schema = ScreenShare.Streaming.ScreenShareUi.BuildViewerTitleBarSchema(2, chipsOnViewport: true);
        ScreenShare.Streaming.ScreenShareUi.ConfigureViewerLayout(schema, "session");
        var canvas = schema.Sections.Single(s => s.Layout == "viewer");
        canvas.Items.Single(i => i.Type == "viewport").Value = J(new { session = "session", width = 480, height = 720 });
        var (window, viewport, renderer, page) = Show(ViewportHostMode.SharedMemory, schema);
        try
        {
            var overlay = OverlayOf(page);
            var layer = Assert.IsType<ViewportStatusLayer>(overlay.Parent);
            Assert.Equal(default, layer.DesiredSize);
            Assert.False(layer.IsHitTestVisible);
            Assert.False(overlay.IsHitTestVisible);
            Assert.Equal(1, overlay.Opacity);
            var picture = ViewportGeometry.FitImage(layer.Bounds.Size, 480, 720);
            Assert.True(picture.X > 0);
            Assert.InRange(Math.Abs(picture.X + 10 - overlay.Bounds.X), 0, 0.5 / window.RenderScaling);
            Assert.InRange(Math.Abs(picture.Y + 8 - overlay.Bounds.Y), 0, 0.5 / window.RenderScaling);

            renderer.ApplyValues(new Dictionary<string, JsonElement>
            {
                ["viewer_status"] = J(new[] { new { text = "1920x1080@60" } }),
                ["main_canvas"] = J(new { session = "session", width = 1920, height = 1080 })
            });
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            picture = ViewportGeometry.FitImage(layer.Bounds.Size, 1920, 1080);
            Assert.True(picture.Y > 0);
            Assert.InRange(Math.Abs(picture.X + 10 - overlay.Bounds.X), 0, 0.5 / window.RenderScaling);
            Assert.InRange(Math.Abs(picture.Y + 8 - overlay.Bounds.Y), 0, 0.5 / window.RenderScaling);
            var text = Assert.Single(overlay.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "1920x1080@60");
            var chip = Assert.IsType<Border>(Assert.IsType<StackPanel>(text.Parent).Parent);
            Assert.Null(chip.Background);
            Assert.Equal(default, chip.BorderThickness);
            Assert.NotNull(Assert.IsType<StackPanel>(chip.Child).Effect);
        }
        finally
        {
            window.Close();
            viewport.Dispose();
        }
    }

    [Fact]
    public void ScreenShareViewer_ChipsOnViewport_WhenHostSupportsOverlay()
    {
        Assert.Contains(UiFeatures.ViewportOverlay, UiFeatures.All);
        var onPicture = ScreenShare.Streaming.ScreenShareUi.BuildViewerTitleBarSchema(2, 5, chipsOnViewport: true);
        var title = onPicture.Sections.Single(s => s.Layout == "title");
        Assert.DoesNotContain(title.Items, i => i.Type == "chips");
        Assert.Equal(["btn_bitrate_auto", "bitrate", "buffer", "btn_mute", "btn_control", "btn_disconnect"], title.Items.Select(i => i.Key));
        var canvas = onPicture.Sections.Single(s => s.Items.Any(i => i.Type == "viewport"));
        Assert.Equal(["viewer_status", "viewer_codec"], canvas.Items.Where(i => i.Type == "chips").Select(i => i.Key));
        Assert.All(canvas.Items.Where(i => i.Type == "chips"), i => Assert.Equal(UiItemStyles.Overlay, i.Style));

        // 旧主程序：仍在顶栏
        var inTitle = ScreenShare.Streaming.ScreenShareUi.BuildViewerTitleBarSchema(2, 5);
        Assert.Equal(2, inTitle.Sections.Single(s => s.Layout == "title").Items.Count(i => i.Type == "chips"));
    }

    [AvaloniaFact]
    public void MainWindowCaption_MinimizeOnly_PluginWindowsKeepAllThree()
    {
        bool was = WindowChrome.Enabled;
        WindowChrome.Enabled = true;
        try
        {
            var window = new Window();
            var main = Assert.IsType<StackPanel>(WindowChrome.CreateCaptionButtons(window, minimizeOnly: true));
            Assert.Contains(main.Children, c => Equals(c.Tag, WindowChrome.CaptionSeparatorTag));
            Assert.Equal(["最小化"], main.Children.Where(c => Equals(c.Tag, WindowChrome.CaptionTag)).Select(c => ToolTip.GetTip(c) as string));
            var page = Assert.IsType<StackPanel>(WindowChrome.CreateCaptionButtons(window));
            Assert.Contains(page.Children, c => Equals(c.Tag, WindowChrome.CaptionSeparatorTag));
            Assert.Equal(["最小化", "最大化", "关闭"], page.Children.Where(c => Equals(c.Tag, WindowChrome.CaptionTag)).Select(c => ToolTip.GetTip(c) as string));
        }
        finally
        {
            WindowChrome.Enabled = was;
        }
    }
}
