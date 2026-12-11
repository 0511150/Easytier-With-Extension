using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App;
using EasyTierExt.HostCore.Update;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>客户端设置页的 EasyTier 核心管理：版本列表解析、版本号读取与界面（默认最新稳定版、可包含 Beta、安装后记住版本）。</summary>
public class CoreUpdateTests
{
    private const string ReleasesJson = """
        [
          { "tag_name": "v2.7.0-rc1", "prerelease": true, "draft": false, "published_at": "2026-12-01T00:00:00Z",
            "assets": [ { "name": "easytier-windows-x86_64-v2.7.0-rc1.zip", "browser_download_url": "https://example.invalid/rc1.zip", "size": 10 } ] },
          { "tag_name": "v2.6.5", "prerelease": false, "draft": true, "assets": [] },
          { "tag_name": "nightly", "prerelease": true, "draft": false,
            "assets": [ { "name": "easytier-windows-x86_64-v2.7.1.zip", "browser_download_url": "https://example.invalid/n.zip", "size": 10 } ] },
          { "tag_name": "v2.6.4", "prerelease": false, "draft": false, "published_at": "2026-11-20T00:00:00Z",
            "assets": [
              { "name": "easytier-linux-x86_64-v2.6.4.zip", "browser_download_url": "https://example.invalid/linux.zip", "size": 9 },
              { "name": "easytier-windows-x86_64-v2.6.4.zip", "browser_download_url": "https://example.invalid/win.zip", "size": 11 } ] },
          { "tag_name": "v2.6.3", "prerelease": false, "draft": false,
            "assets": [ { "name": "easytier-linux-x86_64-v2.6.3.zip", "browser_download_url": "https://example.invalid/l3.zip", "size": 9 } ] }
        ]
        """;

    [Fact]
    public void ParseReleases_PicksPlatformAsset_SkipsDraftsAndMissing()
    {
        var list = CoreUpdateService.ParseReleases(ReleasesJson, "win-x64");
        Assert.Equal(["v2.7.0-rc1", "v2.6.4"], list.Select(r => r.Tag));
        Assert.True(list[0].Prerelease);
        Assert.Equal("https://example.invalid/win.zip", list[1].DownloadUrl);
        Assert.Equal("2.6.4", list[1].Version);

        Assert.Equal(["v2.6.4", "v2.6.3"], CoreUpdateService.ParseReleases(ReleasesJson, "linux-x64").Select(r => r.Tag));
        Assert.Equal(["v2.6.4"], CoreUpdateService.ForChannel(list, includeBeta: false).Select(r => r.Tag));
        Assert.Equal(2, CoreUpdateService.ForChannel(list, includeBeta: true).Count);

        var recBeta = new CoreRelease("v2.7.1", true, null, "easytier-windows-x86_64-v2.7.1.zip", "https://example.invalid/271.zip", 10);
        Assert.True(CoreUpdateService.IsRecommendedBeta(recBeta));
        Assert.False(CoreUpdateService.IsRecommendedBeta(list[0])); // v2.7.0-rc1
        Assert.False(CoreUpdateService.IsRecommendedBeta(list[1])); // v2.6.4 stable
    }

    [Fact]
    public void IsCoreFile_MatchesBuildScriptWhitelist()
    {
        Assert.True(CoreUpdateService.IsCoreFile("easytier-core.exe", "win-x64"));
        Assert.True(CoreUpdateService.IsCoreFile("wintun.dll", "win-arm64"));
        Assert.True(CoreUpdateService.IsCoreFile("WinDivert64.sys", "win-x64"));
        Assert.False(CoreUpdateService.IsCoreFile("WinDivert64.sys", "win-arm64"));
        Assert.False(CoreUpdateService.IsCoreFile("easytier-web.exe", "win-x64"));
        Assert.True(CoreUpdateService.IsCoreFile("easytier-cli", "linux-arm64"));
        Assert.False(CoreUpdateService.IsCoreFile("easytier-web-embed", "linux-x64"));
    }

    [Theory]
    [InlineData("easytier-core 2.6.4-9a1b2c3d", "2.6.4")]
    [InlineData("easytier-core 2.7.0-rc1", "2.7.0-rc1")]
    [InlineData("easytier-core 2.6.4", "2.6.4")]
    [InlineData("garbage", null)]
    public void ParseVersionOutput_StripsGitHash(string output, string? expected) =>
        Assert.Equal(expected, CoreUpdateService.ParseVersionOutput(output));

    [AvaloniaFact]
    public void ClientTab_DefaultsToLatestStable_BetaOptional_InstallRemembersVersion()
    {
        if (!CoreUpdateService.IsSupported) return;
        var dir = Path.Combine(Path.GetTempPath(), $"et_core_{Guid.NewGuid():N}");
        var releases = CoreUpdateService.ParseReleases(ReleasesJson.Replace("windows-x86_64", HostCore.Update.CoreUpdateService.AssetBaseName(HostCore.Platform.PlatformInfo.Rid)!.Replace("easytier-", "")), HostCore.Platform.PlatformInfo.Rid);
        var installedCalls = new List<string>();
        string? current = "2.6.3";
        var main = new MainWindow(new MainWindowOptions { DataRootDirectory = dir, StartBackgroundServices = false }) { Width = 1140, Height = 760 };
        main.CoreReleaseLoader = _ => Task.FromResult(releases);
        main.CoreVersionReader = () => current;
        main.CoreInstaller = (r, _) => { installedCalls.Add(r.Tag); current = r.Version; return Task.CompletedTask; };
        try
        {
            main.Show();
            main.SelectNetworkConfigTab(MainWindow.NetworkTabClient);
            main.NavigateTo("core:quick");
            NetworkAdvancedUiTests.Pump(main);

            // 启动与授权在客户端设置页（普通设置页不再有）
            var texts = main.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("启动与授权", texts);
            Assert.Contains("EasyTier 核心", texts);
            TextBlock Tagged(string tag) => main.GetVisualDescendants().OfType<TextBlock>().Single(t => Equals(t.Tag, tag));
            Assert.Equal("EasyTier v2.6.3", Tagged(MainWindow.CoreVersionTextTag).Text);
            Assert.Equal("随主程序 · 有新版本 v2.6.4", Tagged(MainWindow.CoreStatusTextTag).Text);
            var update = main.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, MainWindow.CoreUpdateButtonTag));
            Assert.True(update.IsVisible);
            Assert.Equal("更新到 v2.6.4", update.Content);

            // 不再有单独的“其他版本”一行：点版本号弹出版本列表
            Assert.DoesNotContain("其他版本", texts);
            Shot("main-client-settings");
            List<Button> Rows() => main.CoreVersionsPopup!.Child!.GetLogicalDescendants().OfType<Button>()
                .Where(b => b.Tag is string t && t.StartsWith(MainWindow.CoreVersionRowTagPrefix, StringComparison.Ordinal)).ToList();
            void OpenVersions()
            {
                main.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, MainWindow.CoreVersionButtonTag)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                NetworkAdvancedUiTests.Pump(main);
                Assert.NotNull(main.CoreVersionsPopup);
            }
            OpenVersions();
            Assert.Equal([MainWindow.CoreVersionRowTagPrefix + "v2.6.4"], Rows().Select(b => (string)b.Tag!)); // 默认只列稳定版（当前 2.6.3 本平台没有包）

            // 打开“显示 Beta”：列出预发布版本，一键更新也指向它
            var beta = main.CoreVersionsPopup!.Child!.GetLogicalDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Single(b => Equals(b.Tag, MainWindow.CoreBetaToggleTag));
            beta.IsChecked = true;
            NetworkAdvancedUiTests.Pump(main);
            Assert.Equal(2, Rows().Count);
            Assert.Equal("更新到 v2.7.0-rc1", update.Content);
            Shot("main-client-core-versions");

            // 点一个版本直接安装（没有单独的“安装”按钮），浮层随之关闭
            Rows().Single(b => Equals(b.Tag, MainWindow.CoreVersionRowTagPrefix + "v2.6.4")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 10; i++) { Dispatcher.UIThread.RunJobs(); main.UpdateLayout(); }
            Assert.Null(main.CoreVersionsPopup);
            Assert.Equal(["v2.6.4"], installedCalls);
            Assert.Equal("EasyTier v2.6.4", Tagged(MainWindow.CoreVersionTextTag).Text);
            Assert.Equal("手动安装 · 有新版本 v2.7.0-rc1", Tagged(MainWindow.CoreStatusTextTag).Text);
            var saved = new HostCore.Configuration.ClientConfigStore(dir, AppContext.BaseDirectory).Load();
            Assert.Equal("v2.6.4", saved.CoreVersion);
            Assert.True(saved.CoreIncludeBeta);

            // 当前版本在列表里不可点；关掉 Beta：已是最新稳定版，不再显示更新按钮
            OpenVersions();
            Assert.False(Rows().Single(b => Equals(b.Tag, MainWindow.CoreVersionRowTagPrefix + "v2.6.4")).IsEnabled);
            main.CoreVersionsPopup!.Child!.GetLogicalDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Single(b => Equals(b.Tag, MainWindow.CoreBetaToggleTag)).IsChecked = false;
            NetworkAdvancedUiTests.Pump(main);
            Assert.Equal("手动安装 · 已是最新稳定版本", Tagged(MainWindow.CoreStatusTextTag).Text);
            Assert.False(update.IsVisible);
            main.CoreVersionsPopup!.Close();
            NetworkAdvancedUiTests.Pump(main);
            Shot("main-client-settings-latest");
        }
        finally
        {
            main.Close();
        }

        void Shot(string name)
        {
            if (AvaloniaTestApp.ShotDirectory is not { } shots) return;
            Directory.CreateDirectory(shots);
            for (int i = 0; i < 4; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); main.UpdateLayout(); }
            main.CaptureRenderedFrame()?.Save(Path.Combine(shots, name + ".png"));
        }
    }

    [Theory]
    [InlineData("2.6.4", "2.6.3", 1)]
    [InlineData("2.6.4", "2.6.4", 0)]
    [InlineData("2.7.0-rc1", "2.6.4", 1)]
    [InlineData("2.7.0-rc1", "2.7.0", -1)]
    [InlineData("2.10.0", "2.9.9", 1)]
    [InlineData("v2.6.4", "2.6.4", 0)]
    public void CompareCoreVersions_NumericThenRelease(string a, string b, int expected) =>
        Assert.Equal(expected, Math.Sign(MainWindow.CompareCoreVersions(a, b)));
}
