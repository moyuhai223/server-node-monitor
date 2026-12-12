// NodeGet's node-detail plot. Each public route is a separate SVG path on the same axes.
const panels = new WeakMap();
const ns = 'http://www.w3.org/2000/svg';
const clock = new Intl.DateTimeFormat('zh-CN', {hour:'2-digit',minute:'2-digit',second:'2-digit',hour12:false});
const dateClock = new Intl.DateTimeFormat('zh-CN',{month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit',hour12:false});
function el(tag, cls, text) {
  const element=document.createElement(tag);
  if (cls) element.className=cls;
  if (text != null) element.textContent=text;
  return element;
}
function svg(tag, attrs) {
  const element=document.createElementNS(ns,tag);
  for (const [k,v] of Object.entries(attrs)) element.setAttribute(k,v);
  return element;
}
const valid = p => p.state === 0 && Number.isFinite(p.us) && p.us >= 0;
function ceiling(ms) {
  const n=Math.max(1,ms), power=10**Math.floor(Math.log10(n));
  return power*([1,1.5,2,2.5,3,4,5,6,8,10].find(k=>k*power>=n) || 10);
}
function status(p) {
  if (!p) return '等待首个样本';
  return valid(p) ? `${(p.us/1000).toFixed(1)} ms` : ['无有效样本','超时','探测错误','不支持'][p.state] || '未知';
}
export function renderProbePanel(panel,node,visible) {
  panel.hidden=!visible;
  if (!visible || !node) { panel.replaceChildren(); panels.delete(panel); return; }
  let state=panels.get(panel);
  if (!state || state.id!==node.id) {
    state={id:node.id,hidden:new Set(),colors:new Map(),refs:[],meta:null};panels.set(panel,state);
  }
  const routes=node.probes || [];
  const meta=JSON.stringify(routes.map(r=>[r.id,r.name,r.kind,r.end,r.stream]));
  if (state.meta===meta && routes.every((r,i)=>state.refs[i]===r.points)) return;
  state.meta=meta;state.refs=routes.map(r=>r.points);
  const ids=new Set(routes.map(r=>r.id));
  for (const id of state.colors.keys()) if (!ids.has(id)) { state.colors.delete(id);state.hidden.delete(id); }
  const allocated=new Set(state.colors.values());
  for (const r of routes) if (!state.colors.has(r.id)) { let k=0;while(allocated.has(k)) k++;state.colors.set(r.id,k);allocated.add(k); }

  function draw() {
    const focused=panel.contains(document.activeElement) ? document.activeElement.dataset.route : undefined;
    const body=document.createDocumentFragment(),title=el('header','ping-head');
    const heading=el('div','ping-heading');
    heading.append(el('strong',null,'网络延迟'),el('small',null,'每条线路最近 60 次采样 · 延迟（ms）'));
    title.append(heading,el('span','ping-count',`${routes.length} 条线路`));body.append(title);
    if (!routes.length) {body.append(el('p','ping-note','尚未配置探测线路'));panel.replaceChildren(body);return;}
    const legend=el('div','ping-legend');legend.setAttribute('role','group');legend.setAttribute('aria-label','显示或隐藏线路');
    const points=routes.map(r=>(r.points || []).filter(p=>Number.isFinite(p.ts)).slice().sort((a,b)=>a.ts-b.ts));
    const all=points.flat(), minT=all.length?Math.min(...all.map(p=>p.ts)):0,maxT=all.length?Math.max(...all.map(p=>p.ts)):0;
    const top=ceiling(Math.max(0,...all.filter(valid).map(p=>p.us/1000)));
    const plot=el('div','ping-plot'),axis=el('div','ping-y');
    for (const v of [top,3*top/4,top/2,top/4,0]) axis.append(el('span',null,String(v)));
    const chart=svg('svg',{role:'img','aria-label':'各线路 Ping 延迟趋势，同一时间轴及毫秒刻度',viewBox:'0 0 1000 160',preserveAspectRatio:'none'});
    for (const y of [4,42,80,118,156]) chart.append(svg('line',{x1:0,x2:1000,y1:y,y2:y,class:'ping-grid'}));
    for (const [i,r] of routes.entries()) {
      const k=state.colors.get(r.id),enabled=!state.hidden.has(r.id),color=`var(--ping-${k%8})`;
      const button=el('button','ping-chip');button.type='button';button.dataset.route=String(r.id);button.setAttribute('aria-pressed',String(enabled));button.style.setProperty('--ink',color);
      button.title=`${r.kind===0?'ICMP':'TCP'} · 点击${enabled?'隐藏':'显示'}线路`;
      const last=points[i].at(-1), value=el('span','ping-value');
      if (last && valid(last)) value.append((last.us/1000).toFixed(1)+' ',el('small','ping-unit','ms'));
      else {value.classList.add('ping-status');value.textContent=status(last);}
      button.append(el('i','ping-key'),el('span','ping-name',r.name),value);
      button.addEventListener('click',()=>{ if(enabled)state.hidden.add(r.id);else state.hidden.delete(r.id);draw(); });legend.append(button);
      if (!enabled) continue;
      let path='',dots='',endpoint='',join=false;
      for (const p of points[i]) {
        if (!valid(p)) {join=false;continue;}
        const x=(maxT===minT ? 500 : 12+976*(p.ts-minT)/(maxT-minT)).toFixed(2),y=(156-152*p.us/(1000*top)).toFixed(2);
        path+=`${join?'L':'M'}${x} ${y} `;dots+=`M${x} ${y}h0.01 `;join=true;
        if (p===last) endpoint=`M${x} ${y}h0.01`;
      }
      chart.append(svg('path',{'data-rtt':'',stroke:color,d:path,'stroke-dasharray':k>=8?'6 3':'none'}),svg('path',{'data-samples':'',stroke:color,d:dots}));
      if (endpoint) chart.append(svg('path',{class:'ping-halo',d:endpoint}),svg('path',{'data-latest':'',stroke:color,d:endpoint}));
    }
    plot.append(axis,chart);const xAxis=el('div','ping-x');
    if (all.length) {const f=maxT-minT>=86400000 || new Date(minT).toDateString()!==new Date(maxT).toDateString()?dateClock:clock;
      for (const t of (minT===maxT?[minT]:[minT,minT+(maxT-minT)/3,maxT-(maxT-minT)/3,maxT])) xAxis.append(el('span',null,f.format(t)));}
    body.append(legend,plot,xAxis);
    if (state.hidden.size===routes.length) body.append(el('small','ping-note','点击图例显示线路'));
    panel.replaceChildren(body);
    if (focused!==undefined) [...legend.children].find(b=>b.dataset.route===focused)?.focus({preventScroll:true});
  }
  draw();
}
