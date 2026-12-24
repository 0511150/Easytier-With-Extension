using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>插件进程意外退出 / 启动失败后，宿主记下原因（插件页面据此显示“插件已退出 · 重新启动”）。</summary>
public class PluginExitStateTests
{
    [Fact]
    public async Task PluginThatExits_RecordsReason_ClearedByStop()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), $"et_exit_{Guid.NewGuid():N}");
        var pluginDir = Path.Combine(root, "plugins", "crashy");
        Directory.CreateDirectory(pluginDir);
        // where.exe 不认识宿主传的参数，立即以非零代码退出：模拟启动即崩溃的插件
        File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), Path.Combine(pluginDir, "crashy.exe"));
        var manifest = new PluginManifest { Id = "crashy", Name = "Crashy", Version = "1.0.0", Entry = "crashy.exe", Platforms = [PluginPlatforms.CurrentRid] };
        try
        {
            using var guard = ChildProcessGuard.CreateForCurrentPlatform();
            var networks = new List<HostNetworkStatus>();
            await using var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
            await using var pm = new PluginManager(guard, () => networks, _ => [], discovery, new Bridge(),
                "et_exit_" + Guid.NewGuid().ToString("N")[..10], root);
            pm.SetInstalledPlugins([new InstalledPluginInfo { Manifest = manifest, DirectoryPath = pluginDir, Enabled = true }]);

            Assert.Null(pm.GetLastFailure("crashy"));
            await pm.StartPluginAsync("crashy");
            Assert.True(await TestWait.UntilAsync(() => pm.GetRunningDuration("crashy") is null && pm.GetLastFailure("crashy") is not null, TimeSpan.FromSeconds(10)));
            Assert.StartsWith("插件已退出（退出代码 0x", pm.GetLastFailure("crashy"));

            // 手动停止（例如在插件中心停用）不算故障
            await pm.StopPluginAsync("crashy");
            Assert.Null(pm.GetLastFailure("crashy"));

            // 入口不存在：启动失败的原因也记下
            File.Delete(Path.Combine(pluginDir, "crashy.exe"));
            await Assert.ThrowsAsync<FileNotFoundException>(() => pm.StartPluginAsync("crashy"));
            Assert.StartsWith("启动失败：", pm.GetLastFailure("crashy"));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task JsonRpcPipeConnection_RecordsDisconnectReason_OnEof()
    {
        using var ms = new MemoryStream();
        await using var conn = new JsonRpcPipeConnection(ms);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.Disconnected += () => disconnected.TrySetResult();
        conn.Start(null, null);

        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("EOF", conn.DisconnectReason ?? string.Empty);
    }

    private sealed class Bridge : IHostUiBridge
    {
        public void OnPluginMenusChanged() { }
        public void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema) { }
        public void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values) { }
        public void OnPluginNavigateRequested(string pluginId, string menuId) { }
        public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId) => Task.FromResult(new UiGetViewportHostResult());
    }
}
