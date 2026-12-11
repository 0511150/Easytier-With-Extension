// Main Application Controller: 3-tier sidebar, folder drag/drop, routing, live metrics
(function () {
  const { State, saveState, resetState, syncFromGitHub } = window.ETState;
  const { icon, esc, notify, showModal, showContextMenu, showGlobalConsent, openDetachedWindow } = window.ETUI;

  const PLUGIN_RENDERERS = {
    'clipboard-share': (h, o) => window.ETCollabPlugins.renderClipboardShare(h, o),
    'file-share': (h, o) => window.ETCollabPlugins.renderFileShare(h, o),
    'mouse-share': (h, o) => window.ETCollabPlugins.renderMouseShare(h, o),
    'screen-share': (h, o) => window.ETCollabPlugins.renderScreenShare(h, o),
    'mcp-share': (h, o) => window.ETToolPlugins.renderMcpShare(h, o),
    'peer-speedtest': (h, o) => window.ETToolPlugins.renderPeerSpeedTest(h, o),
    'remote-easytier': (h, o) => window.ETToolPlugins.renderRemoteEasyTier(h, o)
  };

  function getPluginMeta(id) {
    return State.registry.find(p => p.id === id) || { id, name: id, menuTitle: id, icon: '🧩' };
  }

  function isPluginInSidebar(id) {
    for (const node of State.sidebarLayout) {
      if (node.type === 'plugin' && node.id === id) return true;
      if (node.type === 'folder' && node.items.includes(id)) return true;
    }
    return false;
  }

  function removePluginFromLayout(id) {
    State.sidebarLayout = State.sidebarLayout.filter(n => !(n.type === 'plugin' && n.id === id));
    for (const n of State.sidebarLayout) {
      if (n.type === 'folder') n.items = n.items.filter(x => x !== id);
    }
  }

  function updateStatusPill() {
    const dotsEl = document.getElementById('brandNetworkDots');
    if (!dotsEl) return;
    dotsEl.innerHTML = State.networks.map(n =>
      `<span class="brand-net-dot ${n.running ? '' : 'off'}" title="${esc(n.displayName)}：${n.running ? '已连接' : '已断开'}"></span>`
    ).join('');
  }

  function makeNavItem(route, label, opts = {}) {
    const el = document.createElement('div');
    el.className = 'nav-item' + (State.activeRoute === route ? ' active' : '');
    el.dataset.route = route;
    el.innerHTML = `<span class="nav-indicator"></span><span class="nav-label">${esc(label)}</span>${opts.dot ? '<span class="nav-badge-dot"></span>' : ''}`;
    el.onclick = () => {
      navigate(route);
      closeMobileSidebar();
    };
    return el;
  }

  let dragPluginId = null;

  function renderSidebar() {
    const core = document.getElementById('coreMenuPanel');
    core.innerHTML = '';
    core.appendChild(makeNavItem('core:overview', '网络概览'));
    core.appendChild(makeNavItem('core:quick', '网络配置'));

    const market = document.getElementById('marketMenuPanel');
    market.innerHTML = '';
    market.appendChild(makeNavItem('market:main', '插件中心'));

    const panel = document.getElementById('pluginMenuPanel');
    panel.innerHTML = '';

    const renderPluginRow = (pid) => {
      const inst = State.installedPlugins[pid];
      if (!inst || !inst.enabled) return null;
      const meta = getPluginMeta(pid);
      const route = `plugin:${pid}`;
      const el = makeNavItem(route, meta.name);
      el.draggable = true;
      el.addEventListener('dragstart', (e) => {
        dragPluginId = pid;
        el.classList.add('dragging');
        e.dataTransfer.effectAllowed = 'move';
      });
      el.addEventListener('dragend', () => {
        el.classList.remove('dragging');
        dragPluginId = null;
      });
      el.addEventListener('dragover', (e) => {
        if (!dragPluginId || dragPluginId === pid) return;
        e.preventDefault();
        el.classList.add('drag-over');
      });
      el.addEventListener('dragleave', () => el.classList.remove('drag-over'));
      el.addEventListener('drop', (e) => {
        e.preventDefault();
        el.classList.remove('drag-over');
        if (!dragPluginId || dragPluginId === pid) return;
        removePluginFromLayout(dragPluginId);
        // Insert before target pid
        let placed = false;
        for (let i = 0; i < State.sidebarLayout.length; i++) {
          const n = State.sidebarLayout[i];
          if (n.type === 'plugin' && n.id === pid) {
            State.sidebarLayout.splice(i, 0, { type: 'plugin', id: dragPluginId });
            placed = true;
            break;
          }
          if (n.type === 'folder') {
            const idx = n.items.indexOf(pid);
            if (idx >= 0) {
              n.items.splice(idx, 0, dragPluginId);
              placed = true;
              break;
            }
          }
        }
        if (!placed) State.sidebarLayout.push({ type: 'plugin', id: dragPluginId });
        saveState();
        renderSidebar();
      });

      el.addEventListener('contextmenu', (e) => {
        e.preventDefault();
        showContextMenu(e.clientX, e.clientY, [
          {
            label: '在独立窗口中打开',
            onClick: () => openDetachedWindow(pid, meta.menuTitle, (body) => PLUGIN_RENDERERS[pid]?.(body))
          },
          { sep: true },
          {
            label: '停用插件',
            danger: true,
            onClick: () => {
              State.installedPlugins[pid].enabled = false;
              if (State.activeRoute === route) State.activeRoute = 'core:overview';
              saveState();
              renderSidebar();
              renderCurrent();
              notify(`已停用“${meta.name}”`, 'info');
            }
          }
        ]);
      });
      return el;
    };

    for (const node of State.sidebarLayout) {
      if (node.type === 'folder') {
        const folder = document.createElement('div');
        folder.className = 'nav-folder' + (node.collapsed ? ' collapsed' : '');
        const hdr = document.createElement('div');
        hdr.className = 'nav-folder-header';
        const visibleCount = node.items.filter(id => State.installedPlugins[id]?.enabled).length;
        hdr.innerHTML = `<span class="nav-folder-chevron">${icon('chevron')}</span>${icon('folder')}<span class="nav-label">${esc(node.name)}</span><span class="nav-folder-count">${visibleCount}</span>`;
        hdr.onclick = () => {
          node.collapsed = !node.collapsed;
          saveState();
          folder.classList.toggle('collapsed', node.collapsed);
        };
        hdr.addEventListener('dragover', (e) => {
          if (!dragPluginId) return;
          e.preventDefault();
          hdr.classList.add('drag-over');
        });
        hdr.addEventListener('dragleave', () => hdr.classList.remove('drag-over'));
        hdr.addEventListener('drop', (e) => {
          e.preventDefault();
          hdr.classList.remove('drag-over');
          if (!dragPluginId) return;
          removePluginFromLayout(dragPluginId);
          node.items.push(dragPluginId);
          node.collapsed = false;
          saveState();
          renderSidebar();
        });
        hdr.addEventListener('contextmenu', (e) => {
          e.preventDefault();
          showContextMenu(e.clientX, e.clientY, [
            {
              label: '重命名文件夹',
              onClick: () => showModal({
                title: '重命名文件夹',
                bodyHtml: `<input class="input input-full" id="rnFolder" value="${esc(node.name)}" />`,
                footerButtons: [
                  { label: '取消' },
                  {
                    label: '确定', className: 'btn-accent',
                    onClick: (c) => {
                      node.name = c.querySelector('#rnFolder').value.trim() || node.name;
                      saveState();
                      renderSidebar();
                    }
                  }
                ]
              })
            },
            {
              label: '解散文件夹',
              danger: true,
              onClick: () => {
                const idx = State.sidebarLayout.indexOf(node);
                const moved = node.items.map(id => ({ type: 'plugin', id }));
                State.sidebarLayout.splice(idx, 1, ...moved);
                saveState();
                renderSidebar();
              }
            }
          ]);
        });

        const children = document.createElement('div');
        children.className = 'nav-folder-children';
        for (const pid of node.items) {
          const row = renderPluginRow(pid);
          if (row) children.appendChild(row);
        }
        folder.appendChild(hdr);
        folder.appendChild(children);
        panel.appendChild(folder);
      } else if (node.type === 'plugin') {
        const row = renderPluginRow(node.id);
        if (row) panel.appendChild(row);
      }
    }
  }

  function navigate(route) {
    State.activeRoute = route;
    saveState();
    renderSidebar();
    renderCurrent();
  }

  function clearTitleBarExtras() {
    const st = document.getElementById('titleBarStatus');
    const ct = document.getElementById('titleBarControls');
    if (st) st.innerHTML = '';
    if (ct) ct.innerHTML = '';
  }

  function renderCurrent() {
    const host = document.getElementById('contentHost');
    const titleEl = document.getElementById('pageTitle');
    updateStatusPill();
    clearTitleBarExtras();

    if (State.activeRoute === 'core:overview') {
      titleEl.textContent = '网络概览';
      window.ETCorePages.renderOverview(host);
    } else if (State.activeRoute === 'core:quick') {
      titleEl.textContent = '网络配置';
      window.ETCorePages.renderNetworkConfig(host);
    } else if (State.activeRoute === 'market:main') {
      titleEl.textContent = '插件中心';
      window.ETCorePages.renderMarketplace(host);
    } else if (State.activeRoute.startsWith('plugin:')) {
      const pid = State.activeRoute.slice('plugin:'.length);
      const meta = getPluginMeta(pid);
      titleEl.textContent = meta.menuTitle;
      const fn = PLUGIN_RENDERERS[pid];
      if (fn) fn(host, {
        titleBarStatus: document.getElementById('titleBarStatus'),
        titleBarControls: document.getElementById('titleBarControls')
      });
      else host.innerHTML = `<div class="card">插件界面加载中...</div>`;
    }
  }

  function closeMobileSidebar() {
    document.getElementById('sidebar').classList.remove('open');
    document.getElementById('sidebarBackdrop').classList.add('hidden');
  }

  // Wire global buttons
  document.getElementById('btnMobileMenu').onclick = () => {
    document.getElementById('sidebar').classList.toggle('open');
    document.getElementById('sidebarBackdrop').classList.toggle('hidden');
  };
  document.getElementById('sidebarBackdrop').onclick = closeMobileSidebar;

  document.getElementById('btnNewFolder').onclick = () => {
    showModal({
      title: '新建插件文件夹',
      bodyHtml: `<input class="input input-full" id="newFolderIn" placeholder="文件夹名称，例如：常用工具" value="常用工具" />`,
      footerButtons: [
        { label: '取消' },
        {
          label: '创建', className: 'btn-accent',
          onClick: (c) => {
            const name = c.querySelector('#newFolderIn').value.trim();
            if (!name) return;
            State.sidebarLayout.unshift({ type: 'folder', id: 'fld-' + Date.now(), name, collapsed: false, items: [] });
            saveState();
            renderSidebar();
            notify(`已创建文件夹“${name}”（可直接拖入插件）`, 'success');
          }
        }
      ]
    });
  };

  document.getElementById('appVersionLink').onclick = async () => {
    notify('正在检查 GitHub 最新版本...', 'info');
    await syncFromGitHub(() => {
      const latest = State.latestReleaseVersion || State.appVersion;
      if (latest !== State.appVersion) {
        document.getElementById('appUpdateLink').classList.remove('hidden');
        notify(`发现新版本 ${latest}，可点旁边的 Update 查看`, 'success');
      } else {
        notify(`当前已是最新版本 ${State.appVersion}`, 'success');
      }
    });
  };

  document.getElementById('appUpdateLink').onclick = () => {
    window.open('https://github.com/0511150/Easytier-With-Extension/releases/latest', '_blank', 'noopener');
  };

  const toggleFullscreen = () => {
    State.fullscreen = !State.fullscreen;
    document.getElementById('appStage').classList.toggle('fullscreen', State.fullscreen);
    document.getElementById('btnToggleFrame').textContent = State.fullscreen ? '窗口视图' : '全屏视图';
  };
  document.getElementById('btnToggleFrame').onclick = toggleFullscreen;
  document.getElementById('chromeMax').onclick = toggleFullscreen;
  document.getElementById('chromeMin').onclick = toggleFullscreen;
  document.getElementById('chromeClose').onclick = () => navigate('core:overview');

  document.getElementById('btnResetDemo').onclick = () => {
    resetState();
    renderSidebar();
    renderCurrent();
    notify('演示数据已恢复为初始状态', 'info');
  };

  document.getElementById('btnTriggerConsent').onclick = () => {
    showGlobalConsent({
      title: '剪贴板共享请求',
      text: 'MacBook-Pro（10.10.0.2）请求与你共享剪贴板：同意后双方复制的文字和图片会互相同步',
      onAllow: () => notify('已同意 MacBook-Pro 的剪贴板共享请求', 'success'),
      onDeny: () => notify('已拒绝该请求', 'info')
    });
  };

  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') {
      const mb = document.getElementById('modalBackdrop');
      if (!mb.classList.contains('hidden')) {
        mb.classList.add('hidden');
        mb.innerHTML = '';
      }
    }
  });

  // Subtle live RTT jitter every 4s on Overview
  setInterval(() => {
    for (const p of State.peers) {
      if (!p.isSelf) p.rtt = Math.max(1.2, +(p.rtt + (Math.random() - 0.5) * 1.1).toFixed(1));
    }
  }, 4000);

  window.ETApp = { navigate, renderSidebar, renderCurrent, updateStatusPill, isPluginInSidebar };

  // Boot
  renderSidebar();
  renderCurrent();
  syncFromGitHub(() => {
    document.getElementById('appVersionLink').textContent = State.latestReleaseVersion || State.appVersion;
    if (State.activeRoute === 'market:main') renderCurrent();
  });
})();
