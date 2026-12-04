using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyTierExt.App;
using EasyTierExt.HostCore.Configuration;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>网络配置页的表单式高级设置与“文件编辑”窗口。</summary>
public class NetworkAdvancedUiTests
{
    internal const string SampleToml = """
        instance_name = "mc"
        hostname = "OSAKASTAR"
        dhcp = true
        listeners = ["tcp://0.0.0.0:11010"]
        exit_nodes = ["10.10.10.1"]

        [network_identity]
        network_name = "Minecraft"
        network_secret = "Minecraft"

        [[peer]]
        uri = "wss://lan.05s.us:443"

        [flags]
        use_smoltcp = true
        bind_device = true
        enable_quic_proxy = true
        latency_first = true
        mtu = 1300

        [[proxy_network]]
        cidr = "192.168.1.0/24"

        [[port_forward]]
        bind_addr = "0.0.0.0:25565"
        dst_addr = "10.10.10.10:25565"
        proto = "tcp"

        [[acl.acl_v1.chains]]
        name = "Inbound"
        chain_type = 1
        enabled = true
        default_action = 1

        [[acl.acl_v1.chains.rules]]
        name = "只允许 Minecraft"
        enabled = true
        protocol = 1
        ports = ["25565"]
        source_ips = ["10.10.10.0/24"]
        action = 1
        """;

    internal static MainWindow OpenConfigPage(string dataDir, string? toml = null, double height = 900)
    {
        var main = new MainWindow(new MainWindowOptions { DataRootDirectory = dataDir, StartBackgroundServices = false }) { Width = 1140, Height = height };
        main.Show();
        if (toml is not null) NetworkConfigToml.Store(main.SelectedProfileForTest, toml);
        main.NavigateTo("core:quick");
        Pump(main);
        return main;
    }

    internal static void Pump(Window w)
    {
        for (int i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); w.UpdateLayout(); }
    }


    [AvaloniaFact]
    public void Sections_ShowValuesFromToml_AndEditsWriteBackOnSave()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_adv_{Guid.NewGuid():N}");
        var main = OpenConfigPage(dir, SampleToml);
        try
        {
            // 三个标签横排在卡片顶部（访问控制、端口转发在高级设置里）；老的 TOML 文本框不在页面上了，改为“文件编辑”按钮
            var tabs = main.GetVisualDescendants().OfType<Border>().Where(b => b.Tag is string s && s.StartsWith("tab:", StringComparison.Ordinal)).ToList();
            Assert.Equal(["tab:普通设置", "tab:高级设置", "tab:客户端设置", "tab:运行日志"], tabs.Select(b => (string)b.Tag!));
            Assert.Contains(main.GetVisualDescendants().OfType<CheckBox>(), c => c.Content as string == "软件启动后自动开启该网络");
            Assert.Single(tabs.Select(b => b.Bounds.Y).Distinct());
            Assert.DoesNotContain(main.GetVisualDescendants().OfType<TextBox>(), t => t.AcceptsReturn && t.Text?.Contains("[network_identity]") == true);
            Assert.Single(main.GetVisualDescendants().OfType<Button>(), b => Equals(b.Tag, MainWindow.FileEditButtonTag));

            main.SelectNetworkConfigTab(MainWindow.NetworkTabAdvanced);
            Pump(main);
            var latency = main.GetVisualDescendants().OfType<CheckBox>().Single(c => Equals(c.Tag, "latency_first"));
            Assert.True(latency.IsChecked);
            Assert.Contains("192.168.1.0/24", main.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
            latency.IsChecked = false;
            main.GetVisualDescendants().OfType<CheckBox>().Single(c => Equals(c.Tag, "no_tun")).IsChecked = true;

            // 访问控制、端口转发在高级设置下面，端口转发在最下面
            var texts = main.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
            Assert.Contains("只允许 Minecraft", texts);
            Assert.True(texts.IndexOf(MainWindow.AclSectionTitle) > texts.IndexOf("功能开关"));
            Assert.True(texts.IndexOf(MainWindow.PortForwardSectionTitle) > texts.IndexOf(MainWindow.AclSectionTitle));
            Assert.Contains(main.GetVisualDescendants().OfType<TextBox>(), t => t.Text == "10.10.10.10:25565");

            // 切换标签不丢修改；保存栏在卡片底部
            var save = main.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "保存配置");
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 20 && !main.SelectedProfileForTest.ConfigToml.Contains("no_tun = true"); i++) { Pump(main); Thread.Sleep(20); }

            var saved = main.SelectedProfileForTest.ConfigToml;
            Assert.Contains("latency_first = false", saved);
            Assert.Contains("no_tun = true", saved);
            Assert.Contains("只允许 Minecraft", saved);   // 其他内容保留
            Assert.Equal("Minecraft", NetworkConfigToml.Read(saved).NetworkName);
        }
        finally
        {
            main.Close();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [AvaloniaFact]
    public async Task FileEditWindow_SavesWholeFile_AndRejectsBrokenToml()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_adv_{Guid.NewGuid():N}");
        var main = OpenConfigPage(dir, SampleToml);
        try
        {
            main.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, MainWindow.FileEditButtonTag))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(main);
            var editor = Assert.Single(main.OwnedWindows.OfType<TomlEditorWindow>());
            Assert.Contains("[network_identity]", editor.Editor.Text);

            // 语法错误：不保存，窗口留着并说明原因
            editor.Editor.Text = "this is = = broken";
            await editor.SaveAsync();
            Assert.True(editor.ErrorText.IsVisible);
            Assert.True(editor.IsVisible);
            Assert.Contains("只允许 Minecraft", main.SelectedProfileForTest.ConfigToml);

            // 正确内容：保存并关闭，页面按新文件显示
            editor.Editor.Text = SampleToml.Replace("Minecraft\"\n", "Terraria\"\n").Replace("network_name = \"Minecraft\"", "network_name = \"Terraria\"");
            await editor.SaveAsync();
            Pump(main);
            Assert.False(editor.IsVisible);
            Assert.Equal("Terraria", NetworkConfigToml.Read(main.SelectedProfileForTest.ConfigToml).NetworkName);
            Assert.Contains(main.GetVisualDescendants().OfType<TextBox>(), t => t.Text == "Terraria");
        }
        finally
        {
            main.Close();
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
