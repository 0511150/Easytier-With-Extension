using EasyTierExt.Contracts.Models;

namespace EasyTierExt.PluginKit;

/// <summary>
/// 解析插件启动自身子进程（如 MCP stdio 桥、提权助手）所需的命令与前置参数：
/// 通过主程序共享运行时启动时返回 <c>(EasyTierClient, ["--run-plugin", pluginDll, "--"])</c>，
/// 独立可执行文件启动时返回 <c>(Environment.ProcessPath, [])</c>。
/// </summary>
public static class PluginSelfLaunch
{
    public static (string Executable, List<string> PrefixArgs) Resolve(string fallbackExecutable)
    {
        var processPath = Environment.ProcessPath;
        var pluginDll = Environment.GetEnvironmentVariable(PluginRuntimes.HostPluginDllEnvVar);
        if (!string.IsNullOrWhiteSpace(pluginDll) && !string.IsNullOrWhiteSpace(processPath))
        {
            return (processPath, [PluginRuntimes.RunPluginArg, pluginDll, "--"]);
        }
        return (string.IsNullOrWhiteSpace(processPath) ? fallbackExecutable : processPath, []);
    }

    /// <summary>将参数拼成适用于 <see cref="System.Diagnostics.ProcessStartInfo.Arguments"/> 的命令行字符串。</summary>
    public static string QuoteArgument(string arg)
    {
        if (arg.Length == 0) return "\"\"";
        if (!arg.Any(c => char.IsWhiteSpace(c) || c == '"')) return arg;
        return "\"" + arg.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
}
