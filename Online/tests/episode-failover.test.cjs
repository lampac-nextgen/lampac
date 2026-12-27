const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const plugin = fs.readFileSync(path.join(__dirname, '..', 'plugin.js'), 'utf8');

function createHarness(options = {}) {
  const start = plugin.indexOf('  function fallbackVoiceKey(');
  const end = plugin.indexOf('  function formatEpisodeNumber(', start);
  assert.ok(start >= 0 && end > start, 'production episode failover must exist');
  const requested = [];
  const switched = [];
  const seeks = [];
  const subtitles = [];
  const playerEvents = new Map();
  const videoEvents = new Map();
  const listener = events => ({
    follow(name, fn) { events.set(name, fn); },
    remove(name, fn) { if (events.get(name) === fn) events.delete(name); }
  });
  const origin = 'https://lampac.invalid/';
  const item = { season: 3, episode: 1, voice_name: 'LE-Production', url: 'https://lampac.invalid/old.m3u8',
    headers: { Old: 'yes' }, timeline: { time: 7 }, ...options.item };
  let active = item;
  let video = { currentTime: options.position ?? 12.5, duration: 30 };
  const logicalNode = data => ({
    getAttribute(key) { return key === 'data-json' ? JSON.stringify(data) : (data[key] ?? null); },
    textContent: data.text || '',
    classList: { contains(name) { return name === 'active' && Boolean(data.active); } }
  });
  // Browser runs also exercise the parser against real HTML. These fixtures isolate the network and player contracts.
  const html = {
    season: {items:[{ s: 1, method: 'link', url: '/lite/wrong-season' }, { s: 3, method: 'link', url: '/lite/season3' }]},
    wrongVoice: {buttons:[{ text: 'Other voice', active: true, url:'/lite/other-voice'}],
      items:[{ s: 3, e: 1, method:'call', url:'/lite/wrong-voice'}]},
    season3: {buttons:[{ text: 'Other voice', active: true, url:'/lite/other-voice'},
      { text: '  le-production ', url:'/lite/voice'}]},
    voice: {buttons:[{ text:'LE-Production', active:true }],
      items:[{ s:3,e:2,method:'call',url:'/lite/wrong-episode'}, {s:3,e:1,method:'call',url:'/lite/episode'}]},
  };
  const routes = {'/lite/first':'season','/lite/second':'season','/lite/season3':'season3','/lite/voice':'voice'};
  const context = vm.createContext({
    URL, AbortController, setTimeout, clearTimeout,
    Defined: { localhost: origin },
    account: url => {const u=new URL(url);u.searchParams.set('test_account','yes');return u.href;},
    addHeaders: () => ({'X-Fixture':'1'}),
    escapeHtml: value => value.replace(/</g, '&lt;'),
    DOMParser: class {
      parseFromString(body) {
        const nodes = html[body] || {};
        return { querySelectorAll(query) {
          return (query.indexOf('.videos__button')===0 ? nodes.buttons || [] : nodes.items || []).map(logicalNode);
        } };
      }
    },
    fetch: async (url, config) => {
      const parsed = new URL(url);
      assert.equal(parsed.searchParams.get('test_account'),'yes');
      assert.equal(config.headers['X-Fixture'],'1');
      assert.equal(config.redirect,'error');
      requested.push(parsed.pathname);
      if (options.fetch) {
        const response = await options.fetch(parsed.pathname, config.signal);
        if (response) return response;
      }
      if (parsed.pathname === '/lite/episode') {
        return {ok:true,json:async()=>({method:'play',url:'/new.m3u8',quality:{'1080p':'/new.m3u8'},headers:{ New:'yes' }})};
      }
      const content=routes[parsed.pathname];
      return {ok:Boolean(content),text:async()=>content||''};
    },
    Lampa: {
      Storage: {field: key=>key==='player' ? (options.player || 'inner') : 1080},
      Lang: {translate: ()=>'Trying {source}'},
      Noty: {show: text=>switched.push(text)},
      Player: {playdata:()=>active, listener:listener(playerEvents), subtitles:sub=>subtitles.push(sub)},
      PlayerVideo: {video:()=>video, listener:listener(videoEvents),to:position=>seeks.push(position)}
    }
  });
  const install = vm.runInContext('(function () {\n' + plugin.slice(start,end) + '\nreturn installEpisodeFailover; })()',context);
  return {item,requested,switched,seeks,subtitles,context,
    attach(candidates = [{index:origin+'lite/first',name:'First'},{index:origin+'lite/second',name:'Second'}]) {
      return install(item,candidates);
    },
    close(){active=false;const cancel=playerEvents.get('destroy');if(cancel)cancel();},
    newVideo(){video={currentTime:0,duration:30};const ready=videoEvents.get('loadeddata');if(ready)ready();}
  };
}

test('picks the same season, episode and normalized voice, then switches once at the live offset',async()=>{
  const h=createHarness();
  h.attach();
  const playback=[];
  await h.item.error(h.item,url=>playback.push(url));
  await h.item.error(h.item,url=>playback.push(url));
  assert.deepEqual(h.requested,['/lite/first','/lite/season3','/lite/voice','/lite/episode']);
  assert.deepEqual(playback,['https://lampac.invalid/new.m3u8']);
  assert.equal(h.item.headers.New,'yes');
  assert.equal(h.item.headers.Old,undefined);
  assert.deepEqual(h.switched,['Trying First']);
  h.newVideo();
  assert.deepEqual(h.seeks,[12.5]);
  assert.equal(h.item.timeline.continued,true);
});

test('probes the next source when the first lacks the same voice',async()=>{
  let first=true;
  const h=createHarness({fetch:async path=>{
    if(path==='/lite/season3'&&first){first=false;return {ok:true,text:async()=> 'wrongVoice'};}
  }});
  h.attach();
  await h.item.error(h.item,()=>{});
  h.newVideo();
  assert.deepEqual(h.requested,['/lite/first','/lite/season3','/lite/second','/lite/season3','/lite/voice','/lite/episode']);
  assert.deepEqual(h.switched,['Trying Second']);
});

test('never resolves a different voice when no candidate matches',async()=>{
  const h=createHarness({fetch:async path=>path==='/lite/season3'?{ok:true,text:async()=> 'wrongVoice'}:null});
  h.attach();
  await h.item.error(h.item,()=>assert.fail('must not select a different voice'));
  assert.deepEqual(h.requested,['/lite/first','/lite/season3','/lite/second','/lite/season3']);
  assert.deepEqual(h.switched,[]);
});

test('cancels before a pending lookup can reopen a closed player',async()=>{
  let requestSignal;
  let allow;
  let requestStarted;
  const started = new Promise(resolve => { requestStarted = resolve; });
  const pending=new Promise(resolve=>{allow=resolve;});
  const h=createHarness({fetch:async(path,signal)=>{
    if(path==='/lite/first'){requestSignal=signal;requestStarted();await pending;}
  }});
  h.attach();
  const flight=h.item.error(h.item,()=>assert.fail('stale playback resumed'));
  await started;
  h.close();
  assert(requestSignal.aborted);
  allow();
  await flight;
  assert.deepEqual(h.requested,['/lite/first']);
  assert.deepEqual(h.switched,[]);
});

test('keeps native mirror and plugin callbacks, and leaves external players alone',()=>{
  const callback=()=>{};
  for(const options of [{item:{url_reserve:'/existing'}},{item:{error:callback}},{player:'vlc'}]){
    const h=createHarness(options);
    const existing=h.item.error;
    h.attach();
    assert.equal(h.item.error,existing);
    assert.deepEqual(h.requested,[]);
  }
});

test('rejects a cross-origin provider route before attaching account data',async()=>{
  const h=createHarness();
  h.attach([{index:'https://other.invalid/lite/first',name:'Other'}]);
  if(h.item.error)await h.item.error(h.item,()=>assert.fail('must not start cross-origin route'));
  assert.deepEqual(h.requested,[]);
});

test('does not jump to an old saved position when playback fails at zero', async () => {
  const h = createHarness({position: 0});
  h.attach();
  await h.item.error(h.item, () => {});
  h.newVideo();
  assert.deepEqual(h.seeks, []);
  assert.equal(h.switched.length, 1);
});

test('does not replace a video the user already changed while a lookup was pending', async () => {
  let allow;
  let requestStarted;
  const pending = new Promise(resolve => { allow = resolve; });
  const started = new Promise(resolve => { requestStarted = resolve; });
  const h = createHarness({fetch: async path => {
    if (path === '/lite/episode') {
      requestStarted();
      await pending;
    }
  }});
  h.attach();
  const flight = h.item.error(h.item, () => assert.fail('stale result replaced the newer video'));
  await started;
  h.newVideo();
  allow();
  await flight;
  assert.deepEqual(h.switched, []);
});
