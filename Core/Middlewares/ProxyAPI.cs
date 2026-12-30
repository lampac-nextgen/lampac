using Microsoft.AspNetCore.Http;
using Shared;
using Shared.Models.Base;
using Shared.Models.Events;
using Shared.Services;
using Shared.Services.Utilities;
using System;
using System.Buffers;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace Core.Middlewares;

public partial class ProxyAPI
{
    #region static
    static CacheFileWatcher fileWatcher;

    public static int Stat_ContCacheFiles
        => fileWatcher.FilesCount;

    public static void Initialization()
    {
        CacheFileWatcher.Configure("hls", CoreInit.conf.serverproxy.cache_hls);
        fileWatcher = new CacheFileWatcher("hls");
    }
    #endregion

    public ProxyAPI(RequestDelegate next)
    {
    }

    async public Task InvokeAsync(HttpContext httpContext)
    {
        // ответ источника отдаётся с нашего домена: если его откроют как страницу, скрипты в нём не исполняются и cookie домена недоступны.
        // На загрузку через XHR, <video> и <img> заголовок не влияет.
        httpContext.Response.Headers.ContentSecurityPolicy = "sandbox";

        #region decryptLink
        var init = CoreInit.conf.serverproxy;
        if (!init.enable)
        {
            httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var requestInfo = httpContext.Features.Get<RequestModel>();
        bool Isdash = httpContext.Request.Path.Value.StartsWith("/proxy-dash/", StringComparison.OrdinalIgnoreCase);

        string servPath = Isdash
            ? httpContext.Request.Path.Value.Substring(12) /// - /proxy-dash/
            : httpContext.Request.Path.Value.Substring(7); /// - /proxy/

        var decryptLink = Isdash
            ? ProxyLink.Decrypt(servPath.AsSpan(0, 32), requestInfo.IP)
            : ProxyLink.Decrypt(servPath.AsSpan(), requestInfo.IP);

        string servUri = decryptLink?.uri;

        if (!SafeProxyUri(servUri))
        {
            httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        #endregion

        if (init.showOrigUri)
            httpContext.Response.Headers["PX-Orig"] = servUri.ToHeaderValue();

        #region proxyHandler
        HttpClientHandler proxyHandler = null;

        if (decryptLink.proxy != null)
        {
            proxyHandler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = Http.AlwaysAllowCertificate,
                AutomaticDecompression = DecompressionMethods.Brotli | DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = false,
                UseProxy = true,
                Proxy = decryptLink.proxy
            };
        }
        #endregion

        #region cacheFiles
        (string uriKey, string contentType) cacheStream = default;

        if (EventListener.ProxyApiCacheStream != null)
        {
            var em = new EventProxyApiCacheStream(httpContext, decryptLink);
            foreach (Func<EventProxyApiCacheStream, (string uriKey, string contentType)> handler in EventListener.ProxyApiCacheStream.GetInvocationList())
            {
                var res = handler(em);
                if (!string.IsNullOrWhiteSpace(res.uriKey))
                    cacheStream = res;
            }
        }

        if (cacheStream.uriKey != null && init.showOrigUri)
            httpContext.Response.Headers["PX-CacheStream"] = cacheStream.uriKey.ToHeaderValue();

        if (cacheStream.uriKey != null)
        {
            string md5key = CrypTo.md5(cacheStream.uriKey);

            if (fileWatcher.TryGetValue(md5key, out int _fileLength))
            {
                using (var ctsHttp = CancellationTokenSource.CreateLinkedTokenSource(httpContext.RequestAborted))
                {
                    ctsHttp.CancelAfter(TimeSpan.FromSeconds(30));

                    httpContext.Response.Headers["PX-Cache"] = "HIT";
                    httpContext.Response.Headers["accept-ranges"] = "bytes";
                    httpContext.Response.ContentType = cacheStream.contentType ?? "application/octet-stream";

                    long cacheLength = _fileLength;
                    string cachePath = fileWatcher.OutFile(md5key);
                    bool isHead = HttpMethods.IsHead(httpContext.Request.Method);

                    if (RangeHeaderValue.TryParse(httpContext.Request.Headers["Range"], out var range))
                    {
                        RangeItemHeaderValue rangeItem = null;
                        foreach (var r in range.Ranges)
                        {
                            rangeItem = r;
                            break;
                        }

                        if (rangeItem != null)
                        {
                            if (!TryResolveByteRange(rangeItem, cacheLength, out long start, out long end))
                            {
                                httpContext.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                                httpContext.Response.Headers["content-range"] = $"bytes */{cacheLength}";
                                return;
                            }

                            long length = end - start + 1;

                            httpContext.Response.StatusCode = StatusCodes.Status206PartialContent;
                            httpContext.Response.Headers["content-range"] = $"bytes {start}-{end}/{cacheLength}";
                            httpContext.Response.ContentLength = length;

                            if (!isHead)
                                await httpContext.Response.SendFileAsync(cachePath, start, length, ctsHttp.Token).ConfigureAwait(false);
                            return;
                        }
                    }

                    if (cacheLength > 0)
                        httpContext.Response.ContentLength = cacheLength;

                    if (!isHead)
                        await httpContext.Response.SendFileAsync(cachePath, ctsHttp.Token).ConfigureAwait(false);
                    return;
                }
            }
        }
        #endregion

        try
        {
            if (EventListener.ProxyApiOverride != null)
            {
                var ev = new EventProxyApiOverride(httpContext, requestInfo, decryptLink, proxyHandler);

                foreach (Func<EventProxyApiOverride, Task<bool>> handler in EventListener.ProxyApiOverride.GetInvocationList())
                {
                    bool next = await handler(ev);
                    if (!next)
                        return;
                }
            }

            if (Isdash)
            {
                await ProxyDash(httpContext, init, decryptLink, servUri, servPath.Substring(33), proxyHandler, cacheStream);
            }
            else
            {
                #region Video OR
                if (servUri.Contains(" or "))
                {
                    string[] links = servUri.Split(" or ");
                    servUri = links[0].Trim();

                    try
                    {
                        var clientor = FriendlyHttp.MessageClient(
                            "proxyimg",
                            Http.HandlerOrNull(servUri, decryptLink.proxy),
                            out bool disposeHttpClientor,
                            findNoRedirectClient: false
                        );

                        try
                        {
                            var reqUri = new Uri(servUri);

                            using (var requestor = CreateProxyHttpRequest(decryptLink.plugin, httpContext, decryptLink.headers, reqUri))
                            {
                                bool canSend = true;
                                if (EventListener.ProxyApiCreateHttpRequest != null)
                                {
                                    var em = new EventProxyApiCreateHttpRequest(decryptLink, decryptLink.plugin, httpContext.Request, decryptLink.headers, reqUri, requestor);
                                    canSend = await InvokeProxyApiCreateHttpRequestHandlers(em).ConfigureAwait(false);
                                }

                                if (!canSend)
                                    servUri = links[1].Trim();
                                else using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(7)))
                                {
                                    using (var response = await clientor.SendAsync(requestor, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                                    {
                                        if ((int)response.StatusCode is 200 or 206) { }
                                        else
                                            servUri = links[1].Trim();
                                    }
                                }
                            }
                        }
                        finally
                        {
                            if (disposeHttpClientor)
                                clientor.Dispose();
                        }
                    }
                    catch
                    {
                        servUri = links[1].Trim();
                    }

                    decryptLink.uri = servUri;

                    httpContext.Response.Redirect(
                        ProxyLink.Encrypt(
                            servUri,
                            decryptLink,
                            prefix: [CoreInit.Host(httpContext), "/proxy/"]
                        )
                    );
                    return;
                }
                #endregion

                var client = FriendlyHttp.MessageClient(
                    "proxy",
                    proxyHandler,
                    out bool disposeHttpClient,
                    findNoRedirectClient: false
                );

                try
                {
                    var reqUri = new Uri(servUri);

                    using (var request = CreateProxyHttpRequest(decryptLink.plugin, httpContext, decryptLink.headers, reqUri))
                    {
                        if (EventListener.ProxyApiCreateHttpRequest != null)
                        {
                            var em = new EventProxyApiCreateHttpRequest(decryptLink, decryptLink.plugin, httpContext.Request, decryptLink.headers, reqUri, request);
                            if (!await InvokeProxyApiCreateHttpRequestHandlers(em).ConfigureAwait(false))
                            {
                                httpContext.Response.StatusCode = StatusCodes.Status502BadGateway;
                                return;
                            }
                        }

                        if (httpContext.RequestAborted.IsCancellationRequested)
                            return;

                        using (var ctsHttp = CancellationTokenSource.CreateLinkedTokenSource(httpContext.RequestAborted))
                        {
                            ctsHttp.CancelAfter(TimeSpan.FromSeconds(30));

                            if (init.showOrigUri)
                            {
                                httpContext.Response.Headers["PX-Req"] = request.RequestUri.AbsoluteUri;
                                httpContext.Response.Headers["PX-ReqHeaders"] = request.ToDebugHeaderValue();
                            }

                            using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ctsHttp.Token).ConfigureAwait(false))
                            {
                                if (ctsHttp.IsCancellationRequested)
                                    return;

                                if ((int)response.StatusCode is 301 or 302 or 303 or 0 || response.Headers.Location != null)
                                {
                                    Uri location = response.Headers.Location;
                                    if (location != null && !location.IsAbsoluteUri && request.RequestUri != null)
                                        location = new Uri(request.RequestUri, location);

                                    if (location == null || !location.IsAbsoluteUri || !SafeHttpUrl.IsSafe(location.AbsoluteUri))
                                    {
                                        httpContext.Response.StatusCode = StatusCodes.Status502BadGateway;
                                        return;
                                    }

                                    httpContext.Response.Redirect(
                                        ProxyLink.Encrypt(
                                            location.AbsoluteUri,
                                            decryptLink,
                                            prefix: [CoreInit.Host(httpContext), "/proxy/"]
                                        )
                                    );

                                    return;
                                }

                                string contentType = null;
                                if (response.Content?.Headers != null && response.Content.Headers.TryGetValues("Content-Type", out var _contentType))
                                    contentType = _contentType?.FirstOrDefault();

                                ReadOnlySpan<char> ext = servPath.AsSpan();
                                int extIndex = ext.LastIndexOf('.');
                                if (extIndex > 0)
                                    ext = ext.Slice(extIndex);

                                bool ists =
                                    ext.StartsWith(".ts", StringComparison.OrdinalIgnoreCase) ||
                                    ext.StartsWith(".m4s", StringComparison.OrdinalIgnoreCase);

                                bool isBinaryMedia = IsBinaryMediaContentType(contentType);

                                bool ism3u = !isBinaryMedia && ext.StartsWith(".m3u", StringComparison.OrdinalIgnoreCase);

                                if (!ism3u && !isBinaryMedia)
                                {
                                    if (contentType != null)
                                    {
                                        ism3u =
                                            contentType.StartsWith("application/x-mpegurl", StringComparison.OrdinalIgnoreCase) ||
                                            contentType.StartsWith("application/vnd.apple.mpegurl", StringComparison.OrdinalIgnoreCase) ||
                                            contentType.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase);
                                    }
                                }

                                if (HttpMethods.IsHead(httpContext.Request.Method))
                                {
                                    httpContext.Response.Headers["PX-Cache"] = cacheStream.uriKey != null ? "MISS" : "BYPASS";
                                    await CopyProxyHttpResponse(httpContext, response, null, ctsHttp.Token).ConfigureAwait(false);
                                }
                                else if (!ists && ism3u)
                                {
                                    await ProxyM3u8(httpContext, init, decryptLink, response, contentType, ctsHttp);
                                }
                                else if (!isBinaryMedia && (ext.StartsWith(".mpd", StringComparison.OrdinalIgnoreCase) || contentType?.StartsWith("application/dash+xml", StringComparison.OrdinalIgnoreCase) == true))
                                {
                                    await ProxyMpd(httpContext, init, decryptLink, response, contentType, ctsHttp);
                                }
                                else
                                {
                                    httpContext.Response.Headers["PX-Cache"] = cacheStream.uriKey != null ? "MISS" : "BYPASS";
                                    await CopyProxyHttpResponse(httpContext, response, cacheStream.uriKey, ctsHttp.Token).ConfigureAwait(false);
                                }
                            }
                        }
                    }
                }
                finally
                {
                    if (disposeHttpClient)
                        client.Dispose();
                }
            }
        }
        catch (TaskCanceledException)
        {
            UpstreamFailed(httpContext, StatusCodes.Status504GatewayTimeout);
        }
        catch (Exception ex)
        {
            if (CoreInit.conf.serilog)
                Serilog.Log.Error(ex, "CatchId={CatchId}", "id_1wmuzgfc");

            UpstreamFailed(httpContext, StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>
    /// Источник не ответил (DNS, соединение, таймаут). Без кода ошибки клиент получил бы пустой ответ 200,
    /// и плеер сообщал бы о повреждённом манифесте.
    /// </summary>
    static void UpstreamFailed(HttpContext httpContext, int statusCode)
    {
        if (httpContext.Response.HasStarted || httpContext.RequestAborted.IsCancellationRequested)
            return;

        httpContext.Response.StatusCode = statusCode;
        httpContext.Response.ContentLength = null;
        httpContext.Response.Headers.Remove("Content-Range");
    }

    internal static bool IsBinaryMediaContentType(string contentType)
    {
        if (string.IsNullOrEmpty(contentType))
            return false;

        return contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
               contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
               contentType.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryResolveByteRange(RangeItemHeaderValue rangeItem, long totalLength, out long start, out long end)
    {
        start = 0;
        end = -1;

        if (rangeItem == null || totalLength <= 0)
            return false;

        if (rangeItem.From.HasValue)
        {
            start = rangeItem.From.Value;
            if (start < 0 || start >= totalLength)
                return false;

            end = rangeItem.To.HasValue ? Math.Min(rangeItem.To.Value, totalLength - 1) : (totalLength - 1);
            return end >= start;
        }

        if (rangeItem.To.HasValue)
        {
            long suffixLength = rangeItem.To.Value;
            if (suffixLength <= 0)
                return false;

            start = Math.Max(0, totalLength - suffixLength);
            end = totalLength - 1;
            return true;
        }

        return false;
    }

    static bool SafeProxyUri(string uri)
    {
        if (string.IsNullOrEmpty(uri))
            return false;

        int i = uri.IndexOf(" or ", StringComparison.Ordinal);
        if (i < 0)
            return SafeHttpUrl.IsSafe(uri);

        return SafeHttpUrl.IsSafe(uri[..i].Trim()) && SafeHttpUrl.IsSafe(uri[(i + 4)..].Trim());
    }
}
