using System.Diagnostics;
using System.Text;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Update;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>不替用户做危险的默认决定、失败时让用户知道：新建网络的密钥、更新脚本失败说明。</summary>
public class UserFacingSafetyTests
{
    // ---------------- 新建网络 ----------------

    [Fact]
    public void CreateNew_UsesRandomNameAndSecret()
    {
        var a = NetworkProfile.CreateNew("网络 2");
        var b = NetworkProfile.CreateNew();

        Assert.Equal("网络 2", a.DisplayName);
        Assert.NotEqual("easytier-ext", a.NetworkName);
        Assert.NotEqual("easytier-secret", a.NetworkSecret);
        Assert.StartsWith("et-", a.NetworkName);
        Assert.Equal(20, a.NetworkSecret.Length);
        Assert.True(NetworkProfile.CanTrustSecret(a.NetworkSecret));
        Assert.NotEqual(a.NetworkName, b.NetworkName);
        Assert.NotEqual(a.NetworkSecret, b.NetworkSecret);
    }

    [Fact]
    public void FirstRun_DefaultNetwork_HasRandomSecretInToml()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"et_cfg_first_{Guid.NewGuid():N}");
        try
        {
            var net = Assert.Single(new ClientConfigStore(tempRoot).Load().Networks);
            Assert.NotEqual("easytier-secret", net.NetworkSecret);
            var form = NetworkConfigToml.Read(net.ConfigToml);
            Assert.Equal(net.NetworkSecret, form.NetworkSecret);
            Assert.Equal(net.NetworkName, form.NetworkName);

            // 再次读取保持不变（不会每次启动换一个密钥）
            var again = Assert.Single(new ClientConfigStore(tempRoot).Load().Networks);
            Assert.Equal(net.NetworkSecret, again.NetworkSecret);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    // ---------------- 官方插件源：1.x 与 2.x 分开 ----------------

    [Fact]
    public void OfficialSource_V1UrlFromUpgradedConfig_MovesToV2()
    {
        Assert.Equal("https://0511150.github.io/Easytier_Extension_v2_Registry/registry.json", ClientConfig.OfficialStoreUrl);

        // 开发期间用过的 1.x 仓库 v2/ 地址也换过来
        var interim = new ClientConfig
        {
            MarketplaceSources = [new MarketplaceSourceConfig { Id = "official", Url = "https://0511150.github.io/Easytier_Extension_Registry/v2/registry.json", IsOfficial = true }]
        };
        interim.EnsureSourcesNormalized();
        Assert.Equal(ClientConfig.OfficialStoreUrl, interim.MarketplaceSources[0].Url);

        var cfg = new ClientConfig
        {
            MarketplaceUrl = ClientConfig.LegacyV1OfficialStoreUrl,
            MarketplaceSources =
            [
                new MarketplaceSourceConfig { Id = "official", Url = ClientConfig.LegacyV1OfficialStoreUrl, IsOfficial = true },
                new MarketplaceSourceConfig { Id = "x", Url = "https://example.com/registry.json", Enabled = true }
            ]
        };
        cfg.EnsureSourcesNormalized();

        Assert.Equal(ClientConfig.OfficialStoreUrl, cfg.MarketplaceSources[0].Url);
        // 旧的 marketplace_url 是 1.x 官方源：不变成“自定义插件源”
        Assert.Equal(2, cfg.MarketplaceSources.Count);
        Assert.Equal("https://example.com/registry.json", cfg.MarketplaceSources[1].Url);

        // 用户自己改过的官方源地址不动
        var custom = new ClientConfig
        {
            MarketplaceSources = [new MarketplaceSourceConfig { Id = "official", Url = "https://mirror.example.com/v2/registry.json", IsOfficial = true }]
        };
        custom.EnsureSourcesNormalized();
        Assert.Equal("https://mirror.example.com/v2/registry.json", custom.MarketplaceSources[0].Url);
    }

    // ---------------- 更新脚本失败说明 ----------------

    [Fact]
    public void TakeUpdateFailure_ReadsOnceAndDeletes()
    {
        var file = Path.Combine(Path.GetTempPath(), $"et_upd_fail_{Guid.NewGuid():N}.txt");
        Assert.Null(ClientUpdateService.TakeUpdateFailure(file));
        File.WriteAllText(file, "﻿复制失败\r\n", Encoding.UTF8);
        Assert.Equal("复制失败", ClientUpdateService.TakeUpdateFailure(file));
        Assert.False(File.Exists(file));
        Assert.Null(ClientUpdateService.TakeUpdateFailure(file));
    }

    [Fact]
    public void ShellUpdater_WritesFailureFileWhenCopyFails()
    {
        var script = ClientUpdateService.BuildUpdaterShellScript("/tmp/s", "/tmp/s/x", "/opt/et", 1, HostOs.Linux, "/home/u/.config/E/config/update-failed.txt");
        Assert.Contains("marker='/home/u/.config/E/config/update-failed.txt'", script);
        Assert.Contains("overwrite || ok=0", script);
        Assert.Contains($"fail {ClientUpdateService.ShellQuote(ClientUpdateService.UpdateCopyFailedMessage)}", script);
        // 失败判断在重启主程序之前
        Assert.True(script.IndexOf("fail '", StringComparison.Ordinal) < script.IndexOf("nohup", StringComparison.Ordinal));

        var noMarker = ClientUpdateService.BuildUpdaterShellScript("/tmp/s", "/tmp/s/x", "/opt/et", 1, HostOs.Linux);
        Assert.Contains("marker=''", noMarker);
    }

    [Fact]
    public void PowerShellUpdater_CopyFailure_WritesFailureFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = NewTemp();
        try
        {
            var marker = Path.Combine(root, "update-failed.txt");
            // 源目录不存在：robocopy 退出码 16
            RunPowerShellUpdater(root, Path.Combine(root, "stage", "missing"), Path.Combine(root, "app"), marker);
            var text = ClientUpdateService.TakeUpdateFailure(marker);
            Assert.NotNull(text);
            Assert.StartsWith(ClientUpdateService.UpdateCopyFailedMessage, text);
            Assert.Contains("robocopy 退出码 16", text);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void PowerShellUpdater_CopiesFiles_AndReportsMissingExecutable()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = NewTemp();
        try
        {
            var src = Path.Combine(root, "stage", "extracted");
            var dst = Path.Combine(root, "app");
            Directory.CreateDirectory(src);
            Directory.CreateDirectory(dst);
            File.WriteAllText(Path.Combine(src, "a.txt"), "new");
            var marker = Path.Combine(root, "update-failed.txt");

            RunPowerShellUpdater(root, src, dst, marker);

            Assert.Equal("new", File.ReadAllText(Path.Combine(dst, "a.txt")));
            Assert.Equal(ClientUpdateService.UpdateExecutableMissingMessage, ClientUpdateService.TakeUpdateFailure(marker));
            Assert.False(Directory.Exists(Path.Combine(root, "stage")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static string NewTemp()
    {
        var root = Path.Combine(Path.GetTempPath(), $"et_upd_ps_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void RunPowerShellUpdater(string root, string src, string dst, string marker)
    {
        var stage = Path.Combine(root, "stage");
        Directory.CreateDirectory(stage);
        using (var done = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0") { UseShellExecute = false, CreateNoWindow = true })!)
        {
            done.WaitForExit();
            var script = ClientUpdateService.BuildUpdaterPowerShellScript(stage, src, dst, done.Id, marker);
            var scriptPath = Path.Combine(root, "updater.ps1");
            File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath }) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi)!;
            Assert.True(proc.WaitForExit(60_000));
        }
    }
}
