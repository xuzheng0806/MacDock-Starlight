'use strict';

(() => {
  const WV = (window.chrome && window.chrome.webview) ? window.chrome.webview : null;
  const post = (m) => { if (WV) { try { WV.postMessage(m); } catch (_) {} } };

  const el = {
    grid: document.getElementById('grid'),
    search: document.getElementById('searchInput'),
    count: document.getElementById('countText'),
    close: document.getElementById('btnClose'),
  };

  let allApps = [];
  let filtered = [];

  function renderGrid() {
    const q = (el.search.value || '').trim().toLowerCase();
    filtered = q ? allApps.filter((a) => (a.name || '').toLowerCase().includes(q)) : allApps;
    el.count.textContent = q ? `${filtered.length} / ${allApps.length} 个应用` : `${allApps.length} 个应用`;
    el.grid.innerHTML = '';
    if (!filtered.length) {
      el.grid.innerHTML = '<div class="lp-empty">没找到匹配的应用</div>';
      return;
    }
    const frag = document.createDocumentFragment();
    for (const app of filtered) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'lp-item';
      btn.title = app.name || '';
      const box = document.createElement('div');
      box.className = 'lp-icon-box';
      if (app.icon) {
        const img = document.createElement('img');
        img.src = app.icon;
        img.alt = '';
        img.draggable = false;
        box.appendChild(img);
      } else {
        const fb = document.createElement('span');
        fb.className = 'lp-fallback';
        fb.textContent = (app.name || '?').slice(0, 1).toUpperCase();
        box.appendChild(fb);
      }
      const name = document.createElement('div');
      name.className = 'lp-name';
      name.textContent = app.name || '应用';
      btn.appendChild(box);
      btn.appendChild(name);
      btn.title = (app.name || '') + '（左键启动 · 右键固定到 Dock）';
      btn.addEventListener('click', () => post({ type: 'lp-launch', id: app.id }));
      btn.addEventListener('contextmenu', (ev) => {
        ev.preventDefault();
        ev.stopPropagation();
        post({ type: 'lp-pin', name: app.name || '' });
        btn.style.outline = '1.5px solid var(--accent)';
        setTimeout(() => { btn.style.outline = ''; }, 600);
      });
      frag.appendChild(btn);
    }
    el.grid.appendChild(frag);
  }

  el.search.addEventListener('input', renderGrid);
  el.search.addEventListener('keydown', (ev) => {
    if (ev.key === 'Escape') {
      ev.preventDefault();
      post({ type: 'lp-close' });
    } else if (ev.key === 'Enter' && filtered.length > 0) {
      ev.preventDefault();
      post({ type: 'lp-launch', id: filtered[0].id });
    }
  });
  document.addEventListener('keydown', (ev) => {
    if (ev.key === 'Escape') {
      ev.preventDefault();
      post({ type: 'lp-close' });
    }
  });
  el.close.addEventListener('click', () => post({ type: 'lp-close' }));

  if (WV) {
    WV.addEventListener('message', (ev) => {
      const msg = ev.data;
      if (!msg || typeof msg !== 'object') return;
      if (msg.type === 'init') {
        if (msg.theme) document.documentElement.setAttribute('data-theme', msg.theme === 'blackgold' ? 'blackgold' : 'gemini');
        allApps = Array.isArray(msg.apps) ? msg.apps : [];
        renderGrid();
      } else if (msg.type === 'theme') {
        document.documentElement.setAttribute('data-theme', msg.theme === 'blackgold' ? 'blackgold' : 'gemini');
      } else if (msg.type === 'open') {
        el.search.value = '';
        renderGrid();
        el.grid.scrollTop = 0;
        setTimeout(() => { try { el.search.focus(); } catch (_) {} }, 30);
      }
    });
  }

  post({ type: 'lp-ready' });
})();
