// Main Application Controller: 3-tier sidebar, bilingual UI, folder drag/drop, routing
(function () {
  const { State, saveState, resetState, syncFromGitHub, netLabel } = window.ETState;
  const { icon, esc, notify, showModal, showContextMenu, showGlobalConsent, openDetachedWindow, setTitleBar, closePopover } = window.ETUI;
  const t = (en, zh) => window.ETI18n.t(en, zh);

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
    return State.registry.find(p => p.id === id) || { id, name: id, nameZh: id, icon: '🧩' };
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
      `<span class="brand-net-dot ${n.running ? '' : 'off'}" title="${esc(netLabel(n))}: ${esc(n.running ? t('Connected', '已连接') : t('Disconnected', '已断开'))}"></span>`
    ).join('');
  }

  function syncStaticChromeTexts() {
    const lang = window.ETI18n.getLang();
    document.querySelectorAll('.lang-pill').forEach(btn => {
      btn.classList.toggle('active', btn.dataset.lang === lang);
    });
    const setText = (id, en, zh) => {
      const el = document.getElementById(id);
      if (el) el.textContent = t(en, zh);
    };
    setText('ribbonTitle', 'EasyTier with Extension · Interactive Web Preview', 'EasyTier with Extension · 纯前端交互体验站');
    setText('btnTriggerConsent', 'Simulate Peer Request', '模拟对端请求');
    const stage = document.getElementById('appStage');
    const isFs = stage && stage.classList.contains('fullscreen');
    setText('btnToggleFrame', isFs ? 'Windowed' : 'Fullscreen', isFs ? '窗口视图' : '全屏视图');
    setText('btnResetDemo', 'Reset', '重置演示');
    setText('btnGithubLink', 'GitHub', 'GitHub 仓库');
    setText('btnDownloadLink', 'Download', '下载客户端');
    setText('coreMenuLabel', 'EASYTIER CORE', 'EASYTIER 核心');
    setText('pluginMenuLabel', 'PLUGINS', '扩展插件');

    const ver = document.getElementById('appVersionLink');
    if (ver) {
      ver.textContent = State.appVersion;
      ver.title = t('Click to check for updates', '点击检查更新');
    }
  }

  function makeNavItem(route, label) {
    const el = document.createElement('div');
    el.className = 'nav-item' + (State.activeRoute === route ? ' active' : '');
    el.dataset.route = route;
    el.innerHTML = `<span class="nav-indicator"></span><span class="nav-label">${esc(label)}</span>`;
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
    core.appendChild(makeNavItem('core:overview', t('Overview', '网络概览')));
    core.appendChild(makeNavItem('core:quick', t('Settings', '设置')));

    const market = document.getElementById('marketMenuPanel');
    market.innerHTML = '';
    market.appendChild(makeNavItem('market:main', t('Plugin Center', '插件中心')));

    const panel = document.getElementById('pluginMenuPanel');
    panel.innerHTML = '';

    const renderPluginRow = (pid) => {
      const inst = State.installedPlugins[pid];
      if (!inst || !inst.enabled) return null;
      const meta = getPluginMeta(pid);
      const label = t(meta.name, meta.nameZh);
      const route = `plugin:${pid}`;
      const el = makeNavItem(route, label);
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
            label: t('Open in pop-out window', '在独立窗口中打开'),
            onClick: () => openDetachedWindow(pid, label, (body) => PLUGIN_RENDERERS[pid]?.(body, { detached: true }))
          },
          { sep: true },
          {
            label: t('Disable plugin', '停用插件'),
            danger: true,
            onClick: () => {
              State.installedPlugins[pid].enabled = false;
              if (State.activeRoute === route) State.activeRoute = 'core:overview';
              saveState();
              renderSidebar();
              renderCurrent();
              notify(t(`Disabled "${meta.name}"`, `已停用“${meta.nameZh}”`), 'info');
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
        folder.appendChild(hdr);

        const body = document.createElement('div');
        body.className = 'nav-folder-items';
        for (const pid of node.items) {
          const r = renderPluginRow(pid);
          if (r) body.appendChild(r);
        }
        folder.appendChild(body);
        panel.appendChild(folder);
      } else if (node.type === 'plugin') {
        const r = renderPluginRow(node.id);
        if (r) panel.appendChild(r);
      }
    }
  }

  function navigate(route) {
    State.activeRoute = route;
    saveState();
    renderSidebar();
    renderCurrent();
  }

  function renderCurrent() {
    const host = document.getElementById('contentHost');
    const titleEl = document.getElementById('pageTitle');
    closePopover();
    host.classList.remove('viewer-mode');
    setTitleBar('', '');

    if (State.activeRoute === 'core:overview') {
      titleEl.textContent = t('Overview', '网络概览');
      window.ETCorePages.renderOverview(host);
    } else if (State.activeRoute === 'core:quick') {
      titleEl.textContent = t('Settings', '设置');
      window.ETCorePages.renderNetworkConfig(host);
    } else if (State.activeRoute === 'market:main') {
      titleEl.textContent = t('Plugin Center', '插件中心');
      window.ETCorePages.renderMarketplace(host);
    } else if (State.activeRoute.startsWith('plugin:')) {
      const pid = State.activeRoute.slice('plugin:'.length);
      const meta = getPluginMeta(pid);
      titleEl.textContent = t(meta.name, meta.nameZh);
      if (PLUGIN_RENDERERS[pid]) {
        PLUGIN_RENDERERS[pid](host, {});
      } else {
        navigate('core:overview');
      }
    } else {
      navigate('core:overview');
    }
  }

  function closeMobileSidebar() {
    document.getElementById('sidebar')?.classList.remove('open');
    document.getElementById('sidebarBackdrop')?.classList.add('hidden');
  }

  function bindGlobalEvents() {
    // Prominent language switchers (both Demo Ribbon & Sidebar Footer)
    document.querySelectorAll('.lang-pill').forEach(btn => {
      btn.onclick = () => window.ETI18n.setLang(btn.dataset.lang);
    });

    window.ETI18n.onLangChange(() => {
      syncStaticChromeTexts();
      updateStatusPill();
      renderSidebar();
      renderCurrent();
    });

    document.getElementById('btnMobileMenu').onclick = () => {
      document.getElementById('sidebar').classList.toggle('open');
      document.getElementById('sidebarBackdrop').classList.toggle('hidden');
    };
    document.getElementById('sidebarBackdrop').onclick = closeMobileSidebar;

    document.getElementById('btnToggleFrame').onclick = () => {
      document.getElementById('appStage').classList.toggle('fullscreen');
      syncStaticChromeTexts();
    };
    document.getElementById('chromeMax').onclick = () => {
      document.getElementById('appStage').classList.toggle('fullscreen');
      syncStaticChromeTexts();
    };
    document.getElementById('chromeMin').onclick = () => {
      document.getElementById('appStage').classList.remove('fullscreen');
      syncStaticChromeTexts();
    };
    document.getElementById('chromeClose').onclick = () => navigate('core:overview');

    document.getElementById('btnResetDemo').onclick = () => {
      resetState();
      syncStaticChromeTexts();
      updateStatusPill();
      renderSidebar();
      renderCurrent();
      notify(t('Demo state reset', '已重置演示数据'), 'info');
    };

    document.getElementById('btnTriggerConsent').onclick = () => {
      showGlobalConsent({
        title: t('Screen Share · MacBook-Pro', '屏幕共享 · MacBook-Pro'),
        text: t('MacBook-Pro requests to view your primary display over Private (P2P).', 'MacBook-Pro 请求通过 Private（P2P）观看你的主屏幕。'),
        onAllow: () => notify(t('Approved screen share request from MacBook-Pro', '已同意 MacBook-Pro 的屏幕共享请求'), 'success'),
        onDeny: () => notify(t('Denied screen share request', '已拒绝屏幕共享请求'), 'info')
      });
    };

    document.getElementById('appVersionLink').onclick = () => {
      notify(t(`EasyTier with Extension ${State.appVersion} is up to date`, `EasyTier with Extension ${State.appVersion} 已是最新版本`), 'success');
    };

    document.getElementById('btnNewFolder').onclick = () => {
      showModal({
        title: t('New Folder', '新建文件夹'),
        bodyHtml: `<input class="input" id="newFolderName" placeholder="${esc(t('Folder name', '文件夹名称'))}" style="width:100%" />`,
        footerButtons: [
          { label: t('Cancel', '取消') },
          {
            label: t('Create', '创建'),
            className: 'btn-accent',
            onClick: (card) => {
              const name = card.querySelector('#newFolderName').value.trim();
              if (!name) return false;
              State.sidebarLayout.push({ type: 'folder', id: 'f-' + Date.now(), name, collapsed: false, items: [] });
              saveState();
              renderSidebar();
            }
          }
        ]
      });
    };
  }

  // Boot
  bindGlobalEvents();
  syncStaticChromeTexts();
  updateStatusPill();
  renderSidebar();
  renderCurrent();
  syncFromGitHub();

  window.ETApp = { navigate, renderSidebar, renderCurrent, updateStatusPill, isPluginInSidebar };
})();
