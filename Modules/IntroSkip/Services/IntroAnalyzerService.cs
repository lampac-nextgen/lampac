using IntroSkip.Models;
using Newtonsoft.Json.Linq;
using Shared;
using Shared.Models.Proxy;
using Shared.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace IntroSkip.Services;

public static class IntroAnalyzerService
{
    static readonly ConcurrentDictionary<string, Task<EpisodeSkipRecord?>> RunningTasks = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, JobInfo> ActiveJobs = new(StringComparer.OrdinalIgnoreCase);
    static readonly HttpClient LocalClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    })
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    static SemaphoreSlim _gate = new(2, 2);
    static int _configuredLimit = 2;

    public static void Reconfigure(IntroSkipConf conf)
    {
        int limit = Math.Clamp(conf.maxConcurrentJobs, 1, 8);
        if (limit != _configuredLimit)
        {
            _configuredLimit = limit;
            _gate = new SemaphoreSlim(limit, limit);
        }
    }

    public static IReadOnlyList<JobInfo> GetActiveJobs()
        => ActiveJobs.Values.OrderByDescending(j => j.startedAtUtc).ToList();

    public static bool IsJobActive(string? key)
        => !string.IsNullOrWhiteSpace(key) && ActiveJobs.ContainsKey(key);

    static bool NeedsAnalysis(EpisodeSkipRecord? existing, EpisodeSourceRef src, IntroSkipConf conf)
    {
        if (existing == null || existing.status is not ("ready" or "manual"))
            return true;

        if (existing.status == "manual")
            return false;

        if (conf.useAudioFingerprint && conf.preferAudioOverAniSkip)
        {
            string? mediaId = SkipStore.ResolveMediaId(src.streamUrl);
            if (string.IsNullOrEmpty(mediaId))
            {
                if (!existing.intervals.Any(i => string.Equals(i.source, "audio", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            else if (!SkipStore.HasAudioVerifiedForMedia(existing, mediaId))
            {
                return true;
            }
        }

        if (conf.ShouldCutStream && conf.cutOnlyAudioVerified && conf.useAudioFingerprint)
        {
            string? mediaId = SkipStore.ResolveMediaId(src.streamUrl);
            if (string.IsNullOrEmpty(mediaId) || !SkipStore.HasAudioVerifiedForMedia(existing, mediaId))
                return true;
        }

        return false;
    }

    public static void EnqueueBackground(EpisodeSourceRef src, bool force = false)
    {
        if (src == null || string.IsNullOrWhiteSpace(src.key))
            return;

        if (!force)
        {
            var existing = SkipStore.GetRecord(src.key);
            if (!NeedsAnalysis(existing, src, ModInit.conf))
            {
                SkipBumperService.EnqueuePrewarm(src, existing, ModInit.conf);
                return;
            }
        }

        _ = EnsureAnalyzedAsync(src, force, CancellationToken.None);
    }

    public static void EnqueueUpcoming(EpisodeSourceRef current, IntroSkipConf conf)
    {
        int count = Math.Clamp(conf.preAnalyzeNextEpisodes, 0, 5);
        if (count <= 0)
            return;

        var eps = SkipStore.GetSeasonEpisodes(current.showKey, current.plugin, current.voice, current.season);
        foreach (var ep in eps.Where(x => x.episode > current.episode).Take(count))
            EnqueueBackground(ep);
    }

    public static Task<EpisodeSkipRecord?> EnsureAnalyzedAsync(EpisodeSourceRef src, bool force, CancellationToken ct)
    {
        if (!force)
        {
            var existing = SkipStore.GetRecord(src.key);
            if (!NeedsAnalysis(existing, src, ModInit.conf))
                return Task.FromResult<EpisodeSkipRecord?>(existing);
        }

        return RunningTasks.GetOrAdd(src.key, _ => AnalyzeCoreAsync(src, force));
    }

    public static async Task<EpisodeSkipRecord?> WaitForRecordAsync(EpisodeSourceRef src, int timeoutSeconds, CancellationToken ct)
    {
        var existing = SkipStore.GetRecord(src.key);
        if (!NeedsAnalysis(existing, src, ModInit.conf))
            return existing;

        var task = EnsureAnalyzedAsync(src, false, ct);
        if (timeoutSeconds <= 0)
            return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            var completed = await Task.WhenAny(task, Task.Delay(Timeout.Infinite, cts.Token)).ConfigureAwait(false);
            if (completed == task)
                return await task.ConfigureAwait(false);
        }
        catch { }

        return SkipStore.GetRecord(src.key);
    }

    static async Task<EpisodeSkipRecord?> AnalyzeCoreAsync(EpisodeSourceRef src, bool force)
    {
        var conf = ModInit.conf;
        var job = new JobInfo
        {
            key = src.key,
            title = src.title,
            season = src.season,
            episode = src.episode,
            state = "queued",
            startedAtUtc = DateTime.UtcNow
        };
        ActiveJobs[src.key] = job;

        var rec = SkipStore.GetRecord(src.key) ?? new EpisodeSkipRecord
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

        if (!force && rec.status == "manual")
        {
            ActiveJobs.TryRemove(src.key, out _);
            RunningTasks.TryRemove(src.key, out _);
            return rec;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(300));
            var intervals = force ? new List<SkipInterval>() : new List<SkipInterval>(rec.intervals);

            string? curMediaId = SkipStore.ResolveMediaId(src.streamUrl);
            bool needVerifiedCutAudio = conf.ShouldCutStream && conf.cutOnlyAudioVerified &&
                (string.IsNullOrEmpty(curMediaId) || !SkipStore.HasAudioVerifiedForMedia(rec, curMediaId));

            bool preferAudio = conf.preferAudioOverAniSkip || (conf.ShouldCutStream && conf.cutOnlyAudioVerified);
            bool runAudioFirst = conf.useAudioFingerprint && (preferAudio || rec.durationSeconds <= 0);

            async Task RunAudioAsync()
            {
                var neighbor = SkipStore.FindNeighbor(src);
                if (neighbor != null)
                {
                    job.state = "audio";
                    job.detail = $"E{src.episode} vs E{neighbor.episode}";
                    var audioResult = await AnalyzePairByAudioAsync(src, neighbor, conf, cts.Token).ConfigureAwait(false);

                    if (audioResult.durationA > 0)
                        rec.durationSeconds = audioResult.durationA;

                    MergeIntervals(intervals, audioResult.intervalsA, preferAudio);

                    if (audioResult.intervalsB.Count > 0)
                        SaveNeighborAudioResult(neighbor, audioResult.intervalsB, audioResult.durationB, audioResult.mediaIdB, conf);

                    bool gotFullMatch = (!conf.skipOpening || intervals.Any(i => i.type == "op" && i.source == "audio")) &&
                                        (!conf.skipEnding || intervals.Any(i => i.type == "ed" && i.source == "audio"));
                    if (!gotFullMatch)
                    {
                        var altNeighbor = SkipStore.GetSeasonEpisodes(src.showKey, src.plugin, src.voice, src.season)
                            .Where(x => x.episode != src.episode && x.episode != neighbor.episode)
                            .OrderBy(x => Math.Abs(x.episode - src.episode))
                            .FirstOrDefault();
                        if (altNeighbor != null)
                        {
                            job.detail = $"E{src.episode} vs E{altNeighbor.episode}";
                            var altResult = await AnalyzePairByAudioAsync(src, altNeighbor, conf, cts.Token).ConfigureAwait(false);
                            if (altResult.durationA > 0)
                                rec.durationSeconds = altResult.durationA;
                            MergeIntervals(intervals, altResult.intervalsA, preferAudio);
                            if (altResult.intervalsB.Count > 0)
                                SaveNeighborAudioResult(altNeighbor, altResult.intervalsB, altResult.durationB, altResult.mediaIdB, conf);
                        }
                    }

                    if (audioResult.ranAudioA && !string.IsNullOrEmpty(audioResult.mediaIdA))
                        rec.audioVerifiedMediaId = audioResult.mediaIdA;
                }
            }

            if (runAudioFirst)
                await RunAudioAsync().ConfigureAwait(false);

            bool hasAniSkip = intervals.Any(i => string.Equals(i.source, "aniskip", StringComparison.OrdinalIgnoreCase));
            bool missingOpOrEd = (conf.skipOpening && !intervals.Any(i => i.type == "op")) ||
                                 (conf.skipEnding && !intervals.Any(i => i.type == "ed"));
            if (conf.useAniSkip && !hasAniSkip && (!runAudioFirst || missingOpOrEd || conf.skipRecap) &&
                (src.isAnime || !string.IsNullOrWhiteSpace(src.tmdbId) || !string.IsNullOrWhiteSpace(src.imdbId)))
            {
                job.state = "aniskip";
                int? malId = rec.malId ?? await AniSkipService.ResolveMalIdAsync(src.showKey, src.tmdbId, src.imdbId, cts.Token).ConfigureAwait(false);
                if (malId.HasValue)
                {
                    rec.malId = malId;
                    var ani = await AniSkipService.FetchSkipTimesAsync(malId.Value, src.episode, rec.durationSeconds, cts.Token).ConfigureAwait(false);
                    foreach (var iv in ani)
                    {
                        if (intervals.Any(x => x.type.Equals(iv.type, StringComparison.OrdinalIgnoreCase)))
                            continue;
                        if (intervals.Any(x => Math.Min(x.end, iv.end) - Math.Max(x.start, iv.start) > 5.0))
                            continue;
                        intervals.Add(iv);
                    }
                }
            }

            bool needAudio = !runAudioFirst && conf.useAudioFingerprint &&
                             (intervals.Count == 0 ||
                              preferAudio ||
                              needVerifiedCutAudio ||
                              (conf.skipOpening && !intervals.Any(i => i.type == "op")) ||
                              (conf.skipEnding && !intervals.Any(i => i.type == "ed")));

            if (needAudio)
                await RunAudioAsync().ConfigureAwait(false);

            if (rec.durationSeconds > 0)
            {
                intervals.RemoveAll(iv =>
                    string.Equals(iv.source, "aniskip", StringComparison.OrdinalIgnoreCase) &&
                    iv.mediaDuration > 0 &&
                    Math.Abs(iv.mediaDuration - rec.durationSeconds) > 12.0);
            }

            rec.intervals = intervals.OrderBy(i => i.start).ToList();
            rec.status = intervals.Count > 0 ? "ready" : "none";
            rec.error = null;
            SkipStore.UpsertRecord(rec);
            if (rec.status == "ready")
                SkipBumperService.EnqueuePrewarm(src, rec, conf);
            return rec;
        }
        catch (Exception ex)
        {
            rec.status = "error";
            rec.error = ex.Message;
            SkipStore.UpsertRecord(rec);
            return rec;
        }
        finally
        {
            _gate.Release();
            ActiveJobs.TryRemove(src.key, out _);
            RunningTasks.TryRemove(src.key, out _);
        }
    }

    static void MergeIntervals(List<SkipInterval> target, List<SkipInterval> audioIntervals, bool preferAudio)
    {
        foreach (var a in audioIntervals)
        {
            int sameMediaIdx = target.FindIndex(x =>
                x.type.Equals(a.type, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.source, "audio", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.mediaId, a.mediaId, StringComparison.OrdinalIgnoreCase));

            if (sameMediaIdx >= 0)
            {
                target[sameMediaIdx] = a;
                continue;
            }

            int nonAudioIdx = target.FindIndex(x =>
                x.type.Equals(a.type, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(x.source, "audio", StringComparison.OrdinalIgnoreCase));

            if (nonAudioIdx >= 0)
            {
                if (preferAudio)
                    target[nonAudioIdx] = a;
                else
                    target.Add(a);
                continue;
            }

            target.Add(a);
        }
    }

    static void SaveNeighborAudioResult(
        EpisodeSourceRef neighbor,
        List<SkipInterval> audioB,
        double durationB,
        string? mediaIdB,
        IntroSkipConf conf)
    {
        if (audioB.Count == 0)
            return;

        var nRec = SkipStore.GetRecord(neighbor.key);
        if (nRec != null && nRec.status == "manual")
            return;

        nRec ??= new EpisodeSkipRecord
        {
            key = neighbor.key,
            showKey = neighbor.showKey,
            title = neighbor.title,
            plugin = neighbor.plugin,
            voice = neighbor.voice,
            season = neighbor.season,
            episode = neighbor.episode,
            tmdbId = neighbor.tmdbId,
            imdbId = neighbor.imdbId
        };

        if (durationB > 0)
            nRec.durationSeconds = durationB;

        if (!string.IsNullOrEmpty(mediaIdB))
            nRec.audioVerifiedMediaId = mediaIdB;

        bool preferAudio = conf.preferAudioOverAniSkip || (conf.ShouldCutStream && conf.cutOnlyAudioVerified);
        MergeIntervals(nRec.intervals, audioB, preferAudio);
        nRec.intervals = nRec.intervals.OrderBy(i => i.start).ToList();
        nRec.status = nRec.intervals.Count > 0 ? "ready" : nRec.status;
        SkipStore.UpsertRecord(nRec);
        if (nRec.status == "ready")
            SkipBumperService.EnqueuePrewarm(neighbor, nRec, conf);
    }

    static async Task<(List<SkipInterval> intervalsA, List<SkipInterval> intervalsB, double durationA, double durationB, string? mediaIdA, string? mediaIdB, bool ranAudioA, bool ranAudioB)> AnalyzePairByAudioAsync(
        EpisodeSourceRef epA,
        EpisodeSourceRef epB,
        IntroSkipConf conf,
        CancellationToken ct)
    {
        var resA = new List<SkipInterval>();
        var resB = new List<SkipInterval>();

        string? urlA = await ResolvePlayableUrlAsync(epA, ct).ConfigureAwait(false);
        string? urlB = await ResolvePlayableUrlAsync(epB, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(urlA) || string.IsNullOrEmpty(urlB))
            return (resA, resB, 0, 0, null, null, false, false);

        string? mediaIdA = SkipStore.ResolveMediaId(urlA);
        string? mediaIdB = SkipStore.ResolveMediaId(urlB);

        var prepA = await PrepareMediaInputAsync(urlA, ct).ConfigureAwait(false);
        var prepB = await PrepareMediaInputAsync(urlB, ct).ConfigureAwait(false);

        double durA = prepA.totalDuration;
        double durB = prepB.totalDuration;
        bool ranAudioA = false;
        bool ranAudioB = false;

        if (conf.skipOpening && conf.openingScanSeconds >= conf.minMatchSeconds)
        {
            var fpATask = ExtractSegmentFingerprintAsync(prepA, fromEnd: false, conf.openingScanSeconds, conf, ct);
            var fpBTask = ExtractSegmentFingerprintAsync(prepB, fromEnd: false, conf.openingScanSeconds, conf, ct);
            await Task.WhenAll(fpATask, fpBTask).ConfigureAwait(false);

            var (fpA, offA, dA) = await fpATask.ConfigureAwait(false);
            var (fpB, offB, dB) = await fpBTask.ConfigureAwait(false);
            if (dA > 0) durA = dA;
            if (dB > 0) durB = dB;
            if (fpA != null) ranAudioA = true;
            if (fpB != null) ranAudioB = true;

            if (fpA != null && fpB != null)
            {
                var match = AudioFingerprintService.FindBestMatch(
                    fpA, fpB, conf.minMatchSeconds, conf.maxMatchSeconds, conf.fingerprintSimilarityThreshold);
                if (match != null)
                {
                    match = await ExtendOpeningAsync(prepA, prepB, match, conf, ct).ConfigureAwait(false);
                    resA.Add(new SkipInterval
                    {
                        type = "op",
                        start = Math.Round(offA + match.StartA, 2),
                        end = Math.Round(offA + match.EndA, 2),
                        source = "audio",
                        confidence = match.Confidence,
                        mediaId = mediaIdA,
                        mediaDuration = Math.Round(durA, 2)
                    });
                    resB.Add(new SkipInterval
                    {
                        type = "op",
                        start = Math.Round(offB + match.StartB, 2),
                        end = Math.Round(offB + match.EndB, 2),
                        source = "audio",
                        confidence = match.Confidence,
                        mediaId = mediaIdB,
                        mediaDuration = Math.Round(durB, 2)
                    });
                }
            }
        }

        if (conf.skipEnding && conf.endingScanSeconds >= conf.minMatchSeconds)
        {
            var fpATask = ExtractSegmentFingerprintAsync(prepA, fromEnd: true, conf.endingScanSeconds, conf, ct);
            var fpBTask = ExtractSegmentFingerprintAsync(prepB, fromEnd: true, conf.endingScanSeconds, conf, ct);
            await Task.WhenAll(fpATask, fpBTask).ConfigureAwait(false);

            var (fpA, offA, dA) = await fpATask.ConfigureAwait(false);
            var (fpB, offB, dB) = await fpBTask.ConfigureAwait(false);
            if (dA > 0) durA = dA;
            if (dB > 0) durB = dB;
            if (fpA != null) ranAudioA = true;
            if (fpB != null) ranAudioB = true;

            if (fpA != null && fpB != null)
            {
                var match = AudioFingerprintService.FindBestMatch(
                    fpA, fpB, conf.minMatchSeconds, conf.maxMatchSeconds, conf.fingerprintSimilarityThreshold);
                if (match != null)
                {
                    double startA = offA + match.StartA;
                    double endA = offA + match.EndA;
                    double startB = offB + match.StartB;
                    double endB = offB + match.EndB;

                    if (startA > 0 && endA > startA)
                    {
                        resA.Add(new SkipInterval
                        {
                            type = "ed",
                            start = Math.Round(startA, 2),
                            end = Math.Round(endA, 2),
                            source = "audio",
                            confidence = match.Confidence,
                            mediaId = mediaIdA,
                            mediaDuration = Math.Round(durA, 2)
                        });
                    }
                    if (startB > 0 && endB > startB)
                    {
                        resB.Add(new SkipInterval
                        {
                            type = "ed",
                            start = Math.Round(startB, 2),
                            end = Math.Round(endB, 2),
                            source = "audio",
                            confidence = match.Confidence,
                            mediaId = mediaIdB,
                            mediaDuration = Math.Round(durB, 2)
                        });
                    }
                }
            }
        }

        if (durA > 0)
        {
            double roundedA = Math.Round(durA, 2);
            foreach (var iv in resA)
                iv.mediaDuration = roundedA;
        }
        if (durB > 0)
        {
            double roundedB = Math.Round(durB, 2);
            foreach (var iv in resB)
                iv.mediaDuration = roundedB;
        }

        return (resA, resB, durA, durB, mediaIdA, mediaIdB, ranAudioA, ranAudioB);
    }

    static async Task<FingerprintMatch> ExtendOpeningAsync(
        PreparedMedia mediaA,
        PreparedMedia mediaB,
        FingerprintMatch match,
        IntroSkipConf conf,
        CancellationToken ct)
    {
        var framesATask = ExtractSegmentFramesAsync(mediaA, match.EndA + 30, conf, ct);
        var framesBTask = ExtractSegmentFramesAsync(mediaB, match.EndB + 30, conf, ct);
        await Task.WhenAll(framesATask, framesBTask).ConfigureAwait(false);

        byte[]? framesA = await framesATask.ConfigureAwait(false);
        byte[]? framesB = await framesBTask.ConfigureAwait(false);
        return framesA != null && framesB != null
            ? VisualBoundaryService.Extend(framesA, framesB, match)
            : match;
    }

    static async Task<byte[]?> ExtractSegmentFramesAsync(PreparedMedia media, double seconds, IntroSkipConf conf, CancellationToken ct)
    {
        if (!media.IsHls || string.IsNullOrEmpty(media.RawPlaylist) || media.PlaylistBaseUri == null)
            return await VisualBoundaryService.ExtractFramesAsync(media.Url, seconds, conf, ct).ConfigureAwait(false);

        var (tmpPath, _, _) = HlsSplicerService.BuildLocalSlicePlaylist(
            media.RawPlaylist, media.PlaylistBaseUri, false, seconds, media.DecryptLink, null);
        if (string.IsNullOrEmpty(tmpPath))
            return null;

        try
        {
            return await VisualBoundaryService.ExtractFramesAsync(tmpPath, seconds, conf, ct).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(tmpPath); } catch { }
        }
    }

    record PreparedMedia(string Url, bool IsHls, string? RawPlaylist, Uri? PlaylistBaseUri, ProxyLinkModel? DecryptLink, double totalDuration);

    static async Task<PreparedMedia> PrepareMediaInputAsync(string streamUrl, CancellationToken ct)
    {
        string localUrl = ToLoopbackUrl(streamUrl);
        bool looksMp4 = localUrl.Contains(".mp4", StringComparison.OrdinalIgnoreCase) ||
                        localUrl.Contains(".mkv", StringComparison.OrdinalIgnoreCase);
        bool looksHlsOrProxy = !looksMp4 &&
                               (localUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                                localUrl.Contains("/proxy/", StringComparison.OrdinalIgnoreCase));

        if (looksHlsOrProxy)
        {
            var fetched = await FetchHlsTextAsync(localUrl, ct).ConfigureAwait(false);
            if (fetched != null)
            {
                string text = fetched.Value.text;
                Uri finalUri = fetched.Value.finalUri;

                if (text.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
                {
                    string? variant = HlsSplicerService.PickFirstVariantUrl(text, finalUri);
                    if (!string.IsNullOrEmpty(variant))
                    {
                        var vFetched = await FetchHlsTextAsync(ToLoopbackUrl(variant), ct).ConfigureAwait(false);
                        if (vFetched != null)
                        {
                            text = vFetched.Value.text;
                            finalUri = vFetched.Value.finalUri;
                        }
                    }
                }

                double totalDur = HlsSplicerService.ComputePlaylistDuration(text);
                return new PreparedMedia(localUrl, true, text, finalUri, null, totalDur);
            }
        }

        return new PreparedMedia(localUrl, false, null, null, null, 0);
    }

    static async Task<(AudioFingerprintData? fp, double offsetSeconds, double totalDuration)> ExtractSegmentFingerprintAsync(
        PreparedMedia media,
        bool fromEnd,
        double scanSeconds,
        IntroSkipConf conf,
        CancellationToken ct)
    {
        if (media.IsHls && !string.IsNullOrEmpty(media.RawPlaylist) && media.PlaylistBaseUri != null)
        {
            var (tmpPath, sliceOffset, totalDur) = HlsSplicerService.BuildLocalSlicePlaylist(
                media.RawPlaylist, media.PlaylistBaseUri, fromEnd, scanSeconds, media.DecryptLink, null);

            if (string.IsNullOrEmpty(tmpPath))
                return (null, 0, totalDur);

            try
            {
                var fp = await AudioFingerprintService.ExtractFingerprintFromUrlAsync(
                    tmpPath, 0, scanSeconds + 30, fromEnd: false, conf, ct).ConfigureAwait(false);
                return (fp, sliceOffset, totalDur);
            }
            finally
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }

        double dur = media.totalDuration > 0
            ? media.totalDuration
            : await AudioFingerprintService.ProbeDurationAsync(media.Url, conf, ct).ConfigureAwait(false);

        var directFp = await AudioFingerprintService.ExtractFingerprintFromUrlAsync(
            media.Url, 0, scanSeconds, fromEnd, conf, ct).ConfigureAwait(false);

        double offset = 0;
        if (fromEnd && dur > 0 && directFp != null)
            offset = Math.Max(0, dur - directFp.FrameCount * directFp.FrameDurationSeconds);

        return (directFp, offset, dur);
    }

    public static async Task<string?> ResolvePlayableUrlAsync(EpisodeSourceRef ep, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(ep.streamUrl))
            return ep.streamUrl;

        if (string.IsNullOrWhiteSpace(ep.callUrl))
            return null;

        try
        {
            string localCall = ToLoopbackUrl(ep.callUrl);
            if (!string.IsNullOrWhiteSpace(ep.clientUid) &&
                !localCall.Contains("uid=", StringComparison.OrdinalIgnoreCase))
            {
                localCall += (localCall.Contains('?') ? "&" : "?") + "uid=" + Uri.EscapeDataString(ep.clientUid);
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, localCall);
            req.Headers.TryAddWithoutValidation("X-IntroSkip-Bypass", "1");
            if (!string.IsNullOrEmpty(ep.cookieHeader))
                req.Headers.TryAddWithoutValidation("Cookie", ep.cookieHeader);

            using var resp = await LocalClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var obj = JObject.Parse(body);
            string? url = obj["url"]?.Value<string>();
            if (!string.IsNullOrWhiteSpace(url))
            {
                ep.streamUrl = url;
                SkipStore.BindUrl(url, ep.key, ep.clientUid);
                return url;
            }
        }
        catch { }

        return null;
    }

    public static async Task<(string text, Uri finalUri)?> FetchMediaPlaylistForPrewarmAsync(string streamUrl, CancellationToken ct)
    {
        var prep = await PrepareMediaInputAsync(streamUrl, ct).ConfigureAwait(false);
        if (prep.IsHls && !string.IsNullOrEmpty(prep.RawPlaylist) && prep.PlaylistBaseUri != null)
            return (prep.RawPlaylist, prep.PlaylistBaseUri);
        return null;
    }

    static async Task<(string text, Uri finalUri)?> FetchHlsTextAsync(string url, CancellationToken ct)
    {
        try
        {
            string current = ToLoopbackUrl(url);
            for (int hop = 0; hop < 6; hop++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, current);
                req.Headers.TryAddWithoutValidation("X-IntroSkip-Bypass", "1");

                using var resp = await LocalClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                if ((int)resp.StatusCode is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
                {
                    var loc = resp.Headers.Location;
                    string nextUrl = loc.IsAbsoluteUri ? loc.AbsoluteUri : new Uri(new Uri(current), loc).AbsoluteUri;
                    current = ToLoopbackUrl(nextUrl);
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                    return null;

                string? mediaType = resp.Content?.Headers?.ContentType?.MediaType;
                if (mediaType != null &&
                    (mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
                     mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
                     mediaType.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase)))
                    return null;

                string text = await resp.Content!.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (text.Contains("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                    return (text, new Uri(current));

                return null;
            }
        }
        catch { }

        return null;
    }

    public static string ToLoopbackUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return url;

        string localOrigin = $"http://{CoreInit.conf.listen.localhost}:{CoreInit.conf.listen.port}";
        if (url.StartsWith('/'))
            return localOrigin + url;

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            string publicHost = CoreInit.conf.listen.host ?? "";
            if (!string.IsNullOrEmpty(publicHost) &&
                uri.Authority.Equals(publicHost, StringComparison.OrdinalIgnoreCase))
            {
                return localOrigin + uri.PathAndQuery;
            }
        }

        return url;
    }
}
