using System.Globalization;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using RemoteEasyTier.Model;
using RemoteEasyTier.Remote;
using RemoteEasyTier.Ssh;
using static EasyTierExt.Contracts.Localization.Lang;

namespace RemoteEasyTier;

/// <summary>
/// 插件逻辑：服务器列表、连接、远程操作与界面推送。远程操作同一时间只进行一个（状态行显示进度，按钮暂时不可用）；
/// 操作结果用顶栏通知反馈。
/// </summary>
public sealed class RemoteApp : IAsyncDisposable
{
    private readonly IHostPort _host;
    private readonly IShellConnector _connector;
    private readonly IReleaseSource _releases;
    private readonly ServerStore? _store;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _uiGate = new(1, 1);

    private List<ServerProfile> _servers;
    private string? _selectedId;

    // 当前连接
    private IRemoteShell? _shell;
    private RemoteEasyTierClient? _client;
    private RemoteProbe? _probe;
    private string? _toml;
    private bool _configExists;
    private string _logs = string.Empty;
    private RemoteNodeStatus? _node;
    private bool _connecting;
    private string? _error;
    private string? _changedFingerprint;
    private CancellationTokenSource? _connectionCts;

    // 远程操作
    private string? _busy;
    /// <summary>连接时得知 sudo 需要密码的服务器（服务器设置里显示“sudo 密码”）。</summary>
    private readonly HashSet<string> _sudoNeedsPassword = new(StringComparer.Ordinal);
    private bool _readingLogs;
    private double? _progress;
    private string? _latestTag;

    // 浮层
    private string? _overlay;
    private ServerForm? _form;
    private string? _legacyDraft;

    public RemoteApp(IHostPort host, IShellConnector connector, IReleaseSource releases, ServerStore? store, List<ServerProfile>? servers = null)
    {
        _host = host;
        _connector = connector;
        _releases = releases;
        _store = store;
        _servers = servers ?? store?.Load() ?? [];
        _selectedId = _servers.FirstOrDefault()?.Id;
    }

    /// <summary>当前页面状态（测试与截图用）。</summary>
    public RemoteView View
    {
        get
        {
            lock (_lock)
            {
                return new RemoteView
                {
                    Servers = _servers.ToList(),
                    SelectedId = _selectedId,
                    Connecting = _connecting,
                    Connected = _client is not null,
                    Error = _error,
                    HostKeyChanged = _changedFingerprint is not null,
                    Probe = _probe,
                    Toml = _toml,
                    ConfigExists = _configExists,
                    Logs = _logs,
                    Node = _node,
                    Busy = _busy,
                    Progress = _progress,
                    LatestTag = _latestTag,
                    Overlay = _overlay,
                    Form = _form
                };
            }
        }
    }

    public async Task StartAsync()
    {
        await RebuildAsync().ConfigureAwait(false);
        Quietly(FetchLatestTagAsync);
    }

    // ---------------- 推送界面 ----------------

    private async Task RebuildAsync()
    {
        var v = View;
        await _host.SetSchemaAsync(RemoteUi.BuildSchema(v, _host.HasUiFeature, _host.CanPickFiles)).ConfigureAwait(false);
        await _host.UpdateValuesAsync(RemoteUi.BuildValues(v, _host.HasUiFeature)).ConfigureAwait(false);
    }

    private Task PushValuesAsync() => _host.UpdateValuesAsync(RemoteUi.BuildValues(View, _host.HasUiFeature));

    private Task NotifyAsync(string text, string severity = UiNotifySeverities.Info) => _host.NotifyAsync(text, severity);

    /// <summary>最近一个后台任务（连接、远程操作），测试等待它完成。</summary>
    internal Task LastBackground { get; private set; } = Task.CompletedTask;

    private void Background(Func<Task> work) => LastBackground = RunQuietly(work);

    private static void Quietly(Func<Task> work) => _ = RunQuietly(work);

    private static Task RunQuietly(Func<Task> work) => Task.Run(async () =>
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 后台任务失败不影响界面
        }
    });

    private async Task FetchLatestTagAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var tag = await _releases.GetLatestTagAsync(cts.Token).ConfigureAwait(false);
        lock (_lock) _latestTag = tag;
        await PushValuesAsync().ConfigureAwait(false);
    }

    // ---------------- 界面操作 ----------------

    public async Task HandleUiActionAsync(EventUiActionParams ev)
    {
        await _uiGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await HandleCoreAsync(ev).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await NotifyAsync(Shorten(ex.Message), UiNotifySeverities.Error).ConfigureAwait(false);
        }
        finally
        {
            _uiGate.Release();
        }
    }

    private static string? Str(JsonElement? v) => v is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;

    private static string Shorten(string text, int max = 80) => text.Length <= max ? text : text[..max] + "…";

    private async Task HandleCoreAsync(EventUiActionParams ev)
    {
        if (ev.Action == EasyTierExt.Contracts.Models.UiOverlay.DismissAction && ev.Key == _overlay)
        {
            await CloseOverlayAsync().ConfigureAwait(false);
            return;
        }
        if (ev.Key.StartsWith("f_", StringComparison.Ordinal))
        {
            await HandleFormAsync(ev).ConfigureAwait(false);
            return;
        }
        switch (ev.Key)
        {
            case RemoteUi.KeyServer when Str(ev.Value) is { } id && id != _selectedId:
                await DisconnectAsync().ConfigureAwait(false);
                lock (_lock)
                {
                    _selectedId = id;
                    _overlay = null;
                }
                await RebuildAsync().ConfigureAwait(false);
                StartConnect();
                return;
            case "btn_add":
                lock (_lock)
                {
                    _form = new ServerForm { IsNew = true, Draft = new ServerProfile() };

                    _overlay = _overlay == RemoteUi.OverlayForm ? null : RemoteUi.OverlayForm;
                }
                await RebuildAsync().ConfigureAwait(false);
                return;
            case "btn_settings" when View.Selected is { } sel:
                lock (_lock)
                {
                    _form = new ServerForm
                    {
                        Draft = sel.Clone(),
                        KeyEncrypted = sel.Auth == ServerProfile.AuthKey && KeyFiles.IsEncrypted(sel.KeyPath),
                        SudoNeedsPassword = _sudoNeedsPassword.Contains(sel.Id)
                    };
                    _overlay = _overlay == RemoteUi.OverlayForm ? null : RemoteUi.OverlayForm;
                }
                await RebuildAsync().ConfigureAwait(false);
                return;
            case "rs_later":
                await CloseOverlayAsync().ConfigureAwait(false);
                return;
            case "rs_ok":
                bool running = View.Probe?.IsRunning == true;
                await CloseOverlayAsync().ConfigureAwait(false);
                HandleStateAction(running ? RemoteUi.ActRestart : RemoteUi.ActStart);
                return;
            case "del_cancel":
                await CloseOverlayAsync().ConfigureAwait(false);
                return;
            case "del_ok":
                await DeleteSelectedAsync().ConfigureAwait(false);
                return;
            case "btn_connect":
                if (_client is null && !_connecting)
                    StartConnect();
                return;
            case "btn_disconnect":
                if (_client is not null || _connecting)
                {
                    await DisconnectAsync().ConfigureAwait(false);
                    await RebuildAsync().ConfigureAwait(false);
                }
                return;
            case RemoteUi.KeyState:
                HandleStateAction(ev.Action);
                return;
            case RemoteUi.KeyConfig:
                HandleConfigAction(ev.Action, Str(ev.Value));
                return;
            case RemoteUi.KeyConfigText:
                lock (_lock) _legacyDraft = Str(ev.Value);
                return;
            case "legacy_save":
                HandleConfigAction("save", _legacyDraft ?? _toml);
                return;
            case "legacy_save_restart":
                HandleConfigAction("save_restart", _legacyDraft ?? _toml);
                return;
        }
    }

    private void HandleStateAction(string action)
    {
        switch (action)
        {
            case RemoteUi.ActRetry:
                StartConnect();
                break;
            case RemoteUi.ActTrust:
                TrustChangedHostKey();
                break;
            case RemoteUi.ActInstall:
                StartOperation(Tr("正在准备安装 EasyTier…", "Preparing to install EasyTier…"), InstallCoreAsync);
                break;
            case RemoteUi.ActStart or RemoteUi.ActStop or RemoteUi.ActRestart or RemoteUi.ActEnable or RemoteUi.ActDisable:
                StartOperation(ServiceText(action), async (c, ct) =>
                {
                    await c.ServiceAsync(action, ct).ConfigureAwait(false);
                    await RefreshAsync(c, logs: true, ct).ConfigureAwait(false);
                    return ServiceDone(action);
                });
                break;
        }
    }

    private static string ServiceText(string verb) => verb switch
    {
        "start" => Tr("正在启动…", "Starting…"),
        "stop" => Tr("正在停止…", "Stopping…"),
        "restart" => Tr("正在重启…", "Restarting…"),
        "enable" => Tr("正在开启开机自启…", "Turning on start at boot…"),
        _ => Tr("正在关闭开机自启…", "Turning off start at boot…")
    };

    private static string ServiceDone(string verb) => verb switch
    {
        "start" => Tr("已启动", "Started"),
        "stop" => Tr("已停止", "Stopped"),
        "restart" => Tr("已重启", "Restarted"),
        "enable" => Tr("已开启开机自启", "Start at boot is on"),
        _ => Tr("已关闭开机自启", "Start at boot is off")
    };

    private void HandleConfigAction(string action, string? toml)
    {
        switch (action)
        {
            case "refresh_logs":
                // 主程序停留在“运行日志”时每 5 秒请求一次：静默读取，不显示忙碌、不打断其他操作
                Background(RefreshLogsQuietlyAsync);
                break;
            case "save" or "save_restart" when !string.IsNullOrWhiteSpace(toml):
                bool restart = action == "save_restart";
                StartOperation(Tr("正在保存配置…", "Saving config…"), async (c, ct) =>
                {
                    await c.WriteConfigAsync(toml, ct).ConfigureAwait(false);
                    lock (_lock)
                    {
                        _toml = toml;
                        _configExists = true;
                        _legacyDraft = null;
                    }
                    if (restart)
                    {
                        SetBusy(Tr("正在重启服务…", "Restarting service…"));
                        await c.ServiceAsync("restart", ct).ConfigureAwait(false);
                    }
                    await RefreshAsync(c, logs: restart, ct).ConfigureAwait(false);
                    if (restart) return Tr("配置已保存并重启服务", "Config saved and service restarted");
                    // 保存后询问是否重启（服务没在运行时问是否启动）
                    lock (_lock) _overlay = RemoteUi.OverlayRestart;
                    return null;
                });
                break;
        }
    }

    // ---------------- 服务器表单 ----------------

    private async Task HandleFormAsync(EventUiActionParams ev)
    {
        var f = _form;
        if (f is null) return;
        var d = f.Draft;
        var text = Str(ev.Value);
        switch (ev.Key)
        {
            case "f_name": d.Name = (text ?? string.Empty).Trim(); return;
            case "f_host":
                (d.Host, d.Port) = ServerProfile.ParseHostPort(text);
                return;
            case "f_user": d.User = (text ?? string.Empty).Trim(); return;
            case "f_key": d.KeyPath = (text ?? string.Empty).Trim(); return;
            case "f_password": f.NewPassword = text; return;
            case "f_passphrase": f.NewPassphrase = text; return;
            case "f_sudo": f.NewSudoPassword = text; return;
            case "f_auth" when text is ServerProfile.AuthPassword or ServerProfile.AuthKey && text != d.Auth:
                d.Auth = text;
                await RebuildAsync().ConfigureAwait(false);
                return;
            case "f_pick":
                if (await _host.PickFileAsync(Tr("选择私钥文件", "Choose private key file")).ConfigureAwait(false) is { } path)
                {
                    d.KeyPath = path;
                    f.KeyEncrypted = KeyFiles.IsEncrypted(path);
                    await RebuildAsync().ConfigureAwait(false);
                }
                return;
            case "f_core":
                await CloseOverlayAsync().ConfigureAwait(false);
                HandleStateAction(RemoteUi.ActInstall);
                return;
            case "f_delete" when _selectedId is not null:
                lock (_lock) _overlay = RemoteUi.OverlayDelete;
                await RebuildAsync().ConfigureAwait(false);
                return;
            case "f_cancel":
                await CloseOverlayAsync().ConfigureAwait(false);
                return;
            case "f_test":
                await TestFormAsync(f).ConfigureAwait(false);
                return;
            case "f_save":
                await SaveFormAsync(f).ConfigureAwait(false);
                return;
        }
    }

    /// <summary>表单内容合成一份可保存的服务器（新输入的密码加密，留空的沿用已保存的）。</summary>
    private static ServerProfile Materialize(ServerForm f)
    {
        var p = f.Draft.Clone();
        if (!string.IsNullOrEmpty(f.NewPassword)) p.Password = SecretProtector.Protect(f.NewPassword);
        if (!string.IsNullOrEmpty(f.NewPassphrase)) p.KeyPassphrase = SecretProtector.Protect(f.NewPassphrase);
        if (!string.IsNullOrEmpty(f.NewSudoPassword)) p.SudoPassword = SecretProtector.Protect(f.NewSudoPassword);
        if (p.Auth == ServerProfile.AuthKey) p.Password = null;
        else
        {
            p.KeyPassphrase = null;
            p.SudoPassword = null;
        }
        return p;
    }

    private async Task TestFormAsync(ServerForm f)
    {
        var p = Materialize(f);
        if (p.Validate() is { } problem)
        {
            await NotifyAsync(problem, UiNotifySeverities.Warning).ConfigureAwait(false);
            return;
        }
        await NotifyAsync(Tr($"正在连接 {p.Address}…", $"Connecting to {p.Address}…")).ConfigureAwait(false);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var (shell, fingerprint, _) = await _connector.ConnectAsync(ToTarget(p), cts.Token).ConfigureAwait(false);
            await using (shell.ConfigureAwait(false))
            {
                var probe = await RemoteEasyTierClient.ProbeAsync(shell, p.ConfigName, cts.Token).ConfigureAwait(false);
                f.Draft.HostKey ??= fingerprint;
                string core = probe.CoreVersion is { } ver ? $"EasyTier {ver}" : Tr("未安装 EasyTier", "EasyTier not installed");
                string sudo = probe.IsRoot ? "root" : probe.Sudo switch
                {
                    "nopasswd" => Tr("免密 sudo", "Passwordless sudo"),
                    "password" => Tr("sudo 需要密码", "sudo needs a password"),
                    _ => Tr("没有 sudo", "No sudo")
                };
                await NotifyAsync(Tr($"连接成功 · {probe.Os} · {core} · {sudo}", $"Connected · {probe.Os} · {core} · {sudo}"), UiNotifySeverities.Success).ConfigureAwait(false);
                if (!probe.IsRoot && probe.Sudo == "password" && p.Auth == ServerProfile.AuthKey && !f.SudoNeedsPassword)
                {
                    // 私钥登录且 sudo 需要密码：显示“sudo 密码”
                    f.SudoNeedsPassword = true;
                    await RebuildAsync().ConfigureAwait(false);
                }
            }
        }
        catch (HostKeyMismatchException ex)
        {
            await NotifyAsync(Shorten(ex.Message), UiNotifySeverities.Error).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is RemoteOperationException or OperationCanceledException)
        {
            await NotifyAsync(ex is OperationCanceledException ? Tr("连接超时", "Connection timed out") : Shorten(ex.Message), UiNotifySeverities.Error).ConfigureAwait(false);
        }
    }

    private async Task SaveFormAsync(ServerForm f)
    {
        var p = Materialize(f);
        if (p.Validate() is { } problem)
        {
            await NotifyAsync(problem, UiNotifySeverities.Warning).ConfigureAwait(false);
            return;
        }
        bool reconnect;
        lock (_lock)
        {
            int i = _servers.FindIndex(s => s.Id == p.Id);
            var old = i >= 0 ? _servers[i] : null;
            // 主机或端口变了：重新信任指纹
            if (old is not null && (old.Host != p.Host || old.Port != p.Port)) p.HostKey = null;
            reconnect = old is null || old.Host != p.Host || old.Port != p.Port || old.User != p.User
                || old.Auth != p.Auth || old.Password != p.Password || old.KeyPath != p.KeyPath || old.KeyPassphrase != p.KeyPassphrase || old.SudoPassword != p.SudoPassword;
            if (i >= 0) _servers[i] = p;
            else _servers.Add(p);
            _selectedId = p.Id;
            _overlay = null;
            _form = null;
        }
        SaveServers();
        if (reconnect) await DisconnectAsync().ConfigureAwait(false);
        await RebuildAsync().ConfigureAwait(false);
        await NotifyAsync(f.IsNew ? Tr("已添加服务器", "Server added") : Tr("已保存服务器", "Server saved"), UiNotifySeverities.Success).ConfigureAwait(false);
        if (reconnect) StartConnect();
    }

    private async Task DeleteSelectedAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        lock (_lock)
        {
            _servers.RemoveAll(s => s.Id == _selectedId);
            _selectedId = _servers.FirstOrDefault()?.Id;
            _overlay = null;
        }
        SaveServers();
        await RebuildAsync().ConfigureAwait(false);
        await NotifyAsync(Tr("已删除服务器", "Server deleted"), UiNotifySeverities.Success).ConfigureAwait(false);
    }

    private async Task CloseOverlayAsync()
    {
        lock (_lock)
        {
            _overlay = null;
            _form = null;
        }
        await RebuildAsync().ConfigureAwait(false);
    }

    private void SaveServers()
    {
        List<ServerProfile> copy;
        lock (_lock) copy = _servers.ToList();
        _store?.Save(copy);
    }

    private static SshTarget ToTarget(ServerProfile p) => new()
    {
        Host = p.Host,
        Port = p.Port,
        User = p.User,
        Password = p.Auth == ServerProfile.AuthPassword ? SecretProtector.Unprotect(p.Password) : null,
        KeyPath = p.Auth == ServerProfile.AuthKey ? ExpandHome(p.KeyPath) : null,
        KeyPassphrase = p.Auth == ServerProfile.AuthKey ? SecretProtector.Unprotect(p.KeyPassphrase) : null,
        TrustedFingerprint = p.HostKey
    };

    private static string? ExpandHome(string? path) =>
        path is not null && (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
            : path;

    // ---------------- 连接 ----------------

    /// <summary>在后台连接当前服务器（界面先显示“正在连接”）。</summary>
    public void StartConnect() => Background(ConnectAsync);

    /// <summary>连接当前服务器、探测并读取配置与日志（测试直接等待它）。</summary>
    public async Task ConnectAsync()
    {
        ServerProfile? server;
        CancellationTokenSource cts;
        lock (_lock)
        {
            server = _servers.FirstOrDefault(s => s.Id == _selectedId)?.Clone();
            if (server is null || _connecting || _client is not null) return;
            _connecting = true;
            _error = null;
            _changedFingerprint = null;
            _connectionCts?.Dispose();
            cts = _connectionCts = new CancellationTokenSource();
        }
        await RebuildAsync().ConfigureAwait(false);

        IRemoteShell? shell = null;
        try
        {
            var (s, fingerprint, knownHostsMatch) = await _connector.ConnectAsync(ToTarget(server), cts.Token).ConfigureAwait(false);
            shell = s;
            if (string.IsNullOrEmpty(server.HostKey) && !string.IsNullOrEmpty(fingerprint))
            {
                // 首次连接：记住主机指纹，以后不同就拒绝（known_hosts 里已有一致的记录时说明已由 OpenSSH 验证）
                lock (_lock)
                {
                    if (_servers.FirstOrDefault(x => x.Id == server.Id) is { } saved) saved.HostKey = fingerprint;
                }
                SaveServers();
                await NotifyAsync(knownHostsMatch
                    ? Tr($"主机指纹与 known_hosts 一致，已记住 SHA256:{Shorten(fingerprint, 16)}", $"Host fingerprint matches known_hosts. Remembered SHA256:{Shorten(fingerprint, 16)}")
                    : Tr($"已信任 {server.Host} 的主机指纹 SHA256:{Shorten(fingerprint, 16)}", $"Trusted the host fingerprint of {server.Host}: SHA256:{Shorten(fingerprint, 16)}"), UiNotifySeverities.Info).ConfigureAwait(false);
            }

            var probe = await RemoteEasyTierClient.ProbeAsync(shell, server.ConfigName, cts.Token).ConfigureAwait(false);
            var mode = RemoteCommands.ChoosePrivilege(probe)
                ?? throw new RemoteOperationException(Tr($"用户 {server.User} 不是 root，服务器上也没有 sudo，无法管理 EasyTier", $"User {server.User} isn't root and the server has no sudo, so EasyTier can't be managed"));
            string? sudoPassword = server.Auth == ServerProfile.AuthPassword
                ? SecretProtector.Unprotect(server.Password)
                : SecretProtector.Unprotect(server.SudoPassword);
            if (mode == PrivilegeMode.SudoPassword) lock (_lock) _sudoNeedsPassword.Add(server.Id);
            if (mode == PrivilegeMode.SudoPassword && string.IsNullOrEmpty(sudoPassword))
                throw new RemoteOperationException(Tr("sudo 需要密码：请在服务器设置中填写 sudo 密码", "sudo needs a password: enter the sudo password in server settings"));
            var client = new RemoteEasyTierClient(shell, server.ConfigName, mode, sudoPassword);

            var config = probe.IsSystemd ? await client.ReadConfigAsync(cts.Token).ConfigureAwait(false) : null;
            string logs = string.Empty;
            if (probe.HasUnit)
            {
                try
                {
                    logs = await client.LogsAsync(cts.Token).ConfigureAwait(false);
                }
                catch (RemoteOperationException ex)
                {
                    logs = ex.Message;
                }
            }
            var node = probe.IsRunning && config is not null && RemoteCommands.RpcPort(config) is { } port
                ? await client.NodeStatusAsync(port, cts.Token).ConfigureAwait(false)
                : null;
            lock (_lock)
            {
                if (cts.IsCancellationRequested) throw new OperationCanceledException();
                _shell = shell;
                _client = client;
                _probe = probe;
                _toml = config ?? RemoteCommands.DefaultToml(server.ConfigName);
                _configExists = config is not null;
                _logs = logs;
                _node = node;
                _connecting = false;
            }
            shell = null;
        }
        catch (HostKeyMismatchException ex)
        {
            lock (_lock)
            {
                _error = ex.Message;
                // known_hosts 不符时不能在插件里改为信任（需要先更新 known_hosts）
                _changedFingerprint = ex.FromKnownHosts ? null : ex.Actual;
            }
        }
        catch (OperationCanceledException)
        {
            // 用户断开或切换了服务器
        }
        catch (Exception ex)
        {
            lock (_lock) _error = ex is RemoteOperationException ? ex.Message : Tr($"连接失败：{ex.Message}", $"Connection failed: {ex.Message}");
        }
        finally
        {
            lock (_lock) _connecting = false;
            if (shell is not null) await shell.DisposeAsync().ConfigureAwait(false);
        }
        await RebuildAsync().ConfigureAwait(false);
    }

    private void TrustChangedHostKey()
    {
        lock (_lock)
        {
            if (_changedFingerprint is null || _servers.FirstOrDefault(s => s.Id == _selectedId) is not { } s) return;
            s.HostKey = _changedFingerprint;
            _changedFingerprint = null;
        }
        SaveServers();
        StartConnect();
    }

    public async Task DisconnectAsync()
    {
        IRemoteShell? shell;
        lock (_lock)
        {
            _connectionCts?.Cancel();
            shell = _shell;
            _shell = null;
            _client = null;
            _probe = null;
            _toml = null;
            _logs = string.Empty;
            _node = null;
            _error = null;
            _changedFingerprint = null;
            _legacyDraft = null;
        }
        if (shell is not null) await shell.DisposeAsync().ConfigureAwait(false);
    }

    // ---------------- 远程操作 ----------------

    private void SetBusy(string text, double? progress = null)
    {
        lock (_lock)
        {
            _busy = text;
            _progress = progress;
        }
        Quietly(PushValuesAsync);
    }

    /// <summary>在后台执行一个远程操作；已有操作在进行时提示稍候。</summary>
    private void StartOperation(string text, Func<RemoteEasyTierClient, CancellationToken, Task<string?>> work) =>
        Background(() => RunOperationAsync(text, work));

    /// <summary>执行一个远程操作（测试直接等待它）：成功时通知返回的文字，失败时通知原因；之后刷新界面。</summary>
    public async Task RunOperationAsync(string text, Func<RemoteEasyTierClient, CancellationToken, Task<string?>> work)
    {
        RemoteEasyTierClient? client;
        CancellationToken ct;
        lock (_lock)
        {
            client = _client;
            ct = _connectionCts?.Token ?? CancellationToken.None;
            if (client is null) return;
            if (_busy is not null)
            {
                Quietly(() => NotifyAsync(Tr("请等当前操作完成", "Please wait for the current operation to finish"), UiNotifySeverities.Warning));
                return;
            }
            _busy = text;
            _progress = null;
        }
        await PushValuesAsync().ConfigureAwait(false);
        string? done = null;
        string? error = null;
        try
        {
            done = await work(client, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            error = ex is RemoteOperationException ? ex.Message : Tr($"操作失败：{ex.Message}", $"Operation failed: {ex.Message}");
        }
        finally
        {
            lock (_lock)
            {
                _busy = null;
                _progress = null;
            }
        }
        await RebuildAsync().ConfigureAwait(false);
        if (error is not null) await NotifyAsync(Shorten(error), UiNotifySeverities.Error).ConfigureAwait(false);
        else if (done is not null) await NotifyAsync(done, UiNotifySeverities.Success).ConfigureAwait(false);
    }

    /// <summary>静默刷新日志：没有连接、有操作在进行或上一次还没读完时跳过；读取失败不提示（下次再试）。</summary>
    internal async Task RefreshLogsQuietlyAsync()
    {
        RemoteEasyTierClient? client;
        CancellationToken ct;
        lock (_lock)
        {
            client = _client;
            ct = _connectionCts?.Token ?? CancellationToken.None;
            if (client is null || _busy is not null || _readingLogs || _probe is not { HasUnit: true }) return;
            _readingLogs = true;
        }
        try
        {
            var logs = await client.LogsAsync(ct).ConfigureAwait(false);
            bool changed;
            lock (_lock)
            {
                changed = _logs != logs;
                _logs = logs;
            }
            if (changed) await PushValuesAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 连接断开等由连接状态处理；日志下次再读
        }
        finally
        {
            lock (_lock) _readingLogs = false;
        }
    }

    /// <summary>重新探测服务状态与节点信息（可选读取日志）。</summary>
    private async Task RefreshAsync(RemoteEasyTierClient c, bool logs, CancellationToken ct)
    {
        var probe = await c.ProbeAsync(ct).ConfigureAwait(false);
        string? toml;
        lock (_lock) toml = _toml;
        var node = probe.IsRunning && toml is not null && RemoteCommands.RpcPort(toml) is { } port
            ? await c.NodeStatusAsync(port, ct).ConfigureAwait(false)
            : null;
        string? newLogs = null;
        if (logs && probe.HasUnit)
        {
            try
            {
                newLogs = await c.LogsAsync(ct).ConfigureAwait(false);
            }
            catch (RemoteOperationException ex)
            {
                newLogs = ex.Message;
            }
        }
        lock (_lock)
        {
            _probe = probe;
            _node = node;
            if (newLogs is not null) _logs = newLogs;
        }
    }

    private async Task<string?> InstallCoreAsync(RemoteEasyTierClient c, CancellationToken ct)
    {
        RemoteProbe probe;
        lock (_lock) probe = _probe!;
        if (!probe.IsSystemd) throw new RemoteOperationException(Tr("目前只支持使用 systemd 的 Linux", "Only Linux with systemd is supported for now"));
        var arch = CoreRelease.MapArch(probe.Machine, probe.ArmHardFloat)
            ?? throw new RemoteOperationException(Tr($"不支持的服务器架构：{probe.Machine}", $"Unsupported server architecture: {probe.Machine}"));
        SetBusy(Tr("正在获取 EasyTier 最新版本…", "Getting the latest EasyTier version…"));
        var tag = await _releases.GetLatestTagAsync(ct).ConfigureAwait(false);
        lock (_lock) _latestTag = tag;
        string downloading = Tr($"正在下载 EasyTier {tag}（{arch}）…", $"Downloading EasyTier {tag} ({arch})…");
        SetBusy(downloading, 0);
        var progress = new Progress<double>(p => SetBusy(downloading, p));
        var (core, cli) = await _releases.GetBinariesAsync(arch, tag, progress, ct).ConfigureAwait(false);
        SetBusy(Tr($"正在上传并安装 EasyTier {tag}…", $"Uploading and installing EasyTier {tag}…"), -1);
        var version = await c.InstallCoreAsync(core, cli, ct).ConfigureAwait(false);

        // 第一次安装：服务器上还没有配置时写入当前（默认）配置，服务可以直接启动
        bool exists;
        string? toml;
        lock (_lock)
        {
            exists = _configExists;
            toml = _toml;
        }
        string done = Tr($"已安装 EasyTier {version}", $"Installed EasyTier {version}");
        if (!exists && toml is not null)
        {
            try
            {
                await c.WriteConfigAsync(toml, ct).ConfigureAwait(false);
                lock (_lock) _configExists = true;
            }
            catch (RemoteOperationException)
            {
                done += Tr("，请填写网络配置后保存", ". Fill in the network config and save");
            }
        }
        await RefreshAsync(c, logs: true, ct).ConfigureAwait(false);
        return done;
    }

    /// <summary>打开页面时自动连接当前服务器（没有连接、没有出错时）。</summary>
    public void OnPageOpened()
    {
        lock (_lock)
        {
            if (_selectedId is null || _client is not null || _connecting || _error is not null) return;
        }
        StartConnect();
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _uiGate.Dispose();
    }
}
