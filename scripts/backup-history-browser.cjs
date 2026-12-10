// Local-only end-to-end test: a disposable Master, real admin build and Chromium.
const fs=require('node:fs'),path=require('node:path'),os=require('node:os'),net=require('node:net'),crypto=require('node:crypto');
const {spawn}=require('node:child_process');const assert=require('node:assert/strict');
const {chromium}=require(process.env.SNM_PLAYWRIGHT||'playwright');
const root=process.cwd(),art=path.resolve(process.env.SNM_TEST_OUTPUT||'artifacts/backup-history');
const sleep=ms=>new Promise(r=>setTimeout(r,ms));
(async()=>{
 fs.mkdirSync(art,{recursive:true});const temp=fs.mkdtempSync(path.join(os.tmpdir(),'snm-backup-ui-'));
 const server=net.createServer();await new Promise(r=>server.listen(0,'127.0.0.1',r));const port=server.address().port;await new Promise(r=>server.close(r));
 const origin=`http://127.0.0.1:${port}`,password=crypto.randomBytes(24).toString('hex');const log=fs.openSync(path.join(art,'browser-master.log'),'w');
 let processMaster,browser,page;
 try {
  fs.cpSync(path.join(art,'admin-dist'),path.join(temp,'wwwroot','admin'),{recursive:true});
  processMaster=spawn('dotnet',[path.resolve('src/SNM.Master/bin/Release/net10.0/snm-master.dll')],{cwd:path.resolve('src/SNM.Master'),windowsHide:true,env:{...process.env,ASPNETCORE_WEBROOT:path.join(temp,'wwwroot'),ASPNETCORE_ENVIRONMENT:'Production',SNM_LISTEN:origin,SNM_DATA_DIR:path.join(temp,'data'),SNM_ADMIN_PASSWORD:password,SNM_GEOIP_ENABLED:'false',Snm__Dev__WebSourceDir:''},stdio:['ignore',log,log]});
  for(let i=0;i<100;i++){try{if((await fetch(origin+'/healthz')).ok)break;}catch{}if(processMaster.exitCode!==null)throw Error('Master stopped');await sleep(100);}
  browser=await chromium.launch({executablePath:process.env.SNM_CHROMIUM||undefined});
  page=await browser.newPage({viewport:{width:1440,height:1000}});page.setDefaultTimeout(15000);
  const errors=[];page.on('pageerror',e=>errors.push(e.message));
  await page.goto(origin+'/admin/settings');await page.getByPlaceholder('用户名',{exact:true}).fill('admin');await page.getByPlaceholder('密码',{exact:true}).fill(password);await page.getByRole('button',{name:'登录',exact:true}).click();await page.waitForURL('**/settings');
  await page.getByText('数据库备份',{exact:true}).first().click();
  const panel=page.locator('.n-card').filter({has:page.getByText('定时备份',{exact:true})});
  await panel.getByRole('switch').click();
  for(const [name,value] of [['执行时间','0'],['保留份数','2']]) {
    const input=panel.locator('.n-form-item').filter({hasText:name}).locator('input');await input.fill(value);await input.press('Tab');
  }
  const saved=page.waitForResponse(r=>r.url().endsWith('/api/settings')&&r.request().method()==='PATCH');
  await panel.getByRole('button',{name:'保存备份计划'}).click();const cfg=(await (await saved).json()).data.backup;
  assert.deepEqual([cfg.autoEnabled,cfg.hour,cfg.keep],[true,0,2]);
  const scheduled=path.join(temp,'data','backups','scheduled');
  for(let i=0;i<90 && !(fs.existsSync(scheduled)&&fs.readdirSync(scheduled).some(n=>n.endsWith('.db')));i++)await sleep(1000);
  await panel.getByRole('button',{name:'刷新定时备份'}).click();const autoDownload=page.waitForEvent('download');
  await panel.getByRole('button',{name:'下载自动备份'}).click();
  assert.equal(fs.readFileSync(await (await autoDownload).path()).subarray(0,16).toString(),'SQLite format 3\0');
  console.log('PASS UI: persisted schedule, real hosted tick, download verified scheduled SQLite snapshot');
  await page.getByRole('button',{name:'创建一致性快照'}).click();
  await page.getByRole('button',{name:'检查兼容性'}).click();await page.getByText(/与当前 Master 一致/).waitFor();
  const scriptDownload=page.waitForEvent('download');await page.getByRole('button',{name:'下载离线恢复脚本'}).click();
  const scriptFile=await scriptDownload;assert.equal(scriptFile.suggestedFilename(),'restore-master.sh');assert.ok(fs.readFileSync(await scriptFile.path(),'utf8').includes('--dry-run'));
  console.log('PASS UI: compatibility and download offline recovery script');
  const event=page.waitForEvent('download');await page.getByRole('button',{name:'下载',exact:true}).click();
  const downloaded=await event;assert.equal(fs.readFileSync(await downloaded.path()).subarray(0,16).toString(),'SQLite format 3\0');
  await page.getByRole('button',{name:'删除',exact:true}).click();await page.getByRole('button',{name:'确定',exact:true}).click();
  await page.getByText('尚无手动备份',{exact:true}).waitFor();console.log('PASS UI: create, download SQLite, confirm deletion');
  await page.getByText('大屏主题',{exact:true}).first().click();
  for(const n of [1,2]) {
    const out=path.join(temp,`fixture-${n}.zip`);fs.writeFileSync(path.join(temp,'theme.json'),JSON.stringify({id:'ui-history',name:'UI Fixture',version:'1.0'}));fs.writeFileSync(path.join(temp,'index.html'),`<html>edition ${n}</html>`);
    require('node:child_process').execFileSync('python',['-m','zipfile','-c',out,'theme.json','index.html'],{cwd:temp,windowsHide:true});
    const uploaded=page.waitForResponse(r=>r.url().endsWith('/api/settings/themes') && r.request().method()==='POST');await page.locator('input[type=file]').setInputFiles(out);assert.equal((await uploaded).status(),201);
  }
  await page.locator('.n-card').filter({has:page.getByText('UI Fixture',{exact:true})}).getByRole('button',{name:'版本历史'}).click();
  await page.getByRole('button',{name:'回退到此版'}).click();const restored=page.waitForResponse(r=>r.url().endsWith('/restore'));await page.getByRole('button',{name:'确定',exact:true}).click();assert.equal((await restored).status(),200);
  assert.match(await (await fetch(origin+'/themes/ui-history/')).text(),/edition 1/);assert.deepEqual(errors,[]);
  console.log('PASS UI: upload same version twice, rollback, verify public HTML; no browser runtime errors');
 } catch(e){if(page){await page.screenshot({path:path.join(art,'browser-failure.png'),fullPage:true});fs.writeFileSync(path.join(art,'browser-failure.html'),await page.content());}throw e;}
 finally{if(browser)await browser.close();if(processMaster&&processMaster.exitCode===null){const closed=new Promise(r=>processMaster.once('exit',r));processMaster.kill();await closed;}fs.closeSync(log);if(path.dirname(temp)===os.tmpdir()&&path.basename(temp).startsWith('snm-backup-ui-'))fs.rmSync(temp,{recursive:true,force:true,maxRetries:5,retryDelay:100});}
})().catch(e=>{console.error(e);process.exitCode=1;});


