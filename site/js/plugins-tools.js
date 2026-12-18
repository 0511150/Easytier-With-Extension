// Tool Plugins: MCP Share, Peer Speed Test, EasyTier Server Manager
(function () {
  const { State, saveState } = window.ETState;
  const { icon, esc, notify, showModal, setTitleBar, showPopover } = window.ETUI;
  const t = (en, zh) => window.ETI18n.t(en, zh);

  const SRV_FLAGS = [
    ['latency_first', 'Latency-first mode', '开启延迟优先模式'],
    ['disable_ipv6', 'Disable IPv6', '禁用 IPv6'],
    ['auto_public_ipv6', 'Auto public IPv6', '自动获取公网 IPv6'],
    ['disable_kcp_input', 'Disable KCP input', '禁用 KCP 输入'],
    ['disable_quic_input', 'Disable QUIC input', '禁用 QUIC 输入'],
    ['disable_p2p', 'Disable P2P', '禁用 P2P'],
    ['p2p_only', 'P2P only', '仅 P2P'],
    ['delay_p2p', 'Delayed P2P', '延迟 P2P'],
    ['no_tun', 'No-TUN mode', '无 TUN 模式'],
    ['exit_node', 'Enable exit node', '启用出口节点'],
    ['forward_rpc', 'Forward RPC packets', '转发 RPC 包'],
    ['require_p2p', 'Require P2P', '需要 P2P'],
    ['multi_thread', 'Multi-threading', '启用多线程'],
    ['system_forward', 'System forwarding', '系统转发'],
    ['disable_encryption', 'Disable encryption', '禁用加密'],
    ['disable_tcp_hole', 'Disable TCP hole-punch', '禁用 TCP 打洞'],
    ['disable_udp_hole', 'Disable UDP hole-punch', '禁用 UDP 打洞'],
    ['udp_broadcast_relay', 'UDP broadcast relay', 'UDP 广播中继'],
    ['disable_upnp', 'Disable UPnP', '禁用 UPnP'],
    ['disable_sym_nat', 'Disable symmetric NAT', '禁用对称 NAT 打洞'],
    ['magic_dns', 'Magic DNS', '启用魔法 DNS'],
    ['private_mode', 'Private mode', '启用私有模式'],
    ['disable_relay_data', 'Disable relay data', '禁止中转数据'],
    ['prefer_peer_relay', 'Prefer peer relay', '优先节点中转']
  ];

  // ===================== 1. MCP SHARE (Screenshot 14 + Settings Popover) =====================
  function renderMcpShare(host, opts = {}) {
    const mcp = State.plugins.mcpShare;
    mcp.portRange = mcp.portRange || '65001-65535';
    mcp.showLocalClis = !!mcp.showLocalClis;
    mcp.visibleApps = mcp.visibleApps || { claude: true, codex: true, agy: true, opencode: true };
    const ALL_APPS = [
      { id: 'claude', label: 'Claude Code', installed: true },
      { id: 'codex', label: 'Codex', installed: true },
      { id: 'kimi', label: 'Kimi Code', installed: false },
      { id: 'minimax', label: 'MiniMax Code', installed: false },
      { id: 'grok', label: 'Grok Build', installed: false },
      { id: 'agy', label: 'Antigravity', installed: true },
      { id: 'opencode', label: 'OpenCode', installed: true },
      { id: 'deepseek', label: 'DeepSeek Harness', installed: true }
    ];

    if (!opts.detached) {
      setTitleBar(
        '',
        `<select class="select" id="tbMcpFilter" style="height:28px;padding:0 8px">
           <option value="all" ${mcp.filter === 'all' ? 'selected' : ''}>${esc(t('All', '全部'))}</option>
           <option value="mcp" ${mcp.filter === 'mcp' ? 'selected' : ''}>MCP</option>
           <option value="cli" ${mcp.filter === 'cli' ? 'selected' : ''}>CLI</option>
         </select>
         <input class="input" id="tbMcpSearch" value="${esc(mcp.search)}" placeholder="${esc(t('Search', '搜索'))}" style="width:120px;height:28px" />
         <button class="btn btn-icon" id="tbMcpRefresh" title="${esc(t('Refresh', '刷新'))}">${icon('refresh')}</button>
         <button class="btn btn-icon" id="tbMcpCfg" title="${esc(t('Settings', '设置'))}">${icon('settings')}</button>
         <button class="btn btn-icon" id="tbMcpAdd" style="background:#3B82F6;border-color:#3B82F6;color:#FFF" title="${esc(t('Add MCP server', '添加 MCP 服务'))}">${icon('plus')}</button>`,
        (_st, ct) => {
          ct.querySelector('#tbMcpFilter').onchange = (e) => { mcp.filter = e.target.value; renderMcpShare(host, opts); };
          ct.querySelector('#tbMcpSearch').oninput = (e) => { mcp.search = e.target.value; renderBody(); };
          ct.querySelector('#tbMcpRefresh').onclick = () => notify(t('Refreshed MCP servers & AI client configs', '已刷新 MCP 服务与 AI 客户端配置'), 'info');
          ct.querySelector('#tbMcpCfg').onclick = (e) => {
            showPopover(e.currentTarget, {
              width: 520,
              bodyHtml: `
                <div class="row-between" style="margin-bottom:14px">
                  <span style="font-size:14.5px;font-weight:600;color:#F3F4F6">${esc(t('Settings', '设置'))}</span>
                  <button class="icon-mini-btn" id="popMcpClose" title="${esc(t('Close', '关闭'))}">✕</button>
                </div>
                <div class="row-between" style="margin-bottom:14px">
                  <span style="font-size:13px;color:#D1D5DB">${esc(t('Virtual Network Port Range', '组网端口段'))}</span>
                  <input class="input" id="popMcpPorts" value="${esc(mcp.portRange)}" style="width:140px;font-family:var(--font-mono)" />
                </div>
                <label class="row-between" style="margin-bottom:16px;cursor:pointer">
                  <span style="font-size:13px;color:#D1D5DB">${esc(t('Show local CLI tools', '显示本机命令行工具'))}</span>
                  <input type="checkbox" id="popMcpShowCli" ${mcp.showLocalClis ? 'checked' : ''} style="accent-color:#C026D3;width:15px;height:15px" />
                </label>
                <div style="font-size:12.5px;color:#9CA3AF;margin-bottom:10px">${esc(t('Visible Apps in List', '列表中显示的应用'))}</div>
                <div style="display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:10px 12px" id="popMcpAppsGrid">
                  ${ALL_APPS.map(a => `
                    <label class="row" style="gap:7px;cursor:pointer;font-size:12.5px;color:${a.installed ? '#E5E7EB' : '#8E929F'}">
                      <input type="checkbox" data-app="${a.id}" ${mcp.visibleApps[a.id] ? 'checked' : ''} style="accent-color:#C026D3" />
                      <span>${esc(a.label)}${a.installed ? '' : esc(t(' (not installed)', '（未安装）'))}</span>
                    </label>
                  `).join('')}
                </div>
              `,
              onMount: (pop, close) => {
                pop.querySelector('#popMcpClose').onclick = close;
                pop.querySelector('#popMcpPorts').oninput = (ev) => { mcp.portRange = ev.target.value; saveState(); };
                pop.querySelector('#popMcpShowCli').onchange = (ev) => { mcp.showLocalClis = ev.target.checked; saveState(); renderBody(); };
                pop.querySelectorAll('[data-app]').forEach(chk => {
                  chk.onchange = () => {
                    mcp.visibleApps[chk.dataset.app] = chk.checked;
                    saveState();
                    renderBody();
                  };
                });
              }
            });
          };
          ct.querySelector('#tbMcpAdd').onclick = () => {
            const port = 65001 + mcp.services.length;
            mcp.services.push({
              id: 's-' + Date.now(),
              name: `custom-mcp-${mcp.services.length + 1}`,
              meta: '5 tools',
              metaZh: '5 个工具',
              addr: `10.10.0.1:${port}`,
              kind: 'mcp',
              checks: { claude: false, codex: false, agy: true, opencode: false }
            });
            saveState();
            renderMcpShare(host, opts);
            notify(t('Added new MCP service', '已添加新的 MCP 服务'), 'success');
          };
        }
      );
    }

    host.innerHTML = '';
    const card = document.createElement('div');
    card.className = 'card fill-card';
    card.style.padding = '14px 16px';
    host.appendChild(card);

    function renderBody() {
      const q = (mcp.search || '').trim().toLowerCase();
      const kindRank = (s) => {
        if (s.kind === 'shell') return 0;
        if (s.kind === 'cli') return 3;
        return s.transport === 'http' ? 1 : 2;
      };
      const dotLetter = (s) => {
        if (s.kind === 'shell') return '';
        if (s.kind === 'cli') return 'C';
        return s.transport === 'http' ? 'H' : 'S';
      };
      const rows = mcp.services.filter(s => {
        if (s.kind === 'cli' && !mcp.showLocalClis) return false;
        if (mcp.filter !== 'all' && s.kind !== mcp.filter) return false;
        if (!q) return true;
        return `${s.name} ${s.meta} ${s.addr}`.toLowerCase().includes(q);
      }).sort((a, b) => (kindRank(a) - kindRank(b)) || a.name.localeCompare(b.name));

      const visibleClients = mcp.clients.filter(c => mcp.visibleApps[c.id] !== false);
      const gridCols = `minmax(210px, 1.8fr) repeat(${visibleClients.length}, 38px) 150px 56px`;

      const counts = {};
      for (const c of visibleClients) {
        counts[c.id] = mcp.services.filter(s => s.checks && s.checks[c.id]).length;
      }

      card.innerHTML = `
        <div class="mcp-table-grid" style="grid-template-columns:${gridCols};padding:4px 10px 10px;border-bottom:1px solid #2A2A32;font-size:12px;color:#9CA3AF;flex-shrink:0">
          <div>${esc(t(`Service · ${rows.length}`, `服务名称 · ${rows.length}`))}</div>
          ${visibleClients.map(c => `
            <div class="mcp-client-head" title="${esc(c.label)}">
              <span class="mcp-client-badge" style="color:${c.color}">${c.glyph}</span>
              <span>${counts[c.id]}</span>
            </div>
          `).join('')}
          <div style="text-align:right">${esc(t('Address', '地址'))}</div>
          <div style="text-align:center">${esc(t('Actions', '操作'))}</div>
        </div>
        <div class="stack scroll-area" style="gap:8px;margin-top:10px;padding-right:4px" id="mcpRows"></div>
      `;

      const list = card.querySelector('#mcpRows');
      for (const s of rows) {
        const letter = dotLetter(s);
        const dotHtml = letter
          ? `<span style="width:16px;height:16px;border-radius:50%;background:#34D399;color:#111116;font-size:10px;font-weight:700;display:inline-flex;align-items:center;justify-content:center;flex-shrink:0">${letter}</span>`
          : `<span style="width:8px;height:8px;border-radius:50%;background:#34D399;flex-shrink:0"></span>`;
        const el = document.createElement('div');
        el.className = 'mcp-table-grid';
        el.style.cssText = `grid-template-columns:${gridCols};padding:12px 10px;background:#1A1A1E;border:1px solid #2A2A32;border-radius:8px;flex-shrink:0`;
        el.innerHTML = `
          <div class="row" style="gap:8px;min-width:0">
            ${dotHtml}
            <span style="font-weight:600;color:#F3F4F6;white-space:nowrap">${esc(s.name)}</span>
            <span style="font-size:12px;color:#8E929F;white-space:nowrap;overflow:hidden;text-overflow:ellipsis">${esc(t(s.meta, s.metaZh || s.meta))}</span>
          </div>
          ${visibleClients.map(c => {
            if (!s.checks) return '<div></div>';
            const on = !!s.checks[c.id];
            return `<div class="mcp-check-cell"><button class="mcp-checkbox ${on ? 'checked' : ''}" data-sid="${s.id}" data-cid="${c.id}" title="${esc(c.label)}">${on ? '✓' : ''}</button></div>`;
          }).join('')}
          <div style="text-align:right;font-family:var(--font-mono);font-size:12.5px;color:#9CA3AF">${esc(s.addr)}</div>
          <div style="display:flex;justify-content:center"><button class="btn btn-icon" data-more="${s.id}">${icon('more')}</button></div>
        `;
        el.querySelectorAll('.mcp-checkbox').forEach(btn => {
          btn.onclick = () => {
            const svc = mcp.services.find(x => x.id === btn.dataset.sid);
            if (!svc || !svc.checks) return;
            const cid = btn.dataset.cid;
            svc.checks[cid] = !svc.checks[cid];
            saveState();
            renderBody();
            notify(svc.checks[cid]
              ? t(`Synced ${svc.name} to ${cid} (hot-loaded via Gateway)`, `已同步 ${svc.name} 到 ${cid}（网关热加载）`)
              : t(`Removed ${svc.name} from ${cid}`, `已从 ${cid} 移除 ${svc.name}`), 'success');
          };
        });
        el.querySelector('[data-more]').onclick = () => notify(`${s.name} · ${s.addr}`, 'info');
        list.appendChild(el);
      }
    }

    renderBody();
  }

  // ===================== 2. PEER SPEED TEST (Screenshot 7 + History Popover) =====================
  function renderPeerSpeedTest(host, opts = {}) {
    const st = State.plugins.speedTest;
    if (!opts.detached) setTitleBar('', '');

    host.innerHTML = '';
    const wrap = document.createElement('div');
    wrap.className = 'fill-page';

    // Top Peer Card (fixed)
    const peerCard = document.createElement('div');
    peerCard.className = 'card';
    peerCard.style.cssText = 'padding:14px 18px;flex-shrink:0';
    peerCard.innerHTML = `
      <div class="row-between" style="margin-bottom:12px">
        <span style="font-size:14.5px;font-weight:600;color:#F3F4F6">${esc(t('Network Speed Test', '网络测速'))}</span>
        <div class="row" style="gap:8px">
          <button class="btn btn-icon" id="btnStRefresh" title="${esc(t('Refresh', '刷新'))}">${icon('refresh')}</button>
          <button class="btn btn-sm" id="btnStHistory">${icon('doc')} ${esc(t('History', '测速记录'))}</button>
        </div>
      </div>
      <div class="row-between" style="padding:11px 14px;background:#1A1A1E;border:1px solid #2A2A32;border-radius:8px">
        <div>
          <div class="row" style="gap:8px">
            <span style="width:7px;height:7px;border-radius:50%;background:#22C55E"></span>
            <span style="font-weight:600;color:#F3F4F6">${esc(st.network)} · ${esc(st.peer)}</span>
          </div>
          <div style="font-size:12px;color:#8E929F;margin-top:2px;padding-left:15px">${esc(st.mode)} · ${st.rtt} ms</div>
        </div>
        <button class="btn btn-sm" id="btnToggleTest" style="color:#60A5FA;border-color:transparent;background:transparent">
          ${esc(st.running ? t('Testing...', '测速中') : t('Start Test', '开始测速'))}
        </button>
      </div>
    `;
    peerCard.querySelector('#btnStRefresh').onclick = () => notify(t('Refreshed available peers', '已刷新可测速节点'), 'info');
    peerCard.querySelector('#btnStHistory').onclick = (e) => {
      showPopover(e.currentTarget, {
        width: 520,
        bodyHtml: `
          <div class="row-between" style="margin-bottom:12px;flex-shrink:0">
            <span style="font-size:14.5px;font-weight:600;color:#F3F4F6">${esc(t('History', '测速记录'))}</span>
            <button class="btn btn-sm" id="popStClear">${esc(t('Clear', '清空'))}</button>
          </div>
          <div style="display:grid;grid-template-columns:1.3fr 1fr 1fr 1fr 22px;padding:6px 8px;font-size:12px;color:#9CA3AF;border-bottom:1px solid #2A2A32;flex-shrink:0">
            <div>${esc(t('Peer', '节点'))}</div>
            <div>↑ ${esc(t('Upload', '上行'))}</div>
            <div>↓ ${esc(t('Download', '下行'))}</div>
            <div>${esc(t('Time', '时间'))}</div>
            <div></div>
          </div>
          <div class="stack scroll-area" style="gap:2px;max-height:300px;margin-top:4px" id="popStRows">
            ${st.history.length ? st.history.map(h => `
              <div style="display:grid;grid-template-columns:1.3fr 1fr 1fr 1fr 22px;padding:9px 8px;font-size:12.5px;border-bottom:1px solid #24242C;align-items:center">
                <div style="color:#E5E7EB">${esc(h.peer)}</div>
                <div style="color:#60A5FA">↑ ${esc(h.up)}</div>
                <div style="color:#34D399">↓ ${esc(h.down)}</div>
                <div style="color:#9CA3AF">${esc(h.time)}</div>
                <div style="color:#6B7280;text-align:right">⌄</div>
              </div>
            `).join('') : `<div style="padding:24px;text-align:center;color:#6B7280">${esc(t('No speed test records', '暂无测速记录'))}</div>`}
          </div>
        `,
        onMount: (pop, close) => {
          pop.querySelector('#popStClear').onclick = () => {
            st.history = [];
            saveState();
            close();
            notify(t('Speed test history cleared', '已清空测速记录'), 'info');
          };
        }
      });
    };
    peerCard.querySelector('#btnToggleTest').onclick = () => {
      st.running = !st.running;
      if (st.running) st.sec = 4;
      saveState();
      renderPeerSpeedTest(host, opts);
    };
    wrap.appendChild(peerCard);

    // Live Test Card (fills remaining height; scrolls internally if needed)
    const curUp = st.upSamples[st.upSamples.length - 1] || 248;
    const pct = Math.min(100, Math.round((st.sec / 15) * 100));
    const chartPts = st.upSamples.map((v, i) => `${Math.round((i / 14) * 560)},${Math.round(85 - (v / 320) * 70)}`).join(' ');

    const testCard = document.createElement('div');
    testCard.className = 'card fill-card';
    testCard.style.padding = '16px 18px';
    testCard.innerHTML = `
      <div class="row-between" style="margin-bottom:10px">
        <div>
          <div style="font-weight:600;color:#F3F4F6">${esc(t(`Upload phase · ${st.sec} / 15 s`, `上传阶段 · ${st.sec} / 15 秒`))}</div>
          <div style="font-size:12px;color:#8E929F">${esc(st.peer)} · ${esc(st.mode)} · ${esc(t('Single thread', '单线程'))}</div>
        </div>
        <button class="btn btn-sm" id="btnStopSt">${esc(st.running ? t('Stop', '停止') : t('Run Again', '重新测速'))}</button>
      </div>
      <div style="height:4px;background:#2A2A32;border-radius:99px;overflow:hidden;margin-bottom:14px">
        <div style="width:${pct}%;height:100%;background:linear-gradient(90deg,#A855F7,#C026D3)"></div>
      </div>

      <div style="background:#1A1A1E;border:1px solid #2A2A32;border-radius:8px;padding:16px;margin-bottom:14px">
        <div style="display:grid;grid-template-columns:1fr 1fr;gap:16px">
          <div>
            <div style="font-size:12px;color:#9CA3AF;margin-bottom:4px">${esc(t('Live Upload', '实时上传'))}</div>
            <div><span style="font-size:28px;font-weight:700;color:#60A5FA">${curUp}</span> <span style="font-size:13px;color:#9CA3AF">Mbps</span></div>
            <div style="font-size:12px;color:#6B7280;margin-top:4px">${esc(t(`Latency ${st.rtt} ms · Jitter ${st.jitter} ms`, `延迟 ${st.rtt} ms · 抖动 ${st.jitter} ms`))}</div>
          </div>
          <div>
            <div style="font-size:12px;color:#9CA3AF;margin-bottom:4px">${esc(t('Live Download', '实时下载'))}</div>
            <div style="font-size:28px;font-weight:700;color:#34D399">—</div>
          </div>
        </div>
      </div>

      <div style="margin-bottom:12px">
        <div class="row-between" style="font-size:12px;color:#9CA3AF;margin-bottom:8px">
          <span>${esc(st.peer)} · ${esc(t(`Latency ${st.rtt} ms · Peak ↑ 268 Mbps`, `延迟 ${st.rtt} ms · 峰值 ↑ 268 Mbps`))}</span>
          <span><span style="color:#60A5FA">↑ ${esc(t('Upload', '上传'))} ${curUp} Mbps</span> &nbsp; <span style="color:#34D399">↓ ${esc(t('Download', '下载'))}</span></span>
        </div>
        <svg viewBox="0 0 580 100" style="width:100%;height:96px;display:block">
          <line x1="0" y1="25" x2="580" y2="25" stroke="#2A2A32" stroke-dasharray="3 3"/>
          <line x1="0" y1="55" x2="580" y2="55" stroke="#2A2A32" stroke-dasharray="3 3"/>
          <line x1="0" y1="85" x2="580" y2="85" stroke="#2A2A32"/>
          <polyline fill="none" stroke="#3B82F6" stroke-width="2" points="${chartPts}"/>
        </svg>
      </div>

      <div style="display:grid;grid-template-columns:repeat(3,1fr);gap:12px;padding-top:10px;border-top:1px solid #2A2A32">
        <div>
          <div style="font-size:12px;color:#8E929F">${esc(t('Sent', '已发送'))}</div>
          <div style="font-size:16px;font-weight:600;color:#F3F4F6;margin-top:2px">${st.sentMb} MB</div>
        </div>
        <div>
          <div style="font-size:12px;color:#8E929F">${esc(t('Received', '已接收'))}</div>
          <div style="font-size:16px;font-weight:600;color:#F3F4F6;margin-top:2px">-</div>
        </div>
        <div>
          <div style="font-size:12px;color:#8E929F">${esc(t('Last 5s avg', '后 5 秒均值'))}</div>
          <div style="font-size:16px;font-weight:600;color:#F3F4F6;margin-top:2px">↑ - ↓ -</div>
        </div>
      </div>
    `;
    testCard.querySelector('#btnStopSt').onclick = () => {
      st.running = !st.running;
      saveState();
      renderPeerSpeedTest(host, opts);
    };
    wrap.appendChild(testCard);
    host.appendChild(wrap);
  }

  // ===================== 3. EASYTIER SERVER MANAGER (Screenshot 12) =====================
  function renderRemoteEasyTier(host, opts = {}) {
    const rm = State.plugins.remoteServer;
    const srv = rm.servers.find(s => s.id === rm.selectedId) || rm.servers[0];

    if (!opts.detached) {
      setTitleBar(
        `<span class="chip" style="background:rgba(34,197,94,0.14);color:#22C55E;border:1px solid rgba(34,197,94,0.35)">${icon('checkCircle')} ${esc(t(`Running · ${srv.version} · ${srv.peers} peers`, `运行中 · ${srv.version} · ${srv.peers} 个节点`))}</span>`,
        `<select class="select" id="tbSrvSel" style="height:28px;padding:0 10px">
           ${rm.servers.map(s => `<option value="${esc(s.id)}" ${s.id === srv.id ? 'selected' : ''}>${esc(s.name)}</option>`).join('')}
         </select>
         <button class="btn btn-icon" id="tbSrvAdd" title="${esc(t('Add server', '添加服务器'))}">${icon('plus')}</button>
         <button class="btn btn-icon" id="tbSrvCfg" title="${esc(t('Server settings', '服务器设置'))}">${icon('settings')}</button>`,
        (_st, ct) => {
          ct.querySelector('#tbSrvSel').onchange = (e) => { rm.selectedId = e.target.value; renderRemoteEasyTier(host, opts); };
          ct.querySelector('#tbSrvAdd').onclick = () => notify(t('Add SSH server dialog (demo)', '添加 SSH 服务器（演示）'), 'info');
          ct.querySelector('#tbSrvCfg').onclick = () => notify(`${srv.name} (${srv.host}) · EasyTier ${srv.version}`, 'info');
        }
      );
    }

    host.innerHTML = '';
    const card = document.createElement('div');
    card.className = 'card fill-card';
    card.style.padding = '0';
    card.innerHTML = `
      <div class="tabs-bar" style="padding:0 18px;border-bottom:1px solid #2A2A32;flex-shrink:0">
        <button class="tab-btn ${rm.tab === 'advanced' ? 'active' : ''}" data-stab="advanced">${esc(t('Advanced', '高级设置'))}</button>
        <button class="tab-btn ${rm.tab === 'logs' ? 'active' : ''}" data-stab="logs">${esc(t('Logs', '运行日志'))}</button>
      </div>
      <div id="srvTabBody" class="fill-card" style="padding:16px 20px"></div>
    `;
    card.querySelectorAll('[data-stab]').forEach(b => {
      b.onclick = () => { rm.tab = b.dataset.stab; renderRemoteEasyTier(host, opts); };
    });

    const body = card.querySelector('#srvTabBody');
    if (rm.tab === 'logs') {
      body.innerHTML = `<pre class="scroll-area" style="margin:0;padding:14px;background:#111114;border:1px solid #2A2A32;border-radius:8px;font-family:var(--font-mono);font-size:12px;line-height:1.6;color:#D1D5DB">${esc(srv.logs.join('\n'))}</pre>`;
    } else {
      window.ETCorePages.renderAdvancedForm(body, srv, () => renderRemoteEasyTier(host, opts));
      const footer = document.createElement('div');
      footer.className = 'row-between';
      footer.style.cssText = 'margin-top:14px;padding-top:14px;border-top:1px solid #2A2A32;flex-shrink:0';
      footer.innerHTML = `
        <button class="btn btn-accent" id="srvBtnSave">${esc(t('Save Config', '保存配置'))}</button>
        <button class="btn" id="srvBtnToml">${esc(t('Edit TOML', '文件编辑'))}</button>
      `;
      footer.querySelector('#srvBtnSave').onclick = () => notify(t(`Saved config and restarted ${srv.name}`, `已保存配置并重启 ${srv.name}`), 'success');
      footer.querySelector('#srvBtnToml').onclick = () => showModal({
        title: `${srv.name} · easytier.toml`,
        bodyHtml: `<pre style="margin:0;font-family:var(--font-mono);font-size:12px;color:#D1D5DB">listeners = [\n${srv.listeners.map(l => `  "${l}"`).join(',\n')}\n]</pre>`,
        footerButtons: [{ label: t('Close', '关闭'), className: 'btn-accent' }]
      });
      body.appendChild(footer);
    }

    host.appendChild(card);
  }

  window.ETToolPlugins = {
    renderMcpShare,
    renderPeerSpeedTest,
    renderRemoteEasyTier
  };
})();
