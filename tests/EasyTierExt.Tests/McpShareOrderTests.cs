using Xunit;

namespace EasyTierExt.Tests;

public sealed class McpShareOrderTests
{
    [Fact]
    public void ShellFirst_PutsShellOnTop_KeepsOthersInOrder()
    {
        string[] services = ["blender", "comsol", "shell", "git", "dotnet"];
        var ordered = McpShare.McpShareApp.ShellFirst(services, s => s == "shell").ToArray();
        Assert.Equal(["shell", "blender", "comsol", "git", "dotnet"], ordered);
    }

    [Fact]
    public void ShellFirst_NoShell_Unchanged()
    {
        string[] services = ["b", "a", "c"];
        Assert.Equal(services, McpShare.McpShareApp.ShellFirst(services, s => s == "shell").ToArray());
    }

    [Fact]
    public void OrderDeviceServices_OrdersShellThenHttpThenStdioThenCli_Alphabetically()
    {
        (string Kind, string Name)[] services =
        [
            ("cli", "node"),
            ("stdio", "zebra"),
            ("http", "zeta"),
            ("cli", "git"),
            ("shell", "Full Shell Access"),
            ("stdio", "alpha"),
            ("http", "alpha")
        ];
        var ordered = McpShare.McpShareApp.OrderDeviceServices(services, s => s.Kind, s => s.Name)
            .Select(s => $"{s.Kind}:{s.Name}")
            .ToArray();
        Assert.Equal(
            ["shell:Full Shell Access", "http:alpha", "http:zeta", "stdio:alpha", "stdio:zebra", "cli:git", "cli:node"],
            ordered);
    }

    [Theory]
    [InlineData("http", "H")]
    [InlineData("HTTP", "H")]
    [InlineData("stdio", "S")]
    [InlineData("cli", "C")]
    [InlineData("shell", null)]
    [InlineData("", null)]
    public void DotTextForKind_ReturnsExpectedLetter(string kind, string? expected) =>
        Assert.Equal(expected, McpShare.McpShareApp.DotTextForKind(kind));

    [Fact]
    public void DeviceColors_AreDistinctBetweenSelfAndRemoteDevices()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { McpShare.McpShareApp.SelfDeviceColor };
        for (int i = 0; i < McpShare.McpShareApp.RemoteDeviceColors.Length; i++)
        {
            Assert.True(seen.Add(McpShare.McpShareApp.DeviceColorForIndex(i)));
        }
    }

    [Fact]
    public void McpClient_Describe_TranslatesCancellationAndTimeout()
    {
        var canceled = McpShare.Mcp.McpClient.Describe(new TaskCanceledException("A task was canceled."));
        var timedOut = McpShare.Mcp.McpClient.Describe(new TimeoutException("timed out"));
        Assert.DoesNotContain("task was canceled", canceled, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(timedOut, canceled);
    }
}

public sealed class McpSharePortRangeTests
{
    [Theory]
    [InlineData("65001-65535", 65001, 65535)]
    [InlineData(" 65001 – 65100 ", 65001, 65100)]
    [InlineData("65001~65002", 65001, 65002)]
    [InlineData("65001 65002", 65001, 65002)]
    public void ParsePortRange_Accepts(string text, int start, int end) =>
        Assert.Equal((start, end), McpShare.McpShareApp.ParsePortRange(text));

    [Theory]
    [InlineData("")]
    [InlineData("65001")]
    [InlineData("a-b")]
    [InlineData("1-2-3")]
    public void ParsePortRange_Rejects(string text) => Assert.Null(McpShare.McpShareApp.ParsePortRange(text));
}
