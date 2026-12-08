// Local browser fixture: real SDK/theme; no external network. SNM_PERF_ASSERT=1 enables optimized-behavior gates.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { chromium } = require(process.env.SNM_PLAYWRIGHT || 'playwright');
const dir = path.resolve(process.argv[2] || 'web/themes/nodeget');
const origin = 'http://nodeget.test', mount = '/themes/nodeget/';
const transport = `const h={};window.dispatch=(e,s)=>h[e](s);class B{withUrl(){return this}withHubProtocol(){return this}withAutomaticReconnect(){return this}configureLogging(){return this}build(){return{on:(e,f)=>h[e]=f,onclose(){},onreconnecting(){},onreconnected(){},async start(){}}}}window.signalR={HubConnectionBuilder:B,HttpTransportType:{WebSockets:1,LongPolling:4},LogLevel:{Warning:3},protocols:{msgpack:{MessagePackHubProtocol:class{}}}};`;
(async () => {
 const browser = await chromium.launch({ executablePath: process.env.SNM_CHROMIUM || undefined }); const results=[];
 try { for (const count of [100,500,1000]) for(const view of ['cards','table']) {
  const page=await browser.newPage();const errors=[];page.on('pageerror',e=>errors.push(e.message));
  await page.route('**/*',route=>{const u=new URL(route.request().url());if(u.origin!==origin)return route.abort();
   if(u.pathname==='/vendor/snm-client.js')return route.fulfill({path:path.resolve('web/sdk/snm-client.js')});
   if(u.pathname.startsWith('/vendor/signalr'))return route.fulfill({contentType:'text/javascript',body:u.pathname.includes('protocol')?'':transport});
   if(u.pathname.startsWith(mount))return route.fulfill({path:path.join(dir,u.pathname.slice(mount.length)||'index.html')});return route.abort();});
  await page.addInitScript(v=>localStorage.setItem('snm.nodeget.view',v),view);await page.goto(origin+mount);
  const sample=await page.evaluate(async({count,view})=>{
   const live=id=>({id,status:1,cpu:120,mem:250,disk:350,rx:1000,tx:2000,up:90,ts:Date.now()});
   const nodes=Array.from({length:count},(_,i)=>({id:i+1,name:'Node-'+String(i).padStart(4,'0'),cc:'US',os:'Debian 12',osIcon:'debian',order:i,cores:2,memMb:2048,diskMb:10240,live:live(i+1)}));
   window.dispatch('snapshot',{site:{theme:'nodeget',showSpecs:true},nodes});
   const root=document.getElementById(view==='cards'?'cards':'rows');const old=[...root.children];
   const times=[];
   for(let step=0;step<5;step++){const t=performance.now();window.dispatch('batch',{ts:Date.now(),items:nodes.map(n=>({...live(n.id),cpu:450+step}))});await new Promise(requestAnimationFrame);times.push(performance.now()-t);}
   const preserved=old.filter(el=>root.querySelector(`[data-id="${el.dataset.id}"]`)===el).length;
   const text=root.querySelector('[data-id="1"]').textContent;
   // A change in sort order moves keyed elements without replacing the node controls.
   const first=root.querySelector('[data-id="1"]');
   document.querySelector('[data-sort="cpu"]').click();
   window.dispatch('batch',{ts:Date.now(),items:[{...live(count),cpu:990}]});
   const sorted=Number(root.firstElementChild.dataset.id)===count;
   const reorderedPreserved=root.querySelector('[data-id="1"]')===first;
   Object.defineProperty(document,'hidden',{configurable:true,value:true});document.dispatchEvent(new Event('visibilitychange'));
   const before=root.textContent;window.dispatch('batch',{ts:Date.now(),items:[{...live(1),cpu:777}]});await new Promise(requestAnimationFrame);const hiddenUnchanged=before===root.textContent;
   Object.defineProperty(document,'hidden',{configurable:true,value:false});document.dispatchEvent(new Event('visibilitychange'));await new Promise(requestAnimationFrame);const recovered=root.textContent.includes('77.7%');
   // Privacy events must still purge old metadata while hidden.
   Object.defineProperty(document,'hidden',{configurable:true,value:true});
   window.dispatch('snapshot',{site:{theme:'nodeget',showSpecs:false},nodes});
   return {count,view,preserved,timesMs:times,sorted,reorderedPreserved,correct:text.includes('45.4%'),hiddenUnchanged,recovered,privacy:!document.querySelector('.os-badge')};
  },{count,view});
  assert.equal(sample.correct,true);assert.equal(sample.sorted,true);assert.equal(sample.privacy,true);assert.deepEqual(errors,[]);
  if(process.env.SNM_PERF_ASSERT==='1'){assert.equal(sample.preserved,count);assert.equal(sample.reorderedPreserved,true);assert.equal(sample.hiddenUnchanged,true);assert.equal(sample.recovered,true);}
  results.push(sample);console.log(JSON.stringify(sample));await page.close();
 } } finally {await browser.close();}
 if(process.env.SNM_PERF_OUTPUT){fs.mkdirSync(process.env.SNM_PERF_OUTPUT,{recursive:true});fs.writeFileSync(path.join(process.env.SNM_PERF_OUTPUT,'nodeget.json'),JSON.stringify(results,null,2));}
})().catch(e=>{console.error(e);process.exitCode=1;});
