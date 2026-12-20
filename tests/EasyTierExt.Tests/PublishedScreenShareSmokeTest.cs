using System.Runtime.InteropServices;
using System.Text.Json;
using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;
using EasyTierExt.HostCore.Discovery;
using EasyTierExt.HostCore.Platform;
using EasyTierExt.HostCore.Plugins;
using Xunit;

namespace EasyTierExt.Tests;

public class PublishedScreenShareSmokeTest
{
    private const string PluginId = "screen-share";
    private const string ManifestEntry = "ScreenShare.dll";

    [Fact]
    public async Task PublishedScreenShareExe_Connects_RegistersUnifiedMainSchema_ResizesViewport_And_StopsCleanly()
    {
        var distRoot = PublishedPluginSmoke.ResolvePluginRoot();
        if (PublishedPluginSmoke.FindPublishedEntry(distRoot, PluginId, ManifestEntry) is null)
        {
            return;
        }

        // viewport 嵌入方式：Windows 由宿主提供 HWND 容器（插件 SetParent 进来）；
        // Linux / macOS 为 shared_memory 模式（插件写共享内存帧文件，宿主读取绘制），不需要创建窗口
        IntPtr hostHwnd = OperatingSystem.IsWindows()
            ? CreateWindowExW(
                0x00000004,
                "STATIC",
                "",
                0x02000000 | 0x04000000,
                0, 0, 800, 600,
                IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero)
            : IntPtr.Zero;

        var tempDataRoot = Path.Combine(Path.GetTempPath(), $"et_smoke_data_{Guid.NewGuid():N}");
        try
        {
            using var guard = ChildProcessGuard.CreateForCurrentPlatform();
            var networks = new List<HostNetworkStatus>();
            await using var discovery = new DiscoveryService(() => networks, _ => [], listenPort: 0);
            var bridge = new SmokeBridge(hostHwnd);
            var pipeName = PublishedPluginSmoke.NewPipeName();
            await using var pm = new PluginManager(guard, () => networks, _ => [], discovery, bridge, pipeName, tempDataRoot)
            {
                HostRunnerExecutable = PublishedPluginSmoke.ResolveHostRunner()
            };
            pm.StartServer();

            var mkt = new MarketplaceService(distRoot);
            var installed = mkt.ScanInstalledPlugins(new Dictionary<string, bool> { [PluginId] = true });
            Assert.Contains(installed, p => p.Manifest.Id == PluginId);
            Assert.True(installed.Single(p => p.Manifest.Id == PluginId).IsPlatformSupported, $"清单未声明当前平台 {PluginPlatforms.CurrentRid}");
            pm.SetInstalledPlugins(installed);

            await pm.StartPluginAsync(PluginId);
            var ready = await bridge.MainSchemaReady.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(ready);

            Assert.NotNull(pm.GetMenuSchema(PluginId, "main"));
            Assert.Null(pm.GetMenuSchema(PluginId, "viewer"));

            await pm.SendViewportChangedAsync(PluginId, new EventViewportChangedParams
            {
                MenuId = "main",
                Visible = true,
                Width = 640,
                Height = 360
            });
            await Task.Delay(300);
            await pm.SendViewportChangedAsync(PluginId, new EventViewportChangedParams
            {
                MenuId = "main",
                Visible = false,
                Width = 640,
                Height = 360
            });

            await pm.StopPluginAsync(PluginId);
            // shared_memory 模式下插件登记的帧文件必须是宿主能打开的有效缓冲区
            Assert.Null(bridge.SurfaceError);
        }
        finally
        {
            if (hostHwnd != IntPtr.Zero) DestroyWindow(hostHwnd);
            try { Directory.Delete(tempDataRoot, true); } catch { }
        }
    }

    private sealed class SmokeBridge(IntPtr hostHwnd) : IHostUiBridge
    {
        public TaskCompletionSource<bool> MainSchemaReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>shared_memory 模式下登记帧文件失败的原因；未登记或登记成功时为 null。</summary>
        public string? SurfaceError { get; private set; }

        public void OnPluginMenusChanged() { }
        public void OnPluginSchemaUpdated(string pluginId, string menuId, UiPageSchema schema)
        {
            if (menuId == "main")
            {
                MainSchemaReady.TrySetResult(true);
            }
        }
        public void OnPluginValuesUpdated(string pluginId, string menuId, Dictionary<string, JsonElement> values) { }
        public void OnPluginNavigateRequested(string pluginId, string menuId) { }

        // 与 2.0 主程序一样声明独立窗口与光标能力
        public Task<UiGetViewportHostResult> GetViewportHostAsync(string pluginId, string menuId) =>
            Task.FromResult(hostHwnd != IntPtr.Zero
                ? new UiGetViewportHostResult { Hwnd = hostHwnd.ToInt64(), Width = 800, Height = 600, Features = [ViewportFeatures.Popout, ViewportFeatures.Cursor] }
                : new UiGetViewportHostResult { Hwnd = 0, Mode = ViewportModes.SharedMemory, Width = 800, Height = 600, Features = [ViewportFeatures.Popout, ViewportFeatures.Cursor] });

        public Task<bool> SetViewportPopoutAsync(string pluginId, string menuId, bool poppedOut, string? title) => Task.FromResult(poppedOut);

        public Task AttachViewportSurfaceAsync(string pluginId, string menuId, string path)
        {
            try
            {
                using var reader = ViewportSharedBuffer.OpenReader(path);
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                SurfaceError = $"{path}: {ex.Message}";
                throw;
            }
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(int dwExStyle, string lpClassName, string lpWindowName, int dwStyle, int x, int y, int w, int h, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);
}
