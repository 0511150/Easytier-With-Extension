# EasyTier with Extension 跨平台迁移规格（2.0.0）

本文是 Windows → Windows / Linux / macOS 迁移的统一约定。所有实现必须遵守；与本文冲突的需求先在结果里报告，不要自行改动约定。

## 1. 路径与工具

| 用途 | 路径 |
| --- | --- |
| 新项目（唯一可写的代码位置） | `C:\Users\admin\OneDrive\桌面\Easytier_Extension_CrossPlatform` |
| 移植参照（迁移前快照，只读） | `C:\Users\admin\AppData\Local\Temp\claude\35d90ffcce77f079\f7e97ba7-d08f-4771-a8cf-4f1a4e8a4f4b\scratchpad\port-ref` |
| 原项目（**绝不修改**，也不要以它为参照，它仍在变化） | `C:\Users\admin\OneDrive\桌面\Easytier_Extension` |
| .NET 10 SDK | `C:\Users\admin\AppData\Local\Packages\Claude_pzs8sxrjxfjjc\LocalCache\Local\EasytierExtBuild\dotnet\dotnet.exe` |
| EasyTier 核心 v2.6.4（各平台已解压） | `C:\Users\admin\AppData\Local\Packages\Claude_pzs8sxrjxfjjc\LocalCache\Local\EasytierExtBuild\xcore\core-<windows-arm64 / linux-x86_64 / macos-aarch64 / macos-x86_64>\easytier-*\`，Windows x64 版在 `...\EasytierExtBuild\core-unpack\easytier-windows-x86_64\`（windows-arm64 包里的 `WinDivert64.sys` 只是占位文本，不打进包里） |

构建（PowerShell）：

```powershell
$env:DOTNET_NOLOGO='1'; $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
& "<.NET SDK 路径>" build <项目.csproj> -c Debug -p:EtBuildTag=<你的唯一标签>
```

- **每个代理使用自己的 `EtBuildTag`**（如 `agent-hostcore`），obj/bin 位于 `%TEMP%\EasytierExtXBuild\<标签>\`，互不干扰。
- 同一时间有其他代理在改别的文件。构建失败若**只**来自不属于你的文件，稍后重试，不要修改它们；你负责的文件必须零错误。
- 交叉编译已验证可用：`dotnet publish -r linux-x64|osx-arm64|osx-x64|win-x64|win-arm64 --self-contained -p:PublishReadyToRun=true`（ARM64 产物不能在 x64 机器上运行，用 `DistPackager verify-arch` 检查 PE 头）。需要时可用 `-r <rid>` 构建来检查非 Windows 代码路径。
- 不要启动带界面的程序，也不要运行需要管理员权限的操作。

## 2. 总体约定

- 版本号 2.0.0；目标平台 RID：`win-x64`、`win-arm64`、`linux-x64`、`osx-arm64`、`osx-x64`（`PluginPlatforms.Official` 的顺序）。
- **Windows 行为保持不变**（功能、界面文字、配置格式、IPC 协议），新增代码不得破坏现有 114 个测试。
- 界面与注释沿用中文；文案风格与原项目一致。
- 新增 NuGet 包仅限：`Avalonia` / `Avalonia.Desktop` / `Avalonia.Themes.Fluent` / `Avalonia.Headless.XUnit`（11.3.23）。其余能力用 P/Invoke 或系统自带命令行工具实现。
- 平台分支用 `OperatingSystem.IsWindows()/IsLinux()/IsMacOS()` 或 `[SupportedOSPlatform]`，不要新增 CA1416 警告。
- 可单元测试的逻辑写成纯函数（显式传入平台 / RID 参数），在 Windows 上也能测。新测试放到新文件 `tests/EasyTierExt.Tests/<模块>Tests.cs`（SDK 自动包含，无需改 csproj）。
- 不要修改 `src/EasyTierExt.Contracts`（已冻结，见第 4 节）。确需改动时在结果里说明。

## 3. 关键架构决策

1. **界面框架**：WinUI 3 → Avalonia 11.3.23（Fluent 深色主题），三平台同一套代码。窗口使用系统标题栏；原顶部栏保留在内容区内。
2. **平台标识**：`PluginPlatforms.CurrentRid`（Contracts）/ `PlatformInfo`（HostCore/Platform）。核心文件名 `easytier-core[.exe]`、`easytier-cli[.exe]`，客户端 `EasyTierClient[.exe]`。
3. **数据目录**：Windows `%AppData%\Easytier_With_Extension`；Linux `$XDG_CONFIG_HOME`（缺省 `~/.config`）`/Easytier_With_Extension`；macOS `~/Library/Application Support/Easytier_With_Extension`。
4. **提权**：Windows 维持 `requireAdministrator`。Linux / macOS 的界面以普通用户运行：
   - 已是 root，或 Linux 上 easytier-core 带有 `cap_net_admin` 文件能力 → 直接启动核心；
   - 否则在首次启动网络时经 **特权助手** 提权一次：同一个可执行文件以 `--core-helper` 参数运行（Linux `pkexec`，macOS `osascript ... with administrator privileges`），通过数据目录 `run/` 下的 Unix Domain Socket 与界面通信（界面监听、助手连接、令牌鉴权）。助手只负责启动、停止核心并转发日志；界面断开或父进程退出时助手结束全部核心并退出。
   - easytier-cli 状态查询（127.0.0.1 RPC）与 `--check-config` 不需要特权，始终由界面进程直接执行。
5. **子进程托管**：`IChildProcessGuard`（Windows Job Object；Unix 记录 PID、退出 / SIGTERM 时结束进程树、下次启动清理残留）。插件在管道断开时自行退出。
6. **TUN 网卡名**：Windows 保持 `EasyTier_With_Extension`；Linux 默认 `easytier_ext`，含序号后缀不超过 15 字节；macOS 不传 `--dev-name`，运行时配置删除 `dev_name`（系统分配 utunN）。见 `NetworkConfigToml.ResolveRuntimeDeviceName` / `PrepareRuntimeToml`。
7. **插件平台**：`manifest.json` 新增 `platforms`（省略 = 仅 win-x64）；`entry` 可写 `X.exe`，非 Windows 自动去掉 `.exe`（`PluginPlatforms.ResolveEntryFileName`）。安装后对入口程序补可执行位。不支持当前平台的插件不可安装 / 启用。平台匹配集中在 `PluginPlatforms.CompatibleRids` / `ResolvePackageRid`：先精确匹配 RID，**只有 win-arm64 再回退到 win-x64**（Windows 11 on ARM 以 x64 仿真运行，含未声明 `platforms` 的旧插件），其他平台不回退；插件中心选包、本地导入、已安装插件的启用 / 启动与更新检查都用这条规则。
8. **插件源 schema v3**：条目新增 `platforms` 与 `packages: { "<rid>": { download_url, sha256, size_bytes } }`；顶层 `download_url` 保留为 win-x64 包，兼容旧客户端。用 `RegistryPluginEntry.ResolvePackage(rid)` / `ResolvePackageWithRid(rid)` 选择（win-arm64 没有专用包时取 win-x64 包）。
9. **viewport 嵌入**：Windows 保持 HWND 模式（`ui.getViewportHost` 返回 hwnd，`mode = "hwnd"`）。Linux / macOS 为 **shared_memory 模式**：
   - `ui.getViewportHost` 返回 `hwnd = 0, mode = "shared_memory"` 与当前尺寸（物理像素）；
   - 插件用 `ViewportSharedBuffer.CreateWriter(path, maxW, maxH)` 在 `ViewportSharedBuffer.GetDefaultDirectory()` 下创建帧文件，调用 `ui.attachViewportSurface {menu_id, path}`；
   - 每帧 `WriteFrame(...)` 后发送通知 `ui.viewportFrame {menu_id, slot, seq, width, height}`；宿主拷贝到位图并等比居中绘制；
   - 宿主把 viewport 上的键鼠转为 `event.viewportInput` 通知（归一化坐标、PC Set-1 扫描码，见 `EventViewportInputParams`）；`event.viewportChanged` 语义不变。
10. **插件媒体与输入（Linux / macOS）**：屏幕采集、编码、解码、音频经系统安装的 **ffmpeg** 命令行子进程实现（macOS 还要查找 `/opt/homebrew/bin`、`/usr/local/bin`，因为 GUI 程序不继承 shell PATH），缺失时在界面提示安装方法；键鼠注入 Linux 用 XTest（libXtst），macOS 用 CoreGraphics `CGEventPost`；剪贴板 Linux 用 `wl-copy/wl-paste` 或 `xclip`/`xsel`，macOS 用 NSPasteboard（objc 运行时 P/Invoke）或 `pbcopy/pbpaste`。Wayland 会话下全局采集 / 注入受限，需检测并提示。网络协议与 Windows 版完全兼容，三平台节点可以互通。
11. **分发**：`dist/<rid>/`；Windows 为 zip，Linux 为 tar.gz（保留可执行位），macOS 为 `EasyTier with Extension.app` 打成带 Unix 权限的 zip。包名：win-x64 与 Linux 为 `EasyTierWithExtension-<rid>-v<版本>`，macOS 与 win-arm64 为 `EasyTier-with-Extension-<rid>-v<版本>`（1.x Windows 客户端只有 x64 版，会选中 Release 里第一个 `EasyTierWithExtension*.zip`，见 `ClientUpdateService.NonLegacyAssetPrefix`）；win-arm64 客户端更新只取 win-arm64 包，不回退 x64 包。打包脚本每次把 win-arm64 包解压到 `artifacts/EasyTier-with-Extension-win-arm64-v<版本>/`。.NET 10 SDK 交叉发布时已对 macOS apphost 做 ad-hoc 签名。

## 4. 已就绪的公共接口（骨架代码，已能编译）

Contracts（冻结）：
- `Ipc/IpcMethods.cs`：新增 `UiAttachViewportSurface`、`UiViewportFrame`、`EventViewportInput`。
- `Ipc/JsonRpcModels.cs`：`UiGetViewportHostResult.Mode`、`ViewportModes`、`UiAttachViewportSurfaceParams`、`UiViewportFrameParams`、`ViewportInputKinds`、`ViewportModifiers`、`EventViewportInputParams`。
- `Ipc/ViewportSharedBuffer.cs`：共享内存三缓冲（seqlock）写端 / 读端。
- `Ipc/PipeEndpoint.cs`：`--pipe` 参数与管道短名换算（插件统一用 `PipeEndpoint.NormalizeName`）。
- `Models/PluginPlatforms.cs`；`PluginManifest.Platforms`；`RegistryPluginEntry.Platforms / Packages / ResolvePackage / GetSupportedPlatforms`；`RegistryPackage`。

HostCore：
- `Platform/PlatformInfo.cs`、`Platform/ChildProcessGuard.cs`（`IChildProcessGuard`、`ChildProcessGuard.CreateForCurrentPlatform(stateDir)`）、`Platform/UnixChildProcessGuard.cs`（基础实现）。
- `Core/CoreProcessHost.cs`（`CoreLaunchRequest`、`ICoreProcess`、`ICoreProcessHost`）、`Core/CoreHelperEntry.cs`（`--core-helper` 入口，占位）。
- `Plugins/IHostUiBridge.cs`（新增 `AttachViewportSurfaceAsync`、`OnViewportFrame`，带默认实现）；`PluginManager.SendViewportInputAsync`；`EasyTierManager` / `PluginManager` 构造参数改为 `IChildProcessGuard`。
- `MarketplaceService.SupportsCurrentPlatform(entry)`、`InstalledPluginInfo.IsPlatformSupported`；`NetworkConfigToml.ResolveRuntimeDeviceName / PrepareRuntimeToml`（占位实现）。

App（Avalonia，占位骨架）：
- `Program.cs`（`--core-helper` 分派）、`App.axaml(.cs)`（开机自启时不显示主窗口）、`MainWindow.axaml`（已按原布局移植，x:Name 与原版一致）。
- `Controls/AppDialogs.cs`（`ShowMessageAsync / ShowConfirmAsync / ShowCustomAsync`）、`Native/PlatformShell.cs`（`OpenUrl`、`PickZipFileAsync`）。
- 以下文件是**公共 API 占位**，由对应代理实现，签名不得改变：`MainWindow.axaml.cs`、`MainWindow.Marketplace.cs`、`Controls/DeclarativePluginRenderer.cs`、`Controls/ResponsivePanels.cs`、`Controls/TrafficChartView.cs`、`Controls/ScreenLayoutView.cs`、`Controls/UiGalleryWindow.cs`、`Native/TrayIconService.cs`、`Native/ViewportHostController.cs`。

## 5. 文件归属

每个文件只有一个负责人；需要别人文件里的改动时，在结果里写明，不要自己改。

| 负责人 | 文件 |
| --- | --- |
| hostcore-platform | `HostCore/Configuration/{AutoStartService,ClientConfigStore,NetworkConfigToml}.cs`、`HostCore/Update/**`、`HostCore/Plugins/{MarketplaceService,PluginManager}.cs`、`HostCore/Platform/UnixChildProcessGuard.cs`、`HostCore/Native/**`、`HostCore/Discovery/**`、新文件 `HostCore/Platform/*`（PlatformInfo/ChildProcessGuard 之外）；测试 `AutoStartServiceTests`、`ClientConfigStoreTests`、`ClientUpdateServiceTests`、`MarketplaceServiceTests`、`NetworkConfigTomlTests`、`DiscoveryServiceTests`、`MenuNamingValidatorTests` 及新增平台测试 |
| core-helper | `HostCore/Core/**`；测试 `EasyTierCliIntegrationTests` 与新增助手测试 |
| app-mainwindow | `App/MainWindow.axaml`、`App/MainWindow.axaml.cs`（可新增 `MainWindow.<部分>.cs`，但不得是 Marketplace）、`App/App.axaml(.cs)`、`App/Program.cs`、`App/app.manifest`、`App/EasyTierExt.App.csproj` |
| app-marketplace | `App/MainWindow.Marketplace.cs` |
| app-renderer | `App/Controls/DeclarativePluginRenderer.cs`、`App/Controls/ResponsivePanels.cs` |
| app-visuals | `App/Controls/{TrafficChartView,ScreenLayoutView,UiGalleryWindow}.cs` |
| app-native | `App/Native/**`、`App/Controls/AppDialogs.cs`（如需调整） |
| peerspeedtest-tests | `plugins/PeerSpeedTest/**`、`tests/EasyTierExt.Tests/EasyTierExt.Tests.csproj`、`JsonRpcPipeTests`、`PeerSpeedTestEngineTests`、`UiNumberFormatTests`、全部 `Published*SmokeTest.cs` |
| screenshare-* | `plugins/ScreenShare/**`、测试 `ScreenShare*Tests` |
| mouseshare-* | `plugins/MouseShare/**`、测试 `MouseShareEngineTests` |
| clipboardshare | `plugins/ClipboardShare/**`、测试 `ClipboardShareEngineTests` |
| build-packaging | `scripts/**`、`tools/**`、`packaging/**`、`.github/**`、`EasyTierExtension.sln`、`README.md`、`插件开发规范.md`、`NuGet.Config`、`docs/`（本文除外）、`registry/**`（插件源模板副本） |

MainWindow 两个分部文件之间的约定：主体（app-mainwindow）保留以下成员名与语义供插件中心使用——字段 `_config`、`_configStore`、`_pluginStates`、`_marketplace`、`_pluginManager`、`_activeRoute`，方法 `RebuildPluginMenus()`、`NavigateTo(string)`、`RenderActiveRoute()`、`Task ShowMessageAsync(string title, string content)`，以及 AXAML 中的 `ContentHost`（Grid）。插件中心实现 `RenderMarketplacePage()` 与 `Task LoadMarketplaceRegistryAsync()`，并独占以下字段：`_cachedOfficialItems`、`_cachedThirdPartyItems`、`_registryLoaded`、`_registryLoading`、`_activeMarketTab`、`_marketSearchQuery`、`_marketSelectedCategory`、`_marketCardsContainer`、`_suppressMarketFilterEvents`；插件中心新增的私有辅助成员一律以 `Market` 开头（如 `MarketBrush`），主体不得定义以 `Market` 开头的成员，也不得声明上述字段（`_marketplace` 仍属主体）。
