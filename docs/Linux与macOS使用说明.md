# Linux 与 macOS 使用说明

本文面向在 Linux / macOS 上使用 EasyTier with Extension 的用户，说明安装、提权、权限授予、依赖安装与常见问题。Windows 用户请看 [README](../README.md)。三个平台的节点使用同一套协议，可以互相组网、互相使用插件功能。

## 1. 系统要求

| 平台 | 要求 |
| --- | --- |
| Linux | x64（`linux-x64`）或 ARM64（`linux-arm64`），主流发行版；推荐 X11 会话；需要 polkit（`pkexec`）或对核心执行 `setcap`；系统需有 **libicu** |
| macOS | macOS 12 及以上；Intel 用 `osx-x64` 包，Apple 芯片用 `osx-arm64` 包 |

> Linux 版是自包含程序（不需要安装 .NET），但仍然依赖系统的 ICU 库。若启动时报 “Couldn't find a valid ICU package”，请安装：
> Debian / Ubuntu：`sudo apt install libicu-dev`（或 `libicu7x` 等对应版本的运行库）；Fedora：`sudo dnf install libicu`；Arch：`sudo pacman -S icu`；openSUSE：`sudo zypper install libicu`。

## 2. 安装

### Linux

```bash
tar xzf EasyTier-with-Extension-linux-<x64 或 arm64>-v<版本>.tar.gz
cd EasyTier-with-Extension-linux-<x64 或 arm64>
./install.sh                 # 装到 ~/.local/opt/easytier-with-extension，创建菜单项与命令
# sudo ./install.sh --system # 装到 /opt/easytier-with-extension（所有用户）
# ./install.sh --setcap      # 同时对核心执行 setcap（见第 3 节）
```

安装脚本会：复制程序（保留可执行位）、在 `~/.local/share/applications/` 创建 `easytier-with-extension.desktop`、在 `~/.local/bin/` 创建命令 `easytier-with-extension`，并检查 libicu。也可以不安装，直接运行解压目录里的 `./EasyTierClient`。

`--prefix DIR` 的 `DIR` 是最终的安装目录（例如 `/opt/easytier-with-extension`），不是它的上级目录：安装前会清空该目录，所以脚本只接受不存在的目录、空目录或本程序以前的安装，并拒绝系统目录、家目录和含 `| & \ " $ %` 等字符的路径。`--system` 安装的程序文件属于 root、其他用户不可改写。

安全提示：当前用户安装（默认）时程序文件属于当前用户，授权后以 root 运行的特权助手与核心都来自该目录，当前用户身份下运行的其他程序可以改写它们。多用户或安全要求高的机器请使用 `sudo ./install.sh --system`。

卸载：`./uninstall.sh`（系统安装用 `sudo ./uninstall.sh --system`）；用户数据默认保留，加 `--purge` 一并删除。

### macOS

1. 下载与芯片对应的 `EasyTier-with-Extension-osx-x64-v<版本>.zip` 或 `...-osx-arm64-v<版本>.zip`，用 Finder 双击或 `unzip` 解压（它们会保留可执行权限）。
2. 把 `EasyTier with Extension.app` 拖到“应用程序”。
3. 首次打开如果被 Gatekeeper 拦截（程序没有 Apple 公证）：在 Finder 里右键 → “打开” → 再点“打开”；或在终端执行：

   ```bash
   xattr -dr com.apple.quarantine "/Applications/EasyTier with Extension.app"
   ```

   macOS 15 及以后若右键打开也不行：先双击一次，再到“系统设置 → 隐私与安全性”最下方点“仍要打开”。

## 3. 提权：为什么、怎么选

EasyTier 要创建 TUN 虚拟网卡，需要管理员权限。Linux / macOS 的客户端**界面以普通用户运行**，只有核心进程需要提权。

**授权在启动客户端时就会询问**（而不是等到第一次连接网络）。客户端还提供“免重复授权”选项（默认开启）：授权一次，以后启动不再询问。如果你拒绝授权，客户端照常可用，等到启动网络时会再询问一次。

| 情况 | 行为 |
| --- | --- |
| 已用 root 运行客户端 | 直接启动核心 |
| Linux：`core/easytier-core` 带有 `cap_net_admin` 文件能力 | 直接启动核心，无任何弹窗 |
| Linux：免重复授权开启，核心还没有文件能力 | 启动时弹一次 `pkexec` 授权窗口，对核心执行 `setcap`（见下），之后不再询问 |
| macOS：免重复授权开启 | 启动时弹一次管理员密码窗口，安装**常驻特权助手**（见下），之后不再询问 |
| 其他情况（关闭了免重复授权、缺少 setcap / pkexec、nosuid 挂载等） | 每次运行启动时提权一次：Linux 通过 `pkexec`（需要 polkit），macOS 通过 `osascript` 弹出管理员密码窗口。同一个可执行文件以 `--core-helper` 参数作为特权助手运行，负责启动 / 停止核心并转发日志 |

特权助手通过数据目录 `run/` 下的 Unix Domain Socket（权限 0700 目录，令牌鉴权）与界面通信；界面退出或断开时助手会结束全部核心并退出。`easytier-cli` 的状态查询和配置校验不需要特权，由界面直接执行。

### Linux：一次性 setcap（免重复授权）

免重复授权开启时，客户端在核心缺少文件能力的情况下，会通过 `pkexec` 执行一次：

```bash
pkexec /usr/sbin/setcap cap_net_admin,cap_net_raw+ep <安装目录>/core/easytier-core
```

含义：`cap_net_admin` 允许管理网络接口（创建 TUN 网卡、设置地址与路由），`cap_net_raw` 允许使用原始套接字。成功后核心直接以普通用户启动，之后的运行不再弹窗。注意：

- **更新客户端会替换核心文件，文件能力随之丢失**，更新后第一次启动会再询问一次。
- 能力是加在核心文件上的：本机任何能执行该文件的用户都可以用它创建网卡。
- 以下情况不会执行 setcap，自动改用特权助手：找不到 `setcap`（`libcap2-bin` / `libcap`）或 `pkexec`（polkit）；核心所在的文件系统以 **nosuid** 挂载（文件能力在该挂载点上被内核忽略，可把程序装到普通磁盘位置）；核心是符号链接；授权被取消。
- 撤销：在设置里关闭免重复授权并点撤销，或手动执行 `sudo setcap -r <安装目录>/core/easytier-core`。
- 也可以自己执行 `sudo setcap cap_net_admin,cap_net_raw+ep <安装目录>/core/easytier-core`，或用 `./install.sh --setcap`。

没有 polkit 的最小化系统请使用 setcap，或直接用 `sudo ./EasyTierClient` 运行（不推荐长期这样）。可用环境变量 `EASYTIER_EXT_CORE_MODE=local|helper` 强制指定“直接启动 / 经助手启动”（它优先于以上所有自动选择，也会跳过启动时的授权安装）。

### macOS：常驻特权助手（LaunchDaemon）

免重复授权开启时，客户端启动时弹一次管理员密码窗口，完成以下安装：

- 把程序目录（`EasyTier with Extension.app/Contents/MacOS`，含 `EasyTierClient` 与 `core/`）复制到 `/Library/PrivilegedHelperTools/com.easytier-ext.corehelper/`，属主 root:wheel、普通用户不可写，并删除其中所有符号链接；
- 写入 `/Library/LaunchDaemons/com.easytier-ext.corehelper.plist`（开机自启、异常退出自动重启）并用 `launchctl bootstrap` 加载。

常驻助手以 root 运行，**只执行上面那份 root 专属副本里的核心**，在 `/var/run/com.easytier-ext.corehelper/<uid>.sock` 监听，只接受你的账户（以及 root）的连接，请求校验与一次性助手相同；客户端断开时会结束该连接启动的全部核心。以后每次启动客户端只连接这个 socket，不再询问密码。

- **客户端更新后**，版本号与常驻助手不一致，启动时会自动重装一次（再询问一次密码）。
- 安全提示：任何以你的账户运行的程序都可以请求这个助手以 root 启动核心（与一次性授权后的特权助手同级的信任范围）。不接受这一点请关闭免重复授权。
- 需要从 `.app` 包里的 `EasyTierClient` 运行才能安装；用 `dotnet` 直接运行或开发构建时会自动退回一次性助手。
- 关闭开关**不会**静默卸载（卸载本身需要管理员授权）。在设置里点“撤销 / 卸载常驻助手”，或在终端手动执行：

```bash
sudo launchctl bootout system/com.easytier-ext.corehelper
sudo rm -f /Library/LaunchDaemons/com.easytier-ext.corehelper.plist
sudo rm -rf /Library/PrivilegedHelperTools/com.easytier-ext.corehelper /var/run/com.easytier-ext.corehelper
sudo rm -f /var/log/com.easytier-ext.corehelper.log
```

  （较旧的 macOS 没有 `bootout` 时用 `sudo launchctl unload -w /Library/LaunchDaemons/com.easytier-ext.corehelper.plist`。）常驻助手的日志在 `/var/log/com.easytier-ext.corehelper.log`。

## 4. 网卡名与数据目录

- TUN 网卡名：Linux 默认 `easytier_ext`（多个网络时追加序号，总长度不超过 15 字节）；macOS 由系统分配 `utunN`，客户端不传 `--dev-name`。
- 数据目录：Linux `$XDG_CONFIG_HOME`（缺省 `~/.config`）`/Easytier_With_Extension/`；macOS `~/Library/Application Support/Easytier_With_Extension/`。其中 `config/` 为配置，`plugins/` 为已安装插件，`plugins_data/<插件id>/` 为插件数据，`run/` 为特权助手的 socket 与令牌。
- 开机自启：Linux 写入 `~/.config/autostart/easytier-with-extension.desktop`；macOS 写入 `~/Library/LaunchAgents/com.easytier.withextension.autostart.plist`。

## 5. macOS 权限

在“系统设置 → 隐私与安全性”中为 **EasyTier with Extension** 授予（授予后通常需要重启客户端）：

| 权限 | 用途 |
| --- | --- |
| 屏幕录制 | 屏幕共享采集画面 |
| 辅助功能 | 屏幕共享远程协助、共享鼠标注入键鼠 |
| 输入监控 | 共享鼠标监听本机键盘鼠标 |
| 麦克风 | 屏幕共享经 BlackHole 等虚拟声卡采集系统声音（第一次共享声音时系统会询问） |

插件进程由主程序启动；如果权限列表里出现插件自己的可执行文件（`ScreenShare`、`MouseShare`），也一并勾选。

**更新客户端后需要重新授权**：本程序只有 ad-hoc 签名，系统按程序文件的指纹记录上述授权。更新（包括客户端内的自动更新）替换程序文件后，系统设置里的开关虽然仍显示为打开，授权却已失效——共享鼠标无法控制其他电脑、屏幕共享提示未授权或黑屏。此时请在对应的列表（辅助功能、输入监控、屏幕录制、麦克风）中选中 **EasyTier with Extension**，点“−”移除，再点“+”重新添加并打开开关，然后重启客户端（只关闭再打开开关可能无效）。

## 6. 运行时依赖

### ffmpeg（屏幕共享）

屏幕采集、编码、解码与声音采集经系统安装的 `ffmpeg` 命令行实现，缺失时插件界面会提示安装方法。

- Debian / Ubuntu：`sudo apt install ffmpeg`；Fedora：先启用 RPM Fusion 再 `sudo dnf install ffmpeg`；Arch：`sudo pacman -S ffmpeg`
- macOS：`brew install ffmpeg`。Homebrew 的 `/opt/homebrew/bin`、`/usr/local/bin` 会被自动查找（GUI 程序不继承终端的 PATH）。
- 安装在其他位置时，设置环境变量 `EASYTIER_FFMPEG=<ffmpeg 完整路径>`。

### H.265 硬件编解码（屏幕共享）

屏幕共享 2.0 **只用 H.265 硬件编解码**：共享需要显卡的 H.265 硬件编码器，观看需要 H.265 硬件解码，不会退回软件编码。只装了 ffmpeg 还不够，虚拟机、远程桌面会话或没装显卡驱动的机器通常无法共享或观看。插件设置页的“本机能力”分别显示能否共享（硬件编码）、能否观看（硬件解码）及原因；装好驱动后重新进入插件页面即可重新检测。

- **Linux**：ffmpeg 使用 `hevc_vaapi`（Intel / AMD）、`hevc_nvenc`（NVIDIA）或 `hevc_qsv` 编码，VAAPI 或 CUDA（NVDEC）解码。
  - Intel：`sudo apt install intel-media-va-driver libva2`（较老的显卡用 `i965-va-driver`）；AMD：`sudo apt install mesa-va-drivers`；Fedora 从 RPM Fusion 安装 `intel-media-driver` 或 `mesa-va-drivers-freeworld`。
  - NVIDIA：安装官方专有驱动，并使用带 NVENC / CUDA 支持的 ffmpeg。
  - VA-API 需要当前用户能访问 `/dev/dri/renderD*`（`ls -l /dev/dri` 查看设备所属的组，通常是 `render` 或 `video`；把用户加入该组：`sudo usermod -aG <组名> $USER`，重新登录后生效）。
  - 可用 `vainfo`（`sudo apt install vainfo`）查看显卡是否列出 `VAProfileHEVCMain` 的编码（`VAEntrypointEncSlice`）与解码（`VAEntrypointVLD`）。
- **macOS**：ffmpeg 使用 VideoToolbox（`hevc_videotoolbox`）；Apple 芯片与 2017 年后的大部分 Intel Mac 支持。
- Windows 的要求（显卡驱动、Microsoft Store 的“HEVC 视频扩展”）见 [屏幕共享插件说明](../plugins/ScreenShare/README.md)。

### 剪贴板（剪贴板共享）

- Linux X11：`sudo apt install xclip`（文字与图片）；只有 `xsel` 时仅支持文字。
- Linux Wayland：`sudo apt install wl-clipboard`（`wl-copy` / `wl-paste`）。某些桌面（如 GNOME）不支持 wlr 数据控制协议，会自动改用 `xclip` / `xsel` 经 XWayland 访问；都没有时只能写入不能监听。
- macOS：使用系统 NSPasteboard，无需安装。

### X11 系统库（共享鼠标、屏幕共享的远端光标与远程协助）

需要 X11（Xorg）会话。多数桌面发行版已自带下列库，最小化安装或精简的 X11 环境可能缺少：

- 共享鼠标：`libX11`、`libXtst`（XTest 注入键鼠）、`libXi`、`libXfixes`、`libXrandr`。Debian / Ubuntu：`sudo apt install libx11-6 libxtst6 libxi6 libxfixes3 libxrandr2`；Fedora：`sudo dnf install libX11 libXtst libXi libXfixes libXrandr`。
- 屏幕共享：被远控需要 `libXtst`，观众看到共享端的光标需要 `libXfixes`。

缺少时共享鼠标插件页面顶部的“系统支持”会说明原因。

## 7. Wayland 说明

Wayland 会话出于安全设计，不允许普通程序全局采集屏幕和注入键鼠。在 Wayland 下：

- 屏幕共享的采集、共享鼠标、远程协助会受限或不可用，插件会检测会话类型并给出提示；
- 建议登录界面选择 “Xorg / X11” 会话，或使用支持的桌面组件（部分桌面提供 PipeWire 屏幕录制授权）；
- 对端测速、剪贴板共享（见上节）不受影响。

## 8. 系统托盘（Linux）

托盘依赖会话 D-Bus 上的 StatusNotifierWatcher：KDE、XFCE 开箱即用；GNOME 需要安装 AppIndicator / KStatusNotifierItem 扩展。检测不到托盘时，关闭主窗口会直接退出程序（而不是隐藏到托盘后找不回来），开机自启时也会显示主窗口。每次关闭主窗口时都会在后台重新检测：面板在运行中崩溃或关闭了托盘扩展，关闭窗口会直接退出；面板晚于本程序启动，之后关闭窗口仍会隐藏到托盘。

## 9. 常见问题

| 现象 | 处理 |
| --- | --- |
| Linux 启动即报 ICU 相关错误 | 安装 libicu（见第 1 节） |
| 启动时没有出现授权窗口 / 提示未找到 pkexec | 安装 polkit 与一个授权代理（如 `policykit-1`、`polkit-gnome`），或对核心执行 setcap（第 3 节） |
| 每次启动都在询问管理员密码 | 确认已开启免重复授权；Linux 上检查 setcap / nosuid（第 3 节），更新客户端后会再询问一次；macOS 上用 `sudo launchctl print system/com.easytier-ext.corehelper` 检查常驻助手，或查看 `/var/log/com.easytier-ext.corehelper.log` |
| macOS 提示“已损坏，无法打开” | 去除隔离标记：`xattr -dr com.apple.quarantine "<.app 路径>"` |
| macOS 解压后双击没反应 | 解压工具丢失了可执行权限：`chmod +x "<.app>/Contents/MacOS/EasyTierClient" "<.app>/Contents/MacOS/core/"*`，或改用 Finder / `unzip` 解压 |
| 屏幕共享提示找不到 ffmpeg | 安装 ffmpeg（第 6 节）；macOS 若装在非常规位置设置 `EASYTIER_FFMPEG` |
| 屏幕共享“本机能力”显示无法共享 / 无法观看（Linux） | 只用 H.265 硬件编解码：安装显卡的 VA-API 驱动（Intel / AMD）或 NVIDIA 驱动与带 NVENC / CUDA 的 ffmpeg，确认能访问 `/dev/dri/renderD*`，用 `vainfo` 检查是否支持 HEVC；虚拟机里通常没有硬件编解码（第 6 节） |
| 屏幕共享无法观看（Windows） | 在 Microsoft Store 安装“HEVC 视频扩展”，并更新显卡驱动 |
| 共享鼠标不可用（Linux 最小化 X11 环境） | 安装 `libX11`、`libXtst`、`libXi`、`libXfixes`、`libXrandr`（第 6 节） |
| 屏幕共享黑屏（macOS） | 授予“屏幕录制”权限后重启客户端 |
| 共享鼠标 / 远程协助不动（macOS） | 授予“辅助功能”与“输入监控”后重启客户端 |
| 更新后权限失效（macOS）：系统设置里开关是打开的，插件仍提示未授权 | 在对应列表中选中本程序点“−”移除，再重新添加并打开开关，然后重启客户端（见第 5 节） |
| 共享系统声音没有声音（macOS） | 确认已安装 BlackHole 并把系统输出设为它；在“系统设置 → 隐私与安全性 → 麦克风”中允许本程序 |
| 网络显示已连接但没有虚拟 IP | 查看页面底部“核心运行日志”；通常是核心没有拿到 TUN 权限，请确认已通过授权窗口或 setcap |
| 更新后 setcap 失效（Linux） | 更新会替换 `easytier-core`，重新执行 `sudo setcap cap_net_admin,cap_net_raw+ep <核心路径>` |

## 10. 获取帮助 / 反馈

请在 GitHub 仓库提交 Issue，并附上：系统与版本、显示会话类型（`echo $XDG_SESSION_TYPE`）、页面底部核心日志、插件界面的错误提示。
