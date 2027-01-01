import { fmt } from '/vendor/snm-client.js';

export function escape(value) {
  return String(value ?? '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&#39;');
}
export const clamp = (v) => Math.max(0, Math.min(100, Number(v) || 0));
export const valid = (p) => p?.state === 0 && Number.isFinite(p.us) && p.us >= 0;
export const latency = (p) =>
  !p
    ? '等待首个样本'
    : valid(p)
      ? `${(p.us / 1000).toFixed(1)} ms`
      : ['无有效样本', '超时', '探测错误', '不支持'][p.state] || '未知';
export const pct = (v) => (v == null ? '—' : `${v.toFixed(1)}%`);
export function quantity(value, format = fmt.bytes) {
  if (value == null) return '—';
  const [amount, unit] = format(value).split(' ');
  return `${amount} <small>${unit}</small>`;
}
export function elapsed(n) {
  if (n.status === 'wait') return '等待首次上报';
  if (n.online) return n.up > 0 ? fmt.duration(n.up) : '刚刚上线';
  return n.ts ? fmt.duration((Date.now() - n.ts) / 1000) : '—';
}
// Hide private fields before creating searchable or displayable values. No location fallback from names.
export function present(node, site) {
  const l = node.live,
    online = l.online,
    specs = site.showSpecs,
    traffic = site.showTraffic;
  const cc = site.showCountry !== false && /^[a-z]{2}$/i.test(node.cc) ? node.cc.toUpperCase() : '';
  let region = '';
  try {
    region = cc ? fmt.country(cc) : '';
  } catch {
    region = cc;
  }
  const os = site.showOs !== false ? node.os : '';
  const cores = specs ? node.cores : 0,
    ram = specs ? node.memMb : 0,
    disk = specs ? node.diskMb : 0;
  const spec = [os, cores ? `${cores} 核` : '', ram ? fmt.mb(ram) : '', disk ? fmt.mb(disk) : ''].filter(
    Boolean,
  );
  const probes = site.showProbes !== false ? node.probes || [] : [];
  const point = probes[0]?.points.at(-1);
  const name = String(node.name),
    bits = name.match(/^(.+?)\s+([a-zA-Z]{2,6}[-_]\d{1,5})$/);
  const status = online ? 'on' : l.offline ? 'off' : 'wait';
  return {
    id: node.id,
    name,
    title: bits ? bits[1] : name,
    code: bits ? bits[2] : '',
    cc,
    region,
    spec,
    cores,
    ram,
    disk,
    search: [name, region, cc, os].join(' ').toLowerCase(),
    online,
    status,
    ts: l.ts,
    up: l.up,
    cpu: online ? l.cpuPct : null,
    mem: online ? l.memPct : null,
    use: online ? l.diskPct : null,
    rx: online ? l.rx : null,
    tx: online ? l.tx : null,
    limit: traffic ? node.tLimit : 0,
    used: traffic && (online || l.ts) ? l.tUsed : null,
    trafficPct: traffic ? l.trafficPct : null,
    probes,
    point,
    delay: online && valid(point) ? point.us : Infinity,
    hist: node.hist,
  };
}
export const orders = ['默认排序', 'CPU 从高到低', '延迟从低到高', '下行从高到低'];
export function matching(nodes, ui, detail = false) {
  const key = ui.query.trim().toLowerCase();
  const list = nodes.filter(
    (n) =>
      (detail || ((!ui.region || ui.region === n.cc) && (ui.filter === 'all' || ui.filter === n.status))) &&
      n.search.includes(key),
  );
  const field = ['', 'cpu', 'delay', 'rx'][ui.order];
  if (field)
    list.sort(
      (a, b) =>
        Number(b.online) - Number(a.online) ||
        (field === 'delay' ? a.delay - b.delay : b[field] - a[field]) ||
        0,
    );
  return list;
}
