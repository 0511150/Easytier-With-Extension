using EasyTierExt.HostCore.Platform;
using Xunit;

namespace EasyTierExt.Tests;

public sealed class WindowsFirewallTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "et-fw-" + Guid.NewGuid().ToString("N"));

    public WindowsFirewallTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Exe(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, "x");
        return path;
    }

    [Fact]
    public void BuildScript_RemovesBlockRules_AddsAllowRule_AndEscapesQuotes()
    {
        var script = WindowsFirewall.BuildScript([(@"C:\Program Files\it's\core.exe", "EasyTier 核心")]);
        Assert.Contains(@"$p = 'C:\Program Files\it''s\core.exe'", script);
        Assert.Contains("$n = 'EasyTier with Extension - EasyTier 核心'", script);
        Assert.Contains("$_.Action -eq 'Block'", script);
        Assert.Contains("New-NetFirewallRule -DisplayName $n -Group 'EasyTier with Extension' -Direction Inbound -Action Allow -Program $p -Profile Any", script);
        Assert.EndsWith("if ($ok) { exit 0 } else { exit 1 }" + Environment.NewLine, script);
    }

    [Fact]
    public async Task EnsureAllowed_RunsOncePerProgram_AndRemembersAcrossInstances()
    {
        var scripts = new List<string>();
        Task<bool> Run(string s, CancellationToken _) { scripts.Add(s); return Task.FromResult(true); }
        var core = Exe("core.exe");
        var plugin = Exe("plugin.exe");

        var fw = new WindowsFirewall(_root, Run, () => true);
        await fw.EnsureAllowedAsync([(core, "核心"), (plugin, "插件"), (Path.Combine(_root, "missing.exe"), "不存在")]);
        Assert.Single(scripts);
        Assert.Contains("core.exe", scripts[0]);
        Assert.Contains("plugin.exe", scripts[0]);
        Assert.DoesNotContain("missing.exe", scripts[0]);

        await fw.EnsureAllowedAsync([(core, "核心")]);
        Assert.Single(scripts);

        // 重启后读取已处理的记录
        var again = new WindowsFirewall(_root, Run, () => true);
        await again.EnsureAllowedAsync([(core.ToUpperInvariant(), "核心"), (plugin, "插件")]);
        Assert.Single(scripts);
    }

    [Fact]
    public async Task EnsureAllowed_Failure_IsRetriedNextTime_AndSkippedWithoutAdmin()
    {
        int runs = 0;
        bool succeed = false;
        Task<bool> Run(string s, CancellationToken _) { runs++; return Task.FromResult(succeed); }
        var core = Exe("core.exe");

        await new WindowsFirewall(_root, Run, () => false).EnsureAllowedAsync([(core, "核心")]);
        Assert.Equal(0, runs);

        var fw = new WindowsFirewall(_root, Run, () => true);
        await fw.EnsureAllowedAsync([(core, "核心")]);
        succeed = true;
        await fw.EnsureAllowedAsync([(core, "核心")]);
        await fw.EnsureAllowedAsync([(core, "核心")]);
        Assert.Equal(2, runs);
    }
}
