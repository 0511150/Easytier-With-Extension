using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

public class PublishedPeerSpeedTestSmokeTest
{
    private const string PluginId = "peer-speedtest";
    private const string ManifestEntry = "PeerSpeedTest.dll";

    [Fact]
    public async Task PublishedPeerSpeedTestExe_Connects_RegistersSchemaAndTables_And_StopsCleanly()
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
            // 三平台同一份插件：清单必须声明当前平台
            Assert.True(installed.Single(p => p.Manifest.Id == PluginId).IsPlatformSupported, $"清单未声明当前平台 {PluginPlatforms.CurrentRid}");
            pm.SetInstalledPlugins(installed);

            await pm.StartPluginAsync(PluginId);
            var schema = await bridge.SchemaReady.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var keys = schema.Sections.SelectMany(s => s.Items.Concat(s.HeaderItems ?? [])).Select(i => i.Key).ToList();
            // 新主程序（声明全部 ui_features）使用状态驱动的新布局
            Assert.Contains("peers", keys);
            // 测速记录收进按钮浮层，未打开时页面上只有按钮
            Assert.Contains("btn_history", keys);
            Assert.DoesNotContain("history_table", keys);
            Assert.Contains("task", keys);
            Assert.Contains(schema.Sections.SelectMany(s => s.Items), i => i.Key == "chart" && i.Type == "chart");
            Assert.DoesNotContain("allow_incoming", keys);

            // 启动后会推送一次节点表与记录表
            var values = await bridge.TablesPushed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(values);

            await pm.StopPluginAsync(PluginId);
            Assert.True(Directory.Exists(Path.Combine(tempDataRoot, "plugins_data", PluginId)));
        }
        finally
        {
            try { Directory.Delete(tempDataRoot, true); } catch { }
        }
    }

    private sealed class SmokeBridge : IHostUiBridge
    {
        private bool _peers, _history;

        public TaskCompletionSource<UiPageSchema> SchemaReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> TablesPushed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnPluginMenusChanged() { }

        public void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema)
        {
            if (pluginId == PluginId && menuId == "main") SchemaReady.TrySetResult(schema);
        }

        public void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values)
        {
            lock (this)
            {
                _peers |= values.ContainsKey("peers");
                _history |= values.ContainsKey("history_table");
                if (_peers && _history) TablesPushed.TrySetResult(true);
            }
        }

        public void OnPluginNavigateRequested(string pluginId, string menuId) { }

        public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId) =>
            Task.FromResult(new UiGetViewportHostResult());
    }
}
