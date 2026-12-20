using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

public class PublishedMouseShareSmokeTest
{
    private const string PluginId = "mouse-share";
    private const string ManifestEntry = "MouseShare.dll";

    [Fact]
    public async Task PublishedMouseShareExe_Connects_RegistersLayoutAndDevices_And_StopsCleanly()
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
            Assert.Contains(items, i => i.Key == "layout" && i.Type == "screen_layout");
            Assert.Equal("btn_devices", schema.NetworkAction?.Key);
            Assert.DoesNotContain(items, i => i.Key == "devices" || i.Key == "btn_devices");
            // 显示器设置改为在排列图里右键打开，初始页面不显示
            Assert.DoesNotContain(items, i => i.Key == "mon_scale");

            // 启动后推送排列与设备表；有显示器时第一项是本机（CI 环境可能没有显示器）
            var layout = await bridge.LayoutPushed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var screens = layout.GetProperty("screens");
            if (screens.GetArrayLength() > 0)
            {
                Assert.Equal("self", screens[0].GetProperty("tone").GetString());
            }

            await pm.SendUiActionAsync(PluginId, new EventUiActionParams { MenuId = "main", Key = schema.NetworkAction!.Key, Action = "click" });
            var overlay = await bridge.DeviceOverlay.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(schema.NetworkAction.Key, overlay.Overlay);

            await pm.StopPluginAsync(PluginId);
            var dataDir = Path.Combine(tempDataRoot, "plugins_data", PluginId);
            Assert.True(File.Exists(Path.Combine(dataDir, "settings.json")));
        }
        finally
        {
            try { Directory.Delete(tempDataRoot, true); } catch { }
        }
    }

    private sealed class SmokeBridge : IHostUiBridge
    {
        private bool _devices;
        private JsonElement? _layout;

        public TaskCompletionSource<UiPageSchema> SchemaReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<JsonElement> LayoutPushed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<UiSection> DeviceOverlay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnPluginMenusChanged() { }

        public void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema)
        {
            if (pluginId != PluginId || menuId != "main") return;
            SchemaReady.TrySetResult(schema);
            var section = schema.Sections.FirstOrDefault(s => s.Items.Any(i => i.Key == "devices" && i.Type == "table"));
            if (section is not null) DeviceOverlay.TrySetResult(section);
        }

        public void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values)
        {
            lock (this)
            {
                _devices |= values.ContainsKey("devices");
                if (values.TryGetValue("layout", out var l)) _layout = l.Clone();
                if (_devices && _layout is { } layout) LayoutPushed.TrySetResult(layout);
            }
        }

        public void OnPluginNavigateRequested(string pluginId, string menuId) { }

        public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId) =>
            Task.FromResult(new UiGetViewportHostResult());
    }
}
