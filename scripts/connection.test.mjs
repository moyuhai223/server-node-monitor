import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';

const source = await readFile(new URL('../web/sdk/snm-client.js', import.meta.url));
const { createClient } = await import('data:text/javascript;base64,' + source.toString('base64'));

function transport(t) {
  const listeners = {}, calls = [];
  const conn = {
    on(name, fn) { listeners[name] = fn; },
    onreconnecting(fn) { listeners.lost = fn; },
    onreconnected(fn) { listeners.reconnected = fn; },
    onclose(fn) { listeners.close = fn; },
    async start() {}, async stop() {},
    invoke(name) {
      assert.equal(name, 'GetSnapshot');
      return new Promise((resolve, reject) => calls.push({ resolve, reject }));
    },
  };
  globalThis.signalR = {
    HubConnectionBuilder: class {
      withUrl() { return this; } withHubProtocol() { return this; }
      withAutomaticReconnect() { return this; } configureLogging() { return this; }
      build() { return conn; }
    },
    protocols: { msgpack: { MessagePackHubProtocol: class {} } },
    HttpTransportType: { WebSockets: 1, LongPolling: 4 }, LogLevel: { Warning: 3 },
  };
  const client = createClient({ tick: false });
  t.after(async () => { await client.stop(); delete globalThis.signalR; });
  const seen = [];
  client.on('snapshot', state => seen.push(state.serverTs));
  return { client, listeners, seen, calls };
}
const snapshot = ts => ({ nodes: [], site: { theme: 'default' }, ts });

test('the footer uses the master version, not the SDK or theme version', async t => {
  const { client, listeners } = transport(t);
  await client.start();
  listeners.snapshot({ ...snapshot(1), site: { version: '3.2.1-rc.2', opts: '{"version":"8.8.8"}' } });
  assert.equal(client.state.site.version, '3.2.1-rc.2');
  listeners.snapshot(snapshot(2)); // older masters do not send a version
  assert.equal(client.state.site.version, '');
});

test('only the stock title follows the browser language across snapshots', async t => {
  const { client, listeners } = transport(t);
  const expected = /^zh(?:-|$)/i.test(globalThis.navigator?.language ?? 'zh') ? '闪电监控' : 'Lightning Monitor';
  assert.equal(client.state.site.title, expected);
  await client.start();
  listeners.snapshot({ ...snapshot(1), site: { title: '闪电监控 · Osaka', subtitle: 'Ops' } });
  assert.equal(client.state.site.title, '闪电监控 · Osaka');
  assert.equal(client.state.site.subtitle, 'Ops');
  listeners.snapshot({ ...snapshot(2), site: { title: '闪电监控' } });
  assert.equal(client.state.site.title, expected);
});

test('old refresh cannot relabel a new connection or overwrite a newer push', async t => {
  const { client, listeners, seen, calls } = transport(t);
  await client.start();
  listeners.snapshot(snapshot(1));
  const old = client.refresh();
  listeners.lost();
  const reconnect = listeners.reconnected();
  calls[0].resolve(snapshot(2));
  await old;
  assert.deepEqual(seen, [1]);
  listeners.snapshot(snapshot(4));
  calls[1].resolve(snapshot(3));
  await reconnect;
  assert.deepEqual(seen, [1, 4]);
});

test('failed pull, partial batch and malformed snapshot do not signal a complete resync', async t => {
  const { client, listeners, seen, calls } = transport(t);
  await client.start();
  listeners.snapshot(snapshot(1));
  listeners.lost();
  const re = listeners.reconnected();
  calls[0].reject(new Error('fixture unavailable'));
  await re;
  listeners.batch({ items: [], ts: 2 });
  listeners.snapshot({ ts: 3 });
  const requests = [client.refresh(), client.refresh()];
  assert.equal(calls.length, 2);
  assert.deepEqual(seen, [1]);
  calls[1].resolve(snapshot(4));
  await Promise.all(requests);
  assert.deepEqual(seen, [1, 4]);
});

test('close and stop invalidate outstanding snapshots without stale connection events', async t => {
  const { client, listeners, seen, calls } = transport(t);
  await client.start();
  listeners.lost();
  const re = listeners.reconnected();
  listeners.close();
  calls[0].resolve(snapshot(1));
  await re;
  assert.equal(client.state.connection, 'disconnected');
  await client.start();
  const later = client.refresh();
  await client.stop();
  calls[1].resolve(snapshot(2));
  await later;
  assert.deepEqual(seen, []);
  assert.equal(client.state.connection, 'idle');
});
