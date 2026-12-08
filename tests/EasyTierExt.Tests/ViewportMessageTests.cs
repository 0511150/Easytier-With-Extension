using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
