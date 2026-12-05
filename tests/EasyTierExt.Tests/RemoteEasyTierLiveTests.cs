using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using EasyTierExt.App.Controls;
using EasyTierExt.App.Native;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit;
using RemoteEasyTier;
using RemoteEasyTier.Model;
using RemoteEasyTier.Remote;
using RemoteEasyTier.Ssh;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 连接真实服务器的手动测试：只在设置环境变量时运行，平时直接返回。
/// <list type="bullet">
/// <item><c>EASYTIER_REMOTE_LIVE</c>：<c>用户@主机[:端口]</c>；<c>EASYTIER_REMOTE_KEY</c>：私钥文件路径（只保存路径）。</item>
/// <item><c>EASYTIER_REMOTE_STORE</c>（可选）：servers.json 所在目录，<c>plugin</c> 为插件实际的数据目录；连接信息与主机指纹保存到这里。</item>
/// <item><c>EASYTIER_REMOTE_INSTALL=1</c>（可选）：安装 / 更新核心、启动并开启开机自启；不设置时只读探测。</item>
/// <item><c>EASYTIER_REMOTE_REPORT</c>（可选）：结果写入的文本文件。设置 <c>EASYTIER_UI_SHOTS</c> 时保存 remote-live.png。</item>
/// </list>
/// </summary>
public sealed class RemoteEasyTierLiveTests
{
    [AvaloniaFact]
    public void Live_ConnectInstallStartThroughPlugin()
    {
        if (Environment.GetEnvironmentVariable("EASYTIER_REMOTE_LIVE") is not { Length: > 0 } target) return;
        var keyPath = Environment.GetEnvironmentVariable("EASYTIER_REMOTE_KEY") ?? throw new InvalidOperationException("缺少 EASYTIER_REMOTE_KEY");
        bool install = Environment.GetEnvironmentVariable("EASYTIER_REMOTE_INSTALL") == "1";
        var report = new StringBuilder();
        void Log(string line) => report.AppendLine($"[{DateTime.Now:HH:mm:ss}] {line}");

        int at = target.IndexOf('@');
        var hostPort = target[(at + 1)..];
        int colon = hostPort.LastIndexOf(':');
        var host = colon > 0 ? hostPort[..colon] : hostPort;
        int port = colon > 0 ? int.Parse(hostPort[(colon + 1)..]) : 22;
        var user = target[..at];

        // EASYTIER_REMOTE_STORE=plugin：插件实际的数据目录（安装插件后直接看到这台服务器）
        ServerStore? store = Environment.GetEnvironmentVariable("EASYTIER_REMOTE_STORE") is { Length: > 0 } storeDir
            ? new ServerStore(new JsonFileStore(storeDir == "plugin" ? PluginLaunchArgs.GetDefaultDataDirectory("remote-easytier") : storeDir))
            : null;
        var servers = store?.Load() ?? [];
        var profile = servers.FirstOrDefault(s => s.Host == host && s.Port == port && s.User == user);
        if (profile is null)
        {
            profile = new ServerProfile { Name = "Live", Host = host, Port = port, User = user, Auth = ServerProfile.AuthKey, KeyPath = keyPath };
            servers.Insert(0, profile);
            store?.Save(servers);
        }
        Log($"服务器 {profile.Address}，私钥 {profile.KeyPath}，已记住的指纹 {profile.HostKey ?? "（无）"}");

        var host2 = new FakeHostPort();
        var cache = Path.Combine(Path.GetTempPath(), "etx-remote-downloads");
        var app = new RemoteApp(host2, new SshConnector(), new GitHubReleaseSource(cache), store, servers);
        void Run(Func<Task> work) => Task.Run(work).GetAwaiter().GetResult();
        void Act(string key, string action)
        {
            Run(async () =>
            {
                await app.HandleUiActionAsync(new EasyTierExt.Contracts.Ipc.EventUiActionParams { MenuId = "main", Key = key, Action = action });
                await app.LastBackground;
            });
            Log($"操作 {key}/{action} → {Describe(app.View)}");
        }

        try
        {
            Run(async () =>
            {
                await app.HandleUiActionAsync(new EasyTierExt.Contracts.Ipc.EventUiActionParams { MenuId = "main", Key = RemoteUi.KeyServer, Action = "change", Value = JsonSerializer.SerializeToElement(profile.Id) });
                await app.LastBackground;
                if (!app.View.Connected && app.View.Error is null) await app.ConnectAsync();
            });
            var v = app.View;
            Log($"连接 → {Describe(v)}");
            Assert.True(v.Connected, v.Error);
            Log($"主机指纹 SHA256:{v.Selected!.HostKey}");

            // 只读诊断：已有的 EasyTier 进程、服务与端口占用
            Run(async () =>
            {
                var (shell, _, kh) = await new SshConnector().ConnectAsync(new SshTarget
                {
                    Host = host, Port = port, User = user, KeyPath = keyPath, TrustedFingerprint = app.View.Selected!.HostKey
                }, CancellationToken.None);
                await using (shell)
                {
                    Log($"known_hosts 一致：{kh}");
                    var r = await shell.RunAsync("sh -c " + RemoteCommands.Quote(
                        "command -v easytier-core; ls -l /opt/easytier 2>&1 | head; systemctl list-units --all --no-legend 'easytier*' 2>&1; " +
                        "(ss -lntup 2>/dev/null || netstat -lntup 2>/dev/null) | grep -E ':(443|1101[0-3])\\b' ; free -m | head -2"));
                    Log("诊断：\n" + r.Stdout + r.Stderr);
                }
            });

            if (install)
            {
                var p = app.View.Probe!;
                if (p.CoreVersion is null || (app.View.LatestTag is { } tag && !CoreRelease.IsSameVersion(p.CoreVersion, tag)))
                {
                    Act(RemoteUi.KeyState, RemoteUi.ActInstall);
                }
                if (app.View.Probe?.IsRunning != true) Act(RemoteUi.KeyState, RemoteUi.ActStart);
                if (app.View.Probe?.IsAutoStart != true) Act(RemoteUi.KeyState, RemoteUi.ActEnable);
                Thread.Sleep(5000);
                Act("btn_refresh", "click");
                v = app.View;
                Assert.NotNull(v.Probe!.CoreVersion);
                Assert.True(v.Probe.IsRunning, Describe(v));
                Assert.True(v.Probe.IsAutoStart);
            }

            v = app.View;
            Log("通知：" + string.Join(" | ", host2.Notices.Select(n => $"{n.Severity}:{n.Text}")));
            Log("配置：\n" + v.Toml);
            Log("日志（末尾）：\n" + string.Join('\n', v.Logs.Split('\n').TakeLast(15)));
            Shot(v);
        }
        finally
        {
            Run(async () => await app.DisposeAsync());
            if (Environment.GetEnvironmentVariable("EASYTIER_REMOTE_REPORT") is { Length: > 0 } path) File.WriteAllText(path, report.ToString());
        }
    }

    private static string Describe(RemoteView v) => v.Error is not null
        ? "错误：" + v.Error
        : JsonSerializer.Serialize(RemoteUi.State(v), new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static void Shot(RemoteView v)
    {
        if (AvaloniaTestApp.ShotDirectory is not { } dir) return;
        Directory.CreateDirectory(dir);
        var window = new Window { Width = 1180, Height = 780, Background = new SolidColorBrush(Color.Parse("#141416")) };
        using var viewport = new ViewportHostController(window, (_, _) => Task.CompletedTask);
        var renderer = new DeclarativePluginRenderer((_, _, _) => Task.CompletedTask, viewport);
        bool Has(string f) => true;
        var values = RemoteUi.BuildValues(v, Has).ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value));
        window.Content = new Border { Padding = new Thickness(20), Child = renderer.Render("remote-live", "main", RemoteUi.BuildSchema(v, Has, true), values) };
        window.Show();
        for (int i = 0; i < 12; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); window.UpdateLayout(); Thread.Sleep(30); }
        window.CaptureRenderedFrame()?.Save(Path.Combine(dir, "remote-live.png"));
        window.Close();
    }
}
