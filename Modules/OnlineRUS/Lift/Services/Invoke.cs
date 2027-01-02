using Shared.Models.Base;
using Shared.Models.Templates;
using Shared.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;

namespace Lift;

public struct LiftInvoke
{
    #region LiftInvoke
    string Api => (string.IsNullOrWhiteSpace(init.apihost) ? init.host : init.apihost).TrimEnd('/');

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

    #region Playlist
    public async Task<PlaylistModel> Playlist(long orid, string title, string original_title, int year, int serial)
    {
        if (orid <= 0)
            orid = await FindLiftId(title, original_title, year, serial);
        if (orid <= 0)
            return null;

        var md = await httpHydra.Get<PlaylistModel>($"{Api}/playlist?id={orid}");
        if (md == null || md.franchise_id != orid)
            return null;

        Media first = md;
        if (md.seasons != null)
        {
            md.seasons = md.seasons.Where(s => s != null && s.season > 0 && s.episodes != null)
                .OrderBy(s => s.season).ToArray();
            first = md.seasons.SelectMany(s => s.episodes).FirstOrDefault(e => e?.dash != null || e?.hls != null);
        }

        if (first?.dash == null && first?.hls == null)
            return null;

        if (init.qualitys)
        {
            if (first.dash != null && (init.dash || first.hls == null))
                md.height = await DashHeight(first.dash);
            else
            {
                md.qualities = await HlsQualities(first.hls);
                md.height = md.qualities?.FirstOrDefault()?.height ?? 0;
            }
        }

        return md;
    }

    static bool ValidVoice(string name)
        => !string.IsNullOrWhiteSpace(name)
            && !string.Equals(name.Trim(), "delete", StringComparison.OrdinalIgnoreCase);

    #endregion

    #region Qualities
    async Task<List<Quality>> HlsQualities(string master)
    {
        if (string.IsNullOrWhiteSpace(master) || !master.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
            return null;

        string text = await DashProxy.FetchString(master, init);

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
                if (!Uri.TryCreate(new Uri(master), line, out var abs) || !DashProxy.Allowed(abs))
                {
                    pendingLabel = null;
                    continue;
                }

                list.Add(new Quality()
                {
                    label = pendingLabel,
                    url = abs.AbsoluteUri,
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

    async Task<int> DashHeight(string mpd)
    {
        string text = await DashProxy.FetchString(mpd, init);
        int height = 0;
        foreach (Match match in Regex.Matches(text ?? string.Empty, @"<Representation\b[^>]*>", RegexOptions.IgnoreCase))
        {
            int width = AttrInt(match.Value, "width");
            int h = AttrInt(match.Value, "height");
            if (h > 0)
                height = Math.Max(height, EffectiveHeight(width, h));
        }
        return height;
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

    public string Badge(PlaylistModel md)
    {
        if (md == null)
            return string.Empty;

        return md.height > 0 ? Label(md.height) : "720p";
    }

    static int EffectiveHeight(int width, int height)
    {
        int byWidth = width > 0 ? (int)Math.Round(width * 9.0 / 16.0) : 0;
        return Math.Max(height, byWidth);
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
    public ITplResult Tpl(PlaylistModel md, string title, string original_title, short s, bool rjson = false, IReadOnlyList<HeadersModel> headers = null, VastConf vast = null, string selectedVoice = null)
    {
        if (md == null)
            return default;

        if (md.seasons == null)
        {
            #region Фильм
            string dashUrl = string.IsNullOrEmpty(md.dash)
                ? null
                : DashProxy.ManifestUrl(host, md.dash);

            string stream = init.dash && dashUrl != null
                ? dashUrl
                : (string.IsNullOrEmpty(md.hls) ? dashUrl : md.hls);

            if (string.IsNullOrEmpty(stream))
                return default;

            var voices = md.audio?.names;
            if (stream == dashUrl && voices != null && voices.Any(ValidVoice))
            {
                var choices = new MovieTpl(title, original_title, voices.Length);
                var subs = BuildSubtitles(md.cc);
                for (int i = 0; i < voices.Length; i++)
                {
                    if (!ValidVoice(voices[i]))
                        continue;

                    string name = voices[i].Trim();
                    string audioLink = DashProxy.ManifestUrl(host, md.dash, i);
                    choices.Append(name, audioLink,
                        streamquality: BuildQualitys(null, audioLink, md.height),
                        subtitles: subs, voice_name: name, headers: headers, vast: vast);
                }
                return choices;
            }

            var mtpl = new MovieTpl(title, original_title, 1);

            var subtitles = BuildSubtitles(md.cc);
            var qualitys = BuildQualitys(md.qualities, stream == dashUrl ? dashUrl : null, md.height);

            string link = stream == dashUrl
                ? stream
                : onstreamfile.Invoke(stream.Replace("\\u0026", "&"));

            mtpl.Append(
                voices?.FirstOrDefault(ValidVoice) ?? "По умолчанию",
                link,
                streamquality: qualitys,
                subtitles: subtitles,
                voice_name: voices?.FirstOrDefault(ValidVoice) ?? "Lift",
                headers: headers,
                vast: vast
            );

            return mtpl;
            #endregion
        }

        #region Сериал
        if (md.seasons == null || md.seasons.Length == 0)
            return default;

        string enc_title = HttpUtility.UrlEncode(title);
        string enc_original_title = HttpUtility.UrlEncode(original_title);

        try
        {
            if (s == -1)
            {
                var tpl = new SeasonTpl(md.seasons.Length);

                foreach (var season in md.seasons)
                {
                    tpl.Append(
                        $"{season.season} сезон",
                        BuildSeasonLink(md.franchise_id, season.season, rjson, enc_title, enc_original_title),
                        season.season
                    );
                }

                return tpl;
            }

            var episodes = md.seasons.FirstOrDefault(i => i.season == s)?.episodes;

            if (episodes == null || episodes.Length == 0)
                return default;

            // A voice is identified by its name across a season, not by a
            // fixed index: different episodes can order their audio differently.
            var available = new List<string>();
            foreach (var ep in episodes)
            {
                if (ep?.dash == null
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
                    BuildSeasonLink(md.franchise_id, s, rjson, enc_title, enc_original_title)
                    + "&voice=" + HttpUtility.UrlEncode(name));

            var etpl = new EpisodeTpl(vtpl, episodes.Length);

            foreach (var episode in episodes)
            {
                if (episode == null || string.IsNullOrEmpty(episode.episode))
                    continue;

                string episodeDash = episode.dash;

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
                var qualitys = stream == dashUrl ? BuildQualitys(null, dashUrl, md.height) : null;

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

    string BuildSeasonLink(long orid, int season, bool rjson, string enc_title, string enc_original_title)
    {
        var sb = new StringBuilder(host).Append(route).Append("?s=").Append(season).Append("&orid=").Append(orid);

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
            if (DashProxy.Allowed(item?.url))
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

        var response = await httpHydra.Get<LiftSearchResponse>($"{Api}/search?q={HttpUtility.UrlEncode(title)}");
        return response?.items;
    }

    async Task<long> FindLiftId(string title, string original_title, int year, int serial)
    {
        string query = string.IsNullOrWhiteSpace(title) ? original_title : title;
        var item = Match(await Search(query), title, original_title, year, serial);
        if (item == null && !string.IsNullOrWhiteSpace(original_title) && original_title != query)
            item = Match(await Search(original_title), title, original_title, year, serial);

        return item?.id ?? 0;
    }

    static LiftItem Match(List<LiftItem> items, string title, string original_title, int year, int serial)
    {
        if (items == null)
            return null;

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
}
