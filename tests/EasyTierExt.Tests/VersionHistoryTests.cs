using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using EasyTierExt.App;
using EasyTierExt.HostCore.Configuration;
using McpShare;
using Xunit;

namespace EasyTierExt.Tests;

public class VersionHistoryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"et-history-{Guid.NewGuid():N}");
    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact]
    public void SnapshotsTrackUpdatesAndDowngradesOnlyAndKeepTen()
    {
        VersionHistory Record(string client, params PluginVersion[] plugins) =>
            new ClientConfigStore(_dir).ObserveVersions(client, plugins);
        var a = new PluginVersion("a", "A", "1");
        var b = new PluginVersion("b", "B", "2");
        Assert.Empty(Record("1").Previous);
        Assert.Empty(Record("1", a, b).Previous);
        Assert.Empty(Record("1", b, a).Previous);
        var changed = Record("1", a with { Version = "3" }, b with { Version = "4" });
        Assert.Equal([a, b], Assert.Single(changed.Previous).Before.Plugins);
        Assert.Single(Record("1", b with { Version = "4" }).Previous);
        Assert.Equal(2, Record("1", b).Previous.Length);
        for (int i = 2; i <= 14; ++i) Record(i.ToString(), b);
        var recent = Record("14", b);
        Assert.Equal(10, recent.Previous.Length);
        Assert.Equal("13", recent.Previous[0].Before.Client);
        Assert.Equal("4", recent.Previous[^1].Before.Client);
        Assert.All(recent.Previous, p => Assert.Equal(b, Assert.Single(p.Before.Plugins)));
    }

    [AvaloniaFact]
    public void HistoryAppearsAfterStartupAndShowsOldPlugin()
    {
        new ClientConfigStore(_dir).ObserveVersions("1.2.3", [new("example", "Example", "4.5.6")]);
        var main = NetworkAdvancedUiTests.OpenConfigPage(_dir);
        try
        {
            main.SelectNetworkConfigTab(MainWindow.NetworkTabClient);
            NetworkAdvancedUiTests.Pump(main);
            var labels = main.GetVisualDescendants().OfType<TextBlock>().Select(b => b.Text).ToList();
            Assert.True(labels.IndexOf("启动与授权") >= 0 && labels.IndexOf("版本历史") > labels.IndexOf("启动与授权"));
            var old = Assert.Single(main.GetVisualDescendants().OfType<Expander>(),
                e => (e.Header as TextBlock)?.Text?.Contains("1.2.3") == true);
            old.IsExpanded = true;
            NetworkAdvancedUiTests.Pump(main);
            Assert.Contains(old.GetVisualDescendants().OfType<TextBlock>(), b => b.Text == "v4.5.6");
        }
        finally { main.Close(); }
    }

    [AvaloniaFact]
    public async Task OldEditorCannotOverwriteNewConfig()
    {
        var main = NetworkAdvancedUiTests.OpenConfigPage(_dir, NetworkAdvancedUiTests.SampleToml);
        try
        {
            main.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, MainWindow.FileEditButtonTag))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            NetworkAdvancedUiTests.Pump(main);
            var editor = Assert.Single(main.OwnedWindows.OfType<TomlEditorWindow>());
            var profile = main.SelectedProfileForTest;
            NetworkConfigToml.Store(profile, profile.ConfigToml.Replace("Minecraft", "NewName"));
            await editor.SaveAsync();
            Assert.True(editor.ErrorText.IsVisible);
            Assert.Equal("NewName", profile.NetworkName);
        }
        finally { main.Close(); }
    }

    [Fact]
    public void FailedWriteLeavesLiveNetworkUnchanged()
    {
        var store = new ClientConfigStore(_dir);
        var profile = NetworkProfile.CreateNew("initial");
        NetworkConfigToml.Store(profile, NetworkAdvancedUiTests.SampleToml);
        var config = new ClientConfig { Networks = [profile] };
        Directory.CreateDirectory(Path.Combine(_dir, "config", "client.json"));
        var error = Record.Exception(() => store.SaveNetwork(config, profile,
            profile.ConfigToml.Replace("Minecraft", "NewName"), "edited", true));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Equal("initial", profile.DisplayName);
        Assert.False(profile.AutoStart);
        Assert.Equal("Minecraft", profile.NetworkName);
        Assert.Contains("Minecraft", profile.ConfigToml);
    }

    [Fact]
    public async Task FullRefreshRunsOnceAndConcurrentRequestsMerge()
    {
        var queue = new RefreshQueue();
        var calls = new List<bool>();
        Task Log(bool changed) { calls.Add(changed); return Task.CompletedTask; }
        await queue.RunAsync(false, Log);
        Assert.Equal([false], calls);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = queue.RunAsync(true, async changed => { calls.Add(changed); await release.Task; });
        await queue.RunAsync(false, Log);
        await queue.RunAsync(true, Log);
        release.SetResult();
        await first;
        Assert.Equal([false, true, false], calls);
    }

    [Fact]
    public void OfficialPluginVersionsMatchManifests()
    {
        static string Root([CallerFilePath] string file = "") => Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "plugins");
        foreach (var plugin in new[] { "ClipboardShare", "FileShare", "LanOptimizer", "McpShare", "MouseShare", "PeerSpeedTest", "RemoteEasyTier", "ScreenShare" })
        {
            var dir = Path.Combine(Root(), plugin);
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json")));
            var project = XDocument.Load(Path.Combine(dir, plugin + ".csproj"));
            Assert.Equal(manifest.RootElement.GetProperty("version").GetString(), project.Descendants("Version").Single().Value);
        }
    }

    [Fact]
    public void OfficialPluginManifestsDeclareNetworkTag()
    {
        static string Root([CallerFilePath] string file = "") => Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "plugins");
        var validNetworkTags = new HashSet<string>(StringComparer.Ordinal) { "公用网络", "专用网络", "无需网络" };
        var manifestFiles = Directory.GetFiles(Root(), "manifest.json", SearchOption.AllDirectories);
        Assert.NotEmpty(manifestFiles);
        foreach (var file in manifestFiles)
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(file));
            Assert.True(manifest.RootElement.TryGetProperty("tags", out var tagsProp) && tagsProp.ValueKind == JsonValueKind.Array,
                $"{file} is missing a tags array");
            var tags = tagsProp.EnumerateArray().Select(e => e.GetString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            Assert.Contains(tags, t => validNetworkTags.Contains(t!));
        }
    }
}
