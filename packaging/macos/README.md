# EasyTier with Extension - macOS 安装与首次运行

适用于 macOS 12（Monterey）及以上，Apple 芯片（`osx-arm64`）与 Intel（`osx-x64`）各有一个安装包：

- `EasyTier-with-Extension-osx-arm64-v<版本>.zip`
- `EasyTier-with-Extension-osx-x64-v<版本>.zip`

下载与自己电脑架构一致的包（“关于本机”里芯片显示 Apple M 系列选 arm64，显示 Intel 选 x64），解压得到 `EasyTier with Extension.app`，拖到“应用程序”文件夹即可。

> 解压请使用 Finder 双击或 `unzip` / `ditto -x -k`，它们会保留可执行权限。第三方解压工具若丢失权限，程序会无法启动，可在终端执行：
> `chmod +x "/Applications/EasyTier with Extension.app/Contents/MacOS/EasyTierClient" "/Applications/EasyTier with Extension.app/Contents/MacOS/core/"*`

## 首次打开被 Gatekeeper 拦截

本程序没有 Apple 开发者证书签名与公证（仅有 ad-hoc 签名），从浏览器下载后首次打开会提示“无法打开，因为无法验证开发者”或“已损坏”。任选一种方式放行：

1. **右键打开**：在 Finder 中右键点击 `EasyTier with Extension.app` → “打开” → 在弹窗里再点“打开”。只需做一次。
   macOS 15（Sequoia）及以后：先双击一次，到“系统设置 → 隐私与安全性”最下方点击“仍要打开”。
2. **命令行去除隔离标记**（推荐，一劳永逸）：

   ```bash
   xattr -dr com.apple.quarantine "/Applications/EasyTier with Extension.app"
   ```

## 需要授予的权限

| 权限 | 用途 | 位置 |
| --- | --- | --- |
| 管理员密码（首次连接网络时） | 创建虚拟网卡（utun）需要 root；客户端通过 `osascript` 弹出系统授权窗口启动特权助手，之后本次运行内不再询问 | 系统弹窗 |
| 屏幕录制 | 屏幕共享插件采集屏幕画面 | 系统设置 → 隐私与安全性 → 屏幕录制 |
| 辅助功能 | 屏幕共享的远程协助、共享鼠标注入键鼠 | 系统设置 → 隐私与安全性 → 辅助功能 |
| 输入监控 | 共享鼠标监听本机键盘鼠标 | 系统设置 → 隐私与安全性 → 输入监控 |
| 麦克风 | 屏幕共享经 BlackHole 等虚拟声卡采集系统声音（第一次共享声音时询问） | 系统设置 → 隐私与安全性 → 麦克风 |

授权时请勾选 **EasyTier with Extension**（插件进程由主程序启动，权限记在主程序名下；若列表里出现插件自己的可执行文件，如 `ScreenShare`、`MouseShare`，也需要一并勾选）。授予屏幕录制、辅助功能、输入监控后通常需要**重启客户端**才会生效。

**更新客户端后需要重新授权**：由于只有 ad-hoc 签名，系统按程序文件的指纹记录授权，更新替换程序后旧授权失效，但系统设置里的开关仍显示为打开。遇到共享鼠标无法控制其他电脑、屏幕共享提示未授权或黑屏时，请在上表各列表中选中 **EasyTier with Extension** 点“−”移除，再点“+”重新添加并打开开关，然后重启客户端。

## 运行时依赖

- **屏幕共享**需要 `ffmpeg`：`brew install ffmpeg`（Homebrew 位于 `/opt/homebrew/bin` 或 `/usr/local/bin`，客户端会自动查找这两个目录）。
- 剪贴板共享使用系统自带的 NSPasteboard，无需额外安装。

## 数据目录与卸载

- 配置、插件与日志位于 `~/Library/Application Support/Easytier_With_Extension/`。
- 卸载：把 `EasyTier with Extension.app` 拖进废纸篓；如需彻底清理，再删除上面的数据目录与 `~/Library/LaunchAgents/com.easytier.withextension.autostart.plist`（开机自启项）。

## 开发者：自行组装 .app

打包脚本 `scripts/build-dist.ps1` 通过 `tools/DistPackager` 的 `macapp` 子命令把发布目录组装为 `.app`（`Contents/MacOS/` 放主程序与 `core/`，`Contents/Info.plist` 声明 `CFBundleExecutable=EasyTierClient`、`LSMinimumSystemVersion=12.0`）。若在本目录放置 `AppIcon.icns`，打包时会被复制到 `Contents/Resources/` 并写入 `CFBundleIconFile`。
