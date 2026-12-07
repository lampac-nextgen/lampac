using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared.Models.Base;
using Shared.Models.Templates;
using Shared.Services;
using Shared.Services.RxEnumerate;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using JsonSerializer = System.Text.Json.JsonSerializer;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;

namespace Lift;

public struct LiftInvoke
{
    #region LiftInvoke
    const string liftUA = "Mozilla/5.0 (Linux; Android 14; SM-S921B) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Mobile Safari/537.36";

    static readonly JsonSerializerOptions jsonOptions = new JsonSerializerOptions
    {
        AllowTrailingCommas = true
    };

    static string apiHostCache;
    static DateTime apiHostExpiry;

    string host, route;
    HttpHydra httpHydra;
    ModuleConf init;
    Func<string, string> onstreamfile;

    public LiftInvoke(string host, string route, HttpHydra httpHydra, ModuleConf init, Func<string, string> onstreamfile)
    {
        this.host = host != null ? $"{host}/" : null;
        this.route = route;
        this.httpHydra = httpHydra;
        this.init = init;
        this.onstreamfile = onstreamfile;
    }
    #endregion

    #region Headers
    List<HeadersModel> EmbedHeaders()
    {
        string referer = string.IsNullOrWhiteSpace(init.embedreferer) ? "https://lift3.ws" : init.embedreferer;

        return HeadersModel.Init(
            ("User-Agent", liftUA),
            ("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8"),
            ("Accept-Language", "ru-RU,ru;q=0.9,en;q=0.8"),
            ("Referer", referer),
            ("Origin", referer.TrimEnd('/')),
            ("Cache-Control", "no-cache"),
            ("Pragma", "no-cache"),
            ("Sec-Fetch-Dest", "iframe"),
            ("Sec-Fetch-Mode", "navigate"),
            ("Sec-Fetch-Site", "cross-site")
        );
    }

    List<HeadersModel> AuthHeaders()
    {
        string user = string.IsNullOrWhiteSpace(init.login) ? "lift1" : init.login;
        string pass = string.IsNullOrWhiteSpace(init.passwd) ? "lift1" : init.passwd;
        string basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}"));

        return HeadersModel.Init(
            ("Authorization", $"Basic {basic}"),
            ("Accept", "application/json")
        );
    }
    #endregion

    #region Embed URL
    string BuildEmbedURL(long orid, long kinopoisk_id, string imdb_id, int season = 0, int episode = 0)
    {
        string path;

        if (kinopoisk_id > 0)
            path = "/embed/kp/" + kinopoisk_id;
        else if (!string.IsNullOrWhiteSpace(imdb_id))
            path = "/embed/imdb/" + HttpUtility.UrlEncode(imdb_id.Trim());
        else if (orid > 0)
            path = "/embed/movie/" + orid;
        else
            return null;

        string embedhost = string.IsNullOrWhiteSpace(init.embedhost) ? "https://api.zenithjs.ws" : init.embedhost.TrimEnd('/');
        string consumer = string.IsNullOrWhiteSpace(init.consumerhost) ? "lift.com" : init.consumerhost;

        string query = "host=" + HttpUtility.UrlEncode(consumer);

        if (season > 0)
            query += "&season=" + season;

        if (episode > 0)
            query += "&episode=" + episode;

        return embedhost + path + "?" + query;
    }
    #endregion

    #region Embed
    async public Task<EmbedModel> Embed(string imdb_id, long kinopoisk_id, long orid, string title, string original_title, int year, int serial)
    {
        string url = BuildEmbedURL(orid, kinopoisk_id, imdb_id);
        string content = url != null ? await FetchEmbed(url) : null;

        // Нет карточки по KP/IMDB — ищем внутренний id Lift по названию и году.
        if (string.IsNullOrWhiteSpace(content) && !string.IsNullOrWhiteSpace(title))
        {
            long liftid = await FindLiftId(title, original_title, year, serial);
            if (liftid > 0)
                content = await FetchEmbed(BuildEmbedURL(liftid, 0, null));
        }

        if (string.IsNullOrWhiteSpace(content))
            return null;

        #region Сериал
        if (content.Contains("seasons:", StringComparison.Ordinal))
        {
            try
            {
                string raw = Rx.Slice(content, "seasons:", "\n").ToString().Trim().TrimEnd(',');

                if (raw.Length > 2 && raw[0] == '[')
                {
                    var root = JsonSerializer.Deserialize<SerialModel[]>(raw, jsonOptions);

                    if (root != null && root.Length > 0)
                    {
                        var seasons = root.Where(i => i != null && i.season > 0).OrderBy(i => i.season).ToArray();

                        return new EmbedModel()
                        {
                            serial = seasons,
                            height = await SerialHeight(seasons)
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "{Class} {CatchId}", "Lift", "id_lift_seasons");
            }
        }
        #endregion

        #region Фильм
        try
        {
            var rx = Rx.Split("makePlayer\\(\\{", content);

            if (rx.Count > 1)
            {
                var body = rx[1].Span;

                var movie = new Movie()
                {
                    hls = Rx.Match(body, "hls: +\"(https?://[^\"]+\\.m3u[^\"]+)\""),
                    dash = Rx.Match(body, "dasha?: +\"(https?://[^\"]+\\.mp[^\"]+)\""),
                    name = Rx.Match(body, "audio: +\\{\"names\":\\[\"([^\"]+)\"")
                };

                if (string.IsNullOrEmpty(movie.hls) && string.IsNullOrEmpty(movie.dash))
                    return null;

                if (string.IsNullOrWhiteSpace(movie.name))
                    movie.name = "По умолчанию";

                movie.voicename = movie.name
                    .Replace("\"", string.Empty)
                    .Replace("delete", string.Empty)
                    .Trim();

                movie.voicename = Regex.Replace(movie.voicename, "[, ]+$", string.Empty);

                if (string.IsNullOrWhiteSpace(movie.voicename))
                    movie.voicename = "Lift";

                // Preserve original array positions: blank/deleted names must not shift indices.
                movie.voices = ParseVoices(body.ToString());
                movie.cc = ParseCc(body);

                if (init.qualitys && !string.IsNullOrEmpty(movie.hls))
                    movie.qualities = await HlsQualities(movie.hls);

                if (init.qualitys && !string.IsNullOrEmpty(movie.dash))
                    movie.dashqualities = await DashQualities(movie.dash);

                return new EmbedModel()
                {
                    movie = movie,
                    height = MaxHeight(movie.qualities, movie.dashqualities)
                };
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "{Class} {CatchId}", "Lift", "id_lift_movie");
        }
        #endregion

        return null;
    }

    async Task<string> FetchEmbed(string url)
    {
        string content = null;

        try
        {
            await httpHydra.GetSpan(url, span => content = span.ToString(), addheaders: EmbedHeaders());
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "{Class} {CatchId}", "Lift", "id_lift_embed");
        }

        return content;
    }

    static string[] ParseVoices(string text)
    {
        try
        {
            var match = Regex.Match(text, @"\baudio\s*:\s*\{\s*""names""\s*:\s*\[");
            if (match.Success)
            {
                string raw = SliceArray(text, match.Index + match.Length - 1);
                if (!string.IsNullOrWhiteSpace(raw))
                    return JsonSerializer.Deserialize<string[]>(raw, jsonOptions);
            }
        }
        catch { }
        return null;
    }

    static bool ValidVoice(string name)
        => !string.IsNullOrWhiteSpace(name)
            && !string.Equals(name.Trim(), "delete", StringComparison.OrdinalIgnoreCase);

    Cc[] ParseCc(ReadOnlySpan<char> body)
    {
        try
        {
            string text = body.ToString();

            // "cc": [...] в сериалах и cc: [...] в фильмах; ищем именно массив,
            // а не первое "cc:", которое может оказаться в stun/turn-адресе.
            var match = Regex.Match(text, "\"cc\"\\s*:\\s*\\[|\\bcc\\s*:\\s*\\[", RegexOptions.IgnoreCase);

            if (!match.Success)
                return null;

            string raw = SliceArray(text, match.Index + match.Length - 1);

            if (!string.IsNullOrWhiteSpace(raw))
                return JsonSerializer.Deserialize<Cc[]>(raw, jsonOptions);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "{Class} {CatchId}", "Lift", "id_lift_cc");
        }

        return null;
    }

    static string SliceArray(string text, int start)
    {
        int depth = 0;
        bool inString = false, escaped = false;
        char quote = '\0';

        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];

            if (inString)
            {
                if (escaped)
                    escaped = false;
                else if (c == '\\')
                    escaped = true;
                else if (c == quote)
                    inString = false;

                continue;
            }

            if (c == '"' || c == '\'')
            {
                inString = true;
                quote = c;
                continue;
            }

            if (c == '[')
                depth++;
            else if (c == ']')
            {
                depth--;

                if (depth == 0)
                    return text.Substring(start, i - start + 1);
            }
        }

        return null;
    }
    #endregion

    #region HLS qualities
    async Task<List<Quality>> HlsQualities(string master)
    {
        if (string.IsNullOrWhiteSpace(master) || !master.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
            return null;

        string text = null;

        try
        {
            await httpHydra.GetSpan(master, span => text = span.ToString(), addheaders: EmbedHeaders());
        }
        catch
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(text) || !text.Contains("#EXTM3U", StringComparison.Ordinal))
            return null;

        var list = new List<Quality>();
        string pendingLabel = null;
        int pendingHeight = 0;
        int pendingWidth = 0;

        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();

            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                var m = Regex.Match(line, "RESOLUTION=(\\d+)x(\\d+)");

                if (m.Success
                    && int.TryParse(m.Groups[2].Value, out int height) && height > 0
                    && int.TryParse(m.Groups[1].Value, out int width))
                {
                    pendingHeight = height;
                    pendingWidth = width;
                    pendingLabel = height + "p";
                }

                continue;
            }

            if (pendingLabel != null && line.Length > 0 && line[0] != '#')
            {
                string abs = line;

                try
                {
                    abs = new Uri(new Uri(master), line).ToString();
                }
                catch { }

                list.Add(new Quality()
                {
                    label = pendingLabel,
                    url = abs,
                    height = pendingHeight,
                    width = pendingWidth
                });

                pendingLabel = null;
                pendingHeight = 0;
                pendingWidth = 0;
            }
        }

        return list.Count > 0
            ? list.OrderByDescending(i => i.height).ToList()
            : null;
    }

    async Task<int> SerialHeight(SerialModel[] serial)
    {
        if (!init.qualitys || serial == null || serial.Length == 0)
            return 0;

        var first = serial
            .SelectMany(i => i.episodes ?? Array.Empty<Episode>())
            .FirstOrDefault(i => i != null && (
                !string.IsNullOrEmpty(i.hls) ||
                !string.IsNullOrEmpty(i.dash) ||
                !string.IsNullOrEmpty(i.dasha)));

        if (first == null)
            return 0;

        var hls = !string.IsNullOrEmpty(first.hls) ? await HlsQualities(first.hls) : null;

        string dashUrl = !string.IsNullOrEmpty(first.dash) ? first.dash : first.dasha;
        var dash = !string.IsNullOrEmpty(dashUrl) ? await DashQualities(dashUrl) : null;

        return MaxHeight(hls, dash);
    }

    async Task<List<Quality>> DashQualities(string mpd)
    {
        if (string.IsNullOrWhiteSpace(mpd))
            return null;

        string text = await DashProxy.FetchString(mpd, init);

        if (string.IsNullOrWhiteSpace(text))
            return null;

        var list = new List<Quality>();

        foreach (Match match in Regex.Matches(text, @"<Representation\b[^>]*>", RegexOptions.IgnoreCase))
        {
            string tag = match.Value;

            string mime = Attr(tag, "mimeType");

            if (mime != null && mime.StartsWith("audio", StringComparison.OrdinalIgnoreCase))
                continue;

            int width = AttrInt(tag, "width");
            int height = AttrInt(tag, "height");

            if (height <= 0)
                continue;

            int effective = EffectiveHeight(width, height);

            list.Add(new Quality()
            {
                label = Label(effective),
                height = effective,
                width = width
            });
        }

        return list.Count > 0
            ? list.OrderByDescending(i => i.height).ToList()
            : null;
    }

    static string Attr(string tag, string name)
    {
        var match = Regex.Match(tag, "(?:^|\\s)" + name + "=\"([^\"]*)\"", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    static int AttrInt(string tag, string name)
    {
        string value = Attr(tag, name);
        return int.TryParse(value, out int result) ? result : 0;
    }

    public string Badge(EmbedModel md)
    {
        if (md == null)
            return string.Empty;

        int height = md.height;

        if (height <= 0 && md.movie != null)
            height = MaxHeight(md.movie.qualities, md.movie.dashqualities);

        if (height > 0)
            return Label(height);

        // Манифест не прочитался, но поток есть — не прячем источник.
        if (md.movie != null && (!string.IsNullOrEmpty(md.movie.hls) || !string.IsNullOrEmpty(md.movie.dash)))
            return "720p";

        if (md.serial != null && md.serial.Length > 0)
            return "720p";

        return string.Empty;
    }

    static int EffectiveHeight(int width, int height)
    {
        int byWidth = width > 0 ? (int)Math.Round(width * 9.0 / 16.0) : 0;
        return Math.Max(height, byWidth);
    }

    static int MaxHeight(List<Quality> first, List<Quality> second)
    {
        int height = 0;

        if (first != null)
        {
            foreach (var item in first)
            {
                if (item != null && item.height > height)
                    height = item.height;
            }
        }

        if (second != null)
        {
            foreach (var item in second)
            {
                if (item != null && item.height > height)
                    height = item.height;
            }
        }

        return height;
    }

    static string Label(int height)
    {
        if (height >= 2000)
            return "2160p";

        if (height >= 1400)
            return "1440p";

        if (height >= 1000)
            return "1080p";

        if (height >= 700)
            return "720p";

        if (height >= 460)
            return "480p";

        if (height > 0)
            return "360p";

        return string.Empty;
    }
    #endregion

    #region Tpl
    public ITplResult Tpl(EmbedModel md, string imdb_id, long kinopoisk_id, long orid, string title, string original_title, short s, bool rjson = false, IReadOnlyList<HeadersModel> headers = null, VastConf vast = null, string selectedVoice = null)
    {
        if (md == null)
            return default;

        if (md.movie != null)
        {
            #region Фильм
            string dashUrl = string.IsNullOrEmpty(md.movie.dash)
                ? null
                : DashProxy.ManifestUrl(host, md.movie.dash);

            string stream = init.dash && dashUrl != null
                ? dashUrl
                : (string.IsNullOrEmpty(md.movie.hls) ? dashUrl : md.movie.hls);

            if (string.IsNullOrEmpty(stream))
                return default;

            var voices = md.movie.voices;
            if (stream == dashUrl && voices != null && voices.Any(ValidVoice))
            {
                var choices = new MovieTpl(title, original_title, voices.Length);
                var subs = BuildSubtitles(md.movie.cc);
                for (int i = 0; i < voices.Length; i++)
                {
                    if (!ValidVoice(voices[i]))
                        continue;

                    string name = voices[i].Trim();
                    string audioLink = DashProxy.ManifestUrl(host, md.movie.dash, i);
                    choices.Append(name, audioLink,
                        streamquality: BuildQualitys(null, audioLink, md.height),
                        subtitles: subs, voice_name: name, headers: headers, vast: vast);
                }
                return choices;
            }

            var mtpl = new MovieTpl(title, original_title, 1);

            var subtitles = BuildSubtitles(md.movie.cc);
            var qualitys = BuildQualitys(md.movie.qualities, dashUrl, md.height);

            string link = stream == dashUrl
                ? stream
                : onstreamfile.Invoke(stream.Replace("\\u0026", "&"));

            mtpl.Append(
                md.movie.name,
                link,
                streamquality: qualitys,
                subtitles: subtitles,
                voice_name: string.IsNullOrWhiteSpace(md.movie.voicename) ? "Lift" : md.movie.voicename,
                headers: headers,
                vast: vast
            );

            return mtpl;
            #endregion
        }

        #region Сериал
        if (md.serial == null || md.serial.Length == 0)
            return default;

        string enc_title = HttpUtility.UrlEncode(title);
        string enc_original_title = HttpUtility.UrlEncode(original_title);

        try
        {
            if (s == -1)
            {
                var tpl = new SeasonTpl(md.serial.Length);

                foreach (var season in md.serial)
                {
                    tpl.Append(
                        $"{season.season} сезон",
                        BuildSeasonLink(imdb_id, kinopoisk_id, orid, title, original_title, season.season, rjson, enc_title, enc_original_title),
                        season.season
                    );
                }

                return tpl;
            }

            var episodes = md.serial.FirstOrDefault(i => i.season == s)?.episodes;

            if (episodes == null || episodes.Length == 0)
                return default;

            // A voice is identified by its name across a season, not by a
            // fixed index: different episodes can order their audio differently.
            var available = new List<string>();
            foreach (var ep in episodes)
            {
                if (ep == null || (string.IsNullOrWhiteSpace(ep.dash) && string.IsNullOrWhiteSpace(ep.dasha))
                    || (!init.dash && !string.IsNullOrWhiteSpace(ep.hls)))
                    continue;

                foreach (var name in ep.audio?.names ?? Array.Empty<string>())
                    if (ValidVoice(name) && !available.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase))
                        available.Add(name.Trim());
            }

            string activeVoice = string.IsNullOrWhiteSpace(selectedVoice)
                ? available.FirstOrDefault()
                : available.FirstOrDefault(v => string.Equals(v, selectedVoice, StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrWhiteSpace(selectedVoice) && activeVoice == null)
                return default;

            var vtpl = new VoiceTpl(available.Count);
            foreach (var name in available)
                vtpl.Append(name, string.Equals(name, activeVoice, StringComparison.OrdinalIgnoreCase),
                    BuildSeasonLink(imdb_id, kinopoisk_id, orid, title, original_title, s, rjson, enc_title, enc_original_title)
                    + "&voice=" + HttpUtility.UrlEncode(name));

            var etpl = new EpisodeTpl(vtpl, episodes.Length);

            foreach (var episode in episodes)
            {
                if (episode == null || string.IsNullOrEmpty(episode.episode))
                    continue;

                string episodeDash = !string.IsNullOrEmpty(episode.dash) ? episode.dash : episode.dasha;

                string dashUrl = string.IsNullOrEmpty(episodeDash)
                    ? null
                    : DashProxy.ManifestUrl(host, episodeDash);

                string stream = init.dash && dashUrl != null
                    ? dashUrl
                    : (string.IsNullOrEmpty(episode.hls) ? dashUrl : episode.hls);

                if (string.IsNullOrEmpty(stream))
                    continue;

                string voice = null;
                var names = episode.audio?.names;
                if (activeVoice != null)
                {
                    if (stream != dashUrl || names == null)
                        continue;

                    int audioIndex = Array.FindIndex(names, n => ValidVoice(n)
                        && string.Equals(n.Trim(), activeVoice, StringComparison.OrdinalIgnoreCase));
                    if (audioIndex < 0)
                        continue;

                    dashUrl = DashProxy.ManifestUrl(host, episodeDash, audioIndex);
                    stream = dashUrl;
                    voice = activeVoice;
                }
                else
                {
                    voice = names?.FirstOrDefault(ValidVoice);
                }

                var subtitles = BuildSubtitles(episode.cc);
                var qualitys = BuildQualitys(null, dashUrl, md.height);

                string link = stream == dashUrl
                    ? stream
                    : onstreamfile.Invoke(stream.Replace("\\u0026", "&"));

                etpl.Append(
                    $"{episode.episode} серия",
                    title ?? original_title,
                    s,
                    episode.episode,
                    link,
                    streamquality: qualitys,
                    subtitles: subtitles,
                    voice_name: string.IsNullOrWhiteSpace(voice) ? null : voice,
                    headers: headers,
                    vast: vast
                );
            }

            return etpl;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "{Class} {CatchId}", "Lift", "id_lift_tpl_serial");
            return default;
        }
        #endregion
    }

    string BuildSeasonLink(string imdb_id, long kinopoisk_id, long orid, string title, string original_title, int season, bool rjson, string enc_title, string enc_original_title)
    {
        var sb = new StringBuilder(host).Append(route).Append("?s=").Append(season);

        if (kinopoisk_id > 0)
            sb.Append("&kinopoisk_id=").Append(kinopoisk_id);

        if (!string.IsNullOrWhiteSpace(imdb_id))
            sb.Append("&imdb_id=").Append(HttpUtility.UrlEncode(imdb_id));

        if (orid > 0)
            sb.Append("&orid=").Append(orid);

        if (!string.IsNullOrWhiteSpace(enc_title))
            sb.Append("&title=").Append(enc_title);

        if (!string.IsNullOrWhiteSpace(enc_original_title))
            sb.Append("&original_title=").Append(enc_original_title);

        if (rjson)
            sb.Append("&rjson=true");

        return sb.ToString();
    }

    SubtitleTpl BuildSubtitles(Cc[] cc)
    {
        if (cc == null || cc.Length == 0)
            return null;

        var subtitles = new SubtitleTpl(cc.Length);

        foreach (var item in cc)
        {
            if (!string.IsNullOrWhiteSpace(item?.url))
                subtitles.Append(item.name ?? "Субтитры", onstreamfile.Invoke(item.url));
        }

        return subtitles.IsEmpty ? null : subtitles;
    }

    StreamQualityTpl BuildQualitys(List<Quality> qualities, string dashUrl = null, int dashHeight = 0)
    {
        int capacity = (qualities?.Count ?? 0) + (string.IsNullOrWhiteSpace(dashUrl) ? 0 : 1);

        if (capacity == 0)
            return null;

        var qualitys = new StreamQualityTpl(capacity);

        if (!string.IsNullOrWhiteSpace(dashUrl))
            qualitys.Append(dashUrl, Label(dashHeight > 0 ? dashHeight : 1080));

        if (qualities != null)
        {
            foreach (var q in qualities)
            {
                if (!string.IsNullOrWhiteSpace(q?.url))
                    qualitys.Append(onstreamfile.Invoke(q.url), q.label);
            }
        }

        return qualitys.IsEmpty ? null : qualitys;
    }
    #endregion

    #region Search
    async public Task<List<LiftItem>> Search(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;

        string api = await ResolveApiHost();

        if (string.IsNullOrEmpty(api))
            return null;

        string json = null;

        try
        {
            json = await httpHydra.Get($"{api}/search?q={HttpUtility.UrlEncode(title)}", addheaders: AuthHeaders());
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "{Class} {CatchId}", "Lift", "id_lift_search");
        }

        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonConvert.DeserializeObject<LiftSearchResponse>(json)?.items;
        }
        catch
        {
            return null;
        }
    }

    async public Task<long> FindLiftId(string title, string original_title, int year, int serial)
    {
        var items = await Search(title);

        if (items == null || items.Count == 0)
            return 0;

        return Match(items, title, original_title, year, serial)?.id ?? 0;
    }

    static LiftItem Match(List<LiftItem> items, string title, string original_title, int year, int serial)
    {
        string ntitle = Normalize(title);
        string noriginal = Normalize(original_title);

        LiftItem found = null;

        foreach (var item in items)
        {
            if (item == null || item.id <= 0)
                continue;

            bool typeOk = serial == 1
                ? item.type is 3 or 5 or 7
                : serial == 0
                    ? item.type is 1 or 2 or 6
                    : true;

            if (!typeOk)
                continue;

            if (year > 0 && Math.Abs(item.year - year) > 1)
                continue;

            string name = Normalize(item.name);
            string origin = Normalize(item.origin_name);

            bool titleOk =
                (ntitle.Length > 0 && (name == ntitle || origin == ntitle)) ||
                (noriginal.Length > 0 && (name == noriginal || origin == noriginal));

            if (!titleOk)
                continue;

            if (found == null)
                found = item;
            else if (year > 0 && item.year == year && found.year != year)
                found = item;
        }

        return found;
    }

    static string Normalize(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        value = value.ToLowerInvariant().Replace('ё', 'е');

        var sb = new StringBuilder(value.Length);

        foreach (char c in value)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(c);
            else
                sb.Append(' ');
        }

        return Regex.Replace(sb.ToString(), "\\s+", " ").Trim();
    }
    #endregion

    #region API host
    async Task<string> ResolveApiHost()
    {
        if (!string.IsNullOrWhiteSpace(init.apihost))
            return init.apihost.TrimEnd('/');

        if (!string.IsNullOrEmpty(apiHostCache) && DateTime.UtcNow < apiHostExpiry)
            return apiHostCache;

        var candidates = new List<string>();

        if (init.primaryhosts != null)
            candidates.AddRange(init.primaryhosts);

        candidates.AddRange(new[]
        {
            "https://lateremb.ws",
            "https://embandr.ws",
            "https://twemd.ws",
            "https://faphz.com",
            "https://niteface.ws",
            "https://tfil.net"
        });

        if (!string.IsNullOrWhiteSpace(init.sourcecraft))
        {
            string text = await TryGet(init.sourcecraft);

            if (!string.IsNullOrWhiteSpace(text))
                candidates.AddRange(text.Split('\n'));
        }

        if (!string.IsNullOrWhiteSpace(init.gistid))
        {
            string gist = await TryGet("https://api.github.com/gists/" + init.gistid);

            if (!string.IsNullOrWhiteSpace(gist))
            {
                try
                {
                    var files = JObject.Parse(gist)["files"] as JObject;

                    if (files != null)
                    {
                        foreach (var file in files.Properties())
                        {
                            string content = file.Value?["content"]?.ToString();

                            if (!string.IsNullOrWhiteSpace(content))
                            {
                                candidates.AddRange(content.Split('\n'));
                                break;
                            }
                        }
                    }
                }
                catch { }
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.TrimStart().StartsWith("#", StringComparison.Ordinal))
                continue;

            string front = raw.Trim();

            if (!front.Contains("://", StringComparison.Ordinal))
                front = "https://" + front;

            front = front.TrimEnd('/');

            if (!seen.Add(front))
                continue;

            string api = ApiFromFrontend(front);

            if (string.IsNullOrEmpty(api))
                continue;

            if (await ProbeApi(api))
            {
                apiHostCache = api;
                apiHostExpiry = DateTime.UtcNow.AddMinutes(30);
                return api;
            }
        }

        return apiHostCache;
    }

    async Task<string> TryGet(string url)
    {
        try
        {
            return await httpHydra.Get(url);
        }
        catch
        {
            return null;
        }
    }

    async Task<bool> ProbeApi(string api)
    {
        string res = null;

        try
        {
            res = await httpHydra.Get(api + "/list?type=film&limit=1", addheaders: AuthHeaders());
        }
        catch { }

        if (string.IsNullOrWhiteSpace(res))
            return false;

        res = res.TrimStart();

        return res.StartsWith("[", StringComparison.Ordinal) || res.StartsWith("{", StringComparison.Ordinal);
    }

    static string ApiFromFrontend(string frontend)
    {
        if (!Uri.TryCreate(frontend, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            return null;

        string[] parts = uri.Host.Split('.');

        if (parts.Length >= 3)
        {
            parts[0] = "api";
            return uri.Scheme + "://" + string.Join(".", parts);
        }

        return uri.Scheme + "://api." + uri.Host;
    }
    #endregion
}

