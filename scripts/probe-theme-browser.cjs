// Usage: node scripts/probe-theme-browser.cjs [extracted-theme-root] [comma-separated theme IDs]
// Real packaged markup, scripts, Vue charts and SDK. Only the local SignalR transport is replaced.
const fs = require('node:fs'), path = require('node:path'), assert = require('node:assert/strict');
const { chromium } = require(process.env.SNM_PLAYWRIGHT || 'playwright');
(async () => { const root = path.resolve(process.argv[2] || 'web/themes'), ids = (process.argv[3] || 'default,minimal,nodeget,panorama,emerald').split(','); const browser = await chromium.launch({ executablePath: process.env.SNM_CHROMIUM || undefined }); try {
    for (const id of ids) {
        const page = await browser.newPage();
        page.setDefaultTimeout(6500);
        const errors = [];
        page.on('pageerror', e => errors.push(e.message));
        const mount = '/themes/' + id + '/', origin = 'http://snm.test';
        await page.route('**/*', async (r) => { const u = new URL(r.request().url()); if (u.origin !== origin)
            return r.abort(); const f = u.pathname; if (f.startsWith('/vendor/signalr'))
            return r.fulfill({ contentType: 'text/javascript', body: f.includes('protocol') ? '' : `const h={};class B{withUrl(){return this}withHubProtocol(){return this}withAutomaticReconnect(){return this}configureLogging(){return this}build(){return {on:(n,f)=>h[n]=f,onclose(){},onreconnected(){},onreconnecting(){},async start(){window.fire=(n,v)=>h[n](v)}}}}window.signalR={HubConnectionBuilder:B,HttpTransportType:{WebSockets:1,LongPolling:4},LogLevel:{Warning:3},protocols:{msgpack:{MessagePackHubProtocol:class{}}}};` }); const file = f.startsWith('/vendor/') ? path.resolve('web/sdk', path.basename(f)) : path.join(root, decodeURIComponent(f.replace(/^\/themes\//, '')), f.endsWith('/') ? 'index.html' : ''); if (!fs.existsSync(file) || !fs.statSync(file).isFile())
            return r.fulfill({ status: 404, body: '' }); return r.fulfill({ path: file }); });
        await page.goto(origin + mount + (id === 'emerald' ? '#/node/1' : ''));
        await page.waitForFunction(() => typeof window.fire === 'function');
        const now = Date.now(), route = { id: 7, kind: 0, name: 'RTT-QA', interval: 10, stream: 1, end: 0, points: [] };
        const snapshot = (showProbes, r) => page.evaluate(v => fire('snapshot', v), { site: { theme: id, showProbes }, nodes: [{ id: 1, name: 'Probe QA', live: { status: 1, ts: now }, probes: [r] }], ts: now });
        await snapshot(true, route);
        if (id === 'nodeget')
            await page.locator('.node-card,.row-link,[data-id="1"]').first().click();
        await page.getByText('RTT-QA', { exact: true }).first().waitFor();
        const panel = page.locator('[data-ping-panel]');
        await panel.getByText('等待首个样本', { exact: false }).first().waitFor();
        const samples = [{ state: 0, us: 12000, ts: now - 30000 }, { state: 1, us: -1, ts: now - 20000 }, { state: 0, us: 0, ts: now - 10000 }];
        await page.evaluate(v => fire('probeDelta', v), { id: 1, updates: [{ id: 7, stream: 1, end: 3, points: samples }] });
        await panel.getByText(/0(?:\.0+)?\s*ms/i).first().waitFor();
        await panel.locator('svg[role=img], canvas').first().waitFor();
        if (['default', 'minimal', 'nodeget'].includes(id)) {
            const line = await panel.locator('path[data-rtt]').getAttribute('d');
            assert.equal((line.match(/M/g) || []).length, 2);
            assert.equal(((await panel.locator('[data-samples]').getAttribute('d')).match(/M/g) || []).length, 2);
        }
        if (id === 'nodeget') {
            for (const dark of [false, true]) {
                await page.locator('html').evaluate((el, value) => el.classList.toggle('dark', value), dark);
                const info = await panel.locator('svg[role=img]').evaluate(svg => {
                    const rgb = c => c.match(/[\d.]+/g).slice(0, 3).map(Number);
                    const luminance = c => rgb(c).map(x => x / 255).map(x => x <= .04045 ? x / 12.92 : ((x + .055) / 1.055) ** 2.4).reduce((v,x,i) => v + x * [.2126,.7152,.0722][i],0);
                    // Resolve the theme's solid card background even when the SVG is transparent.
                    const swatch = document.createElement('i'); swatch.style.color = 'var(--card-solid)'; svg.parentElement.append(swatch);
                    const bg = luminance(getComputedStyle(swatch).color); swatch.remove();
                    const fg = luminance(getComputedStyle(svg.querySelector('[data-rtt]')).stroke);
                    return {contrast:(Math.max(bg,fg)+.05)/(Math.min(bg,fg)+.05),height:svg.getBoundingClientRect().height};
                });
                console.log('nodeget', dark ? 'dark' : 'light', 'contrast', info.contrast.toFixed(2), 'height', info.height);
                assert.ok(info.contrast >= 3 && info.height >= 48, 'Ping line must be visible against its chart background');
            }
        }
        await snapshot(false, { ...route, points: samples, end: 3 });
        await panel.waitFor({ state: 'hidden' });
        assert.equal(await page.getByText('RTT-QA', { exact: true }).count(), 0);
        await snapshot(true, { ...route, points: samples, end: 3 });
        await panel.getByText('RTT-QA', { exact: true }).first().waitFor();
        assert.deepEqual(errors, []);
        console.log('PASS', id, 'waiting / delta + 0ms / chart / privacy off-on');
        await page.close();
    }
}
finally {
    await browser.close();
} })().catch(e => { console.error(e.message); process.exitCode = 1; });
