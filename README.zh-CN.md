# EasyTier with Extension

<p align="left">
  <a href="README.md"><img src="https://img.shields.io/badge/Language-English-2B2B33?style=for-the-badge" alt="English" /></a>
  <a href="README.zh-CN.md"><img src="https://img.shields.io/badge/语言-简体中文-7C5CFF?style=for-the-badge" alt="简体中文" /></a>
  <a href="https://0511150.github.io/Easytier-With-Extension/"><img src="https://img.shields.io/badge/在线_UI_体验-Live_Demo-22C55E?style=for-the-badge" alt="在线 UI 动态体验" /></a>
</p>

> **语言 / Language**: [**English**](README.md) | **简体中文** · [**在线 UI 动态体验**](https://0511150.github.io/Easytier-With-Extension/)

跨平台 **EasyTier** 图形客户端（Windows / Linux / macOS），内置插件生态。

## 如何使用

1. **下载运行**（[GitHub Releases](https://github.com/0511150/Easytier-With-Extension/releases)）：
   - **Windows**：解压后双击 `EasyTier.exe`（首次请求管理员权限，之后免 UAC）。
   - **Linux**：解压后运行 `./install.sh`，从应用菜单启动。
   - **macOS**：拖入“应用程序”，首次右键选择“打开”。
2. **连接网络**：进入 **设置** → 新建网络 → 填名称、密钥与节点地址 → 打开开关。
3. **安装插件**：进入 **插件中心**，一键安装与更新（无需手动装依赖）。

## 功能

### 主程序界面
- **网络概览**：多网络卡片独立开关、拖拽排序、在线设备列表与实时日志。
- **设置**：普通设置（名称、密钥、节点、DHCP/静态 IP）、高级设置 / TOML 编辑、客户端设置（中英切换、EasyTier 核心版本管理、开机自启）与运行日志，支持“完全信任该网络”。
- **版本历史**位于客户端设置的「启动与授权」下方。可查看当前版本和最近 10 次更新前的主程序版本，展开查看当时已安装的插件版本。一键更新多个插件只记一次。记录从首次使用此功能的版本开始，仅保存在本机。
- **日常体验**：系统托盘、开机自启、不断网在线更新、EasyTier 核心版本切换、插件独立窗口、侧栏显眼中英切换。
- **插件中心**：官方/第三方商店、搜索筛选、一键更新、历史版本回退、本地 `.zip` 导入与镜像加速。

### 官方插件（商店安装，全平台）

| 插件 | 说明 | 网络要求 |
| --- | --- | --- |
| [屏幕共享](plugins/ScreenShare/README.md) | 低延迟多人看屏、声音同步、远程键鼠控制 | 公用网络 |
| [文件分享](plugins/FileShare/README.md) | 指定设备或全网分享文件，断点续传 | 公用网络 |
| [对端测速](plugins/PeerSpeedTest/README.md) | 延迟、抖动与上下行带宽实时曲线 | 公用网络 |
| [剪贴板共享](plugins/ClipboardShare/README.md) | 跨设备实时同步文字/图片，点击历史卡片即复制 | 专用网络 |
| [共享鼠标](plugins/MouseShare/README.md) | 一套键鼠跨多屏控制，移过边缘自动切换 | 专用网络 |
| [MCP 共享](plugins/McpShare/README.md) | 统一管理 AI 客户端 MCP，跨设备共享 MCP/CLI/终端 | 专用网络 |
| [服务器管理](plugins/RemoteEasyTier/README.md) | SSH 管理 Linux 服务器上的 EasyTier | 无需网络 |

> “专用网络”插件需在 **设置 → 普通设置** 中勾选 **完全信任该网络**。

## 运行说明

- **插件依赖已内置**：FFmpeg（macOS/Linux）、剪贴板工具与 X11 客户端库均随插件包分发，装完即用。
- **Windows 屏幕共享**：使用系统硬件编解码，缺 HEVC 时自动切换 H.264。
- **Linux**：推荐 X11（Wayland 下屏幕共享/共享鼠标受限）；显卡硬编解码需对应 VA-API/NVENC 驱动。
- **macOS**：首次使用屏幕共享或共享鼠标时，按提示授予“屏幕录制 / 辅助功能 / 输入监控”权限即可。
