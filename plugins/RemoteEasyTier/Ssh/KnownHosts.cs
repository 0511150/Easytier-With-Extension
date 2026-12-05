using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RemoteEasyTier.Ssh;

/// <summary>主机公钥与 known_hosts 的比对结果。</summary>
public enum KnownHostResult
{
    /// <summary>known_hosts 里没有该主机（同类型）的记录。</summary>
    Unknown,

    /// <summary>有记录且公钥相同。</summary>
    Match,

    /// <summary>有同类型的记录但公钥不同（或该公钥被标记为 @revoked）。</summary>
    Mismatch
}

/// <summary>
/// 与 OpenSSH 兼容的主机公钥校验：读取 <c>~/.ssh/known_hosts</c>（只读，不写入），支持逗号分隔的多个主机、
/// <c>[host]:port</c> 写法、通配符 <c>* ?</c>、取反 <c>!</c>、哈希主机名（<c>|1|salt|hash</c>）与 <c>@revoked</c>。
/// 公钥按密钥本身比较（同一 RSA 密钥协商为 rsa-sha2-512 也算同一个）。
/// </summary>
public static class KnownHosts
{
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts");

    /// <summary>读取默认 known_hosts 比对；文件不存在或读不了时为 <see cref="KnownHostResult.Unknown"/>。</summary>
    public static KnownHostResult CheckDefault(string host, int port, byte[] hostKey)
    {
        try
        {
            var path = DefaultPath;
            return File.Exists(path) ? Check(File.ReadLines(path), host, port, hostKey) : KnownHostResult.Unknown;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return KnownHostResult.Unknown;
        }
    }

    public static KnownHostResult Check(IEnumerable<string> lines, string host, int port, byte[] hostKey)
    {
        string name = port == 22 ? host : $"[{host}]:{port}";
        string? keyType = KeyType(hostKey);
        bool sameTypeDifferent = false;
        bool matched = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            string? marker = null;
            int i = 0;
            if (parts[0].StartsWith('@'))
            {
                marker = parts[0];
                i = 1;
            }
            if (parts.Length < i + 3 || marker == "@cert-authority") continue;
            if (!HostMatches(parts[i], name)) continue;
            byte[] key;
            try
            {
                key = Convert.FromBase64String(parts[i + 2]);
            }
            catch (FormatException)
            {
                continue;
            }
            bool same = key.AsSpan().SequenceEqual(hostKey);
            if (marker == "@revoked")
            {
                if (same) return KnownHostResult.Mismatch;
                continue;
            }
            if (same) matched = true;
            else if (keyType is not null && KeyType(key) == keyType) sameTypeDifferent = true;
        }
        return sameTypeDifferent && !matched ? KnownHostResult.Mismatch : matched ? KnownHostResult.Match : KnownHostResult.Unknown;
    }

    /// <summary>主机字段（逗号分隔的模式，或哈希形式）是否匹配。取反的模式命中时整行不匹配。</summary>
    public static bool HostMatches(string field, string name)
    {
        if (field.StartsWith("|1|", StringComparison.Ordinal))
        {
            var p = field.Split('|');
            if (p.Length != 4) return false;
            try
            {
                using var hmac = new HMACSHA1(Convert.FromBase64String(p[2]));
                return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(name))) == p[3];
            }
            catch (FormatException)
            {
                return false;
            }
        }
        bool hit = false;
        foreach (var pattern in field.Split(','))
        {
            bool negate = pattern.StartsWith('!');
            var pat = negate ? pattern[1..] : pattern;
            if (!Glob(pat, name)) continue;
            if (negate) return false;
            hit = true;
        }
        return hit;
    }

    private static bool Glob(string pattern, string value) =>
        Regex.IsMatch(value, "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>公钥数据开头的类型名（如 ssh-ed25519、ssh-rsa）。</summary>
    public static string? KeyType(byte[] key)
    {
        if (key.Length < 4) return null;
        int len = BinaryPrimitives.ReadInt32BigEndian(key);
        return len > 0 && len <= key.Length - 4 ? Encoding.ASCII.GetString(key, 4, len) : null;
    }

    /// <summary>OpenSSH 格式的 SHA256 指纹（base64，无填充），与 <c>ssh-keygen -lf</c> 相同。</summary>
    public static string Fingerprint(byte[] key) => Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('=');
}
