using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using EasyTierExt.PluginKit;
using RemoteEasyTier.Remote;
using static EasyTierExt.Contracts.Localization.Lang;

namespace RemoteEasyTier.Model;

/// <summary>一台服务器（保存在插件数据目录 servers.json，密码等经 <see cref="SecretProtector"/> 保护）。</summary>
public sealed class ServerProfile
{
    public const string AuthPassword = "password";
    public const string AuthKey = "key";

    [JsonPropertyName("id")] public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("host")] public string Host { get; set; } = string.Empty;
    [JsonPropertyName("port")] public int Port { get; set; } = 22;
    [JsonPropertyName("user")] public string User { get; set; } = "root";
    [JsonPropertyName("auth")] public string Auth { get; set; } = AuthPassword;
    [JsonPropertyName("password")] public string? Password { get; set; }
    [JsonPropertyName("key_path")] public string? KeyPath { get; set; }
    [JsonPropertyName("key_passphrase")] public string? KeyPassphrase { get; set; }
    /// <summary>私钥登录且 sudo 需要密码时的 sudo 密码（密码登录时用登录密码）。</summary>
    [JsonPropertyName("sudo_password")] public string? SudoPassword { get; set; }
    /// <summary>服务器上的配置名，固定为 default：<c>/opt/easytier/config/default.conf</c>，服务 <c>easytier@default</c>。</summary>
    public const string DefaultConfigName = "default";

    /// <summary>服务器上的配置名（固定 <see cref="DefaultConfigName"/>，不保存、不可修改）。</summary>
    [JsonIgnore] public string ConfigName => DefaultConfigName;
    /// <summary>首次连接时信任的主机指纹（SHA256）。</summary>
    [JsonPropertyName("host_key")] public string? HostKey { get; set; }

    [JsonIgnore] public string DisplayName => Name.Length > 0 ? Name : Host;

    /// <summary>列表里的地址说明：user@host:port。</summary>
    [JsonIgnore] public string Address => Port == 22 ? $"{User}@{Host}" : $"{User}@{Host}:{Port}";

    public ServerProfile Clone() => (ServerProfile)MemberwiseClone();

    /// <summary>表单里“主机”一栏的写法：端口是 22 时只写主机，否则 主机:端口（IPv6 写成 [地址]:端口）。</summary>
    public static string FormatHostPort(string host, int port) =>
        port == 22 ? host : host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";

    /// <summary>
    /// 解析“主机”一栏：<c>主机</c>、<c>主机:端口</c>、<c>[IPv6]:端口</c> 或不带括号的 IPv6；不写端口时为 22，端口写错时为 0（校验时提示）。
    /// </summary>
    public static (string Host, int Port) ParseHostPort(string? text)
    {
        var s = (text ?? string.Empty).Trim();
        if (s.StartsWith('['))
        {
            int close = s.IndexOf(']');
            if (close > 0)
            {
                var host = s[1..close];
                var rest = s[(close + 1)..];
                if (rest.Length == 0) return (host, 22);
                return rest.StartsWith(':') && int.TryParse(rest[1..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p6) ? (host, p6) : (host, 0);
            }
        }
        int colon = s.LastIndexOf(':');
        if (colon < 0 || s.IndexOf(':') != colon) return (s, 22); // 没有端口，或不带括号的 IPv6
        var portText = s[(colon + 1)..];
        if (portText.Length == 0) return (s[..colon], 22);
        return (s[..colon], int.TryParse(portText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port) ? port : 0);
    }

    /// <summary>表单校验：返回第一个问题，没有问题时为 null。</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Host)) return Tr("请填写主机", "Enter the host");
        if (Host.Any(char.IsWhiteSpace)) return Tr("主机不能包含空格", "The host can't contain spaces");
        if (Port is < 1 or > 65535) return Tr("端口应在 1–65535 之间", "The port must be between 1 and 65535");
        if (string.IsNullOrWhiteSpace(User)) return Tr("请填写用户名", "Enter the username");
        if (Auth == AuthKey && string.IsNullOrWhiteSpace(KeyPath)) return Tr("请选择私钥文件", "Choose a private key file");
        if (Auth == AuthPassword && string.IsNullOrEmpty(SecretProtector.Unprotect(Password))) return Tr("请填写密码", "Enter the password");
        return null;
    }
}

/// <summary>servers.json 的读写。</summary>
public sealed class ServerStore(JsonFileStore store)
{
    private const string FileName = "servers.json";

    public List<ServerProfile> Load() => store.Load<List<ServerProfile>>(FileName) ?? [];

    public void Save(List<ServerProfile> servers)
    {
        store.Save(FileName, servers);
        // Linux / macOS：只有当前用户可读（Windows 上密码另经 DPAPI 加密）
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(store.PathOf(FileName), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception)
            {
                // 设置失败不影响使用
            }
        }
    }
}

/// <summary>
/// 保存的密码：Windows 用 DPAPI（当前用户）加密，前缀 <c>dpapi:</c>；其他平台 base64（前缀 <c>b64:</c>），
/// 文件本身只有当前用户可读。
/// </summary>
public static class SecretProtector
{
    public static string? Protect(string? secret)
    {
        if (string.IsNullOrEmpty(secret)) return null;
        var bytes = Encoding.UTF8.GetBytes(secret);
        if (OperatingSystem.IsWindows() && Dpapi.Protect(bytes) is { } enc) return "dpapi:" + Convert.ToBase64String(enc);
        return "b64:" + Convert.ToBase64String(bytes);
    }

    public static string? Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        try
        {
            if (stored.StartsWith("dpapi:", StringComparison.Ordinal))
                return OperatingSystem.IsWindows() && Dpapi.Unprotect(Convert.FromBase64String(stored[6..])) is { } dec ? Encoding.UTF8.GetString(dec) : null;
            if (stored.StartsWith("b64:", StringComparison.Ordinal))
                return Encoding.UTF8.GetString(Convert.FromBase64String(stored[4..]));
        }
        catch (FormatException)
        {
        }
        return null;
    }

    private static class Dpapi
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int Size;
            public IntPtr Data;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr mem);

        private const int UiForbidden = 0x1;

        public static byte[]? Protect(byte[] data) => Run(data, true);

        public static byte[]? Unprotect(byte[] data) => Run(data, false);

        private static byte[]? Run(byte[] data, bool protect)
        {
            var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                var input = new DataBlob { Size = data.Length, Data = handle.AddrOfPinnedObject() };
                bool ok = protect
                    ? CryptProtectData(ref input, "RemoteEasyTier", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out var output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
                if (!ok) return null;
                try
                {
                    var result = new byte[output.Size];
                    Marshal.Copy(output.Data, result, 0, output.Size);
                    return result;
                }
                finally
                {
                    LocalFree(output.Data);
                }
            }
            finally
            {
                handle.Free();
            }
        }
    }
}
