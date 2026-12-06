# EasyTier with Extension

简体中文 | [English](README.en.md)

一个好用的 **EasyTier** 图形客户端，支持 **Windows、Linux、macOS**。点几下就能把几台电脑连进同一个虚拟局域网，再通过插件共享屏幕、文件、剪贴板、鼠标和 AI 工具。三个平台的设备可以互相组网、互相使用插件。

- 解压即用，不用安装运行库
- 同时连接多个网络，一键开关
- 插件按需安装，一键更新
- 在线更新主程序，正在使用的网络不断线
- 界面支持简体中文与 English

## 下载与安装

到 [GitHub Releases](https://github.com/0511150/Easytier-With-Extension/releases) 下载与系统对应的包：

| 系统 | 下载 | 怎么运行 |
| --- | --- | --- |
| Windows 10 / 11 | `win-x64`（大多数电脑）或 `win-arm64`（ARM 电脑） | 解压后双击 **EasyTier.exe**。第一次会请求管理员权限，之后不再询问 |
| Linux | `linux-x64` 或 `linux-arm64` | 解压后运行 `./install.sh`，之后从应用菜单打开 |
| macOS 12 及以上 | `osx-arm64`（Apple 芯片）或 `osx-x64`（Intel） | 解压后把 **EasyTier with Extension** 拖进“应用程序”；第一次打开时右键选择“打开” |

插件不在下载包里，打开程序后在 **插件中心** 安装。

## 快速开始

1. 打开程序，进入 **网络配置**，新建一个网络。
2. 填写 **网络名称** 和 **网络密钥**（和朋友用同样的名称和密钥，就会进入同一个网络），需要时填写服务器地址。
3. 打开网络开关。在 **网络概览** 里能看到同一网络里的其他设备。
4. 想用更多功能，到 **插件中心** 安装插件。

## 主要功能

### 网络

- **多个网络同时在线**：每个网络一张卡片，单独开关，拖动排序。
- **设备列表**：按网络分组显示在线设备和它们的虚拟 IP，可以筛选和刷新。
- **简单设置**：普通设置只需要网络名称、密钥和服务器；子网代理、端口转发、访问控制等放在高级设置里，也可以直接编辑配置文件。
- **完全信任该网络**：只有自己设备的网络可以勾选，插件之间不用再逐个确认；MCP 共享和共享鼠标需要它。
- **局域网游戏**：默认转发 UDP 广播，帮助游戏发现房间。
- **运行日志**：页面底部实时显示网络运行日志。

### 使用体验

- **系统托盘**：关闭窗口后最小化到托盘，可以开机自启并自动连接网络。
- **在线更新**：有新版本时左上角出现 **Update**，点一下就更新，网络不断线。
- **EasyTier 核心版本**：点版本号就能切换到任意版本（也可以试用 Beta 版）。
- **插件独立窗口**：在侧栏右键插件，可以把它放到单独的窗口里。

### 插件中心

- 官方商店和第三方商店，支持搜索和分类筛选，卡片上的标签说明插件适合的网络。
- 一键安装、全部更新，也可以回退到旧版本。
- 可以设置 GitHub 下载加速，也可以从本地 .zip 导入插件。

## 官方插件

在 **插件中心 → 官方商店** 里安装。所有官方插件都支持 Windows、Linux 和 macOS。

| 插件 | 能做什么 | 适合 |
| --- | --- | --- |
| 屏幕共享 | 低延迟多人看屏幕，同步声音，还能远程操作 | 公用网络 · [说明](plugins/ScreenShare/README.md) |
| 文件分享 | 把文件分享给指定设备或所有人，对方自己决定下载，支持断点续传 | 公用网络 · [说明](plugins/FileShare/README.md) |
| 对端测速 | 测试到其他设备的延迟、抖动和上下行带宽，带实时曲线 | 公用网络 · [说明](plugins/PeerSpeedTest/README.md) |
| 剪贴板共享 | 复制后立即同步到选择的设备，保留剪贴板历史 | 专用网络 · [说明](plugins/ClipboardShare/README.md) |
| 共享鼠标 | 一套键盘鼠标控制多台电脑，光标移过屏幕边缘就切换 | 专用网络 · [说明](plugins/MouseShare/README.md) |
| MCP 共享 | 统一管理本机各 AI 应用（Claude Code、Codex 等）的 MCP，并在自己的设备之间共享 MCP、命令行工具和终端 | 专用网络 · [说明](plugins/McpShare/README.md) |
| EasyTier 服务器管理 | 通过 SSH 在 Linux 服务器上安装、配置和查看 EasyTier | 无需内网 · [说明](plugins/RemoteEasyTier/README.md) |

“公用网络”的插件在任何网络里都能用；“专用网络”的插件需要勾选 **完全信任该网络**；“无需内网”的插件不经过虚拟网络。

<!-- 新增官方插件：在表格末尾追加一行，链接指向 plugins/<插件目录>/README.md -->

## 常见问题

- **Windows 为什么要管理员权限？** 创建虚拟网卡需要。只在第一次询问，之后自动以管理员身份启动（可以在设置里关闭）。
- **Linux / macOS 第一次连接时要输入密码？** 同样是为了创建虚拟网卡，只需授权一次。详见 [Linux 与 macOS 使用说明](docs/Linux与macOS使用说明.md)。
- **屏幕共享看不了？** 需要显卡支持硬件编解码。虚拟机和远程桌面通常不行，插件设置里的“本机能力”会说明原因。
- **插件需要额外安装什么吗？** Windows 不需要。Linux / macOS 的部分插件需要 ffmpeg 等，见下面的“运行要求”。

---

## 技术细节

以下内容面向想深入了解或参与开发的用户。

### 运行要求

| 平台 | 要求 |
| --- | --- |
| Windows | Windows 10 1809 及以上 / Windows 11；x64 与 ARM64 各有安装包（ARM64 核心不含 `WinDivert64.sys`，依赖它的功能不可用） |
| Linux | 主流发行版，x64 与 ARM64；推荐 X11 会话（Wayland 下屏幕共享与共享鼠标受限）；需要 **polkit** 或对核心执行 `setcap`；需要系统 **libicu** |
| macOS | macOS 12 及以上，Intel 与 Apple 芯片 |

插件依赖（按需）：

- **屏幕共享**：只用硬件编解码，H.265 优先、H.264 备用。Windows 自带实现（H.265 观看需要 Microsoft Store 的“HEVC 视频扩展”）；Linux（X11）需要 ffmpeg 与 VA-API / NVENC 驱动，远端光标需要 `libXfixes`，被远控需要 `libXtst`；macOS 需要 `brew install ffmpeg`（VideoToolbox）。
- **剪贴板共享**：Linux 需要 `xclip` 或 `xsel`，Wayland 推荐 `wl-clipboard`。
- **共享鼠标**：Linux 需要 X11 与 `libX11`、`libXtst`、`libXi`、`libXfixes`、`libXrandr`；macOS 需要授予“辅助功能”与“输入监控”权限。

### 安装细节

- **Windows**：包内根目录是启动器 `EasyTier.exe` 和程序目录 `app\`（也可以直接运行 `app\EasyTierClient.exe`）。启动时立即申请管理员权限：第一次弹出 UAC，之后经“免 UAC 启动”计划任务启动，可在设置“免重复授权”中关闭。
- **Linux**：`./install.sh` 装到 `~/.local/opt/easytier-with-extension` 并创建菜单项；`sudo ./install.sh --system` 装到 `/opt`；卸载用 `./uninstall.sh`。也可以直接运行解压目录里的 `EasyTierClient`。
- **macOS**：被 Gatekeeper 拦截时也可以执行 `xattr -dr com.apple.quarantine "EasyTier with Extension.app"`。完整步骤见 [packaging/macos/README.md](packaging/macos/README.md)。

### 权限

- **Windows**：程序以管理员身份运行，用 WinTUN 创建网卡。
- **Linux**：界面以普通用户运行。已是 root 或 `core/easytier-core` 带 `cap_net_admin` 时直接启动核心；否则第一次启动网络时通过 `pkexec` 授权，由 `--core-helper` 特权助手启动、停止核心。也可以执行 `sudo setcap cap_net_admin,cap_net_raw+ep <安装目录>/core/easytier-core`（`install.sh --setcap` 会代劳）。
- **macOS**：第一次启动网络时通过 `osascript` 输入管理员密码启动特权助手。屏幕共享、共享鼠标还需要“屏幕录制 / 辅助功能 / 输入监控”权限。
- 特权助手通过数据目录 `run/` 下的 Unix Domain Socket（令牌鉴权）与界面通信。界面为更新而重启或意外崩溃时核心继续运行，下次启动的界面接管它。

### 网络配置细节

- **Peer 地址**：左侧选协议（TCP / UDP / QUIC / WS / WSS / FakeTCP），右侧只写主机，多个用逗号分隔，留空即独立建网。默认端口：TCP / UDP 11010、WS 11011、WSS / QUIC 11012、FakeTCP 11013（WSS 同时连接 443）。
- **地址**：`DHCP 自动获取` 可填网段如 `10.10.10.x`（需核心 2.7.1 及以上），或 `静态 IPv4`。协议 `Default` / `KCP` / `QUIC`，新建网络默认 QUIC。“联机兼容”默认开启：为子网代理和 KCP 代理开启用户网络栈，并绑定物理网卡。
- **默认不监听端口**：新建网络的 `listeners` 为空，多个网络可以同时连接。需要让其他节点主动直连本机时，在高级设置“监听地址”中添加，如 `tcp://0.0.0.0:11020`、`udp://0.0.0.0:11020`。
- **TUN 网卡名称**：Windows 为 `EasyTier_With_Extension`，Linux 为 `easytier_ext`，同时运行多个网络时追加 `_2`、`_3`；macOS 由系统分配 `utunN`。
- **核心版本**：手动安装的版本保存在数据目录 `core-versions/`，主程序在线更新换回随包核心后，下次启动自动恢复。
- **开机自启**：Windows 用任务计划程序（`EasyTierWithExtension_AutoStart`），Linux 用 XDG autostart，macOS 用 LaunchAgent；`--autostart` 静默启动并自动连接勾选了“软件启动后自动开启该网络”的网络。
- **在线更新**：来自本仓库的 GitHub Release，校验 `SHA256`，可走 GitHub 下载加速前缀；优先只下载变化的部分（增量更新），任何失败都退回完整包。
- **提示与日志**：提示显示在顶栏，完整内容写在数据目录 `logs/client.log`。

### 插件体系

- 插件是独立进程，通过命名管道（Linux / macOS 为 Unix Domain Socket）用 JSON-RPC 2.0 与主程序通信，界面由主程序按插件给出的声明式描述绘制。
- 插件包只能通过插件中心安装（也可本地导入 .zip），安装时校验 `SHA256`。官方插件由 [官方插件源仓库](https://github.com/0511150/Easytier_Extension_v2_Registry) 的 GitHub Actions 构建，订阅地址 `https://0511150.github.io/Easytier_Extension_v2_Registry/registry.json`。第三方可以用同一个模板仓库搭建自己的插件源（本仓库 [`registry/`](registry/) 是它的副本）。
- 插件源 schema v3 按平台（`win-x64` / `win-arm64` / `linux-x64` / `linux-arm64` / `osx-x64` / `osx-arm64`）提供独立的包；Windows ARM64 上没有 ARM64 包的插件以 x64 仿真运行。
- **统一端口 65000**：对虚拟网只开 TCP / UDP 65000，由主程序按服务名转给各插件。旧端口（39527、39600、39700、39710、39720、39730）过渡期保留，见 [docs/统一端口65000.md](docs/统一端口65000.md)。MCP 共享发布的服务另用 65001–65535。
- 子进程托管：Windows 用 Job Object，Linux / macOS 记录进程树，退出时结束全部插件进程。画面嵌入：Windows 为原生子窗口，Linux / macOS 为共享内存帧。

### 数据目录

| 平台 | 位置 |
| --- | --- |
| Windows | `%AppData%\Easytier_With_Extension\` |
| Linux | `$XDG_CONFIG_HOME`（缺省 `~/.config`）`/Easytier_With_Extension/` |
| macOS | `~/Library/Application Support/Easytier_With_Extension/` |

```text
Easytier_With_Extension/
├── config/
│   ├── client.json                 # 客户端设置与网络配置
│   ├── networks/                   # 运行中网络的核心配置（停止后删除）
│   └── plugins_state.json          # 插件启用状态
├── plugins/                        # 已安装的插件
├── plugins_data/<plugin_id>/       # 各插件的数据
└── run/                            # 运行时文件；cores/ 下为核心的运行记录与日志
```

### 开发

| 文档 | 内容 |
| --- | --- |
| [docs/BUILD.md](docs/BUILD.md) | 构建、测试、打包与发布流程 |
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | 架构决策与代码约定 |
| [docs/插件开发规范.md](docs/插件开发规范.md) | 插件清单、IPC、声明式 UI、插件源 schema v3 |
| [registry/README.md](registry/README.md) | 搭建插件源 |

快速开始：`dotnet build EasyTierExtension.sln -c Release`；打包全部平台：`pwsh -NoProfile -File scripts/build-dist.ps1`；控件预览：`EasyTierClient --ui-gallery`。
