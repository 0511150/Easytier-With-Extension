using System.Text;

namespace RemoteEasyTier.Ssh;

/// <summary>私钥文件是否设了口令（服务器设置里只在需要时显示“私钥口令”）。</summary>
public static class KeyFiles
{
    /// <summary>
    /// 能识别的格式：OpenSSH（openssh-key-v1，cipher 不是 none）、PEM（Proc-Type: 4,ENCRYPTED 或 ENCRYPTED PRIVATE KEY）、
    /// PuTTY（Encryption 不是 none）。读不了或认不出时返回 false。
    /// </summary>
    public static bool IsEncrypted(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 64 * 1024) return false;
            return IsEncryptedText(File.ReadAllText(path));
        }
        catch
        {
            return false;
        }
    }

    public static bool IsEncryptedText(string text)
    {
        if (text.Contains("ENCRYPTED", StringComparison.Ordinal)) return true; // PEM
        if (text.StartsWith("PuTTY-User-Key-File", StringComparison.Ordinal))
        {
            var line = text.Split('\n').FirstOrDefault(l => l.StartsWith("Encryption:", StringComparison.Ordinal));
            return line is not null && !line["Encryption:".Length..].Trim().Equals("none", StringComparison.OrdinalIgnoreCase);
        }
        const string begin = "-----BEGIN OPENSSH PRIVATE KEY-----", end = "-----END OPENSSH PRIVATE KEY-----";
        int b = text.IndexOf(begin, StringComparison.Ordinal), e = text.IndexOf(end, StringComparison.Ordinal);
        if (b < 0 || e < b) return false;
        try
        {
            var body = Convert.FromBase64String(string.Concat(text[(b + begin.Length)..e].Where(c => !char.IsWhiteSpace(c))));
            const string magic = "openssh-key-v1\0";
            if (body.Length < magic.Length + 4 || Encoding.ASCII.GetString(body, 0, magic.Length) != magic) return false;
            int len = (body[magic.Length] << 24) | (body[magic.Length + 1] << 16) | (body[magic.Length + 2] << 8) | body[magic.Length + 3];
            if (len < 0 || magic.Length + 4 + len > body.Length) return false;
            return Encoding.ASCII.GetString(body, magic.Length + 4, len) != "none";
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
