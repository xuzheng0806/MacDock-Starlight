'use strict';

/* MacDock 独立时间卡片：浏览器本地日期、农历、问候；绘制与几何消息均为本地，零后端轮询。 */
(() => {
  const WV = window.chrome && window.chrome.webview ? window.chrome.webview : null;
  const post = (message) => { if (WV) { try { WV.postMessage(message); } catch (_) {} } };
  const $ = (id) => document.getElementById(id);
  const stage = $('stage');
  const card = $('clockCard');
  const root = document.documentElement;
  const S = { pad: 8, radius: 26, cardW: 280, cardH: 156, drag: null, rz: null, frame: 0, lastSecond: -1, lastDate: '', regionSig: '', exitOffsetSec: null };
  const weekdays = ['星期日', '星期一', '星期二', '星期三', '星期四', '星期五', '星期六'];
  const lunarMonths = ['正月', '二月', '三月', '四月', '五月', '六月', '七月', '八月', '九月', '十月', '冬月', '腊月'];
  const lunarDays = [
    '', '初一', '初二', '初三', '初四', '初五', '初六', '初七', '初八', '初九', '初十',
    '十一', '十二', '十三', '十四', '十五', '十六', '十七', '十八', '十九', '二十',
    '廿一', '廿二', '廿三', '廿四', '廿五', '廿六', '廿七', '廿八', '廿九', '三十'
  ];
  const stems = ['甲', '乙', '丙', '丁', '戊', '己', '庚', '辛', '壬', '癸'];
  const branches = ['子', '丑', '寅', '卯', '辰', '巳', '午', '未', '申', '酉', '戌', '亥'];
  const zodiacs = ['鼠', '牛', '虎', '兔', '龙', '蛇', '马', '羊', '猴', '鸡', '狗', '猪'];
  let lunarFormat = null;
  let lunarYearFormat = null;

  const two = (n) => String(n).padStart(2, '0');
  function greetingFor(hour) {
    if (hour < 5) return '深夜好';
    if (hour < 11) return '早安';
    if (hour < 18) return '午安';
    return '晚上好';
  }

  function lunarFor(date) {
    try {
      lunarFormat = lunarFormat || new Intl.DateTimeFormat('zh-CN-u-ca-chinese', { month: 'numeric', day: 'numeric' });
      lunarYearFormat = lunarYearFormat || new Intl.DateTimeFormat('zh-CN-u-ca-chinese', { year: 'numeric' });
      const parts = Object.fromEntries(lunarFormat.formatToParts(date).map((item) => [item.type, item.value]));
      const part = parts.month && parts.day ? { value: parts.month + '月' + parts.day } : { value: lunarFormat.format(date) };
      let gz = '';
      try {
        const yParts = lunarYearFormat.formatToParts(date);
        const yn = yParts.find((p) => p.type === 'yearName')?.value || '';
        const ry = Number(yParts.find((p) => p.type === 'relatedYear')?.value || date.getFullYear());
        if (yn) {
          const idx = ((ry - 4) % 12 + 12) % 12;
          gz = yn + zodiacs[idx] + '年 ';
        } else if (ry) {
          gz = stems[((ry - 4) % 10 + 10) % 10] + branches[((ry - 4) % 12 + 12) % 12] + zodiacs[((ry - 4) % 12 + 12) % 12] + '年 ';
        }
      } catch (_) {}
      const match = /^(.*?)月(.*)$/.exec(part.value);
      if (match) {
        const month = /^\d+$/.exec(match[1]) ? lunarMonths[Number(match[1]) - 1] : (/^闰/.test(match[1]) ? '闰' + match[1].slice(1) : match[1] + '月');
        const day = /^\d+$/.exec(match[2]) ? lunarDays[Number(match[2])] : match[2];
        if (month && day) return gz + month + day;
      }
    } catch (_) {}
    return '农历 ' + date.getDate() + ' 日';
  }

  function fitType() {
    const cardW = Math.max(0, stage.clientWidth - S.pad * 2);
    const cardH = Math.max(0, stage.clientHeight - S.pad * 2);
    if (cardW < 2 || cardH < 2) return;
    S.cardW = cardW;
    S.cardH = cardH;
    // 时钟占内宽约 4.40em；日期、农历和问候共用同一 em，随窗宽高度一起缩放。
    const timeSize = Math.min(cardW / 4.40, (cardH - 2 * cardW * 0.06) / 3.24);
    const rootSize = Math.max(1, Math.min(timeSize, 58));
    root.style.fontSize = rootSize.toFixed(2) + 'px';
    card.style.fontSize = '';
    $('secondProgress').style.fontSize = rootSize.toFixed(2) + 'px';
  }

  function sendRegion() {
    const w = card.clientWidth, h = card.clientHeight;
    const q = (n) => Math.round(n * 100) / 100;
    const x = card.offsetLeft, y = card.offsetTop;
    const sig = `${x},${y},${w},${h},${S.radius},${window.innerWidth},${window.innerHeight}`;
    if (!w || !h || sig === S.regionSig) return;
    S.regionSig = sig;
    post({ type: 'clock-region', parts: [{ x: q(x), y: q(y), w: q(w), h: q(h), r: S.radius }] });
  }

  function draw(now) {
    S.frame = 0;
    const d = new Date();
    const sec = d.getSeconds();
    if (sec !== S.lastSecond) {
      S.lastSecond = sec;
      const lunar = lunarFor(d);
      $('hourMinute').textContent = two(d.getHours()) + ':' + two(d.getMinutes());
      $('clockSeconds').textContent = ':' + two(sec);
      $('greeting').textContent = greetingFor(d.getHours());
      $('lunar').textContent = lunar;
      $('clockTime').dateTime = `${d.getFullYear()}-${two(d.getMonth() + 1)}-${two(d.getDate())}T${two(d.getHours())}:${two(d.getMinutes())}:${two(sec)}`;
      $('clockTime').setAttribute('aria-label', `${d.getHours()} 时 ${d.getMinutes()} 分 ${sec} 秒，${lunar}`);
    }
    const date = `${d.getFullYear()}年${d.getMonth() + 1}月${d.getDate()}日 · ${weekdays[d.getDay()]}`;
    if (date !== S.lastDate) {
      S.lastDate = date;
      $('dateText').firstChild.nodeValue = date;
      $('dateText').dateTime = `${d.getFullYear()}-${two(d.getMonth() + 1)}-${two(d.getDate())}`;
    }
    const fraction = (sec + Math.min(999, d.getMilliseconds()) / 1000) / 60;
    $('secondProgress').style.transform = `scaleX(${fraction.toFixed(4)})`;
  }

  function tick() {
    draw();
  }

  card.addEventListener('pointerdown', (ev) => {
    if (ev.button !== 0 || ev.target.closest('.rz') || ev.target.closest('#weatherRow') || ev.target.closest('#exitRow')) return;
    S.drag = { x: ev.screenX, y: ev.screenY, pointer: ev.pointerId };
    card.classList.add('dragging');
    card.setPointerCapture(ev.pointerId);
    post({ type: 'clock-drag-start' });
  });
  card.addEventListener('pointermove', (ev) => {
    if (!S.drag || S.drag.pointer !== ev.pointerId) return;
    const dpr = window.devicePixelRatio || 1;
    post({ type: 'clock-drag-move', dx: (ev.screenX - S.drag.x) * dpr, dy: (ev.screenY - S.drag.y) * dpr });
  });
  const endDrag = (ev) => {
    if (!S.drag || S.drag.pointer !== ev.pointerId) return;
    S.drag = null;
    card.classList.remove('dragging');
    try { card.releasePointerCapture(ev.pointerId); } catch (_) {}
    post({ type: 'clock-drag-end' });
  };
  card.addEventListener('pointerup', endDrag);
  card.addEventListener('pointercancel', endDrag);
  card.addEventListener('lostpointercapture', endDrag);
  card.addEventListener('dblclick', (ev) => {
    if (ev.target.closest('.rz')) return;
    post({ type: 'clock-reset' });
  });

  document.querySelectorAll('.rz').forEach((handle) => {
    const finish = (ev) => {
      if (!S.rz || S.rz.pointer !== ev.pointerId) return;
      S.rz = null;
      try { handle.releasePointerCapture(ev.pointerId); } catch (_) {}
      post({ type: 'clock-resize-layout' });
      S.regionSig = '';
      sendRegion();
      post({ type: 'clock-resize-end' });
    };
    handle.addEventListener('pointerdown', (ev) => {
      if (ev.button !== 0) return;
      ev.stopPropagation();
      S.rz = { pointer: ev.pointerId, edge: handle.dataset.edge || 'se', x: ev.screenX, y: ev.screenY };
      handle.setPointerCapture(ev.pointerId);
      post({ type: 'clock-resize-start', edge: S.rz.edge });
    });
    handle.addEventListener('pointermove', (ev) => {
      if (!S.rz || S.rz.pointer !== ev.pointerId) return;
      ev.stopPropagation();
      const dpr = window.devicePixelRatio || 1;
      post({ type: 'clock-resize-move', dx: (ev.screenX - S.rz.x) * dpr, dy: (ev.screenY - S.rz.y) * dpr });
    });
    handle.addEventListener('pointerup', finish);
    handle.addEventListener('pointercancel', finish);
    handle.addEventListener('lostpointercapture', finish);
  });

  window.addEventListener('resize', () => {
    fitType();
    S.regionSig = '';
    sendRegion();
    draw(performance.now());
  });

  const weatherRow = $('weatherRow');
  if (weatherRow) {
    weatherRow.addEventListener('click', (ev) => {
      ev.stopPropagation();
      $('wDesc').textContent = '刷新中…';
      post({ type: 'clock-refresh-weather' });
    });
  }

  const exitRow = $('exitRow');
  if (exitRow) {
    exitRow.addEventListener('click', (ev) => {
      ev.stopPropagation();
      $('exitCity').textContent = '刷新节点…';
      post({ type: 'clock-refresh-exit' });
    });
  }

  function updateExitClock() {
    if (!Number.isFinite(S.exitOffsetSec)) return;
    const d = new Date(Date.now() + S.exitOffsetSec * 1000);
    const pad2 = (n) => String(n).padStart(2, '0');
    const nowLocal = new Date();
    const sameDay = d.getUTCDate() === nowLocal.getDate() && d.getUTCMonth() === nowLocal.getMonth();
    const dayTag = sameDay ? '' : `${d.getUTCMonth() + 1}/${d.getUTCDate()} `;
    $('exitTime').textContent = `${dayTag}${pad2(d.getUTCHours())}:${pad2(d.getUTCMinutes())}:${pad2(d.getUTCSeconds())}`;
  }

  if (WV) {
    WV.addEventListener('message', (ev) => {
      const msg = ev.data;
      if (!msg || typeof msg !== 'object') return;
      switch (msg.type) {
        case 'clock-init':
          if (msg.theme) root.setAttribute('data-theme', msg.theme === 'blackgold' ? 'blackgold' : 'gemini');
          if (Number.isFinite(msg.padding) && msg.padding >= 0) root.style.setProperty('--pad', msg.padding + 'px');
          if (Number.isFinite(msg.radius) && msg.radius > 0) {
            S.radius = msg.radius;
            root.style.setProperty('--radius', msg.radius + 'px');
          }
          S.regionSig = '';
          fitType();
          sendRegion();
          break;
        case 'clock-weather':
          $('wIcon').textContent = msg.icon || '⛅';
          $('wTemp').textContent = (Number.isFinite(msg.temp) ? msg.temp : '--') + '°';
          $('wDesc').textContent = msg.desc || '';
          $('wRange').textContent = (Number.isFinite(msg.lo) && Number.isFinite(msg.hi)) ? `${msg.lo}°~${msg.hi}°` : '';
          $('wCity').textContent = msg.city ? '· ' + msg.city : '';
          break;
        case 'clock-exit-tz':
          if (Number.isFinite(msg.offsetSec)) {
            S.exitOffsetSec = msg.offsetSec;
            const hrs = msg.offsetSec / 3600;
            const sign = hrs >= 0 ? '+' : '';
            $('exitCity').textContent = msg.city || msg.timezone || '外网出口';
            $('exitOffset').textContent = `UTC${sign}${Number.isInteger(hrs) ? hrs : hrs.toFixed(1)}`;
            updateExitClock();
          }
          break;
        case 'theme':
          root.setAttribute('data-theme', msg.theme === 'blackgold' ? 'blackgold' : 'gemini');
          break;
      }
    });
  }

  const layout = new ResizeObserver(() => {
    fitType();
    S.regionSig = '';
    sendRegion();
  });
  layout.observe(stage);
  layout.observe(card);
  if (typeof document.fonts !== 'undefined' && document.fonts.ready) {
    document.fonts.ready.then(() => {
      fitType();
      S.regionSig = '';
      sendRegion();
    }).catch(() => {});
  }
  window.addEventListener('error', (ev) => post({ type: 'clock-log', message: String(ev.message || 'resource error') }));
  window.addEventListener('unhandledrejection', (ev) => post({ type: 'clock-log', message: String(ev.reason) }));
  draw();
  updateExitClock();
  setInterval(() => { tick(); updateExitClock(); }, 1000);
  fitType();
  sendRegion();
  post({ type: 'clock-ready', w: window.innerWidth, h: window.innerHeight, dpr: window.devicePixelRatio || 1 });
})();
