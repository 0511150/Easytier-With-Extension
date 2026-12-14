// Reusable UI primitives matching Avalonia EasyTierExt controls
(function () {
  const t = (en, zh) => window.ETI18n.t(en, zh);

  const ICONS = {
    refresh: '<svg width="15" height="15" viewBox="0 0 24 24" fill="none"><path d="M20 12a8 8 0 1 1-2.34-5.66 M20 4v5h-5" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    settings: '<svg width="15" height="15" viewBox="0 0 24 24" fill="none"><path d="M4 7h9 M17 7h3 M15 5v4 M4 17h3 M11 17h9 M9 15v4" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    power: '<svg width="16" height="16" viewBox="0 0 24 24" fill="none"><path d="M12 3v8 M6.34 6.34a8 8 0 1 0 11.32 0" stroke="currentColor" stroke-width="2.1" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    plus: '<svg width="15" height="15" viewBox="0 0 24 24" fill="none"><path d="M12 5v14 M5 12h14" stroke="currentColor" stroke-width="2" stroke-linecap="round"/></svg>',
    trash: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none"><path d="M4 7h16 M9 7V4h6v3 M6 7l1 13h10l1-13 M10 11v5 M14 11v5" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    more: '<svg width="15" height="15" viewBox="0 0 24 24" fill="currentColor"><circle cx="6" cy="12" r="1.8"/><circle cx="12" cy="12" r="1.8"/><circle cx="18" cy="12" r="1.8"/></svg>',
    folder: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none"><path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z" stroke="currentColor" stroke-width="1.9" stroke-linejoin="round"/></svg>',
    chevron: '<svg width="12" height="12" viewBox="0 0 12 12" fill="none"><path d="M3 4.5L6 7.5L9 4.5" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    upload: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none"><path d="M12 16V5 M7 10l5-5 5 5 M5 20h14" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    download: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none"><path d="M12 4v11 M7 10l5 5 5-5 M5 20h14" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    doc: '<svg width="15" height="15" viewBox="0 0 24 24" fill="none"><path d="M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8z M14 3v5h5 M9 13h6 M9 17h4" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    file: '<svg width="15" height="15" viewBox="0 0 24 24" fill="none"><path d="M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8z M14 3v5h5" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    filePlus: '<svg width="24" height="24" viewBox="0 0 24 24" fill="none"><path d="M13 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h5 M13 3l6 6 M13 3v6h6 M19 13v8 M15 17h8" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    monitor: '<svg width="15" height="15" viewBox="0 0 24 24" fill="none"><path d="M4 4h16a1 1 0 0 1 1 1v10a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1z M8 20h8 M12 16v4" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    mouse: '<svg width="15" height="15" viewBox="0 0 24 24" fill="none"><path d="M12 3a6 6 0 0 1 6 6v6a6 6 0 0 1-12 0V9a6 6 0 0 1 6-6z M12 7v4" stroke="currentColor" stroke-width="1.9" stroke-linecap="round"/></svg>',
    volume: '<svg width="15" height="15" viewBox="0 0 24 24" fill="none"><path d="M4 9h4l5-4v14l-5-4H4z M16.5 9a4 4 0 0 1 0 6 M19 6.5a7.5 7.5 0 0 1 0 11" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    globe: '<svg width="12" height="12" viewBox="0 0 24 24" fill="none"><path d="M12 3a9 9 0 1 1 0 18a9 9 0 1 1 0-18z M3 12h18 M12 3a13.5 13.5 0 0 1 0 18 M12 3a13.5 13.5 0 0 0 0 18" stroke="currentColor" stroke-width="2"/></svg>',
    lock: '<svg width="12" height="12" viewBox="0 0 24 24" fill="none"><path d="M6 11h12a1 1 0 0 1 1 1v8a1 1 0 0 1-1 1H6a1 1 0 0 1-1-1v-8a1 1 0 0 1 1-1z M8 11V7a4 4 0 0 1 8 0v4" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    cloud: '<svg width="12" height="12" viewBox="0 0 24 24" fill="none"><path d="M17.5 19H8a6 6 0 1 1 5.7-7.9h1.3a4 4 0 0 1 2.5 7.9z" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    checkCircle: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none"><path d="M12 3a9 9 0 1 1 0 18a9 9 0 1 1 0-18z M8 12l3 3 5-6" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    external: '<svg width="14" height="14" viewBox="0 0 24 24" fill="none"><path d="M14 4h6v6 M20 4l-9 9 M18 14v4a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h4" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"/></svg>'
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

  function setTitleBar(statusHtml, controlsHtml, onBind) {
    const status = document.getElementById('titleBarStatus');
    const controls = document.getElementById('titleBarControls');
    if (status) status.innerHTML = statusHtml || '';
    if (controls) controls.innerHTML = controlsHtml || '';
    if (onBind) onBind(status, controls);
  }

  function showModal({ title, bodyHtml, footerButtons = [], wide = false, onMount }) {
    const backdrop = document.getElementById('modalBackdrop');
    backdrop.innerHTML = `
      <div class="modal-card ${wide ? 'wide' : ''}" role="dialog" aria-modal="true">
        <div class="modal-header">
          <span>${esc(title)}</span>
          <button class="icon-mini-btn" data-close-modal title="${esc(t('Close', '关闭'))}">✕</button>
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

  function confirmDialog({ title, message, primaryText, danger = false, onConfirm }) {
    showModal({
      title,
      bodyHtml: `<div style="color:#D1D5DB;line-height:1.6">${esc(message)}</div>`,
      footerButtons: [
        { label: t('Cancel', '取消') },
        { label: primaryText || t('Confirm', '确认'), className: danger ? 'btn-danger' : 'btn-accent', onClick: () => { if (onConfirm) onConfirm(); } }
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
            <span class="chip accent">${t(`Auto-deny in ${left}s`, `${left}s 后自动拒绝`)}</span>
          </div>
          <div style="font-size:12.5px;color:#D1D5DB;margin-bottom:12px;line-height:1.5">${esc(text)}</div>
          <div class="row" style="justify-content:flex-end">
            <button class="btn btn-sm" id="consentDeny">${esc(t('Deny', '拒绝'))}</button>
            <button class="btn btn-sm btn-accent" id="consentAllow">${esc(t('Allow', '同意'))}</button>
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
        notify(t('Peer request timed out and was denied', '对端授权请求已超时自动拒绝'), 'warning');
      } else {
        render();
      }
    }, 1000);
  }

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
        <span style="font-size:13px;font-weight:600">${esc(title)} <span style="color:#8E929F;font-weight:400">· ${esc(t('Pop-out window', '独立窗口'))}</span></span>
        <button class="icon-mini-btn" data-close title="${esc(t('Close window', '关闭独立窗口'))}">✕</button>
      </div>
      <div class="detached-body"></div>
    `;
    win.addEventListener('mousedown', () => { win.style.zIndex = ++zSeed; });
    win.querySelector('[data-close]').onclick = () => win.remove();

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

  // Anchored Popover (matches Avalonia DeclarativePluginRenderer.Overlay)
  let activePopover = null;
  let activeAnchor = null;

  function closePopover() {
    if (activePopover) {
      activePopover.remove();
      activePopover = null;
      activeAnchor = null;
    }
  }

  function showPopover(anchorEl, { width = 440, align = 'right', bodyHtml = '', onMount } = {}) {
    if (activePopover && activeAnchor === anchorEl) {
      closePopover();
      return null;
    }
    closePopover();
    const pop = document.createElement('div');
    pop.className = 'anchored-popover';
    pop.style.width = width + 'px';
    pop.innerHTML = bodyHtml;
    document.body.appendChild(pop);

    const rect = anchorEl ? anchorEl.getBoundingClientRect() : { left: window.innerWidth / 2, right: window.innerWidth / 2, bottom: 80 };
    const popRect = pop.getBoundingClientRect();
    let left = align === 'left' ? rect.left : rect.right - popRect.width;
    left = Math.max(12, Math.min(window.innerWidth - popRect.width - 12, left));
    let top = rect.bottom + 8;
    if (top + popRect.height > window.innerHeight - 12) {
      top = Math.max(12, window.innerHeight - popRect.height - 12);
    }
    pop.style.left = left + 'px';
    pop.style.top = top + 'px';

    activePopover = pop;
    activeAnchor = anchorEl;
    if (onMount) onMount(pop, closePopover);
    return closePopover;
  }

  document.addEventListener('mousedown', (e) => {
    if (!activePopover) return;
    if (activePopover.contains(e.target)) return;
    if (activeAnchor && activeAnchor.contains(e.target)) return;
    closePopover();
  });

  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') closePopover();
  });

  window.ETUI = {
    icon, esc, notify, setTitleBar, showModal, confirmDialog,
    showContextMenu, hideContextMenu, showGlobalConsent,
    openDetachedWindow, makeToggle, showPopover, closePopover
  };
})();
