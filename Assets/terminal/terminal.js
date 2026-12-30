// 與主程式的溝通：postMessage 送出輸入／大小／複製貼上，主程式送來 output 寫進終端機
const post = m => window.chrome.webview.postMessage(m);
// 翻譯：中文原文查主程式給的語言檔，查不到就顯示中文
const T = s => (window.L10N && window.L10N[s]) || s;
document.getElementById('drop').textContent = T('放開以上傳到目前的資料夾');
document.getElementById('q').placeholder = T('搜尋');
document.getElementById('up').title = T('往上找（Enter）');
document.getElementById('down').title = T('往下找（Shift+Enter）');
document.getElementById('close').title = T('關閉（Esc）');

const DefaultFont = "'Cascadia Mono', Consolas, 'Microsoft JhengHei UI', monospace";
const term = new Terminal({
  fontFamily: DefaultFont,
  fontSize: 14,
  cursorBlink: true,
  scrollback: 5000,
  allowProposedApi: true, // 標出 error 等字用的 registerDecoration
  // Windows Terminal 預設配色（Campbell）
  theme: {
    background: '#0c0c0c', foreground: '#cccccc', cursor: '#ffffff', selectionBackground: '#ffffff40',
    black: '#0c0c0c', red: '#c50f1f', green: '#13a10e', yellow: '#c19c00',
    blue: '#0037da', magenta: '#881798', cyan: '#3a96dd', white: '#cccccc',
    brightBlack: '#767676', brightRed: '#e74856', brightGreen: '#16c60c', brightYellow: '#f9f1a5',
    brightBlue: '#3b78ff', brightMagenta: '#b4009e', brightCyan: '#61d6d6', brightWhite: '#f2f2f2'
  }
});
const fit = new FitAddon.FitAddon();
term.loadAddon(fit);
// 網址：Ctrl＋點一下用預設瀏覽器開啟（只接受 http／https，由主程式再檢查一次）
const termEl = document.getElementById('term');
term.loadAddon(new WebLinksAddon.WebLinksAddon(
  (e, uri) => { if (e.ctrlKey) post({ type: 'openUrl', url: uri }); },
  {
    hover: (e, text) => { termEl.title = T('Ctrl+按一下開啟：') + text; },
    leave: () => { termEl.title = ''; }
  }));  term.open(document.getElementById('term'));
// 主機狀態列開著時先留它的位置：登入時終端機就是最後的大小，之後不必再改（改大小會打擾剛啟動的 tmux、htop）
if (window.HOST_STATUS) document.body.classList.add('status');
fit.fit();

// 游標所在那一行到游標為止的文字（程式用來看指令執行完了沒有）
const cursorLine = () => { const b = term.buffer.active, l = b.getLine(b.baseY + b.cursorY); return l ? l.translateToString(false, 0, b.cursorX) : ''; };
term.onData(d => post({ type: 'input', data: d, line: d.includes('\r') ? cursorLine() : undefined }));
term.onResize(s => post({ type: 'resize', cols: s.cols, rows: s.rows }));
new ResizeObserver(() => fit.fit()).observe(document.body);

// 用滑鼠選好一段文字就通知程式：AI 面板開著時直接附進去（不會自動送出）
let selectionChanged = false;
term.onSelectionChange(() => { selectionChanged = true; });
document.addEventListener('mouseup', (e) => {
  if (e.button !== 0) return;
  setTimeout(() => { // 等終端機處理完這次放開
    if (selectionChanged && term.hasSelection()) post({ type: 'selected', data: term.getSelection() });
    selectionChanged = false;
  }, 0);
}, true);

// Ctrl+Shift+C 複製、Ctrl+Shift+V 貼上（剪貼簿由主程式存取）
term.attachCustomKeyEventHandler(e => {
  if (e.type !== 'keydown' || !e.ctrlKey) return true;
  // Ctrl+= 放大、Ctrl+- 縮小、Ctrl+0 還原字型（同 Windows Terminal）
  if (!e.shiftKey && !e.altKey) {
    if (e.code === 'Equal' || e.code === 'NumpadAdd') { setFontSize(term.options.fontSize + 1); return false; }
    if (e.code === 'Minus' || e.code === 'NumpadSubtract') { setFontSize(term.options.fontSize - 1); return false; }
    if (e.code === 'Digit0' || e.code === 'Numpad0') { setFontSize(DefaultFontSize); return false; }
  }
  if (!e.shiftKey) return true;
  if (e.code === 'KeyC') { const s = term.getSelection(); if (s) post({ type: 'copy', data: s }); return false; }
  if (e.code === 'KeyV') { e.preventDefault(); post({ type: 'paste' }); return false; } // preventDefault：瀏覽器不要再自己貼一次
  if (e.code === 'KeyF') { openSearch(); return false; }
  if (e.code === 'KeyA') { e.preventDefault(); post({ type: 'ai', data: term.getSelection() }); return false; } // 問 AI 選取的文字
  return true;
});
// 瀏覽器自己的貼上（Shift+Insert 等）也交給主程式：由它讀剪貼簿，多行時先確認，不讓終端機元件直接送出。搜尋框照常貼上。
document.addEventListener('paste', e => {
  if (e.target === document.getElementById('q')) return;
  e.preventDefault(); e.stopPropagation();
  post({ type: 'paste' });
}, true);
// 右鍵：由主程式決定跳出選單，或有選取就複製、沒有就貼上
document.addEventListener('contextmenu', e => {
  e.preventDefault();
  if (statusEl.contains(e.target)) return; // 狀態列上按右鍵不貼上
  post({ type: 'context', data: term.getSelection(), shift: e.shiftKey, x: e.clientX, y: e.clientY });
});
document.addEventListener('mousedown', () => post({ type: 'press' }), true); // 點終端機就收起右鍵選單

// 主機狀態列：items = [{ label, value, level, right }]，沒有資料就收起來
const statusEl = document.getElementById('status');
function showStatus(items) {
  const on = !!(items && items.length);
  statusItems = items || [];
  statusEl.replaceChildren(...statusItems.map(i => {
    const item = document.createElement('span'), value = document.createElement('span');
    if (i.right) item.className = 'right';
    if (i.kind) item.dataset.kind = i.kind;
    if (i.label) item.append(i.label + ' ');
    value.className = i.level || '';
    value.textContent = i.value;
    item.append(value);
    return item;
  }));
  if (on !== document.body.classList.contains('status')) { document.body.classList.toggle('status', on); fit.fit(); }
  // 細節開著的時候跟著更新；那一項不見了就收起來。另外查的那一段（程式排行、其他磁碟）也順便重查
  if (detailKind) { drawDetail(); if (detailKind) askMore(); }
}

// 滑鼠停在狀態列某一項上：浮出細節。內容都用 textContent 放進去（程式名稱、掛載點是遠端主機給的文字）
const detailEl = document.getElementById('detail');
let statusItems = [], detailKind = '', detailTimer = 0;
const detailMore = {}; // kind → 主程式另外查回來的 { rows, note }
function detailRow(r) {
  const row = document.createElement('div'), name = document.createElement('span'), value = document.createElement('span');
  row.className = 'row'; name.className = 'name'; name.textContent = r.label;
  if (r.sub) { const sub = document.createElement('span'); sub.className = 'sub'; sub.textContent = r.sub; name.append(sub); }
  value.className = r.level || ''; value.textContent = r.value;
  row.append(name, value);
  return row;
}
function detailText(cls, text) { const d = document.createElement('div'); d.className = cls; d.textContent = text; return d; }
function drawDetail() {
  const item = statusItems.find(i => i.kind === detailKind);
  const el = item && [...statusEl.children].find(s => s.dataset.kind === detailKind);
  if (!el || !item.rows || !item.rows.length) { hideDetail(); return; }
  el.classList.add('open');
  const parts = [detailText('title', item.title), ...item.rows.map(detailRow)];
  if (item.note) parts.push(detailText('note', item.note));
  if (item.more) {
    const more = detailMore[item.kind];
    parts.push(detailText('head', item.more));
    if (!more) parts.push(detailText('note', T('查詢中…')));
    else { parts.push(...(more.rows || []).map(detailRow)); if (more.note) parts.push(detailText('note', more.note)); }
  }
  detailEl.replaceChildren(...parts);
  detailEl.style.display = 'block';
  // 對齊那一項的左邊，超出右邊就往左靠
  const left = Math.min(el.getBoundingClientRect().left, document.documentElement.clientWidth - detailEl.offsetWidth - 6);
  detailEl.style.left = Math.max(6, left) + 'px';
}
function askMore() {
  const item = statusItems.find(i => i.kind === detailKind);
  if (item && item.more) post({ type: 'statusDetail', kind: detailKind });
}
function openDetail(kind) {
  if (kind === detailKind) return;
  hideDetail();
  detailKind = kind;
  delete detailMore[kind]; // 不拿上次停留時的舊排行來顯示
  drawDetail();
  if (detailKind) askMore();
}
function hideDetail() {
  clearTimeout(detailTimer);
  detailKind = '';
  detailEl.style.display = 'none';
  for (const s of statusEl.children) s.classList.remove('open');
}
statusEl.addEventListener('mousemove', e => {
  const el = e.target.closest ? e.target.closest('#status > span') : null, kind = el ? el.dataset.kind || '' : '';
  clearTimeout(detailTimer);
  if (!kind) { hideDetail(); return; }
  if (kind === detailKind) return;
  // 已經開著就直接換到另一項；還沒開就稍微停一下才開，滑鼠只是路過不會跳出來
  if (detailKind) openDetail(kind); else detailTimer = setTimeout(() => openDetail(kind), 250);
});
statusEl.addEventListener('mouseleave', hideDetail);

// 把檔案拖進終端機：上傳到 shell 目前的資料夾（檔案路徑要交給主程式，網頁本身讀不到）
const drop = document.getElementById('drop'), toast = document.getElementById('toast');
let dragDepth = 0, toastTimer = 0;
const hasFiles = e => e.dataTransfer && [...e.dataTransfer.types].includes('Files');
document.addEventListener('dragenter', e => { if (!hasFiles(e)) return; e.preventDefault(); dragDepth++; drop.style.display = 'flex'; }, true);
document.addEventListener('dragleave', e => { if (!hasFiles(e)) return; if (--dragDepth <= 0) { dragDepth = 0; drop.style.display = 'none'; } }, true);
document.addEventListener('dragover', e => { if (!hasFiles(e)) return; e.preventDefault(); e.dataTransfer.dropEffect = 'copy'; }, true);
document.addEventListener('drop', e => {
  if (!hasFiles(e)) return;
  e.preventDefault(); e.stopPropagation();
  dragDepth = 0; drop.style.display = 'none';
  const files = [...e.dataTransfer.files];
  if (files.length) window.chrome.webview.postMessageWithAdditionalObjects({ type: 'drop' }, files);
}, true);
function showToast(text, sticky) {
  clearTimeout(toastTimer);
  toast.textContent = text; toast.style.display = 'block';
  if (!sticky) toastTimer = setTimeout(() => { toast.style.display = 'none'; }, 5000);
}

// ── 外觀：字型大小與配色（每台伺服器分開記，主程式連線時送來）──────────
let DefaultFontSize = 14; // 設定裡的終端機字級
const themes = {
  campbell: term.options.theme,
  'one-half-dark': { background: '#282c34', foreground: '#dcdfe4', cursor: '#ffffff', selectionBackground: '#ffffff40',
    black: '#282c34', red: '#e06c75', green: '#98c379', yellow: '#e5c07b', blue: '#61afef', magenta: '#c678dd', cyan: '#56b6c2', white: '#dcdfe4',
    brightBlack: '#5a6374', brightRed: '#e06c75', brightGreen: '#98c379', brightYellow: '#e5c07b', brightBlue: '#61afef', brightMagenta: '#c678dd', brightCyan: '#56b6c2', brightWhite: '#dcdfe4' },
  'solarized-dark': { background: '#002b36', foreground: '#839496', cursor: '#ffffff', selectionBackground: '#ffffff40',
    black: '#002b36', red: '#dc322f', green: '#859900', yellow: '#b58900', blue: '#268bd2', magenta: '#d33682', cyan: '#2aa198', white: '#eee8d5',
    brightBlack: '#073642', brightRed: '#cb4b16', brightGreen: '#586e75', brightYellow: '#657b83', brightBlue: '#839496', brightMagenta: '#6c71c4', brightCyan: '#93a1a1', brightWhite: '#fdf6e3' },
  'tango-dark': { background: '#000000', foreground: '#d3d7cf', cursor: '#ffffff', selectionBackground: '#ffffff40',
    black: '#000000', red: '#cc0000', green: '#4e9a06', yellow: '#c4a000', blue: '#3465a4', magenta: '#75507b', cyan: '#06989a', white: '#d3d7cf',
    brightBlack: '#555753', brightRed: '#ef2929', brightGreen: '#8ae234', brightYellow: '#fce94f', brightBlue: '#729fcf', brightMagenta: '#ad7fa8', brightCyan: '#34e2e2', brightWhite: '#eeeeec' },
  dracula: { background: '#282a36', foreground: '#f8f8f2', cursor: '#f8f8f2', selectionBackground: '#ffffff40',
    black: '#21222c', red: '#ff5555', green: '#50fa7b', yellow: '#f1fa8c', blue: '#bd93f9', magenta: '#ff79c6', cyan: '#8be9fd', white: '#f8f8f2',
    brightBlack: '#6272a4', brightRed: '#ff6e6e', brightGreen: '#69ff94', brightYellow: '#ffffa5', brightBlue: '#d6acff', brightMagenta: '#ff92df', brightCyan: '#a4ffff', brightWhite: '#ffffff' }
};
// ── 標出 error、failed、warning 等字 ─────────────────────────
// 只改顯示的顏色，不動內容（複製、存檔、記錄都不受影響）；程式自己已經上色的字不改。
// 只處理看得見的那幾行：每次畫面有變就重新比對，少的補上、多的拿掉。
const Keywords = /(?<!\b(?:0|no) )\b(?:(errors?|fail(?:ed|ures?)?|fatal|critical|panic|exceptions?)|(warn(?:ings?)?))\b|(錯誤|失敗)|(警告)/gi;
let marks = [], marksOn = true, marksPending = false;
function clearMarks() { for (const m of marks) m.marker.dispose(); marks = []; } // 標記拿掉時，顏色跟著拿掉
function updateMarks() {
  marksPending = false;
  const wanted = new Map(), buf = term.buffer.active, t = term.options.theme;
  // Solarized 的亮紅、亮黃其實是橘色和灰色，改用一般的
  const [bad, warn] = t === themes['solarized-dark'] ? [t.red, t.yellow] : [t.brightRed, t.brightYellow];
  // 搜尋框開著時，看得見的符合文字都加底色（目前那一個另外用選取標示）
  const text = document.body.classList.contains('searching') ? q.value.toLowerCase() : '';
  const found = document.documentElement.classList.contains('light') ? '#ffd966' : '#6b5200';
  for (let y = buf.viewportY; (marksOn || text) && y < Math.min(buf.length, buf.viewportY + term.rows); y++) {
    const { s, cols } = lineText(y);
    for (const { x, len } of text ? lineMatches(y, text) : []) wanted.set([y, x, len, found].join(), { y, x, width: len, color: found, back: true });
    if (marksOn) for (const m of s.matchAll(Keywords)) {
      const line = buf.getLine(y), x = cols[m.index], last = cols[m.index + m[0].length - 1], width = last - x + line.getCell(last).getWidth();
      let plain = true;
      for (let c = x; c <= last && plain; c++) plain = line.getCell(c).isFgDefault() && !line.getCell(c).isInverse();
      if (plain) wanted.set([y, x, width, m[1] || m[3] ? bad : warn].join(), { y, x, width, color: m[1] || m[3] ? bad : warn });
    }
  }
  marks = marks.filter(m => {
    if (!m.marker.isDisposed && wanted.delete([m.marker.line, m.x, m.width, m.color].join())) return true;
    m.marker.dispose();
    return false;
  });
  for (const { y, x, width, color, back } of wanted.values()) {
    const marker = term.registerMarker(y - buf.baseY - buf.cursorY);
    if (!marker) continue;
    term.registerDecoration({ marker, x, width, [back ? 'backgroundColor' : 'foregroundColor']: color });
    marks.push({ marker, x, width, color });
  }
}
term.onRender(() => { if (!marksPending) { marksPending = true; requestAnimationFrame(updateMarks); } });
term.buffer.onBufferChange(clearMarks);

// 終端機以外的部分（底色、狀態列、搜尋框）跟著配色；淺色時程式輸出的字太淡的，自動加深到看得清楚
function paintPage(t) {
  const [r, g, b] = [1, 3, 5].map(i => parseInt(t.background.slice(i, i + 2), 16)), light = r + g + b >= 384;
  document.documentElement.classList.toggle('light', light);
  document.documentElement.classList.toggle('app', !Object.values(themes).includes(t));
  document.documentElement.style.background = document.body.style.background = t.background;
  term.options.minimumContrastRatio = light ? 4.5 : 1;
}
if (window.COLORS) { term.options.theme = window.COLORS; paintPage(window.COLORS); }

function applyAppearance(size, theme, font, highlight, scrollback, colors, defaultSize) {
  marksOn = highlight;
  if (scrollback !== term.options.scrollback) term.options.scrollback = scrollback;
  if (size >= 8 && size <= 32) term.options.fontSize = size;
  if (defaultSize) DefaultFontSize = defaultSize;
  // 選的字型放最前面，沒有的字（中文等）或沒安裝時往後找
  font = (font || '').replace(/["'\\]/g, '');
  term.options.fontFamily = (font ? "'" + font + "', " : '') + DefaultFont;
  const t = colors || themes[theme] || themes.campbell;
  term.options.theme = t;
  paintPage(t);
  fit.fit();
  updateMarks();
}
let fontSaveTimer = 0;
function setFontSize(size) {
  size = Math.max(8, Math.min(32, size));
  if (size === term.options.fontSize) return;
  term.options.fontSize = size;
  fit.fit();
  showToast(T('字型大小 ') + size + (size === DefaultFontSize ? T('（預設）') : ''));
  clearTimeout(fontSaveTimer);
  fontSaveTimer = setTimeout(() => post({ type: 'fontSize', size }), 600); // 停下來才存
}
// Ctrl＋滾輪調整字型大小
document.addEventListener('wheel', e => {
  if (!e.ctrlKey) return;
  e.preventDefault(); e.stopPropagation();
  setFontSize(term.options.fontSize + (e.deltaY < 0 ? 1 : -1));
}, { passive: false, capture: true });

// ── 搜尋（Ctrl+Shift+F）：在畫面與捲動紀錄裡找文字，不分大小寫 ──────────
const search = document.getElementById('search'), q = document.getElementById('q'), count = document.getElementById('count');
let matches = [], cur = -1;
// 一行的文字與每個字元所在的欄（中文等全形字占兩欄）
function lineText(y) {
  const line = term.buffer.active.getLine(y);
  let s = '', cols = [];
  if (!line) return { s, cols };
  for (let x = 0; x < line.length; x++) {
    const cell = line.getCell(x);
    if (!cell || cell.getWidth() === 0) continue;
    for (const ch of (cell.getChars() || ' ').split('')) { s += ch; cols.push(x); } // 逐個 UTF-16 單位，表情符號後面的位置才對得上
  }
  return { s, cols };
}
// 畫面加上往上捲得到的內容（存成 Markdown 用）；太長而自動折行的接回同一行
function allText() {
  const buf = term.buffer.active;
  let s = '';
  for (let y = 0; y < buf.length; y++) {
    const line = buf.getLine(y), next = buf.getLine(y + 1);
    if (y && !line.isWrapped) s += '\n';
    s += line.translateToString(!(next && next.isWrapped));
  }
  return s;
}
function findAll() {
  matches = [];
  const text = q.value.toLowerCase();
  if (!text) return;
  const buf = term.buffer.active;
  for (let y = 0; y < buf.length; y++) matches.push(...lineMatches(y, text));
}
function lineMatches(y, text) {
  const { s, cols } = lineText(y), low = s.toLowerCase(), found = [];
  for (let i = low.indexOf(text); i >= 0; i = low.indexOf(text, i + 1)) {
    const x0 = cols[i], x1 = cols[Math.min(i + text.length - 1, cols.length - 1)];
    found.push({ y, x: x0, len: x1 - x0 + term.buffer.active.getLine(y).getCell(x1).getWidth() });
  }
  return found;
}
function showMatch(i) {
  if (!matches.length) { cur = -1; term.clearSelection(); count.textContent = q.value ? T('找不到') : ''; return; }
  cur = (i + matches.length) % matches.length;
  const m = matches[cur];
  term.select(m.x, m.y, m.len);
  term.scrollToLine(Math.max(0, m.y - Math.floor(term.rows / 2)));
  count.textContent = (cur + 1) + ' / ' + matches.length;
}
// 往上（較舊的輸出）／往下；輸出可能又多了，每次都重找，停在同一個位置附近
function step(dir) {
  const at = cur >= 0 ? matches[cur] : null;
  findAll();
  let i = matches.length - 1;
  if (at) { i = matches.findIndex(m => m.y > at.y || (m.y === at.y && m.x >= at.x)); if (i < 0) i = matches.length; i += dir; }
  showMatch(i);
}
function openSearch(text) {
  search.style.display = 'flex'; document.body.classList.add('searching');
  if (text) { q.value = text; findAll(); showMatch(matches.length - 1); }
  q.focus(); q.select(); updateMarks();
}
function closeSearch() {
  search.style.display = 'none'; document.body.classList.remove('searching');
  term.clearSelection(); cur = -1; updateMarks(); term.focus();
}
q.addEventListener('input', () => { findAll(); showMatch(matches.length - 1); updateMarks(); }); // 從最下面（最新）開始
q.addEventListener('keydown', e => {
  if (e.key === 'Enter') { e.preventDefault(); step(e.shiftKey ? 1 : -1); }
  else if (e.key === 'Escape') { e.preventDefault(); closeSearch(); }
});
document.getElementById('up').onclick = () => step(-1);
document.getElementById('down').onclick = () => step(1);
document.getElementById('close').onclick = closeSearch;

// 畫好多少字要告訴主程式，它才知道能不能再送；累積到一定的量才說，平常打字不會多傳訊息
let drawn = 0;
window.chrome.webview.addEventListener('message', e => {
  const m = e.data;
  if (m.type === 'output') term.write(m.data, () => {
    drawn += m.data.length;
    if (drawn >= 65536) { post({ type: 'drawn', size: drawn }); drawn = 0; }
  });
  else if (m.type === 'focus') term.focus();
  else if (m.type === 'cursor') term.write('', () => post({ type: 'cursor', line: cursorLine() })); // 等前面的輸出都畫完
  else if (m.type === 'search') openSearch(m.text);
  else if (m.type === 'selectAll') term.selectAll();
  else if (m.type === 'clearSelection') term.clearSelection();
  else if (m.type === 'clear') { if (term.buffer.active.type === 'normal') term.clear(); } // vim 等全螢幕程式的畫面不清
  else if (m.type === 'ai') post({ type: 'ai', data: term.getSelection() });
  else if (m.type === 'toast') showToast(m.text, m.sticky);
  else if (m.type === 'broadcast') {
    const b = document.getElementById('broadcast');
    b.textContent = m.text; b.style.display = m.text ? 'block' : 'none';
  }
  else if (m.type === 'appearance') applyAppearance(m.fontSize, m.theme, m.font, m.highlight, m.scrollback, m.colors, m.defaultSize);
  else if (m.type === 'status') showStatus(m.items);
  else if (m.type === 'statusDetail') { detailMore[m.kind] = { rows: m.rows, note: m.note }; if (m.kind === detailKind) drawDetail(); }
});

post({ type: 'ready', cols: term.cols, rows: term.rows });
term.focus();
