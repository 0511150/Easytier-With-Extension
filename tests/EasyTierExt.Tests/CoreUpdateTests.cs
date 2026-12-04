using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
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
            Assert.Contains("v2.6.3（随主程序）", texts);

            var combo = main.GetVisualDescendants().OfType<ComboBox>().Single(c => Equals(c.Tag, MainWindow.CoreVersionComboTag));
            Assert.Single(combo.Items); // 默认只列稳定版
            Assert.Equal(releases.First(r => !r.Prerelease), (combo.SelectedItem as ComboBoxItem)?.Tag);

            if (AvaloniaTestApp.ShotDirectory is { } shots)
            {
                Directory.CreateDirectory(shots);
                for (int i = 0; i < 4; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); main.UpdateLayout(); }
                main.CaptureRenderedFrame()?.Save(Path.Combine(shots, "main-client-settings.png"));
            }

            // 开启 Beta：列出预发布版本并默认选最新的
            main.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => t.IsChecked == false && t.OnContent as string == "开启" && FindLabel(t) == "包含 Beta 版本").IsChecked = true;
            NetworkAdvancedUiTests.Pump(main);
            Assert.Equal(2, combo.Items.Count);
            Assert.True(((combo.SelectedItem as ComboBoxItem)?.Tag as CoreRelease)?.Prerelease);
            combo.SelectedIndex = 1;

            var install = main.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, MainWindow.CoreInstallButtonTag));
            Assert.True(install.IsEnabled);
            install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 10; i++) { Dispatcher.UIThread.RunJobs(); main.UpdateLayout(); }
            Assert.Equal(["v2.6.4"], installedCalls);
            Assert.Contains("v2.6.4（手动安装）", main.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
            Assert.Equal("已安装", install.Content);

            var saved = new HostCore.Configuration.ClientConfigStore(dir, AppContext.BaseDirectory).Load();
            Assert.Equal("v2.6.4", saved.CoreVersion);
            Assert.True(saved.CoreIncludeBeta);
        }
        finally
        {
            main.Close();
        }
    }

    private static string? FindLabel(Control c)
    {
        var row = c.GetVisualAncestors().OfType<Grid>().FirstOrDefault(g => g.ColumnDefinitions.Count == 2);
        return row?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.Text;
    }
}
