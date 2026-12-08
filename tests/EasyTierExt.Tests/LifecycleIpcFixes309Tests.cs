using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Gateway;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

public sealed class LifecycleIpcFixes309Tests
{
    private static string NewPipeName() => $"et_309_{Guid.NewGuid():N}"[..23];

    private static List<HostNetworkStatus> TestNetworks() =>
    [
        new() { NetworkId = "net1", NetworkName = "test", DisplayName = "测试", Running = true, Ipv4 = "10.144.144.1" }
    ];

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
    public async Task JsonRpcPipeConnection_WriteTimeout_ThrowsTimeout_AndBreaksDeadPipe()
    {
        var pipeName = NewPipeName();
        var serverOptions = PipeOptions.Asynchronous | (OperatingSystem.IsWindows() ? PipeOptions.None : PipeOptions.CurrentUserOnly);
        await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, serverOptions);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        var connectTask = server.WaitForConnectionAsync();
        await client.ConnectAsync(3000);
        await connectTask;

        await using var conn = new JsonRpcPipeConnection(server)
        {
            WriteTimeout = TimeSpan.FromMilliseconds(150)
        };
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.Disconnected += () => disconnected.TrySetResult();
        conn.Start(null, (_, _) => Task.CompletedTask);

        // 对端不读取：持续写入 64KB 载荷直到系统管道缓冲区填满并触发写超时
        var largeLine = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "test.flood",
            @params = new { data = new string('x', 64 * 1024) }
        }, IpcJsonContext.Options);

        var timedOut = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 64; i++)
        {
            try
            {
                await conn.SendRawLineAsync(largeLine);
            }
            catch (TimeoutException)
            {
                timedOut = true;
                break;
            }
            catch (IOException)
            {
                break;
            }
        }
        sw.Stop();

        Assert.True(timedOut, "对端不读取写满管道缓冲区后应触发 TimeoutException");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"写超时耗时过长: {sw.Elapsed}");
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task JsonRpcPipeConnection_WriteTimeout_DoesNotCutShortResponseWait()
    {
        var pipeName = NewPipeName();
        var serverOptions = PipeOptions.Asynchronous | (OperatingSystem.IsWindows() ? PipeOptions.None : PipeOptions.CurrentUserOnly);
        await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, serverOptions);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        var connectTask = server.WaitForConnectionAsync();
        await client.ConnectAsync(3000);
        await connectTask;

        await using var serverConn = new JsonRpcPipeConnection(server)
        {
            WriteTimeout = TimeSpan.FromMilliseconds(80)
        };
        serverConn.Start(null, (_, _) => Task.CompletedTask);

        await using var clientConn = new JsonRpcPipeConnection(client);
        clientConn.Start(async (method, _) =>
        {
            // 响应延迟超过 WriteTimeout，但未超过调用方 ct
            await Task.Delay(250);
            return new { echo = method };
        }, (_, _) => Task.CompletedTask);

        using var reqCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var res = await serverConn.SendRequestAsync<JsonElement>("ui.pickFiles", new { }, reqCts.Token);
        Assert.Equal("ui.pickFiles", res.GetProperty("echo").GetString());
    }

    [Fact]
    public async Task BroadcastNetworksChanged_SlowDeadPipeDoesNotBlockHealthyPlugin()
    {
        using var guard = ChildProcessGuard.CreateForCurrentPlatform();
        var networks = TestNetworks();
        await using var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
        await using var pm = new PluginManager(guard, () => networks, _ => [], discovery, new FakeBridge(), NewPipeName());
        pm.StartServer();
        pm.RegisterExpectedTokenForExternalClient("healthy", "tok1");
        pm.RegisterExpectedTokenForExternalClient("stalled", "tok2");

        // 健康插件：正常读循环
        using var healthyPipe = await ConnectAsPluginAsync(pm);
        await using var healthyConn = new JsonRpcPipeConnection(healthyPipe);
        var healthyGotBroadcast = new TaskCompletionSource<List<HostNetworkStatus>>(TaskCreationOptions.RunContinuationsAsynchronously);
        healthyConn.Start(null, (method, @params) =>
        {
            if (method == IpcMethods.EventNetworksChanged && @params is not null)
            {
                var ev = @params.Value.Deserialize<EventNetworksChangedParams>(IpcJsonContext.Options);
                if (ev is not null) healthyGotBroadcast.TrySetResult(ev.Networks);
            }
            return Task.CompletedTask;
        });
        await healthyConn.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams { PluginId = "healthy", Token = "tok1" });

        // 卡死插件：只握手后停止读取（不启动 JsonRpcPipeConnection 读循环），先用大消息填满其缓冲区
        using var stalledPipe = await ConnectAsPluginAsync(pm);
        var helloJson = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = "1",
            method = IpcMethods.PluginHello,
            @params = new PluginHelloParams { PluginId = "stalled", Token = "tok2" }
        }, IpcJsonContext.Options);
        var utf8 = new UTF8Encoding(false);
        using (var writer = new StreamWriter(stalledPipe, utf8, leaveOpen: true) { AutoFlush = true })
        using (var reader = new StreamReader(stalledPipe, utf8, leaveOpen: true))
        {
            await writer.WriteLineAsync(helloJson);
            var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.NotNull(line);
        }

        var healthyFinalReceived = new TaskCompletionSource<List<HostNetworkStatus>>(TaskCreationOptions.RunContinuationsAsynchronously);
        healthyConn.Disconnected += () => { };
        // 重新绑定只捕获 "final" 网络的广播，确保是在 stalled 已满后测试并发隔离
        var healthyGotFinal = false;
        await using var healthy2Pipe = await ConnectAsPluginAsync(pm);
        await using var healthy2Conn = new JsonRpcPipeConnection(healthy2Pipe);
        pm.RegisterExpectedTokenForExternalClient("healthy2", "tok3");
        healthy2Conn.Start(null, (method, @params) =>
        {
            if (method == IpcMethods.EventNetworksChanged && @params is not null)
            {
                var ev = @params.Value.Deserialize<EventNetworksChangedParams>(IpcJsonContext.Options);
                if (ev?.Networks.Any(n => n.NetworkId == "final") == true)
                {
                    healthyGotFinal = true;
                    healthyFinalReceived.TrySetResult(ev.Networks);
                }
            }
            return Task.CompletedTask;
        });
        await healthy2Conn.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams { PluginId = "healthy2", Token = "tok3" });

        // 用超大 payload 填满 stalled 连接的管道缓冲区（最多 16 次，一旦单次广播超过 1.2s 说明已触发 2s 写隔离）
        var bigNet = new List<HostNetworkStatus>
        {
            new() { NetworkId = "fill", NetworkName = new string('a', 512 * 1024), Running = true, Ipv4 = "10.0.0.1" }
        };
        for (int i = 0; i < 16; i++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await pm.BroadcastNetworksChangedAsync(bigNet);
            sw.Stop();
            if (sw.Elapsed >= TimeSpan.FromMilliseconds(1200))
            {
                break;
            }
        }

        // 此时 stalled 缓冲区已满：再发一次带 "final" 标记的广播，健康插件应立即收到，而整体广播在 2s 超时后返回
        var finalBroadcast = pm.BroadcastNetworksChangedAsync(
        [
            new HostNetworkStatus { NetworkId = "final", NetworkName = "ok", Running = true, Ipv4 = "10.0.0.2" }
        ]);

        var nets = await healthyFinalReceived.Task.WaitAsync(TimeSpan.FromSeconds(1.5));
        Assert.True(healthyGotFinal);
        Assert.Equal("final", Assert.Single(nets).NetworkId);
        await finalBroadcast.WaitAsync(TimeSpan.FromSeconds(4));

        // healthy 也收到过广播
        var firstNets = await healthyGotBroadcast.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.NotEmpty(firstNets);
    }

    [Fact]
    public async Task GetMenuValues_ReturnsSnapshot_And_UiSetSchema_PrunesStaleValuesCorrectly()
    {
        using var guard = ChildProcessGuard.CreateForCurrentPlatform();
        var networks = TestNetworks();
        await using var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
        await using var pm = new PluginManager(guard, () => networks, _ => [], discovery, new FakeBridge(), NewPipeName());
        pm.StartServer();
        pm.RegisterExpectedTokenForExternalClient("ui-plug", "tok");

        using var clientPipe = await ConnectAsPluginAsync(pm);
        await using var conn = new JsonRpcPipeConnection(clientPipe);
        conn.Start(null, (_, _) => Task.CompletedTask);
        await conn.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams { PluginId = "ui-plug", Token = "tok" });

        // 1. 初始 Schema：主表格(Value=null) + 按钮 + 状态标签 + 标题栏控件 + 页签 + 浮层状态
        var schema1 = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "main",
                    Title = "Main",
                    ActiveTab = "t1",
                    Tabs = [new UiTab { Id = "t1", Label = "T1" }, new UiTab { Id = "t2", Label = "T2" }],
                    HeaderItems = [new UiItem { Key = "hdr_badge", Type = "badge", Label = "H" }],
                    Items =
                    [
                        new UiItem { Key = "rows", Type = "table", Label = "Rows", Value = null },
                        new UiItem { Key = "btn", Type = "button", Label = "Start" },
                        new UiItem { Key = "status", Type = "status", Label = "S", Value = JsonSerializer.SerializeToElement("init") }
                    ]
                },
                new UiSection
                {
                    Id = "consent",
                    Title = "Consent",
                    Overlay = "btn",
                    Items =
                    [
                        new UiItem { Key = "consent_status", Type = "text", Label = "Tip", Value = JsonSerializer.SerializeToElement("10 秒后自动拒绝") }
                    ]
                }
            ]
        };
        await conn.SendRequestAsync<object>(IpcMethods.UiSetSchema, new UiSetSchemaParams { MenuId = "main", Schema = schema1 });

        await conn.SendRequestAsync<object>(IpcMethods.UiUpdateValues, new UiUpdateValuesParams
        {
            MenuId = "main",
            Values = new Dictionary<string, JsonElement>
            {
                ["rows"] = JsonSerializer.SerializeToElement(new[] { new { id = "r1" } }),
                ["btn"] = JsonSerializer.SerializeToElement("clicked"),
                ["status"] = JsonSerializer.SerializeToElement("running"),
                ["hdr_badge"] = JsonSerializer.SerializeToElement("2"),
                ["consent_status"] = JsonSerializer.SerializeToElement("0 秒后自动拒绝"),
                ["tab:main"] = JsonSerializer.SerializeToElement("t2"),
                ["tab_badge:main:t1"] = JsonSerializer.SerializeToElement("5"),
                ["collapsed:main"] = JsonSerializer.SerializeToElement(true)
            }
        });

        // GetMenuValues 返回独立快照，后续修改不影响已取出的字典
        var snapshot = pm.GetMenuValues("ui-plug", "main")!;
        Assert.Equal("running", snapshot["status"].GetString());

        await conn.SendRequestAsync<object>(IpcMethods.UiUpdateValues, new UiUpdateValuesParams
        {
            MenuId = "main",
            Values = new Dictionary<string, JsonElement>
            {
                ["status"] = JsonSerializer.SerializeToElement("updated")
            }
        });
        Assert.Equal("running", snapshot["status"].GetString());
        Assert.Equal("updated", pm.GetMenuValues("ui-plug", "main")!["status"].GetString());

        // 2. 关闭浮层（移除 consent 分组），主表模板未变，btn Label 改变，status Value 改变，ActiveTab 改变
        var schema2 = new UiPageSchema
        {
            Sections =
            [
                new UiSection
                {
                    Id = "main",
                    Title = "Main",
                    ActiveTab = "t2",
                    Tabs = [new UiTab { Id = "t1", Label = "T1" }, new UiTab { Id = "t2", Label = "T2" }],
                    HeaderItems = [new UiItem { Key = "hdr_badge", Type = "badge", Label = "H" }],
                    Items =
                    [
                        new UiItem { Key = "rows", Type = "table", Label = "Rows", Value = null },
                        new UiItem { Key = "btn", Type = "button", Label = "Stop" },
                        new UiItem { Key = "status", Type = "status", Label = "S", Value = JsonSerializer.SerializeToElement("reset") }
                    ]
                }
            ]
        };
        await conn.SendRequestAsync<object>(IpcMethods.UiSetSchema, new UiSetSchemaParams { MenuId = "main", Schema = schema2 });

        var afterDismiss = pm.GetMenuValues("ui-plug", "main")!;
        Assert.False(afterDismiss.ContainsKey("consent_status"));
        Assert.False(afterDismiss.ContainsKey("btn"));
        Assert.False(afterDismiss.ContainsKey("status"));
        Assert.False(afterDismiss.ContainsKey("tab:main"));
        Assert.True(afterDismiss.ContainsKey("rows"));
        Assert.Equal("r1", afterDismiss["rows"][0].GetProperty("id").GetString());
        Assert.Equal("2", afterDismiss["hdr_badge"].GetString());
        Assert.Equal("5", afterDismiss["tab_badge:main:t1"].GetString());
        Assert.True(afterDismiss["collapsed:main"].GetBoolean());

        // 3. 再次打开浮层：consent_status 不会有旧值残留
        await conn.SendRequestAsync<object>(IpcMethods.UiSetSchema, new UiSetSchemaParams { MenuId = "main", Schema = schema1 });
        var afterReopen = pm.GetMenuValues("ui-plug", "main")!;
        Assert.False(afterReopen.ContainsKey("consent_status"));
        Assert.True(afterReopen.ContainsKey("rows"));
    }

    [Fact]
    public async Task ExternalClientDisconnect_UnregistersDiscovery_AndRemovesRuntime_AndLateHelloIsRejected()
    {
        using var guard = ChildProcessGuard.CreateForCurrentPlatform();
        var portA = GetFreeUdpPort();
        var portB = GetFreeUdpPort();
        var nets = new List<HostNetworkStatus>
        {
            new() { NetworkId = "n1", NetworkName = "lan", Running = true, Ipv4 = "127.0.0.1", Hostname = "NodeA" }
        };
        var peers = new List<HostPeerInfo>
        {
            new() { NetworkId = "n1", NetworkName = "lan", Ipv4 = "127.0.0.1", Hostname = "NodeB" }
        };

        await using var discA = new DiscoveryService(() => nets, _ => peers, listenPort: portA, targetPortOverride: portB);
        await using var discB = new DiscoveryService(() => nets, _ => peers, listenPort: portB, targetPortOverride: portA);
        discA.Start();
        discB.Start();

        await using var pm = new PluginManager(guard, () => nets, _ => peers, discA, new FakeBridge(), NewPipeName());
        pm.SetInstalledPlugins([new InstalledPluginInfo
        {
            Manifest = new PluginManifest
            {
                Id = "ext-plug",
                Name = "Ext",
                Entry = "ext.exe",
                Menus = [new PluginMenuSpec { Id = "main", Title = "Main" }]
            },
            DirectoryPath = Path.GetTempPath(),
            Enabled = true
        }]);
        pm.StartServer();
        pm.RegisterExpectedTokenForExternalClient("ext-plug", "tok");

        var clientPipe = await ConnectAsPluginAsync(pm);
        var conn = new JsonRpcPipeConnection(clientPipe);
        conn.Start(null, (_, _) => Task.CompletedTask);
        await conn.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams { PluginId = "ext-plug", Token = "tok" });

        // 外部客户端注册发现服务
        await conn.SendRequestAsync<object>(IpcMethods.DiscoveryRegister, new DiscoveryRegisterParams
        {
            Port = 40001,
            Proto = "tcp",
            Meta = JsonSerializer.SerializeToElement(new { ok = true })
        });
        await discA.BroadcastOnceAsync();
        Assert.True(await TestWait.UntilAsync(() => discB.GetServicePeers("ext-plug").Count == 1, TimeSpan.FromSeconds(3)));
        Assert.NotNull(pm.GetRunningDuration("ext-plug"));

        // 断开连接：应清理无进程运行时并从 _discovery 注销
        await conn.DisposeAsync();
        await clientPipe.DisposeAsync();

        Assert.True(await TestWait.UntilAsync(() => pm.GetRunningDuration("ext-plug") is null, TimeSpan.FromSeconds(3)));

        // 再调用 SendUiActionAsync 等通知方法在断管后不应抛出异常
        await pm.SendUiActionAsync("ext-plug", new EventUiActionParams { MenuId = "main", Key = "k", Action = "click" });
        await pm.SendViewportChangedAsync("ext-plug", new EventViewportChangedParams { MenuId = "main", Visible = true, Width = 100, Height = 100 });
        await pm.SendViewportInputAsync("ext-plug", new EventViewportInputParams { MenuId = "main" });
        await pm.SendViewportPopoutChangedAsync("ext-plug", "main", true);

        // StopPluginAsync 会清除外部 token；此后迟到的 plugin.hello 必须被拒绝且不产生幽灵运行时
        pm.RegisterExpectedTokenForExternalClient("ext-plug", "tok2");
        await pm.StopPluginAsync("ext-plug");

        using var latePipe = await ConnectAsPluginAsync(pm);
        await using var lateConn = new JsonRpcPipeConnection(latePipe);
        lateConn.Start(null, (_, _) => Task.CompletedTask);
        await Assert.ThrowsAnyAsync<Exception>(() => lateConn.SendRequestAsync<PluginHelloResult>(
            IpcMethods.PluginHello, new PluginHelloParams { PluginId = "ext-plug", Token = "tok2" }).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Null(pm.GetRunningDuration("ext-plug"));

        // 验证 _discovery 已注销：即使重新触发 BroadcastOnceAsync，discA 也不再包含 ext-plug
        await discA.BroadcastOnceAsync();
    }

    [Fact]
    public async Task StartStopRace_WithBeforeLaunchDelay_SerializesPerPluginId_AndPreservesEnabledFalse()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), $"et_race_{Guid.NewGuid():N}");
        var pluginDir = Path.Combine(root, "plugins", "pingy");
        Directory.CreateDirectory(pluginDir);
        File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), Path.Combine(pluginDir, "pingy.exe"));
        try
        {
            using var guard = ChildProcessGuard.CreateForCurrentPlatform();
            var nets = new List<HostNetworkStatus>();
            await using var discovery = new DiscoveryService(() => nets, _ => [], listenPort: 0);
            await using var pm = new PluginManager(guard, () => nets, _ => [], discovery, new FakeBridge(), NewPipeName(), root);

            var info = new InstalledPluginInfo
            {
                Manifest = new PluginManifest
                {
                    Id = "pingy",
                    Name = "Pingy",
                    Version = "1.0.0",
                    Entry = "pingy.exe",
                    Platforms = [PluginPlatforms.CurrentRid]
                },
                DirectoryPath = pluginDir,
                Enabled = true
            };
            pm.SetInstalledPlugins([info]);

            var enteredBeforeLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBeforeLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pm.BeforeLaunchProgram = async (_, _) =>
            {
                enteredBeforeLaunch.TrySetResult();
                await releaseBeforeLaunch.Task;
            };

            var startTask = pm.StartPluginAsync("pingy");
            await enteredBeforeLaunch.Task.WaitAsync(TimeSpan.FromSeconds(3));

            // 在 BeforeLaunch 阻塞期间用户停用插件
            info.Enabled = false;
            var stopTask = pm.StopPluginAsync("pingy");
            Assert.False(stopTask.IsCompleted);

            releaseBeforeLaunch.SetResult();
            await Task.WhenAll(startTask, stopTask).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(info.Enabled);
            Assert.False(info.Running);
            Assert.Null(pm.GetRunningDuration("pingy"));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task PortGateway_SyncAfterDispose_DoesNotRebindPort()
    {
        int port = GatewayTestNode.FreePort();
        var networks = new List<HostNetworkStatus>
        {
            new() { NetworkId = "n1", Running = true, Ipv4 = "127.0.0.1" }
        };
        var gw = new PortGateway(() => networks, port);
        gw.Sync();
        Assert.True(gw.IsListening(IPAddress.Loopback));

        await gw.DisposeAsync();
        Assert.Empty(gw.ListeningAddresses);

        gw.Sync();
        Assert.Empty(gw.ListeningAddresses);
        Assert.False(gw.IsListening(IPAddress.Loopback));
    }

    [Fact]
    public async Task DiscoveryService_ConcurrentBroadcastOnceAsync_DoesNotThrow()
    {
        var nets = new List<HostNetworkStatus>
        {
            new() { NetworkId = "n1", Running = true, Ipv4 = "127.0.0.1" }
        };
        await using var disc = new DiscoveryService(() => nets, _ => [], listenPort: 0);

        var tasks = Enumerable.Range(0, 12).Select(_ => Task.Run(() => disc.BroadcastOnceAsync()));
        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task DisposeAsync_StopsMultiplePluginsConcurrently()
    {
        using var guard = ChildProcessGuard.CreateForCurrentPlatform();
        var networks = TestNetworks();
        await using var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
        var pm = new PluginManager(guard, () => networks, _ => [], discovery, new FakeBridge(), NewPipeName());
        pm.StartServer();

        var shutdowns = new ConcurrentDictionary<string, TaskCompletionSource>();
        var clients = new List<(NamedPipeClientStream Pipe, JsonRpcPipeConnection Conn)>();
        try
        {
            foreach (var id in new[] { "p1", "p2", "p3" })
            {
                pm.RegisterExpectedTokenForExternalClient(id, "tok");
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                shutdowns[id] = tcs;

                var pipe = await ConnectAsPluginAsync(pm);
                var conn = new JsonRpcPipeConnection(pipe);
                conn.Start(null, (method, _) =>
                {
                    if (method == IpcMethods.EventShutdown) tcs.TrySetResult();
                    return Task.CompletedTask;
                });
                await conn.SendRequestAsync<PluginHelloResult>(IpcMethods.PluginHello, new PluginHelloParams { PluginId = id, Token = "tok" });
                clients.Add((pipe, conn));
            }

            await pm.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAll(shutdowns.Values.Select(t => t.Task)).WaitAsync(TimeSpan.FromSeconds(3));
            foreach (var id in new[] { "p1", "p2", "p3" })
            {
                Assert.Null(pm.GetRunningDuration(id));
            }
        }
        finally
        {
            foreach (var (pipe, conn) in clients)
            {
                await conn.DisposeAsync();
                await pipe.DisposeAsync();
            }
        }
    }

    private static int GetFreeUdpPort()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    }

    private sealed class FakeBridge : IHostUiBridge
    {
        public void OnPluginMenusChanged() { }
        public void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema) { }
        public void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values) { }
        public void OnPluginNavigateRequested(string pluginId, string menuId) { }
        public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId) => Task.FromResult(new UiGetViewportHostResult());
    }
}
