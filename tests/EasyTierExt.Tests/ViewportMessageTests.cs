using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using ScreenShare.Streaming;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>画面区域居中提示（viewport_message）与精简后的观看页工具栏。</summary>
public class ViewportMessageTests
{
    private static (Window Window, ViewportHostController Viewport, DeclarativePluginRenderer Renderer, Control Root) RenderViewer()
    {
        var window = new Window { Width = 1100, Height = 700 };
        var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport);
        var root = renderer.Render("screen-share", "main", ScreenShareUi.BuildViewerSchema(false, 8, viewportMessage: true, numberInput: false), null);
        window.Content = root;
        window.Show();
        for (int i = 0; i < 4; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        return (window, viewport, renderer, root);
    }

    private static Border MessageLayer(Control root) =>
        root.GetVisualDescendants().OfType<Border>().Single(b => Equals(b.Tag, DeclarativePluginRenderer.ViewportMessageTag));

    [Theory]
    [InlineData(1920, 1080, 1438, 766)]
    [InlineData(1080, 1920, 563, 766)]
    [InlineData(3840, 400, 1438, 686)]
    [InlineData(400, 3840, 518, 766)]
    public void ViewerWindowSize_ClampsExtremeAspectAndIncludesChrome(int width, int height, double expectedWidth, double expectedHeight)
    {
        var chrome = new Size(158, 46);
        var size = ViewportGeometry.ComputeViewerWindowSize(width, height, chrome, new Size(500, 360), new Size(1920, 1040));
        Assert.Equal(new Size(expectedWidth, expectedHeight), size);

        var content = new Size(size.Width - chrome.Width, size.Height - chrome.Height);
        var video = ViewportGeometry.FitImage(content, width, height);
        Assert.InRange(video.X, 0, content.Width);
        Assert.InRange(video.Y, 0, content.Height);
        Assert.Equal((double)width / height, video.Width / video.Height, 6);
    }

    [Fact]
    public void ViewerWindowSize_UsesMonitorWorkingArea()
    {
        var size = ViewportGeometry.ComputeViewerWindowSize(1920, 1080,
            new Size(158, 46), new Size(520, 360), new Size(800, 600));
        Assert.Equal(new Size(800, 407), size);
    }

    [Theory]
    [InlineData(46, 766)]
    [InlineData(84, 804)]
    [InlineData(164, 860)]
    public void ViewerHeight_UsesArrangedTitleBarAndStaysWithinWorkingArea(double titleHeight, double expectedHeight) =>
        Assert.Equal(expectedHeight,
            ViewportGeometry.CalibrateViewerHeight(1080, 1920, 563, new Size(158, titleHeight), 360, 860));

    [Theory]
    [InlineData(140, 520)]
    [InlineData(158, 520)]
    [InlineData(300, 660)]
    public void MainViewerMinimumWidth_LeavesSpaceBesideTheSidebar(double sidebarWidth, double expectedWidth) =>
        Assert.Equal(expectedWidth, MainWindow.ViewerMinimumWidth(sidebarWidth));

    [AvaloniaFact]
    public void ViewerWindowSizing_UsesReplacementViewAndKeepsLaterManualSize()
    {
        var previous = new Border();
        var replacement = new Border();
        var host = new Grid();
        host.Children.Add(previous);
        var window = new Window { Width = 1100, Height = 760, Content = host };
        window.Show();
        try
        {
            var frame = new PixelSize(720, 720);
            int measuredPrevious = 0;
            int measuredReplacement = 0;
            ViewerWindowSizing.Apply(window, "session", frame, previous, () =>
            {
                measuredPrevious++;
                return new Size(0, 46);
            });
            host.Children.Remove(previous);
            host.Children.Add(replacement);
            ViewerWindowSizing.Apply(window, "session", frame, replacement, () =>
            {
                measuredReplacement++;
                return new Size(0, 46);
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, measuredPrevious);
            Assert.Equal(2, measuredReplacement);

            window.Width = 600;
            ViewerWindowSizing.Apply(window, "session", new PixelSize(1920, 1080), replacement, () => new Size(0, 46));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(600d, window.Width);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Viewer_UsesEntireContentAreaAndIgnoresPreviousSessions()
    {
        var window = new Window { Width = 1100, Height = 700 };
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport) { TitleBarSupported = true };
        var schema = ScreenShareUi.BuildViewerTitleBarSchema(8);
        ScreenShareUi.ConfigureViewerLayout(schema, "new-session");
        var root = renderer.Render("screen-share", "main", schema, new Dictionary<string, JsonElement>
        {
            ["main_canvas"] = JsonSerializer.SerializeToElement(new { session = "old-session", message = "Old" })
        });
        window.Content = root;
        window.Show();
        try
        {
            for (int i = 0; i < 4; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            var message = MessageLayer(root);
            Assert.Equal(root.Bounds.Size, message.Bounds.Size);
            Assert.Equal(ScreenShareUi.ViewerConnectingMessage, ((TextBlock)message.Child!).Text);
            Assert.NotNull(renderer.TitleBarContent);
            Assert.DoesNotContain(root.GetVisualDescendants().OfType<Button>(), b => b.Content is "离开");

            renderer.ApplyValues(new Dictionary<string, JsonElement>
            {
                ["main_canvas"] = JsonSerializer.SerializeToElement(new { session = "old-session", message = (string?)null })
            });
            Assert.True(message.IsVisible);
            renderer.ApplyValues(new Dictionary<string, JsonElement>
            {
                ["main_canvas"] = JsonSerializer.SerializeToElement(new { session = "new-session", message = (string?)null, width = 1920, height = 1080 })
            });
            Assert.False(message.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Message_CoversViewport_HidesNative_AndClears()
    {
        var (window, viewport, renderer, root) = RenderViewer();
        try
        {
            var layer = MessageLayer(root);
            Assert.True(layer.IsVisible);
            Assert.Equal(ScreenShareUi.ViewerConnectingMessage, ((TextBlock)layer.Child!).Text);
            Assert.True(viewport.IsNativeSuppressed("screen-share", "main"));

            renderer.ApplyValues(new Dictionary<string, JsonElement>
            {
                ["main_canvas"] = JsonSerializer.SerializeToElement(new { message = ScreenShareProtocol.NoVideoYetCenterMessage })
            });
            Assert.Equal(ScreenShareProtocol.NoVideoYetCenterMessage, ((TextBlock)layer.Child!).Text);

            // 出画面：提示层隐藏，原生画面恢复显示
            renderer.ApplyValues(new Dictionary<string, JsonElement> { ["main_canvas"] = JsonSerializer.SerializeToElement(new { message = (string?)null }) });
            Assert.False(layer.IsVisible);
            Assert.False(viewport.IsNativeSuppressed("screen-share", "main"));
        }
        finally
        {
            window.Close();
            viewport.Dispose();
        }
    }

    [AvaloniaFact]
    public void ViewerToolbar_IsOneRow_NoLabelRows()
    {
        var (window, viewport, _, root) = RenderViewer();
        try
        {
            var texts = root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
            Assert.DoesNotContain("码率", texts);
            Assert.DoesNotContain("缓存", texts);
            Assert.DoesNotContain(ScreenShareUi.ControlModeHint, texts);

            // 旧宿主（没有顶栏数字框）：码率、直播缓存下拉与按钮在同一行
            var combos = root.GetVisualDescendants().OfType<ComboBox>().ToList();
            Assert.Equal(2, combos.Count);
            Assert.Empty(root.GetVisualDescendants().OfType<NumericUpDown>());
            var disconnect = root.GetVisualDescendants().OfType<Button>().Single(b => b.Content is string s && s == "离开"
                || b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "离开"));
            Assert.All(combos, c => Assert.Same(c.Parent, disconnect.Parent));
            Assert.Contains("缓存 1s", combos[1].GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
        }
        finally
        {
            window.Close();
            viewport.Dispose();
        }
    }
}
