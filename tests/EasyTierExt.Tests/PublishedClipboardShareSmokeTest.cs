using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

public class PublishedClipboardShareSmokeTest
{
    private const string PluginId = "clipboard-share";
    private const string ManifestEntry = "ClipboardShare.dll";

    [Fact]
    public async Task PublishedClipboardShareExe_Connects_RegistersSchemaAndLists_And_StopsCleanly()
    {
        var root = PublishedPluginSmoke.ResolvePluginRoot();
        if (PublishedPluginSmoke.FindPublishedEntry(root, PluginId, ManifestEntry) is null)
        {
            return; // 仅在打包脚本发布插件后运行
        }

        var tempDataRoot = Path.Combine(Path.GetTempPath(), $"et_smoke_data_{Guid.NewGuid():N}");
        try
        {
            using var guard = ChildProcessGuard.CreateForCurrentPlatform();
            var networks = new List<HostNetworkStatus>();
            await using var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
            var bridge = new SmokeBridge();
            await using var pm = new PluginManager(guard, () => networks, _ => [], discovery, bridge,
                PublishedPluginSmoke.NewPipeName(), tempDataRoot)
            {
                HostRunnerExecutable = PublishedPluginSmoke.ResolveHostRunner()
            };
            pm.StartServer();

            var installed = new MarketplaceService(root).ScanInstalledPlugins(new Dictionary<string, bool> { [PluginId] = true });
            Assert.Contains(installed, p => p.Manifest.Id == PluginId);
            Assert.True(installed.Single(p => p.Manifest.Id == PluginId).IsPlatformSupported, $"清单未声明当前平台 {PluginPlatforms.CurrentRid}");
            pm.SetInstalledPlugins(installed);

            await pm.StartPluginAsync(PluginId);
            var schema = await bridge.SchemaReady.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var items = schema.Sections.SelectMany(s => s.Items).ToList();
            Assert.Equal("btn_devices", schema.NetworkAction?.Key);
            Assert.DoesNotContain(items, i => i.Key == "devices_table" || i.Key == "btn_devices");
            Assert.Contains(items, i => i.Key == "history" && i.Type == "card_list");
            // 同步设置默认收起，由顶部“同步设置”按钮展开
            Assert.Contains(items, i => i.Key == "btn_settings" && i.Type is "button" or "icon_button");
            Assert.DoesNotContain(items, i => i.Key == "sync_enabled");

            // 启动后会推送一次设备表与历史
            Assert.True(await bridge.ListsPushed.Task.WaitAsync(TimeSpan.FromSeconds(10)));

            await pm.SendUiActionAsync(PluginId, new EventUiActionParams { MenuId = "main", Key = schema.NetworkAction!.Key, Action = "click" });
            var overlay = await bridge.DeviceOverlay.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(schema.NetworkAction.Key, overlay.Overlay);

            await pm.StopPluginAsync(PluginId);
            var dataDir = Path.Combine(tempDataRoot, "plugins_data", PluginId);
            Assert.True(File.Exists(Path.Combine(dataDir, "identity.json")));
            // 历史只在内存中，不写入磁盘
            Assert.DoesNotContain(Directory.GetFiles(dataDir), f => Path.GetFileName(f).Contains("history", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(tempDataRoot, true); } catch { }
        }
    }

    private sealed class SmokeBridge : IHostUiBridge
    {
        private bool _devices, _history;

        public TaskCompletionSource<UiPageSchema> SchemaReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ListsPushed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<UiSection> DeviceOverlay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnPluginMenusChanged() { }

        public void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema)
        {
            if (pluginId != PluginId || menuId != "main") return;
            SchemaReady.TrySetResult(schema);
            var section = schema.Sections.FirstOrDefault(s => s.Items.Any(i => i.Key == "devices_table" && i.Type == "table"));
            if (section is not null) DeviceOverlay.TrySetResult(section);
        }

        public void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values)
        {
            lock (this)
            {
                _devices |= values.ContainsKey("devices_table");
                _history |= values.ContainsKey("history");
                if (_devices && _history) ListsPushed.TrySetResult(true);
            }
        }

        public void OnPluginNavigateRequested(string pluginId, string menuId) { }

        public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId) =>
            Task.FromResult(new UiGetViewportHostResult());
    }
}
