using EasyTierExt.PluginKit;
using McpShare.Mcp;

namespace McpShare;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // stdio 客户端桥：供只支持 stdio 的 AI 应用使用 HTTP MCP，不连接宿主
        if (args.Length >= 2 && args[0] == "--stdio-bridge")
        {
            using var stdin = new StreamReader(Console.OpenStandardInput(), new System.Text.UTF8Encoding(false));
            using var stdout = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = false };
            using var stderr = new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true };
            return await StdioBridge.RunAsync(args[1], stdin, stdout, stderr, CancellationToken.None);
        }

        var launch = PluginLaunchArgs.Parse(args, "mcp-share");
        var app = new McpShareApp(launch);
        try
        {
            await app.RunAsync();
        }
        finally
        {
            await app.DisposeAsync();
        }
        return 0;
    }
}
