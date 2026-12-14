// Collaboration Plugins: Clipboard Share, File Share, Mouse Share, Screen Share
(function () {
  const { State, saveState } = window.ETState;
  const { icon, esc, notify, setTitleBar, showPopover } = window.ETUI;
  const t = (en, zh) => window.ETI18n.t(en, zh);

  function ideMockHtml(compact = false) {
    return `
      <div class="screen-ide-mock">
        <div class="screen-ide-bar">
          <span class="screen-ide-dot" style="background:#EF4444"></span>
          <span class="screen-ide-dot" style="background:#F59E0B"></span>
          <span class="screen-ide-dot" style="background:#22C55E"></span>
          <span style="margin-left:6px;color:#D1D5DB">VS Code — easytier-demo / Program.cs</span>
        </div>
        <div class="screen-ide-body">
          <div class="screen-ide-tree">
            <div style="color:#E5E7EB;font-weight:600">EXPLORER</div>
            <div style="color:#A78BFA">▾ src/</div>
            <div style="padding-left:10px;color:#38BDF8">Program.cs</div>
            <div style="padding-left:10px">Router.cs</div>
            <div style="padding-left:10px">Transport.cs</div>
            <div>▾ plugins/</div>
            <div style="padding-left:10px">MouseShare</div>
            <div style="padding-left:10px">ScreenShare</div>
          </div>
          <div class="screen-ide-code" style="${compact ? 'font-size:9.5px;line-height:1.45;padding:7px 9px' : ''}">
            <div><span style="color:#C084FC">public sealed class</span> <span style="color:#60A5FA">MeshSession</span></div>
            <div>{</div>
            <div>&nbsp;&nbsp;<span style="color:#C084FC">public async</span> Task <span style="color:#34D399">ConnectAsync</span>(<span style="color:#FBBF24">string</span> peer)</div>
            <div>&nbsp;&nbsp;{</div>
            <div>&nbsp;&nbsp;&nbsp;&nbsp;<span style="color:#C084FC">var</span> tunnel = <span style="color:#C084FC">await</span> Gateway.<span style="color:#34D399">OpenStreamAsync</span>(peer, <span style="color:#F472B6">65000</span>);</div>
            <div>&nbsp;&nbsp;&nbsp;&nbsp;Logger.<span style="color:#34D399">Info</span>(<span style="color:#A3E635">$"Connected to {peer} over QUIC (P2P)"</span>);</div>
            <div>&nbsp;&nbsp;}</div>
            <div>}</div>
          </div>
        </div>
      </div>
    `;
  }

  function showPairedPopover(anchorEl, title, devices, onUpdate) {
    showPopover(anchorEl, {
      width: 420,
      align: 'left',
      bodyHtml: `
        <div style="font-size:14px;font-weight:600;color:#F3F4F6;margin-bottom:12px">${esc(title)}</div>
        <div class="stack" style="gap:8px" id="pairedList">
          ${devices.map((d, i) => `
            <div class="row-between" style="padding:10px 12px;background:#17171B;border:1px solid #2A2A32;border-radius:8px">
              <div>
                <div style="font-weight:600;color:#F3F4F6">${esc(d.name)}</div>
                <div style="font-size:12px;color:#9CA3AF">${esc(d.network)} · <span style="color:#22C55E">${esc(t('Online', '在线'))}</span></div>
              </div>
              <button class="btn btn-sm ${d.accepted ? '' : 'btn-accent'}" data-idx="${i}">
                ${esc(d.accepted ? t('Stop receiving', '关闭接收') : t('Allow receiving', '开启接收'))}
              </button>
            </div>
          `).join('')}
        </div>
      `,
      onMount: (pop, close) => {
        pop.querySelectorAll('[data-idx]').forEach(btn => {
          btn.onclick = () => {
            const d = devices[Number(btn.dataset.idx)];
            d.accepted = !d.accepted;
            saveState();
            close();
            if (onUpdate) onUpdate();
          };
        });
      }
    });
  }

  // ===================== 1. CLIPBOARD SHARE (Screenshot 11 + Power Icon) =====================
  function renderClipboardShare(host, opts = {}) {
    const cb = State.plugins.clipboard;
    if (!opts.detached) {
      const tip = cb.receiveAll
        ? t('Receiving enabled · Click to turn off', '已开启接收 · 点击关闭')
        : t('Receiving off · Click to turn on', '已关闭接收 · 点击开启');
      setTitleBar(
        `<button class="btn btn-sm" id="tbClipDevices" style="border-radius:999px;padding:3px 12px">${esc(t('Paired devices', '配对设备'))}</button>`,
        `<button class="btn-power-icon ${cb.receiveAll ? 'on' : ''}" id="tbClipPower" title="${esc(tip)}" aria-label="${esc(tip)}">${icon('power')}</button>
         <button class="btn btn-icon" id="tbClipSettings" title="${esc(t('Sync settings', '同步设置'))}">${icon('settings')}</button>`,
        (st, ct) => {
          st.querySelector('#tbClipDevices').onclick = (e) => showPairedPopover(e.currentTarget, t('Receive clipboard content', '接收剪贴板'), cb.pairedDevices, () => {
            cb.receiveAll = cb.pairedDevices.some(d => d.accepted);
            renderClipboardShare(host, opts);
          });
          ct.querySelector('#tbClipPower').onclick = () => {
            cb.receiveAll = !cb.receiveAll;
            cb.pairedDevices.forEach(d => { d.accepted = cb.receiveAll; });
            saveState();
            renderClipboardShare(host, opts);
            notify(cb.receiveAll ? t('Clipboard receiving enabled', '已开启接收剪贴板') : t('Clipboard receiving turned off', '已关闭接收剪贴板'), cb.receiveAll ? 'success' : 'info');
          };
          ct.querySelector('#tbClipSettings').onclick = (e) => {
            showPopover(e.currentTarget, {
              width: 380,
              bodyHtml: `
                <div style="font-size:14px;font-weight:600;color:#F3F4F6;margin-bottom:8px">${esc(t('Sync Settings', '同步设置'))}</div>
                <div style="color:#9CA3AF;font-size:12.5px;line-height:1.6">${esc(t('Copied text and images are sent automatically to devices on fully trusted networks. History is stored in memory only and expires automatically.', '本机复制的文字与图片会自动发送到完全信任网络的设备。历史仅保存在内存中并定时清理。'))}</div>
              `
            });
          };
        }
      );
    }

    host.innerHTML = '';
    const card = document.createElement('div');
    card.className = 'card fill-card';
    card.style.padding = '16px 18px';
    card.innerHTML = `
      <div class="row-between" style="margin-bottom:14px;flex-shrink:0">
        <div class="row" style="flex-wrap:wrap">
          <span style="font-size:14.5px;font-weight:600;color:#F3F4F6">${esc(t('Clipboard History', '剪贴板历史'))}</span>
          <span class="clip-legend">
            <span class="clip-legend-item"><span class="clip-legend-bar" style="background:#22C55E"></span>${esc(t('< 1 min', '1 分钟内'))}</span>
            <span class="clip-legend-item"><span class="clip-legend-bar" style="background:#3B82F6"></span>${esc(t('< 10 min', '10 分钟内'))}</span>
            <span class="clip-legend-item"><span class="clip-legend-bar" style="background:#A855F7"></span>${esc(t('< 1 hr', '1 小时内'))}</span>
          </span>
        </div>
        <button class="btn btn-sm" id="btnClearClip">${icon('trash')} ${esc(t('Clear History', '清空历史'))}</button>
      </div>
      <div class="stack scroll-area" style="gap:10px;padding-right:4px" id="clipList"></div>
    `;

    card.querySelector('#btnClearClip').onclick = () => {
      cb.history = [];
      saveState();
      renderClipboardShare(host, opts);
      notify(t('Clipboard history cleared', '已清空剪贴板历史'), 'info');
    };

    const list = card.querySelector('#clipList');
    if (!cb.history.length) {
      list.innerHTML = `<div style="padding:36px;text-align:center;color:#6B7280">${esc(t('No clipboard history yet', '暂无剪贴板历史'))}</div>`;
    } else {
      for (const item of cb.history) {
        const ageCls = item.age === '10m' ? 'age-10m' : item.age === '1h' ? 'age-1h' : '';
        const row = document.createElement('div');
        row.className = `clip-entry-card ${ageCls}`;
        if (item.type === 'image') {
          row.innerHTML = `
            <div style="display:flex;align-items:center;gap:14px;min-width:0;flex:1">
              <div style="width:156px;height:86px;border-radius:6px;overflow:hidden;border:1px solid #2E2E38;flex-shrink:0">${ideMockHtml(true)}</div>
              <div style="min-width:0">
                <div style="font-size:13px;color:#E5E7EB;font-weight:500">${esc(item.caption)}</div>
                <div style="font-size:12px;color:#8E929F;margin-top:4px">${esc(item.from)} · ${esc(t(item.time, item.timeZh))}</div>
              </div>
            </div>
            <button class="btn btn-icon" data-del="${item.id}" title="${esc(t('Delete', '删除'))}">${icon('trash')}</button>
          `;
        } else {
          row.innerHTML = `
            <div style="min-width:0;flex:1">
              <div style="font-family:var(--font-mono);font-size:12.5px;color:#F3F4F6;white-space:nowrap;overflow:hidden;text-overflow:ellipsis">${esc(item.text)}</div>
              <div style="font-size:12px;color:#8E929F;margin-top:4px">${esc(item.from)} · ${esc(t(item.time, item.timeZh))}</div>
            </div>
            <button class="btn btn-icon" data-del="${item.id}" title="${esc(t('Delete', '删除'))}">${icon('trash')}</button>
          `;
        }
        row.onclick = (e) => {
          if (e.target.closest('[data-del]')) return;
          notify(t('Copied to clipboard', '已复制到剪贴板'), 'success');
        };
        row.querySelector('[data-del]').onclick = () => {
          cb.history = cb.history.filter(x => x.id !== item.id);
          saveState();
          renderClipboardShare(host, opts);
        };
        list.appendChild(row);
      }
    }
    host.appendChild(card);
  }

  // ===================== 2. FILE SHARE (Screenshot 8) =====================
  function renderFileShare(host, opts = {}) {
    const fs = State.plugins.fileShare;
    if (!opts.detached) {
      setTitleBar(
        '',
        `<button class="btn btn-icon" id="tbFsRefresh" title="${esc(t('Refresh', '刷新'))}">${icon('refresh')}</button>
         <button class="btn btn-sm" id="tbFsDlAll">${esc(t('Download All', '全部下载'))}</button>
         <button class="btn btn-sm" id="tbFsAdd" style="background:#3B82F6;border-color:#3B82F6;color:#FFF">${icon('plus')} ${esc(t('Share Files', '分享文件'))}</button>`,
        (_st, ct) => {
          ct.querySelector('#tbFsRefresh').onclick = () => notify(t('File list refreshed', '已刷新文件列表'), 'info');
          ct.querySelector('#tbFsDlAll').onclick = () => notify(t('Downloading all shared files...', '正在下载全部共享文件...'), 'success');
          ct.querySelector('#tbFsAdd').onclick = (e) => {
            showPopover(e.currentTarget, {
              width: 440,
              bodyHtml: `
                <div class="dropzone-box" id="fsDropzone">
                  <span style="color:#E5E7EB">${icon('filePlus')}</span>
                  <div style="font-size:13.5px;font-weight:500">${esc(t('Drag files here, or click to select files', '将文件拖到这里，或点击选择文件'))}</div>
                </div>
              `,
              onMount: (pop, close) => {
                pop.querySelector('#fsDropzone').onclick = () => {
                  const id = 'f-' + Date.now();
                  fs.files.unshift({ id, name: `demo-asset-${fs.files.length + 1}.zip`, size: '8.6 MB', owner: 'local', audience: 'Everyone', audienceZh: '所有人', status: 'online' });
                  saveState();
                  close();
                  renderFileShare(host, opts);
                  notify(t(`File Share · ${fs.files.length} files shared`, `文件分享 · 已分享 ${fs.files.length} 个文件`), 'success');
                };
              }
            });
          };
        }
      );
    }

    host.innerHTML = '';
    const card = document.createElement('div');
    card.className = 'card fill-card';
    card.style.padding = '16px 18px';
    card.innerHTML = `
      <div class="stack scroll-area" style="gap:10px;padding-right:4px" id="fsList"></div>
      <div class="row-between" style="margin-top:14px;padding-top:12px;border-top:1px solid #2A2A32;font-size:12.5px;color:#9CA3AF;flex-shrink:0">
        <div class="row" style="gap:8px">
          ${icon('folder')}
          <span>${esc(t('Save to:', '保存至:'))}</span>
          <span style="color:#E5E7EB;font-family:var(--font-mono)">${esc(fs.saveDir)}</span>
          <button class="btn-link" id="btnChgDir" style="background:none;border:none;color:#A78BFA;cursor:pointer;text-decoration:underline;font-size:12.5px">${esc(t('Change', '更改'))}</button>
        </div>
        <button class="btn-link" id="btnOpenDir" style="background:none;border:none;color:#D1D5DB;cursor:pointer;display:inline-flex;align-items:center;gap:5px;font-size:12.5px">${esc(t('Open folder', '打开目录'))} ${icon('external')}</button>
      </div>
    `;
    card.querySelector('#btnChgDir').onclick = () => notify(t('Download directory updated (demo)', '已更改保存目录（演示）'), 'info');
    card.querySelector('#btnOpenDir').onclick = () => notify(t(`Opened ${fs.saveDir}`, `已打开目录 ${fs.saveDir}`), 'info');

    const list = card.querySelector('#fsList');
    for (const f of fs.files) {
      const row = document.createElement('div');
      row.className = 'row-between';
      row.style.padding = '12px 14px';
      row.style.background = '#1A1A1E';
      row.style.border = '1px solid #2A2A32';
      row.style.borderRadius = '8px';
      const sub = f.owner === 'local'
        ? `${f.size} · ${t(`Shared by me to ${f.audience}`, `我分享给 ${f.audienceZh}`)}`
        : `${f.size} · ${t(`Shared by ${f.owner}`, `来自 ${f.owner}`)}`;
      row.innerHTML = `
        <div class="row" style="gap:12px">
          <div style="width:34px;height:34px;border-radius:8px;background:#23232A;display:flex;align-items:center;justify-content:center;color:#D1D5DB">${icon('file')}</div>
          <div>
            <div style="font-weight:600;color:#F3F4F6">${esc(f.name)}</div>
            <div style="font-size:12px;color:#8E929F">${esc(sub)}</div>
          </div>
        </div>
        <div class="row" style="gap:10px">
          ${f.owner === 'local'
            ? `<span style="color:#22C55E;font-size:12.5px">${esc(t('Online', '在线'))}</span>
               <button class="btn btn-icon" data-rm="${f.id}" title="${esc(t('Remove', '取消分享'))}">${icon('more')}</button>`
            : `<button class="btn btn-sm btn-accent" data-dl="${f.id}">${icon('download')} ${esc(t('Download', '下载'))}</button>`}
        </div>
      `;
      const rm = row.querySelector('[data-rm]');
      if (rm) rm.onclick = () => {
        fs.files = fs.files.filter(x => x.id !== f.id);
        saveState();
        renderFileShare(host, opts);
        notify(t(`Stopped sharing ${f.name}`, `已取消分享 ${f.name}`), 'info');
      };
      const dl = row.querySelector('[data-dl]');
      if (dl) dl.onclick = () => notify(t(`Downloaded ${f.name} (SHA-256 verified)`, `已下载 ${f.name}（SHA-256 校验通过）`), 'success');
      list.appendChild(row);
    }
    host.appendChild(card);
  }

  // ===================== 3. MOUSE SHARE (Screenshot 13 + Power Icon) =====================
  function renderMouseShare(host, opts = {}) {
    const ms = State.plugins.mouseShare;
    if (!opts.detached) {
      const tip = ms.receiveAll
        ? t('Receiving enabled · Click to turn off', '已开启接收 · 点击关闭')
        : t('Receiving off · Click to turn on', '已关闭接收 · 点击开启');
      setTitleBar(
        `<button class="btn btn-sm" id="tbMsDevices" style="border-radius:999px;padding:3px 12px">${esc(t('Paired devices', '配对设备'))}</button>`,
        `<button class="btn-power-icon ${ms.receiveAll ? 'on' : ''}" id="tbMsPower" title="${esc(tip)}" aria-label="${esc(tip)}">${icon('power')}</button>`,
        (st, ct) => {
          st.querySelector('#tbMsDevices').onclick = (e) => showPairedPopover(e.currentTarget, t('Incoming control', '接收键鼠控制'), ms.pairedDevices, () => {
            ms.receiveAll = ms.pairedDevices.some(d => d.accepted);
            renderMouseShare(host, opts);
          });
          ct.querySelector('#tbMsPower').onclick = () => {
            ms.receiveAll = !ms.receiveAll;
            ms.pairedDevices.forEach(d => { d.accepted = ms.receiveAll; });
            saveState();
            renderMouseShare(host, opts);
            notify(ms.receiveAll ? t('Mouse Share receiving enabled', '已开启共享鼠标接收') : t('Mouse Share receiving turned off', '已关闭共享鼠标接收'), ms.receiveAll ? 'success' : 'info');
          };
        }
      );
    }

    host.innerHTML = '';
    const card = document.createElement('div');
    card.className = 'card fill-card';
    card.style.padding = '16px 18px';
    card.innerHTML = `
      <div class="row-between" style="margin-bottom:12px;flex-shrink:0">
        <span style="font-size:14.5px;font-weight:600;color:#F3F4F6">${esc(t('Screen Layout', '屏幕排列'))}</span>
        <button class="btn btn-sm" id="btnIdentify">${esc(t('Identify', '识别'))}</button>
      </div>
      <div class="mouse-canvas-dotted" id="mouseCanvas" style="position:relative;flex:1;min-height:0;border:1px solid #2A2A32;border-radius:8px;overflow:hidden;user-select:none"></div>
    `;
    card.querySelector('#btnIdentify').onclick = () => notify(t('Flashed display numbers on all paired screens', '已在所有配对显示器上闪烁编号'), 'info');

    const canvas = card.querySelector('#mouseCanvas');
    function drawMonitors() {
      canvas.innerHTML = '';
      // Draw green shared edge if monitors touch
      const m1 = ms.monitors[0], m2 = ms.monitors[1];
      if (m1 && m2 && Math.abs((m1.x + m1.w) - m2.x) <= 10) {
        const top = Math.max(m1.y, m2.y);
        const bot = Math.min(m1.y + m1.h, m2.y + m2.h);
        if (bot > top) {
          const edge = document.createElement('div');
          edge.style.cssText = `position:absolute;left:${m1.x + m1.w - 1}px;top:${top}px;width:4px;height:${bot - top}px;background:#22C55E;border-radius:2px;z-index:5;box-shadow:0 0 8px rgba(34,197,94,0.6)`;
          canvas.appendChild(edge);
        }
      }

      for (const m of ms.monitors) {
        const box = document.createElement('div');
        box.style.cssText = `
          position:absolute;left:${m.x}px;top:${m.y}px;width:${m.w}px;height:${m.h}px;
          border-radius:8px;cursor:grab;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:4px;
          background:${m.local ? 'rgba(30, 58, 108, 0.58)' : 'rgba(20, 62, 54, 0.62)'};
          border:1.5px solid ${m.local ? '#60A5FA' : '#34D399'};
          color:#F3F4F6;
        `;
        box.innerHTML = `
          <div style="font-size:24px;font-weight:700">${m.num}</div>
          <div style="font-size:13.5px;font-weight:500">${esc(m.name)}</div>
          <div style="font-size:11.5px;color:#9CA3AF">${esc(t(m.sub, m.subZh))}</div>
        `;
        box.onmousedown = (e) => {
          const sx = e.clientX - m.x, sy = e.clientY - m.y;
          const onMove = (ev) => {
            m.x = Math.max(12, Math.min(canvas.clientWidth - m.w - 12, ev.clientX - sx));
            m.y = Math.max(12, Math.min(canvas.clientHeight - m.h - 12, ev.clientY - sy));
            drawMonitors();
          };
          const onUp = () => {
            window.removeEventListener('mousemove', onMove);
            window.removeEventListener('mouseup', onUp);
            saveState();
          };
          window.addEventListener('mousemove', onMove);
          window.addEventListener('mouseup', onUp);
        };
        canvas.appendChild(box);
      }
    }

    drawMonitors();
    host.appendChild(card);
  }

  // ===================== 4. SCREEN SHARE (Screenshots 9 & 10) =====================
  function renderScreenShare(host, opts = {}) {
    const ss = State.plugins.screenShare;
    const peer = ss.peers[0];

    if (ss.viewerOpen) {
      if (!opts.detached) host.classList.add('viewer-mode');
      if (!opts.detached) {
        setTitleBar(
          '',
          `<input class="input" id="tbBitrate" value="${ss.bitrate}" style="width:46px;height:28px;text-align:center;padding:0 4px" />
           <span style="font-size:12px;color:#9CA3AF">Mbps</span>
           <select class="select" id="tbBuf" style="height:28px;padding:0 8px">
             <option value="0.5s" ${ss.buffer === '0.5s' ? 'selected' : ''}>${esc(t('Buffer 0.5s', '缓存 0.5s'))}</option>
             <option value="1s" ${ss.buffer === '1s' ? 'selected' : ''}>${esc(t('Buffer 1s', '缓存 1s'))}</option>
           </select>
           <button class="btn btn-icon ${ss.audioOn ? 'btn-accent' : ''}" id="tbAudio" title="${esc(t('System audio', '系统音频'))}">${icon('volume')}</button>
           <button class="btn btn-icon ${ss.remoteControlOn ? 'btn-accent' : ''}" id="tbCtrl" title="${esc(t('Remote control', '远程键鼠控制'))}">${icon('mouse')}</button>
           <button class="btn btn-sm btn-danger" id="tbLeave">${esc(t('Leave', '离开'))}</button>`,
          (_st, ct) => {
            ct.querySelector('#tbBitrate').onchange = (e) => { ss.bitrate = Number(e.target.value) || 30; saveState(); };
            ct.querySelector('#tbBuf').onchange = (e) => { ss.buffer = e.target.value; saveState(); };
            ct.querySelector('#tbAudio').onclick = () => { ss.audioOn = !ss.audioOn; renderScreenShare(host, opts); };
            ct.querySelector('#tbCtrl').onclick = () => { ss.remoteControlOn = !ss.remoteControlOn; renderScreenShare(host, opts); };
            ct.querySelector('#tbLeave').onclick = () => { ss.viewerOpen = false; renderScreenShare(host, opts); };
          }
        );
      }

      host.innerHTML = `
        <div style="position:relative;flex:1;min-height:0;height:100%;overflow:hidden;background:#0F1014">
          ${ideMockHtml(false)}
          <div style="position:absolute;top:10px;left:14px;background:rgba(15,16,20,0.78);backdrop-filter:blur(6px);padding:4px 10px;border-radius:6px;font-size:12px;color:#E5E7EB;border:1px solid #2E2E38">
            ${esc(peer.name)} · ${esc(peer.res)} · <span style="color:#F59E0B">${esc(t('Auto 25 Mbps', '自动 25 Mbps'))}</span> · ${esc(peer.codec)}
          </div>
        </div>
      `;
      return;
    }

    if (!opts.detached) host.classList.remove('viewer-mode');

    if (!opts.detached) {
      setTitleBar(
        `<span class="chip">${esc(ss.sharing ? t('Sharing', '共享中') : t('Off', '未开启'))}</span>
         <span class="chip" style="background:rgba(34,197,94,0.14);color:#22C55E;border:1px solid rgba(34,197,94,0.32)">${esc(t('Ready', '就绪'))}</span>`,
        `<button class="btn btn-sm" id="tbShareBtn" style="background:${ss.sharing ? '#EF4444' : '#3B82F6'};border-color:transparent;color:#FFF">${icon('monitor')} ${esc(ss.sharing ? t('Stop Sharing', '停止共享') : t('Share Screen', '共享屏幕'))}</button>`,
        (_st, ct) => {
          ct.querySelector('#tbShareBtn').onclick = () => {
            ss.sharing = !ss.sharing;
            saveState();
            renderScreenShare(host, opts);
            notify(ss.sharing ? t('Started sharing primary display', '已开始共享主屏幕') : t('Stopped screen sharing', '已停止屏幕共享'), ss.sharing ? 'success' : 'info');
          };
        }
      );
    }

    host.innerHTML = '';
    const card = document.createElement('div');
    card.className = 'card fill-card';
    card.style.padding = '16px 18px';
    card.innerHTML = `
      <div style="font-size:14.5px;font-weight:600;color:#F3F4F6;margin-bottom:14px;flex-shrink:0">${esc(t('Sharing Peers', '正在共享的节点'))}</div>
      <div style="width:360px;max-width:100%;background:#1A1A1E;border:1px solid #2A2A32;border-radius:10px;padding:12px">
        <div style="height:190px;border-radius:6px;overflow:hidden;border:1px solid #2A2A32;margin-bottom:10px">${ideMockHtml(true)}</div>
        <div class="row" style="gap:8px;margin-bottom:10px">
          <span class="chip" style="background:rgba(59,130,246,0.18);color:#60A5FA;border:1px solid rgba(59,130,246,0.35)">${esc(peer.name)}</span>
          <span class="chip">${esc(peer.app)}</span>
        </div>
        <button class="btn" id="btnWatch" style="width:100%;justify-content:center;background:#3B82F6;border-color:#3B82F6;color:#FFF;font-weight:500">${esc(t('Watch', '观看'))}</button>
      </div>
    `;
    card.querySelector('#btnWatch').onclick = () => {
      ss.viewerOpen = true;
      renderScreenShare(host, opts);
    };
    host.appendChild(card);
  }

  window.ETCollabPlugins = {
    renderClipboardShare,
    renderFileShare,
    renderMouseShare,
    renderScreenShare
  };
})();
