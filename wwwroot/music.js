'use strict';

/*
 * MacDock 竖版音乐卡片前端
 * - 显示：大专辑封面 + 歌名/歌手 + LRC 实时滚动歌词 + 进度条 + 上一首/播放暂停/下一首
 * - 待机态（未开网易云/无会话）：黑胶唱片 + 网易云音乐，点击封面/播放按钮打开网易云
 * - 拖动：pointerdown 非按钮处拖动，持久化到 data\music-pos.json；双击重置位置
 */
(() => {
  const WV = (window.chrome && window.chrome.webview) ? window.chrome.webview : null;
  const post = (m) => { if (WV) { try { WV.postMessage(m); } catch (_) {} } };

  const el = {
    music: document.getElementById('music'),
    musicBg: document.getElementById('musicBg'),
    musicBgImg: document.getElementById('musicBgImg'),
    cover: document.getElementById('cover'),
    coverArt: document.getElementById('coverArt'),
    coverImg: document.getElementById('coverImg'),
    coverBadge: document.getElementById('coverBadge'),
    title: document.getElementById('title'),
    artist: document.getElementById('artist'),
    lyricBox: document.getElementById('lyricBox'),
    lyricTrack: document.getElementById('lyricTrack'),
    progressFill: document.getElementById('progressFill'),
    posText: document.getElementById('posText'),
    durText: document.getElementById('durText'),
    btnPrev: document.getElementById('btnPrev'),
    btnPlay: document.getElementById('btnPlay'),
    btnNext: document.getElementById('btnNext'),
    icPlay: document.getElementById('icPlay'),
    icPause: document.getElementById('icPause'),
    btnSearch: document.getElementById('btnSearch'),
    searchOverlay: document.getElementById('searchOverlay'),
    searchInput: document.getElementById('searchInput'),
    btnSearchClose: document.getElementById('btnSearchClose'),
    searchResults: document.getElementById('searchResults'),
  };

  const S = {
    theme: 'gemini',
    media: null,
    coverKey: '',
    songKey: '',
    lyrics: [],
    activeIdx: -1,
    width: 272,
    height: 416,
    pad: 8,
    darkObserver: false,
    drag: null,
  };

  function fmtTime(ms) {
    if (!(ms > 0)) return '0:00';
    const total = Math.floor(ms / 1000);
    const m = Math.floor(total / 60);
    const s = total % 60;
    return m + ':' + (s < 10 ? '0' : '') + s;
  }

  function renderLyricsPlaceholder(text) {
    S.activeIdx = -1;
    el.lyricTrack.style.transform = 'translateY(0px)';
    el.lyricTrack.innerHTML = `<div class="lyric-line active">${text}</div>`;
  }

  function renderLyricsList(lines) {
    S.lyrics = Array.isArray(lines) ? lines : [];
    S.activeIdx = -1;
    if (!S.lyrics.length) {
      renderLyricsPlaceholder('暂无滚动歌词 · 纯享旋律');
      return;
    }
    el.lyricTrack.innerHTML = '';
    for (let i = 0; i < S.lyrics.length; i++) {
      const div = document.createElement('div');
      div.className = 'lyric-line';
      div.textContent = S.lyrics[i].text;
      div.title = '点击对齐到此句歌词';
      const targetMs = S.lyrics[i].timeMs;
      div.addEventListener('click', (ev) => {
        ev.stopPropagation();
        if (S.media && S.media.hasSession) {
          S.media.positionMs = targetMs;
          syncLyricPosition(targetMs);
          post({ type: 'music-seek', positionMs: targetMs });
        }
      });
      el.lyricTrack.appendChild(div);
    }
    syncLyricPosition(S.media ? (S.media.positionMs || 0) : 0);
  }

  function syncLyricPosition(posMs) {
    if (!S.lyrics.length) return;
    let idx = 0;
    for (let i = 0; i < S.lyrics.length; i++) {
      if (S.lyrics[i].timeMs <= posMs + 180) idx = i;
      else break;
    }
    if (idx === S.activeIdx) return;
    const prev = el.lyricTrack.children[S.activeIdx];
    if (prev) prev.classList.remove('active');
    const cur = el.lyricTrack.children[idx];
    if (cur) {
      cur.classList.add('active');
      const offset = cur.offsetTop - (el.lyricBox.clientHeight / 2 - cur.clientHeight / 2);
      el.lyricTrack.style.transform = `translateY(${-Math.max(0, offset)}px)`;
    }
    S.activeIdx = idx;
  }

  function render() {
    const m = S.media;
    const on = !!(m && m.hasSession);
    el.music.classList.toggle('playing', on && !!m.isPlaying);
    el.music.classList.toggle('standby', !on);

    if (!on) {
      if (S.coverKey !== 'standby') {
        S.coverKey = 'standby';
        S.songKey = '';
        S.lyrics = [];
        el.coverImg.style.display = 'none';
        el.coverArt.style.display = '';
        el.coverBadge.style.display = 'none';
        el.musicBg.classList.remove('visible');
        el.music.classList.remove('has-bg');
        renderLyricsPlaceholder('点开网易云音乐 · 自动同步歌词');
      }
      el.title.textContent = '网易云音乐';
      el.artist.textContent = '点击封面或播放键打开';
      el.progressFill.style.width = '0%';
      el.posText.textContent = '0:00';
      el.durText.textContent = '0:00';
      el.icPlay.style.display = '';
      el.icPause.style.display = 'none';
      return;
    }

    const coverKey = (m.artwork ? 'art:' : 'noart:') + (m.title || '') + '|' + (m.artist || '');
    if (S.coverKey !== coverKey) {
      S.coverKey = coverKey;
      if (m.artwork) {
        const hiArt = m.artwork.replace('?param=360y360', '?param=640y640');
        el.coverImg.src = m.artwork;
        el.coverImg.style.display = '';
        el.coverArt.style.display = 'none';
        el.coverBadge.style.display = '';
        el.musicBgImg.style.transform = 'scale(1)';
        el.musicBgImg.crossOrigin = 'anonymous';
        el.musicBgImg.onload = () => {
          try {
            const w = 64, h = 64;
            const c = document.createElement('canvas');
            c.width = w; c.height = h;
            const ctx = c.getContext('2d');
            ctx.drawImage(el.musicBgImg, 0, 0, w, h);
            const data = ctx.getImageData(0, 0, w, h).data;
            const isBlackRow = (y) => {
              let sum = 0;
              for (let x = 4; x < w - 4; x += 2) {
                const i = (y * w + x) * 4;
                sum += data[i] + data[i + 1] + data[i + 2];
              }
              return (sum / ((w - 8) / 2)) < 28;
            };
            let top = 0, bot = h - 1;
            while (top < h / 3 && isBlackRow(top)) top++;
            while (bot > h * 2 / 3 && isBlackRow(bot)) bot--;
            const barRatio = Math.max(top / h, (h - 1 - bot) / h);
            if (barRatio > 0.05) {
              const zoom = Math.min(2.2, 1 / Math.max(0.45, 1 - 2 * barRatio));
              el.musicBgImg.style.transform = `scale(${zoom.toFixed(3)})`;
            }
          } catch (_) {}
        };
        el.musicBgImg.src = hiArt;
        el.musicBg.classList.add('visible');
        el.music.classList.add('has-bg');
      } else {
        el.coverImg.style.display = 'none';
        el.coverArt.style.display = '';
        el.coverBadge.style.display = 'none';
        el.musicBg.classList.remove('visible');
        el.music.classList.remove('has-bg');
      }
    }

    const songKey = (m.title || '') + '|' + (m.artist || '');
    if (S.songKey !== songKey) {
      S.songKey = songKey;
      S.lyrics = [];
      renderLyricsPlaceholder('正在匹配歌词…');
    }

    el.title.textContent = m.title || '未知曲目';
    el.artist.textContent = [m.artist, m.album].filter(Boolean).join(' · ') || '网易云音乐';
    const pos = Math.max(0, m.positionMs || 0);
    const dur = Math.max(0, m.durationMs || 0);
    el.progressFill.style.width = dur > 0 ? Math.min(100, (pos / dur) * 100) + '%' : '0%';
    el.posText.textContent = fmtTime(pos);
    el.durText.textContent = fmtTime(dur);
    el.icPlay.style.display = m.isPlaying ? 'none' : '';
    el.icPause.style.display = m.isPlaying ? '' : 'none';
    syncLyricPosition(pos);
  }

  function setTheme(theme) {
    S.theme = theme === 'blackgold' ? 'blackgold' : 'gemini';
    document.documentElement.setAttribute('data-theme', S.theme);
  }

  function sendRegion() {
    const w = Math.max(100, window.innerWidth - 2 * S.pad);
    const h = Math.max(100, window.innerHeight - 2 * S.pad);
    post({ type: 'music-region', parts: [{ x: S.pad, y: S.pad, w, h, r: 26 }] });
  }

  // ---- search overlay ----
  function setSearchOpen(open) {
    el.searchOverlay.classList.toggle('open', open);
    el.searchOverlay.setAttribute('aria-hidden', open ? 'false' : 'true');
    post({ type: 'music-search-mode', enabled: open });
    if (open) {
      setTimeout(() => { try { el.searchInput.focus(); el.searchInput.select(); } catch (_) {} }, 30);
    }
  }

  let searchTimer = 0;
  function doSearch() {
    const q = (el.searchInput.value || '').trim();
    if (!q) {
      el.searchResults.innerHTML = '<div class="search-tip">输入关键词后回车搜索网易云</div>';
      return;
    }
    el.searchResults.innerHTML = '<div class="search-tip">搜索中…</div>';
    post({ type: 'music-search', query: q });
  }

  el.btnSearch.addEventListener('click', (ev) => {
    ev.stopPropagation();
    setSearchOpen(!el.searchOverlay.classList.contains('open'));
  });
  el.btnSearchClose.addEventListener('click', (ev) => {
    ev.stopPropagation();
    setSearchOpen(false);
  });
  el.searchInput.addEventListener('keydown', (ev) => {
    if (ev.key === 'Enter') { ev.preventDefault(); clearTimeout(searchTimer); doSearch(); }
    else if (ev.key === 'Escape') { ev.preventDefault(); setSearchOpen(false); }
  });
  el.searchInput.addEventListener('input', () => {
    clearTimeout(searchTimer);
    searchTimer = setTimeout(doSearch, 420);
  });

  function renderSearchResults(items) {
    if (!Array.isArray(items) || !items.length) {
      el.searchResults.innerHTML = '<div class="search-tip">没找到相关歌曲</div>';
      return;
    }
    el.searchResults.innerHTML = '';
    for (const item of items) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'search-item';
      const dur = item.durationMs > 0 ? ' · ' + fmtTime(item.durationMs) : '';
      btn.innerHTML = `<span class="search-item-title"></span><span class="search-item-sub"></span>`;
      btn.querySelector('.search-item-title').textContent = item.title || '未知歌曲';
      btn.querySelector('.search-item-sub').textContent = (item.artist || '未知歌手') + dur;
      btn.addEventListener('click', (ev) => {
        ev.stopPropagation();
        post({ type: 'music-play-song', id: item.songId, title: item.title, artist: item.artist });
        setSearchOpen(false);
      });
      el.searchResults.appendChild(btn);
    }
  }

  // ---- controls ----
  const progressBar = document.querySelector('.progress-bar');
  if (progressBar) {
    progressBar.title = '点击进度条对齐当前歌词时间';
    progressBar.addEventListener('click', (ev) => {
      ev.stopPropagation();
      if (!S.media || !S.media.hasSession || !(S.media.durationMs > 0)) return;
      const rect = progressBar.getBoundingClientRect();
      const ratio = Math.max(0, Math.min(1, (ev.clientX - rect.left) / Math.max(1, rect.width)));
      const targetMs = ratio * S.media.durationMs;
      S.media.positionMs = targetMs;
      syncLyricPosition(targetMs);
      post({ type: 'music-seek', positionMs: targetMs });
    });
  }
  el.cover.addEventListener('click', (ev) => { ev.stopPropagation(); post({ type: 'music-open' }); });
  el.btnPrev.addEventListener('click', (ev) => { ev.stopPropagation(); post({ type: 'music-media', action: 'previous' }); });
  el.btnNext.addEventListener('click', (ev) => { ev.stopPropagation(); post({ type: 'music-media', action: 'next' }); });
  el.btnPlay.addEventListener('click', (ev) => {
    ev.stopPropagation();
    if (!S.media || !S.media.hasSession) post({ type: 'music-open' });
    else post({ type: 'music-media', action: 'playpause' });
  });

  // ---- drag ----
  el.music.addEventListener('pointerdown', (ev) => {
    if (ev.button !== 0) return;
    if (ev.target.closest('button') || ev.target.closest('#cover') || ev.target.closest('.rz') || ev.target.closest('#searchOverlay') || ev.target.closest('.progress-bar') || ev.target.closest('.lyric-line')) return;
    S.drag = { x: ev.screenX, y: ev.screenY };
    el.music.classList.add('dragging');
    el.music.setPointerCapture(ev.pointerId);
    post({ type: 'music-drag-start' });
  });

  // ---- resize (edges & corners) ----
  let resizeState = null;
  document.querySelectorAll('.rz').forEach((handle) => {
    handle.addEventListener('pointerdown', (ev) => {
      if (ev.button !== 0) return;
      ev.stopPropagation();
      resizeState = { edge: handle.dataset.edge || 'se', x: ev.screenX, y: ev.screenY, el: handle };
      handle.setPointerCapture(ev.pointerId);
      post({ type: 'music-resize-start', edge: resizeState.edge });
    });
    handle.addEventListener('pointermove', (ev) => {
      if (!resizeState) return;
      ev.stopPropagation();
      const dpr = window.devicePixelRatio || 1;
      post({
        type: 'music-resize-move',
        dx: (ev.screenX - resizeState.x) * dpr,
        dy: (ev.screenY - resizeState.y) * dpr,
      });
    });
    const endResize = (ev) => {
      if (!resizeState) return;
      ev.stopPropagation();
      try { handle.releasePointerCapture(ev.pointerId); } catch (_) {}
      resizeState = null;
      sendRegion();
      post({ type: 'music-resize-end' });
    };
    handle.addEventListener('pointerup', endResize);
    handle.addEventListener('pointercancel', endResize);
  });

  window.addEventListener('resize', () => {
    sendRegion();
    if (S.activeIdx >= 0) {
      const cur = el.lyricTrack.children[S.activeIdx];
      if (cur) {
        const offset = cur.offsetTop - (el.lyricBox.clientHeight / 2 - cur.clientHeight / 2);
        el.lyricTrack.style.transform = `translateY(${-Math.max(0, offset)}px)`;
      }
    }
  });

  el.music.addEventListener('pointermove', (ev) => {
    if (!S.drag) return;
    const dx = ev.screenX - S.drag.x;
    const dy = ev.screenY - S.drag.y;
    const dpr = window.devicePixelRatio || 1;
    post({ type: 'music-drag-move', dx: dx * dpr, dy: dy * dpr });
  });

  function endDrag(ev) {
    if (!S.drag) return;
    S.drag = null;
    el.music.classList.remove('dragging');
    try { el.music.releasePointerCapture(ev.pointerId); } catch (_) {}
    post({ type: 'music-drag-end' });
  }

  el.music.addEventListener('pointerup', endDrag);
  el.music.addEventListener('pointercancel', endDrag);
  el.music.addEventListener('dblclick', (ev) => {
    if (ev.target.closest('button') || ev.target.closest('#cover')) return;
    post({ type: 'music-reset' });
  });

  // ---- host messages ----
  if (WV) {
    WV.addEventListener('message', (ev) => {
      const msg = ev.data;
      if (!msg || typeof msg !== 'object') return;
      switch (msg.type) {
        case 'music-init':
          if (msg.theme) setTheme(msg.theme);
          if (msg.width) S.width = msg.width;
          if (msg.collapsedHeight) S.height = msg.collapsedHeight;
          if (msg.padding) S.pad = msg.padding;
          sendRegion();
          break;
        case 'state':
          if (msg.theme) setTheme(msg.theme);
          S.media = msg.media || null;
          render();
          break;
        case 'lyrics':
          if (!S.songKey || msg.songKey === S.songKey || msg.altKey === S.songKey) renderLyricsList(msg.lines);
          break;
        case 'searchResults':
          renderSearchResults(msg.items);
          break;
        case 'theme':
          if (msg.theme) setTheme(msg.theme);
          break;
        case 'notify-preview-ui':
          S.darkObserver = !!msg.dark;
          setTheme(S.theme);
          break;
      }
    });
  }

  render();
  sendRegion();
  post({ type: 'music-ready', w: window.innerWidth, h: window.innerHeight, dpr: window.devicePixelRatio || 1 });
})();
