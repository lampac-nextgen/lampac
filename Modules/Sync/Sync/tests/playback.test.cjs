const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const read = file => readFileSync(path.join(__dirname, file), 'utf8');
const core = file => read('../../../../Core/plugins/' + file);
const sync = read('../plugins/sync_v2/invc-ws.js')
  .replace('{invc-rch_nws}', () => core('invc-rch_nws.js'))
  .replaceAll('{localhost}', 'https://example.org');

function client(seed) {
  const values = { lampac_nws_id: 'copied', lampac_unic_id: 'shared' };
  const Lampa = {
    Storage: {
      get: (k, fallback) => values[k] ?? fallback,
      set: (k, v) => { values[k] = v; },
      value: k => JSON.stringify(values[k]),
    },
    Utils: { uid: n => seed.repeat(n), addUrlComponent: (url, part) => url + (url.includes('?') ? '&' : '?') + part },
    Platform: { is: () => false },
  };
  const ctx = vm.createContext({
    Lampa, reqinfo: { user_uid: 'shared' }, clearTimeout, clearInterval,
    WebSocket: class {
      constructor(url) { this.url = url; }
    },
  });
  ctx.window = ctx;
  vm.runInContext(core('nws-client-es5.js'), ctx);
  vm.runInContext(sync, ctx);
  return ctx;
}

test('restored clients get separate socket IDs and keep the same sync account', () => {
  const a = client('a'), b = client('b');
  const id = ctx => new URL(ctx.nwsClient['example.org'].url).searchParams.get('id');
  assert.notEqual(id(a), id(b));
  for (const ctx of [a, b]) {
    assert.equal(ctx.lwsEvent.uid, 'shared');
    assert.equal(ctx.Lampa.Storage.get('lampac_unic_id'), 'shared');
    assert.equal(ctx.Lampa.Storage.get('lampac_nws_id'), id(ctx));
    const ws = ctx.nwsClient['example.org'];
    const url = ws.socket.url;
    ws.socket.readyState = 3;
    ws.connect();
    assert.equal(ws.socket.url, url);
  }
});

test('replacing a client stops its automatic reconnect', () => {
  const ctx = client('a');
  const old = ctx.nwsClient['example.org'];
  let retries = 0;
  ctx.setTimeout = () => { retries++; };
  old.socket.close = () => old.socket.onclose({});
  vm.runInContext(sync, ctx);
  assert.notEqual(ctx.nwsClient['example.org'], old);
  assert.equal(retries, 0);
});

test('sync applies deltas during playback and refreshes once on close, not on episode change', () => {
  const ctx = client('a');
  const events = {}, requests = [];
  let playing = false, refreshes = 0, current;
  ctx.Lampa.Arrays = {};
  ctx.Lampa.Favorite = { read(silent) {
    current = ctx.Lampa.Storage.get('favorite');
    if (!silent) refreshes++;
  }};
  ctx.Lampa.Player = { opened: () => playing, listener: { follow: (k, fn) => { events[k] = fn; } } };
  ctx.Lampa.Listener = { follow() {}, send() {} };
  ctx.document = { addEventListener: (k, fn) => { events[k] = fn; } };
  ctx.XMLHttpRequest = class {
    open(method, url) { this.url = url; }
    send() { requests.push(this); }
  };
  function reply(id) {
    const xhr = requests.shift();
    const rows = [{ id, card: { id }, categories: { history: id } }];
    Object.assign(xhr, { readyState: 4, status: 200, responseText: JSON.stringify({ rows, version: id }) });
    xhr.onreadystatechange();
  }
  vm.runInContext(read('../plugins/bookmark.js').replaceAll('{token}', ''), ctx);
  reply(1);
  assert.equal(refreshes, 1);
  playing = true;
  for (const id of [2, 3]) {
    events.lwsEvent({ detail: { name: 'system', data: 'reconnected' } });
    assert.ok(requests[0].url.includes('/changelog?since=' + (id - 1)));
    reply(id);
  }
  assert.deepEqual(Array.from(current.history), [3, 2, 1]);
  events.destroy?.();
  assert.equal(refreshes, 1);
  playing = false;
  events.close?.();
  assert.equal(refreshes, 2);
  events.close?.();
  assert.equal(refreshes, 2);
});
