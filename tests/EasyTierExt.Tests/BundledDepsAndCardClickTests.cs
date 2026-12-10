using System.Text.Json;
using ClipboardShare.Platform.Linux;
using EasyTierExt.Contracts.Models;
using EasyTierExt.PluginKit.Setup;
using ScreenShare.Platform.Unix;
using Xunit;

namespace EasyTierExt.Tests;

public class BundledDepsAndCardClickTests
{
    [Fact]
    public void BundledNative_FindTool_FindsToolInNativeBin()
    {
        var dir = Path.Combine(Path.GetTempPath(), "et-bundled-test-" + Guid.NewGuid().ToString("N"));
        var binDir = Path.Combine(dir, "native", "bin");
        Directory.CreateDirectory(binDir);
        try
        {
            var toolPath = Path.Combine(binDir, "xclip");
            File.WriteAllText(toolPath, "stub");

            var found = BundledNative.FindTool("xclip", dir, File.Exists);
            Assert.Equal(toolPath, found);
            Assert.Null(BundledNative.FindTool("missing-tool", dir, File.Exists));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void FfmpegLocator_PrefersBundledOverPath_AndOverrideOverBundled()
    {
        var bundled = "/opt/plugin/native/bin";
        var existing = new HashSet<string>(StringComparer.Ordinal)
        {
            "/custom/ffmpeg",
            "/opt/plugin/native/bin/ffmpeg",
            "/usr/bin/ffmpeg"
        };

        var fromBundled = FfmpegLocator.Resolve("ffmpeg", "/usr/bin", null, isWindows: false, existing.Contains, [bundled]);
        Assert.Equal("/opt/plugin/native/bin/ffmpeg", fromBundled);

        var fromOverride = FfmpegLocator.Resolve("ffmpeg", "/usr/bin", "/custom/ffmpeg", isWindows: false, existing.Contains, [bundled]);
        Assert.Equal("/custom/ffmpeg", fromOverride);

        existing.Remove("/opt/plugin/native/bin/ffmpeg");
        var fallbackToPath = FfmpegLocator.Resolve("ffmpeg", "/usr/bin", null, isWindows: false, existing.Contains, [bundled]);
        Assert.Equal("/usr/bin/ffmpeg", fallbackToPath);
    }

    [Fact]
    public void LinuxClipboardTools_PrefersBundledOverSystemPath()
    {
        var bundled = "/opt/plugin/native/bin";
        var existing = new HashSet<string>(StringComparer.Ordinal)
        {
            "/opt/plugin/native/bin/wl-paste",
            "/opt/plugin/native/bin/wl-copy",
            "/opt/plugin/native/bin/xclip",
            "/usr/bin/wl-paste",
            "/usr/bin/xclip"
        };

        var tools = LinuxClipboardTools.Find("/usr/bin", existing.Contains, [bundled]);
        Assert.Equal("/opt/plugin/native/bin/wl-paste", tools.WlPaste);
        Assert.Equal("/opt/plugin/native/bin/wl-copy", tools.WlCopy);
        Assert.Equal("/opt/plugin/native/bin/xclip", tools.Xclip);
        Assert.Null(tools.Xsel);
    }

    [Fact]
    public void UiFeatures_IncludesCardClick_AndSerializesCardAction()
    {
        Assert.Contains(UiFeatures.CardClick, UiFeatures.All);

        var item = new UiItem
        {
            Key = "history",
            Type = "card_list",
            CardAction = "copy"
        };
        string json = JsonSerializer.Serialize(item);
        Assert.Contains("\"card_action\":\"copy\"", json);

        var roundTrip = JsonSerializer.Deserialize<UiItem>(json);
        Assert.NotNull(roundTrip);
        Assert.Equal("copy", roundTrip!.CardAction);
    }
}
