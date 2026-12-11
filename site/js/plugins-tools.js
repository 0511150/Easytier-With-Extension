// Faithful 1:1 replicas of McpShare, PeerSpeedTest, RemoteEasyTier (matching BuildSchema + DeclarativePluginRenderer)
(function () {
  const { State, buildToml } = window.ETState;
  const { icon, esc, notify, showModal, showContextMenu, showGlobalConsent } = window.ETUI;

  const AI_APPS = ['Antigravity', 'Claude Code', 'Codex'];

  // ===================== 5. MCP 共享 (McpShareApp.Ui.cs BuildSections) =====================
  // Exact match to screenshot: compact top toolbar + full-height list card with search & dark rows
  // having dot + bold name + muted "peer · detail" on left, 3 square app checkboxes + monospace ip:port + ⋯ button on right.
  function renderMcpShare(host) {
    const ms = State.mcpShare;
    const page = document.createElement('div');
    page.className = 'page-fill';

    const summaryText = ms.tab === 'network'
      ? `组网内 ${ms.networkServers.length} 个服务`
      : ms.tab === 'cli'
        ? `${ms.cliTools.length} 个命令行工具`
        : `本机 ${ms.localServers.length} 个 MCP`;

    const bar = document.createElement('div');
    bar.className = 'toolbar-card';
    bar.innerHTML = `
      <span style="color:#9CA3AF;font-size:13px">${esc(summaryText)}</span>
      <div class="row">
        <select class="select" id="mcpTabSel">
          <option value="local" ${ms.tab === 'local' ? 'selected' : ''}>本机 MCP</option>
          <option value="network" ${ms.tab === 'network' ? 'selected' : ''}>组网内的 MCP</option>
          <option value="cli" ${ms.tab === 'cli' ? 'selected' : ''}>命令行工具</option>
        </select>
        <button class="btn btn-icon btn-sm" id="mcpRefresh" title="刷新">${icon('refresh')}</button>
        <button class="btn btn-icon btn-sm" id="mcpSettings" title="设置">${icon('settings')}</button>
        ${ms.tab === 'cli' ? `<button class="btn btn-sm" id="mcpAudit">${icon('doc')} 调用记录</button>` : ''}
        ${ms.tab !== 'network' ? `<button class="btn btn-sm btn-plugin-accent" id="mcpAdd">${icon('plus')} 添加</button>` : ''}
      </div>
    `;
    page.appendChild(bar);

    const card = document.createElement('div');
    card.className = 'card card-fill';
    card.innerHTML = `
      <input class="input input-full" id="mcpSearch" placeholder="搜索名称、命令或地址" value="${esc(ms.search)}" style="margin-bottom:10px" />
      <div id="mcpRows" style="flex:1;min-height:0;overflow-y:auto;display:flex;flex-direction:column;gap:8px"></div>
    `;

    const rowsEl = card.querySelector('#mcpRows');
    const showToolsModal = (name, count) => {
      const sample = ['shell', 'read_file', 'write_file', 'list_dir', 'search_code', 'get_status'].slice(0, Math.min(6, count));
      showModal({
        title: `${name}（${count} 个工具）`,
        bodyHtml: sample.map(t => `<div class="item-row"><span style="font-family:var(--font-mono);color:#93C5FD">${esc(t)}</span><span style="font-size:12px;color:#9CA3AF">MCP Tool</span></div>`).join(''),
        footerButtons: [{ label: '关闭' }]
      });
    };

    const renderRows = () => {
      const q = ms.search.trim().toLowerCase();
      rowsEl.innerHTML = '';

      if (ms.tab === 'network') {
        const items = ms.networkServers.filter(s => !q || s.name.toLowerCase().includes(q) || s.peer.toLowerCase().includes(q) || s.endpoint.includes(q));
        for (const s of items) {
          const row = document.createElement('div');
          row.className = 'mcp-row';
          row.innerHTML = `
            <div class="row" style="min-width:0;flex:1;gap:10px">
              <span class="item-dot" style="background:${s.dot}"></span>
              <span style="font-weight:600;color:#F3F4F6;font-size:14px">${esc(s.name)}</span>
              <span style="font-size:12.5px;color:#9CA3AF">${esc(s.peer)} · ${esc(s.detail)}</span>
            </div>
            <div class="row" style="gap:10px">
              ${s.access === 'granted'
                ? `<div class="mcp-app-checks">
                     ${AI_APPS.map(app => {
                       const ck = s.apps.includes(app);
                       return `<button class="mcp-sq-check ${ck ? 'checked' : ''}" data-app="${esc(app)}" title="${esc(app)}：${ck ? '已写入配置，点击移除' : '点击一键写入 MCP 配置'}">${ck ? '✓' : ''}</button>`;
                     }).join('')}
                   </div>`
                : `<button class="btn btn-sm btn-plugin-accent" data-req>申请</button>`
              }
              <span style="font-family:var(--font-mono);font-size:12.5px;color:#9CA3AF;min-width:118px;text-align:right">${esc(s.endpoint)}</span>
              <button class="mcp-more-btn" data-more title="更多">${icon('more')}</button>
            </div>
          `;
          row.querySelectorAll('[data-app]').forEach(btn => {
            btn.onclick = () => {
              const app = btn.dataset.app;
              if (s.apps.includes(app)) {
                s.apps = s.apps.filter(a => a !== app);
                notify(`已从 ${app} 移除 ${s.name}`, 'info');
              } else {
                s.apps.push(app);
                notify(`已写入 ${app} 配置`, 'success');
              }
              renderRows();
            };
          });
          const reqBtn = row.querySelector('[data-req]');
          if (reqBtn) {
            reqBtn.onclick = () => {
              showGlobalConsent({
                title: 'MCP 访问请求',
                text: `向 ${s.peer} 申请访问 ${s.name}（${s.endpoint}）`,
                onAllow: () => { s.access = 'granted'; notify(`已获准访问 ${s.name}`, 'success'); renderRows(); }
              });
            };
          }
          row.querySelector('[data-more]').onclick = (e) => {
            e.stopPropagation();
            showContextMenu(e.clientX, e.clientY, [
              { label: `查看工具 (${s.tools})`, onClick: () => showToolsModal(s.name, s.tools) },
              { label: '复制地址', onClick: () => { navigator.clipboard?.writeText(`http://${s.endpoint}/mcp`).catch(() => {}); notify('已复制 MCP 地址', 'success'); } }
            ]);
          };
          rowsEl.appendChild(row);
        }
      } else if (ms.tab === 'local') {
        const items = ms.localServers.filter(s => !q || s.name.toLowerCase().includes(q) || s.detail.toLowerCase().includes(q));
        for (const s of items) {
          const row = document.createElement('div');
          row.className = 'mcp-row';
          row.innerHTML = `
            <div style="min-width:0;flex:1">
              <div class="row" style="gap:8px">
                <span class="item-dot" style="background:#3B82F6"></span>
                <span style="font-weight:600">${esc(s.name)}</span>
                <span style="font-size:12px;color:#9CA3AF">${esc(s.kind)} · ${s.tools} 个工具</span>
              </div>
              <div style="font-size:12px;color:#8E929F;font-family:var(--font-mono);margin-top:2px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${esc(s.detail)}</div>
            </div>
            <div class="row">
              <button class="btn btn-sm ${s.published ? 'btn-link' : 'btn-outline'}" data-pub>${s.published ? '停止发布' : '发布'}</button>
              <div class="mcp-app-checks" style="margin-right:4px">
                ${AI_APPS.map(app => {
                  const ck = s.apps.includes(app);
                  return `<button class="mcp-sq-check ${ck ? 'checked' : ''}" data-lapp="${esc(app)}" title="${esc(app)}">${ck ? '✓' : ''}</button>`;
                }).join('')}
              </div>
              <button class="mcp-more-btn" data-more>${icon('more')}</button>
            </div>
          `;
          row.querySelector('[data-pub]').onclick = () => {
            s.published = !s.published;
            notify(s.published ? `已发布 ${s.name}` : `已停止发布 ${s.name}`, 'info');
            renderRows();
          };
          row.querySelectorAll('[data-lapp]').forEach(btn => {
            btn.onclick = () => {
              const app = btn.dataset.lapp;
              s.apps = s.apps.includes(app) ? s.apps.filter(a => a !== app) : [...s.apps, app];
              renderRows();
            };
          });
          row.querySelector('[data-more]').onclick = (e) => {
            e.stopPropagation();
            showContextMenu(e.clientX, e.clientY, [
              { label: `查看工具 (${s.tools})`, onClick: () => showToolsModal(s.name, s.tools) },
              { sep: true },
              { label: '删除', danger: true, onClick: () => { ms.localServers = ms.localServers.filter(x => x.id !== s.id); renderRows(); } }
            ]);
          };
          rowsEl.appendChild(row);
        }
      } else {
        const items = ms.cliTools.filter(s => !q || s.name.toLowerCase().includes(q) || s.path.toLowerCase().includes(q));
        for (const s of items) {
          const row = document.createElement('div');
          row.className = 'mcp-row';
          row.innerHTML = `
            <div style="min-width:0;flex:1">
              <div class="row" style="gap:8px">
                <span class="item-dot" style="background:${s.published ? '#22C55E' : '#6B7280'}"></span>
                <span style="font-weight:600">${esc(s.name)}</span>
                <span style="font-size:12px;color:#9CA3AF">调用 ${s.calls} 次</span>
              </div>
              <div style="font-size:12px;color:#8E929F;font-family:var(--font-mono);margin-top:2px">${esc(s.path)}</div>
            </div>
            <button class="btn btn-sm ${s.published ? 'btn-link' : 'btn-outline'}" data-pub>${s.published ? '停止发布' : '发布'}</button>
          `;
          row.querySelector('[data-pub]').onclick = () => { s.published = !s.published; renderRows(); };
          rowsEl.appendChild(row);
        }
      }
    };

    bar.querySelector('#mcpTabSel').onchange = (e) => { ms.tab = e.target.value; renderMcpShare(host); };
    bar.querySelector('#mcpRefresh').onclick = () => notify('已刷新 MCP 服务列表', 'info');
    bar.querySelector('#mcpSettings').onclick = () => {
      showModal({
        title: 'MCP 共享设置',
        bodyHtml: `
          <div style="font-size:12.5px;color:#D1D5DB;line-height:1.6">已检测到本机 AI 应用：Antigravity 2.0、Claude Code、Codex、Kimi Code、OpenCode。</div>
          <div class="option-row"><span class="option-label">新设备访问需弹窗同意</span><input type="checkbox" checked /></div>
        `,
        footerButtons: [{ label: '完成', className: 'btn-plugin-accent' }]
      });
    };
    const auditBtn = bar.querySelector('#mcpAudit');
    if (auditBtn) {
      auditBtn.onclick = () => showModal({
        title: '命令行调用记录',
        bodyHtml: ms.auditLogs.map(l => `<div class="item-row"><div><div style="font-family:var(--font-mono);font-size:12.5px">${esc(l.cmd)}</div><div style="font-size:11.5px;color:#9CA3AF">${esc(l.time)} · ${esc(l.peer)} · ${esc(l.tool)} · ${l.ms} ms</div></div><span class="chip success">exit ${l.exit}</span></div>`).join(''),
        footerButtons: [{ label: '关闭' }]
      });
    }
    const addBtn = bar.querySelector('#mcpAdd');
    if (addBtn) {
      addBtn.onclick = () => showModal({
        title: ms.tab === 'cli' ? '添加命令行工具' : '添加 MCP',
        bodyHtml: `
          <div class="option-row"><span class="option-label">名称</span><input class="input input-wide" id="mNewName" value="${ms.tab === 'cli' ? 'Docker CLI' : 'github-mcp'}" /></div>
          <div class="option-row"><span class="option-label">${ms.tab === 'cli' ? '可执行文件' : '命令或地址'}</span><input class="input input-wide" id="mNewCmd" value="${ms.tab === 'cli' ? 'docker' : 'http://127.0.0.1:8080/mcp'}" /></div>
        `,
        footerButtons: [
          { label: '取消' },
          {
            label: '添加', className: 'btn-plugin-accent',
            onClick: (c) => {
              const name = c.querySelector('#mNewName').value.trim();
              const cmd = c.querySelector('#mNewCmd').value.trim();
              if (!name) return;
              if (ms.tab === 'cli') ms.cliTools.push({ id: 'cli' + Date.now(), name, path: cmd, published: false, calls: 0 });
              else ms.localServers.push({ id: 'lm' + Date.now(), name, kind: cmd.startsWith('http') ? 'http' : 'stdio', detail: cmd, tools: 4, published: false, apps: ['Antigravity'], status: 'ok' });
              renderMcpShare(host);
            }
          }
        ]
      });
    }

    card.querySelector('#mcpSearch').oninput = (e) => { ms.search = e.target.value; renderRows(); };
    renderRows();
    page.appendChild(card);
    host.innerHTML = '';
    host.appendChild(page);
  }

  // ===================== 6. 对端测速 (PeerSpeedTest/SpeedTestUi.cs ModernSections) =====================
  // Real UI: Section 1 "网络测速" with header buttons (刷新节点 + 测速记录 overlay) and item_list of peers with "测速" button;
  // Section 2 "console" (Fill) only shown when running/completed, with activity bar, 4 metrics, and dual-line SVG chart (Up #3B82F6, Down #34D399)!
  let speedTimer = null;
  function renderPeerSpeedTest(host) {
    const st = State.speedTest;
    if (st.curveExpanded === undefined) st.curveExpanded = true;
    const page = document.createElement('div');
    page.className = 'page-fill';

    const peers = [
      { id: 'p1', name: 'Media-NAS-4K', ip: '10.12.0.10', net: '大流quic承载线路', route: 'P2P', rtt: '6.5 ms' },
      { id: 'p2', name: 'Game-Server-MC', ip: '10.11.0.2', net: '游戏kcp承载线路', route: 'P2P', rtt: '8.2 ms' },
      { id: 'p3', name: 'Home-Workstation', ip: '10.10.0.2', net: '私有网路', route: 'P2P', rtt: '11.4 ms' },
      { id: 'p4', name: 'Home-Ubuntu-Lab', ip: '10.10.0.5', net: '私有网路', route: 'RELAY', rtt: '36.2 ms' }
    ];

    const startTest = (peer, streams) => {
      clearInterval(speedTimer);
      st.targetPeer = `${peer.name} (${peer.ip})`;
      st.streams = streams;
      st.running = true;
      st.completed = false;
      st.curveExpanded = true;
      st.progress = 0;
      st.upPoints = [];
      st.downPoints = [];
      const base = streams === 'multi' ? 460 : 230;
      renderPeerSpeedTest(host);
      speedTimer = setInterval(() => {
        st.progress += 10;
        const isUp = st.progress <= 50;
        st.phase = isUp ? '上行测速中' : '下行测速中';
        const val = +(base + (Math.random() - 0.35) * 90).toFixed(1);
        if (isUp) { st.upPoints.push(val); st.metrics.up = val; }
        else { st.downPoints.push(val); st.metrics.down = val; }
        st.metrics.rtt = +(5 + Math.random() * 7).toFixed(1);
        st.metrics.jitter = +(0.3 + Math.random() * 0.7).toFixed(1);
        if (st.progress >= 100) {
          clearInterval(speedTimer);
          st.running = false;
          st.completed = true;
          st.history.unshift({
            id: 'st' + Date.now(),
            time: new Date().toTimeString().slice(0, 5),
            peer: st.targetPeer,
            mode: streams === 'multi' ? '多线程 (4)' : '单线程',
            rtt: st.metrics.rtt + ' ms',
            jitter: st.metrics.jitter + ' ms',
            down: st.metrics.down + ' Mbps',
            up: st.metrics.up + ' Mbps',
            expanded: false
          });
          notify('测速完成', 'success');
        }
        if (State.activeRoute === 'plugin:peer-speedtest') renderPeerSpeedTest(host);
      }, 260);
    };

    // Section 1: 网络测速
    const speedCard = document.createElement('div');
    speedCard.className = 'card';
    speedCard.innerHTML = `
      <div class="card-header">
        <div class="card-title">网络测速</div>
        <div class="row">
          <button class="btn btn-icon btn-sm" id="stRefresh" title="刷新节点">${icon('refresh')}</button>
          <button class="btn btn-sm" id="stHistBtn">${icon('doc')} 测速记录</button>
        </div>
      </div>
      <div id="stPeerList" style="display:flex;flex-direction:column;gap:8px"></div>
    `;
    const listEl = speedCard.querySelector('#stPeerList');
    const visiblePeers = st.running ? peers.filter(p => st.targetPeer.startsWith(p.name)) : peers;
    for (const p of visiblePeers) {
      const row = document.createElement('div');
      row.className = 'item-row';
      row.innerHTML = `
        <div class="row" style="gap:10px">
          <span style="font-weight:600">${esc(p.name)}</span>
          <span style="font-family:var(--font-mono);font-size:12px;color:#9CA3AF">${esc(p.ip)}</span>
          <span class="chip">${esc(p.net)}</span>
          <span class="chip ${p.route === 'P2P' ? 'success' : 'warning'}">${esc(p.route)}</span>
          <span style="font-size:12px;color:#9CA3AF">${esc(p.rtt)}</span>
        </div>
        <div class="row">
          <button class="btn btn-sm btn-plugin-accent" data-run="multi" ${st.running ? 'disabled' : ''}>测速</button>
          <button class="btn btn-sm" data-run="single" ${st.running ? 'disabled' : ''} title="单线程测速">单线程</button>
        </div>
      `;
      row.querySelector('[data-run="multi"]').onclick = () => startTest(p, 'multi');
      row.querySelector('[data-run="single"]').onclick = () => startTest(p, 'single');
      listEl.appendChild(row);
    }

    speedCard.querySelector('#stRefresh').onclick = () => notify('已刷新可测速节点', 'info');
    speedCard.querySelector('#stHistBtn').onclick = () => {
      showModal({
        title: '测速记录',
        wide: true,
        bodyHtml: `
          <table class="et-table">
            <thead><tr><th>节点</th><th>↑ 上行</th><th>↓ 下行</th><th>时间</th></tr></thead>
            <tbody>
              ${st.history.map(h => `
                <tr>
                  <td><strong>${esc(h.peer)}</strong><div style="font-size:11.5px;color:#9CA3AF">${esc(h.mode)} · 延迟 ${esc(h.rtt)} · 抖动 ${esc(h.jitter)}</div></td>
                  <td style="font-family:var(--font-mono);color:#60A5FA">${esc(h.up)}</td>
                  <td style="font-family:var(--font-mono);color:#34D399">${esc(h.down)}</td>
                  <td style="color:#9CA3AF">${esc(h.time)}</td>
                </tr>
              `).join('')}
            </tbody>
          </table>
        `,
        footerButtons: [
          { label: '清空', className: 'btn-danger', onClick: () => { st.history = []; notify('已清空测速记录', 'info'); } },
          { label: '关闭', className: 'btn-plugin-accent' }
        ]
      });
    };
    page.appendChild(speedCard);

    // Section 2: Console (Activity + Metrics + Dual-Line Chart)
    if (st.running || st.completed) {
      const con = document.createElement('div');
      con.className = 'card card-fill';
      const upPts = (st.upPoints && st.upPoints.length) ? st.upPoints : [280, 360, 420, 445, 448];
      const dnPts = (st.downPoints && st.downPoints.length) ? st.downPoints : [310, 420, 490, 515, 512];
      const maxV = Math.max(550, ...upPts, ...dnPts) * 1.1;
      const toPoly = (arr) => arr.map((v, i) => `${(i / Math.max(1, arr.length - 1)) * 680},${128 - (v / maxV) * 112}`).join(' ');

      con.innerHTML = `
        <div class="row-between" style="margin-bottom:10px">
          <div>
            <div style="font-weight:600">${esc(st.targetPeer)} · ${st.running ? `${st.phase} (${st.progress}%)` : '测速完成'}</div>
            ${st.running ? `<div class="progress-bar" style="width:240px"><div class="progress-fill" style="width:${st.progress}%"></div></div>` : ''}
          </div>
          <div class="row">
            <button class="btn btn-sm" id="stTogCurve">${st.curveExpanded ? '收起曲线' : '查看曲线'}</button>
            ${st.running
              ? `<button class="btn btn-sm btn-danger" id="stStop">停止</button>`
              : `<button class="btn btn-sm" id="stCloseCon">关闭</button>`}
          </div>
        </div>
        <div class="stat-grid" style="margin-bottom:10px">
          <div class="stat-tile"><div class="stat-tile-label">延迟 (RTT)</div><div class="stat-tile-val">${st.metrics.rtt} <span style="font-size:12px">ms</span></div></div>
          <div class="stat-tile"><div class="stat-tile-label">抖动</div><div class="stat-tile-val">${st.metrics.jitter} <span style="font-size:12px">ms</span></div></div>
          <div class="stat-tile"><div class="stat-tile-label">↑ 上行</div><div class="stat-tile-val" style="color:#3B82F6">${st.metrics.up} <span style="font-size:12px">Mbps</span></div></div>
          <div class="stat-tile"><div class="stat-tile-label">↓ 下行</div><div class="stat-tile-val" style="color:#34D399">${st.metrics.down} <span style="font-size:12px">Mbps</span></div></div>
        </div>
        ${st.curveExpanded ? `
          <div class="chart-box" style="flex:1;min-height:140px">
            <div class="row" style="font-size:11.5px;color:#9CA3AF;margin-bottom:6px">
              <span style="color:#3B82F6">● ↑ 上行</span>
              <span style="color:#34D399">● ↓ 下行</span>
            </div>
            <svg viewBox="0 0 680 136" style="width:100%;height:136px;display:block">
              <line x1="0" y1="34" x2="680" y2="34" stroke="#282832" stroke-dasharray="4 4"/>
              <line x1="0" y1="84" x2="680" y2="84" stroke="#282832" stroke-dasharray="4 4"/>
              <polyline points="${toPoly(upPts)}" fill="none" stroke="#3B82F6" stroke-width="2.2" stroke-linejoin="round"/>
              <polyline points="${toPoly(dnPts)}" fill="none" stroke="#34D399" stroke-width="2.2" stroke-linejoin="round"/>
            </svg>
          </div>
        ` : ''}
      `;
      con.querySelector('#stTogCurve').onclick = () => { st.curveExpanded = !st.curveExpanded; renderPeerSpeedTest(host); };
      const stopBtn = con.querySelector('#stStop');
      if (stopBtn) stopBtn.onclick = () => { clearInterval(speedTimer); st.running = false; renderPeerSpeedTest(host); };
      const closeBtn = con.querySelector('#stCloseCon');
      if (closeBtn) closeBtn.onclick = () => { st.completed = false; renderPeerSpeedTest(host); };
      page.appendChild(con);
    }

    host.innerHTML = '';
    host.appendChild(page);
  }

  // ===================== 7. EasyTier 服务器管理 (RemoteEasyTier/RemoteUi.cs BuildSchema) =====================
  // Real UI: TopBarStatus shows green chip "运行中 · 2.3.1 · 4 个节点";
  // TopBarControls shows Server dropdown + "+" (添加服务器) + "⚙" (服务器设置);
  // Main Body is a single full-height network_config tabbed card (same 5 tabs as main app)!
  function renderRemoteEasyTier(host, opts = {}) {
    const rs = State.remoteServer;
    const srv = rs.servers.find(s => s.id === rs.selectedId) || rs.servers[0];
    const cfgTabs = ['普通设置', '高级设置', '端口转发', '访问控制', '运行日志'];
    if (!cfgTabs.includes(rs.cfgTab)) rs.cfgTab = '普通设置';

    if (opts.titleBarStatus) {
      opts.titleBarStatus.innerHTML = `
        <span class="titlebar-sep"></span>
        <span class="chip ${srv.serviceActive ? 'success' : 'warning'}" title="${esc(srv.user)}@${esc(srv.host)} · ${esc(srv.os)}">
          ${srv.serviceActive ? `运行中 · ${esc(srv.coreVer)} · 4 个节点` : `已停止 · ${esc(srv.coreVer)}`}
        </span>
      `;
    }
    if (opts.titleBarControls) {
      opts.titleBarControls.innerHTML = `
        <select class="select" id="tbRsSel" style="padding:4px 8px;font-size:12.5px">
          ${rs.servers.map(s => `<option value="${esc(s.id)}" ${s.id === srv.id ? 'selected' : ''}>${esc(s.name)}</option>`).join('')}
        </select>
        <button class="btn btn-icon btn-sm" id="tbRsAdd" title="添加服务器">${icon('plus')}</button>
        <button class="btn btn-icon btn-sm" id="tbRsSet" title="服务器设置">${icon('settings')}</button>
      `;
      opts.titleBarControls.querySelector('#tbRsSel').onchange = (e) => { rs.selectedId = e.target.value; renderRemoteEasyTier(host, opts); };
      opts.titleBarControls.querySelector('#tbRsAdd').onclick = () => {
        showModal({
          title: '添加服务器',
          bodyHtml: `
            <div class="option-row"><span class="option-label">名称</span><input class="input input-wide" id="addSrvName" value="sg-relay-02" /></div>
            <div class="option-row"><span class="option-label">地址</span><input class="input input-wide" id="addSrvHost" value="103.21.44.8:22" /></div>
            <div class="option-row"><span class="option-label">用户名</span><input class="input input-wide" id="addSrvUser" value="root" /></div>
          `,
          footerButtons: [
            { label: '取消' },
            {
              label: '连接', className: 'btn-plugin-accent',
              onClick: (c) => {
                const id = 'srv' + Date.now();
                rs.servers.push({
                  id, name: c.querySelector('#addSrvName').value.trim() || 'linux-node',
                  host: c.querySelector('#addSrvHost').value.trim() || '127.0.0.1:22',
                  user: c.querySelector('#addSrvUser').value.trim() || 'root',
                  os: 'Ubuntu 24.04 LTS (x64)', coreVer: 'v2.3.1', serviceActive: true, autostart: true, uptime: '刚刚启动',
                  networkName: 'game-kcp-mesh', ipv4: '10.11.0.108', logs: ['Connected via SSH · easytier.service active (running)']
                });
                rs.selectedId = id;
                notify('SSH 服务器已连接', 'success');
                renderRemoteEasyTier(host, opts);
              }
            }
          ]
        });
      };
      opts.titleBarControls.querySelector('#tbRsSet').onclick = () => {
        showModal({
          title: `服务器设置 · ${srv.name}`,
          bodyHtml: `
            <div class="option-row"><span class="option-label">SSH 地址</span><span style="font-family:var(--font-mono);color:#D1D5DB">${esc(srv.user)}@${esc(srv.host)}</span></div>
            <div class="option-row"><span class="option-label">系统</span><span style="color:#D1D5DB">${esc(srv.os)}</span></div>
            <div class="option-row"><span class="option-label">EasyTier 核心</span><span class="chip">${esc(srv.coreVer)}</span></div>
          `,
          footerButtons: [
            { label: '更新核心', onClick: () => { srv.coreVer = 'v2.3.1'; notify(`${srv.name} 核心已是最新 v2.3.1`, 'success'); renderRemoteEasyTier(host, opts); } },
            { label: '重启服务', className: 'btn-plugin-accent', onClick: () => { srv.serviceActive = true; srv.logs.push(`${new Date().toTimeString().slice(0, 8)} systemd: restarted easytier.service`); notify(`已重启 ${srv.name} 服务`, 'success'); renderRemoteEasyTier(host, opts); } }
          ]
        });
      };
    }

    // Single Fill network_config tabbed card (same 5 tabs as main app!)
    const card = document.createElement('div');
    card.className = 'tabbed-card';
    card.innerHTML = `
      <div class="tab-bar">
        ${cfgTabs.map(t => `<button class="tab-btn ${rs.cfgTab === t ? 'active' : ''}" data-rct="${t}">${t}</button>`).join('')}
      </div>
      <div class="tabbed-card-body" id="rsCfgBody"></div>
      ${rs.cfgTab !== '运行日志' ? `
        <div class="tabbed-card-footer">
          <div class="row">
            <button class="btn" id="rsSave">保存配置</button>
            <button class="btn btn-plugin-accent" id="rsSaveRestart">保存并重启服务</button>
          </div>
          <button class="btn" id="rsTomlBtn">文件编辑</button>
        </div>
      ` : ''}
    `;

    const body = card.querySelector('#rsCfgBody');
    if (rs.cfgTab === '普通设置') {
      body.innerHTML = `
        <div class="option-row"><span class="option-label">网络名称</span><input class="input input-wide" id="rsNetName" value="${esc(srv.networkName)}" /></div>
        <div class="option-row"><span class="option-label">网络密钥</span><input class="input input-wide" value="••••••••••••" /></div>
        <div class="option-row"><span class="option-label">节点名</span><input class="input input-wide" value="${esc(srv.name)}" /></div>
        <div class="option-row"><span class="option-label">静态 IPv4</span><input class="input input-wide" id="rsIp" value="${esc(srv.ipv4)}" /></div>
        <div class="option-row"><span class="option-label">开机自启 (systemd)</span><span class="chip success">已启用</span></div>
      `;
      body.querySelector('#rsNetName').oninput = (e) => { srv.networkName = e.target.value; };
      body.querySelector('#rsIp').oninput = (e) => { srv.ipv4 = e.target.value; };
    } else if (rs.cfgTab === '高级设置') {
      body.innerHTML = `
        <div class="option-row"><span class="option-label">监听端口</span><input class="input" style="width:140px" value="11010" /></div>
        <div class="option-row"><span class="option-label">流量加密 (AES-GCM)</span><span class="chip success">开启</span></div>
        <div class="option-row"><span class="option-label">多线程核心</span><span class="chip success">开启</span></div>
      `;
    } else if (rs.cfgTab === '端口转发') {
      body.innerHTML = `<div style="color:#6B7280;padding:18px 0;text-align:center">暂无远端端口转发规则</div>`;
    } else if (rs.cfgTab === '访问控制') {
      body.innerHTML = `<div style="color:#6B7280;padding:18px 0;text-align:center">未配置访问控制策略（默认放行）</div>`;
    } else {
      body.innerHTML = `<div class="log-box">${esc(srv.logs.join('\n'))}</div>`;
    }

    card.querySelectorAll('[data-rct]').forEach(b => {
      b.onclick = () => { rs.cfgTab = b.dataset.rct; renderRemoteEasyTier(host, opts); };
    });
    const saveBtn = card.querySelector('#rsSave');
    if (saveBtn) saveBtn.onclick = () => notify(`已写入 ${srv.name}:/etc/easytier/config.toml`, 'success');
    const srBtn = card.querySelector('#rsSaveRestart');
    if (srBtn) srBtn.onclick = () => {
      srv.logs.push(`${new Date().toTimeString().slice(0, 8)} ${srv.name} systemd: reloaded config & restarted easytier.service`);
      notify(`已保存配置并重启 ${srv.name} 上的服务`, 'success');
    };
    const tomlBtn = card.querySelector('#rsTomlBtn');
    if (tomlBtn) tomlBtn.onclick = () => {
      showModal({
        title: `远端配置文件 · ${srv.name}`,
        wide: true,
        bodyHtml: `<textarea class="textarea" rows="14">${esc(buildToml({ networkName: srv.networkName, networkSecret: 'secret', hostname: srv.name, staticIpv4: srv.ipv4, dhcp: false, peers: ['tcp://public.easytier.top:11010'], protocol: 'kcp' }))}</textarea>`,
        footerButtons: [{ label: '关闭', className: 'btn-plugin-accent' }]
      });
    };

    host.innerHTML = '';
    host.appendChild(card);
  }

  window.ETToolPlugins = {
    renderMcpShare,
    renderPeerSpeedTest,
    renderRemoteEasyTier
  };
})();
