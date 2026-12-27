'use strict';

/*
 * MacDock 竖版性能监控卡片前端
 * - 显示：实时时钟 + CPU 折线波形图 + GPU(RTX 4080 SUPER 利用率/温度/显存) + RAM 内存 + 实时上下行网速 + C:/F: 磁盘余量
 * - 支持自由拖动位置 + 四边四角拖边缩放 + 双击重置回默认位置
 */
(() => {
  const WV = (window.chrome && window.chrome.webview) ? window.chrome.webview : null;
  const post = (m) => { if (WV) { try { WV.postMessage(m); } catch (_) {} } };

  const el = {
    card: document.getElementById('perfCard'),
    clockText: document.getElementById('clockText'),
    cpuModel: document.getElementById('cpuModel'),
    cpuTemp: document.getElementById('cpuTemp'),
    cpuVal: document.getElementById('cpuVal'),
    cpuArea: document.getElementById('cpuArea'),
    cpuLine: document.getElementById('cpuLine'),
    gpuBlock: document.getElementById('gpuBlock'),
    gpuName: document.getElementById('gpuName'),
    gpuTemp: document.getElementById('gpuTemp'),
    gpuVal: document.getElementById('gpuVal'),
    gpuBar: document.getElementById('gpuBar'),
    vramText: document.getElementById('vramText'),
    igpuBlock: document.getElementById('igpuBlock'),
    igpuTemp: document.getElementById('igpuTemp'),
    igpuMem: document.getElementById('igpuMem'),
    igpuVal: document.getElementById('igpuVal'),
    igpuBar: document.getElementById('igpuBar'),
    cleanMemBtn: document.getElementById('cleanMemBtn'),
    ramGb: document.getElementById('ramGb'),
    ramVal: document.getElementById('ramVal'),
    ramBar: document.getElementById('ramBar'),
    netDown: document.getElementById('netDown'),
    netUp: document.getElementById('netUp'),
    diskBlock: document.getElementById('diskBlock'),
  };

  const S = {
    pad: 8,
    darkPreview: false,
    history: new Array(30).fill(0),
    drag: null,
    regionSig: '',
  };

  function pad(n) { return n < 10 ? '0' + n : '' + n; }

  function updateClock() {
    const d = new Date();
    el.clockText.textContent = pad(d.getHours()) + ':' + pad(d.getMinutes());
  }

  function fmtRate(kbps) {
    if (!(kbps > 0.1)) return '0 KB/s';
    if (kbps >= 1024) return (kbps / 1024).toFixed(1) + ' MB/s';
    return Math.round(kbps) + ' KB/s';
  }

  function renderSpark() {
    const W = 220, H = 38;
    const arr = S.history;
    const step = W / Math.max(1, arr.length - 1);
    let d = '';
    for (let i = 0; i < arr.length; i++) {
      const x = (i * step).toFixed(1);
      const v = Math.max(0, Math.min(100, arr[i]));
      const y = (H - 3 - (v / 100) * (H - 7)).toFixed(1);
      d += (i === 0 ? 'M' : 'L') + x + ',' + y + ' ';
    }
    el.cpuLine.setAttribute('d', d.trim());
    el.cpuArea.setAttribute('d', `${d}L${W},${H} L0,${H} Z`);
  }

  function renderState(msg) {
    if (msg.theme) document.documentElement.setAttribute('data-theme', S.darkPreview ? 'blackgold' : msg.theme);
    const cpu = Math.max(0, Math.min(100, Number(msg.cpu) || 0));
    const mem = Math.max(0, Math.min(100, Number(msg.mem) || 0));

    S.history.push(cpu);
    if (S.history.length > 30) S.history.shift();
    if (msg.cpuName) el.cpuModel.textContent = msg.cpuName;
    el.cpuTemp.textContent = (Number(msg.cpuTemp) > 0 ? Math.round(msg.cpuTemp) : '--') + '°C';
    el.cpuVal.textContent = Math.round(cpu) + '%';
    renderSpark();

    el.ramVal.textContent = Math.round(mem) + '%';
    el.ramBar.style.width = mem.toFixed(1) + '%';
    if (msg.memTotalGb > 0) {
      el.ramGb.textContent = `${Number(msg.memUsedGb || 0).toFixed(1)} / ${Number(msg.memTotalGb).toFixed(0)} GB`;
    }

    if (msg.gpuAvailable) {
      el.gpuBlock.style.display = '';
      if (msg.gpuName) el.gpuName.textContent = msg.gpuName;
      const gp = Math.max(0, Math.min(100, Number(msg.gpu) || 0));
      el.gpuVal.textContent = Math.round(gp) + '%';
      el.gpuBar.style.width = gp.toFixed(1) + '%';
      el.gpuTemp.textContent = (msg.gpuTemp > 0 ? Math.round(msg.gpuTemp) : '--') + '°C';
      if (msg.vramTotalGb > 0) {
        el.vramText.textContent = `${Number(msg.vramUsedGb || 0).toFixed(1)} / ${Number(msg.vramTotalGb).toFixed(0)} GB`;
      }
    } else {
      el.gpuBlock.style.display = 'none';
    }

    if (msg.igpuAvailable && el.igpuBlock) {
      el.igpuBlock.style.display = '';
      const igp = Math.max(0, Math.min(100, Number(msg.igpu) || 0));
      el.igpuVal.textContent = Math.round(igp) + '%';
      el.igpuBar.style.width = igp.toFixed(1) + '%';
      el.igpuTemp.textContent = (Number(msg.igpuTemp) > 0 ? Math.round(msg.igpuTemp) : '--') + '°C';
      el.igpuMem.textContent = `${Number(msg.igpuMemGb || 0).toFixed(1)}G`;
    } else if (el.igpuBlock) {
      el.igpuBlock.style.display = 'none';
    }

    el.netDown.textContent = fmtRate(Number(msg.netDownKbps) || 0);
    el.netUp.textContent = fmtRate(Number(msg.netUpKbps) || 0);

    if (Array.isArray(msg.disks) && msg.disks.length > 0) {
      const sig = msg.disks.map((d) => `${d.name}:${Math.round(d.freeGb)}:${Math.round(d.usedPct)}`).join('|');
      if (sig !== S.diskSig) {
        S.diskSig = sig;
        el.diskBlock.innerHTML = '';
        for (const d of msg.disks) {
          const row = document.createElement('div');
          row.className = 'disk-row';
          const name = document.createElement('span');
          name.className = 'disk-name';
          name.textContent = d.name || '';
          const track = document.createElement('div');
          track.className = 'bar-track bar-thin';
          const fill = document.createElement('div');
          fill.className = 'bar-fill';
          fill.style.width = Math.min(100, Math.max(0, Number(d.usedPct) || 0)).toFixed(1) + '%';
          track.appendChild(fill);
          const free = document.createElement('span');
          free.className = 'disk-free';
          free.textContent = '余 ' + Math.round(Number(d.freeGb) || 0) + 'G';
          row.append(name, track, free);
          el.diskBlock.appendChild(row);
        }
      }
    }
  }

  function sendRegion() {
    const w = Math.max(120, window.innerWidth - 2 * S.pad);
    const h = Math.max(120, window.innerHeight - 2 * S.pad);
    const sig = `${w}x${h}`;
    if (sig === S.regionSig) return;
    S.regionSig = sig;
    post({ type: 'island-region', parts: [{ x: S.pad, y: S.pad, w, h, r: 26 }] });
  }

  // ---- clean button ----
  if (el.cleanMemBtn) {
    el.cleanMemBtn.addEventListener('click', (ev) => {
      ev.stopPropagation();
      if (el.cleanMemBtn.disabled) return;
      el.cleanMemBtn.disabled = true;
      el.cleanMemBtn.textContent = '清理中…';
      post({ type: 'island-clean' });
    });
  }

  // ---- drag ----
  el.card.addEventListener('pointerdown', (ev) => {
    if (ev.button !== 0 || ev.target.closest('.rz,button')) return;
    S.drag = { x: ev.screenX, y: ev.screenY };
    el.card.classList.add('dragging');
    el.card.setPointerCapture(ev.pointerId);
    post({ type: 'island-drag-start' });
  });
  el.card.addEventListener('pointermove', (ev) => {
    if (!S.drag) return;
    const dpr = window.devicePixelRatio || 1;
    post({ type: 'island-drag-move', dx: (ev.screenX - S.drag.x) * dpr, dy: (ev.screenY - S.drag.y) * dpr });
  });
  const endDrag = (ev) => {
    if (!S.drag) return;
    S.drag = null;
    el.card.classList.remove('dragging');
    try { el.card.releasePointerCapture(ev.pointerId); } catch (_) {}
    post({ type: 'island-drag-end' });
  };
  el.card.addEventListener('pointerup', endDrag);
  el.card.addEventListener('pointercancel', endDrag);
  el.card.addEventListener('dblclick', (ev) => {
    if (ev.target.closest('.rz,button')) return;
    post({ type: 'island-reset' });
  });

  // ---- resize ----
  let rz = null;
  document.querySelectorAll('.rz').forEach((handle) => {
    handle.addEventListener('pointerdown', (ev) => {
      if (ev.button !== 0) return;
      ev.stopPropagation();
      rz = { edge: handle.dataset.edge || 'se', x: ev.screenX, y: ev.screenY };
      handle.setPointerCapture(ev.pointerId);
      post({ type: 'island-resize-start', edge: rz.edge });
    });
    handle.addEventListener('pointermove', (ev) => {
      if (!rz) return;
      ev.stopPropagation();
      const dpr = window.devicePixelRatio || 1;
      post({ type: 'island-resize-move', dx: (ev.screenX - rz.x) * dpr, dy: (ev.screenY - rz.y) * dpr });
    });
    const endRz = (ev) => {
      if (!rz) return;
      ev.stopPropagation();
      try { handle.releasePointerCapture(ev.pointerId); } catch (_) {}
      rz = null;
      S.regionSig = '';
      sendRegion();
      post({ type: 'island-resize-end' });
    };
    handle.addEventListener('pointerup', endRz);
    handle.addEventListener('pointercancel', endRz);
  });

  window.addEventListener('resize', () => { S.regionSig = ''; sendRegion(); });

  if (WV) {
    WV.addEventListener('message', (ev) => {
      const msg = ev.data;
      if (!msg || typeof msg !== 'object') return;
      switch (msg.type) {
        case 'island-init':
          if (msg.theme) document.documentElement.setAttribute('data-theme', msg.theme);
          if (msg.padding) S.pad = msg.padding;
          S.regionSig = '';
          sendRegion();
          break;
        case 'state':
          renderState(msg);
          break;
        case 'theme':
          if (msg.theme) document.documentElement.setAttribute('data-theme', msg.theme);
          break;
        case 'notify-preview-ui':
          S.darkPreview = !!msg.dark;
          document.documentElement.setAttribute('data-theme', S.darkPreview ? 'blackgold' : S.theme);
          break;
        case 'island-clean-done':
          if (el.cleanMemBtn) {
            const mb = Number(msg.freedMb) || 0;
            const txt = mb >= 1024 ? `清${(mb / 1024).toFixed(1)}G` : (mb > 0 ? `清${mb}M` : '已清理');
            el.cleanMemBtn.textContent = msg.comfyVram ? `${txt}+显存` : txt;
            el.cleanMemBtn.classList.add('cleaned');
            setTimeout(() => {
              el.cleanMemBtn.disabled = false;
              el.cleanMemBtn.textContent = '清理';
              el.cleanMemBtn.classList.remove('cleaned');
            }, 3000);
          }
          break;
      }
    });
  }

  updateClock();
  setInterval(updateClock, 15000);
  renderSpark();
  sendRegion();
  post({ type: 'island-ready', w: window.innerWidth, h: window.innerHeight, dpr: window.devicePixelRatio || 1 });
})();
