// Pure client-side reactive store + live GitHub API / Registry integration
(function () {
  const STORAGE_KEY = 'et_ext_demo_v312';

  const DEFAULT_REGISTRY = [
    {
      id: 'clipboard-share',
      name: '剪贴板共享',
      menuTitle: '剪贴板共享 - 剪贴板',
      version: '2.0.17',
      category: '效率工具',
      icon: '📋',
      tags: ['专用网络'],
      description: '复制后立即同步到选择的组网设备（首次需对方同意），支持文字与图片；内存中的剪贴板历史按时间分色显示，掉线重连后自动合并，到时自动清除',
      platforms: ['win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64']
    },
    {
      id: 'file-share',
      name: '文件分享',
      menuTitle: '文件分享 - 文件',
      version: '2.0.13',
      category: '效率工具',
      icon: '📁',
      tags: ['公用网络'],
      description: '把本机文件挂到虚拟局域网上：只记录路径不复制，文件留在原处就一直在线；可分享给指定设备或所有人，支持断点续传与 SHA-256 校验',
      platforms: ['win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64']
    },
    {
      id: 'mcp-share',
      name: 'MCP 共享',
      menuTitle: 'MCP 共享 - MCP',
      version: '1.8.7',
      category: '效率工具',
      icon: '🧩',
      tags: ['专用网络'],
      description: '统一管理本机各 AI 应用（Antigravity、Claude Code、Codex、Kimi Code、OpenCode 等）的 MCP，与组网设备互用本机 MCP 与命令行工具，一键写入 AI 应用',
      platforms: ['win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64']
    },
    {
      id: 'mouse-share',
      name: '共享鼠标',
      menuTitle: '共享鼠标 - 屏幕排列',
      version: '2.1.4',
      category: '远程协作',
      icon: '🖱️',
      tags: ['专用网络'],
      description: '用一套键盘鼠标控制虚拟局域网内的多台电脑：拖动排列各台设备的显示器，光标移到相接的屏幕边缘即切换过去，支持按缩放或屏幕尺寸换算',
      platforms: ['win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64']
    },
    {
      id: 'peer-speedtest',
      name: '对端测速',
      menuTitle: '对端测速 - 测速',
      version: '2.0.11',
      category: '网络工具',
      icon: '⚡',
      tags: ['公用网络'],
      description: '经对方同意后测试 EasyTier 虚拟局域网内到其他节点的延迟、抖动与上下行带宽（各 15 秒，取最后 5 秒均值），实时速率曲线与可展开记录',
      platforms: ['win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64']
    },
    {
      id: 'remote-easytier',
      name: 'EasyTier 服务器管理',
      menuTitle: 'EasyTier 服务器管理 - 服务器',
      version: '1.0.10',
      category: '网络工具',
      icon: '🖥️',
      tags: ['无需内网'],
      description: '通过 SSH 管理 Linux 服务器上的 EasyTier：安装 / 更新核心，用与主程序相同的表单编辑网络配置，保存后重启服务（开机自启），查看状态与日志',
      platforms: ['win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64']
    },
    {
      id: 'screen-share',
      name: '屏幕共享',
      menuTitle: '屏幕共享 - 桌面共享',
      version: '2.0.33',
      category: '远程协作',
      icon: '🖥️',
      tags: ['公用网络'],
      description: '基于 EasyTier 虚拟局域网的低延迟多人屏幕共享插件，支持程序/屏幕缩略图选源、系统音频同步与远程键鼠协助',
      platforms: ['win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64']
    }
  ];

  function buildToml(net) {
    const lines = [
      `instance_name = "${net.networkName}"`,
      `hostname = "${net.hostname || ''}"`,
      net.dhcp ? `dhcp = true` : `ipv4 = "${net.staticIpv4 || '10.10.0.9/24'}"`,
      `listeners = ["tcp://0.0.0.0:${net.listenPort || 11010}", "udp://0.0.0.0:${net.listenPort || 11010}"]`,
      '',
      '[network_identity]',
      `network_name = "${net.networkName}"`,
      `network_secret = "${net.networkSecret}"`,
      ''
    ];
    for (const p of (net.peers || [])) {
      lines.push('[[peer]]', `uri = "${p}"`, '');
    }
    if (net.proxyCidrs && net.proxyCidrs.length) {
      for (const c of net.proxyCidrs) {
        lines.push('[[proxy_network]]', `cidr = "${c}"`, '');
      }
    }
    if (net.portForwards && net.portForwards.length) {
      for (const pf of net.portForwards) {
        lines.push('[[port_forward]]', `proto = "${pf.proto}"`, `bind_addr = "${pf.bind}"`, `dst_addr = "${pf.dst}"`, '');
      }
    }
    lines.push(
      '[flags]',
      `default_protocol = "${net.protocol === 'kcp' ? 'tcp' : net.protocol === 'quic' ? 'quic' : 'tcp'}"`,
      `enable_kcp_proxy = ${net.protocol === 'kcp'}`,
      `enable_quic_proxy = ${net.protocol === 'quic'}`,
      `enable_udp_fec = ${!!net.fec}`,
      `enable_udp_fec_kcp = ${!!net.fec && net.protocol === 'kcp'}`,
      `enable_udp_fec_quic = ${!!net.fec && net.protocol === 'quic'}`,
      `use_smoltcp = ${!!net.gameCompat}`,
      `bind_device = ${!!net.gameCompat}`,
      `enable_encryption = ${net.enableEncryption !== false}`,
      `disable_ipv6 = ${!!net.disableIpv6}`,
      `latency_first = ${!!net.latencyFirst}`,
      `multi_thread = ${net.multiThread !== false}`,
      `private_mode = ${!!net.privateMode}`,
      `disable_relay_data = ${!!(net.flags && net.flags.disable_relay_data)}`,
      `prefer_peer_relay = ${!!(net.flags && net.flags.prefer_peer_relay)}`,
      `compression = "${net.compression || 'none'}"`
    );
    return lines.join('\n');
  }

  function createInitialState() {
    const now = Date.now();
    const net1 = {
      id: 'net-game-kcp',
      displayName: '游戏kcp承载线路',
      networkName: 'game-kcp-mesh',
      networkSecret: 'game-kcp-2026',
      hostname: 'My-Desktop',
      peerScheme: 'udp',
      peers: ['udp://game-relay.easytier.top:11010'],
      dhcp: false,
      staticIpv4: '10.11.0.9',
      protocol: 'kcp',
      fec: true,
      gameCompat: true,
      autoStart: true,
      running: true,
      listenPort: 11010,
      devName: 'et_game0',
      enableEncryption: true,
      disableIpv6: true,
      latencyFirst: true,
      multiThread: true,
      privateMode: false,
      compression: 'none',
      proxyCidrs: [],
      portForwards: [
        { proto: 'udp', bind: '0.0.0.0:25565', dst: '10.11.0.2:25565' }
      ],
      acls: [],
      logs: [
        '[14:10:02] INFO  easytier_core: starting instance "game-kcp-mesh" (v2.3.1)',
        '[14:10:02] INFO  tun: created virtual interface et_game0 -> 10.11.0.9/24',
        '[14:10:03] INFO  kcp_proxy: KCP proxy enabled with smoltcp + bind_device (联机兼容)',
        '[14:10:04] INFO  hole_punch: P2P direct tunnel established with Game-Server-MC (10.11.0.2, 8.2 ms)',
        '[14:10:05] INFO  hole_punch: P2P direct tunnel established with Teammate-Rig (10.11.0.3, 14.6 ms)'
      ]
    };
    net1.toml = buildToml(net1);

    const net2 = {
      id: 'net-stream-quic',
      displayName: '大流quic承载线路',
      networkName: 'stream-quic-mesh',
      networkSecret: 'quic-stream-8848',
      hostname: 'My-Desktop',
      peerScheme: 'tcp',
      peers: ['tcp://backbone.easytier.top:11010'],
      dhcp: false,
      staticIpv4: '10.12.0.9',
      protocol: 'quic',
      gameCompat: false,
      autoStart: true,
      running: true,
      listenPort: 11011,
      devName: 'et_quic0',
      enableEncryption: true,
      disableIpv6: false,
      latencyFirst: false,
      multiThread: true,
      privateMode: false,
      compression: 'zstd',
      proxyCidrs: ['192.168.10.0/24'],
      portForwards: [],
      acls: [],
      logs: [
        '[14:11:10] INFO  easytier_core: starting instance "stream-quic-mesh" (v2.3.1)',
        '[14:11:11] INFO  quic_proxy: QUIC high-throughput proxy enabled (compression=zstd)',
        '[14:11:12] INFO  peer_mgr: connected to Media-NAS-4K (10.12.0.10) via P2P',
        '[14:11:13] INFO  peer_mgr: connected to Render-Node-01 (10.12.0.11) via P2P'
      ]
    };
    net2.toml = buildToml(net2);

    const net3 = {
      id: 'net-private',
      displayName: '私有网路',
      networkName: 'private-mesh',
      networkSecret: 'et-private-2026',
      hostname: 'My-Desktop',
      peerScheme: 'wss',
      peers: ['wss://private.easytier.top:443'],
      dhcp: false,
      staticIpv4: '10.10.0.9',
      protocol: 'default',
      gameCompat: true,
      autoStart: true,
      running: true,
      listenPort: 11012,
      devName: 'et_priv0',
      enableEncryption: true,
      disableIpv6: false,
      latencyFirst: true,
      multiThread: true,
      privateMode: true,
      compression: 'none',
      proxyCidrs: [],
      portForwards: [
        { proto: 'tcp', bind: '0.0.0.0:13389', dst: '10.10.0.2:3389' }
      ],
      acls: [
        { action: 'allow', proto: 'tcp', src: '10.10.0.0/24', dst: '10.10.0.9', ports: '65000-65020' },
        { action: 'allow', proto: 'icmp', src: '10.10.0.0/24', dst: '10.10.0.0/24', ports: '*' }
      ],
      logs: [
        '[14:12:01] INFO  easytier_core: starting instance "private-mesh" (private_mode=true)',
        '[14:12:02] INFO  tun: created virtual interface et_priv0 -> 10.10.0.9/24',
        '[14:12:03] INFO  hole_punch: P2P direct tunnel established with Home-Workstation (10.10.0.2)',
        '[14:12:04] INFO  hole_punch: P2P direct tunnel established with MacBook-Pro (10.10.0.3)'
      ]
    };
    net3.toml = buildToml(net3);

    return {
      appVersion: 'v3.1.0',
      latestReleaseVersion: 'v3.1.0',
      activeRoute: 'core:overview',
      fullscreen: false,
      globalSettings: {
        runOnStartup: true,
        persistentPrivilege: true
      },
      selectedNetworkId: 'net-game-kcp',
      networkConfigTab: '普通设置',
      peerFilterNetworkId: '__all__',
      networks: [net1, net2, net3],
      peers: [
        { networkId: 'net-game-kcp', networkName: '游戏kcp承载线路', hostname: 'My-Desktop (本机)', ipv4: '10.11.0.9', routeType: 'LOCAL', rtt: 0.2, loss: '0.0%', nat: 'FullCone', isSelf: true },
        { networkId: 'net-game-kcp', networkName: '游戏kcp承载线路', hostname: 'Game-Server-MC', ipv4: '10.11.0.2', routeType: 'P2P', rtt: 8.2, loss: '0.0%', nat: 'FullCone', isSelf: false },
        { networkId: 'net-game-kcp', networkName: '游戏kcp承载线路', hostname: 'Teammate-Rig', ipv4: '10.11.0.3', routeType: 'P2P', rtt: 14.6, loss: '0.0%', nat: 'PortRestricted', isSelf: false },
        { networkId: 'net-stream-quic', networkName: '大流quic承载线路', hostname: 'My-Desktop (本机)', ipv4: '10.12.0.9', routeType: 'LOCAL', rtt: 0.2, loss: '0.0%', nat: 'FullCone', isSelf: true },
        { networkId: 'net-stream-quic', networkName: '大流quic承载线路', hostname: 'Media-NAS-4K', ipv4: '10.12.0.10', routeType: 'P2P', rtt: 6.5, loss: '0.0%', nat: 'FullCone', isSelf: false },
        { networkId: 'net-stream-quic', networkName: '大流quic承载线路', hostname: 'Render-Node-01', ipv4: '10.12.0.11', routeType: 'RELAY', rtt: 28.4, loss: '0.1%', nat: 'Symmetric', isSelf: false },
        { networkId: 'net-private', networkName: '私有网路', hostname: 'My-Desktop (本机)', ipv4: '10.10.0.9', routeType: 'LOCAL', rtt: 0.1, loss: '0.0%', nat: 'FullCone', isSelf: true },
        { networkId: 'net-private', networkName: '私有网路', hostname: 'Home-Workstation', ipv4: '10.10.0.2', routeType: 'P2P', rtt: 11.4, loss: '0.0%', nat: 'FullCone', isSelf: false },
        { networkId: 'net-private', networkName: '私有网路', hostname: 'MacBook-Pro', ipv4: '10.10.0.3', routeType: 'P2P', rtt: 4.8, loss: '0.0%', nat: 'Restricted', isSelf: false },
        { networkId: 'net-private', networkName: '私有网路', hostname: 'Home-Ubuntu-Lab', ipv4: '10.10.0.5', routeType: 'RELAY', rtt: 36.2, loss: '0.2%', nat: 'Symmetric', isSelf: false }
      ],
      registry: JSON.parse(JSON.stringify(DEFAULT_REGISTRY)),
      registryLiveLoaded: false,
      marketTab: 'official',
      marketSearch: '',
      marketCategory: '__all__',
      thirdPartySources: [
        { name: '社区插件源（示例）', url: 'https://example.github.io/et-community-registry/registry.json', enabled: false }
      ],
      installedPlugins: {
        'clipboard-share': { enabled: true, version: '2.0.17' },
        'file-share': { enabled: true, version: '2.0.13' },
        'mcp-share': { enabled: true, version: '1.8.7' },
        'mouse-share': { enabled: true, version: '2.1.4' },
        'peer-speedtest': { enabled: true, version: '2.0.11' },
        'remote-easytier': { enabled: true, version: '1.0.10' },
        'screen-share': { enabled: true, version: '2.0.33' }
      },
      sidebarLayout: [
        { type: 'plugin', id: 'peer-speedtest' },
        { type: 'plugin', id: 'file-share' },
        { type: 'plugin', id: 'screen-share' },
        { type: 'folder', id: 'fld-private', name: 'Private', collapsed: false, items: ['clipboard-share', 'remote-easytier', 'mouse-share', 'mcp-share'] }
      ],

      // ---- Plugin States ----
      clipboard: {
        syncEnabled: true,
        syncImages: true,
        ttlMinutes: 60,
        pairedDevices: [
          { id: 'home-ws', name: 'Home-Workstation', ip: '10.10.0.2', online: true, paired: true },
          { id: 'macbook', name: 'MacBook-Pro', ip: '10.10.0.3', online: true, paired: true },
          { id: 'ubuntu', name: 'Home-Ubuntu-Lab', ip: '10.10.0.5', online: true, paired: false }
        ],
        history: [
          { id: 'c1', kind: 'text', text: 'easytier-cli peer --network-name game-kcp-mesh', source: 'My-Desktop', ts: now - 25 * 1000 },
          { id: 'c2', kind: 'text', text: 'http://10.10.0.2:65003/mcp — Antigravity 已连通私有网路 Full Shell Access', source: 'Home-Workstation', ts: now - 4 * 60 * 1000 },
          { id: 'c3', kind: 'image', label: '屏幕截图 1920×1080 (PNG · 248 KB)', source: 'MacBook-Pro', ts: now - 22 * 60 * 1000 },
          { id: 'c4', kind: 'text', text: 'dotnet test tests/EasyTierExt.Tests/EasyTierExt.Tests.csproj --filter McpShare', source: 'Home-Workstation', ts: now - 3 * 3600 * 1000 }
        ]
      },

      fileShare: {
        downloadDir: 'C:\\Users\\admin\\Downloads\\EasyTierShare',
        dropOpen: false,
        audience: 'all',
        selectedDevices: ['Home-Workstation', 'MacBook-Pro'],
        files: [
          { id: 's:1', dir: 'share', name: 'EasyTierExt-v3.1.0-win-x64.zip', size: '65.3 MB', audience: '所有人', sha256: 'a8f1…92c4', status: 'online' },
          { id: 'r:1', dir: 'recv', name: 'design-assets-2026.tar.zst', size: '142.8 MB', from: 'Media-NAS-4K (10.12.0.10)', status: 'ready', progress: 0 },
          { id: 'r:2', dir: 'recv', name: 'benchmark-report.pdf', size: '4.6 MB', from: 'Home-Workstation (10.10.0.2)', status: 'done', progress: 100 },
          { id: 'r:3', dir: 'recv', name: 'ubuntu-22.04-deps.deb', size: '28.1 MB', from: 'Home-Ubuntu-Lab (10.10.0.5)', status: 'partial', progress: 47 }
        ]
      },

      mcpShare: {
        tab: 'network',
        search: '',
        localServers: [
          { id: 'lm1', name: 'filesystem', kind: 'stdio', detail: 'npx -y @modelcontextprotocol/server-filesystem', tools: 11, published: true, apps: ['Antigravity', 'Claude Code'], status: 'ok' },
          { id: 'lm2', name: 'chrome-devtools', kind: 'http', detail: 'http://127.0.0.1:9222/mcp', tools: 19, published: false, apps: ['Antigravity'], status: 'ok' },
          { id: 'lm3', name: 'postgres-local', kind: 'stdio', detail: 'uvx mcp-server-postgres', tools: 6, published: true, apps: ['Claude Code', 'Codex'], status: 'ok' }
        ],
        networkServers: [
          { id: 'nm1', name: 'Full Shell Access', peer: 'Home-Workstation', detail: 'shell · User', endpoint: '10.10.0.2:65003', tools: 1, access: 'granted', apps: ['Antigravity', 'Claude Code'], status: 'ok', dot: '#22C55E' },
          { id: 'nm2', name: 'blender', peer: 'Home-Workstation', detail: '26 个工具', endpoint: '10.10.0.2:65001', tools: 26, access: 'granted', apps: ['Antigravity'], status: 'ok', dot: '#3B82F6' },
          { id: 'nm3', name: 'comsol', peer: 'Render-Node-01', detail: '135 个工具', endpoint: '10.12.0.11:65002', tools: 135, access: 'granted', apps: [], status: 'ok', dot: '#3B82F6' },
          { id: 'nm4', name: 'Git', peer: 'Home-Workstation', detail: '2 个工具', endpoint: '10.10.0.2:65005', tools: 2, access: 'granted', apps: ['Codex'], status: 'ok', dot: '#3B82F6' },
          { id: 'nm5', name: '.NET CLI', peer: 'Home-Ubuntu-Lab', detail: '2 个工具', endpoint: '10.10.0.5:65006', tools: 2, access: 'request', apps: [], status: 'ok', dot: '#3B82F6' }
        ],
        cliTools: [
          { id: 'cli1', name: 'Full Shell Access', path: 'pwsh.exe (User)', published: true, calls: 42 },
          { id: 'cli2', name: 'Git', path: 'C:\\Program Files\\Git\\cmd\\git.exe', published: true, calls: 18 },
          { id: 'cli3', name: '.NET CLI', path: 'dotnet.exe (10.0.404)', published: false, calls: 7 }
        ],
        auditLogs: [
          { time: '13:48:12', peer: 'MacBook-Pro', tool: 'Git', cmd: 'git status --short', exit: 0, ms: 42 },
          { time: '13:45:03', peer: 'Home-Workstation', tool: 'Full Shell Access', cmd: 'dotnet --version', exit: 0, ms: 118 }
        ]
      },

      mouseShare: {
        enabled: true,
        mode: 'scale', // scale | physical
        selectedMonitor: 'm-local',
        identifyActive: false,
        monitors: [
          { id: 'm-mac', host: 'MacBook-Pro', ip: '10.10.0.3', label: 'Built-in Retina', res: '3024×1964', scale: 200, inches: 14.2, x: 48, y: 110, w: 152, h: 98, local: false },
          { id: 'm-local', host: 'My-Desktop (本机)', ip: '10.10.0.9', label: '主显示器 1', res: '2560×1440', scale: 125, inches: 27.0, x: 202, y: 84, w: 208, h: 124, local: true },
          { id: 'm-ws', host: 'Home-Workstation', ip: '10.10.0.2', label: '4K Studio', res: '3840×2160', scale: 150, inches: 32.0, x: 412, y: 74, w: 224, h: 134, local: false }
        ]
      },

      speedTest: {
        targetPeer: 'Media-NAS-4K (10.12.0.10)',
        streams: 'multi',
        running: false,
        phase: 'idle',
        progress: 0,
        livePoints: [],
        metrics: { rtt: 6.5, jitter: 0.7, down: 512.4, up: 448.2 },
        history: [
          { id: 'st1', time: '13:20', peer: 'Media-NAS-4K (10.12.0.10)', mode: '多线程 (4)', rtt: '6.5 ms', jitter: '0.7 ms', down: '512.4 Mbps', up: '448.2 Mbps', expanded: false },
          { id: 'st2', time: '12:55', peer: 'Game-Server-MC (10.11.0.2)', mode: '单线程', rtt: '8.2 ms', jitter: '0.4 ms', down: '296.0 Mbps', up: '274.5 Mbps', expanded: false }
        ]
      },

      remoteServer: {
        selectedId: 'srv1',
        tab: 'status',
        servers: [
          {
            id: 'srv1', name: 'game-kcp-relay', host: '45.77.120.18:22', user: 'root', os: 'Ubuntu 22.04 LTS (x64)',
            coreVer: 'v2.3.1', serviceActive: true, autostart: true, uptime: '14 天 6 小时',
            networkName: 'game-kcp-mesh', ipv4: '10.11.0.100',
            logs: [
              '● easytier.service - EasyTier Mesh Daemon',
              '   Loaded: loaded (/etc/systemd/system/easytier.service; enabled)',
              '   Active: active (running) since 14 days ago',
              'Dec 11 13:49:01 game-kcp-relay easytier-core[982]: peer count=4, relay_tx=12.4MB'
            ]
          },
          {
            id: 'srv2', name: 'quic-nas-node', host: '192.168.1.50:22', user: 'ubuntu', os: 'Debian 12 (arm64)',
            coreVer: 'v2.3.0', serviceActive: true, autostart: true, uptime: '3 天 19 小时',
            networkName: 'stream-quic-mesh', ipv4: '10.12.0.10',
            logs: [
              '● easytier.service - EasyTier Mesh Daemon',
              '   Loaded: loaded (/etc/systemd/system/easytier.service; enabled)',
              '   Active: active (running) since 3 days ago',
              'Dec 11 13:47:20 quic-nas-node easytier-core[441]: P2P direct with 10.12.0.9'
            ]
          }
        ]
      },

      screenShare: {
        sharing: false,
        source: '显示器 1 · 2560×1440',
        fps: 60,
        bitrate: 8,
        codec: 'H.265 HW',
        shareAudio: true,
        allowRemoteControl: true,
        watchingPeer: 'Home-Workstation',
        remoteControlActive: false,
        useHostCursor: true,
        peers: [
          { id: 'Home-Workstation', name: 'Home-Workstation', ip: '10.10.0.2', source: '显示器 1 (1920×1080)', codec: 'H.265 HW', fps: 60, bitrate: '8 Mbps', viewers: 1, active: true },
          { id: 'Render-Node-01', name: 'Render-Node-01', ip: '10.12.0.11', source: 'Blender 渲染窗口', codec: 'H.265 HW', fps: 30, bitrate: '4 Mbps', viewers: 0, active: true }
        ]
      }
    };
  }

  function loadState() {
    try {
      const raw = localStorage.getItem(STORAGE_KEY);
      if (raw) {
        const saved = JSON.parse(raw);
        if (saved && Array.isArray(saved.networks) && saved.installedPlugins) {
          return Object.assign(createInitialState(), saved);
        }
      }
    } catch (_) {}
    return createInitialState();
  }

  const State = loadState();

  function saveState() {
    try {
      localStorage.setItem(STORAGE_KEY, JSON.stringify({
        activeRoute: State.activeRoute,
        globalSettings: State.globalSettings,
        selectedNetworkId: State.selectedNetworkId,
        networkConfigTab: State.networkConfigTab,
        networks: State.networks,
        installedPlugins: State.installedPlugins,
        sidebarLayout: State.sidebarLayout
      }));
    } catch (_) {}
  }

  function resetState() {
    localStorage.removeItem(STORAGE_KEY);
    const fresh = createInitialState();
    Object.keys(State).forEach(k => delete State[k]);
    Object.assign(State, fresh);
  }

  // Live GitHub integration: fetches real official plugin registry & latest release version
  async function syncFromGitHub(onUpdate) {
    try {
      const [regRes, relRes] = await Promise.allSettled([
        fetch('https://0511150.github.io/Easytier_Extension_v2_Registry/registry.json', { cache: 'no-cache' }),
        fetch('https://api.github.com/repos/0511150/Easytier-With-Extension/releases/latest')
      ]);

      if (regRes.status === 'fulfilled' && regRes.value.ok) {
        const data = await regRes.value.json();
        if (data && Array.isArray(data.plugins) && data.plugins.length > 0) {
          const mapById = new Map(DEFAULT_REGISTRY.map(p => [p.id, p]));
          State.registry = data.plugins.map(p => {
            const fallback = mapById.get(p.id) || {};
            return {
              id: p.id,
              name: p.name || fallback.name || p.id,
              menuTitle: fallback.menuTitle || p.name || p.id,
              version: p.version || fallback.version || '1.0.0',
              category: p.category || fallback.category || '扩展工具',
              icon: p.icon || fallback.icon || '🧩',
              tags: p.tags || fallback.tags || [],
              description: p.description || fallback.description || '',
              platforms: p.packages ? Object.keys(p.packages) : (fallback.platforms || ['win-x64', 'linux-x64', 'osx-arm64']),
              publishedAt: p.published_at || null
            };
          });
          State.registryLiveLoaded = true;
        }
      }

      if (relRes.status === 'fulfilled' && relRes.value.ok) {
        const rel = await relRes.value.json();
        if (rel && rel.tag_name) {
          State.latestReleaseVersion = rel.tag_name;
        }
      }
      if (onUpdate) onUpdate();
    } catch (_) {
      // Offline or rate-limited: fallback data already active
    }
  }

  window.ETState = { State, saveState, resetState, buildToml, syncFromGitHub };
})();
