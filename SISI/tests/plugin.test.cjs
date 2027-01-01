const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const template = fs.readFileSync(path.join(__dirname, '../plugins/sisi.js'), 'utf8');
const origin = 'https://lampac.test';
const item = { name: 'Video', video: 'https://media.test/clip.mp4', picture: '', bookmark: {site: 'xds'} };

function setup({ history = false, all = true, spider = true, pageOrigin, handlers = {} } = {}) {
  const requests = [];
  const stored = new Map();
  const calls = {};
  const timers = [];
  const window = {location: pageOrigin ? {origin: pageOrigin} : undefined};
  const menu = [
    {title: 'XVideos', playlist_url: origin + '/xds'},
    {title: 'XVideos RED', playlist_url: origin + '/xdsred'},
    {title: 'Variant', playlist_url: origin + '/xdsgay'},
    {title: 'Bookmarks', playlist_url: origin + '/sisi/bookmarks'},
    {title: 'History', playlist_url: origin + '/sisi/historys'}
  ];
  const settings = { settings_api: 2, scope: 'server', revision: '2', capabilities: ['video_modes'], sites: [
    {id: 'xds', title: 'XVideos', video_mode: 'direct', dual_video: true, inherited: true},
    {id: 'xdsred', title: 'XVideos RED', video_mode: 'server', dual_video: true, inherited: false}
  ], routes: [] };
  const $ = () => ({
    append() {},
    text(value) { return {html: () => String(value).replace(/&/g,'&amp;').replace(/</g,'&lt;')}; }
  });
  function request(raw, done, fail, payload, options) {
    const url = new URL(raw);
    requests.push({url, payload, options});
    if (handlers[url.pathname]) return handlers[url.pathname](url, done, fail, payload);
    if (url.pathname === '/sisi/preferences') return done(settings);
    if (url.pathname === '/sisi') return done({channels: menu});
    if (url.pathname === '/rch/check/connected') return done({});
    done({list: [Object.assign({},item)]});
  }
  function Network() {
    this.timeout = this.clear = () => {};
    this.silent = this.native = request;
  }
  function Status(n) {
    const rows = {};
    const completed = () => { if (!--n) this.onComplite(rows); };
    this.error = completed;
    this.append = (key, value) => { rows[key] = value; completed(); };
  }
  const Lampa = {
    Storage: {
      get: (key, def) => stored.has(key) ? stored.get(key) : def,
      set: (key, value) => stored.set(key, value),
      field: key => key === 'sisi_history'
    },
    Arrays: {getKeys: Object.keys}, Lang: {add() {}, translate: key => key},
    Platform: {is: () => false}, Reguest: Network, Status,
    Listener: {follow() {}}, Component: {add() {}},
    Search: {addSource: source => { calls.search = source; }},
    Maker: {module: () => null},
    Input: {edit: (options, submit) => { calls.input = options; calls.submit = submit; }},
    Activity: {push: activity => { calls.activity = activity; }, active: () => null},
    Select: {show: options => { calls.select = options; }},
    Controller: {enabled: () => ({name: 'menu'}), toggle() {}},
    Loading: {start() {}, stop() {}}, Noty: {show: value => { calls.notice = value; }},
    Player: {play: value => { calls.video = value; }, playlist() {}, callback() {}},
    Utils: {
      uid: () => 'fixture', addSource: value => value, capitalizeFirstLetter: value => value,
      addUrlComponent: (url, param) => url + (url.includes('?') ? '&' : '?') + param
    }
  };
  const source = template
    .replaceAll('{localhost}', origin).replaceAll('{token}', 'example')
    .replaceAll('{push_all}', String(all)).replaceAll('{historySave}', String(history))
    .replace('{rch_websoket}', 'var hostkey = "fixture"; function rchRun(json, done) { done(); }')
    .replace('Lampa.Search.addSource(Search);', spider ? 'Lampa.Search.addSource(Search);' : '')
    .replace(/\}\)\(\);\s*$/, 'window.test = {Api, ApiPWA, play, openSisiSearch, showSourceMenu, selectVideoRoutes, setLocalMode, acceptSettings, parseHlsVariants, refreshCatalogs, canDirectCatalog, qualityDefault, renderCardBadges, wireSisiLine, mapPlaylistLine, openSiteProxySettings, openProxyProfiles, catalogUrl, requestPreferences};})();');
  vm.runInNewContext(source, {window, Lampa, $, URL, clearTimeout() {}, setTimeout: fn => timers.push(fn)});
  return {t: window.test, Lampa, requests, stored, calls, menu, settings, timers};
}

test('menu, account and token routes use the configured server, including an RCH retry', () => {
  let count = 0;
  const h = setup({handlers: {'/phub': (url, ok) => ok(++count === 1 ? {rch:true} : {list:[]})}});
  h.t.Api.menu(() => {}, assert.fail);
  assert.equal(h.requests[0].url.searchParams.get('token'), 'example');
  assert.ok(h.requests[0].url.searchParams.has('rchtype'));
  for (const url of ['https://cdn.test/media.m3u8', 'https://cdn.test/?next=' + origin,
    origin + '.external.test/proxy/file', 'https://lampac.test@cdn.test/media.m3u8']) {
    assert.equal(h.t.Api.account(url), url);
    assert.equal(new h.t.ApiPWA().account(url, true), url);
  }
  h.t.Api.view({url: origin + '/phub'}, () => {}, assert.fail);
  assert.equal(count, 2);
  assert.equal(h.requests.at(-1).url.searchParams.get('token'), 'example');
});

test('only a same-origin client tries admin preferences and read-only sessions can still browse', () => {
  const prefs = '/sisi/preferences';
  const denied = (url, done, fail) => fail({status:403});
  for (const [pageOrigin, paths] of [[origin, [prefs + '/admin', prefs]], ['https://client.test', [prefs]]]) {
    const h = setup({pageOrigin, handlers:{[prefs + '/admin']: denied}});
    let complete = false;
    h.t.requestPreferences(false, () => { complete = true; }, assert.fail);
    assert.ok(complete);
    assert.deepEqual(h.requests.map(r => r.url.pathname), paths);
    for (const req of h.requests) assert.equal(req.url.origin, origin);
    let rejected = false;
    h.t.requestPreferences({site:'xds'}, assert.fail, () => { rejected = true; });
    assert.ok(rejected);
    assert.equal(h.requests.length, paths.length);
  }
});

test('legacy servers explain unavailable route settings and still serve catalogs', () => {
  const prefs = '/sisi/preferences';
  for (const [respond, message] of [
    [(url, ok, fail) => fail({status:404}), /обновление SISI/],
    [(url, ok) => ok({settings_api:1}), /обновление SISI/],
    [(url, ok, fail) => fail({status:403}), /Доступ к настройкам ограничен/],
    [(url, ok, fail) => fail({status:0}), /Не удалось загрузить/]
  ]) {
    const h = setup({handlers:{[prefs]:respond}});
    h.t.acceptSettings({...h.settings, can_write:true});
    for (const open of [h.t.openSiteProxySettings, h.t.openProxyProfiles]) {
      open();
      assert.equal(h.calls.select.items.length,1);
      const [row] = h.calls.select.items;
      assert.match(row.title,message);
      assert.ok(row.noenter);
      assert.equal(typeof h.calls.select.onBack,'function');
    }
    let rejected = false;
    h.t.requestPreferences({site:'xds'}, assert.fail, () => { rejected = true; });
    assert.ok(rejected);
    assert.ok(h.requests.every(req => !req.payload));
    let items;
    h.t.Api.view({url:origin+'/xds'}, data => { items = data.results; }, assert.fail);
    assert.equal(items.length,1);
  }
});

test('internal search keeps queries out of plugin storage and includes optional providers', () => {
  const h = setup();
  h.t.openSisiSearch();
  assert.equal(h.calls.input.nosave, true);
  const query = 'a & b';
  h.calls.submit(query);
  assert.equal(h.calls.activity.params.sisiSearch, query);
  const {params, ...savedActivity} = h.calls.activity;
  assert.ok(!JSON.stringify(savedActivity).includes(query));
  let rows;
  h.t.Api.main(h.calls.activity, value => { rows = value; }, assert.fail);
  assert.equal(rows.length, 3);
  for (const row of rows) assert.equal(new URL(row.url).searchParams.get('search'), query);
  assert.ok(rows.some(row => new URL(row.url).pathname === '/xdsgay'));
  assert.ok(rows.some(row => new URL(row.url).pathname === '/xdsred'));
  assert.ok(!Array.from(h.stored.values()).some(value => JSON.stringify(value).includes(query)));
});

test('global search registration remains conditional and More preserves the query exactly once', () => {
  assert.equal(setup({spider:false}).calls.search, undefined);
  const h = setup();
  let rows;
  h.calls.search.search({query:'a & b'}, value => { rows = value; });
  assert.equal(rows.length, h.menu.length);
  h.calls.search.onMore({query:'a & b', data:rows[0]}, () => {});
  assert.equal(new URL(h.calls.activity.url).searchParams.has('search'),false);
  assert.deepEqual(new URL(h.t.catalogUrl(h.calls.activity)).searchParams.getAll('search'), ['a & b']);
});

test('playback preserves native primary/reserve and the recording of watch history is conditional', () => {
  for (const history of [false, true]) {
    const h = setup({history});
    h.t.play({...item, video:origin+'/proxy/media.mp4', video_reserve:'https://media.test/backup.mp4'});
    assert.equal(h.calls.video.url_reserve, 'https://media.test/backup.mp4');
    assert.equal(new URL(h.calls.video.url).searchParams.get('token'), 'example');
    assert.equal(h.requests.some(x => x.url.pathname === '/sisi/history/add'), history);
  }
});

test('dual links honor the inherited order, local direct choice and new server defaults', () => {
  const h = setup();
  const direct = 'https://media.test/file.mp4';
  const proxy = origin + '/proxy/file.mp4';
  const data = {qualitys: {'1080p':direct}, qualitys_proxy: {'1080p':proxy}};
  h.t.acceptSettings(h.settings);
  assert.equal(h.t.selectVideoRoutes(data,'xds'), data);
  assert.equal(h.t.selectVideoRoutes(data,'xdsred').qualitys['1080p'], proxy);
  h.t.setLocalMode('xds', 'video','server');
  assert.equal(h.t.selectVideoRoutes(data,'xds').qualitys['1080p'], proxy);
  h.t.setLocalMode('xds', 'video','direct');
  assert.equal(h.t.selectVideoRoutes(data,'xds').qualitys_proxy, null);
  assert.equal(h.t.selectVideoRoutes(data,'xds').qualitys['1080p'], direct);
});

test('quick actions do not receive site checkmarks and push_all is respected', () => {
  const h = setup({all:false});
  h.t.showSourceMenu(h.menu);
  assert.equal(h.calls.select.items.some(row => row.title === 'Все сайты'), false);
  const actions = h.calls.select.items.filter(row => row.quickAction);
  assert.ok(actions.some(row => row.search_all));
  assert.ok(actions.some(row => /bookmarks/.test(row.playlist_url)));
  assert.ok(actions.every(row => !row.selected));
});

test('HLS selection keeps external child URLs free of credentials and complex masters intact', () => {
  const h = setup();
  const master = origin + '/proxy/master.m3u8';
  const variants = '#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=2000,RESOLUTION=1920x1080\nchild.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=1000,RESOLUTION=1280x720\nhttps://media.test/v.m3u8';
  const parsed = h.t.parseHlsVariants(variants, master, 'xds');
  assert.equal(new URL(parsed[0].url).searchParams.get('token'),'example');
  assert.equal(parsed[1].url,'https://media.test/v.m3u8');
  assert.equal(h.t.parseHlsVariants(variants+'\n#EXT-X-MEDIA:TYPE=AUDIO,URI="audio.m3u8"', master,'xds').length,0);
});

test('health refresh checks only a visible local catalog granted by the server', () => {
  let reads = 0;
  const h = setup({handlers: {
    '/sisi/preferences': (url, ok) => {
      assert.equal(url.searchParams.get('catalog_health'), '1');
      ok(++reads === 1
        ? {checking:true, probes:['xdsred', 'absent'], leases:{xdsred:'sample', absent:'wrong'}}
        : {checking:false, probes:[], catalog:{xdsred:{available:true, checked:Date.now(), route:'server'}}});
    }
  }});
  h.t.acceptSettings({...h.settings, capabilities:['catalog_health']});
  h.t.refreshCatalogs(h.menu, () => true, () => {});
  assert.equal(h.timers.length, 1);
  h.timers.shift()();
  const probes = h.requests.filter(x => x.url.searchParams.has('_sisi_probe'));
  assert.equal(probes.length,1);
  assert.equal(probes[0].url.pathname,'/xdsred');
  assert.equal(probes[0].url.searchParams.get('pg'),'1');
  assert.equal(probes[0].url.searchParams.get('_sisi_probe'),'sample');
  assert.equal(probes[0].url.searchParams.get('token'),'example');
  assert.equal(reads,2);
});

test('the next Chaturbate lookup gets a fresh URL; rejected playlists never reach the player', () => {
  const h = setup({handlers: {
    '/chu/potok': (url, ok) => ok({qualitys:{Auto:'https://media.test/live.m3u8'}}),
    '/live.m3u8': (url, ok, fail) => fail({status:403})
  }});
  const room = {name:'Room', json:true, video:origin+'/chu/potok?room=example'};
  h.t.play(room);
  h.t.play(room);
  const lookups = h.requests.filter(x => x.url.pathname === '/chu/potok');
  assert.equal(lookups.length,2);
  const nonces = lookups.map(x => x.url.searchParams.get('_sisi_live'));
  assert.ok(nonces.every(Boolean));
  assert.notEqual(nonces[0],nonces[1]);
  assert.equal(h.calls.video,undefined);
  assert.match(h.calls.notice,/403/);
});

test('the shipped Lampac RCH templates still form a valid plugin for each history mode', () => {
  const shared = name => fs.readFileSync(path.join(__dirname,'../../Core/plugins', name + '.js'),'utf8');
  for (const enabled of [false,true]) {
    const rendered = template.replace('{rch_websoket}', () => shared('rch_nws'))
      .replaceAll('{invc-rch_nws}', () => shared('invc-rch_nws'))
      .replaceAll('{invc-rch}', () => shared('invc-rch'))
      .replaceAll('{localhost}',origin).replaceAll('{token}','')
      .replaceAll('{push_all}',String(enabled)).replaceAll('{historySave}',String(enabled));
    assert.doesNotThrow(() => new vm.Script(rendered));
  }
});

test('right reveals existing items then fetches the next page for the same search; down keeps its native behavior', () => {
  const card = n => ({...item, video:'https://media.test/'+n+'.mp4'});
  const h = setup({handlers:{'/xds':(url, ok) => {
    assert.equal(url.searchParams.get('pg'),'2');
    assert.equal(url.searchParams.get('search'),'words');
    ok({list:[card(4),card(5)],total_pages:2});
  }}});
  const row = {url:origin+'/xds?search=words', results:[0,1,2,3,4].map(card),total_pages:2};
  const node = () => ({render:() => ({style:{}})});
  const line = {active:1, items:[node(),node()], scroll:{render:() => ({clientWidth:900})},
    use(hooks) { this.hooks = hooks; }, emit(event) { assert.equal(event,'createAndAppend'); this.items.push(node()); }};
  const down = () => {};
  const controller = {right() {}, down};
  h.Lampa.Controller.own = () => false;
  h.t.wireSisiLine(line,row);
  line.hooks.onController(controller);
  controller.right();
  assert.equal(line.items.length,5);
  assert.equal(h.requests.length,0);
  line.active = 4;
  controller.right();
  assert.equal(line.items.length,6);
  assert.equal(row.results.length,6);
  assert.equal(controller.down,down);
  line.active = 5;
  controller.right();
  assert.equal(h.requests.length,1);
});

test('catalog cards retain native signed and resized Lampac image links', () => {
  const h = setup();
  for (const picture of [origin+'/proxyimg/cover', origin+'/proxyimg:320:180/cover','https://media.test/image.jpg']) {
    const row = h.t.mapPlaylistLine({results:[{...item,picture}]});
    assert.equal(row.results[0].picture,picture);
    assert.equal(row.results[0].poster,picture);
  }
});
