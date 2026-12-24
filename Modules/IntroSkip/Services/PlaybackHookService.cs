using IntroSkip.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Shared;
using Shared.Models.Base;
using Shared.Models.Events;
using Shared.Models.Proxy;
using Shared.Models.Templates;
using Shared.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IntroSkip.Services;

public static class PlaybackHookService
{
    public static bool IsPluginAllowed(string? plugin, IntroSkipConf conf)
    {
        if (string.IsNullOrWhiteSpace(plugin))
            return true;

        if (conf.ignorePlugins != null && conf.ignorePlugins.Any(p => p.Equals(plugin, StringComparison.OrdinalIgnoreCase)))
            return false;

        if (conf.allowPlugins != null && conf.allowPlugins.Count > 0)
            return conf.allowPlugins.Any(p => p.Equals(plugin, StringComparison.OrdinalIgnoreCase));

        return true;
    }

    public static string? ResolveClientUid(HttpContext? ctx, string? url = null)
    {
        if (ctx != null)
        {
            string? qUid = ctx.Request.Query["uid"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(qUid))
                return qUid.Trim();

            if (ctx.Features.Get<RequestModel>() is { } reqInfo && !string.IsNullOrWhiteSpace(reqInfo.user_uid))
                return reqInfo.user_uid.Trim();

            string? qEmail = ctx.Request.Query["account_email"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(qEmail))
                return qEmail.Trim();

            string? ip = ctx.Features.Get<RequestModel>()?.IP ?? ctx.Connection.RemoteIpAddress?.ToString();
            var byUrlOrIp = SkipStore.ResolveClientUidByUrlOrIp(url, ip);
            if (!string.IsNullOrWhiteSpace(byUrlOrIp))
                return byUrlOrIp;
        }
        else if (!string.IsNullOrWhiteSpace(url))
        {
            return SkipStore.ResolveClientUidByUrlOrIp(url, null);
        }

        return null;
    }

    public static ActionResult? OnOnlineContentTpl(EventOnlineTpl e)
    {
        var baseConf = ModInit.conf;
        if (!baseConf.enable || e?.httpContext == null)
            return null;

        var query = e.httpContext.Request.Query;
        string? rawTmdbId = query["id"].FirstOrDefault();
        string? rawImdbId = query["imdb_id"].FirstOrDefault();
        string? rawTitle = query["title"].FirstOrDefault() ?? query["original_title"].FirstOrDefault();
        SkipStore.RememberTitleMeta(rawTitle, rawTmdbId, rawImdbId);

        if (e.tpl is not EpisodeTpl etpl || etpl.IsEmpty)
            return null;

        string? clientUid = ResolveClientUid(e.httpContext);
        string? clientIp = e.httpContext.Features.Get<RequestModel>()?.IP ?? e.httpContext.Connection.RemoteIpAddress?.ToString();
        SkipStore.BindClientIp(clientIp, clientUid);

        var conf = SkipStore.ResolveConfForClient(baseConf, clientUid);
        if (!conf.enable || conf.mode == "off")
            return null;

        string plugin = e.init?.plugin ?? "";
        if (!IsPluginAllowed(plugin, conf))
            return null;

        var cachedMeta = SkipStore.LookupTitleMeta(rawTitle);
        string? tmdbId = !string.IsNullOrWhiteSpace(rawTmdbId) && rawTmdbId != "0" ? rawTmdbId : cachedMeta.tmdbId;
        string? imdbId = !string.IsNullOrWhiteSpace(rawImdbId) ? rawImdbId : cachedMeta.imdbId;
        string? title = rawTitle;
        bool isAnime = query["anime"].FirstOrDefault() == "1" ||
                       string.Equals(query["original_language"].FirstOrDefault(), "ja", StringComparison.OrdinalIgnoreCase);
        string showKey = SkipStore.BuildShowKey(tmdbId, imdbId, title);
        string hostBase = CoreInit.Host(e.httpContext);
        string? cookieHeader = e.httpContext.Request.Headers["Cookie"].FirstOrDefault();

        EpisodeSourceRef? firstEp = null;
        string? activeVoiceFromTpl = etpl.vtpl?.data?.FirstOrDefault(v => v.active)?.name;

        for (int i = 0; i < etpl.data.Count; i++)
        {
            var ep = etpl.data[i];
            int season = ep.s > 0 ? ep.s : ParseInt(query["s"].FirstOrDefault(), 1);
            int episode = ep.e > 0 ? ep.e : (i + 1);
            string voice = !string.IsNullOrWhiteSpace(ep.details)
                ? ep.details
                : activeVoiceFromTpl ?? query["t"].FirstOrDefault() ?? query["kid"].FirstOrDefault() ?? "";
            string epKey = SkipStore.BuildEpisodeKey(showKey, plugin, voice, season, episode);

            var src = new EpisodeSourceRef
            {
                key = epKey,
                showKey = showKey,
                title = !string.IsNullOrWhiteSpace(title) ? title : ep.title,
                plugin = plugin,
                voice = voice,
                season = season,
                episode = episode,
                tmdbId = tmdbId,
                imdbId = imdbId,
                isAnime = isAnime,
                method = ep.method ?? "play",
                streamUrl = ep.method == "play" ? ep.url : null,
                callUrl = ep.method == "call" ? ep.url : null,
                cookieHeader = cookieHeader,
                clientUid = clientUid,
                hostBase = hostBase
            };

            SkipStore.RegisterEpisodeSource(src);
            BindEpisodeUrls(ep.url, ep.quality, epKey, clientUid);
            if (ep.method == "call")
            {
                if (!string.IsNullOrWhiteSpace(ep.url))
                {
                    string callKey = SkipStore.NormalizeCallKey(ep.url);
                    if (!string.IsNullOrEmpty(callKey))
                        SkipStore.BindUrl(callKey, epKey, clientUid);
                }
                if (!string.IsNullOrWhiteSpace(ep.stream))
                {
                    string streamCallKey = SkipStore.NormalizeCallKey(ep.stream);
                    if (!string.IsNullOrEmpty(streamCallKey))
                        SkipStore.BindUrl(streamCallKey, epKey, clientUid);
                }
            }

            if (firstEp == null)
                firstEp = src;

            IngestProviderSegments(src, ep.segments);

            var rec = SkipStore.GetRecord(epKey);
            string? epMediaId = ep.method == "play" ? SkipStore.ResolveMediaId(ep.url) : null;
            bool willCut = conf.ShouldCutStream && ep.method == "play" && IsProxiedUrl(ep.url) &&
                           SkipStore.HasCuttableIntervals(rec, epMediaId, rec?.durationSeconds ?? 0, conf);
            if (willCut)
            {
                var stripped = StripSkipSegments(ep.segments);
                etpl.data[i] = CloneEpisodeWithSegments(ep, stripped);
            }
            else if (conf.ShouldInjectMarkers)
            {
                if (rec != null && !rec.disabled && rec.intervals.Count > 0)
                {
                    var mergedSegments = MergeSkipSegments(ep.segments, rec.intervals, epMediaId, rec.durationSeconds, conf);
                    if (mergedSegments != null)
                        etpl.data[i] = CloneEpisodeWithSegments(ep, mergedSegments);
                }
            }
        }

        if (conf.preAnalyzeOnSeasonOpen && firstEp != null)
            IntroAnalyzerService.EnqueueBackground(firstEp);

        return null;
    }

    public static string? OnVideoTpl(EventVideoTpl e)
    {
        var baseConf = ModInit.conf;
        if (!baseConf.enable || e?.video == null || e.httpContext == null)
            return null;

        string? clientUid = ResolveClientUid(e.httpContext, e.video.url);
        string? clientIp = e.httpContext.Features.Get<RequestModel>()?.IP ?? e.httpContext.Connection.RemoteIpAddress?.ToString();
        SkipStore.BindClientIp(clientIp, clientUid);

        var conf = SkipStore.ResolveConfForClient(baseConf, clientUid);
        if (!conf.enable || conf.mode == "off")
            return null;

        var req = e.httpContext.Request;
        string path = req.Path.Value ?? "";
        string plugin = ExtractPluginFromPath(path);
        if (!IsPluginAllowed(plugin, conf))
            return null;

        string callKey = SkipStore.NormalizeCallKey(path + req.QueryString.Value);
        string? epKey = (!string.IsNullOrEmpty(callKey) ? SkipStore.ResolveEpisodeKeyByUrl(callKey) : null)
                        ?? SkipStore.ResolveEpisodeKeyByUrl(e.video.url);
        EpisodeSourceRef? src = epKey != null ? SkipStore.GetEpisodeSource(epKey) : null;

        if (src == null)
        {
            var q = req.Query;
            int s = ParseInt(q["s"].FirstOrDefault(), 0);
            int epNum = ParseInt(q["e"].FirstOrDefault(), 0);
            if (epNum > 0)
            {
                string? tmdbId = q["id"].FirstOrDefault();
                string? imdbId = q["imdb_id"].FirstOrDefault();
                string? title = q["title"].FirstOrDefault() ?? e.video.title;
                string voice = q["t"].FirstOrDefault() ?? "";
                string showKey = SkipStore.BuildShowKey(tmdbId, imdbId, title);
                epKey = SkipStore.BuildEpisodeKey(showKey, plugin, voice, s > 0 ? s : 1, epNum);
                src = new EpisodeSourceRef
                {
                    key = epKey,
                    showKey = showKey,
                    title = title ?? "",
                    plugin = plugin,
                    voice = voice,
                    season = s > 0 ? s : 1,
                    episode = epNum,
                    tmdbId = tmdbId,
                    imdbId = imdbId,
                    isAnime = q["anime"].FirstOrDefault() == "1",
                    method = "play",
                    streamUrl = e.video.url,
                    clientUid = clientUid,
                    hostBase = CoreInit.Host(e.httpContext)
                };
                SkipStore.RegisterEpisodeSource(src);
            }
        }

        if (src != null)
        {
            src.streamUrl = e.video.url;
            BindEpisodeUrls(e.video.url, e.video.quality, src.key, clientUid);
            IngestProviderSegments(src, e.video.segments);
            var curRec = SkipStore.GetRecord(src.key);
            string? videoMediaId = SkipStore.ResolveMediaId(e.video.url);
            bool needAnalysisNow = curRec == null || curRec.status == "pending" ||
                                   (conf.useAudioFingerprint &&
                                    (conf.preferAudioOverAniSkip || (conf.ShouldCutStream && conf.cutOnlyAudioVerified)) &&
                                    (string.IsNullOrEmpty(videoMediaId) || !SkipStore.HasAudioVerifiedForMedia(curRec, videoMediaId)));

            if (!req.Headers.ContainsKey("X-IntroSkip-Bypass"))
            {
                if (needAnalysisNow)
                    IntroAnalyzerService.EnqueueBackground(src);
                else if (curRec != null && curRec.status is "ready" or "manual")
                    SkipBumperService.EnqueuePrewarm(src, curRec, conf);

                IntroAnalyzerService.EnqueueUpcoming(src, conf);
            }

            bool willCut = conf.ShouldCutStream && IsProxiedUrl(e.video.url) &&
                           SkipStore.HasCuttableIntervals(curRec, videoMediaId, curRec?.durationSeconds ?? 0, conf);
            if (willCut)
            {
                var stripped = StripSkipSegments(e.video.segments);
                var updated = CloneVideoWithSegments(e.video, stripped);
                return JsonSerializer.Serialize(updated, VideoJsonContext.Default.VideoDto);
            }
            else if (conf.ShouldInjectMarkers)
            {
                var rec = curRec;
                if (rec != null && !rec.disabled && rec.intervals.Count > 0)
                {
                    var mergedSegments = MergeSkipSegments(e.video.segments, rec.intervals, videoMediaId, rec.durationSeconds, conf);
                    if (mergedSegments != null)
                    {
                        var updated = CloneVideoWithSegments(e.video, mergedSegments);
                        return JsonSerializer.Serialize(updated, VideoJsonContext.Default.VideoDto);
                    }
                }
            }
        }

        return null;
    }

    public static async Task<bool> OnProxyApiOverride(EventProxyApiOverride e)
    {
        var baseConf = ModInit.conf;
        if (!baseConf.enable || e?.httpContext == null || e.decryptLink == null)
            return true;

        if (e.httpContext.Request.Headers.ContainsKey("X-IntroSkip-Bypass"))
            return true;

        string reqPath = e.httpContext.Request.Path.Value ?? "";
        string fullPublicUrl = CoreInit.Host(e.httpContext) + reqPath;
        string? clientUid = ResolveClientUid(e.httpContext, fullPublicUrl)
                            ?? ResolveClientUid(e.httpContext, reqPath)
                            ?? ResolveClientUid(e.httpContext, e.decryptLink.uri);

        var conf = SkipStore.ResolveConfForClient(baseConf, clientUid);
        if (!conf.ShouldCutStream)
            return true;
        string? epKey = SkipStore.ResolveEpisodeKeyByUrl(fullPublicUrl)
                        ?? SkipStore.ResolveEpisodeKeyByUrl(reqPath)
                        ?? SkipStore.ResolveEpisodeKeyByUrl(e.decryptLink.uri);

        if (epKey == null)
            return true;

        var src = SkipStore.GetEpisodeSource(epKey);
        if (src == null || !IsPluginAllowed(src.plugin, conf))
            return true;

        string uriLower = (e.decryptLink.uri ?? "").ToLowerInvariant();
        bool isHls = reqPath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || uriLower.Contains(".m3u8");
        bool isMp4 = reqPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                     reqPath.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ||
                     uriLower.Contains(".mp4") || uriLower.Contains(".mkv");

        if (isHls && HttpMethods.IsHead(e.httpContext.Request.Method))
            return true;

        if (isHls && !conf.cutHls)
            return true;
        if (!isHls && (!isMp4 || !conf.cutMp4))
            return true;

        string? currentMediaId = SkipStore.ResolveMediaId(fullPublicUrl)
                                 ?? SkipStore.ResolveMediaId(reqPath)
                                 ?? SkipStore.ResolveMediaId(e.decryptLink.uri);

        EpisodeSkipRecord? rec = SkipStore.GetRecord(epKey);
        bool needAudioVerification = conf.cutOnlyAudioVerified && conf.useAudioFingerprint &&
                                     rec != null && !rec.disabled && rec.status != "manual" &&
                                     !string.IsNullOrEmpty(currentMediaId) &&
                                     !SkipStore.HasAudioVerifiedForMedia(rec, currentMediaId);

        if (rec == null || rec.status == "pending" || needAudioVerification)
        {
            var analyzeSrc = src;
            if (!string.IsNullOrEmpty(currentMediaId) &&
                !string.Equals(SkipStore.ResolveMediaId(src.streamUrl), currentMediaId, StringComparison.OrdinalIgnoreCase))
            {
                analyzeSrc = new EpisodeSourceRef
                {
                    key = src.key,
                    showKey = src.showKey,
                    title = src.title,
                    plugin = src.plugin,
                    voice = src.voice,
                    season = src.season,
                    episode = src.episode,
                    tmdbId = src.tmdbId,
                    imdbId = src.imdbId,
                    isAnime = src.isAnime,
                    method = "play",
                    streamUrl = fullPublicUrl,
                    callUrl = src.callUrl,
                    cookieHeader = src.cookieHeader,
                    clientUid = src.clientUid,
                    hostBase = src.hostBase
                };
            }

            if (conf.waitOnFirstPlay)
                rec = await IntroAnalyzerService.WaitForRecordAsync(analyzeSrc, conf.waitTimeoutSeconds, e.httpContext.RequestAborted).ConfigureAwait(false);
            else
                IntroAnalyzerService.EnqueueBackground(analyzeSrc);
        }

        IntroAnalyzerService.EnqueueUpcoming(src, conf);

        if (rec == null || rec.disabled || rec.intervals.Count == 0)
            return true;

        if (isHls)
            return await TryServeSplicedHlsAsync(e, src, rec, currentMediaId, conf).ConfigureAwait(false);

        if (isMp4)
            return await TryServeCutMp4Async(e, rec, currentMediaId, conf).ConfigureAwait(false);

        return true;
    }

    static async Task<bool> TryServeSplicedHlsAsync(
        EventProxyApiOverride e,
        EpisodeSourceRef src,
        EpisodeSkipRecord rec,
        string? currentMediaId,
        IntroSkipConf conf)
    {
        var ct = e.httpContext.RequestAborted;
        var candidateUris = SplitOrLinks(e.decryptLink.uri);
        if (candidateUris.Count == 0)
            return true;

        var client = FriendlyHttp.MessageClient(
            "proxy",
            e.proxyHandler,
            out bool disposeClient,
            findNoRedirectClient: false);

        try
        {
            Uri currentUri = new Uri(candidateUris[0]);
            string? playlistText = null;
            string? upstreamContentType = null;

            foreach (var cand in candidateUris)
            {
                if (!Uri.TryCreate(cand, UriKind.Absolute, out currentUri!))
                    continue;

                bool gotPlaylist = false;
                for (int hop = 0; hop < 5; hop++)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
                    ApplyDecryptHeaders(req, e.decryptLink.headers);

                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(25));

                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

                    if ((int)resp.StatusCode is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
                    {
                        var loc = resp.Headers.Location;
                        currentUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                        continue;
                    }

                    if (!resp.IsSuccessStatusCode)
                        break;

                    upstreamContentType = resp.Content?.Headers?.ContentType?.MediaType;
                    if (upstreamContentType != null &&
                        (upstreamContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
                         upstreamContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
                         upstreamContentType.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase)))
                        return true;

                    playlistText = await resp.Content!.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    gotPlaylist = !string.IsNullOrEmpty(playlistText) && playlistText.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase);
                    break;
                }

                if (gotPlaylist)
                    break;
            }

            if (string.IsNullOrEmpty(playlistText) || !playlistText.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                return true;

            string hostBase = CoreInit.Host(e.httpContext);
            string proxyPrefix = hostBase + "/proxy/";
            string style = SkipBumperService.NormalizeStyle(conf.transitionStyle);
            string variantTag = SkipStore.BuildMediaId(currentUri.AbsoluteUri);

            Func<string, double, double, IReadOnlyList<string>, string?, string?, string?>? bumperFactory = style switch
            {
                "card" => (cutType, _, _, _, _, _) =>
                {
                    string normType = SkipBumperService.NormalizeType(cutType);
                    _ = SkipBumperService.GetOrBuildCardBumperAsync(normType, conf, CancellationToken.None);
                    return $"{hostBase}/introskip/bumper/card/{normType}.ts";
                },
                "blur" => (cutType, cutStart, cutEnd, sampleUris, keyLine, initSegUri) =>
                {
                    string normType = SkipBumperService.NormalizeType(cutType);
                    string id = SkipBumperService.RegisterBlurSource(src.key, normType, cutStart, cutEnd, sampleUris, keyLine, conf, initSegUri, variantTag);
                    _ = SkipBumperService.GetOrBuildCardBumperAsync(normType, conf, CancellationToken.None);
                    return $"{hostBase}/introskip/bumper/blur/{normType}.ts?id={id}";
                },
                _ => null
            };

            Func<string, IReadOnlyList<string>, (string url, bool dropNext)> resumeFactory = (initSegUri, lookaheadUris) =>
            {
                string rid = SkipBumperService.RegisterResumeSource(src.key, variantTag, initSegUri, lookaheadUris);
                return ($"{hostBase}/introskip/resume/{rid}.ts", lookaheadUris.Count >= 2);
            };

            bool isMaster = playlistText.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase);
            IReadOnlyList<SkipInterval> cutIntervals;
            if (isMaster)
            {
                cutIntervals = rec.intervals;
            }
            else
            {
                double playlistDur = HlsSplicerService.ComputePlaylistDuration(playlistText);
                cutIntervals = SkipStore.SelectCuttableIntervals(rec, currentMediaId, playlistDur, conf);
                if (cutIntervals.Count == 0)
                    return true;
            }

            var splice = HlsSplicerService.SpliceAndRewrite(
                playlistText,
                currentUri,
                cutIntervals,
                conf,
                e.decryptLink,
                proxyPrefix,
                src.key,
                bumperFactory,
                currentMediaId,
                resumeFactory);

            if (!splice.IsMasterPlaylist && splice.DroppedSegments == 0)
                return true;

            byte[] bytes = Encoding.UTF8.GetBytes(splice.PlaylistText);
            e.httpContext.Response.StatusCode = StatusCodes.Status200OK;
            e.httpContext.Response.ContentType = upstreamContentType != null && upstreamContentType.StartsWith("application/x-mpegurl", StringComparison.OrdinalIgnoreCase)
                ? "application/x-mpegurl"
                : "application/vnd.apple.mpegurl";
            e.httpContext.Response.ContentLength = bytes.Length;
            e.httpContext.Response.Headers["PX-IntroSkip"] = splice.IsMasterPlaylist
                ? "MASTER-TRACKED"
                : $"CUT-HLS dropped={splice.DroppedSegments}/{splice.TotalSegments} saved={splice.CutSeconds:0.#}s style={style} bumpers={splice.InsertedBumpers}";

            await e.httpContext.Response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
            return false;
        }
        catch
        {
            return true;
        }
        finally
        {
            if (disposeClient)
                client.Dispose();
        }
    }

    static async Task<bool> TryServeCutMp4Async(EventProxyApiOverride e, EpisodeSkipRecord rec, string? currentMediaId, IntroSkipConf conf)
    {
        string localProxyUrl = $"http://{CoreInit.conf.listen.localhost}:{CoreInit.conf.listen.port}{e.httpContext.Request.Path.Value}";
        var candidateIntervals = SkipStore.SelectCuttableIntervals(rec, currentMediaId, 0, conf);
        if (candidateIntervals.Count == 0)
            return true;

        double actualDuration = rec.durationSeconds;
        if (conf.cutOnlyAudioVerified && candidateIntervals.Any(iv => iv.mediaDuration > 0))
        {
            double probed = await AudioFingerprintService.ProbeDurationAsync(localProxyUrl, conf, e.httpContext.RequestAborted).ConfigureAwait(false);
            if (probed > 0)
                actualDuration = probed;
        }

        var cutIntervals = SkipStore.SelectCuttableIntervals(rec, currentMediaId, actualDuration, conf);
        if (cutIntervals.Count == 0)
            return true;

        string? cutPath = await Mp4CutterService.GetOrBuildCutMp4Async(
            localProxyUrl,
            cutIntervals,
            actualDuration,
            conf,
            e.httpContext.RequestAborted,
            extraHeaders: "X-IntroSkip-Bypass: 1\r\n").ConfigureAwait(false);

        if (string.IsNullOrEmpty(cutPath) || !System.IO.File.Exists(cutPath))
            return true;

        await Mp4CutterService.ServeFileWithRangeAsync(
            e.httpContext,
            cutPath,
            $"CUT-MP4 intervals={cutIntervals.Count}",
            e.httpContext.RequestAborted).ConfigureAwait(false);
        return false;
    }

    static void BindEpisodeUrls(string? primaryUrl, Dictionary<string, string>? quality, string epKey, string? clientUid = null)
    {
        string? primaryMediaId = !string.IsNullOrWhiteSpace(primaryUrl) ? SkipStore.BuildMediaId(primaryUrl) : null;
        if (!string.IsNullOrWhiteSpace(primaryUrl))
            BindProxyAndPlain(primaryUrl, epKey, clientUid, primaryMediaId);

        if (quality != null)
        {
            foreach (var qUrl in quality.Values)
            {
                if (!string.IsNullOrWhiteSpace(qUrl))
                    BindProxyAndPlain(qUrl, epKey, clientUid, primaryMediaId);
            }
        }
    }

    static void BindProxyAndPlain(string url, string epKey, string? clientUid = null, string? mediaId = null)
    {
        SkipStore.BindUrl(url, epKey, clientUid);
        if (!string.IsNullOrEmpty(mediaId))
            SkipStore.BindMediaId(url, mediaId);

        int proxyIdx = url.IndexOf("/proxy/", StringComparison.OrdinalIgnoreCase);
        if (proxyIdx >= 0)
        {
            string relPath = url[proxyIdx..];
            SkipStore.BindUrl(relPath, epKey, clientUid);
            if (!string.IsNullOrEmpty(mediaId))
                SkipStore.BindMediaId(relPath, mediaId);

            string token = relPath.Length > 7 ? relPath[7..] : "";
            var dec = ProxyLink.Decrypt(token.AsSpan(), null);
            if (!string.IsNullOrWhiteSpace(dec?.uri))
            {
                SkipStore.BindUrl(dec.uri, epKey, clientUid);
                if (!string.IsNullOrEmpty(mediaId))
                    SkipStore.BindMediaId(dec.uri, mediaId);
                foreach (var alt in SplitOrLinks(dec.uri))
                {
                    SkipStore.BindUrl(alt, epKey, clientUid);
                    if (!string.IsNullOrEmpty(mediaId))
                        SkipStore.BindMediaId(alt, mediaId);
                }
            }
        }
    }

    static bool IsProxiedUrl(string? url)
        => !string.IsNullOrWhiteSpace(url) && url.Contains("/proxy/", StringComparison.OrdinalIgnoreCase);

    static EpisodeDto CloneEpisodeWithSegments(EpisodeDto ep, Dictionary<string, IReadOnlyList<SegmentDto>>? segments)
        => new(
            ep.method, ep.url, ep.stream, ep.headers, ep.quality, ep.subtitles,
            ep.subtitles_call, ep.s, ep.e, ep.details, ep.name, ep.title,
            ep.hls_manifest_timeout, ep.vast, segments);

    static VideoDto CloneVideoWithSegments(VideoDto v, Dictionary<string, IReadOnlyList<SegmentDto>>? segments)
        => new(
            v.title, v.method, v.url, v.headers, v.quality, v.subtitles,
            v.subtitles_call, v.hls_manifest_timeout, v.vast, segments);

    static Dictionary<string, IReadOnlyList<SegmentDto>> StripSkipSegments(Dictionary<string, IReadOnlyList<SegmentDto>>? existing)
        => new()
        {
            ["ad"] = existing != null && existing.TryGetValue("ad", out var ads) && ads != null ? ads : new List<SegmentDto>(),
            ["skip"] = new List<SegmentDto>(),
            ["cut"] = new List<SegmentDto>()
        };

    static void IngestProviderSegments(EpisodeSourceRef src, Dictionary<string, IReadOnlyList<SegmentDto>>? segments)
    {
        if (segments == null || !segments.TryGetValue("skip", out var skips) || skips == null || skips.Count == 0)
            return;

        var rec = SkipStore.GetRecord(src.key);
        if (rec != null && rec.status == "manual")
            return;

        rec ??= new EpisodeSkipRecord
        {
            key = src.key,
            showKey = src.showKey,
            title = src.title,
            plugin = src.plugin,
            voice = src.voice,
            season = src.season,
            episode = src.episode,
            tmdbId = src.tmdbId,
            imdbId = src.imdbId
        };

        bool changed = false;
        foreach (var seg in skips)
        {
            if (seg.end <= seg.start + 5)
                continue;
            bool overlaps = rec.intervals.Any(iv => Math.Min(iv.end, seg.end) - Math.Max(iv.start, seg.start) > 10);
            if (overlaps)
                continue;

            string type = seg.start >= 600 ? "ed" : "op";
            rec.intervals.Add(new SkipInterval
            {
                type = type,
                start = seg.start,
                end = seg.end,
                source = "provider",
                confidence = 0.9
            });
            changed = true;
        }

        if (changed)
        {
            rec.intervals = rec.intervals.OrderBy(i => i.start).ToList();
            rec.status = "ready";
            SkipStore.UpsertRecord(rec);
        }
    }

    public static List<SegmentDto> BuildClientSkipSegments(
        List<SkipInterval> intervals,
        string? currentMediaId,
        double recordDurationSeconds,
        IntroSkipConf conf,
        IReadOnlyList<SegmentDto>? existing = null)
    {
        var skips = new List<SegmentDto>();
        if (existing != null)
            skips.AddRange(existing);

        bool hasMatchedAudio = !string.IsNullOrWhiteSpace(currentMediaId) &&
            intervals.Any(iv =>
                string.Equals(iv.source, "audio", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(iv.mediaId, currentMediaId, StringComparison.OrdinalIgnoreCase));

        foreach (var iv in intervals)
        {
            if (hasMatchedAudio &&
                string.Equals(iv.source, "audio", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(iv.mediaId, currentMediaId, StringComparison.OrdinalIgnoreCase))
                continue;

            if (string.Equals(iv.source, "aniskip", StringComparison.OrdinalIgnoreCase))
            {
                double span = iv.end - iv.start;
                if (iv.type == "op" && ((iv.start <= 2.0 && span > 110.0) || span > 130.0))
                    continue;
                if (recordDurationSeconds > 0 && iv.mediaDuration > 0 &&
                    Math.Abs(recordDurationSeconds - iv.mediaDuration) > 12.0)
                    continue;
            }

            string t = (iv.type ?? "").ToLowerInvariant();
            bool enabled = t switch
            {
                "op" => conf.skipOpening,
                "ed" => conf.skipEnding,
                "recap" => conf.skipRecap,
                _ => false
            };
            if (!enabled)
                continue;

            int s = (int)Math.Round(iv.start);
            int en = (int)Math.Round(iv.end);
            if (en > s && !skips.Any(k => Math.Abs(k.start - s) <= 3 && Math.Abs(k.end - en) <= 3))
                skips.Add(new SegmentDto(s, en));
        }

        return skips.OrderBy(x => x.start).ToList();
    }

    static Dictionary<string, IReadOnlyList<SegmentDto>>? MergeSkipSegments(
        Dictionary<string, IReadOnlyList<SegmentDto>>? existing,
        List<SkipInterval> intervals,
        string? currentMediaId,
        double recordDurationSeconds,
        IntroSkipConf conf)
    {
        IReadOnlyList<SegmentDto>? exSkips = null;
        existing?.TryGetValue("skip", out exSkips);
        var skips = BuildClientSkipSegments(intervals, currentMediaId, recordDurationSeconds, conf, exSkips);

        if (skips.Count == 0)
            return existing;

        var result = new Dictionary<string, IReadOnlyList<SegmentDto>>
        {
            ["ad"] = existing != null && existing.TryGetValue("ad", out var ads) && ads != null ? ads : new List<SegmentDto>(),
            ["skip"] = skips
        };
        return result;
    }

    static List<string> SplitOrLinks(string? uri)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(uri))
            return list;
        foreach (var part in uri.Split(" or ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!string.IsNullOrWhiteSpace(part))
                list.Add(part);
        }
        return list;
    }

    static void ApplyDecryptHeaders(HttpRequestMessage req, IReadOnlyList<HeadersModel>? headers)
    {
        if (headers == null)
            return;
        foreach (var h in headers)
        {
            if (!string.IsNullOrWhiteSpace(h.name) && h.val != null)
                req.Headers.TryAddWithoutValidation(h.name, h.val);
        }
    }

    static string ExtractPluginFromPath(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[0].Equals("lite", StringComparison.OrdinalIgnoreCase))
            return parts[1];
        return parts.FirstOrDefault() ?? "";
    }

    static int ParseInt(string? val, int fallback)
        => int.TryParse(val, out int n) ? n : fallback;
}
