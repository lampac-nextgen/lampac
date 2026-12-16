using Microsoft.AspNetCore.Mvc;
using Shared.Attributes;
using System.Net.Http;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Web;
using Shared;
using Shared.Models.Templates;
using Shared.Services;

namespace CDNvideohub;

public class CDNvideohubController : BaseOnlineController<CDNvideohubSettings>
{
    static readonly HttpClient http2Client = FriendlyHttp.CreateHttp2Client();

    public CDNvideohubController() : base(ModInit.conf)
    {
        requestInitialization += () =>
        {
            if (init.httpversion == 2)
                httpHydra.RegisterHttp(http2Client);
        };
    }

    Task<RootObject> GetPlaylist(long kinopoisk_id)
        => httpHydra.Get<RootObject>($"{init.host}/api/v1/player/sv/playlist?pub={init.pub}&aggr=kp&id={kinopoisk_id}&inct=true");

    [HttpGet, Staticache(manually: true)]
    [Route("lite/cdnvideohub")]
    async public Task<ActionResult> Index(string title, string original_title, long kinopoisk_id, string t, short s = -1, bool rjson = false)
    {
        if (await IsRequestBlocked(rch: true))
            return badInitMsg;

    rhubFallback:
        var cache = await InvokeCacheResult<RootObject>($"cdnvideohub:view:v3:{init.host}:{init.pub}:{kinopoisk_id}", TimeSpan.FromHours(4), async e =>
        {
            var root = await GetPlaylist(kinopoisk_id);

            if (root?.items == null)
                return e.Fail("root", refresh_proxy: true);

            if (root.items.Length == 0)
                return e.Fail("video");

            // The catalogue is cached independently of the short-lived playback token.
            root.vt = null;
            return e.Success(root);
        });

        if (IsRhubFallback(cache))
            goto rhubFallback;

        return ContentTpl(cache, () =>
        {
            if (cache.Value.isSerial)
            {
                #region Сериал
                string defaultargs = $"&rjson={rjson}&kinopoisk_id={kinopoisk_id}&title={HttpUtility.UrlEncode(title)}&original_title={HttpUtility.UrlEncode(original_title)}";

                if (s == -1)
                {
                    #region Сезоны
                    var tpl = new SeasonTpl();
                    var hash = new HashSet<int>();

                    foreach (var video in cache.Value.items.OrderBy(i => i.season))
                    {
                        int season = video.season;

                        if (hash.Add(season))
                        {
                            tpl.Append(
                                $"{season} сезон",
                                $"{host}/lite/cdnvideohub?s={season}{defaultargs}",
                                season
                            );
                        }
                    }

                    return tpl;
                    #endregion
                }
                else
                {
                    #region Перевод
                    var vtpl = new VoiceTpl();
                    var tmpVoice = new HashSet<string>();

                    foreach (var video in cache.Value.items)
                    {
                        if (video.season != s)
                            continue;

                        string voice_studio = video.voiceStudio;
                        if (string.IsNullOrEmpty(voice_studio))
                            continue;

                        if (tmpVoice.Add(voice_studio))
                        {
                            if (string.IsNullOrEmpty(t))
                                t = voice_studio;

                            vtpl.Append(
                                voice_studio,
                                t == voice_studio,
                                $"{host}/lite/cdnvideohub?s={s}&t={HttpUtility.UrlEncode(voice_studio)}{defaultargs}"
                            );
                        }
                    }
                    #endregion

                    var etpl = new EpisodeTpl(vtpl);
                    var tmpEpisode = new HashSet<short>();

                    foreach (var video in cache.Value.items.OrderBy(i => i.episode))
                    {
                        if (video.season != s || video.voiceStudio != t)
                            continue;

                        string vkId = video.vkId;
                        if (string.IsNullOrEmpty(vkId))
                            continue;

                        short episode = video.episode;

                        if (tmpEpisode.Add(episode))
                        {
                            string link = $"{host}/lite/cdnvideohub/video.m3u8?vkId={HttpUtility.UrlEncode(vkId)}&kinopoisk_id={kinopoisk_id}&title={HttpUtility.UrlEncode(title)}";

                            etpl.Append(
                                $"{episode} серия",
                                title ?? original_title,
                                s,
                                episode,
                                link,
                                "call",
                                streamlink: accsArgs($"{link}&play=true"),
                                vast: init.vast
                            );
                        }
                    }

                    return etpl;
                }
                #endregion
            }
            else
            {
                #region Фильм
                var mtpl = new MovieTpl(title, original_title);

                foreach (var video in cache.Value.items)
                {
                    if (string.IsNullOrEmpty(video.vkId))
                        continue;

                    mtpl.Append(
                        string.IsNullOrEmpty(video.voiceStudio) ? video.voiceType : video.voiceStudio,
                        accsArgs($"{host}/lite/cdnvideohub/video.m3u8?vkId={HttpUtility.UrlEncode(video.vkId)}&kinopoisk_id={kinopoisk_id}&title={HttpUtility.UrlEncode(title)}"),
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
    [HttpGet, Staticache(manually: true)]
    [Route("lite/cdnvideohub/video.m3u8")]
    async public Task<ActionResult> Video(string vkId, string title, bool play, long kinopoisk_id = 0)
    {
        if (await IsRequestBlocked(rch: true, rch_check: false))
            return badInitMsg;

        if (rch != null)
        {
            if (rch.IsNotConnected())
            {
                if (init.rhub_fallback && play)
                    rch.Disabled();
                else
                    return Content(rch.connectionMsg, "application/json; charset=utf-8");
            }

            if (!play && rch.IsRequiredConnected())
                return Content(rch.connectionMsg, "application/json; charset=utf-8");

            if (rch.IsNotSupport(out string rch_error))
                return ShowError(rch_error);
        }

    rhubFallback:

        var cache = await InvokeCacheResult<string>(ipkey($"cdnvideohub:video:v3:{init.host}:{init.pub}:{kinopoisk_id}:{vkId}"), TimeSpan.FromMinutes(2), async e =>
        {
            if (string.IsNullOrWhiteSpace(vkId))
                return e.Fail("vkId");

            string url = $"{init.host}/api/v1/player/sv/video/{Uri.EscapeDataString(vkId)}";

            if (kinopoisk_id > 0)
            {
                // Fetch a fresh token via the same HTTP transport as the video request.
                var playlist = await GetPlaylist(kinopoisk_id);
                if (playlist?.items == null)
                    return e.Fail("playlist", refresh_proxy: true);

                if (!playlist.items.Any(item => item.vkId == vkId))
                    return e.Fail("vkId");

                if (string.IsNullOrWhiteSpace(playlist.vt))
                    return e.Fail("vt", refresh_proxy: true);

                url += $"?vt={HttpUtility.UrlEncode(playlist.vt)}";
            }

            var video = await httpHydra.Get<VideoResponse>(url);
            if (video == null)
                return e.Fail("video", refresh_proxy: true);

            if (!string.IsNullOrEmpty(video.status) && video.status != "STATUS_OK")
                return e.Fail("video status", refresh_proxy: true);

            // JSON deserialization decodes escaped ampersands without changing signed URLs.
            string hls = video.sources?.hlsUrl ?? video.hlsUrl;
            if (!Uri.TryCreate(hls, UriKind.Absolute, out var hlsUri) ||
                (hlsUri.Scheme != Uri.UriSchemeHttps && hlsUri.Scheme != Uri.UriSchemeHttp))
                return e.Fail("hls", refresh_proxy: true);

            return e.Success(hls);
        });

        if (IsRhubFallback(cache))
            goto rhubFallback;

        if (!cache.IsSuccess)
            return OnError(cache.ErrorMsg);

        string link = HostStreamProxy(cache.Value);

        if (play)
            return RedirectToPlay(link);

        return ContentTo(VideoTpl.ToJson(
            "play",
            link,
            title,
            vast: init.vast,
            httpContext: HttpContext,
            headers: init.streamproxy
                ? null
                : httpHeaders(init.host, init.headers_stream)
        ));
    }
    #endregion
}
