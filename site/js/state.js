// Pure client-side reactive store + live GitHub API / Registry integration
(function () {
  const STORAGE_KEY = 'et_ext_demo_v310';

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
      `use_smoltcp = ${!!net.gameCompat}`,
      `bind_device = ${!!net.gameCompat}`,
      `enable_encryption = ${net.enableEncryption !== false}`,
      `disable_ipv6 = ${!!net.disableIpv6}`,
      `latency_first = ${!!net.latencyFirst}`,
      `multi_thread = ${net.multiThread !== false}`,
      `private_mode = ${!!net.privateMode}`,
      `compression = "${net.compression || 'none'}"`
    );
    return lines.join('\n');
  }

  function createInitialState() {
    const now = Date.now();
    const net1 = {
      id: 'net-home',
      displayName: '主力私有组网',
      networkName: 'studio-mesh',
      networkSecret: 'et-secret-2026',
      hostname: 'Win-Workstation',
      peerScheme: 'tcp',
      peers: ['tcp://public.easytier.top:11010'],
      dhcp: false,
      staticIpv4: '10.10.0.9',
      protocol: 'kcp',
      gameCompat: true,
      autoStart: true,
      running: true,
      listenPort: 11010,
      devName: 'et_studio0',
      enableEncryption: true,
      disableIpv6: false,
      latencyFirst: true,
      multiThread: true,
      privateMode: false,
      compression: 'zstd',
      proxyCidrs: ['192.168.10.0/24'],
      portForwards: [
        { proto: 'tcp', bind: '0.0.0.0:13389', dst: '10.10.0.2:3389' }
      ],
      acls: [
        { action: 'allow', proto: 'tcp', src: '10.10.0.0/24', dst: '10.10.0.9', ports: '65000-65020' },
        { action: 'allow', proto: 'icmp', src: '10.10.0.0/24', dst: '10.10.0.0/24', ports: '*' }
      ],
      logs: [
        '[13:40:02] INFO  easytier_core: starting instance "studio-mesh" (v2.3.1)',
        '[13:40:02] INFO  tun: created virtual interface et_studio0 -> 10.10.0.9/24',
        '[13:40:03] INFO  peer_mgr: connected to tcp://public.easytier.top:11010 (18.4 ms)',
        '[13:40:04] INFO  kcp_proxy: KCP proxy enabled with smoltcp user-space stack',
        '[13:40:05] INFO  hole_punch: P2P direct tunnel established with 0511150 (10.10.0.0)',
        '[13:40:06] INFO  hole_punch: P2P direct tunnel established with MacBook-Pro (10.10.0.2)'
      ]
    };
    net1.toml = buildToml(net1);

    const net2 = {
      id: 'net-lab',
      displayName: '测试实验室',
      networkName: 'dev-lab',
      networkSecret: 'lab-key-8848',
      hostname: 'Win-Workstation',
      peerScheme: 'wss',
      peers: ['wss://relay.easytier.top:443'],
      dhcp: true,
      staticIpv4: '10.20.0.5',
      protocol: 'default',
      gameCompat: false,
      autoStart: false,
      running: true,
      listenPort: 11011,
      devName: 'et_lab0',
      enableEncryption: true,
      disableIpv6: true,
      latencyFirst: false,
      multiThread: true,
      privateMode: true,
      compression: 'none',
      proxyCidrs: [],
      portForwards: [],
      acls: [],
      logs: [
        '[13:41:10] INFO  easytier_core: starting instance "dev-lab"',
        '[13:41:11] INFO  dhcp: assigned virtual IPv4 10.20.0.12/24',
        '[13:41:12] INFO  peer_mgr: connected to Linux-Dev (10.20.0.3) via P2P'
      ]
    };
    net2.toml = buildToml(net2);

    return {
      appVersion: 'v3.1.0',
      latestReleaseVersion: 'v3.1.0',
      activeRoute: 'core:overview',
      fullscreen: false,
      globalSettings: {
        runOnStartup: true,
        persistentPrivilege: true
      },
      selectedNetworkId: 'net-home',
      networkConfigTab: '普通设置',
      peerFilterNetworkId: '__all__',
      networks: [net1, net2],
      peers: [
        { networkId: 'net-home', networkName: 'studio-mesh', hostname: 'Win-Workstation (本机)', ipv4: '10.10.0.9', routeType: 'LOCAL', rtt: 0.2, loss: '0.0%', nat: 'FullCone', isSelf: true },
        { networkId: 'net-home', networkName: 'studio-mesh', hostname: '0511150', ipv4: '10.10.0.0', routeType: 'P2P', rtt: 11.4, loss: '0.0%', nat: 'FullCone', isSelf: false },
        { networkId: 'net-home', networkName: 'studio-mesh', hostname: 'MacBook-Pro', ipv4: '10.10.0.2', routeType: 'P2P', rtt: 4.8, loss: '0.0%', nat: 'Restricted', isSelf: false },
        { networkId: 'net-home', networkName: 'studio-mesh', hostname: 'Ubuntu-Server', ipv4: '10.10.0.5', routeType: 'RELAY', rtt: 36.2, loss: '0.2%', nat: 'Symmetric', isSelf: false },
        { networkId: 'net-lab', networkName: 'dev-lab', hostname: 'Win-Workstation (本机)', ipv4: '10.20.0.12', routeType: 'LOCAL', rtt: 0.1, loss: '0.0%', nat: 'FullCone', isSelf: true },
        { networkId: 'net-lab', networkName: 'dev-lab', hostname: 'Linux-Dev', ipv4: '10.20.0.3', routeType: 'P2P', rtt: 19.6, loss: '0.0%', nat: 'PortRestricted', isSelf: false }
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
        { type: 'folder', id: 'fld-collab', name: '远程协作', collapsed: false, items: ['screen-share', 'mouse-share'] },
        { type: 'plugin', id: 'clipboard-share' },
        { type: 'plugin', id: 'file-share' },
        { type: 'plugin', id: 'mcp-share' },
        { type: 'plugin', id: 'peer-speedtest' },
        { type: 'plugin', id: 'remote-easytier' }
      ],

      // ---- Plugin States ----
      clipboard: {
        syncEnabled: true,
        syncImages: true,
        ttlMinutes: 60,
        pairedDevices: [
          { id: '0511150', name: '0511150', ip: '10.10.0.0', online: true, paired: true },
          { id: 'macbook', name: 'MacBook-Pro', ip: '10.10.0.2', online: true, paired: true },
          { id: 'ubuntu', name: 'Ubuntu-Server', ip: '10.10.0.5', online: true, paired: false }
        ],
        history: [
          { id: 'c1', kind: 'text', text: 'gh release view v3.1.0 --repo 0511150/Easytier-With-Extension', source: 'Win-Workstation', ts: now - 25 * 1000 },
          { id: 'c2', kind: 'text', text: 'http://10.10.0.0:65003/mcp — Antigravity 2.0 已直接连通 Full Shell Access', source: '0511150', ts: now - 4 * 60 * 1000 },
          { id: 'c3', kind: 'image', label: '屏幕截图 1920×1080 (PNG · 248 KB)', source: 'MacBook-Pro', ts: now - 22 * 60 * 1000 },
          { id: 'c4', kind: 'text', text: 'dotnet test tests/EasyTierExt.Tests/EasyTierExt.Tests.csproj --filter McpShare', source: '0511150', ts: now - 3 * 3600 * 1000 }
        ]
      },

      fileShare: {
        downloadDir: 'C:\\Users\\admin\\Downloads\\EasyTierShare',
        dropOpen: false,
        audience: 'all',
        selectedDevices: ['0511150', 'MacBook-Pro'],
        files: [
          { id: 's:1', dir: 'share', name: 'EasyTierExt-v3.1.0-win-x64.zip', size: '65.3 MB', audience: '所有人', sha256: 'a8f1…92c4', status: 'online' },
          { id: 'r:1', dir: 'recv', name: 'design-assets-2026.tar.zst', size: '142.8 MB', from: 'MacBook-Pro (10.10.0.2)', status: 'ready', progress: 0 },
          { id: 'r:2', dir: 'recv', name: 'benchmark-report.pdf', size: '4.6 MB', from: '0511150 (10.10.0.0)', status: 'done', progress: 100 },
          { id: 'r:3', dir: 'recv', name: 'ubuntu-22.04-deps.deb', size: '28.1 MB', from: 'Ubuntu-Server (10.10.0.5)', status: 'partial', progress: 47 }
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
          { id: 'nm1', name: 'Full Shell Access', peer: '0511150', detail: 'shell · User', endpoint: '10.10.0.0:65003', tools: 1, access: 'granted', apps: ['Antigravity', 'Claude Code'], status: 'ok', dot: '#22C55E' },
          { id: 'nm2', name: 'blender', peer: '0511150', detail: '26 个工具', endpoint: '10.10.0.0:65001', tools: 26, access: 'granted', apps: ['Antigravity'], status: 'ok', dot: '#3B82F6' },
          { id: 'nm3', name: 'comsol', peer: '0511150', detail: '135 个工具', endpoint: '10.10.0.0:65002', tools: 135, access: 'granted', apps: [], status: 'ok', dot: '#3B82F6' },
          { id: 'nm4', name: 'Git', peer: '0511150', detail: '2 个工具', endpoint: '10.10.0.0:65005', tools: 2, access: 'granted', apps: ['Codex'], status: 'ok', dot: '#3B82F6' },
          { id: 'nm5', name: '.NET CLI', peer: '0511150', detail: '2 个工具', endpoint: '10.10.0.0:65006', tools: 2, access: 'request', apps: [], status: 'ok', dot: '#3B82F6' }
        ],
        cliTools: [
          { id: 'cli1', name: 'Full Shell Access', path: 'pwsh.exe (User)', published: true, calls: 42 },
          { id: 'cli2', name: 'Git', path: 'C:\\Program Files\\Git\\cmd\\git.exe', published: true, calls: 18 },
          { id: 'cli3', name: '.NET CLI', path: 'dotnet.exe (10.0.404)', published: false, calls: 7 }
        ],
        auditLogs: [
          { time: '13:48:12', peer: 'MacBook-Pro', tool: 'Git', cmd: 'git status --short', exit: 0, ms: 42 },
          { time: '13:45:03', peer: '0511150', tool: 'Full Shell Access', cmd: 'dotnet --version', exit: 0, ms: 118 }
        ]
      },

      mouseShare: {
        enabled: true,
        mode: 'scale', // scale | physical
        selectedMonitor: 'm-local',
        identifyActive: false,
        monitors: [
          { id: 'm-mac', host: 'MacBook-Pro', ip: '10.10.0.2', label: 'Built-in Retina', res: '3024×1964', scale: 200, inches: 14.2, x: 48, y: 110, w: 152, h: 98, local: false },
          { id: 'm-local', host: 'Win-Workstation (本机)', ip: '10.10.0.9', label: '主显示器 1', res: '2560×1440', scale: 125, inches: 27.0, x: 202, y: 84, w: 208, h: 124, local: true },
          { id: 'm-051', host: '0511150', ip: '10.10.0.0', label: '4K Studio', res: '3840×2160', scale: 150, inches: 32.0, x: 412, y: 74, w: 224, h: 134, local: false }
        ]
      },

      speedTest: {
        targetPeer: '0511150 (10.10.0.0)',
        streams: 'multi',
        running: false,
        phase: 'idle',
        progress: 0,
        livePoints: [],
        metrics: { rtt: 11.4, jitter: 0.9, down: 418.6, up: 362.4 },
        history: [
          { id: 'st1', time: '13:20', peer: '0511150 (10.10.0.0)', mode: '多线程 (4)', rtt: '11.4 ms', jitter: '0.9 ms', down: '418.6 Mbps', up: '362.4 Mbps', expanded: false },
          { id: 'st2', time: '12:55', peer: 'MacBook-Pro (10.10.0.2)', mode: '单线程', rtt: '4.8 ms', jitter: '0.4 ms', down: '684.2 Mbps', up: '612.0 Mbps', expanded: false }
        ]
      },

      remoteServer: {
        selectedId: 'srv1',
        tab: 'status',
        servers: [
          {
            id: 'srv1', name: 'prod-hk-01', host: '45.77.120.18:22', user: 'root', os: 'Ubuntu 22.04 LTS (x64)',
            coreVer: 'v2.3.1', serviceActive: true, autostart: true, uptime: '14 天 6 小时',
            networkName: 'studio-mesh', ipv4: '10.10.0.100',
            logs: [
              '● easytier.service - EasyTier Mesh Daemon',
              '   Loaded: loaded (/etc/systemd/system/easytier.service; enabled)',
              '   Active: active (running) since 14 days ago',
              'Dec 11 13:49:01 prod-hk-01 easytier-core[982]: peer count=4, relay_tx=12.4MB'
            ]
          },
          {
            id: 'srv2', name: 'home-nas-ubuntu', host: '192.168.1.50:22', user: 'ubuntu', os: 'Debian 12 (arm64)',
            coreVer: 'v2.3.0', serviceActive: true, autostart: true, uptime: '3 天 19 小时',
            networkName: 'studio-mesh', ipv4: '10.10.0.5',
            logs: [
              '● easytier.service - EasyTier Mesh Daemon',
              '   Loaded: loaded (/etc/systemd/system/easytier.service; enabled)',
              '   Active: active (running) since 3 days ago',
              'Dec 11 13:47:20 home-nas easytier-core[441]: P2P direct with 10.10.0.9'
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
        watchingPeer: '0511150',
        remoteControlActive: false,
        useHostCursor: true,
        peers: [
          { id: '0511150', name: '0511150', ip: '10.10.0.0', source: '显示器 1 (1920×1080)', codec: 'H.265 HW', fps: 60, bitrate: '8 Mbps', viewers: 1, active: true },
          { id: 'MacBook-Pro', name: 'MacBook-Pro', ip: '10.10.0.2', source: 'VS Code 窗口', codec: 'H.265 HW', fps: 30, bitrate: '4 Mbps', viewers: 0, active: true }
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
