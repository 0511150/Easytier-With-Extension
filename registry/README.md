# EasyTier with Extension 插件源

## 如何使用

- **官方插件源**（客户端内置，无需手动添加）：
  ```text
  https://0511150.github.io/Easytier_Extension_v2_Registry/registry.json
  ```
- **添加第三方源**：客户端 **插件中心 → ⚙ 来源管理 → + 添加来源**，粘贴其 `registry.json` 地址。
- **自建插件源**：Fork 或使用 [`Easytier_Extension_v2_Registry`](https://github.com/0511150/Easytier_Extension_v2_Registry) 模板，开启 GitHub Pages（`Source: GitHub Actions`），修改 `registry.config.json` 与 `plugins/*.json` 后推送 `main`。

## 功能

- **零服务器架构**：GitHub Actions 构建 + Releases 托管插件包 + Pages 发布 `registry.json`（schema v3，全六平台）。
- **依赖自动打包**：构建时自动将 macOS/Linux FFmpeg、剪贴板工具与 X11 客户端库打入对应插件包。
- **校验与回退**：自动校验 `manifest.json`、生成 SHA256，并保留最多 10 个历史版本供客户端一键回退。
