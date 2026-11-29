using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>宿主外壳能力：plugin.hello 的 features 声明，ui.pickFiles / ui.pickFolder 的菜单校验、标题清洗与转发。</summary>
public class PluginManagerPickerTests
{
    private const string PluginId = "pick-plug";

    private sealed class PickerBridge(bool supported) : IHostUiBridge
    {
        public ConcurrentQueue<(string MenuId, string? Title, bool Multiple)> FileRequests { get; } = new();
        public ConcurrentQueue<(string MenuId, string? Title)> FolderRequests { get; } = new();

        public void OnPluginMenusChanged() { }
        public void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema) { }
        public void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values) { }
        public void OnPluginNavigateRequested(string pluginId, string menuId) { }
        public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId) => Task.FromResult(new UiGetViewportHostResult());

        public IReadOnlyList<string> HostFeatureList => supported ? [HostFeatures.PickFiles, HostFeatures.PickFolder] : [];

        public Task<string[]> PickFilesAsync(string pluginId, string menuId, string? title, bool allowMultiple)
        {
            if (!supported) return Task.FromException<string[]>(new NotSupportedException("当前宿主不支持选择文件。"));
            FileRequests.Enqueue((menuId, title, allowMultiple));
            return Task.FromResult(title == "取消" ? Array.Empty<string>() : new[] { "/tmp/a.txt", "/tmp/b.txt" });
        }

        public Task<string?> PickFolderAsync(string pluginId, string menuId, string? title)
        {
            FolderRequests.Enqueue((menuId, title));
            return Task.FromResult<string?>(title == "取消" ? null : "/tmp/dl");
        }
    }

    private static async Task<(PluginManager Pm, JsonRpcPipeConnection Conn, PluginHelloResult Hello, Func<Task> Dispose)> StartAsync(PickerBridge bridge)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"et_pick_{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        var guard = new UnixChildProcessGuard(null, registerSignalHandlers: false);
        var networks = new List<HostNetworkStatus>();
        var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
        var pm = new PluginManager(guard, () => networks, _ => [], discovery, bridge, $"et_pk_{Guid.NewGuid():N}"[..20], temp);
        pm.StartServer();
        pm.SetInstalledPlugins([new InstalledPluginInfo
        {
            Manifest = new PluginManifest
            {
                Id = PluginId,
                Name = "选择",
                Entry = "Pick.exe",
                Platforms = [.. PluginPlatforms.Official],
                Menus = [new PluginMenuSpec { Id = "main", Title = "选择 - 主页" }]
            },
            DirectoryPath = temp,
            Enabled = true
        }]);
        pm.RegisterExpectedTokenForExternalClient(PluginId, "tok");
        var client = new NamedPipeClientStream(".", PipeEndpoint.NormalizeName(pm.PipeFullName), PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(5000);
        var conn = new JsonRpcPipeConnection(client);
        conn.Start(null, (_, _) => Task.CompletedTask);
        var hello = await conn.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams { PluginId = PluginId, Token = "tok" });
        return (pm, conn, hello!, async () =>
        {
            await conn.DisposeAsync();
            await client.DisposeAsync();
            await pm.DisposeAsync();
            await discovery.DisposeAsync();
            guard.Dispose();
            try { Directory.Delete(temp, true); } catch { }
        });
    }

    [Fact]
    public async Task Hello_DeclaresPickers_AndRequestsAreForwarded()
    {
        var bridge = new PickerBridge(supported: true);
        var (_, conn, hello, dispose) = await StartAsync(bridge);
        try
        {
            Assert.True(hello.HasFeature(HostFeatures.PickFiles));
            Assert.True(hello.HasFeature(HostFeatures.PickFolder));

            var files = await conn.SendRequestAsync<UiPickFilesResult>(IpcMethods.UiPickFiles,
                new UiPickFilesParams { MenuId = "main", Title = "选择\n文件‮", AllowMultiple = true });
            Assert.Equal(new[] { "/tmp/a.txt", "/tmp/b.txt" }, files!.Paths);
            Assert.True(bridge.FileRequests.TryDequeue(out var req));
            Assert.Equal(("main", "选择 文件", true), req);

            var cancelled = await conn.SendRequestAsync<UiPickFilesResult>(IpcMethods.UiPickFiles, new UiPickFilesParams { MenuId = "main", Title = "取消" });
            Assert.Empty(cancelled!.Paths);

            var folder = await conn.SendRequestAsync<UiPickFolderResult>(IpcMethods.UiPickFolder, new UiPickFolderParams { MenuId = "main" });
            Assert.Equal("/tmp/dl", folder!.Path);
            var noFolder = await conn.SendRequestAsync<UiPickFolderResult>(IpcMethods.UiPickFolder, new UiPickFolderParams { MenuId = "main", Title = "取消" });
            Assert.Null(noFolder?.Path);

            // 未声明的菜单不转发
            var err = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                conn.SendRequestAsync<UiPickFilesResult>(IpcMethods.UiPickFiles, new UiPickFilesParams { MenuId = "other" }));
            Assert.Contains("不属于", err.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                conn.SendRequestAsync<UiPickFolderResult>(IpcMethods.UiPickFolder, new UiPickFolderParams { MenuId = "other" }));
            Assert.DoesNotContain(bridge.FileRequests, r => r.MenuId == "other");
            Assert.DoesNotContain(bridge.FolderRequests, r => r.MenuId == "other");
        }
        finally
        {
            await dispose();
        }
    }

    [Fact]
    public async Task UnsupportedHost_OmitsFeatures_AndRejectsPicker()
    {
        var (_, conn, hello, dispose) = await StartAsync(new PickerBridge(supported: false));
        try
        {
            Assert.Null(hello.Features);
            Assert.False(hello.HasFeature(HostFeatures.PickFiles));
            var err = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                conn.SendRequestAsync<UiPickFilesResult>(IpcMethods.UiPickFiles, new UiPickFilesParams { MenuId = "main" }));
            Assert.Contains("不支持", err.Message);
        }
        finally
        {
            await dispose();
        }
    }
}
