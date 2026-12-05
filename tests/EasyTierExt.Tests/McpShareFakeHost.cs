using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.RegularExpressions;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.Tests;

/// <summary>McpShare 端到端测试用的假宿主：一个插件实例 = 一台“设备”，虚拟 IP 用 127.0.0.x。讲真实的 JSON-RPC 管道协议。</summary>
public sealed class McpShareFakeHost : IAsyncDisposable
{
    public const string NetworkId = "net-e2e";

    private readonly object _lock = new();
    private NamedPipeServerStream? _pipe;
    private JsonRpcPipeConnection? _conn;
    private Process? _proc;

    public McpShareFakeHost(string name, string ip, string root)
    {
        Name = name;
        Ip = ip;
        Root = root;
        Node = new GatewayTestNode(ip, GatewayTestNode.FreePort(), "mcp-share");
        DataDir = Path.Combine(root, "data");
        AppHome = Path.Combine(root, "home");
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(AppHome);
    }

    /// <summary>本节点的宿主网关（真实的 PortGateway，插件经管道登记服务名）。</summary>
    public GatewayTestNode Node { get; }
    public string Name { get; }
    public string Ip { get; }
    public string Root { get; }
    public string DataDir { get; }
    public string AppHome { get; }
    public McpShareFakeHost? Other { get; set; }
    public JsonElement? Meta { get; private set; }
    public UiPageSchema? Schema { get; private set; }
    public int SchemaVersion { get; private set; }
    public Dictionary<string, JsonElement> Values { get; } = new();
    public ConcurrentQueue<string> Notifications { get; } = new();
    public List<string> Log { get; } = [];
    public string StdErr => _stderr.ToString();
    private readonly System.Text.StringBuilder _stderr = new();

    public string DeviceId
    {
        get
        {
            var text = File.ReadAllText(Path.Combine(DataDir, "identity.json"));
            return Regex.Match(text, "[0-9a-f]{32}").Value;
        }
    }

    public async Task StartAsync(string exe)
    {
        string pipeName = "etmcp_e2e_" + Guid.NewGuid().ToString("N")[..8];
        _pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        foreach (var a in new[] { "--pipe", @"\\.\pipe\" + pipeName, "--plugin-id", "mcp-share", "--token", "t", "--data-dir", DataDir }) psi.ArgumentList.Add(a);
        psi.Environment["MCP_SHARE_APP_HOME"] = AppHome;
        _proc = Process.Start(psi)!;
        _proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (_stderr) _stderr.AppendLine(e.Data); };
        _proc.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (_stderr) _stderr.AppendLine("OUT " + e.Data); };
        _proc.BeginErrorReadLine();
        _proc.BeginOutputReadLine();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await _pipe.WaitForConnectionAsync(cts.Token);
        _conn = new JsonRpcPipeConnection(_pipe);
        _conn.Start(HandleRequestAsync, (m, p) => Task.CompletedTask);
    }

    private Task<object?> HandleRequestAsync(string method, JsonElement? p)
    {
        lock (_lock) Log.Add(method);
        object? result = method switch
        {
            IpcMethods.PluginHello => new PluginHelloResult
            {
                HostVersion = "2.2.16",
                Features = [HostFeatures.PickFiles, HostFeatures.PickFolder, HostFeatures.OpenPath, HostFeatures.Notify, HostFeatures.PortGateway],
                UiFeatures = UiFeatures.All
            },
            IpcMethods.HostGetNetworks => Networks(),
            IpcMethods.HostGetPeers => Peers(),
            IpcMethods.DiscoveryRegister => Register(p),
            IpcMethods.DiscoveryUpdateMeta => UpdateMeta(p),
            IpcMethods.DiscoveryGetServicePeers => ServicePeers(),
            IpcMethods.UiSetSchema => SetSchema(p),
            IpcMethods.UiUpdateValues => UpdateValues(p),
            IpcMethods.UiNotify => Notify(p),
            IpcMethods.UiPickFiles => new { paths = Array.Empty<string>() },
            IpcMethods.GatewayRegister => Node.Gateway.Register("mcp-share", p!.Value.Deserialize<GatewayRegisterParams>(IpcJsonContext.Options)!),
            IpcMethods.GatewayUnregister => Unregister(p),
            _ => new { ok = true }
        };
        return Task.FromResult(result);
    }

    /// <summary>本机“完全信任该网络”。</summary>
    public bool Trusted { get; set; }

    public List<HostNetworkStatus> Networks() =>
    [
        new() { NetworkId = NetworkId, NetworkName = "e2e", Running = true, Ipv4 = Ip + "/24", Hostname = Name, PeerCount = 1, Trusted = Trusted }
    ];

    public async Task SetTrustedAsync(bool trusted)
    {
        Trusted = trusted;
        await _conn!.SendNotificationAsync(IpcMethods.EventNetworksChanged, new EventNetworksChangedParams { Networks = Networks() });
    }

    private List<HostPeerInfo> Peers()
    {
        var list = new List<HostPeerInfo> { new() { NetworkId = NetworkId, PeerId = "1", Hostname = Name, Ipv4 = Ip + "/24", IsSelf = true } };
        if (Other is { } o) list.Add(new HostPeerInfo { NetworkId = NetworkId, PeerId = "2", Hostname = o.Name, Ipv4 = o.Ip + "/24" });
        return list;
    }

    private object Unregister(JsonElement? p)
    {
        var v = p!.Value;
        Node.Gateway.Unregister("mcp-share", v.GetProperty("service").GetString()!, v.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null);
        return new { ok = true };
    }

    private object Register(JsonElement? p)
    {
        Meta = p?.GetProperty("meta").Clone();
        _ = Other?.PushDiscoveryAsync();
        return new { ok = true };
    }

    private object UpdateMeta(JsonElement? p)
    {
        Meta = p?.GetProperty("meta").Clone();
        _ = Other?.PushDiscoveryAsync();
        return new { ok = true };
    }

    public List<ServicePeerInfo> ServicePeers()
    {
        if (Other is not { Meta: { } meta } o) return [];
        return [new ServicePeerInfo { NetworkId = NetworkId, NetworkName = "e2e", Ipv4 = o.Ip, Hostname = o.Name, RouteType = "p2p", LatencyMs = "1", Port = 0, GatewayPort = o.Node.Gateway.Port, Proto = "tcp", Meta = meta }];
    }

    public async Task PushDiscoveryAsync()
    {
        if (_conn is null) return;
        try
        {
            await _conn.SendNotificationAsync(IpcMethods.EventDiscoveryUpdated, new EventDiscoveryUpdatedParams { ServicePeers = ServicePeers() });
        }
        catch
        {
        }
    }

    private object SetSchema(JsonElement? p)
    {
        var schema = p!.Value.GetProperty("schema").Deserialize<UiPageSchema>(IpcJsonContext.Options)!;
        lock (_lock)
        {
            Schema = schema;
            SchemaVersion++;
            foreach (var s in schema.Sections)
            {
                foreach (var i in s.Items) if (i.Value is { } v) Values[i.Key] = v;
            }
        }
        return new { ok = true };
    }

    private object UpdateValues(JsonElement? p)
    {
        lock (_lock)
        {
            foreach (var kv in p!.Value.GetProperty("values").EnumerateObject()) Values[kv.Name] = kv.Value.Clone();
        }
        return new { ok = true };
    }

    private object Notify(JsonElement? p)
    {
        var text = p!.Value.GetProperty("text").GetString() ?? string.Empty;
        Notifications.Enqueue(text);
        return new { ok = true };
    }

    public Task UiAsync(string key, string action = "click", object? value = null, string? rowId = null) =>
        _conn!.SendNotificationAsync(IpcMethods.EventUiAction, new EventUiActionParams
        {
            MenuId = "main",
            Key = key,
            Action = action,
            Value = value is null ? null : JsonSerializer.SerializeToElement(value),
            RowId = rowId
        });

    public Task PageOpenedAsync() => _conn!.SendNotificationAsync(IpcMethods.EventPageOpened, new EventPageOpenedParams { MenuId = "main" });

    public JsonElement? Row(string id)
    {
        lock (_lock)
        {
            if (!Values.TryGetValue("rows", out var rows) || rows.ValueKind != JsonValueKind.Array) return null;
            foreach (var r in rows.EnumerateArray())
            {
                if (r.TryGetProperty("id", out var rid) && rid.GetString() == id) return r.Clone();
            }
            return null;
        }
    }

    public string RowsDump()
    {
        lock (_lock) return Values.TryGetValue("rows", out var rows) ? rows.ToString() : "(no rows)";
    }

    public bool HasSection(string id)
    {
        lock (_lock) return Schema?.Sections.Any(s => s.Id == id) == true;
    }

    public bool Notified(string contains) => Notifications.Any(n => n.Contains(contains, StringComparison.Ordinal));

    /// <summary>保存当前页面（schema + values）供截图。</summary>
    public void Snapshot(string dir, string name)
    {
        Directory.CreateDirectory(dir);
        lock (_lock)
        {
            File.WriteAllText(Path.Combine(dir, name + ".schema.json"), JsonSerializer.Serialize(Schema, IpcJsonContext.Options));
            File.WriteAllText(Path.Combine(dir, name + ".values.json"), JsonSerializer.Serialize(Values));
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_conn is not null) await _conn.SendNotificationAsync(IpcMethods.EventShutdown, new { });
        }
        catch
        {
        }
        if (_proc is not null)
        {
            if (!_proc.WaitForExit(4000)) _proc.Kill(entireProcessTree: true);
        }
        if (_conn is not null) await _conn.DisposeAsync();
        _pipe?.Dispose();
        await Node.DisposeAsync();
    }
}
