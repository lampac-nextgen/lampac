const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const source = path.join(__dirname, '../../Modules/LampaWeb/plugins/google-cast-media.js');
function fixture(responses = {}) {
  const calls = [];
  const listeners = {};
  const media = {
    MediaInfo: function (id, type) { this.contentId = id; this.contentType = type; },
    LoadRequest: function (info) { this.media = info; },
    GenericMediaMetadata: function () {}, Track: function (id, type) { this.trackId = id; this.type = type; },
    TrackType: {TEXT: 'TEXT'}, TextTrackType: {SUBTITLES: 'SUBTITLES'},
    StreamType: {BUFFERED: 'BUFFERED'}, HlsSegmentFormat: {FMP4: 'fmp4'}, HlsVideoSegmentFormat: {FMP4: 'fmp4'}
  };
  const context = {URL, console, location: new URL('https://tv.example/'), chrome: {cast: {media}},
    document: {currentScript: null, querySelector: () => null}, appready: true,
    Lampa: {Player: {listener: {follow: (name, fn) => {listeners[name] = fn;}}}, PlayerVideo: {listener: {follow: (name, fn) => {listeners[name] = fn;}}}},
    fetch: async (url, options) => {
      calls.push({url, options});
      if (!(url in responses)) throw Error('unexpected fetch: ' + url);
      const content = responses[url];
      return {ok: true, url: content.finalUrl || url, headers: {get: () => 'video/mp4'}, text: async () => content.body || content, json: async () => content};
    }};
  context.window = context;
  vm.runInNewContext(fs.readFileSync(source, 'utf8'), context);
  return {helper: context.LampaCastMedia, calls, listeners, media};
}
const video = {currentSrc: '', currentTime: 37, paused: true, textTracks: []};
const leaf = '#EXTM3U\n#EXT-X-MAP:URI="init.mp4"\n#EXTINF:10\nseg.m4s\n#EXT-X-ENDLIST';
test('MP4 uses actual playing URL and SDK objects, position and pause', async () => {
  const f = fixture();
  const r = await f.helper.build({url: '/stale.mp4', title: 'Episode'}, {...video, currentSrc: 'https://cdn.example/actual.mp4'});
  assert.ok(r instanceof f.media.LoadRequest);
  assert.ok(r.media instanceof f.media.MediaInfo);
  assert.equal(r.media.contentUrl, 'https://cdn.example/actual.mp4');
  assert.equal(f.helper.sourceFromId(r.media.contentId), f.helper.identity({}, {currentSrc: 'https://cdn.example/actual.mp4'}));
  assert.equal(r.media.customData, undefined);
  assert.equal(r.media.metadata.lampaCastSource, undefined);
  assert.equal(r.currentTime, 37); assert.equal(r.autoplay, false);
  assert.equal(r.media.metadata.title, 'Episode'); assert.equal(f.calls.length, 0);
});
test('local configured origin only rewrites restricted media paths', async () => {
  const f = fixture(); f.helper.receiverOrigin = 'http://172.19.211.7:9118';
  const r = await f.helper.build({url: '/ts/stream/movie.mp4?index=2'}, video);
  assert.equal(r.media.contentUrl, 'http://172.19.211.7:9118/ts/stream/movie.mp4?index=2');
  assert.equal(f.calls.length, 0);
  const outside = await f.helper.build({url: 'https://cdn.example/a.mp4?token=cdn'}, video);
  assert.equal(outside.media.contentUrl, 'https://cdn.example/a.mp4?token=cdn');
  await assert.rejects(f.helper.build({url: '/admin/a.mp4'}, video), /cast_media_path/);
});
test('rejects unsafe origins and cross-origin sensitive query forwarding', async () => {
  for (const origin of ['http://8.8.8.8', 'http://localhost', 'http://172.19.211.7/path', 'https://172.19.211.7', 'http://user:pass@172.19.211.7']) {
    const f = fixture(); f.helper.receiverOrigin = origin;
    await assert.rejects(f.helper.build({url: '/ts/stream/a.mp4'}, video), /cast_media_origin/);
  }
  for (const query of ['token=a', 'access_token=a', 'account_email=a', 'auth=a', 'X-Api-Key=a', 'url=https%3A%2F%2Fupstream%2Fa%3Ftoken%3Dsecret']) {
    const f = fixture(); f.helper.receiverOrigin = 'http://172.19.211.7:9118';
    await assert.rejects(f.helper.build({url: '/ts/stream/a.mp4?' + query}, video), /cast_credentials/);
  }
});
test('refuses arbitrary HTTP, credential URLs, DRM and blob-only sources', async () => {
  const f = fixture();
  for (const url of ['http://other.example/a.mp4', 'https://user:pw@cdn.example/a.mp4', 'blob:only', 'file:///a.mp4']) {
    await assert.rejects(f.helper.build({url}, video));
  }
  await assert.rejects(f.helper.build({url: '/a.mp4', drm: true}, video), /cast_drm/);
  assert.equal(f.calls.length, 0);
});
test('GST blob source keeps audio index and fMP4 metadata, inspections remain HTTPS', async () => {
  const f = fixture({'https://tv.example/gst/episode.m3u8?audio=2': leaf});
  f.helper.receiverOrigin = 'http://172.19.211.7:9118';
  const r = await f.helper.build({url: '/gst/episode.m3u8?audio=2'}, {...video, currentSrc: 'blob:local'});
  assert.equal(r.media.contentUrl, 'http://172.19.211.7:9118/gst/episode.m3u8?audio=2');
  assert.equal(r.media.hlsSegmentFormat, 'fmp4'); assert.equal(r.media.hlsVideoSegmentFormat, 'fmp4');
  assert.ok(f.calls.every(c => c.url.startsWith('https://')));
  assert.equal(f.calls[0].options.redirect, 'follow');
});
test('HLS auto keeps master; fixed quality chooses actual selected child', async () => {
  const master = '#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=100\nlow.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=200\nhigh.m3u8';
  const f = fixture({'https://cdn.example/master.m3u8': master, 'https://cdn.example/low.m3u8': leaf, 'https://cdn.example/high.m3u8': leaf});
  let r = await f.helper.build({url: 'https://cdn.example/master.m3u8'}, video);
  assert.equal(r.media.contentUrl, 'https://cdn.example/master.m3u8');
  f.listeners.levels({levels: [{url: 'high.m3u8', selected: true}], current: '1080p'});
  r = await f.helper.build({url: 'https://cdn.example/master.m3u8'}, video);
  assert.equal(r.media.contentUrl, 'https://cdn.example/high.m3u8');
});
test('external WebVTT tracks and subtitles off are explicit', async () => {
  const f = fixture();
  const r = await f.helper.build({url: '/a.mp4'}, {...video, customSubs: [{url: 'https://cdn.example/s.vtt', label: 'Russian', selected: true}]});
  assert.equal(r.media.tracks[0].trackContentId, 'https://cdn.example/s.vtt');
  assert.equal(r.activeTrackIds[0], 1);
  const off = await f.helper.build({url: '/a.mp4'}, video);
  assert.equal(off.activeTrackIds.length, 0);
  await assert.rejects(f.helper.build({url: '/a.mp4'}, {...video, customSubs: [{url: '/s.ass', selected: true}]}), /cast_subtitle_unavailable/);
});
test('selected alternate audio cannot silently become default', async () => {
  const f = fixture();
  f.listeners.tracks({tracks: [{name: 'A'}, {name: 'B', selected: true}]});
  await assert.rejects(f.helper.build({url: '/a.mp4'}, video), /cast_audio_unavailable/);
});
test('malformed/DRM playlists fail; external manifest requests omit credentials', async () => {
  for (const text of ['not hls', '#EXTM3U\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI="key"']) {
    const f = fixture({'https://cdn.example/a.m3u8': text});
    await assert.rejects(f.helper.build({url: 'https://cdn.example/a.m3u8'}, video));
    assert.equal(f.calls[0].options.credentials, 'omit');
  }
});
test('fixed quality and alternate audio use a normalized server playlist', async () => {
  const master = '#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="dub",NAME="First",LANGUAGE="ru",DEFAULT=YES,URI="en.m3u8"\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="dub",NAME="Second",LANGUAGE="ru",DEFAULT=NO,URI="ru.m3u8"\n#EXT-X-STREAM-INF:BANDWIDTH=100,AUDIO="dub"\nlow.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=200,AUDIO="dub"\nhigh.m3u8';
  const f = fixture({'https://tv.example/gst/master.m3u8': master, 'https://tv.example/gst/high.m3u8': leaf, 'https://tv.example/googlecast/playlist': {path: '/googlecast/playlist/fixture-1.m3u8'}});
  f.helper.receiverOrigin = 'http://172.19.211.7:9118';
  f.listeners.tracks({tracks: [{name: 'First'}, {name: 'Second', lang: 'ru', selected: true}]});
  f.listeners.levels({levels: [{url: 'high.m3u8', selected: true}], current: '1080p'});
  const r = await f.helper.build({url: '/gst/master.m3u8'}, video);
  assert.equal(r.media.contentUrl, 'http://172.19.211.7:9118/googlecast/playlist/fixture-1.m3u8');
  const sent = JSON.parse(f.calls.find(c => c.options.method === 'POST').options.body).playlist;
  assert.doesNotMatch(sent, /low.m3u8/);
  assert.match(sent, /NAME="Second"[^\n]*DEFAULT=YES/);
  assert.match(sent, /NAME="First"[^\n]*DEFAULT=NO/);
  assert.match(sent, /URI="http:\/\/172.19.211.7:9118\/gst\/ru.m3u8"/);
  assert.ok(f.calls.every(c => c.url.startsWith('https://')));
});
test('known configured HTTP HLS is inspected only through current HTTPS media route', async () => {
  const f = fixture({'https://tv.example/gst/a.m3u8?audio=2': leaf});
  f.helper.receiverOrigin = 'http://172.19.211.7:9118';
  const r = await f.helper.build({url: 'http://172.19.211.7:9118/gst/a.m3u8?audio=2'}, video);
  assert.equal(r.media.contentUrl, 'http://172.19.211.7:9118/gst/a.m3u8?audio=2');
  assert.equal(f.calls[0].url, 'https://tv.example/gst/a.m3u8?audio=2');
});
test('source change resets quality and audio snapshots', async () => {
  const f = fixture();
  f.listeners.tracks({tracks: [{}, {selected: true}]});
  f.listeners.start();
  await f.helper.build({url: '/a.mp4'}, video);
});
test('supplied HLS MIME inspects .m3u playlists and adds fMP4 metadata', async () => {
  for (const mime of ['application/x-mpegURL', 'application/vnd.apple.mpegurl']) {
    for (const url of ['https://cdn.example/playlist.m3u', 'https://cdn.example/manifest']) {
      const f = fixture({[url]: leaf});
      const r = await f.helper.build({url, contentType: mime}, video);
      assert.equal(r.media.contentType, 'application/x-mpegURL');
      assert.equal(r.media.hlsVideoSegmentFormat, 'fmp4');
      assert.equal(f.calls.length, 1);
    }
  }
});
test('generated HLS master encodes embedded subtitles on and off without disabling audio defaults', async () => {
  const master = '#EXTM3U\n#EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID="sub",NAME="Russian",LANGUAGE="ru",URI="sub.m3u8"\n#EXT-X-STREAM-INF:BANDWIDTH=100,SUBTITLES="sub"\na.m3u8';
  for (const enabled of [true, false]) {
    const f = fixture({'https://cdn.example/master.m3u8': master, 'https://cdn.example/a.m3u8': leaf, 'https://tv.example/googlecast/playlist': {path: '/googlecast/playlist/test.m3u8'}});
    f.listeners.subs({subs: [{name: 'Russian', selected: enabled}]});
    const r = await f.helper.build({url: 'https://cdn.example/master.m3u8'}, video);
    const sent = JSON.parse(f.calls.find(c => c.options.method === 'POST').options.body).playlist;
    assert.equal(r.activeTrackIds, undefined);
    if (enabled) assert.match(sent, /TYPE=SUBTITLES[^\n]*DEFAULT=YES/);
    else assert.doesNotMatch(sent, /SUBTITLES/);
  }
});

test('tagged source IDs strictly decode canonical absolute HTTP URLs without userinfo', () => {
  const f = fixture();
  for (const source of ['https://tv.example/gst/episode.m3u?audio=2', 'https://provider.example/stream/a.mp4']) {
    assert.equal(f.helper.sourceFromId('lampa-cast:' + encodeURIComponent(source)), source);
  }
  for (const value of [null, '', 'https://tv.example/a.mp4', 'lampa-cast:%', 'lampa-cast:' + encodeURIComponent('/relative'), 'lampa-cast:' + encodeURIComponent('blob:local'), 'lampa-cast:' + encodeURIComponent('https://user:pw@tv.example/a'), 'lampa-cast:' + encodeURIComponent('https://tv.example/\\n/a')]) {
    assert.equal(f.helper.sourceFromId(value), null);
  }
  for (const source of ['http://other.example/a.mp4', 'https://tv.example/admin/reset.mp4', 'https://tv.example/gst/start.m3u8?linkencode=secret', 'https://tv.example/gst/1/master.m3u8?token=secret']) {
    assert.equal(f.helper.sourceFromId('lampa-cast:' + encodeURIComponent(source)), null);
  }
});
test('GST start resolves through HTTPS without forwarding encoded source or account data', async () => {
  const start = 'https://tv.example/gst/start.m3u8?linkencode=c2VjcmV0&account_email=private&audio=2';
  const finalUrl = 'https://tv.example/gst/12345/master.m3u8?audio=2';
  const f = fixture({[start]: {body: leaf, finalUrl}});
  f.helper.receiverOrigin = 'http://172.19.211.7:9118';
  assert.equal(f.helper.identity({url: start}, video), null);
  const r = await f.helper.build({url: start}, video);
  assert.equal(r.media.contentUrl, 'http://172.19.211.7:9118/gst/12345/master.m3u8?audio=2');
  assert.equal(f.helper.sourceFromId(r.media.contentId), finalUrl);
  assert.equal(f.helper.identity({url: start}, video), finalUrl);
  assert.doesNotMatch(JSON.stringify(r), /linkencode|account_email|private/);
  assert.equal(f.calls[0].options.credentials, 'same-origin');
  assert.equal(f.calls[0].options.redirect, 'follow');
});
test('GST redirect and normal media redirects reject HTTP, credentials and unsafe final local paths', async () => {
  for (const finalUrl of ['http://other.example/a.m3u8', 'https://user:pw@tv.example/gst/12/master.m3u8', 'https://tv.example/admin/a.m3u8', 'https://tv.example/gst/12/master.m3u8?token=secret']) {
    const url = 'https://tv.example/gst/start.m3u8?linkencode=c2VjcmV0';
    const f = fixture({[url]: {body: leaf, finalUrl}});
    f.helper.receiverOrigin = 'http://172.19.211.7:9118';
    await assert.rejects(f.helper.build({url}, video));
  }
});
