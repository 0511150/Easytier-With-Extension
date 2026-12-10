using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Models;
using ScreenShare.Media;
using ScreenShare.Platform;
using ScreenShare.Streaming;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>屏幕共享的状态 / 能力小标签（chips）：标签文字短、说明在提示里；宿主渲染为随文字宽度的标签并带悬停提示。</summary>
public class ScreenShareChipsTests
{
    private static readonly ScreenShareCapabilities SoftwareOnly = new()
    {
        CanShareScreen = true,
        CanShareWindow = true,
        CanView = true,
        EncodeCodecs = [VideoCodec.H264],
        DecodeCodecs = [VideoCodec.H264],
        SoftwareEncodeCodecs = [VideoCodec.H264],
        SoftwareDecodeCodecs = [VideoCodec.H264]
    };

    [Fact]
    public void CapabilityChips_ShortTextWithTip()
    {
        var chips = ScreenShareUi.CapabilityChips(SoftwareOnly);
        Assert.Equal(["H.264 SW", "H.264 SW"], chips.Select(c => c.Text));
        Assert.Equal([UiIconNames.Upload, UiIconNames.Download], chips.Select(c => c.Icon));
        Assert.Equal("共享：仅支持 H.264 软件编码（CPU 占用较高）", chips[0].Tip);
        Assert.All(chips, c => Assert.Equal("warning", c.Severity));

        var full = new ScreenShareCapabilities
        {
            CanShareScreen = true, CanView = true,
            EncodeCodecs = [VideoCodec.Hevc, VideoCodec.H264], DecodeCodecs = [VideoCodec.Hevc, VideoCodec.H264]
        };
        Assert.Equal(["H.265 HW", "H.265 HW"], ScreenShareUi.CapabilityChips(full).Select(c => c.Text));

        var none = ScreenShareUi.CapabilityChips(new ScreenShareCapabilities { EncodeCodecs = [], DecodeCodecs = [] });
        Assert.Equal(["不可共享", "不可观看"], none.Select(c => c.Text));
        Assert.All(none, c => Assert.StartsWith("无法", c.Tip));
    }

    [Fact]
    public void SplitForPanel_TopKeepsStatusAndViewers_RestGoesToSharePanel()
    {
        var sharing = ScreenShareUi.StatusChips(null, true, true, null, 1, null, 30, 8, 0, null);
        var (top, details) = ScreenShareUi.SplitForPanel(sharing);
        Assert.Equal(["共享中", "观众 0"], top.Select(c => c.Text));
        Assert.Equal(["1 网络", "8 Mbps"], details.Select(c => c.Text));

        var idle = ScreenShareUi.StatusChips(null, false, true, null, 1, null, 30, 8, 0, null);
        (top, details) = ScreenShareUi.SplitForPanel(idle);
        Assert.Equal(["未开启", "就绪"], top.Select(c => c.Text));
        Assert.Empty(details);
    }

    [Fact]
    public void ShareButtonLabel_CarriesUploadCodecOnly()
    {
        var full = new ScreenShareCapabilities { CanShareScreen = true, CanView = true, EncodeCodecs = [VideoCodec.Hevc, VideoCodec.H264], DecodeCodecs = [VideoCodec.Hevc] };
        Assert.Equal("开始共享 · H.265 HW", ScreenShareUi.ShareButtonLabel(false, full));
        Assert.Equal("开始共享 · " + ScreenShareUi.CapabilityChips(SoftwareOnly)[0].Text, ScreenShareUi.ShareButtonLabel(false, SoftwareOnly));
        Assert.Equal("停止共享", ScreenShareUi.ShareButtonLabel(true, full));
        Assert.Equal("开始共享", ScreenShareUi.ShareButtonLabel(false, new ScreenShareCapabilities { EncodeCodecs = [], DecodeCodecs = [] }));
    }

    [Fact]
    public void StatusChips_SharingIdleAndOverride()
    {
        var sharing = ScreenShareUi.StatusChips(null, true, true, null, 1, null, 30, 8, 0, "共享端没有可用的 H.265 硬件编码器，使用 H.264。");
        Assert.Equal(["共享中", "1 网络", "8 Mbps", "观众 0", "H.264"], sharing.Select(c => c.Text));
        Assert.Equal("1 个虚拟网络在线", sharing[1].Tip);

        var encoding = ScreenShareUi.StatusChips(null, true, true, null, 1, new VideoEncoderInfo(1920, 1080, null, VideoCodec.H264, true, 30), 60, 8, 2, null);
        Assert.Equal(["共享中", "1920x1080@30", "8 Mbps", "观众 2", "H.264 SW"], encoding.Select(c => c.Text));

        Assert.Equal(["未开启", "就绪"], ScreenShareUi.StatusChips(null, false, true, null, 1, null, 30, 8, 0, null).Select(c => c.Text));
        Assert.Equal(["未开启", "无在线网络"], ScreenShareUi.StatusChips(null, false, true, null, 0, null, 30, 8, 0, null).Select(c => c.Text));

        var stopped = ScreenShareUi.StatusChips("已停止共享：缺少 ffmpeg。请安装", false, true, null, 1, null, 30, 8, 0, null);
        var only = Assert.Single(stopped);
        Assert.Equal("已停止共享", only.Text);
        Assert.Equal("已停止共享：缺少 ffmpeg。请安装", only.Tip);

        Assert.Equal("不可用", Assert.Single(ScreenShareUi.StatusChips(null, false, false, "需要屏幕录制权限。去设置", 1, null, 30, 8, 0, null)).Text);
    }

    [Fact]
    public void ChipJson_UsesLowercaseKeys()
    {
        var json = JsonSerializer.SerializeToElement(new ScreenShareUi.Chip("H.264 SW", "提示", UiIconNames.Upload, "warning"));
        Assert.Equal("H.264 SW", json.GetProperty("text").GetString());
        Assert.Equal("提示", json.GetProperty("tip").GetString());
        Assert.Equal("upload", json.GetProperty("icon").GetString());
        Assert.Equal("warning", json.GetProperty("severity").GetString());
    }

    [Fact]
    public async Task Thumbnail_ServerRepliesOnceWithoutCountingViewer_ClientFetches()
    {
        int calls = 0;
        await using var server = new ScreenShareServer(new ShareSettings { ShareAudio = false }, new StubScreenSharePlatform(), controlPort: 0)
        {
            ThumbnailProvider = () => { Interlocked.Increment(ref calls); return Task.FromResult<string?>("QUJD"); }
        };
        server.Start(["127.0.0.1"]);
        int port = server.BoundControlPort!.Value;

        Assert.Equal("QUJD", await ScreenShareClient.FetchThumbnailAsync("127.0.0.1", port, TimeSpan.FromSeconds(5)));
        // 缓存：紧接着再要一次不重新截图；不计入观众
        Assert.Equal("QUJD", await ScreenShareClient.FetchThumbnailAsync("127.0.0.1", port, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, calls);
        Assert.Equal(0, server.ActiveViewerCount);

        // 连不上：返回 null，不抛异常
        Assert.Null(await ScreenShareClient.FetchThumbnailAsync("127.0.0.1", 1, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void PeerTile_ShortChipsAndActions()
    {
        var tile = JsonSerializer.SerializeToElement(ScreenShareUi.PeerTile("n|10.10.10.10", "Hahacool", "10.10.10.10", "Minecraft", "程序@30", true, true, null));
        Assert.Equal(["Hahacool", "Minecraft"], tile.GetProperty("chips").EnumerateArray().Select(c => c.GetProperty("text").GetString()));
        Assert.Equal("正在共享：Minecraft · 程序@30", tile.GetProperty("chips")[1].GetProperty("tip").GetString());
        Assert.Equal(["watch", "control_watch"], tile.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("id").GetString()));
        Assert.Equal("正在获取画面", tile.GetProperty("placeholder").GetString());

        var noControl = JsonSerializer.SerializeToElement(ScreenShareUi.PeerTile("x", "", "10.0.0.2", null, null, false, true, null, fetched: true));
        Assert.Equal(["10.0.0.2"], noControl.GetProperty("chips").EnumerateArray().Select(c => c.GetProperty("text").GetString()));
        Assert.Equal(["watch"], noControl.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("id").GetString()));
        Assert.Equal("暂无预览", noControl.GetProperty("placeholder").GetString());

        // 本机不能观看：没有按钮
        Assert.Empty(JsonSerializer.SerializeToElement(ScreenShareUi.PeerTile("x", "a", "b", null, null, true, false, null)).GetProperty("actions").EnumerateArray());
    }

    [Fact]
    public void SelfTile_PreviewOnly()
    {
        var tile = JsonSerializer.SerializeToElement(ScreenShareUi.SelfTile("OSAKASTAR", "显示器 1", "aW1n", fetched: true));
        Assert.Equal(ScreenShareUi.SelfTileId, tile.GetProperty("id").GetString());
        Assert.Equal(["本机 · OSAKASTAR", "显示器 1"], tile.GetProperty("chips").EnumerateArray().Select(c => c.GetProperty("text").GetString()));
        Assert.Equal("aW1n", tile.GetProperty("image_base64").GetString());
        // 自己的画面不能观看 / 远控，也就没有按钮，点缩略图不触发操作
        Assert.Empty(tile.GetProperty("actions").EnumerateArray());
        Assert.Equal("正在获取画面", JsonSerializer.SerializeToElement(ScreenShareUi.SelfTile("", null, null, false)).GetProperty("placeholder").GetString());
    }

    [Fact]
    public void MonitorThumbnailSize_KeepsScreenAspect()
    {
        Assert.Equal((384, 240), ScreenShareUi.MonitorThumbnailSize(1920, 1200));
        Assert.Equal((384, 216), ScreenShareUi.MonitorThumbnailSize(1920, 1080));
        Assert.Equal((384, 216), ScreenShareUi.MonitorThumbnailSize(0, 0));
        Assert.Equal((384, 480), ScreenShareUi.MonitorThumbnailSize(1080, 1920));
    }

    [AvaloniaFact]
    public void Renderer_TileGrid_ShowsChipsButtonsAndRaisesRowAction()
    {
        var window = new Window { Width = 900, Height = 600 };
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var actions = new List<EasyTierExt.Contracts.Ipc.EventUiActionParams>();
        var renderer = new DeclarativePluginRenderer((_, _, a) => { actions.Add(a); return Task.CompletedTask; }, viewport);
        var tiles = new[] { ScreenShareUi.PeerTile("n|1", "Hahacool", "10.10.10.10", "Minecraft", null, true, true, null) };
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "peers", Title = "正在共享的节点", Fill = true, Layout = UiSection.EdgeToEdgeLayout,
                    Items = [new UiItem { Key = "peers_grid", Type = "tile_grid", Placeholder = "暂无节点", Value = JsonSerializer.SerializeToElement(tiles) }]
                }
            ]
        };
        var root = renderer.Render("p", "m", schema, null);
        window.Content = root;
        window.Show();
        for (int i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }

        Assert.True(DeclarativePluginRenderer.IsEdgeToEdgePage(schema));
        Assert.False(DeclarativePluginRenderer.IsViewerPage(schema));
        var scroller = Assert.IsType<ScrollViewer>(root);
        var stack = Assert.IsType<FillStackPanel>(scroller.Content);
        var peers = Assert.IsType<Grid>(stack.FillChild);
        Assert.Null(peers.Background);
        Assert.Equal(default, peers.Margin);
        Assert.Equal(0, peers.Bounds.X);
        Assert.Equal(0, peers.Bounds.Y);
        Assert.InRange(peers.Bounds.Width, scroller.Bounds.Width - 1, scroller.Bounds.Width + 1);
        Assert.InRange(peers.Bounds.Height, scroller.Bounds.Height - 1, scroller.Bounds.Height + 1);
        Assert.Equal(new Avalonia.Thickness(12, 10, 12, 0), peers.Children[0].Margin);

        var texts = root.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("Minecraft", texts);
        Assert.DoesNotContain("暂无节点", root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text));
        var aspect = root.GetVisualDescendants().OfType<AspectBox>().Single();
        Assert.InRange(aspect.Bounds.Height, aspect.Bounds.Width / 16 * 9 - 1, aspect.Bounds.Width / 16 * 9 + 1);

        var watch = root.GetVisualDescendants().OfType<Button>().First(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "观看") || b.Content as string == "观看");
        watch.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var a = Assert.Single(actions);
        Assert.Equal(("peers_grid", "watch", "n|1"), (a.Key, a.Action, a.RowId));

        // 没有节点时显示占位文字
        renderer.ApplyValues(new Dictionary<string, JsonElement> { ["peers_grid"] = JsonSerializer.SerializeToElement(Array.Empty<object>()) });
        for (int i = 0; i < 2; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        Assert.Contains("暂无节点", root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text));
        Assert.InRange(peers.Bounds.Height, scroller.Bounds.Height - 1, scroller.Bounds.Height + 1);
        window.Close();
    }

    [AvaloniaFact]
    public void SharingToolbar_RendersLiveSettingsAndLeavesTheAudioListForThePicker()
    {
        var settings = new UiItem[]
        {
            new() { Key = "fps", Type = "segmented", Label = "FPS", Value = JsonSerializer.SerializeToElement(30),
                Options = [new() { Label = "30 FPS", Value = JsonSerializer.SerializeToElement(30) }] },
            new() { Key = "share_audio", Type = "switch", Label = "Share audio" },
            new() { Key = "audio_apps", Type = "item_list" },
            new() { Key = "allow_control", Type = "switch", Label = "Allow remote control", Disabled = true }
        };
        var status = JsonSerializer.SerializeToElement(new[] { new ScreenShareUi.Chip("Sharing") });
        var toolbar = ScreenShareUi.BuildSharingToolbar(status, settings, titleBar: true, sharing: true);
        Assert.Equal("title", toolbar.Layout);
        Assert.Equal(["share_status", "btn_share_panel", "fps", "share_audio", "allow_control"], toolbar.Items.Select(i => i.Key));
        Assert.Equal(["audio_apps"], settings.Where(i => !ScreenShareUi.IsSharingTitleSetting(i)).Select(i => i.Key));

        var window = new Window();
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport) { TitleBarSupported = true };
        var page = renderer.Render("screen-share", "main", new UiPageSchema { Sections = [toolbar] }, null);
        var title = Assert.IsAssignableFrom<Panel>(renderer.TitleBarContent);
        var statusContent = Assert.IsAssignableFrom<Panel>(renderer.TitleBarStatus);
        var host = new StackPanel { Children = { statusContent, title, page } };
        window.Content = host;
        window.Show();
        try
        {
            window.UpdateLayout();
            Assert.Contains(statusContent.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "Sharing");
            Assert.DoesNotContain(title.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "Sharing");
            Assert.Single(title.GetVisualDescendants().OfType<ComboBox>());
            var toggles = title.GetVisualDescendants().OfType<Button>()
                .Where(button => Equals(button.Tag, DeclarativePluginRenderer.IconToggleTag)).ToList();
            Assert.Equal(2, toggles.Count);
            Assert.Single(toggles, button => !button.IsEnabled);
            Assert.Empty(page.GetVisualDescendants().OfType<ComboBox>());
        }
        finally
        {
            window.Close();
        }

        var legacy = ScreenShareUi.BuildSharingToolbar(status, settings, titleBar: false, sharing: true);
        Assert.Null(legacy.Layout);
        Assert.True(legacy.Compact);
        Assert.Equal(["share_status", "btn_share_panel"], legacy.Items.Select(i => i.Key));
        Assert.DoesNotContain(ScreenShareUi.BuildSharingToolbar(status, settings, titleBar: true, sharing: false).Items,
            ScreenShareUi.IsSharingTitleSetting);
    }

    [AvaloniaFact]
    public void Renderer_ChipsSizeToTextShowTipAndUpdate()
    {
        var window = new Window { Width = 600, Height = 400 };
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport);
        var schema = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "s",
                    Items =
                    [
                        new UiItem
                        {
                            Key = "status",
                            Type = "chips",
                            Value = JsonSerializer.SerializeToElement(ScreenShareUi.CapabilityChips(SoftwareOnly))
                        }
                    ]
                }
            ]
        };
        var root = renderer.Render("p", "m", schema, null);
        window.Content = root;
        window.Show();
        for (int i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }

        var wrap = root.GetVisualDescendants().OfType<WrapPanel>().Single();
        var chips = wrap.Children.OfType<Border>().ToList();
        Assert.Equal(2, chips.Count);
        Assert.Equal("共享：仅支持 H.264 软件编码（CPU 占用较高）", ToolTip.GetTip(chips[0]));
        // 宽度随文字，不占满整行
        Assert.All(chips, c => Assert.InRange(c.Bounds.Width, 20, 160));

        renderer.ApplyValues(new Dictionary<string, JsonElement>
        {
            ["status"] = JsonSerializer.SerializeToElement(new[] { new ScreenShareUi.Chip("共享中", null, null, "success") })
        });
        Assert.Single(wrap.Children);
    }
}
