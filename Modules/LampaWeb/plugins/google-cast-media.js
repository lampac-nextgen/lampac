/* Official Web Sender SDK descriptor. No SDK loading or receiver control here. */
(function () {
    'use strict';
    if (window.LampaCastMedia) return;
    var script = document.currentScript;
    var state = {}, installed = false, resolvedSources = new Map();
    var api = {receiverOrigin: script && script.getAttribute('data-media-origin') || '', build: build, identity: identity, sourceFromId: sourceFromId};
    window.LampaCastMedia = api;

    function fail(code) { throw new Error('cast_' + code); }
    function address(value, base) {
        if (typeof value !== 'string' || !value) fail('source_unavailable');
        var u = new URL(value, base || location.href);
        if (!/^https?:$/.test(u.protocol) || u.username || u.password) fail('source_unavailable');
        return u;
    }
    function origin() {
        if (!api.receiverOrigin) return null;
        var u;
        try { u = address(api.receiverOrigin); } catch (_) { fail('media_origin'); }
        var p = u.hostname.split('.').map(Number);
        if (u.protocol !== 'http:' || u.pathname !== '/' || u.search || u.hash ||
            p.length !== 4 || !p.every(function (v) { return Number.isInteger(v) && v >= 0 && v <= 255; }) ||
            !(p[0] === 10 || p[0] === 192 && p[1] === 168 || p[0] === 172 && p[1] >= 16 && p[1] <= 31)) fail('media_origin');
        return u.origin;
    }
    function localPath(u) {
        // Only Lampac media routes. Never expose an arbitrary API/admin URL over HTTP.
        if (!/^\/(?:ts\/stream\/|stream\/|gst\/|proxy\/)/.test(u.pathname) || /%2f|%5c/i.test(u.pathname)) fail('media_path');
        u.searchParams.forEach(function (value, key) {
            // Cross-origin transport is explicit; browser/upstream credentials are not.
            if (!/^(?:audio|track|index|preload|play|m3u8|cache|hash|link|file|id|s|e)$/i.test(key) ||
                /https?:|[\r\n]/i.test(value)) fail('credentials');
        });
    }
    function receiver(u) {
        var target = origin();
        if (target && u.origin === location.origin && u.protocol === 'https:') {
            localPath(u);
            return target + u.pathname + u.search + u.hash;
        }
        if (u.protocol === 'http:' && location.protocol === 'https:') {
            if (!target || u.origin !== target) fail('insecure_source');
            localPath(u);
        }
        return u.href;
    }
    function inspection(u) {
        if (location.protocol === 'https:' && u.protocol === 'http:') {
            if (!origin() || u.origin !== origin()) fail('insecure_source');
            localPath(u);
            return new URL(u.pathname + u.search, location.origin);
        }
        return u;
    }
    async function request(u, options) {
        u = inspection(u);
        var mutation = options && options.method && !/^(GET|HEAD)$/i.test(options.method);
        var response = await fetch(u.href, Object.assign({credentials: u.origin === location.origin ? 'same-origin' : 'omit', redirect: mutation ? 'error' : 'follow'}, options || {}));
        if (!response.ok) fail('media_unavailable');
        var finalUrl = address(response.url || u.href);
        if (location.protocol === 'https:' && finalUrl.protocol !== 'https:') fail('insecure_source');
        if (!mutation) receiver(finalUrl);
        return response;
    }
    async function playlist(u) {
        var r = await request(u), text = await r.text();
        if (text.length > 131072 || !/^\s*#EXTM3U/.test(text)) fail('playlist_unavailable');
        if (/#EXT-X-(?:SESSION-)?KEY:[^\n]*(?:METHOD=SAMPLE-AES|KEYFORMAT="(?!identity"))/i.test(text)) fail('drm');
        return {text: text, url: address(r.url || inspection(u).href)};
    }
    function chosen(items) {
        return Array.prototype.find.call(items || [], function (t) { return t.selected || t.enabled || t.mode === 'showing'; });
    }
    function identity(data, video) {
        var u = address(/^https?:/i.test(video && video.currentSrc || '') ? video.currentSrc : data && data.url);
        if (u.origin === location.origin && u.pathname === '/gst/start.m3u8') return resolvedSources.get(u.href) || null;
        receiver(u);
        return inspection(u).href;
    }
    function sourceFromId(id) {
        if (typeof id !== 'string' || !id.startsWith('lampa-cast:')) return null;
        try {
            var encoded = id.slice(11), decoded = decodeURIComponent(encoded);
            if (encodeURIComponent(decoded) !== encoded || !/^https?:\/\//.test(decoded) || /[\s\\]/.test(decoded)) return null;
            var u = new URL(decoded);
            if (u.username || u.password || u.href !== decoded || u.protocol !== 'https:') return null;
            if (u.origin === location.origin) localPath(u);
            receiver(u);
            return u.href;
        } catch (_) { return null; }
    }
    function attributes(line) {
        var out = {}, rx = /([A-Z0-9-]+)=("[^"]*"|[^,]*)/g, m;
        while ((m = rx.exec(line))) out[m[1]] = m[2].replace(/^"|"$/g, '');
        return out;
    }
    function setAttribute(line, key, value) {
        var rx = new RegExp('(^|,)' + key + '=(?:"[^"]*"|[^,]*)');
        return rx.test(line) ? line.replace(rx, '$1' + key + '=' + value) : line + ',' + key + '=' + value;
    }
    function matchingLine(lines, track) {
        if (!track) return null;
        var name = track.name || track.label || track.title;
        var exact = lines.find(function (l) { return name && attributes(l).NAME === name; });
        if (exact) return exact;
        var language = track.lang || track.language;
        var candidates = lines.filter(function (l) { return language && attributes(l).LANGUAGE === language; });
        return candidates.length === 1 ? candidates[0] : null;
    }
    async function hls(u, info, audio, subtitle, level, alternateAudio, resolvedMaster) {
        var master = resolvedMaster || await playlist(u), lines = master.text.replace(/\r/g, '').split('\n'), variants = [];
        lines.forEach(function (line, i) {
            if (!line.startsWith('#EXT-X-STREAM-INF:')) return;
            var j = i + 1;
            while (j < lines.length && !lines[j].trim()) j++;
            if (j >= lines.length || lines[j].startsWith('#')) fail('playlist_unavailable');
            variants.push({start: i, end: j, url: address(lines[j].trim(), master.url.href), attrs: attributes(line)});
        });
        var fixed = level && address(Array.isArray(level.url) ? level.url[0] : level.url, master.url.href);
        if (fixed && !variants.some(function (v) { return v.url.href === fixed.href; })) fail('quality_unavailable');
        var mediaLines = lines.filter(function (l) { return l.startsWith('#EXT-X-MEDIA:'); });
        var audioLines = mediaLines.filter(function (l) { return attributes(l).TYPE === 'AUDIO'; });
        var fixedVariant = fixed && variants.find(function (v) { return v.url.href === fixed.href; });
        var relevantAudio = audioLines.filter(function (l) { return !fixedVariant || !fixedVariant.attrs.AUDIO || attributes(l)['GROUP-ID'] === fixedVariant.attrs.AUDIO; });
        var selectedAudio = matchingLine(relevantAudio, audio);
        if (audio && audioLines.length && !selectedAudio) fail('audio_unavailable');
        if (alternateAudio && !audioLines.length && !(/^\/gst\//.test(u.pathname) && /[?&](?:audio|track)=/.test(u.search))) fail('audio_unavailable');
        var externalSubtitle = subtitle && (subtitle.vtt || subtitle.url || subtitle.src);
        var selectedSub = subtitle && !externalSubtitle && matchingLine(mediaLines.filter(function (l) { return attributes(l).TYPE === 'SUBTITLES'; }), subtitle);
        if (subtitle && !externalSubtitle && !selectedSub) fail('subtitle_unavailable');
        var leaf = variants.length ? await playlist((variants.find(function (v) { return fixed && v.url.href === fixed.href; }) || variants[0]).url) : master;
        if (/#EXT-X-MAP:/.test(leaf.text)) {
            info.hlsSegmentFormat = chrome.cast.media.HlsSegmentFormat.FMP4;
            info.hlsVideoSegmentFormat = chrome.cast.media.HlsVideoSegmentFormat.FMP4;
        }
        if (!variants.length) return;
        // A fixed variant without alternate media needs no generated master.
        if (!mediaLines.length && fixed) { info.contentId = receiver(fixed); return; }
        if (!fixed && !selectedAudio && !selectedSub && !mediaLines.some(function (l) { return attributes(l).TYPE === 'SUBTITLES'; })) return;
        var remove = {};
        variants.forEach(function (v) {
            if (fixed && fixed.href !== v.url.href) for (var i = v.start; i <= v.end; i++) remove[i] = true;
        });
        var normalized = lines.filter(function (_, i) { return !remove[i]; }).map(function (line) {
            if (line.startsWith('#EXT-X-MEDIA:')) {
                var a = attributes(line);
                if (a.TYPE === 'AUDIO' && selectedAudio) {
                    var selected = a.NAME === attributes(selectedAudio).NAME && a.LANGUAGE === attributes(selectedAudio).LANGUAGE;
                    line = setAttribute(line, 'DEFAULT', selected ? 'YES' : 'NO');
                    line = setAttribute(line, 'AUTOSELECT', selected ? 'YES' : 'NO');
                }
                if (a.TYPE === 'SUBTITLES') {
                    if (!selectedSub || line !== selectedSub) return '';
                    line = setAttribute(setAttribute(line, 'DEFAULT', 'YES'), 'AUTOSELECT', 'YES');
                }
            }
            if (line && line[0] !== '#') return receiver(address(line.trim(), master.url.href));
            if (!selectedSub && line.startsWith('#EXT-X-STREAM-INF:')) line = line.replace(/,SUBTITLES=(?:"[^"]*"|[^,]*)/, '');
            return line.replace(/URI="([^"]+)"/g, function (_, uri) { return 'URI="' + receiver(address(uri, master.url.href)) + '"'; });
        }).join('\n');
        var response = await request(new URL('/googlecast/playlist', location.origin), {
            method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({playlist: normalized})
        });
        var result = await response.json();
        if (!/^\/googlecast\/playlist\/[A-Za-z0-9_-]+\.m3u8$/.test(result.path)) fail('playlist_unavailable');
        info.contentId = (origin() || location.origin) + result.path;
        return {generated: true};
    }
    async function build(data, video) {
        data = data || {};
        if (!video || data.drm || video.mediaKeys) fail('drm');
        if (!window.chrome || !chrome.cast || !chrome.cast.media) fail('sdk_unavailable');
        origin(); // Validate configured origins even when the source is remote.
        var original = address(/^https?:/i.test(video.currentSrc || '') ? video.currentSrc : data.url), resolvedMaster;
        if (original.origin === location.origin && original.protocol === 'https:' && original.pathname === '/gst/start.m3u8') {
            // The start URL can contain encoded upstream secrets. Only the final media
            // route may leave the browser or become the durable Cast identity.
            resolvedMaster = await playlist(original);
            if (resolvedMaster.url.origin !== location.origin || !/^\/gst\/[0-9]+\/master\.m3u8$/.test(resolvedMaster.url.pathname)) fail('source_unavailable');
            localPath(resolvedMaster.url);
            resolvedSources.set(original.href, resolvedMaster.url.href);
        }
        var sourceId = resolvedMaster ? resolvedMaster.url.href : identity(data, video), u = address(sourceId);
        var url = receiver(u), type = String(data.mime || data.contentType || data.type || '').split(';')[0].trim();
        var isHls = /\.m3u8?(?:[?#]|$)/i.test(u.href) || /^application\/(?:x-mpegurl|vnd.apple.mpegurl)$/i.test(type) || data.hls || data.hls_type || state.levels && state.levels.length;
        if (isHls) type = 'application/x-mpegURL';
        else if (/\.(mp4|m4v|mov)(?:[?#]|$)/i.test(u.href)) type = 'video/mp4';
        else if (/\.webm(?:[?#]|$)/i.test(u.href)) type = 'video/webm';
        if (!/^(?:video\/(?:mp4|webm)|application\/(?:x-mpegURL|vnd.apple.mpegurl))$/i.test(type)) {
            var head = await request(u, {method: 'HEAD'});
            type = (head.headers.get('content-type') || '').split(';')[0];
            if (/mpegurl/i.test(type)) { isHls = true; type = 'application/x-mpegURL'; }
            else if (!/^video\/(mp4|webm)$/i.test(type)) fail('source_unavailable');
        }
        var info = new chrome.cast.media.MediaInfo(url, type);
        info.metadata = new chrome.cast.media.GenericMediaMetadata();
        info.metadata.title = data.title || data.name || '';
        info.streamType = chrome.cast.media.StreamType.BUFFERED;
        if (Number.isFinite(video.duration) && video.duration > 0) info.duration = video.duration;
        var audio = chosen(state.tracks || video.audioTracks), subs = video.customSubs || state.subs || video.textTracks;
        var subtitle = chosen(subs), hidden = document.querySelector('.player-video__subtitles.hide');
        if (hidden) subtitle = null;
        var params = window.Lampa && Lampa.PlayerVideo.saveParams ? Lampa.PlayerVideo.saveParams() : {};
        var qualityLabel = document.querySelector('.player-panel__quality');
        var automatic = params.level === -1 || qualityLabel && /^(?:auto|авто)$/i.test(qualityLabel.textContent.trim());
        var levels = state.levels || [], level = automatic ? null : levels.find(function (l) { return l.selected; });
        if (!automatic && params.level >= 0) level = levels[params.level] || level;
        if (audio && Array.prototype.indexOf.call(state.tracks || video.audioTracks, audio) > 0 && !isHls) fail('audio_unavailable');
        var hlsSelection;
        if (isHls) hlsSelection = await hls(u, info, audio, subtitle, level, audio && Array.prototype.indexOf.call(state.tracks || video.audioTracks, audio) > 0, resolvedMaster);
        var requestInfo = new chrome.cast.media.LoadRequest(info);
        requestInfo.currentTime = Number.isFinite(video.currentTime) ? Math.max(0, video.currentTime) : 0;
        requestInfo.autoplay = !video.paused;
        // Generated masters encode both audio defaults and subtitle on/off themselves.
        if (!hlsSelection || !hlsSelection.generated) requestInfo.activeTrackIds = [];
        if (subtitle && (subtitle.vtt || subtitle.url || subtitle.src)) {
            var sub = address(subtitle.vtt || subtitle.url || subtitle.src);
            if (!subtitle.vtt && !/\.vtt(?:[?#]|$)/i.test(sub.href)) fail('subtitle_unavailable');
            var track = new chrome.cast.media.Track(1, chrome.cast.media.TrackType.TEXT);
            track.trackContentId = receiver(sub);
            track.trackContentType = 'text/vtt';
            track.subtype = chrome.cast.media.TextTrackType.SUBTITLES;
            track.name = subtitle.name || subtitle.label || subtitle.title || '';
            track.language = subtitle.lang || subtitle.language || '';
            info.tracks = [track]; requestInfo.activeTrackIds = [1];
        } else if (subtitle && !isHls) fail('subtitle_unavailable');
        info.contentUrl = info.contentId;
        info.contentId = 'lampa-cast:' + encodeURIComponent(sourceId);
        return requestInfo;
    }
    function install() {
        if (installed || !window.Lampa || !Lampa.PlayerVideo) return;
        installed = true;
        Lampa.Player.listener.follow('start', function () { state = {}; });
        Lampa.Player.listener.follow('destroy', function () { state = {}; });
        Lampa.PlayerVideo.listener.follow('tracks', function (e) { state.tracks = e.tracks; });
        Lampa.PlayerVideo.listener.follow('subs', function (e) { state.subs = e.subs; });
        Lampa.PlayerVideo.listener.follow('levels', function (e) { state.levels = e.levels; });
    }
    install();
    if (!installed && window.Lampa && Lampa.Listener) Lampa.Listener.follow('app', function (e) { if (e.type === 'ready') install(); });
})();
