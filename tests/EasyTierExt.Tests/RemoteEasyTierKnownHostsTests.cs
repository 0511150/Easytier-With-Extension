using System.Security.Cryptography;
using System.Text;
using EasyTierExt.PluginKit;
using RemoteEasyTier.Model;
using RemoteEasyTier.Ssh;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>EasyTier 服务器管理：known_hosts 兼容校验与服务器信息保存（私钥只保存路径）。</summary>
public sealed class RemoteEasyTierKnownHostsTests
{
    /// <summary>构造一个 SSH 公钥数据（类型名 + 随机内容），格式与线上传输的相同。</summary>
    private static byte[] Key(string type, int seed)
    {
        var name = Encoding.ASCII.GetBytes(type);
        var body = new byte[32];
        new Random(seed).NextBytes(body);
        var blob = new byte[4 + name.Length + body.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(blob, name.Length);
        name.CopyTo(blob, 4);
        body.CopyTo(blob, 4 + name.Length);
        return blob;
    }

    private static string Line(string hosts, byte[] key) => $"{hosts} {RemoteEasyTier.Ssh.KnownHosts.KeyType(key)} {Convert.ToBase64String(key)}";

    private static string Hashed(string name, byte[] salt)
    {
        using var hmac = new HMACSHA1(salt);
        return $"|1|{Convert.ToBase64String(salt)}|{Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(name)))}";
    }

    [Fact]
    public void Check_MatchesPlainHashedAndPortForms()
    {
        var ed = Key("ssh-ed25519", 1);
        Assert.Equal("ssh-ed25519", RemoteEasyTier.Ssh.KnownHosts.KeyType(ed));
        Assert.Equal(KnownHostResult.Match, RemoteEasyTier.Ssh.KnownHosts.Check([Line("a.example,203.0.113.10", ed)], "203.0.113.10", 22, ed));
        Assert.Equal(KnownHostResult.Match, RemoteEasyTier.Ssh.KnownHosts.Check([Line(Hashed("203.0.113.10", [1, 2, 3, 4]), ed)], "203.0.113.10", 22, ed));
        Assert.Equal(KnownHostResult.Match, RemoteEasyTier.Ssh.KnownHosts.Check([Line("[vps.example]:2222", ed)], "vps.example", 2222, ed));
        Assert.Equal(KnownHostResult.Match, RemoteEasyTier.Ssh.KnownHosts.Check([Line("*.example", ed)], "vps.example", 22, ed));
        // 端口不同不算同一主机
        Assert.Equal(KnownHostResult.Unknown, RemoteEasyTier.Ssh.KnownHosts.Check([Line("vps.example", ed)], "vps.example", 2222, ed));
        Assert.Equal(KnownHostResult.Unknown, RemoteEasyTier.Ssh.KnownHosts.Check([Line("*.example,!vps.example", ed)], "vps.example", 22, ed));
        Assert.Equal(KnownHostResult.Unknown, RemoteEasyTier.Ssh.KnownHosts.Check(["# comment", "", "garbage"], "vps.example", 22, ed));
    }

    [Fact]
    public void Check_SameTypeDifferentKey_IsMismatch_OtherTypesIgnored()
    {
        var current = Key("ssh-ed25519", 1);
        var old = Key("ssh-ed25519", 2);
        var rsa = Key("ssh-rsa", 3);
        Assert.Equal(KnownHostResult.Mismatch, RemoteEasyTier.Ssh.KnownHosts.Check([Line("h", old)], "h", 22, current));
        // 只记了别的类型：不能判断，视为未知（首次信任）
        Assert.Equal(KnownHostResult.Unknown, RemoteEasyTier.Ssh.KnownHosts.Check([Line("h", rsa)], "h", 22, current));
        // 同时有旧记录与当前记录（换过密钥但都保留）：一致
        Assert.Equal(KnownHostResult.Match, RemoteEasyTier.Ssh.KnownHosts.Check([Line("h", old), Line("h", current)], "h", 22, current));
        // 被吊销的密钥
        Assert.Equal(KnownHostResult.Mismatch, RemoteEasyTier.Ssh.KnownHosts.Check(["@revoked " + Line("h", current), Line("h", current)], "h", 22, current));
    }

    [Fact]
    public void Fingerprint_MatchesOpenSshFormat()
    {
        var key = Key("ssh-ed25519", 7);
        var fp = RemoteEasyTier.Ssh.KnownHosts.Fingerprint(key);
        Assert.DoesNotContain("=", fp);
        Assert.Equal(43, fp.Length); // SHA256 base64 去掉填充
    }

    [Fact]
    public void ServerStore_SavesKeyPathAndConnectionInfo_NeverKeyContent()
    {
        var dir = Path.Combine(Path.GetTempPath(), "etx-remote-" + Guid.NewGuid().ToString("N"));
        var keyFile = Path.Combine(dir, "id_test");
        Directory.CreateDirectory(dir);
        File.WriteAllText(keyFile, "-----BEGIN OPENSSH PRIVATE KEY-----\nSECRETKEYMATERIAL\n-----END OPENSSH PRIVATE KEY-----\n");
        try
        {
            var store = new ServerStore(new JsonFileStore(dir));
            store.Save([new ServerProfile
            {
                Name = "vps", Host = "203.0.113.10", User = "debian", Auth = ServerProfile.AuthKey, KeyPath = keyFile,
                HostKey = "abcFingerprint", SudoPassword = SecretProtector.Protect("sudo-pw")
            }]);
            var json = File.ReadAllText(Path.Combine(dir, "servers.json"));
            Assert.Contains("203.0.113.10", json);
            Assert.Contains("\"user\": \"debian\"", json);
            Assert.Contains(JsonEscape(keyFile), json);
            Assert.Contains("abcFingerprint", json);
            Assert.DoesNotContain("SECRETKEYMATERIAL", json);
            Assert.DoesNotContain("PRIVATE KEY", json);
            Assert.DoesNotContain("sudo-pw", json);

            var loaded = Assert.Single(store.Load());
            Assert.Equal(keyFile, loaded.KeyPath);
            Assert.Equal("sudo-pw", SecretProtector.Unprotect(loaded.SudoPassword));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string JsonEscape(string s) => System.Text.Json.JsonSerializer.Serialize(s).Trim('"');
}
