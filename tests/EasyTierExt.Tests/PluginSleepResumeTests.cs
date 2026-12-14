using System.IO.Pipes;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

/// <summary>系统休眠/睡眠唤醒后的 IPC 管道保护与插件自动恢复测试。</summary>
public sealed class PluginSleepResumeTests
{
    private static string NewPipeName() => $"et_slp_{Guid.NewGuid():N}"[..20];

    [Fact]
    public async Task JsonRpcPipeConnection_CallerShortCancel_DoesNotBreakHealthyPipe()
    {
        var pipeName = NewPipeName();
        var serverOptions = PipeOptions.Asynchronous | (OperatingSystem.IsWindows() ? PipeOptions.None : PipeOptions.CurrentUserOnly);
        await using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, serverOptions);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        var connectTask = server.WaitForConnectionAsync();
        await client.ConnectAsync(3000);
        await connectTask;

        await using var serverConn = new JsonRpcPipeConnection(server);
        await using var clientConn = new JsonRpcPipeConnection(client);

        var disconnected = false;
        serverConn.Disconnected += () => disconnected = true;

        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        serverConn.Start(null, (_, _) => Task.CompletedTask);
        clientConn.Start(null, (method, _) =>
        {
            if (method == "after.cancel") received.TrySetResult(method);
            return Task.CompletedTask;
        });

        // 模拟调用方传入已取消的短超时 token：不应破坏健康管道
        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            serverConn.SendNotificationAsync("dropped.broadcast", new { }, canceledCts.Token));

        Assert.False(disconnected);

        // 后续消息仍能正常送达
        await serverConn.SendNotificationAsync("after.cancel", new { });
        Assert.Equal("after.cancel", await received.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(disconnected);
    }

    [Fact]
    public async Task PluginManager_RecoverPluginsAfterResume_RestartsExitedButNotManuallyStopped()
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = Path.Combine(Path.GetTempPath(), $"et_resume_{Guid.NewGuid():N}");
        var exitedDir = Path.Combine(root, "plugins", "exited");
        var stoppedDir = Path.Combine(root, "plugins", "stopped");
        Directory.CreateDirectory(exitedDir);
        Directory.CreateDirectory(stoppedDir);

        // where.exe 立即退出，用于验证启动次数与自动恢复行为
        var whereExe = Path.Combine(Environment.SystemDirectory, "where.exe");
        File.Copy(whereExe, Path.Combine(exitedDir, "exited.exe"));
        File.Copy(whereExe, Path.Combine(stoppedDir, "stopped.exe"));

        var exitedManifest = new PluginManifest { Id = "exited", Name = "Exited", Version = "1.0.0", Entry = "exited.exe", Platforms = [PluginPlatforms.CurrentRid] };
        var stoppedManifest = new PluginManifest { Id = "stopped", Name = "Stopped", Version = "1.0.0", Entry = "stopped.exe", Platforms = [PluginPlatforms.CurrentRid] };

        try
        {
            using var guard = ChildProcessGuard.CreateForCurrentPlatform();
            var networks = new List<HostNetworkStatus>();
            await using var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
            await using var pm = new PluginManager(guard, () => networks, _ => [], discovery, new Bridge(), NewPipeName(), root);

            var launchCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            pm.BeforeLaunchProgram = (_, name) =>
            {
                lock (launchCounts) launchCounts[name] = launchCounts.GetValueOrDefault(name) + 1;
                return Task.CompletedTask;
            };

            pm.SetInstalledPlugins([
                new InstalledPluginInfo { Manifest = exitedManifest, DirectoryPath = exitedDir, Enabled = true },
                new InstalledPluginInfo { Manifest = stoppedManifest, DirectoryPath = stoppedDir, Enabled = true }
            ]);

            // 启动两个插件并等待它们退出
            await pm.StartPluginAsync("exited");
            await pm.StartPluginAsync("stopped");
            Assert.True(await TestWait.UntilAsync(
                () => pm.GetRunningDuration("exited") is null && pm.GetRunningDuration("stopped") is null,
                TimeSpan.FromSeconds(10)));

            // 其中一个被用户手动停止：休眠唤醒后不应重启
            await pm.StopPluginAsync("stopped");

            // 模拟系统从休眠唤醒触发恢复
            await pm.RecoverPluginsAfterResumeAsync();

            lock (launchCounts)
            {
                Assert.Equal(2, launchCounts["Exited"]);
                Assert.Equal(1, launchCounts["Stopped"]);
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private sealed class Bridge : IHostUiBridge
    {
        public void OnPluginMenusChanged() { }
        public void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema) { }
        public void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values) { }
        public void OnPluginNavigateRequested(string pluginId, string menuId) { }
        public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId) => Task.FromResult(new UiGetViewportHostResult());
    }
}
