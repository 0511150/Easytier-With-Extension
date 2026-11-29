using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using EasyTierExt.Contracts.Ipc;
using Xunit;

namespace EasyTierExt.Tests;

public class AvaloniaHeadlessSmokeTests
{
    [AvaloniaFact]
    public void HeadlessPlatform_LaysOutWindowContent()
    {
        var text = new TextBlock { Text = "EasyTier 中文" };
        var window = new Window { Width = 400, Height = 200, Content = text };
        window.Show();

        Assert.True(text.Bounds.Width > 0);
        window.Close();
    }

    [Fact]
    public void PipeEndpoint_RoundTripsWindowsStyleArgument()
    {
        var arg = PipeEndpoint.ToArgument("easytier_ext_ipc_42");
        Assert.Equal(@"\\.\pipe\easytier_ext_ipc_42", arg);
        Assert.Equal("easytier_ext_ipc_42", PipeEndpoint.NormalizeName(arg));
        Assert.Equal("easytier_ext_ipc_42", PipeEndpoint.NormalizeName("easytier_ext_ipc_42"));
    }
}
