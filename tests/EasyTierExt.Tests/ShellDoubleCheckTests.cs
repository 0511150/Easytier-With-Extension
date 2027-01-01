using System.Text.Json.Nodes;
using McpShare.Cli;
using McpShare.Mcp;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>Full Shell Access 的 AI 自省确认（Double Check）与短时间同类放行测试。</summary>
public class ShellDoubleCheckTests
{
    [Fact]
    public void FirstCall_RequiresDoubleCheck_ThenAutoApprovesSimilarWithinWindow()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var gate = new ShellDoubleCheck(approvalWindow: TimeSpan.FromMinutes(5), challengeTtl: TimeSpan.FromMinutes(2), nowUtc: () => now);

        // 1. 首次常规操作需要 double check
        var first = gate.Check("echo hello", @"C:\Projects\App", null, admin: false);
        Assert.False(first.Allowed);
        Assert.False(string.IsNullOrWhiteSpace(first.ConfirmToken));
        Assert.Equal("general", first.Category);

        // 2. 用错误命令携带该 token 不通过
        var mismatched = gate.Check("echo tampered", @"C:\Projects\App", first.ConfirmToken, admin: false);
        Assert.False(mismatched.Allowed);

        // 3. 原样带 token 确认后放行
        var confirmed = gate.Check("echo hello", @"C:\Projects\App", first.ConfirmToken, admin: false);
        Assert.True(confirmed.Allowed);
        Assert.Equal("general", confirmed.Category);

        // 4. 短时间内同类操作（含 Downloads 和 Desktop）直接免确认放行
        now = now.AddMinutes(2);
        Assert.True(gate.Check("Get-ChildItem C:\\Users\\Alice\\Downloads", null, null, admin: false).Allowed);
        Assert.True(gate.Check("Get-ChildItem C:\\Users\\Alice\\Desktop", null, null, admin: false).Allowed);

        // 5. 超过 5 分钟窗口后重新要求 double check
        now = now.AddMinutes(4);
        var expired = gate.Check("echo again", @"C:\Projects\App", null, admin: false);
        Assert.False(expired.Allowed);
    }

    [Theory]
    [InlineData(@"dir C:\Users\Alice\Downloads\file.zip", null, "general")]
    [InlineData(@"cat ~/Desktop/notes.txt", null, "general")]
    [InlineData(@"ls", @"C:\Users\Alice\Desktop", "general")]
    [InlineData(@"ls", @"C:\Users\Alice\Downloads", "general")]
    [InlineData(@"Get-Content C:\Users\Alice\桌面\test.txt", null, "general")]
    [InlineData(@"Get-Content C:\Users\Alice\下载\test.txt", null, "general")]
    [InlineData(@"Get-Content C:\Windows\System32\drivers\etc\hosts", null, "system:read")]
    [InlineData(@"cat /etc/hosts", null, "system:read")]
    [InlineData(@"Set-Content C:\Windows\win.ini test", null, "system:write")]
    [InlineData(@"echo x >> /etc/hosts", null, "system:write")]
    [InlineData(@"Get-Content C:\Users\Alice\Documents\secret.docx", null, "sensitive:documents")]
    [InlineData(@"cat ~/.ssh/id_rsa", null, "sensitive:credentials")]
    [InlineData(@"Remove-Item foo.txt", null, "destructive")]
    public void ClassifyCategory_DistinguishesDownloadsDesktopSystemAndSensitive(string command, string? cwd, string expectedCategory)
    {
        Assert.Equal(expectedCategory, ShellDoubleCheck.ClassifyCategory(command, cwd, admin: false));
    }

    [Fact]
    public void SystemPathRead_TriggersSeparateDoubleCheck_EvenAfterGeneralApproved()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var gate = new ShellDoubleCheck(approvalWindow: TimeSpan.FromMinutes(5), nowUtc: () => now);

        // 先确认常规操作
        var g1 = gate.Check("echo ok", null, null, admin: false);
        Assert.True(gate.Check("echo ok", null, g1.ConfirmToken, admin: false).Allowed);

        // 读取系统级路径仍须 AI 自行 double check
        var sysRead = gate.Check("cat /etc/hosts", null, null, admin: false);
        Assert.False(sysRead.Allowed);
        Assert.Equal("system:read", sysRead.Category);
        Assert.Contains("confirm_token", sysRead.Prompt);

        // 确认后，短时间内同类系统读取直接放行
        Assert.True(gate.Check("cat /etc/hosts", null, sysRead.ConfirmToken, admin: false).Allowed);
        Assert.True(gate.Check("cat /etc/os-release", null, null, admin: false).Allowed);

        // 但系统级写入属于另一类，仍需重新 double check
        var sysWrite = gate.Check("echo test >> /etc/hosts", null, null, admin: false);
        Assert.False(sysWrite.Allowed);
        Assert.Equal("system:write", sysWrite.Category);
    }

    [Fact]
    public async Task CliBackend_ShellSession_EnforcesDoubleCheckAndShortWindowApproval()
    {
        var target = new CliTarget(ShellAccess.ServiceId, ShellAccess.DisplayName, string.Empty, "shell", "test shell", null, "TestDevice", IsShell: true, Admin: false);
        var calls = new List<CliCallRecord>();
        var backend = new CliBackend(() => target, audit: calls.Add);
        await using var session = await backend.StartSessionAsync(new McpCaller("id:caller", "Caller", "127.0.0.1"), CancellationToken.None);

        async Task<JsonNode> SendAndReadAsync(JsonNode req)
        {
            await session.SendAsync(req, CancellationToken.None);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return await session.Output.ReadAsync(cts.Token);
        }

        // 1. 首次调用：不执行，返回 confirmation_required + confirm_token
        var r1 = await SendAndReadAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = ShellAccess.ToolName,
                ["arguments"] = new JsonObject { ["command"] = "echo first-run" }
            }
        });
        Assert.Empty(calls);
        Assert.True(r1["result"]?["structuredContent"]?["confirmation_required"]?.GetValue<bool>() == true);
        var token = r1["result"]?["structuredContent"]?["confirm_token"]?.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(token));

        // 2. 带上 confirm_token 重发：实际执行并返回输出
        var r2 = await SendAndReadAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = ShellAccess.ToolName,
                ["arguments"] = new JsonObject
                {
                    ["command"] = "echo first-run",
                    ["confirm_token"] = token,
                    ["reason"] = "user asked to echo"
                }
            }
        });
        Assert.Single(calls);
        var text2 = r2["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? string.Empty;
        Assert.Contains("first-run", text2);

        // 3. 短时间内同类操作：无需 token 直接执行
        var r3 = await SendAndReadAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 3,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = ShellAccess.ToolName,
                ["arguments"] = new JsonObject { ["command"] = "echo second-run" }
            }
        });
        Assert.Equal(2, calls.Count);
        var text3 = r3["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? string.Empty;
        Assert.Contains("second-run", text3);
    }

    [Fact]
    public async Task CliBackend_CliRunTool_EnforcesDoubleCheckAndShortWindowApproval()
    {
        var (shellPath, shellPrefix, _) = ShellAccess.Resolve();
        var target = new CliTarget("mycli", "My CLI", shellPath, "1.0", "test cli", null, "TestDevice", IsShell: false, Admin: false);
        var calls = new List<CliCallRecord>();
        var backend = new CliBackend(() => target, audit: calls.Add);
        await using var session = await backend.StartSessionAsync(new McpCaller("id:caller", "Caller", "127.0.0.1"), CancellationToken.None);

        async Task<JsonNode> SendAndReadAsync(JsonNode req)
        {
            await session.SendAsync(req, CancellationToken.None);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return await session.Output.ReadAsync(cts.Token);
        }

        static JsonArray MakeArgs(string[] prefix, string cmd)
        {
            var arr = new JsonArray();
            foreach (var p in prefix) arr.Add(p);
            arr.Add(cmd);
            return arr;
        }

        // 1. 首次调用 run：不执行，返回 confirmation_required + confirm_token，且提示调用 run
        var r1 = await SendAndReadAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "run",
                ["arguments"] = new JsonObject { ["args"] = MakeArgs(shellPrefix, "echo cli-first") }
            }
        });
        Assert.Empty(calls);
        Assert.True(r1["result"]?["structuredContent"]?["confirmation_required"]?.GetValue<bool>() == true);
        var token = r1["result"]?["structuredContent"]?["confirm_token"]?.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.Contains("run", r1["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? string.Empty);

        // 2. 带上 confirm_token 重发：实际执行并返回输出
        var r2 = await SendAndReadAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "run",
                ["arguments"] = new JsonObject
                {
                    ["args"] = MakeArgs(shellPrefix, "echo cli-first"),
                    ["confirm_token"] = token,
                    ["reason"] = "user requested"
                }
            }
        });
        Assert.Single(calls);
        Assert.Contains("cli-first", r2["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? string.Empty);

        // 3. 短时间内同类操作：免 token 直接执行
        var r3 = await SendAndReadAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 3,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "run",
                ["arguments"] = new JsonObject { ["args"] = MakeArgs(shellPrefix, "echo cli-second") }
            }
        });
        Assert.Equal(2, calls.Count);
        Assert.Contains("cli-second", r3["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? string.Empty);
    }
}
