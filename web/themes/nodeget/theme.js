import { renderProbePanel } from './probe-panel.js';
// nodeget theme - layout and interaction modelled on NodeGet-StatusShow; data via the SNM theme SDK.
import { createClient, fmt } from '/vendor/snm-client.js';

const client = createClient({ theme: document.documentElement.dataset.snmTheme || 'nodeget' });
const $ = (id) => document.getElementById(id);
const html = document.documentElement;

// ---------------------------------------------------------------- preferences
const VIEW_KEY = 'snm.nodeget.view', SORT_KEY = 'snm.nodeget.sort', THEME_KEY = 'snm.nodeget.theme';
let view = localStorage.getItem(VIEW_KEY) === 'table' ? 'table' : 'cards';
let sort = localStorage.getItem(SORT_KEY) || 'default';
let query = '', region = null;
let options = {};

const SORTS = [
  ['default', '默认'], ['name', '名称'], ['region', '地区'], ['cpu', 'CPU 占用'], ['mem', '内存占用'], ['disk', '磁盘占用'],
  ['netIn', '下行速度'], ['netOut', '上行速度'], ['traffic', '流量用量'], ['uptime', '在线时长'],
];

// ---------------------------------------------------------------- dark mode
function applyDark(mode) {
  const dark = mode === 'dark' || (mode !== 'light' && window.matchMedia('(prefers-color-scheme: dark)').matches);
  html.classList.toggle('dark', dark);
  redrawCharts();
}
$('theme-toggle').addEventListener('click', () => { const next = html.classList.contains('dark') ? 'light' : 'dark'; localStorage.setItem(THEME_KEY, next); applyDark(next); });
window.matchMedia('(prefers-color-scheme: dark)').addEventListener('change', () => applyDark(localStorage.getItem(THEME_KEY)));

// ---------------------------------------------------------------- navbar
window.addEventListener('scroll', () => $('nav').classList.toggle('stuck', window.scrollY > 60), { passive: true });
$('q').addEventListener('input', (e) => { query = e.target.value; renderList(); });

const sortList = $('sort-list');
function renderSortMenu() {
  sortList.innerHTML = SORTS.map(([v, l]) => `<button type="button" role="menuitem" data-sort="${v}"><span>${l}</span>${v === sort ? '<svg viewBox="0 0 24 24"><path d="m20 6-11 11-5-5"/></svg>' : ''}</button>`).join('');
  $('sort-label').textContent = (SORTS.find(([v]) => v === sort) || SORTS[0])[1];
}
renderSortMenu();
$('sort-btn').addEventListener('click', (e) => { e.stopPropagation(); const open = sortList.hidden; sortList.hidden = !open; $('sort-btn').setAttribute('aria-expanded', String(open)); });
sortList.addEventListener('click', (e) => { const b = e.target.closest('[data-sort]'); if (!b) return; sort = b.dataset.sort; localStorage.setItem(SORT_KEY, sort); renderSortMenu(); sortList.hidden = true; renderList(); });
document.addEventListener('click', () => { sortList.hidden = true; $('sort-btn').setAttribute('aria-expanded', 'false'); });
document.addEventListener('keydown', (e) => { if (e.key === 'Escape') { sortList.hidden = true; closeDetail(); } });

const seg = $('view-toggle');
function applyView() {
  seg.dataset.view = view;
  seg.querySelectorAll('button').forEach((b) => b.setAttribute('aria-pressed', String(b.dataset.view === view)));
  $('cards').hidden = view !== 'cards'; $('table').hidden = view !== 'table';
}
seg.addEventListener('click', (e) => { const b = e.target.closest('button[data-view]'); if (!b) return; view = b.dataset.view; localStorage.setItem(VIEW_KEY, view); applyView(); renderList(); });
applyView();

// ---------------------------------------------------------------- helpers
const loadCls = (p) => (p == null || !Number.isFinite(p)) ? 'na' : p >= 90 ? 'bad' : p >= 70 ? 'warn' : '';
const pctText = (p) => (p == null || !Number.isFinite(p)) ? '—' : `${p.toFixed(1)}%`;
const esc = (s) => String(s ?? '').replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
const dotCls = (l) => l.online ? 'on' : l.offline ? 'off' : '';
function specLine(n, site) {
  if (!site.showSpecs) return '';
  const parts = [];
  if (n.cores) parts.push(`${n.cores} 核`);
  if (n.memMb) parts.push(fmt.mb(n.memMb));
  if (n.diskMb) parts.push(fmt.mb(n.diskMb));
  return parts.join(' · ');
}
function memText(n, l) { return n.memMb ? `${fmt.mb(Math.round(n.memMb * l.memPct / 100))} / ${fmt.mb(n.memMb)}` : ''; }
function diskText(n, l) { return n.diskMb ? `${fmt.mb(Math.round(n.diskMb * l.diskPct / 100))} / ${fmt.mb(n.diskMb)}` : ''; }
function trafficText(n, l, site) {
  if (!site.showTraffic) return '';
  return n.tLimit > 0 ? `${fmt.bytes(l.tUsed)} / ${fmt.bytes(n.tLimit)}` : fmt.bytes(l.tUsed);
}

// ---------------------------------------------------------------- filtering / sorting
function regionsOf(nodes) {
  const m = new Map();
  for (const n of nodes) { const cc = (n.cc || '').toUpperCase(); if (/^[A-Z]{2}$/.test(cc)) m.set(cc, (m.get(cc) || 0) + 1); }
  return [...m.entries()].map(([code, count]) => ({ code, count })).sort((a, b) => b.count - a.count || a.code.localeCompare(b.code));
}
function visible(state) {
  const regs = regionsOf(state.nodes);
  const rank = new Map(regs.map((r, i) => [r.code, i]));
  if (region && !regs.some(r => r.code === region)) region = null;
  let arr = state.nodes.slice();
  if (region) arr = arr.filter((n) => (n.cc || '').toUpperCase() === region);
  const q = query.trim().toLowerCase();
  if (q) arr = arr.filter((n) => `${n.name} ${n.cc} ${fmt.country(n.cc)}`.toLowerCase().includes(q));
  const num = (v) => (Number.isFinite(v) ? v : -Infinity);
  arr.sort((a, b) => {
    if (a.live.online !== b.live.online) return a.live.online ? -1 : 1;
    const la = a.live, lb = b.live; let c = 0;
    switch (sort) {
      case 'name': c = a.name.localeCompare(b.name, 'zh'); break;
      case 'region': c = (rank.get((a.cc || '').toUpperCase()) ?? Infinity) - (rank.get((b.cc || '').toUpperCase()) ?? Infinity); break;
      case 'cpu': c = num(lb.cpuPct) - num(la.cpuPct); break;
      case 'mem': c = num(lb.memPct) - num(la.memPct); break;
      case 'disk': c = num(lb.diskPct) - num(la.diskPct); break;
      case 'netIn': c = num(lb.rx) - num(la.rx); break;
      case 'netOut': c = num(lb.tx) - num(la.tx); break;
      case 'traffic': c = num(lb.tUsed) - num(la.tUsed); break;
      case 'uptime': c = num(lb.up) - num(la.up); break;
      default: c = a.order - b.order;
    }
    return c || a.name.localeCompare(b.name, 'zh');
  });
  return { arr, regs };
}

// ---------------------------------------------------------------- render: chips, cards, table
function renderRegions(regs, total) {
  const el = $('regions');
  el.hidden = regs.length === 0;
  el.innerHTML = [`<button type="button" class="chip ${region === null ? 'on' : ''}" data-cc=""><span>全部</span><small>${total}</small></button>`]
    .concat(regs.map((r) => `<button type="button" class="chip ${region === r.code ? 'on' : ''}" data-cc="${r.code}"><span class="flag" style="font-size:14px">${fmt.flag(r.code)}</span><span>${esc(fmt.country(r.code) || r.code)}</span><small>${r.count}</small></button>`)).join('');
}
$('regions').addEventListener('click', (e) => { const b = e.target.closest('[data-cc]'); if (!b) return; region = b.dataset.cc || null; renderList(); });

function metric(label, pct, sub) {
  return `<div class="metric"><div class="row"><span>${label}</span><span>${pctText(pct)}</span></div><div class="bar"><i class="${loadCls(pct)}" style="width:${Math.min(100, Math.max(0, pct || 0))}%"></i></div>${sub ? `<div class="sub" title="${esc(sub)}">${esc(sub)}</div>` : ''}</div>`;
}

const osIcons = new Set('debian ubuntu windows alpinelinux rockylinux almalinux centos redhat fedora archlinux linuxmint opensuse linux'.split(' '));
function regionHtml(n, site) {
  // Older SDKs may carry a label but no icon key. Never use agent text as a URL.
  const legacyKey = (n.os || '').toLowerCase().split(/[ \/]/, 1)[0];
  const key = osIcons.has(n.osIcon) ? n.osIcon : osIcons.has(legacyKey) ? legacyKey : 'system';
  const label = (site.showOs ?? site.showSpecs) && n.os ? `<span class="os-badge" role="img" aria-label="操作系统：${esc(n.os)}"><svg aria-hidden="true" focusable="false" viewBox="0 0 24 24"><use href="os-icons.svg#${key}"/></svg></span>` : '';
  return `<span class="node-region"><span class="flag" title="${esc(fmt.country(n.cc))}">${fmt.flag(n.cc)}</span>${label}</span>`;
}

function cardHtml(n, site, now) {
  const l = n.live;
  const spec = specLine(n, site);
  const traffic = trafficText(n, l, site);
  return `<article class="card node ${l.online ? '' : 'off'}" data-id="${n.id}" tabindex="0" role="button">
    <div class="node-head"><span class="dot ${dotCls(l)}"></span><span class="status-word">${l.online ? '在线' : l.offline ? '离线' : '待上报'}</span><span class="node-name" title="${esc(n.name)}">${esc(n.name)}</span>${regionHtml(n, site)}</div>
    ${spec ? `<div class="node-sub">${esc(spec)}</div>` : ''}
    <div class="metrics">${metric('CPU', l.cpuPct)}${metric('内存', l.memPct, (site.showSpecs ? memText(n, l) : ''))}${metric('磁盘', l.diskPct, (site.showSpecs ? diskText(n, l) : ''))}</div>
    <div class="node-foot">
      <div class="l"><span><svg viewBox="0 0 24 24"><path d="M12 5v14M5 12l7 7 7-7"/></svg>${fmt.bps(l.rx)}</span><span><svg viewBox="0 0 24 24"><path d="M12 19V5M5 12l7-7 7 7"/></svg>${fmt.bps(l.tx)}</span>${traffic ? `<span class="monthly" title="本月流量">本月 ${traffic}${l.trafficPct != null ? ` (${l.trafficPct.toFixed(0)}%)` : ''}</span>` : ''}</div>
      <div class="l"><span><svg viewBox="0 0 24 24"><circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/></svg>${l.up ? fmt.duration(l.up) : '—'}</span><span class="r" data-age>${l.ts ? fmt.ago(l.ts, now) : (l.unknown ? '等待上报' : '')}</span></div>
    </div>
  </article>`;
}

function cellbar(p, hint) { return `<div class="cellbar" title="${esc(hint || '')}"><div class="bar"><i class="${loadCls(p)}" style="width:${Math.min(100, Math.max(0, p || 0))}%"></i></div><span>${pctText(p)}</span></div>`; }
function rowHtml(n, site, now) {
  const l = n.live;
  return `<tr class="${l.online ? '' : 'off'}" data-id="${n.id}">
    <td><span class="dot ${dotCls(l)}"></span></td>
    <td class="name"><button type="button" class="row-link">${esc(n.name)}</button></td>
    <td class="c">${regionHtml(n, site)}</td>
    <td>${specLine(n, site) ? `<span class="badge">${esc(specLine(n, site))}</span>` : '<span class="muted">—</span>'}</td>
    <td>${cellbar(l.cpuPct)}</td><td>${cellbar(l.memPct, (site.showSpecs ? memText(n, l) : ''))}</td><td>${cellbar(l.diskPct, (site.showSpecs ? diskText(n, l) : ''))}</td>
    <td class="mono">${fmt.bps(l.rx)}</td><td class="mono">${fmt.bps(l.tx)}</td>
    <td class="mono">${trafficText(n, l, site) || '—'}</td>
    <td class="mono muted" data-age>${l.ts ? fmt.ago(l.ts, now) : '—'}</td>
  </tr>`;
}

// A single viewport tooltip avoids clipping inside the scrollable table. Keep node identity, not a stale element, across heartbeats.
const osTip = $('os-tip');
let tipId = null;
const listRoot = () => $(view === 'cards' ? 'cards' : 'rows');
const rowId = el => el?.closest('[data-id]')?.dataset.id;
function hideOsTip() { tipId = null; osTip.hidden = true; osTip.textContent = ''; }
function positionOsTip() {
  if (!tipId) return;
  const badge = listRoot().querySelector(`[data-id="${tipId}"] .os-badge`);
  if (!badge || listRoot().closest('[inert]') || !(client.state.site.showOs ?? client.state.site.showSpecs)) return hideOsTip();
  const box = badge.getBoundingClientRect();
  if (!box.width || box.bottom < 0 || box.top > innerHeight) return hideOsTip();
  osTip.textContent = badge.getAttribute('aria-label'); osTip.hidden = false;
  const { width, height } = osTip.getBoundingClientRect();
  osTip.style.left = `${Math.max(6, Math.min(innerWidth - width - 6, box.left + (box.width - width) / 2))}px`;
  osTip.style.top = `${box.top >= height + 6 ? box.top - height - 5 : box.bottom + 5}px`;
}
for (const root of [$('cards'), $('rows')]) {
  root.addEventListener('pointerover', e => { const badge = e.target.closest('.os-badge'); if (badge) { tipId = rowId(badge); positionOsTip(); } });
  root.addEventListener('pointerout', e => { const badge = e.target.closest('.os-badge'); if (badge && !badge.contains(e.relatedTarget)) hideOsTip(); });
  root.addEventListener('focusin', e => { tipId = rowId(e.target); positionOsTip(); });
  root.addEventListener('focusout', hideOsTip);
}
window.addEventListener('scroll', positionOsTip, true);
window.addEventListener('resize', positionOsTip);
document.addEventListener('keydown', e => { if (e.key === 'Escape') hideOsTip(); });
function afterRowsChanged(focusedId, previousTip) {
  if (focusedId) {
    const row = listRoot().querySelector(`[data-id="${focusedId}"]`);
    const target = view === 'cards' ? row : row?.querySelector('.row-link');
    if (target && target !== document.activeElement) target.focus({ preventScroll: true });
  }
  tipId = previousTip; if (tipId) positionOsTip(); else hideOsTip();
}
let lastVisibleIds = [];
const rowCache = new Map();
let cachedView = view, deferredLive = false;
const setText = (el, text) => { if (el && el.textContent !== String(text)) el.textContent = text; };
function setTail(el, text) {
  if (!el) return;
  const tail = el.lastChild;
  if (tail?.nodeType === Node.TEXT_NODE) { if (tail.nodeValue !== text) tail.nodeValue = text; }
  else el.append(document.createTextNode(text));
}
function cacheRow(el, signature) {
  const card = view === 'cards';
  const metrics = [...el.querySelectorAll(card ? '.metric' : '.cellbar')].map(m => ({
    value: m.querySelector(card ? '.row span:last-child' : ':scope > span'), bar: m.querySelector('.bar i'), sub: m.querySelector('.sub'), root: m,
  }));
  const lines = card ? el.querySelectorAll('.node-foot .l') : null;
  return { el, signature, metrics, dot: el.querySelector('.dot'), status: el.querySelector('.status-word'), age: el.querySelector('[data-age]'),
    rx: card ? lines[0].children[0] : el.children[7], tx: card ? lines[0].children[1] : el.children[8],
    traffic: card ? el.querySelector('.monthly') : el.children[9], up: card ? lines[1].children[0] : null };
}
function showCounts(state) {
  setText($('online-count'), state.nodes.filter(n => n.live.online).length);
  setText($('total-count'), `/ ${state.nodes.length}`);
}
function renderList() {
  const focusedId = rowId(document.activeElement), previousTip = tipId;
  const state = client.state;
  const { arr, regs } = visible(state);
  renderRegions(regs, state.nodes.length);
  showCounts(state);
  const now = Date.now(), root = listRoot();
  const st = $('state');
  if (!state.nodes.length) { st.hidden = false; st.textContent = state.connection === 'connected' ? '暂无节点' : '连接后端中…'; }
  else if (!arr.length) { st.hidden = false; st.textContent = '没有匹配的节点'; }
  else st.hidden = true;
  lastVisibleIds = arr.map(n => n.id);
  const inactive = $(view === 'cards' ? 'rows' : 'cards');
  if (inactive.firstChild) inactive.replaceChildren();
  if (cachedView !== view) { rowCache.clear(); root.replaceChildren(); cachedView = view; }
  const keep = new Set(lastVisibleIds);
  for (const [id, row] of rowCache) if (!keep.has(id)) { row.el.remove(); rowCache.delete(id); }
  let cursor = root.firstChild;
  for (const n of arr) {
    // Metadata/visibility changes rebuild only that row; live updates never replace its DOM.
    const signature = JSON.stringify([n.name,n.cc,n.os,n.osIcon,n.cores,n.memMb,n.diskMb,n.tLimit,state.site.showSpecs,state.site.showTraffic]);
    let row = rowCache.get(n.id);
    if (!row || row.signature !== signature) {
      const template = document.createElement('template');
      template.innerHTML = view === 'cards' ? cardHtml(n,state.site,now) : rowHtml(n,state.site,now);
      const el = template.content.firstElementChild;
      if (row) { if (row.el === cursor) cursor = el; row.el.replaceWith(el); }
      row = cacheRow(el, signature); rowCache.set(n.id,row);
    }
    if (row.el !== cursor) root.insertBefore(row.el, cursor);
    cursor = row.el.nextSibling;
    patchNode(n.id, now);
  }
  $('cards').hidden = view !== 'cards' || !arr.length; $('table').hidden = view !== 'table' || !arr.length;
  afterRowsChanged(focusedId, previousTip);
}
function patchNode(id, now = Date.now()) {
  const n = client.state.byId.get(id), row = rowCache.get(id);
  if (!n || !row) return;
  const l = n.live, site = client.state.site;
  row.el.classList.toggle('off', !l.online);
  row.dot.className = `dot ${dotCls(l)}`;
  setText(row.status, l.online ? '在线' : l.offline ? '离线' : '待上报');
  const percentages = [l.cpuPct,l.memPct,l.diskPct];
  const hints = ['', site.showSpecs ? memText(n,l) : '', site.showSpecs ? diskText(n,l) : ''];
  row.metrics.forEach((m,i) => {
    const p = percentages[i], width = `${Math.min(100, Math.max(0,p || 0))}%`, cls = loadCls(p);
    setText(m.value,pctText(p));
    if (m.bar.style.width !== width) m.bar.style.width = width;
    if (m.bar.className !== cls) m.bar.className = cls;
    if (view === 'cards') { if (m.sub) { setText(m.sub,hints[i]); m.sub.title = hints[i]; } }
    else m.root.title = hints[i];
  });
  if (view === 'cards') {
    setTail(row.rx,fmt.bps(l.rx)); setTail(row.tx,fmt.bps(l.tx)); setTail(row.up,l.up ? fmt.duration(l.up) : '—');
    setText(row.traffic,`本月 ${trafficText(n,l,site)}${l.trafficPct != null ? ` (${l.trafficPct.toFixed(0)}%)` : ''}`);
  } else {
    setText(row.rx,fmt.bps(l.rx)); setText(row.tx,fmt.bps(l.tx)); setText(row.traffic,trafficText(n,l,site) || '—');
  }
  setText(row.age,l.ts ? fmt.ago(l.ts,now) : view === 'cards' ? (l.unknown ? '等待上报' : '') : '—');
}

// open detail from cards/rows
function openFrom(e) { const el = e.target.closest('[data-id]'); if (el) openDetail(Number(el.dataset.id)); }
$('cards').addEventListener('click', openFrom);
$('cards').addEventListener('keydown', (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); openFrom(e); } });
$('rows').addEventListener('click', openFrom);

// ---------------------------------------------------------------- detail overlay
let detailId = null;
function showDetail(id) {
  hideOsTip();
  detailId = id; $('detail').hidden = false;
  for (const el of document.querySelectorAll('body > header, body > main, body > footer')) el.inert = true;
  document.body.style.overflow = 'hidden'; renderDetail(); $('detail-back').focus();
}
function openDetail(id) {
  if (!client.state.byId.has(id)) return;
  if (location.hash !== `#${id}`) history.pushState({ nodegetDetail: true }, '', `#${id}`);
  showDetail(id);
}
function hideDetail() {
  const id = detailId; detailId = null; $('detail').hidden = true; document.body.style.overflow = '';
  // A closed dialog no longer receives node updates. Do not retain its last public specs or billable usage.
  $('d-stats').replaceChildren(); $('d-traffic').replaceChildren(); $('d-traffic').hidden = true;
  for (const el of document.querySelectorAll('body > header, body > main, body > footer')) el.inert = false;
  document.querySelector(view === 'cards' ? `#cards [data-id="${id}"]` : `#rows [data-id="${id}"] button`)?.focus({preventScroll:true});
}
function closeDetail() {
  if (detailId === null) return;
  hideDetail();
  if (history.state?.nodegetDetail) history.back();
  else if (location.hash) history.replaceState(null, '', location.pathname + location.search);
}
$('detail-back').addEventListener('click', closeDetail);
window.addEventListener('popstate', () => {
  const id = Number(location.hash.slice(1));
  if (id && client.state.byId.has(id)) showDetail(id); else if (detailId !== null) hideDetail();
});

function stat(k, v, s) { return `<div class="stat"><div class="k">${esc(k)}</div><div class="v">${esc(v)}</div>${s ? `<div class="s">${esc(s)}</div>` : ''}</div>`; }
function renderDetail() {
  const n = client.state.byId.get(detailId);
  if (!n) { closeDetail(); return; }
  const l = n.live, now = Date.now(), site = client.state.site;
  renderProbePanel($('d-probes'), n, site.showProbes);
  $('d-dot').className = `dot ${dotCls(l)}`;
  $('d-name').textContent = n.name;
  $('d-flag').textContent = fmt.flag(n.cc); $('d-flag').title = fmt.country(n.cc);
  $('d-age').textContent = l.ts ? `更新于 ${fmt.ago(l.ts, now)}` : '等待上报';
  $('d-stats').innerHTML = [
    stat('状态', l.online ? '在线' : l.offline ? '离线' : '未知', l.offline && l.ts ? `离线 ${fmt.duration((now - l.ts) / 1000)}` : ''),
    stat('在线时长', l.up ? fmt.duration(l.up) : '—'),
    stat('CPU', pctText(l.cpuPct), site.showSpecs && n.cores ? `${n.cores} 核` : ''),
    stat('内存', pctText(l.memPct), (site.showSpecs ? memText(n, l) : '')),
    stat('磁盘', pctText(l.diskPct), (site.showSpecs ? diskText(n, l) : '')),
    stat('下行 / 上行', `${fmt.bps(l.rx)} / ${fmt.bps(l.tx)}`),
    site.showTraffic ? stat('本月流量', fmt.bytes(l.tUsed), n.tLimit > 0 ? `限额 ${fmt.bytes(n.tLimit)} · ${(l.trafficPct || 0).toFixed(1)}%` : '不限') : '',
    (site.showOs ?? site.showSpecs) && n.os ? stat('操作系统', n.os) : '',
    stat('地区', `${fmt.flag(n.cc)} ${fmt.country(n.cc) || '—'}`),
  ].join('');
  $('d-cpu-now').textContent = pctText(l.cpuPct);
  $('d-mem-now').textContent = pctText(l.memPct);
  $('d-net-now').textContent = `↓ ${fmt.bps(l.rx)} ↑ ${fmt.bps(l.tx)}`;
  const tr = $('d-traffic');
  if (site.showTraffic && n.tLimit > 0) {
    const p = Math.min(100, l.trafficPct || 0);
    tr.hidden = false;
    tr.innerHTML = `<div class="traffic-row"><span>本月流量</span><span class="mono">${fmt.bytes(l.tUsed)} / ${fmt.bytes(n.tLimit)} · ${p.toFixed(1)}%</span></div><div class="bar" style="height:8px"><i class="${loadCls(p)}" style="width:${p}%"></i></div>`;
  } else { tr.replaceChildren(); tr.hidden = true; }
  redrawCharts();
}

// ---------------------------------------------------------------- charts (area / line on canvas)
function drawSeries(canvas, series, { max, unit, area = true } = {}) {
  const rect = canvas.getBoundingClientRect(); if (!rect.width) return;
  const dpr = window.devicePixelRatio || 1, w = Math.floor(rect.width), h = Math.floor(rect.height);
  if (canvas.width !== w * dpr || canvas.height !== h * dpr) { canvas.width = w * dpr; canvas.height = h * dpr; }
  const ctx = canvas.getContext('2d'); ctx.setTransform(dpr, 0, 0, dpr, 0, 0); ctx.clearRect(0, 0, w, h);
  const dark = html.classList.contains('dark');
  const grid = dark ? 'rgba(255,255,255,.08)' : 'rgba(15,23,42,.08)';
  const padL = 40, padR = 8, padT = 8, padB = 18, iw = w - padL - padR, ih = h - padT - padB;
  const points = 60;
  let top = max;
  if (top == null) { top = 1; for (const s of series) for (const v of s.data) top = Math.max(top, v); top *= 1.1; }
  ctx.strokeStyle = grid; ctx.lineWidth = 1; ctx.fillStyle = dark ? 'rgba(255,255,255,.45)' : 'rgba(15,23,42,.45)'; ctx.font = '10px ui-monospace, monospace'; ctx.textAlign = 'right';
  for (let i = 0; i <= 4; i++) { const y = padT + ih - (ih * i) / 4; ctx.beginPath(); ctx.moveTo(padL, y + .5); ctx.lineTo(w - padR, y + .5); ctx.stroke(); ctx.fillText(unit(top * i / 4), padL - 6, y + 3); }
  for (const s of series) {
    const d = s.data; if (!d.length) continue;
    const x = (i) => padL + ((points - d.length + i) / (points - 1)) * iw;
    const y = (v) => padT + ih - (Math.min(top, Math.max(0, v)) / top) * ih;
    if (area) { ctx.beginPath(); ctx.moveTo(x(0), padT + ih); d.forEach((v, i) => ctx.lineTo(x(i), y(v))); ctx.lineTo(x(d.length - 1), padT + ih); ctx.closePath(); ctx.fillStyle = s.color.replace(')', ',.18)').replace('rgb(', 'rgba('); ctx.fill(); }
    ctx.beginPath(); d.forEach((v, i) => (i ? ctx.lineTo(x(i), y(v)) : ctx.moveTo(x(i), y(v)))); ctx.strokeStyle = s.color; ctx.lineWidth = 1.6; ctx.setLineDash(s.dash || []); ctx.stroke(); ctx.setLineDash([]);
  }
  ctx.textAlign = 'left'; ctx.fillText('最近 2 分钟', padL, h - 4);
}
function redrawCharts() {
  if (detailId === null || $('detail').hidden) return;
  const n = client.state.byId.get(detailId); if (!n) return;
  const memPct = n.hist.mem.map(v => v / 10);
  drawSeries($('c-cpu'), [{ data: n.hist.cpu.map((v) => v / 10), color: 'rgb(59,130,246)' }], { max: 100, unit: (v) => `${v.toFixed(0)}%` });
  drawSeries($('c-mem'), [{ data: memPct, color: 'rgb(16,185,129)' }], { max: 100, unit: (v) => `${v.toFixed(0)}%` });
  drawSeries($('c-net'), [{ data: n.hist.rx, color: 'rgb(59,130,246)' }, { data: n.hist.tx, color: 'rgb(168,85,247)', dash: [4, 3] }], { unit: (v) => fmt.bps(v), area: false });
}
window.addEventListener('resize', redrawCharts);

// ---------------------------------------------------------------- SDK events
client.on('probes',(s,id) => { if(detailId === id) renderProbePanel($('d-probes'),s.byId.get(id),s.site.showProbes); });
client.on('site', (site) => {
  if(detailId !== null) renderProbePanel($('d-probes'),client.state.byId.get(detailId),site.showProbes);
  options = site.options || {};
  $('site-name').textContent = options.siteName || site.title;
  document.title = options.siteName || site.title;
  $('logo').src = options.logo || 'logo.svg';
  $('subtitle').textContent = site.subtitle; $('subtitle').hidden = !site.subtitle;
  $('footer-text').textContent = options.footer || '';
  $('footer-text').hidden = !options.footer;
  $('footer-brand').hidden = Boolean(options.footer);
  document.querySelector('[data-app-version]').textContent = site.version ? `v${site.version}` : '';
  if (options.defaultView && !localStorage.getItem(VIEW_KEY)) { view = options.defaultView === 'table' ? 'table' : 'cards'; applyView(); }
});
client.on('snapshot', () => { renderList(); if (detailId !== null) renderDetail(); });
client.on('nodes', () => { renderList(); if (detailId !== null) renderDetail(); });
client.on('update', (state, ids) => {
  if (document.hidden) { deferredLive = true; return; }
  showCounts(state);
  const next = visible(state).arr.map(n => n.id);
  if (next.length !== lastVisibleIds.length || next.some((id, i) => id !== lastVisibleIds[i])) renderList();
  else { const now = Date.now(); ids.forEach(id => patchNode(id, now)); if (tipId) positionOsTip(); }
  if (detailId !== null && ids.includes(detailId)) renderDetail();
});
client.on('tick', (now, state) => {
  if (document.hidden) return;
  for (const [id,row] of rowCache) { const n = state.byId.get(id); if (n?.live.ts) setText(row.age,fmt.ago(n.live.ts,now)); }
  if (detailId !== null) { const n = state.byId.get(detailId); if (n && n.live.ts) $('d-age').textContent = `更新于 ${fmt.ago(n.live.ts, now)}`; }
});
document.addEventListener('visibilitychange', () => {
  if (!document.hidden && deferredLive) { deferredLive = false; renderList(); if (detailId !== null) renderDetail(); }
});
client.on('connection', ({ status }) => {
  const el = $('conn');
  el.className = 'conn ' + (status === 'connected' ? 'ok' : 'bad');
  el.textContent = { connected: '实时连接正常', connecting: '连接中…', reconnecting: '连接中断,正在重连…', disconnected: '已断开,重试中…' }[status] || status;
  if (status !== 'connected' && !client.state.nodes.length) renderList();
});

// deep link (#id) after the first snapshot
client.on('snapshot', function once() { client.off('snapshot', once); const id = Number(location.hash.slice(1)); if (id && client.state.byId.has(id)) openDetail(id); });
applyDark(localStorage.getItem(THEME_KEY));
client.start();
