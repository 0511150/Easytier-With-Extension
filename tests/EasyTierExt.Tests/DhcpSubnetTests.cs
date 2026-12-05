using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using EasyTierExt.App.Controls;
using EasyTierExt.HostCore.Configuration;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>DHCP 指定网段：<c>dhcp = "10.10.10.0/24"</c>（EasyTier 2.7.1 起）。</summary>
public class DhcpSubnetTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("10.10.10.x", "10.10.10.0/24")]
    [InlineData(" 10.10.10.* ", "10.10.10.0/24")]
    [InlineData("10.10.10", "10.10.10.0/24")]
    [InlineData("10.10.10.", "10.10.10.0/24")]
    [InlineData("10.10.10.0", "10.10.10.0/24")]
    [InlineData("10.10.10.5", "10.10.10.0/24")]
    [InlineData("10.10.x.x", "10.10.0.0/16")]
    [InlineData("10", "10.0.0.0/8")]
    [InlineData("10.10.10.77/24", "10.10.10.0/24")]
    [InlineData("10.10.10.77/28", "10.10.10.64/28")]
    [InlineData("10.10.10.0/31", null)]
    [InlineData("10.10.300.x", null)]
    [InlineData("10.x.10.x", null)]
    [InlineData("10.10.10.10.10", null)]
    [InlineData("abc", null)]
    public void NormalizeDhcpSubnet(string input, string? expected) =>
        Assert.Equal(expected, NetworkConfigToml.NormalizeDhcpSubnet(input));

    [Theory]
    [InlineData("10.10.10.0/24", "10.10.10.x")]
    [InlineData("10.10.0.0/16", "10.10.x.x")]
    [InlineData("10.0.0.0/8", "10.x.x.x")]
    [InlineData("10.10.10.64/28", "10.10.10.64/28")]
    [InlineData("10.10.", "10.10.x.x")]
    [InlineData("oops", "oops")]
    public void DisplayDhcpSubnet(string input, string expected) =>
        Assert.Equal(expected, NetworkConfigToml.DisplayDhcpSubnet(input));

    [Fact]
    public void Read_AcceptsSubnetString_AndBool()
    {
        var v = NetworkConfigToml.Read("dhcp = \"10.10.10.0/24\"\n");
        Assert.True(v.Dhcp);
        Assert.Equal("10.10.10.0/24", v.DhcpSubnet);
        Assert.True(NetworkConfigToml.HasDhcpSubnet("dhcp = \"10.10.10.0/24\"\n"));

        var b = NetworkConfigToml.Read("dhcp = true\n");
        Assert.True(b.Dhcp);
        Assert.Equal("", b.DhcpSubnet);
        Assert.False(NetworkConfigToml.HasDhcpSubnet("dhcp = true\n"));
    }

    [Fact]
    public void Apply_WritesSubnet_AndBackToTrue()
    {
        var baseToml = "dhcp = true\nipv4 = \"10.0.0.1/24\"\n";
        var withSubnet = NetworkConfigToml.Apply(baseToml, NetworkConfigToml.Read(baseToml) with { DhcpSubnet = "10.10.10.0/24" });
        Assert.Contains("dhcp = \"10.10.10.0/24\"", withSubnet);
        Assert.DoesNotContain("ipv4", withSubnet);

        var cleared = NetworkConfigToml.Apply(withSubnet, NetworkConfigToml.Read(withSubnet) with { DhcpSubnet = "" });
        Assert.Contains("dhcp = true", cleared);

        var toStatic = NetworkConfigToml.Apply(withSubnet, NetworkConfigToml.Read(withSubnet) with { Dhcp = false, StaticIpv4 = "10.10.10.8/24" });
        Assert.Contains("dhcp = false", toStatic);
        Assert.Contains("ipv4 = \"10.10.10.8/24\"", toStatic);
    }

    [Fact]
    public void WithoutDhcpSubnet_FallsBackToTrue_ForOldCores()
    {
        var toml = "instance_name = \"a\"\ndhcp = \"10.10.10.0/24\" # 注释\n";
        var fallback = NetworkConfigToml.WithoutDhcpSubnet(toml);
        Assert.Contains("dhcp = true", fallback);
        Assert.Contains("instance_name = \"a\"", fallback);
        Assert.Equal("dhcp = false\n", NetworkConfigToml.WithoutDhcpSubnet("dhcp = false\n"));
    }

    [Fact]
    public void Store_RejectsInvalidSubnet()
    {
        var profile = new NetworkProfile { NetworkId = "n1" };
        var ex = Assert.Throws<FormatException>(() => NetworkConfigToml.Store(profile, "dhcp = \"10.10.300.0/24\"\n"));
        Assert.Contains("DHCP 网段无效", ex.Message);
        NetworkConfigToml.Store(profile, "dhcp = \"10.10.10.0/24\"\n");
        Assert.Equal("dhcp", profile.Ipv4Mode);
    }

    [AvaloniaFact]
    public void GeneralForm_SubnetBox_ShowsShortForm_AndWritesCidr()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_dhcp_{Guid.NewGuid():N}");
        var main = NetworkAdvancedUiTests.OpenConfigPage(dir, NetworkAdvancedUiTests.SampleToml.Replace("dhcp = true", "dhcp = \"10.10.10.0/24\""));
        try
        {
            var box = main.GetVisualDescendants().OfType<TextBox>().Single(t => Equals(t.Tag, NetworkConfigForms.DhcpSubnetBoxTag));
            Assert.True(box.IsVisible);
            Assert.Equal("10.10.10.x", box.Text);
            if (AvaloniaTestApp.ShotDirectory is { } shots)
            {
                Directory.CreateDirectory(shots);
                main.CaptureRenderedFrame()?.Save(Path.Combine(shots, "dhcp-subnet.png"));
            }

            box.Text = "192.168.66.x";
            NetworkAdvancedUiTests.Pump(main);
            var save = main.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "保存配置");
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 20 && !main.SelectedProfileForTest.ConfigToml.Contains("192.168.66.0/24"); i++) { NetworkAdvancedUiTests.Pump(main); Thread.Sleep(20); }
            Assert.Contains("dhcp = \"192.168.66.0/24\"", main.SelectedProfileForTest.ConfigToml);

            // 切到静态地址时网段框隐藏
            var mode = main.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Items.OfType<ComboBoxItem>().Any(i => i.Content as string == "DHCP 自动获取"));
            mode.SelectedIndex = 1;
            NetworkAdvancedUiTests.Pump(main);
            Assert.False(box.IsVisible);
        }
        finally
        {
            main.Close();
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
