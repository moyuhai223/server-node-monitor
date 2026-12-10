// Optional browser regression. Run from the repository root with a Playwright Chromium installation:
// node scripts/nodeget-browser.cjs web/themes/nodeget   (or an extracted standalone ZIP directory)
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { chromium } = require(process.env.SNM_PLAYWRIGHT || 'playwright');
const dir = path.resolve(process.argv[2] || 'web/themes/nodeget');
const { id } = JSON.parse(fs.readFileSync(path.join(dir, 'theme.json'), 'utf8'));
const mount = `/themes/${id}/`;
const origin = 'http://nodeget.test';
const sdk = path.resolve(__dirname, '../web/sdk/snm-client.js');
// Only substitute the transport: use the real SDK, theme markup, CSS, JS and SVG files.
const transport = `const h={}; window.deliver=s=>h.snapshot(s); window.deliverBatch=s=>h.batch(s);
  class Builder { withUrl(){return this} withHubProtocol(){return this} withAutomaticReconnect(){return this}
    configureLogging(){return this} build(){return {on:(k,f)=>h[k]=f,onclose(){},onreconnecting(){},onreconnected(){},async start(){}}} }
  window.signalR={HubConnectionBuilder:Builder,HttpTransportType:{WebSockets:1,LongPolling:4},LogLevel:{Warning:3},protocols:{msgpack:{MessagePackHubProtocol:class{}}}};`;

async function check(browser, entry) {
  const page = await browser.newPage();
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  page.on('console', m => { if (m.type() === 'error' || m.text().includes('active theme changed')) errors.push(m.text()); });
  try {
    await page.route('**/*', route => {
      const url = new URL(route.request().url());
      if (url.origin !== origin) return route.abort();
      const p = url.pathname;
      if (p === '/vendor/snm-client.js') return route.fulfill({ path: sdk });
      if (p.startsWith('/vendor/signalr')) return route.fulfill({ contentType:'text/javascript', body:p.includes('protocol') ? '' : transport });
      if (p === '/') { // Master injects this base when the theme is active at the site root.
        const html = fs.readFileSync(path.join(dir, 'index.html'), 'utf8');
        return route.fulfill({ contentType:'text/html; charset=utf-8', body:html.replace('<head>', `<head><base href="${mount}">`) });
      }
      if (!p.startsWith(mount)) return route.abort();
      return route.fulfill({ path:path.join(dir, p.slice(mount.length) || 'index.html') });
    });
    await page.goto(origin + entry);
    const deliver = (showSpecs, os, showOs) => page.evaluate(s => window.deliver(s), {
      site:{ theme:id, showSpecs, showOs }, ts:Date.now(), nodes:[{ id:1, name:'Test', cc:'US', os, osIcon:'debian', live:{ status:1 } }],
    });
    await deliver(false, 'Debian 12', true);
    const icon = page.locator('.os-badge');
    const tooltip = page.getByRole('tooltip');
    await icon.hover();
    await tooltip.waitFor();
    assert.equal(await tooltip.textContent(), '操作系统：Debian 12');
    assert.ok(await icon.locator('svg').evaluate(svg => svg.getBBox().width > 0));
    await page.locator('[data-view="table"][type="button"]').click();
    await page.locator('.row-link').focus();
    await tooltip.waitFor();
    const focusedBefore = await page.locator('.row-link').elementHandle();
    await page.evaluate(() => window.deliverBatch({ts:Date.now(),items:[{id:1,status:1,cpu:650,mem:300,disk:100,ts:Date.now()}]}));
    assert.ok(await focusedBefore.evaluate(el => el === document.activeElement && el.isConnected));
    assert.equal(await tooltip.textContent(), '操作系统：Debian 12');
    await page.locator('.row-link').click();
    const stats = page.locator('#d-stats');
    assert.match(await stats.innerText(), /Debian 12/);
    await deliver(true, 'Debian 12', false);
    assert.doesNotMatch(await stats.textContent(), /Debian 12/);
    await deliver(false, 'Debian 12', true);
    assert.match(await stats.innerText(), /Debian 12/);
    await page.locator('#detail-back').click();
    await deliver(true, 'Debian 12', false);
    assert.doesNotMatch(await stats.textContent(), /Debian 12/);
    assert.equal(await icon.count(), 0);
    assert.equal(await page.locator('#os-tip').textContent(), '');
    await deliver(true, undefined);
    assert.equal(await icon.count(), 0);
    assert.deepEqual(errors, []);
    console.log(`PASS ${id} ${entry}: OS badge, hover, table focus, detail, privacy and missing OS`);
  } finally { await page.close(); }
}

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.SNM_CHROMIUM || undefined });
  try { for (const entry of [mount, '/']) await check(browser, entry); }
  finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
