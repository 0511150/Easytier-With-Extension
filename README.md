# EasyTier with Extension

跨平台（**Windows / Linux / macOS**）的轻量级 **EasyTier** 图形客户端。基于 `C# (.NET 10 LTS)` + `Avalonia` 构建，三个平台共用同一套界面代码，采用自包含 + ReadyToRun 分发（解压即用，无需安装 .NET），提供 OpenWrt LuCI 风格的简洁交互、多网络并行托管以及独立进程插件扩展体系。三个平台的节点使用同一套网络协议，可以互相组网、互相使用插件功能。

## 系统要求

| 平台 | 要求 |
| --- | --- |
| Windows | Windows 10 1809 及以上 / Windows 11；x64（`win-x64`）与 ARM64（`win-arm64`，Windows 11 on ARM）各有安装包 |
| Linux | 主流发行版，x64（`linux-x64`）与 ARM64（`linux-arm64`）各有安装包；推荐 X11 会话（Wayland 下屏幕共享与共享鼠标受限）；需要 **polkit**（首次联网时提权）或对核心执行 `setcap`；自包含程序需要系统 **libicu**（Debian/Ubuntu `libicu*`、Fedora `libicu`、Arch `icu`） |
| macOS | macOS 12 (Monterey) 及以上，Intel（`osx-x64`）与 Apple 芯片（`osx-arm64`）各有安装包 |

**运行时依赖（按需）**

- 屏幕共享插件（2.0）：**只用硬件编解码，H.265 优先、H.264 备用**。共享端需要显卡的 H.265 或 H.264 硬件编码器，观看端需要对应的硬件解码；有观看者不能硬解 H.265、或共享端没有 H.265 编码器时整场改用 H.264，两端都会提示原因。虚拟机、远程桌面会话或没装显卡驱动的机器通常无法共享或观看。插件设置页的“本机能力”会分别显示能否共享、能否观看及原因。
  - Windows：自带实现，无需 ffmpeg；需要较新的显卡与驱动（NVIDIA NVENC / Intel Quick Sync / AMD AMF）。用 H.265 观看需要在 Microsoft Store 安装“HEVC 视频扩展”，没有安装时用系统自带的 H.264 解码器观看。
  - Linux（X11）：需要 **ffmpeg**（`apt install ffmpeg` 等）与显卡的硬件编解码驱动：Intel 装 `intel-media-va-driver`（较老的显卡装 `i965-va-driver`），AMD 装 `mesa-va-drivers`（VA-API，当前用户要能访问 `/dev/dri/renderD*`，通常需要在 `render` 或 `video` 组），NVIDIA 装官方驱动并使用带 NVENC / CUDA 的 ffmpeg。远端光标需要 `libXfixes`，被远控需要 `libXtst`。
  - macOS：需要 **ffmpeg**（`brew install ffmpeg`），使用 VideoToolbox 硬件编解码。
- 剪贴板共享插件：Linux 需要 `xclip`（或 `xsel`），Wayland 会话推荐 `wl-clipboard`（`wl-copy` / `wl-paste`）；macOS、Windows 使用系统剪贴板，无需额外安装。
- 共享鼠标插件：Linux 需要 X11（Xorg）会话与系统库 `libX11`、`libXtst`、`libXi`、`libXfixes`、`libXrandr`（桌面发行版一般自带，最小化安装可能缺少）；macOS 使用 CoreGraphics，需要授予“辅助功能”与“输入监控”权限。

各插件的详细要求见 [屏幕共享](plugins/ScreenShare/README.md)、[共享鼠标](plugins/MouseShare/README.md)、[剪贴板共享](plugins/ClipboardShare/README.md) 的说明。

## 安装

从 [GitHub Releases](https://github.com/0511150/Easytier-With-Extension/releases) 下载与系统对应的安装包（插件包不在 Releases，通过客户端「插件中心」安装）：

| 平台 | 安装包 | 安装方式 |
| --- | --- | --- |
| Windows | x64：`EasyTier-with-Extension-win-x64-v<版本>.zip`；ARM64：`EasyTier-with-Extension-win-arm64-v<版本>.zip` | 解压到任意目录，运行根目录的 `EasyTier.exe`（3.0.2 起包内只有它和程序目录 `app\`；也可以直接运行 `app\EasyTierClient.exe`。启动时立即申请管理员权限：第一次弹出 UAC，之后经“免 UAC 启动”计划任务以管理员身份启动，不再弹出；可在设置“免重复授权”中关闭）。ARM64 版的核心不含 `WinDivert64.sys`（WinDivert 不支持 ARM64，EasyTier 依赖它的功能在 ARM64 上不可用） |
| Linux | x64：`EasyTier-with-Extension-linux-x64-v<版本>.tar.gz`；ARM64：`EasyTier-with-Extension-linux-arm64-v<版本>.tar.gz` | `tar xzf` 解压后运行 `./install.sh`（装到 `~/.local/opt/easytier-with-extension` 并创建菜单项；`sudo ./install.sh --system` 装到 `/opt`）；也可直接运行解压目录里的 `EasyTierClient`。卸载用 `./uninstall.sh` |
| macOS | x64：`EasyTier-with-Extension-osx-x64-v<版本>.zip`；Apple 芯片：`EasyTier-with-Extension-osx-arm64-v<版本>.zip` | 解压得到 `EasyTier with Extension.app`，拖到“应用程序”。首次打开被 Gatekeeper 拦截时右键选择“打开”，或执行 `xattr -dr com.apple.quarantine "EasyTier with Extension.app"` |

详细的 Linux / macOS 使用说明（提权方式、权限授予、依赖安装、常见问题）见 [docs/Linux与macOS使用说明.md](docs/Linux与macOS使用说明.md)；macOS 首次运行的完整步骤见 [packaging/macos/README.md](packaging/macos/README.md)。

## 权限说明

创建 EasyTier 虚拟网卡（TUN）需要高权限，各平台处理方式不同：

- **Windows**：程序以管理员身份运行（启动时立即提权，默认只在第一次弹 UAC），用 WinTUN 创建网卡。
- **Linux**：界面以普通用户运行。已是 root，或 `core/easytier-core` 带有 `cap_net_admin` 文件能力时直接启动核心；否则在**第一次启动网络**时通过 `pkexec` 弹出一次系统授权，由同一个可执行文件以 `--core-helper` 运行的特权助手负责启动、停止核心。也可以执行 `sudo setcap cap_net_admin,cap_net_raw+ep <安装目录>/core/easytier-core`（`install.sh --setcap` 会代劳）永久授权。
- **macOS**：界面以普通用户运行，第一次启动网络时通过 `osascript` 弹出管理员密码窗口启动特权助手。屏幕共享、共享鼠标还需要在“系统设置 → 隐私与安全性”里授予**屏幕录制 / 辅助功能 / 输入监控**权限。
- 特权助手通过数据目录 `run/` 下的 Unix Domain Socket（令牌鉴权）与界面通信。界面正常退出时停止全部网络，助手随之退出；界面为更新而重启或意外崩溃时核心继续运行，下次启动的界面会接管它。`easytier-cli` 状态查询与配置校验不需要特权，始终由界面进程直接执行。

## 核心特性

### 1. 网络概览
- **多网络实例并行**：支持配置并同时运行多个独立的 EasyTier 网络实例，每个实例按 `network_id` 隔离本地 RPC 端口与 TUN 虚拟网卡。
- **单行实例卡片**：每个网络实例展示为紧凑的单行卡片（配置名称、网络名称、独立连接开关与删除按钮）；按住卡片上下拖动调整顺序，各处按这个顺序显示。
- **合并 Peer 节点列表**：按网络分组展示在线 Peer 节点（每个网络一个描边分组，本机 `LOCAL` 节点在组内第一行；无虚拟 IP 的服务器自动隐藏），支持按所属网络筛选和手动刷新。虚拟 IP 只在这里显示。

### 2. 网络配置
- **普通设置**：最后一项是“完全信任该网络”（3.0.2 起从高级设置移到这里，勾选前在窗口内弹出警告）。依次为配置名称、Peer 地址（左侧选协议 TCP / UDP / QUIC / WS / WSS / FakeTCP，右侧只写主机，多个用逗号分隔，留空即独立建网；不写端口用默认端口：TCP / UDP 11010、WS 11011、WSS / QUIC 11012、FakeTCP 11013，WSS 同时连接 443）、网络名称、网络密钥、节点名、地址（`DHCP 自动获取` 可填网段如 `10.10.10.x`，需核心 2.7.1 及以上，旧核心从默认网段分配 / `静态 IPv4`）、协议（`Default` / `KCP` / `QUIC`，新建网络默认 QUIC）、联机兼容（默认开启：为子网代理和 KCP 代理开启用户网络栈，并绑定物理网卡）。
- **提示与报错**：不弹窗，在顶栏通知一行精简说明（2.2.9 起）；完整内容（含异常详情）写在数据目录的 `logs/client.log`。删除网络等不可撤销的操作仍会确认。
- **客户端设置**（2.2.8 起为单独的标签，在“高级设置”与“运行日志”之间；切换即生效，不需要保存）：
  - **EasyTier 核心**：状态卡片显示当前核心版本与是否最新，有新版本时点“更新到 vX”一键更新；点版本号弹出版本列表（3.0.2 起），列表顶部“显示 Beta”可列出预发布版，点任一版本直接下载安装（回退或试用）。新版本在重新连接网络后生效；手动安装的版本另存在数据目录 `core-versions/`，主程序在线更新换回随包核心后，下次启动自动恢复。macOS 上核心随主程序更新。
  - 提供**开机自启动**开关，与系统托盘右键菜单双向同步（`--autostart` 静默启动并驻留托盘，后台自动连接已勾选“软件启动后自动开启该网络”的网络）。Windows 通过任务计划程序（`EasyTierWithExtension_AutoStart`，`HighestAvailable` 权限）免 UAC 启动；Linux 写入 XDG autostart（`~/.config/autostart/easytier-with-extension.desktop`）；macOS 使用用户级 LaunchAgent。
  - 内置 **GitHub 在线更新**（`0511150/Easytier-With-Extension`）：启动时后台检查最新 GitHub Release，按当前平台选择更新包（Windows / macOS 为 `.zip`，Linux 为 `.tar.gz`），支持一键下载更新（自动复用 GitHub 下载加速前缀并校验 `SHA256`）、覆盖替换并重启客户端（运行中的网络不断线）。入口在左上角 “with Extension · vX.Y.Z”（2.0.8 起）：有新版本时右侧出现 “Update”，点它下载并重启，进度显示在该处。
- **高级设置**（含访问控制、端口转发）：参照 [配置生成器](https://easytier.cn/assistant/) 的表单，勾选功能开关、填写子网代理、监听地址、出口节点、MTU 等，并编辑端口转发与访问控制规则链；改完点“保存配置”。“完全信任该网络”（按网络保存，勾选后立即生效，主程序 2.2.3 起；3.0.2 起在普通设置里）会让该网络内的设备使用插件时无需配对、无需申请同意；MCP 共享与共享鼠标只在信任的网络中可用。只在确定网络内都是自己的设备时使用。
- **文件编辑**：在独立窗口里直接编辑该网络的 EasyTier 配置文件（TOML），保存时由核心校验，页面按新文件显示。旧版的子网代理、监听地址、加密、MTU 等设置会自动迁移到配置文件中。
- **TUN 网卡名称**：Windows 固定默认为 `EasyTier_With_Extension`；Linux 默认为 `easytier_ext`（总长度不超过 15 字节）；多个网络同时运行时，后启动的自动追加 `_2`、`_3`。macOS 不指定名称，由系统分配 `utunN`。
- **默认不监听端口**：新建网络的 `listeners` 为空，多个网络可同时连接（各自都监听 11010 时只有第一个能启动）。本机仍可主动连接服务器并与其他节点打洞直连；如需让其他节点主动直连本机，可在高级设置的“监听地址”中添加，例如 `tcp://0.0.0.0:11020` 与 `udp://0.0.0.0:11020`，多个网络请使用不同端口。旧版自动写入的 11010 默认监听会在升级后自动关闭一次。
- **UDP 广播转发**：默认开启（`enable_udp_broadcast_relay`），将本机 UDP 广播转发给其他节点，帮助局域网游戏发现房间；可在高级设置中取消勾选“UDP 广播中继”。
- **核心运行日志**：页面最底部实时展示当前选中网络实例的 EasyTier 核心（`easytier-core`）输出日志。

### 3. 系统托盘与进程守护
- 点击窗口关闭按钮默认最小化到系统托盘，右键托盘菜单支持打开主窗口、切换开机自启动与彻底退出。Windows 上主窗口顶栏只有“最小化”（2.2.5 起），从托盘退出；侧栏右键“在新窗口中打开”的插件窗口才有最小化 / 最大化 / 关闭；页面已在新窗口打开时，点侧栏只提示“此插件当前已在新窗口打开”（2.2.9 起）。Linux 上需要桌面环境提供系统托盘（StatusNotifier / AppIndicator，GNOME 需安装对应扩展）；检测不到托盘时关闭窗口会直接退出，避免程序找不回来。
- 插件子进程由宿主托管：Windows 使用 **Job Object**；Linux / macOS 记录进程树，主程序退出或收到 SIGTERM 时结束全部子进程，下次启动还会清理残留，避免遗留进程。
- EasyTier 核心与界面解耦：核心以分离方式运行，输出写入数据目录 `run/cores/` 下的日志文件（经特权助手启动的 root 核心写在 `/run`（macOS `/var/run`）`/etext-cores-<uid>/`）。托盘“退出”与正常关闭会停止全部网络；**在线更新后**只重启界面与插件，核心不断线，新界面启动后自动接管（日志、状态照常显示），新版本核心在重新启动该网络后生效；界面意外崩溃时核心同样继续运行、下次启动接管。

### 4. 插件中心与独立进程扩展体系
- **插件中心与多源订阅**：
  - 支持 **官方商店** 与 **第三方商店** 双标签浏览、关键词搜索与分类筛选，**来源管理** 浮层可增删改查、启停多个第三方厂商插件源，配置可选的 GitHub 下载加速前缀（插件源、插件包、主程序与核心更新的每次请求都先经加速前缀，超时等临时错误重试一次，仍失败则本次直连，下次照样先试加速；2.2.10 起），并从本地 .zip 导入插件。插件源采用 **schema v3**：每个插件按平台（`win-x64` / `win-arm64` / `linux-x64` / `osx-arm64` / `osx-x64`）提供独立的包，不支持当前系统的插件会标记为不可安装。点插件卡片上的版本号可查看历史版本，安装任一版本（包括回退到旧版本，主程序 2.2.2 起）。Windows ARM64 主程序上，没有 ARM64 包、只有 x64 包的插件仍可安装，以 x64 仿真运行。
  - **一键更新**：有新版本时右上角显示「全部更新 (N)」，同时更新所有插件（最多 4 个并行，其余排队）；安装 / 更新在后台进行，切到其他页面不中断，回来时进度条与百分比照常显示。
  - **主程序与插件完全分离**：GitHub Releases 仅分发各平台的主程序包，不预装也不附带任何插件包；官方插件由插件源仓库的 GitHub Actions 自动构建，`registry.json` 托管于 GitHub Pages，插件包作为插件源仓库 Release 的附件发布，**仅限通过客户端内置「插件中心」（软件中心）下载安装**（同时保留客户端内「本地导入 .zip」供开发调试），安装时强制校验 `SHA256`：
    - 官方插件源订阅地址：`https://0511150.github.io/Easytier_Extension_v2_Registry/registry.json`（1.x 客户端继续使用独立的 `Easytier_Extension_Registry`，两代互不影响）
    - 官方插件源开源模板仓库：https://github.com/0511150/Easytier_Extension_v2_Registry（本仓库 [`registry/`](registry/) 目录是它的副本，含 schema v3 构建与发布脚本）
  - 第三方厂商可使用开源模板仓库 `Easytier_Extension_v2_Registry` 一键搭建自己的纯 GitHub 插件源。
- **独立进程与服务发现**：插件以独立可执行文件运行，通过命名管道（JSON-RPC 2.0；Linux / macOS 上为 Unix Domain Socket）与宿主通信，借助宿主组网服务发现中心在各已连接虚拟网上自动发现同插件在线节点。`manifest.json` 必须用 `platforms` 声明插件支持的平台，`entry` 写 `X.exe` 即可（非 Windows 自动去掉 `.exe`）。
- **统一端口 65000**：整套程序对虚拟网只开 TCP 65000 与 UDP 65000，由主程序按服务名转给各插件，防火墙只需放行主程序。旧版本使用的独立端口（39527、39600、39700、39710、39720、39730）过渡期保留以便新旧版本互通，计划在 10 次发布后移除，见 [docs/统一端口65000.md](docs/统一端口65000.md)。
- **画面嵌入**：Windows 上 `viewport` 以原生子窗口（HWND）嵌入；Linux / macOS 上使用共享内存帧（`shared_memory`），键鼠操作由宿主回传给插件。
- **插件独立窗口**（2.0.9 起）：侧栏右键插件 → **在新窗口中打开**，整个插件页面（含画面）分离到独立窗口，最小 900×600 不被挤压；再点侧栏该项切到那个窗口，关闭窗口或右键 **收回到主窗口** 即收回。

### 5. 官方插件
官方插件均不内置于主程序，在客户端「插件中心 → 官方商店」中按需安装，详细功能见各插件说明。全部官方插件均支持 Windows（x64 / ARM64）/ Linux / macOS。

| 插件 | 简介 | 说明 |
| --- | --- | --- |
| 屏幕共享（`screen-share`） | 基于虚拟局域网的低延迟多人屏幕共享，支持声音同步与远程协助（Linux / macOS 需要 ffmpeg） | [查看](plugins/ScreenShare/README.md) |
| 对端测速（`peer-speedtest`） | 经对方同意后测试到组网内节点的延迟、抖动与上下行带宽，带实时速率曲线与测速记录 | [查看](plugins/PeerSpeedTest/README.md) |
| 剪贴板共享（`clipboard-share`） | 复制后立即同步到选择的设备（首次需对方同意），内存剪贴板历史按时间分色、掉线重连自动合并、到时自动清除 | [查看](plugins/ClipboardShare/README.md) |
| 共享鼠标（`mouse-share`） | 一套键盘鼠标控制组网内多台电脑：拖动排列各台设备的显示器，光标移过相接的屏幕边缘即切换，可按缩放或屏幕尺寸换算 | [查看](plugins/MouseShare/README.md) |
| 文件分享（`file-share`） | 把本机文件挂到虚拟局域网（只记录路径，文件留在原处就在线），分享给指定设备或所有人（含以后加入的设备），对方自己点下载才接收，断点续传与 SHA-256 校验（需主程序 2.0.1） | [查看](plugins/FileShare/README.md) |
| MCP 共享（`mcp-share`） | 统一读写本机各 AI 应用（Claude Code、Codex、Gemini 等）的 MCP；与配对的设备互用本机 MCP、stdio 命令与命令行工具（一次同意长期有效，无需逐个发布），并把其他设备的 MCP 挂载到本机 127.0.0.1、一键写入 AI 应用（需主程序 2.2.3） | [查看](plugins/McpShare/README.md) |
| EasyTier 服务器管理（`remote-easytier`） | 通过 SSH 管理 Linux 服务器上的 EasyTier：安装 / 更新核心，用与主程序相同的表单编辑网络配置，保存后重启服务（默认开机自启），查看状态与日志（需主程序 2.2.15） | [查看](plugins/RemoteEasyTier/README.md) |
| *更多官方插件* | *敬请期待* | [官方插件源](https://github.com/0511150/Easytier_Extension_v2_Registry) |

<!-- 新增官方插件：在「更多官方插件」上方追加一行，链接指向 plugins/<插件目录>/README.md -->

---

## 用户配置与持久化目录

| 平台 | 数据目录 |
| --- | --- |
| Windows | `%AppData%\Easytier_With_Extension\` |
| Linux | `$XDG_CONFIG_HOME`（缺省 `~/.config`）`/Easytier_With_Extension/` |
| macOS | `~/Library/Application Support/Easytier_With_Extension/` |

```text
Easytier_With_Extension/
├── config/
│   ├── client.json                 # 客户端全局设置与多网络配置
│   ├── networks/                   # 运行中网络的核心配置（停止后自动删除）
│   └── plugins_state.json          # 插件启用/禁用状态
├── plugins/                        # 通过插件市场或本地导入安装的插件
├── plugins_data/
│   └── <plugin_id>/                # 各插件持久化数据（通过 --data-dir 传入）
└── run/                            # 运行时文件（Linux / macOS：特权助手的 Unix Domain Socket 与令牌）
    └── cores/                      # 运行中核心的运行记录（<网络>.json）与日志（<网络>.log，上一次的为 .log.1）
```

---

## 开发

| 文档 | 内容 |
| --- | --- |
| [docs/BUILD.md](docs/BUILD.md) | 构建、测试、打包脚本、发布流程、DistPackager、Windows on ARM64 注意事项 |
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | 架构决策与代码约定（提权、子进程托管、插件平台、viewport、屏幕共享 2.0） |
| [docs/插件开发规范.md](docs/插件开发规范.md) | 插件清单（`platforms` / `entry`）、IPC、声明式 UI、viewport 协议、插件源 schema v3、多平台发布 |
| [registry/README.md](registry/README.md) | 搭建插件源（官方插件源仓库的副本） |

快速开始：`dotnet build EasyTierExtension.sln -c Release`；打包全部平台：`pwsh -NoProfile -File scripts/build-dist.ps1`。控件预览：运行 `EasyTierClient --ui-gallery`（Windows 为 `EasyTierClient.exe`），可拖动窗口宽度检查插件界面在不同宽度下的效果。
