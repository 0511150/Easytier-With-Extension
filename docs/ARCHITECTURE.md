# 架构与约定

面向开发者：主程序与插件的关键设计决策和代码约定。构建与发布见 [BUILD.md](BUILD.md)，插件接口见 [插件开发规范.md](插件开发规范.md)。

## 1. 总体

- **界面**：Avalonia 11.3（Fluent 深色主题），三平台同一套代码；窗口使用系统标题栏。界面与注释使用中文。
- **平台标识**：.NET RID 风格，`win-x64`、`win-arm64`、`linux-x64`、`osx-arm64`、`osx-x64`（`PluginPlatforms.Official` 的顺序）。当前平台按**进程**架构计算：`PluginPlatforms.CurrentRid`（Contracts）/ `PlatformInfo.Rid`（HostCore）。Windows on ARM 上以 x64 仿真运行的进程是 `win-x64`。
- **文件名**：核心 `easytier-core[.exe]`、`easytier-cli[.exe]`，客户端 `EasyTierClient[.exe]`，核心位于客户端旁的 `core/`（macOS 为 `Contents/MacOS/core/`）。
- **数据目录**：Windows `%AppData%\Easytier_With_Extension`；Linux `$XDG_CONFIG_HOME`（缺省 `~/.config`）`/Easytier_With_Extension`；macOS `~/Library/Application Support/Easytier_With_Extension`。

## 2. 代码约定

- 平台分支用 `OperatingSystem.IsWindows()/IsLinux()/IsMacOS()` 或 `[SupportedOSPlatform]`，不新增 CA1416 警告。
- 可单元测试的逻辑写成纯函数（显式传入平台 / RID / 架构参数），在 Windows 上也能测；Linux / macOS 平台代码也编进 Windows 目标，便于测试其中的纯函数（运行时由工厂按系统选择实现）。
- 新增第三方依赖要克制：其余能力优先用 P/Invoke 或系统自带命令行工具实现。
- P/Invoke：原生按值接收 16 字节结构体（`GUID`、`RECT` 等）的参数必须按值声明（见 [BUILD.md](BUILD.md) 第 6 节），Apple arm64 上 `objc_msgSend` 按方法的真实签名分别声明入口，变参函数不能用普通 P/Invoke 调用。

## 3. 关键设计

1. **提权**：Windows 以 `requireAdministrator` 运行。Linux / macOS 的界面以普通用户运行：已是 root、或 Linux 上 easytier-core 带 `cap_net_admin` 文件能力时直接启动核心；否则首次启动网络时经**特权助手**提权一次——同一个可执行文件以 `--core-helper` 运行（Linux `pkexec`，macOS `osascript ... with administrator privileges`），通过数据目录 `run/` 下的 Unix Domain Socket 与界面通信（令牌鉴权）。助手只负责启动、停止核心并转发日志，界面断开或父进程退出时结束全部核心并退出。`easytier-cli` 状态查询与 `--check-config` 不需要特权，始终由界面进程执行。
2. **子进程托管**：`IChildProcessGuard`——Windows 用 Job Object；Unix 记录 PID，退出 / SIGTERM 时结束进程树，下次启动清理残留。插件在管道断开时自行退出。
3. **TUN 网卡名**：Windows `EasyTier_With_Extension`；Linux 默认 `easytier_ext`（含序号后缀不超过 15 字节）；macOS 不传 `--dev-name`（系统分配 utunN）。见 `NetworkConfigToml.ResolveRuntimeDeviceName` / `PrepareRuntimeToml`。
4. **插件平台**：插件清单必须声明 `platforms`，未声明的插件不支持任何平台。`entry` 只能是文件名，可写 `X.exe`，非 Windows 自动去掉 `.exe`（`PluginPlatforms.ResolveEntryFileName`），安装后补可执行位。平台匹配集中在 `PluginPlatforms.CompatibleRids` / `ResolvePackageRid`：先精确匹配，**只有 win-arm64 回退到 win-x64**（x64 仿真运行），其他平台不回退；插件中心选包、本地导入、启用 / 启动与更新检查都用这条规则。
5. **插件源 schema v3**：官方源为 `ClientConfig.OfficialStoreUrl`（独立仓库 `Easytier_Extension_v2_Registry`；1.x 用 `Easytier_Extension_Registry`，schema v2，从 1.x 升级的配置读取时换成新地址）。条目带 `platforms` 与 `packages: { "<rid>": { download_url, sha256, size_bytes } }`，没有顶层下载字段；用 `RegistryPluginEntry.ResolvePackage(rid)` / `ResolvePackageWithRid(rid)` 选包。
6. **IPC**：插件与宿主之间为 JSON-RPC 2.0，Windows 用命名管道，Linux / macOS 用 Unix Domain Socket（宿主统一传 `--pipe`，插件用 `PipeEndpoint.NormalizeName` 换算）。
7. **viewport 嵌入**：Windows 为 HWND 模式（插件把子窗口 `SetParent` 进宿主容器）；Linux / macOS 为 shared_memory 模式——插件用 `ViewportSharedBuffer` 写三缓冲帧文件（seqlock），`ui.attachViewportSurface` 登记、每帧发 `ui.viewportFrame`，宿主绘制并把键鼠转成 `event.viewportInput`（归一化坐标、PC Set-1 扫描码）。2.0 宿主还支持独立窗口（`ui.setViewportPopout` / `event.viewportPopoutChanged`）与光标（`ui.viewportCursor`），通过 `UiGetViewportHostResult.Features` 声明。
8. **插件媒体与输入（Linux / macOS）**：屏幕采集、编解码、音频经系统 **ffmpeg** 子进程实现（macOS 还查找 `/opt/homebrew/bin`、`/usr/local/bin`）；键鼠注入 Linux 用 XTest，macOS 用 CoreGraphics `CGEventPost`；剪贴板 Linux 用 `wl-copy`/`wl-paste` 或 `xclip`/`xsel`，macOS 用 NSPasteboard。Wayland 下全局采集 / 注入受限，需检测并提示。三平台节点网络协议相同，可以互通。
9. **客户端更新**：Release 每个平台一个包 `EasyTier-with-Extension-<rid>-v<版本>.zip|.tar.gz`，客户端只认本平台的包；Windows on ARM 上的 x64 仿真客户端优先换成 win-arm64 包（`PlatformInfo.ClientUpdateRids`）。

## 4. 插件公共库（PluginKit）

四个官方插件都引用 `src/EasyTierExt.PluginKit`（只依赖 Contracts 与 .NET 自带库），新插件或新功能先看这里有没有现成的，缺了就加在这里而不是复制到插件里：

| 类型 | 作用 |
| --- | --- |
| `PluginLaunchArgs` | 解析 `--pipe` / `--plugin-id` / `--token` / `--data-dir`；单独调试运行时按 `AppDataPaths` 算出与宿主相同的数据目录 |
| `PluginHost` + `PluginHostEvents` | 连接宿主管道、`plugin.hello` 握手、按类型分发宿主通知（`event.shutdown` 与断开结束 `Exited`），封装 `host.getNetworks`、`discovery.*`、`ui.setSchema` / `ui.updateValues` / `ui.navigateTo`；其他请求用 `Ipc`。宿主新增通知时在 `PluginHostEvents` 加一项 |
| `JsonFileStore` | 数据目录下的 JSON 文件：读失败返回 null，写入先写临时文件再替换 |
| `ConsentPrompt<T>` | 对端请求（配对、测速）在页面上等待本机用户同意：一次一个、倒计时、同意 / 拒绝按钮与确认区 |
| `ServicePeerMeta`、`HostNetworks` | 发现元数据（`meta.v` 协议版本、`meta.id` 设备 ID）、连接优先顺序（直连优先、延迟升序）、本机虚拟 IP 与名称 |
| `Imaging.PngCodec`、`Imaging.Crc32` | 纯托管 PNG 编解码（全部颜色类型、Adam7；RGBA / BGRA、带行距输入） |
| `MacOS.ObjC`、`MacOS.AutoreleasePool` | Objective-C 运行时的通用 `objc_msgSend` 入口；返回结构体等特殊签名由插件自己声明 |

主程序与插件共用的规则（如数据目录 `AppDataPaths`）放在 Contracts，宿主不引用 PluginKit。尚未合并的重复：两个插件各自的 X11 与 CoreGraphics P/Invoke（`X11Native`、`MacNative`）、Linux 会话类型判断、键码表，合并前需要先统一签名与行为并补测试。

## 5. 屏幕共享 2.0 要点

- **只用 H.265 硬件编解码**，没有 H.264 与软件解码回退；不支持时给出明确提示，不静默降级。Windows 用 Media Foundation 硬件 MFT + D3D11，Linux / macOS 用 ffmpeg（VA-API / NVENC / VideoToolbox）。
- **协议 v2**（TCP 39600 按行 JSON，UDP 39601）：`hello` / `welcome` 带 `proto: 2`，版本不符时说明原因后断开；UDP 视频包只用类型 `0x03`（H.265）。光标位置与形状单独发送（`cursor` / `cursor_shape`），画面里不含光标；远控只支持“使用主控端鼠标”。
- **码率**由观看端选择（2/4/8/12/16/20 Mbps，共享端默认 8 Mbps，实时生效）；**分辨率**由共享端决定，观看端只做等比缩放。
- 观看时可弹出独立窗口（宿主 `popout` 能力）；宿主缺少新能力时插件降级运行。

历史的迁移工作规格存档在 [archive/](archive/)，仅供参考，以本文与代码为准。
