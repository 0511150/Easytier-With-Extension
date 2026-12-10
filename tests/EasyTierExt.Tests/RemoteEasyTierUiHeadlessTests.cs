using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using RemoteEasyTier;
using RemoteEasyTier.Model;
using RemoteEasyTier.Remote;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// EasyTier 服务器管理页面与宿主 <c>network_config</c> 控件的无界面测试；设置 <c>EASYTIER_UI_SHOTS</c> 时同时保存截图（remote-*.png）。
/// </summary>
public sealed class RemoteEasyTierUiHeadlessTests
{
    private const string PluginId = "remote-easytier";
    private const string MenuId = "main";

    private static readonly ServerProfile Hk = new()
    {
        Id = "s1", Name = "香港 VPS", Host = "203.0.113.5", User = "root", HostKey = "q2W3e4R5t6Y7u8I9o0PaSdFgHjKl"
    };

    private static readonly string Toml = """
        instance_name = "default"
        dhcp = true
        listeners = ["tcp://0.0.0.0:11010", "udp://0.0.0.0:11010"]
        rpc_portal = "127.0.0.1:15888"

        [network_identity]
        network_name = "office"
        network_secret = "s3cret"

        [[peer]]
        uri = "tcp://public.easytier.top:11010"

        [[port_forward]]
        bind_addr = "0.0.0.0:2222"
        dst_addr = "10.126.126.2:22"
        proto = "tcp"

        [flags]
        enable_quic_proxy = true
        mtu = 1300
        """;

    private static RemoteView Connected(string? overlay = null, ServerForm? form = null) => new()
    {
        Servers = [Hk, new ServerProfile { Id = "s2", Name = "家里 NAS", Host = "nas.example.com", User = "admin", Port = 2222 }],
        SelectedId = "s1",
        Connected = true,
        Probe = RemoteCommands.ParseProbe("uid=0\narch=x86_64\nhostname=hk-vps\nos=Ubuntu 24.04 LTS\ninit=systemd\nversion=easytier-core 2.4.5-1a2b3c4\nunit=1\nactive=active\nenabled=enabled\n"),
        Toml = Toml,
        ConfigExists = true,
        Logs = "2026-12-05T10:00:01+08:00 hk-vps easytier-core[812]: new peer connection added\n2026-12-05T10:00:02+08:00 hk-vps easytier-core[812]: route updated",
        Node = new RemoteNodeStatus("10.126.126.1/24", "hk-vps", 3),
        LatestTag = "v2.4.6",
        Overlay = overlay,
        Form = form
    };

    private sealed class Page : IDisposable
    {
        public required Window Window { get; init; }
        public required ViewportHostController Viewport { get; init; }
        public required DeclarativePluginRenderer Renderer { get; init; }
        public List<EventUiActionParams> Actions { get; } = [];
        public void Dispose()
        {
            Window.Close();
            Viewport.Dispose();
        }
    }

    private static Page Render(RemoteView view, bool hasEditor = true, double width = 1180, double height = 780, string? pluginId = null)
    {
        bool Has(string f) => hasEditor || f != UiFeatures.NetworkConfig;
        var window = new Window { Width = width, Height = height, Background = new SolidColorBrush(Color.Parse("#141416")) };
        var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        List<EventUiActionParams>? actions = null;
        var renderer = new DeclarativePluginRenderer((_, _, a) =>
        {
            actions!.Add(a);
            return Task.CompletedTask;
        }, viewport);
        var page = new Page { Window = window, Viewport = viewport, Renderer = renderer };
        actions = page.Actions;
        var values = RemoteUi.BuildValues(view, Has).ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value));
        window.Content = new Border { Padding = new Thickness(20), Child = renderer.Render(pluginId ?? PluginId + "-" + Guid.NewGuid().ToString("N"), MenuId, RemoteUi.BuildSchema(view, Has, true), values) };
        window.Show();
        Layout(window);
        return page;
    }

    private static void Layout(Window window)
    {
        for (int i = 0; i < 8; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            window.UpdateLayout();
        }
    }

    private static void Shot(Window window, string name)
    {
        if (AvaloniaTestApp.ShotDirectory is not { } dir) return;
        Directory.CreateDirectory(dir);
        for (int i = 0; i < 6; i++) { Layout(window); Thread.Sleep(30); }
        window.CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png"));
    }

    private static void ClickTab(Window window, string title)
    {
        var header = window.GetVisualDescendants().OfType<Border>().Single(b => Equals(b.Tag, "tab:" + title));
        var p = header.TranslatePoint(new Point(header.Bounds.Width / 2, header.Bounds.Height / 2), window)!.Value;
        window.MouseDown(p, MouseButton.Left);
        window.MouseUp(p, MouseButton.Left);
        Layout(window);
    }

    private static Button ButtonWithText(Visual root, string text) =>
        root.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && Equals(b.Content, text));

    [AvaloniaFact]
    public void Connected_ShowsAdvancedAndLogsOnly_AndSaveSendsToml()
    {
        using var page = Render(Connected());
        var w = page.Window;
        var editor = w.GetVisualDescendants().OfType<Border>().Single(b => Equals(b.Tag, DeclarativePluginRenderer.NetworkConfigTag));
        // 编辑器占满剩余高度（顶部服务器栏与状态行之下）
        Assert.True(editor.Bounds.Height > 400, $"编辑器高度 {editor.Bounds.Height}");
        // 服务器上只要高级设置与运行日志，没有普通设置
        Assert.DoesNotContain(w.GetVisualDescendants().OfType<Border>(), b => Equals(b.Tag, "tab:" + NetworkConfigForms.TabGeneral));
        foreach (var tab in new[] { NetworkConfigForms.TabAdvanced, NetworkConfigForms.TabLogs })
        {
            Assert.Single(w.GetVisualDescendants().OfType<Border>(), b => Equals(b.Tag, "tab:" + tab));
        }
        // 服务状态与操作并入顶部一行：左侧状态标签，右侧全是图标按钮，没有单独的状态行
        var texts = w.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("运行中 · 2.4.5 · 3 个节点", texts); // 版本号去掉构建哈希
        Assert.DoesNotContain(w.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content is string s && (s == "停止" || s == "断开"));
        // 没有启动 / 停止按钮
        Assert.DoesNotContain(w.GetVisualDescendants().OfType<Button>(), b => ToolTip.GetTip(b) as string is "停止" or "启动");
        var settings = w.GetVisualDescendants().OfType<Button>().Single(b => ToolTip.GetTip(b) as string == "服务器设置");
        var add = w.GetVisualDescendants().OfType<Button>().Single(b => ToolTip.GetTip(b) as string == "添加服务器");
        // 断开连接、重启、开机自启、更新核心、编辑、删除不在顶栏
        var tips = w.GetVisualDescendants().OfType<Button>().Where(b => b.Content is Viewbox).Select(b => ToolTip.GetTip(b) as string).OfType<string>().ToList();
        Assert.Equal(["添加服务器", "服务器设置"], tips.Where(t => t is "添加服务器" or "服务器设置" or "刷新状态与日志").ToList());
        Assert.DoesNotContain(tips, t => t is "断开" or "断开连接");
        Assert.DoesNotContain(tips, t => t.Contains("重启") || t.Contains("自启") || t.Contains("核心") || t is "编辑服务器" or "删除服务器");
        Assert.True(Math.Abs(settings.TranslatePoint(default, w)!.Value.Y - add.TranslatePoint(default, w)!.Value.Y) < 2, "操作按钮应在同一行");
        Assert.All(new[] { settings, add }, b => Assert.IsType<Viewbox>(b.Content));
        Shot(w, "remote-one-row");
        // 默认打开高级设置：功能开关、各项设置，下面是访问控制、端口转发（与主程序相同）
        Assert.Contains(w.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == NetworkConfigForms.AclSectionTitle);
        Assert.Contains(w.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == NetworkConfigForms.PortForwardSectionTitle);
        Assert.Contains(w.GetVisualDescendants().OfType<TextBox>(), t => t.Text == "10.126.126.2:22");
        Assert.Contains(w.GetVisualDescendants().OfType<Border>(), b => Equals(b.Tag, NetworkConfigForms.RowSeparatorTag));
        // 列表项：标题与输入框同一行，已添加的条目在输入框下面
        var label = w.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "监听地址");
        var input = w.GetVisualDescendants().OfType<TextBox>().Single(t => t.Watermark == "如 tcp://0.0.0.0:11010");
        var chip = w.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "tcp://0.0.0.0:11010");
        double Y(Visual v) => v.TranslatePoint(default, w)!.Value.Y;
        Assert.True(Math.Abs(Y(label) + label.Bounds.Height / 2 - (Y(input) + input.Bounds.Height / 2)) < 6,
            $"标题 {Y(label)} 与输入框 {Y(input)} 不在同一行");
        Assert.True(Y(chip) > Y(input) + input.Bounds.Height, "条目应在输入框下面");
        Shot(w, "remote-connected");
        w.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "VPN Portal").BringIntoView();
        Shot(w, "remote-advanced-rows");

        Assert.DoesNotContain(page.Actions, a => a.Action == DeclarativePluginRenderer.NetworkConfigRefreshLogs);
        ClickTab(w, NetworkConfigForms.TabLogs);
        Assert.Contains(w.GetVisualDescendants().OfType<TextBox>(), t => t.Text?.Contains("route updated") == true);
        // 没有“刷新日志”按钮：切到运行日志时立即请插件刷新一次，之后每 5 秒一次
        Assert.DoesNotContain(w.GetVisualDescendants().OfType<Button>(), b => b.Content as string == "刷新日志");
        Assert.Single(page.Actions, a => a.Key == RemoteUi.KeyConfig && a.Action == DeclarativePluginRenderer.NetworkConfigRefreshLogs);
        Shot(w, "remote-logs");

        ClickTab(w, NetworkConfigForms.TabAdvanced);
        w.GetVisualDescendants().OfType<TextBox>().Single(t => t.Text == "1300").Text = "1280";
        Layout(w);
        // 没有“保存并重启”：保存后由插件询问是否重启
        Assert.DoesNotContain(w.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content as string == "保存并重启");
        ButtonWithText(w, "保存配置").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Layout(w);
        var save = Assert.Single(page.Actions, a => a.Key == RemoteUi.KeyConfig && a.Action != DeclarativePluginRenderer.NetworkConfigRefreshLogs);
        Assert.Equal(DeclarativePluginRenderer.NetworkConfigSave, save.Action);
        var saved = save.Value!.Value.GetString()!;
        Assert.Contains("mtu = 1280", saved);
        Assert.Contains("network_name = \"office\"", saved); // 其他内容原样保留
        Assert.Contains("[[port_forward]]", saved);
    }

    [AvaloniaFact]
    public void Editor_KeepsDraftAcrossRerender_AndReloadsWhenTomlChanges()
    {
        var view = Connected();
        using (var page = Render(view, pluginId: "remote-draft"))
        {
            page.Window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Text == "1300").Text = "1280";
            Layout(page.Window);
        }
        // 插件重新提交页面（toml 没变）：未保存的修改还在
        using (var page = Render(view, pluginId: "remote-draft"))
        {
            Assert.Contains(page.Window.GetVisualDescendants().OfType<TextBox>(), t => t.Text == "1280");
            // 插件推来新的配置：按新配置重建；不给 tabs 时三个标签都显示
            page.Renderer.ApplyValues(new()
            {
                [RemoteUi.KeyConfig] = JsonSerializer.SerializeToElement(new { toml = Toml.Replace("1300", "1400"), logs = "x" })
            });
            Layout(page.Window);
            Assert.Contains(page.Window.GetVisualDescendants().OfType<TextBox>(), t => t.Text == "1400");
            Assert.Contains(page.Window.GetVisualDescendants().OfType<Border>(), b => Equals(b.Tag, "tab:" + NetworkConfigForms.TabGeneral));
        }
        // 草稿已随新配置丢弃
        using (var page = Render(view with { Toml = Toml.Replace("1300", "1400") }, pluginId: "remote-draft"))
        {
            Assert.Contains(page.Window.GetVisualDescendants().OfType<TextBox>(), t => t.Text == "1400");
            Assert.DoesNotContain(page.Window.GetVisualDescendants().OfType<TextBox>(), t => t.Text == "1280");
        }
    }

    [AvaloniaFact]
    public void OneRow_FitsNarrowWindow_AndIconsMapToServiceActions()
    {
        // 与截图相近的窗口宽度：服务器下拉、状态标签与图标按钮仍在一行
        using var page = Render(Connected(), width: 920, height: 700);
        var w = page.Window;
        var select = w.GetVisualDescendants().OfType<ComboBox>().First(c => c.IsEffectivelyVisible);
        var settings = w.GetVisualDescendants().OfType<Button>().Single(b => ToolTip.GetTip(b) as string == "服务器设置");
        var chip = w.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "运行中 · 2.4.5 · 3 个节点");
        double Mid(Visual v) => v.TranslatePoint(default, w)!.Value.Y + v.Bounds.Height / 2;
        Assert.True(Math.Abs(Mid(select) - Mid(settings)) < 3 && Math.Abs(Mid(chip) - Mid(settings)) < 6,
            $"下拉 {Mid(select)}、状态 {Mid(chip)}、服务器设置 {Mid(settings)} 不在同一行");
        Shot(w, "remote-one-row-narrow");

        Assert.Equal("2.6.4", RemoteUi.ShortVersion("2.6.4-8428a89d"));
        Assert.Equal("2.7.1-beta", RemoteUi.ShortVersion("2.7.1-beta"));
    }
    [Fact]
    public void ConnectionAction_DisconnectIsInSettingsWhileConnectingOrConnected()
    {
        var form = new ServerForm { Draft = Hk.Clone() };
        var view = Connected(RemoteUi.OverlayForm, form);
        foreach (var state in new[] { view, view with { Connected = false, Connecting = true } })
        {
            var schema = RemoteUi.BuildSchema(state, _ => true, true);
            Assert.DoesNotContain(schema.Sections.Single(s => s.Id == "toolbar").Items,
                i => i.Key is "btn_connect" or "btn_disconnect");
            var settings = schema.Sections.Single(s => s.Overlay == "btn_settings");
            var disconnect = Assert.Single(settings.Items, i => i.Key == "btn_disconnect");
            Assert.Equal("button", disconnect.Type);
            Assert.False(disconnect.Disabled);
        }

        var disconnected = RemoteUi.BuildSchema(view with { Connected = false }, _ => true, true);
        var connect = Assert.Single(disconnected.Sections.Single(s => s.Id == "toolbar").Items, i => i.Key == "btn_connect");
        Assert.Equal(UiIconNames.Link, connect.Icon);
        Assert.DoesNotContain(disconnected.Sections.Single(s => s.Overlay == "btn_settings").Items, i => i.Key == "btn_disconnect");
    }

    [AvaloniaFact]
    public void ServerForm_Overlay()
    {
        var form = new ServerForm { Draft = Hk.Clone() };
        // 窗口不高：内容在浮层里滚动，标题与底部按钮固定
        using var page = Render(Connected(RemoteUi.OverlayForm, form), height: 560);
        var texts = page.Window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.DoesNotContain("主机指纹", texts);
        var scroller = page.Window.GetVisualDescendants().OfType<ScrollViewer>().Single(s => Equals(s.Tag, DeclarativePluginRenderer.OverlayScrollTag));
        Assert.True(scroller.Extent.Height > scroller.Viewport.Height + 1, $"内容应可滚动：{scroller.Extent.Height} / {scroller.Viewport.Height}");
        var footer = page.Window.GetVisualDescendants().OfType<Control>().Single(c => Equals(c.Tag, DeclarativePluginRenderer.OverlayButtonRowTag));
        Assert.DoesNotContain(footer, scroller.GetVisualDescendants());
        // 底部按钮：图标 + 文字
        Assert.All(footer.GetVisualDescendants().OfType<Button>(), b => Assert.IsType<StackPanel>(b.Content));
        Assert.Equal(3, footer.GetVisualDescendants().OfType<Button>().Count());
        Assert.Contains("香港 VPS 设置", texts);
        // 服务器设置里有更新核心与删除
        Assert.Contains("EasyTier 核心", texts);
        Assert.Contains("当前 2.4.5", texts);
        Assert.Contains("删除服务器", texts);
        var buttons = page.Window.GetVisualDescendants().OfType<Button>().Select(b => b.Content as string ?? (b.Content as TextBlock)?.Text
            ?? (b.Content as Panel)?.Children.OfType<TextBlock>().FirstOrDefault()?.Text).ToList();
        Assert.Contains("测试连接", buttons);
        var disconnect = Assert.Single(scroller.GetVisualDescendants().OfType<Button>(), b =>
            b.Content is Panel content && content.Children.OfType<TextBlock>().Any(t => t.Text == "断开连接"));
        disconnect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Single(page.Actions, a => a.Key == "btn_disconnect" && a.Action == "click");
        Shot(page.Window, "remote-server-form");
    }

    [AvaloniaFact]
    public void SaveThenAsksToRestart_Overlay()
    {
        using var page = Render(Connected(RemoteUi.OverlayRestart));
        var texts = page.Window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("配置已保存，重启服务后生效。现在重启吗？", texts);
        Shot(page.Window, "remote-ask-restart");
    }

    [AvaloniaFact]
    public void NotInstalled_And_NoServers()
    {
        var view = Connected() with
        {
            Probe = RemoteCommands.ParseProbe("uid=0\narch=aarch64\nhostname=new\nos=Debian GNU/Linux 12 (bookworm)\ninit=systemd\nactive=inactive\nenabled=disabled\n"),
            Toml = RemoteCommands.DefaultToml("default"),
            ConfigExists = false,
            Logs = string.Empty,
            Node = null
        };
        using (var page = Render(view))
        {
            var texts = page.Window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("服务器上还没有 EasyTier", texts);
            Assert.Contains(page.Window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Tag, RemoteUi.ActInstall));
            Assert.Contains("安装 EasyTier", texts);
            Shot(page.Window, "remote-not-installed");
        }
        using (var page = Render(new RemoteView(), width: 1180, height: 360))
        {
            Assert.Contains(page.Window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.StartsWith("还没有服务器") == true);
            Shot(page.Window, "remote-empty");
        }
    }

    [AvaloniaFact]
    public void OldHostFallback_TomlTextarea()
    {
        using var page = Render(Connected(), hasEditor: false);
        Assert.DoesNotContain(page.Window.GetVisualDescendants().OfType<Border>(), b => Equals(b.Tag, DeclarativePluginRenderer.NetworkConfigTag));
        Assert.Contains(page.Window.GetVisualDescendants().OfType<TextBox>(), t => t.Text?.Contains("network_name = \"office\"") == true);
        Shot(page.Window, "remote-legacy");
    }
}
