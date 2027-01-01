import { createClient, fmt } from '/vendor/snm-client.js';
import { renderProbePanel } from './probe-panel.js';
import { icon } from './icons.js';
import { present, elapsed, matching, orders } from './data.js';
import { summary, shell, content, details, filters } from './views.js';
import { hover } from './charts.js';

const client = createClient({ theme: 'default' }),
  state = client.state;
const $ = (s) => document.querySelector(s),
  app = $('#app');
const colors = matchMedia('(prefers-color-scheme: dark)');
const views = {
  cards: ['layout-grid', '晴岚 · 节点卡片'],
  map: ['map', '夜航 · 地图列表'],
  detail: ['panel-left', '刻度 · 节点详情'],
};
const search = () => ({ query: '', order: 0, filter: 'all', region: '' });
const listState = search(),
  railState = search();
const ui = () => (view === 'detail' ? railState : listState);
let view = 'cards',
  selected = null,
  back = 'cards',
  mounted = '',
  ready = false,
  frame = 0,
  refreshAll = true,
  hoverAt = null;
const records = new Map(),
  buttons = new Map(),
  dirty = new Set();
const preferred = {};
function color() {
  const key = view === 'map' ? 'snm-map-theme' : 'snm-theme';
  let pref = preferred[key];
  try {
    pref = pref || localStorage.getItem(key);
  } catch {}
  const dark = pref === 'dark' || (pref !== 'light' && (view === 'map' || colors.matches));
  document.body.classList.toggle('dark', dark);
  document.body.classList.toggle('light', !dark);
  const toggle = $('#theme-toggle');
  toggle.innerHTML = icon(dark ? 'sun' : 'moon', 18);
  toggle.title = dark ? '切换浅色' : '切换深色';
  toggle.setAttribute('aria-pressed', dark);
}
function setColor() {
  const key = view === 'map' ? 'snm-map-theme' : 'snm-theme';
  preferred[key] = document.body.classList.contains('dark') ? 'light' : 'dark';
  try {
    localStorage.setItem(key, preferred[key]);
  } catch {}
  color();
}
colors.addEventListener('change', color);
function fsButton() {
  const el = $('#fullscreen');
  el.hidden = !document.fullscreenEnabled;
  el.innerHTML = icon(document.fullscreenElement ? 'minimize' : 'maximize', 18);
}
document.addEventListener('fullscreenchange', fsButton);
fsButton();
$('.views').innerHTML = Object.entries(views)
  .map(
    ([k, [symbol, title]]) =>
      `<button data-view="${k}" title="${title}" aria-label="${title}">${icon(symbol, 17.5)}</button>`,
  )
  .join('');
function header() {
  const s = state.site,
    o = s.options || {};
  const title = $('#site-title'), english = s.title === 'Lightning Monitor';
  title.textContent = document.title = s.title || '闪电监控';
  title.lang = english ? 'en' : document.documentElement.lang;
  $('#site-subtitle').textContent = s.subtitle || (english ? '闪电监控' : 'Lightning Monitor');
  $('.brand').title = [s.title, s.subtitle].filter(Boolean).join(' · ');
  $('#clock').hidden = o.showClock === false;
  $('footer').hidden = o.showFooter === false;
  $('[data-app-version]').textContent = s.version ? `v${s.version}` : '';
  const style = document.body.style;
  if (typeof o.accent === 'string' && CSS.supports('color', o.accent))
    style.setProperty('--accent', o.accent);
  else style.removeProperty('--accent');
  style.setProperty('--card-min', Math.min(620, Math.max(305, Number(o.columns) || 350)) + 'px');
  if (s.showCountry === false) listState.region = '';
  if (s.showProbes === false) {
    for (const u of [listState, railState]) if (u.order === 2) u.order = 0;
  }
}
// The SDK connection status describes transport only. Deltas never confirm a full resync.
let synced = false, lastConfirmed = 0, syncEpoch = 0, retryTimer = 0, retryStep = 0;
const retryDelays = [2000, 5000, 10000, 30000];
function resetSyncTimers() {
  syncEpoch++;
  clearTimeout(retryTimer);
  retryTimer = retryStep = 0;
}
function retrySnapshot() {
  if (synced || state.connection !== 'connected' || retryTimer || !client.refresh) return;
  const epoch = syncEpoch;
  const delay = retryDelays[Math.min(retryStep++, retryDelays.length - 1)];
  retryTimer = setTimeout(async () => {
    try {
      await client.refresh();
    } catch {
      // Keep the warning until an actual snapshot arrives, including a server push.
    } finally {
      if (epoch === syncEpoch) {
        retryTimer = 0;
        retrySnapshot();
      }
    }
  }, delay + Math.random() * 500);
}
function connection() {
  let status = state.connection;
  if (status === 'connected' && !synced) {
    status = ready ? 'stale' : 'syncing';
    retrySnapshot();
  }
  const msg = {
    connecting: '正在连接', connected: '实时更新', reconnecting: '正在重连',
    disconnected: '连接中断', syncing: '等待同步', stale: '数据已过期',
  }[status] || '未连接';
  $('#conn-status').textContent = msg;
  $('.fresh').dataset.status = status;
  $('.fresh').title = msg;
  const banner = $('#banner');
  banner.hidden = !['reconnecting', 'disconnected', 'stale'].includes(status);
  banner.textContent = banner.hidden ? '' : status === 'stale'
    ? '连接已恢复，正在等待完整快照。当前数据可能已过期。'
    : `${msg}，${ready ? '显示的是最后收到的数据' : '尚未收到监控数据'}。`;
  if (!ready && app.firstElementChild) app.firstElementChild.textContent = `${msg}…`;
}
function clock() {
  $('#clock').textContent = fmt.clock();
  const updated = synced ? state.lastUpdate : lastConfirmed;
  $('#updated').textContent = updated ? '最后更新 ' + fmt.ago(updated) : '';
  for (const t of document.querySelectorAll('[data-time]')) {
    const n = records.get(+t.dataset.time);
    if (n?.status === 'off') t.textContent = '离线 ' + elapsed(n);
  }
}
function route() {
  const hash = location.hash.slice(1),
    node = hash.match(/^node\/(\d+)$/);
  const next = node
    ? 'detail'
    : hash === 'map' || (!hash && state.site.options?.view === 'map')
      ? 'map'
      : 'cards';
  if (next === 'detail' && view !== 'detail') back = view;
  if (node) {
    selected = Number(node[1]);
    if (
      !records.has(selected) ||
      !records.get(selected).search.includes(railState.query.trim().toLowerCase())
    )
      railState.query = '';
  }
  if (next !== 'detail') back = next;
  view = next;
  hoverAt = null;
  window.scrollTo(0, 0);
  schedule();
}
function go(next, id = selected) {
  if (next === 'detail' && id == null) id = state.nodes[0]?.id;
  if (next === 'detail' && id == null) return;
  const hash = next === 'detail' ? `#node/${id}` : `#${next}`;
  if (hash !== location.hash) location.hash = hash;
  else route();
}
function mount(key) {
  mounted = key;
  buttons.clear();
  document.body.className = `${view}-view`;
  color();
  for (const b of document.querySelectorAll('[data-view]')) {
    b.classList.toggle('on', b.dataset.view === view);
    b.setAttribute('aria-pressed', b.dataset.view === view);
  }
  app.innerHTML = shell(view, ui(), state.site);
  if (state.site.showProbes === false) $('[data-order="2"]').hidden = true;
  if (ui().query && view !== 'detail') $('.tools').classList.add('open');
}
function replaceMarkup(el, html) {
  if (el._markup !== html) {
    el.innerHTML = html;
    el._markup = html;
  }
}
function drawList(nodes, changed) {
  const root = $('#results'),
    detail = view === 'detail',
    visible = matching(nodes, ui(), detail),
    ids = new Set(visible.map((n) => n.id));
  for (const [id, b] of buttons)
    if (!ids.has(id)) {
      b.remove();
      buttons.delete(id);
    }
  if (!visible.length) {
    if (!root.querySelector('.nothing'))
      root.insertAdjacentHTML(
        'beforeend',
        `<div class="nothing">${icon('search', 20)}${nodes.length ? '没有匹配的节点<button data-action="reset">清除筛选</button>' : '暂无公开节点'}</div>`,
      );
    return;
  }
  root.querySelector('.nothing')?.remove();
  let cursor = view === 'map' ? root.querySelector('.thead').nextElementSibling : root.firstElementChild;
  for (const n of visible) {
    let btn = buttons.get(n.id),
      fresh = !btn;
    if (fresh) {
      btn = document.createElement('button');
      btn.dataset.node = String(n.id);
      buttons.set(n.id, btn);
    }
    const active = detail && selected === n.id;
    btn.className = [
      detail ? 'item' : view === 'map' ? 'tr' : 'tile',
      n.online ? '' : 'offline',
      n.status,
      active ? 'current' : '',
    ].join(' ');
    if (detail) btn.setAttribute('aria-pressed', active);
    if (fresh || changed.has(n.id)) {
      btn.setAttribute(
        'aria-label',
        n.name + ' · ' + { on: '在线', off: '离线', wait: '等待上报' }[n.status],
      );
      replaceMarkup(btn, content(n, view, state.site));
      if (view === 'cards') {
        const panel = btn.querySelector('[data-ping-panel]');
        // A compact first route stays visible in the overview. Details show every route.
        renderProbePanel(panel, { id: n.id, probes: n.probes.slice(0, 1) }, n.online && n.probes.length > 0);
        panel.removeAttribute('title');
        if (n.probes.length > 1) panel.title = `共 ${n.probes.length} 条线路，点击查看全部`;
      }
    }
    if (btn !== cursor) root.insertBefore(btn, cursor);
    cursor = btn.nextElementSibling;
  }
}
function draw() {
  frame = 0;
  if (!ready || document.hidden) return;
  const site = state.site;
  if (refreshAll) {
    records.clear();
    for (const node of state.nodes) dirty.add(node.id);
    refreshAll = false;
  }
  for (const id of dirty) {
    const node = state.byId.get(id);
    if (node) records.set(id, present(node, site));
  }
  const nodes = state.nodes.map((node) => records.get(node.id));
  if (selected != null && !records.has(selected)) {
    selected = null;
    if (view === 'detail') {
      view = back;
      const u = new URL(location.href);
      u.hash = view;
      history.replaceState(null, '', u.href);
    }
  }
  if (listState.region && !nodes.some((n) => n.cc === listState.region)) listState.region = '';
  if (view === 'detail' && selected == null) selected = nodes[0]?.id;
  if (view === 'detail' && !nodes.length) view = back;
  const key = [view, site.showTraffic, site.showProbes].join(':');
  if (key !== mounted) mount(key);
  $('[data-view="detail"]').disabled = !nodes.length;
  if (view === 'detail') {
    const n = records.get(selected);
    if ($('.query input').value !== railState.query) $('.query input').value = railState.query;
    replaceMarkup(
      $('#rail-count'),
      `<i class="dot"></i>${nodes.filter((x) => x.online).length} / ${nodes.length} 在线`,
    );
    if ($('#detail').dataset.id !== String(selected) || dirty.has(selected)) {
      const detail = $('#detail');
      detail.dataset.id = String(selected);
      replaceMarkup(detail, details(n, site));
      hover($('.plot'), n, hoverAt);
    }
  } else {
    replaceMarkup($('#hero'), summary(nodes, site, view === 'map'));
    replaceMarkup($('.filters'), filters(nodes, listState));
  }
  drawList(nodes, dirty);
  dirty.clear();
  clock();
}
function schedule(ids) {
  if (ids) for (const id of ids) dirty.add(id);
  if (!frame && !document.hidden) frame = requestAnimationFrame(draw);
}
function refresh() {
  refreshAll = true;
  schedule();
}
function dismiss() {
  const menu = $('.sort aside');
  if (menu) {
    menu.hidden = true;
    $('[data-action="sort"]').setAttribute('aria-expanded', 'false');
  }
}
function step(delta) {
  const ids = state.nodes.map((n) => n.id);
  if (ids.length) go('detail', ids[(ids.indexOf(selected) + delta + ids.length) % ids.length]);
}
document.addEventListener('click', (e) => {
  const btn = e.target.closest('button');
  if (!btn?.closest('.sort')) dismiss();
  if (!btn) return;
  const d = btn.dataset;
  if (d.view) return go(d.view);
  if (d.node !== undefined) return go('detail', Number(d.node));
  if (d.filter) {
    ui().filter = d.filter;
    if (btn.closest('#hero')) Object.assign(ui(), { query: '', region: '' });
    $('.query input').value = ui().query;
    schedule();
    return;
  }
  if (d.region !== undefined) {
    listState.region = listState.region === d.region ? '' : d.region;
    listState.filter = 'all';
    listState.query = '';
    $('.query input').value = '';
    schedule();
    return;
  }
  if (d.order !== undefined) {
    ui().order = +d.order;
    $('.sort>button span').textContent = orders[ui().order];
    $('.sort aside .icon')?.remove();
    btn.insertAdjacentHTML('beforeend', icon('check', 14));
    dismiss();
    schedule();
    return;
  }
  switch (d.action) {
    case 'color':
      setColor();
      break;
    case 'full':
      (document.fullscreenElement
        ? document.exitFullscreen()
        : document.documentElement.requestFullscreen()
      ).catch(() => {});
      break;
    case 'sort': {
      const menu = $('.sort aside');
      menu.hidden = !menu.hidden;
      btn.setAttribute('aria-expanded', !menu.hidden);
      break;
    }
    case 'search':
      $('.tools').classList.toggle('open');
      if ($('.tools.open')) $('.query input').focus();
      else {
        ui().query = '';
        $('.query input').value = '';
        schedule();
      }
      break;
    case 'back':
      go(back);
      break;
    case 'next':
      step(1);
      break;
    case 'prev':
      step(-1);
      break;
    case 'reset':
      Object.assign(ui(), search());
      mounted = '';
      schedule();
      break;
  }
});
document.addEventListener('input', (e) => {
  if (e.target.matches('.query input')) {
    ui().query = e.target.value;
    schedule();
  }
});
document.addEventListener('keydown', (e) => {
  if (!ready || e.metaKey || e.ctrlKey || e.altKey) return;
  if (e.key === 'Escape') {
    if ($('.sort aside:not([hidden])')) dismiss();
    else if (e.target.tagName === 'INPUT') e.target.blur();
    else if (view === 'detail') go(back);
    return;
  }
  if (e.target.tagName === 'INPUT') return;
  if (e.key === '/') {
    e.preventDefault();
    $('.tools')?.classList.add('open');
    $('.query input')?.focus();
  }
  if (view === 'detail' && ['ArrowDown', 'ArrowUp'].includes(e.key)) {
    e.preventDefault();
    step(e.key === 'ArrowUp' ? -1 : 1);
  }
});
function point(e) {
  const el = e.target.closest('.plot');
  if (!el) {
    if (hoverAt != null) hover($('.plot'), records.get(selected), null);
    hoverAt = null;
    return;
  }
  const r = el.getBoundingClientRect();
  hoverAt = (e.clientX - r.left) / r.width;
  hover(el, records.get(selected), hoverAt);
}

app.addEventListener('pointerout', (e) => {
  const plot = e.target.closest('.plot');
  if (plot && !plot.contains(e.relatedTarget)) {
    hoverAt = null;
    hover(plot, records.get(selected), null);
  }
});
app.addEventListener('pointermove', point);
app.addEventListener('pointerdown', point);
window.addEventListener('hashchange', route);
document.addEventListener('visibilitychange', () => {
  if (!document.hidden) refresh();
});
client.on('site', () => {
  header();
  refresh();
});
client.on('snapshot', () => {
  resetSyncTimers();
  synced = true;
  connection();
  if (!ready) {
    ready = true;
    route();
  }
  header();
  refresh();
});
client.on('nodes', refresh);
client.on('update', (_, ids) => schedule(ids));
client.on('probes', (_, id) => schedule([id]));
client.on('connection', () => {
  if (state.connection !== 'connected') {
    if (synced) lastConfirmed = state.lastUpdate;
    synced = false;
    resetSyncTimers();
  }
  connection();
});
client.on('tick', () => {
  if (!document.hidden) clock();
});
color();
header();
clock();
connection();
client.start().catch(() => {
  const b = $('#banner');
  b.hidden = false;
  b.textContent = '监控 SDK 加载失败，请检查 Master 的 /vendor/ 资源。';
});
