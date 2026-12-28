'use strict';

/* MacDock 玻璃画廊：帧模式下由紧凑相框控制器拖拽缩放，图像模式复用时钟的窗口移动协议。 */
(() => {
  const WV = window.chrome && window.chrome.webview ? window.chrome.webview : null;
  const post = (message) => { if (WV) { try { WV.postMessage(message); } catch (_) {} } };
  const $ = (id) => document.getElementById(id);
  const root = document.documentElement, stage = $('stage'), card = $('galleryCard');
  const imgs = [$('slideA'), $('slideB')];
  const S = { pad: 8, radius: 26, width: 275, mode: '', photos: [], current: 0, front: 0, paused: false, elapsed: 0, started: performance.now(), loadedUrl: '', drag: null, resize: null, regionSig: '', session: 0, exiting: 0, suspended: false };
  let holdHover = false, busyPick = false;
  const frameMode = () => S.mode === 'frame';
  const fmt = (n) => Number.isFinite(n) ? Math.round(n * 100) / 100 : 0;

  function fit() { card.style.fontSize = Math.max(1, Math.min(S.width / 26, 17)).toFixed(2) + 'px'; }
  function postRegion() {
    const w = card.clientWidth, h = card.clientHeight;
    if (!w || !h || !frameMode()) return;
    const sig = [card.offsetLeft, card.offsetTop, w, h, S.radius, window.innerWidth, window.innerHeight].join(',');
    if (sig === S.regionSig) return;
    S.regionSig = sig;
    post({ type: 'gallery-region', parts: [{ x: fmt(card.offsetLeft), y: fmt(card.offsetTop), w, h, r: S.radius }] });
  }

  const preloadCache = new Map();
  function preloadAround(idx) {
    if (S.photos.length < 2) return;
    for (const off of [1, -1, 2]) {
      const i = ((idx + off) % S.photos.length + S.photos.length) % S.photos.length;
      const u = S.photos[i];
      if (!u || preloadCache.has(u)) continue;
      const im = new Image();
      im.decoding = 'async';
      im.src = new URL(u, location.href).href;
      preloadCache.set(u, im);
      if (preloadCache.size > 16) preloadCache.delete(preloadCache.keys().next().value);
    }
  }

  function drawProgress() {
    const span = Math.max(1500, S.interval || S.elapsed || 15000);
    const active = S.photos.length > 1 && !S.paused && !S.suspended;
    const elapsed = active ? (performance.now() - S.started) : 0;
    if (active && elapsed >= span) {
      S.started = performance.now();
      step(1, false);
      return;
    }
    const ratio = active ? Math.min(1, elapsed / span) : 0;
    $('slideProgress').style.transform = `scaleX(${ratio.toFixed(4)})`;
  }

  function updateControls() {
    const many = S.photos.length > 1;
    $('togglePlay').disabled = !many;
    $('togglePlay').textContent = S.paused ? '▶' : '❚❚';
    $('togglePlay').title = S.paused ? '继续轮播' : '暂停轮播';
    $('togglePlay').setAttribute('aria-label', $('togglePlay').title);
    $('photoCounter').textContent = S.photos.length ? `${S.current + 1} / ${S.photos.length}` : '0 / 0';
    $('photoNotice').textContent = S.photos.length === 0 ? '相册为空，点「切换相册」添加照片' : '';
    drawProgress();
  }

  function show(index, animate = true, reveal = false) {
    if (!S.photos.length) return;
    const next = ((index % S.photos.length) + S.photos.length) % S.photos.length;
    const back = imgs[1 - S.front], front = imgs[S.front];
    const url = S.photos[next];
    S.current = next;
    if (url !== S.loadedUrl) {
      S.loadedUrl = url;
      if (animate) {
        back.style.transition = 'none';
        back.classList.remove('is-visible');
      }
      back.src = new URL(url, location.href).href;
      back.alt = `相册照片 ${next + 1} / ${S.photos.length}`;
      const activate = () => {
        if (S.loadedUrl !== url) return;
        if (animate) {
          void back.offsetWidth;
          back.style.transition = '';
          back.classList.add('is-visible');
          front.classList.remove('is-visible');
          S.front = 1 - S.front;
        } else {
          for (const img of imgs) img.classList.toggle('is-visible', img === back);
          S.front = 1 - S.front;
        }
        if (back.classList.contains('is-visible')) back.dataset.ready = 'true';
      };
      if (back.complete && back.naturalWidth) activate();
      else {
        back.onload = activate;
        back.onerror = () => { if (S.loadedUrl === url) $('photoNotice').textContent = '这张图片暂时无法读取，试试下一张'; };
      }
    } else if (animate && back.src === url && back.dataset.ready === 'true') {
      void back.offsetWidth;
      back.style.transition = '';
      back.classList.add('is-visible');
      front.classList.remove('is-visible');
      S.front = 1 - S.front;
    } else if (back.complete && back.naturalWidth) {
      S.loadedUrl = '';
      show(next, false, reveal);
      return;
    }
    if (reveal) {
      const accent = getComputedStyle(root).getPropertyValue('--accent-2').trim();
      root.style.setProperty('--glow-a', accent + '52'); root.style.setProperty('--glow-b', accent + '40');
    }
    updateControls();
    preloadAround(next);
  }

  function step(direction, manual = true) {
    if (S.photos.length < 2) return;
    if (!manual && S.suspended) return;
    const now = performance.now();
    if (manual && S.exiting && now - S.exiting < 80) return;
    S.exiting = now;
    S.elapsed = typeof S.interval === 'number' && Number.isFinite(S.interval) ? Math.max(1500, S.interval) : 15000;
    S.started = now;
    S.pending = undefined;
    $('photoNotice').textContent = '';
    show(S.current + direction, true);
  }

  function setPaused(value, active) {
    S.paused = !!value;
    if (active) {
      post({ type: 'gallery-pause', paused: S.paused });
      holdHover = S.paused;
    }
    S.started = performance.now();
    S.exiting = 0;
    if (S.suspended && typeof S.pending === 'number') S.pending = S.current;
    updateControls();
  }

  function applyMessage(m) {
    if (!m || typeof m !== 'object') return;
    if (m.type === 'theme') {
      root.setAttribute('data-theme', m.theme === 'blackgold' ? 'blackgold' : 'starlight');
      return;
    }
    if (m.type !== 'gallery-init') return;
    if (m.session !== S.session) { S.session = m.session; busyPick = false; S.photos = []; S.loadedUrl = ''; S.current = 0; holdHover = false; S.suspended = false; for (const img of imgs) { img.removeAttribute('src'); img.classList.remove('is-visible'); delete img.dataset.ready; } }
    $('uploadFrames').textContent = m.folderName || '默认画廊';
    busyPick = !!m.switching;
    for (const id of ['pickFolder', 'changeFolder']) $(id).disabled = busyPick;
    root.setAttribute('data-theme', m.theme === 'blackgold' ? 'blackgold' : 'starlight');
    if (Number.isFinite(m.padding) && m.padding >= 0) root.style.setProperty('--pad', m.padding + 'px');
    if (Number.isFinite(m.radius) && m.radius > 0) { S.radius = m.radius; root.style.setProperty('--radius', m.radius + 'px'); }
    if (Number.isFinite(m.width) && m.width > 0) S.width = m.width;
    if (Number.isFinite(m.interval) && m.interval > 0) S.interval = Math.max(1500, m.interval);
    S.mode = m.mode === 'frame' ? 'frame' : 'image';
    document.body.dataset.mode = S.mode;
    card.draggable = !frameMode();
    if (!imgs[0].getAttribute('src') && Array.isArray(m.current)) {
      S.photos = m.current.filter((x) => typeof x === 'string');
      S.loadedUrl = '';
      if (S.photos.length) show(Math.max(0, Math.min(S.current, S.photos.length - 1)), false, !frameMode());
      else { imgs.forEach((img) => img.classList.remove('is-visible')); updateControls(); }
    }
    if (S.photos.length) $('photoCounter').textContent = `${S.current + 1} / ${S.photos.length}`;
    if (frameMode() && !card.querySelector('.photo-placeholder')) {
      const placeholder = document.createElement('div');
      placeholder.className = 'photo-placeholder';
      const mark = document.createElement('strong');
      mark.textContent = '◌';
      const label = document.createElement('span');
      label.textContent = '玻璃画廊 · 收藏你的日常一帧';
      placeholder.append(mark, label);
      card.insertBefore(placeholder, card.querySelector('.photo-notice'));
    }
    if (typeof m.paused === 'boolean') { S.paused = m.paused; holdHover = m.paused; if (m.paused) S.suspended = false; }
    if (!S.suspended && activeHover()) S.paused = true;
    S.started = performance.now();
    S.regionSig = '';
    fit();
    postRegion();
    drawProgress();
  }
  const activeHover = () => card.matches(':hover') && !S.drag && !S.resize;
  function refreshControls() {
    const many = S.photos.length > 1;
    $('togglePlay').disabled = !many;
    $('togglePlay').textContent = S.paused ? '▶' : '❚❚';
    $('togglePlay').title = S.paused ? '继续轮播' : '暂停轮播';
    $('togglePlay').setAttribute('aria-label', $('togglePlay').title);
    drawProgress();
  }

  card.addEventListener('pointerenter', () => { if (!S.paused && activeHover()) { S.paused = true; S.suspended = true; S.pending = S.current; S.started = performance.now(); refreshControls(); } });
  card.addEventListener('pointerleave', () => {
    if (!S.suspended) return;
    S.suspended = false;
    S.paused = holdHover;
    S.started = performance.now();
    if (S.pending !== undefined && S.pending !== S.current) show(S.pending, true);
    S.pending = undefined;
    refreshControls();
  });
  card.addEventListener('dragstart', (ev) => { if (frameMode()) ev.preventDefault(); });
  card.addEventListener('pointerdown', (ev) => {
    if (ev.button !== 0 || ev.target.closest('.rz,button,[role="button"]')) return;
    ev.preventDefault();
    S.drag = { pointer: ev.pointerId, x: ev.screenX, y: ev.screenY, moved: 0, xStart: ev.clientX, yStart: ev.clientY };
    card.classList.add('dragging');
    card.setPointerCapture(ev.pointerId);
    post({ type: 'gallery-drag-start' });
  });
  card.addEventListener('pointermove', (ev) => {
    if (!S.drag || S.drag.pointer !== ev.pointerId) return;
    const dx = ev.screenX - S.drag.x, dy = ev.screenY - S.drag.y;
    S.drag.moved = Math.max(S.drag.moved, Math.hypot(ev.clientX - S.drag.xStart, ev.clientY - S.drag.yStart));
    post({ type: 'gallery-drag-move', dx: dx * (window.devicePixelRatio || 1), dy: dy * (window.devicePixelRatio || 1) });
  });
  function finishDrag(ev, cancelled) {
    if (!S.drag || S.drag.pointer !== ev.pointerId) return;
    const d = S.drag;
    S.drag = null;
    card.classList.remove('dragging');
    try { card.releasePointerCapture(ev.pointerId); } catch (_) {}
    post({ type: 'gallery-drag-end' });
    if (!cancelled && ev.type === 'pointerup' && d.moved < 7 && S.photos.length > 1) {
      const button = ev.target.closest('button');
      if (!button || !card.contains(button) || button.dataset.step) step(1);
    }
  }
  stage.addEventListener('pointerup', (ev) => finishDrag(ev, false));
  stage.addEventListener('pointercancel', (ev) => finishDrag(ev, true));
  stage.addEventListener('lostpointercapture', (ev) => finishDrag(ev, true));
  stage.addEventListener('dblclick', (ev) => { if (ev.target.closest('.title-zone') && !ev.target.closest('button,.rz')) post({ type: 'gallery-reset' }); });

  // 母卡边缘与标题区同为复位热区；普通照片与操作按钮不可双击复位。
  card.addEventListener('dblclick', (ev) => {
    if (ev.target.closest('.title-zone, .rz, button')) return;
    const r = card.getBoundingClientRect();
    if (ev.clientX - r.left < 15 || r.right - ev.clientX < 15 || ev.clientY - r.top < 15 || r.bottom - ev.clientY < 15) post({ type: 'gallery-reset' });
  });

  $('prevPhoto').addEventListener('click', (ev) => { ev.stopPropagation(); step(-1, true); });
  $('nextPhoto').addEventListener('click', (ev) => { ev.stopPropagation(); step(1, true); });
  $('togglePlay').addEventListener('click', () => { holdHover = false; setPaused(!S.paused, true); });
  $('openFolder').addEventListener('click', () => post({ type: 'gallery-open-folder' }));
  $('changeFolder').addEventListener('click', () => post({ type: 'gallery-pick-folder' }));
  $('pickFolder').addEventListener('click', () => post({ type: 'gallery-pick-folder' }));
  document.addEventListener('keydown', (ev) => {
    if (ev.altKey || ev.ctrlKey || ev.metaKey) return;
    if (ev.key === 'ArrowLeft') step(-1);
    else if (ev.key === 'ArrowRight') step(1);
    else if (ev.key === ' ' && frameMode()) { ev.preventDefault(); holdHover = false; setPaused(!S.paused, true); }
  });

  const edgeNames = ['n', 's', 'e', 'w', 'ne', 'nw', 'se', 'sw'];
  for (const edge of edgeNames) {
    const handle = document.createElement('span');
    handle.className = `rz rz-${edge}`;
    handle.classList.add('rz', 'rz-' + edge);
    handle.dataset.edge = edge;
    handle.addEventListener('pointerdown', (ev) => {
      if (ev.button !== 0 || !frameMode()) return;
      ev.stopPropagation();
      ev.preventDefault();
      S.resize = { pointer: ev.pointerId, edge, x: ev.screenX, y: ev.screenY };
      handle.setPointerCapture(ev.pointerId);
      post({ type: 'gallery-resize-start', edge });
    });
    handle.addEventListener('pointermove', (ev) => {
      if (!S.resize || S.resize.pointer !== ev.pointerId) return;
      ev.stopPropagation();
      const s = window.devicePixelRatio || 1;
      post({ type: 'gallery-resize-move', dx: (ev.screenX - S.resize.x) * s, dy: (ev.screenY - S.resize.y) * s });
    });
    const finish = (ev) => {
      if (!S.resize || S.resize.pointer !== ev.pointerId) return;
      S.resize = null;
      try { handle.releasePointerCapture(ev.pointerId); } catch (_) {}
      post({ type: 'gallery-resize-layout' });
      S.regionSig = '';
      postRegion();
      post({ type: 'gallery-resize-end' });
    };
    handle.addEventListener('pointerup', finish);
    handle.addEventListener('pointercancel', finish);
    handle.addEventListener('lostpointercapture', finish);
    document.querySelector('.resize-handles').appendChild(handle);
  }

  if (WV) WV.addEventListener('message', (ev) => applyMessage(ev.data));
  window.addEventListener('resize', () => { fit(); S.regionSig = ''; postRegion(); });
  const layout = new ResizeObserver(() => { fit(); S.regionSig = ''; postRegion(); });
  layout.observe(stage);
  setInterval(drawProgress, 1000);
  drawProgress();
  fit();
  applyMessage(window.__MACDOCK_GALLERY_INIT__);
  post({ type: 'gallery-ready', w: window.innerWidth, h: window.innerHeight, dpr: window.devicePixelRatio || 1 });
  window.addEventListener('error', (ev) => post({ type: 'gallery-log', message: String(ev.message || 'resource error') }));
  window.addEventListener('unhandledrejection', (ev) => post({ type: 'gallery-log', message: String(ev.reason) }));
})();
