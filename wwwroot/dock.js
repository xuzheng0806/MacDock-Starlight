'use strict';

/*
 * MacDock Phase 1 前端
 * - 弹簧鱼眼缩放：每个图标一个独立的弹簧（目标 scale 由光标到图标的距离决定）
 * - 液态玻璃 Dock：胶囊宽度随图标实际占位平滑变化
 * - SetWindowRgn 跟随轮廓：每帧把「胶囊 + 放大伸出的图标」作为圆角矩形并集告知宿主
 * - 运行星点、点击波纹、启动弹跳
 */
(() => {
  const WV = (window.chrome && window.chrome.webview) ? window.chrome.webview : null;
  const post = (message) => {
    if (!WV) return;
    try { WV.postMessage(message); } catch (_) { /* ignore */ }
  };

  const BASE = Object.freeze({
    gap: 8,
    padX: 14,
    padY: 9,
    sysTrayW: 152,
    bottom: 14,
    radius: 30,
    maxBoost: 0.32,
    hoverRadius: 2.3,
    liftFactor: 0.15,
    springK: 230,
    springDamp: 21,
  });

  const el = {
    stage: document.getElementById('stage'),
    dock: document.getElementById('dock'),
    icons: document.getElementById('icons'),
    ripples: document.getElementById('dockRipples'),
    toast: document.getElementById('toast'),
  };

  const S = {
    apps: [],
    slots: [],
    n: 0,
    I: 64,
    preferredSize: 64,
    theme: 'gemini',
    startButton: true,
    startSlot: null,
    launchpadSlot: null,
    dynamicSlots: [],
    dynamicSig: '',
    vw: window.innerWidth,
    vh: window.innerHeight,
    dpr: window.devicePixelRatio || 1,
    pointerInside: false,
    mx: -9999,
    my: -9999,
    rafId: 0,
    lastT: 0,
    perfEnabled: false,
    debug: false,
    perf: { frames: [], start: 0, prev: 0 },
    regionSends: 0,
    regionSig: '',
    layoutKey: '',
    dockBox: null,
    dockRect: null,
    toastTimer: 0,
    lastHudAt: 0,
  };

  // ------------------------------------------------------------------ build

  function build(msg) {
    S.apps = Array.isArray(msg.apps) ? msg.apps : [];
    S.n = S.apps.length;
    S.preferredSize = Number(msg.iconSize) > 0 ? Number(msg.iconSize) : 64;
    S.perfEnabled = !!msg.perf;
    S.debug = !!msg.debug;
    S.startButton = msg.startButton !== false;
    if (msg.theme) S.theme = msg.theme;

    el.icons.textContent = '';
    el.ripples.textContent = '';
    S.slots = [];
    S.startSlot = null;
    S.launchpadSlot = null;
    S.dynamicSlots = [];
    S.dynamicSig = '';
    S.regionSig = '';
    S.layoutKey = '';
    S.dockBox = null;
    S.perf = { frames: [], start: 0, prev: 0 };

    // 开始按钮（固定在最左侧，星芒）
    if (S.startButton) {
      S.startSlot = makeSlot({
        id: 0, name: '开始菜单', isStart: true,
      }, 'start');
    }

    // 启动台按钮（紧邻开始菜单，打开全部桌面快捷方式抽屉）
    S.launchpadSlot = makeSlot({
      id: -1, name: '启动台 · 全部应用', isLaunchpad: true,
    }, 'launchpad');

    for (let i = 0; i < S.n; i++) {
      makeSlot(S.apps[i], false);
    }

    recomputeBase();
    startLoop();

    if (S.debug) {
      post({ type: 'log', message: `ui build apps=${S.n} I=${S.I} start=${S.startButton} vw=${S.vw} vh=${S.vh} dpr=${S.dpr}` });
    }
  }

  function makeSlot(app, specialKind) {
    const isStart = specialKind === 'start' || specialKind === true;
    const isLaunchpad = specialKind === 'launchpad';
    const isDynamic = specialKind === 'dynamic';
    const isSpecial = isStart || isLaunchpad;
    const slot = document.createElement('div');
    slot.className = 'slot' + (isSpecial ? ' start-slot' : '') + (isDynamic ? ' dynamic-slot running' : '');
    slot.dataset.id = String(app.id);

    const fish = document.createElement('div');
    fish.className = 'fish';

    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'icon-btn';
    btn.setAttribute('aria-label', app.name || '应用');
    btn.title = app.name || '';

    const bounce = document.createElement('span');
    bounce.className = 'bounce';

    const plate = document.createElement('span');
    plate.className = 'plate';

    if (isStart) {
      plate.classList.add('start-plate');
      const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
      svg.setAttribute('viewBox', '0 0 24 24');
      svg.setAttribute('class', 'start-glyph');
      svg.setAttribute('aria-hidden', 'true');
      const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
      path.setAttribute('d', 'M12 1.6l2.6 7.3 7.8.3-6.1 4.9 2.2 7.5L12 17l-6.5 4.6 2.2-7.5L1.6 9.2l7.8-.3z');
      svg.appendChild(path);
      plate.appendChild(svg);
    } else if (isLaunchpad) {
      plate.classList.add('start-plate');
      const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
      svg.setAttribute('viewBox', '0 0 24 24');
      svg.setAttribute('class', 'start-glyph');
      svg.setAttribute('aria-hidden', 'true');
      const coords = [[3,3],[10,3],[17,3],[3,10],[10,10],[17,10],[3,17],[10,17],[17,17]];
      for (const [rx, ry] of coords) {
        const r = document.createElementNS('http://www.w3.org/2000/svg', 'rect');
        r.setAttribute('x', String(rx));
        r.setAttribute('y', String(ry));
        r.setAttribute('width', '4.2');
        r.setAttribute('height', '4.2');
        r.setAttribute('rx', '1.2');
        svg.appendChild(r);
      }
      plate.appendChild(svg);
    } else if (app.icon) {
      const img = document.createElement('img');
      img.className = 'app-icon';
      img.alt = '';
      img.draggable = false;
      img.decoding = 'async';
      img.src = app.icon;
      plate.appendChild(img);
    } else {
      const fb = document.createElement('span');
      fb.className = 'fallback';
      fb.textContent = (app.name || '?').trim().slice(0, 1).toUpperCase();
      plate.appendChild(fb);
    }

    const gloss = document.createElement('span');
    gloss.className = 'gloss';
    plate.appendChild(gloss);

    bounce.appendChild(plate);
    btn.appendChild(bounce);
    fish.appendChild(btn);

    const star = document.createElement('span');
    star.className = 'star';

    slot.appendChild(fish);
    slot.appendChild(star);

    btn.addEventListener('click', (ev) => onIconClick(app, slot, ev, specialKind));
    btn.addEventListener('contextmenu', (ev) => {
      if (isSpecial) return;
      ev.preventDefault();
      ev.stopPropagation();
      post({
        type: 'app-context',
        id: app.id || 0,
        name: app.name || '',
        exe: app.exe || '',
        path: app.path || '',
        isDynamic: !!isDynamic,
      });
    });

    el.icons.appendChild(slot);

    const rec = {
      id: app.id,
      name: app.name,
      isStart: !!isStart,
      el: slot,
      fish,
      s: 0.72,      // 启动时从 0.72 弹到 1，给一点入场生气
      v: 0,
      target: 1,
      baseX: 0,
      lastSx: Infinity,
      lastLift: Infinity,
      lastScale: -1,
      dockSideLeft: 0,
      dockSideTop: 0,
    };
    if (!isSpecial && !isDynamic) S.slots.push(rec);
    else if (isDynamic) S.dynamicSlots.push(rec);
    return rec;
  }

  // 窗口是“紧凑窗口”：只包住胶囊 + 鱼眼放大余量（宿主按图标数/尺寸算好，见 DockForm.ComputeWindowRect）。
  // 因此页面里胶囊始终水平居中，底部贴着窗口底边；屏幕上的位置由宿主窗口位置决定。
  function recomputeBase() {
    S.vw = window.innerWidth;
    S.vh = window.innerHeight;
    S.dpr = window.devicePixelRatio || 1;
    const n = S.n;
    if (!n) return;

    // 宿主已按屏幕宽度收缩过图标（DockForm.FitIconSize），窗口是紧凑窗口，
    // 前端不再拿窗口宽度兜底收缩（那会把 64 压成 60）。
    S.I = S.preferredSize;
    document.documentElement.style.setProperty('--icon', S.I + 'px');

    const all = allSlots();
    const W0 = all.length * S.I + (all.length - 1) * BASE.gap + 2 * BASE.padX + BASE.sysTrayW;
    const left0 = (S.vw - W0) / 2;
    // 静止时胶囊底部固定在窗口底边上方 BASE.bottom（与宿主 Layout 一致），顶部由滑块与底座组成
    for (let i = 0; i < all.length; i++) {
      const cx = left0 + BASE.padX + S.I / 2 + i * (S.I + BASE.gap);
      all[i].baseX = cx;
      all[i].el.style.width = S.I + 'px';
      all[i].el.style.height = S.I + 'px';
      all[i].el.style.top = BASE.padY + 'px';
      all[i].lastSx = Infinity;
      all[i].lastLift = Infinity;
      all[i].lastScale = -1;
    }
  }

  // 所有可见槽位：开始按钮（若有）在最前，其后是应用。
  function allSlots() {
    const head = [];
    if (S.startSlot) head.push(S.startSlot);
    if (S.launchpadSlot) head.push(S.launchpadSlot);
    return head.concat(S.slots, S.dynamicSlots);
  }

  // ------------------------------------------------------------------ physics loop

  function startLoop() {
    if (S.rafId) return;
    S.lastT = performance.now();
    S.rafId = requestAnimationFrame(frame);
  }

  function frame(now) {
    S.rafId = 0;

    let dt = (now - S.lastT) / 1000;
    S.lastT = now;
    if (!(dt > 0)) dt = 1 / 60;
    if (dt > 0.05) dt = 0.05;

    // 1) 目标缩放：光标 x 到图标基准中心的距离 → smoothstep
    const R = S.I * BASE.hoverRadius;
    const slotsAll = allSlots();
    for (let i = 0; i < slotsAll.length; i++) {
      const slot = slotsAll[i];
      let target = 1;
      if (S.pointerInside) {
        const dx = Math.abs(S.mx - slot.baseX);
        let t = 1 - dx / R;
        if (t > 0) {
          t = Math.min(1, t);
          t = t * t * (3 - 2 * t);
          target = 1 + BASE.maxBoost * t;
        }
      }
      slot.target = target;
    }

    // 2) 弹簧积分（半隐式欧拉；大帧拆两步保持稳定）
    const steps = dt > 0.025 ? 2 : 1;
    const h = dt / steps;
    for (let k = 0; k < steps; k++) {
      for (let i = 0; i < slotsAll.length; i++) {
        const slot = slotsAll[i];
        const a = BASE.springK * (slot.target - slot.s) - BASE.springDamp * slot.v;
        slot.v += a * h;
        slot.s += slot.v * h;
      }
    }
    for (let i = 0; i < slotsAll.length; i++) {
      const slot = slotsAll[i];
      if (Math.abs(slot.target - slot.s) < 0.0004 && Math.abs(slot.v) < 0.0008) {
        slot.s = slot.target;
        slot.v = 0;
      }
    }

    // 3) 视觉与窗口区域
    applyGeometry(now);

    // 4) 性能采样（仅 --perf）
    if (S.perfEnabled) perfTick(now);
    if (S.debug) hudTick(now);

    // 5) 是否继续下一帧
    let moving = false;
    for (const slot of slotsAll) {
      if (Math.abs(slot.v) > 0.0008 || Math.abs(slot.s - slot.target) > 0.0006) { moving = true; break; }
    }
    if (moving || (S.perfEnabled && S.pointerInside)) {
      S.rafId = requestAnimationFrame(frame);
      return;
    }

    if (S.perfEnabled) perfFlush(now);
    if (S.n) {
      const key = `${S.vw}x${S.vh}/${S.I}`;
      if (S.layoutKey !== key) {
        S.layoutKey = key;
        sendLayout();
      }
    }
  }

  function applyGeometry(now) {
    const slotsAll = allSlots();
    if (!slotsAll.length) return;
    const I = S.I;
    const count = slotsAll.length;

    let contentW = 0;
    for (const slot of slotsAll) contentW += I * slot.s;
    contentW += (count - 1) * BASE.gap;

    const W = contentW + 2 * BASE.padX + BASE.sysTrayW;
    const H = I + 2 * BASE.padY;
    const dockLeft = (S.vw - W) / 2;
    const dockTop = S.vh - BASE.bottom - H;
    S.dockRect = { x: dockLeft, y: dockTop, w: W, h: H };

    const d = S.dockBox;
    if (!d || Math.abs(d.left - dockLeft) > 0.01 || Math.abs(d.top - dockTop) > 0.01
        || Math.abs(d.w - W) > 0.01 || Math.abs(d.h - H) > 0.01) {
      el.dock.style.left = dockLeft + 'px';
      el.dock.style.top = dockTop + 'px';
      el.dock.style.width = W + 'px';
      el.dock.style.height = H + 'px';
      S.dockBox = { left: dockLeft, top: dockTop, w: W, h: H };
    }

    let cursor = BASE.padX;
    for (let i = 0; i < count; i++) {
      const slot = slotsAll[i];
      const w = I * slot.s;
      const center = cursor + w / 2;
      cursor += w + BASE.gap;

      const lift = -(slot.s - 1) * I * BASE.liftFactor;
      const sx = center - I / 2;

      if (Math.abs(slot.lastSx - sx) > 0.02 || Math.abs(slot.lastLift - lift) > 0.02
          || Math.abs(slot.lastScale - slot.s) > 0.0005) {
        slot.el.style.transform = `translate3d(${sx.toFixed(2)}px,0,0)`;
        slot.fish.style.transform = `translate3d(0,${lift.toFixed(2)}px,0) scale(${slot.s.toFixed(4)})`;
        slot.lastSx = sx;
        slot.lastLift = lift;
        slot.lastScale = slot.s;
      }

      slot.dockSideLeft = center - w / 2;               // 相对 Dock 左边缘
      slot.dockSideTop = BASE.padY + I - w + lift;      // 相对 Dock 上边缘（图标视觉顶边）
    }

    sendRegion(dockLeft, dockTop, W, H);
  }

  function sendRegion(dockLeft, dockTop, W, H) {
    const m = 1.25;
    const parts = [{
      x: dockLeft - m,
      y: dockTop - m,
      w: W + 2 * m,
      h: H + 2 * m,
      r: BASE.radius + m,
    }];

    const I = S.I;
    for (const slot of S.slots) {
      const s = slot.s;
      if (s <= 1.002) continue;
      const w = I * s;
      const topRel = slot.dockSideTop;
      if (topRel >= -m) continue; // 还藏在胶囊里，不用额外加区域
      parts.push({
        x: dockLeft + slot.dockSideLeft - m,
        y: dockTop + topRel - m,
        w: w + 2 * m,
        h: w + 2 * m,
        r: I * 0.24 * s,
      });
    }

    // 量化到 0.5px 再比较，避免浮点抖动导致无意义消息
    let sig = '';
    for (const p of parts) {
      sig += [p.x, p.y, p.w, p.h, p.r].map((v) => Math.round(v * 2) / 2).join(',') + ';';
    }
    if (sig === S.regionSig) return;
    S.regionSig = sig;
    S.regionSends++;

    const quantized = parts.map((p) => ({
      x: Math.round(p.x * 2) / 2,
      y: Math.round(p.y * 2) / 2,
      w: Math.round(p.w * 2) / 2,
      h: Math.round(p.h * 2) / 2,
      r: Math.round(p.r * 2) / 2,
    }));
    post({ type: 'region', parts: quantized });
  }

  // ------------------------------------------------------------------ interaction

  function onStagePointerMove(ev) {
    S.pointerInside = true;
    S.mx = ev.clientX;
    S.my = ev.clientY;
    startLoop();
  }

  function pointerLeave() {
    if (!S.pointerInside) return;
    S.pointerInside = false;
    S.mx = -9999;
    S.my = -9999;
    startLoop();
  }

  function onIconClick(app, slotEl, ev, specialKind) {
    const isStart = specialKind === 'start' || specialKind === true;
    const isLaunchpad = specialKind === 'launchpad';
    const isDynamic = specialKind === 'dynamic';
    const bounce = slotEl.querySelector('.bounce');

    // 启动弹跳
    bounce.classList.remove('bounce-go');
    void bounce.offsetWidth; // 强制 reflow 以重启动画
    bounce.classList.add('bounce-go');
    bounce.addEventListener('animationend', () => bounce.classList.remove('bounce-go'), { once: true });

    // 图标级波纹
    const rip = document.createElement('span');
    rip.className = 'ripple';
    slotEl.appendChild(rip);
    rip.addEventListener('animationend', () => rip.remove(), { once: true });

    // 胶囊级液面波纹（以点击位置为圆心）
    const rect = el.dock.getBoundingClientRect();
    const ring = document.createElement('span');
    ring.className = 'dock-ripple';
    const clickX = (ev && typeof ev.clientX === 'number') ? ev.clientX : rect.left + rect.width / 2;
    ring.style.left = Math.max(6, Math.min(rect.width - 6, clickX - rect.left)) + 'px';
    el.ripples.appendChild(ring);
    ring.addEventListener('animationend', () => ring.remove(), { once: true });

    if (isStart) {
      post({ type: 'start' });
      startLoop();
      if (S.debug) post({ type: 'log', message: 'ui start clicked' });
      return;
    }

    if (isLaunchpad) {
      post({ type: 'launchpad' });
      startLoop();
      return;
    }

    if (isDynamic) {
      post({ type: 'dynamic-click', exe: app.exe || '' });
      startLoop();
      return;
    }

    // 运行星点不再乐观点亮：由宿主按真实窗口状态（runningState）推送
    post({ type: 'click', id: app.id });
    startLoop();

    if (S.debug) post({ type: 'log', message: `ui click id=${app.id} name=${app.name}` });
  }

  function applyRunning(list, dynamicApps) {
    const on = new Set((Array.isArray(list) ? list : []).map((r) => r && r.id));
    for (const slot of S.slots) {
      slot.el.classList.toggle('running', on.has(slot.id));
    }
    if (Array.isArray(dynamicApps)) {
      const sig = dynamicApps.map((d) => d.exe).join('|');
      if (sig !== S.dynamicSig) {
        S.dynamicSig = sig;
        for (const old of S.dynamicSlots) {
          try { old.el.remove(); } catch (_) {}
        }
        S.dynamicSlots = [];
        for (let i = 0; i < dynamicApps.length; i++) {
          const d = dynamicApps[i];
          const rec = makeSlot({
            id: -100 - i,
            name: d.name || d.exe,
            exe: d.exe,
            path: d.path || '',
            icon: d.icon || null,
          }, 'dynamic');
          if (i === 0) rec.el.classList.add('dynamic-first');
        }
        recomputeBase();
        startLoop();
      }
    }
  }

  function applyTheme(theme) {
    S.theme = theme === 'blackgold' ? 'blackgold' : 'gemini';
    document.documentElement.setAttribute('data-theme', (S.darkCard || !S.apps.length) ? 'blackgold' : S.theme);
  }

  function onLaunchResult(msg) {
    if (!msg || typeof msg !== 'object') return;
    const slot = S.slots.find((s) => s.id === msg.id);
    if (msg.ok) {
      // 星点由宿主 runningState 推送决定（不再乐观点亮）
      if (S.debug) post({ type: 'log', message: `ui launch ok id=${msg.id}` });
    } else {
      if (slot) slot.el.classList.remove('running');
      showToast(((slot && slot.name) || '应用') + ' 启动失败');
      post({ type: 'log', message: `ui launch failed id=${msg.id} error=${msg.error || ''}` });
    }
  }

  function showToast(text) {
    el.toast.textContent = text;
    el.toast.classList.add('show');
    clearTimeout(S.toastTimer);
    S.toastTimer = setTimeout(() => el.toast.classList.remove('show'), 2600);
  }

  // ------------------------------------------------------------------ perf sampling

  function perfTick(now) {
    const p = S.perf;
    if (!S.pointerInside) {
      if (p.start && p.frames.length > 8) perfFlush(now);
      else { p.frames = []; p.start = 0; }
      p.prev = now;
      return;
    }
    if (!p.start) {
      p.start = now;
      p.prev = now;
      p.frames = [];
      return;
    }
    const ms = now - p.prev;
    p.prev = now;
    if (ms > 0 && ms < 500) p.frames.push(ms);
    if (now - p.start >= 1800) perfFlush(now);
  }

  function perfFlush(now) {
    const p = S.perf;
    const frames = p.frames.filter((ms) => ms > 0 && ms < 500);
    if (frames.length >= 10) {
      const sorted = frames.slice().sort((a, b) => a - b);
      const avg = frames.reduce((a, b) => a + b, 0) / frames.length;
      const p95 = sorted[Math.min(sorted.length - 1, Math.floor(sorted.length * 0.95))];
      const max = sorted[sorted.length - 1];
      const over25 = frames.filter((ms) => ms > 25).length;
      post({
        type: 'perf',
        fps: +(1000 / avg).toFixed(1),
        frames: frames.length,
        avgMs: +avg.toFixed(2),
        p95Ms: +p95.toFixed(2),
        maxMs: +max.toFixed(2),
        over25ms: over25,
        sampleMs: Math.round(now - p.start),
        regionSends: S.regionSends,
        hovered: S.slots.filter((s) => s.s > 1.02).length,
      });
    }
    p.frames = [];
    p.start = S.pointerInside ? now : 0;
    p.prev = now;
  }

  function hudTick(now) {
    // debug 模式只往宿主日志里打轻量心跳，不额外扩大窗口区域
    if (now - S.lastHudAt < 2000) return;
    S.lastHudAt = now;
    post({
      type: 'log',
      message: `ui hud pointer=${S.pointerInside ? 1 : 0} regionSends=${S.regionSends} maxScale=${Math.max(...S.slots.map((s) => s.s)).toFixed(3)} dockW=${S.dockRect ? S.dockRect.w.toFixed(1) : '-'}`,
    });
  }

  function sendLayout() {
    if (!S.n) return;
    const all = allSlots();
    const restW = all.length * S.I + (all.length - 1) * BASE.gap + 2 * BASE.padX;
    const restH = S.I + 2 * BASE.padY;
    const left = (S.vw - restW) / 2;
    const top = S.vh - BASE.bottom - restH;
    const slots = S.slots.map((slot) => ({
      id: slot.id,
      name: slot.name,
      cx: slot.baseX,
      cy: top + BASE.padY + S.I / 2,
      hitX: slot.baseX,
      hitY: top + BASE.padY + S.I / 2,
      running: slot.el.classList.contains('running'),
    }));
    const start = S.startSlot ? {
      cx: S.startSlot.baseX,
      cy: top + BASE.padY + S.I / 2,
      hitX: S.startSlot.baseX,
      hitY: top + BASE.padY + S.I / 2,
    } : null;
    post({
      type: 'layout',
      dpr: S.dpr,
      vw: S.vw,
      vh: S.vh,
      iconSize: S.I,
      theme: S.theme,
      dock: { x: left, y: top, w: restW, h: restH },
      slots,
      start,
    });
  }

  // ------------------------------------------------------------------ events

  el.stage.addEventListener('pointermove', onStagePointerMove, { passive: true });
  el.stage.addEventListener('pointerdown', onStagePointerMove, { passive: true });
  document.documentElement.addEventListener('pointerleave', pointerLeave);
  document.addEventListener('mouseleave', pointerLeave);
  document.addEventListener('pointercancel', pointerLeave);

  el.stage.addEventListener('contextmenu', (ev) => {
    ev.preventDefault();
    post({ type: 'menu' });
  });

  let resizeTimer = 0;
  window.addEventListener('resize', () => {
    clearTimeout(resizeTimer);
    resizeTimer = setTimeout(() => {
      S.vw = window.innerWidth;
      S.vh = window.innerHeight;
      S.dpr = window.devicePixelRatio || 1;
      recomputeBase();
      S.dockBox = null;
      S.regionSig = '';
      S.layoutKey = '';
      post({ type: 'resize', w: S.vw, h: S.vh, dpr: S.dpr });
      startLoop();
    }, 80);
  });

  if (WV) {
    WV.addEventListener('message', (ev) => {
      const msg = ev.data;
      if (!msg || typeof msg !== 'object') return;
      switch (msg.type) {
        case 'init':
          build(msg);
          applyTheme(msg.theme || 'gemini');
          break;
        case 'theme':
          applyTheme(msg.theme);
          break;
        case 'notify-preview-ui':
          if (msg.dark && Array.isArray(msg.parts)) {
            const canvas = document.createElement('canvas');
            canvas.width = S.vw;
            canvas.height = S.vh;
            const ctx = canvas.getContext('2d');
            ctx.fillStyle = 'rgb(27,31,42)';
            ctx.fillRect(0, 0, canvas.width, canvas.height);
            let area = 0;
            for (const part of msg.parts) {
              ctx.fillStyle = part.color || 'rgb(32,38,53)';
              ctx.beginPath();
              ctx.roundRect(part.x * S.dpr, part.y * S.dpr, part.w * S.dpr, part.h * S.dpr, (part.r || 0) * S.dpr);
              ctx.fill();
              area += part.w * part.h;
            }
            const data = area > S.vw * S.vh * .82 ? canvas.toDataURL('image/png') : '';
            document.body.style.background = data ? `url("${data}") center / 100% 100% no-repeat` : '';
            return;
          }
          if (!msg.active) document.body.style.background = '';
          break;
        case 'runningState':
          applyRunning(msg.running, msg.dynamicApps);
          break;
        case 'launchResult':
        case 'activateResult':
          onLaunchResult(msg);
          break;
        case 'pointerOutside':
          pointerLeave();
          break;
        default:
          break;
      }
    });
  }

  // 右侧系统快捷控制区（系统托盘 / 快捷设置 / 显示桌面 / 时钟与通知中心）
  const btnTray = document.getElementById('btnTray');
  const btnQuick = document.getElementById('btnQuick');
  const btnDesktop = document.getElementById('btnDesktop');
  const btnTaskbarLock = document.getElementById('btnTaskbarLock');
  const tbLockIcon = document.getElementById('tbLockIcon');
  if (btnTray) btnTray.addEventListener('click', (ev) => { ev.stopPropagation(); post({ type: 'dock-sys', action: 'tray' }); });
  if (btnQuick) btnQuick.addEventListener('click', (ev) => { ev.stopPropagation(); post({ type: 'dock-sys', action: 'quick' }); });
  if (btnDesktop) btnDesktop.addEventListener('click', (ev) => { ev.stopPropagation(); post({ type: 'dock-sys', action: 'desktop' }); });
  if (btnTaskbarLock) btnTaskbarLock.addEventListener('click', (ev) => { ev.stopPropagation(); post({ type: 'dock-sys', action: 'taskbar-lock' }); });
  function setTaskbarLockUi(locked) {
    if (!btnTaskbarLock) return;
    btnTaskbarLock.classList.toggle('is-locked', !!locked);
    btnTaskbarLock.setAttribute('aria-pressed', String(!!locked));
    btnTaskbarLock.title = locked ? '解锁 Windows 任务栏（允许弹出）' : '隐藏 Windows 任务栏（不再弹出）';
    if (tbLockIcon) {
      tbLockIcon.innerHTML = locked
        ? '<rect x="3" y="11" width="18" height="10" rx="2"/><path d="M7 11V7a5 5 0 0 1 10 0v4"/>'
        : '<rect x="3" y="11" width="18" height="10" rx="2"/><path d="M7 11V7a5 5 0 0 1 9.9-1"/>';
    }
    if (typeof showToast === 'function') showToast(locked ? '原生任务栏已隐藏锁定' : '原生任务栏已解锁恢复');
  }
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', (ev) => {
      if (ev.data && ev.data.type === 'taskbar-lock-state') setTaskbarLockUi(!!ev.data.locked);
    });
  }

  post({
    type: 'ready',
    w: window.innerWidth,
    h: window.innerHeight,
    dpr: window.devicePixelRatio || 1,
    iconSize: 64, // 宿主 READY 时还没收到 init，先用默认；build() 后以 init.iconSize 为准
  });
})();
