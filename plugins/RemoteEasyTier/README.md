# 远程 EasyTier 插件 (`remote-easytier`)

通过 SSH 管理 Linux 服务器上的 EasyTier：安装 / 更新核心，用与主程序“网络配置”相同的表单编辑配置，启动、停止、开机自启，查看运行状态与日志。

## 要求

- 本机：Windows（x64 / ARM64）/ Linux / macOS，主程序 2.0.6 及以上；完整配置界面需要支持 `network_config` 的新版主程序，旧版降级为 TOML 文本编辑。
- 服务器：使用 systemd 的 Linux（x86_64、aarch64、armv7、arm、mips、mipsel、ppc64le），SSH 用户为 root 或有 sudo 权限。服务器不需要 curl、unzip，也不需要能访问 GitHub。

## 使用

1. 点 **+** 添加服务器：主机、端口、用户名，密码或私钥（可带口令）。私钥登录且 sudo 需要密码时另填 **sudo 密码**。**测试连接** 显示系统、已装核心与权限。
2. 选中服务器后打开页面即自动连接。首次连接记住主机指纹（SHA256），之后指纹改变会拒绝连接，确认无误可点 **信任新指纹**。
3. 状态行：运行状态、核心版本、虚拟 IP 与节点数；按钮 **安装 / 更新核心**、**启动 / 停止 / 重启**、**开机自启**。
4. 下面的配置卡片与主程序相同。**保存配置** 只写入文件，**保存并重启 / 保存并启动** 写入后重启服务；写入前由服务器上的核心检查配置，不通过不会覆盖原文件。**运行日志** 为 `journalctl` 最近 300 行。

## 服务器上的布局（与官方 install.sh 相同）

| 内容 | 位置 |
| --- | --- |
| 核心 | `/opt/easytier/easytier-core`、`easytier-cli`（链接到 `/usr/sbin`） |
| 配置 | `/opt/easytier/config/<配置名>.conf`（0600，默认配置名 `default`） |
| 服务 | systemd 模板 `easytier@.service`，实例 `easytier@<配置名>` |

- 安装 / 更新：本机按服务器架构从 GitHub 下载官方发布包（失败时经 `ghfast.top` 代理，缓存在插件数据目录 `downloads/`），解压后经 SSH 上传；替换核心后重启正在运行的 `easytier@*` 服务。已存在的 `easytier@.service` 不会被覆盖。
- 服务器上还没有配置时显示一份初始配置（监听与官方脚本相同：TCP / UDP 11010、WG / WS 11011、WSS 11012；RPC 固定 `127.0.0.1:15888` 供状态查询），保存或首次安装时创建。
- 一台服务器可以添加多次、填不同的配置名，分别管理多个网络。

## 安全

- 密码、私钥口令与 sudo 密码保存在插件数据目录 `servers.json`：Windows 用 DPAPI（当前用户）加密，Linux / macOS 文件权限 0600。
- sudo 密码经命令的标准输入传给 `sudo -S`，不出现在命令行中；上传的临时文件为 0600，安装后删除。
