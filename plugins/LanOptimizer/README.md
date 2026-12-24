# 联机优化 (LanOptimizer)

基于 EasyTier 虚拟局域网的 **Windows 专属**一键联机网络优化插件。

## 主要功能

1. **双绑定与四级跃点（Interface Metric）顺延优化**
   - 拆分为「**联机虚拟网卡**」与「**首选物理网卡**」两层绑定（默认自动识别在线 EasyTier 虚拟网卡与有线以太网）。
   - 四级跃点阶梯：选中的联机虚拟网卡（默认 `1`）→ 首选物理网卡（默认 `50`）→ 其他备用物理网卡如 Wi-Fi（默认 `100`）→ 未选中的其他 EasyTier 及普通虚拟网卡（默认 `200`）→ Clash/VMware 等冲突虚拟网卡（默认 `300`）。杜绝多条 EasyTier 网卡同时低跃点以及 Wi-Fi/有线抢出口。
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
   - 关闭联机虚拟网卡与首选物理网卡的 Nagle 算法（`TcpAckFrequency = 1`、`TCPNoDelay = 1`）。
   - 关闭 Windows 多媒体网络节流（`NetworkThrottlingIndex = 0xFFFFFFFF`）。
