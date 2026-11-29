using System.Xml.Linq;
using EasyTierExt.HostCore.Configuration;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>Windows 启动时提权：决定逻辑、“免 UAC 启动”计划任务 XML 与路径匹配（纯函数，不调用 schtasks）。</summary>
public class ElevatedLaunchServiceTests
{
    [Theory]
    [InlineData(true, false, false, false, StartupElevation.Continue)]
    [InlineData(true, true, true, true, StartupElevation.Continue)]
    [InlineData(false, false, false, true, StartupElevation.RunTask)]   // 已登记计划任务：不弹 UAC
    [InlineData(false, false, false, false, StartupElevation.RunAs)]    // 第一次：弹一次 UAC
    [InlineData(false, false, true, true, StartupElevation.RunAs)]      // 带其他参数：计划任务传不了参数
    [InlineData(false, true, false, true, StartupElevation.Fail)]       // 重启过仍不是管理员：不再循环
    public void Decide(bool elevated, bool relaunched, bool otherArgs, bool taskMatches, StartupElevation expected) =>
        Assert.Equal(expected, ElevatedLaunchService.Decide(elevated, relaunched, otherArgs, taskMatches));

    [Fact]
    public void TaskXml_RunsOnDemandWithHighestPrivileges_AndRoundTripsCommand()
    {
        const string exe = @"C:\Program Files\EasyTier & Co\EasyTierClient.exe";
        string xml = ElevatedLaunchService.BuildTaskXml(exe, @"PC\用户");
        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Null(doc.Root!.Element(ns + "Triggers")); // 只按需运行，不随登录启动（开机自启是另一个任务）
        Assert.Equal("HighestAvailable", doc.Descendants(ns + "RunLevel").Single().Value);
        Assert.Equal("InteractiveToken", doc.Descendants(ns + "LogonType").Single().Value);
        Assert.Equal(ElevatedLaunchService.ElevatedLaunchArg, doc.Descendants(ns + "Arguments").Single().Value);
        Assert.Equal(exe, doc.Descendants(ns + "Command").Single().Value);

        Assert.Equal(exe, ElevatedLaunchService.ParseTaskCommand(xml));
        Assert.True(ElevatedLaunchService.CommandMatches(ElevatedLaunchService.ParseTaskCommand(xml), exe.ToUpperInvariant()));
        Assert.False(ElevatedLaunchService.CommandMatches(ElevatedLaunchService.ParseTaskCommand(xml), @"D:\Other\EasyTierClient.exe"));
        Assert.Equal(@"C:\a b\x.exe", ElevatedLaunchService.ParseTaskCommand("<Command>\"C:\\a b\\x.exe\"</Command>"));
        Assert.Null(ElevatedLaunchService.ParseTaskCommand(null));
        Assert.Null(ElevatedLaunchService.ParseTaskCommand("<Task />"));
        Assert.False(ElevatedLaunchService.CommandMatches(null, exe));
    }

    [Fact]
    public void Manifest_IsAsInvoker_SoTheAppElevatesItselfAtStartup()
    {
        var manifest = File.ReadAllText(Path.Combine(SecurityHardeningTests.FindRepoRoot(), "src", "EasyTierExt.App", "app.manifest"));
        Assert.Contains("level=\"asInvoker\"", manifest);
        Assert.DoesNotContain("level=\"requireAdministrator\"", manifest);
    }
}
