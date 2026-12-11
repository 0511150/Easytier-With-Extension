// Interactive Collaboration Plugins: ClipboardShare, FileShare, MouseShare, ScreenShare
(function () {
  const { State } = window.ETState;
  const { icon, esc, notify, showModal, showGlobalConsent, makeToggle } = window.ETUI;

  // ===================== 1. 剪贴板共享 (v3.1.0 click-to-copy) =====================
  function ageMeta(ts) {
    const diff = (Date.now() - ts) / 1000;
    if (diff < 60) return { color: '#10B981', label: '刚刚' };
    if (diff < 600) return { color: '#3B82F6', label: `${Math.floor(diff / 60)} 分钟前` };
    if (diff < 3600) return { color: '#8B5CF6', label: `${Math.floor(diff / 60)} 分钟前` };
    if (diff < 86400) return { color: '#F59E0B', label: `${Math.floor(diff / 3600)} 小时前` };
    return { color: '#6B7280', label: '更早' };
  }

  function renderClipboardShare(host) {
    const cs = State.clipboard;
    const pairedCount = cs.pairedDevices.filter(d => d.paired).length;
    const page = document.createElement('div');
    page.className = 'page-fill';

    // Top toolbar
    const bar = document.createElement('div');
    bar.className = 'toolbar-card';
    const left = document.createElement('div');
    left.className = 'row';
    left.innerHTML = `<span class="chip ${cs.syncEnabled ? 'success' : ''}">${cs.syncEnabled ? `同步中 · 已配对 ${pairedCount} 台设备` : '已暂停同步'}</span>`;
    left.appendChild(makeToggle(cs.syncEnabled, '开启', '暂停', (v) => {
      cs.syncEnabled = v;
      notify(v ? '剪贴板同步已开启' : '剪贴板同步已暂停', 'info');
      renderClipboardShare(host);
    }));

    const right = document.createElement('div');
    right.className = 'row';
    right.innerHTML = `
      <button class="btn btn-sm" id="csSimCopy">${icon('plus')} 模拟新复制</button>
      <button class="btn btn-sm" id="csDevices">管理设备</button>
      <button class="btn btn-sm" id="csSettings">${icon('settings')} 同步设置</button>
      <button class="btn btn-sm btn-danger" id="csClear">清空历史</button>
    `;
    bar.appendChild(left);
    bar.appendChild(right);
    page.appendChild(bar);

    // History card (fills remaining height)
    const card = document.createElement('div');
    card.className = 'card card-fill';
    card.innerHTML = `
      <div class="card-header">
        <div class="card-title">剪贴板历史 <span style="font-size:12px;font-weight:400;color:#9CA3AF">（点击卡片任意位置即可复制）</span></div>
        <div class="clip-legend">
          <span class="clip-legend-item"><span class="clip-legend-bar" style="background:#10B981"></span>1 分钟内</span>
          <span class="clip-legend-item"><span class="clip-legend-bar" style="background:#3B82F6"></span>10 分钟内</span>
          <span class="clip-legend-item"><span class="clip-legend-bar" style="background:#8B5CF6"></span>1 小时内</span>
          <span class="clip-legend-item"><span class="clip-legend-bar" style="background:#F59E0B"></span>24 小时内</span>
          <span class="clip-legend-item"><span class="clip-legend-bar" style="background:#6B7280"></span>更早</span>
        </div>
      </div>
      <div id="csList" style="flex:1;min-height:0;overflow-y:auto;display:flex;flex-direction:column;gap:8px"></div>
    `;

    const listEl = card.querySelector('#csList');
    const renderList = () => {
      listEl.innerHTML = '';
      if (!cs.history.length) {
        listEl.innerHTML = `<div style="color:#6B7280;text-align:center;padding:36px 0">暂无剪贴板历史，点击右上角“模拟新复制”试试</div>`;
        return;
      }
      for (const item of cs.history) {
        const age = ageMeta(item.ts);
        const row = document.createElement('div');
        row.className = 'clip-card';
        row.title = '点击卡片复制内容';
        row.innerHTML = `
          <div class="clip-age-bar" style="background:${age.color}"></div>
          <div class="clip-body">
            ${item.kind === 'image'
              ? `<div class="row" style="gap:10px">
                   <div style="width:92px;height:52px;border-radius:6px;background:linear-gradient(135deg,#312E81,#7C5CFF 55%,#0EA5E9);display:flex;align-items:center;justify-content:center;font-size:11px;color:#FFF;font-weight:600;flex-shrink:0">PNG 预览</div>
                   <div>
                     <div style="font-size:13px;color:#F3F4F6">${esc(item.label)}</div>
                     <div class="clip-meta"><span>来自 ${esc(item.source)}</span><span>·</span><span>${age.label}</span></div>
                   </div>
                 </div>`
              : `<div class="clip-text">${esc(item.text)}</div>
                 <div class="clip-meta"><span>来自 ${esc(item.source)}</span><span>·</span><span>${age.label}</span></div>`
            }
          </div>
          <div class="clip-del-wrap">
            <button class="btn btn-icon btn-sm" data-del="${esc(item.id)}" title="删除此条">${icon('trash')}</button>
          </div>
        `;
        row.onclick = (e) => {
          if (e.target.closest('[data-del]')) return;
          const copyVal = item.kind === 'image' ? item.label : item.text;
          if (navigator.clipboard && navigator.clipboard.writeText) {
            navigator.clipboard.writeText(copyVal).catch(() => {});
          }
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

    right.querySelector('#csSimCopy').onclick = () => {
      const samples = [
        'easytier-core --network-name game-kcp-mesh --ipv4 10.11.0.9',
        'easytier-core --network-name studio-mesh --ipv4 10.10.0.9',
        '已收到来自 MacBook-Pro 的实时剪贴板同步内容'
      ];
      const text = samples[Math.floor(Math.random() * samples.length)];
      cs.history.unshift({ id: 'c' + Date.now(), kind: 'text', text, source: 'MacBook-Pro', ts: Date.now() });
      renderList();
      notify('收到新剪贴板条目（来自 MacBook-Pro）', 'success');
    };
    right.querySelector('#csClear').onclick = () => {
      cs.history = [];
      renderList();
      notify('已清空内存剪贴板历史', 'info');
    };
    right.querySelector('#csDevices').onclick = () => {
      showModal({
        title: '管理共享设备',
        bodyHtml: cs.pairedDevices.map((d, i) => `
          <div class="item-row">
            <div>
              <div style="font-weight:600">${esc(d.name)} <span style="font-family:var(--font-mono);font-size:12px;color:#9CA3AF">${esc(d.ip)}</span></div>
              <div style="font-size:12px;color:#9CA3AF">${d.paired ? '已配对，双向自动同步' : '发现于组网，尚未配对'}</div>
            </div>
            <button class="btn btn-sm ${d.paired ? '' : 'btn-accent'}" data-pair="${i}">${d.paired ? '取消共享' : '请求配对'}</button>
          </div>
        `).join(''),
        footerButtons: [{ label: '完成', className: 'btn-accent' }],
        onMount: (c, close) => {
          c.querySelectorAll('[data-pair]').forEach(b => {
            b.onclick = () => {
              const d = cs.pairedDevices[Number(b.dataset.pair)];
              if (d.paired) {
                d.paired = false;
                close();
                renderClipboardShare(host);
                notify(`已停止与 ${d.name} 共享剪贴板`, 'info');
              } else {
                close();
                showGlobalConsent({
                  title: '剪贴板共享请求（模拟对端确认）',
                  text: `向 ${d.name}（${d.ip}）发起了剪贴板共享配对请求：同意后双方复制的文字和图片将互相同步`,
                  onAllow: () => {
                    d.paired = true;
                    renderClipboardShare(host);
                    notify(`已与 ${d.name} 配对成功`, 'success');
                  }
                });
              }
            };
          });
        }
      });
    };
    right.querySelector('#csSettings').onclick = () => {
      showModal({
        title: '同步设置',
        bodyHtml: `
          <div class="option-row">
            <span class="option-label">历史保留时长</span>
            <select class="select" id="csTtl">
              ${[[10, '10 分钟'], [30, '30 分钟'], [60, '1 小时'], [360, '6 小时'], [1440, '24 小时'], [0, '不自动过期']].map(([v, l]) =>
                `<option value="${v}" ${cs.ttlMinutes === v ? 'selected' : ''}>${l}</option>`).join('')}
            </select>
          </div>
          <div class="option-row">
            <span class="option-label">同步图片</span>
            <input type="checkbox" id="csImg" ${cs.syncImages ? 'checked' : ''} />
          </div>
        `,
        footerButtons: [
          { label: '取消' },
          {
            label: '保存', className: 'btn-accent',
            onClick: (c) => {
              cs.ttlMinutes = Number(c.querySelector('#csTtl').value);
              cs.syncImages = c.querySelector('#csImg').checked;
              notify('剪贴板设置已保存', 'success');
            }
          }
        ]
      });
    };

    renderList();
    page.appendChild(card);
    host.innerHTML = '';
    host.appendChild(page);
  }

  // ===================== 2. 文件分享 =====================
  function renderFileShare(host) {
    const fs = State.fileShare;
    const pendingCount = fs.files.filter(f => f.dir === 'recv' && (f.status === 'ready' || f.status === 'partial')).length;

    const page = document.createElement('div');
    page.className = 'page-fill';

    const card = document.createElement('div');
    card.className = 'card card-fill';
    card.innerHTML = `
      <div class="card-header">
        <div class="card-title">${icon('folder')} 文件</div>
        <div class="row">
          ${pendingCount > 0 ? `<span class="chip info">${pendingCount} 个待下载</span>` : ''}
          <button class="btn btn-sm" id="fsRefresh">${icon('refresh')} 刷新</button>
          <button class="btn btn-sm" id="fsDlAll">全部下载</button>
          <button class="btn btn-sm btn-accent" id="fsAdd">${icon('plus')} 分享文件</button>
        </div>
      </div>
      <div id="fsDropWrap" class="${fs.dropOpen ? '' : 'hidden'}" style="margin-bottom:12px">
        <div class="drop-zone" id="fsDropZone">
          将文件拖到这里，或点击选择文件（仅记录路径，不复制原文件）
        </div>
      </div>
      <div id="fsList" style="flex:1;min-height:0;overflow-y:auto;display:flex;flex-direction:column;gap:8px"></div>
      <div class="section-divider"></div>
      <div class="row-between" style="font-size:12.5px;color:#9CA3AF">
        <span>保存位置：<span style="font-family:var(--font-mono);color:#D1D5DB">${esc(fs.downloadDir)}</span></span>
        <button class="btn btn-sm btn-link" id="fsChgDir">更改</button>
      </div>
    `;

    const listEl = card.querySelector('#fsList');
    const startDownload = (f) => {
      if (f.status === 'running' || f.status === 'done') return;
      f.status = 'running';
      renderFileShare(host);
      const timer = setInterval(() => {
        f.progress = Math.min(100, (f.progress || 0) + 18);
        if (f.progress >= 100) {
          clearInterval(timer);
          f.status = 'done';
          notify(`下载完成并已通过 SHA-256 校验：${f.name}`, 'success');
        }
        if (State.activeRoute === 'plugin:file-share') renderFileShare(host);
      }, 260);
    };

    for (const f of fs.files) {
      const row = document.createElement('div');
      row.className = 'item-row';
      const isShare = f.dir === 'share';
      let badge = '';
      if (isShare) badge = `<span class="chip accent">我分享的 · ${esc(f.audience)}</span>`;
      else if (f.status === 'done') badge = `<span class="chip success">已下载 · SHA-256 ✓</span>`;
      else if (f.status === 'running') badge = `<span class="chip info">下载中 ${f.progress}%</span>`;
      else if (f.status === 'partial') badge = `<span class="chip warning">已暂停 ${f.progress}% (支持续传)</span>`;
      else badge = `<span class="chip">待下载</span>`;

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
        rm.className = 'btn btn-sm btn-danger';
        rm.textContent = '取消分享';
        rm.onclick = () => { fs.files = fs.files.filter(x => x.id !== f.id); renderFileShare(host); };
        act.appendChild(rm);
      } else if (f.status !== 'done') {
        const dl = document.createElement('button');
        dl.className = 'btn btn-sm btn-accent';
        dl.textContent = f.status === 'partial' ? '继续下载' : f.status === 'running' ? '下载中...' : '下载';
        dl.disabled = f.status === 'running';
        dl.onclick = () => startDownload(f);
        act.appendChild(dl);
      }
      listEl.appendChild(row);
    }

    card.querySelector('#fsRefresh').onclick = () => notify('已刷新组网内共享文件列表', 'info');
    card.querySelector('#fsDlAll').onclick = () => {
      const targets = fs.files.filter(f => f.dir === 'recv' && f.status !== 'done' && f.status !== 'running');
      if (!targets.length) { notify('没有待下载的文件', 'info'); return; }
      targets.forEach(startDownload);
    };
    card.querySelector('#fsAdd').onclick = () => {
      fs.dropOpen = !fs.dropOpen;
      renderFileShare(host);
    };
    card.querySelector('#fsDropZone').onclick = () => {
      showModal({
        title: '分享 1 个文件',
        bodyHtml: `
          <div class="option-row"><span class="option-label">文件名</span><input class="input input-wide" id="fsNewName" value="project-demo-v3.1.0.zip" /></div>
          <div class="option-row">
            <span class="option-label">分享给</span>
            <select class="select" id="fsAud"><option value="所有人">所有人</option><option value="指定用户 (Home-Workstation, MacBook-Pro)">指定用户</option></select>
          </div>
        `,
        footerButtons: [
          { label: '取消' },
          {
            label: '分享', className: 'btn-accent',
            onClick: (c) => {
              fs.files.unshift({
                id: 's:' + Date.now(),
                dir: 'share',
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
          {
            label: '确定', className: 'btn-accent',
            onClick: (c) => {
              fs.downloadDir = c.querySelector('#fsDirIn').value.trim() || fs.downloadDir;
              renderFileShare(host);
              notify('保存目录已更新', 'success');
            }
          }
        ]
      });
    };

    page.appendChild(card);
    host.innerHTML = '';
    host.appendChild(page);
  }

  // ===================== 3. 共享鼠标 (Interactive Draggable Monitor Canvas) =====================
  let cursorAnimId = null;
  function renderMouseShare(host) {
    const ms = State.mouseShare;
    cancelAnimationFrame(cursorAnimId);

    const page = document.createElement('div');
    page.className = 'page-fill';

    const bar = document.createElement('div');
    bar.className = 'toolbar-card';
    const left = document.createElement('div');
    left.className = 'row';
    left.innerHTML = `<span class="chip ${ms.enabled ? 'success' : ''}">${ms.enabled ? '共享鼠标已启用 · 3 台设备在线' : '已暂停'}</span>`;
    left.appendChild(makeToggle(ms.enabled, '开启', '关闭', (v) => {
      ms.enabled = v;
      notify(`共享鼠标已${v ? '开启' : '关闭'}`, 'info');
      renderMouseShare(host);
    }));

    const right = document.createElement('div');
    right.className = 'row';
    right.innerHTML = `
      <div class="segmented">
        <button class="seg-btn ${ms.mode === 'scale' ? 'active' : ''}" data-mmode="scale">按缩放换算</button>
        <button class="seg-btn ${ms.mode === 'physical' ? 'active' : ''}" data-mmode="physical">按物理尺寸</button>
      </div>
      <button class="btn btn-sm" id="msIdentify">识别屏幕</button>
    `;
    bar.appendChild(left);
    bar.appendChild(right);
    page.appendChild(bar);

    const card = document.createElement('div');
    card.className = 'card card-fill';
    card.innerHTML = `
      <div class="card-header">
        <div class="card-title">${icon('monitor')} 屏幕排列 <span style="font-size:12px;font-weight:400;color:#9CA3AF">（拖动屏幕自由排列，边缘自动吸附，紫色虚影演示光标跨屏）</span></div>
      </div>
      <div class="screen-canvas" id="msCanvas">
        <svg class="virtual-cursor" id="msVirtualCursor" viewBox="0 0 18 18">
          <path d="M2 1.5L14.5 9.5L8.5 10.5L6.5 16L2 1.5Z" fill="#A78BFA" stroke="#FFF" stroke-width="1.2"/>
        </svg>
      </div>
      <div class="row-between" style="margin-top:10px;font-size:12px;color:#9CA3AF" id="msSelectedInfo"></div>
    `;

    const canvas = card.querySelector('#msCanvas');
    const infoEl = card.querySelector('#msSelectedInfo');

    const updateSelectedInfo = () => {
      const m = ms.monitors.find(x => x.id === ms.selectedMonitor) || ms.monitors[0];
      infoEl.innerHTML = `
        <span>选中屏幕：<strong style="color:#F3F4F6">${esc(m.host)} · ${esc(m.label)}</strong>（${esc(m.res)} · 缩放 ${m.scale}% · ${m.inches}"）</span>
        <span>边缘吸附：已启用</span>
      `;
    };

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
        <div style="font-size:10.5px;color:#A78BFA;font-family:var(--font-mono);margin-top:3px">${esc(m.res)} · ${ms.mode === 'scale' ? m.scale + '%' : m.inches + '"'}</div>
      `;

      box.onmousedown = (e) => {
        ms.selectedMonitor = m.id;
        canvas.querySelectorAll('.monitor-box').forEach(el => el.classList.remove('selected'));
        box.classList.add('selected');
        updateSelectedInfo();

        const startX = e.clientX - m.x;
        const startY = e.clientY - m.y;
        const onMove = (ev) => {
          let nx = Math.max(8, Math.min(canvas.clientWidth - m.w - 8, ev.clientX - startX));
          let ny = Math.max(8, Math.min(canvas.clientHeight - m.h - 8, ev.clientY - startY));
          // Magnetic snap to sibling edges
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
        const onUp = () => {
          window.removeEventListener('mousemove', onMove);
          window.removeEventListener('mouseup', onUp);
        };
        window.addEventListener('mousemove', onMove);
        window.addEventListener('mouseup', onUp);
      };
      canvas.appendChild(box);
    });

    // Live animated cursor gliding across monitors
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
        const cy = hostMon.y + hostMon.h * 0.5 + Math.sin(t * Math.PI * 4) * 20;
        curEl.style.left = cx + 'px';
        curEl.style.top = cy + 'px';
        curEl.style.opacity = '1';
      } else {
        curEl.style.opacity = '0';
      }
      cursorAnimId = requestAnimationFrame(stepCursor);
    };
    cursorAnimId = requestAnimationFrame(stepCursor);

    right.querySelectorAll('[data-mmode]').forEach(b => {
      b.onclick = () => { ms.mode = b.dataset.mmode; renderMouseShare(host); };
    });
    right.querySelector('#msIdentify').onclick = () => {
      ms.identifyActive = true;
      renderMouseShare(host);
      setTimeout(() => {
        ms.identifyActive = false;
        if (State.activeRoute === 'plugin:mouse-share') renderMouseShare(host);
      }, 1600);
    };

    updateSelectedInfo();
    page.appendChild(card);
    host.innerHTML = '';
    host.appendChild(page);
  }

  // ===================== 4. 屏幕共享 (Live Animated Canvas Viewer + Source Picker) =====================
  let streamAnimId = null;
  function renderScreenShare(host) {
    const ss = State.screenShare;
    cancelAnimationFrame(streamAnimId);

    const page = document.createElement('div');
    page.className = 'page-fill';

    // Top status chips + actions
    const bar = document.createElement('div');
    bar.className = 'toolbar-card';
    bar.innerHTML = `
      <div class="chips-row">
        <span class="chip ${ss.sharing ? 'success' : ''}">${ss.sharing ? '共享中' : '未开启'}</span>
        ${ss.sharing
          ? `<span class="chip">${esc(ss.source)}</span><span class="chip">${ss.fps} fps</span><span class="chip">${ss.bitrate} Mbps</span><span class="chip info">观众 1 人</span>`
          : `<span class="chip success">就绪</span>`}
        <span class="chip" title="本机硬件编码能力">${icon('upload')} H.265 HW</span>
        <span class="chip" title="本机硬件解码能力">${icon('download')} H.265 HW</span>
      </div>
      <div class="row">
        <select class="select" id="ssPeerSel">
          ${ss.peers.map(p => `<option value="${esc(p.id)}" ${ss.watchingPeer === p.id ? 'selected' : ''}>观看：${esc(p.name)} (${esc(p.source)})</option>`).join('')}
        </select>
        <button class="btn btn-sm ${ss.sharing ? 'btn-danger' : 'btn-accent'}" id="ssToggleShare">${ss.sharing ? '停止共享' : '共享屏幕'}</button>
      </div>
    `;
    page.appendChild(bar);

    // Live viewer stage
    const activePeer = ss.peers.find(p => p.id === ss.watchingPeer) || ss.peers[0];
    const card = document.createElement('div');
    card.className = 'card card-fill';
    card.innerHTML = `
      <div class="card-header">
        <div class="row">
          <span class="card-title">正在观看：${esc(activePeer.name)}</span>
          <span class="chip success">${esc(activePeer.codec)}</span>
          <span class="chip">${activePeer.fps} fps · ${esc(activePeer.bitrate)}</span>
        </div>
        <div class="row">
          <label class="row" style="gap:6px;font-size:12.5px;color:#D1D5DB;cursor:pointer" title="使用主控端鼠标：跟手性更好，部分软件或游戏不兼容">
            <input type="checkbox" id="ssRemoteCtrl" ${ss.remoteControlActive ? 'checked' : ''} /> 远程键鼠控制
          </label>
          <button class="btn btn-sm" id="ssPopout">${icon('external')} 弹出窗口</button>
        </div>
      </div>
      <div class="viewer-stage" id="ssStage">
        <canvas class="viewer-canvas" id="ssCanvas" width="820" height="420"></canvas>
        <div class="viewer-hud">
          <span class="chip" style="background:rgba(15,15,20,0.78)">P2P 直连 · 延迟 9.4 ms · 音频同步</span>
          <span class="chip ${ss.remoteControlActive ? 'accent' : ''}" style="background:rgba(15,15,20,0.78)">
            ${ss.remoteControlActive ? '远控已接管（移动鼠标体验）' : '仅观看模式'}
          </span>
        </div>
      </div>
    `;

    // Animated simulated remote desktop stream
    const cvs = card.querySelector('#ssCanvas');
    const ctx = cvs.getContext('2d');
    let frame = 0;
    let mx = 420, my = 210;
    cvs.addEventListener('mousemove', (e) => {
      const r = cvs.getBoundingClientRect();
      mx = ((e.clientX - r.left) / r.width) * cvs.width;
      my = ((e.clientY - r.top) / r.height) * cvs.height;
    });

    const drawStream = () => {
      if (!document.body.contains(cvs)) return;
      frame++;
      // Desktop wallpaper gradient
      const g = ctx.createLinearGradient(0, 0, cvs.width, cvs.height);
      g.addColorStop(0, '#13131D');
      g.addColorStop(0.55, '#1D1833');
      g.addColorStop(1, '#101826');
      ctx.fillStyle = g;
      ctx.fillRect(0, 0, cvs.width, cvs.height);

      // Fake remote IDE window
      ctx.fillStyle = '#1B1B22';
      ctx.strokeStyle = '#333344';
      ctx.lineWidth = 1.5;
      ctx.beginPath();
      ctx.roundRect(54, 46, 510, 310, 10);
      ctx.fill();
      ctx.stroke();

      ctx.fillStyle = '#24242E';
      ctx.fillRect(55, 47, 508, 28);
      ctx.fillStyle = '#9CA3AF';
      ctx.font = '12px Consolas, monospace';
      ctx.fillText(`${activePeer.name} — ${activePeer.source}`, 72, 65);

      // Animated code / waveform lines
      for (let i = 0; i < 9; i++) {
        const w = 120 + ((Math.sin(frame * 0.03 + i * 1.1) + 1) * 140);
        ctx.fillStyle = i % 3 === 0 ? '#7C5CFF' : i % 3 === 1 ? '#38BDF8' : '#3F3F4E';
        ctx.fillRect(76, 94 + i * 24, w, 9);
      }

      // Floating metrics widget on remote desktop
      ctx.fillStyle = 'rgba(28, 28, 36, 0.92)';
      ctx.strokeStyle = '#4338CA';
      ctx.beginPath();
      ctx.roundRect(590, 90, 180, 140, 10);
      ctx.fill();
      ctx.stroke();
      ctx.fillStyle = '#E5E7EB';
      ctx.font = 'bold 13px Segoe UI, sans-serif';
      ctx.fillText('EasyTier 实时流', 608, 118);
      ctx.fillStyle = '#86EFAC';
      ctx.font = '12px Consolas, monospace';
      ctx.fillText(`FPS: ${activePeer.fps}  ${activePeer.codec}`, 608, 144);
      ctx.fillText(`NET: ${activePeer.ip}`, 608, 166);
      ctx.fillText(`FRM: #${(frame + 1200)}`, 608, 188);

      // Taskbar
      ctx.fillStyle = 'rgba(15, 15, 20, 0.85)';
      ctx.fillRect(0, cvs.height - 32, cvs.width, 32);

      // Remote cursor
      const cx = ss.remoteControlActive ? mx : 340 + Math.cos(frame * 0.025) * 140;
      const cy = ss.remoteControlActive ? my : 200 + Math.sin(frame * 0.035) * 80;
      ctx.fillStyle = ss.remoteControlActive ? '#A78BFA' : '#F3F4F6';
      ctx.beginPath();
      ctx.moveTo(cx, cy);
      ctx.lineTo(cx + 12, cy + 9);
      ctx.lineTo(cx + 5, cy + 10);
      ctx.lineTo(cx + 3, cy + 16);
      ctx.closePath();
      ctx.fill();

      streamAnimId = requestAnimationFrame(drawStream);
    };
    streamAnimId = requestAnimationFrame(drawStream);

    bar.querySelector('#ssPeerSel').onchange = (e) => {
      ss.watchingPeer = e.target.value;
      renderScreenShare(host);
    };
    bar.querySelector('#ssToggleShare').onclick = () => {
      if (ss.sharing) {
        ss.sharing = false;
        notify('已停止共享本机屏幕', 'info');
        renderScreenShare(host);
        return;
      }
      showModal({
        title: '共享屏幕设置',
        bodyHtml: `
          <div class="option-row">
            <span class="option-label">共享源</span>
            <select class="select" id="ssSrc">
              <option value="显示器 1 · 2560×1440">显示器 1 · 2560×1440</option>
              <option value="显示器 2 · 1920×1080">显示器 2 · 1920×1080</option>
              <option value="窗口 · Antigravity">窗口 · Antigravity</option>
            </select>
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
            label: '开始共享', className: 'btn-accent',
            onClick: (c) => {
              ss.sharing = true;
              ss.source = c.querySelector('#ssSrc').value;
              ss.fps = Number(c.querySelector('#ssFps').value);
              ss.bitrate = Number(c.querySelector('#ssBit').value);
              notify(`已开始共享：${ss.source} (H.265 HW)`, 'success');
              renderScreenShare(host);
            }
          }
        ]
      });
    };
    card.querySelector('#ssRemoteCtrl').onchange = (e) => {
      ss.remoteControlActive = e.target.checked;
      notify(ss.remoteControlActive ? '已开启远程键鼠控制' : '已切换为仅观看模式', 'info');
      renderScreenShare(host);
    };
    card.querySelector('#ssPopout').onclick = () => {
      window.ETUI.openDetachedWindow('screen-share-popout', `屏幕共享 · ${activePeer.name}`, (body) => renderScreenShare(body));
    };

    page.appendChild(card);
    host.innerHTML = '';
    host.appendChild(page);
  }

  window.ETCollabPlugins = {
    renderClipboardShare,
    renderFileShare,
    renderMouseShare,
    renderScreenShare
  };
})();
