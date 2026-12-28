'use strict';
(() => {
  const WV = window.chrome?.webview;
  const root = document.documentElement;
  const $ = (id) => document.getElementById(id);
  const stage = $('stage'), card = $('card'), input = $('todoInput'), list = $('todoList');
  const S = { pad: 8, radius: 26, region: '', ready: false, todos: [], total: 25, remaining: 25 * 60, deadline: 0, running: false, finished: false, custom: false, request: 0, flushTimer: 0, tickTimer: 0, batch: [], lastText: '' };
  const post = (message) => { try { WV?.postMessage(message); } catch (_) {} };
  function setTheme(theme) { root.dataset.theme = theme === 'blackgold' ? 'blackgold' : 'starlight'; }
  function region() { const w = card.clientWidth, h = card.clientHeight; const signature = `${card.offsetLeft},${card.offsetTop},${w},${h},${S.radius},${innerWidth},${innerHeight}`; if (!w || !h || signature === S.region) return; S.region = signature; post({ type: 'card-region', parts: [{ x: card.offsetLeft, y: card.offsetTop, w, h, r: S.radius }] }); }
  function validateTodo(todo) {
    if (!todo || !Number.isInteger(todo.id) || typeof todo.text !== 'string' || !todo.text.trim() || todo.text.length > 300) return null;
    return { id: todo.id, text: todo.text, done: todo.done === true };
  }
  function freshId() {
    for (const id of S.batch) S.request = Math.max(S.request, id + 1);
    return S.request++;
  }
  function flush() {
    clearTimeout(S.flushTimer); S.flushTimer = 0;
    if (!S.ready) return;
    const ops = S.batch.splice(0);
    for (const id of new Set(ops)) post({ type: 'todo-save', todo: S.todos.find(t => t.id === id) || null, id });
  }
  function record() {
    const done = S.todos.filter(t => t.done).length;
    $('todoCount').textContent = `${S.todos.length} 条灵感`;
    $('todoSummary').textContent = S.todos.length ? (done ? `${done} 完成 · ${S.todos.length - done} 待办` : `${S.todos.length} 件小事，慢慢来`) : '轻装上阵';
    $('clearDone').disabled = !done;
  }
  function change(id) {
    S.batch.push(id); clearTimeout(S.flushTimer); S.flushTimer = setTimeout(flush, 60);
  }
  function draw() {
    list.replaceChildren();
    for (const todo of S.todos) {
      const item = document.createElement('li'); item.className = 'todo' + (todo.done ? ' done' : ''); item.dataset.id = todo.id;
      const check = document.createElement('input'); check.type = 'checkbox'; check.checked = todo.done; check.setAttribute('aria-label', `完成：${todo.text}`);
      check.addEventListener('change', () => { const current = S.todos.find(t => t.id === todo.id); if (!current) return; current.done = check.checked; item.classList.toggle('done', current.done); record(); change(current.id); });
      const text = document.createElement('span'); text.className = 'todo-text'; text.textContent = todo.text;
      text.addEventListener('dblclick', (ev) => ev.stopPropagation());
      const del = document.createElement('button'); del.type = 'button'; del.className = 'delete'; del.textContent = '×'; del.title = '删除条目'; del.setAttribute('aria-label', `删除：${todo.text}`);
      del.addEventListener('click', () => { const i = S.todos.findIndex(t => t.id === todo.id); if (i < 0) return; S.todos.splice(i, 1); S.batch.push(todo.id); draw(); change(todo.id); });
      item.append(check, text, del); list.append(item);
    }
    $('emptyTodos').hidden = S.todos.length !== 0; record();
  }
  $('todoForm').addEventListener('submit', (ev) => {
    ev.preventDefault();
    if (!S.ready) return;
    const text = input.value.trim(); if (!text) { input.focus(); return; }
    const todo = { id: freshId(), text: text.slice(0, 300), done: false };
    S.todos.push(todo); input.value = ''; draw(); change(todo.id); list.scrollTop = list.scrollHeight; input.focus();
  });
  $('clearDone').addEventListener('click', () => {
    const removed = S.todos.filter(t => t.done); if (!removed.length) return;
    S.todos = S.todos.filter(t => !t.done); for (const t of removed) S.batch.push(t.id); draw(); flush();
  });
  function renderTimer() {
    const total = Math.max(0, S.remaining);
    const minutes = Math.floor(total / 60); $('timeText').textContent = `${minutes < 100 ? String(minutes).padStart(2, '0') : String(minutes)}:${String(total % 60).padStart(2, '0')}`;
    $('timeText').dateTime = `PT${total}S`;
    $('timerToggle').textContent = S.running ? '暂停' : S.finished ? '再来一次' : S.remaining < S.total ? '继续' : '开始';
    $('timerMode').textContent = S.finished ? '时间到 · 歇一会吧' : S.running ? '专注中' : S.remaining < S.total ? '已暂停' : '准备就绪';
    $('timerProgress').style.transform = `scaleX(${S.total > 0 ? Math.min(1, total / S.total) : 0})`;
    card.classList.toggle('timer-done', S.finished);
  }
  function syncTickLoop() {
    if (S.running && !S.tickTimer) S.tickTimer = setInterval(tick, 250);
    else if (!S.running && S.tickTimer) { clearInterval(S.tickTimer); S.tickTimer = 0; }
  }
  function tick() {
    if (!S.running) { syncTickLoop(); return; }
    const remain = Math.max(0, Math.ceil((S.deadline - Date.now()) / 1000));
    if (remain !== S.remaining) { S.remaining = remain; renderTimer(); }
    if (!remain) {
      S.running = false; S.deadline = 0; S.finished = true; syncTickLoop(); renderTimer(); post({ type: 'timer-finished' });
    }
  }
  function selectPreset(minutes) {
    if (!Number.isInteger(minutes) || minutes < 1 || minutes > 600) return;
    S.total = minutes; S.remaining = minutes * 60; S.running = false; S.deadline = 0; S.finished = false;
    $('customMinutes').hidden = !S.custom;
    document.querySelectorAll('.preset').forEach(b => { const on = S.custom ? b.dataset.minutes === '0' : Number(b.dataset.minutes) === minutes; b.classList.toggle('active', on); b.setAttribute('aria-pressed', String(on)); });
    renderTimer();
  }
  document.querySelectorAll('.preset').forEach(b => b.addEventListener('click', (ev) => {
    ev.stopPropagation(); const minutes = Number(b.dataset.minutes);
    if (minutes === 0) {
      S.custom = true; const custom = $('customMinutes'); custom.value = String(S.total); selectPreset(S.total); custom.focus(); custom.select();
    } else { S.custom = false; selectPreset(minutes); }
  }));
  $('customMinutes').addEventListener('change', () => {
    const custom = $('customMinutes'); const n = Number(custom.value); if (!Number.isInteger(n) || n < 1 || n > 600) { custom.value = String(S.total); return; }
    selectPreset(n);
  });
  $('customMinutes').addEventListener('keydown', (ev) => { if (ev.key === 'Enter') { ev.preventDefault(); ev.target.blur(); } });
  $('timerToggle').addEventListener('click', () => {
    if (S.finished) { S.finished = false; S.remaining = S.total; }
    if (S.running) S.remaining = Math.max(0, Math.ceil((S.deadline - Date.now()) / 1000));
    S.running = !S.running;
    if (S.running) { S.remaining = Math.max(1, S.remaining); S.deadline = Date.now() + S.remaining * 1000; }
    else { S.deadline = 0; }
    syncTickLoop();
    renderTimer();
  });
  $('timerReset').addEventListener('click', () => { S.running = false; S.finished = false; S.remaining = S.total; S.deadline = 0; syncTickLoop(); renderTimer(); });
  document.addEventListener('visibilitychange', tick);
  WV?.addEventListener('message', (ev) => {
    const msg = ev.data; if (!msg || typeof msg !== 'object') return;
    switch (msg.type) {
      case 'card-init':
        setTheme(msg.theme); S.pad = Math.max(0, Number.isFinite(msg.padding) ? msg.padding : 8); S.radius = Math.max(4, Number.isFinite(msg.radius) ? msg.radius : 26);
        root.style.setProperty('--pad', `${S.pad}px`); root.style.setProperty('--radius', `${S.radius}px`); $('stage').classList.toggle('is-hidden', Boolean(msg.hidden)); S.region = ''; region(); break;
      case 'theme': setTheme(msg.theme); break;
      case 'card-visible':
        $('stage').classList.toggle('is-hidden', !msg.visible);
        if (!msg.visible) post({ type: 'note-edit', text: input.value });
        tick(); break;
      case 'editor-focus': if (msg.ok) { if (msg.id === 'todoInput') input.focus(); else if (msg.id === 'customMinutes') { $('customMinutes').focus(); $('customMinutes').select(); } } break;
      case 'editor-blur':
        if (document.activeElement && document.activeElement !== document.body) document.activeElement.blur(); break;
      case 'notes':
        if (S.ready) break; S.ready = true;
        S.todos = []; const seen = new Set();
        for (const raw of Array.isArray(msg.todos) ? msg.todos : []) { const t = validateTodo(raw); if (!t || seen.has(t.id)) continue; seen.add(t.id); S.todos.push(t); S.request = Math.max(S.request, t.id + 1); }
        draw(); break;
      case 'notes-error': $('todoSummary').textContent = msg.message || '便签保存失败，请检查数据目录'; break;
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
  const endDrag = (ev) => {
    if (!S.drag || S.drag.pointer !== ev.pointerId) return;
    S.drag = null; card.classList.remove('dragging'); try { card.releasePointerCapture(ev.pointerId); } catch (_) {}
    post({ type: 'card-drag-end' });
  };
  document.addEventListener('pointerup', endDrag); document.addEventListener('pointercancel', endDrag); document.addEventListener('lostpointercapture', endDrag);
  renderTimer(); S.ready = true; region();
  post({ type: 'notes-ready', w: innerWidth, h: innerHeight, dpr: devicePixelRatio || 1 });
})();
