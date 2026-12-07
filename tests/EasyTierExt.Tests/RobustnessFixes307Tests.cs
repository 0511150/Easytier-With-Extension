using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using EasyTierExt.App;
using EasyTierExt.App.Controls;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Plugins;
using ScreenShare.Platform;
using ScreenShare.Streaming;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 3.0.7 修复：配置文件写到一半 / 损坏时不再每次启动都退出；网络配置页有红框输入时不提示“已保存”；
/// “文件编辑”窗口按网络各开一个；刷新期间移除的插件源不再回到列表；屏幕共享自定义码率浮层。
/// </summary>
public sealed class RobustnessFixes307Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"et_fix307_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string ConfigPath => Path.Combine(_dir, "config", "client.json");

    // ---------------- 配置文件 ----------------

    [Fact]
    public void CorruptConfig_IsRestoredFromTheLastGoodBackup_AndTheBrokenFileIsKept()
    {
        var store = new ClientConfigStore(_dir);
        var cfg = store.Load();
        cfg.Networks[0].DisplayName = "我的网络";
        store.Save(cfg);
        // 正常读取一次：留下备份
        Assert.Equal("我的网络", new ClientConfigStore(_dir).Load().Networks[0].DisplayName);

        // 写到一半断电：文件被截断
        var full = File.ReadAllText(ConfigPath);
        File.WriteAllText(ConfigPath, full[..(full.Length / 2)]);

        var recovered = new ClientConfigStore(_dir);
        var loaded = recovered.Load();
        Assert.Equal("我的网络", loaded.Networks[0].DisplayName);
        Assert.NotNull(recovered.Recovery);
        Assert.True(recovered.Recovery!.FromBackup);
        Assert.True(File.Exists(recovered.Recovery.BrokenPath));
        Assert.Equal(full[..(full.Length / 2)], File.ReadAllText(recovered.Recovery.BrokenPath));
        // 恢复后写回了一份完整的配置，下次正常启动
        var again = new ClientConfigStore(_dir);
        Assert.Equal("我的网络", again.Load().Networks[0].DisplayName);
        Assert.Null(again.Recovery);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\0\0\0\0")]
    [InlineData("{\"Networks\": [")]
    [InlineData("not json")]
    public void CorruptConfig_WithoutBackup_FallsBackToDefaults_InsteadOfThrowing(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, content);
        var store = new ClientConfigStore(_dir);
        var cfg = store.Load();
        Assert.Single(cfg.Networks);
        Assert.NotNull(store.Recovery);
        Assert.False(store.Recovery!.FromBackup);
        Assert.Equal(content, File.ReadAllText(store.Recovery.BrokenPath));
        Assert.NotNull(JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(ConfigPath)));
    }

    [Fact]
    public void Save_IsAtomic_AndLeavesNoTempFiles()
    {
        var store = new ClientConfigStore(_dir);
        var cfg = store.Load();
        for (int i = 0; i < 5; i++)
        {
            cfg.Networks[0].DisplayName = $"n{i}";
            store.Save(cfg);
        }
        var dir = Path.GetDirectoryName(ConfigPath)!;
        Assert.DoesNotContain(Directory.GetFiles(dir), f => f.EndsWith(".tmp", StringComparison.Ordinal));
        Assert.Equal("n4", new ClientConfigStore(_dir).Load().Networks[0].DisplayName);
    }

    // ---------------- 网络配置页 ----------------

    [AvaloniaFact]
    public void InvalidAdvancedInput_BlocksSave_InsteadOfReportingSuccess()
    {
        var main = NetworkAdvancedUiTests.OpenConfigPage(_dir, NetworkAdvancedUiTests.SampleToml);
        try
        {
            main.SelectNetworkConfigTab(MainWindow.NetworkTabAdvanced);
            NetworkAdvancedUiTests.Pump(main);
            Assert.Equal(0, NetworkConfigForms.InvalidFieldCount);
            var mtu = main.GetVisualDescendants().OfType<TextBox>().Single(t => t.Text == "1300");
            mtu.Text = "abc";
            NetworkAdvancedUiTests.Pump(main);
            Assert.Equal(1, NetworkConfigForms.InvalidFieldCount);
            var before = main.SelectedProfileForTest.ConfigToml;

            main.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "保存配置").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 10; i++) { NetworkAdvancedUiTests.Pump(main); Thread.Sleep(10); }
            Assert.Equal(before, main.SelectedProfileForTest.ConfigToml);
            Assert.DoesNotContain("网络配置已保存", main.Notification.DisplayText);

            // 改正后红框消失、不再阻止保存
            mtu.Text = "1400";
            NetworkAdvancedUiTests.Pump(main);
            Assert.Equal(0, NetworkConfigForms.InvalidFieldCount);
        }
        finally
        {
            main.Close();
        }
    }

    [AvaloniaFact]
    public void FileEditor_IsPerNetwork_AndSavesOnlyToItsOwnNetwork()
    {
        var main = NetworkAdvancedUiTests.OpenConfigPage(_dir, NetworkAdvancedUiTests.SampleToml);
        try
        {
            var first = main.SelectedProfileForTest;
            var second = NetworkProfile.CreateNew();
            second.DisplayName = "第二个网络";
            main.ConfigForTest.Networks.Add(second);

            void ClickFileEdit() => main.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, MainWindow.FileEditButtonTag))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ClickFileEdit();
            NetworkAdvancedUiTests.Pump(main);
            main.SelectNetworkForTest(second.NetworkId);
            NetworkAdvancedUiTests.Pump(main);
            ClickFileEdit();
            NetworkAdvancedUiTests.Pump(main);

            // 切到第二个网络后打开的是第二个网络的文件，而不是把第一个网络的窗口调到前面
            var editors = main.OwnedWindows.OfType<TomlEditorWindow>().ToList();
            Assert.Equal(2, editors.Count);
            Assert.Contains(editors, e => e.Editor.Text?.Contains("Minecraft") == true);
            Assert.Contains(editors, e => e.Editor.Text?.Contains("Minecraft") != true);
            Assert.Equal("Minecraft", NetworkConfigToml.Read(first.ConfigToml).NetworkName);
        }
        finally
        {
            main.Close();
        }
    }

    // ---------------- 插件源 ----------------

    [AvaloniaFact]
    public void RemovedOrDisabledSource_PluginsDoNotComeBack()
    {
        var main = NetworkAdvancedUiTests.OpenConfigPage(_dir);
        try
        {
            var a = new MarketplaceSourceConfig { Name = "A", Url = "https://a.example/registry.json" };
            var b = new MarketplaceSourceConfig { Name = "B", Url = "https://b.example/registry.json" };
            main.ConfigForTest.MarketplaceSources.Add(a);
            main.ConfigForTest.MarketplaceSources.Add(b);
            static SourcedRegistryPlugin Item(MarketplaceSourceConfig s, string id) => new()
            {
                Entry = new RegistryPluginEntry { Id = id, Name = id, Version = "1.0.0" },
                SourceId = s.Id, SourceName = s.Name, SourceUrl = s.Url
            };
            // 刷新结果里还有 A 的插件（刷新开始后 A 才被移除）
            main.SetThirdPartyItemsForTest([Item(a, "from-a"), Item(b, "from-b")]);
            Assert.Contains(main.MarketItemsForTest, p => p.Entry.Id == "from-a");

            main.ConfigForTest.MarketplaceSources.Remove(a);
            Assert.DoesNotContain(main.MarketItemsForTest, p => p.Entry.Id == "from-a");
            Assert.Contains(main.MarketItemsForTest, p => p.Entry.Id == "from-b");

            b.Enabled = false;
            Assert.DoesNotContain(main.MarketItemsForTest, p => p.Entry.Id == "from-b");
        }
        finally
        {
            main.Close();
        }
    }

    // ---------------- 屏幕共享自定义码率 ----------------

    [Fact]
    public void CustomBitrateEditor_IsAnchoredToTheBitrateSelect_WithRange()
    {
        var section = ScreenShareUi.BitrateEditorSection(7);
        Assert.Equal(("bitrate_editor", "bitrate"), (section.Id, section.Overlay));
        var number = Assert.Single(section.Items, i => i.Key == ScreenShareUi.BitrateCustomKey);
        Assert.Equal(("number", 1.0, 100.0, "Mbps"), (number.Type, number.Min!.Value, number.Max!.Value, number.Unit));
        Assert.Equal(7, number.Value!.Value.GetInt32());
        Assert.Contains(section.Items, i => i.Key == ScreenShareUi.BitrateApplyKey && i.Type == "button");
        Assert.Equal(VideoBitrates.Default, ScreenShareUi.BitrateEditorSection(0).Items[0].Value!.Value.GetInt32());

        var options = ScreenShareUi.BitrateOptions(VideoBitrates.Default);
        Assert.Equal(ScreenShareUi.CustomBitrateValue, options[^1].Value.GetInt32());
        Assert.Contains(options, o => o.Value.GetInt32() == 5);
    }
}
