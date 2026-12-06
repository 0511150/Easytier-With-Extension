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
