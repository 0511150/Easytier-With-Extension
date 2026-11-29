using System.IO.Compression;
using System.Text.Json;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>插件中心的平台处理：按 RID 选择插件包、清单 platforms 校验、入口文件名换算与可执行位。</summary>
public class MarketplacePlatformTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"et_mkt_plat_{Guid.NewGuid():N}");

    public MarketplacePlatformTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static PluginManifest Manifest(string id, string entry, List<string>? platforms) => new()
    {
        Id = id,
        Name = "跨平台插件",
        Version = "1.0.0",
        Entry = entry,
        Platforms = platforms,
        Menus = [new PluginMenuSpec { Id = "main", Title = "跨平台插件 - 主页" }]
    };

    /// <summary>生成插件 zip：manifest.json + 指定文件，返回 zip 路径。</summary>
    private string MakeZip(string name, PluginManifest manifest, params string[] files)
    {
        var src = Path.Combine(_root, "src_" + name);
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "manifest.json"), JsonSerializer.Serialize(manifest));
        foreach (var f in files)
        {
            File.WriteAllText(Path.Combine(src, f), "bin:" + name);
        }
        var market = Path.Combine(_root, "market");
        Directory.CreateDirectory(market);
        var zip = Path.Combine(market, name + ".zip");
        ZipFile.CreateFromDirectory(src, zip);
        return zip;
    }

    private string RegistryPath => Path.Combine(_root, "market", "registry.json");

    [Fact]
    public async Task InstallFromRegistry_SelectsPackageForRid_AndResolvesEntryWithoutExe()
    {
        var platforms = new List<string> { "win-x64", "linux-x64" };
        var winZip = MakeZip("plug-win", Manifest("cross-plug", "Cross.exe", platforms), "Cross.exe");
        var linuxZip = MakeZip("plug-linux", Manifest("cross-plug", "Cross.exe", platforms), "Cross");
        var entry = new RegistryPluginEntry
        {
            Id = "cross-plug",
            Name = "跨平台插件",
            Platforms = platforms,
            Packages = new Dictionary<string, RegistryPackage>
            {
                ["win-x64"] = new() { DownloadUrl = "plug-win.zip", Sha256 = MarketplaceService.ComputeSha256(winZip) },
                [" Linux-X64 "] = new() { DownloadUrl = "plug-linux.zip", Sha256 = MarketplaceService.ComputeSha256(linuxZip) }
            }
        };

        var linuxSvc = new MarketplaceService(_root, Path.Combine(_root, "linux-data"), "linux-x64");
        Assert.Equal("linux-x64", linuxSvc.Rid);
        await linuxSvc.InstallFromRegistryAsync(entry, RegistryPath);
        var linuxEntry = Path.Combine(linuxSvc.PluginsRoot, "cross-plug", "Cross");
        Assert.Equal("bin:plug-linux", File.ReadAllText(linuxEntry));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(linuxEntry).HasFlag(UnixFileMode.UserExecute));
        }

        var winSvc = new MarketplaceService(_root, Path.Combine(_root, "win-data"), "win-x64");
        await winSvc.InstallFromRegistryAsync(entry, RegistryPath);
        Assert.Equal("bin:plug-win", File.ReadAllText(Path.Combine(winSvc.PluginsRoot, "cross-plug", "Cross.exe")));

        // 校验所选平台包的 sha256
        entry.Packages!["win-x64"].Sha256 = "0000";
        await Assert.ThrowsAsync<InvalidDataException>(() => winSvc.InstallFromRegistryAsync(entry, RegistryPath));
    }

    [Fact]
    public async Task InstallFromRegistry_WithoutPackageForRid_ThrowsUnsupportedPlatform()
    {
        MakeZip("only-win", Manifest("win-only", "W.exe", ["win-x64"]), "W.exe");
        var v3 = new RegistryPluginEntry
        {
            Id = "win-only",
            Name = "仅 Windows",
            Packages = new Dictionary<string, RegistryPackage> { ["win-x64"] = new() { DownloadUrl = "only-win.zip" } }
        };
        var mac = new MarketplaceService(_root, Path.Combine(_root, "mac-data"), "osx-arm64");
        var ex = await Assert.ThrowsAsync<PlatformNotSupportedException>(() => mac.InstallFromRegistryAsync(v3, RegistryPath));
        Assert.Equal("该插件暂不支持当前平台（osx-arm64）。", ex.Message);

        // 没有 packages 的条目（schema v2 只有顶层 download_url）在任何平台都不能安装
        var v2 = JsonSerializer.Deserialize<RegistryPluginEntry>("""{ "id": "win-only", "name": "仅 Windows", "download_url": "only-win.zip" }""")!;
        var win = new MarketplaceService(_root, Path.Combine(_root, "win-data"), "win-x64");
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => win.InstallFromRegistryAsync(v2, RegistryPath));
    }

    [Fact]
    public async Task InstallFromRegistry_WinArm64_PrefersArm64Package_ElseInstallsX64Package()
    {
        var platforms = new List<string> { "win-x64", "win-arm64" };
        var x64Zip = MakeZip("arm-x64", Manifest("arm-plug", "Arm.exe", platforms), "Arm.exe");
        var armZip = MakeZip("arm-arm64", Manifest("arm-plug", "Arm.exe", platforms), "Arm.exe");
        var entry = new RegistryPluginEntry
        {
            Id = "arm-plug",
            Name = "跨平台插件",
            Platforms = platforms,
            Packages = new Dictionary<string, RegistryPackage>
            {
                ["win-x64"] = new() { DownloadUrl = "arm-x64.zip", Sha256 = MarketplaceService.ComputeSha256(x64Zip) },
                ["win-arm64"] = new() { DownloadUrl = "arm-arm64.zip", Sha256 = MarketplaceService.ComputeSha256(armZip) }
            }
        };
        var arm = new MarketplaceService(_root, Path.Combine(_root, "arm-data"), "win-arm64");
        await arm.InstallFromRegistryAsync(entry, RegistryPath);
        Assert.Equal("bin:arm-arm64", File.ReadAllText(Path.Combine(arm.PluginsRoot, "arm-plug", "Arm.exe")));

        // 没有 win-arm64 包：安装 win-x64 包（x64 仿真运行）
        entry.Packages!.Remove("win-arm64");
        await arm.InstallFromRegistryAsync(entry, RegistryPath);
        Assert.Equal("bin:arm-x64", File.ReadAllText(Path.Combine(arm.PluginsRoot, "arm-plug", "Arm.exe")));


        // win-x64 不使用 ARM64 包；osx-arm64 不回退 osx-x64
        var armOnly = new RegistryPluginEntry
        {
            Id = "arm-plug",
            Name = "跨平台插件",
            Packages = new Dictionary<string, RegistryPackage> { ["win-arm64"] = new() { DownloadUrl = "arm-arm64.zip" } }
        };
        var x64 = new MarketplaceService(_root, Path.Combine(_root, "x64-data"), "win-x64");
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => x64.InstallFromRegistryAsync(armOnly, RegistryPath));
        var intelOnly = new RegistryPluginEntry
        {
            Id = "arm-plug",
            Name = "跨平台插件",
            Packages = new Dictionary<string, RegistryPackage> { ["osx-x64"] = new() { DownloadUrl = "arm-x64.zip" } }
        };
        var mac = new MarketplaceService(_root, Path.Combine(_root, "mac-data"), "osx-arm64");
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => mac.InstallFromRegistryAsync(intelOnly, RegistryPath));
    }

    [Fact]
    public void InstallFromLocalZip_WinArm64_AcceptsX64OnlyManifests_ButWinX64RejectsArm64Only()
    {
        var x64Only = MakeZip("x64-local", Manifest("x64-local", "X.exe", ["win-x64"]), "X.exe");
        var arm = new MarketplaceService(_root, Path.Combine(_root, "arm-data"), "win-arm64");
        Assert.Equal("x64-local", arm.InstallFromLocalZip(x64Only).Id);
        Assert.True(File.Exists(Path.Combine(arm.PluginsRoot, "x64-local", "X.exe")));

        var armOnly = MakeZip("arm-local", Manifest("arm-local", "A.exe", ["win-arm64"]), "A.exe");
        var x64 = new MarketplaceService(_root, Path.Combine(_root, "x64-data"), "win-x64");
        var ex = Assert.Throws<PlatformNotSupportedException>(() => x64.InstallFromLocalZip(armOnly));
        Assert.Contains("win-arm64", ex.Message);
        Assert.Equal("arm-local", arm.InstallFromLocalZip(armOnly).Id);

        Assert.Equal("该插件没有 win-arm64 版，将安装 win-x64 版并以 x64 仿真运行。", MarketplaceService.EmulatedPackageMessage("win-arm64", "win-x64"));
    }

    [Fact]
    public void InstallFromLocalZip_ChecksManifestPlatforms()
    {
        var zip = MakeZip("win-only-local", Manifest("win-only-plug", "Win.exe", ["win-x64"]), "Win.exe");
        var linux = new MarketplaceService(_root, Path.Combine(_root, "linux-data"), "linux-x64");
        var ex = Assert.Throws<PlatformNotSupportedException>(() => linux.InstallFromLocalZip(zip));
        Assert.Contains("linux-x64", ex.Message);
        Assert.Contains("win-x64", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(linux.PluginsRoot, "win-only-plug")));

        var win = new MarketplaceService(_root, Path.Combine(_root, "win-data"), "win-x64");
        Assert.Equal("win-only-plug", win.InstallFromLocalZip(zip).Id);

        // 清单未声明 platforms：任何平台都拒绝（不再默认 win-x64）
        var undeclared = MakeZip("undeclared", Manifest("undeclared-plug", "U.exe", null), "U.exe");
        var undeclaredEx = Assert.Throws<PlatformNotSupportedException>(() => win.InstallFromLocalZip(undeclared));
        Assert.Contains("platforms", undeclaredEx.Message);
        Assert.False(Directory.Exists(Path.Combine(win.PluginsRoot, "undeclared-plug")));
    }

    [Fact]
    public void InstallFromLocalZip_RequiresPlatformEntryFile()
    {
        // 声明支持 Linux，但包里只有 Windows 的 .exe
        var zip = MakeZip("exe-only", Manifest("exe-only", "Tool.exe", ["win-x64", "linux-x64", "osx-arm64"]), "Tool.exe");
        var linux = new MarketplaceService(_root, Path.Combine(_root, "linux-data"), "linux-x64");
        var ex = Assert.Throws<InvalidDataException>(() => linux.InstallFromLocalZip(zip));
        Assert.Contains("Tool", ex.Message);

        var mac = MakeZip("mac-ok", Manifest("mac-ok", "Tool.exe", ["osx-arm64"]), "Tool");
        var macSvc = new MarketplaceService(_root, Path.Combine(_root, "mac-data"), "osx-arm64");
        macSvc.InstallFromLocalZip(mac);
        Assert.True(File.Exists(Path.Combine(macSvc.PluginsRoot, "mac-ok", "Tool")));
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("c:evil")]
    public void InstallFromLocalZip_RejectsIdsThatEscapePluginsDirectory(string id)
    {
        var zip = MakeZip("bad-id-" + Guid.NewGuid().ToString("N")[..6], Manifest(id, "X.exe", ["win-x64", "linux-x64", "osx-arm64", "osx-x64"]), "X.exe", "X");
        var svc = new MarketplaceService(_root, Path.Combine(_root, "data"), "win-x64");
        Assert.Throws<InvalidDataException>(() => svc.InstallFromLocalZip(zip));
        Assert.False(MarketplaceService.IsSafePluginId(id));
        Assert.Throws<InvalidDataException>(() => svc.UninstallPlugin(id));
    }

    [Fact]
    public void InstalledPluginInfo_ReportsPlatformSupport()
    {
        var supported = new InstalledPluginInfo { Manifest = Manifest("a", "A.exe", [.. PluginPlatforms.Official]), DirectoryPath = _root };
        Assert.True(supported.IsPlatformSupported);

        var other = PluginPlatforms.CurrentRid == "linux-x64" ? "osx-arm64" : "linux-x64";
        var unsupported = new InstalledPluginInfo { Manifest = Manifest("b", "B.exe", [other]), DirectoryPath = _root };
        Assert.False(unsupported.IsPlatformSupported);

        Assert.True(MarketplaceService.SupportsCurrentPlatform(new RegistryPluginEntry
        {
            Packages = new Dictionary<string, RegistryPackage> { [PluginPlatforms.CurrentRid] = new() { DownloadUrl = "x.zip" } }
        }));
        Assert.False(MarketplaceService.SupportsCurrentPlatform(new RegistryPluginEntry
        {
            Packages = new Dictionary<string, RegistryPackage> { [other] = new() { DownloadUrl = "x.zip" } }
        }));
    }
}
