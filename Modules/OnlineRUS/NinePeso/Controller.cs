using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using Shared;
using Shared.Attributes;
using Shared.Models.Base;
using Shared.Models.Templates;
using Shared.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;

namespace NinePeso;

public class NinePesoController : BaseOnlineController
{
    public NinePesoController() : base(ModInit.conf) { }

    [HttpGet, Staticache(manually: true)]
    [Route("lite/ninepeso")]
    public async Task<ActionResult> Index(
        string imdb_id, long kinopoisk_id, string title, string original_title,
        int serial = 0, short s = -1, string t = null, bool rjson = false,
        int year = 0, bool checksearch = false, int content_id = 0)
    {
        if (await IsRequestBlocked(rch: true, rch_check: false))
            return badInitMsg;

        var catalog = CatalogStore.Get();
        if (catalog == null)
            return OnError("NinePeso: data/9peso.json unavailable");

        var matches = catalog.Find(kinopoisk_id, imdb_id, title, original_title,
            year, serial, content_id);
        if (matches.Count == 0)
            return OnError("NinePeso: not found in local catalog");

        if (checksearch)
            return Content("data-json=", "text/plain; charset=utf-8");

        if (matches.Count > 1)
            return ContentTpl(Similar(matches, rjson));

        var match = matches[0];
        var record = match.Record;
        if (await IsRequestBlocked(rch: true))
            return badInitMsg;

        string endpoint = match.Serial ? "tv-series" : "movies";
    rhubFallback:
        var cache = await InvokeCacheResult<JObject>(
            $"ninepeso:metadata:{init.apihost}:{endpoint}:{record.id}", 10, async result =>
            {
                var data = await httpHydra.Get<JObject>(
                    $"{init.apihost.TrimEnd('/')}/api/{endpoint}/{record.id}/");
                return data?.Value<int?>("id") == record.id
                    ? result.Success(data)
                    : result.Fail("NinePeso: metadata unavailable");
            }, memory: true);
        if (IsRhubFallback(cache))
            goto rhubFallback;
        if (!cache.IsSuccess)
            return OnError(cache.ErrorMsg);

        title = record.ru_title ?? record.orig_title ?? title;
        original_title = record.orig_title ?? original_title;
        if (match.Serial)
            return ContentTpl(BuildSeries(cache.Value, record, title, original_title,
                s, t, rjson));

        return ContentTpl(BuildMovie(cache.Value, record, title, original_title));
    }

    [HttpGet, Staticache(manually: true)]
    [Route("lite/ninepeso-spider")]
    public async Task<ActionResult> Spider(string title, bool rjson = false)
    {
        if (await IsRequestBlocked(rch: true, rch_check: false))
            return badInitMsg;
        var catalog = CatalogStore.Get();
        if (catalog == null)
            return OnError("NinePeso: data/9peso.json unavailable");
        var tpl = Similar(catalog.Search(title), rjson);
        return tpl.IsEmpty ? OnError("NinePeso: not found in local catalog") : ContentTpl(tpl);
    }

    private SimilarTpl Similar(IEnumerable<CatalogEntry> entries, bool rjson)
    {
        var tpl = new SimilarTpl(100);
        foreach (var entry in entries.Take(100))
        {
            var record = entry.Record;
            long.TryParse(record.kinopoisk_id, out var kp);
            tpl.Append(record.ru_title ?? record.orig_title,
                CatalogRecord.ReleaseYear(record.released),
                entry.Serial ? "Сериал" : "Фильм",
                $"{host}/lite/ninepeso?content_id={record.id}&serial={(entry.Serial ? 1 : 0)}&rjson={rjson}",
                PosterApi.Find(kp, record.imdb_id));
        }
        return tpl;
    }

    private ITplResult BuildMovie(
        JObject movie, CatalogRecord record, string title, string originalTitle)
    {
        // Use the same MovieTpl as CDNvideohub, HDVB and FlixCDN.
        // Lampa's HTML parser replaces the voice with the movie title if the
        // visible label contains "1080p"/"2160p". Keep resolution separate.
        var tpl = new MovieTpl(title ?? record.ru_title,
            originalTitle ?? record.orig_title);

        if (movie?["media"] is not JArray items)
            return tpl;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var usedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (MediaChoice choice in MediaChoices.Enumerate(items))
        {
            if (!seen.Add($"{choice.MediaId}:{choice.TrackNumber}"))
                continue;

            string label = DisplayVoice(choice.Name);
            if (!usedLabels.Add(label))
            {
                // Multiple streams may share a studio name; do not merge them.
                label = CleanVoice(choice.Name);
                if (!usedLabels.Add(label))
                    label = $"{label} ({choice.MediaId}:{choice.TrackNumber})";
            }

            string link = VideoUrl(choice, title ?? record.ru_title, record.id, false);
            // Lampa renders the quality map, not MovieTpl's maxquality alone.
            // Advertise the same single HLS master as for series episodes.
            StreamQualityTpl streamQuality = null;
            if (choice.QualityLabel is string quality)
            {
                streamQuality = new StreamQualityTpl(1);
                streamQuality.Append(accsArgs(link + "&play=true"), quality);
            }

            tpl.Append(label, accsArgs(link), "call",
                streamquality: streamQuality,
                quality: choice.QualityLabel,
                vast: init.vast);
        }

        return tpl;
    }

    private static string CleanVoice(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "По умолчанию";

        // "1080p" in the HTML label triggers Lampa to replace that label
        // with the movie title. The separate quality field keeps resolution.
        string voice = Regex.Replace(name.Trim(), @"\b(?:2160|1440|1080|720|480|360)p\b",
            "", RegexOptions.IgnoreCase).Trim(' ', '·', '|', '-', '/');
        return voice.Length > 0 ? voice : "По умолчанию";
    }

    private static string DisplayVoice(string name)
    {
        string voice = CleanVoice(name);
        if (voice.Contains("HDrezka Studio", StringComparison.OrdinalIgnoreCase))
            return "HDrezka Studio";
        if (voice.StartsWith("Полное дублирование", StringComparison.OrdinalIgnoreCase))
            return "Дублированный";
        if (voice.StartsWith("[EN] Original", StringComparison.OrdinalIgnoreCase) ||
            voice.Equals("Original", StringComparison.OrdinalIgnoreCase))
            return "Оригинальный";
        if (voice.StartsWith("Субтитры", StringComparison.OrdinalIgnoreCase) ||
            voice.Equals("Subtitles", StringComparison.OrdinalIgnoreCase))
            return "Субтитры";

        return voice;
    }

    private ITplResult BuildSeries(
        JObject data, CatalogRecord record,
        string title, string originalTitle, short season, string translation, bool rjson)
    {
        if (data?["seasons"] is not JArray seasons)
            return default;

        string fullTitle = title ?? record.ru_title ?? originalTitle;
        string query = $"serial=1&rjson={rjson}&content_id={record.id}";

        if (season < 0)
        {
            // SeasonTpl exposes the maximum available resolution for the series.
            // Source quality belongs to each actual media, not to every season.
            int maxQuality = seasons.OfType<JObject>()
                .SelectMany(x => (x["episodes"] as JArray ?? new JArray()).OfType<JObject>())
                .SelectMany(x => MediaChoices.Enumerate(x["media"] as JArray))
                .Select(x => x.Quality).DefaultIfEmpty().Max();
            var tpl = new SeasonTpl(maxQuality > 0 ? $"{maxQuality}p" : null, seasons.Count);
            foreach (JObject item in seasons.OfType<JObject>()
                .OrderBy(x => ParseNumber(x["num"])))
            {
                short number = ParseNumber(item["num"]);
                if (number <= 0)
                    continue;

                tpl.Append($"{number} сезон",
                    $"{host}/lite/ninepeso?{query}&s={number}", number);
            }

            return tpl;
        }

        JObject selectedSeason = seasons.OfType<JObject>()
            .FirstOrDefault(x => ParseNumber(x["num"]) == season);
        if (selectedSeason?["episodes"] is not JArray episodes)
            return default;

        var orderedEpisodes = episodes.OfType<JObject>()
            .OrderBy(x => ParseNumber(x["num"])).ToList();

        // Collect voice IDs from all episodes, not just the first.
        // This includes additional nested audio tracks as distinct voices.
        var voiceNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var episodeChoices = new List<(JObject Episode, List<MediaChoice> Choices)>(
            orderedEpisodes.Count);
        foreach (JObject episode in orderedEpisodes)
        {
            // Parse nested media/audio tracks once per episode, then reuse the
            // choices when building the selected translation's episode links.
            var choices = MediaChoices.Enumerate(episode["media"] as JArray).ToList();
            episodeChoices.Add((episode, choices));
            foreach (MediaChoice choice in choices)
                voiceNames.TryAdd(choice.Key, choice.Name);
        }

        if (voiceNames.Count == 0)
            return default;

        string selectedVoice = !string.IsNullOrEmpty(translation) &&
            voiceNames.ContainsKey(translation) ? translation : voiceNames.Keys.First();

        string seasonUrl = $"{host}/lite/ninepeso?{query}&s={season}";
        VoiceTpl voices = null;
        if (voiceNames.Count > 1)
        {
            voices = new VoiceTpl(voiceNames.Count);
            foreach (var voice in voiceNames)
            {
                voices.Append(voice.Value, voice.Key == selectedVoice,
                    $"{seasonUrl}&t={HttpUtility.UrlEncode(voice.Key)}");
            }
        }

        var episodeTpl = new EpisodeTpl(voices, orderedEpisodes.Count);
        foreach (var (episode, choices) in episodeChoices)
        {
            short number = ParseNumber(episode["num"]);
            if (number <= 0)
                continue;

            MediaChoice selected = choices
                .FirstOrDefault(x => x.Key == selectedVoice);

            // Never silently switch an episode to another voice.
            if (selected == null)
                continue;

            string link = VideoUrl(selected, fullTitle, record.id, true);
            // One advertised master stream; do not invent lower-resolution renditions.
            StreamQualityTpl streamQuality = null;
            if (selected.QualityLabel is string quality)
            {
                streamQuality = new StreamQualityTpl(1);
                streamQuality.Append(accsArgs(link + "&play=true"), quality);
            }
            episodeTpl.Append(
                $"{number} серия",
                fullTitle,
                season,
                number,
                accsArgs(link),
                "call",
                streamquality: streamQuality,
                streamlink: accsArgs(link + "&play=true"),
                voice_name: voiceNames[selectedVoice],
                vast: init.vast);
        }

        return episodeTpl;
    }

    private string VideoUrl(MediaChoice choice, string title, int contentId, bool serial)
    {
        string url = $"{host}/lite/ninepeso/video.m3u8?id={choice.MediaId}" +
            $"&title={HttpUtility.UrlEncode(title)}";

        if (choice.TrackNumber > 0)
        {
            url += serial ? $"&seriesId={contentId}" : $"&movieId={contentId}";
            url += $"&track={choice.TrackNumber}";
        }

        return url;
    }

    private static short ParseNumber(JToken value)
        => short.TryParse(value?.ToString(), out short result) ? result : (short)-1;

    [HttpGet, Staticache(manually: true)]
    [Route("lite/ninepeso/video.m3u8")]
    public async Task<ActionResult> Video(
        long id, string title, bool play = false,
        int seriesId = 0, int movieId = 0, int track = 0)
    {
        if (id <= 0)
            return OnError("id");

        // A normal HLS URL can be returned without an RCH connection.
        // Nested tracks make a fresh API request and need the standard RCH check.
        if (await IsRequestBlocked(rch: true, rch_check: track > 0))
            return badInitMsg;

        // Even without an upstream request, apply the connected client's
        // native access policy before HostStreamProxy inspects init.rhub.
        if (track <= 0 && rch?.IsNotSupport(out string rchError) == true)
            return ShowError(rchError);

        string stream = $"{init.apihost.TrimEnd('/')}/api/stream/{id}/hls.m3u8";
        if (track > 0)
        {
            if ((seriesId > 0) == (movieId > 0))
                return OnError("NinePeso: invalid track context");

            // Nested tracks use separate signed HLS paths, not the normal
            // /api/stream/{mediaId}/ master. Resolve a fresh URL at play time.
            string endpoint = seriesId > 0 ? "tv-series" : "movies";
            int contentId = seriesId > 0 ? seriesId : movieId;
            var data = await httpHydra.Get<JObject>($"{init.apihost.TrimEnd('/')}/api/{endpoint}/{contentId}/");
            if (data == null)
                return OnError("NinePeso: track metadata unavailable");

            JArray[] sources = seriesId > 0
                ? data["seasons"] is JArray seasons
                    ? seasons.OfType<JObject>()
                        .SelectMany(x => (x["episodes"] as JArray
                            ?? new JArray()).OfType<JObject>())
                        .Select(x => x["media"] as JArray)
                        .Where(x => x != null).ToArray()
                    : Array.Empty<JArray>()
                : data["media"] is JArray movieMedia
                    ? new[] { movieMedia } : Array.Empty<JArray>();

            string path = null;
            foreach (JArray media in sources)
            {
                foreach (JObject item in media.OfType<JObject>())
                {
                    if (item.Value<long?>("id") != id)
                        continue;

                    JObject selected = (item["audio_tracks"] as JArray)?
                        .OfType<JObject>()
                        .FirstOrDefault(x => x.Value<int?>("track_num") == track);
                    path = selected?.Value<string>("stream_path");
                    break;
                }

                if (path != null)
                    break;
            }

            if (!Uri.TryCreate(path, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                !(uri.Host == "videobalanser.cc" ||
                  uri.Host.EndsWith(".videobalanser.cc", StringComparison.OrdinalIgnoreCase)) ||
                !uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                return OnError("NinePeso: invalid track URL");

            stream = uri.AbsoluteUri;
        }

        string link = HostStreamProxy(stream);
        if (play)
            return RedirectToPlay(link);

        // HostStreamProxy obeys streamproxy, serverproxy, APN, geo/RCH rules,
        // and may return the original stream even when streamproxy=true.
        bool directStream = string.Equals(link, stream, StringComparison.Ordinal);

        return ContentTo(VideoTpl.ToJson(
            "play",
            link,
            title,
            vast: init.vast,
            httpContext: HttpContext,
            headers: directStream ? httpHeaders(init.apihost, init.headers_stream) : null
        ));
    }
}
