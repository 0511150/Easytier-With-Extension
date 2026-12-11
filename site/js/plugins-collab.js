// Faithful 1:1 replicas of ClipboardShare, FileShare, MouseShare, ScreenShare (matching BuildSchema + DeclarativePluginRenderer)
(function () {
  const { State } = window.ETState;
  const { icon, esc, notify, showModal, showGlobalConsent } = window.ETUI;

  // ===================== 1. 剪贴板共享 (ClipboardShare/Program.cs BuildSchema) =====================
  // Real UI: NetworkAction (管理设备) + TitleBarControls (wireless toggle, settings gear);
  // Single full-height card "剪贴板历史" with "清空历史" in header, age legend, click-anywhere card copy + trash button only.
  function ageMeta(ts) {
    const diff = (Date.now() - ts) / 1000;
    if (diff < 60) return { color: '#10B981', label: '1 分钟内' };
    if (diff < 600) return { color: '#3B82F6', label: `${Math.floor(diff / 60)} 分钟前` };
    if (diff < 3600) return { color: '#8B5CF6', label: `${Math.floor(diff / 60)} 分钟前` };
    if (diff < 86400) return { color: '#F59E0B', label: `${Math.floor(diff / 3600)} 小时前` };
    return { color: '#6B7280', label: '更早' };
  }

  function renderClipboardShare(host, opts = {}) {
    const cs = State.clipboard;
    if (cs.autoWrite === undefined) cs.autoWrite = true;

    const openDevicesOverlay = () => {
      showModal({
        title: '共享设备',
        wide: true,
        bodyHtml: `
          <table class="et-table">
            <thead><tr><th>设备</th><th>所属网络</th><th>状态</th><th style="text-align:right">操作</th></tr></thead>
            <tbody>
              ${cs.pairedDevices.map((d, i) => `
                <tr>
                  <td><strong>${esc(d.name)}</strong> <span style="font-family:var(--font-mono);font-size:12px;color:#9CA3AF">${esc(d.ip)}</span></td>
                  <td>私有网路</td>
                  <td><span class="chip ${d.paired ? 'success' : ''}">${d.paired ? '已共享' : '未共享'}</span></td>
                  <td style="text-align:right">
                    ${d.paired
                      ? `<button class="btn btn-sm" data-unpair="${i}">取消共享</button>`
                      : `<button class="btn btn-sm btn-plugin-accent" data-share="${i}">共享</button>`}
                  </td>
                </tr>
              `).join('')}
            </tbody>
          </table>
        `,
        footerButtons: [{ label: '关闭' }],
        onMount: (c, close) => {
          c.querySelectorAll('[data-unpair]').forEach(b => {
            b.onclick = () => {
              const d = cs.pairedDevices[Number(b.dataset.unpair)];
              d.paired = false;
              close();
              renderClipboardShare(host, opts);
              notify(`已取消与 ${d.name} 的剪贴板共享`, 'info');
            };
          });
          c.querySelectorAll('[data-share]').forEach(b => {
            b.onclick = () => {
              const d = cs.pairedDevices[Number(b.dataset.share)];
              close();
              showGlobalConsent({
                title: '共享请求',
                text: `${d.name}（${d.ip}）请求与你共享剪贴板：同意后双方复制的文字和图片会互相同步`,
                onAllow: () => {
                  d.paired = true;
                  renderClipboardShare(host, opts);
                  notify(`已与 ${d.name} 建立剪贴板共享`, 'success');
                }
              });
            };
          });
        }
      });
    };

    const openSettingsOverlay = () => {
      showModal({
        title: '同步设置',
        bodyHtml: `
          <div class="option-row">
            <div class="option-label-wrap">
              <span class="option-label">自动清除</span>
              <span class="option-desc">按复制时间计算，不限条数；历史不写入磁盘</span>
            </div>
            <select class="select" id="csTtl">
              ${[[10, '复制 10 分钟后'], [30, '复制 30 分钟后'], [60, '复制 1 小时后'], [360, '复制 6 小时后'], [1440, '复制 24 小时后'], [0, '从不清除']].map(([v, l]) =>
                `<option value="${v}" ${cs.ttlMinutes === v ? 'selected' : ''}>${l}</option>`).join('')}
            </select>
          </div>
          <div class="option-row">
            <div class="option-label-wrap">
              <span class="option-label">同步图片</span>
              <span class="option-desc">单张图片不超过 20 MB；关闭后图片只记录在本机</span>
            </div>
            <input type="checkbox" id="csImg" ${cs.syncImages ? 'checked' : ''} />
          </div>
          <div class="option-row">
            <div class="option-label-wrap">
              <span class="option-label">写入剪贴板</span>
              <span class="option-desc">收到其他设备复制的内容后直接替换本机剪贴板；关闭后只加入历史，需要时点击卡片复制</span>
            </div>
            <input type="checkbox" id="csAutoWrite" ${cs.autoWrite ? 'checked' : ''} />
          </div>
        `,
        footerButtons: [
          { label: '取消' },
          {
            label: '保存', className: 'btn-plugin-accent',
            onClick: (c) => {
              cs.ttlMinutes = Number(c.querySelector('#csTtl').value);
              cs.syncImages = c.querySelector('#csImg').checked;
              cs.autoWrite = c.querySelector('#csAutoWrite').checked;
              notify('同步设置已保存', 'success');
            }
          }
        ]
      });
    };

    // TitleBar integration (exact match to MainWindow + DeclarativePluginRenderer.TitleBar.cs)
    if (opts.titleBarStatus) {
      const pairedNames = cs.pairedDevices.filter(d => d.paired).map(d => d.name).join('、') || '尚未配对设备';
      opts.titleBarStatus.innerHTML = `<button class="btn btn-icon btn-sm" id="tbCsDevices" title="管理设备（已配对：${esc(pairedNames)}）">${icon('monitor')}</button>`;
      opts.titleBarStatus.querySelector('#tbCsDevices').onclick = openDevicesOverlay;
    }
    if (opts.titleBarControls) {
      opts.titleBarControls.innerHTML = `
        <button class="btn btn-icon btn-sm ${cs.syncEnabled ? 'icon-wireless-on' : 'icon-wireless-off'}" id="tbCsToggle" title="${cs.syncEnabled ? '正在同步，点击暂停' : '已暂停同步，点击恢复'}">
          ${cs.syncEnabled ? icon('wireless') : icon('wirelessOff')}
        </button>
        <button class="btn btn-icon btn-sm" id="tbCsSettings" title="同步设置">${icon('settings')}</button>
      `;
      opts.titleBarControls.querySelector('#tbCsToggle').onclick = () => {
        cs.syncEnabled = !cs.syncEnabled;
        notify(cs.syncEnabled ? '剪贴板同步已恢复' : '剪贴板同步已暂停', 'info');
        renderClipboardShare(host, opts);
      };
      opts.titleBarControls.querySelector('#tbCsSettings').onclick = openSettingsOverlay;
    }

    // Single Fill Card: 剪贴板历史
    const card = document.createElement('div');
    card.className = 'card card-fill';
    card.innerHTML = `
      <div class="card-header">
        <div class="card-title">剪贴板历史</div>
        <button class="btn btn-sm" id="csClear">${icon('trash')} 清空历史</button>
      </div>
      <div class="clip-legend" style="margin-bottom:10px">
        <span class="clip-legend-item"><span class="clip-legend-bar" style="background:#10B981"></span>1 分钟内</span>
        <span class="clip-legend-item"><span class="clip-legend-bar" style="background:#3B82F6"></span>10 分钟内</span>
        <span class="clip-legend-item"><span class="clip-legend-bar" style="background:#8B5CF6"></span>1 小时内</span>
        <span class="clip-legend-item"><span class="clip-legend-bar" style="background:#F59E0B"></span>24 小时内</span>
        <span class="clip-legend-item"><span class="clip-legend-bar" style="background:#6B7280"></span>更早</span>
      </div>
      <div id="csList" style="flex:1;min-height:0;overflow-y:auto;display:flex;flex-direction:column;gap:8px"></div>
    `;

    const listEl = card.querySelector('#csList');
    const renderList = () => {
      listEl.innerHTML = '';
      if (!cs.history.length) {
        listEl.innerHTML = `<div style="color:#6B7280;text-align:center;padding:42px 0">暂无剪贴板历史（在页面按 Ctrl+V 可模拟同步新条目）</div>`;
        return;
      }
      for (const item of cs.history) {
        const age = ageMeta(item.ts);
        const row = document.createElement('div');
        row.className = 'clip-card';
        row.title = '点击卡片复制';
        row.innerHTML = `
          <div class="clip-age-bar" style="background:${age.color}"></div>
          <div class="clip-body">
            ${item.kind === 'image'
              ? `<div class="row" style="gap:12px">
                   <div style="width:108px;height:60px;border-radius:6px;background:linear-gradient(135deg,#1E293B,#3B82F6 60%,#10B981);display:flex;align-items:center;justify-content:center;font-size:11px;color:#FFF;font-weight:600;flex-shrink:0">PNG 缩略图</div>
                   <div>
                     <div style="font-size:13px;color:#F3F4F6">${esc(item.label)}</div>
                     <div class="clip-meta"><span>${esc(item.source)}</span><span>·</span><span>${age.label}</span></div>
                   </div>
                 </div>`
              : `<div class="clip-text">${esc(item.text)}</div>
                 <div class="clip-meta"><span>${esc(item.source)}</span><span>·</span><span>${age.label}</span></div>`
            }
          </div>
          <div class="clip-del-wrap">
            <button class="btn btn-icon btn-sm" data-del="${esc(item.id)}" title="删除">${icon('trash')}</button>
          </div>
        `;
        row.onclick = (e) => {
          if (e.target.closest('[data-del]')) return;
          const val = item.kind === 'image' ? item.label : item.text;
          navigator.clipboard?.writeText(val).catch(() => {});
          notify('已复制到剪贴板', 'success');
        };
        row.querySelector('[data-del]').onclick = (e) => {
          e.stopPropagation();
          cs.history = cs.history.filter(x => x.id !== item.id);
          renderList();
        };
        listEl.appendChild(row);
      }
    };

    card.querySelector('#csClear').onclick = () => {
      cs.history = [];
      renderList();
      notify('已清空历史', 'info');
    };

    renderList();
    host.innerHTML = '';
    host.appendChild(card);
  }

  // ===================== 2. 文件分享 (FileShare/FileShareUi.cs BuildPage) =====================
  function renderFileShare(host) {
    const fs = State.fileShare;
    const pendingCount = fs.files.filter(f => f.dir === 'recv' && (f.status === 'ready' || f.status === 'partial')).length;

    const card = document.createElement('div');
    card.className = 'card card-fill';
    card.innerHTML = `
      <div class="card-header">
        <div class="card-title">${icon('folder')} 文件</div>
        <div class="row">
          ${pendingCount > 0 ? `<span class="chip info">${pendingCount} 个待下载</span>` : ''}
          <button class="btn btn-icon btn-sm" id="fsRefresh" title="刷新">${icon('refresh')}</button>
          <button class="btn btn-sm" id="fsDlAll">全部下载</button>
          <button class="btn btn-sm btn-plugin-accent" id="fsAdd">${icon('plus')} 分享文件</button>
        </div>
      </div>
      <div id="fsDropWrap" class="${fs.dropOpen ? '' : 'hidden'}" style="margin-bottom:12px">
        <div class="drop-zone" id="fsDropZone">将文件拖到这里，或点击选择文件</div>
      </div>
      <div id="fsList" style="flex:1;min-height:0;overflow-y:auto;display:flex;flex-direction:column;gap:8px"></div>
      <div class="section-divider"></div>
      <div class="row-between" style="font-size:12.5px;color:#9CA3AF">
        <span>保存位置：<span style="font-family:var(--font-mono);color:#D1D5DB">${esc(fs.downloadDir)}</span></span>
        <div class="row">
          <button class="btn btn-sm btn-link" id="fsChgDir">更改</button>
          <button class="btn btn-icon btn-sm" id="fsOpenDir" title="打开目录">${icon('external')}</button>
        </div>
      </div>
    `;

    const listEl = card.querySelector('#fsList');
    const startDownload = (f) => {
      if (f.status === 'running' || f.status === 'done') return;
      f.status = 'running';
      renderFileShare(host);
      const timer = setInterval(() => {
        f.progress = Math.min(100, (f.progress || 0) + 20);
        if (f.progress >= 100) {
          clearInterval(timer);
          f.status = 'done';
          notify(`已下载并校验通过：${f.name}`, 'success');
        }
        if (State.activeRoute === 'plugin:file-share') renderFileShare(host);
      }, 250);
    };

    for (const f of fs.files) {
      const row = document.createElement('div');
      row.className = 'item-row';
      const isShare = f.dir === 'share';
      let badge = isShare
        ? `<span class="chip accent">我分享的 · ${esc(f.audience)}</span>`
        : f.status === 'done' ? `<span class="chip success">已下载 · SHA-256 ✓</span>`
        : f.status === 'running' ? `<span class="chip info">下载中 ${f.progress}%</span>`
        : f.status === 'partial' ? `<span class="chip warning">已下载 ${f.progress}%（可继续）</span>`
        : `<span class="chip">待下载</span>`;

      row.innerHTML = `
        <div style="flex:1;min-width:0">
          <div class="row" style="gap:8px">
            <span style="font-weight:600;color:#F3F4F6">${esc(f.name)}</span>
            <span style="font-size:12px;color:#9CA3AF">${esc(f.size)}</span>
            ${badge}
          </div>
          <div style="font-size:12px;color:#9CA3AF;margin-top:3px">
            ${isShare ? `SHA-256: ${esc(f.sha256)} · 原文件在线` : `来自 ${esc(f.from)}`}
          </div>
          ${(f.status === 'running' || f.status === 'partial') ? `<div class="progress-bar"><div class="progress-fill" style="width:${f.progress}%"></div></div>` : ''}
        </div>
        <div class="row" data-act></div>
      `;
      const act = row.querySelector('[data-act]');
      if (isShare) {
        const rm = document.createElement('button');
        rm.className = 'btn btn-sm';
        rm.textContent = '取消分享';
        rm.onclick = () => { fs.files = fs.files.filter(x => x.id !== f.id); renderFileShare(host); };
        act.appendChild(rm);
      } else if (f.status !== 'done') {
        const dl = document.createElement('button');
        dl.className = 'btn btn-sm btn-plugin-accent';
        dl.textContent = f.status === 'partial' ? '继续' : f.status === 'running' ? '下载中...' : '下载';
        dl.disabled = f.status === 'running';
        dl.onclick = () => startDownload(f);
        act.appendChild(dl);
      }
      listEl.appendChild(row);
    }

    card.querySelector('#fsRefresh').onclick = () => notify('已刷新文件列表', 'info');
    card.querySelector('#fsDlAll').onclick = () => {
      const targets = fs.files.filter(f => f.dir === 'recv' && f.status !== 'done' && f.status !== 'running');
      if (!targets.length) { notify('没有待下载的文件', 'info'); return; }
      targets.forEach(startDownload);
    };
    card.querySelector('#fsAdd').onclick = () => { fs.dropOpen = !fs.dropOpen; renderFileShare(host); };
    card.querySelector('#fsDropZone').onclick = () => {
      showModal({
        title: '分享 1 个文件',
        bodyHtml: `
          <div class="option-row"><span class="option-label">文件名</span><input class="input input-wide" id="fsNewName" value="build-artifacts-v3.1.0.zip" /></div>
          <div class="option-row">
            <span class="option-label">分享给</span>
            <select class="select" id="fsAud"><option value="所有人">所有人</option><option value="指定用户 (Home-Workstation, MacBook-Pro)">指定用户</option></select>
          </div>
        `,
        footerButtons: [
          { label: '取消' },
          {
            label: '分享', className: 'btn-plugin-accent',
            onClick: (c) => {
              fs.files.unshift({
                id: 's:' + Date.now(), dir: 'share',
                name: c.querySelector('#fsNewName').value.trim() || 'demo.bin',
                size: (Math.random() * 80 + 5).toFixed(1) + ' MB',
                audience: c.querySelector('#fsAud').value,
                sha256: Math.random().toString(16).slice(2, 6) + '…' + Math.random().toString(16).slice(2, 6),
                status: 'online'
              });
              fs.dropOpen = false;
              renderFileShare(host);
              notify('已分享 1 个文件', 'success');
            }
          }
        ]
      });
    };
    card.querySelector('#fsChgDir').onclick = () => {
      showModal({
        title: '更改保存位置',
        bodyHtml: `<input class="input input-full" id="fsDirIn" value="${esc(fs.downloadDir)}" />`,
        footerButtons: [
          { label: '取消' },
          { label: '确定', className: 'btn-plugin-accent', onClick: (c) => { fs.downloadDir = c.querySelector('#fsDirIn').value.trim() || fs.downloadDir; renderFileShare(host); } }
        ]
      });
    };
    card.querySelector('#fsOpenDir').onclick = () => notify(`已打开目录：${fs.downloadDir}`, 'info');

    host.innerHTML = '';
    host.appendChild(card);
  }

  // ===================== 3. 共享鼠标 (MouseShare/Program.cs BuildSchema) =====================
  // Real UI: NetworkAction (管理设备) + TitleBarControls ("识别" + wireless toggle);
  // Single full-height card "屏幕排列" with draggable monitors; right-click monitor opens "显示器设置" overlay!
  let cursorAnimId = null;
  function renderMouseShare(host, opts = {}) {
    const ms = State.mouseShare;
    cancelAnimationFrame(cursorAnimId);

    const openDevicesOverlay = () => {
      showModal({
        title: '设备',
        wide: true,
        bodyHtml: `
          <table class="et-table">
            <thead><tr><th>设备</th><th>所属网络</th><th>状态</th><th style="text-align:right">操作</th></tr></thead>
            <tbody>
              <tr><td><strong>Home-Workstation</strong></td><td>私有网路</td><td><span class="chip success">在线 · 已连接</span></td><td style="text-align:right"><button class="btn btn-sm" data-mdev="0">不接受</button></td></tr>
              <tr><td><strong>MacBook-Pro</strong></td><td>私有网路</td><td><span class="chip success">在线 · 已连接</span></td><td style="text-align:right"><button class="btn btn-sm" data-mdev="1">不接受</button></td></tr>
              <tr><td><strong>Home-Ubuntu-Lab</strong></td><td>私有网路</td><td><span class="chip">发现于组网</span></td><td style="text-align:right"><button class="btn btn-sm btn-plugin-accent" data-mdev="2">接受</button></td></tr>
            </tbody>
          </table>
        `,
        footerButtons: [{ label: '关闭' }],
        onMount: (c, close) => {
          c.querySelectorAll('[data-mdev]').forEach(b => {
            b.onclick = () => { close(); notify('设备配对状态已更新', 'success'); };
          });
        }
      });
    };

    const openMonitorOverlay = (m) => {
      showModal({
        title: '显示器设置',
        bodyHtml: `
          <div class="option-row"><span class="option-label">名称</span><span style="color:#D1D5DB">${esc(m.host)} · ${esc(m.label)}</span></div>
          <div class="option-row"><span class="option-label">分辨率</span><span style="font-family:var(--font-mono);color:#D1D5DB">${esc(m.res)}</span></div>
          <div class="option-row">
            <span class="option-label">大小</span>
            <select class="select" id="monScaleSel">
              <option value="auto" ${ms.mode === 'scale' ? 'selected' : ''}>跟随系统 (${m.scale}%)</option>
              <option value="size" ${ms.mode === 'physical' ? 'selected' : ''}>按屏幕尺寸 (${m.inches}")</option>
              ${[100, 125, 150, 175, 200, 250].map(p => `<option value="${p}">${p}%</option>`).join('')}
            </select>
          </div>
          <div class="option-row">
            <span class="option-label">屏幕尺寸（英寸）</span>
            <input class="input" id="monInchIn" type="number" step="0.1" style="width:120px" value="${m.inches}" />
          </div>
        `,
        footerButtons: [
          {
            label: '完成', className: 'btn-plugin-accent',
            onClick: (c) => {
              const v = c.querySelector('#monScaleSel').value;
              if (v === 'size') ms.mode = 'physical';
              else if (v === 'auto') ms.mode = 'scale';
              else m.scale = Number(v);
              m.inches = Number(c.querySelector('#monInchIn').value) || m.inches;
              renderMouseShare(host, opts);
              notify(`已更新 ${m.host} 显示器设置`, 'success');
            }
          }
        ]
      });
    };

    if (opts.titleBarStatus) {
      opts.titleBarStatus.innerHTML = `<button class="btn btn-icon btn-sm" id="tbMsDevices" title="管理设备（已配对：Home-Workstation、MacBook-Pro）">${icon('monitor')}</button>`;
      opts.titleBarStatus.querySelector('#tbMsDevices').onclick = openDevicesOverlay;
    }
    if (opts.titleBarControls) {
      opts.titleBarControls.innerHTML = `
        <button class="btn btn-sm" id="tbMsIdentify">识别</button>
        <button class="btn btn-icon btn-sm ${ms.enabled ? 'icon-wireless-on' : 'icon-wireless-off'}" id="tbMsToggle" title="${ms.enabled ? '共享鼠标已开启，点击暂停' : '已暂停，点击恢复'}">
          ${ms.enabled ? icon('wireless') : icon('wirelessOff')}
        </button>
      `;
      opts.titleBarControls.querySelector('#tbMsIdentify').onclick = () => {
        ms.identifyActive = true;
        renderMouseShare(host, opts);
        setTimeout(() => {
          ms.identifyActive = false;
          if (State.activeRoute === 'plugin:mouse-share') renderMouseShare(host, opts);
        }, 1600);
      };
      opts.titleBarControls.querySelector('#tbMsToggle').onclick = () => {
        ms.enabled = !ms.enabled;
        notify(`共享鼠标已${ms.enabled ? '恢复' : '暂停'}`, 'info');
        renderMouseShare(host, opts);
      };
    }

    const card = document.createElement('div');
    card.className = 'card card-fill';
    card.innerHTML = `
      <div class="card-header">
        <div class="card-title">屏幕排列</div>
        <span style="font-size:12px;color:#9CA3AF">拖动排列显示器位置，右键显示器调整缩放/尺寸</span>
      </div>
      <div class="screen-canvas" id="msCanvas">
        <svg class="virtual-cursor" id="msVirtualCursor" viewBox="0 0 18 18">
          <path d="M2 1.5L14.5 9.5L8.5 10.5L6.5 16L2 1.5Z" fill="#60A5FA" stroke="#FFF" stroke-width="1.2"/>
        </svg>
      </div>
    `;

    const canvas = card.querySelector('#msCanvas');
    ms.monitors.forEach((m, idx) => {
      const box = document.createElement('div');
      box.className = `monitor-box ${m.local ? 'local' : ''} ${ms.selectedMonitor === m.id ? 'selected' : ''} ${ms.identifyActive ? 'identify' : ''}`;
      box.dataset.num = String(idx + 1);
      box.style.left = m.x + 'px';
      box.style.top = m.y + 'px';
      box.style.width = m.w + 'px';
      box.style.height = m.h + 'px';
      box.innerHTML = `
        <div style="font-size:12.5px;font-weight:600;color:#F3F4F6">${esc(m.host)}</div>
        <div style="font-size:11px;color:#9CA3AF;margin-top:2px">${esc(m.label)}</div>
        <div style="font-size:10.5px;color:#93C5FD;font-family:var(--font-mono);margin-top:3px">${esc(m.res)} · ${ms.mode === 'scale' ? m.scale + '%' : m.inches + '"'}</div>
      `;
      box.oncontextmenu = (e) => { e.preventDefault(); openMonitorOverlay(m); };
      box.ondblclick = () => openMonitorOverlay(m);
      box.onmousedown = (e) => {
        if (e.button !== 0) return;
        ms.selectedMonitor = m.id;
        canvas.querySelectorAll('.monitor-box').forEach(el => el.classList.remove('selected'));
        box.classList.add('selected');
        const startX = e.clientX - m.x;
        const startY = e.clientY - m.y;
        const onMove = (ev) => {
          let nx = Math.max(8, Math.min(canvas.clientWidth - m.w - 8, ev.clientX - startX));
          let ny = Math.max(8, Math.min(canvas.clientHeight - m.h - 8, ev.clientY - startY));
          for (const o of ms.monitors) {
            if (o.id === m.id) continue;
            if (Math.abs(nx - (o.x + o.w + 2)) < 14) nx = o.x + o.w + 2;
            if (Math.abs((nx + m.w + 2) - o.x) < 14) nx = o.x - m.w - 2;
            if (Math.abs(ny - o.y) < 12) ny = o.y;
            if (Math.abs((ny + m.h) - (o.y + o.h)) < 12) ny = o.y + o.h - m.h;
          }
          m.x = Math.round(nx);
          m.y = Math.round(ny);
          box.style.left = m.x + 'px';
          box.style.top = m.y + 'px';
        };
        const onUp = () => { window.removeEventListener('mousemove', onMove); window.removeEventListener('mouseup', onUp); };
        window.addEventListener('mousemove', onMove);
        window.addEventListener('mouseup', onUp);
      };
      canvas.appendChild(box);
    });

    const curEl = canvas.querySelector('#msVirtualCursor');
    let t = 0;
    const stepCursor = () => {
      if (!document.body.contains(curEl)) return;
      if (ms.enabled && ms.monitors.length >= 2) {
        t = (t + 0.004) % 1;
        const sorted = [...ms.monitors].sort((a, b) => a.x - b.x);
        const minX = sorted[0].x + 20;
        const maxX = sorted[sorted.length - 1].x + sorted[sorted.length - 1].w - 24;
        const cx = minX + (maxX - minX) * (0.5 - 0.5 * Math.cos(t * Math.PI * 2));
        const hostMon = sorted.find(m => cx >= m.x && cx <= m.x + m.w) || sorted[0];
        const cy = hostMon.y + hostMon.h * 0.5 + Math.sin(t * Math.PI * 4) * 18;
        curEl.style.left = cx + 'px';
        curEl.style.top = cy + 'px';
        curEl.style.opacity = '1';
      } else curEl.style.opacity = '0';
      cursorAnimId = requestAnimationFrame(stepCursor);
    };
    cursorAnimId = requestAnimationFrame(stepCursor);

    host.innerHTML = '';
    host.appendChild(card);
  }

  // ===================== 4. 屏幕共享 (ScreenShare/Program.cs + ScreenShareUi.cs) =====================
  // Real UI: Lobby shows TopBar chips (未开启 / 就绪 or 共享中 / 观众 1) + "共享屏幕" button;
  // Main Fill Card "正在共享的节点" with tile_grid thumbnails; clicking a tile opens Viewer Mode!
  let streamAnimId = null;
  function renderScreenShare(host, opts = {}) {
    const ss = State.screenShare;
    cancelAnimationFrame(streamAnimId);

    const openSharePanelOverlay = () => {
      showModal({
        title: '共享屏幕',
        wide: true,
        bodyHtml: `
          <div class="row-between" style="margin-bottom:4px">
            <div class="segmented" id="ssSrcTab">
              <button class="seg-btn active" data-st="screen">整个屏幕</button>
              <button class="seg-btn" data-st="window">应用窗口</button>
            </div>
            <div class="chips-row">
              <span class="chip">${icon('upload')} H.265 HW</span>
              <span class="chip">${icon('download')} H.265 HW</span>
            </div>
          </div>
          <div style="display:grid;grid-template-columns:1fr 1fr;gap:10px" id="ssSrcGrid">
            <div class="peer-tile" data-pick="显示器 1 · 2560×1440" style="border-color:var(--plugin-accent)">
              <div class="peer-tile-thumb" style="height:86px"><span style="font-size:12px;color:#93C5FD">显示器 1 (主屏)</span></div>
              <div class="peer-tile-body" style="font-size:12px">2560×1440 · 60Hz</div>
            </div>
            <div class="peer-tile" data-pick="显示器 2 · 1920×1080">
              <div class="peer-tile-thumb" style="height:86px"><span style="font-size:12px;color:#9CA3AF">显示器 2</span></div>
              <div class="peer-tile-body" style="font-size:12px">1920×1080 · 60Hz</div>
            </div>
          </div>
          <div class="option-row">
            <span class="option-label">帧率 / 码率</span>
            <div class="row">
              <select class="select" id="ssFps"><option value="30">30 fps</option><option value="60" selected>60 fps</option></select>
              <select class="select" id="ssBit"><option value="4">4 Mbps</option><option value="8" selected>8 Mbps</option><option value="16">16 Mbps</option></select>
            </div>
          </div>
          <div class="option-row"><span class="option-label">同步系统音频</span><input type="checkbox" id="ssAud" checked /></div>
          <div class="option-row"><span class="option-label">允许观众远程控制</span><input type="checkbox" id="ssAllowRc" checked /></div>
        `,
        footerButtons: [
          { label: '取消' },
          {
            label: ss.sharing ? '应用设置' : '开始共享', className: 'btn-plugin-accent',
            onClick: (c) => {
              ss.sharing = true;
              ss.fps = Number(c.querySelector('#ssFps').value);
              ss.bitrate = Number(c.querySelector('#ssBit').value);
              notify(`共享中 · ${ss.source} · ${ss.fps}fps · H.265 HW`, 'success');
              renderScreenShare(host, opts);
            }
          }
        ],
        onMount: (c) => {
          c.querySelectorAll('[data-pick]').forEach(el => {
            el.onclick = () => {
              ss.source = el.dataset.pick;
              c.querySelectorAll('[data-pick]').forEach(x => x.style.borderColor = '#2A2A32');
              el.style.borderColor = 'var(--plugin-accent)';
            };
          });
        }
      });
    };

    if (opts.titleBarStatus) {
      opts.titleBarStatus.innerHTML = ss.sharing
        ? `<span class="titlebar-sep"></span><span class="chip success">共享中</span><span class="chip">观众 1</span>`
        : `<span class="titlebar-sep"></span><span class="chip">未开启</span><span class="chip success">就绪</span>`;
    }
    if (opts.titleBarControls) {
      opts.titleBarControls.innerHTML = ss.sharing
        ? `<button class="btn btn-sm" id="tbSsSet">共享设置</button><button class="btn btn-sm btn-danger" id="tbSsStop">停止共享</button>`
        : `<button class="btn btn-sm btn-plugin-accent" id="tbSsStart">共享屏幕</button>`;
      const startBtn = opts.titleBarControls.querySelector('#tbSsStart');
      if (startBtn) startBtn.onclick = openSharePanelOverlay;
      const setBtn = opts.titleBarControls.querySelector('#tbSsSet');
      if (setBtn) setBtn.onclick = openSharePanelOverlay;
      const stopBtn = opts.titleBarControls.querySelector('#tbSsStop');
      if (stopBtn) stopBtn.onclick = () => { ss.sharing = false; notify('已停止共享', 'info'); renderScreenShare(host, opts); };
    }

    // Viewer Mode (when user clicked a peer tile)
    if (ss.viewerOpen) {
      const peer = ss.peers.find(p => p.id === ss.watchingPeer) || ss.peers[0];
      const view = document.createElement('div');
      view.className = 'page-fill';
      view.innerHTML = `
        <div class="row-between">
          <div class="row">
            <button class="btn btn-sm" id="ssBack">← 返回列表</button>
            <span style="font-weight:600">${esc(peer.name)}</span>
            <span class="chip success">${esc(peer.codec)}</span>
            <span class="chip">${peer.fps} fps · ${esc(peer.bitrate)}</span>
          </div>
          <div class="row">
            <label class="row" style="gap:6px;font-size:12.5px;color:#D1D5DB;cursor:pointer" title="使用主控端鼠标：跟手性更好，部分软件或游戏不兼容。">
              <input type="checkbox" id="ssRc" ${ss.remoteControlActive ? 'checked' : ''} /> 远程控制
            </label>
            <button class="btn btn-sm" id="ssPop">${icon('external')} 弹出</button>
          </div>
        </div>
        <div class="viewer-stage">
          <canvas class="viewer-canvas" id="ssCanvas" width="840" height="440"></canvas>
          <div class="viewer-hud">
            <span class="chip" style="background:rgba(15,15,20,0.78)">P2P 直连 · 9.4 ms · 音频同步</span>
            <span class="chip ${ss.remoteControlActive ? 'info' : ''}" style="background:rgba(15,15,20,0.78)">${ss.remoteControlActive ? '远控已开启' : '仅观看'}</span>
          </div>
        </div>
      `;
      const cvs = view.querySelector('#ssCanvas');
      const ctx = cvs.getContext('2d');
      let frame = 0, mx = 420, my = 220;
      cvs.addEventListener('mousemove', (e) => {
        const r = cvs.getBoundingClientRect();
        mx = ((e.clientX - r.left) / r.width) * cvs.width;
        my = ((e.clientY - r.top) / r.height) * cvs.height;
      });
      const draw = () => {
        if (!document.body.contains(cvs)) return;
        frame++;
        const g = ctx.createLinearGradient(0, 0, cvs.width, cvs.height);
        g.addColorStop(0, '#12131A'); g.addColorStop(1, '#1A1F33');
        ctx.fillStyle = g; ctx.fillRect(0, 0, cvs.width, cvs.height);
        ctx.fillStyle = '#1E1E26'; ctx.strokeStyle = '#333344';
        ctx.beginPath(); ctx.roundRect(56, 46, 520, 320, 8); ctx.fill(); ctx.stroke();
        ctx.fillStyle = '#9CA3AF'; ctx.font = '12px Consolas, monospace';
        ctx.fillText(`${peer.name} — ${peer.source}`, 72, 72);
        for (let i = 0; i < 8; i++) {
          ctx.fillStyle = i % 2 === 0 ? '#3B82F6' : '#3F3F4E';
          ctx.fillRect(72, 96 + i * 26, 140 + (Math.sin(frame * 0.03 + i) + 1) * 140, 9);
        }
        const cx = ss.remoteControlActive ? mx : 340 + Math.cos(frame * 0.025) * 120;
        const cy = ss.remoteControlActive ? my : 200 + Math.sin(frame * 0.035) * 70;
        ctx.fillStyle = ss.remoteControlActive ? '#60A5FA' : '#F3F4F6';
        ctx.beginPath(); ctx.moveTo(cx, cy); ctx.lineTo(cx + 12, cy + 9); ctx.lineTo(cx + 5, cy + 10); ctx.lineTo(cx + 3, cy + 16); ctx.closePath(); ctx.fill();
        streamAnimId = requestAnimationFrame(draw);
      };
      streamAnimId = requestAnimationFrame(draw);

      view.querySelector('#ssBack').onclick = () => { ss.viewerOpen = false; renderScreenShare(host, opts); };
      view.querySelector('#ssRc').onchange = (e) => { ss.remoteControlActive = e.target.checked; renderScreenShare(host, opts); };
      view.querySelector('#ssPop').onclick = () => {
        window.ETUI.openDetachedWindow('screen-viewer', `屏幕共享 · ${peer.name}`, (b) => { ss.viewerOpen = true; renderScreenShare(b, {}); });
      };
      host.innerHTML = '';
      host.appendChild(view);
      return;
    }

    // Lobby Mode: Single Fill Card "正在共享的节点" with tile_grid
    const card = document.createElement('div');
    card.className = 'card card-fill';
    card.innerHTML = `
      <div class="card-header">
        <div class="card-title">正在共享的节点</div>
      </div>
      <div class="tile-grid" id="ssTiles"></div>
    `;
    const grid = card.querySelector('#ssTiles');
    for (const p of ss.peers) {
      const tile = document.createElement('div');
      tile.className = 'peer-tile';
      tile.innerHTML = `
        <div class="peer-tile-thumb">
          <div style="text-align:center">
            <div style="font-size:13px;font-weight:600;color:#F3F4F6">${esc(p.source)}</div>
            <div style="font-size:11.5px;color:#93C5FD;margin-top:4px">点击进入观看</div>
          </div>
          <span class="chip success" style="position:absolute;top:8px;right:8px">${esc(p.codec)}</span>
        </div>
        <div class="peer-tile-body">
          <div class="row-between">
            <span style="font-weight:600">${esc(p.name)}</span>
            <span style="font-size:11.5px;color:#9CA3AF">${p.fps}fps · ${esc(p.bitrate)}</span>
          </div>
          <div style="font-size:11.5px;color:#8E929F;margin-top:3px;font-family:var(--font-mono)">${esc(p.ip)} · 观众 ${p.viewers}</div>
        </div>
      `;
      tile.onclick = () => {
        ss.watchingPeer = p.id;
        ss.viewerOpen = true;
        renderScreenShare(host, opts);
      };
      grid.appendChild(tile);
    }

    host.innerHTML = '';
    host.appendChild(card);
  }

  window.ETCollabPlugins = {
    renderClipboardShare,
    renderFileShare,
    renderMouseShare,
    renderScreenShare
  };
})();
