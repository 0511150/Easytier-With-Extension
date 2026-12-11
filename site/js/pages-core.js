// Core Pages: 网络概览 (Overview), 网络配置 (Network Config), 插件中心 (Marketplace)
(function () {
  const { State, saveState, buildToml, syncFromGitHub } = window.ETState;
  const { icon, esc, notify, showModal, confirmDialog, makeToggle } = window.ETUI;

  // ===================== 1. 网络概览 =====================
  function renderOverview(host) {
    const page = document.createElement('div');
    page.className = 'page-fill';

    // Top Core Info + "+ 新建网络实例"
    const topBar = document.createElement('div');
    topBar.className = 'row-between';
    topBar.innerHTML = `
      <span style="color:#9CA3AF;font-size:13px">核心就绪 (easytier-core.exe · v2.3.1)</span>
      <button class="btn" id="btnAddNet">+ 新建网络实例</button>
    `;
    topBar.querySelector('#btnAddNet').onclick = () => {
      const idx = State.networks.length + 1;
      const np = {
        id: 'net-' + Date.now(),
        displayName: `网络 ${idx}`,
        networkName: `mesh-net-${idx}`,
        networkSecret: 'secret-' + Math.floor(1000 + Math.random() * 9000),
        hostname: 'Win-Workstation',
        peerScheme: 'tcp',
        peers: ['tcp://public.easytier.top:11010'],
        dhcp: true,
        staticIpv4: `10.30.0.${idx}`,
        protocol: 'default',
        gameCompat: false,
        autoStart: false,
        running: false,
        listenPort: 11010 + idx,
        devName: `et_net${idx}`,
        enableEncryption: true,
        disableIpv6: false,
        latencyFirst: false,
        multiThread: true,
        privateMode: false,
        compression: 'none',
        proxyCidrs: [],
        portForwards: [],
        acls: [],
        logs: [`[${new Date().toTimeString().slice(0, 8)}] INFO  网络实例已创建，等待启动`]
      };
      np.toml = buildToml(np);
      State.networks.push(np);
      State.selectedNetworkId = np.id;
      saveState();
      notify(`已创建网络实例“${np.displayName}”`, 'success');
      window.ETApp.renderCurrent();
    };
    page.appendChild(topBar);

    // Network Instance Cards
    for (const net of State.networks) {
      const card = document.createElement('div');
      card.className = 'card card-compact row-between';
      const title = document.createElement('div');
      title.style.cssText = 'font-size:15px;font-weight:600;color:#F3F4F6;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;';
      title.textContent = `${net.displayName}  (${net.networkName})`;

      const right = document.createElement('div');
      right.className = 'row';
      const toggle = makeToggle(net.running, '已连接', '已断开', (on) => {
        net.running = on;
        const ts = new Date().toTimeString().slice(0, 8);
        net.logs.push(`[${ts}] INFO  easytier_core: instance "${net.networkName}" ${on ? 'started & connected' : 'stopped'}`);
        saveState();
        window.ETApp.updateStatusPill();
        notify(`${net.displayName} ${on ? '已连接' : '已断开'}`, on ? 'success' : 'info');
        renderPeerRows(peerListEl);
      });

      const delBtn = document.createElement('button');
      delBtn.className = 'btn';
      delBtn.textContent = '删除';
      delBtn.disabled = State.networks.length <= 1;
      delBtn.onclick = () => {
        confirmDialog({
          title: '删除网络',
          message: `删除网络“${net.displayName}”？它的配置（网络名称、密钥等）会一起删除，无法恢复。正在运行的话会先断开。`,
          primaryText: '删除',
          danger: true,
          onConfirm: () => {
            State.networks = State.networks.filter(n => n.id !== net.id);
            if (State.selectedNetworkId === net.id) State.selectedNetworkId = State.networks[0].id;
            saveState();
            window.ETApp.updateStatusPill();
            window.ETApp.renderCurrent();
            notify(`已删除网络“${net.displayName}”`, 'info');
          }
        });
      };

      right.appendChild(toggle);
      right.appendChild(delBtn);
      card.appendChild(title);
      card.appendChild(right);
      page.appendChild(card);
    }

    // Merged Peer Nodes Card (fills remaining height)
    const peerCard = document.createElement('div');
    peerCard.className = 'card card-fill';
    peerCard.innerHTML = `
      <div class="card-title" style="margin-bottom:10px">组网 Peer 节点列表</div>
      <div class="row" style="margin-bottom:10px">
        <select class="select" id="peerFilter" style="min-width:220px">
          <option value="__all__">全部在线网络</option>
          ${State.networks.map(n => `<option value="${esc(n.id)}" ${State.peerFilterNetworkId === n.id ? 'selected' : ''}>${esc(n.displayName)} (${esc(n.networkName)})</option>`).join('')}
        </select>
        <button class="btn" id="btnRefreshPeers">${icon('refresh')} 刷新节点</button>
      </div>
      <div class="peer-table-header">
        <span>所属网络</span><span>主机名</span><span>虚拟 IP</span><span>传输模式</span>
        <span>延迟 (RTT)</span><span class="peer-col-hide-sm">丢包率</span><span class="peer-col-hide-sm">NAT 类型</span>
      </div>
      <div id="peerRowsHost" style="flex:1;min-height:0;overflow-y:auto"></div>
    `;

    const peerListEl = peerCard.querySelector('#peerRowsHost');
    peerCard.querySelector('#peerFilter').onchange = (e) => {
      State.peerFilterNetworkId = e.target.value;
      renderPeerRows(peerListEl);
    };
    peerCard.querySelector('#btnRefreshPeers').onclick = () => {
      for (const p of State.peers) {
        if (!p.isSelf) p.rtt = Math.max(1.2, +(p.rtt + (Math.random() - 0.5) * 2.2).toFixed(1));
      }
      renderPeerRows(peerListEl);
      notify('节点状态已刷新', 'info');
    };

    renderPeerRows(peerListEl);
    page.appendChild(peerCard);
    host.innerHTML = '';
    host.appendChild(page);
  }

  function renderPeerRows(container) {
    if (!container) return;
    const runningIds = new Set(State.networks.filter(n => n.running).map(n => n.id));
    const list = State.peers.filter(p => {
      if (!runningIds.has(p.networkId)) return false;
      if (State.peerFilterNetworkId !== '__all__' && p.networkId !== State.peerFilterNetworkId) return false;
      return true;
    });
    if (!list.length) {
      container.innerHTML = `<div style="color:#6B7280;padding:16px 8px">当前暂无在线节点</div>`;
      return;
    }
    container.innerHTML = list.map(p => {
      const modeBadge = p.routeType === 'P2P' ? 'success' : p.routeType === 'LOCAL' ? 'accent' : 'warning';
      return `
        <div class="peer-table-row ${p.isSelf ? 'is-self' : ''}">
          <span style="color:#D1D5DB">${esc(p.networkName)}</span>
          <span style="font-weight:${p.isSelf ? '600' : '400'}">${esc(p.hostname)}</span>
          <span style="font-family:var(--font-mono);color:#C4B5FD">${esc(p.ipv4)}</span>
          <span><span class="chip ${modeBadge}">${esc(p.routeType)}</span></span>
          <span style="font-family:var(--font-mono)">${p.rtt.toFixed(1)} ms</span>
          <span class="peer-col-hide-sm" style="color:#9CA3AF">${esc(p.loss)}</span>
          <span class="peer-col-hide-sm" style="color:#9CA3AF">${esc(p.nat)}</span>
        </div>
      `;
    }).join('');
  }

  // ===================== 2. 网络配置 =====================
  function renderNetworkConfig(host) {
    const net = State.networks.find(n => n.id === State.selectedNetworkId) || State.networks[0];
    State.selectedNetworkId = net.id;
    const tabs = ['普通设置', '高级设置', '端口转发', '访问控制', '运行日志'];
    if (!tabs.includes(State.networkConfigTab)) State.networkConfigTab = '普通设置';

    const page = document.createElement('div');
    page.className = 'page-fill';

    // Network selector bar
    const selBar = document.createElement('div');
    selBar.className = 'row-between';
    selBar.innerHTML = `
      <div class="row">
        <span style="color:#9CA3AF;font-size:13px">当前编辑网络</span>
        <select class="select" id="cfgNetSelect" style="min-width:240px">
          ${State.networks.map(n => `<option value="${esc(n.id)}" ${n.id === net.id ? 'selected' : ''}>${esc(n.displayName)} (${esc(n.networkName)})</option>`).join('')}
        </select>
      </div>
      <span class="chip ${net.running ? 'success' : ''}">${net.running ? '运行中' : '未连接'}</span>
    `;
    selBar.querySelector('#cfgNetSelect').onchange = (e) => {
      State.selectedNetworkId = e.target.value;
      saveState();
      renderNetworkConfig(host);
    };
    page.appendChild(selBar);

    // Tabbed card
    const card = document.createElement('div');
    card.className = 'tabbed-card';

    const tabBar = document.createElement('div');
    tabBar.className = 'tab-bar';
    for (const t of tabs) {
      const btn = document.createElement('button');
      btn.className = 'tab-btn' + (State.networkConfigTab === t ? ' active' : '');
      btn.textContent = t;
      btn.onclick = () => {
        State.networkConfigTab = t;
        saveState();
        renderNetworkConfig(host);
      };
      tabBar.appendChild(btn);
    }
    card.appendChild(tabBar);

    const body = document.createElement('div');
    body.className = 'tabbed-card-body';

    const tab = State.networkConfigTab;
    if (tab === '普通设置') {
      renderGeneralTab(body, net);
    } else if (tab === '高级设置') {
      renderAdvancedTab(body, net);
    } else if (tab === '端口转发') {
      renderPortForwardTab(body, net, () => renderNetworkConfig(host));
    } else if (tab === '访问控制') {
      renderAclTab(body, net, () => renderNetworkConfig(host));
    } else {
      renderLogsTab(body, net);
    }
    card.appendChild(body);

    if (tab !== '运行日志') {
      const footer = document.createElement('div');
      footer.className = 'tabbed-card-footer';
      footer.innerHTML = `
        <div class="row">
          <button class="btn" id="btnSaveCfg">保存配置</button>
          <button class="btn btn-accent" id="btnSaveAndConn">保存并连接</button>
          <label class="row" style="gap:6px;cursor:pointer;font-size:13px;color:#D1D5DB;margin-left:4px">
            <input type="checkbox" id="chkAutoStart" ${net.autoStart ? 'checked' : ''} /> 随软件自动启动
          </label>
        </div>
        <button class="btn" id="btnTomlEdit" title="在新窗口中直接编辑这个网络的配置文件（TOML）">文件编辑</button>
      `;
      footer.querySelector('#chkAutoStart').onchange = (e) => { net.autoStart = e.target.checked; };
      footer.querySelector('#btnSaveCfg').onclick = () => {
        net.toml = buildToml(net);
        saveState();
        notify('网络配置已保存', 'success');
      };
      footer.querySelector('#btnSaveAndConn').onclick = () => {
        net.toml = buildToml(net);
        net.running = true;
        net.logs.push(`[${new Date().toTimeString().slice(0, 8)}] INFO  配置已保存，正在连接网络 "${net.networkName}"...`);
        saveState();
        window.ETApp.updateStatusPill();
        notify('配置已保存并连接', 'success');
        window.ETApp.navigate('core:overview');
      };
      footer.querySelector('#btnTomlEdit').onclick = () => {
        net.toml = buildToml(net);
        showModal({
          title: `配置文件编辑 (TOML) · ${net.displayName}`,
          wide: true,
          bodyHtml: `
            <div style="font-size:12px;color:#9CA3AF">当前网络的配置文件（TOML）是唯一数据源，普通设置与高级设置都会同步到此处。</div>
            <textarea class="textarea" id="tomlArea" rows="18">${esc(net.toml)}</textarea>
          `,
          footerButtons: [
            { label: '取消' },
            {
              label: '保存文件', className: 'btn-accent',
              onClick: (cardEl) => {
                net.toml = cardEl.querySelector('#tomlArea').value;
                saveState();
                notify('配置文件已保存', 'success');
              }
            }
          ]
        });
      };
      card.appendChild(footer);
    }

    page.appendChild(card);
    host.innerHTML = '';
    host.appendChild(page);
  }

  function renderGeneralTab(body, net) {
    const rawPeerHosts = (net.peers || []).map(p => p.replace(/^[a-z]+:\/\//, '')).join(', ');
    body.innerHTML = `
      <div class="option-row">
        <span class="option-label">配置名称</span>
        <input class="input input-wide" id="fDisplayName" value="${esc(net.displayName)}" />
      </div>
      <div class="option-row">
        <span class="option-label">Peer 地址</span>
        <div class="row">
          <select class="select" id="fPeerScheme" style="width:100px">
            ${['tcp', 'udp', 'wg', 'ws', 'wss'].map(s => `<option value="${s}" ${net.peerScheme === s ? 'selected' : ''}>${s}://</option>`).join('')}
          </select>
          <input class="input" id="fPeers" style="width:236px" placeholder="主机，多个用逗号分隔" value="${esc(rawPeerHosts)}" />
        </div>
      </div>
      <div class="option-row">
        <span class="option-label">网络名称</span>
        <input class="input input-wide" id="fNetName" value="${esc(net.networkName)}" />
      </div>
      <div class="option-row">
        <span class="option-label">网络密钥</span>
        <input class="input input-wide" id="fNetSecret" value="${esc(net.networkSecret)}" />
      </div>
      <div class="option-row">
        <span class="option-label">节点名</span>
        <input class="input input-wide" id="fHostname" placeholder="Win-Workstation" value="${esc(net.hostname)}" />
      </div>
      <div class="option-row">
        <span class="option-label">地址</span>
        <div class="row">
          <input class="input ${net.dhcp ? 'hidden' : ''}" id="fStaticIp" style="width:162px" value="${esc(net.staticIpv4)}" placeholder="10.10.0.9" />
          <select class="select" id="fIpMode" style="width:150px">
            <option value="dhcp" ${net.dhcp ? 'selected' : ''}>DHCP 自动获取</option>
            <option value="static" ${!net.dhcp ? 'selected' : ''}>静态 IPv4</option>
          </select>
        </div>
      </div>
      <div class="option-row">
        <span class="option-label">协议</span>
        <select class="select" id="fProtocol" style="width:150px">
          <option value="default" ${net.protocol === 'default' ? 'selected' : ''}>Default</option>
          <option value="kcp" ${net.protocol === 'kcp' ? 'selected' : ''}>KCP</option>
          <option value="quic" ${net.protocol === 'quic' ? 'selected' : ''}>QUIC</option>
        </select>
      </div>
      <div class="option-row" id="rowGameCompat">
        <div class="option-label-wrap">
          <span class="option-label">联机兼容</span>
          <span class="option-desc">为子网代理和 KCP 代理开启用户网络栈，并绑定物理网卡</span>
        </div>
      </div>
      <div class="section-divider"></div>
      <div class="sub-title">客户端全局设置</div>
      <div class="option-row" id="rowAutoStartup">
        <div class="option-label-wrap">
          <span class="option-label">开机自启动 (登录系统后静默驻留托盘)</span>
          <span class="option-desc">通过 Windows 任务计划程序在登录时以管理员权限启动，无需每次确认 UAC</span>
        </div>
      </div>
      <div class="option-row" id="rowPersistPriv">
        <div class="option-label-wrap">
          <span class="option-label">持久化提权</span>
          <span class="option-desc">后台核心创建虚拟网卡时自动复用授权，无需重复弹窗</span>
        </div>
      </div>
    `;

    body.querySelector('#fDisplayName').oninput = (e) => { net.displayName = e.target.value; };
    body.querySelector('#fPeerScheme').onchange = (e) => {
      net.peerScheme = e.target.value;
      net.peers = body.querySelector('#fPeers').value.split(/[,，]/).map(s => s.trim()).filter(Boolean).map(h => h.includes('://') ? h : `${net.peerScheme}://${h}`);
    };
    body.querySelector('#fPeers').oninput = (e) => {
      net.peers = e.target.value.split(/[,，]/).map(s => s.trim()).filter(Boolean).map(h => h.includes('://') ? h : `${net.peerScheme}://${h}`);
    };
    body.querySelector('#fNetName').oninput = (e) => { net.networkName = e.target.value; };
    body.querySelector('#fNetSecret').oninput = (e) => { net.networkSecret = e.target.value; };
    body.querySelector('#fHostname').oninput = (e) => { net.hostname = e.target.value; };
    body.querySelector('#fStaticIp').oninput = (e) => { net.staticIpv4 = e.target.value; };
    body.querySelector('#fIpMode').onchange = (e) => {
      net.dhcp = e.target.value === 'dhcp';
      body.querySelector('#fStaticIp').classList.toggle('hidden', net.dhcp);
    };
    body.querySelector('#fProtocol').onchange = (e) => { net.protocol = e.target.value; };

    body.querySelector('#rowGameCompat').appendChild(makeToggle(net.gameCompat, '开启', '关闭', (v) => { net.gameCompat = v; }));
    body.querySelector('#rowAutoStartup').appendChild(makeToggle(State.globalSettings.runOnStartup, '开启', '关闭', (v) => {
      State.globalSettings.runOnStartup = v;
      saveState();
      notify(`开机自启动已${v ? '开启' : '关闭'}`, 'success');
    }));
    body.querySelector('#rowPersistPriv').appendChild(makeToggle(State.globalSettings.persistentPrivilege, '已启用', '关闭', (v) => {
      State.globalSettings.persistentPrivilege = v;
      saveState();
      notify(`持久化提权已${v ? '启用' : '关闭'}`, 'info');
    }));
  }

  function renderAdvancedTab(body, net) {
    body.innerHTML = `
      <div class="option-row">
        <span class="option-label">虚拟网卡名称</span>
        <input class="input input-wide" id="aDevName" value="${esc(net.devName || '')}" placeholder="系统分配" />
      </div>
      <div class="option-row">
        <span class="option-label">监听端口</span>
        <input class="input" id="aPort" type="number" style="width:140px" value="${net.listenPort || 11010}" />
      </div>
      <div class="option-row">
        <span class="option-label">流量压缩算法</span>
        <select class="select" id="aComp" style="width:150px">
          ${['none', 'zstd'].map(c => `<option value="${c}" ${net.compression === c ? 'selected' : ''}>${c === 'none' ? '不压缩' : 'Zstd'}</option>`).join('')}
        </select>
      </div>
      <div class="option-row">
        <div class="option-label-wrap">
          <span class="option-label">子网代理 (CIDR)</span>
          <span class="option-desc">多个网段用逗号分隔，例如 192.168.10.0/24</span>
        </div>
        <input class="input input-wide" id="aCidrs" value="${esc((net.proxyCidrs || []).join(', '))}" placeholder="192.168.1.0/24" />
      </div>
      <div class="section-divider"></div>
      <div class="option-row" id="aEnc"><span class="option-label">启用流量加密 (AES-GCM)</span></div>
      <div class="option-row" id="aLat"><span class="option-label">延迟优先模式</span></div>
      <div class="option-row" id="aMt"><span class="option-label">多线程核心</span></div>
      <div class="option-row" id="aIpv6"><span class="option-label">禁用 IPv6</span></div>
      <div class="option-row" id="aPriv"><span class="option-label">私有模式 (禁止陌生网络转发)</span></div>
    `;
    body.querySelector('#aDevName').oninput = (e) => { net.devName = e.target.value; };
    body.querySelector('#aPort').oninput = (e) => { net.listenPort = Number(e.target.value) || 11010; };
    body.querySelector('#aComp').onchange = (e) => { net.compression = e.target.value; };
    body.querySelector('#aCidrs').oninput = (e) => { net.proxyCidrs = e.target.value.split(/[,，]/).map(s => s.trim()).filter(Boolean); };
    body.querySelector('#aEnc').appendChild(makeToggle(net.enableEncryption !== false, '开启', '关闭', v => net.enableEncryption = v));
    body.querySelector('#aLat').appendChild(makeToggle(!!net.latencyFirst, '开启', '关闭', v => net.latencyFirst = v));
    body.querySelector('#aMt').appendChild(makeToggle(net.multiThread !== false, '开启', '关闭', v => net.multiThread = v));
    body.querySelector('#aIpv6').appendChild(makeToggle(!!net.disableIpv6, '开启', '关闭', v => net.disableIpv6 = v));
    body.querySelector('#aPriv').appendChild(makeToggle(!!net.privateMode, '开启', '关闭', v => net.privateMode = v));
  }

  function renderPortForwardTab(body, net, refresh) {
    body.innerHTML = `
      <div class="row-between">
        <span style="color:#9CA3AF;font-size:12.5px">将本机监听端口转发到虚拟局域网内任意节点的端口</span>
        <button class="btn btn-sm btn-accent" id="btnAddPf">${icon('plus')} 添加规则</button>
      </div>
      <div id="pfList" style="display:flex;flex-direction:column;gap:8px"></div>
    `;
    const list = body.querySelector('#pfList');
    if (!net.portForwards.length) {
      list.innerHTML = `<div style="color:#6B7280;padding:18px 0;text-align:center">暂无端口转发规则</div>`;
    } else {
      net.portForwards.forEach((pf, idx) => {
        const row = document.createElement('div');
        row.className = 'item-row';
        row.innerHTML = `
          <div class="row">
            <span class="chip accent">${esc(pf.proto.toUpperCase())}</span>
            <span style="font-family:var(--font-mono)">${esc(pf.bind)}</span>
            <span style="color:#6B7280">→</span>
            <span style="font-family:var(--font-mono);color:#C4B5FD">${esc(pf.dst)}</span>
          </div>
          <button class="btn btn-sm btn-danger">删除</button>
        `;
        row.querySelector('button').onclick = () => { net.portForwards.splice(idx, 1); refresh(); };
        list.appendChild(row);
      });
    }
    body.querySelector('#btnAddPf').onclick = () => {
      showModal({
        title: '添加端口转发规则',
        bodyHtml: `
          <div class="option-row"><span class="option-label">协议</span><select class="select" id="pfProto"><option value="tcp">TCP</option><option value="udp">UDP</option></select></div>
          <div class="option-row"><span class="option-label">本地绑定</span><input class="input input-wide" id="pfBind" value="0.0.0.0:18080" /></div>
          <div class="option-row"><span class="option-label">目标地址</span><input class="input input-wide" id="pfDst" value="10.10.0.2:8080" /></div>
        `,
        footerButtons: [
          { label: '取消' },
          {
            label: '添加', className: 'btn-accent',
            onClick: (c) => {
              net.portForwards.push({
                proto: c.querySelector('#pfProto').value,
                bind: c.querySelector('#pfBind').value.trim(),
                dst: c.querySelector('#pfDst').value.trim()
              });
              refresh();
            }
          }
        ]
      });
    };
  }

  function renderAclTab(body, net, refresh) {
    body.innerHTML = `
      <div class="row-between">
        <span style="color:#9CA3AF;font-size:12.5px">基于源 / 目标 IP 与端口的虚拟网访问控制策略 (ACL)</span>
        <button class="btn btn-sm btn-accent" id="btnAddAcl">${icon('plus')} 添加策略</button>
      </div>
      <div id="aclList" style="display:flex;flex-direction:column;gap:8px"></div>
    `;
    const list = body.querySelector('#aclList');
    if (!net.acls.length) {
      list.innerHTML = `<div style="color:#6B7280;padding:18px 0;text-align:center">未配置访问控制策略（默认放行组网流量）</div>`;
    } else {
      net.acls.forEach((a, idx) => {
        const row = document.createElement('div');
        row.className = 'item-row';
        row.innerHTML = `
          <div class="row">
            <span class="chip ${a.action === 'allow' ? 'success' : 'error'}">${a.action === 'allow' ? '允许' : '拒绝'}</span>
            <span class="chip">${esc(a.proto.toUpperCase())}</span>
            <span style="font-family:var(--font-mono);font-size:12.5px">${esc(a.src)} → ${esc(a.dst)} : ${esc(a.ports)}</span>
          </div>
          <button class="btn btn-sm btn-danger">删除</button>
        `;
        row.querySelector('button').onclick = () => { net.acls.splice(idx, 1); refresh(); };
        list.appendChild(row);
      });
    }
    body.querySelector('#btnAddAcl').onclick = () => {
      showModal({
        title: '添加访问控制策略',
        bodyHtml: `
          <div class="option-row"><span class="option-label">动作</span><select class="select" id="aclAct"><option value="allow">允许 (Allow)</option><option value="deny">拒绝 (Deny)</option></select></div>
          <div class="option-row"><span class="option-label">协议</span><select class="select" id="aclProto"><option value="tcp">TCP</option><option value="udp">UDP</option><option value="icmp">ICMP</option></select></div>
          <div class="option-row"><span class="option-label">源 CIDR</span><input class="input input-wide" id="aclSrc" value="10.10.0.0/24" /></div>
          <div class="option-row"><span class="option-label">目标地址</span><input class="input input-wide" id="aclDst" value="10.10.0.9" /></div>
          <div class="option-row"><span class="option-label">端口范围</span><input class="input input-wide" id="aclPorts" value="65000-65020" /></div>
        `,
        footerButtons: [
          { label: '取消' },
          {
            label: '添加', className: 'btn-accent',
            onClick: (c) => {
              net.acls.push({
                action: c.querySelector('#aclAct').value,
                proto: c.querySelector('#aclProto').value,
                src: c.querySelector('#aclSrc').value.trim(),
                dst: c.querySelector('#aclDst').value.trim(),
                ports: c.querySelector('#aclPorts').value.trim()
              });
              refresh();
            }
          }
        ]
      });
    };
  }

  function renderLogsTab(body, net) {
    body.style.padding = '14px 18px 16px 18px';
    body.innerHTML = `
      <div class="row-between">
        <span style="color:#9CA3AF;font-size:12px">easytier-core 实时输出</span>
        <button class="btn btn-sm" id="btnClearLog">清空日志</button>
      </div>
      <div class="log-box" id="logBox">${esc(net.logs.join('\n'))}</div>
    `;
    body.querySelector('#btnClearLog').onclick = () => {
      net.logs = [];
      body.querySelector('#logBox').textContent = '';
      notify('已清空日志', 'info');
    };
  }

  // ===================== 3. 插件中心 =====================
  function renderMarketplace(host) {
    const page = document.createElement('div');
    page.className = 'page-scroll';

    // Top Tabs + Source Manager
    const top = document.createElement('div');
    top.className = 'row-between';
    top.style.borderBottom = '1px solid #28282E';
    top.style.paddingBottom = '2px';
    top.innerHTML = `
      <div class="row" style="gap:18px">
        <button class="tab-btn ${State.marketTab === 'official' ? 'active' : ''}" data-mtab="official">官方商店</button>
        <button class="tab-btn ${State.marketTab === 'third_party' ? 'active' : ''}" data-mtab="third_party">第三方商店</button>
      </div>
      <div class="row">
        ${State.registryLiveLoaded ? '<span class="chip success" title="已从 GitHub Pages 官方源实时拉取最新索引">GitHub 实时索引</span>' : ''}
        <button class="btn btn-sm" id="btnSourceMgr">${icon('settings')} 来源管理</button>
      </div>
    `;
    top.querySelectorAll('[data-mtab]').forEach(b => {
      b.onclick = () => {
        State.marketTab = b.dataset.mtab;
        State.marketCategory = '__all__';
        renderMarketplace(host);
      };
    });
    top.querySelector('#btnSourceMgr').onclick = () => {
      showModal({
        title: '插件来源管理',
        bodyHtml: `
          <div class="item-row">
            <div>
              <div style="font-weight:600">官方插件商店 (GitHub Pages)</div>
              <div style="font-size:12px;color:#9CA3AF;font-family:var(--font-mono)">https://0511150.github.io/Easytier_Extension_v2_Registry/registry.json</div>
            </div>
            <span class="chip success">内置启用</span>
          </div>
          ${State.thirdPartySources.map((s, i) => `
            <div class="item-row">
              <div>
                <div style="font-weight:600">${esc(s.name)}</div>
                <div style="font-size:12px;color:#9CA3AF;font-family:var(--font-mono)">${esc(s.url)}</div>
              </div>
              <button class="btn btn-sm" data-toggle-src="${i}">${s.enabled ? '已启用' : '已停用'}</button>
            </div>
          `).join('')}
        `,
        footerButtons: [{ label: '完成', className: 'btn-accent' }],
        onMount: (c) => {
          c.querySelectorAll('[data-toggle-src]').forEach(btn => {
            btn.onclick = () => {
              const s = State.thirdPartySources[Number(btn.dataset.toggleSrc)];
              s.enabled = !s.enabled;
              btn.textContent = s.enabled ? '已启用' : '已停用';
            };
          });
        }
      });
    };
    page.appendChild(top);

    // Search + Category + Refresh
    const cats = [...new Set(State.registry.map(p => p.category))];
    const filterRow = document.createElement('div');
    filterRow.className = 'row';
    filterRow.innerHTML = `
      <span style="font-size:16px;font-weight:600;margin-right:6px">${State.marketTab === 'official' ? '官方商店' : '第三方商店'}</span>
      <input class="input" id="mSearch" style="flex:1;min-width:180px" placeholder="搜索插件..." value="${esc(State.marketSearch)}" />
      <select class="select" id="mCat" style="min-width:140px">
        <option value="__all__">全部分类</option>
        ${cats.map(c => `<option value="${esc(c)}" ${State.marketCategory === c ? 'selected' : ''}>${esc(c)}</option>`).join('')}
      </select>
      <button class="btn" id="mRefresh">${icon('refresh')} 刷新</button>
    `;
    page.appendChild(filterRow);

    const cardsWrap = document.createElement('div');
    cardsWrap.style.cssText = 'display:flex;flex-direction:column;gap:10px;';
    page.appendChild(cardsWrap);

    const renderCards = () => {
      if (State.marketTab === 'third_party') {
        cardsWrap.innerHTML = `<div class="card" style="color:#9CA3AF;text-align:center;padding:32px">当前未启用第三方商店插件源，可点右上角“来源管理”添加自定义 GitHub Pages 源。</div>`;
        return;
      }
      const q = State.marketSearch.trim().toLowerCase();
      const filtered = State.registry.filter(p => {
        if (State.marketCategory !== '__all__' && p.category !== State.marketCategory) return false;
        if (q && !(p.name.toLowerCase().includes(q) || p.description.toLowerCase().includes(q) || p.id.toLowerCase().includes(q))) return false;
        return true;
      });
      cardsWrap.innerHTML = '';
      for (const p of filtered) {
        const inst = State.installedPlugins[p.id];
        const card = document.createElement('div');
        card.className = 'market-card';
        card.innerHTML = `
          <div class="market-icon">${esc(p.icon)}</div>
          <div class="market-meta">
            <div class="market-name-row">
              <span class="market-name">${esc(p.name)}</span>
              <span class="market-ver">v${esc(p.version)}</span>
              <span class="chip">${esc(p.category)}</span>
              ${(p.tags || []).map(t => `<span class="chip accent">${esc(t)}</span>`).join('')}
              ${inst ? `<span class="chip ${inst.enabled ? 'success' : 'warning'}">${inst.enabled ? '已启用' : '已停用'}</span>` : ''}
            </div>
            <div class="market-desc">${esc(p.description)}</div>
          </div>
          <div class="market-actions"></div>
        `;
        const act = card.querySelector('.market-actions');
        if (!inst) {
          const btn = document.createElement('button');
          btn.className = 'btn btn-accent';
          btn.textContent = '安装';
          btn.onclick = () => {
            btn.disabled = true;
            btn.textContent = '下载中...';
            setTimeout(() => {
              State.installedPlugins[p.id] = { enabled: true, version: p.version };
              if (!window.ETApp.isPluginInSidebar(p.id)) {
                State.sidebarLayout.push({ type: 'plugin', id: p.id });
              }
              saveState();
              window.ETApp.renderSidebar();
              renderCards();
              notify(`已安装并启用“${p.name}” v${p.version}`, 'success');
            }, 420);
          };
          act.appendChild(btn);
        } else {
          const openBtn = document.createElement('button');
          openBtn.className = 'btn btn-sm';
          openBtn.textContent = '打开';
          openBtn.disabled = !inst.enabled;
          openBtn.onclick = () => window.ETApp.navigate(`plugin:${p.id}`);

          const togBtn = document.createElement('button');
          togBtn.className = 'btn btn-sm';
          togBtn.textContent = inst.enabled ? '停用' : '启用';
          togBtn.onclick = () => {
            inst.enabled = !inst.enabled;
            saveState();
            window.ETApp.renderSidebar();
            renderCards();
            notify(`已${inst.enabled ? '启用' : '停用'}“${p.name}”`, 'info');
          };

          const rmBtn = document.createElement('button');
          rmBtn.className = 'btn btn-sm btn-danger';
          rmBtn.textContent = '卸载';
          rmBtn.onclick = () => {
            delete State.installedPlugins[p.id];
            saveState();
            window.ETApp.renderSidebar();
            renderCards();
            notify(`已卸载“${p.name}”`, 'info');
          };

          act.appendChild(openBtn);
          act.appendChild(togBtn);
          act.appendChild(rmBtn);
        }
        cardsWrap.appendChild(card);
      }
    };

    filterRow.querySelector('#mSearch').oninput = (e) => { State.marketSearch = e.target.value; renderCards(); };
    filterRow.querySelector('#mCat').onchange = (e) => { State.marketCategory = e.target.value; renderCards(); };
    filterRow.querySelector('#mRefresh').onclick = async () => {
      notify('正在从 GitHub Pages 拉取最新插件索引...', 'info');
      await syncFromGitHub(() => {
        renderMarketplace(host);
        notify('官方插件商店已同步最新索引', 'success');
      });
    };

    renderCards();
    host.innerHTML = '';
    host.appendChild(page);
  }

  window.ETCorePages = { renderOverview, renderNetworkConfig, renderMarketplace };
})();
