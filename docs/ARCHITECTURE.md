# 架构与约定

面向开发者：主程序与插件的关键设计决策和代码约定。构建与发布见 [BUILD.md](BUILD.md)，插件接口见 [插件开发规范.md](插件开发规范.md)。

## 1. 总体

- **界面**：Avalonia 11.3（Fluent 深色主题），三平台同一套代码；窗口使用系统标题栏。界面与注释使用中文。
- **平台标识**：.NET RID 风格，`win-x64`、`win-arm64`、`linux-x64`、`linux-arm64`、`osx-x64`、`osx-arm64`（`PluginPlatforms.Official` 的顺序）。当前平台按**进程**架构计算：`PluginPlatforms.CurrentRid`（Contracts）/ `PlatformInfo.Rid`（HostCore）。Windows on ARM 上以 x64 仿真运行的进程是 `win-x64`。
- **文件名**：核心 `easytier-core[.exe]`、`easytier-cli[.exe]`，客户端 `EasyTierClient[.exe]`，核心位于客户端旁的 `core/`（macOS 为 `Contents/MacOS/core/`）。
- **数据目录**：Windows `%AppData%\Easytier_With_Extension`；Linux `$XDG_CONFIG_HOME`（缺省 `~/.config`）`/Easytier_With_Extension`；macOS `~/Library/Application Support/Easytier_With_Extension`。

## 2. 代码约定

- 平台分支用 `OperatingSystem.IsWindows()/IsLinux()/IsMacOS()` 或 `[SupportedOSPlatform]`，不新增 CA1416 警告。
- 可单元测试的逻辑写成纯函数（显式传入平台 / RID / 架构参数），在 Windows 上也能测；Linux / macOS 平台代码也编进 Windows 目标，便于测试其中的纯函数（运行时由工厂按系统选择实现）。
- 新增第三方依赖要克制：其余能力优先用 P/Invoke 或系统自带命令行工具实现。
- P/Invoke：原生按值接收 16 字节结构体（`GUID`、`RECT` 等）的参数必须按值声明（见 [BUILD.md](BUILD.md) 第 6 节），Apple arm64 上 `objc_msgSend` 按方法的真实签名分别声明入口，变参函数不能用普通 P/Invoke 调用。

## 3. 关键设计

1. **提权**：Windows 清单为 `asInvoker`，`Program.Main` 在界面初始化前立即提权（`ElevatedLaunchService`）：不是管理员时，若已登记指向本程序的按需计划任务 `EasyTierWithExtension_Launch`（HighestAvailable）就经它重启（不弹 UAC），否则 runas 弹一次 UAC；以管理员运行后按“免重复授权”设置（`ClientConfig.PersistentPrivilege`，默认开启）登记或删除该任务。Linux / macOS 的界面以普通用户运行，界面初始化后、自动启动网络前就取得权限（`CorePrivilegeSetup.PrepareAtStartupAsync` + `EasyTierManager.PrepareCoreHostAsync`）：开启“免重复授权”时 Linux 经 `pkexec setcap` 给核心加 `cap_net_admin` 文件能力（程序更新后再问一次），macOS 安装常驻特权助手 LaunchDaemon（`--core-daemon`，`/Library/PrivilegedHelperTools` 下 root 专属副本，版本不符时重装），各只询问一次；关闭开关时撤销。已是 root、或核心带文件能力时直接启动核心；否则经**一次性特权助手**提权（每次运行一次）——同一个可执行文件以 `--core-helper` 运行（Linux `pkexec`，macOS `osascript ... with administrator privileges`），通过数据目录 `run/` 下的 Unix Domain Socket 与界面通信（令牌鉴权）。助手只负责以分离方式启动、停止核心（日志写入 root 专属目录 `/run`（macOS `/var/run`）`/etext-cores-<uid>/` 下交给该用户读取的文件）并报告退出，以及按 PID + 启动时间结束已分离的核心（`core.kill`，助手校验目标确实是 easytier-core 且启动时间相符）。只有 `helper.shutdown`（界面正常退出）会结束它启动的核心；界面断开、父进程退出或助手收到终止信号时助手直接退出，核心继续运行（见第 2 条）。`easytier-cli` 状态查询与 `--check-config` 不需要特权，始终由界面进程执行。
2. **子进程托管与核心解耦**：插件与配置检查等短命进程交给 `IChildProcessGuard`——Windows 用 Job Object（kill-on-close）；Unix 记录 PID，退出 / SIGTERM 时结束进程树，下次启动清理残留。插件在管道断开时自行退出，随界面一起退出。
   **easytier-core 与界面生命周期解耦**：所有启动方式都以分离方式启动核心（`DetachedProcessLauncher`），不放进 Job Object / `UnixChildProcessGuard`，stdout / stderr 直接写日志文件、不经管道——Windows 用 `CreateProcessW`（只继承日志文件与 NUL 句柄的 `PROC_THREAD_ATTRIBUTE_HANDLE_LIST`，`CREATE_NO_WINDOW`，尽量 `CREATE_BREAKAWAY_FROM_JOB`，所在作业不允许时去掉重试）；Unix 用 `/bin/sh -c 'trap "" HUP; log=$1; shift; exec "$@" </dev/null >>"$log" 2>&1'`（参数作为位置参数传入，exec 后 PID 不变）。本机直接启动时日志为数据目录 `run/cores/<networkId>.log`（每次启动把旧文件改名为 `.log.1` 保留一份），界面用 `CoreLogTail` 持续读取。
   每个运行中的核心有运行记录 `run/cores/<networkId>.json`（`CoreRunRecord`：PID、进程启动时间、进程名、核心路径与文件指纹、rpcPort、devName、运行时配置路径与启动时的配置原文 / 哈希、日志路径、启动方式、客户端版本；Unix 0600），正常停止或检测到退出时删除。启动时 `EasyTierManager.AdoptRunningCoresAsync` 接管：进程仍在、启动时间与进程名都相符（`CoreProcessInspector`：Windows `GetProcessTimes`，Linux `/proc/<pid>/stat` starttime，macOS sysctl `p_starttime`，防 PID 复用）才建立“已接管”实例——回放日志末尾 100 行并继续读取，状态照常由 easytier-cli 查询，退出在 Windows 上等待进程句柄（有退出码），Unix 上按身份轮询（退出码未知，提示写“退出码未知”）。记录无效或核心已退出时清理记录与运行时配置；对应网络已被删除时结束该核心；配置在运行期间被修改、或核心程序已更新（文件指纹不同）时只写日志提示“重新连接 / 重新启动该网络后生效”，不自动重启。任何失败都不影响界面启动，接管的网络不再自动启动。
   结束核心：本机直接启动的由界面直接结束（Windows 以管理员运行的新界面可以结束旧界面启动的核心）；经特权助手启动的 root 核心经助手结束（本助手启动的用 `core.stop`，其余用 `core.kill`，必要时重新连接 / 授权）。
   **退出语义**：托盘“退出”、正常关闭、系统注销照旧停止全部网络；只有“更新后重启”（`ClientUpdateService` 发起更新，`EasyTierManager.KeepCoresRunningOnDispose`）退出界面但保留核心（助手连接只断开，不发 `helper.shutdown`）；界面崩溃后核心继续运行，下次启动接管。macOS 常驻助手的 plist 带 `AbandonProcessGroup`，重装（版本不符）或停止服务不影响已分离的核心。
   **单实例**：同一数据目录只允许一个客户端（`SingleInstanceGuard`，`run/client.lock` 独占锁，进程退出时由系统释放）。再次打开程序时经本地管道通知已运行的实例显示主窗口后退出（在提权之前判断，Windows 上不会再弹 UAC）；开机自启遇到已运行的实例直接退出；更新后重启时最多等旧进程 10 秒。
3. **TUN 网卡名**：Windows `EasyTier_With_Extension`；Linux 默认 `easytier_ext`（含序号后缀不超过 15 字节）；macOS 不传 `--dev-name`（系统分配 utunN）。见 `NetworkConfigToml.ResolveRuntimeDeviceName` / `PrepareRuntimeToml`。
4. **插件平台**：插件清单必须声明 `platforms`，未声明的插件不支持任何平台。`entry` 只能是文件名，可写 `X.exe`，非 Windows 自动去掉 `.exe`（`PluginPlatforms.ResolveEntryFileName`），安装后补可执行位。平台匹配集中在 `PluginPlatforms.CompatibleRids` / `ResolvePackageRid`：先精确匹配，**只有 win-arm64 回退到 win-x64**（x64 仿真运行），其他平台不回退；插件中心选包、本地导入、启用 / 启动与更新检查都用这条规则。
5. **插件源 schema v3**：官方源为 `ClientConfig.OfficialStoreUrl`（独立仓库 `Easytier_Extension_v2_Registry`；1.x 用 `Easytier_Extension_Registry`，schema v2，从 1.x 升级的配置读取时换成新地址）。条目带 `platforms` 与 `packages: { "<rid>": { download_url, sha256, size_bytes } }`，没有顶层下载字段；用 `RegistryPluginEntry.ResolvePackage(rid)` / `ResolvePackageWithRid(rid)` 选包。2.2.2 起条目可带 `history: [{ version, min_host_version, published_at, packages }]`（旧版本，新的在前），插件中心点版本号可安装其中任一版本（`MainWindow.MarketVersions.cs`）；官方源从上一次部署的 registry.json 延续历史，旧包保留在 Release 里。
6. **IPC**：插件与宿主之间为 JSON-RPC 2.0，Windows 用命名管道，Linux / macOS 用 Unix Domain Socket（宿主统一传 `--pipe`，插件用 `PipeEndpoint.NormalizeName` 换算）。
7. **viewport 嵌入**：Windows 为 HWND 模式（插件把子窗口 `SetParent` 进宿主容器）；Linux / macOS 为 shared_memory 模式——插件用 `ViewportSharedBuffer` 写三缓冲帧文件（seqlock），`ui.attachViewportSurface` 登记、每帧发 `ui.viewportFrame`，宿主绘制并把键鼠转成 `event.viewportInput`（归一化坐标、PC Set-1 扫描码）。2.0 宿主还支持独立窗口（`ui.setViewportPopout` / `event.viewportPopoutChanged`）与光标（`ui.viewportCursor`），通过 `UiGetViewportHostResult.Features` 声明。2.2 起 Windows 插件可请求 shared_texture 模式（`modes`）：插件仍负责解码，把画面写入带 keyed mutex 的 D3D11 共享纹理（`ui.attachViewportTexture`），宿主经 Avalonia GPU 互操作零拷贝导入显示（`SharedTextureViewportView`），光标、输入与独立窗口复用 shared_memory 的实现；渲染后端不支持时回退 hwnd。
8. **插件媒体与输入（Linux / macOS）**：屏幕采集、编解码、音频经系统 **ffmpeg** 子进程实现（macOS 还查找 `/opt/homebrew/bin`、`/usr/local/bin`）；键鼠注入 Linux 用 XTest，macOS 用 CoreGraphics `CGEventPost`；剪贴板 Linux 用 `wl-copy`/`wl-paste` 或 `xclip`/`xsel`，macOS 用 NSPasteboard。Wayland 下全局采集 / 注入受限，需检测并提示。三平台节点网络协议相同，可以互通。
9. **宿主外壳能力**（2.0.1 起）：插件没有自己的窗口，系统文件 / 文件夹选择框由宿主代为弹出（`ui.pickFiles` / `ui.pickFolder`，Avalonia StorageProvider，只在该插件页面显示时可用、同一时间一个）；能力通过 `plugin.hello` 应答的 `features`（`HostFeatures`）声明，插件缺少能力时降级为手动输入路径（见官方插件 FileShare）。2.0.3 起的 `ui.notify`（`notify`）在主窗口顶栏弹出一行临时通知（`Controls/TopBarNotification`：浮在顶栏 `*` 列上，不改变布局；新通知替换旧通知，插件通知前缀插件名称），主程序自身的临时提示（已保存、已安装 / 卸载 / 导入插件、已是最新版本）也用它；插件的临时反馈一律用通知，旧主程序上降级为页面内显示（规范见插件开发规范 3.5）。
10. **客户端更新**：Release 每个平台一个包 `EasyTier-with-Extension-<rid>-v<版本>.zip|.tar.gz`，客户端只认本平台的包；Windows on ARM 上的 x64 仿真客户端优先换成 win-arm64 包（`PlatformInfo.ClientUpdateRids`）。更新时核心继续运行：Windows 脚本覆盖前处理 `core\` 下的文件——内容相同（SHA256 相等）的不复制，不同且被占用（运行中的 easytier-core、已加载的 wintun.dll / WinDivert 等）的先改名为 `<文件名>.old-<时间戳>` 再复制新文件，新界面启动时删除不再被占用的 `*.old-*`；Unix 脚本先删除再复制（新 inode），运行中的核心继续使用旧文件。新核心在重新启动该网络后生效。Linux setcap 方式下新核心文件不带文件能力，更新后再询问一次（见第 1 条）。
    **增量更新**：发现新版本后先读更新仓库 `Easytier-With-Extension-Updates` 同名标签 Release 的 `update.json`（schema 1：每个 rid 的 app / runtime / core 包，各带 url、sha256、size，runtime 与 core 另带指纹），与安装目录 `install-manifest.json` 逐个文件核对后的本机指纹比较，只下载 app 包与指纹不同的 runtime / core 包（`IncrementalUpdatePlanner`）；逐个校验 SHA256 后叠加解压成与完整包结构一致、只含下载组件的暂存目录，交给同一个更新脚本（只覆盖暂存目录里有的文件；macOS 整体替换 .app 时从本机补齐未下载的组件）。只从更新仓库或主仓库的 GitHub 地址下载（可走 GitHub 加速前缀），不经组网网络。读不到清单、没有 install-manifest.json（老安装）、版本 / 平台不符、SHA256 不符、下载中断等任何失败都退回完整包；日志 `client.log` 记录“增量（app + …，x MB）”或“完整包（x MB）”。
11. **通用组件**（2.1.0 起）：插件界面只用宿主的通用组件拼出，不为某个插件定制宿主控件。分组页签（`Controls/DeclarativePluginRenderer.Tabs.cs`）、可选中缩略图网格、`tree`、`canvas`（`Controls/PluginCanvasView`：逻辑坐标矢量形状，宿主处理拖动并回传点击 / 拖动 / 菜单）、`chart` 柱状 / 面积；图片资源 `ui.putAssets`（`Controls/PluginAssetStore`，`asset:<id>` 引用，重新上传时引用处自动刷新，插件退出时清空）；通知按钮（`event.notifyAction`）与屏幕标签 `ui.showScreenLabels`（`Controls/ScreenLabelOverlay`）；顶栏小标签（`layout: "title"` 分组的 chips 放进主窗口顶栏 `PluginTitleSlot`，细竖线分隔）与图标开关（`DeclarativePluginRenderer.TitleBar.cs`）。规范见插件开发规范 4.11。
12. **统一端口 65000**（3.0.0 起）：主程序的 `PortGateway` 在每个运行中网络的虚拟 IP 上监听 TCP / UDP 65000，按服务名转给插件登记的回环端口（`gateway.register`，hello 的 `features` 含 `port_gateway`）；发现广播也改走 UDP 65000 的 `host.discovery` 频道，并带上网关端口，插件据 `ServicePeerInfo.GatewayPort` 决定连 65000 还是旧端口。没有必要时插件不在虚拟 IP 上自己开端口；确有必要的可以开（目前只有 MCP 共享发布的服务：AI 应用要直连 `虚拟 IP:端口`，65001–65535；它的设备目录仍经网关）。旧端口（39527、39600、39700、39710、39720、39730）过渡期保留，由 `PortGatewayProtocol.LegacyPortsEnabled` 控制，移除倒计时与协议见 [统一端口65000.md](统一端口65000.md)。

## 4. 插件公共库（PluginKit）

四个官方插件都引用 `src/EasyTierExt.PluginKit`（只依赖 Contracts 与 .NET 自带库），新插件或新功能先看这里有没有现成的，缺了就加在这里而不是复制到插件里：

| 类型 | 作用 |
| --- | --- |
| `PluginLaunchArgs` | 解析 `--pipe` / `--plugin-id` / `--token` / `--data-dir`；单独调试运行时按 `AppDataPaths` 算出与宿主相同的数据目录 |
| `PluginHost` + `PluginHostEvents` | 连接宿主管道、`plugin.hello` 握手、按类型分发宿主通知（`event.shutdown` 与断开结束 `Exited`），封装 `host.getNetworks`、`discovery.*`、`ui.setSchema` / `ui.updateValues` / `ui.navigateTo`；其他请求用 `Ipc`。宿主新增通知时在 `PluginHostEvents` 加一项 |
| `GatewayTcpListener`、`GatewayUdpChannel`、`PortGatewayClient` | 统一端口 65000：经主程序网关接收 TCP 连接（带真实对端地址）、收发 UDP，连接对端时选网关或旧端口并发送前导一行（见 [统一端口65000.md](统一端口65000.md)） |
| `PluginNotifier` | 临时反馈：主程序支持 `ui.notify` 时弹出顶栏通知，否则调用插件原来的页面内显示（`PluginHost.CanNotify` / `NotifyAsync`） |
| `JsonFileStore` | 数据目录下的 JSON 文件：读失败返回 null，写入先写临时文件再替换 |
| `ConsentPrompt<T>` | 对端请求（配对、测速）在页面上等待本机用户同意：一次一个、倒计时、同意（绿色，在左）/ 拒绝（红色，在右）按钮与确认区 |
| `CollapsiblePanel` | 可收起的页面区域（配对型插件的设备表）：顶部状态栏里的“管理设备 / 收起设备”按钮，插件自己切换并重建 schema，旧主程序同样可用 |
| `ServicePeerMeta`、`HostNetworks` | 发现元数据（`meta.v` 协议版本、`meta.id` 设备 ID）、连接优先顺序（直连优先、延迟升序）、本机虚拟 IP 与名称 |
| `Imaging.PngCodec`、`Imaging.Crc32` | 纯托管 PNG 编解码（全部颜色类型、Adam7；RGBA / BGRA、带行距输入） |
| `Setup.SystemDependencyProbe`、`SystemDependencyPlanner`、`SystemDependencyInstaller` | Linux / macOS 运行依赖：检测缺少的 ffmpeg、VA-API 驱动（按 `/sys/class/drm` 显卡厂商）、render / video 组权限、X11 扩展库、剪贴板工具；生成安装计划（apt / dnf / zypper / pacman 经 `pkexec` 一次授权，macOS 用 Homebrew）并执行。插件设置页据此显示“一键安装” |
| `MacOS.ObjC`、`MacOS.AutoreleasePool` | Objective-C 运行时的通用 `objc_msgSend` 入口；返回结构体等特殊签名由插件自己声明 |

主程序与插件共用的规则（如数据目录 `AppDataPaths`）放在 Contracts，宿主不引用 PluginKit。尚未合并的重复：两个插件各自的 X11 与 CoreGraphics P/Invoke（`X11Native`、`MacNative`）、Linux 会话类型判断、键码表，合并前需要先统一签名与行为并补测试。

## 5. 屏幕共享 2.0 要点

- **只用硬件编解码，H.265 优先、H.264 备用**，没有软件编解码。共享端只有一路编码，整场用同一格式：取共享端能硬件编码、且全部观众都能硬件解码的第一个（`VideoCodecNegotiation`），观众进出或编码器无法启动时重新选择并重建编码器；改用 H.264 时两端都显示原因。Windows 用 Media Foundation 硬件 MFT + D3D11（H.264 解码器为系统自带，不需要 HEVC 视频扩展），Linux / macOS 用 ffmpeg（VA-API / NVENC / QSV / VideoToolbox）。
- **协议 v2**（TCP 39600 按行 JSON，UDP 39601）：`hello` / `welcome` 带 `proto: 2`，版本不符时说明原因后断开；2.0.1 起 `hello` 带 `decoders`（缺失视为只能解 H.265），`welcome` / `video_config` 带 `codec` 与 `codec_note`。UDP 视频包类型 `0x03`（H.265）/ `0x04`（H.264）。光标位置与形状单独发送（`cursor` / `cursor_shape`），画面里不含光标；远控只支持“使用主控端鼠标”。
- **直播缓存**由观看端选择（1/2/3/5 秒，默认 2 秒，只在本机）：按共享端时间戳推迟播放画面和声音，远控时不缓存。
- **码率**由观看端选择（2/4/8/12/16/20 Mbps，共享端默认 2 Mbps，实时生效）；**分辨率**由共享端决定，观看端只做等比缩放。
- 观看时可弹出独立窗口（宿主 `popout` 能力）；宿主缺少新能力时插件降级运行。

历史的迁移工作规格存档在 [archive/](archive/)，仅供参考，以本文与代码为准。
