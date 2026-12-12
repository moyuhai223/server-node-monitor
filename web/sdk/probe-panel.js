// Tiny renderer for the public SDK's bounded probe window. Packaged locally so same-ID uploads work on v1.3.1.
const ns = 'http://www.w3.org/2000/svg';
function svg(tag, attrs) {
  const el = document.createElementNS(ns, tag);
  for (const [key, value] of Object.entries(attrs)) el.setAttribute(key, value);
  return el;
}
function text(tag, value) { const el = document.createElement(tag); el.textContent = value; return el; }
export function renderProbePanel(panel, node, visible) {
  panel.hidden = !visible;
  if (!visible) { panel.replaceChildren(); delete panel.dataset.revision; return; }
  const routes = node?.probes || [];
  const key = node.id + ':' + JSON.stringify(routes.map(r => [r.id, r.name, r.kind, r.stream, r.end, r.points.length, r.points.at(-1)?.ts]));
  if (key === panel.dataset.revision) return;
  panel.dataset.revision = key;
  const body = document.createDocumentFragment(); body.append(text('strong', '网络延迟'));
  if (!routes.length) body.append(text('small', '尚未配置探测线路'));
  for (const route of routes) {
    const row = document.createElement('div'), points = route.points;
    const ok = p => p.state === 0 && Number.isFinite(p.us) && p.us >= 0;
    const last = points.at(-1), label = route.kind === 0 ? 'ICMP' : 'TCP';
    row.append(text('span', route.name),text('small', label));
    const chart = svg('svg', {viewBox:'0 0 162 28', role:'img', 'aria-label':`${route.name} ${label} 延迟趋势`});
    if (panel.dataset.pingStretch !== undefined) chart.setAttribute('preserveAspectRatio', 'none');
    const max = Math.max(1000, ...points.filter(ok).map(p => p.us));
    let d = '', dots = '', linked = false;
    points.forEach((p, i) => {
      if (!ok(p)) { linked = false; return; }
      const x = (3 + 156 * i / Math.max(1, points.length - 1)).toFixed(2), y = (25 - 22 * p.us / max).toFixed(2);
      d += `${linked ? 'L' : 'M'}${x} ${y} `; linked = true;
      dots += `M${x} ${y}h0.01 `;
    });
    chart.append(svg('path', {'data-rtt':'', d, fill:'none', stroke:'currentColor', 'stroke-width':1.4}));
    chart.append(svg('path', {'data-samples':'', d:dots, stroke:'currentColor', 'stroke-width':3, 'stroke-linecap':'round'}));
    row.append(chart, text('span', !last ? '等待首个样本' : ok(last) ? `${(last.us/1000).toFixed(1)} ms` : ['无有效样本','超时','探测错误','不支持'][last.state] || '未知')); body.append(row);
  }
  panel.replaceChildren(body);
}
