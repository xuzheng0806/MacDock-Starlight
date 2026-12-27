'use strict';
(() => {
  const WV = window.chrome?.webview;
  const root = document.documentElement;
  const $ = (id) => document.getElementById(id);
  const card = $('gameCard');
  const post = (msg) => { try { WV?.postMessage(msg); } catch (_) {} };

  const S = {
    theme: 'starlight',
    mode: 'off',
    accounts: [],
    games: [],
    events: [],
    calibratingId: null,
    calibratingMax: 200,
    drag: null,
    rz: null
  };

  function setTheme(t) {
    S.theme = t === 'blackgold' ? 'blackgold' : 'starlight';
    root.dataset.theme = S.theme;
  }

  function fitFont() {
    const w = card.clientWidth || 273;
    card.style.fontSize = Math.max(9.2, Math.min(w / 27.5, 15)).toFixed(2) + 'px';
  }

  function fmtRemain(sec) {
    if (sec <= 0) return '已回满';
    const m = Math.ceil(sec / 60);
    const h = Math.floor(m / 60);
    const rm = m % 60;
    return h > 0 ? `${h}h ${rm}m后满` : `${rm}m后满`;
  }

  function fmtCountdown(ms) {
    if (ms <= 0) return '即将刷新';
    const totalMin = Math.floor(ms / 60000);
    const days = Math.floor(totalMin / 1440);
    const hours = Math.floor((totalMin % 1440) / 60);
    const mins = totalMin % 60;
    if (days > 0) return `${days}天 ${hours}小时`;
    return `${hours}h ${mins}m`;
  }

  function updateCountdowns() {
    const now = new Date();
    // Next Monday 04:00
    const nextMon = new Date(now);
    const day = now.getDay(); // 0=Sun..6=Sat
    let diff = (1 - day + 7) % 7;
    nextMon.setDate(now.getDate() + diff);
    nextMon.setHours(4, 0, 0, 0);
    if (nextMon <= now) nextMon.setDate(nextMon.getDate() + 7);
    $('weeklyCountdown').textContent = fmtCountdown(nextMon - now);

    // Next 1st or 16th 04:00
    const y = now.getFullYear(), m = now.getMonth();
    const candidates = [
      new Date(y, m, 1, 4, 0, 0, 0),
      new Date(y, m, 16, 4, 0, 0, 0),
      new Date(y, m + 1, 1, 4, 0, 0, 0)
    ];
    const nextMonth = candidates.find(d => d > now) || candidates[2];
    $('monthlyCountdown').textContent = fmtCountdown(nextMonth - now);
  }

  function fmtEventRemain(endMs) {
    const ms = endMs - Date.now();
    if (ms <= 0) return { text: '已结束', cls: 'ev-urgent' };
    const totalMin = Math.floor(ms / 60000);
    const days = Math.floor(totalMin / 1440);
    const hours = Math.floor((totalMin % 1440) / 60);
    const mins = totalMin % 60;
    if (days === 0 && hours === 0) return { text: `${Math.max(1, mins)}分后结束`, cls: 'ev-urgent' };
    if (days === 0) return { text: `${hours}时${mins}分`, cls: 'ev-urgent' };
    if (days < 3) return { text: `${days}天${hours}时`, cls: 'ev-soon' };
    return { text: `${days}天${hours}时`, cls: 'ev-normal' };
  }

  function renderEvents() {
    const box = $('eventList');
    const cnt = $('eventCount');
    if (!box) return;
    box.replaceChildren();
    const list = S.events.filter(e => e.endMs > Date.now());
    if (cnt) cnt.textContent = list.length ? `${list.length} 项进行中` : '暂无活动';
    for (const ev of list) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'event-row';
      btn.title = `${ev.fullTitle}\n截止：${ev.endTime}（点击打开米游社原神）`;
      btn.addEventListener('click', () => post({ type: 'game-open-url', url: 'https://www.miyoushe.com/ys/' }));

      const name = document.createElement('span');
      name.className = 'event-name';
      name.textContent = (ev.isWish ? '★ ' : '◈ ') + ev.title;

      const badge = document.createElement('span');
      const r = fmtEventRemain(ev.endMs);
      badge.className = 'event-badge ' + r.cls;
      badge.textContent = r.text;

      btn.append(name, badge);
      box.append(btn);
    }
  }

  function computeLive(g) {
    const rec = Math.max(60, Number(g.recoverySec) || 480);
    const max = Math.max(1, Number(g.max) || 200);
    const baseCur = Math.max(0, Number(g.current) || 0);
    const synced = g.syncedUtc ? Date.parse(g.syncedUtc) : Date.now();
    const elapsedSec = Math.max(0, Math.floor((Date.now() - (Number.isFinite(synced) ? synced : Date.now())) / 1000));
    if (baseCur >= max) return { cur: max, max, remainSec: 0 };
    const gained = Math.floor(elapsedSec / rec);
    const cur = Math.min(max, baseCur + gained);
    let remainSec;
    if (g.autoSynced && Number(g.remainSec) > 0) {
      remainSec = Math.max(0, Number(g.remainSec) - elapsedSec);
    } else {
      remainSec = cur >= max ? 0 : Math.max(0, (max - cur) * rec - (elapsedSec % rec));
    }
    return { cur, max, remainSec };
  }

  function renderGames() {
    const list = $('gameList');
    const empty = $('emptyState');
    list.replaceChildren();
    const hasGames = S.games.length > 0;
    list.hidden = !hasGames;
    empty.hidden = hasGames;

    for (const g of S.games) {
      const live = computeLive(g);
      const item = document.createElement('div');
      item.className = 'resin-item';
      if (g.accent) item.style.setProperty('--bar-a', g.accent);

      const head = document.createElement('div');
      head.className = 'resin-heading';

      const mark = document.createElement('span');
      mark.className = 'game-mark';
      mark.textContent = g.mark || '✦';
      if (g.accent) mark.style.color = g.accent;

      const nameBtn = document.createElement('button');
      nameBtn.type = 'button';
      nameBtn.className = 'game-name-btn';
      nameBtn.textContent = g.name || '未命名游戏';
      nameBtn.title = g.openUrl ? `点击打开 ${g.name} 社区` : (g.nickname || g.name);
      nameBtn.addEventListener('click', () => {
        if (g.openUrl) post({ type: 'game-open-url', url: g.openUrl });
      });

      const state = document.createElement('span');
      state.className = 'resin-state';
      state.textContent = fmtRemain(live.remainSec);

      const valBtn = document.createElement('button');
      valBtn.type = 'button';
      valBtn.className = 'resin-value';
      valBtn.title = '点击手动校准当前体力';
      const strong = document.createElement('strong');
      strong.textContent = `${live.cur} / ${live.max}`;
      valBtn.append(strong);
      valBtn.addEventListener('click', () => openCalibrate(g, live.cur));

      head.append(mark, nameBtn, state, valBtn);

      if (!g.autoSynced) {
        const del = document.createElement('button');
        del.type = 'button';
        del.className = 'game-del';
        del.textContent = '×';
        del.title = '移除该游戏';
        del.addEventListener('click', () => post({ type: 'game-remove', id: g.id }));
        head.append(del);
      }

      const bar = document.createElement('div');
      bar.className = 'resin-bar';
      const fill = document.createElement('i');
      fill.style.transform = `scaleX(${Math.min(1, live.cur / live.max)})`;
      bar.append(fill);

      item.append(head, bar);

      if (g.extra || g.nickname) {
        const sub = document.createElement('div');
        sub.className = 'resin-sub';
        const ex = document.createElement('span');
        ex.className = 'resin-extra';
        ex.textContent = g.extra || g.nickname;
        sub.append(ex);
        item.append(sub);
      }

      const qRow = document.createElement('div');
      qRow.className = 'quick-deduct';
      for (const [label, delta] of [['-20', -20], ['-40', -40], ['-60', -60], ['清零', -9999]]) {
        const qb = document.createElement('button');
        qb.type = 'button';
        qb.className = 'qd-btn';
        qb.textContent = label;
        qb.title = delta < -999 ? '快速归零树脂' : `快速扣除 ${-delta} 点树脂`;
        qb.addEventListener('click', () => {
          const curNow = computeLive(g).cur;
          const nextVal = delta < -999 ? 0 : Math.max(0, curNow + delta);
          post({ type: 'game-calibrate-id', id: g.id, value: nextVal });
        });
        qRow.append(qb);
      }
      item.append(qRow);

      list.append(item);
    }
  }

  function renderAccounts() {
    const box = $('accountList');
    box.replaceChildren();
    for (const a of S.accounts) {
      const pill = document.createElement('div');
      pill.className = 'acc-pill';
      const label = document.createElement('span');
      label.textContent = `${a.platformName} · ${a.accountName}`;
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.textContent = '退出';
      btn.addEventListener('click', () => post({ type: 'game-logout', id: a.id }));
      pill.append(label, btn);
      box.append(pill);
    }
  }

  function openCalibrate(g, curVal) {
    S.calibratingId = g.id;
    S.calibratingMax = g.max || 200;
    $('calibrateTitle').textContent = `校准 ${g.name}`;
    $('calibrateHint').textContent = `输入当前体力（0 ~ ${S.calibratingMax}）`;
    const inp = $('calibrateInput');
    inp.min = '0'; inp.max = String(S.calibratingMax); inp.value = String(curVal);
    $('calibrateError').textContent = '';
    $('calibrateBackdrop').hidden = false;
    inp.focus(); inp.select();
  }

  $('calibrateCancel').addEventListener('click', () => { $('calibrateBackdrop').hidden = true; });
  $('calibrateForm').addEventListener('submit', (ev) => {
    ev.preventDefault();
    const v = parseInt($('calibrateInput').value, 10);
    if (!Number.isFinite(v) || v < 0 || v > S.calibratingMax) {
      $('calibrateError').textContent = `请输入 0 到 ${S.calibratingMax} 之间的整数`;
      return;
    }
    $('calibrateBackdrop').hidden = true;
    post({ type: 'game-calibrate-id', id: S.calibratingId, value: v });
  });

  function openAccountModal() {
    renderAccounts();
    $('accountBackdrop').hidden = false;
  }

  $('loginBtn').addEventListener('click', openAccountModal);
  $('accClose').addEventListener('click', () => { $('accountBackdrop').hidden = true; });
  $('syncBtn').addEventListener('click', () => post({ type: 'game-sync' }));

  document.querySelectorAll('.plat-btn').forEach((btn) => {
    btn.addEventListener('click', () => {
      const plat = btn.dataset.platform;
      if (plat === 'custom-form') { openAccountModal(); $('customName').focus(); return; }
      const embedded = btn.dataset.embedded === '1';
      if (embedded) $('accountBackdrop').hidden = true;
      post({ type: 'game-login', platform: plat, embedded });
    });
  });

  $('cookieBindForm')?.addEventListener('submit', (ev) => {
    ev.preventDefault();
    const cookie = ($('cookieInput')?.value || '').trim();
    if (!cookie) return;
    $('cookieInput').value = '';
    $('accountBackdrop').hidden = true;
    post({ type: 'game-bind-cookie', platform: 'miyoushe', cookie });
  });

  $('customGameForm').addEventListener('submit', (ev) => {
    ev.preventDefault();
    const name = $('customName').value.trim();
    if (!name) return;
    const max = parseInt($('customMax').value, 10) || 200;
    const rec = parseInt($('customRec').value, 10) || 6;
    const url = $('customUrl').value.trim();
    $('customName').value = '';
    $('customUrl').value = '';
    $('accountBackdrop').hidden = true;
    post({ type: 'game-add-custom', name, current: 0, max, recoveryMin: rec, url });
  });

  $('gameMode').addEventListener('click', () => {
    const next = S.mode !== 'on';
    S.mode = next ? 'on' : 'off';
    applyModeUi();
    post({ type: 'game-mode', enabled: next });
  });

  function applyModeUi() {
    const on = S.mode === 'on';
    $('gameMode').setAttribute('aria-checked', String(on));
    card.classList.toggle('is-gaming', on);
  }

  $('boostGame')?.addEventListener('click', () => post({ type: 'game-boost' }));

  // Drag title bar
  const titleZone = document.querySelector('.title-zone');
  titleZone.addEventListener('dblclick', (ev) => {
    if (ev.target.closest('button')) return;
    post({ type: 'game-reset' });
  });
  titleZone.addEventListener('pointerdown', (ev) => {
    if (ev.button !== 0 || ev.target.closest('button')) return;
    S.drag = { id: ev.pointerId, x: ev.screenX, y: ev.screenY };
    card.classList.add('dragging');
    try { titleZone.setPointerCapture(ev.pointerId); } catch (_) {}
    post({ type: 'game-drag-start' });
  });
  titleZone.addEventListener('pointermove', (ev) => {
    if (!S.drag || S.drag.id !== ev.pointerId) return;
    const dpr = devicePixelRatio || 1;
    post({ type: 'game-drag-move', dx: (ev.screenX - S.drag.x) * dpr, dy: (ev.screenY - S.drag.y) * dpr });
  });
  const endDrag = (ev) => {
    if (!S.drag || S.drag.id !== ev.pointerId) return;
    S.drag = null;
    card.classList.remove('dragging');
    try { titleZone.releasePointerCapture(ev.pointerId); } catch (_) {}
    post({ type: 'game-drag-end' });
  };
  titleZone.addEventListener('pointerup', endDrag);
  titleZone.addEventListener('pointercancel', endDrag);

  // Resize handles
  const rzHost = document.querySelector('.resize-handles');
  for (const edge of ['n', 's', 'e', 'w', 'nw', 'ne', 'sw', 'se']) {
    const h = document.createElement('div');
    h.className = `rz rz-${edge}`;
    h.dataset.edge = edge;
    h.addEventListener('pointerdown', (ev) => {
      if (ev.button !== 0) return;
      ev.stopPropagation();
      S.rz = { id: ev.pointerId, edge, x: ev.screenX, y: ev.screenY };
      try { h.setPointerCapture(ev.pointerId); } catch (_) {}
      post({ type: 'game-resize-start', edge });
    });
    h.addEventListener('pointermove', (ev) => {
      if (!S.rz || S.rz.id !== ev.pointerId) return;
      const dpr = devicePixelRatio || 1;
      post({ type: 'game-resize-move', dx: (ev.screenX - S.rz.x) * dpr, dy: (ev.screenY - S.rz.y) * dpr });
    });
    const endRz = (ev) => {
      if (!S.rz || S.rz.id !== ev.pointerId) return;
      S.rz = null;
      try { h.releasePointerCapture(ev.pointerId); } catch (_) {}
      post({ type: 'game-resize-end' });
    };
    h.addEventListener('pointerup', endRz);
    h.addEventListener('pointercancel', endRz);
    rzHost.append(h);
  }
  document.body.dataset.mode = 'frame';

  WV?.addEventListener('message', (ev) => {
    const msg = ev.data;
    if (!msg || typeof msg !== 'object') return;
    if (msg.type === 'theme') { setTheme(msg.theme); return; }
    if (msg.type === 'game-status' && typeof msg.text === 'string') {
      $('gameStatus').textContent = msg.text;
      return;
    }
    if (msg.type === 'game-init') {
      setTheme(msg.theme);
      if (Number.isFinite(msg.padding)) root.style.setProperty('--pad', `${msg.padding}px`);
      if (Number.isFinite(msg.radius)) root.style.setProperty('--radius', `${msg.radius}px`);
      const sv = msg.saved || {};
      S.mode = sv.mode === 'on' ? 'on' : 'off';
      S.accounts = Array.isArray(sv.accounts) ? sv.accounts : [];
      S.games = Array.isArray(sv.games) ? sv.games : [];
      S.events = Array.isArray(sv.events) ? sv.events : [];
      applyModeUi();
      fitFont();
      renderGames();
      renderEvents();
      renderAccounts();
      updateCountdowns();
    }
  });

  window.addEventListener('resize', fitFont);
  fitFont();
  updateCountdowns();
  setInterval(() => { updateCountdowns(); renderGames(); renderEvents(); }, 30000);
  post({ type: 'game-ready' });
})();
