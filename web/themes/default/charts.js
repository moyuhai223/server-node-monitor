import { fmt } from '/vendor/snm-client.js';
import { escape, valid, latency, clamp } from './data.js';
import { icon } from './icons.js';

// All curves use the actual SDK samples. Never populate a short history with zeroes.
function pathOf(points, w, h, max) {
  const dx = w / Math.max(1, points.length - 1),
    y = (v) => +(h - (Math.max(0, v) / max) * (h - 4) - 1).toFixed(2);
  let d = `M0 ${y(points[0])}`;
  for (let i = 1; i < points.length; i++)
    d += `C${((i - 0.68) * dx).toFixed(1)} ${y(points[i - 1])} ${((i - 0.32) * dx).toFixed(1)} ${y(points[i])} ${(i * dx).toFixed(1)} ${y(points[i])}`;
  return d;
}
function curves(series, w, h, max, id, cpu = false, large = false) {
  return series
    .map((a, i) => {
      const color = cpu ? 'currentColor' : i ? 'var(--up)' : 'var(--down)',
        gid = `fill-${id}-${i}`;
      if (a.length < 2)
        return a.length
          ? `<circle cx="${w / 2}" cy="${h - 1 - (a[0] / max) * (h - 4)}" r="2" fill="${color}"/>`
          : '';
      const d = pathOf(a, w, h, max);
      return `<defs><linearGradient id="${gid}" x1="0" y1="0" x2="0" y2="1"><stop stop-color="${color}" stop-opacity="${cpu ? 0.16 : 0.22}"/><stop offset="1" stop-color="${color}" stop-opacity=".01"/></linearGradient></defs><path d="${d}V${h}H0Z" fill="url(#${gid})"/><path d="${d}" stroke="${color}" fill="none" stroke-width="${large ? 2.2 : cpu ? 1.3 : 1.65}" stroke-linecap="round" vector-effect="non-scaling-stroke"/>`;
    })
    .join('');
}
export function wave(n, view) {
  const cpu = view === 'detail',
    wide = view === 'cards',
    w = cpu ? 80 : wide ? 374 : 156,
    h = cpu ? 30 : wide ? 56 : 38;
  const { rx, tx } = n.hist;
  const series = cpu ? [n.hist.cpu] : [rx, tx];
  if (!n.online || !series.some((a) => a.length))
    return `<div class="wave stopped"><span></span>${icon(n.status === 'off' ? 'wifi-off' : 'activity', 16)}<small>${n.online ? '等待历史采样' : '暂无实时数据'}</small><span></span></div>`;
  const max = cpu ? 1000 : Math.max(1, ...rx, ...tx);
  return `<svg class="wave" viewBox="0 0 ${w} ${h}" preserveAspectRatio="none" aria-label="${cpu ? 'CPU' : '上下行'}趋势">${curves(series, w, h, max, n.id, cpu)}</svg>`;
}
function tick(hist, i) {
  // Snapshot history has zero timestamps; only label exact times after live batches.
  return hist.ts[i] > 0
    ? fmt.clock(new Date(hist.ts[i]))
    : i === hist.rx.length - 1
      ? '最近样本'
      : `第 ${i + 1} 点`;
}
function plot(n) {
  const a = n.hist.rx,
    b = n.hist.tx,
    len = a.length;
  if (!n.online || len < 2 || b.length !== len)
    return `<div class="empty-plot">${icon(n.status === 'off' ? 'wifi-off' : 'activity', 24)}${n.online ? '正在积累网络样本…' : n.status === 'off' ? '节点离线，暂无实时数据' : '等待首次上报'}</div>`;
  const peak = Math.max(1, ...a, ...b),
    unit = Math.min(3, Math.floor(Math.log10(peak) / 3));
  const div = 1000 ** unit,
    step = 10 ** Math.floor(Math.log10(peak / div)),
    max = ((Math.ceil((peak / div / step) * 2) * step) / 2) * div;
  const w = 800,
    h = 180;
  const labels = [0, 0.25, 0.5, 0.75, 1];
  const xs = [
    ...new Set(
      Array.from({ length: Math.min(7, len) }, (_, j) => Math.round((j * (len - 1)) / Math.min(6, len - 1))),
    ),
  ];
  const lines = labels
    .map(
      (t) =>
        `<path d="M0 ${t * h}H${w}" stroke="var(--edge)" stroke-dasharray="4 5" vector-effect="non-scaling-stroke"/>`,
    )
    .join('');
  return `<div class="visual"><div class="y-axis" title="${['B/s', 'KB/s', 'MB/s', 'GB/s'][unit]}">${labels.map((t) => `<span>${+(((1 - t) * max) / div).toFixed(2)}</span>`).join('')}</div><div class="plot" data-max="${max}"><svg viewBox="0 0 ${w} ${h}" preserveAspectRatio="none" aria-label="网络吞吐，单位 ${['B/s', 'KB/s', 'MB/s', 'GB/s'][unit]}">${lines}${curves([a, b], w, h, max, 'detail', false, true)}</svg><div class="x-axis">${xs.map((i) => `<span style="left:${(i / (len - 1)) * 100}%">${tick(n.hist, i)}</span>`).join('')}</div><div class="cursor" hidden></div></div></div>`;
}
export function hover(plot, n, fraction) {
  if (!plot || !n) return;
  const cursor = plot.querySelector('.cursor');
  if (fraction == null) {
    cursor.hidden = true;
    return;
  }
  const { rx, tx } = n.hist,
    i = Math.round(Math.min(1, Math.max(0, fraction)) * (rx.length - 1));
  if (rx.length < 2 || tx.length !== rx.length) return;
  const pos = i / (rx.length - 1),
    max = Number(plot.dataset.max);
  cursor.hidden = false;
  cursor.style.left = pos * 100 + '%';
  cursor.innerHTML = `${[rx, tx].map((a) => `<i style="top:${100 - ((1 + (a[i] / max) * 176) / 180) * 100}%"></i>`).join('')}<div class="tip ${pos > 0.5 ? 'before' : ''}"><time>${tick(n.hist, i)}</time><div><i></i>下行<b>${fmt.bps(rx[i])}</b></div><div><i></i>上行<b>${fmt.bps(tx[i])}</b></div></div>`;
}
export function traffic(n) {
  const series = n.hist.rx,
    unit = fmt.bps(Math.max(1, ...series, ...n.hist.tx)).split(' ')[1];
  return `<section class="panel traffic"><div class="plot-head"><h3>网络吞吐</h3><span>${n.online ? `最近 ${series.length} 点 · ${unit}` : '暂无采样'}</span><div class="legend network">${[n.rx, n.tx].map((v, j) => `<span><i></i>${j ? '上行' : '下行'} <b>${v === null ? '—' : fmt.bps(v)}</b></span>`).join('')}</div></div>${plot(n)}</section>`;
}
export function probeDetails(n) {
  const rows = n.probes
    .map((r) => {
      const points = r.points.slice(-60),
        ok = points.filter(valid),
        max = Math.max(1, ...ok.map((p) => p.us));
      const samples = points
        .map((p) => {
          const detail = `${p.ts ? fmt.clock(new Date(p.ts)) + ' · ' : ''}${latency(p)}`;
          return `<i class="${valid(p) ? '' : 'timeout'}" style="--height:${valid(p) ? Math.max(8, clamp((p.us * 100) / max)) : 100}%" title="${escape(detail)}"></i>`;
        })
        .join('');
      return `<div class="probe"><div title="${escape(r.name)} · ${r.kind === 0 ? 'ICMP' : 'TCP'}">${escape(r.name)}</div><div class="samples" style="grid-template-columns:repeat(${Math.max(1, points.length)},1fr)">${samples}</div><b>${latency(points.at(-1))}</b><span title="成功 / 已采样">${ok.length}/${points.length}</span></div>`;
    })
    .join('');
  return `<section class="probes panel"><div class="plot-head"><h3>线路延迟</h3><span>${n.online ? '最近至多 60 次' : '历史样本'}</span><div class="legend"><span><i></i>正常</span><span><i></i>失败</span></div></div>${rows || '<div class="no-probe">尚未配置探测线路</div>'}</section>`;
}
