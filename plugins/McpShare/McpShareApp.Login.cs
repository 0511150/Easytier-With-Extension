using System.Collections.Concurrent;
using System.Diagnostics;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using McpShare.Auth;
using McpShare.Cli;
using McpShare.Model;

namespace McpShare;

/// <summary>
/// 登录：远程 MCP 的 OAuth 登录（令牌存在插件数据目录 oauth.json，读取工具与组网转发时附上，过期前自动刷新），
/// 以及命令行工具的登录（在终端里运行该工具的登录命令，之后检测是否已登录）。
/// </summary>
internal sealed partial class McpShareApp
{
    private const string TokensFile = "oauth.json";
    private Dictionary<string, OAuthToken>? _tokens;
    private readonly ConcurrentDictionary<string, byte> _loggingIn = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CliLoginState> _cliLogin = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _tokenGate = new(1, 1);

    /// <summary>已保存的令牌（按 <see cref="McpOAuth.KeyOf"/>）；调用方持有 _lock。</summary>
    private Dictionary<string, OAuthToken> TokensLocked() =>
        _tokens ??= _files.Load<Dictionary<string, OAuthToken>>(TokensFile) ?? new Dictionary<string, OAuthToken>(StringComparer.Ordinal);

    private OAuthToken? TokenFor(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        lock (_lock) return TokensLocked().GetValueOrDefault(McpOAuth.KeyOf(url));
    }

    private bool HasToken(string? url) => TokenFor(url) is not null;

    private void SaveTokens()
    {
        lock (_lock) _files.Save(TokensFile, TokensLocked());
    }

    /// <summary>远程 MCP（http / https）才能登录。</summary>
    private static bool CanLogin(McpDefinition def) =>
        def.IsRemote && Uri.TryCreate(def.Url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";

    private static bool HasAuthorizationHeader(McpDefinition def) =>
        def.Headers.Keys.Any(k => string.Equals(k, "Authorization", StringComparison.OrdinalIgnoreCase));

    public string? UpstreamAuthorization(LocalService service) =>
        service.Kind == ServiceKind.Http && !HasAuthorizationHeader(service.Definition) && TokenFor(service.Definition.Url) is { } t ? t.Authorization : null;

    /// <summary>读取工具前取当前令牌（快过期时先刷新）；没有登录时为 null。</summary>
    private async Task<string?> FreshAuthorizationAsync(McpDefinition def, CancellationToken ct)
    {
        if (!CanLogin(def) || HasAuthorizationHeader(def) || TokenFor(def.Url) is not { } token) return null;
        if (token.Expiring) token = await RefreshTokenAsync(def.Url!, ct) ?? token;
        return token.Authorization;
    }

    /// <summary>刷新一个令牌并保存；刷新失败时保留旧令牌（服务会返回 401，行里显示需要登录）。</summary>
    private async Task<OAuthToken?> RefreshTokenAsync(string url, CancellationToken ct)
    {
        await _tokenGate.WaitAsync(ct);
        try
        {
            if (TokenFor(url) is not { } current) return null;
            if (!current.Expiring) return current;
            var fresh = await McpOAuth.RefreshAsync(current, ct);
            lock (_lock) TokensLocked()[McpOAuth.KeyOf(url)] = fresh;
            SaveTokens();
            return fresh;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    /// <summary>每分钟检查一次：组网转发用的令牌快过期时刷新（转发时同步读取当前令牌）。</summary>
    private async Task RefreshExpiringTokensAsync()
    {
        List<string> urls;
        lock (_lock) urls = TokensLocked().Where(kv => kv.Value.Expiring && kv.Value.RefreshToken is not null).Select(kv => kv.Key).ToList();
        foreach (var url in urls) await RefreshTokenAsync(url, _cts.Token);
    }

    private bool IsLoggingIn(string key) => _loggingIn.ContainsKey(key);

    /// <summary>在浏览器里登录一个远程 MCP；完成后重新读取工具，HTTPS 服务开始在组网里提供。</summary>
    private async Task LoginMcpAsync(LocalRow row)
    {
        string key = "l:" + row.Name;
        string url = row.Definition.Url ?? string.Empty;
        if (!_loggingIn.TryAdd(key, 0)) return;
        MarkDirty();
        try
        {
            await NotifyAsync($"正在打开浏览器登录 {row.Name}…");
            var token = await McpOAuth.LoginAsync(url, OpenBrowser, TimeSpan.FromMinutes(5), _cts.Token);
            lock (_lock) TokensLocked()[McpOAuth.KeyOf(url)] = token;
            SaveTokens();
            await NotifyAsync($"已登录 {row.Name}", UiNotifySeverities.Success);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            await NotifyAsync($"登录 {row.Name} 失败：{Shorten(ex.Message, 60)}", UiNotifySeverities.Error);
            return;
        }
        finally
        {
            _loggingIn.TryRemove(key, out _);
            MarkDirty();
        }
        await SyncGatewayAsync();
        Interlocked.Increment(ref _rev);
        ProbeRow(row);
    }

    private async Task LogoutMcpAsync(LocalRow row)
    {
        bool removed;
        lock (_lock) removed = TokensLocked().Remove(McpOAuth.KeyOf(row.Definition.Url ?? string.Empty));
        if (!removed) return;
        SaveTokens();
        await SyncGatewayAsync();
        Interlocked.Increment(ref _rev);
        ProbeRow(row);
        await NotifyAsync($"已退出 {row.Name} 的登录");
    }

    private static void OpenBrowser(string url)
    {
        var psi = OperatingSystem.IsWindows() ? new ProcessStartInfo(url) { UseShellExecute = true }
            : new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { UseShellExecute = false, ArgumentList = { url } };
        using var _ = Process.Start(psi);
    }

    // ---------------- 命令行工具 ----------------

    private CliLoginState CliLoginOf(CliInfo cli) => _cliLogin.GetValueOrDefault(cli.Name, CliLoginState.Unknown);

    /// <summary>检测各工具是否已登录（检测完成后刷新行）。</summary>
    private async Task CheckCliLoginsAsync(IEnumerable<CliInfo> clis)
    {
        var tasks = clis.Where(c => CliLogin.For(c.Name)?.Status is not null && !c.Custom).Select(async c =>
        {
            _cliLogin.TryAdd(c.Name, CliLoginState.Checking);
            var state = await CliLogin.CheckAsync(c, _cts.Token);
            _cliLogin[c.Name] = state;
            MarkDirty();
        });
        await Task.WhenAll(tasks);
    }

    /// <summary>在终端里运行登录命令；终端关闭或检测到已登录后更新行。</summary>
    private async Task LoginCliAsync(CliInfo cli)
    {
        string key = "c:" + cli.Name;
        if (!_loggingIn.TryAdd(key, 0)) return;
        MarkDirty();
        try
        {
            Process? terminal;
            try
            {
                terminal = CliLogin.LaunchInTerminal(cli);
            }
            catch (Exception ex)
            {
                await NotifyAsync(Shorten(ex.Message, 80), UiNotifySeverities.Error);
                return;
            }
            await NotifyAsync($"已打开终端登录 {cli.DisplayName}，按提示完成即可");
            // 最多等 10 分钟：终端退出（Windows）或检测到已登录就结束
            var until = DateTime.UtcNow.AddMinutes(10);
            while (DateTime.UtcNow < until && !_cts.IsCancellationRequested)
            {
                bool exited = terminal is null || terminal.HasExited;
                if (!exited) await Task.WhenAny(terminal!.WaitForExitAsync(_cts.Token), Task.Delay(TimeSpan.FromSeconds(OperatingSystem.IsWindows() ? 30 : 5), _cts.Token));
                if (CliLogin.For(cli.Name)?.Status is null) break;
                var state = await CliLogin.CheckAsync(cli, _cts.Token);
                _cliLogin[cli.Name] = state;
                MarkDirty();
                if (state == CliLoginState.LoggedIn)
                {
                    await NotifyAsync($"{cli.DisplayName} 已登录", UiNotifySeverities.Success);
                    break;
                }
                if (exited || terminal!.HasExited) break;
            }
            terminal?.Dispose();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _loggingIn.TryRemove(key, out _);
            MarkDirty();
        }
    }
}
