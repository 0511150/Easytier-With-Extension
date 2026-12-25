using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Models;
using ScreenShare.Platform;
using ScreenShare.Streaming;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>屏幕共享 2.0.27：码率改为顶栏输入框，0~99，0 为自动（不设上限）；主程序 3.0.8 顶栏支持数字框。</summary>
public sealed class ScreenShareBitrateInputTests
{
    private static JsonElement J(object v) => JsonSerializer.SerializeToElement(v);

    [Fact]
    public void Range_IsZeroToNinetyNine_ZeroMeansAuto()
    {
        Assert.Equal((0, 99), (VideoBitrates.Auto, VideoBitrates.InputMax));
        Assert.True(VideoBitrates.IsValidSelection(0));
        Assert.True(VideoBitrates.IsValidSelection(99));
        Assert.False(VideoBitrates.IsValidSelection(-1));
        Assert.False(VideoBitrates.IsValid(0)); // 0 不是编码码率
        Assert.Equal(6, VideoBitrates.NormalizeSelection(5.5));
        Assert.Equal(0, VideoBitrates.NormalizeSelection(-3));
        Assert.Equal(99, VideoBitrates.NormalizeSelection(150));
        Assert.Equal(VideoBitrates.Default, VideoBitrates.NormalizeSelection(double.NaN));
        Assert.Equal(99, VideoBitrates.CapOf(0));
        Assert.Equal(99, VideoBitrates.CapOf(100));
        Assert.Equal(7, VideoBitrates.CapOf(7));
        Assert.Equal(99, VideoBitrates.Ladder[^1]);
        Assert.Equal(VideoBitrates.Default, ScreenShareUi.BitrateInputValue(-1));
        Assert.Equal(99, ScreenShareUi.BitrateInputValue(100));
    }

    [Fact]
    public void ViewerInput_AcceptsNumbersAndStrings_Normalized()
    {
        // 输入框禁止输入 0（只有下拉 allowAuto: true 时才接受 0）
        Assert.False(global::ScreenShare.Program.TryGetBitrate(J(0), out _));
        Assert.True(global::ScreenShare.Program.TryGetBitrate(J(0), out int auto, allowAuto: true));
        Assert.Equal(0, auto);
        Assert.True(global::ScreenShare.Program.TryGetBitrate(J(12.4), out int rounded));
        Assert.Equal(12, rounded);
        Assert.True(global::ScreenShare.Program.TryGetBitrate(J(250), out int capped));
        Assert.Equal(99, capped);
        Assert.True(global::ScreenShare.Program.TryGetBitrate(J("8"), out int text));
        Assert.Equal(8, text);
        Assert.False(global::ScreenShare.Program.TryGetBitrate(J("abc"), out _));
        Assert.False(global::ScreenShare.Program.TryGetBitrate(J(true), out _));
        Assert.False(global::ScreenShare.Program.TryGetBitrate(null, out _));
    }

    [Fact]
    public void Adapter_Auto_StartsAtTwenty_ClimbsPastIt_AndReturnsToStartWhenViewersLeave()
    {
        long now = 0;
        var adapter = new BitrateAdapter(VideoBitrates.Auto, () => now);
        Assert.True(adapter.Auto);
        Assert.Equal((99, VideoBitrates.AutoStart), (adapter.Cap, adapter.Effective));

        for (int i = 0; i <= 31; i++)
        {
            now += 1_000_000;
            adapter.Report("v", 1000, 0, 0, 0);
            adapter.Evaluate();
            if (i < 30) Assert.Equal(VideoBitrates.AutoStart, adapter.Effective);
        }
        Assert.True(adapter.Effective > VideoBitrates.AutoStart, $"实际 {adapter.Effective}");
        Assert.True(adapter.Effective <= 99);

        // 最后一位观众离开：回到起步值，而不是直接用最高码率
        Assert.True(adapter.Remove("v"));
        Assert.Equal(VideoBitrates.AutoStart, adapter.Effective);

        // 改回手动上限
        adapter.SetCap(8);
        Assert.False(adapter.Auto);
        Assert.Equal((8, 8), (adapter.Cap, adapter.Effective));
        adapter.SetCap(-5); // 不合法，忽略
        Assert.Equal(8, adapter.Cap);
    }

    [Fact]
    public void WireBitrate_FallsBackForSharersThatDoNotKnowAuto()
    {
        Assert.Equal(0, ScreenShareClient.WireBitrate(0, sharerModern: true, sharerAuto: true));
        Assert.Equal(37, ScreenShareClient.WireBitrate(37, sharerModern: true, sharerAuto: true));
        // 2.0.25 / 2.0.26：不认识 0，发上限 99
        Assert.Equal(99, ScreenShareClient.WireBitrate(0, sharerModern: true, sharerAuto: false));
        Assert.Equal(37, ScreenShareClient.WireBitrate(37, sharerModern: true, sharerAuto: false));
        // 更早：只认 2/4/8/12/16/20
        Assert.Equal(20, ScreenShareClient.WireBitrate(0, sharerModern: false, sharerAuto: false));
        Assert.Equal(4, ScreenShareClient.WireBitrate(5, sharerModern: false, sharerAuto: false));
    }

    [Fact]
    public void Status_ShowsAutoWithTheActualBitrate()
    {
        Assert.Equal("20 Mbps（自动）", ScreenShareUi.BitrateText(0, 20));
        Assert.Equal("自动", ScreenShareUi.BitrateText(0, null));
        var chip = ScreenShareUi.AutoBitrateChip(0, 30)!;
        Assert.Equal("自动 30 Mbps", chip.Text);
        Assert.Null(chip.Severity);
        var status = ScreenShareUi.StatusChips(null, true, true, null, 1, null, 30, 0, 1, null, effectiveMbps: 12);
        Assert.Contains(status, c => c.Text == "自动 12 Mbps");
    }

    [Fact]
    public void TitleBarSchema_UsesNumberInput_OrSelectOnOlderHosts()
    {
        var items = ScreenShareUi.BuildViewerTitleBarSchema(0).Sections[0].Items;
        var autoBtn = items.Single(i => i.Key == "btn_bitrate_auto");
        var number = items.Single(i => i.Key == "bitrate");
        Assert.Equal(items.IndexOf(autoBtn) + 1, items.IndexOf(number));
        Assert.Equal(("button", "Auto", UiItemStyles.Accent), (autoBtn.Type, autoBtn.Label, autoBtn.Style));
        Assert.Equal(("number", 1.0, 99.0, "Mbps"), (number.Type, number.Min!.Value, number.Max!.Value, number.Unit));
        Assert.Equal(VideoBitrates.AutoStart, number.Value!.Value.GetInt32());
        Assert.Contains("Auto", number.Label);
        Assert.Null(number.Options);

        var select = ScreenShareUi.BuildViewerTitleBarSchema(30, numberInTitle: false).Sections[0].Items.Single(i => i.Key == "bitrate");
        Assert.Equal("select", select.Type);
        Assert.Equal(30, select.Value!.Value.GetInt32());
        Assert.Equal(["自动", "2 Mbps", "5 Mbps", "8 Mbps", "12 Mbps", "16 Mbps", "20 Mbps", "30 Mbps"], select.Options!.Select(o => o.Label));
        Assert.Contains(UiFeatures.TitleNumber, UiFeatures.All);
    }

    [Fact]
    public async Task Server_AcceptsAuto_AndTellsOlderViewersTheCap()
    {
        var platform = new StubScreenSharePlatform();
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, platform, controlPort: 0);
        server.Start(["127.0.0.1"]);

        await using var modern = await TestViewer.ConnectAsync(server, new
        {
            type = "hello", viewer_name = "new", udp_port = 49998, proto = ScreenShareProtocol.Version, features = ScreenShareProtocol.Features.All
        });
        using (var welcome = JsonDocument.Parse(await modern.ReadAsync("welcome")))
        {
            Assert.Contains("bitrate_auto", welcome.RootElement.GetProperty("features").EnumerateArray().Select(e => e.GetString()));
        }
        await using var v226 = await TestViewer.ConnectAsync(server, new
        {
            type = "hello", viewer_name = "2.0.26", udp_port = 49997, proto = ScreenShareProtocol.Version, features = new[] { "fec", "rx_stats" }
        });
        await v226.ReadAsync("welcome");
        await using var old = await TestViewer.ConnectAsync(server, name: "old");
        await old.ReadAsync("welcome");

        // 默认已是 Auto（5 Mbps），先切到固定码率再切回 Auto，验证广播给各代观众
        await modern.SendAsync(new { type = "set_bitrate", bitrate_mbps = 12 });
        foreach (var viewer in new[] { modern, v226, old }) await viewer.ReadAsync("bitrate_state");

        await modern.SendAsync(new { type = "set_bitrate", bitrate_mbps = 0 });
        foreach (var (viewer, expected) in new[] { (modern, 0), (v226, 99), (old, 20) })
        {
            using var state = JsonDocument.Parse(await viewer.ReadAsync("bitrate_state"));
            Assert.Equal(expected, state.RootElement.GetProperty("bitrate_mbps").GetInt32());
            Assert.Equal(VideoBitrates.AutoStart, state.RootElement.GetProperty("effective_mbps").GetInt32());
        }
        Assert.Equal((0, VideoBitrates.AutoStart), (server.SelectedBitrateMbps, server.BitrateMbps));

        // 2.0.26 的观众可能发 100：按 99 处理
        await v226.SendAsync(new { type = "set_bitrate", bitrate_mbps = 100 });
        using (var state = JsonDocument.Parse(await modern.ReadAsync("bitrate_state")))
        {
            Assert.Equal(99, state.RootElement.GetProperty("bitrate_mbps").GetInt32());
        }
        Assert.Equal((99, 99), (server.SelectedBitrateMbps, server.BitrateMbps));
    }

    [AvaloniaFact]
    public void HostTitleBar_RendersCompactNumber_WithUnit_AndSendsOnEnter()
    {
        using var h = new GenericComponentsTests.Harness();
        var events = new List<(string Key, JsonElement? Value)>();
        var renderer = new DeclarativePluginRenderer((_, _, a) => { events.Add((a.Key, a.Value)); return Task.CompletedTask; }, h.Viewport) { TitleBarSupported = true };
        var schema = ScreenShareUi.BuildViewerTitleBarSchema(5);
        var page = renderer.Render("p", "m", schema, null);
        var title = Assert.IsAssignableFrom<Control>(renderer.TitleBarContent);
        h.Window.Content = new StackPanel { Children = { title, page } };
        h.Window.Show();
        h.Pump();

        var box = Assert.Single(title.GetVisualDescendants().OfType<NumericUpDown>());
        Assert.Equal(DeclarativePluginRenderer.TitleControlHeight, box.Bounds.Height, 1);
        Assert.Equal(DeclarativePluginRenderer.TitleNumberWidth, box.Bounds.Width, 1);
        Assert.Equal((1m, 99m, 5m), (box.Minimum, box.Maximum, box.Value!.Value));
        Assert.Contains("Auto", ToolTip.GetTip(box) as string);
        Assert.Contains(title.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Mbps");
        // 页面里不再有码率控件
        Assert.Empty(page.GetVisualDescendants().OfType<NumericUpDown>());

        Assert.DoesNotContain(events, e => e.Key == "bitrate"); // 渲染时不回传
        box.Focus();
        box.Value = 150; // 超出范围：截到 99
        box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        h.Pump();
        var sent = Assert.Single(events, e => e.Key == "bitrate");
        Assert.Equal(99, sent.Value!.Value.GetDouble());

        // 共享端回报后输入框跟着变
        renderer.ApplyValues(new Dictionary<string, JsonElement> { ["bitrate"] = J(8) });
        h.Pump();
        Assert.Equal(8m, box.Value);
    }
}
