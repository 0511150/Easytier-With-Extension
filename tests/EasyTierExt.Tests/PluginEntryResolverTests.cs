using System.IO.Compression;
using System.Text.Json;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>入口程序路径：entry 只能是文件名，按平台换算（非 Windows 去掉 .exe，Windows 无扩展名时补 .exe），不允许任何子路径。</summary>
public class PluginEntryResolverTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"et_entry_{Guid.NewGuid():N}");

    public PluginEntryResolverTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Theory]
    [InlineData("ScreenShare.exe", "win-x64", "ScreenShare.exe")]
    [InlineData("ScreenShare", "win-x64", "ScreenShare.exe")]
    [InlineData("ScreenShare.exe", "linux-x64", "ScreenShare")]
    [InlineData("ScreenShare.EXE", "osx-arm64", "ScreenShare")]
    public void FileNames_MapLikeResolveEntryFileName(string entry, string rid, string expected)
    {
        Assert.Equal(expected, PluginEntryResolver.ResolveRelativePath(entry, rid));
        Assert.Equal(PluginPlatforms.ResolveEntryFileName(entry, rid), PluginEntryResolver.ResolveRelativePath(entry, rid));
        var dir = Path.Combine(_root, "plug");
        Assert.Equal(Path.GetFullPath(Path.Combine(dir, expected)), PluginEntryResolver.ResolveFullPath(dir, entry, rid));
    }

    [Theory]
    [InlineData("bin\\MyPlugin.exe")]
    [InlineData("bin/MyPlugin.exe")]
    [InlineData("..\\Tool.exe")]
    [InlineData("bin\\..\\..\\Tool.exe")]
    [InlineData("\\bin\\Tool.exe")]
    [InlineData("/bin/Tool")]
    [InlineData("C:\\Windows\\System32\\cmd.exe")]
    [InlineData("C:/Tool.exe")]
    [InlineData("\\\\server\\share\\Tool.exe")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("")]
    public void SubPathsAndEscapes_AreRejectedOnEveryPlatform(string entry)
    {
        foreach (var rid in PluginPlatforms.Official)
        {
            Assert.Throws<InvalidDataException>(() => PluginEntryResolver.ResolveRelativePath(entry, rid));
            Assert.Throws<InvalidDataException>(() => PluginEntryResolver.ResolveFullPath(Path.Combine(_root, "plug"), entry, rid));
        }
    }

    [Fact]
    public void InstallFromLocalZip_RejectsSubdirectoryEntry_AndManifestWithoutPlatforms()
    {
        var manifest = new PluginManifest
        {
            Id = "subdir-entry",
            Name = "子目录入口",
            Version = "1.0.0",
            Entry = "bin\\Plugin.exe",
            Platforms = [.. PluginPlatforms.Official],
            Menus = [new PluginMenuSpec { Id = "main", Title = "子目录入口 - 主页" }]
        };
        var src = Path.Combine(_root, "src");
        Directory.CreateDirectory(Path.Combine(src, "bin"));
        File.WriteAllText(Path.Combine(src, "manifest.json"), JsonSerializer.Serialize(manifest));
        File.WriteAllText(Path.Combine(src, "bin", "Plugin.exe"), "bin");
        var zip = Path.Combine(_root, "subdir-entry.zip");
        ZipFile.CreateFromDirectory(src, zip);

        var win = new MarketplaceService(_root, Path.Combine(_root, "win-data"), "win-x64");
        Assert.Throws<InvalidDataException>(() => win.InstallFromLocalZip(zip));
        Assert.False(Directory.Exists(Path.Combine(win.PluginsRoot, "subdir-entry")));

        // 清单不声明 platforms：不支持任何平台，提示清单缺少 platforms
        manifest.Entry = "Plugin.exe";
        manifest.Platforms = null;
        var flat = Path.Combine(_root, "flat");
        Directory.CreateDirectory(flat);
        File.WriteAllText(Path.Combine(flat, "manifest.json"), JsonSerializer.Serialize(manifest));
        File.WriteAllText(Path.Combine(flat, "Plugin.exe"), "exe");
        var noPlatforms = Path.Combine(_root, "no-platforms.zip");
        ZipFile.CreateFromDirectory(flat, noPlatforms);
        var ex = Assert.Throws<PlatformNotSupportedException>(() => win.InstallFromLocalZip(noPlatforms));
        Assert.Contains("platforms", ex.Message);
    }
}
