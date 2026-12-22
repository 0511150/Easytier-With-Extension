# 联机优化 (LanOptimizer)

基于 EasyTier 虚拟局域网的 **Windows 专属**一键联机网络优化插件。

## 主要功能

1. **网卡跃点（Interface Metric）自动优化**
   - 自动识别并标注在线的 EasyTier 虚拟网卡（也支持手动指定任意主网卡）。
   - 将主网卡跃点调低（默认 `1`），将其他网卡及冲突虚拟网卡跃点调高（默认 `200` / `300`），让游戏局域网广播优先走 EasyTier 虚拟网卡，且不影响正常上网。
   - 支持 **EasyTier 网卡重建后自动守护跃点**，以及 **快照记录与一键还原**（可选退出插件时自动还原）。
2. **专用网络与网络发现修复（Windows）**
   - 一键将 EasyTier 虚拟网卡从“公用网络”切换为“专用网络 (Private)”。
   - 启动并检查 `FDResPub`、`fdPHost`、`SSDPSRV`、`upnphost` 服务，放行“网络发现”防火墙规则组与 ICMPv4 (Ping)。
3. **广播与组播路由修正**
   - 修正 `255.255.255.255/32` 全局广播和 `224.0.0.0/4` 组播路由，确保 Minecraft LAN 等游戏房间发现走主网卡。
4. **冲突虚拟网卡检测**
   - 自动识别活跃的 Clash/Mihomo TUN、WireGuard/VPN、VMware、VirtualBox、Hyper-V、WSL、ZeroTier 等虚拟网卡并提示处理。
5. **游戏防火墙一键放行（Windows）**
   - 通过文件选择器选中游戏 `.exe`，一键添加入站/出站放行规则并在插件内统一管理与移除。
6. **低延迟网络栈调优（Windows，可选可还原）**
   - 关闭主网卡 Nagle 算法（`TcpAckFrequency = 1`、`TCPNoDelay = 1`）。
   - 关闭 Windows 多媒体网络节流（`NetworkThrottlingIndex = 0xFFFFFFFF`）。
7. **EasyTier 联机链路体检**
   - 汇总展示队友直连（P2P）/ 中转（Relay）状态、延迟、丢包率与 NAT 类型。
