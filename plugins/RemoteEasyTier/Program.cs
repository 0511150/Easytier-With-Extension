using EasyTierExt.PluginKit;
using RemoteEasyTier.Model;

namespace RemoteEasyTier;

internal static class Program
{
    private const string MenuId = "main";

    public static async Task Main(string[] args)
    {
        var launch = PluginLaunchArgs.Parse(args, "remote-easytier");
        var store = new JsonFileStore(launch.DataDirectory);
        RemoteApp? app = null;
        var host = new PluginHost(launch, new PluginHostEvents
        {
            UiAction = PluginHostEvents.ForMenu(MenuId, ev => app?.HandleUiActionAsync(ev) ?? Task.CompletedTask),
            // 打开页面时自动连接当前服务器（插件随主程序启动时不连接）
            PageOpened = ev =>
            {
                if (ev.MenuId == MenuId) app?.OnPageOpened();
                return Task.CompletedTask;
            }
        });
        await host.ConnectAsync();
        app = new RemoteApp(new PluginHostPort(host, MenuId), new SshConnector(),
            new GitHubReleaseSource(Path.Combine(launch.DataDirectory, "downloads")), new ServerStore(store));
        await app.StartAsync();
        await host.Exited;
        await app.DisposeAsync();
        await host.DisposeAsync();
    }
}
