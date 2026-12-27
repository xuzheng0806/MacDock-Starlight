'use strict';

/* MacDock B站速览：网络和 CLI 的读取都在后端；页面只展示受信数据，打开链接由宿主执行。 */
(() => {
  const WV = window.chrome && window.chrome.webview ? window.chrome.webview : null;
  const post = (message) => { if (WV) { try { WV.postMessage(message); } catch (_) {} } };
  const $ = (id) => document.getElementById(id);
  const root = document.documentElement, stage = $('stage'), card = $('biliCard');
  const S = { pad: 8, radius: 26, width: 275, drag: null, resize: null, regionSig: '' };
  const fmt = (n) => Number.isFinite(n) ? Math.round(n * 100) / 100 : 0;
  let tab = 'hot';

  function fit() { card.style.fontSize = Math.max(1, Math.min(S.width / 27.5, 18)).toFixed(2) + 'px'; }
  function region() {
    const w = card.clientWidth, h = card.clientHeight;
    if (!w || !h) return;
    const sig = [card.offsetLeft, card.offsetTop, w, h, S.radius, window.innerWidth, window.innerHeight].join(',');
    if (sig === S.regionSig) return;
    S.regionSig = sig;
    post({ type: 'bili-region', parts: [{ x: fmt(card.offsetLeft), y: fmt(card.offsetTop), w, h, r: S.radius }] });
  }
  function theme(th) { root.setAttribute('data-theme', th === 'blackgold' ? 'blackgold' : 'starlight'); }
  function switchTo(t, ask) {
    tab = t === 'board' ? 'board' : 'hot';
    const hot = tab === 'hot';
    $('hotTab').classList.toggle('is-active', hot);
    $('boardTab').classList.toggle('is-active', !hot);
    $('hotTab').setAttribute('aria-selected', String(hot));
    $('boardTab').setAttribute('aria-selected', String(!hot));
    $('hotTab').tabIndex = hot ? 0 : -1;
    $('boardTab').tabIndex = hot ? -1 : 0;
    $('hotPanel').hidden = !hot;
    $('boardPanel').hidden = hot;
    if (ask) post({ type: 'bili-tab', tab });
  }
  function renderHot(m) {
    $('hotStatus').textContent = m.error || m.source || 'B站热搜';
    $('hotList').replaceChildren();
    for (const row of Array.isArray(m.items) ? m.items : []) {
      const li = document.createElement('li');
      const button = document.createElement('button');
      const rank = document.createElement('span'), name = document.createElement('span');
      button.type = 'button';
      button.className = 'hot-row';
      button.title = row.keyword || '';
      button.disabled = !row.keyword;
      rank.className = 'hot-rank';
      rank.textContent = String(m.items.indexOf(row) + 1).padStart(2, '0');
      name.className = 'hot-name';
      name.textContent = row.keyword || '';
      button.append(rank, name);
      if (row.tag) {
        const badge = document.createElement('span');
        badge.className = 'hot-tag' + (row.tag === '新' ? ' tag-new' : '');
        badge.textContent = row.tag;
        button.append(badge);
      }
      button.addEventListener('click', () => { if (row.keyword) post({ type: 'bili-open', url: 'https://search.bilibili.com/all?keyword=' + encodeURIComponent(row.keyword) }); });
      li.append(button);
      $('hotList').append(li);
    }
  }
  function renderBoard(m) {
    $('metrics').hidden = !m.metrics;
    $('metricPlay').textContent = m.metrics?.play || '—';
    $('metricFans').textContent = m.metrics?.fans || '—';
    $('metricReach').textContent = m.metrics?.reach || '—';
    $('boardStatus').textContent = m.status || (m.metrics ? 'CLI · 创作数据快照' : '本地快捷入口，不登录不抓取');
    $('footNote').textContent = tab === 'hot' ? '向下看大家正在聊什么' : (m.metrics ? '数据来自本机 bili CLI' : '创作中心 · 动态 · 通知');
  }
  function receive(m) {
    if (!m || typeof m !== 'object') return;
    switch (m.type) {
      case 'theme': theme(m.theme); break;
      case 'bili-busy': $('refreshData').disabled = !!m.busy; break;
      case 'bili-init':
        theme(m.theme);
        if (Number.isFinite(m.padding) && m.padding >= 0) root.style.setProperty('--pad', m.padding + 'px');
        if (Number.isFinite(m.radius) && m.radius > 0) { S.radius = m.radius; root.style.setProperty('--radius', m.radius + 'px'); }
        if (Number.isFinite(m.width) && m.width > 0) S.width = m.width;
        document.body.dataset.mode = 'frame';
        S.regionSig = '';
        fit(); region();
        if (m.hot) renderHot(m.hot);
        if (m.board) renderBoard(m.board);
        if (m.tab) switchTo(m.tab, false);
        if (typeof m.busy === 'boolean') $('refreshData').disabled = m.busy;
        break;
      case 'bili-hot': renderHot(m); break;
      case 'bili-board': renderBoard(m); break;
      case 'bili-tab': switchTo(m.tab, false); break;
      case 'bili-notice': $('footNote').textContent = m.text || ''; break;
    }
  }
  const tabs = [$('hotTab'), $('boardTab')];
  tabs.forEach((b, i) => {
    b.addEventListener('click', () => switchTo(i === 0 ? 'hot' : 'board', true));
    b.addEventListener('keydown', (ev) => {
      if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(ev.key)) return;
      ev.preventDefault(); ev.stopPropagation();
      const next = ev.key === 'Home' ? 0 : ev.key === 'End' ? 1 : 1 - i;
      switchTo(next === 0 ? 'hot' : 'board', true); tabs[next].focus();
    });
  });
  $('refreshData').addEventListener('click', () => post({ type: 'bili-refresh', tab }));
  document.querySelectorAll('.quick-links [data-url]').forEach((button) => button.addEventListener('click', () => post({ type: 'bili-open', url: button.dataset.url })));

  card.addEventListener('pointerdown', (ev) => {
    if (ev.button !== 0 || ev.target.closest('.rz,button,a')) return;
    S.drag = { pointer: ev.pointerId, x: ev.screenX, y: ev.screenY };
    card.classList.add('dragging'); card.setPointerCapture(ev.pointerId);
    post({ type: 'bili-drag-start' });
  });
  card.addEventListener('pointermove', (ev) => {
    if (!S.drag || S.drag.pointer !== ev.pointerId) return;
    const s = window.devicePixelRatio || 1;
    post({ type: 'bili-drag-move', dx: (ev.screenX - S.drag.x) * s, dy: (ev.screenY - S.drag.y) * s });
  });
  const endDrag = (ev) => {
    if (!S.drag || S.drag.pointer !== ev.pointerId) return;
    S.drag = null; card.classList.remove('dragging');
    try { card.releasePointerCapture(ev.pointerId); } catch (_) {}
    post({ type: 'bili-drag-end' });
  };
  card.addEventListener('pointerup', endDrag);
  card.addEventListener('pointercancel', endDrag);
  card.addEventListener('lostpointercapture', endDrag);
  card.addEventListener('dblclick', (ev) => { if (ev.target.closest('.title-zone') && !ev.target.closest('button,.rz')) post({ type: 'bili-reset' }); });

  for (const edge of ['n', 's', 'e', 'w', 'ne', 'nw', 'se', 'sw']) {
    const h = document.createElement('span');
    h.className = 'rz rz-' + edge; h.dataset.edge = edge;
    h.addEventListener('pointerdown', (ev) => {
      if (ev.button !== 0) return;
      ev.stopPropagation();
      S.resize = { pointer: ev.pointerId, edge, x: ev.screenX, y: ev.screenY };
      h.setPointerCapture(ev.pointerId); post({ type: 'bili-resize-start', edge });
    });
    h.addEventListener('pointermove', (ev) => {
      if (!S.resize || S.resize.pointer !== ev.pointerId) return;
      ev.stopPropagation(); const s = window.devicePixelRatio || 1;
      post({ type: 'bili-resize-move', dx: (ev.screenX - S.resize.x) * s, dy: (ev.screenY - S.resize.y) * s });
    });
    const done = (ev) => {
      if (!S.resize || S.resize.pointer !== ev.pointerId) return;
      S.resize = null;
      try { h.releasePointerCapture(ev.pointerId); } catch (_) {}
      post({ type: 'bili-resize-layout' }); S.regionSig = ''; region(); post({ type: 'bili-resize-end' });
    };
    h.addEventListener('pointerup', done);
    h.addEventListener('pointercancel', done);
    h.addEventListener('lostpointercapture', done);
    document.querySelector('.resize-handles').append(h);
  }
  if (WV) WV.addEventListener('message', (ev) => receive(ev.data));
  window.addEventListener('resize', () => { fit(); S.regionSig = ''; region(); });
  const layout = new ResizeObserver(() => { fit(); S.regionSig = ''; region(); });
  layout.observe(stage);
  fit(); region();
  post({ type: 'bili-ready', w: window.innerWidth, h: window.innerHeight, dpr: window.devicePixelRatio || 1 });
  window.addEventListener('error', (ev) => post({ type: 'bili-log', message: String(ev.message || 'resource error') }));
  window.addEventListener('unhandledrejection', (ev) => post({ type: 'bili-log', message: String(ev.reason) }));
})();
