const test = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');
const path = require('node:path');
const source = fs.readFileSync(path.join(__dirname, '../../Modules/LampaWeb/plugins/google-cast.js'), 'utf8');

function harness({ secure = true, sdk = true, language } = {}) {
    const notices = [], scripts = [], launchers = [], headButtons = [], timers = new Map(), calls = [];
    let id = 0, tubeDefinition, video, activeSession = null, loadError, buildError, deferredMedia;
    function bus() {
        const events = {};
        return { follow(name, fn) { (events[name] ||= []).push(fn); },
            send(name, value) { (events[name] || []).slice().forEach(fn => fn(value)); } };
    }
    function node(tag) {
        const events = bus();
        return { tag, style: {}, setAttribute() {}, addEventListener: events.follow,
            matches(selector) { return tag === 'google-cast-launcher' && this.className.includes('homelab-google-cast'); },
            click() { if (window.document.dispatch) window.document.dispatch('click', this); events.send('click'); }, removeEventListener() {} };
    }
    function local(url = 'https://media.example/movie.mp4') {
        const listeners = {};
        return { src: url, currentSrc: url, currentTime: 42, duration: 100, paused: false, readyState: 0,
            addEventListener(name, fn) { (listeners[name] ||= []).push(fn); },
            removeEventListener(name, fn) { listeners[name] = (listeners[name] || []).filter(x => x !== fn); },
            emit(name) { (listeners[name] || []).slice().forEach(fn => fn()); },
            play() { this.paused = false; }, pause() { this.paused = true; } };
    }
    const Player = { listener: bus(), play(data) {
        calls.push(['player-play', data]);
        Player.listener.send('start', data); PlayerVideo.url(data.url); Player.listener.send('ready', data);
    } };
    const PlayerVideo = { listener: bus(),
        video: () => video, registerTube(def) { tubeDefinition = def; },
        destroy() { calls.push('destroy'); if (video.destroy) video.destroy(); else video.pause(); },
        url(url) {
            if (tubeDefinition.verify(url)) {
                tubeDefinition.create(object => video = object);
                video.addEventListener('timeupdate', () => PlayerVideo.listener.send('timeupdate', {current: video.currentTime, duration: video.duration}));
                window.setTimeout(() => { video.src = url; video.load(); video.play(); PlayerVideo.listener.send('play', {}); }, 100);
            } else {
                video = local(url);
                const target = video;
                window.setTimeout(() => { target.readyState = 2; target.emit('loadeddata'); }, 100);
            }
        }, pause() { video.pause(); } };
    const panel = { length: 1, toggleClass() {}, find(selector) {
        if (selector === 'google-cast-launcher') return {length: launchers.length};
        assert.equal(selector, '.player-panel__right .player-panel__settings, .player-panel__right .player-panel__mobile-more');
        return {before(button) { launchers.push(button); }};
    }};
    const contextEvents = bus();
    const context = { setOptions(options) { calls.push(options); }, getCurrentSession: () => activeSession,
        addEventListener: contextEvents.follow };
    const framework = { CastContext: {getInstance: () => context}, CastContextEventType: {SESSION_STATE_CHANGED: 'session'},
        SessionState: Object.fromEntries(['SESSION_STARTED', 'SESSION_RESUMED', 'SESSION_ENDED', 'SESSION_START_FAILED'].map(x => [x, x])) };
    const documentEvents = bus();
    const window = { appready: true, isSecureContext: secure,
        Lampa: { Player, PlayerVideo, PlayerPanel: {render: () => panel}, Head: {addElement: element => headButtons.push(element)}, Listener: bus(), Noty: {show: x => notices.push(x)} },
        document: { createElement: node, head: {appendChild: script => scripts.push(script)}, addEventListener: documentEvents.follow,
            dispatch(name, target) { documentEvents.send(name, {target, composedPath: () => [target]}); } },
        chrome: {cast: {AutoJoinPolicy: {ORIGIN_SCOPED: 'origin'}, media: {DEFAULT_MEDIA_RECEIVER_APP_ID: 'CC1AD845', SeekRequest: function () {} }}},
        LampaCastMedia: {sourceFromId: id => id.startsWith('lampa-cast:') ? decodeURIComponent(id.slice(11)) : null, build: async (data, video) => {
            if (buildError) throw buildError;
            return {media: {contentId: video.currentSrc || video.src || data.url}};
        }},
        setTimeout(fn, delay) { timers.set(++id, {fn, delay}); return id; }, clearTimeout(key) { timers.delete(key); },
        setInterval(fn) { timers.set(++id, {fn, interval: true}); return id; }, clearInterval(key) { timers.delete(key); },
        $(button) { return {on(name, fn) { button['on' + name] = fn; }}; }
    };
    if (language) window.Lampa.Storage = {get: (key, fallback) => key === 'language' ? language : fallback};
    if (sdk) window.cast = {framework};
    video = local();
    vm.runInNewContext(source, {window, Promise, console});
    function remoteMedia(url, state = 'PLAYING') {
        const updates = new Set();
        const m = { media: {contentId: url, duration: 100}, mediaSessionId: 7, playerState: state, currentTime: 42,
            getEstimatedTime() { return this.currentTime; }, addUpdateListener(fn) { updates.add(fn); }, removeUpdateListener(fn) { updates.delete(fn); },
            update(alive = true) { [...updates].forEach(fn => fn(alive)); } };
        for (const method of ['play', 'pause', 'seek']) m[method] = (request, success) => {
            calls.push([method, request]);
            if (method === 'seek') m.currentTime = request.currentTime;
            else m.playerState = method === 'pause' ? 'PAUSED' : 'PLAYING';
            success();
        };
        return m;
    }
    function connect(kind = 'SESSION_STARTED', existing) {
        activeSession = { m: existing || null, getMediaSession() { return this.m; },
            async loadMedia(request) {
                calls.push(['load', request]);
                if (loadError) throw loadError;
                const next = remoteMedia(request.media.contentId, request.autoplay ? 'PLAYING' : 'PAUSED');
                next.currentTime = request.currentTime;
                if (deferredMedia) deferredMedia(next); else this.m = next;
            }, setVolume: async value => calls.push(['volume', value]) };
        contextEvents.send('session', {sessionState: kind});
        return activeSession;
    }
    async function settle() { for (let i = 0; i < 12; i++) await Promise.resolve(); }
    async function tick() {
        await settle();
        for (const [key, value] of [...timers]) if (!value.interval && value.delay <= 100) { timers.delete(key); value.fn(); }
        await settle();
    }
    function open(url = video.src) { Player.listener.send('start', {url}); Player.listener.send('ready', {url}); }
    function end() { activeSession = null; contextEvents.send('session', {sessionState: 'SESSION_ENDED'}); }
    return {window, notices, scripts, launchers, headButtons, calls, timers, Player, PlayerVideo, connect, remoteMedia,
        open, end, tick, settle, get video() { return video; }, get session() { return activeSession; },
        loadFail(error) { loadError = error; }, buildFail(error) { buildError = error; }, deferMedia(fn) { deferredMedia = fn; }};
}

test('official launcher enters real player panel and SDK options use origin autojoin', () => {
    const h = harness();
    assert.equal(h.launchers[0].tag, 'google-cast-launcher');
    assert.match(h.launchers[0].className, /\bbutton\b/);
    assert.doesNotMatch(h.launchers[0].style.cssText, /width|height|margin|padding/);
    h.open();
    assert.equal(h.launchers.length, 1);
    assert.equal(h.calls[0].autoJoinPolicy, 'origin');
    assert.equal(h.calls[0].receiverApplicationId, 'CC1AD845');
});
test('LOAD preserves current position/paused state; native pause/play/seek/time control receiver', async () => {
    const h = harness(); h.video.currentTime = 31; h.video.paused = true; h.open(); h.connect();
    await h.tick();
    const load = h.calls.find(x => x[0] === 'load')[1];
    assert.equal(load.currentTime, 31); assert.equal(load.autoplay, false);
    assert.equal(h.video.paused, true);
    h.video.play(); await h.tick(); assert.equal(h.session.m.playerState, 'PLAYING');
    h.video.pause(); await h.tick(); assert.equal(h.session.m.playerState, 'PAUSED');
    h.video.currentTime = 71; assert.equal(h.session.m.currentTime, 71);
    let time; h.PlayerVideo.listener.follow('timeupdate', data => time = data);
    h.session.m.currentTime = 80; h.session.m.update(); assert.equal(time.current, 80);
});
test('failed LOAD keeps original local video playing', async () => {
    const h = harness(), local = h.video; h.open(); h.loadFail(new Error('rejected')); h.connect(); await h.tick();
    assert.equal(h.video, local); assert.equal(h.video.paused, false);
    assert.equal(h.calls.filter(x => x === 'destroy').length, 0); assert.match(h.notices[0], /rejected/);
});
test('closing player only unsubscribes, receiver continues; rejoin never LOADs existing media', async () => {
    const h = harness(); h.open(); h.connect(); await h.tick();
    const m = h.session.m; h.PlayerVideo.destroy(); h.Player.listener.send('destroy');
    assert.equal(m.playerState, 'PLAYING'); assert.equal(h.calls.filter(x => x[0] === 'pause').length, 0);
    const joined = harness(); joined.open();
    joined.connect('SESSION_RESUMED', joined.remoteMedia(joined.video.src, 'PAUSED')); await joined.tick();
    assert.equal(joined.video.paused, true); assert.equal(joined.calls.filter(x => x[0] === 'load').length, 0);
});
test('end session restores local at receiver position and preserves paused state', async () => {
    const h = harness(); h.open(); h.connect(); await h.tick();
    h.session.m.currentTime = 66; h.session.m.playerState = 'PAUSED'; h.session.m.update();
    h.end(); await h.tick(); assert.equal(h.video.currentTime, 66); assert.equal(h.video.paused, true);
});
test('foreign media cannot receive stale commands; local resumes paused', async () => {
    const h = harness(); h.open(); h.connect(); await h.tick();
    h.session.m.mediaSessionId = 8; h.session.m.media.contentId = 'https://example.test/other';
    h.video.currentTime = 90; await h.tick();
    assert.equal(h.calls.filter(x => x[0] === 'seek').length, 0); assert.equal(h.video.paused, true);
});
test('SDK failure and insecure context silently leave local player functional', () => {
    const insecure = harness({secure: false});
    assert.equal(insecure.scripts.length, 0); assert.equal(insecure.notices.length, 0);
    const missing = harness({sdk: false}); const script = missing.scripts.find(x => x.tag === 'script');
    assert.match(script.src, /loadCastFramework=1/);
    script.onerror(); assert.equal(missing.notices.length, 0); assert.equal(missing.video.paused, false);
    assert.equal(missing.launchers.length, 0);
});
test('destroy during asynchronous LOAD does not resurrect player', async () => {
    const h = harness(); h.open(); h.connect(); h.Player.listener.send('destroy'); await h.tick();
    assert.equal(h.calls.filter(x => x === 'destroy').length, 0);
});
test('stable HLS identity rejoin does not recreate/upload master or rewind receiver', async () => {
    const h = harness();
    h.window.LampaCastMedia.identity = (data, video) => video.currentSrc;
    let builds = 0; h.window.LampaCastMedia.build = async () => { builds++; throw Error('must not rebuild'); };
    const data = {url: h.video.src, timeline: {continued: false, waiting_for_user: true}};
    h.Player.listener.send('start', data);
    const existing = h.remoteMedia('lampa-cast:' + encodeURIComponent(h.video.currentSrc), 'PAUSED');
    existing.currentTime = 81;
    h.connect('SESSION_RESUMED', existing); await h.tick();
    assert.equal(builds, 0); assert.equal(h.video.currentTime, 81); assert.equal(h.video.paused, true);
    assert.equal(data.timeline.continued, true); assert.equal(data.timeline.waiting_for_user, false);
});
test('home launcher exists only for resumable media and recalls regular player only on click', async () => {
    const h = harness(); assert.equal(h.headButtons.length, 0);
    h.window.LampaCastMedia.identity = (data, video) => video.currentSrc || data.url;
    const existing = h.remoteMedia('lampa-cast:' + encodeURIComponent('https://media.example/movie.mp4'), 'PAUSED');
    existing.media.metadata = {title: 'Remote movie'};
    existing.currentTime = 83;
    h.connect('SESSION_RESUMED', existing); await h.tick();
    assert.equal(h.headButtons.length, 1); assert.equal(h.calls.filter(x => x[0] === 'player-play').length, 0);
    h.headButtons[0].click(); await h.tick();
    assert.equal(h.calls.find(x => x[0] === 'player-play')[1].title, 'Remote movie');
    assert.equal(h.video.currentTime, 83); assert.equal(h.video.paused, true);
    assert.equal(h.calls.filter(x => x[0] === 'load').length, 0);
    h.end(); assert.equal(h.headButtons[0].style.display, 'none');
});
test('HLS blob-backed playback restores the original HTTP manifest after Cast ends', async () => {
    const h = harness();
    const original = 'https://media.example/selected-audio.m3u8';
    h.window.LampaCastMedia.identity = data => data.url;
    h.window.LampaCastMedia.build = async () => ({media: {contentId: 'http://tv.example/generated.m3u8'}});
    h.video.currentSrc = h.video.src = 'blob:https://media.example/revoked-after-destroy';
    h.open(original); h.connect(); await h.tick(); h.end(); await h.tick();
    assert.equal(h.video.src, original);
});
test('native launcher pointer click followed by Lampa hover:enter invokes CAF only once', () => {
    const h = harness(), button = h.launchers[0];
    let nativeRequests = 0;
    button.addEventListener('click', () => nativeRequests++);
    button.click(); h.window.document.dispatch('hover:enter', button);
    assert.equal(nativeRequests, 1);
    const keyboard = harness(), keyButton = keyboard.launchers[0];
    let keyRequests = 0; keyButton.addEventListener('click', () => keyRequests++);
    keyboard.window.document.dispatch('hover:enter', keyButton); keyboard.window.document.dispatch('hover:enter', keyButton);
    assert.equal(keyRequests, 1);
});
test('LOAD Promise may resolve before getMediaSession becomes populated', async () => {
    const h = harness(); let incoming;
    h.deferMedia(m => incoming = m); h.open(); h.connect(); await h.tick();
    assert.ok(incoming); assert.equal(h.notices.length, 0);
    h.session.m = incoming; await h.tick(); await h.tick();
    assert.equal(typeof h.video.sync, 'function');
});
test('ACK timeout keeps local paused and never adopts old media with same ID or wrong URL', async () => {
    const h = harness(); let incoming;
    h.window.LampaCastMedia.build = async () => ({media: {contentId: 'lampa-cast:known', contentUrl: 'http://tv.example/new.mp4'}});
    h.deferMedia(m => incoming = m); h.open(); h.connect(); await h.tick();
    incoming.media.contentUrl = 'http://tv.example/old.mp4'; h.session.m = incoming;
    for (let i = 0; i < 101; i++) await h.tick();
    assert.equal(h.video.paused, true); assert.equal(typeof h.video.sync, 'undefined');
    assert.match(h.notices.join(' '), /unconfirmed/);
});
test('unresolved GST identity builds once and then reuses the safe resolved tagged source', async () => {
    const h = harness(), safe = 'https://media.example/gst/123/master.m3u8';
    h.window.LampaCastMedia.identity = () => null;
    h.window.LampaCastMedia.build = async () => ({media: {contentId: 'lampa-cast:' + encodeURIComponent(safe), contentUrl: 'http://tv.example/gst/123/master.m3u8'}});
    h.open('https://media.example/gst/start.m3u8?linkencode=opaque');
    const existing = h.remoteMedia('lampa-cast:' + encodeURIComponent(safe), 'PAUSED');
    h.connect('SESSION_RESUMED', existing); await h.tick(); h.end(); await h.tick();
    assert.equal(h.video.src, safe);
    assert.equal(h.calls.filter(x => x[0] === 'load').length, 0);
});
test('empty connected session skips rejoin build and accepts explicit click during source validation', async () => {
    const h = harness();
    let builds = 0, release;
    const descriptor = new Promise(resolve => release = resolve);
    h.window.LampaCastMedia.build = () => { builds++; return descriptor; };
    h.connect('SESSION_RESUMED'); h.open(); await h.settle();
    assert.equal(builds, 0, 'no remote media means no rejoin descriptor/fetch/upload work');
    h.launchers[0].click(); await h.settle();
    assert.equal(builds, 1);
    release({media: {contentId: 'https://media.example/movie.mp4'}}); await h.tick();
    assert.equal(h.calls.filter(x => x[0] === 'load').length, 1);
    assert.equal(typeof h.video.sync, 'function');
});
test('replaced rendered launcher keeps explicit source click and home recall through root delegation', async () => {
    const h = harness(); h.connect('SESSION_RESUMED'); h.open();
    const renderedClone = h.window.document.createElement('google-cast-launcher');
    renderedClone.className = h.launchers[0].className;
    renderedClone.click(); await h.tick();
    assert.equal(h.calls.filter(x => x[0] === 'load').length, 1);
    // A remote's normal disconnect dialog must not load the media again.
    renderedClone.click(); await h.tick();
    assert.equal(h.calls.filter(x => x[0] === 'load').length, 1);
    h.PlayerVideo.destroy(); h.Player.listener.send('destroy');
    h.session.m.media.contentId = 'lampa-cast:' + encodeURIComponent('https://media.example/movie.mp4');
    const homeClone = h.window.document.createElement('google-cast-launcher');
    homeClone.className = 'head__action selector homelab-google-cast';
    homeClone.click(); await h.tick();
    assert.equal(h.calls.filter(x => x[0] === 'player-play').length, 1);
});

test('Cast notices use the selected language and fall back to English', async () => {
    const noticesByLanguage = [
        ['ru', 'не удалось подключиться к ТВ', 'Выбранная аудиодорожка недоступна для Cast.'],
        ['uk-UA', 'Не вдалося підключитися до телевізора.', 'Вибрана аудіодоріжка недоступна для трансляції.'],
        ['zh_CN', '无法连接到电视。', '所选音轨无法投放。'],
        ['fr', 'Could not connect to the TV.', 'The selected audio track is unavailable for Cast.']
    ];
    for (const [language, sessionError, audioError] of noticesByLanguage) {
        const h = harness({language});
        h.connect('SESSION_START_FAILED');
        assert.equal(h.notices[0], 'Google Cast: ' + sessionError, language);

        h.open();
        h.buildFail(new Error('cast_audio_unavailable'));
        h.connect();
        await h.tick();
        assert.equal(h.notices[1], 'Google Cast: ' + audioError + ' [cast_audio_unavailable]', language);
    }
});
