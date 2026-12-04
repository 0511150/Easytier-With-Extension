using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClipboardShare;
using ClipboardShare.Engine;
using EasyTierExt.App;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using EasyTierExt.PluginKit;
using FileSharePlugin;
using PeerSpeedTest;
using ScreenShare.Streaming;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 顶栏一行通知（ui.notify）：宿主组件（显示、单行截断、替换、自动消失、不影响布局）、PluginManager 的路由与校验、
/// PluginKit 的 NotifyAsync / PluginNotifier 降级，以及各官方插件的通知文本。
/// </summary>
public sealed class NotificationTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"et_notify_test_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, recursive: true);
        }
        catch
        {
        }
    }

    private MainWindow CreateWindow() =>
        new(new MainWindowOptions { DataRootDirectory = _dataDir, StartBackgroundServices = false });

    private static void Settle()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>等待真实时间后处理到期的计时器与动画。</summary>
    private static async Task WaitAsync(int ms)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(20);
            Settle();
        }
    }

    private static Rect BoundsIn(Visual v, Visual root) =>
        v.TransformToVisual(root) is { } m ? new Rect(v.Bounds.Size).TransformToAABB(m) : default;

    // ---------------- 宿主组件 ----------------

    [AvaloniaFact]
    public void VersionLink_ChecksUpdate_UpdateLinkOnlyWhenNewVersion()
    {
        var window = CreateWindow();
        window.Show();
        try
        {
            Settle();
            // 左上角：“with Extension · ” + 版本号（点击检查更新）；没有新版本时不显示“Update”
            Assert.Equal("with Extension · ", window.AppVersionSubText.Text);
            Assert.Equal($"v{EasyTierExt.HostCore.Update.ClientUpdateService.GetCurrentVersion()}", window.AppVersionLink.Text);
            Assert.Equal("版本历史与检查更新", ToolTip.GetTip(window.AppVersionLink));
            window.SetLatestUpdateForTest(null);
            Assert.False(window.AppUpdateLink.IsVisible);

            // 有新版本：版本号右侧出现“Update”，提示里是操作与更新说明；不弹窗
            window.SetLatestUpdateForTest(new EasyTierExt.HostCore.Update.ClientUpdateCheckResult
            {
                HasUpdate = true, LatestVersion = "9.9.9", ReleaseNotes = "修复若干问题", DownloadUrl = "https://example.invalid/a.zip"
            });
            Settle();
            Assert.True(window.AppUpdateLink.IsVisible);
            Assert.Equal("Update", window.AppUpdateLink.Text);
            Assert.Equal("更新至 v9.9.9 并重启\n\n修复若干问题", ToolTip.GetTip(window.AppUpdateLink));
            Assert.Empty(window.AppVersionRow.Children.OfType<Avalonia.Controls.Primitives.Popup>());

            window.SetLatestUpdateForTest(new EasyTierExt.HostCore.Update.ClientUpdateCheckResult { HasUpdate = true, LatestVersion = "9.9.9" });
            Assert.Equal("前往 Release v9.9.9", ToolTip.GetTip(window.AppUpdateLink));

            // 点版本号：窗口内浮层列出版本历史，当前版本不能安装，其他版本可以（新的为“更新”，旧的为“安装”）
            var u = new Func<string, string, bool, EasyTierExt.HostCore.Update.ClientUpdateCheckResult>((v, cur, newer) => new()
            {
                CurrentVersion = cur, LatestVersion = v, HasUpdate = newer, DownloadUrl = $"https://example.invalid/{v}.zip",
                ReleaseNotes = $"## v{v}\n说明 {v}", PublishedAt = DateTimeOffset.Parse("2026-11-30T00:00:00Z")
            });
            string cur = EasyTierExt.HostCore.Update.ClientUpdateService.GetCurrentVersion();
            window.ReleaseListLoader = _ => Task.FromResult<IReadOnlyList<EasyTierExt.HostCore.Update.ClientUpdateCheckResult>>(
            [
                u("99.0.0", cur, true),
                u(cur, cur, false),
                new() { CurrentVersion = cur, LatestVersion = "0.0.1", HtmlUrl = "https://example.invalid/r" }
            ]);
            window.ShowVersionHistory();
            Settle();
            var popup = Assert.IsType<Avalonia.Controls.Primitives.Popup>(window.VersionHistoryPopup);
            Assert.True(popup.IsOpen);
            var texts = popup.Child!.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("版本历史", texts);
            Assert.Contains("v99.0.0", texts);
            Assert.Contains("当前", texts);
            var installs = popup.Child!.GetLogicalDescendants().OfType<Button>().Where(b => (b.Tag as string) == MainWindow.VersionInstallTag).ToList();
            Assert.Equal(["更新"], installs.Select(b => b.Content as string).ToList());
            // 打开时顺带检查更新：最新正式版有更新，左上角出现“Update”
            Assert.True(window.AppUpdateLink.IsVisible);
            window.ShowVersionHistory();
            Settle();
            Assert.Null(window.VersionHistoryPopup);

            // 快捷设置页里没有“软件版本与更新”
            window.NavigateTo("core:quick");
            Settle();
            Assert.DoesNotContain(window.ContentHost.GetLogicalDescendants().OfType<TextBlock>(), t => (t.Text ?? "").Contains("软件版本与更新"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void GlobalOverlay_ShowsOnAnyPage_ExceptThePluginsOwnPage()
    {
        var window = CreateWindow();
        window.Show();
        try
        {
            Settle();
            UiPageSchema Schema(bool asking) => new()
            {
                Sections = asking
                    ?
                    [
                        new UiSection { Id = "peers", Title = "节点" },
                        new UiSection
                        {
                            Id = ConsentPrompt<string>.SectionId,
                            Title = "共享请求",
                            Overlay = string.Empty,
                            Global = true,
                            Items =
                            [
                                new UiItem { Key = ConsentPrompt<string>.StatusKey, Type = "status", Label = "请求", Value = JsonSerializer.SerializeToElement("还剩 10 秒") },
                                new UiItem { Key = ConsentPrompt<string>.AcceptKey, Type = "button", Label = "同意" }
                            ]
                        }
                    ]
                    : [new UiSection { Id = "peers", Title = "节点" }]
            };

            // 用户在概览页：插件提交带全局浮层的页面 → 当前页面上弹出，不跳转
            window.OnPluginSchemaUpdated("demo", "main", Schema(asking: true));
            Settle();
            var popup = Assert.IsType<Avalonia.Controls.Primitives.Popup>(window.GlobalOverlayPopup);
            Assert.True(popup.IsOpen);
            Assert.False(popup.IsLightDismissEnabled);
            Assert.Contains(popup.Child!.GetLogicalDescendants(), c => c is Button { Content: "同意" } || c is TextBlock { Text: "同意" });
            Assert.DoesNotContain(popup.Child!.GetLogicalDescendants().OfType<TextBlock>(), t => t.Text == "节点");

            // 倒计时等值更新同步到浮层
            window.OnPluginValuesUpdated("demo", "main", new() { [ConsentPrompt<string>.StatusKey] = JsonSerializer.SerializeToElement("还剩 9 秒") });
            Settle();
            Assert.Contains(popup.Child!.GetLogicalDescendants().OfType<TextBlock>(), t => (t.Text ?? "").Contains("还剩 9 秒"));

            // 进入该插件页面时由页面自己的浮层显示，全局浮层收起；离开后再弹出
            window.NavigateTo("plugin:demo:main");
            Settle();
            Assert.False(popup.IsOpen);
            window.NavigateTo("core:quick");
            Settle();
            Assert.True(popup.IsOpen);

            // 请求处理完（插件不再提交该分组）→ 收起
            window.OnPluginSchemaUpdated("demo", "main", Schema(asking: false));
            Settle();
            Assert.False(popup.IsOpen);

            // 插件停止时也收起
            window.OnPluginSchemaUpdated("demo", "main", Schema(asking: true));
            Settle();
            Assert.True(popup.IsOpen);
            window.OnPluginStopped("demo");
            Settle();
            Assert.False(popup.IsOpen);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TopBarNotification_ShowsPrefixedSingleLine_WithoutChangingLayout()
    {
        var window = CreateWindow();
        window.Show();
        try
        {
            Settle();
            var note = window.Notification;
            Assert.False(note.IsVisible);

            // 通知出现前后，顶栏各元素与页面区域的位置和尺寸都不变
            Visual topBar = window.PageTitleText.FindAncestorOfType<Border>()!;
            var before = (BoundsIn(window.PageTitleText, window), BoundsIn(window.StatusPill, window), BoundsIn(topBar, window), BoundsIn(window.ContentHost, window));

            window.ShowPluginNotification("file-share", "文件分享", "已开始下载 项目资料.zip", UiNotifySeverities.Info, 4000);
            Settle();
            Assert.True(note.IsVisible);
            Assert.True(note.IsShowing);
            Assert.Equal("文件分享 · 已开始下载 项目资料.zip", note.DisplayText);
            Assert.Equal("文件分享 · 已开始下载 项目资料.zip", ToolTip.GetTip(note));
            Assert.Equal(TimeSpan.FromSeconds(4), note.Duration);

            var after = (BoundsIn(window.PageTitleText, window), BoundsIn(window.StatusPill, window), BoundsIn(topBar, window), BoundsIn(window.ContentHost, window));
            Assert.Equal(before, after);

            // 浮在状态胶囊右侧、顶栏之内（垂直居中）
            var noteRect = BoundsIn(note, window);
            var pill = BoundsIn(window.StatusPill, window);
            var bar = BoundsIn(topBar, window);
            Assert.True(noteRect.Left >= pill.Right, $"{noteRect} 应在 {pill} 右侧");
            Assert.True(noteRect.Top >= bar.Top && noteRect.Bottom <= bar.Bottom, $"{noteRect} 应在顶栏 {bar} 内");
            Assert.True(noteRect.Right <= bar.Right);

            // 超长文字：仍只占一行，省略号截断，悬停显示全文
            string longText = string.Concat(Enumerable.Repeat("很长的通知文本", 40));
            window.ShowPluginNotification("file-share", "文件分享", longText, UiNotifySeverities.Warning, 4000);
            Settle();
            var tb = note.TextBlock;
            Assert.Equal(TextWrapping.NoWrap, tb.TextWrapping);
            Assert.Equal(TextTrimming.CharacterEllipsis, tb.TextTrimming);
            Assert.Single(tb.TextLayout.TextLines);
            Assert.True(tb.TextLayout.TextLines[0].HasCollapsed, "超出宽度时应截断");
            Assert.Equal("文件分享 · " + longText, ToolTip.GetTip(note));
            Assert.True(BoundsIn(note, window).Right <= bar.Right);
            Assert.Equal(before, (BoundsIn(window.PageTitleText, window), BoundsIn(window.StatusPill, window), BoundsIn(topBar, window), BoundsIn(window.ContentHost, window)));

            // 切换页面不影响通知
            window.NavigateTo("core:quick");
            Settle();
            Assert.True(note.IsShowing);
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task TopBarNotification_ReplacesRefreshesAndAutoDismisses()
    {
        var window = CreateWindow();
        window.Show();
        try
        {
            Settle();
            var note = window.Notification;

            // 新通知替换旧通知，级别颜色跟着换
            note.Show("plugin:a", "甲", "第一条", UiNotifySeverities.Info, TimeSpan.FromSeconds(5));
            note.Show("plugin:b", "乙", "第二条", UiNotifySeverities.Error, TimeSpan.FromSeconds(5));
            Settle();
            Assert.Equal("乙 · 第二条", note.DisplayText);
            Assert.Equal(UiNotifySeverities.Error, note.Severity);
            Assert.Equal(TopBarNotification.SeverityColor(UiNotifySeverities.Error), ((ISolidColorBrush)note.Dot.Fill!).Color);
            Assert.Equal(TopBarNotification.SeverityColor("unknown"), TopBarNotification.SeverityColor(UiNotifySeverities.Info));

            // 主程序自身的通知没有前缀；error 默认 6 秒，其余 4 秒
            window.ShowNotification("网络配置已保存", UiNotifySeverities.Success);
            Assert.Equal("网络配置已保存", note.DisplayText);
            Assert.Equal(TimeSpan.FromSeconds(4), note.Duration);
            window.ShowNotification("出错了", UiNotifySeverities.Error);
            Assert.Equal(TimeSpan.FromSeconds(6), note.Duration);

            // 到时自动消失（淡出后隐藏）
            note.Show("plugin:a", "甲", "很快消失", UiNotifySeverities.Info, TimeSpan.FromMilliseconds(300));
            Settle();
            Assert.True(note.IsShowing);
            await WaitAsync(300 + TopBarNotification.FadeMs + 400);
            Assert.False(note.IsShowing);
            Assert.False(note.IsVisible);

            // 同一来源连续相同内容只重新计时（留足余量，CI 机器较慢时等待会超出）
            note.Show("plugin:a", "甲", "重复", UiNotifySeverities.Info, TimeSpan.FromMilliseconds(5000));
            await WaitAsync(3000);
            note.Show("plugin:a", "甲", "重复", UiNotifySeverities.Info, TimeSpan.FromMilliseconds(5000));
            await WaitAsync(3000);
            // 不重新计时的话第一次的 5 秒此时已到；重新计时后还剩约 2 秒余量
            Assert.True(note.IsShowing, "重复的通知应重新计时");
            await WaitAsync(2000 + TopBarNotification.FadeMs + 1000);
            Assert.False(note.IsVisible);

            // 点击立即关闭
            note.Show(null, null, "点我关闭", UiNotifySeverities.Info, TimeSpan.FromSeconds(5));
            Settle();
            var center = note.TranslatePoint(new Point(note.Bounds.Width / 2, note.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Assert.False(note.IsShowing);
            await WaitAsync(TopBarNotification.FadeMs + 200);
            Assert.False(note.IsVisible);
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    // ---------------- PluginManager 路由与校验 ----------------

    [Theory]
    [InlineData("已开始下载 a.zip", "已开始下载 a.zip")]
    [InlineData("  第一行\r\n第二行\t结尾  ", "第一行 第二行 结尾")]
    [InlineData("a\u0007b‮c", "abc")]
    [InlineData("a    b", "a b")]
    [InlineData("\n\r\t ", null)]
    [InlineData(null, null)]
    public void SanitizeNotifyText_RemovesControlCharacters(string? input, string? expected)
    {
        Assert.Equal(expected, PluginManager.SanitizeNotifyText(input));
    }

    [Fact]
    public void SanitizeNotifyText_TruncatesWithEllipsis_AndDurationsAreClamped()
    {
        var text = PluginManager.SanitizeNotifyText(new string('字', 300))!;
        Assert.Equal(UiNotifyParams.MaxTextLength, text.Length);
        Assert.EndsWith("…", text);
        // 不拆开代理对
        var emoji = PluginManager.SanitizeNotifyText(new string('a', UiNotifyParams.MaxTextLength - 2) + "😀😀😀")!;
        Assert.False(char.IsHighSurrogate(emoji[^2]));

        Assert.Equal(UiNotifySeverities.Info, UiNotifySeverities.Normalize(null));
        Assert.Equal(UiNotifySeverities.Info, UiNotifySeverities.Normalize("ERROR"));
        Assert.Equal(UiNotifySeverities.Warning, UiNotifySeverities.Normalize("warning"));
        Assert.Equal(4000, UiNotifyParams.ResolveDurationMs(UiNotifySeverities.Info, null));
        Assert.Equal(6000, UiNotifyParams.ResolveDurationMs(UiNotifySeverities.Error, null));
        Assert.Equal(1500, UiNotifyParams.ResolveDurationMs(UiNotifySeverities.Info, 10));
        Assert.Equal(10000, UiNotifyParams.ResolveDurationMs(UiNotifySeverities.Info, 600_000));
        Assert.Equal(1500, UiNotifyParams.ResolveDurationMs(UiNotifySeverities.Info, -5));

        // severity 为 info 时不写出，旧字段不变
        var json = JsonSerializer.Serialize(new UiNotifyParams { Text = "x" }, IpcJsonContext.Options);
        Assert.Equal("{\"text\":\"x\"}", json);
    }

    private sealed class NotifyBridge(bool supported) : IHostUiBridge
    {
        public ConcurrentQueue<(string PluginId, string Name, string Text, string Severity, int DurationMs)> Notices { get; } = new();

        public void OnPluginMenusChanged() { }
        public void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema) { }
        public void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values) { }
        public void OnPluginNavigateRequested(string pluginId, string menuId) { }
        public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId) => Task.FromResult(new UiGetViewportHostResult());

        public IReadOnlyList<string> HostFeatureList => supported ? [HostFeatures.Notify] : [];

        public void ShowPluginNotification(string pluginId, string pluginName, string text, string severity, int durationMs) =>
            Notices.Enqueue((pluginId, pluginName, text, severity, durationMs));
    }

    private sealed record PmFixture(PluginManager Pm, DiscoveryService Discovery, UnixChildProcessGuard Guard, string Temp) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Pm.DisposeAsync();
            await Discovery.DisposeAsync();
            Guard.Dispose();
            try { Directory.Delete(Temp, true); } catch { }
        }
    }

    private static PmFixture StartManager(IHostUiBridge bridge, string pluginId, string token)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"et_notifypm_{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        var guard = new UnixChildProcessGuard(null, registerSignalHandlers: false);
        var networks = new List<HostNetworkStatus>();
        var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
        var pm = new PluginManager(guard, () => networks, _ => [], discovery, bridge, $"et_nt_{Guid.NewGuid():N}"[..20], temp);
        pm.StartServer();
        pm.SetInstalledPlugins([new InstalledPluginInfo
        {
            Manifest = new PluginManifest
            {
                Id = pluginId, Name = "文件分享", Entry = "Notify.exe", Platforms = [.. PluginPlatforms.Official],
                Menus = [new PluginMenuSpec { Id = "main", Title = "文件分享 - 主页" }]
            },
            DirectoryPath = temp,
            Enabled = true
        }]);
        pm.RegisterExpectedTokenForExternalClient(pluginId, token);
        return new PmFixture(pm, discovery, guard, temp);
    }

    [Fact]
    public async Task PluginManager_ValidatesAndForwardsNotify()
    {
        var bridge = new NotifyBridge(supported: true);
        await using var fx = StartManager(bridge, "notify-plug", "tok");
        var client = new NamedPipeClientStream(".", PipeEndpoint.NormalizeName(fx.Pm.PipeFullName), PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        var conn = new JsonRpcPipeConnection(client);
        conn.Start(null, (_, _) => Task.CompletedTask);
        try
        {
            // 握手前不能发通知
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                conn.SendRequestAsync<object>(IpcMethods.UiNotify, new UiNotifyParams { Text = "早到" }));

            var hello = await conn.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams { PluginId = "notify-plug", Token = "tok" });
            Assert.True(hello!.HasFeature(HostFeatures.Notify));

            await conn.SendRequestAsync<object>(IpcMethods.UiNotify, new UiNotifyParams { Text = "已开始下载\n项目资料.zip" });
            await conn.SendRequestAsync<object>(IpcMethods.UiNotify, new UiNotifyParams { Text = "下载失败", Severity = "error" });
            await conn.SendRequestAsync<object>(IpcMethods.UiNotify, new UiNotifyParams { Text = "未知级别", Severity = "fatal", DurationMs = 60_000 });
            await conn.SendRequestAsync<object>(IpcMethods.UiNotify, new UiNotifyParams { Text = new string('长', 200), Severity = "success", DurationMs = 100 });
            // 空文本是错误
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                conn.SendRequestAsync<object>(IpcMethods.UiNotify, new UiNotifyParams { Text = " \r\n " }));

            var all = bridge.Notices.ToArray();
            Assert.Equal(4, all.Length);
            Assert.Equal(("notify-plug", "文件分享", "已开始下载 项目资料.zip", "info", 4000), all[0]);
            Assert.Equal(("error", 6000), (all[1].Severity, all[1].DurationMs));
            Assert.Equal(("info", 10000), (all[2].Severity, all[2].DurationMs));
            Assert.Equal(("success", 1500, UiNotifyParams.MaxTextLength), (all[3].Severity, all[3].DurationMs, all[3].Text.Length));
        }
        finally
        {
            await conn.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task PluginManager_RejectsNotify_WhenHostDoesNotDeclareIt()
    {
        var bridge = new NotifyBridge(supported: false);
        await using var fx = StartManager(bridge, "notify-plug", "tok");
        var client = new NamedPipeClientStream(".", PipeEndpoint.NormalizeName(fx.Pm.PipeFullName), PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        var conn = new JsonRpcPipeConnection(client);
        conn.Start(null, (_, _) => Task.CompletedTask);
        try
        {
            var hello = await conn.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams { PluginId = "notify-plug", Token = "tok" });
            Assert.False(hello!.HasFeature(HostFeatures.Notify));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                conn.SendRequestAsync<object>(IpcMethods.UiNotify, new UiNotifyParams { Text = "不支持" }));
            Assert.Empty(bridge.Notices);
        }
        finally
        {
            await conn.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public void DefaultBridge_DoesNotSupportNotify()
    {
        IHostUiBridge bridge = new MinimalBridge();
        Assert.DoesNotContain(HostFeatures.Notify, bridge.HostFeatureList);
        Assert.Throws<NotSupportedException>(() => bridge.ShowPluginNotification("p", "P", "x", "info", 4000));
    }

    private sealed class MinimalBridge : IHostUiBridge
    {
        public void OnPluginMenusChanged() { }
        public void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema) { }
        public void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values) { }
        public void OnPluginNavigateRequested(string pluginId, string menuId) { }
        public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId) => Task.FromResult(new UiGetViewportHostResult());
    }

    // ---------------- PluginKit ----------------

    [Fact]
    public async Task PluginNotifier_UsesHostWhenSupported_ElseFallsBack()
    {
        var sent = new ConcurrentQueue<(string, string)>();
        var legacy = new ConcurrentQueue<(string, string)>();
        bool supported = true;
        bool hostOk = true;
        var notifier = new PluginNotifier(() => supported, (t, s) => { sent.Enqueue((t, s)); return Task.FromResult(hostOk); }, (t, s) => legacy.Enqueue((t, s)));

        Assert.True(notifier.Enabled);
        Assert.True(notifier.Show("已分享 2 个文件", UiNotifySeverities.Success));
        Assert.Equal(new[] { ("已分享 2 个文件", "success") }, sent.ToArray());
        Assert.Empty(legacy);

        // 旧宿主：直接走页面内显示
        supported = false;
        Assert.False(notifier.Enabled);
        Assert.False(notifier.Show("旧宿主"));
        Assert.Equal(new[] { ("旧宿主", "info") }, legacy.ToArray());

        // 宿主声明了但请求失败：补走页面内显示
        supported = true;
        hostOk = false;
        Assert.True(notifier.Show("请求失败", UiNotifySeverities.Error));
        Assert.True(await TestWait.UntilAsync(() => legacy.Count == 2, TimeSpan.FromSeconds(5)));
        Assert.Equal(("请求失败", "error"), legacy.Last());

        // 发送抛异常也降级；空文本不显示
        var throwing = new PluginNotifier(() => true, (_, _) => throw new IOException("断开"), (t, s) => legacy.Enqueue((t, s)));
        throwing.Show("抛异常");
        Assert.True(await TestWait.UntilAsync(() => legacy.Count == 3, TimeSpan.FromSeconds(5)));
        Assert.False(notifier.Show("  "));
        Assert.Equal(3, legacy.Count);
    }

    [Fact]
    public async Task PluginHost_NotifyAsync_SendsRequest_OnlyWhenHostDeclaresNotify()
    {
        foreach (bool declared in new[] { true, false })
        {
            string pipeName = "etx_notify_" + Guid.NewGuid().ToString("N")[..12];
            await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var host = new PluginHost(new PluginLaunchArgs(pipeName, "demo", "secret", Path.GetTempPath()), new PluginHostEvents());
            Assert.False(host.CanNotify);
            Assert.False(await host.NotifyAsync("未连接"));
            try
            {
                var accept = server.WaitForConnectionAsync();
                var connect = host.ConnectAsync();
                await accept;
                using var reader = new StreamReader(server, new UTF8Encoding(false), leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using (var hello = JsonDocument.Parse((await reader.ReadLineAsync())!))
                {
                    var id = hello.RootElement.GetProperty("id").GetString();
                    string features = declared ? "[\"pick_files\",\"notify\"]" : "[\"pick_files\"]";
                    await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":\"" + id + "\",\"result\":{\"host_version\":\"2.0.3\",\"features\":" + features + "}}");
                }
                await connect;
                Assert.Equal(declared, host.CanNotify);

                if (!declared)
                {
                    // 旧宿主：不发请求，直接返回 false
                    Assert.False(await host.NotifyAsync("旧宿主"));
                    continue;
                }

                var notify = host.NotifyAsync("已开始下载 a.zip", UiNotifySeverities.Warning, 2000);
                using (var req = JsonDocument.Parse((await reader.ReadLineAsync())!))
                {
                    Assert.Equal(IpcMethods.UiNotify, req.RootElement.GetProperty("method").GetString());
                    var p = req.RootElement.GetProperty("params");
                    Assert.Equal("已开始下载 a.zip", p.GetProperty("text").GetString());
                    Assert.Equal("warning", p.GetProperty("severity").GetString());
                    Assert.Equal(2000, p.GetProperty("duration_ms").GetInt32());
                    var id = req.RootElement.GetProperty("id").GetString();
                    await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":\"" + id + "\",\"result\":{\"ok\":true}}");
                }
                Assert.True(await notify);

                // 宿主返回错误：false（插件改用页面内显示）
                var failed = host.NotifyAsync("被拒绝");
                using (var req = JsonDocument.Parse((await reader.ReadLineAsync())!))
                {
                    Assert.False(req.RootElement.GetProperty("params").TryGetProperty("severity", out _));
                    var id = req.RootElement.GetProperty("id").GetString();
                    await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":\"" + id + "\",\"error\":{\"code\":-32000,\"message\":\"no\"}}");
                }
                Assert.False(await failed);
            }
            finally
            {
                await host.DisposeAsync();
            }
        }
    }

    // ---------------- 官方插件的通知文本 ----------------

    /// <summary>通知文本规范：一行、不带句号与时间戳；固定部分（不含对象名）不超过 20 个字。</summary>
    private static void AssertConcise(string text, int maxLength = 20)
    {
        Assert.DoesNotContain('\n', text);
        Assert.False(text.EndsWith('。'), text);
        Assert.DoesNotMatch(@"\d{1,2}:\d{2}", text);
        Assert.True(text.Length <= maxLength, $"“{text}” 超过 {maxLength} 字");
    }

    [Fact]
    public void FileShare_AddSharesNotice_IsShort()
    {
        Assert.Equal("已分享 2 个文件", FileShareUi.AddSharesNotice(2, 0, null));
        Assert.Equal("已分享 2 个，1 个未添加", FileShareUi.AddSharesNotice(2, 1, "路径无效"));
        Assert.Equal("未添加：文件不存在", FileShareUi.AddSharesNotice(0, 1, "文件不存在（只能分享文件，不能分享文件夹）"));
        Assert.Equal("3 个未添加：最多分享 1000 个文件", FileShareUi.AddSharesNotice(0, 3, "最多分享 1000 个文件"));
        Assert.Equal("2 个文件未添加", FileShareUi.AddSharesNotice(0, 2, null));
        foreach (var t in new[] { FileShareUi.AddSharesNotice(2, 0, null), FileShareUi.AddSharesNotice(0, 1, "文件不存在（只能分享文件）") }) AssertConcise(t);
    }

    [Fact]
    public void ClipboardShare_PairResultNotices_AreShort()
    {
        foreach (var result in Enum.GetValues<PairResult>())
        {
            var (text, severity) = ClipNotices.PairResult("乙", result);
            AssertConcise(text);
            Assert.Equal(severity, UiNotifySeverities.Normalize(severity));
        }
        Assert.Equal(("乙 已同意共享", UiNotifySeverities.Success), ClipNotices.PairResult("乙", PairResult.Accepted));
        Assert.Equal(UiNotifySeverities.Error, ClipNotices.PairResult("乙", PairResult.Unreachable).Severity);
        foreach (var t in new[] { ClipboardShare.Clipboard.ClipboardMessages.Files, ClipboardShare.Clipboard.ClipboardMessages.TextTooLarge, ClipboardShare.Clipboard.ClipboardMessages.ImageTooLarge }) AssertConcise(t);
    }

    [Theory]
    [InlineData(ScreenShareProtocol.RemoteClosedMessage, "对方已停止共享")]
    [InlineData(ScreenShareProtocol.ConnectFailedMessage, "无法连接对方的屏幕共享")]
    [InlineData(ScreenShareProtocol.SharerTooOldMessage, "对方的插件版本过旧")]
    [InlineData(ScreenShareProtocol.HardwareDecodeFailedMessage, "H.265 硬件解码失败，已断开")]
    [InlineData("对方拒绝了连接。", "对方拒绝了连接")]
    [InlineData("对方使用了本机不认识的视频格式（x），请升级屏幕共享插件。", "对方使用了本机不认识的视频格式")]
    [InlineData("", "观看已断开")]
    public void ScreenShare_DisconnectReasons_AreBriefed(string message, string expected)
    {
        Assert.Equal(expected, ScreenShareNotices.Brief(message));
        AssertConcise(ScreenShareNotices.Brief(message));
        AssertConcise(ScreenShareNotices.SelectWindowFirst);
        AssertConcise(ScreenShareNotices.CaptureTargetClosed);
    }

    [Fact]
    public void ScreenShare_PlatformNotices_AreShortSummaries()
    {
        // 说明性提示只取标题，共享与观看的编码提示合并为一句（详情在能力标签的悬停提示里）
        string sw = ScreenShareNotices.PlatformSummary([
            ScreenShare.Platform.Unix.UnixDependencyHints.SoftwareShareNotice,
            ScreenShare.Platform.Unix.UnixDependencyHints.SoftwareViewNotice]);
        Assert.Equal("将使用 H.264 软件编解码", sw);
        AssertConcise(sw);
        Assert.Equal("将使用 H.264 软件编码共享", ScreenShareNotices.PlatformSummary([ScreenShare.Platform.Unix.UnixDependencyHints.SoftwareShareNotice]));
        AssertConcise(ScreenShareNotices.PlatformSummary([ScreenShare.Platform.Unix.UnixDependencyHints.H264ShareNotice, ScreenShare.Platform.Unix.UnixDependencyHints.H264ViewNotice]));
    }

    [Fact]
    public void PeerSpeedTest_OutcomeNotices_OnlyForCancelledAndFailed()
    {
        var target = new SpeedTestTarget("net|10.0.0.2", "OSAKASTAR", "10.0.0.2", "relay", "home", "190 ms", 8);
        var t0 = new DateTime(2026, 11, 30, 10, 0, 0);

        var m = new SpeedTestStateMachine();
        Assert.Null(SpeedTestUi.OutcomeNotice(m.Snapshot()));
        m.Configure(target);
        int run = m.Start(4, t0)!.Value;
        Assert.Null(SpeedTestUi.OutcomeNotice(m.Snapshot())); // 等待中是持续状态
        m.Cancel(run);
        Assert.Equal(("已取消测速", "info"), SpeedTestUi.OutcomeNotice(m.Snapshot()));

        m.Dismiss();
        m.Configure(target);
        run = m.Start(4, t0)!.Value;
        m.Timeout(run);
        var timeout = SpeedTestUi.OutcomeNotice(m.Snapshot())!.Value;
        Assert.Equal(("对方 30 秒内未同意", "warning"), timeout);

        m.Dismiss();
        m.Configure(target);
        run = m.Start(4, t0)!.Value;
        m.Accept(run);
        m.Fail(run, "连接超时，请确认对方在线且防火墙已放行 TCP 39700");
        var failed = SpeedTestUi.OutcomeNotice(m.Snapshot())!.Value;
        Assert.Equal(("测速失败：连接超时", "error"), failed);
        AssertConcise(failed.Text);
        Assert.Equal("上传过程中连接中断", SpeedTestUi.BriefReason("上传过程中连接中断（对方可能已中止测速）", "x"));
        Assert.Equal("x", SpeedTestUi.BriefReason(null, "x"));
    }
}
