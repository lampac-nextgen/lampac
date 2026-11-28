using Jint;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Newtonsoft.Json.Linq;
using Shared.Attributes;
using Shared.Models;
using Shared.Models.Events;
using Shared.Models.SISI;
using Shared.Models.SISI.Base;
using Shared.Models.SISI.OnResult;
using Shared.Services;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Shared;

public class BaseSisiController : BaseSisiController<SisiSettings>
{
    public BaseSisiController(SisiSettings init) : base(init) { }
}

public class BaseSisiController<T> : BaseController where T : BaseSettings, ICloneable
{
    #region static
    static readonly IReadOnlyList<MenuItem> emptyMenu = Array.Empty<MenuItem>();
    public static readonly SisiJsonContext jsonContext = SisiJsonContext.Default;

    static readonly JsonWriterOptions jsonWriterOptions = new JsonWriterOptions
    {
        Indented = false,
        SkipValidation = true
    };
    #endregion

    #region RchClient
    RchClient _rch = null;

    public RchClient rch
    {
        get
        {
            if (_rch == null && init != null && CoreInit.conf.rch.enable)
            {
                if (init.rhub || init.rchstreamproxy != null || CoreInit.conf.rch.requiredConnected)
                    _rch = new RchClient(HttpContext, host, init, requestInfo);
            }

            return _rch;
        }
    }
    #endregion

    #region HttpHydra
    HttpHydra _httpHydra = null;

    public HttpHydra httpHydra
    {
        get
        {
            if (_httpHydra == null && init != null)
                _httpHydra = new HttpHydra(init, httpHeaders(init), requestInfo, rch, proxy);

            return _httpHydra;
        }
    }
    #endregion

    #region proxyManager
    ProxyManager _proxyManager = null;

    public ProxyManager proxyManager
    {
        get
        {
            if (_proxyManager == null && init != null && (init.useproxy || init.useproxystream))
                _proxyManager = new ProxyManager(init, rch);

            return _proxyManager;
        }
    }
    #endregion

    #region proxy
    WebProxy _proxy = null;

    public WebProxy proxy
        => _proxy ??= proxyManager?.Get();
    #endregion

    #region proxy_data
    public (string ip, string username, string password) _proxy_data = default;

    public (string ip, string username, string password) proxy_data
    {
        get
        {
            if (_proxy_data.ip == default && proxyManager != null)
                _proxy_data = proxyManager.BaseGet().data;

            return _proxy_data;
        }
    }
    #endregion

    public T init { get; private set; }

    private string routeCacheKey;

    BaseSettings baseconf { get; set; }

    public Func<JObject, T, T, T> loadKitInitialization { get; set; }

    public Action requestInitialization { get; set; }

    public Func<ValueTask> requestInitializationAsync { get; set; }

    public BaseSisiController(T init)
    {
        if (init != default)
            Initialization(init);
    }

    public void Initialization(T init)
    {
        if (baseconf != default)
            return;

        baseconf = init;
        this.init = (T)init.Clone();
        this.init.IsCloneable = true;
        routeCacheKey = EventListener.SisiRoute?.Invoke(this.init);
    }


    #region IsRequestBlocked
    public ValueTask<bool> IsRequestBlocked(T init, bool? rch = null, int? rch_keepalive = null, bool rch_check = true)
    {
        Initialization(init);
        return IsRequestBlocked(rch, rch_keepalive, rch_check);
    }

    public ValueTask<bool> IsRequestBlocked(bool? rch = null, int? rch_keepalive = null, bool rch_check = true)
    {
        if (IsLoadKit(init))
        {
            if (loadKitInitialization != null)
                init = loadKit(init, loadKitInitialization);
            else
                init = loadKit(init);
        }

        requestInitialization?.Invoke();

        if (EventListener.BadInitialization != null)
        {
            var em = new EventBadInitialization(init, rch, requestInfo, host, HttpContext.Request, HttpContext);

            foreach (Func<EventBadInitialization, ActionResult> handler in EventListener.BadInitialization.GetInvocationList())
            {
                badInitMsg = handler(em);
                if (badInitMsg != null)
                    return ValueTask.FromResult(true);
            }
        }

        if (requestInitializationAsync != null || EventListener.BadInitializationAsync != null || IsOverridehost(init))
            return IsRequestBlockedAsync(rch, rch_keepalive, rch_check);

        return ValueTask.FromResult(IsRequestBlockedRchOrDisable(rch, rch_check));
    }

    async ValueTask<bool> IsRequestBlockedAsync(bool? rch = null, int? rch_keepalive = null, bool rch_check = true)
    {
        if (requestInitializationAsync != null)
            await requestInitializationAsync.Invoke();

        if (EventListener.BadInitializationAsync != null)
        {
            var em = new EventBadInitialization(init, rch, requestInfo, host, HttpContext.Request, HttpContext);

            foreach (Func<EventBadInitialization, Task<ActionResult>> handler in EventListener.BadInitializationAsync.GetInvocationList())
            {
                badInitMsg = await handler(em);
                if (badInitMsg != null)
                    return true;
            }
        }

        if (IsOverridehost(init))
        {
            var overridehost = await InvokeOverridehost(init);
            if (overridehost != null)
            {
                badInitMsg = overridehost;
                return true;
            }
        }

        return IsRequestBlockedRchOrDisable(rch, rch_check);
    }

    bool IsRequestBlockedRchOrDisable(bool? rch = null, bool rch_check = true)
    {
        if (!init.enable || init.rip)
        {
            badInitMsg = OnError("disable", rcache: false, statusCode: 403);
            return true;
        }

        if (NoAccessGroup(init, out string error_msg))
        {
            badInitMsg = OnError(error_msg, rcache: false, statusCode: 401);
            return true;
        }

        if (init.workinghours != null && !init.workinghours.Contains(DateTime.UtcNow.Hour))
        {
            badInitMsg = new JsonResult(new { accsdb = true, msg = "Временно недоступен, попробуйте через несколько часов" });
            return true;
        }

        if (rch != null)
        {
            if ((bool)rch)
            {
                if (init.rhub && !CoreInit.conf.rch.enable)
                {
                    badInitMsg = OnError(RchClient.ErrorMsg, rcache: false);
                    return true;
                }

                if (rch_check && this.rch != null)
                {
                    if (this.rch.IsNotConnected())
                    {
                        badInitMsg = Content(this.rch.connectionMsg, "application/json; charset=utf-8");
                        return true;
                    }

                    if (this.rch.IsNotSupport(out string rch_error))
                    {
                        badInitMsg = OnError(rch_error, rcache: false);
                        return true;
                    }
                }
            }
            else
            {
                if (init.rhub)
                {
                    badInitMsg = OnError(RchClient.ErrorMsg, rcache: false);
                    return true;
                }
            }
        }

        if (rch_check && this.rch != null && this.rch.IsRequiredConnected())
        {
            badInitMsg = Content(this.rch.connectionMsg, "application/json; charset=utf-8");
            return true;
        }

        return IsCacheError(init, this.rch);
    }
    #endregion

    #region OnError
    public ActionResult OnError(int statusCode = 503, bool refresh_proxy = false)
        => OnError(string.Empty, statusCode, refresh_proxy);

    public ActionResult OnError(string msg, int statusCode, bool refresh_proxy = false)
        => OnError(msg, true, refresh_proxy, statusCode);

    public ActionResult OnError(string msg, bool rcache = true, bool refresh_proxy = true, int statusCode = 503)
    {
        var model = new OnErrorResult(msg);

        if (rcache && _rch?.enable != true)
        {
            string ekey = ResponseCache.ErrorKey(HttpContext);
            if (ekey != null)
                memoryCache.Set(ekey, model, DateTime.Now.AddSeconds(15));
        }

        if (refresh_proxy && _rch?.enable != true)
            proxyManager?.Refresh();

        HttpContext.Response.StatusCode = statusCode;
        return Json(model);
    }
    #endregion

    #region PlaylistResult
    public ActionResult PlaylistResult(CacheResult<Channel> cache)
    {
        if (!cache.IsSuccess)
            return OnError(cache.ErrorMsg);

        var ch = cache.Value;

        return PlaylistResult(
            ch.list,
            cache.ISingleCache,
            ch.menu,
            ch.total_pages
        );
    }

    public ActionResult PlaylistResult(CacheResult<List<PlaylistItem>> cache, IReadOnlyList<MenuItem> menu = null, int total_pages = 0)
    {
        if (!cache.IsSuccess)
            return OnError(cache.ErrorMsg);

        return PlaylistResult(
            cache.Value,
            cache.ISingleCache,
            menu,
            total_pages
        );
    }

    public ActionResult PlaylistResult(IReadOnlyList<PlaylistItem> playlists, bool singleCache, IReadOnlyList<MenuItem> menu, int total_pages = 0)
    {
        if (playlists == null || playlists.Count == 0)
            return OnError("playlists", false);

        var headers_stream = HeadersModel.InitOrNull(init.headers_stream);
        var headers_image = httpHeaders(init.host, HeadersModel.InitOrNull(init.headers_image));

        if (EventListener.SisiPlaylistResult != null)
        {
            var em = new EventSisiPlaylistResult(this, init, HttpContext, playlists, singleCache, menu, total_pages, headers_stream, headers_image);

            foreach (Func<EventSisiPlaylistResult, ActionResult> handler in EventListener.SisiPlaylistResult.GetInvocationList())
            {
                var eventResult = handler(em);
                if (eventResult != null)
                    return eventResult;
            }
        }

        Response.ContentType = "application/json; charset=utf-8";
        Response.Headers.CacheControl = "no-cache";

        using (var writer = new Utf8JsonWriter(
            BodyWriter,
            jsonWriterOptions
        ))
        {
            writer.WriteStartObject();
            writer.WriteNumber("count"u8, playlists.Count);
            writer.WriteNumber("total_pages"u8, total_pages);

            #region menu
            writer.WritePropertyName("menu"u8);
            writer.WriteStartArray();

            foreach (var item in menu ?? emptyMenu)
            {
                writer.WriteStartObject();

                if (item.title != null)
                    writer.WriteString("title"u8, item.title);

                if (item.search_on != null)
                    writer.WriteString("search_on"u8, item.search_on);

                if (item.playlist_url != null)
                    writer.WriteString("playlist_url"u8, item.playlist_url);

                if (item.submenu is { Count: > 0 })
                {
                    writer.WritePropertyName("submenu"u8);
                    writer.WriteStartArray();

                    foreach (var subItem in item.submenu)
                    {
                        writer.WriteStartObject();

                        if (subItem.title != null)
                            writer.WriteString("title"u8, subItem.title);

                        if (subItem.playlist_url != null)
                            writer.WriteString("playlist_url"u8, subItem.playlist_url);

                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            #endregion

            #region playlists
            writer.WritePropertyName("list"u8);
            writer.WriteStartArray();

            foreach (var pl in playlists)
            {
                string video = pl.video.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? pl.video
                    : $"{host}/{pl.video}";

                if (!video.Contains(host, StringComparison.OrdinalIgnoreCase))
                    video = HostStreamProxy(video, headers_stream);

                writer.WriteStartObject();

                writer.WriteString("video"u8, video);

                if (pl.name != null)
                    writer.WriteString("name"u8, pl.name);

                if (pl.picture != null)
                    writer.WriteString("picture"u8, PictureUrl(pl.picture, 0, headers_image));

                if (pl.preview != null)
                {
                    if (init.streamproxy_preview)
                        writer.WriteString("preview"u8, HostStreamProxy(pl.preview, headers_stream, force_streamproxy: true));
                    else
                        writer.WriteString("preview"u8, pl.preview);
                }

                if (pl.quality != null)
                    writer.WriteString("quality"u8, pl.quality);

                if (pl.time != null)
                    writer.WriteString("time"u8, pl.time);

                if (pl.myarg != null)
                    writer.WriteString("myarg"u8, pl.myarg);

                writer.WriteBoolean("json"u8, pl.json);
                writer.WriteBoolean("related"u8, pl.related);

                #region model
                if (pl.model != null)
                {
                    writer.WritePropertyName("model"u8);
                    writer.WriteStartObject();

                    if (pl.model.uri != null)
                        writer.WriteString("uri"u8, pl.model.uri);

                    if (pl.model.name != null)
                        writer.WriteString("name"u8, pl.model.name);

                    writer.WriteEndObject();
                }
                #endregion

                #region qualitys
                if (pl.qualitys != null)
                {
                    writer.WritePropertyName("qualitys"u8);
                    writer.WriteStartObject();

                    foreach (var quality in pl.qualitys)
                        writer.WriteString(quality.Key, quality.Value);

                    writer.WriteEndObject();
                }
                #endregion

                #region bookmark
                if (pl.bookmark != null)
                {
                    writer.WritePropertyName("bookmark"u8);
                    writer.WriteStartObject();

                    if (pl.bookmark.uid != null)
                        writer.WriteString("uid"u8, pl.bookmark.uid);

                    if (pl.bookmark.site != null)
                        writer.WriteString("site"u8, pl.bookmark.site);

                    if (pl.bookmark.image != null)
                        writer.WriteString("image"u8, pl.bookmark.image);

                    if (pl.bookmark.href != null)
                        writer.WriteString("href"u8, pl.bookmark.href);

                    writer.WriteEndObject();
                }
                #endregion

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            #endregion

            writer.WriteEndObject();
        }

        if (StatiCacheDisabled)
            HttpContext.Features.Set(new StatiCacheEntry(default, false));

        return _emptyResult;
    }
    #endregion

    #region OnResult
    public ActionResult OnResult(CacheResult<Dictionary<string, string>> cache)
    {
        if (!cache.IsSuccess)
            return OnError(cache.ErrorMsg);

        return OnResult(cache.Value);
    }

    public ActionResult OnResult(Dictionary<string, string> stream_links)
        => OnResult(new StreamItem() { qualitys = stream_links });

    public ActionResult OnResult(CacheResult<StreamItem> cache)
    {
        if (!cache.IsSuccess)
            return OnError(cache.ErrorMsg);

        return OnResult(cache.Value);
    }

    public ActionResult OnResult(StreamItem stream_links)
    {
        if (stream_links?.qualitys == null)
            return OnError("stream_links.qualitys");

        var headers_stream = HeadersModel.InitOrNull(init.headers_stream);
        var headers_image = httpHeaders(init.host, HeadersModel.InitOrNull(init.headers_image));

        if (EventListener.SisiOnResult != null)
        {
            var em = new EventSisiOnResult(this, init, HttpContext, stream_links, headers_stream, headers_image);

            foreach (Func<EventSisiOnResult, ActionResult> handler in EventListener.SisiOnResult.GetInvocationList())
            {
                var eventResult = handler(em);
                if (eventResult != null)
                    return eventResult;
            }
        }

        Response.ContentType = "application/json; charset=utf-8";
        if (Response.GetTypedHeaders().CacheControl?.NoStore != true)
            Response.Headers.CacheControl = "no-cache";

        using (var writer = new Utf8JsonWriter(
             BodyWriter,
             jsonWriterOptions
         ))
        {
            writer.WriteStartObject();

            #region qualitys
            writer.WritePropertyName("qualitys"u8);
            writer.WriteStartObject();

            foreach (var quality in stream_links.qualitys)
                writer.WriteString(quality.Key, HostStreamProxy(quality.Value, headers_stream));

            writer.WriteEndObject();
            #endregion

            #region qualitys_proxy
            if (!init.streamproxy && init.qualitys_proxy)
            {
                writer.WritePropertyName("qualitys_proxy"u8);
                writer.WriteStartObject();

                foreach (var quality in stream_links.qualitys)
                    writer.WriteString(quality.Key, HostStreamProxy(quality.Value, headers_stream, force_streamproxy: true));

                writer.WriteEndObject();
            }
            #endregion

            #region headers_stream
            var head_stream = init.streamproxy ? null : Http.NormalizeHeaders(init.headers_stream);
            if (head_stream != null)
            {
                writer.WritePropertyName("headers_stream"u8);
                writer.WriteStartObject();

                foreach (var header in head_stream)
                    writer.WriteString(header.Key, header.Value);

                writer.WriteEndObject();
            }
            #endregion

            #region recomends
            if (stream_links.recomends != null && stream_links.recomends.Count > 0)
            {
                writer.WritePropertyName("recomends"u8);
                writer.WriteStartArray();

                foreach (var pl in stream_links.recomends)
                {
                    if (pl == null)
                        continue;

                    writer.WriteStartObject();

                    if (pl.name != null)
                        writer.WriteString("name"u8, pl.name);

                    if (pl.video != null)
                        writer.WriteString("video"u8, pl.video.StartsWith("http") ? pl.video : $"{host}/{pl.video}");

                    if (pl.picture != null)
                        writer.WriteString("picture"u8, PictureUrl(pl.picture, 110, headers_image));

                    writer.WriteBoolean("json"u8, pl.json);

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }
            #endregion

            writer.WriteEndObject();
        }

        if (StatiCacheDisabled)
            HttpContext.Features.Set(new StatiCacheEntry(default, false));

        return _emptyResult;
    }
    #endregion

    #region IsRhubFallback
    public bool IsRhubFallback()
    {
        if (init.rhub && init.rhub_fallback)
        {
            if (rch?.enable == true)
            {
                init.rhub = false;
                return true;
            }
        }

        return false;
    }

    public bool IsRhubFallback<Tresut>(CacheResult<Tresut> cache)
    {
        if (cache.IsSuccess)
            return false;

        if (cache.ErrorMsg != null && cache.ErrorMsg.StartsWith("{\"rch\""))
            return false;

        if (cache.Value == null && init.rhub && init.rhub_fallback)
        {
            if (rch?.enable == true)
            {
                init.rhub = false;
                return true;
            }
        }

        return false;
    }
    #endregion

    #region InvkSemaphore
    public Task<ActionResult> InvkSemaphore(string key, Func<string, Task<ActionResult>> func)
        => InvkSemaphore(key, rch, () => func.Invoke(key));
    #endregion

    #region cacheTime
    public TimeSpan cacheTime(int multiaccess)
        => cacheTimeBase(multiaccess, init: baseconf);
    #endregion

    string coverRoute;

    string PictureUrl(string picture, int height, IReadOnlyList<HeadersModel> headers)
    {
        var options = CoreInit.conf.sisi;
        if (!init.useproxy || !CoreInit.conf.serverproxy.image.enable ||
            init.imgcorshost != null || options.bypass_host != null || options.rsize_host != null ||
            options.proxyimg_disable?.Contains(init.plugin) == true ||
            !SisiCoverProxy.Allows(init.plugin, picture) || proxy == null)
            return HostImgProxy(init, picture, height, headers);

        // Only the catalogue's resolved outbound route may fetch this provider's covers.
        coverRoute ??= SisiCoverProxy.Register(init.plugin, proxy, headers);
        string path = "/proxyimg/";
        if (options.rsize && options.rsize_disable?.Contains(init.plugin) != true)
        {
            height = height > 0 ? height : options.heightPicture;
            if (height > 0 || options.widthPicture > 0)
                path = $"/proxyimg:{options.widthPicture}:{height}/";
        }
        return ProxyLink.Encrypt(picture, requestInfo.IP, plugin: coverRoute, IsProxyImg: true, prefix: [host, path]);
    }

    #region HostStreamProxy
    public string HostStreamProxy(string uri, IReadOnlyList<HeadersModel> headers = null, bool force_streamproxy = false, bool forceMd5 = false, object userdata = null)
        => HostStreamProxy(init, uri, headers, proxy, force_streamproxy, rch, forceMd5, userdata);
    #endregion

    #region InvokeCacheResult
    public ValueTask<CacheResult<Tresut>> InvokeCacheResult<Tresut>(string key, int cacheTime, JsonTypeInfo<Tresut> jsonType, Func<CacheResult<Tresut>, Task<CacheResult<Tresut>>> onget, bool? memory = null, bool textJson = false)
        => InvokeBaseCacheResult(routeCacheKey == null ? key : $"{key}:route:{routeCacheKey}", this.cacheTime(cacheTime), rch, proxyManager, onget, memory, jsonType, textJson);

    public ValueTask<CacheResult<Tresut>> InvokeCacheResult<Tresut>(string key, int cacheTime, Func<CacheResult<Tresut>, Task<CacheResult<Tresut>>> onget, bool? memory = null, JsonTypeInfo<Tresut> jsonType = null, bool textJson = false)
        => InvokeBaseCacheResult(routeCacheKey == null ? key : $"{key}:route:{routeCacheKey}", this.cacheTime(cacheTime), rch, proxyManager, onget, memory, jsonType, textJson);
    #endregion

    #region JSRuntime
    new public Engine JSRuntime(string jsFile)
        => JSRuntime(jsFile, init, httpHydra, rch, proxy);
    #endregion

    #region ipkey
    public string ipkey(string key)
        => ipkey(key, proxyManager, rch);
    #endregion

    #region headerKeys
    public string headerKeys(string key, params string[] headersKey)
        => headerKeys(key, proxyManager, rch, headersKey);
    #endregion
}
