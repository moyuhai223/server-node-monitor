import { fmt } from '/vendor/snm-client.js';
import { clamp, escape as esc, elapsed, pct, quantity, orders, latency } from './data.js';
import { icon } from './icons.js';
import { regions, flags } from './regions.js';
import { wave, traffic, probeDetails } from './charts.js';

const statuses = { on: '在线', off: '离线', wait: '待上报' };
export function searchBar(ui) {
  return `<div class="find">
 <button class="small-search" data-action="search" aria-label="搜索">${icon('search', 17)}</button>
 <label class="query">${icon('search', 16)}<input type="search" placeholder="搜索节点" aria-label="搜索节点" value="${esc(ui.query)}"><kbd>/</kbd></label>
 <div class="sort"><button data-action="sort" aria-label="排序" aria-expanded="false">${icon('arrow-down-up', 15)}<span>${orders[ui.order]}</span>${icon('chevron-down', 14)}</button>
 <aside hidden>${orders.map((s, j) => `<button data-order="${j}">${s}${j === ui.order ? icon('check', 14) : ''}</button>`).join('')}</aside></div></div>`;
}
export function filters(nodes, ui) {
  return (
    Object.entries({ all: '全部节点', ...statuses })
      .map(([k, title]) => {
        const count = k === 'all' ? nodes.length : nodes.filter((n) => n.status === k).length;
        if (k === 'wait' && !count && ui.filter !== 'wait') return '';
        return `<button data-filter="${k}" class="${k === ui.filter ? 'on' : ''}" aria-pressed="${k === ui.filter}">${title}<span>${count}</span></button>`;
      })
      .join('') +
    (ui.region
      ? `<button class="region-filter" data-region="" title="清除地区筛选">${esc(ui.region)} ${icon('x', 13)}</button>`
      : '')
  );
}
function stats(nodes, site) {
  const online = nodes.filter((n) => n.online),
    data = [
      ['arrow-down', '实时下行', 'rx'],
      ['arrow-up', '实时上行', 'tx'],
    ];
  if (site.showTraffic) data.push(['chart-pie', '本月流量', 'used']);
  return `<div class="stats">${data
    .map(([i, t, k]) => {
      const values = (k === 'used' ? nodes : online).map((n) => n[k]).filter((v) => v != null);
      const sum = values.length ? values.reduce((a, b) => a + b, 0) : null;
      return `<div><div class="stat-label ${k}">${icon(i, 16)}${t}</div><div class="stat-value">${quantity(sum, k === 'used' ? fmt.bytes : fmt.bps)}</div></div>`;
    })
    .join('')}</div>`;
}
function atlas(nodes) {
  const groups = new Map();
  for (const n of nodes) {
    if (!regions[n.cc]) continue;
    if (!groups.has(n.cc)) groups.set(n.cc, []);
    groups.get(n.cc).push(n);
  }
  if (!groups.size) return '';
  // Group by the public region code; neither positions nor lines represent physical network links.
  const dots = [...groups]
    .map(([cc, list]) => {
      const [lat, lon] = regions[cc],
        x = 457 + lon * 2.522,
        y = 205 - lat * 2.4;
      const live = list.filter((n) => n.online).length,
        down = list.some((n) => n.status === 'off');
      const color = down ? '#ff8378' : live ? '#55e9c5' : '#a2b3bf';
      const title = `${esc(list[0].region)} · ${live}/${list.length} 在线 · 点击筛选`;
      return `<button data-region="${cc}" class="pin" style="left:${(x / 956) * 100}%;top:${(y / 360) * 100}%;--pin:${color}" title="${title}" aria-label="${title}"><i></i><span>${cc}${list.length > 1 ? ' ×' + list.length : ''}</span></button>`;
    })
    .join('');
  return `<div class="atlas ${groups.size > 12 ? 'dense' : ''}" role="group" aria-label="国家和地区示意图，点击标记筛选"><div class="mapland"></div>${dots}</div>`;
}
export function summary(nodes, site, map) {
  const count = nodes.filter((n) => n.online).length,
    off = nodes.filter((n) => n.status === 'off');
  const mark = map && site.showCountry !== false ? atlas(nodes) : '';
  const counter = `<div class="count"><strong>${count}</strong><span class="slash">/</span><b>${nodes.length}</b><span class="count-label">节点在线</span>${!map && off.length ? `<button class="down-count" data-filter="off"><i class="dot"></i>${off.length} 台离线</button>` : ''}</div>`;
  if (!map) return `<section class="ridge">${counter}${stats(nodes, site)}</section>`;
  const notice = off.length
    ? `<button class="lost" data-filter="off">${icon('circle-alert', 15)}${off.length === 1 ? esc(off[0].name) : ''}<span>${off.length === 1 ? '已离线' : off.length + ' 台离线'}</span>${icon('chevron-right', 14)}</button>`
    : '';
  return `<section class="world ${mark ? '' : 'no-map'}"><div class="intro"><div class="world-kicker">${icon(mark ? 'globe' : 'activity', 17)}${mark ? '节点分布 · 按国家和地区' : '节点总览'}</div>${counter}${notice}${stats(nodes, site)}</div>${mark}</section>`;
}
function nameplate(n) {
  const idx = flags.indexOf(n.cc),
    title = esc(n.region);
  const flag =
    idx < 0
      ? n.cc
        ? `<span title="${title}">${esc(n.cc)}</span>`
        : ''
      : `<span class="flag" title="${title}" aria-label="${title}" style="background-position:${((idx % 16) * 100) / 15}% ${(Math.floor(idx / 16) * 100) / 15}%"></span>`;
  return `<div class="nameplate" title="${esc(n.name)}">${flag}<strong>${esc(n.title)}</strong>${n.code ? `<span>${esc(n.code)}</span>` : ''}</div>`;
}
function spec(n) {
  return n.spec.length ? `<div class="spec">${n.spec.map(esc).join('<b>·</b>')}</div>` : '';
}
function tag(n) {
  return `<span class="tag ${n.status}"><i class="dot"></i>${statuses[n.status]}</span>`;
}
function duration(n) {
  return `<span data-time="${n.id}">${n.status === 'off' ? '离线 ' : ''}${elapsed(n)}</span>`;
}
function meter(label, v, cls = '') {
  return `<div class="meter ${cls} ${v >= 90 ? 'bad' : v >= 75 ? 'hot' : ''}"><div><span>${label}</span><b>${pct(v)}</b></div><div class="track"><i style="width:${clamp(v)}%"></i></div></div>`;
}
function meters(n) {
  return meter('CPU', n.cpu, 'cpu') + meter('内存', n.mem, 'mem') + meter('磁盘', n.use, 'disk');
}
function rates(n) {
  return `<span class="rate rx">${icon('arrow-down', 15)}${quantity(n.rx, fmt.bps)}</span><span class="rate tx">${icon('arrow-up', 15)}${quantity(n.tx, fmt.bps)}</span>`;
}
function delay(n) {
  const route = n.probes[0];
  return `<span class="delay" title="${route ? esc(route.name) : '尚未配置探测线路'}">${icon('signal', 16)}${n.online && n.point ? latency(n.point) : '—'}</span>`;
}
function quota(n) {
  return n.used == null ? '—' : fmt.bytes(n.used) + (n.limit ? ` / ${fmt.bytes(n.limit)}` : '');
}
export function content(n, view, site) {
  if (view === 'detail')
    return `<div>${nameplate(n)}<div class="mini-meta"><i class="dot"></i>${statuses[n.status]}<b>·</b>${n.status === 'wait' ? '—' : elapsed(n)}</div></div>${wave(n, view)}${icon('chevron-right', 16)}`;
  const show = site.showProbes !== false;
  if (view === 'map')
    return `<div class="node-id">${nameplate(n)}${spec(n)}</div><div class="state">${tag(n)}${duration(n)}</div>${meters(n)}<div class="rcol">${rates(n)}</div>${wave(n, view)}${show ? delay(n) : ''}${site.showTraffic ? `<div class="quota">${quota(n)}</div>` : ''}${icon('chevron-right', 16, 'go')}`;
  return `<div class="cardtitle">${nameplate(n)}${tag(n)}</div>${spec(n)}<div class="metrics">${meters(n)}</div><div class="rates">${rates(n)}${show && n.probes.length ? `<span class="delay" title="点击查看全部探测线路">${icon('signal', 16)}${n.probes.length} 条线路</span>` : ''}</div>${wave(n, view)}
 <section data-ping-panel data-ping-stretch hidden></section>
 <div class="base"><span>${icon('clock-3', 14)}${duration(n)}</span>${site.showTraffic ? `<span title="本月流量">${icon('chart-pie', 14)}${quota(n)}</span>` : ''}${icon('chevron-right', 15)}</div>`;
}
export function tableHeader(site) {
  return `<div class="thead tr">${['节点 / 配置', '状态 / 时长', 'CPU', '内存', '磁盘', '下行 / 上行', '网络趋势', ...(site.showProbes !== false ? ['延迟'] : []), ...(site.showTraffic ? ['本月流量'] : []), ''].map((a, i) => `<span class="${a === '本月流量' ? 'col-quota' : i === 6 ? 'col-wave' : ''}">${a}</span>`).join('')}</div>`;
}
function resource(title, symbol, value, ratio, note) {
  return `<section class="usage ${ratio >= 75 ? 'high' : ''}"><div class="uhead">${icon(symbol, 15)}${title}</div><div class="unum">${value}</div><div class="segments"><div style="width:${clamp(ratio)}%"></div></div><div class="unote">${note}</div></section>`;
}
function resources(n, site) {
  const meters = [
    ['CPU 使用率', 'cpu', n.cpu, 0],
    ['内存占用', 'memory-stick', n.mem, n.ram],
    ['磁盘占用', 'hard-drive', n.use, n.disk],
  ].map(([label, symbol, v, cap], idx) => {
    let note = cap ? `${v == null ? '' : fmt.mb(Math.round((cap * v) / 100)) + ' / '}${fmt.mb(cap)}` : '';
    if (!idx && n.cores) note = n.cores + ' 核 vCPU';
    return resource(label, symbol, v == null ? '—' : `${v.toFixed(1)}<small>%</small>`, v, note);
  });
  if (site.showTraffic)
    meters.push(
      resource(
        '本月流量',
        'chart-pie',
        quantity(n.used),
        n.trafficPct,
        n.limit ? `限额 ${fmt.bytes(n.limit)}` : '未设限额',
      ),
    );
  return `<div class="usage-wrap">${meters.join('')}</div>`;
}
export function details(n, site) {
  return `<div class="panel overview"><div class="summary-h"><div>${nameplate(n)}${spec(n)}</div>${tag(n)}<div class="uptime">${icon('clock-3', 15)}${n.online && n.up > 0 ? '已运行 ' : ''}${duration(n)}</div></div>${resources(n, site)}</div>${traffic(n)}${site.showProbes !== false ? probeDetails(n) : ''}`;
}
export function shell(view, ui, site) {
  if (view === 'detail')
    return `<div class="focus"><aside class="rail panel"><div class="railhead"><h2>节点列表</h2><span id="rail-count"></span></div>${searchBar(ui)}<div id="results"></div><div class="railend">${icon('activity', 16)}<span>CPU 趋势</span><span>最近 60 点</span></div></aside><div class="detail"><nav class="mobile-choice"><button data-action="back">${icon('arrow-left', 16)}返回列表</button><div><button data-action="prev" aria-label="上一台">${icon('chevron-left', 16)}</button><button data-action="next" aria-label="下一台">${icon('chevron-right', 16)}</button></div></nav><div id="detail"></div></div></div>`;
  return `<div id="hero"></div><div class="tools"><nav class="filters" aria-label="筛选节点"></nav>${searchBar(ui)}</div><div id="results" class="${view === 'cards' ? 'cards' : 'matrix'} ${site.showTraffic ? '' : 'no-traffic'} ${site.showProbes === false ? 'no-delay' : ''}">${view === 'map' ? tableHeader(site) : ''}</div>`;
}
