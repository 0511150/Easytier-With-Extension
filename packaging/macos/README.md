# macOS 使用说明

## 如何使用

1. 从 [GitHub Releases](https://github.com/0511150/Easytier-With-Extension/releases) 下载 `osx-arm64`（Apple 芯片）或 `osx-x64`（Intel）。
2. 解压后将 **EasyTier with Extension.app** 拖入“应用程序”。
3. 首次打开时右键选择 **打开**（如仍被 Gatekeeper 拦截，在终端执行）：
   ```bash
   xattr -dr com.apple.quarantine "/Applications/EasyTier with Extension.app"
   ```
4. 首次启动网络按提示输入管理员密码以启动特权助手。

## 功能与权限说明

- 支持多网络管理、核心切换、不断网在线更新与全部官方插件。
- **屏幕共享 / 共享鼠标**：首次使用时按弹窗提示在“系统设置 → 隐私与安全性”授予 **屏幕录制 / 辅助功能 / 输入监控** 权限即可，无需手动安装 FFmpeg。
