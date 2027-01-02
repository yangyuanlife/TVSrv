let token = localStorage.getItem('tvl_token') || '';
let me = null;
let categories = [];
let series = [];
let history = [];
let currentCategory = null;
let currentSeries = null;
let currentEpisode = null;
let lastReport = 0;
let pendingSeek = null;
let ratings = {};
const savedLayout = localStorage.getItem('tvl_cover_layout');
let coverLayout = ['wide', 'square'].includes(savedLayout) ? savedLayout : 'portrait';
let sortMode = localStorage.getItem('tvl_sort_mode') || 'default';
const scrollMemory = {};
let tcState = null;
let tcTimer = null;
let tcSelected = new Set();

const $ = id => document.getElementById(id);

function applyLayout() {
  $('layoutPortraitBtn').classList.toggle('active', coverLayout === 'portrait');
  $('layoutWideBtn').classList.toggle('active', coverLayout === 'wide');
  $('layoutSquareBtn').classList.toggle('active', coverLayout === 'square');
  $('seriesGrid').classList.toggle('layout-wide', coverLayout === 'wide');
  $('seriesGrid').classList.toggle('layout-square', coverLayout === 'square');
  $('tab-detail').classList.toggle('layout-wide', coverLayout === 'wide');
  $('tab-detail').classList.toggle('layout-square', coverLayout === 'square');
}

function oneLine(text) {
  return (text || '').trim().replace(/\s+/g, ' ');
}

async function loadRatings() {
  try { ratings = await api('/api/ratings'); }
  catch { /* 网络波动时保留已有评分，避免高分排序跳动 */ }
  return ratings;
}

// 与 Android TV 端共用服务端评分：切回页面、进入详情或定时同步最新星级
async function syncRatings() {
  if (!me || !token) return;
  renderRatingBar();
  await loadRatings();
  renderRatingBar();
  renderGrid();
}

// 每个页面（以及每个分类的剧集列表）单独记忆滚动位置，互不干扰
function currentScrollKey() {
  const t = document.querySelector('.tab.active');
  if (!t) return '';
  const name = t.id.replace(/^tab-/, '');
  if (name === 'library') {
    return (!currentCategory || $('seriesSection').classList.contains('hidden'))
      ? 'library:home' : 'library:' + currentCategory.id;
  }
  return name;
}
function saveScroll() {
  const key = currentScrollKey();
  if (key) scrollMemory[key] = $('tab-' + key.split(':')[0]).scrollTop;
}
function restoreScroll(key, top = null) {
  const el = $('tab-' + key.split(':')[0]);
  if (el) el.scrollTop = top == null ? (scrollMemory[key] || 0) : top;
}

async function api(path, opts = {}) {
  const headers = Object.assign({}, opts.headers || {});
  if (token) headers['Authorization'] = 'Bearer ' + token;
  if (opts.body && typeof opts.body === 'object') {
    headers['Content-Type'] = 'application/json';
    opts.body = JSON.stringify(opts.body);
  }
  const res = await fetch(path, Object.assign({}, opts, { headers }));
  if (res.status === 401) { logout(); throw new Error('登录已过期，请重新登录'); }
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(data.error || data.message || '请求失败 (' + res.status + ')');
  return data;
}

function toast(msg) {
  const t = $('toast');
  t.textContent = msg;
  t.classList.remove('hidden');
  clearTimeout(t._timer);
  t._timer = setTimeout(() => t.classList.add('hidden'), 2800);
}

function showMsg(id, text, isErr = false) {
  const el = $(id);
  el.textContent = text;
  el.className = 'msg' + (isErr ? ' error' : '');
}

// 统一的保存/修改 loading 反馈：禁用按钮防重复提交 + 旋转圈 + 进行中文案，并同步提示区
async function withLoading(btn, busyText, fn, msgId = null, msgText = null) {
  if (!btn || btn.disabled) return;
  const origHTML = btn.innerHTML;
  btn.disabled = true;
  btn.classList.add('loading');
  btn.textContent = busyText;
  if (msgId && msgText) {
    const el = $(msgId);
    if (el) { el.textContent = msgText; el.className = 'msg loading'; }
  }
  try {
    return await fn();
  } finally {
    btn.classList.remove('loading');
    btn.innerHTML = origHTML;
    btn.disabled = false;
    if (msgId) {
      const el = $(msgId);
      // 成功/失败分支若已写入结果，class 不再是 loading；否则清掉「请稍后」避免残留
      if (el && el.classList.contains('loading')) showMsg(msgId, '');
    }
  }
}

function fmtTime(sec) {
  sec = Math.max(0, Math.floor(sec || 0));
  const m = Math.floor(sec / 60), s = sec % 60;
  return m + ':' + String(s).padStart(2, '0');
}

function fmtBytes(bytes) {
  bytes = Math.max(0, Number(bytes) || 0);
  if (bytes < 1024) return bytes + ' B';
  if (bytes < 1024 * 1024) return (bytes / 1024).toFixed(1) + ' KB';
  if (bytes < 1024 * 1024 * 1024) return (bytes / 1024 / 1024).toFixed(1) + ' MB';
  return (bytes / 1024 / 1024 / 1024).toFixed(2) + ' GB';
}

function logout() {
  token = ''; me = null; currentCategory = null; currentSeries = null;
  clearInterval(tcTimer); tcTimer = null; tcState = null; tcSelected = new Set();
  Object.keys(scrollMemory).forEach(k => delete scrollMemory[k]);
  localStorage.removeItem('tvl_token');
  document.body.classList.remove('in-detail');
  $('player').pause();
  $('appView').classList.add('hidden');
  $('loginView').classList.remove('hidden');
  $('loginErr').textContent = '';
}

function switchTab(name, opts = {}) {
  saveScroll();
  document.body.classList.toggle('in-detail', name === 'detail');
  document.querySelectorAll('.nav-btn').forEach(b => b.classList.toggle('active', b.dataset.tab === name));
  document.querySelectorAll('.tab').forEach(t => t.classList.toggle('active', t.id === 'tab-' + name));
  if (opts.reload !== false) {
    if (name === 'library') loadCategories();
    if (name === 'config') loadConfig();
    if (name === 'users') loadUsers();
    if (name === 'tvbox') loadTvbox();
    if (name === 'transcode') loadTranscodeState();
  }
  // 详情页每次进入回到顶部，其余页面恢复各自记忆的位置
  const key = name === 'library' && opts.reload !== false ? 'library:home' : name;
  restoreScroll(key, opts.resetScroll ? 0 : null);
}

$('loginForm').addEventListener('submit', async e => {
  e.preventDefault();
  $('loginErr').textContent = '';
  await withLoading($('loginForm').querySelector('button[type=submit]'), '登录中，请稍后…', async () => {
    try {
      const r = await api('/api/auth/login', {
        method: 'POST',
        body: { username: $('loginUser').value.trim(), password: $('loginPass').value }
      });
      token = r.token; me = r;
      localStorage.setItem('tvl_token', token);
      $('loginPass').value = '';
      await enterApp();
    } catch (err) { $('loginErr').textContent = err.message; }
  });
});

async function enterApp() {
  $('loginView').classList.add('hidden');
  $('appView').classList.remove('hidden');
  $('whoami').textContent = me.username + (me.isAdmin ? '（管理员）' : '');
  document.querySelectorAll('.admin-only').forEach(b => b.classList.toggle('hidden', !me.isAdmin));
  $('sortSelect').value = sortMode;
  applyLayout();
  await loadRatings();
  switchTab('library');
}

$('logoutBtn').onclick = logout;
document.addEventListener('visibilitychange', () => { if (!document.hidden) syncRatings(); });
window.addEventListener('focus', () => syncRatings());
setInterval(() => { if (!document.hidden) syncRatings(); }, 15000);
document.querySelectorAll('.nav-btn').forEach(b => b.onclick = () => switchTab(b.dataset.tab));
$('backBtn').onclick = () => openCategory(currentCategory);
$('backToCatBtn').onclick = () => { currentCategory = null; switchTab('library'); };
$('refreshCatBtn').onclick = () => loadCategories();
$('refreshBtn').onclick = () => loadSeries();
$('searchInput').addEventListener('input', () => renderGrid());
$('sortSelect').value = sortMode;
$('sortSelect').onchange = () => {
  sortMode = $('sortSelect').value;
  localStorage.setItem('tvl_sort_mode', sortMode);
  renderGrid();
};
function setCoverLayout(mode) {
  coverLayout = mode;
  localStorage.setItem('tvl_cover_layout', mode);
  applyLayout();
  renderGrid();
}
$('layoutPortraitBtn').onclick = () => setCoverLayout('portrait');
$('layoutWideBtn').onclick = () => setCoverLayout('wide');
$('layoutSquareBtn').onclick = () => setCoverLayout('square');

// ---- 播放历史 ----
async function loadHistory() {
  try { history = await api('/api/history'); renderContinue(); }
  catch { history = []; }
}

function progressOf(seriesId, label) {
  return history.find(h => h.seriesId === seriesId && h.episodeLabel === label);
}

function latestOf(seriesId) {
  return history.filter(h => h.seriesId === seriesId)
                .sort((a, b) => new Date(b.updatedAt) - new Date(a.updatedAt))[0] || null;
}

function renderContinue() {
  $('continueSection').classList.toggle('hidden', history.length === 0);
  const box = $('continueGrid');
  box.innerHTML = '';
  for (const h of history.slice(0, 12)) {
    const pct = h.duration > 0 ? Math.min(100, Math.round(h.position / h.duration * 100)) : 0;
    if (pct >= 98) continue;
    const card = document.createElement('div');
    card.className = 'continue-card';
    card.innerHTML = `<div style="flex:1;min-width:0"><div class="c-name"></div>
      <div class="c-ep"></div><div class="continue-bar"><i style="width:${pct}%"></i></div></div>`;
    card.querySelector('.c-name').textContent = h.seriesName || '剧集';
    card.querySelector('.c-ep').textContent = `${h.episodeLabel} · 播放到 ${fmtTime(h.position)} (${pct}%)`;
    card.onclick = async () => {
      const cat = categories.find(c => c.id === h.categoryId);
      if (!cat) { toast('原分类已删除'); return; }
      await openCategory(cat);
      const s = series.find(x => x.id === h.seriesId);
      if (s) openDetail(s, h.episodeLabel);
      else toast('该剧集已不在目录中');
    };
    box.appendChild(card);
  }
  if (!box.children.length) $('continueSection').classList.add('hidden');
}

$('clearHistoryBtn').onclick = () => {
  if (!confirm('确定清空你的播放历史？')) return;
  withLoading($('clearHistoryBtn'), '清空中…', async () => {
    try { await api('/api/history', { method: 'DELETE' }); history = []; renderContinue(); toast('已清空'); }
    catch (err) { toast(err.message); }
  });
};

async function saveProgress() {
  if (!currentSeries || !currentEpisode) return;
  const v = $('player');
  if (!v.duration || !isFinite(v.duration)) return;
  try {
    await api('/api/history', {
      method: 'POST',
      body: {
        categoryId: currentSeries.categoryId,
        seriesId: currentSeries.id,
        seriesName: currentSeries.name,
        episodeLabel: currentEpisode.label,
        position: v.currentTime,
        duration: v.duration
      }
    });
    history = history.filter(h => !(h.seriesId === currentSeries.id && h.episodeLabel === currentEpisode.label));
    history.unshift({
      categoryId: currentSeries.categoryId, seriesId: currentSeries.id,
      seriesName: currentSeries.name, episodeLabel: currentEpisode.label,
      position: v.currentTime, duration: v.duration, updatedAt: new Date().toISOString()
    });
    updateEpisodeBadges();
  } catch { /* 静默，不影响播放 */ }
}

// ---- 分类首页 ----
async function loadCategories() {
  try {
    categories = await api('/api/categories');
    renderCategoryGrid();
    await loadHistory();
  } catch (err) { toast(err.message); }
}

function renderCategoryGrid() {
  $('catCount').textContent = `共 ${categories.length} 个分类`;
  $('emptyCatTip').classList.toggle('hidden', categories.length > 0);
  const grid = $('categoryGrid');
  grid.innerHTML = '';
  for (const c of categories) {
    const card = document.createElement('div');
    card.className = 'cat-card';
    card.innerHTML = `<div class="cat-icon">📂</div><div><div class="cat-title"></div><div class="cat-sub"></div></div>`;
    card.querySelector('.cat-title').textContent = c.name;
    card.querySelector('.cat-sub').textContent = `${c.seriesCount} 部剧集 · ${c.episodeCount} 个选集`;
    card.onclick = () => openCategory(c);
    grid.appendChild(card);
  }
  $('categorySection').classList.remove('hidden');
  $('seriesSection').classList.add('hidden');
}

async function openCategory(cat) {
  if (!cat) { currentCategory = null; switchTab('library'); return; }
  currentCategory = cat;
  switchTab('library', { reload: false, resetScroll: true });
  $('categorySection').classList.add('hidden');
  $('seriesSection').classList.remove('hidden');
  $('backToCatBtn').textContent = '← ' + cat.name;
  $('searchInput').value = '';
  await loadSeries();
  restoreScroll('library:' + cat.id);
}

async function loadSeries() {
  if (!currentCategory) return;
  try {
    series = await api('/api/library?category=' + encodeURIComponent(currentCategory.id));
    renderGrid();
  } catch (err) { toast(err.message); }
}

function renderGrid() {
  const kw = $('searchInput').value.trim().toLowerCase();
  // 支持中文原名与拼音首字母（服务端生成 s.initials，如「西游记」→ xyj）
  const list = (kw ? series.filter(s =>
    s.name.toLowerCase().includes(kw) || (s.initials || '').includes(kw)
  ) : [...series]);
  if (sortMode === 'rating') {
    list.sort((a, b) => (ratings[b.id] || 0) - (ratings[a.id] || 0)
      || (b.updatedAt || 0) - (a.updatedAt || 0)
      || a.name.localeCompare(b.name, 'zh'));
  } else if (sortMode === 'recent') {
    list.sort((a, b) => (b.updatedAt || 0) - (a.updatedAt || 0)
      || (parseInt(b.year, 10) || 0) - (parseInt(a.year, 10) || 0)
      || a.name.localeCompare(b.name, 'zh'));
  }
  $('libCount').textContent = `共 ${list.length} 部剧集`;
  $('emptyTip').classList.toggle('hidden', list.length > 0);
  const grid = $('seriesGrid');
  const wide = coverLayout === 'wide';
  const square = coverLayout === 'square';
  grid.classList.toggle('layout-wide', wide);
  grid.classList.toggle('layout-square', square);
  grid.innerHTML = '';
  for (const s of list) {
    const card = document.createElement('div');
    card.className = 'card' + (wide ? ' wide' : square ? ' square' : '');
    const poster = s.picUrl ? `<img src="${s.picUrl}" alt="" onerror="this.style.display='none'">` : '🎬';
    const meta = wide
      ? `<div class="meta"><div class="title-row"><div class="title"></div><div class="sub"></div></div><div class="plot"></div></div>`
      : `<div class="meta"><div class="title"></div><div class="sub"></div><div class="plot"></div></div>`;
    card.innerHTML = `<div class="poster">${poster}</div>${meta}`;
    card.querySelector('.title').textContent = s.name;
    card.querySelector('.sub').textContent = s.remarks || '';
    card.querySelector('.plot').textContent = oneLine(s.plot) || s.remarks || '暂无简介';
    card.title = s.name + (s.plot ? '\n' + oneLine(s.plot) : '');
    card.onclick = () => openDetail(s);
    grid.appendChild(card);
  }
}

// ---- 详情页评分 ----
function renderRatingBar() {
  const box = $('ratingStars');
  box.innerHTML = '';
  const cur = currentSeries ? (ratings[currentSeries.id] || 0) : 0;
  for (let i = 1; i <= 5; i++) {
    const b = document.createElement('button');
    b.type = 'button';
    b.className = 'rating-star' + (i <= cur ? ' on' : '');
    b.textContent = '★';
    b.title = `${i} 星` + (i === cur ? '（再点一次取消）' : '');
    b.onclick = () => rateCurrent(i);
    box.appendChild(b);
  }
}

async function rateCurrent(stars) {
  if (!currentSeries) return;
  const id = currentSeries.id;
  const next = (ratings[id] || 0) === stars ? 0 : stars;
  try {
    const r = await api('/api/ratings', { method: 'POST', body: { seriesId: id, stars: next } });
    if (r.ratings) ratings = r.ratings;
    else if (next) ratings[id] = next;
    else delete ratings[id];
    renderRatingBar();
    renderGrid();
    toast(next ? `已评分 ${next} 星` : '已取消评分');
  } catch (err) { toast(err.message); }
}

// ---- 详情页 ----
function openDetail(s, autoPlayLabel = null) {
  currentSeries = s;
  switchTab('detail', { resetScroll: true });
  applyLayout();
  syncRatings();
  $('player').pause();
  $('player').removeAttribute('src');
  $('playerWrap').classList.add('hidden');
  $('detailName').textContent = s.name;
  $('detailMeta').textContent = `${s.categoryName || ''} · 全 ${s.episodeCount} 集 · 本地片库`;
  $('detailTags').textContent = (s.genre ? s.genre + ' · ' : '') + (s.year ? s.year + ' · ' : '') + '本地资源';
  $('detailPlot').textContent = (s.plot || '').trim() || '暂无剧情简介。管理员可在「编辑名称/简介」中填写，或用工具在剧集目录生成 tvshow.nfo（Kodi / Jellyfin 标准），TVBox 也会同步读取。';
  if (s.picUrl) {
    $('detailPic').src = s.picUrl;
    $('detailPic').classList.remove('hidden');
    $('detailPosterEmpty').classList.add('hidden');
  } else {
    $('detailPic').removeAttribute('src');
    $('detailPic').classList.add('hidden');
    $('detailPosterEmpty').classList.remove('hidden');
  }

  const last = latestOf(s.id);
  $('resumeBtn').classList.toggle('hidden', !last || (last.duration > 0 && last.position / last.duration >= 0.98));
  if (last) $('resumeBtn').textContent = `继续观看 ${last.episodeLabel} (${fmtTime(last.position)})`;
  $('resumeBtn').onclick = () => {
    const ep = s.episodes.find(e => e.label === last.episodeLabel) || s.episodes[0];
    if (ep) playEpisode(ep);
  };
  $('playMainBtn').onclick = () => playEpisode(last
    ? (s.episodes.find(e => e.label === last.episodeLabel) || s.episodes[0])
    : s.episodes[0]);

  renderEpisodes();

  // 相关推荐（同分类其他剧）
  const related = series.filter(x => x.id !== s.id).slice(0, 8);
  const rbox = $('relatedList');
  rbox.innerHTML = '';
  for (const r of related) {
    const item = document.createElement('div');
    item.className = 'related-item';
    const thumb = r.picUrl ? `<img src="${r.picUrl}" alt="" onerror="this.parentElement.textContent='🎬'">` : '🎬';
    item.innerHTML = `<div class="related-thumb">${thumb}</div><div><div class="related-name"></div><div class="related-sub"></div></div>`;
    item.querySelector('.related-name').textContent = r.name;
    item.querySelector('.related-sub').textContent = `${r.categoryName || ''} · 全 ${r.episodeCount} 集`;
    item.onclick = () => openDetail(r);
    rbox.appendChild(item);
  }

  if (autoPlayLabel) {
    const ep = s.episodes.find(e => e.label === autoPlayLabel);
    if (ep) playEpisode(ep);
  }
}

function renderEpisodes() {
  if (!currentSeries) return;
  $('episodeTotal').textContent = `全部 ${currentSeries.episodeCount} 集`;
  const box = $('episodeList');
  box.innerHTML = '';
  for (const ep of currentSeries.episodes) {
    const row = document.createElement('div');
    row.className = 'ep-row';
    const btn = document.createElement('button');
    btn.className = 'ep' + (ep.isRange ? ' range' : '');
    btn.dataset.label = ep.label;
    btn.textContent = ep.label;
    btn.title = ep.fileName;
    btn.onclick = () => playEpisode(ep);
    row.appendChild(btn);
    if (me?.isAdmin) {
      const del = document.createElement('button');
      del.type = 'button';
      del.className = 'ep-del';
      del.textContent = '🗑';
      del.title = '删除选集 ' + ep.fileName;
      del.onclick = e => { e.stopPropagation(); confirmDelete('episode', ep); };
      row.appendChild(del);
    }
    box.appendChild(row);
  }
  updateEpisodeBadges();
}

function updateEpisodeBadges() {
  if (!currentSeries) return;
  document.querySelectorAll('#episodeList .ep').forEach(btn => {
    btn.querySelectorAll('.ep-bar,.ep-badge').forEach(e => e.remove());
    const h = progressOf(currentSeries.id, btn.dataset.label);
    if (!h || !h.duration || h.position < 3) return;
    const pct = Math.min(100, h.position / h.duration * 100);
    if (pct >= 98) { btn.insertAdjacentHTML('beforeend', '<span class="ep-badge">已看</span>'); }
    else { btn.insertAdjacentHTML('beforeend', `<span class="ep-bar" style="width:${Math.max(8, pct)}%"></span>`); }
  });
}

function playEpisode(ep) {
  if (!ep || !currentSeries) return;
  if (currentEpisode && currentEpisode.url !== ep.url) saveProgress();
  currentEpisode = ep;
  const v = $('player');
  const rec = progressOf(currentSeries.id, ep.label);
  pendingSeek = (rec && rec.duration > 0 && rec.position > 3 && rec.position / rec.duration < 0.98)
    ? rec.position : null;
  $('playerWrap').classList.remove('hidden');
  $('playerLoading').classList.remove('hidden');
  $('nowPlaying').textContent = `${currentSeries.name} · ${ep.label}（${ep.fileName}）`;
  document.querySelectorAll('#episodeList .ep').forEach(b =>
    b.classList.toggle('active', b.dataset.label === ep.label));
  v.src = ep.url;
  v.load();
  v.play().catch(() => {});
}

$('player').addEventListener('loadedmetadata', () => {
  if (pendingSeek != null && $('player').duration > pendingSeek) {
    $('player').currentTime = pendingSeek;
  }
  pendingSeek = null;
});
$('player').addEventListener('loadeddata', () => $('playerLoading').classList.add('hidden'));
$('player').addEventListener('canplay', () => $('playerLoading').classList.add('hidden'));
$('player').addEventListener('error', () => {
  $('playerLoading').classList.add('hidden');
  toast('视频加载失败，请检查文件或编码格式');
});
$('player').addEventListener('timeupdate', () => {
  const now = Date.now();
  if (now - lastReport > 5000) { lastReport = now; saveProgress(); }
});
$('player').addEventListener('pause', () => saveProgress());
$('player').addEventListener('ended', () => {
  if (currentEpisode && currentSeries) {
    const v = $('player');
    history = history.filter(h => !(h.seriesId === currentSeries.id && h.episodeLabel === currentEpisode.label));
    history.unshift({
      categoryId: currentSeries.categoryId, seriesId: currentSeries.id,
      seriesName: currentSeries.name, episodeLabel: currentEpisode.label,
      position: v.duration, duration: v.duration, updatedAt: new Date().toISOString()
    });
    api('/api/history', {
      method: 'POST',
      body: {
        categoryId: currentSeries.categoryId, seriesId: currentSeries.id,
        seriesName: currentSeries.name, episodeLabel: currentEpisode.label,
        position: v.duration, duration: v.duration
      }
    }).catch(() => {});
    updateEpisodeBadges();
  }
});

// ---- 物理删除（仅管理员，先预览再确认） ----
let pendingDelete = null;

function closeDeleteModal() {
  $('deleteModal').classList.add('hidden');
  pendingDelete = null;
  showMsg('deleteMsg', '');
}

async function confirmDelete(kind, ep = null) {
  if (!currentSeries || !me?.isAdmin) return;
  const isEp = kind === 'episode';
  const base = {
    categoryId: currentSeries.categoryId,
    metaPath: currentSeries.metaPath,
    folderName: currentSeries.folderName
  };
  const body = isEp ? Object.assign({}, base, { episodeFile: ep.fileName, episodeLabel: ep.label }) : base;
  showMsg('deleteMsg', '');
  $('confirmDeleteBtn').disabled = true;
  try {
    const info = await api(isEp ? '/api/episode/delete/preview' : '/api/series/delete/preview',
      { method: 'POST', body });
    pendingDelete = { url: isEp ? '/api/episode' : '/api/series', body };
    $('deleteTitle').textContent = isEp ? '确认删除选集' : '确认删除整部剧集';
    $('deleteWarn').textContent = '此操作会永久删除服务器磁盘上的物理文件，无法恢复！';
    $('deleteSummary').textContent = `${info.name} · ${info.fileCount} 个文件 · ${fmtBytes(info.totalBytes)}`;
    const list = $('deleteFiles');
    list.innerHTML = '';
    (info.files || []).forEach(f => {
      const row = document.createElement('div');
      row.textContent = '• ' + f;
      list.appendChild(row);
    });
    if (info.fileCount > (info.files || []).length) {
      const row = document.createElement('div');
      row.textContent = `… 另有 ${info.fileCount - info.files.length} 个文件`;
      list.appendChild(row);
    }
    $('deleteModal').classList.remove('hidden');
  } catch (err) {
    toast(err.message);
  } finally {
    $('confirmDeleteBtn').disabled = false;
  }
}

$('deleteSeriesBtn').onclick = () => confirmDelete('series');
$('cancelDeleteBtn').onclick = closeDeleteModal;
$('confirmDeleteBtn').onclick = async () => {
  if (!pendingDelete) return;
  const { url, body } = pendingDelete;
  const isEp = url === '/api/episode';
  await withLoading($('confirmDeleteBtn'), '删除中，请稍后…', async () => {
    try {
      const r = await api(url, { method: 'DELETE', body });
      const seriesId = currentSeries?.id;
      if (isEp) {
        history = history.filter(h => !(h.seriesId === seriesId && h.episodeLabel === body.episodeLabel));
        if (currentEpisode?.fileName === body.episodeFile) {
          $('player').pause();
          $('player').removeAttribute('src');
          $('playerWrap').classList.add('hidden');
          currentEpisode = null;
        }
        closeDeleteModal();
        toast(r.message || '选集已删除');
        await loadSeries();
        const still = currentSeries ? series.find(x => x.id === currentSeries.id) : null;
        if (still) { currentSeries = still; renderEpisodes(); }
        else if (currentCategory) await openCategory(currentCategory);
      } else {
        $('player').pause();
        $('player').removeAttribute('src');
        $('playerWrap').classList.add('hidden');
        currentEpisode = null;
        history = history.filter(h => h.seriesId !== seriesId);
        delete ratings[seriesId];
        currentSeries = null;
        closeDeleteModal();
        toast(r.message || '已删除');
        await loadCategories();
        if (currentCategory) await openCategory(currentCategory);
        else renderContinue();
      }
    } catch (err) {
      showMsg('deleteMsg', err.message, true);
    }
  }, 'deleteMsg', '正在删除物理文件，请稍后…');
};

// ---- 编辑名称、简介与自动封面 ----
let coverCandidates = null;
let selectedCoverIndex = -1;
let lightboxIndex = -1;
let previewCache = {};
let previewSeq = 0;

function closeCoverLightbox() {
  $('coverLightbox').classList.add('hidden');
  $('coverLightbox').classList.remove('zoom1');
  $('lbLoading').classList.add('hidden');
  lightboxIndex = -1;
  previewSeq++;
}

function resetCoverCandidates() {
  closeCoverLightbox();
  coverCandidates = null;
  selectedCoverIndex = -1;
  previewCache = {};
  $('coverGrid').innerHTML = '';
  $('coverGrid').classList.add('hidden');
  $('coverActions').classList.add('hidden');
  $('coverLoading').classList.add('hidden');
  $('genCoverBtn').disabled = false;
  $('genCoverBtn').textContent = '🎲 封面不好看？自动生成 10 张';
}

function selectCover(idx) {
  selectedCoverIndex = idx;
  $('coverGrid').querySelectorAll('.cover-item').forEach((el, i) => el.classList.toggle('selected', i === idx));
}

$('editMetaBtn').onclick = () => {
  if (!currentSeries) return;
  $('editTitle').value = currentSeries.name;
  $('editPlot').value = currentSeries.plot || '';
  showMsg('editMsg', '');
  resetCoverCandidates();
  $('editModal').classList.remove('hidden');
};
$('cancelEditBtn').onclick = () => $('editModal').classList.add('hidden');

async function generateCovers() {
  if (!currentSeries) return;
  showMsg('editMsg', '');
  $('coverLoading').classList.remove('hidden');
  $('coverGrid').classList.add('hidden');
  $('coverActions').classList.add('hidden');
  $('genCoverBtn').disabled = true;
  $('regenCoverBtn').disabled = true;
  try {
    const r = await api('/api/series/cover/suggest', {
      method: 'POST',
      body: {
        categoryId: currentSeries.categoryId,
        metaPath: currentSeries.metaPath,
        folderName: currentSeries.folderName,
        seed: Date.now() % 2147483647
      }
    });
    coverCandidates = r;
    const grid = $('coverGrid');
    grid.innerHTML = '';
    r.covers.forEach((url, idx) => {
      const cell = document.createElement('div');
      cell.className = 'cover-item';
      cell.title = '候选 ' + (idx + 1) + '（点 🔍 或双击放大）';
      cell.innerHTML = `<img src="${url}" alt="候选 ${idx + 1}" loading="lazy">` +
        `<button type="button" class="cover-zoom" title="放大查看">🔍</button>`;
      cell.onclick = e => {
        if (!e.target.closest('.cover-zoom')) selectCover(idx);
      };
      cell.querySelector('.cover-zoom').onclick = e => {
        e.stopPropagation();
        openCoverLightbox(idx);
      };
      cell.ondblclick = e => {
        e.stopPropagation();
        openCoverLightbox(idx);
      };
      grid.appendChild(cell);
    });
    selectCover(0);
    grid.classList.remove('hidden');
    $('coverActions').classList.remove('hidden');
    $('genCoverBtn').textContent = '🎲 重新生成候选封面';
  } catch (err) {
    showMsg('editMsg', err.message, true);
  } finally {
    $('coverLoading').classList.add('hidden');
    $('genCoverBtn').disabled = false;
    $('regenCoverBtn').disabled = false;
  }
}
$('genCoverBtn').onclick = generateCovers;
$('regenCoverBtn').onclick = generateCovers;

$('applyCoverBtn').onclick = async () => {
  if (!currentSeries || !coverCandidates || selectedCoverIndex < 0) return;
  await withLoading($('applyCoverBtn'), '应用中，请稍后…', async () => {
    try {
      const r = await api('/api/series/cover/apply', {
        method: 'POST',
        body: {
          categoryId: currentSeries.categoryId,
          metaPath: currentSeries.metaPath,
          folderName: currentSeries.folderName,
          batch: coverCandidates.batch,
          index: selectedCoverIndex
        }
      });
      currentSeries.picUrl = r.picUrl;
      $('detailPic').src = r.picUrl;
      $('detailPic').classList.remove('hidden');
      $('detailPosterEmpty').classList.add('hidden');
      showMsg('editMsg', r.message);
      toast(r.message || '封面已更新');
      resetCoverCandidates();
      if (currentCategory) await loadSeries();
    } catch (err) {
      showMsg('editMsg', err.message, true);
    }
  }, 'editMsg', '正在应用封面，请稍后…');
};

// ---- 候选封面放大预览 ----
async function showLightboxImage(idx) {
  if (!coverCandidates || !coverCandidates.covers.length) return;
  const count = coverCandidates.covers.length;
  idx = (idx + count) % count;
  lightboxIndex = idx;
  selectCover(idx);

  const thumb = coverCandidates.covers[idx];
  const t = coverCandidates.times?.[idx];
  $('lbTitle').textContent = `候选 ${idx + 1} / ${count}` + (t != null ? ` · ${fmtTime(t)}` : '');
  $('lbImg').src = thumb;
  $('coverLightbox').classList.remove('zoom1');
  $('lbZoomBtn').textContent = '🔍 1:1 原图';
  $('lbStage').scrollTop = 0;
  $('lbStage').scrollLeft = 0;

  const key = coverCandidates.batch + ':' + idx;
  if (previewCache[key]) { $('lbImg').src = previewCache[key]; return; }

  const seq = ++previewSeq;
  $('lbLoading').classList.remove('hidden');
  try {
    const r = await api('/api/series/cover/preview', {
      method: 'POST',
      body: {
        categoryId: currentSeries.categoryId,
        metaPath: currentSeries.metaPath,
        folderName: currentSeries.folderName,
        batch: coverCandidates.batch,
        index: idx
      }
    });
    previewCache[key] = r.url;
    if (seq === previewSeq && lightboxIndex === idx && !$('coverLightbox').classList.contains('hidden'))
      $('lbImg').src = r.url;
  } catch (_) {
    // 高清预览失败时继续显示 960px 缩略图，不打断查看
  } finally {
    if (seq === previewSeq) $('lbLoading').classList.add('hidden');
  }
}

function openCoverLightbox(idx) {
  if (!coverCandidates) return;
  $('coverLightbox').classList.remove('hidden');
  showLightboxImage(idx);
}

function toggleLightboxZoom() {
  const lb = $('coverLightbox');
  const on = lb.classList.toggle('zoom1');
  $('lbZoomBtn').textContent = on ? '🖼 适应窗口' : '🔍 1:1 原图';
}

$('lbCloseBtn').onclick = closeCoverLightbox;
$('lbPrevBtn').onclick = () => showLightboxImage(lightboxIndex - 1);
$('lbNextBtn').onclick = () => showLightboxImage(lightboxIndex + 1);
$('lbZoomBtn').onclick = toggleLightboxZoom;
$('lbImg').onclick = toggleLightboxZoom;
$('lbStage').onclick = e => { if (e.target === $('lbStage')) closeCoverLightbox(); };
$('lbUseBtn').onclick = () => { closeCoverLightbox(); $('applyCoverBtn').click(); };
document.addEventListener('keydown', e => {
  if ($('coverLightbox').classList.contains('hidden')) return;
  if (e.key === 'Escape') { e.preventDefault(); closeCoverLightbox(); }
  else if (e.key === 'ArrowLeft') { e.preventDefault(); showLightboxImage(lightboxIndex - 1); }
  else if (e.key === 'ArrowRight') { e.preventDefault(); showLightboxImage(lightboxIndex + 1); }
});

$('saveMetaBtn').onclick = async () => {
  await withLoading($('saveMetaBtn'), '保存中，请稍后…', async () => {
    try {
      const r = await api('/api/series/meta', {
        method: 'PUT',
        body: {
          categoryId: currentSeries.categoryId,
          folderName: currentSeries.folderName,
          metaPath: currentSeries.metaPath,
          title: $('editTitle').value.trim(),
          plot: $('editPlot').value
        }
      });
      showMsg('editMsg', r.message);
      currentSeries.name = r.title;
      currentSeries.plot = r.plot;
      $('detailName').textContent = r.title;
      $('detailPlot').textContent = (r.plot || '').trim() || '暂无剧情简介。';
      $('editModal').classList.add('hidden');
      toast(r.message || '已保存到 tvshow.nfo');
      if (currentCategory) await loadSeries();
    } catch (err) { showMsg('editMsg', err.message, true); }
  }, 'editMsg', '正在保存剧集资料，请稍后…');
};

// ---- 分类配置 ----
function addCategoryRow(cat = {}) {
  const row = document.createElement('div');
  row.className = 'cat-row';
  row.innerHTML = `
    <input class="cat-name" type="text" placeholder="分类名称，如 国产剧">
    <input class="cat-path" type="text" placeholder="目录路径，Windows 如 D:\\剧集\\国产剧，macOS 如 /Users/xxx/剧集">
    <select class="cat-mode" title="扫描方式">
      <option value="auto">自动识别</option>
      <option value="series">剧集目录</option>
      <option value="videos">视频文件/多级</option>
    </select>
    <button type="button" class="btn ghost sm btn-browse">浏览…</button>
    <button type="button" class="btn danger sm">删除</button>`;
  row.querySelector('.cat-name').value = cat.name || '';
  row.querySelector('.cat-path').value = cat.path || '';
  row.querySelector('.cat-mode').value = cat.mode || 'auto';
  row.querySelector('.btn-browse').onclick = () => openDirPicker(row.querySelector('.cat-path'));
  row.querySelector('.btn.danger').onclick = () => { row.remove(); showMsg('cfgMsg', ''); };
  $('categoryRows').appendChild(row);
}

async function loadConfig() {
  try {
    const c = await api('/api/config');
    $('cfgRange').value = c.rangeMode || 'single';
    $('cfgDataDir').textContent = c.dataDir || '';
    $('cfgPort').textContent = c.port;
    $('categoryRows').innerHTML = '';
    for (const cat of (c.categories || [])) addCategoryRow(cat);
    if (!c.categories || c.categories.length === 0) addCategoryRow();
  } catch (err) { toast(err.message); }
}

$('addCatBtn').onclick = () => { addCategoryRow(); showMsg('cfgMsg', ''); };

$('saveCfgBtn').onclick = async () => {
  showMsg('cfgMsg', '');
  const cats = Array.from($('categoryRows').children).map(row => ({
    name: row.querySelector('.cat-name').value.trim(),
    path: row.querySelector('.cat-path').value.trim(),
    mode: row.querySelector('.cat-mode').value
  })).filter(c => c.name || c.path);
  if (cats.some(c => !c.name || !c.path)) {
    showMsg('cfgMsg', '请为每个分类同时填写名称和路径（或删除空行）', true);
    return;
  }
  await withLoading($('saveCfgBtn'), '保存中，请稍后…', async () => {
    try {
      const r = await api('/api/config', {
        method: 'PUT', body: { categories: cats, rangeMode: $('cfgRange').value }
      });
      showMsg('cfgMsg', r.message || '配置已保存');
      toast('配置已保存，正在刷新分类…');
      await loadCategories();
    } catch (err) { showMsg('cfgMsg', err.message, true); }
  }, 'cfgMsg', '正在保存配置，请稍后…');
};

// ---- 目录选择器（服务端本机目录，Windows / macOS 通用） ----
let dirTarget = null;
let dirCurrent = '';

function openDirPicker(inputEl, startPath = '') {
  dirTarget = inputEl;
  $('dirModal').classList.remove('hidden');
  showMsg('dirMsg', '');
  browseDir(startPath || inputEl.value.trim());
}

async function browseDir(path = '') {
  try {
    const d = await api('/api/browse' + (path ? '?path=' + encodeURIComponent(path) : ''));
    dirCurrent = d.path;
    $('dirPathInput').value = d.path;
    $('dirUpBtn').disabled = !d.parent;
    $('dirUpBtn').dataset.parent = d.parent || '';

    const sc = $('dirShortcuts');
    sc.innerHTML = '';
    for (const item of [...(d.roots || []), ...(d.shortcuts || [])]) {
      const b = document.createElement('button');
      b.type = 'button';
      b.className = 'btn ghost';
      b.textContent = item.label;
      b.onclick = () => browseDir(item.path);
      sc.appendChild(b);
    }

    const list = $('dirList');
    list.innerHTML = '';
    if (!d.exists) {
      showMsg('dirMsg', '目录不存在或不可访问：' + d.path, true);
      return;
    }
    if (d.denied) {
      showMsg('dirMsg', '无权限读取该目录；macOS 需在「系统设置 → 隐私与安全性 → 完全磁盘访问权限」中允许 TVSrv', true);
    } else {
      showMsg('dirMsg', '');
    }
    if (!d.dirs || d.dirs.length === 0) {
      list.innerHTML = '<div class="dir-empty">该目录下没有子目录，可直接选择此目录</div>';
      return;
    }
    for (const item of d.dirs) {
      const el = document.createElement('div');
      el.className = 'dir-item';
      el.innerHTML = '<span class="dir-ico">📁</span><span></span>';
      el.children[1].textContent = item.name;
      el.onclick = () => browseDir(item.path);
      list.appendChild(el);
    }
  } catch (err) { showMsg('dirMsg', err.message, true); }
}

$('dirUpBtn').onclick = () => { const p = $('dirUpBtn').dataset.parent; if (p) browseDir(p); };
$('dirGoBtn').onclick = () => browseDir($('dirPathInput').value.trim());
$('dirPathInput').onkeydown = e => { if (e.key === 'Enter') browseDir($('dirPathInput').value.trim()); };
$('cancelDirBtn').onclick = () => $('dirModal').classList.add('hidden');
$('chooseDirBtn').onclick = () => {
  if (dirTarget) dirTarget.value = dirCurrent;
  $('dirModal').classList.add('hidden');
  showMsg('cfgMsg', '');
};

// ---- 用户管理 ----
async function loadUsers() {
  try {
    const users = await api('/api/users');
    const tb = $('userRows');
    tb.innerHTML = '';
    for (const u of users) {
      const tr = document.createElement('tr');
      const role = u.isAdmin ? '管理员' : '普通用户';
      tr.innerHTML = `<td></td><td>${role}</td><td><button class="btn danger sm">删除</button></td>`;
      tr.children[0].textContent = u.username;
      const delBtn = tr.querySelector('button');
      delBtn.onclick = () => {
        if (!confirm(`确定删除用户「${u.username}」？`)) return;
        withLoading(delBtn, '删除中…', async () => {
          try {
            const r = await api('/api/users/' + encodeURIComponent(u.id), { method: 'DELETE' });
            showMsg('userMsg', r.message || '已删除用户');
            toast(`已删除用户「${u.username}」`);
            await loadUsers();
          } catch (err) { showMsg('userMsg', err.message, true); }
        }, 'userMsg', '正在删除用户，请稍后…');
      };
      tb.appendChild(tr);
    }
  } catch (err) { toast(err.message); }
}

$('createUserBtn').onclick = async () => {
  await withLoading($('createUserBtn'), '创建中，请稍后…', async () => {
    try {
      const r = await api('/api/users', {
        method: 'POST',
        body: { username: $('newUser').value.trim(), password: $('newPass').value, isAdmin: $('newAdmin').checked }
      });
      showMsg('userMsg', r.message || '用户已创建');
      toast(r.message || '用户已创建');
      $('newUser').value = ''; $('newPass').value = ''; $('newAdmin').checked = false;
      await loadUsers();
    } catch (err) { showMsg('userMsg', err.message, true); }
  }, 'userMsg', '正在创建用户，请稍后…');
};

// ---- TVBox 配置 ----
function loadTvbox() {
  const cfg = {
    key: '本地剧集', name: '本地剧集', type: 1,
    api: location.origin + '/local.json?token=' + encodeURIComponent(token),
    searchable: 1, quickSearch: 1, filterable: 0
  };
  $('tvboxJson').textContent = JSON.stringify(cfg, null, 2);
  $('myUrl').textContent = location.origin;
}

$('copyCfgBtn').onclick = async () => {
  try { await navigator.clipboard.writeText($('tvboxJson').textContent); showMsg('copyMsg', '已复制'); }
  catch { showMsg('copyMsg', '复制失败，请手动选中复制', true); }
};

// ---- 修改密码 ----
$('changePwdBtn').onclick = async () => {
  showMsg('pwdMsg', '');
  const np = $('newPwd').value, cp = $('confirmPwd').value;
  if (np !== cp) { showMsg('pwdMsg', '两次输入的新密码不一致', true); return; }
  await withLoading($('changePwdBtn'), '更新中，请稍后…', async () => {
    try {
      const r = await api('/api/auth/password', {
        method: 'POST', body: { oldPassword: $('oldPass').value, newPassword: np }
      });
      showMsg('pwdMsg', r.message || '密码已更新');
      toast(r.message || '密码已更新');
      $('oldPass').value = ''; $('newPwd').value = ''; $('confirmPwd').value = '';
    } catch (err) { showMsg('pwdMsg', err.message, true); }
  }, 'pwdMsg', '正在更新密码，请稍后…');
};

// ---- TV 兼容版转码管理 ----
function tcEsc(s) {
  return String(s == null ? '' : s).replace(/[&<>"']/g, c =>
    ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}

function tcStatusLabel(st) {
  return ({ pending: '待转化', queued: '排队中', running: '转化中', done: '已完成', failed: '失败' })[st] || st;
}

function tcSchedulePoll() {
  clearInterval(tcTimer);
  tcTimer = null;
  const active = document.querySelector('#tab-transcode').classList.contains('active');
  if (!active || !me || !me.isAdmin || !tcState) return;
  if (tcState.running > 0 || tcState.queued > 0)
    tcTimer = setInterval(() => loadTranscodeState(true), 2000);
}

async function loadTranscodeState(silent = false) {
  if (!me || !me.isAdmin) return;
  try {
    tcState = await api('/api/transcode/state');
    renderTranscode();
    tcSchedulePoll();
  } catch (err) {
    if (!silent) showMsg('tcMsg', err.message, true);
  }
}

function renderTranscode() {
  const s = tcState;
  if (!s) return;
  $('tcSummary').textContent = s.ffmpeg
    ? `待转化 ${s.pending} · 进行中 ${s.running + s.queued} · 已完成 ${s.done} · 失败 ${s.failed}（标准 ≤1080p / ≤${s.maxBitrateMbps} Mbps / H.264 8bit / AAC）`
    : '未找到 ffmpeg，无法扫描或转码，请使用含 tools/ffmpeg 的最新发布包';

  const run = (s.items || []).find(x => x.status === 'running');
  if (run) {
    $('tcCurrent').classList.remove('hidden');
    $('tcCurrent').innerHTML = `<div class="tc-current-title"><span>正在转化：${tcEsc(run.categoryName)} / ${tcEsc(run.relativePath)}</span><span>${Math.round(run.progress || 0)}%</span></div><div class="tc-bar"><i style="width:${Math.min(100, Math.max(0, run.progress || 0))}%"></i></div>`;
  } else $('tcCurrent').classList.add('hidden');

  const filter = $('tcFilter').value;
  const visible = (s.items || []).filter(x => {
    if (filter === 'active') return x.status === 'running' || x.status === 'queued';
    if (filter === 'all') return true;
    return x.status === filter;
  });
  const selectable = visible.filter(x => x.status === 'pending' || x.status === 'failed').map(x => x.key);
  tcSelected = new Set([...tcSelected].filter(k => selectable.includes(k)));
  $('tcSelectAll').checked = selectable.length > 0 && tcSelected.size === selectable.length;
  $('tcSelectedCount').textContent = tcSelected.size ? `已选 ${tcSelected.size} 个` : '';
  $('tcBatchBtn').disabled = !s.ffmpeg || (s.pending + s.failed) === 0;
  $('tcSelectedBtn').disabled = !tcSelected.size;

  if (!visible.length) {
    $('tcList').innerHTML = `<div class="tc-empty">${s.ffmpeg
      ? (s.total ? '该筛选下暂无文件' : '还没有扫描结果，点「扫描全部分类」列出不兼容文件')
      : '服务端缺少 ffmpeg 工具'}</div>`;
    return;
  }

  $('tcList').innerHTML = visible.map(x => {
    const canPick = x.status === 'pending' || x.status === 'failed';
    const tags = [];
    if (x.codec) tags.push(`<span class="tc-tag">${tcEsc(x.codec.toUpperCase())}</span>`);
    if (x.pixFmt) tags.push(`<span class="tc-tag">${tcEsc(x.pixFmt)}</span>`);
    if (x.width && x.height) tags.push(`<span class="tc-tag">${x.width}×${x.height}</span>`);
    if (x.bitrateMbps) tags.push(`<span class="tc-tag ${x.bitrateMbps > s.maxBitrateMbps ? 'warn' : ''}">${x.bitrateMbps} Mbps</span>`);
    if (x.audioCodec) tags.push(`<span class="tc-tag">${tcEsc(x.audioCodec.toUpperCase())}</span>`);
    (x.reasons || []).forEach(r => tags.push(`<span class="tc-tag warn">${tcEsc(r)}</span>`));
    if (x.status === 'done' && x.outputBytes) tags.push(`<span class="tc-tag ok">产物 ${fmtBytes(x.outputBytes)}</span>`);
    if (x.error) tags.push(`<span class="tc-tag warn" title="${tcEsc(x.error)}">${tcEsc(x.error.slice(0, 110))}</span>`);

    let actions = '';
    if (x.status === 'pending' || x.status === 'failed')
      actions = `<button class="btn primary sm" data-act="enqueue" data-key="${tcEsc(x.key)}">转化</button>`;
    else if (x.status === 'queued' || x.status === 'running')
      actions = `<button class="btn ghost sm" data-act="cancel" data-key="${tcEsc(x.key)}">取消</button>`;
    else if (x.status === 'done')
      actions = `<button class="btn ghost sm" data-act="retry" data-key="${tcEsc(x.key)}">重转</button>`;
    actions += `<button class="btn ghost sm" data-act="remove" data-key="${tcEsc(x.key)}">移除记录</button>`;

    const showBar = x.status === 'running' || x.status === 'queued' || x.status === 'done';
    return `<div class="tc-row">
      <input type="checkbox" data-pick="${tcEsc(x.key)}" ${canPick ? '' : 'disabled'} ${tcSelected.has(x.key) ? 'checked' : ''}>
      <div class="tc-main">
        <div class="tc-name">${tcEsc(x.relativePath)}</div>
        <div class="tc-sub">${tcEsc(x.categoryName)} · 原文件 ${fmtBytes(x.sourceBytes)} · ${tcStatusLabel(x.status)}</div>
        <div class="tc-tags">${tags.join('')}</div>
        ${showBar ? `<div class="tc-progress-row"><div class="tc-bar"><i style="width:${Math.min(100, Math.max(0, x.progress || 0))}%"></i></div><span class="tc-pct">${Math.round(x.progress || 0)}%</span></div>` : ''}
      </div>
      <div class="tc-actions">${actions}</div>
    </div>`;
  }).join('');
}

async function tcEnqueue(keys) {
  if (!keys.length) return;
  showMsg('tcMsg', '');
  try {
    const r = await api('/api/transcode/enqueue', { method: 'POST', body: { keys } });
    tcSelected.clear();
    tcState = r.state;
    renderTranscode();
    tcSchedulePoll();
    toast(r.queued ? `已加入转化队列 ${r.queued} 个文件` : '没有可加入的文件');
  } catch (err) { showMsg('tcMsg', err.message, true); }
}

$('tcScanBtn').onclick = () => withLoading($('tcScanBtn'), '扫描中，请稍后…', async () => {
  try {
    tcState = await api('/api/transcode/scan', { method: 'POST' });
    renderTranscode();
    tcSchedulePoll();
    toast(`扫描完成：待转化 ${tcState.pending} 个，已完成 ${tcState.done} 个`);
  } catch (err) { showMsg('tcMsg', err.message, true); }
}, 'tcMsg', '正在扫描全部分类，请稍后…');
$('tcRefreshBtn').onclick = () => loadTranscodeState();
$('tcBatchBtn').onclick = () => tcEnqueue((tcState?.items || []).filter(x => x.status === 'pending' || x.status === 'failed').map(x => x.key));
$('tcSelectedBtn').onclick = () => tcEnqueue([...tcSelected]);
$('tcFilter').onchange = () => renderTranscode();
$('tcSelectAll').onchange = () => {
  const pickable = (tcState?.items || []).filter(x => {
    const f = $('tcFilter').value;
    if (f === 'active') return false;
    if (f !== 'all' && x.status !== f) return false;
    return x.status === 'pending' || x.status === 'failed';
  }).map(x => x.key);
  tcSelected = $('tcSelectAll').checked ? new Set(pickable) : new Set();
  renderTranscode();
};
$('tcList').addEventListener('change', e => {
  const key = e.target.dataset?.pick;
  if (!key) return;
  if (e.target.checked) tcSelected.add(key); else tcSelected.delete(key);
  renderTranscode();
});
$('tcList').addEventListener('click', async e => {
  const btn = e.target.closest('button[data-act]');
  if (!btn) return;
  const key = btn.dataset.key, act = btn.dataset.act;
  try {
    if (act === 'enqueue' || act === 'retry') {
      if (act === 'retry') await tcDeleteItem(key, false);
      await tcEnqueue([key]);
    } else if (act === 'cancel') {
      tcState = await api('/api/transcode/cancel', { method: 'POST', body: { key } });
      renderTranscode(); tcSchedulePoll(); toast('已取消');
    } else if (act === 'remove') {
      if (!confirm('移除该文件的转码记录？已生成的 TV 兼容版也会一并删除（原始文件不受影响）。')) return;
      await tcDeleteItem(key, true);
      toast('已移除');
    }
  } catch (err) { showMsg('tcMsg', err.message, true); }
});
async function tcDeleteItem(key, deleteFile) {
  tcState = await api('/api/transcode/item', { method: 'DELETE', body: { key, deleteFile } });
  tcSelected.delete(key);
  renderTranscode(); tcSchedulePoll();
}

// 启动：尝试恢复登录态
(async () => {
  if (!token) return;
  try { me = await api('/api/auth/me'); enterApp(); }
  catch { logout(); }
})();
