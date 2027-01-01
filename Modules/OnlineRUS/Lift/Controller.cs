using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using Shared;
using Shared.Attributes;
using Shared.Models.Base;
using Shared.Models.Templates;
using Shared.Services;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Web;

namespace Lift;

public class LiftController : BaseOnlineController<ModuleConf>
{
    LiftInvoke oninvk;

    public LiftController() : base(ModInit.conf)
    {
        loadKitInitialization = (j, i, c) =>
        {
            if (j.ContainsKey("dash"))
                i.dash = c.dash;

            return i;
        };

        requestInitialization = () =>
        {
            oninvk = new LiftInvoke
            (
                host,
                "lite/lift",
                httpHydra,
                init,
                onstreamfile => HostStreamProxy(onstreamfile)
            );
        };
    }

    [HttpGet, Staticache(manually: true)]
    [Route("lite/lift")]
    async public Task<ActionResult> Index(
        long orid,
        string imdb_id,
        long kinopoisk_id,
        string title,
        string original_title,
        short s = -1,
        bool rjson = false,
        bool similar = false,
        bool checksearch = false,
        int year = 0,
        int serial = -1,
        string voice = null)
    {
        if (similar)
            return await RouteSearch(title, original_title, year, serial);

        if (await IsRequestBlocked(rch: true))
            return badInitMsg;

        string key = $"lift5:{init.dash}:{init.qualitys}:{orid}:{title}:{original_title}:{year}:{serial}";

        #region checksearch
        if (checksearch)
        {
            if (orid <= 0 && string.IsNullOrWhiteSpace(original_title) && string.IsNullOrWhiteSpace(title))
                return Content("{\"rch\":false}", "application/json; charset=utf-8");

            var check = await InvokeCacheResult<PlaylistModel>(key + ":check", 30,
                () => oninvk.Playlist(orid, title, original_title, year, serial),
                textJson: true);

            string badge = check.IsSuccess ? oninvk.Badge(check.Value) : null;

            if (string.IsNullOrWhiteSpace(badge))
                return Content("{\"rch\":false}", "application/json; charset=utf-8");

            return Content("{\"rch\":true,\"quality\":\"" + badge + "\"}", "application/json; charset=utf-8");
        }
        #endregion

        if (orid <= 0 && string.IsNullOrWhiteSpace(original_title) && string.IsNullOrWhiteSpace(title))
            return OnError();

    rhubFallback:
        var cache = await InvokeCacheResult<PlaylistModel>(key + ":view", 20,
            () => oninvk.Playlist(orid, title, original_title, year, serial),
            textJson: true);

        if (IsRhubFallback(cache))
            goto rhubFallback;

        return ContentTpl(cache, () => oninvk.Tpl(
            cache.Value,
            title,
            original_title,
            s,
            rjson,
            selectedVoice: voice,
            vast: init.vast,
            headers: init.streamproxy ? null : httpHeaders(init.host, init.headers_stream)
        ));
    }


    [HttpGet, Staticache(manually: true)]
    [Route("lite/lift-search")]
    async public Task<ActionResult> RouteSearch(string title, string original_title = null, int year = 0, int serial = -1)
    {
        if (string.IsNullOrWhiteSpace(title))
            return OnError();

        if (await IsRequestBlocked(rch: true))
            return badInitMsg;

    rhubFallback:
        var cache = await InvokeCacheResult<List<LiftItem>>($"lift5:search:{title}:{year}:{serial}", 40, textJson: true, onget: async e =>
        {
            var items = await oninvk.Search(title);

            if (items == null)
                return e.Fail("search", refresh_proxy: true);

            return e.Success(items);
        });

        if (IsRhubFallback(cache, safety: true))
            goto rhubFallback;

        return ContentTpl(cache, () =>
        {
            var stpl = new SimilarTpl(cache.Value.Count);

            foreach (var j in cache.Value)
            {
                if (j == null || j.id <= 0)
                    continue;

                string name = j.name ?? j.origin_name;

                stpl.Append(
                    name,
                    j.year > 0 ? j.year.ToString() : null,
                    j.quality,
                    $"{host}/lite/lift?orid={j.id}&title={HttpUtility.UrlEncode(name)}&original_title={HttpUtility.UrlEncode(j.origin_name ?? original_title)}&year={(j.year > 0 ? j.year : year)}&serial={serial}",
                    PosterApi.Size(j.poster)
                );
            }

            return stpl;
        });
    }
}

