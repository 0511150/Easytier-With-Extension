using System.Text.Json;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using Xunit;

namespace EasyTierExt.Tests;

public sealed class NetworkActionHeadlessTests
{
    private const string ActionKey = "manage_devices";
    private const string RowState = "在线";
    private const string RowDetail = "可以使用对方的 MCP";

    [AvaloniaFact]
    public void NetworkButton_HoverPressAndReleasePreserveLayout()
    {
        var button = new NetworkStatusButton();
        int clicks = 0;
        button.SetAction(() => { clicks++; return Task.CompletedTask; }, "Devices");
        var window = new Window { Width = 420, Height = 160, Content = new Grid { Children = { button } } };
        try
        {
            window.Show();
            Settle(window);
            var scale = Assert.IsType<ScaleTransform>(button.RenderTransform);
            Assert.NotEmpty(button.Transitions!);
            Assert.Equal(2, scale.Transitions!.Count);
            button.Transitions = null;
            scale.Transitions = null;
            var original = button.Bounds;
            var rest = button.Background;
            var center = original.Center;
            window.MouseMove(center);
            Settle(window);
            Assert.NotSame(rest, button.Background);
            window.MouseDown(center, MouseButton.Left);
            Settle(window);
            Assert.InRange(scale.ScaleX, 0.9, 0.99);
            Assert.Equal(original, button.Bounds);
            window.MouseUp(center, MouseButton.Left);
            window.MouseMove(new Point(1, 1));
            Settle(window);
            Assert.Equal(1, scale.ScaleX);
            Assert.Same(rest, button.Background);
            Assert.Equal(1, clicks);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void NetworkAction_TracksTooltip_AnchorsDeviceTable_AndClearsOnNavigation()
    {
        var networkButton = new NetworkStatusButton();
        var overlayHost = new Grid();
        var content = new StackPanel { Children = { networkButton, overlayHost } };
        var window = new Window { Width = 640, Height = 420, Content = content };
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var events = new List<(string PluginId, string MenuId, EventUiActionParams Action)>();
        var renderer = new DeclarativePluginRenderer((plugin, menu, action) =>
        {
            events.Add((plugin, menu, action));
            return Task.CompletedTask;
        }, viewport)
        {
            NetworkButton = networkButton,
            OverlayHost = overlayHost,
            TitleBarSupported = true
        };

        try
        {
            overlayHost.Children.Add(renderer.Render("plugin", "page", Page(), null));
            window.Show();
            Settle(window);
            Assert.Equal("已配对：Alpha", ToolTip.GetTip(networkButton));
            Assert.True(networkButton.IsVisible);
            Assert.Equal("配对设备", networkButton.Content);
            Assert.True(networkButton.IsHitTestVisible);

            renderer.ApplyValues(new Dictionary<string, JsonElement>
            {
                [ActionKey] = JsonSerializer.SerializeToElement(new { tooltip = "已配对：Alpha、Beta" })
            });
            Assert.Equal("已配对：Alpha、Beta", ToolTip.GetTip(networkButton));

            networkButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var click = Assert.Single(events);
            Assert.Equal(("plugin", "page", ActionKey, "click"),
                (click.PluginId, click.MenuId, click.Action.Key, click.Action.Action));

            Assert.True(renderer.TryUpdateOverlaysOnly("plugin", "page", Page(showDevices: true), null));
            Settle(window);
            var popup = Assert.Single(renderer.Overlays).Value;
            Assert.True(popup.IsOpen);
            Assert.Same(networkButton, popup.PlacementTarget);
            var state = Assert.Single(popup.Child!.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Text == RowState));
            Assert.Equal(RowDetail, ToolTip.GetTip(state));

            var nextPage = renderer.Render("another-plugin", "another-page", new UiPageSchema(), null);
            overlayHost.Children.Clear();
            overlayHost.Children.Add(nextPage);
            Settle(window);
            Assert.False(networkButton.IsVisible);
            Assert.False(networkButton.IsHitTestVisible);
            Assert.Null(ToolTip.GetTip(networkButton));
            networkButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Single(events);
        }
        finally
        {
            window.Close();
        }
    }

    private static UiPageSchema Page(bool showDevices = false)
    {
        var page = new UiPageSchema
        {
            NetworkAction = new UiItem
            {
                Key = ActionKey,
                Type = "icon_button",
                Label = "管理设备",
                Value = JsonSerializer.SerializeToElement(new { tooltip = "已配对：Alpha" })
            }
        };
        if (showDevices)
        {
            page.Sections.Add(new UiSection
            {
                Id = "devices",
                Title = "设备",
                Overlay = ActionKey,
                Items =
                [
                    new UiItem
                    {
                        Key = "devices_table",
                        Type = "table",
                        Columns = [new UiTableColumn { Key = "state", Label = "状态", TooltipKey = "state_detail" }],
                        Value = JsonSerializer.SerializeToElement(new[] { new { row_id = "alpha", state = RowState, state_detail = RowDetail } })
                    }
                ]
            });
        }
        return page;
    }

    private static void Settle(Window window)
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }
}
