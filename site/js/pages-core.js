// Core Pages: Overview, Settings (General / Advanced / Client Settings / Logs), Plugin Center
(function () {
  const { State, saveState, buildToml, syncFromGitHub, netLabel } = window.ETState;
  const { icon, esc, notify, showModal, confirmDialog, makeToggle, showPopover } = window.ETUI;
  const t = (en, zh) => window.ETI18n.t(en, zh);

  const ADV_FLAGS = [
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

  // ===================== 1. OVERVIEW (Screenshot 1) =====================
  function renderOverview(host) {
    host.innerHTML = '';
    const wrap = document.createElement('div');
    wrap.className = 'fill-page';

    // Network cards (fixed at top)
    const netStack = document.createElement('div');
    netStack.className = 'stack';
    netStack.style.cssText = 'gap:10px;flex-shrink:0';
    for (const net of State.networks) {
      const card = document.createElement('div');
      card.className = 'card';
      card.style.padding = '12px 18px';
      card.innerHTML = `
        <div class="row-between">
          <div style="font-size:14.5px;font-weight:600;color:#F3F4F6">${esc(netLabel(net))}</div>
          <div class="row" style="gap:10px" data-actions></div>
        </div>
      `;
      const actions = card.querySelector('[data-actions]');
      actions.appendChild(makeToggle(
        net.running,
        t('Connected', '已连接'),
        t('Disconnected', '已断开'),
        (on) => {
          net.running = on;
          saveState();
          window.ETApp.updateStatusPill();
          renderOverview(host);
          notify(on
            ? t(`Connected to ${netLabel(net)}`, `已连接网络 ${netLabel(net)}`)
            : t(`Disconnected ${netLabel(net)}`, `已断开网络 ${netLabel(net)}`),
          on ? 'success' : 'info');
        }
      ));

      const delBtn = document.createElement('button');
      delBtn.className = 'btn btn-sm';
      delBtn.textContent = t('Delete', '删除');
      delBtn.onclick = () => {
        if (State.networks.length <= 1) {
          notify(t('Keep at least one network profile', '至少保留一个网络配置'), 'warning');
          return;
        }
        confirmDialog({
          title: t('Delete Network', '删除网络'),
          message: t(`Remove network "${netLabel(net)}"?`, `确定删除网络“${netLabel(net)}”吗？`),
          primaryText: t('Delete', '删除'),
          danger: true,
          onConfirm: () => {
            State.networks = State.networks.filter(x => x.id !== net.id);
            if (State.selectedNetworkId === net.id) State.selectedNetworkId = State.networks[0].id;
            saveState();
            window.ETApp.updateStatusPill();
            renderOverview(host);
          }
        });
      };
      actions.appendChild(delBtn);
      netStack.appendChild(card);
    }
    wrap.appendChild(netStack);

    // Peer List Card (fills remaining height; only inner peer groups scroll)
    const peerCard = document.createElement('div');
    peerCard.className = 'card fill-card';
    peerCard.style.padding = '16px 18px';
    peerCard.innerHTML = `
      <div class="row-between" style="margin-bottom:12px;flex-shrink:0">
        <div class="row" style="gap:10px">
          <span style="font-size:14.5px;font-weight:600;color:#F3F4F6">${esc(t('Peer List', '组网 Peer 节点列表'))}</span>
          <button class="btn btn-sm" id="btnNewNet">+ ${esc(t('New Network', '新建网络实例'))}</button>
        </div>
        <div class="row" style="gap:8px">
          <select class="select" id="peerFilterSel" style="min-width:170px">
            <option value="all">${esc(t('All online networks', '全部在线网络'))}</option>
            ${State.networks.map(n => `<option value="${esc(n.id)}" ${State.peerFilter === n.id ? 'selected' : ''}>${esc(netLabel(n))}</option>`).join('')}
          </select>
          <button class="btn btn-icon" id="btnRefreshPeers" title="${esc(t('Refresh', '刷新'))}">${icon('refresh')}</button>
        </div>
      </div>
      <div class="peer-table-head" style="flex-shrink:0">
        <div>${esc(t('Network', '所属网络'))}</div>
        <div>${esc(t('Hostname', '主机名'))}</div>
        <div>${esc(t('Virtual IP', '虚拟 IP'))}</div>
        <div>${esc(t('Mode', '传输模式'))}</div>
        <div>${esc(t('Latency (RTT)', '延迟 (RTT)'))}</div>
        <div>${esc(t('Loss', '丢包率'))}</div>
        <div>${esc(t('NAT Type', 'NAT 类型'))}</div>
      </div>
      <div class="peer-groups-wrap scroll-area" id="peerGroupsWrap"></div>
    `;

    peerCard.querySelector('#btnNewNet').onclick = () => {
      const idx = State.networks.length + 1;
      const id = 'net-' + Date.now();
      const newNet = {
        id,
        displayName: `Mesh-${idx}`,
        networkName: `Mesh-${idx}`,
        networkSecret: 'demo-key',
        hostname: 'Workstation',
        peerScheme: 'TCP',
        peerHost: 'public.easytier.top:11010',
        peers: ['tcp://public.easytier.top:11010'],
        dhcp: true,
        staticIpv4: `10.10.${idx}.1`,
        protocol: 'quic',
        fec: false,
        gameCompat: true,
        fullyTrusted: false,
        autoStart: false,
        running: false,
        flags: { multi_thread: true, udp_broadcast_relay: true },
        proxyCidrs: [],
        listeners: [],
        mappedListeners: [],
        peersTable: [
          { host: 'Workstation', ip: `10.10.${idx}.1`, mode: 'LOCAL', rtt: '-', loss: '-', nat: 'PortRestricted', local: true }
        ],
        logs: [`[now] Created network Mesh-${idx}`]
      };
      State.networks.push(newNet);
      State.selectedNetworkId = id;
      saveState();
      window.ETApp.updateStatusPill();
      window.ETApp.navigate('core:quick');
      notify(t(`Created network ${newNet.displayName}`, `已创建网络 ${newNet.displayName}`), 'success');
    };

    peerCard.querySelector('#peerFilterSel').onchange = (e) => {
      State.peerFilter = e.target.value;
      saveState();
      fillPeerGroups(peerCard.querySelector('#peerGroupsWrap'));
    };

    peerCard.querySelector('#btnRefreshPeers').onclick = () => {
      notify(t('Peer list refreshed', '已刷新节点列表'), 'info');
      fillPeerGroups(peerCard.querySelector('#peerGroupsWrap'));
    };

    fillPeerGroups(peerCard.querySelector('#peerGroupsWrap'));
    wrap.appendChild(peerCard);
    host.appendChild(wrap);
  }

  function fillPeerGroups(container) {
    container.innerHTML = '';
    const nets = State.networks.filter(n => n.running && (State.peerFilter === 'all' || State.peerFilter === n.id));
    if (!nets.length) {
      container.innerHTML = `<div style="padding:28px;text-align:center;color:#6B7280">${esc(t('No online networks', '暂无在线网络'))}</div>`;
      return;
    }
    for (const net of nets) {
      const box = document.createElement('div');
      box.className = 'peer-net-group';
      for (const p of (net.peersTable || [])) {
        const row = document.createElement('div');
        row.className = 'peer-net-row';
        row.innerHTML = `
          <div>${esc(netLabel(net))}</div>
          <div class="${p.local ? 'peer-host-local' : ''}">${esc(p.host)}</div>
          <div class="${p.local ? 'peer-ip-local' : 'peer-ip-remote'}">${esc(p.ip)}</div>
          <div class="${p.local ? 'peer-mode-local' : ''}">${esc(p.mode)}</div>
          <div>${esc(p.rtt)}</div>
          <div>${esc(p.loss)}</div>
          <div>${esc(p.nat)}</div>
        `;
        box.appendChild(row);
      }
      container.appendChild(box);
    }
  }

  // ===================== 2. SETTINGS (Screenshots 2-5) =====================
  function renderNetworkConfig(host) {
    host.innerHTML = '';
    const net = State.networks.find(n => n.id === State.selectedNetworkId) || State.networks[0];
    if (!net) return;

    const wrap = document.createElement('div');
    wrap.className = 'fill-page';

    // Network selector row (fixed)
    const topRow = document.createElement('div');
    topRow.className = 'row';
    topRow.style.cssText = 'gap:10px;flex-shrink:0';
    topRow.innerHTML = `
      <span style="color:#D1D5DB;font-size:13px">${esc(t('Editing network:', '当前编辑网络:'))}</span>
      <select class="select" id="editNetSel" style="min-width:190px">
        ${State.networks.map(n => `<option value="${esc(n.id)}" ${n.id === net.id ? 'selected' : ''}>${esc(netLabel(n))}</option>`).join('')}
      </select>
    `;
    topRow.querySelector('#editNetSel').onchange = (e) => {
      State.selectedNetworkId = e.target.value;
      saveState();
      renderNetworkConfig(host);
    };
    wrap.appendChild(topRow);

    // Main Card fills remaining height; only inner body scrolls; footer stays pinned!
    const card = document.createElement('div');
    card.className = 'card fill-card';
    card.style.padding = '0';
    card.innerHTML = `
      <div class="tabs-bar" style="padding:0 18px;border-bottom:1px solid #2A2A32;flex-shrink:0">
        <button class="tab-btn ${State.configTab === 'general' ? 'active' : ''}" data-tab="general">${esc(t('General', '普通设置'))}</button>
        <button class="tab-btn ${State.configTab === 'advanced' ? 'active' : ''}" data-tab="advanced">${esc(t('Advanced', '高级设置'))}</button>
        <button class="tab-btn ${State.configTab === 'client' ? 'active' : ''}" data-tab="client">${esc(t('Client Settings', '客户端设置'))}</button>
        <button class="tab-btn ${State.configTab === 'logs' ? 'active' : ''}" data-tab="logs">${esc(t('Logs', '运行日志'))}</button>
      </div>
      <div id="settingsTabBody" class="fill-card" style="padding:16px 20px"></div>
    `;
    card.querySelectorAll('.tab-btn').forEach(btn => {
      btn.onclick = () => {
        State.configTab = btn.dataset.tab;
        saveState();
        renderNetworkConfig(host);
      };
    });

    const body = card.querySelector('#settingsTabBody');
    if (State.configTab === 'general') renderGeneralTab(body, net, host);
    else if (State.configTab === 'advanced') renderAdvancedTab(body, net, host);
    else if (State.configTab === 'client') renderClientSettingsTab(body);
    else renderLogsTab(body, net, host);

    wrap.appendChild(card);
    host.appendChild(wrap);
  }

  function renderFooterBar(net, host) {
    const bar = document.createElement('div');
    bar.className = 'row-between';
    bar.style.cssText = 'margin-top:14px;padding-top:14px;border-top:1px solid #2A2A32;flex-shrink:0';
    bar.innerHTML = `
      <div class="row" style="gap:10px">
        <button class="btn" id="btnSaveCfg">${esc(t('Save', '保存配置'))}</button>
        <button class="btn btn-accent" id="btnSaveConn">${esc(t('Save & Connect', '保存并连接'))}</button>
        <label class="row" style="gap:6px;cursor:pointer;font-size:12.5px;color:#D1D5DB;margin-left:6px">
          <input type="checkbox" id="chkAutoStart" ${net.autoStart ? 'checked' : ''} style="accent-color:#C026D3" />
          <span>${esc(t('Auto-connect on startup', '软件启动后自动开启该网络'))}</span>
        </label>
      </div>
      <button class="btn" id="btnEditToml">${esc(t('Edit TOML', '文件编辑'))}</button>
    `;
    bar.querySelector('#chkAutoStart').onchange = (e) => { net.autoStart = e.target.checked; saveState(); };
    bar.querySelector('#btnSaveCfg').onclick = () => {
      saveState();
      notify(t('Network config saved', '网络配置已保存'), 'success');
    };
    bar.querySelector('#btnSaveConn').onclick = () => {
      net.running = true;
      saveState();
      window.ETApp.updateStatusPill();
      notify(t(`Saved and connected to ${net.displayName}`, `已保存并连接 ${net.displayName}`), 'success');
      window.ETApp.navigate('core:overview');
    };
    bar.querySelector('#btnEditToml').onclick = () => {
      showModal({
        title: `${net.displayName}.toml`,
        wide: true,
        bodyHtml: `<textarea class="textarea" style="min-height:300px;font-family:var(--font-mono);font-size:12.5px">${esc(buildToml(net))}</textarea>`,
        footerButtons: [
          { label: t('Close', '关闭') },
          { label: t('Save', '保存'), className: 'btn-accent', onClick: () => notify(t('TOML saved', 'TOML 配置已保存'), 'success') }
        ]
      });
    };
    return bar;
  }

  function renderGeneralTab(body, net, host) {
    body.innerHTML = `
      <div class="stack scroll-area" style="gap:12px;padding-right:4px">
        <div class="row-between">
          <label style="color:#D1D5DB">${esc(t('Profile Name', '配置名称'))}</label>
          <input class="input" id="fDisplayName" value="${esc(netLabel(net))}" style="width:320px" />
        </div>
        <div class="row-between">
          <label style="color:#D1D5DB">${esc(t('Peer Address', 'Peer 地址'))}</label>
          <div class="row" style="gap:8px;width:320px">
            <select class="select" id="fScheme" style="width:88px">
              <option ${net.peerScheme === 'TCP' ? 'selected' : ''}>TCP</option>
              <option ${net.peerScheme === 'UDP' ? 'selected' : ''}>UDP</option>
              <option ${net.peerScheme === 'WS' ? 'selected' : ''}>WS</option>
              <option ${net.peerScheme === 'WSS' ? 'selected' : ''}>WSS</option>
            </select>
            <input class="input" id="fPeerHost" value="${esc(net.peerHost || 'public.easytier.top:11010')}" style="flex:1" />
          </div>
        </div>
        <div class="row-between">
          <label style="color:#D1D5DB">${esc(t('Network Name', '网络名称'))}</label>
          <input class="input" id="fNetName" value="${esc(net.networkName)}" style="width:320px" />
        </div>
        <div class="row-between">
          <label style="color:#D1D5DB">${esc(t('Network Secret', '网络密钥'))}</label>
          <input class="input" id="fNetSecret" value="${esc(net.networkSecret)}" style="width:320px" />
        </div>
        <div class="row-between">
          <label style="color:#D1D5DB">${esc(t('Hostname', '节点名'))}</label>
          <input class="input" id="fHostname" value="${esc(net.hostname)}" style="width:320px" />
        </div>
        <div class="row-between">
          <label style="color:#D1D5DB">${esc(t('Address', '地址'))}</label>
          <div class="row" style="gap:8px;width:320px">
            <input class="input" id="fIp" value="${esc(net.staticIpv4)}" style="flex:1" ${net.dhcp ? 'disabled' : ''} />
            <select class="select" id="fAddrMode" style="width:130px">
              <option value="static" ${!net.dhcp ? 'selected' : ''}>${esc(t('Static IPv4', '静态 IPv4'))}</option>
              <option value="dhcp" ${net.dhcp ? 'selected' : ''}>DHCP</option>
            </select>
          </div>
        </div>
        <div class="row-between">
          <label style="color:#D1D5DB">${esc(t('Protocol', '协议'))}</label>
          <select class="select" id="fProto" style="width:140px">
            <option value="quic" ${net.protocol === 'quic' ? 'selected' : ''}>QUIC</option>
            <option value="kcp" ${net.protocol === 'kcp' ? 'selected' : ''}>KCP</option>
            <option value="tcp" ${net.protocol === 'tcp' ? 'selected' : ''}>TCP</option>
          </select>
        </div>
        <div class="row-between">
          <label style="color:#D1D5DB">${esc(t('Forward Error Correction', '前向纠错'))}</label>
          <div id="slotFec"></div>
        </div>
        <div class="row-between">
          <label style="color:#D1D5DB">${esc(t('LAN Game Compatibility', '联机兼容'))}</label>
          <div id="slotCompat"></div>
        </div>
        <label class="row" style="gap:8px;cursor:pointer;margin-top:4px;color:#E5E7EB;font-size:13px">
          <input type="checkbox" id="fTrust" ${net.fullyTrusted ? 'checked' : ''} style="accent-color:#C026D3;width:15px;height:15px" />
          <span>${esc(t('Fully trust this network (all plugins work without pairing or approval)', '完全信任该网络（所有插件都无需配对，无需申请同意）'))}</span>
        </label>
      </div>
    `;

    body.querySelector('#fDisplayName').oninput = (e) => { net.displayName = e.target.value; net.customName = true; };
    body.querySelector('#fNetName').oninput = (e) => { net.networkName = e.target.value; };
    body.querySelector('#fNetSecret').oninput = (e) => { net.networkSecret = e.target.value; };
    body.querySelector('#fHostname').oninput = (e) => { net.hostname = e.target.value; };
    body.querySelector('#fPeerHost').oninput = (e) => { net.peerHost = e.target.value; net.peers = [`${net.peerScheme.toLowerCase()}://${net.peerHost}`]; };
    body.querySelector('#fScheme').onchange = (e) => { net.peerScheme = e.target.value; net.peers = [`${net.peerScheme.toLowerCase()}://${net.peerHost}`]; };
    body.querySelector('#fIp').oninput = (e) => { net.staticIpv4 = e.target.value; };
    body.querySelector('#fAddrMode').onchange = (e) => { net.dhcp = e.target.value === 'dhcp'; renderNetworkConfig(host); };
    body.querySelector('#fProto').onchange = (e) => { net.protocol = e.target.value; };
    body.querySelector('#fTrust').onchange = (e) => { net.fullyTrusted = e.target.checked; saveState(); };

    body.querySelector('#slotFec').appendChild(makeToggle(net.fec, t('On', '开启'), t('Off', '关闭'), v => { net.fec = v; saveState(); }));
    body.querySelector('#slotCompat').appendChild(makeToggle(net.gameCompat, t('On', '开启'), t('Off', '关闭'), v => { net.gameCompat = v; saveState(); }));
    body.appendChild(renderFooterBar(net, host));
  }

  function renderAdvancedForm(container, target, onRefresh) {
    target.flags = target.flags || {};
    target.proxyCidrs = target.proxyCidrs || [];
    target.listeners = target.listeners || [];
    target.mappedListeners = target.mappedListeners || [];
    target.exitNodes = target.exitNodes || [];
    target.aclChains = target.aclChains || [];
    target.aclDeclaredGroups = target.aclDeclaredGroups || [];
    target.aclMemberGroups = target.aclMemberGroups || [];
    target.portForwards = target.portForwards || [];

    const scroll = document.createElement('div');
    scroll.className = 'stack scroll-area';
    scroll.style.cssText = 'gap:16px;padding-right:6px';

    // 1. Feature Flags (24 checkboxes, 3 columns)
    const flagsWrap = document.createElement('div');
    flagsWrap.innerHTML = `
      <div style="font-size:13px;font-weight:600;color:#E5E7EB;margin-bottom:10px">${esc(t('Feature Flags', '功能开关'))}</div>
      <div style="display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:10px 16px" id="advFlagsGrid"></div>
    `;
    const grid = flagsWrap.querySelector('#advFlagsGrid');
    for (const [key, en, zh] of ADV_FLAGS) {
      const lbl = document.createElement('label');
      lbl.className = 'row';
      lbl.style.cssText = 'gap:7px;cursor:pointer;font-size:12.5px;color:#D1D5DB';
      lbl.innerHTML = `<input type="checkbox" ${target.flags[key] ? 'checked' : ''} style="accent-color:#C026D3" /><span>${esc(t(en, zh))}</span>`;
      lbl.querySelector('input').onchange = (e) => { target.flags[key] = e.target.checked; saveState(); };
      grid.appendChild(lbl);
    }
    scroll.appendChild(flagsWrap);

    // Helper for chip-list rows (CIDR, Listeners, Mapped Listeners, Exit Nodes)
    function makeChipRow(titleEn, titleZh, descEn, descZh, placeholderEn, placeholderZh, list) {
      const row = document.createElement('div');
      row.className = 'row-between';
      row.style.cssText = 'align-items:flex-start;padding-top:12px;border-top:1px solid #26262E;gap:14px';
      row.innerHTML = `
        <div style="min-width:0;flex:1">
          <div style="color:#E5E7EB;font-size:13px">${esc(t(titleEn, titleZh))}</div>
          <div style="color:#6B7280;font-size:11.5px;margin-top:2px">${esc(t(descEn, descZh))}</div>
        </div>
        <div style="width:360px;max-width:55%;flex-shrink:0">
          <div class="row" style="gap:8px">
            <input class="input" data-inp placeholder="${esc(t(placeholderEn, placeholderZh))}" style="flex:1" />
            <button class="btn btn-sm" data-add>${esc(t('Add', '添加'))}</button>
          </div>
          <div class="row" style="gap:6px;flex-wrap:wrap;margin-top:${list.length ? '8px' : '0'}" data-chips></div>
        </div>
      `;
      const chipsEl = row.querySelector('[data-chips]');
      list.forEach((item, idx) => {
        const c = document.createElement('span');
        c.className = 'chip';
        c.style.cssText = 'font-family:var(--font-mono);font-size:11.5px;cursor:pointer';
        c.innerHTML = `${esc(item)} <span style="margin-left:4px;color:#9CA3AF">×</span>`;
        c.onclick = () => { list.splice(idx, 1); saveState(); onRefresh(); };
        chipsEl.appendChild(c);
      });
      const addAction = () => {
        const inp = row.querySelector('[data-inp]');
        const v = inp.value.trim();
        if (!v) return;
        list.push(v);
        saveState();
        onRefresh();
      };
      row.querySelector('[data-add]').onclick = addAction;
      row.querySelector('[data-inp]').onkeydown = (e) => { if (e.key === 'Enter') addAction(); };
      return row;
    }

    // 2-5. Subnet Proxy CIDR, Listeners, Mapped Listeners, Exit Nodes
    scroll.appendChild(makeChipRow(
      'Subnet Proxy CIDR', '子网代理 CIDR',
      'Share your local subnet with other peers on the virtual network', '把本机所在的局域网共享给虚拟网络中的其他节点',
      'e.g. 192.168.1.0/24, or map a->b', '如 192.168.1.0/24，映射写 网段->网段',
      target.proxyCidrs
    ));
    scroll.appendChild(makeChipRow(
      'Listeners', '监听地址',
      'Addresses other peers can connect to; leave empty to connect outbound only', '其他节点可以连接的地址；不填表示不监听，只主动连接 Peer',
      'e.g. tcp://0.0.0.0:11010', '如 tcp://0.0.0.0:11010',
      target.listeners
    ));
    scroll.appendChild(makeChipRow(
      'Mapped Listeners', '监听映射',
      'Public address advertised for your listeners', '手动指定监听地址的公网地址，其他节点用它连接本机',
      'e.g. tcp://1.2.3.4:11010', '如 tcp://1.2.3.4:11010',
      target.mappedListeners
    ));
    scroll.appendChild(makeChipRow(
      'Exit Nodes', '出口节点',
      'Route internet traffic through these nodes in order of priority', '经这些节点访问外网，排在前面的优先',
      'Virtual IP of exit node', '出口节点的虚拟 IP',
      target.exitNodes
    ));

    // 6-8. TUN Interface Name, MTU, Instance RX Rate Limit
    const tunBlock = document.createElement('div');
    tunBlock.className = 'stack';
    tunBlock.style.cssText = 'gap:12px;padding-top:12px;border-top:1px solid #26262E';
    tunBlock.innerHTML = `
      <div class="row-between" style="gap:14px">
        <label style="color:#E5E7EB;font-size:13px">${esc(t('TUN Interface Name', 'TUN 接口名称'))}</label>
        <input class="input" id="advTunName" value="${esc(target.devName ?? 'EasyTier_With_Extension')}" style="width:360px;max-width:55%" />
      </div>
      <div class="row-between" style="gap:14px">
        <label style="color:#E5E7EB;font-size:13px">MTU</label>
        <input class="input" id="advMtu" value="${esc(target.mtu ?? '')}" placeholder="${esc(t('Default 1380 (1360 when encrypted)', '默认 1380（加密时 1360）'))}" style="width:360px;max-width:55%" />
      </div>
      <div class="row-between" style="gap:14px">
        <div>
          <div style="color:#E5E7EB;font-size:13px">${esc(t('Instance RX Rate Limit', '实例接收限速'))}</div>
          <div style="color:#6B7280;font-size:11.5px">${esc(t('Limit total inbound bandwidth for this network', '限制本网络的总入站速率'))}</div>
        </div>
        <div class="row" style="gap:8px;width:360px;max-width:55%">
          <input class="input" id="advRxLimit" value="${esc(target.rxLimit ?? '')}" placeholder="${esc(t('Unlimited', '不限'))}" style="flex:1" />
          <span style="font-size:12px;color:#9CA3AF;white-space:nowrap">Mbit/s</span>
        </div>
      </div>
    `;
    tunBlock.querySelector('#advTunName').oninput = (e) => { target.devName = e.target.value; saveState(); };
    tunBlock.querySelector('#advMtu').oninput = (e) => { target.mtu = e.target.value; saveState(); };
    tunBlock.querySelector('#advRxLimit').oninput = (e) => { target.rxLimit = e.target.value; saveState(); };
    scroll.appendChild(tunBlock);

    // 9-12. VPN Portal, Network Whitelist, Custom Routes, SOCKS5 Server
    const toggleSpecs = [
      ['vpnPortal', 'VPN Portal', 'VPN Portal', 'Allow WireGuard clients to join the virtual network', '允许 WireGuard 客户端接入虚拟网络'],
      ['netWhitelist', 'Network Whitelist', '网络白名单', 'Only relay traffic for these networks; relays for all when off', '只为这些网络中转流量；不开启时为所有网络中转'],
      ['customRoutes', 'Custom Routes', '自定义路由', 'Manually specify route CIDRs; disables subnet proxy and peer routes', '手动指定路由网段，会停用子网代理与其他节点传播的路由'],
      ['socks5', 'SOCKS5 Server', 'socks5 服务器', 'Start a local SOCKS5 proxy to reach the virtual network', '本机开一个 socks5 代理，经它访问虚拟网络']
    ];
    const togglesBlock = document.createElement('div');
    togglesBlock.className = 'stack';
    togglesBlock.style.cssText = 'gap:12px;padding-top:12px;border-top:1px solid #26262E';
    for (const [key, en, zh, dEn, dZh] of toggleSpecs) {
      const r = document.createElement('div');
      r.className = 'row-between';
      r.style.gap = '14px';
      r.innerHTML = `
        <div>
          <div style="color:#E5E7EB;font-size:13px">${esc(t(en, zh))}</div>
          <div style="color:#6B7280;font-size:11.5px;margin-top:2px">${esc(t(dEn, dZh))}</div>
        </div>
        <div data-t></div>
      `;
      r.querySelector('[data-t]').appendChild(makeToggle(!!target[key], t('On', '开启'), t('Off', '关闭'), (v) => { target[key] = v; saveState(); }));
      togglesBlock.appendChild(r);
    }
    scroll.appendChild(togglesBlock);

    // 13. Access Control (ACL)
    const aclBlock = document.createElement('div');
    aclBlock.style.cssText = 'padding-top:14px;border-top:1px solid #26262E';
    aclBlock.innerHTML = `
      <div class="row-between" style="margin-bottom:6px">
        <div>
          <div style="font-size:13.5px;font-weight:600;color:#E5E7EB">${esc(t('Access Control', '访问控制'))}</div>
          <div style="color:#6B7280;font-size:11.5px;margin-top:2px">${esc(t('ACL rules restrict communication between peers. Evaluated top-to-bottom; unmatched traffic uses the default action.', '访问控制列表：限制节点之间的通信。规则按从上到下的顺序匹配，没有匹配的规则时按默认动作处理'))}</div>
        </div>
        <button class="btn btn-sm" id="btnAddAclChain">+ ${esc(t('Add Rule Chain', '添加规则链'))}</button>
      </div>
      <div style="color:#8E929F;font-size:12px;margin:8px 0 12px" id="aclChainStatus">
        ${target.aclChains.length
          ? target.aclChains.map((c, i) => `<span class="chip" data-rm-chain="${i}" style="margin-right:6px;cursor:pointer">${esc(c)} ×</span>`).join('')
          : esc(t('No rule chains yet; all traffic is allowed', '还没有规则链，所有通信都允许'))}
      </div>
      <div style="padding:12px 14px;background:#1A1A1E;border:1px solid #2A2A32;border-radius:8px" class="stack">
        <div class="row-between">
          <span style="font-size:12.5px;color:#9CA3AF">${esc(t('Declared groups: define group names & secrets for ACL rule matching', '声明分组：在网络中定义分组名称与密钥，供规则按分组匹配'))}</span>
          <button class="btn btn-sm" id="btnAddDeclGroup">+ ${esc(t('Add Group', '添加分组'))}</button>
        </div>
        <div class="row-between" style="margin-top:10px;gap:14px">
          <div>
            <div style="color:#E5E7EB;font-size:13px">${esc(t('Member Groups', '节点所属分组'))}</div>
            <div style="color:#6B7280;font-size:11.5px">${esc(t('Groups this node belongs to', '当前节点加入的分组名称'))}</div>
          </div>
          <div class="row" style="gap:8px;width:360px;max-width:55%">
            <input class="input" id="inpMemberGrp" placeholder="${esc(t('Enter group name and click Add', '输入分组名后点添加'))}" style="flex:1" />
            <button class="btn btn-sm" id="btnAddMemberGrp">${esc(t('Add', '添加'))}</button>
          </div>
        </div>
        ${target.aclMemberGroups.length ? `<div class="row" style="gap:6px;flex-wrap:wrap;margin-top:8px">${target.aclMemberGroups.map((g, i) => `<span class="chip" data-rm-mgrp="${i}" style="cursor:pointer">${esc(g)} ×</span>`).join('')}</div>` : ''}
      </div>
    `;
    aclBlock.querySelector('#btnAddAclChain').onclick = () => {
      target.aclChains.push(`Chain-${target.aclChains.length + 1} (Inbound · Allow)`);
      saveState();
      onRefresh();
    };
    aclBlock.querySelectorAll('[data-rm-chain]').forEach(el => {
      el.onclick = () => { target.aclChains.splice(Number(el.dataset.rmChain), 1); saveState(); onRefresh(); };
    });
    aclBlock.querySelector('#btnAddDeclGroup').onclick = () => {
      notify(t('Added declared ACL group (demo)', '已添加声明分组（演示）'), 'success');
    };
    aclBlock.querySelector('#btnAddMemberGrp').onclick = () => {
      const v = aclBlock.querySelector('#inpMemberGrp').value.trim();
      if (!v) return;
      target.aclMemberGroups.push(v);
      saveState();
      onRefresh();
    };
    aclBlock.querySelectorAll('[data-rm-mgrp]').forEach(el => {
      el.onclick = () => { target.aclMemberGroups.splice(Number(el.dataset.rmMgrp), 1); saveState(); onRefresh(); };
    });
    scroll.appendChild(aclBlock);

    // 14. Port Forwarding
    const pfBlock = document.createElement('div');
    pfBlock.style.cssText = 'padding-top:14px;border-top:1px solid #26262E';
    pfBlock.innerHTML = `
      <div style="font-size:13.5px;font-weight:600;color:#E5E7EB">${esc(t('Port Forwarding', '端口转发'))}</div>
      <div style="color:#6B7280;font-size:11.5px;margin:3px 0 10px">${esc(t('Forward local ports to virtual network addresses, e.g. UDP 0.0.0.0:12345 → 10.126.126.1:23456', '把本机端口转发到虚拟网络中的地址，如本机 UDP 0.0.0.0:12345 转发到 10.126.126.1:23456'))}</div>
      ${target.portForwards.length ? `<div class="stack" style="gap:6px;margin-bottom:10px">${target.portForwards.map((pf, i) => `
        <div class="row-between" style="padding:8px 12px;background:#1A1A1E;border:1px solid #2A2A32;border-radius:6px;font-family:var(--font-mono);font-size:12px">
          <span>${esc(pf.proto.toUpperCase())} ${esc(pf.bind)} → ${esc(pf.dst)}</span>
          <button class="btn btn-sm" data-rm-pf="${i}">×</button>
        </div>
      `).join('')}</div>` : ''}
      <button class="btn btn-sm" id="btnAddPf">+ ${esc(t('Add Port Forward', '添加端口转发'))}</button>
    `;
    pfBlock.querySelector('#btnAddPf').onclick = () => {
      target.portForwards.push({ proto: 'tcp', bind: `0.0.0.0:${8080 + target.portForwards.length}`, dst: '10.10.0.2:8080' });
      saveState();
      onRefresh();
    };
    pfBlock.querySelectorAll('[data-rm-pf]').forEach(el => {
      el.onclick = () => { target.portForwards.splice(Number(el.dataset.rmPf), 1); saveState(); onRefresh(); };
    });
    scroll.appendChild(pfBlock);

    container.appendChild(scroll);
  }

  function renderAdvancedTab(body, net, host) {
    renderAdvancedForm(body, net, () => renderNetworkConfig(host));
    body.appendChild(renderFooterBar(net, host));
  }

  function renderClientSettingsTab(body) {
    const lang = window.ETI18n.getLang();
    body.innerHTML = `
      <div class="stack scroll-area" style="gap:18px;padding-right:4px">
        <div>
          <div style="font-size:13px;font-weight:600;color:#E5E7EB;margin-bottom:10px">${esc(t('Interface', '界面'))}</div>
          <div class="row-between">
            <div>
              <div style="color:#E5E7EB;font-size:13.5px">Language / 语言</div>
              <div style="color:#6B7280;font-size:12px">${esc(t('Switches instantly in this live demo. In the desktop app, networks stay connected when restarting.', '演示站立即生效；桌面端切换后重启界面生效，网络不会断开。'))}</div>
            </div>
            <select class="select" id="clientLangSel" style="min-width:180px">
              <option value="en" ${lang === 'en' ? 'selected' : ''}>English</option>
              <option value="zh" ${lang === 'zh' ? 'selected' : ''}>简体中文</option>
            </select>
          </div>
        </div>
        <div style="border-top:1px solid #2A2A32;padding-top:16px">
          <div style="font-size:13px;font-weight:600;color:#E5E7EB;margin-bottom:10px">${esc(t('EasyTier Core', 'EasyTier 核心'))}</div>
          <div class="row-between">
            <div>
              <div style="color:#F3F4F6;font-size:13.5px;font-weight:500">EasyTier ${esc(State.coreVersion)} ▾</div>
              <div class="row" style="gap:6px;margin-top:4px;color:#22C55E;font-size:12px">${icon('checkCircle')}<span>${esc(t('Bundled · Up to date', '随主程序 · 已是最新版本'))}</span></div>
            </div>
            <button class="btn" id="btnCheckCore">${icon('refresh')} ${esc(t('Check for updates', '检查更新'))}</button>
          </div>
        </div>
        <div style="border-top:1px solid #2A2A32;padding-top:16px">
          <div style="font-size:13px;font-weight:600;color:#E5E7EB;margin-bottom:12px">${esc(t('Startup & Permissions', '启动与授权'))}</div>
          <div class="stack" style="gap:14px">
            <div class="row-between">
              <div>
                <div style="color:#E5E7EB;font-size:13.5px">${esc(t('Launch at startup (start minimized to tray)', '开机自启动（登录系统后静默驻留托盘）'))}</div>
                <div style="color:#6B7280;font-size:12px">${esc(t('Starts silently via Windows Task Scheduler with administrator privileges, no UAC prompt.', '通过 Windows 任务计划程序在登录时以管理员权限启动，无需每次确认 UAC'))}</div>
              </div>
              <div id="slotAutoStartApp"></div>
            </div>
            <div class="row-between">
              <div>
                <div style="color:#E5E7EB;font-size:13.5px">${esc(t('Skip repeated elevation prompts', '免重复授权'))}</div>
                <div style="color:#6B7280;font-size:12px">${esc(t('Prompts for elevation once, then uses the scheduled task / helper automatically.', '开启后只在第一次启动时弹出“用户账户控制”，之后经计划任务以管理员身份启动，不再弹出。'))}</div>
              </div>
              <div id="slotSkipUac"></div>
            </div>
          </div>
        </div>
      </div>
    `;
    body.querySelector('#clientLangSel').onchange = (e) => window.ETI18n.setLang(e.target.value);
    body.querySelector('#btnCheckCore').onclick = () => notify(t(`EasyTier ${State.coreVersion} is up to date`, `EasyTier ${State.coreVersion} 已是最新版本`), 'success');
    body.querySelector('#slotAutoStartApp').appendChild(makeToggle(State.autoStartApp, t('On', '开启'), t('Off', '关闭'), v => { State.autoStartApp = v; saveState(); }));
    body.querySelector('#slotSkipUac').appendChild(makeToggle(State.skipRepeatedUac, t('On', '开启'), t('Off', '关闭'), v => { State.skipRepeatedUac = v; saveState(); }));
  }

  function renderLogsTab(body, net, host) {
    body.innerHTML = `
      <div class="row-between" style="margin-bottom:10px;flex-shrink:0">
        <span style="font-size:12.5px;color:#9CA3AF">${esc(netLabel(net))} · ${esc(t('Runtime Logs', '运行日志'))}</span>
        <button class="btn btn-sm" id="btnClearLogs">${esc(t('Clear Logs', '清空日志'))}</button>
      </div>
      <pre class="scroll-area" style="margin:0;padding:14px;background:#111114;border:1px solid #2A2A32;border-radius:8px;font-family:var(--font-mono);font-size:12px;line-height:1.6;color:#D1D5DB">${esc((net.logs || []).join('\n'))}</pre>
    `;
    body.querySelector('#btnClearLogs').onclick = () => {
      net.logs = [`[now] ${t('Logs cleared', '日志已清空')}`];
      saveState();
      renderNetworkConfig(host);
    };
  }

  // ===================== 3. PLUGIN CENTER (Screenshot 6 + Source Management Popover) =====================
  function renderMarketplace(host) {
    host.innerHTML = '';
    const wrap = document.createElement('div');
    wrap.className = 'fill-page';

    // Top tabs + settings (fixed)
    const topBar = document.createElement('div');
    topBar.className = 'row-between';
    topBar.style.cssText = 'border-bottom:1px solid #28282E;padding-bottom:8px;flex-shrink:0';
    topBar.innerHTML = `
      <div class="row" style="gap:16px">
        <button class="tab-btn ${State.marketTab === 'official' ? 'active' : ''}" data-mtab="official">${esc(t('Official Store', '官方商店'))}</button>
        <button class="tab-btn ${State.marketTab === 'custom' ? 'active' : ''}" data-mtab="custom">${esc(t('Third-party Stores', '第三方商店'))}</button>
      </div>
      <div class="row" style="gap:8px">
        <button class="btn btn-icon" id="btnMarketCfg" title="${esc(t('Source Management', '来源管理'))}">${icon('settings')}</button>
      </div>
    `;
    topBar.querySelectorAll('[data-mtab]').forEach(b => {
      b.onclick = () => { State.marketTab = b.dataset.mtab; renderMarketplace(host); };
    });
    topBar.querySelector('#btnMarketCfg').onclick = (e) => {
      showPopover(e.currentTarget, {
        width: 440,
        bodyHtml: `
          <div style="font-size:14.5px;font-weight:600;color:#F3F4F6;margin-bottom:14px">${esc(t('Source Management', '来源管理'))}</div>
          <div class="row-between" style="margin-bottom:8px">
            <span style="font-size:13px;font-weight:500;color:#E5E7EB">${esc(t('Third-party Sources', '第三方来源'))}</span>
            <button class="btn btn-sm" id="popAddSource">+ ${esc(t('Add Source', '添加来源'))}</button>
          </div>
          <div style="font-size:12px;color:#6B7280;margin-bottom:16px">${esc(t('No third-party sources yet. Click "+ Add Source" above to add one.', '暂无第三方订阅来源，点击右上角「+ 添加来源」新增。'))}</div>
          <div style="background:#17171B;border:1px solid #2A2A32;border-radius:8px;padding:12px;margin-bottom:14px">
            <div class="row-between" style="margin-bottom:10px">
              <span style="font-size:13px;font-weight:500;color:#E5E7EB">${esc(t('GitHub Download Mirror (Optional)', 'GitHub 下载加速（可选）'))}</span>
              <span style="color:#9CA3AF;font-size:12px">^</span>
            </div>
            <input class="input" id="popMirrorInp" value="${esc(State.githubMirror || '')}" placeholder="${esc(t('Optional, e.g. https://ghfast.top/ (leave empty for direct)', '可选，如 https://ghfast.top/（留空直连，仅作用于 GitHub 直链）'))}" style="width:100%" />
          </div>
          <div class="row-between">
            <span style="font-size:13px;font-weight:500;color:#E5E7EB">${esc(t('Local Plugin', '本地插件'))}</span>
            <button class="btn btn-sm" id="popImportZip">${esc(t('Import .zip', '导入 .zip'))}</button>
          </div>
        `,
        onMount: (pop) => {
          pop.querySelector('#popMirrorInp').oninput = (ev) => { State.githubMirror = ev.target.value; saveState(); };
          pop.querySelector('#popAddSource').onclick = () => notify(t('Add third-party registry URL (demo)', '添加第三方插件源地址（演示）'), 'info');
          pop.querySelector('#popImportZip').onclick = () => notify(t('Import local plugin .zip package (demo)', '导入本地插件 .zip 包（演示）'), 'info');
        }
      });
    };
    wrap.appendChild(topBar);

    if (State.marketTab === 'custom') {
      const empty = document.createElement('div');
      empty.className = 'card fill-card';
      empty.style.cssText = 'align-items:center;justify-content:center;color:#9CA3AF;padding:36px;text-align:center';
      empty.innerHTML = esc(t('No third-party plugin sources added yet. Click Source Management above to add a URL or import a local .zip.', '尚未添加第三方插件源，可点击右上角「来源管理」添加地址或导入本地 .zip 插件包。'));
      wrap.appendChild(empty);
      host.appendChild(wrap);
      return;
    }

    // Search + Category + Refresh bar (fixed)
    const filterBar = document.createElement('div');
    filterBar.className = 'row';
    filterBar.style.cssText = 'gap:10px;flex-shrink:0';
    filterBar.innerHTML = `
      <span style="font-size:14px;font-weight:600;color:#F3F4F6;white-space:nowrap">${esc(t('Official Store', '官方商店'))}</span>
      <input class="input" id="mktSearch" value="${esc(State.marketSearch)}" placeholder="${esc(t('Search plugins...', '搜索插件...'))}" style="flex:1" />
      <select class="select" id="mktCat" style="min-width:140px">
        <option value="all">${esc(t('All categories', '全部分类'))}</option>
        <option value="Productivity" ${State.marketCategory === 'Productivity' ? 'selected' : ''}>${esc(t('Productivity', '效率工具'))}</option>
        <option value="Collaboration" ${State.marketCategory === 'Collaboration' ? 'selected' : ''}>${esc(t('Collaboration', '远程协作'))}</option>
        <option value="Network tools" ${State.marketCategory === 'Network tools' ? 'selected' : ''}>${esc(t('Network tools', '网络工具'))}</option>
      </select>
      <button class="btn btn-icon" id="btnMktRefresh" title="${esc(t('Refresh store', '刷新商店'))}">${icon('refresh')}</button>
    `;
    filterBar.querySelector('#mktSearch').oninput = (e) => { State.marketSearch = e.target.value; renderList(); };
    filterBar.querySelector('#mktCat').onchange = (e) => { State.marketCategory = e.target.value; renderList(); };
    filterBar.querySelector('#btnMktRefresh').onclick = async () => {
      const ok = await syncFromGitHub();
      notify(ok ? t('Synced latest plugin registry', '已同步最新官方插件索引') : t('Store refreshed', '已刷新商店列表'), 'success');
      renderMarketplace(host);
    };
    wrap.appendChild(filterBar);

    // Only plugin cards list scrolls!
    const listEl = document.createElement('div');
    listEl.className = 'stack scroll-area';
    listEl.style.cssText = 'gap:10px;padding-right:4px';
    wrap.appendChild(listEl);

    function netBadge(tag) {
      if (tag === 'public') return `<span class="chip" style="background:rgba(59,130,246,0.16);color:#60A5FA;border:1px solid rgba(59,130,246,0.32)">${icon('globe')} ${esc(t('Public network', '公用网络'))}</span>`;
      if (tag === 'private') return `<span class="chip" style="background:rgba(168,85,247,0.16);color:#C084FC;border:1px solid rgba(168,85,247,0.32)">${icon('lock')} ${esc(t('Private network', '专用网络'))}</span>`;
      return `<span class="chip" style="background:rgba(107,114,128,0.18);color:#D1D5DB;border:1px solid rgba(107,114,128,0.35)">${icon('cloud')} ${esc(t('No network', '无需网络'))}</span>`;
    }

    function renderList() {
      listEl.innerHTML = '';
      const q = (State.marketSearch || '').trim().toLowerCase();
      const filtered = State.registry.filter(p => {
        if (State.marketCategory !== 'all' && p.category !== State.marketCategory) return false;
        if (!q) return true;
        return `${p.name} ${p.nameZh} ${p.description} ${p.descriptionZh}`.toLowerCase().includes(q);
      });

      for (const p of filtered) {
        const inst = State.installedPlugins[p.id];
        const card = document.createElement('div');
        card.className = 'card';
        card.style.padding = '14px 16px';
        card.innerHTML = `
          <div class="row-between" style="align-items:center;gap:14px">
            <div class="row" style="gap:14px;align-items:flex-start;min-width:0;flex:1">
              <div style="width:36px;height:36px;border-radius:8px;background:rgba(255,255,255,0.04);display:flex;align-items:center;justify-content:center;font-size:20px;flex-shrink:0;margin-top:2px">${p.icon}</div>
              <div style="min-width:0;flex:1">
                <div class="row" style="gap:8px;flex-wrap:wrap">
                  <span style="font-size:14.5px;font-weight:600;color:#F3F4F6">${esc(t(p.name, p.nameZh))}</span>
                  ${netBadge(p.netTag)}
                </div>
                <div style="font-size:12px;color:#8E929F;margin:3px 0 5px">EasyTier Extension · v${esc(p.version)}</div>
                <div style="font-size:12.5px;color:#D1D5DB;line-height:1.5;margin-bottom:8px">${esc(t(p.description, p.descriptionZh))}</div>
                <div class="row" style="gap:5px;flex-wrap:wrap">
                  ${p.platforms.map((pl, idx) => `<span style="font-size:11px;padding:2px 7px;border-radius:4px;background:${idx === 0 ? 'rgba(124,92,255,0.22)' : '#25252C'};color:${idx === 0 ? '#C4B5FD' : '#9CA3AF'};border:1px solid ${idx === 0 ? 'rgba(124,92,255,0.45)' : '#32323C'}">${esc(pl)}</span>`).join('')}
                </div>
              </div>
            </div>
            <div class="row" style="gap:10px;flex-shrink:0" data-pactions></div>
          </div>
        `;
        const pactions = card.querySelector('[data-pactions]');
        if (inst) {
          pactions.appendChild(makeToggle(inst.enabled, t('Enabled', '已启用'), t('Disabled', '已停用'), (on) => {
            inst.enabled = on;
            saveState();
            window.ETApp.renderSidebar();
          }));
          const unBtn = document.createElement('button');
          unBtn.className = 'btn btn-sm';
          unBtn.textContent = t('Uninstall', '卸载');
          unBtn.onclick = () => {
            delete State.installedPlugins[p.id];
            saveState();
            window.ETApp.renderSidebar();
            renderList();
            notify(t(`Uninstalled ${p.name}`, `已卸载 ${p.nameZh}`), 'info');
          };
          pactions.appendChild(unBtn);
        } else {
          const inBtn = document.createElement('button');
          inBtn.className = 'btn btn-sm btn-accent';
          inBtn.textContent = t('Install', '安装');
          inBtn.onclick = () => {
            State.installedPlugins[p.id] = { enabled: true, version: p.version };
            if (!window.ETApp.isPluginInSidebar(p.id)) State.sidebarLayout.push({ type: 'plugin', id: p.id });
            saveState();
            window.ETApp.renderSidebar();
            renderList();
            notify(t(`Installed ${p.name}`, `已安装 ${p.nameZh}`), 'success');
          };
          pactions.appendChild(inBtn);
        }
        listEl.appendChild(card);
      }
    }

    renderList();
    host.appendChild(wrap);
  }

  window.ETCorePages = { renderOverview, renderNetworkConfig, renderMarketplace, renderAdvancedForm };
})();
