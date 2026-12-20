using System.Runtime.InteropServices;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Platform;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>平台标识、清单 platforms / entry 换算、插件源 schema v3 的按平台选包。</summary>
public class PluginPlatformsTests
{
    [Fact]
    public void CurrentRid_MatchesOperatingSystemAndArchitecture()
    {
        var rid = PluginPlatforms.CurrentRid;
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        Assert.StartsWith(os + "-", rid);
        Assert.Equal(rid, PluginPlatforms.Compute(RuntimeInformation.ProcessArchitecture));
        Assert.EndsWith("-x64", PluginPlatforms.Compute(Architecture.X64));
        Assert.EndsWith("-arm64", PluginPlatforms.Compute(Architecture.Arm64));
        Assert.Equal(rid, PlatformInfo.Rid);
        Assert.Equal(HostOsInfo.Current, HostOsInfo.FromRid(rid));
    }

    [Theory]
    [InlineData("win", Architecture.X64, "win-x64")]
    [InlineData("win", Architecture.Arm64, "win-arm64")]
    [InlineData("osx", Architecture.Arm64, "osx-arm64")]
    [InlineData(" Linux ", Architecture.X64, "linux-x64")]
    [InlineData("linux", Architecture.Arm64, "linux-arm64")]
    public void Compose_BuildsRidFromOsAndArchitecture(string os, Architecture arch, string expected)
    {
        Assert.Equal(expected, PluginPlatforms.Compose(os, arch));
        Assert.Contains(expected, PluginPlatforms.Official);
    }

    [Theory]
    [InlineData("win-x64", HostOs.Windows)]
    [InlineData("win-arm64", HostOs.Windows)]
    [InlineData("WIN-arm64", HostOs.Windows)]
    [InlineData("linux-x64", HostOs.Linux)]
    [InlineData("linux-arm64", HostOs.Linux)]
    [InlineData("osx-arm64", HostOs.MacOS)]
    [InlineData(" osx-x64 ", HostOs.MacOS)]
    public void HostOsFromRid(string rid, HostOs expected)
    {
        Assert.Equal(expected, HostOsInfo.FromRid(rid));
    }

    [Fact]
    public void HostOsFromRid_RejectsUnknown()
    {
        Assert.Throws<ArgumentException>(() => HostOsInfo.FromRid("freebsd-x64"));
    }

    [Fact]
    public void Platforms_MustBeDeclared_AndCompareCaseInsensitively()
    {
        // 未声明 platforms：不支持任何平台（不再默认 win-x64）
        Assert.Empty(PluginPlatforms.Effective(null));
        Assert.Empty(PluginPlatforms.Effective([]));
        foreach (var rid in PluginPlatforms.Official)
        {
            Assert.False(PluginPlatforms.Supports(null, rid));
            Assert.False(PluginPlatforms.Supports([], rid));
        }
        Assert.Contains("platforms", PluginPlatforms.DescribeDeclared(null));
        Assert.Equal("win-x64、linux-x64", PluginPlatforms.DescribeDeclared(["win-x64", " linux-x64 "]));
        Assert.True(PluginPlatforms.Supports([" Linux-X64 "], "linux-x64"));
        Assert.False(PluginPlatforms.Supports(["osx-x64"], "osx-arm64"));
        Assert.Equal(["win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64"], PluginPlatforms.Official);
        Assert.Equal("win-arm64", PluginPlatforms.WinArm64);
        Assert.True(PluginPlatforms.IsWindowsRid("win-x64"));
        Assert.True(PluginPlatforms.IsWindowsRid("win-arm64"));
        Assert.False(PluginPlatforms.IsWindowsRid("linux-x64"));
    }

    [Fact]
    public void CompatibleRids_OnlyWinArm64FallsBackToWinX64()
    {
        Assert.Equal(["win-arm64", "win-x64"], PluginPlatforms.CompatibleRids("win-arm64"));
        Assert.Equal(["win-arm64", "win-x64"], PluginPlatforms.CompatibleRids(" WIN-ARM64 "));
        Assert.Equal(["win-x64"], PluginPlatforms.CompatibleRids("win-x64"));
        Assert.Equal(["linux-x64"], PluginPlatforms.CompatibleRids("linux-x64"));
        Assert.Equal(["linux-arm64"], PluginPlatforms.CompatibleRids("linux-arm64"));
        Assert.Equal(["osx-arm64"], PluginPlatforms.CompatibleRids("osx-arm64"));
        Assert.Equal(["osx-x64"], PluginPlatforms.CompatibleRids("osx-x64"));
    }

    [Fact]
    public void ResolvePackageRid_PrefersExactRid_AndWinArm64FallsBackToWinX64()
    {
        // 声明了 win-arm64 就用 win-arm64
        Assert.Equal("win-arm64", PluginPlatforms.ResolvePackageRid(["win-x64", "win-arm64"], "win-arm64"));
        Assert.Equal("win-arm64", PluginPlatforms.ResolvePackageRid([" Win-ARM64 "], "win-arm64"));
        // 只声明 win-x64：win-arm64 上用 win-x64 包（x64 仿真）；未声明 platforms 时不支持任何平台
        Assert.Equal("win-x64", PluginPlatforms.ResolvePackageRid(["win-x64", "linux-x64"], "win-arm64"));
        Assert.Null(PluginPlatforms.ResolvePackageRid(null, "win-arm64"));
        Assert.Null(PluginPlatforms.ResolvePackageRid([], "win-arm64"));
        Assert.False(PluginPlatforms.Supports(null, "win-arm64"));
        Assert.True(PluginPlatforms.Supports(["win-x64"], "win-arm64"));
        Assert.True(PluginPlatforms.IsEmulatedFallback(PluginPlatforms.ResolvePackageRid(["win-x64"], "win-arm64"), "win-arm64"));
        Assert.False(PluginPlatforms.IsEmulatedFallback(PluginPlatforms.ResolvePackageRid(["win-arm64"], "win-arm64"), "win-arm64"));
        Assert.False(PluginPlatforms.IsEmulatedFallback(null, "win-arm64"));

        // 其他平台不做任何回退
        Assert.Null(PluginPlatforms.ResolvePackageRid(["win-arm64"], "win-x64"));
        Assert.False(PluginPlatforms.Supports(["win-arm64"], "win-x64"));
        Assert.Null(PluginPlatforms.ResolvePackageRid(["osx-x64"], "osx-arm64"));
        Assert.Null(PluginPlatforms.ResolvePackageRid(["win-x64"], "linux-x64"));
        Assert.Null(PluginPlatforms.ResolvePackageRid(["linux-x64"], "linux-arm64"));
        Assert.Null(PluginPlatforms.ResolvePackageRid(["win-x64", "win-arm64"], "linux-arm64"));
        Assert.Equal("linux-arm64", PluginPlatforms.ResolvePackageRid([" Linux-ARM64 "], "linux-arm64"));
        Assert.Equal(PluginPlatforms.LinuxArm64, "linux-arm64");
        Assert.Null(PluginPlatforms.ResolvePackageRid(["linux-x64", "osx-arm64"], "win-arm64"));
        Assert.Null(PluginPlatforms.ResolvePackageRid(null, "win-x64"));
        Assert.False(PluginPlatforms.IsEmulatedFallback("win-x64", "win-x64"));
    }

    [Fact]
    public void ResolvePackage_WinArm64_UsesArm64PackageOrFallsBackToX64()
    {
        var both = new RegistryPluginEntry
        {
            Packages = new Dictionary<string, RegistryPackage>
            {
                ["win-x64"] = new() { DownloadUrl = "p-win-x64.zip", Sha256 = "x" },
                [" WIN-ARM64 "] = new() { DownloadUrl = "p-win-arm64.zip", Sha256 = "a" }
            }
        };
        Assert.Equal("a", both.ResolvePackage("win-arm64")!.Sha256);
        Assert.Equal("win-arm64", both.ResolvePackageWithRid("win-arm64")!.Value.Rid);
        Assert.Equal("x", both.ResolvePackage("win-x64")!.Sha256);

        var x64Only = new RegistryPluginEntry
        {
            Packages = new Dictionary<string, RegistryPackage>
            {
                ["win-x64"] = new() { DownloadUrl = "p-win-x64.zip", Sha256 = "x" },
                ["win-arm64"] = new() { DownloadUrl = "", Sha256 = "empty" }, // 空地址视为不提供
                ["osx-x64"] = new() { DownloadUrl = "p-osx-x64.zip", Sha256 = "m" }
            }
        };
        var resolved = x64Only.ResolvePackageWithRid("win-arm64")!.Value;
        Assert.Equal("win-x64", resolved.Rid);
        Assert.Equal("x", resolved.Package.Sha256);
        Assert.Null(x64Only.ResolvePackage("osx-arm64")); // osx-arm64 不回退 osx-x64

        var arm64Only = new RegistryPluginEntry
        {
            Packages = new Dictionary<string, RegistryPackage> { ["win-arm64"] = new() { DownloadUrl = "p-win-arm64.zip" } }
        };
        Assert.Null(arm64Only.ResolvePackage("win-x64")); // win-x64 不使用 ARM64 包
        Assert.NotNull(arm64Only.ResolvePackage("win-arm64"));

    }

    [Theory]
    [InlineData("ClipboardShare")]
    [InlineData("MouseShare")]
    [InlineData("PeerSpeedTest")]
    [InlineData("ScreenShare")]
    public void OfficialPluginManifests_DeclareAllFivePlatformsInOfficialOrder(string pluginDir)
    {
        var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SourceFile())!, "..", "..", "plugins", pluginDir, "manifest.json"));
        var manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(path))!;
        Assert.Equal(PluginPlatforms.Official, manifest.Platforms);
        Assert.Equal(PluginRuntimes.HostDotnet, manifest.Runtime);
        Assert.EndsWith(".dll", PluginPlatforms.ResolveEntryFileName(manifest.Entry, PluginPlatforms.WinArm64), StringComparison.Ordinal);
    }

    private static string SourceFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    [Theory]
    [InlineData("ScreenShare.exe", "win-x64", "ScreenShare.exe")]
    [InlineData("ScreenShare", "win-x64", "ScreenShare.exe")]
    [InlineData("ScreenShare", "win-arm64", "ScreenShare.exe")]
    [InlineData("ScreenShare.exe", "win-arm64", "ScreenShare.exe")]
    [InlineData("run.cmd", "win-x64", "run.cmd")]
    [InlineData("ScreenShare.exe", "linux-x64", "ScreenShare")]
    [InlineData("ScreenShare.EXE", "osx-arm64", "ScreenShare")]
    [InlineData("ScreenShare", "osx-x64", "ScreenShare")]
    [InlineData(" Tool.exe ", "linux-x64", "Tool")]
    public void ResolveEntryFileName_MapsExePerPlatform(string entry, string rid, string expected)
    {
        Assert.Equal(expected, PluginPlatforms.ResolveEntryFileName(entry, rid));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("../Tool.exe")]
    [InlineData("bin/Tool")]
    [InlineData("bin\\Tool.exe")]
    public void ResolveEntryFileName_RejectsPaths(string entry)
    {
        Assert.Throws<InvalidDataException>(() => PluginPlatforms.ResolveEntryFileName(entry, "linux-x64"));
        Assert.Throws<InvalidDataException>(() => PluginPlatforms.ResolveEntryFileName(entry, "win-x64"));
    }

    [Fact]
    public void ManifestPlatforms_DeserializeFromJson()
    {
        var manifest = JsonSerializer.Deserialize<PluginManifest>("""
            { "id": "p", "name": "P", "entry": "P.exe", "platforms": ["win-x64", "linux-x64"], "menus": [] }
            """)!;
        Assert.Equal(["win-x64", "linux-x64"], manifest.Platforms);
        Assert.Null(JsonSerializer.Deserialize<PluginManifest>("""{ "id": "p" }""")!.Platforms);
    }

    [Fact]
    public void ResolvePackage_EntryWithoutPackages_IsNotInstallable()
    {
        // schema v2 的顶层 download_url / sha256 不再识别：没有 packages 的条目在任何平台都不可安装
        var v2 = JsonSerializer.Deserialize<RegistryPluginEntry>("""
            { "id": "p", "download_url": "packages/p-1.0.0.zip", "sha256": "abc", "size_bytes": 42 }
            """)!;
        foreach (var rid in PluginPlatforms.Official)
        {
            Assert.Null(v2.ResolvePackage(rid));
        }
        Assert.Empty(v2.GetSupportedPlatforms());
        Assert.Null(new RegistryPluginEntry().ResolvePackage("win-x64"));

        // 没有 packages 时 GetSupportedPlatforms 取 platforms（本地导入的插件在界面里这样表示），但仍不可安装
        var local = new RegistryPluginEntry { Platforms = ["win-x64", "linux-x64"] };
        Assert.Equal(["win-x64", "linux-x64"], local.GetSupportedPlatforms());
        Assert.Null(local.ResolvePackage("win-x64"));
    }

    [Fact]
    public void ResolvePackage_V3Packages_SelectByRid()
    {
        var entry = JsonSerializer.Deserialize<RegistryPluginEntry>("""
            {
              "id": "screen-share",
              "download_url": "packages/screen-share-2.0.0-win-x64.zip",
              "sha256": "top",
              "platforms": ["win-x64", "linux-x64", "osx-arm64"],
              "packages": {
                "win-x64": { "download_url": "packages/screen-share-2.0.0-win-x64.zip", "sha256": "w", "size_bytes": 1 },
                "Linux-X64": { "download_url": "packages/screen-share-2.0.0-linux-x64.zip", "sha256": "l", "size_bytes": 2 },
                "osx-arm64": { "download_url": "", "sha256": "m" }
              }
            }
            """)!;

        Assert.Equal("w", entry.ResolvePackage("win-x64")!.Sha256);
        var linux = entry.ResolvePackage("linux-x64")!;
        Assert.Equal("packages/screen-share-2.0.0-linux-x64.zip", linux.DownloadUrl);
        Assert.Equal("l", linux.Sha256);
        Assert.Equal(2, linux.SizeBytes);
        // 空地址的包视为不提供；有 packages 时不回退到顶层 download_url
        Assert.Null(entry.ResolvePackage("osx-arm64"));
        Assert.Null(entry.ResolvePackage("osx-x64"));
        Assert.Equal(["win-x64", "Linux-X64"], entry.GetSupportedPlatforms());
    }

    [Fact]
    public void PipeEndpoint_ArgumentRoundTrips()
    {
        Assert.Equal(@"\\.\pipe\easytier_ext_ipc_1", PipeEndpoint.ToArgument("easytier_ext_ipc_1"));
        Assert.Equal("easytier_ext_ipc_1", PipeEndpoint.NormalizeName(PipeEndpoint.ToArgument("easytier_ext_ipc_1")));
        Assert.Equal("x", PipeEndpoint.NormalizeName("//./pipe/x"));
        Assert.Equal("x", PipeEndpoint.NormalizeName(" x "));
    }
}
