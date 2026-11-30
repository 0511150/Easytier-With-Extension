using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Configuration;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.PluginKit;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>官方插件共用的 PluginKit：启动参数、数据目录、数据文件、对端确认、发现元数据、宿主连接。</summary>
public class PluginKitTests
{
    // ---------------- 启动参数与数据目录 ----------------

    [Theory]
    [InlineData(@"\\.\pipe\easytier_ext_ipc_42", "easytier_ext_ipc_42")]
    [InlineData("//./pipe/easytier_ext_ipc_42", "easytier_ext_ipc_42")]
    [InlineData("easytier_ext_ipc_42", "easytier_ext_ipc_42")]
    [InlineData(null, "easytier_ext_ipc")]
    [InlineData("", "easytier_ext_ipc")]
    [InlineData("  ", "easytier_ext_ipc")]
    public void PipeArgument_MapsToHostPipeName(string? argument, string expected)
    {
        // 宿主在所有平台都传 \\.\pipe\<name>；Linux / macOS 上同名管道由 .NET 映射为 Unix Domain Socket
        Assert.Equal(expected, PluginLaunchArgs.ResolvePipeName(argument));
    }

    [Fact]
    public void LaunchArgs_AreReadByKey_WithDebugDefaults()
    {
        string[] args = ["--pipe", @"\\.\pipe\p1", "--plugin-id", "peer-speedtest", "--data-dir"];
        Assert.Equal(@"\\.\pipe\p1", PluginLaunchArgs.GetArg(args, "--pipe"));
        Assert.Null(PluginLaunchArgs.GetArg(args, "--data-dir")); // 缺少值
        Assert.Null(PluginLaunchArgs.GetArg(args, "--token"));

        var launch = PluginLaunchArgs.Parse(args, "fallback-id");
        Assert.Equal("p1", launch.PipeName);
        Assert.Equal("peer-speedtest", launch.PluginId);
        Assert.Equal(string.Empty, launch.Token);
        Assert.Equal(PluginLaunchArgs.GetDefaultDataDirectory("peer-speedtest"), launch.DataDirectory);

        var full = PluginLaunchArgs.Parse(["--pipe", "x", "--plugin-id", "a", "--token", "t", "--data-dir", "/d"], "fallback-id");
        Assert.Equal(new PluginLaunchArgs("x", "a", "t", "/d"), full);
        Assert.Equal("fallback-id", PluginLaunchArgs.Parse([], "fallback-id").PluginId);
    }

    [Theory]
    [InlineData("win-x64", @"C:\Users\u\AppData\Roaming", null, @"C:\Users\u")]
    [InlineData("win-arm64", @"C:\Users\u\AppData\Roaming", "/xdg", @"C:\Users\u")]
    [InlineData("linux-x64", null, null, "/home/u")]
    [InlineData("linux-x64", null, "/xdg/config", "/home/u")]
    [InlineData("linux-x64", null, "relative/config", "/home/u")]
    [InlineData("linux-x64", null, " ", "/home/u")]
    [InlineData("osx-arm64", null, "/xdg/ignored", "/Users/u")]
    [InlineData("osx-x64", null, null, "/Users/u")]
    public void PluginDataDirectory_MatchesHostDataRoot(string rid, string? appData, string? xdg, string home)
    {
        // 宿主以 --data-dir 传入 <数据目录>/plugins_data/<id>；插件单独调试运行时自己算出的目录必须相同
        var hostRoot = ClientConfigStore.ResolveAppDataRoot(HostOsInfo.FromRid(rid), appData, xdg, home);
        Assert.Equal(Path.Combine(hostRoot, "plugins_data", "peer-speedtest"),
            AppDataPaths.ResolvePluginDataDirectory("peer-speedtest", rid, appData, xdg, home));
    }

    [Fact]
    public void AppDataRoot_PerPlatformLayout()
    {
        Assert.Equal(Path.Combine(@"C:\Users\u\AppData\Roaming", "Easytier_With_Extension"),
            AppDataPaths.ResolveRoot(PluginPlatforms.WinX64, @"C:\Users\u\AppData\Roaming", "/xdg", "/home/u"));
        Assert.Equal(Path.Combine("/home/u", ".config", "Easytier_With_Extension"),
            AppDataPaths.ResolveRoot(PluginPlatforms.LinuxX64, null, "relative", "/home/u"));
        Assert.Equal(Path.Combine("/xdg", "Easytier_With_Extension"),
            AppDataPaths.ResolveRoot(PluginPlatforms.LinuxX64, null, "/xdg", "/home/u"));
        Assert.Equal(Path.Combine("/Users/u", "Library", "Application Support", "Easytier_With_Extension"),
            AppDataPaths.ResolveRoot(PluginPlatforms.OsxArm64, null, "/xdg", "/Users/u"));
        Assert.Equal(AppDataPaths.AppFolderName, ClientConfigStore.AppDataFolderName);
    }

    // ---------------- 数据文件 ----------------

    [Fact]
    public void JsonFileStore_RoundTrips_WritesAtomically_AndToleratesBadFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "etx-pluginkit-" + Guid.NewGuid().ToString("N"), "nested");
        try
        {
            var store = new JsonFileStore(dir, syncRoot: new object());
            Assert.True(Directory.Exists(dir));
            Assert.Null(store.Load<Sample>("missing.json"));

            Assert.True(store.Save("a.json", new Sample { Name = "x", Count = 3 }));
            var loaded = store.Load<Sample>("a.json");
            Assert.Equal(("x", 3), (loaded!.Name, loaded.Count));
            Assert.False(File.Exists(store.PathOf("a.json") + ".tmp"));
            Assert.Contains("\n", File.ReadAllText(store.PathOf("a.json"))); // 缩进格式，便于手工查看

            File.WriteAllText(store.PathOf("bad.json"), "{ not json");
            Assert.Null(store.Load<Sample>("bad.json"));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(dir)!, recursive: true); } catch { }
        }
    }

    private sealed class Sample
    {
        public string Name { get; set; } = string.Empty;
        public int Count { get; set; }
    }

    // ---------------- 对端确认 ----------------

    [Fact]
    public void NoticeOverlay_ShowsOnce_UntilContentChanges()
    {
        var issues = new NoticeOverlay();
        UiSection Section(string text) => new() { Id = "platform", Title = "系统支持", Items = [new UiItem { Key = "a", Type = "alert", Value = System.Text.Json.JsonSerializer.SerializeToElement(text) }] };

        var shown = Assert.IsType<UiSection>(issues.Show(Section("缺少 xclip")));
        Assert.Equal(string.Empty, shown.Overlay);
        Assert.Equal("platform" + NoticeOverlay.AckSuffix, shown.Items[^1].Key);
        // 重建页面时照常显示；别的分组的 dismiss 不处理
        Assert.NotNull(issues.Show(Section("缺少 xclip")));
        Assert.False(issues.TryHandleAction("settings", UiOverlay.DismissAction));
        // 点“知道了”（或点外面 / Esc）后同样内容不再显示
        Assert.True(issues.TryHandleAction("platform" + NoticeOverlay.AckSuffix, "click"));
        Assert.Null(issues.Show(Section("缺少 xclip")));
        // 内容变化时再弹出
        Assert.NotNull(issues.Show(Section("缺少 wl-clipboard")));
        Assert.True(issues.TryHandleAction("platform", UiOverlay.DismissAction));
        Assert.Null(issues.Show(Section("缺少 wl-clipboard")));
    }

    [Fact]
    public async Task ConsentPrompt_IsCenteredOverlay_AndDismissRejects()
    {
        var prompt = new ConsentPrompt<string>(() => Task.CompletedTask, () => Task.CompletedTask, _ => Task.CompletedTask, (r, s) => $"{r}:{s}");
        var ask = prompt.AskAsync("alice", TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.True(await TestWait.UntilAsync(() => prompt.IsPending, TimeSpan.FromSeconds(5)));
        var section = prompt.BuildSection("共享请求")!;
        // 主程序 2.0.6 起为页面中央的浮层，不推动页面
        Assert.Equal(ConsentPrompt<string>.SectionId, section.Id);
        Assert.Equal(string.Empty, section.Overlay);
        Assert.True(section.Global); // 在任何页面都弹出，不跳转
        // 别的分组的 dismiss 不处理；确认浮层被点外面关闭视为拒绝
        Assert.False(prompt.TryHandleAction("settings", UiOverlay.DismissAction));
        Assert.False(prompt.TryHandleAction(ConsentPrompt<string>.SectionId, "click"));
        Assert.True(prompt.TryHandleAction(ConsentPrompt<string>.SectionId, UiOverlay.DismissAction));
        Assert.False(await ask);
    }

    [Fact]
    public async Task ConsentPrompt_ShowsOneRequestAtATime_AndRebuildsPage()
    {
        var log = new List<string>();
        var gate = new object();
        var prompt = new ConsentPrompt<string>(
            rebuildPage: () => { lock (log) log.Add("rebuild"); return Task.CompletedTask; },
            showPage: () => { lock (log) log.Add("show"); return Task.CompletedTask; },
            showStatus: text => { lock (log) log.Add("status:" + text); return Task.CompletedTask; },
            statusText: (request, left) => $"{request}:{left}",
            gate);

        Assert.Null(prompt.BuildSection("请求"));
        bool? answered = null;
        var first = prompt.AskAsync("alice", TimeSpan.FromSeconds(30), CancellationToken.None, answered: a => answered = a);
        Assert.True(await TestWait.UntilAsync(() => prompt.IsPending, TimeSpan.FromSeconds(5)));
        Assert.Equal("alice", prompt.Current);

        // 已有待确认请求时直接拒绝，且不调用 answered
        bool secondAnswered = false;
        Assert.False(await prompt.AskAsync("bob", TimeSpan.FromSeconds(30), CancellationToken.None, answered: _ => secondAnswered = true));
        Assert.False(secondAnswered);

        var section = prompt.BuildSection("配对请求", statusLabel: "");
        Assert.NotNull(section);
        Assert.Equal("配对请求", section!.Title);
        // 同意在左（绿色），拒绝在右（红色，旧宿主靠 danger 显示红色）
        Assert.Equal([ConsentPrompt<string>.StatusKey, ConsentPrompt<string>.AcceptKey, ConsentPrompt<string>.RejectKey], section.Items.Select(i => i.Key));
        Assert.Equal(UiItemStyles.Success, section.Items[1].Style);
        Assert.False(section.Items[1].Danger);
        Assert.True(section.Items[2].Danger);
        Assert.Equal(UiItemStyles.Danger, section.Items[2].Style);
        Assert.StartsWith("alice:", section.Items[0].Value!.Value.GetString());

        Assert.False(prompt.TryHandleAction("other"));
        Assert.True(prompt.TryHandleAction(ConsentPrompt<string>.AcceptKey));
        Assert.True(await first);
        Assert.True(answered);
        Assert.False(prompt.IsPending);
        lock (log)
        {
            Assert.Equal("rebuild", log[0]);
            Assert.Equal("show", log[1]);
            Assert.Equal("rebuild", log[^1]);
            Assert.Contains(log, l => l.StartsWith("status:alice:", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task ConsentPrompt_RejectsOnCancel_AndHonoursCanAsk()
    {
        var prompt = new ConsentPrompt<string>(() => Task.CompletedTask, () => Task.CompletedTask, _ => Task.CompletedTask, (r, s) => r);

        Assert.False(await prompt.AskAsync("x", TimeSpan.FromSeconds(30), CancellationToken.None, canAsk: () => false));
        Assert.False(prompt.IsPending);

        using var cts = new CancellationTokenSource();
        var pending = prompt.AskAsync("y", TimeSpan.FromSeconds(30), cts.Token);
        Assert.True(await TestWait.UntilAsync(() => prompt.IsPending, TimeSpan.FromSeconds(5)));
        cts.Cancel(); // 请求方超时
        Assert.False(await pending);

        var exiting = prompt.AskAsync("z", TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.True(await TestWait.UntilAsync(() => prompt.IsPending, TimeSpan.FromSeconds(5)));
        prompt.Cancel(); // 插件退出
        Assert.False(await exiting);
    }

    // ---------------- 发现元数据与网络 ----------------

    [Fact]
    public void ServicePeerMeta_ReadsVersionAndId_AndOrdersByRoute()
    {
        static ServicePeerInfo Peer(string meta, string route = "relay", string latency = "-") => new()
        {
            Meta = JsonDocument.Parse(meta).RootElement.Clone(),
            RouteType = route,
            LatencyMs = latency
        };

        Assert.Equal(3, ServicePeerMeta.Version(Peer("""{"v":3}""")));
        Assert.Equal(0, ServicePeerMeta.Version(Peer("""{"v":"3"}""")));
        Assert.Equal(1, ServicePeerMeta.Version(Peer("{}"), fallback: 1));
        Assert.Equal(1, ServicePeerMeta.Version(new ServicePeerInfo(), fallback: 1)); // meta 缺失（Undefined）

        Assert.Equal("abc", ServicePeerMeta.DeviceId(Peer("""{"id":"abc"}""")));
        Assert.Null(ServicePeerMeta.DeviceId(Peer("""{"id":"abc"}"""), id => id == "other"));
        Assert.Null(ServicePeerMeta.DeviceId(Peer("""{"id":5}""")));

        var peers = new[]
        {
            Peer("""{"n":1}""", "relay", "5"),
            Peer("""{"n":2}""", "p2p", "40"),
            Peer("""{"n":3}""", "P2P", "12.5"),
            Peer("""{"n":4}""", "relay", "-")
        };
        Assert.Equal([3, 2, 1, 4], ServicePeerMeta.OrderByRoute(peers).Select(p => p.Meta.GetProperty("n").GetInt32()));
    }

    [Fact]
    public void HostNetworks_AddressesAndLocalName()
    {
        List<HostNetworkStatus> networks =
        [
            new() { NetworkId = "a", Running = false, Ipv4 = "10.0.0.1/24", Hostname = "off" },
            new() { NetworkId = "b", Running = true, Ipv4 = "10.0.1.2/24", Hostname = "  pc  " },
            new() { NetworkId = "c", Running = true, Ipv4 = "", Hostname = "" }
        ];
        Assert.Equal("10.0.1.2", HostNetworks.StripPrefix("10.0.1.2/24"));
        Assert.Equal(["10.0.1.2"], HostNetworks.RunningAddresses(networks).Select(a => a.ToString()));
        Assert.Equal("10.0.0.1", HostNetworks.LocalAddressFor(networks, "a")?.ToString());
        Assert.Null(HostNetworks.LocalAddressFor(networks, "c"));
        Assert.Equal("pc", HostNetworks.LocalName(networks));
        Assert.Equal(Environment.MachineName, HostNetworks.LocalName([]));
        Assert.Equal(double.MaxValue, HostNetworks.ParseLatencyMs("-"));
        Assert.Equal(1.5, HostNetworks.ParseLatencyMs("1.5"));
    }

    // ---------------- 宿主连接 ----------------

    [Fact]
    public async Task PluginHost_HandshakesAndDispatchesTypedEvents_UntilShutdown()
    {
        string pipeName = "etx_pluginkit_test_" + Guid.NewGuid().ToString("N")[..12];
        await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        var networks = new TaskCompletionSource<List<HostNetworkStatus>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var actions = new List<string>();
        var others = new List<string>();
        var dataDir = Path.Combine(Path.GetTempPath(), "etx-pluginkit-" + Guid.NewGuid().ToString("N"));
        var host = new PluginHost(new PluginLaunchArgs(pipeName, "demo", "secret", dataDir), new PluginHostEvents
        {
            NetworksChanged = ev => { networks.TrySetResult(ev.Networks); return Task.CompletedTask; },
            UiAction = PluginHostEvents.ForMenu("main", ev => { lock (actions) actions.Add(ev.Key); return Task.CompletedTask; }),
            Other = (method, _) => { lock (others) others.Add(method); return Task.CompletedTask; }
        });

        try
        {
            var accept = server.WaitForConnectionAsync();
            var connect = host.ConnectAsync();
            await accept;
            using var reader = new StreamReader(server, new UTF8Encoding(false), leaveOpen: true);
            using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

            // plugin.hello 带上 --plugin-id 与 --token
            using (var hello = JsonDocument.Parse((await reader.ReadLineAsync())!))
            {
                Assert.Equal(IpcMethods.PluginHello, hello.RootElement.GetProperty("method").GetString());
                Assert.Equal("demo", hello.RootElement.GetProperty("params").GetProperty("plugin_id").GetString());
                Assert.Equal("secret", hello.RootElement.GetProperty("params").GetProperty("token").GetString());
                var id = hello.RootElement.GetProperty("id").GetString();
                await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":\"" + id + "\",\"result\":{}}");
            }
            await connect;
            Assert.True(host.IsConnected);

            await writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"event.uiAction","params":{"menu_id":"other","key":"ignored"}}""");
            await writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"event.uiAction","params":{"menu_id":"main","key":"btn"}}""");
            await writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"event.future","params":{}}""");
            await writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"event.networksChanged","params":{"networks":[{"network_id":"n1","running":true}]}}""");
            var received = await networks.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("n1", Assert.Single(received).NetworkId);
            Assert.True(await TestWait.UntilAsync(() => { lock (actions) lock (others) return actions.Count == 1 && others.Count == 1; }, TimeSpan.FromSeconds(10)));
            Assert.Equal(["btn"], actions);
            Assert.Equal(["event.future"], others);

            Assert.False(host.Exited.IsCompleted);
            await writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"event.shutdown","params":{}}""");
            await host.Exited.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await host.DisposeAsync();
            try { Directory.Delete(dataDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CollapsiblePanel_TogglesAndBuildsButton()
    {
        var panel = new CollapsiblePanel("btn_devices");
        Assert.False(panel.Expanded);
        var button = panel.ToggleButton();
        Assert.Equal(("btn_devices", "button", "管理设备"), (button.Key, button.Type, button.Label));

        Assert.False(panel.TryHandleAction("other"));
        Assert.True(panel.TryHandleAction("btn_devices"));
        Assert.True(panel.Expanded);
        Assert.Equal("收起设备", panel.ToggleButton().Label);

        Assert.False(panel.SetExpanded(true));
        Assert.True(panel.SetExpanded(false));
        Assert.False(panel.Expanded);
        Assert.Equal("展开", new CollapsiblePanel("k", expanded: false, expandLabel: "展开", collapseLabel: "收起").ToggleLabel);
        Assert.Throws<ArgumentException>(() => new CollapsiblePanel(""));
    }

    [Fact]
    public void HelloResult_UiFeatures_DefaultsToNone()
    {
        var old = JsonSerializer.Deserialize<PluginHelloResult>("{\"host_version\":\"2.0.0\"}")!;
        Assert.False(old.HasUiFeature(UiFeatures.ScreenLayoutContext));
        var current = JsonSerializer.Deserialize<PluginHelloResult>(JsonSerializer.Serialize(new PluginHelloResult { UiFeatures = [.. UiFeatures.All] }))!;
        Assert.True(current.HasUiFeature(UiFeatures.ScreenLayoutContext));
        Assert.True(current.HasUiFeature(UiFeatures.ScreenLayoutPointer));
        Assert.True(current.HasUiFeature(UiFeatures.ItemStyle));

        // style 为空时不写出，旧宿主看到的 schema 与之前相同
        Assert.DoesNotContain("style", JsonSerializer.Serialize(new UiItem { Key = "b", Type = "button" }, IpcJsonContext.Options));
    }
}