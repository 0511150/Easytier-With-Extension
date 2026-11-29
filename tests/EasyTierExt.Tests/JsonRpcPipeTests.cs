using System.IO.Pipes;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>
/// 宿主与插件之间的 JSON-RPC 管道。Windows 上是命名管道；Linux / macOS 上 .NET 把同名管道映射为临时目录下的
/// Unix Domain Socket，插件按宿主传来的 <c>--pipe</c> 参数（<see cref="PluginManager.PipeFullName"/>）换算出同一个短名称即可连上。
/// </summary>
public class JsonRpcPipeTests
{
    private static List<HostNetworkStatus> TestNetworks() =>
    [
        new() { NetworkId = "net1", NetworkName = "test", DisplayName = "测试", Running = true, Ipv4 = "10.144.144.1" }
    ];

    /// <summary>
    /// 测试用管道名。保持简短：Unix 上套接字路径为 $TMPDIR/CoreFxPipe_&lt;name&gt;，
    /// macOS 的 $TMPDIR 本身就有约 50 个字符，而套接字路径上限是 104 字节。
    /// </summary>
    private static string NewPipeName() => $"et_rpc_{Guid.NewGuid():N}"[..23];

    /// <summary>按插件的方式连接：只拿到宿主的 --pipe 参数，用 <see cref="PipeEndpoint.NormalizeName"/> 换算管道名。</summary>
    private static async Task<NamedPipeClientStream> ConnectAsPluginAsync(PluginManager pm)
    {
        var pipe = new NamedPipeClientStream(".", PipeEndpoint.NormalizeName(pm.PipeFullName), PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(3000);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    [Fact]
    public async Task PluginHandshake_Schema_UpdateValues_And_UiAction_RoundTrip()
    {
        using var guard = ChildProcessGuard.CreateForCurrentPlatform();
        var networks = TestNetworks();
        await using var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
        var bridge = new FakeBridge();
        var pipeName = NewPipeName();
        await using var pm = new PluginManager(guard, () => networks, _ => [], discovery, bridge, pipeName);
        Assert.Equal(PipeEndpoint.ToArgument(pipeName), pm.PipeFullName);
        pm.StartServer();
        pm.RegisterExpectedTokenForExternalClient("demo", "secret-tok");

        using var clientPipe = await ConnectAsPluginAsync(pm);
        await using var conn = new JsonRpcPipeConnection(clientPipe);
        var receivedAction = new TaskCompletionSource<EventUiActionParams>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.Start(null, (method, @params) =>
        {
            if (method == IpcMethods.EventUiAction && @params is not null)
            {
                receivedAction.TrySetResult(@params.Value.Deserialize<EventUiActionParams>(IpcJsonContext.Options)!);
            }
            return Task.CompletedTask;
        });

        var hello = await conn.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams
        {
            PluginId = "demo",
            Token = "secret-tok"
        });
        Assert.Equal(EasyTierExt.HostCore.Update.ClientUpdateService.GetCurrentVersion(), hello?.HostVersion);

        var nets = await conn.SendRequestAsync<List<HostNetworkStatus>>(IpcMethods.HostGetNetworks);
        Assert.Single(nets!);
        Assert.Equal("10.144.144.1", nets![0].Ipv4);

        await conn.SendRequestAsync<object>(IpcMethods.UiSetSchema, new UiSetSchemaParams
        {
            MenuId = "main",
            Schema = new UiPageSchema { Sections = [new UiSection { Id = "s1", Title = "S1" }] }
        });
        Assert.NotNull(pm.GetMenuSchema("demo", "main"));

        await conn.SendRequestAsync<object>(IpcMethods.UiUpdateValues, new UiUpdateValuesParams
        {
            MenuId = "main",
            Values = new Dictionary<string, JsonElement> { ["k1"] = JsonSerializer.SerializeToElement("v1") }
        });
        Assert.Equal("v1", pm.GetMenuValues("demo", "main")!["k1"].GetString());

        await pm.SendUiActionAsync("demo", new EventUiActionParams { MenuId = "main", Key = "btn", Action = "click" });
        var act = await receivedAction.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("btn", act.Key);
    }

    [Fact]
    public async Task StopPlugin_SendsShutdown_ThenClosesPipe_SoPluginCanExit()
    {
        using var guard = ChildProcessGuard.CreateForCurrentPlatform();
        var networks = TestNetworks();
        await using var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
        await using var pm = new PluginManager(guard, () => networks, _ => [], discovery, new FakeBridge(), NewPipeName());
        pm.StartServer();
        pm.RegisterExpectedTokenForExternalClient("demo", "tok");

        using var clientPipe = await ConnectAsPluginAsync(pm);
        await using var conn = new JsonRpcPipeConnection(clientPipe);
        var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // 插件在管道断开时自行退出：Unix 上宿主被强制结束时子进程不会随之结束，只能靠这一点
        conn.Disconnected += () => disconnected.TrySetResult();
        conn.Start(null, (method, _) =>
        {
            if (method == IpcMethods.EventShutdown) shutdown.TrySetResult();
            return Task.CompletedTask;
        });

        await conn.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams { PluginId = "demo", Token = "tok" });

        await pm.StopPluginAsync("demo");
        await shutdown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Handshake_WithWrongToken_IsRejected()
    {
        using var guard = ChildProcessGuard.CreateForCurrentPlatform();
        var networks = TestNetworks();
        await using var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
        await using var pm = new PluginManager(guard, () => networks, _ => [], discovery, new FakeBridge(), NewPipeName());
        pm.StartServer();
        pm.RegisterExpectedTokenForExternalClient("demo", "right");

        using var clientPipe = await ConnectAsPluginAsync(pm);
        await using var conn = new JsonRpcPipeConnection(clientPipe);
        conn.Start(null, (_, _) => Task.CompletedTask);

        await Assert.ThrowsAnyAsync<Exception>(() => conn.SendRequestAsync<PluginHelloResult>(
            IpcMethods.PluginHello, new PluginHelloParams { PluginId = "demo", Token = "wrong" }).WaitAsync(TimeSpan.FromSeconds(5)));

        // 未通过握手的连接不能调用其他方法
        await Assert.ThrowsAnyAsync<Exception>(() => conn.SendRequestAsync<object>(IpcMethods.UiSetSchema, new UiSetSchemaParams
        {
            MenuId = "main",
            Schema = new UiPageSchema()
        }).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(pm.GetMenuSchema("demo", "main"));
    }

    [Fact]
    public async Task PluginClient_WithPipeEndpointClientOptions_ConnectsAndHandshakes()
    {
        using var guard = ChildProcessGuard.CreateForCurrentPlatform();
        var networks = TestNetworks();
        await using var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
        await using var pm = new PluginManager(guard, () => networks, _ => [], discovery, new FakeBridge(), NewPipeName());
        pm.StartServer();
        pm.RegisterExpectedTokenForExternalClient("demo", "tok");

        // 官方插件的连接方式：Linux / macOS 上带 CurrentUserOnly（校验宿主属于当前用户）
        using var pipe = PipeEndpoint.CreateClient(PipeEndpoint.NormalizeName(pm.PipeFullName));
        await pipe.ConnectAsync(3000);
        await using var conn = new JsonRpcPipeConnection(pipe);
        conn.Start(null, (_, _) => Task.CompletedTask);
        var hello = await conn.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams { PluginId = "demo", Token = "tok" })
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(hello);
    }

    [Fact]
    public async Task DefaultHostPipeName_IsPidOnWindows_AndRandomizedOnUnix()
    {
        using var guard = ChildProcessGuard.CreateForCurrentPlatform();
        var networks = TestNetworks();
        await using var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
        await using var pm = new PluginManager(guard, () => networks, _ => [], discovery, new FakeBridge());
        var name = PipeEndpoint.NormalizeName(pm.PipeFullName);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal($"easytier_ext_ipc_{Environment.ProcessId}", name); // 与 1.x 相同
        }
        else
        {
            Assert.Matches($"^easytier_ext_ipc_{Environment.ProcessId}_[0-9a-f]{{12}}$", name);
        }
    }

    private sealed class FakeBridge : IHostUiBridge
    {
        public void OnPluginMenusChanged() { }
        public void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema) { }
        public void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values) { }
        public void OnPluginNavigateRequested(string pluginId, string menuId) { }
        public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId) =>
            Task.FromResult(new UiGetViewportHostResult { Hwnd = 12345, Width = 800, Height = 600 });
    }
}
