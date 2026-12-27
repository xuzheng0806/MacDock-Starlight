'use strict';
(() => {
  const WV = window.chrome?.webview;
  const root = document.documentElement;
  const stage = document.getElementById('stage');
  const card = document.getElementById('card');
  const base = 'aiboard';
  const S = { pad: 8, radius: 26, region: '', ready: false };
  const $ = (id) => document.getElementById(id);
  const post = (message) => { try { WV?.postMessage(message); } catch (_) {} };
  function region() { const w = card.clientWidth, h = card.clientHeight; const signature = `${card.offsetLeft},${card.offsetTop},${w},${h},${S.radius},${innerWidth},${innerHeight}`; if (!w || !h || signature === S.region) return; S.region = signature; post({ type: 'card-region', parts: [{ x: card.offsetLeft, y: card.offsetTop, w, h, r: S.radius }] }); }
  function setTheme(theme) { root.dataset.theme = theme === 'blackgold' ? 'blackgold' : 'starlight'; }
  function status(message, quiet = false) { $('note').textContent = message; $('note').title = message; if (quiet) return; window.clearTimeout(S.noticeTimer); S.noticeTimer = setTimeout(() => { $('note').textContent = S.lastSummary || '点击成员：切到对应工作台'; }, 4600); }
  function drawMembers(members) {
    const list = $('members'); list.replaceChildren();
    for (const m of members.slice(0, 4)) {
      const row = document.createElement('button'); row.type = 'button'; row.className = 'member'; row.setAttribute('role', 'listitem'); row.dataset.member = m.id; row.title = `切到 ${m.label}`;
      const sigil = document.createElement('span'); sigil.className = 'sigil'; sigil.setAttribute('aria-hidden', 'true'); sigil.textContent = m.mark;
      const info = document.createElement('span'); info.className = 'member-info';
      const name = document.createElement('span'); name.className = 'member-name'; name.textContent = m.label;
      const role = document.createElement('span'); role.className = 'member-role'; role.textContent = m.role;
      info.append(name, role);
      const presence = document.createElement('span'); presence.className = 'presence';
      const state = document.createElement('span'); state.className = 'state'; state.dataset.state = m.state === 'online' ? 'online' : m.state === 'idle' ? 'idle' : 'standby';
      const dot = document.createElement('span'); dot.className = 'dot'; dot.setAttribute('aria-hidden', 'true');
      state.append(dot, document.createTextNode(m.state === 'online' ? '在线' : m.state === 'idle' ? '空闲' : '待命'));
      const custom = document.createElement('span'); custom.className = 'member-note'; custom.textContent = m.note || '';
      presence.append(state, custom); row.append(sigil, info, presence);
      row.addEventListener('click', () => post({ type: 'member-open', id: m.id }));
      list.append(row);
    }
  }
  $('refresh').addEventListener('click', () => { $('refresh').classList.add('spinning'); $('refresh').disabled = true; status('重新检测中…', true); post({ type: 'member-refresh' }); S.refreshId = setTimeout(() => { $('refresh').disabled = false; $('refresh').classList.remove('spinning'); status('检测尚未返回，请稍后重试。'); }, 8000); });
  card.addEventListener('pointerdown', (ev) => { S.last = ev.target.closest('.member')?.dataset.member || ''; });
  card.addEventListener('dblclick', (ev) => {
    if (ev.target.closest('.rz,button,input,select,.members')) return;
    post({ type: 'card-reset' });
  });
  WV?.addEventListener('message', (ev) => {
    const msg = ev.data; if (!msg || typeof msg !== 'object') return;
    switch (msg.type) {
      case 'card-init':
        setTheme(msg.theme);
        S.pad = Math.max(0, Number.isFinite(msg.padding) ? msg.padding : 8);
        S.radius = Math.max(4, Number.isFinite(msg.radius) ? msg.radius : 26);
        root.style.setProperty('--pad', `${S.pad}px`); root.style.setProperty('--radius', `${S.radius}px`);
        $('stage').classList.toggle('is-hidden', Boolean(msg.hidden));
        S.region = ''; region(); break;
      case 'theme': setTheme(msg.theme); break;
      case 'card-visible': $('stage').classList.toggle('is-hidden', !msg.visible); break;
      case 'members':
        clearTimeout(S.refreshId); $('refresh').disabled = false; $('refresh').classList.remove('spinning');
        drawMembers(msg.members || []); $('online').textContent = `${msg.online || 0} / ${msg.total || 0} 在线`;
        $('online').title = `${msg.online || 0} 个进程在运行，${msg.idle || 0} 个空闲。检测仅基于本地进程。`;
        S.lastSummary = msg.summary || '点击成员：切到对应工作台';
        status(S.lastSummary); break;
      case 'member-open-result':
        if (msg.id && msg.id !== S.last) break;
        status(msg.message || (msg.ok ? '已切换到工作台' : '工作台切换未成功')); break;
    }
  });
  document.querySelectorAll('.rz').forEach((handle) => {
    const finish = (ev) => { if (!S.rz || S.rz.pointer !== ev.pointerId) return; S.rz = null; try { handle.releasePointerCapture(ev.pointerId); } catch (_) {} post({ type: 'card-resize-layout' }); S.region = ''; region(); post({ type: 'card-resize-end' }); };
    handle.addEventListener('pointerdown', (ev) => { if (ev.button !== 0) return; ev.stopPropagation(); S.rz = { pointer: ev.pointerId, edge: handle.dataset.edge || 'se', x: ev.screenX, y: ev.screenY }; try { handle.setPointerCapture(ev.pointerId); } catch (_) {} post({ type: 'card-resize-start', edge: S.rz.edge }); });
    handle.addEventListener('pointermove', (ev) => { if (!S.rz || S.rz.pointer !== ev.pointerId) return; ev.stopPropagation(); const dpr = devicePixelRatio || 1; post({ type: 'card-resize-move', dx: (ev.screenX - S.rz.x) * dpr, dy: (ev.screenY - S.rz.y) * dpr }); });
    handle.addEventListener('pointerup', finish); handle.addEventListener('pointercancel', finish); handle.addEventListener('lostpointercapture', finish);
  });
  new ResizeObserver(() => { if (S.ready) { S.region = ''; region(); } }).observe(stage);
  addEventListener('resize', () => { S.region = ''; region(); });
  addEventListener('error', (ev) => post({ type: 'card-log', message: String(ev.message || 'resource error') }));
  addEventListener('unhandledrejection', (ev) => post({ type: 'card-log', message: String(ev.reason) }));
  S.ready = true; region(); post({ type: 'aiboard-ready', w: innerWidth, h: innerHeight, dpr: devicePixelRatio || 1 });
  // Shared native dragging/resizing protocol, identical to the clock card.
  document.addEventListener('pointerdown', (ev) => {
    if (ev.button !== 0 || ev.target.closest('.rz,input,textarea,select,button,[data-no-drag]')) return;
    S.drag = { x: ev.screenX, y: ev.screenY, pointer: ev.pointerId }; card.classList.add('dragging');
    try { card.setPointerCapture(ev.pointerId); } catch (_) {}
    post({ type: 'card-drag-start' });
  });
  document.addEventListener('pointermove', (ev) => {
    if (!S.drag || S.drag.pointer !== ev.pointerId) return;
    const dpr = devicePixelRatio || 1;
    post({ type: 'card-drag-move', dx: (ev.screenX - S.drag.x) * dpr, dy: (ev.screenY - S.drag.y) * dpr });
  });
  const end = (ev) => {
    if (!S.drag || S.drag.pointer !== ev.pointerId) return;
    S.drag = null; card.classList.remove('dragging'); try { card.releasePointerCapture(ev.pointerId); } catch (_) {}
    post({ type: 'card-drag-end' });
  };
  document.addEventListener('pointerup', end); document.addEventListener('pointercancel', end); document.addEventListener('lostpointercapture', end);
})();
