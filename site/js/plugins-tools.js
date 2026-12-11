// Interactive Tool & Network Plugins: McpShare, PeerSpeedTest, RemoteEasyTier
(function () {
  const { State } = window.ETState;
  const { icon, esc, notify, showModal, showContextMenu, showGlobalConsent } = window.ETUI;

  const AI_APPS = ['Antigravity', 'Claude Code', 'Codex', 'Kimi Code', 'OpenCode'];

  // ===================== 5. MCP 共享 =====================
  function renderMcpShare(host) {
    const ms = State.mcpShare;
    const page = document.createElement('div');
    page.className = 'page-fill';

    const totalNet = ms.networkServers.length;
    const totalLocal = ms.localServers.length;
    const summaryText = ms.tab === 'network'
      ? `组网内发现 ${totalNet} 个 MCP 服务 · 统一网关就绪`
      : ms.tab === 'cli'
        ? `已发现 ${ms.cliTools.length} 个命令行工具`
        : `本机已纳管 ${totalLocal} 个 MCP 服务`;

    // Toolbar
    const bar = document.createElement('div');
    bar.className = 'toolbar-card';
    bar.innerHTML = `
      <span class="chip success">${esc(summaryText)}</span>
      <div class="row">
        <select class="select" id="mcpTabSel">
          <option value="local" ${ms.tab === 'local' ? 'selected' : ''}>本机 MCP</option>
          <option value="network" ${ms.tab === 'network' ? 'selected' : ''}>组网内的 MCP</option>
          <option value="cli" ${ms.tab === 'cli' ? 'selected' : ''}>命令行工具</option>
        </select>
        <button class="btn btn-icon btn-sm" id="mcpRefresh" title="刷新">${icon('refresh')}</button>
        <button class="btn btn-icon btn-sm" id="mcpSettings" title="设置">${icon('settings')}</button>
        ${ms.tab === 'cli' ? `<button class="btn btn-sm" id="mcpAudit">${icon('doc')} 调用记录</button>` : ''}
        ${ms.tab !== 'network' ? `<button class="btn btn-sm btn-accent" id="mcpAdd">${icon('plus')} 添加</button>` : ''}
      </div>
    `;
    page.appendChild(bar);

    // List Card
    const card = document.createElement('div');
    card.className = 'card card-fill';
    card.innerHTML = `
      <input class="input input-full" id="mcpSearch" placeholder="搜索名称、命令或地址" value="${esc(ms.search)}" style="margin-bottom:10px" />
      <div id="mcpRows" style="flex:1;min-height:0;overflow-y:auto;display:flex;flex-direction:column;gap:8px"></div>
    `;

    const rowsEl = card.querySelector('#mcpRows');
    const renderRows = () => {
      const q = ms.search.trim().toLowerCase();
      rowsEl.innerHTML = '';

      if (ms.tab === 'network') {
        const items = ms.networkServers.filter(s => !q || s.name.toLowerCase().includes(q) || s.peer.toLowerCase().includes(q) || s.endpoint.includes(q));
        for (const s of items) {
          const row = document.createElement('div');
          row.className = 'item-row';
          row.innerHTML = `
            <div class="row" style="min-width:0;flex:1">
              <span class="item-dot" style="background:${s.dot}"></span>
              <span style="font-weight:600;color:#F3F4F6">${esc(s.name)}</span>
              <span style="font-size:12px;color:#9CA3AF">${esc(s.peer)} · ${esc(s.detail)}</span>
            </div>
            <div class="row">
              ${s.access === 'granted'
                ? AI_APPS.slice(0, 3).map(app => {
                    const checked = s.apps.includes(app);
                    return `<span class="app-pill-check ${checked ? 'checked' : ''}" data-app="${esc(app)}" title="一键写入 / 移除 ${esc(app)} MCP 配置">${checked ? '✓ ' : ''}${esc(app)}</span>`;
                  }).join('')
                : `<button class="btn btn-sm btn-accent" data-req>申请</button>`
              }
              <span style="font-family:var(--font-mono);font-size:12px;color:#9CA3AF;margin-left:4px">${esc(s.endpoint)}</span>
              <button class="btn btn-icon btn-sm" data-more title="更多">${icon('more')}</button>
            </div>
          `;
          row.querySelectorAll('[data-app]').forEach(pill => {
            pill.onclick = () => {
              const app = pill.dataset.app;
              if (s.apps.includes(app)) {
                s.apps = s.apps.filter(a => a !== app);
                notify(`已从 ${app} 移除 ${s.name}`, 'info');
              } else {
                s.apps.push(app);
                notify(`已写入 ${app}（~/.gemini/config/mcp_config.json）`, 'success');
              }
              renderRows();
            };
          });
          const reqBtn = row.querySelector('[data-req]');
          if (reqBtn) {
            reqBtn.onclick = () => {
              showGlobalConsent({
                title: 'MCP 访问请求（模拟对端确认）',
                text: `请求访问 ${s.peer} 上的 ${s.name}（${s.endpoint}）`,
                onAllow: () => {
                  s.access = 'granted';
                  notify(`已获得 ${s.name} 访问权限`, 'success');
                  renderRows();
                }
              });
            };
          }
          row.querySelector('[data-more]').onclick = (e) => {
            e.stopPropagation();
            showContextMenu(e.clientX, e.clientY, [
              { label: `查看工具列表 (${s.tools})`, onClick: () => showToolsModal(s.name, s.tools) },
              { label: '复制连接地址', onClick: () => { navigator.clipboard?.writeText(`http://${s.endpoint}/mcp`).catch(() => {}); notify('已复制 MCP Endpoint', 'success'); } }
            ]);
          };
          rowsEl.appendChild(row);
        }
      } else if (ms.tab === 'local') {
        const items = ms.localServers.filter(s => !q || s.name.toLowerCase().includes(q) || s.detail.toLowerCase().includes(q));
        for (const s of items) {
          const row = document.createElement('div');
          row.className = 'item-row';
          row.innerHTML = `
            <div style="min-width:0;flex:1">
              <div class="row" style="gap:8px">
                <span class="item-dot" style="background:#22C55E"></span>
                <span style="font-weight:600">${esc(s.name)}</span>
                <span class="chip">${esc(s.kind)}</span>
                <span style="font-size:12px;color:#9CA3AF">${s.tools} 个工具</span>
              </div>
              <div style="font-size:12px;color:#8E929F;font-family:var(--font-mono);margin-top:3px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${esc(s.detail)}</div>
            </div>
            <div class="row">
              <button class="btn btn-sm ${s.published ? 'btn-link' : 'btn-outline'}" data-pub>${s.published ? '停止发布' : '发布'}</button>
              <button class="btn btn-icon btn-sm" data-more>${icon('more')}</button>
            </div>
          `;
          row.querySelector('[data-pub]').onclick = () => {
            s.published = !s.published;
            notify(s.published ? `已向组网发布 ${s.name}` : `已停止发布 ${s.name}`, 'success');
            renderRows();
          };
          row.querySelector('[data-more]').onclick = (e) => {
            e.stopPropagation();
            showContextMenu(e.clientX, e.clientY, [
              { label: `查看工具列表 (${s.tools})`, onClick: () => showToolsModal(s.name, s.tools) },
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
          row.className = 'item-row';
          row.innerHTML = `
            <div style="min-width:0;flex:1">
              <div class="row" style="gap:8px">
                <span class="item-dot" style="background:${s.published ? '#22C55E' : '#6B7280'}"></span>
                <span style="font-weight:600">${esc(s.name)}</span>
                <span style="font-size:12px;color:#9CA3AF">累计调用 ${s.calls} 次</span>
              </div>
              <div style="font-size:12px;color:#8E929F;font-family:var(--font-mono);margin-top:3px">${esc(s.path)}</div>
            </div>
            <button class="btn btn-sm ${s.published ? 'btn-link' : 'btn-outline'}" data-pub>${s.published ? '停止发布' : '发布'}</button>
          `;
          row.querySelector('[data-pub]').onclick = () => {
            s.published = !s.published;
            notify(s.published ? `已发布命令行工具 ${s.name}` : `已停止发布 ${s.name}`, 'info');
            renderRows();
          };
          rowsEl.appendChild(row);
        }
      }
    };

    function showToolsModal(name, count) {
      const sample = ['run_command', 'read_file', 'write_file', 'list_dir', 'search_code', 'get_status'].slice(0, Math.min(6, count));
      showModal({
        title: `${name} · 工具列表 (${count})`,
        bodyHtml: sample.map(t => `
          <div class="item-row">
            <span style="font-family:var(--font-mono);color:#C4B5FD">${esc(t)}</span>
            <span style="font-size:12px;color:#9CA3AF">MCP Streamable HTTP Tool</span>
          </div>
        `).join(''),
        footerButtons: [{ label: '关闭', className: 'btn-accent' }]
      });
    }

    bar.querySelector('#mcpTabSel').onchange = (e) => { ms.tab = e.target.value; renderMcpShare(host); };
    bar.querySelector('#mcpRefresh').onclick = () => notify('已刷新组网内 MCP 服务目录', 'info');
    bar.querySelector('#mcpSettings').onclick = () => {
      showModal({
        title: 'MCP 共享设置',
        bodyHtml: `
          <div style="font-size:12.5px;color:#D1D5DB;line-height:1.6">
            已检测到的本机 AI 应用：Antigravity 2.0 (<code>~/.gemini/config/mcp_config.json</code>)、Claude Code、Codex、Kimi Code、OpenCode。
          </div>
          <div class="option-row"><span class="option-label">新设备访问需弹窗同意</span><input type="checkbox" checked /></div>
          <div class="option-row"><span class="option-label">支持 EasyTier KCP/QUIC 代理来源鉴权</span><input type="checkbox" checked /></div>
        `,
        footerButtons: [{ label: '完成', className: 'btn-accent' }]
      });
    };
    const auditBtn = bar.querySelector('#mcpAudit');
    if (auditBtn) {
      auditBtn.onclick = () => {
        showModal({
          title: '命令行调用记录',
          bodyHtml: ms.auditLogs.map(l => `
            <div class="item-row">
              <div>
                <div style="font-family:var(--font-mono);font-size:12.5px">${esc(l.cmd)}</div>
                <div style="font-size:11.5px;color:#9CA3AF">${esc(l.time)} · ${esc(l.peer)} · ${esc(l.tool)} · ${l.ms} ms</div>
              </div>
              <span class="chip success">exit ${l.exit}</span>
            </div>
          `).join(''),
          footerButtons: [{ label: '关闭', className: 'btn-accent' }]
        });
      };
    }
    const addBtn = bar.querySelector('#mcpAdd');
    if (addBtn) {
      addBtn.onclick = () => {
        showModal({
          title: ms.tab === 'cli' ? '添加命令行工具' : '添加本机 MCP 服务',
          bodyHtml: `
            <div class="option-row"><span class="option-label">名称</span><input class="input input-wide" id="mNewName" value="${ms.tab === 'cli' ? 'Docker CLI' : 'github-mcp'}" /></div>
            <div class="option-row"><span class="option-label">${ms.tab === 'cli' ? '可执行文件' : '地址或命令'}</span><input class="input input-wide" id="mNewCmd" value="${ms.tab === 'cli' ? 'docker' : 'http://127.0.0.1:8080/mcp'}" /></div>
          `,
          footerButtons: [
            { label: '取消' },
            {
              label: '添加', className: 'btn-accent',
              onClick: (c) => {
                const name = c.querySelector('#mNewName').value.trim();
                const cmd = c.querySelector('#mNewCmd').value.trim();
                if (!name) return;
                if (ms.tab === 'cli') ms.cliTools.push({ id: 'cli' + Date.now(), name, path: cmd, published: false, calls: 0 });
                else ms.localServers.push({ id: 'lm' + Date.now(), name, kind: cmd.startsWith('http') ? 'http' : 'stdio', detail: cmd, tools: 4, published: false, apps: ['Antigravity'], status: 'ok' });
                notify(`已添加 ${name}`, 'success');
                renderMcpShare(host);
              }
            }
          ]
        });
      };
    }

    card.querySelector('#mcpSearch').oninput = (e) => { ms.search = e.target.value; renderRows(); };
    renderRows();
    page.appendChild(card);
    host.innerHTML = '';
    host.appendChild(page);
  }

  // ===================== 6. 对端测速 (Live SVG Throughput Chart) =====================
  let speedTimer = null;
  function renderPeerSpeedTest(host) {
    const st = State.speedTest;
    const page = document.createElement('div');
    page.className = 'page-scroll';

    // Controls bar
    const bar = document.createElement('div');
    bar.className = 'toolbar-card';
    bar.innerHTML = `
      <div class="row">
        <select class="select" id="stPeer" style="min-width:210px">
          ${['Media-NAS-4K (10.12.0.10)', 'Game-Server-MC (10.11.0.2)', 'Home-Workstation (10.10.0.2)', 'Home-Ubuntu-Lab (10.10.0.5)'].map(p =>
            `<option value="${esc(p)}" ${st.targetPeer === p ? 'selected' : ''}>${esc(p)}</option>`).join('')}
        </select>
        <div class="segmented">
          <button class="seg-btn ${st.streams === 'single' ? 'active' : ''}" data-strm="single">单线程</button>
          <button class="seg-btn ${st.streams === 'multi' ? 'active' : ''}" data-strm="multi">多线程 (4)</button>
        </div>
      </div>
      <button class="btn ${st.running ? 'btn-danger' : 'btn-accent'}" id="stRun">${st.running ? '停止测速' : '开始测速'}</button>
    `;
    page.appendChild(bar);

    // 4 Metric tiles
    const tiles = document.createElement('div');
    tiles.className = 'stat-grid';
    tiles.innerHTML = `
      <div class="stat-tile"><div class="stat-tile-label">延迟 (RTT)</div><div class="stat-tile-val" style="color:#C4B5FD">${st.metrics.rtt} <span style="font-size:12px">ms</span></div></div>
      <div class="stat-tile"><div class="stat-tile-label">抖动 (Jitter)</div><div class="stat-tile-val">${st.metrics.jitter} <span style="font-size:12px">ms</span></div></div>
      <div class="stat-tile"><div class="stat-tile-label">下行带宽</div><div class="stat-tile-val" style="color:#38BDF8">${st.metrics.down} <span style="font-size:12px">Mbps</span></div></div>
      <div class="stat-tile"><div class="stat-tile-label">上行带宽</div><div class="stat-tile-val" style="color:#4ADE80">${st.metrics.up} <span style="font-size:12px">Mbps</span></div></div>
    `;
    page.appendChild(tiles);

    // Live SVG Chart
    const pts = st.livePoints.length ? st.livePoints : [180, 260, 340, 390, 412, 425, 418, 422, 415, 419];
    const maxV = Math.max(500, ...pts) * 1.1;
    const poly = pts.map((v, i) => `${(i / Math.max(1, pts.length - 1)) * 680},${130 - (v / maxV) * 115}`).join(' ');
    const area = `0,135 ${poly} 680,135`;

    const chartCard = document.createElement('div');
    chartCard.className = 'card';
    chartCard.innerHTML = `
      <div class="row-between" style="margin-bottom:8px">
        <span class="card-title">实时速率曲线</span>
        <span class="chip ${st.running ? 'info' : ''}">${st.running ? `测速中 · ${st.phase} (${st.progress}%)` : '就绪'}</span>
      </div>
      <div class="chart-box">
        <svg viewBox="0 0 680 140" style="width:100%;height:140px;display:block">
          <defs>
            <linearGradient id="spdGrad" x1="0" y1="0" x2="0" y2="1">
              <stop offset="0%" stop-color="#7C5CFF" stop-opacity="0.45"/>
              <stop offset="100%" stop-color="#7C5CFF" stop-opacity="0.02"/>
            </linearGradient>
          </defs>
          <line x1="0" y1="35" x2="680" y2="35" stroke="#282832" stroke-dasharray="4 4"/>
          <line x1="0" y1="85" x2="680" y2="85" stroke="#282832" stroke-dasharray="4 4"/>
          <polygon points="${area}" fill="url(#spdGrad)"/>
          <polyline points="${poly}" fill="none" stroke="#8E72FF" stroke-width="2.4" stroke-linejoin="round"/>
        </svg>
      </div>
    `;
    page.appendChild(chartCard);

    // History Records
    const histCard = document.createElement('div');
    histCard.className = 'card';
    histCard.innerHTML = `<div class="card-title" style="margin-bottom:10px">历史测速记录</div>`;
    for (const h of st.history) {
      const item = document.createElement('div');
      item.className = 'item-row';
      item.style.marginBottom = '8px';
      item.style.cursor = 'pointer';
      item.innerHTML = `
        <div style="flex:1">
          <div class="row" style="gap:10px">
            <span style="font-weight:600">${esc(h.peer)}</span>
            <span class="chip">${esc(h.mode)}</span>
            <span style="font-size:12px;color:#9CA3AF">${esc(h.time)}</span>
          </div>
          ${h.expanded ? `<div style="font-size:12px;color:#9CA3AF;margin-top:6px">采样策略：上下行各 15 秒，取最后 5 秒均值 · 延迟 ${esc(h.rtt)} · 抖动 ${esc(h.jitter)}</div>` : ''}
        </div>
        <div class="row" style="font-family:var(--font-mono);font-size:12.5px">
          <span style="color:#38BDF8">↓ ${esc(h.down)}</span>
          <span style="color:#4ADE80">↑ ${esc(h.up)}</span>
        </div>
      `;
      item.onclick = () => { h.expanded = !h.expanded; renderPeerSpeedTest(host); };
      histCard.appendChild(item);
    }
    page.appendChild(histCard);

    bar.querySelector('#stPeer').onchange = (e) => { st.targetPeer = e.target.value; };
    bar.querySelectorAll('[data-strm]').forEach(b => {
      b.onclick = () => { st.streams = b.dataset.strm; renderPeerSpeedTest(host); };
    });
    bar.querySelector('#stRun').onclick = () => {
      if (st.running) {
        clearInterval(speedTimer);
        st.running = false;
        renderPeerSpeedTest(host);
        return;
      }
      st.running = true;
      st.progress = 0;
      st.livePoints = [];
      st.phase = '下行测试';
      const base = st.streams === 'multi' ? 420 : 210;
      renderPeerSpeedTest(host);
      speedTimer = setInterval(() => {
        st.progress += 10;
        st.phase = st.progress <= 50 ? '下行测试' : '上行测试';
        const val = +(base + (Math.random() - 0.35) * 90).toFixed(1);
        st.livePoints.push(val);
        if (st.progress <= 50) st.metrics.down = val;
        else st.metrics.up = val;
        st.metrics.rtt = +(5 + Math.random() * 8).toFixed(1);
        st.metrics.jitter = +(0.3 + Math.random() * 0.8).toFixed(1);
        if (st.progress >= 100) {
          clearInterval(speedTimer);
          st.running = false;
          st.history.unshift({
            id: 'st' + Date.now(),
            time: new Date().toTimeString().slice(0, 5),
            peer: st.targetPeer,
            mode: st.streams === 'multi' ? '多线程 (4)' : '单线程',
            rtt: st.metrics.rtt + ' ms',
            jitter: st.metrics.jitter + ' ms',
            down: st.metrics.down + ' Mbps',
            up: st.metrics.up + ' Mbps',
            expanded: false
          });
          notify('对端测速完成', 'success');
        }
        if (State.activeRoute === 'plugin:peer-speedtest') renderPeerSpeedTest(host);
      }, 280);
    };

    host.innerHTML = '';
    host.appendChild(page);
  }

  // ===================== 7. EasyTier 服务器管理 (SSH) =====================
  function renderRemoteEasyTier(host) {
    const rs = State.remoteServer;
    const srv = rs.servers.find(s => s.id === rs.selectedId) || rs.servers[0];
    const page = document.createElement('div');
    page.className = 'page-fill';

    const bar = document.createElement('div');
    bar.className = 'toolbar-card';
    bar.innerHTML = `
      <div class="row">
        <select class="select" id="rsSelect" style="min-width:220px">
          ${rs.servers.map(s => `<option value="${esc(s.id)}" ${s.id === srv.id ? 'selected' : ''}>${esc(s.name)} (${esc(s.host)})</option>`).join('')}
        </select>
        <span class="chip ${srv.serviceActive ? 'success' : 'warning'}">${srv.serviceActive ? 'systemd 运行中' : '已停止'}</span>
        <span class="chip">${esc(srv.os)}</span>
      </div>
      <div class="row">
        <button class="btn btn-sm" id="rsRestart">${icon('refresh')} 重启服务</button>
        <button class="btn btn-sm btn-accent" id="rsAdd">${icon('plus')} 添加服务器</button>
      </div>
    `;
    page.appendChild(bar);

    const card = document.createElement('div');
    card.className = 'tabbed-card';
    const tabs = [['status', '服务状态'], ['config', '网络配置'], ['core', '核心管理'], ['logs', '实时日志']];
    card.innerHTML = `
      <div class="tab-bar">
        ${tabs.map(([k, l]) => `<button class="tab-btn ${rs.tab === k ? 'active' : ''}" data-rstab="${k}">${l}</button>`).join('')}
      </div>
      <div class="tabbed-card-body" id="rsBody"></div>
    `;

    const body = card.querySelector('#rsBody');
    if (rs.tab === 'status') {
      body.innerHTML = `
        <div class="stat-grid">
          <div class="stat-tile"><div class="stat-tile-label">服务状态</div><div class="stat-tile-val" style="font-size:16px;color:${srv.serviceActive ? '#4ADE80' : '#FCD34D'}">${srv.serviceActive ? 'Active' : 'Stopped'}</div></div>
          <div class="stat-tile"><div class="stat-tile-label">虚拟 IP</div><div class="stat-tile-val" style="font-size:16px;color:#C4B5FD">${esc(srv.ipv4)}</div></div>
          <div class="stat-tile"><div class="stat-tile-label">核心版本</div><div class="stat-tile-val" style="font-size:16px">${esc(srv.coreVer)}</div></div>
          <div class="stat-tile"><div class="stat-tile-label">运行时长</div><div class="stat-tile-val" style="font-size:16px">${esc(srv.uptime)}</div></div>
        </div>
        <div class="option-row"><span class="option-label">SSH 主机</span><span style="font-family:var(--font-mono);color:#D1D5DB">${esc(srv.user)}@${esc(srv.host)}</span></div>
        <div class="option-row"><span class="option-label">所属组网</span><span style="font-family:var(--font-mono);color:#D1D5DB">${esc(srv.networkName)}</span></div>
        <div class="option-row"><span class="option-label">开机自启 (systemd enable)</span><span class="chip success">${srv.autostart ? '已开启' : '未开启'}</span></div>
      `;
    } else if (rs.tab === 'config') {
      body.innerHTML = `
        <div style="font-size:12.5px;color:#9CA3AF">与主程序共用同一套配置表单，保存后自动写回 <code>/etc/easytier/config.toml</code> 并重启服务。</div>
        <div class="option-row"><span class="option-label">网络名称</span><input class="input input-wide" id="rsNetName" value="${esc(srv.networkName)}" /></div>
        <div class="option-row"><span class="option-label">静态虚拟 IPv4</span><input class="input input-wide" id="rsIp" value="${esc(srv.ipv4)}" /></div>
        <div><button class="btn btn-accent" id="rsSaveCfg">保存并重启远端服务</button></div>
      `;
      body.querySelector('#rsSaveCfg').onclick = () => {
        srv.networkName = body.querySelector('#rsNetName').value.trim() || srv.networkName;
        srv.ipv4 = body.querySelector('#rsIp').value.trim() || srv.ipv4;
        srv.logs.push(`${new Date().toTimeString().slice(0, 8)} ${srv.name} systemd: reloaded config.toml and restarted easytier.service`);
        notify(`已写入 ${srv.name} 配置并重启服务`, 'success');
      };
    } else if (rs.tab === 'core') {
      body.innerHTML = `
        <div class="item-row">
          <div>
            <div style="font-weight:600">远端 easytier-core (${esc(srv.coreVer)})</div>
            <div style="font-size:12px;color:#9CA3AF">路径：/usr/local/bin/easytier-core · 架构：${esc(srv.os)}</div>
          </div>
          <button class="btn btn-accent" id="rsUpCore">检查并更新核心</button>
        </div>
      `;
      body.querySelector('#rsUpCore').onclick = () => {
        srv.coreVer = 'v2.3.1';
        notify(`${srv.name} 核心已更新到 v2.3.1`, 'success');
        renderRemoteEasyTier(host);
      };
    } else {
      body.innerHTML = `<div class="log-box">${esc(srv.logs.join('\n'))}</div>`;
    }

    card.querySelectorAll('[data-rstab]').forEach(b => {
      b.onclick = () => { rs.tab = b.dataset.rstab; renderRemoteEasyTier(host); };
    });
    bar.querySelector('#rsSelect').onchange = (e) => { rs.selectedId = e.target.value; renderRemoteEasyTier(host); };
    bar.querySelector('#rsRestart').onclick = () => {
      srv.serviceActive = true;
      srv.logs.push(`${new Date().toTimeString().slice(0, 8)} ${srv.name} systemd: restarted easytier.service`);
      notify(`已重启 ${srv.name} 上的 easytier.service`, 'success');
      renderRemoteEasyTier(host);
    };
    bar.querySelector('#rsAdd').onclick = () => {
      showModal({
        title: '添加 SSH 服务器',
        bodyHtml: `
          <div class="option-row"><span class="option-label">备注名称</span><input class="input input-wide" id="addSrvName" value="sg-relay-02" /></div>
          <div class="option-row"><span class="option-label">主机:端口</span><input class="input input-wide" id="addSrvHost" value="103.21.44.8:22" /></div>
          <div class="option-row"><span class="option-label">SSH 用户</span><input class="input input-wide" id="addSrvUser" value="root" /></div>
        `,
        footerButtons: [
          { label: '取消' },
          {
            label: '连接并添加', className: 'btn-accent',
            onClick: (c) => {
              const id = 'srv' + Date.now();
              rs.servers.push({
                id,
                name: c.querySelector('#addSrvName').value.trim() || 'linux-node',
                host: c.querySelector('#addSrvHost').value.trim() || '127.0.0.1:22',
                user: c.querySelector('#addSrvUser').value.trim() || 'root',
                os: 'Ubuntu 24.04 LTS (x64)',
                coreVer: 'v2.3.1',
                serviceActive: true,
                autostart: true,
                uptime: '刚刚启动',
                networkName: 'studio-mesh',
                ipv4: '10.10.0.108',
                logs: ['Connected via SSH · easytier.service active (running)']
              });
              rs.selectedId = id;
              notify('SSH 服务器已添加', 'success');
              renderRemoteEasyTier(host);
            }
          }
        ]
      });
    };

    page.appendChild(card);
    host.innerHTML = '';
    host.appendChild(page);
  }

  window.ETToolPlugins = {
    renderMcpShare,
    renderPeerSpeedTest,
    renderRemoteEasyTier
  };
})();
