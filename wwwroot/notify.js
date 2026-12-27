(() => {
  'use strict';
  const host = window.chrome.webview;
  const card = document.getElementById('card');
  const badge = document.getElementById('badge');
  const appName = document.getElementById('appName');
  const title = document.getElementById('title');
  const body = document.getElementById('body');
  const arrivedAt = document.getElementById('arrivedAt');
  const fill = document.getElementById('progressFill');
  const close = document.getElementById('close');
  const items = new Map();
  let currentId = 0;
  let entering = false;
  let leaving = false;
  let regionTick = 0;
  let phaseTick = 0;
  let progressTick = 0;
  let progressStart = performance.now();
  let remaining = 5000;
  let hovered = false;
  let hoveredAt = 0;
  let headlessHover = 0;

  window.__notifyDebug = { remaining: () => remaining, paused: () => hovered };

  const send = (payload) => host?.postMessage(payload);
  // 与 .notify 的 left/top、--w/--h 同步；WindowRgn 每帧跟随当前轮廓，绝不以整窗透明矩形留底色。
  function reportRegion() {
    const r = card.getBoundingClientRect();
    if (!r.width || !r.height) return;
    send({ type: 'notify-region', parts: [{ x: r.left, y: r.top, w: r.width, h: r.height, r: Math.min(r.height / 2, 34) }] });
  }
  function pulseRegion() {
    reportRegion();
    clearTimeout(regionTick);
    regionTick = setTimeout(reportRegion, 22);
  }
  function grow() {
    clearTimeout(entering);
    card.classList.remove('leave', 'open');
    card.classList.add('enter');
    entering = setTimeout(() => {
      card.classList.remove('enter');
      card.classList.add('open');
      pulseRegion();
      send({ type: 'notify-animation', active: false });
    }, 675);
  }
  function furl() {
    clearTimeout(entering);
    clearInterval(regionTick);
    regionTick = 0;
    leaving = true;
    card.classList.remove('enter', 'open');
    card.classList.add('leave');
    card.setAttribute('aria-hidden', 'true');
    send({ type: 'notify-animation', active: true });
    clearTimeout(phaseTick);
    phaseTick = setInterval(pulseRegion, 16);
    clearTimeout(entering);
    entering = setTimeout(() => {
      clearInterval(phaseTick);
      card.classList.remove('leave');
      leaving = false;
      send({ type: 'notify-animation', active: false });
      send({ type: 'notify-leave-end' });
    }, 378);
  }
  function stopProgress() {
    clearInterval(progressTick);
    progressTick = 0;
    if (hovered) remaining = Math.max(0, remaining - (performance.now() - hoveredAt));
    hovered = false;
  }
  function runProgress() {
    stopProgress();
    fill.style.transform = `scaleX(${remaining / 5000})`;
    progressStart = performance.now();
    progressTick = setInterval(() => {
      const left = Math.max(0, remaining - (performance.now() - progressStart));
      fill.style.transform = `scaleX(${left / 5000})`;
      if (left <= 0) {
        clearInterval(progressTick);
        progressTick = 0;
        if (!leaving) furl();
      }
    }, 32);
  }
  function pause() {
    if (hovered || headlessHover) return;
    hovered = true;
    hoveredAt = performance.now();
  }
  function resume() {
    headlessHover = 0;
    if (!hovered) return;
    hovered = false;
    remaining = Math.max(0, remaining - (performance.now() - hoveredAt));
    progressStart = performance.now();
  }
  function frame() {
    card.style.setProperty('--w', '380px');
    card.style.setProperty('--h', '95px');
    card.style.setProperty('--x', '0px');
    card.style.setProperty('--y', '0px');
    card.style.setProperty('--sy', '1');
    card.style.setProperty('--sx', '1');
    requestAnimationFrame(() => send({type:'notify-block-rect', x: card.offsetLeft, y: card.offsetTop, w: 380, h: 95}));
  }
  function fillCard(item) {
    badge.textContent = item.initial || '•';
    appName.textContent = item.app || '通知';
    title.textContent = item.title || item.app || '新通知';
    title.classList.toggle('only', !item.body);
    body.textContent = item.body || '';
    body.title = item.body || '';
    arrivedAt.textContent = item.time || '';
    if (window.chrome?.webview && item.body) {
      card.title = item.body;
    } else {
      card.removeAttribute('title');
    }
  }
  function present(id) {
    clearTimeout(phaseTick);
    clearTimeout(entering);
    clearInterval(progressTick);
    progressTick = 0;
    leaving = false;
    if (!id || !items.has(id)) {
      card.classList.remove('leave', 'open', 'enter');
      card.setAttribute('aria-hidden', 'true');
      frame();
      send({ type: 'notify-animation', active: false });
      return;
    }
    const next = items.get(id);
    const changed = next.id !== currentId;
    currentId = next.id;
    fillCard(next);
    card.setAttribute('aria-hidden', 'false');
    hovered = false;
    remaining = 5000;
    runProgress();
    if (!changed && card.classList.contains('open')) return;
    reportRegion();
    void card.offsetWidth;
    grow();
    send({ type: 'notify-animation', active: true });
    let ticks = 0;
    const start = performance.now();
    regionTick = setInterval(() => {
      reportRegion();
      if (++ticks > 48 || performance.now() - start > 760) clearInterval(regionTick);
    }, 16);
  }
  function collapsed() {
    frame();
    clearTimeout(entering);
    clearTimeout(phaseTick);
    clearInterval(regionTick);
    stopProgress();
    clearInterval(progressTick);
    progressTick = 0;
    leaving = false;
    card.classList.remove('leave', 'open', 'enter');
    card.setAttribute('aria-hidden', 'true');
    currentId = 0;
    send({ type: 'notify-animation', active: false });
  }
  function hide() {
    collapsed();
    remaining = 5000;
    hovered = false;
    items.clear();
  }
  host?.addEventListener('message', e => {
    let m = e.data;
    if (typeof m === 'string') { try { m = JSON.parse(m); } catch { return; } }
    if (!m || typeof m !== 'object') return;
    switch (m.type) {
      case 'notify-init':
        document.documentElement.dataset.theme = m.theme === 'blackgold' ? 'blackgold' : 'gemini';
        break;
      case 'notify-theme':
        document.documentElement.dataset.theme = m.theme === 'blackgold' ? 'blackgold' : 'gemini';
        break;
      case 'notify-add':
        items.set(m.id, m);
        break;
      case 'notify-show':
        remaining = 5000;
        present(m.id);
        break;
      case 'notify-tick':
        if (headlessHover) {
          remaining = Math.max(0, m.remainingMs);
          fill.style.transform = `scaleX(${remaining / 5000})`;
          break;
        }
        stopProgress();
        remaining = Math.max(0, m.remainingMs);
        fill.style.transform = `scaleX(${remaining / 5000})`;
        if (m.paused) {
          hovered = true;
          hoveredAt = performance.now();
        } else {
          progressStart = performance.now();
          progressTick = setInterval(() => {
            const left = Math.max(0, remaining - (performance.now() - progressStart));
            fill.style.transform = `scaleX(${left / 5000})`;
            if (left <= 0) { clearInterval(progressTick); progressTick = 0; }
          }, 32);
        }
        break;
      case 'notify-hide':
        hide();
        break;
      case 'notify-collect':
        clearTimeout(phaseTick);
        clearInterval(regionTick);
        stopProgress();
        clearInterval(progressTick);
        progressTick = 0;
        leaving = false;
        break;
      case 'notify-collapse':
        if (currentId) furl();
        break;
      case 'notify-clear':
      case 'notify-cleared':
        hide();
        break;
    }
  });
  card.addEventListener('pointerenter', e => {
    pause();
    reportRegion();
    send({ type: 'notify-enter', y: e.clientY });
    headlessHover = 0;
  });
  card.addEventListener('pointermove', e => {
    if (hovered) send({ type: 'notify-move', y: e.clientY });
  });
  card.addEventListener('pointerleave', () => {
    headlessHover = 0;
    resume();
    send({ type: 'notify-leave' });
    reportRegion();
  });
  card.addEventListener('click', e => {
    if (e.target.closest('#close')) return;
    send({ type: 'notify-animation', active: false });
    send({ type: 'notify-activate', id: currentId });
    hide();
  });
  close.addEventListener('click', e => {
    e.stopPropagation();
    send({ type: 'notify-animation', active: false });
    send({ type: 'notify-dismiss', id: currentId });
    clear();
  });
  card.addEventListener('keydown', e => {
    if (e.key === 'Escape') {
      e.preventDefault();
      close.click();
    } else if (e.key === 'Enter') {
      e.preventDefault();
      card.click();
    }
  });
  document.documentElement.addEventListener('animationstart', e => {
    if (e.target !== card || e.animationName !== 'islandSpring') return;
    card.classList.remove('open');
    card.classList.add('enter');
    if (!regionTick) regionTick = setInterval(reportRegion, 16);
  });
  document.documentElement.addEventListener('animationend', e => {
    if (e.target === card && e.animationName === 'islandSpring') {
      clearInterval(regionTick);
      regionTick = 0;
      card.classList.remove('enter');
      card.classList.add('open');
      reportRegion();
      send({ type: 'notify-animation', active: false });
    }
  });
  window.addEventListener('blur', () => {
    if (window.__namedSession) send({type:'notify-probe',what:'blur'});
  });
  card.addEventListener('focus', () => {
    if (card.classList.contains('open')) pause();
  });
  card.addEventListener('blur', () => {
    if (window.__namedSession) send({type:'notify-probe',what:'focus-out'});
  });
  card.addEventListener('contextmenu', e => e.preventDefault());
  card.addEventListener('dragstart', e => e.preventDefault());
  window.addEventListener('error', e => send({ type: 'notify-log', message: e.message }));
  hide();
  send({ type: 'notify-ready', dpr: window.devicePixelRatio, w: innerWidth, h: innerHeight });
})();
