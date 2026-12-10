using System.Text;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using RemoteEasyTier;
using RemoteEasyTier.Model;
using RemoteEasyTier.Remote;
using RemoteEasyTier.Ssh;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 模拟一台 Linux 服务器：按命令内容应答探测、读写配置、上传、安装、systemctl、journalctl 与 easytier-cli，
/// 记录每条命令与写入的标准输入。
/// </summary>
internal sealed class FakeServer : IRemoteShell
{
    public bool Root { get; set; }
    public string Sudo { get; set; } = "password";
    public string SudoPassword { get; set; } = "pw";
    public string Machine { get; set; } = "x86_64";
    public string? CoreVersion { get; set; } = "2.4.5-1a2b3c4";
    public string Active { get; set; } = "active";
    public string Enabled { get; set; } = "enabled";
    public string? Config { get; set; } = "instance_name = \"default\"\ndhcp = true\n\n[network_identity]\nnetwork_name = \"office\"\nnetwork_secret = \"s\"\n";
    public string? CheckConfigError { get; set; }
    public List<(string Command, byte[]? Stdin)> Log { get; } = [];
    public Dictionary<string, byte[]> Uploads { get; } = new();
    public bool Disposed { get; private set; }
    private int _uploadSeq;

    public Task<RemoteResult> RunAsync(string command, byte[]? stdin = null, CancellationToken ct = default)
    {
        lock (Log) Log.Add((command, stdin));
        return Task.FromResult(Handle(command, stdin));
    }

    private static RemoteResult Ok(string stdout = "") => new(0, stdout, string.Empty);

    private RemoteResult Handle(string command, byte[]? stdin)
    {
        bool privileged = command.StartsWith("sudo ", StringComparison.Ordinal);
        if (privileged && !Root)
        {
            if (command.StartsWith("sudo -k -S", StringComparison.Ordinal))
            {
                var pw = stdin is null ? string.Empty : Encoding.UTF8.GetString(stdin).TrimEnd('\n');
                if (pw != SudoPassword) return new RemoteResult(1, string.Empty, "Sorry, try again.\nsudo: 1 incorrect password attempt");
            }
            else if (Sudo != "nopasswd")
            {
                return new RemoteResult(1, string.Empty, "sudo: a password is required");
            }
        }
        else if (!privileged && !Root && (command.Contains("systemctl enable --now") || command.Contains("install -m")))
        {
            return new RemoteResult(1, string.Empty, "Permission denied");
        }

        if (command.Contains("uid=$(id -u)"))
        {
            var sb = new StringBuilder();
            sb.Append($"uid={(Root ? 0 : 1000)}\narch={Machine}\nhostname=vps-1\nos=Ubuntu 24.04 LTS\ninit=systemd\n");
            if (CoreVersion is not null) sb.Append($"version=easytier-core {CoreVersion}\nunit=1\n");
            sb.Append($"active={Active}\nenabled={Enabled}\n");
            if (!Root) sb.Append($"sudo={Sudo}\n");
            return Ok(sb.ToString());
        }
        if (command.Contains("mktemp"))
        {
            var path = $"/tmp/etx-upload.F{++_uploadSeq}";
            Uploads[path] = stdin ?? [];
            return Ok(path + "\n");
        }
        if (command.Contains("--check-config") || command.Contains("install -m 600"))
        {
            if (CheckConfigError is not null && CoreVersion is not null) return new RemoteResult(RemoteCommands.ExitBadConfig, string.Empty, CheckConfigError);
            var tmp = Uploads.Keys.Last(k => command.Contains(k));
            Config = Encoding.UTF8.GetString(Uploads[tmp]);
            return Ok();
        }
        if (command.Contains("install -m 755"))
        {
            CoreVersion = "2.4.6-ffffff";
            return Ok("easytier-core " + CoreVersion + "\n");
        }
        if (command.Contains("/opt/easytier/config/") && command.Contains("cat "))
        {
            return Config is null ? new RemoteResult(RemoteCommands.ExitNoConfig, string.Empty, string.Empty) : Ok(Config);
        }
        if (command.Contains("journalctl")) return Ok("2026-12-05T10:00:00 vps-1 easytier-core[1]: started\n");
        if (command.Contains("easytier-cli"))
        {
            return Ok("{\"ipv4_addr\":\"10.126.126.1/24\",\"hostname\":\"vps-1\"}\n" + RemoteCommands.NodeSeparator + "\n[{\"cost\":\"Local\"},{\"cost\":\"p2p\"}]");
        }
        if (command.Contains("systemctl enable --now "))
        {
            Active = "active";
            Enabled = "enabled";
            return Ok();
        }
        if (command.Contains("systemctl enable -q ") && command.Contains("systemctl restart "))
        {
            Active = "active";
            Enabled = "enabled";
            return Ok();
        }
        foreach (var verb in new[] { "start", "stop", "restart", "enable", "disable" })
        {
            if (command.Contains($"systemctl {verb} "))
            {
                switch (verb)
                {
                    case "start" or "restart": Active = "active"; break;
                    case "stop": Active = "inactive"; break;
                    case "enable": Enabled = "enabled"; break;
                    case "disable": Enabled = "disabled"; break;
                }
                return Ok();
            }
        }
        return new RemoteResult(127, string.Empty, "unexpected command: " + command);
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeHostPort : IHostPort
{
    public HashSet<string> Features { get; } = [.. UiFeatures.All];
    public List<UiPageSchema> Schemas { get; } = [];
    public Dictionary<string, object?> Values { get; } = new();
    public List<(string Text, string Severity)> Notices { get; } = [];
    public bool HasUiFeature(string feature) => Features.Contains(feature);
    public bool CanPickFiles => true;
    public string? PickResult { get; set; }

    public Task SetSchemaAsync(UiPageSchema schema)
    {
        lock (Schemas) Schemas.Add(schema);
        return Task.CompletedTask;
    }

    public Task UpdateValuesAsync(IReadOnlyDictionary<string, object?> values)
    {
        lock (Values) foreach (var (k, v) in values) Values[k] = v;
        return Task.CompletedTask;
    }

    public Task NotifyAsync(string text, string severity)
    {
        lock (Notices) Notices.Add((text, severity));
        return Task.CompletedTask;
    }

    public Task<string?> PickFileAsync(string title) => Task.FromResult(PickResult);
}

internal sealed class FakeConnector(FakeServer server, string fingerprint = "AAAAfingerprint") : IShellConnector
{
    public List<SshTarget> Targets { get; } = [];
    public string Fingerprint { get; set; } = fingerprint;

    public Task<(IRemoteShell Shell, string Fingerprint, bool KnownHostsMatch)> ConnectAsync(SshTarget target, CancellationToken ct)
    {
        Targets.Add(target);
        if (target.TrustedFingerprint is { } trusted && trusted != Fingerprint) throw new HostKeyMismatchException(Fingerprint);
        return Task.FromResult<(IRemoteShell, string, bool)>((server, Fingerprint, false));
    }
}

internal sealed class FakeReleases : IReleaseSource
{
    public List<string> Requested { get; } = [];
    public Task<string> GetLatestTagAsync(CancellationToken ct) => Task.FromResult("v2.4.6");

    public Task<(byte[] Core, byte[] Cli)> GetBinariesAsync(string arch, string tag, IProgress<double>? progress, CancellationToken ct)
    {
        Requested.Add($"{arch}/{tag}");
        progress?.Report(100);
        return Task.FromResult((Encoding.UTF8.GetBytes("CORE-BIN"), Encoding.UTF8.GetBytes("CLI-BIN")));
    }
}

/// <summary>插件逻辑：用假服务器验证连接、提权、读写配置、安装核心与服务操作所发出的命令。</summary>
public sealed class RemoteEasyTierAppTests
{
    private static ServerProfile Server(string auth = ServerProfile.AuthPassword) => new()
    {
        Id = "s1", Name = "香港", Host = "203.0.113.5", User = "ubuntu", Auth = auth,
        Password = auth == ServerProfile.AuthPassword ? SecretProtector.Protect("pw") : null,
        KeyPath = auth == ServerProfile.AuthKey ? "/keys/id" : null
    };

    private static (RemoteApp App, FakeServer Server, FakeHostPort Host, FakeConnector Connector, FakeReleases Releases) Create(ServerProfile? profile = null)
    {
        var server = new FakeServer();
        var host = new FakeHostPort();
        var connector = new FakeConnector(server);
        var releases = new FakeReleases();
        var app = new RemoteApp(host, connector, releases, store: null, servers: [profile ?? Server()]);
        return (app, server, host, connector, releases);
    }

    private static EventUiActionParams Action(string key, string action, object? value = null) => new()
    {
        MenuId = "main", Key = key, Action = action, Value = value is null ? null : JsonSerializer.SerializeToElement(value)
    };

    [Fact]
    public async Task Connect_AsSudoUser_ReadsConfigLogsAndStatus_PasswordOnlyOnStdin()
    {
        var (app, server, _, connector, _) = Create();
        await app.ConnectAsync();
        var v = app.View;

        Assert.True(v.Connected, v.Error);
        Assert.Equal("ubuntu", connector.Targets[0].User);
        Assert.Equal("pw", connector.Targets[0].Password);
        Assert.Equal("AAAAfingerprint", v.Selected!.HostKey); // 首次连接记住指纹
        Assert.Contains("network_name = \"office\"", v.Toml);
        Assert.True(v.ConfigExists);
        Assert.Contains("started", v.Logs);
        Assert.Equal(new RemoteNodeStatus("10.126.126.1/24", "vps-1", 1), v.Node);

        var read = server.Log.Single(l => l.Command.Contains("/opt/easytier/config/default.conf"));
        Assert.StartsWith("sudo -k -S -p '' sh -c ", read.Command);
        Assert.Equal("pw\n", Encoding.UTF8.GetString(read.Stdin!));
        Assert.All(server.Log, l => Assert.DoesNotContain("pw\n", l.Command));
        // 探测与 easytier-cli 不需要特权
        Assert.All(server.Log.Where(l => l.Command.Contains("uid=$(id -u)") || l.Command.Contains("easytier-cli")),
            l => Assert.StartsWith("sh -c ", l.Command));
    }

    [Fact]
    public async Task SettingsDisconnect_DisconnectsAndIgnoresDuplicateClick()
    {
        var (app, _, _, connector, _) = Create();
        await app.ConnectAsync();
        Assert.True(app.View.Connected, app.View.Error);
        await app.HandleUiActionAsync(Action("btn_settings", "click"));
        Assert.Equal(RemoteUi.OverlayForm, app.View.Overlay);

        await app.HandleUiActionAsync(Action("btn_disconnect", "click"));
        await app.HandleUiActionAsync(Action("btn_disconnect", "click"));

        Assert.False(app.View.Connected);
        Assert.False(app.View.Connecting);
        Assert.Single(connector.Targets);
    }

    [Fact]
    public async Task Connect_WithoutConfig_UsesDefaultToml()
    {
        var (app, server, _, _, _) = Create();
        server.Config = null;
        await app.ConnectAsync();
        Assert.False(app.View.ConfigExists);
        Assert.Equal(RemoteCommands.DefaultToml("default"), app.View.Toml);
    }

    [Fact]
    public async Task Connect_WrongSudoPassword_ShowsError()
    {
        var (app, server, _, _, _) = Create();
        server.SudoPassword = "other";
        await app.ConnectAsync();
        Assert.False(app.View.Connected);
        Assert.Contains("sudo 密码不正确", app.View.Error);
        Assert.True(server.Disposed); // 失败时关闭连接
    }

    [Fact]
    public async Task Connect_KeyAuthWithoutSudoPassword_AsksForIt()
    {
        var (app, _, _, _, _) = Create(Server(ServerProfile.AuthKey));
        await app.ConnectAsync();
        Assert.Contains("sudo 密码", app.View.Error);
    }

    [Fact]
    public async Task HostKeyChanged_RefusesThenTrustOnRequest()
    {
        var profile = Server();
        profile.HostKey = "OLD";
        var (app, _, _, connector, _) = Create(profile);
        await app.ConnectAsync();
        Assert.False(app.View.Connected);
        Assert.True(app.View.HostKeyChanged);
        Assert.Contains("主机指纹已改变", app.View.Error);

        await app.HandleUiActionAsync(Action(RemoteUi.KeyState, RemoteUi.ActTrust));
        await app.LastBackground;
        Assert.True(app.View.Connected);
        Assert.Equal(connector.Fingerprint, app.View.Selected!.HostKey);
    }

    [Fact]
    public async Task SaveRestart_UploadsTomlChecksInstallsAndRestarts()
    {
        var (app, server, host, _, _) = Create();
        await app.ConnectAsync();
        server.Log.Clear();
        const string toml = "instance_name = \"default\"\n\n[network_identity]\nnetwork_name = \"new-net\"\nnetwork_secret = \"x\"\n";

        await app.HandleUiActionAsync(Action(RemoteUi.KeyConfig, "save_restart", toml));
        await app.LastBackground;

        Assert.Equal(toml, server.Config);
        Assert.Equal(toml, app.View.Toml);
        var cmds = server.Log.Select(l => l.Command).ToList();
        int upload = cmds.FindIndex(c => c.Contains("mktemp"));
        int write = cmds.FindIndex(c => c.Contains("install -m 600"));
        int restart = cmds.FindIndex(c => c.Contains("systemctl restart"));
        Assert.True(upload >= 0 && upload < write && write < restart, string.Join("\n", cmds));
        Assert.StartsWith("sh -c ", cmds[upload]); // 上传以普通用户进行
        Assert.StartsWith("sudo -k -S", cmds[write]);
        Assert.Contains(host.Notices, n => n.Text.Contains("已保存并重启") && n.Severity == UiNotifySeverities.Success);
        Assert.Null(app.View.Busy);
    }

    [Fact]
    public async Task Save_RejectedByCore_KeepsOldConfigAndNotifies()
    {
        var (app, server, host, _, _) = Create();
        await app.ConnectAsync();
        var before = server.Config;
        server.CheckConfigError = "invalid peer uri";
        await app.HandleUiActionAsync(Action(RemoteUi.KeyConfig, "save", "bad = 1\n"));
        await app.LastBackground;
        Assert.Equal(before, server.Config);
        Assert.Contains(host.Notices, n => n.Text.Contains("invalid peer uri") && n.Severity == UiNotifySeverities.Error);
        Assert.DoesNotContain(server.Log, l => l.Command.Contains("systemctl restart"));
    }

    [Fact]
    public async Task Install_DownloadsForServerArch_UploadsBinaries_AndWritesFirstConfig()
    {
        var (app, server, host, _, releases) = Create();
        server.Root = true;
        server.Machine = "aarch64";
        server.CoreVersion = null;
        server.Config = null;
        server.Active = "inactive";
        server.Enabled = "disabled";
        await app.ConnectAsync();
        Assert.Null(app.View.Probe!.CoreVersion);

        await app.HandleUiActionAsync(Action(RemoteUi.KeyState, RemoteUi.ActInstall));
        await app.LastBackground;

        Assert.Equal(["aarch64/v2.4.6"], releases.Requested);
        Assert.Contains(server.Uploads.Values, b => Encoding.UTF8.GetString(b) == "CORE-BIN");
        Assert.Contains(server.Uploads.Values, b => Encoding.UTF8.GetString(b) == "CLI-BIN");
        var install = server.Log.Single(l => l.Command.Contains("install -m 755")).Command;
        Assert.StartsWith("sh -c ", install); // root 不加 sudo
        Assert.Equal(RemoteCommands.DefaultToml("default"), server.Config);
        Assert.Equal("2.4.6-ffffff", app.View.Probe!.CoreVersion);
        Assert.True(app.View.ConfigExists);
        Assert.Contains(host.Notices, n => n.Text == "已安装 EasyTier 2.4.6-ffffff");
    }

    [Fact]
    public async Task ServiceActions_RunSystemctlAndRefresh()
    {
        var (app, server, _, _, _) = Create();
        server.Sudo = "nopasswd";
        await app.ConnectAsync();

        await app.HandleUiActionAsync(Action(RemoteUi.KeyState, RemoteUi.ActStop));
        await app.LastBackground;
        Assert.False(app.View.Probe!.IsRunning);
        Assert.Contains(server.Log, l => l.Command == "sudo -n sh -c 'systemctl stop '\\''easytier@default'\\'''");

        // 启动时总是开启开机自启（界面上没有启动 / 停止按钮，保存配置后询问时启动）
        server.Enabled = "disabled";
        await app.HandleUiActionAsync(Action(RemoteUi.KeyState, RemoteUi.ActStart));
        await app.LastBackground;
        Assert.True(app.View.Probe!.IsRunning);
        Assert.True(app.View.Probe!.IsAutoStart);
        Assert.Contains(server.Log, l => l.Command.Contains("systemctl enable --now"));
    }

    [Fact]
    public async Task Save_AsksToRestart_ThenRestartsOnConfirm()
    {
        var (app, server, host, _, _) = Create();
        server.Sudo = "nopasswd";
        await app.ConnectAsync();
        server.Log.Clear();
        const string toml = "instance_name = \"default\"\n\n[network_identity]\nnetwork_name = \"n2\"\nnetwork_secret = \"x\"\n";

        await app.HandleUiActionAsync(Action(RemoteUi.KeyConfig, "save", toml));
        await app.LastBackground;
        Assert.Equal(toml, server.Config);
        Assert.Equal(RemoteUi.OverlayRestart, app.View.Overlay);
        Assert.DoesNotContain(server.Log, l => l.Command.Contains("systemctl restart"));

        await app.HandleUiActionAsync(Action("rs_ok", "click"));
        await app.LastBackground;
        Assert.Null(app.View.Overlay);
        Assert.Contains(server.Log, l => l.Command.Contains("systemctl restart"));
        Assert.Contains(host.Notices, n => n.Text == "已重启");

        // 稍后：只关掉浮层
        await app.HandleUiActionAsync(Action(RemoteUi.KeyConfig, "save", toml));
        await app.LastBackground;
        Assert.Equal(RemoteUi.OverlayRestart, app.View.Overlay);
        await app.HandleUiActionAsync(Action("rs_later", "click"));
        Assert.Null(app.View.Overlay);
    }

    [Fact]
    public async Task ServerForm_AddSavesEncryptedPasswordAndConnects()
    {
        var server = new FakeServer { Root = true };
        var host = new FakeHostPort();
        var app = new RemoteApp(host, new FakeConnector(server), new FakeReleases(), store: null, servers: []);
        await app.StartAsync();

        await app.HandleUiActionAsync(Action("btn_add", "click"));
        Assert.Equal(RemoteUi.OverlayForm, app.View.Overlay);
        await app.HandleUiActionAsync(Action("f_host", "change", "198.51.100.7:2222"));
        await app.HandleUiActionAsync(Action("f_user", "change", "root"));
        await app.HandleUiActionAsync(Action("f_password", "change", "hunter2"));
        await app.HandleUiActionAsync(Action("f_save", "click"));
        await app.LastBackground;

        var saved = Assert.Single(app.View.Servers);
        Assert.Equal(2222, saved.Port);
        Assert.Equal("198.51.100.7", saved.Host);
        Assert.DoesNotContain("hunter2", saved.Password);
        Assert.Equal("hunter2", SecretProtector.Unprotect(saved.Password));
        Assert.Null(app.View.Overlay);
        Assert.True(app.View.Connected);
    }

    [Fact]
    public async Task OldHost_FallsBackToTomlTextarea()
    {
        var (app, _, host, _, _) = Create();
        host.Features.Remove(UiFeatures.NetworkConfig);
        await app.ConnectAsync();
        var schema = host.Schemas[^1];
        Assert.DoesNotContain(schema.Sections.SelectMany(s => s.Items), i => i.Type == "network_config");
        Assert.Contains(schema.Sections.SelectMany(s => s.Items), i => i.Key == RemoteUi.KeyConfigText && i.Type == "textarea");
    }
}
