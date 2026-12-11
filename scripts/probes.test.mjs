import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';

// Import as module independently of the caller's package.json/type.
const asModule = async path => import('data:text/javascript;base64,' + Buffer.from(await readFile(new URL(path, import.meta.url), 'utf8')).toString('base64'));
const { probeStats } = await asModule('../web/themes/panorama/probes.js');

test('probe statistics distinguish no data, unsupported, loss, real zero RTT and stale data', () => {
  assert.equal(probeStats({ points: [], interval: 10 }).failurePct, null);
  assert.equal(probeStats({ points: [{ state: 3, us: -1, ts: 1000 }], interval: 10 }, 1000).failurePct, null);
  const stats = probeStats({ interval: 10, points: [
    { state: 0, us: 0, ts: 1000 }, { state: 0, us: 20000, ts: 2000 },
    { state: 1, us: -1, ts: 3000 }, { state: 2, us: -1, ts: 4000 }, { state: 3, us: -1, ts: 5000 },
  ] }, 100000);
  assert.equal(stats.failurePct, 50); assert.equal(stats.averageMs, 10); assert.equal(stats.samples, 4); assert.equal(stats.stale, true);
});

test('SDK merges sequenced deltas, repairs gaps once and never resurrects deleted routes', async () => {
  const handlers = new Map();
  const connection = { on: (name, fn) => handlers.set(name, fn), onreconnecting() {}, onreconnected() {}, onclose() {}, async start() {}, async stop() {} };
  globalThis.window = {};
  globalThis.signalR = {
    HttpTransportType: { WebSockets: 1, LongPolling: 4 }, LogLevel: { Warning: 3 },
    protocols: { msgpack: { MessagePackHubProtocol: class {} } },
    HubConnectionBuilder: class {
      withUrl() { return this; } withHubProtocol() { return this; } withAutomaticReconnect() { return this; }
      configureLogging() { return this; } build() { return connection; }
    },
  };
  const { createClient } = await asModule('../web/sdk/snm-client.js');
  const client = createClient({ tick: false }); await client.start();
  const point = i => ({ ts: BigInt(i * 1000), state: 0, us: BigInt(i) });
  const route = (stream, end) => ({ id: 2, name: 'route', stream, end,
    points: Array.from({length: Math.min(60, end)}, (_, i) => point(Math.max(1, end - 59) + i)) });
  const snapshot = (p) => handlers.get('snapshot')({ nodes: [{ id: 1, probes: [p] }] });
  const send = (stream, end, ...ids) => handlers.get('probeDelta')({ id: 1, updates: [{ id: 2, stream, end, points: ids.map(point) }] });
  const current = () => client.state.nodes[0].probes[0];
  const flush = () => new Promise(resolve => setImmediate(resolve));
  let calls = 0, reply;
  connection.invoke = (method, id, target) => {
    assert.deepEqual([method, id, target], ['GetProbeWindow', 1, 2]); calls++;
    return new Promise(resolve => { reply = resolve; });
  };
  assert.equal(handlers.has('probes'), false); // no legacy wire path
  snapshot(route(1, 59));
  send(1, 61, 59, 60, 61); send(1, 61, 61);
  assert.deepEqual(current().points.map(p => p.us), Array.from({length:60}, (_, i) => i + 2));
  send(1, 63, 63); send(1, 64, 64); assert.equal(calls, 1);
  reply(route(1, 63)); await flush();
  assert.equal(current().end, 64); assert.equal(current().points[0].us, 5);
  send(2, 1, 1); reply(route(2, 1)); await flush();
  send(1, 65, 65); assert.deepEqual(current().points.map(p => p.us), [1]);
  send(2, 4, 4); handlers.get('nodes')([{ id: 1, probes: [] }]);
  reply(route(2, 4)); await flush();
  assert.deepEqual(client.state.nodes[0].probes, []);
  handlers.get('nodes')([]); send(2, 5, 5);
  assert.equal(client.state.nodes.length, 0);
  snapshot(route(3, 1)); send(3, 4, 4); // repair in flight
  handlers.get('snapshot')({site:{showOs:false,showCountry:false,showProbes:false},nodes:[
    {id:1, cc:'SG', os:'Debian 12', osIcon:'debian', probes:[route(3, 4)]}]});
  reply(route(3,4)); await flush(); send(3,5,5);
  assert.deepEqual(client.state.nodes[0].probes, []);
  assert.equal(client.state.nodes[0].cc, ''); assert.equal(client.state.nodes[0].os, '');
  assert.equal(client.state.nodes[0].osIcon, '');
  await client.stop(); delete globalThis.window; delete globalThis.signalR;
});

test('compact RTT panel keeps successful islands, real zero and one bounded SVG per route; privacy purges DOM', async () => {
  const { renderProbePanel } = await asModule('../web/sdk/probe-panel.js');
  class Element {
    constructor(tag) { this.tag = tag; this.dataset = {}; this.children = []; this.attrs = {}; }
    setAttribute(k,v) { this.attrs[k] = v; }
    append(...items) { this.children.push(...items); }
    replaceChildren(...items) { this.children = items; }
  }
  const prev = globalThis.document;
  try {
    globalThis.document = { createElement: t => new Element(t), createElementNS: (_,t) => new Element(t), createDocumentFragment: () => new Element('fragment') };
    const panel = new Element('section'), route = {id: 1, kind:0, name:'Public', stream:1, end:3, points:[{state:0,us:0},{state:1,us:-1},{state:0,us:15500}]};
    renderProbePanel(panel,{id:1,probes:[route]},true);
    const row=panel.children[0].children[1]; assert.equal(row.children.at(-1).textContent,'15.5 ms');
    assert.deepEqual(row.children[2].children[0].attrs.d.match(/[ML]/g),['M','M']);
    renderProbePanel(panel,{id:2,probes:[{...route,points:[...route.points.slice(0,2),{state:3,us:-1}]}]},true);
    assert.equal(panel.children[0].children[1].children.at(-1).textContent,'不支持');
    renderProbePanel(panel,{id:2,probes:[]},false);assert.equal(panel.hidden,true);assert.deepEqual(panel.children,[]);
  } finally { if (prev === undefined) delete globalThis.document; else globalThis.document = prev; }
});
