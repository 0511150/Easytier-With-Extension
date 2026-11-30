using System.IO.Compression;
using System.Text.Json;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

public class MarketplaceServiceTests
{
    /// <summary>只有 win-x64 包的插件源条目（schema v3 packages）。</summary>
    private static RegistryPluginEntry WinX64Entry(string id, string url, string sha) => new()
    {
        Id = id,
        Name = "示例插件",
        Version = "1.0.0",
        Platforms = ["win-x64"],
        Packages = new Dictionary<string, RegistryPackage> { ["win-x64"] = new() { DownloadUrl = url, Sha256 = sha } }
    };

    /// <summary>写一个版本为 <paramref name="version"/> 的插件包，返回 zip 路径。</summary>
    private static string MakeZip(string dir, string version)
    {
        var src = Path.Combine(dir, "src-" + version);
        Directory.CreateDirectory(src);
        var manifest = new PluginManifest
        {
            Id = "busy-plug", Name = "占用测试", Version = version, Entry = "Sample.exe",
            Platforms = [.. PluginPlatforms.Official],
            Menus = [new PluginMenuSpec { Id = "home", Title = "占用测试 - 主页" }]
        };
        File.WriteAllText(Path.Combine(src, "manifest.json"), JsonSerializer.Serialize(manifest));
        File.WriteAllBytes(Path.Combine(src, "Sample.exe"), [0x4D, 0x5A]);
        var zip = Path.Combine(dir, $"busy-{version}.zip");
        ZipFile.CreateFromDirectory(src, zip);
        return zip;
    }

    [Fact]
    public async Task Replace_WaitsForBusyFiles_AndKeepsOldVersionWhenStillBusy()
    {
        if (!OperatingSystem.IsWindows()) return; // 打开的文件阻止目录改名只在 Windows 上成立
        var root = Path.Combine(Path.GetTempPath(), $"et_busy_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var oldRetry = MarketplaceService.FileBusyRetry;
        try
        {
            var svc = new MarketplaceService(root, null, PluginPlatforms.WinX64);
            await svc.InstallFromLocalZipAsync(MakeZip(root, "1.0.0"));
            var exe = Path.Combine(svc.PluginsRoot, "busy-plug", "Sample.exe");

            // 文件一直被占用：重试到期后报中文原因，旧版本完整保留，beforeReplace 已调用
            MarketplaceService.FileBusyRetry = TimeSpan.FromMilliseconds(600);
            bool stopped = false;
            using (new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var ex = await Assert.ThrowsAsync<IOException>(() => svc.InstallFromLocalZipAsync(MakeZip(root, "2.0.0"), _ => { stopped = true; return Task.CompletedTask; }));
                Assert.Contains("被占用", ex.Message);
            }
            Assert.True(stopped);
            Assert.True(File.Exists(exe));
            Assert.Contains("1.0.0", File.ReadAllText(Path.Combine(svc.PluginsRoot, "busy-plug", "manifest.json")));

            // 文件稍后释放（进程刚退出）：等待后替换成功，已删除的旧目录不会被当成插件
            MarketplaceService.FileBusyRetry = TimeSpan.FromSeconds(5);
            var holder = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.None);
            _ = Task.Delay(500).ContinueWith(_ => holder.Dispose());
            var installed = await svc.InstallFromLocalZipAsync(MakeZip(root, "3.0.0"));
            Assert.Equal("3.0.0", installed.Version);
            var scanned = Assert.Single(svc.ScanInstalledPlugins(new Dictionary<string, bool>()));
            Assert.Equal("3.0.0", scanned.Manifest.Version);
        }
        finally
        {
            MarketplaceService.FileBusyRetry = oldRetry;
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Install_RejectsBadSha256_SucceedsOnMatch_And_Uninstalls()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"et_mkt_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "src");
        var mktDir = Path.Combine(tempRoot, "market");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(mktDir);

        try
        {
            var manifest = new PluginManifest
            {
                Id = "sample-plug",
                Name = "示例插件",
                Version = "1.0.0",
                Entry = "Sample.exe",
                Platforms = [.. PluginPlatforms.Official],
                Menus = [new PluginMenuSpec { Id = "home", Title = "示例插件 - 主页" }]
            };
            File.WriteAllText(Path.Combine(srcDir, "manifest.json"), JsonSerializer.Serialize(manifest));
            File.WriteAllBytes(Path.Combine(srcDir, "Sample.exe"), [0x4D, 0x5A]);

            var zipPath = Path.Combine(mktDir, "sample-1.0.0.zip");
            ZipFile.CreateFromDirectory(srcDir, zipPath);
            var sha = MarketplaceService.ComputeSha256(zipPath);

            var regPath = Path.Combine(mktDir, "registry.json");
            // 按 win-x64 安装（与运行测试的平台无关）
            var svc = new MarketplaceService(tempRoot, null, PluginPlatforms.WinX64);

            var badEntry = WinX64Entry("sample-plug", "sample-1.0.0.zip", "0000");
            await Assert.ThrowsAsync<InvalidDataException>(() => svc.InstallFromRegistryAsync(badEntry, regPath));

            var goodEntry = WinX64Entry("sample-plug", "sample-1.0.0.zip", sha);
            var installed = await svc.InstallFromRegistryAsync(goodEntry, regPath);
            Assert.Equal("sample-plug", installed.Id);
            Assert.True(File.Exists(Path.Combine(svc.PluginsRoot, "sample-plug", "Sample.exe")));

            svc.UninstallPlugin("sample-plug");
            Assert.False(Directory.Exists(Path.Combine(svc.PluginsRoot, "sample-plug")));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task InstallWithRefresh_RetriesWithRefetchedEntry_WhenRegistryWasRepublished()
    {
        // 插件中心缓存了插件源；之后插件源重新发布了同版本的包（SHA256 变了）：重新读取插件源后用新条目重试一次
        var tempRoot = Path.Combine(Path.GetTempPath(), $"et_mkt_refresh_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "src");
        var mktDir = Path.Combine(tempRoot, "market");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(mktDir);
        try
        {
            var manifest = new PluginManifest
            {
                Id = "sample-plug",
                Name = "示例插件",
                Version = "1.0.0",
                Entry = "Sample.exe",
                Platforms = [.. PluginPlatforms.Official],
                Menus = [new PluginMenuSpec { Id = "home", Title = "示例插件 - 主页" }]
            };
            File.WriteAllText(Path.Combine(srcDir, "manifest.json"), JsonSerializer.Serialize(manifest));
            File.WriteAllBytes(Path.Combine(srcDir, "Sample.exe"), [0x4D, 0x5A]);
            var zipPath = Path.Combine(mktDir, "sample-1.0.0.zip");
            ZipFile.CreateFromDirectory(srcDir, zipPath);
            var sha = MarketplaceService.ComputeSha256(zipPath);
            var regPath = Path.Combine(mktDir, "registry.json");
            void WriteRegistry(string registeredSha) => File.WriteAllText(regPath, JsonSerializer.Serialize(new RegistryIndex
            {
                SchemaVersion = 3,
                Plugins = [WinX64Entry("sample-plug", "sample-1.0.0.zip", registeredSha)]
            }));

            var svc = new MarketplaceService(tempRoot, null, PluginPlatforms.WinX64);
            var cached = WinX64Entry("sample-plug", "sample-1.0.0.zip", new string('1', 64));

            // 插件源已经登记新包：重试成功，并返回新条目供界面刷新缓存
            WriteRegistry(sha);
            await Assert.ThrowsAsync<InvalidDataException>(() => svc.InstallFromRegistryAsync(cached, regPath)); // 不重试的接口保持原样
            var (installed, refreshed) = await svc.InstallFromRegistryWithRefreshAsync(cached, regPath, null, null);
            Assert.Equal("sample-plug", installed.Id);
            Assert.NotNull(refreshed);
            Assert.Equal(sha, refreshed!.Packages!["win-x64"].Sha256);
            Assert.True(File.Exists(Path.Combine(svc.PluginsRoot, "sample-plug", "Sample.exe")));
            svc.UninstallPlugin("sample-plug");

            // 缓存本来就是最新的：直接安装，不重新读取
            var (_, noRefresh) = await svc.InstallFromRegistryWithRefreshAsync(refreshed, regPath, null, null);
            Assert.Null(noRefresh);
            svc.UninstallPlugin("sample-plug");

            // 插件源登记的仍是同一个包（包本身坏了或被篡改）：不重试，报原来的校验错误
            WriteRegistry(cached.Packages!["win-x64"].Sha256);
            var same = await Assert.ThrowsAsync<InvalidDataException>(() => svc.InstallFromRegistryWithRefreshAsync(cached, regPath, null, null));
            Assert.Contains("SHA256 校验失败", same.Message);
            Assert.Contains(cached.Packages!["win-x64"].Sha256, same.Message);

            // 新条目也对不上：只重试一次，然后报错
            WriteRegistry(new string('2', 64));
            var again = await Assert.ThrowsAsync<InvalidDataException>(() => svc.InstallFromRegistryWithRefreshAsync(cached, regPath, null, null));
            Assert.Contains(new string('2', 64), again.Message);

            // 插件源里已没有该插件、或插件源读不到：报原来的校验错误
            File.WriteAllText(regPath, JsonSerializer.Serialize(new RegistryIndex { SchemaVersion = 3 }));
            await Assert.ThrowsAsync<InvalidDataException>(() => svc.InstallFromRegistryWithRefreshAsync(cached, regPath, null, null));
            File.Delete(regPath);
            await Assert.ThrowsAsync<InvalidDataException>(() => svc.InstallFromRegistryWithRefreshAsync(cached, regPath, null, null));
            Assert.False(Directory.Exists(Path.Combine(svc.PluginsRoot, "sample-plug")));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void ApplyGithubMirror_OnlyRewritesGithubDomains()
    {
        const string mirror = "https://ghfast.top/";
        const string ghUrl = "https://github.com/org/repo/releases/download/v1.0.0/plug.zip";
        const string vendorUrl = "https://cdn.vendor.com/plugins/plug.zip";

        Assert.Equal("https://ghfast.top/https://github.com/org/repo/releases/download/v1.0.0/plug.zip",
            MarketplaceService.ApplyGithubMirror(ghUrl, mirror));
        Assert.Equal(vendorUrl, MarketplaceService.ApplyGithubMirror(vendorUrl, mirror));
        Assert.Equal(ghUrl, MarketplaceService.ApplyGithubMirror(ghUrl, ""));
    }

    [Fact]
    public void IsUpdateAvailable_ComparesSemanticVersions()
    {
        Assert.True(MarketplaceService.IsUpdateAvailable("1.0.0", "1.2.0"));
        Assert.True(MarketplaceService.IsUpdateAvailable("v1.0.0", "v1.0.1"));
        Assert.False(MarketplaceService.IsUpdateAvailable("1.0.0", "1.0.0"));
        Assert.False(MarketplaceService.IsUpdateAvailable("1.2.0", "1.0.0"));
    }

    [Fact]
    public void ClientConfig_NormalizesOfficialSource_AndMigratesLegacyMarketplaceUrl()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"et_src_cfg_{Guid.NewGuid():N}");
        try
        {
            var store = new ClientConfigStore(tempRoot);
            var cfg = new ClientConfig
            {
                MarketplaceUrl = "https://vendor.example.com/registry.json"
            };
            store.Save(cfg);

            var loaded = store.Load();
            Assert.True(loaded.MarketplaceSources.Count >= 2);
            Assert.True(loaded.MarketplaceSources[0].IsOfficial);
            Assert.True(loaded.MarketplaceSources[0].Enabled);
            Assert.Contains(loaded.MarketplaceSources, s => !s.IsOfficial && s.Url == "https://vendor.example.com/registry.json");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void ResolveDownloadUri_ResolvesRelativePagesPackageUrl()
    {
        var resolved = MarketplaceService.ResolveDownloadUri(
            "packages/screen-share-1.0.0.zip",
            "https://0511150.github.io/Easytier_Extension_Registry/registry.json");

        Assert.Equal(
            "https://0511150.github.io/Easytier_Extension_Registry/packages/screen-share-1.0.0.zip",
            resolved.ToString());
    }

    [Fact]
    public void ScanInstalledPlugins_IgnoresBundledAppPluginsWhenUserDataDirectoryIsSeparate()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"et_scan_{Guid.NewGuid():N}");
        var appBaseDir = Path.Combine(tempRoot, "app");
        var userDataDir = Path.Combine(tempRoot, "userdata");
        var bundledPlugDir = Path.Combine(appBaseDir, "plugins", "bundled-plug");
        var userPlugDir = Path.Combine(userDataDir, "plugins", "user-plug");
        Directory.CreateDirectory(bundledPlugDir);
        Directory.CreateDirectory(userPlugDir);

        try
        {
            var bundledManifest = new PluginManifest
            {
                Id = "bundled-plug",
                Name = "预装插件",
                Version = "1.0.0",
                Entry = "Bundled.exe",
                Platforms = [.. PluginPlatforms.Official],
                Menus = [new PluginMenuSpec { Id = "main", Title = "预装插件 - 主页" }]
            };
            File.WriteAllText(Path.Combine(bundledPlugDir, "manifest.json"), JsonSerializer.Serialize(bundledManifest));

            var userManifest = new PluginManifest
            {
                Id = "user-plug",
                Name = "中心插件",
                Version = "1.0.0",
                Entry = "User.exe",
                Platforms = [.. PluginPlatforms.Official],
                Menus = [new PluginMenuSpec { Id = "main", Title = "中心插件 - 主页" }]
            };
            File.WriteAllText(Path.Combine(userPlugDir, "manifest.json"), JsonSerializer.Serialize(userManifest));

            var svc = new MarketplaceService(appBaseDir, userDataDir);
            var installed = svc.ScanInstalledPlugins(new Dictionary<string, bool>
            {
                ["bundled-plug"] = true,
                ["user-plug"] = true
            });

            Assert.Single(installed);
            Assert.Equal("user-plug", installed[0].Manifest.Id);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }
}
