/* Google Cast Web Sender. Lampa registerTube contract: closing the controller
 * never calls stop/endSession on the receiver. Source validation lives in LampaCastMedia. */
(function (window) {
    'use strict';
    if (window.LampaGoogleCast) return;
    var Lampa = window.Lampa;
    var context, sdkReady = false, started = false, generation = 0;
    var remote = null, current = null, tube = null, pending = false, optedIn = false;
    var homeLauncher;
    var SDK = 'https://www.gstatic.com/cv/js/sender/v1/cast_sender.js?loadCastFramework=1';

    var english = {
        'не удалось выполнить команду; проверьте соединение с ТВ': 'Command failed. Check the TV connection.',
        'локальное видео не восстановилось': 'Local playback could not be restored.',
        'не удалось восстановить позицию': 'Playback position could not be restored.',
        'описание источника недоступно': 'Media source information is unavailable.',
        'ТВ не подтвердил выбранное видео': 'The TV did not confirm the selected media.',
        'загрузка на ТВ не удалась; локальное видео сохранено': 'TV playback failed. Local playback continues.',
        'ТВ не может воспроизвести источник': 'The TV cannot play this source.',
        'громкость недоступна': 'Volume control is unavailable.',
        'медиасеанс завершён': 'The media session has ended.',
        'не удалось подключиться к ТВ': 'Could not connect to the TV.',
        'Состояние ТВ не подтверждено; локальное видео оставлено на паузе.': 'TV state is unconfirmed. Local playback is paused.'
    };
    var sourceErrors = {
        cast_credentials: ['Источник требует авторизацию, недоступную приёмнику.', 'This source requires credentials unavailable to the receiver.'],
        cast_audio_unavailable: ['Выбранная аудиодорожка недоступна для Cast.', 'The selected audio track is unavailable for Cast.'],
        cast_subtitle_unavailable: ['Выбранные субтитры недоступны для Cast.', 'The selected subtitles are unavailable for Cast.'],
        cast_quality_unavailable: ['Выбранное качество недоступно для Cast.', 'The selected quality is unavailable for Cast.'],
        cast_drm: ['Для защищённого видео нужен совместимый DRM-приёмник.', 'This protected video requires a compatible DRM receiver.'],
        cast_insecure_source: ['Источник недоступен через защищённый вход.', 'The source is unavailable through the secure entry point.'],
        cast_media_origin: ['Некорректно настроен адрес медиасервера для ТВ.', 'The TV media server address is misconfigured.'],
        cast_media_path: ['Этот маршрут медиасервера не разрешён для Cast.', 'This media server route is not allowed for Cast.'],
        cast_media_unavailable: ['Медиасервер не отдал выбранное видео.', 'The media server did not return the selected video.'],
        cast_playlist_unavailable: ['Не удалось прочитать HLS-плейлист.', 'The HLS playlist could not be read.'],
        cast_sdk_unavailable: ['SDK Google Cast недоступен.', 'The Google Cast SDK is unavailable.'],
        cast_source_unavailable: ['Формат или адрес источника недоступен для Cast.', 'This source format or address is unavailable for Cast.']
    };
    function sourceFromMedia(m) {
        if (!m || !m.media || !window.LampaCastMedia) return null;
        if (window.LampaCastMedia.sourceFromId) return window.LampaCastMedia.sourceFromId(m.media.contentId);
        return null;
    }
    function bindLaunchers() {
        var recentClicks = new WeakMap();
        function launcher(event) {
            var path = event.composedPath ? event.composedPath() : [event.target];
            for (var i = 0; i < path.length; i++) {
                if (path[i] && path[i].matches && path[i].matches('google-cast-launcher.homelab-google-cast')) return path[i];
            }
            return null;
        }
        // Controller turns every DOM click into hover:enter after 20ms. CAF already
        // handled that click; translating it again would requestSession twice.
        // Lampa can replace/clone its panel DOM. Capture at the stable document root
        // also survives replacements and CAF's shadow DOM bubble cancellation.
        window.document.addEventListener('click', function (event) {
            var button = launcher(event);
            if (!button) return;
            recentClicks.set(button, Date.now());
            if (button.className.indexOf('head__action') >= 0) recall();
            else if (session() && !remote) sendCurrent(false);
        }, true);
        window.document.addEventListener('hover:enter', function (event) {
            var button = launcher(event);
            if (button && (!recentClicks.has(button) || Date.now() - recentClicks.get(button) >= 250)) button.click();
        }, true);
    }
    function fail(message) {
        var language = Lampa.Storage ? Lampa.Storage.get('language', 'en') : (window.navigator && window.navigator.language || 'en');
        var russian = String(language).indexOf('ru') === 0;
        if (sourceErrors[message]) message = sourceErrors[message][russian ? 0 : 1] + ' [' + message + ']';
        else if (!russian) message = english[message] || message;
        if (Lampa.Noty) Lampa.Noty.show('Google Cast: ' + message);
    }
    function panelMode(active) { Lampa.PlayerPanel.render().toggleClass('homelab-cast-active', active); }
    function recall() {
        var m = media(), source = sourceFromMedia(m);
        if (current || !source) return;
        optedIn = false;
        // Intentional click on the standard launcher opens the existing Lampa player.
        // SESSION_RESUMED alone never opens a screen or starts a local stream.
        Lampa.Player.play({url: source, title: m.media.metadata && m.media.metadata.title || 'Google Cast'});
    }
    function updateHome() {
        if (!Lampa.Head || !Lampa.Head.addElement) return;
        var resumable = sourceFromMedia(media());
        if (!homeLauncher && resumable) {
            homeLauncher = window.document.createElement('google-cast-launcher');
            homeLauncher.className = 'head__action selector homelab-google-cast';
            homeLauncher.title = 'Google Cast'; homeLauncher.setAttribute('aria-label', 'Google Cast');
            homeLauncher.style.cssText = 'width:1.5em;height:1.5em;--connected-color:#fff;--disconnected-color:#fff;';
            Lampa.Head.addElement(homeLauncher);
        }
        if (homeLauncher) homeLauncher.style.display = resumable ? '' : 'none';
    }
    function session() { return context && context.getCurrentSession(); }
    function media() { var s = session(); return s && s.getMediaSession(); }
    function position(m) { return m && m.getEstimatedTime ? m.getEstimatedTime() : (m && m.currentTime || 0); }
    function matches(m, id) { return !!(m && m.media && m.media.contentId === id); }
    function waitForMedia(s, request, previousId, token) {
        return new Promise(function (resolve, reject) {
            var attempts = 0;
            function check() {
                if (token !== generation || session() !== s) { resolve(null); return; }
                var m = s.getMediaSession();
                if (matches(m, request.media.contentId) && m.mediaSessionId !== previousId &&
                    (!m.media.contentUrl || !request.media.contentUrl || m.media.contentUrl === request.media.contentUrl)) {
                    resolve(m); return;
                }
                if (++attempts >= 100) { reject(new Error('ТВ не подтвердил выбранное видео')); return; }
                window.setTimeout(check, 100);
            }
            check();
        });
    }
    function owned() {
        var m = media();
        return remote && m && m.mediaSessionId === remote.mediaSessionId && matches(m, remote.id);
    }
    function command(method, request) {
        if (!owned()) { restore(true); return; }
        media()[method](request, function () { if (tube) tube.sync(); }, function () {
            fail('не удалось выполнить команду; проверьте соединение с ТВ');
        });
    }
    function restore(forcePause) {
        if (!remote) return;
        var back = remote;
        var state = tube ? {time: tube.currentTime, paused: tube.paused} : back.state;
        remote = null;
        panelMode(false);
        updateHome();
        ++generation; pending = false;
        if (!tube || !current) return;
        Lampa.PlayerVideo.destroy(true);
        Lampa.PlayerVideo.url(back.url);
        var video = Lampa.PlayerVideo.video(), done = false;
        var guard = window.setTimeout(function () {
            if (!done) { video.removeEventListener('loadeddata', resume); fail('локальное видео не восстановилось'); }
        }, 20000);
        function resume() {
            if (done) return;
            done = true;
            window.clearTimeout(guard);
            video.removeEventListener('loadeddata', resume);
            if (video !== Lampa.PlayerVideo.video()) return;
            try { video.currentTime = state.time; } catch (e) { fail('не удалось восстановить позицию'); }
            if (forcePause || state.paused) Lampa.PlayerVideo.pause();
        }
        video.addEventListener('loadeddata', resume);
        if (video.readyState >= 2) resume();
    }
    function takeOver(m, data, url) {
        if (!m || !m.media) return;
        optedIn = true;
        // A resumed receiver is authoritative; Lampa's ordinary continuation prompt
        // must not seek it backwards to this browser's older saved timeline.
        if (data.timeline) {
            data.timeline.continued = true;
            data.timeline.waiting_for_user = false;
        }
        remote = {id: m.media.contentId, mediaSessionId: m.mediaSessionId,
            url: url, data: data, state: {time: position(m), paused: m.playerState === 'PAUSED'}};
        Lampa.PlayerVideo.destroy(true);
        Lampa.PlayerVideo.url(url);
        panelMode(true);
        updateHome();
    }
    function sendCurrent(rejoinOnly) {
        if (!sdkReady || !current || remote || pending || !session()) return;
        var s = session(), data = current, video = Lampa.PlayerVideo.video();
        if (!video || !window.LampaCastMedia) { fail('описание источника недоступно'); return; }
        var url, token = ++generation, acknowledged = false;
        try {
            url = window.LampaCastMedia.identity ? window.LampaCastMedia.identity(data, video) :
                (/^https?:/i.test(video.currentSrc || '') ? video.currentSrc : /^https?:/i.test(video.src || '') ? video.src : data.url);
        } catch (error) { if (!rejoinOnly) fail(error.message); return; }
        var existing = s.getMediaSession();
        // An empty connected receiver has nothing to rejoin. Building a descriptor
        // here can fetch/upload HLS and hold pending across the user's explicit click.
        if (rejoinOnly && (!existing || !existing.media)) return;
        if (rejoinOnly && existing && existing.media && window.LampaCastMedia.identity) {
            var sourceId;
            try { sourceId = window.LampaCastMedia.identity(data, video); } catch (e) { return; }
            if (sourceId) {
                if (sourceFromMedia(existing) === sourceId) takeOver(existing, data, url);
                // Do not generate/upload a new HLS master just to inspect a resumed session.
                return;
            }
        }
        pending = true;
        Promise.resolve().then(function () { return window.LampaCastMedia.build(data, video); }).then(function (request) {
            if (token !== generation || current !== data || session() !== s) return;
            var existing = s.getMediaSession();
            url = (window.LampaCastMedia.sourceFromId && window.LampaCastMedia.sourceFromId(request.media.contentId)) || url || data.url;
            if (rejoinOnly) {
                if (matches(existing, request.media.contentId)) takeOver(existing, data, url);
                return;
            }
            // Refresh resume state after asynchronous validation while local video keeps playing.
            request.currentTime = Number(video.currentTime) || 0;
            request.autoplay = !video.paused;
            var previousId = existing && existing.mediaSessionId;
            return s.loadMedia(request).then(function () {
                if (token !== generation || current !== data || session() !== s) return;
                // LOAD acknowledgement can precede CAF's MEDIA_STATUS update. Once
                // acknowledged, silence the local decoder while waiting for that update.
                Lampa.PlayerVideo.pause();
                acknowledged = true;
                return waitForMedia(s, request, previousId, token).then(function (loaded) {
                    if (loaded && current === data) takeOver(loaded, data, url);
                });
            });
        }).catch(function (error) {
            if (!rejoinOnly && token === generation) fail(error && error.message || 'загрузка на ТВ не удалась; локальное видео сохранено');
            if (acknowledged && token === generation) fail('Состояние ТВ не подтверждено; локальное видео оставлено на паузе.');
        }).then(function () { if (token === generation) pending = false; });
    }
    function createTube(callback) {
        var element = window.document.createElement('div');
        element.className = 'player-video__google-cast';
        element.textContent = 'Google Cast';
        var events = {}, timer, updateTimer, dead = false, initialPlay = true, initialVolume = true;
        var now = remote.state.time, paused = remote.state.paused, duration = 0;
        var lastState, boundMedia = media();
        function emit(name) { (events[name] || []).slice().forEach(function (fn) { fn({type: name}); }); }
        function sync() {
            if (dead) return;
            if (!owned()) { restore(true); return; }
            var m = media();
            now = position(m); duration = m.media.duration || 0; paused = m.playerState === 'PAUSED';
            if (m.playerState !== lastState) {
                lastState = m.playerState;
                if (lastState === 'IDLE') {
                    if (m.idleReason === 'FINISHED') emit('ended');
                    else if (m.idleReason === 'ERROR') { fail('ТВ не может воспроизвести источник'); restore(true); return; }
                }
                else if (lastState === 'BUFFERING') emit('waiting');
                else { emit('playing'); Lampa.PlayerVideo.listener.send(paused ? 'pause' : 'play', {}); }
            }
            emit('timeupdate');
        }
        function playState(wantPaused) {
            window.clearTimeout(updateTimer);
            updateTimer = window.setTimeout(function () {
                if (!dead && owned() && paused !== wantPaused) command(wantPaused ? 'pause' : 'play', null);
            }, 0);
        }
        Object.defineProperties(element, {
            currentTime: {get: function () { return now; }, set: function (value) {
                now = Math.max(0, Number(value) || 0);
                var request = new window.chrome.cast.media.SeekRequest();
                request.currentTime = now; command('seek', request);
            }},
            duration: {get: function () { return duration; }}, paused: {get: function () { return paused; }},
            volume: {get: function () { return 1; }, set: function (value) {
                // PlayerVideo.bind assigns the browser's saved volume on creation.
                // Joining a running receiver must not change its existing volume.
                if (initialVolume) { initialVolume = false; return; }
                if (owned()) session().setVolume(Math.max(0, Math.min(1, value))).catch(function () { fail('громкость недоступна'); });
            }},
            audioTracks: {get: function () { return []; }}, textTracks: {get: function () { return []; }},
            videoWidth: {get: function () { return 0; }}, videoHeight: {get: function () { return 0; }}
        });
        element.addEventListener = function (name, fn) { (events[name] || (events[name] = [])).push(fn); };
        element.removeEventListener = function (name, fn) { events[name] = (events[name] || []).filter(function (item) { return item !== fn; }); };
        element.canPlayType = function () { return true; };
        element.play = function () {
            // Lampa automatically calls play after load. LOAD already carried autoplay.
            if (initialPlay) {
                initialPlay = false;
                window.setTimeout(function () { if (!dead) Lampa.PlayerVideo.listener.send(paused ? 'pause' : 'play', {}); }, 0);
                return;
            }
            playState(false);
        };
        element.pause = function () { playState(true); };
        element.load = function () { sync(); emit('loadeddata'); emit('canplay'); };
        element.sync = sync;
        element.destroy = function () {
            dead = true; window.clearInterval(timer); window.clearTimeout(updateTimer);
            if (boundMedia) boundMedia.removeUpdateListener(updated);
            if (tube === element) tube = null;
            events = {};
            // Deliberately no receiver stop/endSession on player close or navigation.
        };
        function updated(alive) {
            if (!alive && !dead && owned()) { fail('медиасеанс завершён'); restore(true); }
            else sync();
        }
        if (boundMedia) boundMedia.addUpdateListener(updated);
        timer = window.setInterval(sync, 500);
        tube = element; callback(element); return element;
    }
    function addButton() {
        var panel = Lampa.PlayerPanel.render();
        if (!panel || !panel.length || panel.find('google-cast-launcher').length) return;
        var button = window.document.createElement('google-cast-launcher');
        button.className = 'player-panel__item selector homelab-google-cast';
        button.title = 'Google Cast'; button.setAttribute('aria-label', 'Google Cast');
        button.style.cssText = 'display:block;width:2.2em;height:2.2em;margin:0 .5em;--connected-color:#fff;--disconnected-color:#fff;';
        panel.find('.player-panel__right').prepend(button);
    }
    function initializeSDK() {
        if (sdkReady || !window.cast || !window.cast.framework) return;
        if (!window.chrome || !window.chrome.cast || window.chrome.cast.isAvailable === false) return;
        var framework = window.cast.framework;
        context = framework.CastContext.getInstance();
        context.setOptions({receiverApplicationId: window.chrome.cast.media.DEFAULT_MEDIA_RECEIVER_APP_ID,
            autoJoinPolicy: window.chrome.cast.AutoJoinPolicy.ORIGIN_SCOPED, resumeSavedSession: true});
        context.addEventListener(framework.CastContextEventType.SESSION_STATE_CHANGED, function (event) {
            var state = event.sessionState;
            if (state === framework.SessionState.SESSION_STARTED) sendCurrent(false);
            if (state === framework.SessionState.SESSION_RESUMED) sendCurrent(true);
            if (state === framework.SessionState.SESSION_ENDED) { optedIn = false; restore(false); }
            if (state === framework.SessionState.SESSION_START_FAILED) fail('не удалось подключиться к ТВ');
            updateHome();
        });
        sdkReady = true; addButton(); updateHome(); sendCurrent(true);
    }
    function start() {
        if (started) return;
        started = true;
        // Ordinary HTTP/TV/Safari playback must not be interrupted by Cast notices.
        if (!window.isSecureContext) return;
        bindLaunchers();
        var style = window.document.createElement('style');
        style.textContent = '.homelab-cast-active .player-panel__quality,.homelab-cast-active .player-panel__tracks,.homelab-cast-active .player-panel__subs,.homelab-cast-active .player-panel__flow,.homelab-cast-active .player-panel__pip,.homelab-cast-active .player-panel__settings{display:none!important}.player-video__google-cast{display:flex;align-items:center;justify-content:center;width:100%;height:100%;color:#fff;font-size:2em}';
        window.document.head.appendChild(style);
        Lampa.PlayerVideo.registerTube({name: 'Google Cast', verify: function () { return !!remote && owned(); }, create: createTube});
        Lampa.Player.listener.follow('start', function (data) {
            ++generation; pending = false; remote = null; current = data; panelMode(false); addButton();
        });
        Lampa.Player.listener.follow('ready', function () { sendCurrent(!optedIn); });
        Lampa.Player.listener.follow('destroy', function () { ++generation; pending = false; remote = null; current = null; panelMode(false); });
        var previous = window.__onGCastApiAvailable;
        window.__onGCastApiAvailable = function (available) {
            if (typeof previous === 'function') previous(available);
            if (available) initializeSDK();
        };
        if (window.cast && window.cast.framework) initializeSDK();
        else {
            var script = window.document.createElement('script'); script.src = SDK; script.async = true;
            script.onerror = function () {};
            window.document.head.appendChild(script);
        }
    }
    window.LampaGoogleCast = {version: '1.0.0', start: start};
    if (Lampa && Lampa.PlayerVideo && Lampa.PlayerPanel) {
        if (window.appready) start();
        else Lampa.Listener.follow('app', function (event) { if (event.type === 'ready') start(); });
    }
})(window);
