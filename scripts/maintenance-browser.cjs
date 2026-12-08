// Local-only end-to-end test: a disposable Master, real admin build and Chromium.
const fs=require('node:fs'),path=require('node:path'),os=require('node:os'),net=require('node:net'),crypto=require('node:crypto');
const {spawn}=require('node:child_process');const assert=require('node:assert/strict');
const {chromium}=require(process.env.SNM_PLAYWRIGHT||'playwright');
const root=process.cwd(),art=path.resolve(process.env.SNM_TEST_OUTPUT||'artifacts/maintenance-phase2');
const sleep=ms=>new Promise(r=>setTimeout(r,ms));
(async()=>{
 fs.mkdirSync(art,{recursive:true});const temp=fs.mkdtempSync(path.join(os.tmpdir(),'snm-maintenance-ui-'));
 const server=net.createServer();await new Promise(r=>server.listen(0,'127.0.0.1',r));const port=server.address().port;await new Promise(r=>server.close(r));
 const origin=`http://127.0.0.1:${port}`,password=crypto.randomBytes(24).toString('hex');const log=fs.openSync(path.join(art,'browser-master.log'),'w');
 let processMaster,browser,page;
 try {
  processMaster=spawn('dotnet',[path.resolve('src/SNM.Master/bin/Release/net10.0/snm-master.dll')],{cwd:path.resolve('src/SNM.Master'),windowsHide:true,env:{...process.env,ASPNETCORE_ENVIRONMENT:'Production',SNM_LISTEN:origin,SNM_DATA_DIR:path.join(temp,'data'),SNM_ADMIN_PASSWORD:password,SNM_GEOIP_ENABLED:'false',Snm__Dev__WebSourceDir:''},stdio:['ignore',log,log]});
  for(let i=0;i<100;i++){try{if((await fetch(origin+'/healthz')).ok)break;}catch{}if(processMaster.exitCode!==null)throw Error('Master stopped');await sleep(100);}
  const login=await (await fetch(origin+'/api/auth/login',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({username:'admin',password})})).json();const token=login.data.accessToken;
  async function api(p,method,body){const r=await fetch(origin+p,{method,headers:{'Content-Type':'application/json',Authorization:'Bearer '+token},body:body===undefined?undefined:JSON.stringify(body)});assert.ok(r.ok,`${method} ${p} ${r.status}`);return (await r.json()).data;}
  const node=await api('/api/nodes','POST',{publicName:'maintenance-ui-fixture'});
  browser=await chromium.launch({executablePath:process.env.SNM_CHROMIUM||undefined});page=await browser.newPage({viewport:{width:1440,height:1000}});const errors=[];page.on('pageerror',e=>errors.push(e.message));
  await page.goto(origin+'/admin/nodes');await page.getByPlaceholder('用户名',{exact:true}).fill('admin');await page.getByPlaceholder('密码',{exact:true}).fill(password);await page.getByRole('button',{name:'登录',exact:true}).click();await page.waitForURL('**/nodes');
  const row=page.getByRole('row').filter({hasText:'maintenance-ui-fixture'});await row.getByRole('button',{name:'维护',exact:true}).click();await page.getByText('节点维护',{exact:true}).waitFor();
  await page.getByPlaceholder('例如：系统更新、迁移或网络调整').fill('private maintenance UI fixture');
  const response=page.waitForResponse(r=>r.url().endsWith(`/nodes/${node.id}/maintenance`)&&r.request().method()==='POST');await page.getByRole('button',{name:'开始维护',exact:true}).click();assert.equal((await response).status(),200);await row.getByText('维护中',{exact:true}).waitFor();
  console.log('PASS list: start maintenance, saved reason and active badge');
  await row.getByRole('button',{name:'维护',exact:true}).click();await page.getByRole('button',{name:'结束维护',exact:true}).click();await row.getByText('维护中',{exact:true}).waitFor({state:'hidden'});
  assert.equal((await api(`/api/nodes/${node.id}`,'GET')).maintenance.active,false);console.log('PASS list: end maintenance');
  await page.goto(origin+`/admin/nodes/${node.id}`);await page.getByRole('button',{name:'维护',exact:true}).click();await page.getByText('节点维护',{exact:true}).waitFor();
  await page.setViewportSize({width:390,height:844});const modal=page.locator('.n-modal').filter({hasText:'节点维护'});assert.ok((await modal.boundingBox()).width<=390);
  await page.screenshot({path:path.join(art,'maintenance-mobile.png'),fullPage:true});
  await page.getByRole('button',{name:'开始维护',exact:true}).click();await page.getByText('维护中',{exact:true}).first().waitFor();console.log('PASS details: mobile maintenance dialog and save');
  await api(`/api/nodes/${node.id}/maintenance`,'POST',{until:new Date(Date.now()+10000).toISOString(),reason:'expiry fixture'});await page.reload();await page.getByText('维护中',{exact:true}).first().waitFor();
  await page.getByText('维护中',{exact:true}).first().waitFor({state:'hidden',timeout:16000});assert.equal((await api(`/api/nodes/${node.id}`,'GET')).maintenance.active,false);console.log('PASS automatic badge expiry without reload');
  assert.deepEqual(errors,[]);console.log('PASS no browser runtime errors');
 } catch(e){if(page){await page.screenshot({path:path.join(art,'browser-failure.png'),fullPage:true});fs.writeFileSync(path.join(art,'browser-failure.html'),await page.content());}throw e;}
 finally{if(browser)await browser.close();if(processMaster&&processMaster.exitCode===null){const closed=new Promise(r=>processMaster.once('exit',r));processMaster.kill();await closed;}fs.closeSync(log);if(path.dirname(temp)===os.tmpdir()&&path.basename(temp).startsWith('snm-maintenance-ui-'))fs.rmSync(temp,{recursive:true,force:true,maxRetries:5,retryDelay:100});}
})().catch(e=>{console.error(e);process.exitCode=1;});
