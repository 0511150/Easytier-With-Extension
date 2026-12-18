// Pure client-side reactive store + sanitized realistic state matching v3.1.4 desktop app
(function () {
  const STORAGE_KEY = 'et_ext_demo_v316';

  const DEFAULT_REGISTRY = [
    {
      id: 'file-share',
      name: 'File Share',
      nameZh: '文件分享',
      version: '2.0.16',
      category: 'Productivity',
      categoryZh: '效率工具',
      icon: '📁',
      iconColor: '#F59E0B',
      netTag: 'public',
      description: 'Mount local files onto your virtual LAN without copying: share with specific peers or everyone, with resume & SHA-256 verification.',
      descriptionZh: '把本机文件挂到虚拟局域网上：只记录路径不复制，文件留在原处就一直在线；可分享给指定设备或所有人，支持断点续传与 SHA-256 校验。',
      platforms: ['Win(x64)', 'Win(arm64)', 'Linux(x64)', 'Linux(arm64)', 'Mac(x64)', 'Mac(arm64)']
    },
    {
      id: 'peer-speedtest',
      name: 'Peer Speed Test',
      nameZh: '对端测速',
      version: '2.0.14',
      category: 'Network tools',
      categoryZh: '网络工具',
      icon: '⚡',
      iconColor: '#F97316',
      netTag: 'public',
      description: 'Measure latency, jitter, and upload/download throughput to other virtual LAN peers (15s each, last-5s average) with live charts and history.',
      descriptionZh: '经对方同意后测试 EasyTier 虚拟局域网内到其他节点的延迟、抖动与上下行带宽（各 15 秒，取最后 5 秒均值），实时速率曲线与可展开记录。',
      platforms: ['Win(x64)', 'Win(arm64)', 'Linux(x64)', 'Linux(arm64)', 'Mac(x64)', 'Mac(arm64)']
    },
    {
      id: 'screen-share',
      name: 'Screen Share',
      nameZh: '屏幕共享',
      version: '2.0.37',
      category: 'Collaboration',
      categoryZh: '远程协作',
      icon: '🖥️',
      iconColor: '#38BDF8',
      netTag: 'public',
      description: 'Low-latency multi-viewer screen sharing over EasyTier virtual LAN with window/display thumbnails, system audio sync, and remote control.',
      descriptionZh: '基于 EasyTier 虚拟局域网的低延迟多人屏幕共享插件，支持程序/屏幕缩略图选源、系统音频同步与远程键鼠协助。',
      platforms: ['Win(x64)', 'Win(arm64)', 'Linux(x64)', 'Linux(arm64)', 'Mac(x64)', 'Mac(arm64)']
    },
    {
      id: 'clipboard-share',
      name: 'Clipboard Share',
      nameZh: '剪贴板共享',
      version: '2.0.21',
      category: 'Productivity',
      categoryZh: '效率工具',
      icon: '📋',
      iconColor: '#A78BFA',
      netTag: 'private',
      description: 'Automatically sync copied text and images across fully trusted networks. Receiving is off by default; history stays in memory only.',
      descriptionZh: '自动向完全信任网络的所有剪贴板共享设备发送本机复制的文字和图片。接收默认关闭，可按设备开启。剪贴板历史仅保存在内存中。',
      platforms: ['Win(x64)', 'Win(arm64)', 'Linux(x64)', 'Linux(arm64)', 'Mac(x64)', 'Mac(arm64)']
    },
    {
      id: 'mouse-share',
      name: 'Mouse Share',
      nameZh: '共享鼠标',
      version: '2.1.9',
      category: 'Collaboration',
      categoryZh: '远程协作',
      icon: '🖱️',
      iconColor: '#22C55E',
      netTag: 'private',
      description: 'Control multiple computers with one keyboard and mouse: arrange screens visually and slide across shared edges to switch seamlessly.',
      descriptionZh: '用一套键盘鼠标控制虚拟局域网内的多台电脑：拖动排列各台设备的显示器，光标移到相接的屏幕边缘即切换过去。',
      platforms: ['Win(x64)', 'Win(arm64)', 'Linux(x64)', 'Linux(arm64)', 'Mac(x64)', 'Mac(arm64)']
    },
    {
      id: 'mcp-share',
      name: 'MCP Share',
      nameZh: 'MCP 共享',
      version: '1.8.12',
      category: 'Productivity',
      categoryZh: '效率工具',
      icon: '🧩',
      iconColor: '#C084FC',
      netTag: 'private',
      description: 'Unified MCP manager for Claude Code, Codex, Antigravity, OpenCode and more — share local MCP servers, CLI tools, and shells across peers.',
      descriptionZh: '统一管理 Claude Code、Codex、Antigravity、OpenCode 等 AI 客户端的 MCP，跨设备共享本机 MCP 服务、CLI 工具与终端。',
      platforms: ['Win(x64)', 'Win(arm64)', 'Linux(x64)', 'Linux(arm64)', 'Mac(x64)', 'Mac(arm64)']
    },
    {
      id: 'remote-easytier',
      name: 'EasyTier Server Manager',
      nameZh: 'EasyTier 服务器管理',
      version: '1.0.12',
      category: 'Network tools',
      categoryZh: '网络工具',
      icon: '☁️',
      iconColor: '#60A5FA',
      netTag: 'none',
      description: 'Manage EasyTier on remote Linux servers over SSH: install/update core, edit network config with the same form UI, and inspect logs.',
      descriptionZh: '通过 SSH 管理 Linux 服务器上的 EasyTier：安装/更新核心，用与主程序相同的表单编辑网络配置，查看状态与日志。',
      platforms: ['Win(x64)', 'Win(arm64)', 'Linux(x64)', 'Linux(arm64)', 'Mac(x64)', 'Mac(arm64)']
    }
  ];

  function buildToml(net) {
    const lines = [
      `hostname = "${net.hostname || 'Workstation'}"`,
      `instance_name = "${net.networkName}"`,
      net.dhcp ? 'dhcp = true' : `ipv4 = "${net.staticIpv4 || '10.10.0.1'}/32"`,
      `dhcp = ${!!net.dhcp}`,
      `listeners = [${(net.listeners || []).map(l => `"${l}"`).join(', ')}]`,
      '',
      '[network_identity]',
      `network_name = "${net.networkName}"`,
      'network_secret = "<redacted>"',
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
    lines.push(
      '[flags]',
      'dev_name = "EasyTier_With_Extension"',
      `use_smoltcp = ${!!net.gameCompat}`,
      `bind_device = ${!!net.gameCompat}`,
      `enable_quic_proxy = ${net.protocol === 'quic'}`,
      `enable_kcp_proxy = ${net.protocol === 'kcp'}`,
      `enable_udp_fec = ${!!net.fec}`,
      `multi_thread = ${net.multiThread !== false}`,
      `enable_udp_broadcast_relay = ${net.udpBroadcastRelay !== false}`
    );
    return lines.join('\n');
  }

  function createInitialState() {
    const net1 = {
      id: 'net-private',
      displayName: 'Private',
      networkName: 'Private',
      networkSecret: 'demo-private-key',
      hostname: 'Workstation',
      peerScheme: 'TCP',
      peerHost: 'public.easytier.top:11010',
      peers: ['tcp://public.easytier.top:11010'],
      dhcp: false,
      staticIpv4: '10.10.0.1',
      protocol: 'quic',
      fec: false,
      gameCompat: true,
      fullyTrusted: true,
      autoStart: true,
      running: true,
      multiThread: true,
      udpBroadcastRelay: true,
      flags: {
        multi_thread: true,
        udp_broadcast_relay: true
      },
      proxyCidrs: [],
      listeners: [],
      mappedListeners: [],
      peersTable: [
        { host: 'Workstation', ip: '10.10.0.1', mode: 'LOCAL', rtt: '-', loss: '-', nat: 'PortRestricted', local: true },
        { host: 'MacBook-Pro', ip: '10.10.0.2', mode: 'P2P', rtt: '18.42', loss: '0.0%', nat: 'PortRestricted', local: false }
      ],
      logs: [
        '[17:36:47] [Host] Attached running core Private (NIC EasyTier_With_Extension, RPC 127.0.0.1:15890, PID=29160)',
        '[17:36:47] INFO CORE: Starting easytier from config file "C:\\Users\\demo\\AppData\\Roaming\\EasyTier_With_Extension\\private.toml"',
        '[17:36:47] ############### TOML ###############',
        '[17:36:47] hostname = "Workstation"',
        '[17:36:47] ipv4 = "10.10.0.1/32"',
        '[17:36:47] [network_identity]',
        '[17:36:47] network_name = "Private"',
        '[17:36:47] network_secret = "<redacted>"',
        '[17:36:47] [[peer]] uri = "tcp://public.easytier.top:11010"',
        '[17:36:47] INFO CORE::INSTANCE::CONNECTION: connecting to peer dst=tcp://public.easytier.top:11010',
        '[17:36:48] INFO CORE::INSTANCE::TUN: tun device ready dev="EasyTier_With_Extension"',
        '[17:36:48] INFO CORE::INSTANCE::CONNECTION: new peer added host="MacBook-Pro" ip=10.10.0.2 (P2P)'
      ]
    };

    const net2 = {
      id: 'net-gaming',
      displayName: 'Gaming Carrier',
      displayNameZh: '游戏承载网络',
      networkName: 'game-kcp-mesh',
      networkSecret: 'demo-gaming-key',
      hostname: 'Workstation',
      peerScheme: 'UDP',
      peerHost: 'public.easytier.top:11010',
      peers: ['udp://public.easytier.top:11010'],
      dhcp: false,
      staticIpv4: '10.10.10.1',
      protocol: 'kcp',
      fec: true,
      gameCompat: true,
      fullyTrusted: false,
      autoStart: true,
      running: true,
      multiThread: true,
      udpBroadcastRelay: true,
      devName: 'et_game0',
      flags: {
        latency_first: true,
        multi_thread: true,
        udp_broadcast_relay: true
      },
      proxyCidrs: [],
      listeners: [],
      mappedListeners: [],
      exitNodes: [],
      peersTable: [
        { host: 'Workstation', ip: '10.10.10.1', mode: 'LOCAL', rtt: '-', loss: '-', nat: 'PortRestricted', local: true },
        { host: 'SteamDeck-LAN', ip: '10.10.10.2', mode: 'P2P', rtt: '14.20', loss: '0.0%', nat: 'FullCone', local: false }
      ],
      logs: [
        '[17:36:49] [Host] Started core game-kcp-mesh (KCP + FEC, latency_first=true, RPC 127.0.0.1:15891)',
        '[17:36:49] INFO CORE::INSTANCE::TUN: tun device ready dev="et_game0"',
        '[17:36:50] INFO CORE::INSTANCE::CONNECTION: new peer added host="SteamDeck-LAN" ip=10.10.10.2 (P2P)'
      ]
    };

    const net3 = {
      id: 'net-traffic',
      displayName: 'Traffic Carrier',
      displayNameZh: '流量承载网络',
      networkName: 'traffic-quic-mesh',
      networkSecret: 'demo-traffic-key',
      hostname: 'Workstation',
      peerScheme: 'UDP',
      peerHost: 'public.easytier.top:11010',
      peers: ['udp://public.easytier.top:11010'],
      dhcp: false,
      staticIpv4: '10.10.20.1',
      protocol: 'quic',
      fec: true,
      gameCompat: false,
      fullyTrusted: false,
      autoStart: true,
      running: true,
      multiThread: true,
      udpBroadcastRelay: false,
      devName: 'et_traffic0',
      flags: {
        multi_thread: true,
        exit_node: true
      },
      proxyCidrs: ['192.168.10.0/24'],
      listeners: [],
      mappedListeners: [],
      exitNodes: ['10.10.20.2'],
      peersTable: [
        { host: 'Workstation', ip: '10.10.20.1', mode: 'LOCAL', rtt: '-', loss: '-', nat: 'PortRestricted', local: true },
        { host: 'Cloud-Relay-01', ip: '10.10.20.2', mode: 'P2P', rtt: '26.85', loss: '0.0%', nat: 'OpenInternet', local: false }
      ],
      logs: [
        '[17:36:51] [Host] Started core traffic-quic-mesh (QUIC + FEC, exit_node=10.10.20.2, RPC 127.0.0.1:15892)',
        '[17:36:51] INFO CORE::INSTANCE::TUN: tun device ready dev="et_traffic0"',
        '[17:36:52] INFO CORE::INSTANCE::CONNECTION: new peer added host="Cloud-Relay-01" ip=10.10.20.2 (P2P)'
      ]
    };

    return {
      appVersion: 'v3.1.6',
      latestAppVersion: 'v3.1.6',
      coreVersion: 'v2.7.1',
      activeRoute: 'core:overview',
      selectedNetworkId: 'net-private',
      configTab: 'general',
      peerFilter: 'all',
      marketTab: 'official',
      marketSearch: '',
      marketCategory: 'all',
      autoStartApp: true,
      skipRepeatedUac: true,
      networks: [net1, net2, net3],
      registry: DEFAULT_REGISTRY.map(p => ({ ...p })),
      installedPlugins: {
        'file-share': { enabled: true, version: '2.0.16' },
        'peer-speedtest': { enabled: true, version: '2.0.14' },
        'screen-share': { enabled: true, version: '2.0.37' },
        'clipboard-share': { enabled: true, version: '2.0.21' },
        'mouse-share': { enabled: true, version: '2.1.9' },
        'mcp-share': { enabled: true, version: '1.8.12' },
        'remote-easytier': { enabled: true, version: '1.0.12' }
      },
      sidebarLayout: [
        { type: 'plugin', id: 'peer-speedtest' },
        { type: 'plugin', id: 'file-share' },
        { type: 'plugin', id: 'screen-share' },
        {
          type: 'folder',
          id: 'folder-private',
          name: 'Private',
          collapsed: false,
          items: ['clipboard-share', 'remote-easytier', 'mouse-share', 'mcp-share']
        }
      ],
      plugins: {
        clipboard: {
          receiveAll: false,
          pairedDevices: [
            { name: 'MacBook-Pro', network: 'Private', online: true, accepted: false }
          ],
          history: [
            {
              id: 'c1',
              age: '1m',
              type: 'text',
              from: 'MacBook-Pro',
              time: 'Just now',
              timeZh: '刚刚',
              text: 'git fetch origin main && dotnet test EasyTierExtension.sln -c Release'
            },
            {
              id: 'c2',
              age: '1m',
              type: 'image',
              from: 'Workstation',
              time: '38s ago',
              timeZh: '38 秒前',
              width: 1440,
              height: 900,
              caption: 'UI preview snapshot (1440 × 900 · PNG)'
            },
            {
              id: 'c3',
              age: '10m',
              type: 'text',
              from: 'MacBook-Pro',
              time: '6 min ago',
              timeZh: '6 分钟前',
              text: 'https://0511150.github.io/Easytier-With-Extension/'
            },
            {
              id: 'c4',
              age: '1h',
              type: 'text',
              from: 'Workstation',
              time: '32 min ago',
              timeZh: '32 分钟前',
              text: 'easytier-core --config-file /etc/easytier/private.toml'
            }
          ]
        },
        fileShare: {
          saveDir: '~/Downloads/EasyTier_FileShare',
          files: [
            { id: 'f1', name: 'project-bundle.zip', size: '24.8 MB', owner: 'local', audience: 'Everyone', audienceZh: '所有人', status: 'online' },
            { id: 'f2', name: 'release-notes.pdf', size: '1.4 MB', owner: 'MacBook-Pro', audience: 'Private', audienceZh: 'Private', status: 'remote' }
          ]
        },
        screenShare: {
          sharing: false,
          viewerOpen: false,
          bitrate: 30,
          buffer: '1s',
          audioOn: true,
          remoteControlOn: false,
          peers: [
            { id: 'mac', name: 'MacBook-Pro', app: 'VS Code', res: '1920x1080@60', codec: 'H.264 HW' }
          ]
        },
        mouseShare: {
          receiveAll: false,
          pairedDevices: [
            { name: 'MacBook-Pro', network: 'Private', online: true, accepted: false }
          ],
          monitors: [
            { id: 'local', num: 1, name: 'Workstation', sub: 'Local · 2560 × 1440', subZh: '本机 · 2560 × 1440', x: 80, y: 78, w: 300, h: 196, local: true },
            { id: 'mac', num: 2, name: 'MacBook-Pro', sub: '1920 × 1200', subZh: '1920 × 1200', x: 382, y: 78, w: 224, h: 162, local: false }
          ]
        },
        mcpShare: {
          filter: 'all',
          search: '',
          clients: [
            { id: 'claude', label: 'Claude', color: '#E07A5F', glyph: '✳' },
            { id: 'codex', label: 'Codex', color: '#E5E7EB', glyph: '◎' },
            { id: 'agy', label: 'Antigravity', color: '#60A5FA', glyph: '▲' },
            { id: 'opencode', label: 'OpenCode', color: '#9CA3AF', glyph: '▣' }
          ],
          services: [
            { id: 's1', name: 'Full Shell Access', meta: 'PowerShell 7 · User', addr: '10.10.0.1:65003', kind: 'shell', checks: { claude: false, codex: false, agy: false, opencode: false } },
            { id: 's2', name: 'blender', meta: '26 tools', metaZh: '26 个工具', addr: '10.10.0.1:65001', kind: 'mcp', transport: 'http', checks: { claude: false, codex: true, agy: true, opencode: false } },
            { id: 's3', name: 'filesystem', meta: '14 tools', metaZh: '14 个工具', addr: '10.10.0.1:65002', kind: 'mcp', transport: 'stdio', checks: { claude: true, codex: true, agy: true, opencode: false } },
            { id: 's4', name: 'postgres', meta: '8 tools', metaZh: '8 个工具', addr: '10.10.0.1:65004', kind: 'mcp', transport: 'stdio', checks: { claude: false, codex: true, agy: false, opencode: false } },
            { id: 's5', name: 'Git 2.55.0', meta: '2 tools', metaZh: '2 个工具', addr: '10.10.0.1:65005', kind: 'cli', checks: null },
            { id: 's6', name: '.NET CLI 10.0', meta: '2 tools', metaZh: '2 个工具', addr: '10.10.0.1:65006', kind: 'cli', checks: null }
          ]
        },
        speedTest: {
          running: true,
          phase: 'upload',
          sec: 4,
          peer: 'MacBook-Pro',
          network: 'Private',
          mode: 'P2P',
          rtt: 18.4,
          jitter: 2.1,
          upSamples: [215, 240, 268, 252, 248],
          downSamples: [],
          sentMb: 124.6,
          recvMb: 0,
          chartOpen: true,
          history: [
            { time: '17:20', peer: 'MacBook-Pro', up: '256 Mbps', down: '312 Mbps', rtt: '18 ms' },
            { time: '16:45', peer: 'Home-NAS', up: '482 Mbps', down: '520 Mbps', rtt: '12 ms' }
          ]
        },
        remoteServer: {
          selectedId: 'srv-1',
          tab: 'advanced',
          servers: [
            {
              id: 'srv-1',
              name: 'Cloud-Relay-01',
              host: '203.0.113.10',
              version: '2.6.4',
              peers: 3,
              running: true,
              flags: { multi_thread: true },
              listeners: [
                'tcp://0.0.0.0:11010',
                'udp://0.0.0.0:11010',
                'wg://0.0.0.0:11011',
                'ws://0.0.0.0:11011/',
                'wss://0.0.0.0:11012/'
              ],
              proxyCidrs: [],
              mappedListeners: [],
              logs: [
                '[17:30:12] systemd: Started EasyTier Core Service (v2.6.4)',
                '[17:30:13] INFO CORE: Listening on tcp/udp 11010, wg/ws 11011, wss 11012',
                '[17:31:05] INFO CORE: 3 peers connected via relay/mesh'
              ]
            }
          ]
        }
      }
    };
  }

  let State = createInitialState();
  try {
    const raw = localStorage.getItem(STORAGE_KEY);
    if (raw) {
      const parsed = JSON.parse(raw);
      if (parsed && Array.isArray(parsed.networks)) State = Object.assign(createInitialState(), parsed);
    }
  } catch (_) {}

  function saveState() {
    try { localStorage.setItem(STORAGE_KEY, JSON.stringify(State)); } catch (_) {}
  }

  function resetState() {
    const fresh = createInitialState();
    for (const k of Object.keys(State)) delete State[k];
    Object.assign(State, fresh);
    saveState();
  }

  async function syncFromGitHub() {
    // Live optional refresh from public plugin registry
    try {
      const res = await fetch('https://0511150.github.io/Easytier_Extension_v2_Registry/registry.json', { cache: 'no-store' });
      if (!res.ok) return false;
      const data = await res.json();
      if (data && Array.isArray(data.plugins)) {
        for (const p of data.plugins) {
          const item = State.registry.find(x => x.id === p.id);
          if (item && p.version) item.version = p.version;
        }
      }
      return true;
    } catch (_) {
      return false;
    }
  }

  function netLabel(net) {
    if (!net) return '';
    if (net.customName) return net.displayName;
    return window.ETI18n ? window.ETI18n.t(net.displayName, net.displayNameZh || net.displayName) : net.displayName;
  }

  window.ETState = { State, saveState, resetState, buildToml, syncFromGitHub, netLabel };
})();
