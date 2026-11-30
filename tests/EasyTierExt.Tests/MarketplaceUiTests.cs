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

        Assert.Equal("扩展工具", MainWindow.MarketCategoryOf(entry.Category));
        Assert.True(MainWindow.MarketMatchesFilter(entry, "__all__", string.Empty));
        Assert.True(MainWindow.MarketMatchesFilter(entry, "扩展工具", "community"));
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
        PrepareEnvironment(
        [
            CrossPlatformEntry("test.alpha", "Alpha 插件", "网络工具"),
            CrossPlatformEntry("test.beta", "Beta 插件", "媒体"),
            CrossPlatformEntry("test.gamma", "Gamma 插件", category: "", author: "社区作者")
        ]);

        var window = CreateWindow();
        window.Show();
        try
        {
            await OpenMarketplaceAsync(window);
            var texts = Texts(window.ContentHost);
            Assert.Contains("Alpha 插件", texts);
            Assert.Contains("Beta 插件", texts);
            Assert.Contains("Gamma 插件", texts);

            var search = window.ContentHost.GetLogicalDescendants().OfType<TextBox>().Single(t => t.Watermark as string == "搜索插件...");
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
            var combo = window.ContentHost.GetLogicalDescendants().OfType<ComboBox>().Single();
            var categories = combo.Items.OfType<ComboBoxItem>().Select(i => i.Content as string).ToList();
            Assert.Equal("全部分类", categories[0]);
            Assert.Equal(new[] { "媒体", "扩展工具", "网络工具" }, categories.Skip(1).Order(StringComparer.Ordinal));

            combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().Single(i => i.Content as string == "网络工具");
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

            var tabLabel = window.ContentHost.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Text == "第三方商店");
            window.UpdateLayout();
            var point = tabLabel.TranslatePoint(new Point(4, 4), window) ?? throw new InvalidOperationException("无法定位商店标签");

            // 右键不切换
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("尚未添加或启用第三方插件源", Texts(window.ContentHost));

            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var texts = Texts(window.ContentHost);
            Assert.Contains("尚未添加或启用第三方插件源", texts);
            Assert.Equal(2, texts.Count(t => t == "第三方商店"));
            Assert.DoesNotContain("Alpha 插件", texts);
            Assert.Contains(Buttons(window.ContentHost), b => b.Content as string == "⚙ 打开来源管理");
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

            Buttons(window.ContentHost).Single(b => b.Content as string == "⚙ 来源管理")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => window.OwnedWindows.Count == 1, "来源管理弹窗打开");
            var dialog = window.OwnedWindows[0];
            Assert.Equal("来源管理", dialog.Title);
            Assert.Contains("暂无第三方订阅来源，点击右上角「+ 添加来源」新增。", Texts(dialog));

            // 添加一个指向本地索引的第三方来源：校验后显示插件数量
            Buttons(dialog).Single(b => b.Content as string == "+ 添加来源").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            // 编辑器是覆盖在列表上方的浮层，不推动来源列表
            var editor = dialog.GetLogicalDescendants().OfType<Avalonia.Controls.Primitives.Popup>().Single();
            Assert.True(editor.IsOpen);
            var boxes = dialog.GetLogicalDescendants().OfType<TextBox>().ToList();
            boxes.Single(t => t.Watermark as string == "如：Community Store").Text = "社区商店";
            boxes.Single(t => t.Watermark as string == "https://vendor.github.io/store/registry.json").Text = RegistryPath;
            Buttons(dialog).Single(b => b.Content as string == "保存并校验").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => Texts(dialog).Contains("2 个插件"), "来源校验完成");
            Assert.Contains("社区商店", Texts(dialog));
            Assert.False(editor.IsOpen);

            // 加速前缀格式错误：“完成”不关闭弹窗并提示
            var mirrorBox = boxes.Single(t => (t.Watermark as string ?? string.Empty).StartsWith("可选，如 https://ghfast.top/", StringComparison.Ordinal));
            mirrorBox.Text = "ghfast.top";
            var done = Buttons(dialog).Single(b => b.Content as string == "完成");
            done.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Single(window.OwnedWindows);
            Assert.Contains(dialog.GetLogicalDescendants().OfType<TextBlock>(),
                t => t.IsVisible && (t.Text ?? string.Empty).StartsWith("加速前缀需为", StringComparison.Ordinal));

            mirrorBox.Text = "https://ghfast.top/";
            done.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(
                () => window.OwnedWindows.Count == 0 &&
                      new ClientConfigStore(DataDir).Load().GithubMirrorPrefix == "https://ghfast.top/",
                "来源管理弹窗关闭并保存");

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
                  Buttons(window.ContentHost).Any(b => b.Content as string == "刷新" && b.IsEnabled),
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
