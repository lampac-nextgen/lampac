using Microsoft.AspNetCore.Mvc;
using Shared;
using Shared.Attributes;
using Shared.Models.Base;
using Shared.Models.SISI.Base;
using Shared.Services;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;

namespace Chaturbate;

public class ChaturbateController : BaseSisiController
{
    static readonly HttpClient http2Client = FriendlyHttp.CreateHttp2Client();

    public ChaturbateController() : base(ModInit.conf)
    {
        requestInitialization += () =>
        {
            if (init.httpversion == 2)
                httpHydra.RegisterHttp(http2Client);
        };
    }

    [HttpGet, Staticache]
    [Route("chu")]
    async public Task<ActionResult> Index(string search, string sort, int pg = 1)
    {
        if (!string.IsNullOrEmpty(search))
            return OnError("no search", false);

        if (await IsRequestBlocked(rch: true, rch_keepalive: -1))
            return badInitMsg;

    rhubFallback:
        var cache = await InvokeCacheResult($"Chaturbate:list:{sort}:{pg}", 5, jsonContext.ListPlaylistItem, async e =>
        {
            List<PlaylistItem> playlists = null;

            await httpHydra.GetSpan(ChaturbateTo.Uri(init.host, sort, pg), span =>
            {
                playlists = ChaturbateTo.Playlist("chu/potok", span);
            });

            if (playlists == null || playlists.Count == 0)
                return e.Fail("playlists", refresh_proxy: true);

            return e.Success(playlists);
        });

        if (IsRhubFallback(cache))
            goto rhubFallback;

        return PlaylistResult(cache, ChaturbateTo.Menu(host, sort));
    }


    [HttpGet]
    [Microsoft.AspNetCore.Mvc.ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [Route("chu/potok")]
    async public Task<ActionResult> Vidosik(string baba)
    {
        if (await IsRequestBlocked(rch: true))
            return badInitMsg;

        if (string.IsNullOrWhiteSpace(baba) || !System.Text.RegularExpressions.Regex.IsMatch(baba, @"\A[A-Za-z0-9_-]{1,64}\z"))
            return OnError("room", rcache: false, refresh_proxy: false, statusCode: 400);

        string url = ChaturbateTo.StreamLinksUri(init.host, baba);
    rhubFallback:
        // The CDN can bind the signed playlist to its first viewing session.
        // Resolve a new playlist for each playback request.
        Dictionary<string, string> streamLinks = null;
        await httpHydra.GetSpan(url, html =>
        {
            streamLinks = ChaturbateTo.StreamLinks(html);
        }, addheaders: HeadersModel.Init(("Cache-Control", "no-cache")));

        if (streamLinks == null || streamLinks.Count == 0)
        {
            if (IsRhubFallback())
                goto rhubFallback;
            return OnError("stream_links", rcache: false, refresh_proxy: false);
        }

        return OnResult(streamLinks);
    }
}
