(function () {
    var taskId = null;
    var heartbeatTimer = null;

    function account(url) {
        url = url + '';
        if (url.indexOf('account_email=') == -1) {
            var email = Lampa.Storage.get('account_email');
            if (email) url = Lampa.Utils.addUrlComponent(url, 'account_email=' + encodeURIComponent(email));
        }
        if (url.indexOf('uid=') == -1) {
            var uid = Lampa.Storage.get('lampac_unic_id', '');
            if (uid) url = Lampa.Utils.addUrlComponent(url, 'uid=' + encodeURIComponent(uid));
        }
        if (url.indexOf('token=') == -1) {
            var token = '{token}';
            if (token != '') url = Lampa.Utils.addUrlComponent(url, 'token={token}');
        }
        return url;
    }

    function resolveMediaUrl(data) {
        if (data && data.url) return data.url;
        return '';
    }

    function isMkvSource(data) {
        var url = resolveMediaUrl(data);
        if (!url) return false;

        if (
            /\/dlna\/stream(?:\?|$)/i.test(url) &&
            /[?&]path=[^&#]*\.(?:mkv|avi)(?:[&#]|$)/i.test(url)
        ) {
            return true;
        }

        url = url.split('#')[0].split('?')[0];

        return (
            /\.mkv$/i.test(url) ||
            /\.avi$/i.test(url) ||
            /\/lite\/pidtor\//i.test(url)
        );
    }

    function nameAudioCodec(capsName) {
        var codec = (capsName || '')
            .replace(/^audio\/x-/i, '')
            .replace(/^audio\//i, '')
            .toLowerCase();

        var names = {
            ac3: 'AC-3',
            eac3: 'E-AC-3',
            aac: 'AAC',
            mp3: 'MP3',
            opus: 'Opus',
            vorbis: 'Vorbis',
            flac: 'FLAC',
            dts: 'DTS',
            truehd: 'TrueHD'
        };

        return names[codec] || codec.toUpperCase();
    }

    function formatAudioItem(track, index) {
        var title = track.title || ('Аудиодорожка #' + (index + 1));
        var lang = (track.language || '').toUpperCase();
        var codec = nameAudioCodec(track.capsName);

        var rate = track.rate
            ? Math.round(track.rate / 1000) + ' kHz'
            : '';

        var subtitleParts = [];

        if (lang && lang !== 'UND') subtitleParts.push(lang);
        if (codec) subtitleParts.push(codec);
        if (rate) subtitleParts.push(rate);

        return {
            title: title,
            subtitle: subtitleParts.join(' • '),
            padName: track.padName,
            audioIndex: index || 0
        };
    }

    function createPlaylist(data, audioIndex) {
        var playlist = []

        if (data.playlist) {
            data.playlist.forEach(function (p) {
                // Копируем все поля элемента (season, episode, id и т.д.):
                // Lampa определяет позицию в плейлисте по url, а затем по episode/season,
                // без этих полей позиция всегда сбрасывается на первый элемент
                var item = Object.assign({}, p);
                // HLS entries use the regular player, just like the first converted item.
                delete item.torrent_hash;
                item.url_orig = p.url;
                // У ссылки на файл торрента TorrServer-хвост &preload / &stat / &m3u
                // (настройка torrserver_preload). Ядро Lampa подменяет его на &play
                // только при первом воспроизведении (toPlayUrl), а в linkencode
                // этого подменения нет - проб сервера по &preload падает (502).
                var src = (p.url + '').replace(/&(preload|stat|m3u)/g, '&play');
                item.url = account('{localhost}/gst/start.m3u8?linkencode=' + encodeURIComponent(Lampa.Base64.encode(src))) + '&audio=' + (audioIndex || 0);
                // Холодный старт start.m3u8 (проба + пайплайн) может занимать больше,
                // чем дефолтный таймаут манифеста hls.js (10 c) — увеличиваем,
                // чтобы «Далее» на холодный эпизод не роняло manifestLoadError
                item.hls_type = 'hlsjs';
                item.hls_manifest_timeout = 90000;
                playlist.push(item)
            })
        }

        return playlist
    }

    // Bounded recovery of the built-in GST player on iOS/iPadOS.
    // Other playback paths retain the original behavior.
    var mobileSession = null;

    function isAppleMobile() {
        if (typeof navigator === 'undefined') return false;
        return /iPhone|iPad|iPod/i.test(navigator.userAgent || '') ||
            (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1);
    }

    function gstUrl(url) {
        try {
            var parsed = new URL(url, location.href);
            var expected = new URL('{localhost}', location.href);
            if (parsed.origin !== expected.origin) return null;
            var match = /^\/gst\/(\d+)\/master\.m3u8$/.exec(parsed.pathname);
            if (!match && parsed.pathname !== '/gst/start.m3u8') return null;
            return { url: parsed, id: match ? match[1] : null };
        } catch (e) { return null; }
    }

    function currentSession(s) {
        return s && mobileSession === s && Lampa.Player.playdata() === s.data &&
            Lampa.Player.opened();
    }

    function cancelSession() {
        var s = mobileSession;
        mobileSession = null;
        if (!s) return;
        if (s.controller) s.controller.abort();
        clearTimeout(s.loadTimer);
        if (s.video && s.nativePlay) s.video.removeEventListener('play', s.nativePlay);
        if (s.seekVideo && s.seekDone) s.seekVideo.removeEventListener('seeked', s.seekDone);
        restoreRecording(s);
    }

    function restoreRecording(s) {
        if (!s.recordingHeld) return;
        s.recordingHeld = false;
        if (s.hadStopRecording) s.data.timeline.stop_recording = s.oldStopRecording;
        else delete s.data.timeline.stop_recording;
    }

    function keepPosition(s) {
        var v = Lampa.PlayerVideo.video();
        if (!s.busy && v && Number.isFinite(v.currentTime) && v.currentTime > 0)
            s.position = v.currentTime;
    }

    function startMobileSession(data) {
        cancelSession();
        if (!isAppleMobile() || !data || !data.url_orig || data.error || data.url_reserve) return;
        var parsed = gstUrl(data.url);
        if (!parsed) return;
        var audio = parsed.url.searchParams.get('audio') || '0';
        if (!/^\d+$/.test(audio)) return;
        data.hls_manifest_timeout = Math.max(Number(data.hls_manifest_timeout) || 0, 90000);
        mobileSession = {
            data: data, source: String(data.url_orig).replace(/&(preload|stat|m3u)/g, '&play'),
            audio: audio, id: parsed.id, position: 0, wantsPlay: true, pending: false,
            busy: false, used: false, resumeAt: null, controller: null, checking: false
        };
        if (parsed.id) taskId = parsed.id;
    }

    function startUrl(s) {
        return account('{localhost}/gst/start.m3u8?linkencode=' +
            encodeURIComponent(Lampa.Base64.encode(s.source))) + '&audio=' + encodeURIComponent(s.audio);
    }

    // Follow the module's own redirect, never accept a different origin.
    async function resolveTask(s) {
        if (s.controller) s.controller.abort();
        var ctl = new AbortController();
        s.controller = ctl;
        var timer = setTimeout(function () { ctl.abort(); }, 90000);
        try {
            var response = await fetch(startUrl(s), { credentials: 'same-origin', cache: 'no-store', signal: ctl.signal });
            if (!response.ok) throw new Error('GST start HTTP ' + response.status);
            var parsed = gstUrl(response.url);
            if (!parsed || !parsed.id) throw new Error('GST returned an invalid task URL');
            // Consume only the playlist, not any media.
            await response.text();
            return { id: parsed.id, url: parsed.url.href };
        } finally {
            clearTimeout(timer);
            if (s.controller === ctl) s.controller = null;
        }
    }

    function bindMobileVideo(s) {
        var v = Lampa.PlayerVideo.video();
        if (!v || typeof v.addEventListener !== 'function' || s.video === v) return;
        if (s.video && s.nativePlay) s.video.removeEventListener('play', s.nativePlay);
        s.video = v;
        s.nativePlay = function () {
            if (!currentSession(s)) return;
            if (s.busy) {
                if (!s.wantsPlay) v.pause();
                return;
            }
            s.wantsPlay = true;
            if (s.pending && !document.hidden) recoverMobile(s);
        };
        v.addEventListener('play', s.nativePlay);
    }

    function readyMobile() {
        var s = mobileSession;
        if (!currentSession(s)) return;
        bindMobileVideo(s);
        // Playlist episodes start via a redirect; discover the real task id once,
        // sharing the server's existing in-flight add for this source and audio.
        if (!s.id && !s.checking) {
            s.checking = true;
            resolveTask(s).then(function (task) {
                if (!currentSession(s) || s.busy || s.id) return;
                s.id = task.id;
                taskId = task.id;
                if (!s.wantsPlay) handleVideoPause();
            }).catch(function () {}).finally(function () { s.checking = false; });
        }
    }

    async function checkMobileAfterForeground() {
        var s = mobileSession;
        if (!currentSession(s) || s.busy || s.checking) return;
        bindMobileVideo(s);
        if (!s.id) return; // the fatal-error path will recover an unknown playlist task
        s.checking = true;
        var ctl = new AbortController();
        s.controller = ctl;
        var timer = setTimeout(function () { ctl.abort(); }, 4000);
        try {
            var response = await fetch('{localhost}/gst/' + s.id + '/heartbeat',
                { credentials: 'same-origin', cache: 'no-store', signal: ctl.signal });
            if (!currentSession(s) || document.hidden) return;
            if (response.status === 404 || response.status === 410) {
                s.pending = true;
                if (s.wantsPlay) recoverMobile(s);
            }
        } catch (e) {
            // A transient network failure does not prove that the task is dead.
        } finally {
            clearTimeout(timer);
            if (s.controller === ctl) s.controller = null;
            s.checking = false;
        }
    }

    function mobileVisibility() {
        var s = mobileSession;
        if (!s) return;
        if (document.hidden) keepPosition(s);
        else checkMobileAfterForeground();
    }

    function failMobileRecovery(s) {
        clearTimeout(s.loadTimer);
        if (s.seekVideo && s.seekDone) s.seekVideo.removeEventListener('seeked', s.seekDone);
        s.seekVideo = null;
        s.seekDone = null;
        s.busy = false;
        s.swapped = false;
        s.pending = false;
        restoreRecording(s);
        if (currentSession(s)) Lampa.Noty.show('Не удалось восстановить поток. Откройте видео заново.');
    }

    function finishMobileRecovery(s, v) {
        if (!currentSession(s) || !s.busy) return;
        clearTimeout(s.loadTimer);
        if (s.seekVideo && s.seekDone) s.seekVideo.removeEventListener('seeked', s.seekDone);
        s.seekVideo = null;
        s.seekDone = null;
        s.busy = false;
        s.pending = false;
        restoreRecording(s);
        if (!s.wantsPlay) v.pause();
        // Another recovery is permitted only after at least 10 seconds of
        // actual forward playback, not after another repeated error.
        s.resumeAt = s.position;
    }

    async function recoverMobile(s) {
        if (!currentSession(s) || document.hidden || !s.wantsPlay || s.busy || s.used) return;
        keepPosition(s);
        s.busy = true;
        s.used = true;
        s.pending = false;
        try {
            var task = await resolveTask(s);
            if (!currentSession(s)) return;
            if (document.hidden || !s.wantsPlay) {
                s.busy = false;
                s.used = false;
                s.pending = true;
                return;
            }
            var saved = Lampa.PlayerVideo.saveParams();
            if (s.data.timeline) {
                s.hadStopRecording = Object.prototype.hasOwnProperty.call(s.data.timeline, 'stop_recording');
                s.oldStopRecording = s.data.timeline.stop_recording;
                s.data.timeline.stop_recording = true;
                s.recordingHeld = true;
            }
            if (s.video && s.nativePlay) s.video.removeEventListener('play', s.nativePlay);
            s.video = null;
            s.id = task.id;
            taskId = task.id;
            s.data.url = task.url;
            s.data.hls_manifest_timeout = 90000;
            stopHeartbeat();
            Lampa.PlayerVideo.destroy(true);
            Lampa.PlayerVideo.setParams(saved);
            s.swapped = true;
            s.loadTimer = setTimeout(function () { failMobileRecovery(s); }, 90000);
            Lampa.PlayerVideo.url(task.url, true);
            bindMobileVideo(s);
        } catch (e) {
            if (currentSession(s)) failMobileRecovery(s);
        }
    }

    function mobileLoaded() {
        var s = mobileSession;
        if (!currentSession(s)) return;
        bindMobileVideo(s);
        if (!s.busy || !s.swapped) return;
        var v = Lampa.PlayerVideo.video();
        if (!v) return;
        var target = Number.isFinite(v.duration) ? Math.min(s.position, Math.max(0, v.duration - 1)) : s.position;
        if (!(target > 0)) { finishMobileRecovery(s, v); return; }
        if (s.seekDone) return;
        s.seekVideo = v;
        s.seekDone = function () {
            if (Math.abs(v.currentTime - target) < 3) finishMobileRecovery(s, v);
        };
        v.addEventListener('seeked', s.seekDone);
        try {
            v.currentTime = target;
            if (!v.seeking && Math.abs(v.currentTime - target) < 3) finishMobileRecovery(s, v);
        } catch (e) { failMobileRecovery(s); }
    }

    function mobileTime(e) {
        var s = mobileSession;
        if (!currentSession(s) || s.busy || !Number.isFinite(e.current)) return;
        s.position = e.current;
        if (s.used && s.resumeAt !== null && e.current >= s.resumeAt + 10) {
            s.used = false;
            s.resumeAt = null;
        }
    }

    function mobileError(e) {
        var s = mobileSession;
        if (!currentSession(s) || !e.fatal) return;
        if (s.busy) { if (s.swapped) failMobileRecovery(s); return; }
        if (s.used) return;
        if (!/fragLoad|manifestLoad|levelLoad|bufferStalled|bufferNudge|mediaError/i.test(String(e.error || ''))) return;
        s.pending = true;
        if (s.wantsPlay && !document.hidden) recoverMobile(s);
    }


    function handlePlayerStart(e) {
        if (isMkvSource(e.data)) {
            if (e.data.url.indexOf('/gst/') != -1 || e.data.url.indexOf('.m3u8') != -1)
                return;

            e.abort()

            setTimeout(() => {
                Lampa.Player.close();

                Lampa.Loading.start(function () { }, 'Получение списка аудиодорожек...');

                var src = e.data.url.replace(/&(preload|stat|m3u)/g, '&play');

                var network = new Lampa.Reguest();
                network.timeout(40000);

                network.native(account('{localhost}/gst/add?linkencode=' + encodeURIComponent(Lampa.Base64.encode(src))), function (response) {
                    Lampa.Loading.stop();

                    var json = typeof response === 'string' ? JSON.parse(response) : response;
                    if (!json || !json.id || !json.hls) {
                        Lampa.Noty.show('Не удалось запустить транскодинг');
                        return;
                    }

                    var tracks = json.probe && Array.isArray(json.probe.tracks)
                        ? json.probe.tracks
                        : [];

                    var items = tracks
                        .filter(function (track) {
                            return track && track.type === 'audio';
                        })
                        .map(function (track, index) {
                            return formatAudioItem(track, index);
                        });

                    

                    delete e.data.torrent_hash;
                    e.data.hls_type = 'hlsjs';
                    e.data.hls_manifest_timeout = 20000;

                    if (!items.length || items.length == 1) {
                        e.data.url_orig = e.data.url
                        e.data.url = json.hls;
                        Lampa.Player.play(e.data);
                        Lampa.Player.playlist(createPlaylist(e.data, json.audioIndex))
                        Lampa.Player.callback(function () {
                            Lampa.Controller.toggle('modal')

                            e.data.url = e.data.url_orig

                            Lampa.PlayerPlaylist.get().forEach(function (p) {
                                p.url = p.url_orig
                            })
                        })
                        taskId = json.id;
                        return;
                    }

                    var last_controller = Lampa.Controller.enabled().name

                    Lampa.Select.show({
                        title: 'Выберите аудиодорожку',
                        items: items,
                        onSelect: function (item) {
                            Lampa.Select.close();

                            e.data.url_orig = e.data.url
                            e.data.url = json.hls + '?audio=' + item.audioIndex;

                            Lampa.Player.play(e.data);
                            Lampa.Player.playlist(createPlaylist(e.data, item.audioIndex))
                            Lampa.Player.callback(function () {
                                Lampa.Controller.toggle('modal')

                                e.data.url = e.data.url_orig

                                Lampa.PlayerPlaylist.get().forEach(function (p) {
                                    p.url = p.url_orig
                                })
                            })
                            taskId = json.id;
                        },
                        onBack: function () {
                            Lampa.Controller.toggle(last_controller)
                        }
                    });
                }, function (error) {
                    Lampa.Loading.stop();
                    Lampa.Noty.show('Не удалось запустить транскодинг');
                });
            }, 10);
        }
    }

    function handlePlayerDestroy() {
        cancelSession();
        stopHeartbeat();
        if (taskId != null) {
            var network = new Lampa.Reguest();
            network.timeout(5000);
            network.native('{localhost}/gst/remove?id=' + taskId, function (response) { }, function (error) { });
            taskId = null;
        }
    }

    function sendHeartbeat() {
        if (taskId != null) {
            var net = new Lampa.Reguest();
            net.native('{localhost}/gst/' + taskId + '/heartbeat', function () { }, function (error) { }, null, {
                dataType: 'text',
                timeout: 3000
            });
        }
    }

    function stopHeartbeat() {
        if (heartbeatTimer) {
            clearInterval(heartbeatTimer);
            heartbeatTimer = null;
        }
    }

    function handleVideoPause() {
        if (mobileSession) {
            mobileSession.wantsPlay = false;
            keepPosition(mobileSession);
        }
        if (taskId == null)
            return;

        stopHeartbeat();
        sendHeartbeat();
        heartbeatTimer = setInterval(sendHeartbeat, 1000 * 20);
    }

    function handleVideoPlay() {
        if (mobileSession && currentSession(mobileSession)) {
            var s = mobileSession;
            if (s.busy && !s.wantsPlay) {
                var v = Lampa.PlayerVideo.video();
                if (v) v.pause();
                return;
            }
            s.wantsPlay = true;
            if (s.pending && !document.hidden) recoverMobile(s);
        }
        if (taskId != null)
            stopHeartbeat();
    }

    if (!window.lampac_transcoding_plugin) {
        window.lampac_transcoding_plugin = true;
        Lampa.Utils.putScriptAsync(["{localhost}/gst/tracks.js"]);

        Lampa.Player.listener.follow('create', handlePlayerStart);
        Lampa.Player.listener.follow('destroy', handlePlayerDestroy);
        Lampa.PlayerVideo.listener.follow('pause', handleVideoPause);
        Lampa.PlayerVideo.listener.follow('play', handleVideoPlay);
        if (isAppleMobile()) {
            Lampa.Player.listener.follow('start', startMobileSession);
            Lampa.Player.listener.follow('ready', readyMobile);
            Lampa.PlayerVideo.listener.follow('loadeddata', mobileLoaded);
            Lampa.PlayerVideo.listener.follow('timeupdate', mobileTime);
            Lampa.PlayerVideo.listener.follow('error', mobileError);
            document.addEventListener('visibilitychange', mobileVisibility);
            window.addEventListener('pageshow', function () {
                if (!document.hidden) checkMobileAfterForeground();
            });
        }
    }
})();
