using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static EasyTierExt.Contracts.Localization.Lang;

namespace RemoteEasyTier.Remote;

/// <summary>远程命令的提权方式：已是 root、免密 sudo、需要密码的 sudo。</summary>
public enum PrivilegeMode
{
    Root,
    SudoNoPassword,
    SudoPassword
}

/// <summary>探测结果（<see cref="RemoteCommands.ProbeScript"/> 的输出）。</summary>
public sealed record RemoteProbe
{
    public bool IsRoot { get; init; }
    public string Machine { get; init; } = string.Empty;
    public bool ArmHardFloat { get; init; }
    public string Hostname { get; init; } = string.Empty;
    public string Os { get; init; } = string.Empty;
    /// <summary>systemd、openrc 或 other。</summary>
    public string Init { get; init; } = "other";
    /// <summary>已安装核心的版本（如 2.4.5-1a2b3c4），未安装时为 null。</summary>
    public string? CoreVersion { get; init; }
    public bool HasUnit { get; init; }
    /// <summary><c>systemctl is-active</c> 的结果（active、inactive、failed、activating…）。</summary>
    public string Active { get; init; } = string.Empty;
    /// <summary><c>systemctl is-enabled</c> 的结果（enabled、disabled…）。</summary>
    public string Enabled { get; init; } = string.Empty;
    /// <summary>非 root 时 sudo 是否免密：nopasswd、password，或没有 sudo 时为空。</summary>
    public string Sudo { get; init; } = string.Empty;

    public bool IsSystemd => Init == "systemd";
    public bool IsRunning => Active is "active" or "activating" or "reloading";
    public bool IsAutoStart => Enabled is "enabled" or "enabled-runtime";
}

/// <summary>节点状态（easytier-cli <c>node info</c> / <c>peer list</c>）。</summary>
public sealed record RemoteNodeStatus(string Ipv4, string Hostname, int PeerCount);

/// <summary>
/// 远程管理 EasyTier 的 shell 命令（纯函数，便于测试）。目录与服务沿用官方 install.sh：
/// <c>/opt/easytier/easytier-core</c>、<c>easytier-cli</c>、<c>config/&lt;名称&gt;.conf</c>，systemd 模板服务 <c>easytier@&lt;名称&gt;</c>。
/// 所有脚本都经 <c>sh -c</c> 执行，不依赖登录 shell 的语法。
/// </summary>
public static partial class RemoteCommands
{
    public const string InstallDir = "/opt/easytier";
    public const string CorePath = InstallDir + "/easytier-core";
    public const string CliPath = InstallDir + "/easytier-cli";
    public const string ConfigDir = InstallDir + "/config";
    public const string UnitPath = "/etc/systemd/system/easytier@.service";
    public const int DefaultRpcPort = 15888;
    public const int LogLines = 300;

    /// <summary>读取配置时文件不存在的退出码。</summary>
    public const int ExitNoConfig = 3;

    /// <summary>核心检查配置不通过的退出码。</summary>
    public const int ExitBadConfig = 4;

    /// <summary>与官方 install.sh 相同的 systemd 模板服务。</summary>
    public const string UnitFile = """
        [Unit]
        Description=EasyTier Service
        Wants=network.target
        After=network.target network.service
        StartLimitIntervalSec=0

        [Service]
        Type=simple
        WorkingDirectory=/opt/easytier
        ExecStart=/opt/easytier/easytier-core -c /opt/easytier/config/%i.conf
        Restart=always
        RestartSec=1s

        [Install]
        WantedBy=multi-user.target
        """;

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,64}$")]
    private static partial Regex ConfigNamePattern();

    /// <summary>配置名（服务实例名与文件名）只允许字母、数字与 <c>_ . -</c>，且不能是 . / ..。</summary>
    public static bool IsValidConfigName(string? name) =>
        name is not null && ConfigNamePattern().IsMatch(name) && name is not ("." or "..");

    public static string ConfigPath(string name) => $"{ConfigDir}/{RequireName(name)}.conf";

    public static string UnitName(string name) => $"easytier@{RequireName(name)}";

    private static string RequireName(string name) =>
        IsValidConfigName(name) ? name : throw new ArgumentException(Tr($"配置名无效：{name}", $"Invalid config name: {name}"), nameof(name));

    /// <summary>单引号转义：任意字符串都作为一个参数传给 sh。</summary>
    public static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    /// <summary>换行统一为 LF（脚本经 sh 解析，CR 会成为单词的一部分）。</summary>
    public static string ToLf(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>
    /// 包装成经 SSH 执行的命令：普通命令 <c>sh -c '…'</c>；需要特权时按 <paramref name="mode"/> 加 sudo，
    /// 需要密码时用 <c>sudo -k -S</c> 从标准输入读密码（不出现在命令行里），返回要写入标准输入的内容。
    /// </summary>
    public static (string Command, string? Stdin) Wrap(string script, bool privileged, PrivilegeMode mode, string? sudoPassword)
    {
        // 脚本写在 C# 原始字符串里：在 Windows 上检出（core.autocrlf）编译时换行是 CRLF，sh 会把 “then\r” “fi\r” 当成普通单词而报语法错误
        var sh = "sh -c " + Quote(ToLf(script));
        if (!privileged || mode == PrivilegeMode.Root) return (sh, null);
        return mode == PrivilegeMode.SudoNoPassword
            ? ("sudo -n " + sh, null)
            : ("sudo -k -S -p '' " + sh, (sudoPassword ?? string.Empty) + "\n");
    }

    // ---------------- 探测 ----------------

    /// <summary>探测系统、架构、init、已安装的核心与服务状态（不需要特权）。</summary>
    public static string ProbeScript(string name)
    {
        var unit = Quote(UnitName(name));
        return $$"""
            echo "uid=$(id -u)"
            echo "arch=$(uname -m)"
            echo "hostname=$(hostname 2>/dev/null || cat /etc/hostname 2>/dev/null)"
            echo "os=$( (. /etc/os-release 2>/dev/null && echo "$PRETTY_NAME") || uname -sr)"
            if command -v systemctl >/dev/null 2>&1 && [ -d /run/systemd/system ]; then echo init=systemd; elif command -v rc-service >/dev/null 2>&1; then echo init=openrc; else echo init=other; fi
            if grep -qw half /proc/cpuinfo 2>/dev/null; then echo armhf=1; fi
            if [ -x {{CorePath}} ]; then echo "version=$({{CorePath}} --version 2>/dev/null | head -n 1)"; fi
            if [ -f {{UnitPath}} ]; then echo unit=1; fi
            if command -v systemctl >/dev/null 2>&1; then echo "active=$(systemctl is-active {{unit}} 2>/dev/null)"; echo "enabled=$(systemctl is-enabled {{unit}} 2>/dev/null)"; fi
            if [ "$(id -u)" != 0 ] && command -v sudo >/dev/null 2>&1; then if sudo -n true 2>/dev/null; then echo sudo=nopasswd; else echo sudo=password; fi; fi
            exit 0
            """;
    }

    public static RemoteProbe ParseProbe(string output)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n'))
        {
            var t = line.TrimEnd('\r');
            int eq = t.IndexOf('=');
            if (eq > 0) map[t[..eq]] = t[(eq + 1)..].Trim();
        }
        string Get(string k) => map.TryGetValue(k, out var v) ? v : string.Empty;
        return new RemoteProbe
        {
            IsRoot = Get("uid") == "0",
            Machine = Get("arch"),
            ArmHardFloat = Get("armhf") == "1",
            Hostname = Get("hostname"),
            Os = Get("os"),
            Init = Get("init") is { Length: > 0 } i ? i : "other",
            CoreVersion = map.TryGetValue("version", out var ver) ? ParseVersion(ver) : null,
            HasUnit = Get("unit") == "1",
            Active = Get("active"),
            Enabled = Get("enabled"),
            Sudo = Get("sudo")
        };
    }

    [GeneratedRegex(@"\d+\.\d+\.\d+[0-9A-Za-z.+-]*")]
    private static partial Regex VersionPattern();

    /// <summary><c>easytier-core 2.4.5-1a2b3c4</c> → <c>2.4.5-1a2b3c4</c>；没有版本号时为整行（为空时为“未知版本”）。</summary>
    public static string ParseVersion(string line)
    {
        var m = VersionPattern().Match(line);
        if (m.Success) return m.Value;
        return line.Trim() is { Length: > 0 } t ? t : Tr("未知版本", "Unknown version");
    }

    /// <summary>非 root 时选择提权方式；没有 sudo 时为 null（无法管理）。</summary>
    public static PrivilegeMode? ChoosePrivilege(RemoteProbe probe) =>
        probe.IsRoot ? PrivilegeMode.Root
        : probe.Sudo == "nopasswd" ? PrivilegeMode.SudoNoPassword
        : probe.Sudo == "password" ? PrivilegeMode.SudoPassword
        : null;

    // ---------------- 配置 ----------------

    /// <summary>读取配置（需要特权，配置文件为 0600）；不存在时以 <see cref="ExitNoConfig"/> 退出。</summary>
    public static string ReadConfigScript(string name)
    {
        var path = Quote(ConfigPath(name));
        return $"if [ -f {path} ]; then cat {path}; else exit {ExitNoConfig}; fi";
    }

    /// <summary>上传：以当前用户把标准输入写到一个临时文件（0600），输出它的路径。</summary>
    public const string UploadScript = "umask 077; t=$(mktemp /tmp/etx-upload.XXXXXX) && cat > \"$t\" && echo \"$t\"";

    /// <summary>
    /// 写入配置（需要特权）：已安装核心时先用 <c>--check-config</c> 检查（旧核心不认识该参数时跳过），不通过以 <see cref="ExitBadConfig"/> 退出并输出原因；
    /// 通过后以 0600 安装到配置目录并删除临时文件。
    /// </summary>
    public static string WriteConfigScript(string name, string tempPath)
    {
        var tmp = Quote(tempPath);
        var path = Quote(ConfigPath(name));
        return $$"""
            mkdir -p {{ConfigDir}} || exit 1
            if [ -x {{CorePath}} ]; then
              out=$({{CorePath}} -c {{tmp}} --check-config 2>&1)
              if [ $? -ne 0 ]; then
                case "$out" in
                  *check-config*) ;;
                  *) echo "$out" >&2; rm -f {{tmp}}; exit {{ExitBadConfig}} ;;
                esac
              fi
            fi
            install -m 600 {{tmp}} {{path}} || { rm -f {{tmp}}; exit 1; }
            rm -f {{tmp}}
            """;
    }

    // ---------------- 安装 / 更新核心 ----------------

    /// <summary>
    /// 安装或更新核心（需要特权，只支持 systemd）：替换 <c>easytier-core</c> / <c>easytier-cli</c>（先写 .new 再改名，运行中的核心不受影响），
    /// 补建 /usr/sbin 下的链接与缺少的模板服务，然后重启正在运行的 easytier@ 服务（新核心随之生效）。
    /// </summary>
    public static string InstallCoreScript(string tempCore, string tempCli)
    {
        var core = Quote(tempCore);
        var cli = Quote(tempCli);
        return $$"""
            set -e
            mkdir -p {{ConfigDir}}
            install -m 755 {{core}} {{CorePath}}.new
            mv -f {{CorePath}}.new {{CorePath}}
            install -m 755 {{cli}} {{CliPath}}.new
            mv -f {{CliPath}}.new {{CliPath}}
            rm -f {{core}} {{cli}}
            ln -sf {{CorePath}} /usr/sbin/easytier-core 2>/dev/null || true
            ln -sf {{CliPath}} /usr/sbin/easytier-cli 2>/dev/null || true
            if [ ! -f {{UnitPath}} ]; then
            cat > {{UnitPath}} <<'ETX_UNIT'
            {{UnitFile}}
            ETX_UNIT
            fi
            systemctl daemon-reload
            for u in $(systemctl list-units --type=service --state=active --no-legend --plain 'easytier@*' 2>/dev/null | awk '{print $1}'); do systemctl restart "$u" || true; done
            {{CorePath}} --version | head -n 1
            """;
    }

    // ---------------- 服务 ----------------

    /// <summary>
    /// 服务操作（需要特权）：start、stop、restart、enable、disable。启动与重启时同时开启开机自启（服务默认开机自启，界面不提供开关）。
    /// </summary>
    public static string ServiceScript(string name, string verb)
    {
        if (verb is not ("start" or "stop" or "restart" or "enable" or "disable"))
            throw new ArgumentException(Tr($"不支持的服务操作：{verb}", $"Unsupported service action: {verb}"), nameof(verb));
        var unit = Quote(UnitName(name));
        return verb switch
        {
            "start" => $"systemctl enable --now {unit}",
            "restart" => $"systemctl enable -q {unit} || true; systemctl restart {unit}",
            _ => $"systemctl {verb} {unit}"
        };
    }

    /// <summary>最近的服务日志（需要特权：普通用户可能读不到系统日志）。</summary>
    public static string LogsScript(string name) =>
        $"journalctl -u {Quote(UnitName(name))} -n {LogLines} --no-pager -o short-iso 2>&1";

    /// <summary>节点状态（不需要特权：RPC 只监听本机）。两段 JSON 之间以一行分隔符隔开。</summary>
    public static string NodeStatusScript(int rpcPort)
    {
        var portal = Quote($"127.0.0.1:{rpcPort.ToString(CultureInfo.InvariantCulture)}");
        return $"{CliPath} -p {portal} -o json node info 2>/dev/null; echo '{NodeSeparator}'; {CliPath} -p {portal} -o json peer list 2>/dev/null";
    }

    public const string NodeSeparator = "---ETX-PEERS---";

    /// <summary>解析 <see cref="NodeStatusScript"/> 的输出；节点信息读不到时为 null。</summary>
    public static RemoteNodeStatus? ParseNodeStatus(string output)
    {
        int sep = output.IndexOf(NodeSeparator, StringComparison.Ordinal);
        if (sep < 0) return null;
        try
        {
            using var node = JsonDocument.Parse(output[..sep]);
            var root = node.RootElement;
            string ipv4 = root.TryGetProperty("ipv4_addr", out var ip) && ip.ValueKind == JsonValueKind.String ? ip.GetString() ?? string.Empty : string.Empty;
            string host = root.TryGetProperty("hostname", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() ?? string.Empty : string.Empty;
            int peers = 0;
            var peerText = output[(sep + NodeSeparator.Length)..].Trim();
            if (peerText.Length > 0)
            {
                using var list = JsonDocument.Parse(peerText);
                if (list.RootElement.ValueKind == JsonValueKind.Array)
                {
                    peers = list.RootElement.EnumerateArray().Count(p =>
                        !(p.TryGetProperty("cost", out var c) && c.ValueKind == JsonValueKind.String && string.Equals(c.GetString(), "Local", StringComparison.OrdinalIgnoreCase)));
                }
            }
            return new RemoteNodeStatus(ipv4, host, peers);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ---------------- 配置文件内容 ----------------

    /// <summary>服务器上还没有配置时的初始配置：监听与官方 install.sh 相同（TCP / UDP 11010、WG / WS 11011、WSS 11012），RPC 固定在本机 15888（状态查询用），默认 QUIC 代理。</summary>
    public static string DefaultToml(string name)
    {
        var sb = new StringBuilder();
        sb.Append("instance_name = ").Append(TomlString(name)).Append('\n');
        sb.Append("dhcp = true\n");
        sb.Append("listeners = [\"tcp://0.0.0.0:11010\", \"udp://0.0.0.0:11010\", \"wg://0.0.0.0:11011\", \"ws://0.0.0.0:11011/\", \"wss://0.0.0.0:11012/\"]\n");
        sb.Append("rpc_portal = \"127.0.0.1:").Append(DefaultRpcPort).Append("\"\n");
        sb.Append("\n[network_identity]\nnetwork_name = \"\"\nnetwork_secret = \"\"\n");
        sb.Append("\n[flags]\nenable_quic_proxy = true\n");
        return sb.ToString();
    }

    /// <summary>
    /// 配置里的 RPC 端口（顶层 <c>rpc_portal</c>）：没写时为核心默认的 15888；端口为 0（随机端口）或写法无法识别时为 null（不查询节点状态）。
    /// </summary>
    public static int? RpcPort(string toml)
    {
        foreach (var raw in toml.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('[')) break; // 进入第一个表，顶层结束
            var m = RpcPortalPattern().Match(line);
            if (!m.Success) continue;
            var value = m.Groups[1].Value;
            int colon = value.LastIndexOf(':');
            if (colon < 0) return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var p0) && p0 is > 0 and < 65536 ? p0 : null;
            return int.TryParse(value[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and < 65536 ? p : null;
        }
        return DefaultRpcPort;
    }

    [GeneratedRegex("""^rpc_portal\s*=\s*["']([^"']*)["']""")]
    private static partial Regex RpcPortalPattern();

    private static string TomlString(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
