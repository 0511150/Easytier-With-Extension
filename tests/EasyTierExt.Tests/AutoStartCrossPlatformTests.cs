using System.Xml;
using System.Xml.Linq;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Platform;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>Linux（XDG Autostart）与 macOS（LaunchAgent）的开机自启：纯函数与临时目录中的读写，Windows 上同样可测。</summary>
public class AutoStartCrossPlatformTests
{
    [Fact]
    public void BuildDesktopEntry_HasRequiredKeys_AndPlainPathIsUnquoted()
    {
        var entry = AutoStartService.BuildDesktopEntry("/opt/easytier/EasyTierClient");
        Assert.StartsWith("[Desktop Entry]\n", entry);

        var keys = LinuxAutoStart.ReadDesktopEntryKeys(entry);
        Assert.Equal("Application", keys["Type"]);
        Assert.Equal("EasyTier with Extension", keys["Name"]);
        Assert.Equal("/opt/easytier/EasyTierClient --autostart", keys["Exec"]);
        Assert.Equal("/opt/easytier", keys["Path"]);
        Assert.Equal("true", keys["X-GNOME-Autostart-enabled"]);
        Assert.Equal("false", keys["Terminal"]);
    }

    [Fact]
    public void BuildDesktopEntry_EscapesSpacesQuotesBackslashesAndPercent_PerDesktopEntrySpec()
    {
        const string exe = "/home/u/My Apps/\"q\"/b\\s/100%/$H/EasyTierClient";
        var keys = LinuxAutoStart.ReadDesktopEntryKeys(AutoStartService.BuildDesktopEntry(exe));

        // 加引号；引号内 " $ \ 前加反斜杠；% 写作 %%；再按 string 值规则把每个反斜杠写成 \\
        Assert.Equal(@"""/home/u/My Apps/\\""q\\""/b\\\\s/100%%/\\$H/EasyTierClient"" --autostart", keys["Exec"]);
        Assert.Equal([exe, AutoStartService.AutoStartArg], LinuxAutoStart.ParseExec(keys["Exec"]));
    }

    [Theory]
    [InlineData("/opt/et/EasyTierClient")]
    [InlineData("/home/张三/应用/EasyTierClient")]
    [InlineData("/tmp/a b\tc/EasyTierClient")]
    [InlineData("/tmp/`x`;&|<>~*?#()'/EasyTierClient")]
    [InlineData("/tmp/%f %%u/EasyTierClient")]
    [InlineData("/tmp/new\nline/EasyTierClient")]
    public void DesktopEntryExec_RoundTrips(string exe)
    {
        var keys = LinuxAutoStart.ReadDesktopEntryKeys(LinuxAutoStart.BuildDesktopEntry(exe));
        Assert.DoesNotContain('\n', keys["Exec"]);
        Assert.Equal([exe, "--autostart"], LinuxAutoStart.ParseExec(keys["Exec"]));
    }

    [Fact]
    public void LinuxAutoStart_EnableQueryDisable_InTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_xdg_autostart_{Guid.NewGuid():N}", "autostart");
        const string exe = "/opt/easytier with ext/EasyTierClient";
        try
        {
            Assert.False(AutoStartService.IsEnabledFor(HostOs.Linux, exe, dir));

            AutoStartService.SetEnabledFor(HostOs.Linux, true, exe, dir);
            var path = Path.Combine(dir, AutoStartService.DesktopEntryFileName);
            Assert.Equal("easytier-with-extension.desktop", Path.GetFileName(path));
            Assert.True(File.Exists(path));
            Assert.True(AutoStartService.IsEnabledFor(HostOs.Linux, exe, dir));

            // 指向其他可执行文件（如程序被移动过）时视为未启用
            Assert.False(AutoStartService.IsEnabledFor(HostOs.Linux, "/opt/other/EasyTierClient", dir));

            // 用户在 GNOME「启动应用程序」里关掉，或写了 Hidden=true
            var content = File.ReadAllText(path);
            File.WriteAllText(path, content.Replace("X-GNOME-Autostart-enabled=true", "X-GNOME-Autostart-enabled=false"));
            Assert.False(AutoStartService.IsEnabledFor(HostOs.Linux, exe, dir));
            File.WriteAllText(path, content + "Hidden=true\n");
            Assert.False(AutoStartService.IsEnabledFor(HostOs.Linux, exe, dir));

            // 重新启用会覆盖
            AutoStartService.SetEnabledFor(HostOs.Linux, true, exe, dir);
            Assert.True(AutoStartService.IsEnabledFor(HostOs.Linux, exe, dir));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                    File.GetUnixFileMode(path));
            }

            AutoStartService.SetEnabledFor(HostOs.Linux, false, exe, dir);
            Assert.False(File.Exists(path));
            Assert.False(AutoStartService.IsEnabledFor(HostOs.Linux, exe, dir));
            AutoStartService.SetEnabledFor(HostOs.Linux, false, exe, dir); // 再次关闭不报错
            Assert.Empty(Directory.GetFiles(dir)); // 原子写入没有残留临时文件
        }
        finally
        {
            var root = Path.GetDirectoryName(dir)!;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void BuildLaunchAgentPlist_IsValidXml_WithEscapedProgramArguments()
    {
        const string exe = "/Applications/EasyTier & <Ext> \"q\" 'a'.app/Contents/MacOS/EasyTierClient";
        var xml = AutoStartService.BuildLaunchAgentPlist(exe);
        Assert.Contains("<!DOCTYPE plist", xml);

        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        var doc = XDocument.Load(reader);
        var items = doc.Root!.Element("dict")!.Elements().ToList();

        XElement ValueOf(string key) => items[items.FindIndex(e => e.Name == "key" && e.Value == key) + 1];

        Assert.Equal("com.easytier.withextension.autostart", ValueOf("Label").Value);
        Assert.Equal(AutoStartService.LaunchAgentLabel, ValueOf("Label").Value);
        Assert.Equal([exe, "--autostart"], ValueOf("ProgramArguments").Elements("string").Select(e => e.Value));
        Assert.Equal("true", ValueOf("RunAtLoad").Name.LocalName);
        Assert.Equal("Interactive", ValueOf("ProcessType").Value);
        // 主程序退出时不让 launchd 结束同进程组的更新脚本
        Assert.Equal("true", ValueOf("AbandonProcessGroup").Name.LocalName);
        Assert.Equal("/Applications/EasyTier & <Ext> \"q\" 'a'.app/Contents/MacOS", ValueOf("WorkingDirectory").Value);

        var args = MacAutoStart.ReadProgramArguments(xml, out bool disabled);
        Assert.False(disabled);
        Assert.Equal([exe, "--autostart"], args);
    }

    [Fact]
    public void MacAutoStart_EnableQueryDisable_InTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"et_launchagents_{Guid.NewGuid():N}", "LaunchAgents");
        const string exe = "/Applications/EasyTier with Extension.app/Contents/MacOS/EasyTierClient";
        try
        {
            Assert.False(AutoStartService.IsEnabledFor(HostOs.MacOS, exe, dir));

            AutoStartService.SetEnabledFor(HostOs.MacOS, true, exe, dir);
            var path = Path.Combine(dir, "com.easytier.withextension.autostart.plist");
            Assert.True(File.Exists(path));
            Assert.True(AutoStartService.IsEnabledFor(HostOs.MacOS, exe, dir));
            Assert.False(AutoStartService.IsEnabledFor(HostOs.MacOS, "/Applications/Other.app/Contents/MacOS/EasyTierClient", dir));

            // 被 Disabled 键禁用、或文件损坏时视为未启用
            var content = File.ReadAllText(path);
            File.WriteAllText(path, content.Replace("<key>RunAtLoad</key>", "<key>Disabled</key>\n  <true/>\n  <key>RunAtLoad</key>"));
            Assert.False(AutoStartService.IsEnabledFor(HostOs.MacOS, exe, dir));
            File.WriteAllText(path, "<plist><dict>");
            Assert.False(AutoStartService.IsEnabledFor(HostOs.MacOS, exe, dir));

            AutoStartService.SetEnabledFor(HostOs.MacOS, true, exe, dir);
            Assert.True(AutoStartService.IsEnabledFor(HostOs.MacOS, exe, dir));

            AutoStartService.SetEnabledFor(HostOs.MacOS, false, exe, dir);
            Assert.False(File.Exists(path));
            Assert.False(AutoStartService.IsEnabledFor(HostOs.MacOS, exe, dir));
        }
        finally
        {
            var root = Path.GetDirectoryName(dir)!;
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void WindowsAutoStart_IsNotHandledByFileBasedApi()
    {
        Assert.Throws<PlatformNotSupportedException>(() => AutoStartService.IsEnabledFor(HostOs.Windows, @"C:\x\EasyTierClient.exe"));
        Assert.Throws<PlatformNotSupportedException>(() => AutoStartService.SetEnabledFor(HostOs.Windows, true, @"C:\x\EasyTierClient.exe"));
    }
}
