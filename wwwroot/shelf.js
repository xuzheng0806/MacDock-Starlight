'use strict';
(() => {
  const WV = window.chrome?.webview;
  const root = document.documentElement;
  const $ = (id) => document.getElementById(id);
  const stage = $('stage'), card = $('card');
  const S = { pad: 8, radius: 26, region: '', ready: false, files: [], clips: [], request: 0, current: 'files', busy: false };
  const post = (message) => { try { WV?.postMessage(message); } catch (_) {} };
  function setTheme(theme) { root.dataset.theme = theme === 'blackgold' ? 'blackgold' : 'starlight'; }
  function region() { const w = card.clientWidth, h = card.clientHeight; const signature = `${card.offsetLeft},${card.offsetTop},${w},${h},${S.radius},${innerWidth},${innerHeight}`; if (!w || !h || signature === S.region) return; S.region = signature; post({ type: 'card-region', parts: [{ x: card.offsetLeft, y: card.offsetTop, w, h, r: S.radius }] }); }
  function toast(text) {
    const el = $('toast'); el.textContent = text; el.hidden = !text; el.classList.remove('show');
    if (!text) return;
    void el.offsetWidth; el.classList.add('show'); clearTimeout(S.toastTimer);
    S.toastTimer = setTimeout(() => { el.classList.remove('show'); S.toastTimer = setTimeout(() => { el.hidden = true; }, 160); }, 1400);
  }
  function fmtSize(bytes) {
    if (bytes < 1024) return `${bytes} B`;
    if (bytes < 1024 ** 2) return `${(bytes / 1024).toFixed(1)} KB`;
    return `${(bytes / 1024 ** 2).toFixed(bytes < 10 * 1024 ** 2 ? 1 : 0)} MB`;
  }
  function fileExt(name) {
    const ext = name.split('.').pop(); return name.includes('.') && ext && ext.length <= 8 ? ext : '文件';
  }
  function renderFiles() {
    const list = $('fileList'); list.replaceChildren();
    $('emptyFiles').hidden = S.files.length !== 0; $('fileCount').textContent = String(S.files.length);
    $('clearFiles').disabled = !S.files.length; $('addFiles').disabled = S.busy || !S.ready;
    for (const file of S.files) {
      const row = document.createElement('div'); row.className = 'file'; row.setAttribute('role', 'listitem');
      const ext = document.createElement('span'); ext.className = 'ext'; ext.textContent = fileExt(file.name); ext.title = file.ext ? `.${file.ext}` : file.name;
      const main = document.createElement('button'); main.type = 'button'; main.className = 'file-main'; main.title = `点击复制路径：${file.path}`;
      const info = document.createElement('span'); info.className = 'file-info';
      const name = document.createElement('span'); name.className = 'file-name'; name.textContent = file.name;
      const size = document.createElement('span'); size.className = 'file-size'; size.textContent = `${fmtSize(file.size)}${file.missing ? ' · 原文件已移走' : ''}`;
      info.append(name, size); main.append(ext, info);
      main.addEventListener('click', () => { post({ type: 'file-copy', id: file.id }); });
      const reveal = document.createElement('button'); reveal.type = 'button'; reveal.className = 'reveal'; reveal.textContent = '↗'; reveal.title = '打开文件所在位置'; reveal.setAttribute('aria-label', `定位：${file.name}`);
      reveal.addEventListener('click', () => post({ type: 'file-reveal', id: file.id }));
      const del = document.createElement('button'); del.type = 'button'; del.className = 'remove'; del.textContent = '×'; del.title = '从暂存架移除'; del.setAttribute('aria-label', `从暂存架移除：${file.name}`);
      del.addEventListener('click', () => post({ type: 'file-remove', id: file.id }));
      row.append(main, reveal, del); list.append(row);
    }
    const hint = S.files.some(f => f.missing) ? '点条目复制路径 · ↗ 定位 · 灰色条目原文件已移走' : '点条目复制路径 · 点 ↗ 定位文件';
    $('fileHint').textContent = hint; $('fileHint').title = hint;
  }
  function renderClips() {
    const list = $('clipList'); list.replaceChildren();
    $('emptyClips').hidden = S.clips.length !== 0; $('clipCount').textContent = String(S.clips.length);
    for (const clip of S.clips) {
      const btn = document.createElement('button'); btn.type = 'button'; btn.className = 'clip'; btn.title = '点击写回系统剪切板';
      if (clip.kind === 'image' && typeof clip.png === 'string' && /^data:image\/png;base64,[A-Za-z0-9+/=]+$/.test(clip.png)) {
        const img = document.createElement('img'); img.className = 'clip-image'; img.alt = '剪切板图片缩略图'; img.src = clip.png; btn.append(img);
        const kind = document.createElement('span'); kind.className = 'clip-kind'; kind.textContent = `${clip.width} × ${clip.height} 图片`; btn.append(kind);
      } else {
        const text = document.createElement('span'); text.className = 'clip-text'; text.textContent = (clip.text || '').slice(0, 320); btn.append(text);
        const kind = document.createElement('span'); kind.className = 'clip-kind'; kind.textContent = (clip.text || '').length > 320 ? '长文本' : '文字'; btn.append(kind);
      }
      btn.setAttribute('aria-label', clip.kind === 'image' ? '复制这条图片记录' : `复制文字：${(clip.text || '').replace(/\s+/g, ' ').slice(0, 70)}`);
      btn.addEventListener('click', () => post({ type: 'clip-copy', id: clip.id })); list.append(btn);
    }
  }
  function selectTab(tabId) {
    const files = tabId === 'files'; S.current = tabId;
    $('filesTab').classList.toggle('active', files); $('clipTab').classList.toggle('active', !files);
    $('filesTab').setAttribute('aria-selected', String(files)); $('clipTab').setAttribute('aria-selected', String(!files));
    $('filesTab').tabIndex = files ? 0 : -1; $('clipTab').tabIndex = files ? -1 : 0;
    $('filesPanel').hidden = !files; $('clipPanel').hidden = files; card.classList.remove('drag-over');
  }
  for (const id of ['filesTab', 'clipTab']) {
    $(id).addEventListener('click', () => selectTab(id === 'filesTab' ? 'files' : 'clip'));
    $(id).addEventListener('keydown', (ev) => { if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(ev.key)) return; ev.preventDefault(); const next = id === 'filesTab' ? 'clipTab' : 'filesTab'; selectTab(next === 'filesTab' ? 'files' : 'clip'); $(next).focus(); });
  }
  $('addFiles').addEventListener('click', () => { if (S.busy || !S.ready) return; S.busy = true; renderFiles(); post({ type: 'files-pick' }); });
  $('clearFiles').addEventListener('click', () => {
    if (!S.files.length) return;
    S.files = []; renderFiles(); post({ type: 'files-clear' });
    $('status').textContent = '已移出列表，原文件都在原位。'; toast('列表已清空');
  });
  const allowDrop = (ev) => {
    if (!S.ready || S.current !== 'files' || !Array.from(ev.dataTransfer?.types || []).includes('Files')) return;
    ev.preventDefault(); ev.stopPropagation(); ev.dataTransfer.dropEffect = 'copy'; card.classList.add('drag-over');
  };
  card.addEventListener('dragenter', allowDrop); card.addEventListener('dragover', allowDrop);
  card.addEventListener('dragleave', (ev) => { if (!card.contains(ev.relatedTarget)) card.classList.remove('drag-over'); });
  card.addEventListener('drop', (ev) => {
    if (S.current !== 'files' || !Array.from(ev.dataTransfer?.types || []).includes('Files')) return;
    ev.preventDefault(); ev.stopPropagation(); card.classList.remove('drag-over'); post({ type: 'files-pick' });
  });
  // WebView2's native AllowExternalDrop opens its own picker; strip the overlay when focus returns.
  window.addEventListener('focus', () => { setTimeout(() => card.classList.remove('drag-over'), 250); });
  document.addEventListener('visibilitychange', () => { if (document.visibilityState !== 'visible') card.classList.remove('drag-over'); });
  WV?.addEventListener('message', (ev) => {
    const msg = ev.data; if (!msg || typeof msg !== 'object') return;
    switch (msg.type) {
      case 'card-init':
        setTheme(msg.theme); S.pad = Math.max(0, Number.isFinite(msg.padding) ? msg.padding : 8); S.radius = Math.max(4, Number.isFinite(msg.radius) ? msg.radius : 26);
        root.style.setProperty('--pad', `${S.pad}px`); root.style.setProperty('--radius', `${S.radius}px`);
        $('stage').classList.toggle('is-hidden', Boolean(msg.hidden)); S.region = ''; region(); break;
      case 'theme': setTheme(msg.theme); break;
      case 'card-visible': $('stage').classList.toggle('is-hidden', !msg.visible); if (!msg.visible) card.classList.remove('drag-over'); break;
      case 'files':
        S.busy = Boolean(msg.busy); S.files = (Array.isArray(msg.files) ? msg.files : []).filter(f => f && Number.isInteger(f.id) && typeof f.path === 'string' && typeof f.name === 'string');
        for (const f of S.files) S.request = Math.max(S.request, f.id + 1);
        $('addFiles').textContent = S.busy ? '选择文件中…' : '＋ 添加文件'; renderFiles(); break;
      case 'clips':
        const fresh = new Set((Array.isArray(msg.clips) ? msg.clips : []).map(c => c && c.id));
        if (Array.isArray(msg.clips)) S.clips = msg.clips; else S.clips = S.clips.filter(c => !fresh.has(c.id));
        for (const c of S.clips) S.request = Math.max(S.request, c.id + 1); renderClips(); break;
      case 'feedback':
        $('status').textContent = msg.message || ''; $('status').title = msg.message || '';
        if (msg.toast) toast(msg.toast); break;
      case 'choice-cancelled': S.busy = false; renderFiles(); break;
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
  renderFiles(); renderClips(); S.ready = true; region();
  post({ type: 'shelf-ready', w: innerWidth, h: innerHeight, dpr: devicePixelRatio || 1 });
})();
