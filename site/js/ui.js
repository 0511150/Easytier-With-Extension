// Reusable UI primitives matching Avalonia EasyTierExt controls
(function () {
  const ICONS = {
    refresh: '<svg width="14" height="14" viewBox="0 0 16 16" fill="none"><path d="M13.5 8a5.5 5.5 0 1 1-1.4-3.7M13.5 2.5v2.8h-2.8" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    settings: '<svg width="14" height="14" viewBox="0 0 16 16" fill="none"><circle cx="8" cy="8" r="2.3" stroke="currentColor" stroke-width="1.3"/><path d="M8 1.8v1.5M8 12.7v1.5M1.8 8h1.5M12.7 8h1.5M3.6 3.6l1.1 1.1M11.3 11.3l1.1 1.1M12.4 3.6l-1.1 1.1M4.7 11.3l-1.1 1.1" stroke="currentColor" stroke-width="1.3" stroke-linecap="round"/></svg>',
    plus: '<svg width="14" height="14" viewBox="0 0 16 16" fill="none"><path d="M8 3v10M3 8h10" stroke="currentColor" stroke-width="1.5" stroke-linecap="round"/></svg>',
    trash: '<svg width="14" height="14" viewBox="0 0 16 16" fill="none"><path d="M3 4.5h10M6 4.5V3h4v1.5M4.5 4.5l.6 8.5h5.8l.6-8.5" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    more: '<svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor"><circle cx="3.5" cy="8" r="1.2"/><circle cx="8" cy="8" r="1.2"/><circle cx="12.5" cy="8" r="1.2"/></svg>',
    folder: '<svg width="14" height="14" viewBox="0 0 16 16" fill="none"><path d="M2 4.5A1.5 1.5 0 0 1 3.5 3h3l1.4 1.5h4.6A1.5 1.5 0 0 1 14 6v6a1.5 1.5 0 0 1-1.5 1.5h-9A1.5 1.5 0 0 1 2 12V4.5z" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round"/></svg>',
    chevron: '<svg width="12" height="12" viewBox="0 0 12 12" fill="none"><path d="M3 4.5L6 7.5L9 4.5" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    upload: '<svg width="14" height="14" viewBox="0 0 16 16" fill="none"><path d="M8 11V3.5M5 6l3-3 3 3M3 12.5h10" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    download: '<svg width="14" height="14" viewBox="0 0 16 16" fill="none"><path d="M8 3v7.5M5 8l3 3 3-3M3 12.5h10" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    doc: '<svg width="14" height="14" viewBox="0 0 16 16" fill="none"><path d="M4 2.5h5.5L12.5 5.5v8h-8.5v-11zM9.5 2.5v3h3M6 8.5h4M6 11h3" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    monitor: '<svg width="14" height="14" viewBox="0 0 16 16" fill="none"><rect x="2" y="2.5" width="12" height="8.5" rx="1.2" stroke="currentColor" stroke-width="1.3"/><path d="M6 13.5h4M8 11v2.5" stroke="currentColor" stroke-width="1.3" stroke-linecap="round"/></svg>',
    wireless: '<svg width="14" height="14" viewBox="0 0 16 16" fill="none"><path d="M2.5 6.2a8 8 0 0 1 11 0M4.8 8.6a4.8 4.8 0 0 1 6.4 0M7.2 11.2a1.4 1.4 0 0 1 1.6 0" stroke="currentColor" stroke-width="1.4" stroke-linecap="round"/><circle cx="8" cy="12.6" r="1" fill="currentColor"/></svg>',
    wirelessOff: '<svg width="14" height="14" viewBox="0 0 16 16" fill="none"><path d="M2.5 6.2a8 8 0 0 1 11 0M5.2 8.9a4.5 4.5 0 0 1 5.6 0M2.5 2.5l11 11" stroke="currentColor" stroke-width="1.4" stroke-linecap="round"/></svg>',
    external: '<svg width="14" height="14" viewBox="0 0 16 16" fill="none"><path d="M9.5 2.5h4v4M13.5 2.5L7.5 8.5M12 9.5v3.5a1 1 0 0 1-1 1H3.5a1 1 0 0 1-1-1V5.5a1 1 0 0 1 1-1H7" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" stroke-linejoin="round"/></svg>'
  };

  function icon(name) {
    return ICONS[name] || '';
  }

  function esc(str) {
    return String(str ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  let notifTimer = null;
  function notify(text, severity = 'info') {
    const el = document.getElementById('topNotification');
    const dot = document.getElementById('topNotifDot');
    const txt = document.getElementById('topNotifText');
    if (!el || !dot || !txt) return;
    dot.className = 'notif-dot ' + severity;
    txt.textContent = text;
    el.classList.remove('hidden');
    clearTimeout(notifTimer);
    notifTimer = setTimeout(() => el.classList.add('hidden'), 3200);
  }

  function showModal({ title, bodyHtml, footerButtons = [], wide = false, onMount }) {
    const backdrop = document.getElementById('modalBackdrop');
    backdrop.innerHTML = `
      <div class="modal-card ${wide ? 'wide' : ''}" role="dialog" aria-modal="true">
        <div class="modal-header">
          <span>${esc(title)}</span>
          <button class="icon-mini-btn" data-close-modal title="关闭">✕</button>
        </div>
        <div class="modal-body">${bodyHtml}</div>
        ${footerButtons.length ? `<div class="modal-footer"></div>` : ''}
      </div>
    `;
    const card = backdrop.querySelector('.modal-card');
    const close = () => {
      backdrop.classList.add('hidden');
      backdrop.innerHTML = '';
    };
    card.querySelector('[data-close-modal]').onclick = close;
    backdrop.onclick = (e) => { if (e.target === backdrop) close(); };

    const footer = card.querySelector('.modal-footer');
    if (footer) {
      for (const b of footerButtons) {
        const btn = document.createElement('button');
        btn.className = 'btn ' + (b.className || '');
        btn.textContent = b.label;
        btn.onclick = () => {
          const res = b.onClick ? b.onClick(card, close) : undefined;
          if (res !== false && b.closeOnClick !== false) close();
        };
        footer.appendChild(btn);
      }
    }
    backdrop.classList.remove('hidden');
    if (onMount) onMount(card, close);
    return close;
  }

  function confirmDialog({ title, message, primaryText = '确认', danger = false, onConfirm }) {
    showModal({
      title,
      bodyHtml: `<div style="color:#D1D5DB;line-height:1.6">${esc(message)}</div>`,
      footerButtons: [
        { label: '取消' },
        { label: primaryText, className: danger ? 'btn-danger' : 'btn-accent', onClick: () => { if (onConfirm) onConfirm(); } }
      ]
    });
  }

  function showContextMenu(x, y, items) {
    const menu = document.getElementById('contextMenu');
    menu.innerHTML = '';
    for (const item of items) {
      if (item.sep) {
        const s = document.createElement('div');
        s.className = 'context-sep';
        menu.appendChild(s);
        continue;
      }
      const row = document.createElement('div');
      row.className = 'context-item' + (item.danger ? ' danger' : '');
      row.innerHTML = `<span>${esc(item.label)}</span>${item.right ? `<span style="color:#8E929F;font-size:12px">${esc(item.right)}</span>` : ''}`;
      row.onclick = () => {
        hideContextMenu();
        if (item.onClick) item.onClick();
      };
      menu.appendChild(row);
    }
    menu.classList.remove('hidden');
    const rect = menu.getBoundingClientRect();
    const left = Math.min(x, window.innerWidth - rect.width - 10);
    const top = Math.min(y, window.innerHeight - rect.height - 10);
    menu.style.left = Math.max(8, left) + 'px';
    menu.style.top = Math.max(8, top) + 'px';
  }

  function hideContextMenu() {
    const menu = document.getElementById('contextMenu');
    if (menu) menu.classList.add('hidden');
  }

  document.addEventListener('click', (e) => {
    const menu = document.getElementById('contextMenu');
    if (menu && !menu.classList.contains('hidden') && !menu.contains(e.target)) {
      hideContextMenu();
    }
  });

  // Global Consent Overlay (MainWindow.GlobalOverlay.cs replica)
  let consentTimer = null;
  function showGlobalConsent({ title, text, onAllow, onDeny }) {
    const host = document.getElementById('globalOverlayHost');
    clearInterval(consentTimer);
    let left = 25;
    const render = () => {
      host.innerHTML = `
        <div class="global-consent-card">
          <div class="row-between" style="margin-bottom:6px">
            <span style="font-weight:600;color:#F3F4F6">${esc(title)}</span>
            <span class="chip accent">${left}s 后自动拒绝</span>
          </div>
          <div style="font-size:12.5px;color:#D1D5DB;margin-bottom:12px;line-height:1.5">${esc(text)}</div>
          <div class="row" style="justify-content:flex-end">
            <button class="btn btn-sm" id="consentDeny">拒绝</button>
            <button class="btn btn-sm btn-accent" id="consentAllow">同意</button>
          </div>
        </div>
      `;
      host.querySelector('#consentAllow').onclick = () => {
        clearInterval(consentTimer);
        host.innerHTML = '';
        if (onAllow) onAllow();
      };
      host.querySelector('#consentDeny').onclick = () => {
        clearInterval(consentTimer);
        host.innerHTML = '';
        if (onDeny) onDeny();
      };
    };
    render();
    consentTimer = setInterval(() => {
      left -= 1;
      if (left <= 0) {
        clearInterval(consentTimer);
        host.innerHTML = '';
        notify('对端授权请求已超时自动拒绝', 'warning');
      } else {
        render();
      }
    }, 1000);
  }

  // Detached Plugin Window (MainWindow.PluginWindows.cs replica)
  let zSeed = 91;
  function openDetachedWindow(pluginId, title, renderFn) {
    const layer = document.getElementById('detachedLayer');
    const existing = layer.querySelector(`[data-detached="${pluginId}"]`);
    if (existing) {
      existing.style.zIndex = ++zSeed;
      return;
    }
    const win = document.createElement('div');
    win.className = 'detached-window';
    win.dataset.detached = pluginId;
    win.style.left = Math.max(40, (window.innerWidth - 680) / 2 + (Math.random() * 40 - 20)) + 'px';
    win.style.top = Math.max(56, (window.innerHeight - 500) / 2 + (Math.random() * 30 - 15)) + 'px';
    win.style.zIndex = ++zSeed;
    win.innerHTML = `
      <div class="detached-titlebar">
        <span style="font-size:13px;font-weight:600">${esc(title)} <span style="color:#8E929F;font-weight:400">· 独立窗口</span></span>
        <button class="icon-mini-btn" data-close title="关闭独立窗口">✕</button>
      </div>
      <div class="detached-body"></div>
    `;
    win.addEventListener('mousedown', () => { win.style.zIndex = ++zSeed; });
    win.querySelector('[data-close]').onclick = () => win.remove();

    // Dragging
    const bar = win.querySelector('.detached-titlebar');
    bar.addEventListener('mousedown', (e) => {
      if (e.target.closest('button')) return;
      const startX = e.clientX - win.offsetLeft;
      const startY = e.clientY - win.offsetTop;
      const onMove = (ev) => {
        win.style.left = Math.max(0, Math.min(window.innerWidth - 120, ev.clientX - startX)) + 'px';
        win.style.top = Math.max(36, Math.min(window.innerHeight - 60, ev.clientY - startY)) + 'px';
      };
      const onUp = () => {
        window.removeEventListener('mousemove', onMove);
        window.removeEventListener('mouseup', onUp);
      };
      window.addEventListener('mousemove', onMove);
      window.addEventListener('mouseup', onUp);
    });

    layer.appendChild(win);
    const body = win.querySelector('.detached-body');
    renderFn(body);
  }

  function makeToggle(checked, onLabel, offLabel, onChange) {
    const wrap = document.createElement('label');
    wrap.className = 'toggle-wrap';
    wrap.innerHTML = `<span class="toggle ${checked ? 'on' : ''}"></span><span>${esc(checked ? onLabel : offLabel)}</span>`;
    wrap.onclick = (e) => {
      e.preventDefault();
      const next = !wrap.querySelector('.toggle').classList.contains('on');
      wrap.querySelector('.toggle').classList.toggle('on', next);
      wrap.querySelector('span:last-child').textContent = next ? onLabel : offLabel;
      if (onChange) onChange(next);
    };
    return wrap;
  }

  window.ETUI = {
    icon, esc, notify, showModal, confirmDialog,
    showContextMenu, hideContextMenu, showGlobalConsent,
    openDetachedWindow, makeToggle
  };
})();
