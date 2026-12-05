using System.IO.Compression;
using System.Text;
using EasyTierExt.HostCore.Configuration;
using RemoteEasyTier.Model;
using RemoteEasyTier.Remote;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>远程 EasyTier 插件：shell 命令拼装、输出解析、发布包选择与默认配置（纯函数）。</summary>
public sealed class RemoteEasyTierCommandTests
{
    [Theory]
    [InlineData("abc", "'abc'")]
    [InlineData("it's", "'it'\\''s'")]
    [InlineData("$(rm -rf /)", "'$(rm -rf /)'")]
    [InlineData("", "''")]
    public void Quote_WrapsInSingleQuotes(string input, string expected) => Assert.Equal(expected, RemoteCommands.Quote(input));

    [Fact]
    public void Wrap_ChoosesPrivilegeAndKeepsPasswordOutOfCommandLine()
    {
        var (plain, plainIn) = RemoteCommands.Wrap("echo hi", privileged: false, PrivilegeMode.SudoPassword, "pw");
        Assert.Equal("sh -c 'echo hi'", plain);
        Assert.Null(plainIn);

        var (root, rootIn) = RemoteCommands.Wrap("echo hi", privileged: true, PrivilegeMode.Root, null);
        Assert.Equal("sh -c 'echo hi'", root);
        Assert.Null(rootIn);

        var (nopw, nopwIn) = RemoteCommands.Wrap("echo hi", privileged: true, PrivilegeMode.SudoNoPassword, null);
        Assert.Equal("sudo -n sh -c 'echo hi'", nopw);
        Assert.Null(nopwIn);

        var (sudo, sudoIn) = RemoteCommands.Wrap("echo hi", privileged: true, PrivilegeMode.SudoPassword, "p@ss'word");
        Assert.Equal("sudo -k -S -p '' sh -c 'echo hi'", sudo);
        Assert.Equal("p@ss'word\n", sudoIn);
        Assert.DoesNotContain("p@ss", sudo);
    }

    [Theory]
    [InlineData("default", true)]
    [InlineData("hk-01.prod_net", true)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("../etc/passwd", false)]
    [InlineData("a b", false)]
    [InlineData("a;rm", false)]
    [InlineData("名称", false)]
    public void ConfigName_IsRestricted(string name, bool valid)
    {
        Assert.Equal(valid, RemoteCommands.IsValidConfigName(name));
        if (!valid) Assert.Throws<ArgumentException>(() => RemoteCommands.ConfigPath(name));
    }

    [Fact]
    public void Paths_FollowOfficialInstallScript()
    {
        Assert.Equal("/opt/easytier/config/default.conf", RemoteCommands.ConfigPath("default"));
        Assert.Equal("easytier@default", RemoteCommands.UnitName("default"));
        Assert.Contains("ExecStart=/opt/easytier/easytier-core -c /opt/easytier/config/%i.conf", RemoteCommands.UnitFile);
        Assert.Contains("Restart=always", RemoteCommands.UnitFile);
    }

    [Fact]
    public void ParseProbe_ReadsAllFields()
    {
        var probe = RemoteCommands.ParseProbe(
            "uid=1000\narch=armv7l\r\nhostname=vps-1\nos=Debian GNU/Linux 12 (bookworm)\ninit=systemd\narmhf=1\n" +
            "version=easytier-core 2.4.5-1a2b3c4\nunit=1\nactive=active\nenabled=enabled\nsudo=password\n");
        Assert.False(probe.IsRoot);
        Assert.Equal("armv7l", probe.Machine);
        Assert.True(probe.ArmHardFloat);
        Assert.Equal("vps-1", probe.Hostname);
        Assert.Equal("Debian GNU/Linux 12 (bookworm)", probe.Os);
        Assert.True(probe.IsSystemd);
        Assert.Equal("2.4.5-1a2b3c4", probe.CoreVersion);
        Assert.True(probe.HasUnit);
        Assert.True(probe.IsRunning);
        Assert.True(probe.IsAutoStart);
        Assert.Equal(PrivilegeMode.SudoPassword, RemoteCommands.ChoosePrivilege(probe));

        var bare = RemoteCommands.ParseProbe("uid=0\narch=x86_64\ninit=openrc\nactive=inactive\n");
        Assert.True(bare.IsRoot);
        Assert.Null(bare.CoreVersion);
        Assert.False(bare.IsSystemd);
        Assert.False(bare.IsRunning);
        Assert.Equal(PrivilegeMode.Root, RemoteCommands.ChoosePrivilege(bare));
        Assert.Null(RemoteCommands.ChoosePrivilege(RemoteCommands.ParseProbe("uid=1000\n")));
    }

    [Theory]
    [InlineData("easytier-core 2.4.5-1a2b3c4", "2.4.5-1a2b3c4")]
    [InlineData("easytier-core 2.3.2", "2.3.2")]
    [InlineData("weird", "weird")]
    [InlineData("", "未知版本")]
    public void ParseVersion(string line, string expected) => Assert.Equal(expected, RemoteCommands.ParseVersion(line));

    [Fact]
    public void Scripts_QuoteEveryVariablePart()
    {
        var write = RemoteCommands.WriteConfigScript("default", "/tmp/etx-upload.AbC123");
        Assert.Contains("'/tmp/etx-upload.AbC123'", write);
        Assert.Contains("install -m 600 '/tmp/etx-upload.AbC123' '/opt/easytier/config/default.conf'", write);
        Assert.Contains("--check-config", write);
        Assert.Contains($"exit {RemoteCommands.ExitBadConfig}", write);

        var install = RemoteCommands.InstallCoreScript("/tmp/etx-upload.a", "/tmp/etx-upload.b");
        Assert.Contains("install -m 755 '/tmp/etx-upload.a' /opt/easytier/easytier-core.new", install);
        Assert.Contains("mv -f /opt/easytier/easytier-cli.new /opt/easytier/easytier-cli", install);
        // 已有的模板服务不覆盖；heredoc 结束标记独占一行
        Assert.Contains("if [ ! -f /etc/systemd/system/easytier@.service ]; then", install);
        Assert.Contains("\nETX_UNIT\n", install.Replace("\r\n", "\n"));
        Assert.Contains("\n[Unit]\n", install.Replace("\r\n", "\n"));

        Assert.Equal("systemctl enable -q 'easytier@default' || true; systemctl restart 'easytier@default'", RemoteCommands.ServiceScript("default", "restart"));
        Assert.Equal("systemctl enable --now 'easytier@default'", RemoteCommands.ServiceScript("default", "start"));
        Assert.Equal("systemctl stop 'easytier@default'", RemoteCommands.ServiceScript("default", "stop"));
        Assert.Throws<ArgumentException>(() => RemoteCommands.ServiceScript("default", "mask"));
        Assert.Contains("journalctl -u 'easytier@hk'", RemoteCommands.LogsScript("hk"));
        Assert.Contains("'/opt/easytier/config/hk.conf'", RemoteCommands.ReadConfigScript("hk"));
        Assert.Contains("-p '127.0.0.1:15999' -o json node info", RemoteCommands.NodeStatusScript(15999));
    }

    /// <summary>所有生成的脚本都能被 sh 解析（本机有 sh 时检查：Linux / macOS，或 Windows 上的 Git Bash）。</summary>
    [Fact]
    public void Scripts_AreValidShellSyntax()
    {
        var scripts = new Dictionary<string, string>
        {
            ["probe"] = RemoteCommands.ProbeScript("default"),
            ["read"] = RemoteCommands.ReadConfigScript("default"),
            ["upload"] = RemoteCommands.UploadScript,
            ["write"] = RemoteCommands.WriteConfigScript("default", "/tmp/etx-upload.x"),
            ["install"] = RemoteCommands.InstallCoreScript("/tmp/etx-upload.a", "/tmp/etx-upload.b"),
            ["service"] = RemoteCommands.ServiceScript("default", "enable"),
            ["logs"] = RemoteCommands.LogsScript("default"),
            ["node"] = RemoteCommands.NodeStatusScript(15888)
        };
        foreach (var (name, lf) in scripts)
        foreach (var script in new[] { lf, lf.Replace("\n", "\r\n") })
        {
            // 在 Windows 上检出（core.autocrlf）编译时原始字符串的换行是 CRLF：发出的命令里不能有 CR
            var (command, _) = RemoteCommands.Wrap(script, privileged: true, PrivilegeMode.SudoPassword, "pw");
            Assert.StartsWith("sudo -k -S -p '' sh -c '", command);
            Assert.DoesNotContain('\r', command);
            // 经 Wrap 包装后整条命令由登录 shell 解析：检查外层引号与发出的内层脚本两层
            if (RunSh("-c", $"set -- {command}; sh -n -c \"$8\"") is { } inner) Assert.True(inner.Exit == 0, $"{name}: {inner.Error}");
            if (RunSh("-c", $"set -- {command}; [ \"$1\" = sudo ] && [ \"$7\" = -c ] && [ $# -eq 8 ]") is { } outer)
                Assert.True(outer.Exit == 0, $"{name}: 外层参数拆分不对 {outer.Error}");
        }
    }

    private static (int Exit, string Error)? RunSh(params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("sh") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = System.Diagnostics.Process.Start(psi)!;
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            return (p.ExitCode, err);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null; // 没有 sh
        }
    }

    [Fact]
    public void ParseNodeStatus_CountsRemotePeers()
    {
        var output = """{"ipv4_addr":"10.126.126.1/24","hostname":"vps-1"}""" + "\n" + RemoteCommands.NodeSeparator + "\n" +
            """[{"id":"1","cost":"Local"},{"id":"2","cost":"p2p"},{"id":"3","cost":"relay(2)"}]""";
        var status = RemoteCommands.ParseNodeStatus(output);
        Assert.Equal(new RemoteNodeStatus("10.126.126.1/24", "vps-1", 2), status);
        Assert.Null(RemoteCommands.ParseNodeStatus("not json\n" + RemoteCommands.NodeSeparator));
        Assert.Null(RemoteCommands.ParseNodeStatus(""));
    }

    [Fact]
    public void DefaultToml_IsValidAndUsesFixedRpcPort()
    {
        var toml = RemoteCommands.DefaultToml("hk");
        var form = NetworkConfigToml.Read(toml); // 主程序表单能解析
        Assert.True(form.Dhcp);
        Assert.Equal(NetworkFormValues.ProtocolQuic, form.Protocol);
        Assert.Contains("instance_name = \"hk\"", toml);
        Assert.Equal(new List<string> { "tcp://0.0.0.0:11010", "udp://0.0.0.0:11010", "wg://0.0.0.0:11011", "ws://0.0.0.0:11011/", "wss://0.0.0.0:11012/" },
            AdvancedNetworkConfig.GetList(toml, "listeners"));
        Assert.Equal(RemoteCommands.DefaultRpcPort, RemoteCommands.RpcPort(toml));
    }

    [Theory]
    [InlineData("rpc_portal = \"127.0.0.1:15999\"\n", 15999)]
    [InlineData("rpc_portal = \"0.0.0.0:0\"\n", null)]
    [InlineData("rpc_portal = '15777'\n", 15777)]
    [InlineData("hostname = \"a\"\n", RemoteCommands.DefaultRpcPort)]
    [InlineData("[flags]\nrpc_portal = \"127.0.0.1:1\"\n", RemoteCommands.DefaultRpcPort)]
    public void RpcPort_ReadsTopLevelOnly(string toml, int? expected) => Assert.Equal(expected, RemoteCommands.RpcPort(toml));

    [Theory]
    [InlineData("x86_64", false, "x86_64")]
    [InlineData("amd64", false, "x86_64")]
    [InlineData("aarch64", false, "aarch64")]
    [InlineData("armv8l", false, "aarch64")]
    [InlineData("armv7l", false, "armv7")]
    [InlineData("armv7l", true, "armv7hf")]
    [InlineData("armv6l", true, "armhf")]
    [InlineData("armv5tel", false, "arm")]
    [InlineData("mips", false, "mips")]
    [InlineData("mipsel", false, "mipsel")]
    [InlineData("ppc64le", false, "ppc64le")]
    [InlineData("riscv64", false, null)]
    public void MapArch_MatchesInstallScript(string machine, bool hardFloat, string? expected) =>
        Assert.Equal(expected, CoreRelease.MapArch(machine, hardFloat));

    [Fact]
    public void ReleaseNamesAndVersions()
    {
        Assert.Equal("easytier-linux-x86_64-v2.4.5.zip", CoreRelease.AssetName("x86_64", "v2.4.5"));
        Assert.Equal("https://github.com/EasyTier/EasyTier/releases/download/v2.4.5/easytier-linux-aarch64-v2.4.5.zip",
            CoreRelease.DownloadUrl("aarch64", "v2.4.5"));
        Assert.True(CoreRelease.IsSameVersion("2.4.5-1a2b3c4", "v2.4.5"));
        Assert.True(CoreRelease.IsSameVersion("2.4.5", "v2.4.5"));
        Assert.False(CoreRelease.IsSameVersion("2.4.50", "v2.4.5"));
        Assert.False(CoreRelease.IsSameVersion(null, "v2.4.5"));
        Assert.Equal("v2.4.5", CoreRelease.TagFromLocation("https://github.com/EasyTier/EasyTier/releases/tag/v2.4.5"));
        Assert.Null(CoreRelease.TagFromLocation("https://github.com/login"));
    }

    [Fact]
    public void Extract_FindsBinariesInsideArchFolder()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string content)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(content);
            }
            Add("easytier-linux-x86_64/easytier-core", "CORE");
            Add("easytier-linux-x86_64/easytier-cli", "CLI");
            Add("easytier-linux-x86_64/easytier-web", "WEB");
        }
        ms.Position = 0;
        var (core, cli) = CoreRelease.Extract(ms);
        Assert.Equal("CORE", Encoding.UTF8.GetString(core));
        Assert.Equal("CLI", Encoding.UTF8.GetString(cli));
    }

    [Fact]
    public void Secrets_RoundTripAndAreNotPlainText()
    {
        var stored = SecretProtector.Protect("s3cret!");
        Assert.NotNull(stored);
        Assert.DoesNotContain("s3cret", stored);
        Assert.Equal("s3cret!", SecretProtector.Unprotect(stored));
        Assert.Null(SecretProtector.Protect(""));
        Assert.Null(SecretProtector.Unprotect("garbage"));
    }

    [Fact]
    public void ServerProfile_Validate()
    {
        var p = new ServerProfile { Host = "1.2.3.4", User = "root", Password = SecretProtector.Protect("x") };
        Assert.Null(p.Validate());
        Assert.NotNull(new ServerProfile { Host = "", Password = SecretProtector.Protect("x") }.Validate());
        Assert.NotNull(new ServerProfile { Host = "h", Port = 70000, Password = SecretProtector.Protect("x") }.Validate());
        Assert.NotNull(new ServerProfile { Host = "h" }.Validate()); // 缺密码
        Assert.NotNull(new ServerProfile { Host = "h", Auth = ServerProfile.AuthKey }.Validate()); // 缺私钥
        Assert.NotNull(new ServerProfile { Host = "h", Password = SecretProtector.Protect("x"), ConfigName = "../x" }.Validate());
        Assert.Equal("root@h:2222", new ServerProfile { Host = "h", Port = 2222 }.Address);
    }
}
