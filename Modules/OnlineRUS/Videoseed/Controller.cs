using Microsoft.AspNetCore.Mvc;
using Microsoft.Playwright;
using Shared;
using Shared.Attributes;
using Shared.Models.Base;
using Shared.Models.Templates;
using Shared.PlaywrightCore;
using Shared.Services.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;

namespace Videoseed;

public class VideoseedController : BaseOnlineController
{
    public VideoseedController() : base(ModInit.conf) { }

    [HttpGet, Staticache(manually: true)]
    [Route("lite/videoseed")]
    async public Task<ActionResult> Index(string imdb_id, long kinopoisk_id, string title, string original_title, short year, short s = -1, bool rjson = false, short serial = -1, string voice = null)
    {
        if (PlaywrightBrowser.Status == PlaywrightStatus.disabled)
            return OnError();

        if (await IsRequestBlocked(rch: false))
            return badInitMsg;

        if (string.IsNullOrEmpty(init.token))
            return OnError();

        var cache = await InvokeCacheResult<Data>($"videoseed:view:{serial}:{kinopoisk_id}:{imdb_id}:{original_title}:{year}", TimeSpan.FromHours(4), async e =>
        {
            var data =
                await goSearch(serial, kinopoisk_id > 0, $"&kp={kinopoisk_id}") ??
                await goSearch(serial, !string.IsNullOrEmpty(imdb_id), $"&imdb={HttpUtility.UrlEncode(imdb_id)}") ??
                await goSearch(serial, !string.IsNullOrEmpty(original_title), $"&q={HttpUtility.UrlEncode(original_title)}&release_year_from={year - 1}&release_year_to={year + 1}");

            if (data == null)
                return e.Fail("search_data", refresh_proxy: true);

            if (data?.seasons == null && string.IsNullOrEmpty(data?.iframe))
                return e.Fail("empty_embed", refresh_proxy: true);

            return e.Success(data);
        });

        return ContentTpl(cache, () =>
        {
            if (cache.Value.seasons != null)
            {
                #region Сериал
                string enc_title = HttpUtility.UrlEncode(title);
                string enc_original_title = HttpUtility.UrlEncode(original_title);
                string enc_imdb_id = HttpUtility.UrlEncode(imdb_id);
                string serialQuery = $"rjson={rjson}&kinopoisk_id={kinopoisk_id}&imdb_id={enc_imdb_id}&title={enc_title}&original_title={enc_original_title}&year={year}&serial=1";

                if (s == -1)
                {
                    var tpl = new SeasonTpl(cache.Value.seasons.Count);

                    foreach (var season in cache.Value.seasons
                        .OrderBy(i => SortNumber(i.Key))
                        .ThenBy(i => i.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        tpl.Append(
                            $"{season.Key} сезон",
                            $"{host}/lite/videoseed?{serialQuery}&s={season.Key}",
                            season.Key
                        );
                    }

                    return tpl;
                }
                else
                {
                    var season = cache.Value.seasons
                        .FirstOrDefault(i => i.Key == s.ToString() || SortNumber(i.Key) == s)
                        .Value;

                    var videos = season?.videos;
                    if (videos == null || videos.Count == 0)
                        return default;

                    string seasonLink = $"{host}/lite/videoseed?{serialQuery}&s={s}";
                    var episodeVoices = videos.ToDictionary(
                        i => i.Key,
                        i => EpisodeVoices(i.Value),
                        StringComparer.OrdinalIgnoreCase
                    );

                    var voices = episodeVoices.Values.SelectMany(i => i)
                        .GroupBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
                        .Select(i => i.First())
                        .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    var labels = voices.GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(i => i.Key, i => i.Count(), StringComparer.OrdinalIgnoreCase);

                    string selectedId = null;
                    if (!string.IsNullOrEmpty(voice))
                    {
                        var selected = voices.FirstOrDefault(i => string.Equals(i.Id, voice, StringComparison.OrdinalIgnoreCase));
                        if (string.IsNullOrEmpty(selected.Id))
                        {
                            // Compatibility with previously saved short-name links.
                            var matches = voices.Where(i => string.Equals(i.Name, voice, StringComparison.OrdinalIgnoreCase)).ToList();
                            if (matches.Count != 1)
                                return default;

                            selected = matches[0];
                        }

                        selectedId = selected.Id;
                    }

                    VoiceTpl vtpl = null;
                    if (voices.Count > 0)
                    {
                        if (string.IsNullOrEmpty(selectedId))
                        {
                            var first = videos.OrderBy(i => SortNumber(i.Key))
                                .ThenBy(i => i.Key, StringComparer.OrdinalIgnoreCase).First().Value;
                            selectedId = voices.FirstOrDefault(i => i.Id == first?.translations_id).Id
                                ?? voices.FirstOrDefault(i => string.Equals(i.Name, first?.short_translation, StringComparison.OrdinalIgnoreCase)).Id
                                ?? voices[0].Id;
                        }

                        vtpl = new VoiceTpl(voices.Count);

                        foreach (var item in voices)
                        {
                            string label = labels[item.Name] > 1 ? $"{item.Name} ({item.Id})" : item.Name;
                            vtpl.Append(label, string.Equals(selectedId, item.Id, StringComparison.OrdinalIgnoreCase),
                                $"{seasonLink}&voice={HttpUtility.UrlEncode(item.Id)}");
                        }
                    }

                    var etpl = new EpisodeTpl(vtpl, videos.Count);

                    foreach (var video in videos
                        .OrderBy(i => SortNumber(i.Key))
                        .ThenBy(i => i.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        if (video.Value == null)
                            continue;

                        string selectedIframe = video.Value.iframe;
                        string linkVoice = null;
                        string linkLabel = null;
                        string displayVoice = null;

                        if (!string.IsNullOrEmpty(selectedId))
                        {
                            var variants = episodeVoices[video.Key];
                            var translation = variants.FirstOrDefault(i => string.Equals(i.Id, selectedId, StringComparison.OrdinalIgnoreCase));
                            if (string.IsNullOrEmpty(translation.Iframe))
                                continue;

                            selectedIframe = translation.Iframe;
                            var menuVoice = voices.First(i => string.Equals(i.Id, selectedId, StringComparison.OrdinalIgnoreCase));
                            displayVoice = labels[menuVoice.Name] > 1 ? $"{menuVoice.Name} ({menuVoice.Id})" : menuVoice.Name;

                            // An iframe can contain several streams even with default_audio_id.
                            // Never pick the first stream when another translation is requested.
                            if (variants.Count > 1 || (!string.IsNullOrEmpty(voice) && !string.Equals(translation.Id, video.Value.translations_id, StringComparison.OrdinalIgnoreCase)))
                            {
                                linkLabel = translation.FullName;
                                if (variants.Count(i => string.Equals(i.Name, translation.Name, StringComparison.OrdinalIgnoreCase)) == 1)
                                    linkVoice = translation.Name;
                            }
                        }

                        if (string.IsNullOrEmpty(selectedIframe))
                            continue;

                        string link = $"{host}/lite/videoseed/video/{AesTo.Encrypt(selectedIframe)}";
                        if (!string.IsNullOrEmpty(linkLabel))
                            link += $"?voiceLabel={HttpUtility.UrlEncode(linkLabel)}";
                        if (!string.IsNullOrEmpty(linkVoice))
                            link += (link.Contains('?') ? "&" : "?") + $"voice={HttpUtility.UrlEncode(linkVoice)}";
                        link = accsArgs(link);

                        string streamlink = link + (link.Contains('?') ? "&play=true" : "?play=true");

                        etpl.Append(
                            $"{video.Key} серия",
                            title ?? original_title,
                            s,
                            video.Key,
                            link + "#.m3u8",
                            "call",
                            streamlink: streamlink,
                            voice_name: displayVoice,
                            vast: init.vast
                        );
                    }

                    return etpl;
                }
                #endregion
            }
            else
            {
                #region Фильм
                var mtpl = new MovieTpl(title, original_title, 1);

                if (cache.Value.translation_iframe?.Count > 0)
                {
                    foreach (var translation in cache.Value.translation_iframe)
                    {
                        string translationVoice = translation.Value.short_name;

                        mtpl.Append(
                            translationVoice ?? translation.Value.name ?? translation.Key,
                            accsArgs($"{host}/lite/videoseed/video/{AesTo.Encrypt(cache.Value.iframe)}") + $"&voice={HttpUtility.UrlEncode(translationVoice)}" + "#.m3u8",
                            "call",
                            vast: init.vast
                        );
                    }
                }
                else
                {
                    mtpl.Append(
                        "По-умолчанию",
                        accsArgs($"{host}/lite/videoseed/video/{AesTo.Encrypt(cache.Value.iframe)}") + "#.m3u8",
                        "call",
                        vast: init.vast
                    );
                }

                return mtpl;
                #endregion
            }
        });
    }

    #region Video
    [HttpGet]
    [Route("lite/videoseed/video/{*iframe}")]
    async public Task<ActionResult> Video(string iframe, string voice, bool play = false, string voiceLabel = null)
    {
        if (await IsRequestBlocked(rch: false))
            return badInitMsg;

        iframe = AesTo.Decrypt(iframe);
        if (string.IsNullOrEmpty(iframe))
            return OnError();

        var cache = await InvokeCacheResult<string>($"videoseed:video:{iframe}:{proxyManager?.CurrentProxyIp}", 20, async e =>
        {
            var headers = httpHeaders(init);

            try
            {
                using (var browser = new PlaywrightBrowser(init.priorityBrowser))
                {
                    var page = await browser.NewPageAsync(init.plugin, proxy: proxy_data, headers: headers?.ToDictionary()).ConfigureAwait(false);
                    if (page == null)
                        return e.Fail("page");

                    await page.RouteAsync("**/*", async route =>
                    {
                        try
                        {
                            if (route.Request.Url.Contains("videoseed.tv"))
                            {
                                await route.FulfillAsync(new RouteFulfillOptions
                                {
                                    Body = PlaywrightBase.IframeHtml(iframe)
                                });
                            }
                            else if (route.Request.Url == iframe)
                            {
                                string html = null;
                                await route.ContinueAsync();

                                var response = await page.WaitForResponseAsync(route.Request.Url);
                                if (response != null)
                                    html = await response.TextAsync();

                                browser.SetPageResult(html);
                                return;
                            }
                            else
                            {
                                await route.ContinueAsync();
                            }
                        }
                        catch (System.Exception ex)
                        {
                            Serilog.Log.Error(ex, "{Class} {CatchId}", "Videoseed", "id_m1o18qjn");
                        }
                    });

                    PlaywrightBase.GotoAsync(page, "https://videoseed.tv");

                    string html = await browser.WaitPageResult().ConfigureAwait(false);
                    if (html == null)
                        return e.Fail("wait_page_result", refresh_proxy: true);

                    string file = Regex.Match(html, "Playerjs\\(\"([^\"]+)").Groups[1].Value;
                    if (string.IsNullOrEmpty(file) || file.Length <= 2)
                        return e.Fail("playerjs_file", refresh_proxy: true);

                    string cleaned = Regex.Replace(file.Substring(2), @"\|\|\|[^=\|]+==", string.Empty);
                    if (cleaned.Contains("|||"))
                        cleaned = Regex.Replace(cleaned, @"\|\|\|[^=\|]+==", string.Empty);

                    string json = CrypTo.DecodeBase64(cleaned);
                    if (string.IsNullOrEmpty(json) || !json.Contains(".m3u8"))
                        return e.Fail("json");

                    return e.Success(json);
                }
            }
            catch
            {
                return e.Fail("exception");
            }
        });

        if (!cache.IsSuccess)
            return OnError(cache.ErrorMsg);

        string location;

        if (!string.IsNullOrEmpty(voiceLabel))
        {
            location = ExactVoiceLocation(cache.Value, voiceLabel);
            if (string.IsNullOrEmpty(location) && !string.IsNullOrEmpty(voice))
                location = ExactVoiceLocation(cache.Value, voice);

            if (string.IsNullOrEmpty(location))
                return OnError("voice_location");
        }
        else if (!string.IsNullOrEmpty(voice))
        {
            location = Regex.Match(
                cache.Value,
                "\\{" + Regex.Escape(voice) + "\\} ?(https?://[^\\;\\{\"\n\r\t ]+\\.m3u8)",
                RegexOptions.IgnoreCase
            ).Groups[1].Value;

            if (string.IsNullOrEmpty(location))
                return OnError("voice_location");
        }
        else
        {
            location = Regex.Match(cache.Value, "(https?://[^\\;\\{\"\n\r\t ]+\\.m3u8)").Groups[1].Value;
        }

        if (string.IsNullOrEmpty(location))
            return OnError("location");

        string referer = Regex.Match(iframe, "(^https?://[^/]+)").Groups[1].Value;
        var headers_stream = httpHeaders(init.host, HeadersModel.JoinReadOnly(HeadersModel.Init("referer", referer), init.headers_stream));
        string stream = HostStreamProxy(location, headers: headers_stream);

        if (play)
            return RedirectToPlay(stream);

        return ContentTo(VideoTpl.ToJson(
            "play",
            stream,
            "auto",
            vast: init.vast,
            httpContext: HttpContext
        ));
    }
    #endregion

    #region goSearch
    async Task<Data> goSearch(short serial, bool isOk, string arg)
    {
        if (!isOk)
            return null;

        var root = await httpHydra.Get<Root>($"{init.apihost}/apiv2.php?item={(serial == 1 ? "serial" : "movie")}&token={init.token}" + arg, safety: true);

        if (root?.data == null || root.data.Count == 0 || root.status == "error")
        {
            proxyManager?.Refresh();
            return null;
        }

        bool exactId = arg.StartsWith("&kp=", StringComparison.OrdinalIgnoreCase)
            || arg.StartsWith("&imdb=", StringComparison.OrdinalIgnoreCase)
            || arg.StartsWith("&tmdb=", StringComparison.OrdinalIgnoreCase);

        if (serial == 1 && exactId && root.data.Count > 1)
            return MergeSerialData(root.data);

        return root.data.FirstOrDefault();
    }
    #endregion

    #region SerialData
    static Data MergeSerialData(List<Data> items)
    {
        if (items == null || items.Count == 0)
            return null;

        if (items.Count == 1)
            return items[0];

        var merged = new Data
        {
            seasons = new Dictionary<string, Season>(StringComparer.OrdinalIgnoreCase),
            translation_iframe = new Dictionary<string, Translation>(StringComparer.OrdinalIgnoreCase)
        };

        foreach (var item in items)
        {
            if (item == null)
                continue;

            if (string.IsNullOrEmpty(merged.iframe) && !string.IsNullOrEmpty(item.iframe))
                merged.iframe = item.iframe;

            if (item.total_videos > merged.total_videos)
                merged.total_videos = item.total_videos;

            MergeTranslations(merged.translation_iframe, item.translation_iframe);

            if (item.seasons == null)
                continue;

            foreach (var seasonPair in item.seasons)
            {
                if (seasonPair.Value == null)
                    continue;

                if (!merged.seasons.TryGetValue(seasonPair.Key, out var targetSeason))
                {
                    targetSeason = new Season
                    {
                        total_videos = seasonPair.Value.total_videos,
                        videos = new Dictionary<string, Episode>(StringComparer.OrdinalIgnoreCase),
                        translation_iframe = new Dictionary<string, Translation>(StringComparer.OrdinalIgnoreCase)
                    };

                    merged.seasons[seasonPair.Key] = targetSeason;
                }
                else if (seasonPair.Value.total_videos > targetSeason.total_videos)
                {
                    targetSeason.total_videos = seasonPair.Value.total_videos;
                }

                MergeTranslations(targetSeason.translation_iframe, seasonPair.Value.translation_iframe);

                if (seasonPair.Value.videos == null)
                    continue;

                foreach (var videoPair in seasonPair.Value.videos)
                {
                    if (videoPair.Value == null)
                        continue;

                    if (!targetSeason.videos.TryGetValue(videoPair.Key, out var targetEpisode) || targetEpisode == null)
                    {
                        targetSeason.videos[videoPair.Key] = videoPair.Value;
                        continue;
                    }

                    MergeEpisode(targetEpisode, videoPair.Value);
                }
            }
        }

        if (merged.seasons.Count == 0)
            merged.seasons = null;

        if (merged.translation_iframe.Count == 0)
            merged.translation_iframe = null;

        return merged;
    }

    static void MergeEpisode(Episode target, Episode source)
    {
        if (target == null || source == null)
            return;

        AddEpisodeTranslation(target, target);
        AddEpisodeTranslation(target, source);

        if (string.IsNullOrEmpty(target.iframe) && !string.IsNullOrEmpty(source.iframe))
            target.iframe = source.iframe;

        if (string.IsNullOrEmpty(target.translations_id) && !string.IsNullOrEmpty(source.translations_id))
            target.translations_id = source.translations_id;

        if (string.IsNullOrEmpty(target.short_translation) && !string.IsNullOrEmpty(source.short_translation))
            target.short_translation = source.short_translation;

        if (source.translation_iframe?.Count > 0)
        {
            target.translation_iframe ??= new Dictionary<string, Translation>(StringComparer.OrdinalIgnoreCase);
            MergeTranslations(target.translation_iframe, source.translation_iframe);
        }
    }

    static void AddEpisodeTranslation(Episode target, Episode source)
    {
        if (target == null || source == null || string.IsNullOrEmpty(source.iframe))
            return;

        string voiceName = source.short_translation;
        if (string.IsNullOrWhiteSpace(voiceName))
            return;

        target.translation_iframe ??= new Dictionary<string, Translation>(StringComparer.OrdinalIgnoreCase);
        string id = source.translations_id;
        if (!string.IsNullOrEmpty(id) &&
            (target.translation_iframe.Values.Any(i => TranslationId(i?.iframe) == id) ||
             source.translation_iframe?.Values.Any(i => TranslationId(i?.iframe) == id) == true))
            return;

        string key = string.IsNullOrEmpty(id) ? voiceName : $"{voiceName} ({id})";
        if (!target.translation_iframe.ContainsKey(key))
        {
            string iframe = source.iframe;
            if (!string.IsNullOrEmpty(id) && string.IsNullOrEmpty(TranslationId(iframe)))
                iframe += (iframe.Contains('?') ? "&" : "?") + $"default_audio_id={HttpUtility.UrlEncode(id)}";

            target.translation_iframe[key] = new Translation
            {
                name = voiceName,
                short_name = voiceName,
                iframe = iframe
            };
        }
    }

    static void MergeTranslations(Dictionary<string, Translation> target, Dictionary<string, Translation> source)
    {
        if (target == null || source == null)
            return;

        foreach (var pair in source)
        {
            if (pair.Value == null)
                continue;

            if (!target.TryGetValue(pair.Key, out var current) || current == null)
            {
                target[pair.Key] = pair.Value;
                continue;
            }

            if (string.IsNullOrEmpty(current.name) && !string.IsNullOrEmpty(pair.Value.name))
                current.name = pair.Value.name;

            if (string.IsNullOrEmpty(current.short_name) && !string.IsNullOrEmpty(pair.Value.short_name))
                current.short_name = pair.Value.short_name;

            if (string.IsNullOrEmpty(current.iframe) || pair.Value.count > current.count)
            {
                if (!string.IsNullOrEmpty(pair.Value.iframe))
                    current.iframe = pair.Value.iframe;
            }

            if (pair.Value.count > current.count)
                current.count = pair.Value.count;
        }
    }

    static string TranslationId(string iframe)
    {
        return Uri.TryCreate(iframe, UriKind.Absolute, out var uri)
            ? HttpUtility.ParseQueryString(uri.Query)["default_audio_id"]
            : null;
    }

    static List<(string Id, string Name, string FullName, string Iframe)> EpisodeVoices(Episode episode)
    {
        var result = new List<(string Id, string Name, string FullName, string Iframe)>();
        if (episode == null)
            return result;

        if (episode.translation_iframe != null)
        {
            foreach (var pair in episode.translation_iframe)
            {
                var translation = pair.Value;
                if (string.IsNullOrEmpty(translation?.iframe))
                    continue;

                string name = translation.short_name ?? translation.name ?? pair.Key;
                string fullName = translation.name ?? pair.Key;
                string id = TranslationId(translation.iframe) ?? ("name:" + fullName);
                if (!string.IsNullOrEmpty(name) && !result.Any(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase)))
                    result.Add((id, name, fullName, translation.iframe));
            }
        }

        if (!string.IsNullOrEmpty(episode.short_translation) && !string.IsNullOrEmpty(episode.iframe))
        {
            string id = episode.translations_id;
            if (string.IsNullOrEmpty(id))
                id = result.FirstOrDefault(i => string.Equals(i.Name, episode.short_translation, StringComparison.OrdinalIgnoreCase)).Id
                    ?? ("name:" + episode.short_translation);

            if (!result.Any(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase)))
                result.Add((id, episode.short_translation, episode.short_translation, episode.iframe));
        }

        return result;
    }

    static string ExactVoiceLocation(string json, string voice)
    {
        if (string.IsNullOrEmpty(voice))
            return null;

        var matches = Regex.Matches(json,
            "\\{" + Regex.Escape(voice) + "\\} ?(https?://[^\\;\\{\"\n\r\t ]+\\.m3u8)",
            RegexOptions.IgnoreCase).Cast<Match>()
            .Select(i => i.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .Take(2)
            .ToList();

        return matches.Count == 1 ? matches[0] : null;
    }
    #endregion

    static int SortNumber(string value)
    {
        if (int.TryParse(value, out int number))
            return number;

        var match = Regex.Match(value ?? string.Empty, "[0-9]+");
        return match.Success && int.TryParse(match.Value, out number)
            ? number
            : int.MaxValue;
    }
}
