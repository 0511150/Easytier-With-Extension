using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using EasyTierExt.App;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 插件中心界面：平台标签、不支持本平台的安装 / 启用限制、搜索与分类筛选、商店切换与来源管理弹窗。
/// 官方插件源指向临时目录下的本地 registry.json，测试全程不访问网络、不启动插件进程。
/// </summary>
public sealed class MarketplaceUiTests : IDisposable
{
    private static readonly string CurrentRid = PlatformInfo.Rid;
    // 当前平台装不上的官方平台（win-arm64 上的 win-x64 包可以仿真运行，不能当作“其他平台”）
    private static readonly string OtherRid =
        PluginPlatforms.Official.First(r => !PluginPlatforms.CompatibleRids(CurrentRid).Contains(r, StringComparer.OrdinalIgnoreCase));

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"et_market_ui_{Guid.NewGuid():N}");

    private string DataDir => Path.Combine(_root, "data");
    private string RegistryPath => Path.Combine(_root, "store", "registry.json");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void PlatformLabels_MapOfficialRidsAndKeepUnknownOnes()
    {
        Assert.Equal("Win(x64)", MainWindow.MarketPlatformLabel("win-x64"));
        Assert.Equal("Win(arm64)", MainWindow.MarketPlatformLabel(" WIN-ARM64 "));
        Assert.Equal("Linux(x64)", MainWindow.MarketPlatformLabel("linux-x64"));
        Assert.Equal("Linux(arm64)", MainWindow.MarketPlatformLabel(" LINUX-ARM64 "));
        Assert.Equal("Mac(arm64)", MainWindow.MarketPlatformLabel("osx-arm64"));
        Assert.Equal("Mac(x64)", MainWindow.MarketPlatformLabel(" OSX-X64 "));
        Assert.Equal("linux-armv7", MainWindow.MarketPlatformLabel("linux-armv7"));

        var ordered = MainWindow.MarketOrderPlatforms(new[] { "osx-x64", "linux-arm64", "win-arm64", "Win-X64", "", "win-x64", "osx-arm64", "linux-x64", "linux-armv7" });
        Assert.Equal(new[] { "Win-X64", "win-arm64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64", "linux-armv7" }, ordered);
    }

    [Fact]
    public void MirrorPrefixValidation_AcceptsEmptyOrHttpUrls()
    {
        Assert.True(MainWindow.MarketIsValidMirrorPrefix(null));
        Assert.True(MainWindow.MarketIsValidMirrorPrefix("  "));
        Assert.True(MainWindow.MarketIsValidMirrorPrefix("https://ghfast.top/"));
        Assert.True(MainWindow.MarketIsValidMirrorPrefix(" http://127.0.0.1:8080 "));
        Assert.False(MainWindow.MarketIsValidMirrorPrefix("ghfast.top"));
        Assert.False(MainWindow.MarketIsValidMirrorPrefix("ftp://mirror.example.com/"));
        Assert.False(MainWindow.MarketIsValidMirrorPrefix(Path.Combine(Path.GetTempPath(), "mirror")));
    }

    [Fact]
    public void Filter_MatchesCategoryAndSearchFields()
    {
        var entry = new RegistryPluginEntry
        {
            Id = "vendor.tool",
            Name = "网络助手",
            Author = "Community",
            Description = "Peer 诊断",
            Category = "  "
        };

        Assert.Null(MainWindow.NetworkCategory(entry.Tags, entry.Category));
        entry.Tags = ["专用网络"];
        Assert.True(MainWindow.MarketMatchesFilter(entry, "__all__", string.Empty));
        Assert.True(MainWindow.MarketMatchesFilter(entry, "专用网络", "community"));
        Assert.True(MainWindow.MarketMatchesFilter(entry, "__all__", "VENDOR.TOOL"));
        Assert.True(MainWindow.MarketMatchesFilter(entry, "__all__", "peer"));
        Assert.False(MainWindow.MarketMatchesFilter(entry, "媒体", string.Empty));
        Assert.False(MainWindow.MarketMatchesFilter(entry, "__all__", "screen"));
    }

    [AvaloniaFact]
    public async Task MarketplacePage_ShowsPlatformTagsAndBlocksUnsupportedPlugins()
    {
        PrepareEnvironment(
            [CrossPlatformEntry("test.alpha", "Alpha 插件", "网络工具"), SinglePlatformEntry("test.beta", "Beta 插件", "媒体", OtherRid)],
            installed: [Manifest("test.local", "本地插件", [OtherRid])],
            enabledPlugins: ["test.local"]);

        var window = CreateWindow();
        window.Show();
        try
        {
            await OpenMarketplaceAsync(window);

            var install = Buttons(window.ContentHost).Single(b => b.Content as string == "安装");
            Assert.True(install.IsEnabled);
            var unsupported = Buttons(window.ContentHost).Single(b => b.Content as string == "不支持本平台");
            Assert.False(unsupported.IsEnabled);

            var texts = Texts(window.ContentHost);
            Assert.Contains("Win(x64)", texts);
            Assert.Contains("Win(arm64)", texts);
            Assert.Contains("Linux(x64)", texts);
            Assert.Contains("Linux(arm64)", texts);
            Assert.Contains("Mac(x64)", texts);
            Assert.Contains("Mac(arm64)", texts);

            // 已安装但清单不含当前平台：显示警告、开关禁用且为停用状态
            Assert.Contains("本地导入 / 已安装插件", texts);
            Assert.Contains(texts, t => t.Contains("不支持当前平台", StringComparison.Ordinal) && t.Contains(CurrentRid, StringComparison.Ordinal));
            var toggle = window.ContentHost.GetLogicalDescendants().OfType<ToggleSwitch>().Single();
            Assert.False(toggle.IsEnabled);
            Assert.False(toggle.IsChecked);
            Assert.Contains(Buttons(window.ContentHost), b => b.Content as string == "卸载");
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task MarketplacePage_FiltersBySearchAndCategory()
    {
        var alpha = CrossPlatformEntry("test.alpha", "Alpha 插件", "网络工具");
        var beta = CrossPlatformEntry("test.beta", "Beta 插件", "媒体");
        var gamma = CrossPlatformEntry("test.gamma", "Gamma 插件", category: "", author: "社区作者");
        alpha.Tags = ["公用网络"];
        beta.Tags = ["专用网络"];
        gamma.Tags = ["无需内网"];
        PrepareEnvironment([gamma, beta, alpha]);

        var window = CreateWindow();
        window.Show();
        try
        {
            await OpenMarketplaceAsync(window);
            var texts = Texts(window.ContentHost);
            Assert.Contains("Alpha 插件", texts);
            Assert.Contains("Beta 插件", texts);
            Assert.Contains("Gamma 插件", texts);
            Assert.True(texts.IndexOf("Alpha 插件") < texts.IndexOf("Beta 插件"));
            Assert.True(texts.IndexOf("Beta 插件") < texts.IndexOf("Gamma 插件"));

            var search = window.PluginTitleSlot.GetLogicalDescendants().OfType<TextBox>().Single(t => t.Watermark as string == "搜索插件...");
            search.Text = "beta";
            Dispatcher.UIThread.RunJobs();
            texts = Texts(window.ContentHost);
            Assert.Contains("Beta 插件", texts);
            Assert.DoesNotContain("Alpha 插件", texts);
            Assert.DoesNotContain("Gamma 插件", texts);

            search.Text = "社区";
            Dispatcher.UIThread.RunJobs();
            texts = Texts(window.ContentHost);
            Assert.Contains("Gamma 插件", texts);
            Assert.DoesNotContain("Beta 插件", texts);

            search.Text = "不存在的插件";
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("暂无匹配的插件", Texts(window.ContentHost));

            search.Text = string.Empty;
            Dispatcher.UIThread.RunJobs();
            var combo = window.PluginTitleSlot.GetLogicalDescendants().OfType<ComboBox>().Single();
            var categories = combo.Items.OfType<ComboBoxItem>().Select(i => i.Content as string).ToList();
            Assert.Equal("全部分类", categories[0]);
            Assert.Equal(["公用网络", "专用网络", "无需网络"], categories.Skip(1));

            combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().Single(i => i.Content as string == "公用网络");
            Dispatcher.UIThread.RunJobs();
            texts = Texts(window.ContentHost);
            Assert.Contains("Alpha 插件", texts);
            Assert.DoesNotContain("Beta 插件", texts);
            Assert.DoesNotContain("Gamma 插件", texts);
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task MarketplacePage_ThirdPartyTabShowsSourceManagerHint()
    {
        PrepareEnvironment([CrossPlatformEntry("test.alpha", "Alpha 插件", "网络工具")]);

        var window = CreateWindow();
        window.Show();
        try
        {
            await OpenMarketplaceAsync(window);

            // 未添加第三方来源时顶栏只显示“官方商店”，不显示“第三方商店”
            Assert.Contains("官方商店", Texts(window.PluginTitleSlot));
            Assert.DoesNotContain("第三方商店", Texts(window.PluginTitleSlot));
            Assert.DoesNotContain("第三方商店", Texts(window.ContentHost));

            // 添加名为 "A" 的第三方来源后，顶栏直接显示 "A" 标签，点击即可切换到该商店
            var extraRegistry = Path.Combine(_root, "store-a.json");
            File.WriteAllText(extraRegistry, JsonSerializer.Serialize(new RegistryIndex
            {
                SchemaVersion = 3,
                StoreName = "A",
                Plugins = [CrossPlatformEntry("test.third", "Store A 插件", "网络工具")]
            }));
            window.ConfigForTest.MarketplaceSources.Add(new MarketplaceSourceConfig { Name = "A", Url = extraRegistry, Enabled = true });
            Buttons(window.PluginTitleSlot).Single(b => ToolTip.GetTip(b) as string == "刷新").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => Texts(window.PluginTitleSlot).Contains("A"), "等待显示商店 A 标签");

            var tabLabel = window.PluginTitleSlot.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Text == "A");
            window.UpdateLayout();
            var point = tabLabel.TranslatePoint(new Point(4, 4), window) ?? throw new InvalidOperationException("无法定位商店标签");

            // 右键不切换
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("Alpha 插件", Texts(window.ContentHost));

            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var texts = Texts(window.ContentHost);
            Assert.Contains("Store A 插件", texts);
            Assert.DoesNotContain("Alpha 插件", texts);
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task SourceManagerDialog_AddsSourceAndValidatesMirrorPrefix()
    {
        PrepareEnvironment([CrossPlatformEntry("test.alpha", "Alpha 插件", "网络工具"), CrossPlatformEntry("test.beta", "Beta 插件", "媒体")]);

        var window = CreateWindow();
        window.Show();
        try
        {
            await OpenMarketplaceAsync(window);

            // 来源管理是画在主窗口内的浮层（不是独立窗口），锚在按钮下方
            Buttons(window.PluginTitleSlot).Single(b => ToolTip.GetTip(b) as string == "来源管理")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(window.OwnedWindows);
            var popup = window.SourceManagerPopup;
            Assert.NotNull(popup);
            Assert.True(popup!.IsOpen);
            var panel = (Control)popup.Child!;
            Assert.Contains("来源管理", Texts(panel));
            Assert.Contains("暂无第三方订阅来源，点击右上角「+ 添加来源」新增。", Texts(panel));
            // 本地导入 .zip 在浮层里，页面顶栏不再有
            Assert.Single(Buttons(panel), b => Equals(b.Tag, MainWindow.LocalImportButtonTag));
            Assert.DoesNotContain(Buttons(window.ContentHost), b => b.Content as string == "本地导入 (.zip)");

            // 添加一个指向本地索引的第三方来源：表单显示在列表上方，校验后显示插件数量
            Buttons(panel).Single(b => b.Content as string == "+ 添加来源").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var boxes = panel.GetLogicalDescendants().OfType<TextBox>().ToList();
            var nameBox = boxes.Single(t => t.Watermark as string == "如：Community Store");
            Assert.True(nameBox.IsEffectivelyVisible);
            nameBox.Text = "社区商店";
            boxes.Single(t => t.Watermark as string == "https://vendor.github.io/store/registry.json").Text = RegistryPath;
            Buttons(panel).Single(b => b.Content as string == "保存并校验").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => Texts(panel).Contains("2 个插件"), "来源校验完成");
            Assert.Contains("社区商店", Texts(panel));
            Assert.False(nameBox.IsEffectivelyVisible);

            // 加速前缀格式错误：边输入边提示；改对后关闭浮层即保存
            var mirrorBox = boxes.Single(t => (t.Watermark as string ?? string.Empty).StartsWith("可选，如 https://ghfast.top/", StringComparison.Ordinal));
            mirrorBox.Text = "ghfast.top";
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(panel.GetLogicalDescendants().OfType<TextBlock>(),
                t => t.IsVisible && (t.Text ?? string.Empty).StartsWith("加速前缀需为", StringComparison.Ordinal));

            mirrorBox.Text = "https://ghfast.top/";
            Dispatcher.UIThread.RunJobs();
            popup.IsOpen = false;
            await WaitUntilAsync(
                () => window.SourceManagerPopup is null &&
                      new ClientConfigStore(DataDir).Load().GithubMirrorPrefix == "https://ghfast.top/",
                "来源管理浮层关闭并保存");

            var saved = new ClientConfigStore(DataDir).Load();
            Assert.Equal("https://ghfast.top/", saved.GithubMirrorPrefix);
            var source = Assert.Single(saved.MarketplaceSources, s => !s.IsOfficial);
            Assert.Equal("社区商店", source.Name);
            Assert.Equal(RegistryPath, source.Url);
            Assert.True(source.Enabled);
            Assert.Equal(2, source.CachedPluginCount);
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    /// <summary>
    /// 模拟 win-arm64 主程序：只有 x64 包的插件仍可安装（以 x64 仿真运行，显示提示并高亮 Windows 标签），
    /// 有 ARM64 包的插件不显示提示，只有 Linux 包的插件不可安装。
    /// </summary>
    [AvaloniaFact]
    public async Task MarketplacePage_OnWinArm64_AllowsX64OnlyPlugins_WithEmulationHint()
    {
        var x64Only = SinglePlatformEntry("test.x64", "X64 插件", "网络工具", PluginPlatforms.WinX64);
        x64Only.Packages![PluginPlatforms.LinuxX64] = new RegistryPackage { DownloadUrl = "test.x64-linux-x64.zip" };
        // packages 都没有下载地址的条目：不可安装，也不能按“旧条目 = win-x64”显示仿真提示
        var noUrls = SinglePlatformEntry("test.nourl", "无下载地址插件", "媒体", PluginPlatforms.WinX64);
        noUrls.Packages![PluginPlatforms.WinX64].DownloadUrl = string.Empty;
        PrepareEnvironment(
            [CrossPlatformEntry("test.full", "全平台插件", "网络工具"), x64Only, SinglePlatformEntry("test.linux", "Linux 插件", "媒体", PluginPlatforms.LinuxX64), noUrls],
            // 本地导入、只声明 win-x64 的插件：按已安装清单判断，同样提示以 x64 仿真运行
            installed: [Manifest("test.localx64", "本地 X64 插件", [PluginPlatforms.WinX64])]);

        var window = CreateWindow(PluginPlatforms.WinArm64);
        window.Show();
        try
        {
            await OpenMarketplaceAsync(window);

            Assert.Equal(2, Buttons(window.ContentHost).Count(b => b.Content as string == "安装" && b.IsEnabled));
            Assert.Equal(2, Buttons(window.ContentHost).Count(b => b.Content as string == "不支持本平台"));
            var hints = Texts(window.ContentHost).Where(t => t.Contains("x64 仿真运行", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, hints.Count); // test.x64 与本地导入的 test.localx64
            Assert.All(hints, h => Assert.Contains("Win(arm64)", h));
            var emulatedInstall = Buttons(window.ContentHost).Where(b => b.Content as string == "安装")
                .Select(b => ToolTip.GetTip(b) as string).Where(t => t is not null).ToList();
            Assert.Equal([MarketplaceService.EmulatedPackageMessage(PluginPlatforms.WinArm64, PluginPlatforms.WinX64)], emulatedInstall);
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    private static RegistryPluginEntry Versioned(RegistryPluginEntry entry, string version)
    {
        entry.Version = version;
        return entry;
    }

    /// <summary>测试安装：等 <paramref name="release"/> 放行后把已安装清单改成插件源里的版本（模拟下载完成）。</summary>
    private Func<SourcedRegistryPlugin, IProgress<double>, Task<(PluginManifest, RegistryPluginEntry?)>> FakeInstall(
        Dictionary<string, TaskCompletionSource> release, double reportPercent = 40) => async (item, progress) =>
    {
        progress.Report(reportPercent);
        await release[item.Entry.Id].Task;
        var manifest = Manifest(item.Entry.Id, item.Entry.Name, [CurrentRid]);
        manifest.Version = item.Entry.Version;
        File.WriteAllText(Path.Combine(DataDir, "plugins", manifest.Id, "manifest.json"), JsonSerializer.Serialize(manifest));
        return (manifest, null);
    };

    [AvaloniaFact]
    public async Task Update_KeepsDownloading_AndShowsProgress_AfterSwitchingPages()
    {
        PrepareEnvironment(
            [Versioned(CrossPlatformEntry("test.alpha", "Alpha 插件", "网络工具"), "2.0.0")],
            installed: [Manifest("test.alpha", "Alpha 插件", [CurrentRid])]);
        var release = new Dictionary<string, TaskCompletionSource> { ["test.alpha"] = new() };
        var window = CreateWindow();
        window.MarketInstallOverride = FakeInstall(release);
        window.Show();
        try
        {
            await OpenMarketplaceAsync(window);
            // 有更新：版本显示“v1.0.0（删除线）-> v2.0.0（主题色）”
            var version = window.ContentHost.GetLogicalDescendants().OfType<TextBlock>().Single(t => Equals(t.Tag, MainWindow.MarketVersionTag));
            var runs = version.Inlines!.OfType<Avalonia.Controls.Documents.Run>().ToList();
            Assert.Equal(["v1.0.0", " -> ", "v2.0.0"], runs.Skip(1).Select(r => r.Text));
            Assert.Equal(Avalonia.Media.TextDecorations.Strikethrough, runs[1].TextDecorations);
            Assert.Equal(Avalonia.Media.Color.FromRgb(124, 92, 255), ((Avalonia.Media.ISolidColorBrush)runs[3].Foreground!).Color);
            if (AvaloniaTestApp.ShotDirectory is { } shots)
            {
                Directory.CreateDirectory(shots);
                window.CaptureRenderedFrame()?.Save(Path.Combine(shots, "market-update-version.png"));
            }
            Buttons(window.ContentHost).Single(b => b.Content as string == "更新 v2.0.0").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => Buttons(window.ContentHost).Any(b => b.Content as string == "下载中 40%"), "显示下载进度");

            // 切到其他页面再回来：仍在下载，按钮与进度条保持进度，不能重复点
            window.NavigateTo("core:overview");
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.MarketJobs.ContainsKey("test.alpha"));
            window.NavigateTo("market:main");
            Dispatcher.UIThread.RunJobs();
            var busy = Buttons(window.ContentHost).Single(b => b.Content as string == "下载中 40%");
            Assert.False(busy.IsEnabled);
            var bar = window.ContentHost.GetLogicalDescendants().OfType<ProgressBar>().Single(p => p.IsVisible);
            Assert.Equal(40, bar.Value);
            Assert.False(Buttons(window.ContentHost).Single(b => b.Content as string == "卸载").IsEnabled);

            // 下载完成：变为已安装，进度条消失
            release["test.alpha"].SetResult();
            await WaitUntilAsync(() => Buttons(window.ContentHost).Any(b => b.Content as string == "已安装"), "更新完成");
            Assert.Empty(window.MarketJobs);
            Assert.DoesNotContain(window.ContentHost.GetLogicalDescendants().OfType<ProgressBar>(), p => p.IsVisible);
            // 更新后只显示当前版本
            var updated = window.ContentHost.GetLogicalDescendants().OfType<TextBlock>().Single(t => Equals(t.Tag, MainWindow.MarketVersionTag));
            Assert.Equal("v2.0.0", updated.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Last().Text);
            Assert.Equal(2, updated.Inlines!.Count);
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task VersionHistory_ClickVersion_InstallsChosenVersion()
    {
        var entry = Versioned(CrossPlatformEntry("test.alpha", "Alpha 插件", "网络工具"), "2.0.0");
        entry.PublishedAt = "2026-12-04T00:00:00Z";
        entry.History =
        [
            new RegistryPluginVersion { Version = "1.5.0", PublishedAt = "2026-11-20T00:00:00Z", Packages = PluginPlatforms.Official.ToDictionary(r => r, r => new RegistryPackage { DownloadUrl = $"a-1.5.0-{r}.zip" }) },
            new RegistryPluginVersion { Version = "1.0.0", PublishedAt = "2026-11-01T00:00:00Z", Packages = PluginPlatforms.Official.ToDictionary(r => r, r => new RegistryPackage { DownloadUrl = $"a-1.0.0-{r}.zip" }) },
            new RegistryPluginVersion { Version = "0.9.0", PublishedAt = "2026-10-01T00:00:00Z", Packages = new() { [PluginPlatforms.LinuxArm64 == CurrentRid ? PluginPlatforms.OsxX64 : PluginPlatforms.LinuxArm64] = new RegistryPackage { DownloadUrl = "a-0.9.0.zip" } } },
            new RegistryPluginVersion { Version = "0.8.0", MinHostVersion = "99.0.0", Packages = PluginPlatforms.Official.ToDictionary(r => r, r => new RegistryPackage { DownloadUrl = $"a-0.8.0-{r}.zip" }) }
        ];
        PrepareEnvironment([entry], installed: [Manifest("test.alpha", "Alpha 插件", [CurrentRid])]);
        var release = new Dictionary<string, TaskCompletionSource> { ["test.alpha"] = new() };
        var installedVersions = new List<string>();
        var fake = FakeInstall(release);
        var window = CreateWindow();
        window.MarketInstallOverride = (item, progress) => { installedVersions.Add(item.Entry.Version); return fake(item, progress); };
        window.Show();
        try
        {
            await OpenMarketplaceAsync(window);
            var version = window.ContentHost.GetLogicalDescendants().OfType<TextBlock>().Single(t => Equals(t.Tag, MainWindow.MarketVersionTag));
            Assert.Equal("历史版本", ToolTip.GetTip(version));
            window.MarketShowVersions(window.MarketItemsForTest.Single(i => i.Entry.Id == "test.alpha"), window.InstalledForTest("test.alpha"), version);
            Dispatcher.UIThread.RunJobs();
            var popup = Assert.IsType<Avalonia.Controls.Primitives.Popup>(window.PluginVersionsPopup);
            var rows = popup.Child!.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Equal(["v2.0.0", "v1.5.0", "v1.0.0", "v0.9.0", "v0.8.0"], rows.Where(t => t is not null && t.StartsWith("v")).ToList());
            Assert.Contains("已安装", rows);
            var buttons = popup.Child!.GetLogicalDescendants().OfType<Button>().Where(b => Equals(b.Tag, MainWindow.PluginVersionInstallTag)).ToList();
            // 已安装的 1.0.0 没有按钮；0.9.0 没有本平台包、0.8.0 需要更新的主程序：不可点
            Assert.Equal(["更新", "更新", "安装", "安装"], buttons.Select(b => b.Content as string).ToList());
            Assert.Equal([true, true, false, false], buttons.Select(b => b.IsEnabled).ToList());
            if (AvaloniaTestApp.ShotDirectory is { } shots)
            {
                Directory.CreateDirectory(shots);
                for (int i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
                window.CaptureRenderedFrame()?.Save(Path.Combine(shots, "market-plugin-versions.png"));
            }

            // 选 1.5.0：浮层关闭，按该版本安装；之后卡片显示 v1.5.0 -> v2.0.0
            buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Null(window.PluginVersionsPopup);
            release["test.alpha"].SetResult();
            await WaitUntilAsync(() => installedVersions.Count == 1 && window.MarketJobs.Count == 0, "安装指定版本");
            Assert.Equal(["1.5.0"], installedVersions);
            await WaitUntilAsync(() => Buttons(window.ContentHost).Any(b => b.Content as string == "更新 v2.0.0"), "卡片刷新");
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task UpdateAll_UpdatesEveryPluginWithNewVersion()
    {
        PrepareEnvironment(
            [
                Versioned(CrossPlatformEntry("test.alpha", "Alpha 插件", "网络工具"), "2.0.0"),
                Versioned(CrossPlatformEntry("test.beta", "Beta 插件", "媒体"), "1.5.0"),
                CrossPlatformEntry("test.gamma", "Gamma 插件", "媒体")
            ],
            installed: [Manifest("test.alpha", "Alpha 插件", [CurrentRid]), Manifest("test.beta", "Beta 插件", [CurrentRid]), Manifest("test.gamma", "Gamma 插件", [CurrentRid])]);
        var release = new Dictionary<string, TaskCompletionSource> { ["test.alpha"] = new(), ["test.beta"] = new() };
        var window = CreateWindow();
        window.MarketInstallOverride = FakeInstall(release);
        window.Show();
        try
        {
            await OpenMarketplaceAsync(window);
            // 只有 alpha、beta 有新版本
            var all = Buttons(window.PluginTitleSlot).Single(b => b.Content as string == "全部更新 (2)");
            all.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => Buttons(window.PluginTitleSlot).Any(b => b.Content as string == "更新中 0/2"), "开始更新");
            // 两个插件同时更新（并行上限 4），没有排队等待的
            await WaitUntilAsync(() => window.MarketJobs.Count == 2 && window.MarketJobs.Values.All(j => !j.Waiting), "两个同时进行");
            Assert.DoesNotContain(Buttons(window.ContentHost), b => b.Content as string == "等待更新");

            // 后开始的先完成也可以
            release["test.beta"].SetResult();
            await WaitUntilAsync(() => Buttons(window.PluginTitleSlot).Any(b => b.Content as string == "更新中 1/2"), "beta 先完成");
            Assert.True(window.MarketJobs.ContainsKey("test.alpha"));
            release["test.alpha"].SetResult();
            await WaitUntilAsync(() => window.MarketJobs.Count == 0 && Buttons(window.ContentHost).Count(b => b.Content as string == "已安装") == 3, "全部更新完成");
            Assert.DoesNotContain(Buttons(window.PluginTitleSlot), b => b.IsVisible && (b.Content as string ?? "").StartsWith("全部更新", StringComparison.Ordinal));
            Assert.Equal("已更新 2 个插件", window.Notification.DisplayText);
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task UpdateAll_RunsAtMostFourAtATime()
    {
        var ids = Enumerable.Range(1, MainWindow.MarketUpdateConcurrency + 1).Select(i => $"test.p{i}").ToList();
        PrepareEnvironment(
            [.. ids.Select(id => Versioned(CrossPlatformEntry(id, id, "媒体"), "2.0.0"))],
            installed: [.. ids.Select(id => Manifest(id, id, [CurrentRid]))]);
        var release = ids.ToDictionary(id => id, _ => new TaskCompletionSource());
        var window = CreateWindow();
        window.MarketInstallOverride = FakeInstall(release);
        window.Show();
        try
        {
            await OpenMarketplaceAsync(window);
            Buttons(window.PluginTitleSlot).Single(b => b.Content as string == $"全部更新 ({ids.Count})").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => window.MarketJobs.Values.Count(j => !j.Waiting) == MainWindow.MarketUpdateConcurrency, "前 4 个同时进行");
            Assert.Equal(1, window.MarketJobs.Values.Count(j => j.Waiting));

            // 完成一个，排队的那个接着开始
            var first = window.MarketJobs.First(kv => !kv.Value.Waiting).Key;
            release[first].SetResult();
            await WaitUntilAsync(() => window.MarketJobs.Count == MainWindow.MarketUpdateConcurrency && window.MarketJobs.Values.All(j => !j.Waiting), "排队的开始");
            foreach (var tcs in release.Values) tcs.TrySetResult();
            await WaitUntilAsync(() => window.MarketJobs.Count == 0 && window.Notification.DisplayText == $"已更新 {ids.Count} 个插件", "全部完成");
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    [AvaloniaFact]
    public async Task Tags_ShowBesideName_AndHideWhenTheyDoNotFit()
    {
        var pub = CrossPlatformEntry("test.pub", "屏幕分享", "远程协作");
        pub.Tags = ["公用网络"];
        var many = CrossPlatformEntry("test.many", "名字比较长的插件名称", "网络工具");
        many.Tags = ["专用网络", "无需内网", "其他标签", "专用网络", " "];
        // 插件源没有标签时用已安装清单的
        var local = CrossPlatformEntry("test.local", "远程管理", "网络工具");
        var localManifest = Manifest("test.local", "远程管理", [CurrentRid]);
        localManifest.Tags = ["无需内网"];
        PrepareEnvironment([pub, many, local], installed: [localManifest]);
        var window = CreateWindow();
        window.Show();
        try
        {
            await OpenMarketplaceAsync(window);
            var rows = window.ContentHost.GetLogicalDescendants().OfType<EasyTierExt.App.Controls.SingleLineOverflowPanel>()
                .Where(p => Equals(p.Tag, MainWindow.MarketTitleRowTag)).ToList();
            Assert.Equal(3, rows.Count);
            string NameOf(Panel p) => ((TextBlock)p.Children[0]).Text!;
            List<string> TagsOf(Panel p) => p.Children.Skip(1).Select(c => c.GetLogicalDescendants().OfType<TextBlock>().Single().Text!).ToList();
            var rowPub = rows.Single(r => NameOf(r) == "屏幕分享");
            var rowMany = rows.Single(r => NameOf(r) == "名字比较长的插件名称");
            Assert.Equal(["公用网络"], TagsOf(rowPub));
            Assert.Equal(["专用网络", "无需网络", "其他标签"], TagsOf(rowMany));
            Assert.Equal(["无需网络"], TagsOf(rows.Single(r => NameOf(r) == "远程管理")));
            Assert.All(rows, r => Assert.Equal(r.Children.Count, r.ShownCount));
            if (AvaloniaTestApp.ShotDirectory is { } shots)
            {
                Directory.CreateDirectory(shots);
                window.CaptureRenderedFrame()?.Save(Path.Combine(shots, "market-tags.png"));
            }

            // 窄窗口：放不下的标签不显示，不换行（行高不变），名称始终显示
            double height = rowMany.Bounds.Height;
            window.Width = 760;
            window.RootGrid.ColumnDefinitions[0].Width = new GridLength(236);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.InRange(rowMany.ShownCount, 1, rowMany.Children.Count - 1);
            Assert.Equal(height, rowMany.Bounds.Height, 1);
            foreach (var hidden in rowMany.Children.Skip(rowMany.ShownCount))
                Assert.True(hidden.Bounds.X >= rowMany.Bounds.Width, "放不下的标签排在行外");
            var name = rowMany.Children[0];
            Assert.True(name.Bounds.Width > 0);
            if (AvaloniaTestApp.ShotDirectory is { } shots2)
                window.CaptureRenderedFrame()?.Save(Path.Combine(shots2, "market-tags-narrow.png"));

            window.Width = window.MinWidth;
            var sidebar = window.RootGrid.ColumnDefinitions[0];
            sidebar.Width = new GridLength(sidebar.MaxWidth);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal(1, rowMany.ShownCount);
            Assert.Equal(height, rowMany.Bounds.Height, 1);
            Assert.True(name.Bounds.Width > 0);
            foreach (var hidden in rowMany.Children.Skip(1))
                Assert.True(hidden.Bounds.X >= rowMany.Bounds.Width);
        }
        finally
        {
            await window.ShutdownAndExitAsync();
        }
    }

    private MainWindow CreateWindow(string? marketplaceRid = null) =>
        new(new MainWindowOptions { DataRootDirectory = DataDir, StartBackgroundServices = false, MarketplaceRid = marketplaceRid });

    private static async Task OpenMarketplaceAsync(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.NavigateTo("market:main");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("插件中心", window.PageTitleText.Text);
        await WaitUntilAsync(
            () => !Texts(window.ContentHost).Contains("正在加载插件列表...") &&
                  Buttons(window.PluginTitleSlot).Any(b => ToolTip.GetTip(b) as string == "刷新" && b.IsEnabled),
            "插件列表加载完成");
        Assert.DoesNotContain(Texts(window.ContentHost), t => t.StartsWith("页面渲染异常", StringComparison.Ordinal));
    }

    /// <summary>写入本地插件源、指向它的官方来源配置，以及已安装插件与启用状态。</summary>
    private void PrepareEnvironment(
        List<RegistryPluginEntry> entries,
        PluginManifest[]? installed = null,
        string[]? enabledPlugins = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(RegistryPath)!);
        File.WriteAllText(RegistryPath, JsonSerializer.Serialize(new RegistryIndex
        {
            SchemaVersion = 3,
            StoreName = "测试商店",
            Plugins = entries
        }));

        var store = new ClientConfigStore(DataDir);
        var config = store.Load();
        config.EnsureSourcesNormalized();
        config.MarketplaceSources.First(s => s.IsOfficial).Url = RegistryPath;
        store.Save(config);

        var states = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in enabledPlugins ?? Array.Empty<string>())
        {
            states[id] = true;
        }
        store.SavePluginStates(states);

        foreach (var manifest in installed ?? Array.Empty<PluginManifest>())
        {
            var dir = Path.Combine(DataDir, "plugins", manifest.Id);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(manifest));
            File.WriteAllText(Path.Combine(dir, "Local.exe"), "stub");
        }
    }

    private static RegistryPluginEntry CrossPlatformEntry(string id, string name, string category, string author = "测试作者") => new()
    {
        Id = id,
        Name = name,
        Version = "1.0.0",
        Author = author,
        Description = $"{name} 的说明",
        Category = category,
        Platforms = [.. PluginPlatforms.Official],
        Packages = PluginPlatforms.Official.ToDictionary(
            rid => rid,
            rid => new RegistryPackage { DownloadUrl = $"{id}-{rid}.zip" })
    };

    private static RegistryPluginEntry SinglePlatformEntry(string id, string name, string category, string rid) => new()
    {
        Id = id,
        Name = name,
        Version = "1.0.0",
        Author = "测试作者",
        Description = $"{name} 的说明",
        Category = category,
        Platforms = [rid],
        Packages = new Dictionary<string, RegistryPackage> { [rid] = new() { DownloadUrl = $"{id}-{rid}.zip" } }
    };

    private static PluginManifest Manifest(string id, string name, List<string> platforms) => new()
    {
        Id = id,
        Name = name,
        Version = "1.0.0",
        Entry = "Local.exe",
        Platforms = platforms,
        Menus = [new PluginMenuSpec { Id = "main", Title = $"{name} - 主页" }]
    };

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        for (int i = 0; i < 300; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), $"等待超时：{what}");
    }

    private static List<string> Texts(Control root) =>
        root.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty).ToList();

    private static List<Button> Buttons(Control root) =>
        root.GetLogicalDescendants().OfType<Button>().ToList();
}
