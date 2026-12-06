using System.Text;
using RemoteEasyTier;
using RemoteEasyTier.Model;
using RemoteEasyTier.Ssh;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>EasyTier 服务器管理的服务器设置：主机与端口合成一栏，私钥口令与 sudo 密码按需显示。</summary>
public sealed class RemoteEasyTierFormTests
{
    [Theory]
    [InlineData("1.2.3.4", "1.2.3.4", 22)]
    [InlineData(" 1.2.3.4:2222 ", "1.2.3.4", 2222)]
    [InlineData("vps.example.com", "vps.example.com", 22)]
    [InlineData("vps.example.com:", "vps.example.com", 22)]
    [InlineData("vps.example.com:abc", "vps.example.com", 0)]
    [InlineData("[2001:db8::1]:2200", "2001:db8::1", 2200)]
    [InlineData("[2001:db8::1]", "2001:db8::1", 22)]
    [InlineData("2001:db8::1", "2001:db8::1", 22)]
    [InlineData("", "", 22)]
    public void ParseHostPort_DefaultsTo22(string text, string host, int port)
    {
        Assert.Equal((host, port), ServerProfile.ParseHostPort(text));
    }

    [Theory]
    [InlineData("1.2.3.4", 22, "1.2.3.4")]
    [InlineData("1.2.3.4", 2222, "1.2.3.4:2222")]
    [InlineData("2001:db8::1", 2200, "[2001:db8::1]:2200")]
    public void FormatHostPort_RoundTrips(string host, int port, string text)
    {
        Assert.Equal(text, ServerProfile.FormatHostPort(host, port));
        Assert.Equal((host, port), ServerProfile.ParseHostPort(text));
    }

    [Fact]
    public void KeyFiles_DetectsPassphrase()
    {
        static string OpenSsh(string cipher)
        {
            var body = new List<byte>(Encoding.ASCII.GetBytes("openssh-key-v1\0"));
            var c = Encoding.ASCII.GetBytes(cipher);
            body.AddRange([(byte)(c.Length >> 24), (byte)(c.Length >> 16), (byte)(c.Length >> 8), (byte)c.Length]);
            body.AddRange(c);
            body.AddRange(new byte[16]);
            return "-----BEGIN OPENSSH PRIVATE KEY-----\n" + Convert.ToBase64String(body.ToArray()) + "\n-----END OPENSSH PRIVATE KEY-----\n";
        }
        Assert.False(KeyFiles.IsEncryptedText(OpenSsh("none")));
        Assert.True(KeyFiles.IsEncryptedText(OpenSsh("aes256-ctr")));
        Assert.True(KeyFiles.IsEncryptedText("-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\n..."));
        Assert.False(KeyFiles.IsEncryptedText("-----BEGIN RSA PRIVATE KEY-----\nMIIE...\n-----END RSA PRIVATE KEY-----"));
        Assert.True(KeyFiles.IsEncryptedText("PuTTY-User-Key-File-3: ssh-ed25519\nEncryption: aes256-cbc\n"));
        Assert.False(KeyFiles.IsEncryptedText("PuTTY-User-Key-File-3: ssh-ed25519\nEncryption: none\n"));
        Assert.False(KeyFiles.IsEncrypted(Path.Combine(Path.GetTempPath(), "missing-" + Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void PassphraseAndSudo_ShownOnlyWhenNeeded()
    {
        var plain = new ServerForm { Draft = new ServerProfile { Auth = ServerProfile.AuthKey, KeyPath = "k" } };
        Assert.False(plain.ShowPassphrase);
        Assert.False(plain.ShowSudoPassword);
        Assert.True(new ServerForm { Draft = plain.Draft, KeyEncrypted = true }.ShowPassphrase);
        Assert.True(new ServerForm { Draft = plain.Draft, SudoNeedsPassword = true }.ShowSudoPassword);
        // 已保存过的仍显示（可以修改或清空）
        var saved = new ServerProfile { Auth = ServerProfile.AuthKey, KeyPath = "k", KeyPassphrase = "x", SudoPassword = "y" };
        Assert.True(new ServerForm { Draft = saved }.ShowPassphrase);
        Assert.True(new ServerForm { Draft = saved }.ShowSudoPassword);
    }
}
