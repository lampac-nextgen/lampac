using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Shared;
using Shared.Models.Base;
using System;
using System.IO;
using System.Net;
using System.Linq;
using System.Xml.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Lift;

/// <summary>
/// Прокси для DASH-манифеста Lift. CDN interkh.com отдаёт сегменты только
/// с Android-UA, поэтому MPD и все его сегменты должны идти через Lampac.
/// Манифест переписывается: каждый BaseURL получает свой токен, а игрок
/// запрашивает сегменты уже у Lampac.
/// </summary>
public static class DashProxy
{
    public const string Prefix = "/lift-dash/";

    static readonly HttpClient client = CreateClient();

    static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        };

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(90)
        };
    }

    public static string ManifestUrl(string host, string mpd, int? audio = null)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(mpd))
            return null;

        string suffix = audio.HasValue ? $"/audio/{audio.Value}/manifest.mpd" : "/manifest.mpd";
        return $"{host.TrimEnd('/')}{Prefix}{Token(mpd)}{suffix}";
    }

    public static string Token(string value)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value ?? string.Empty))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    public static string Untoken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        string value = token.Replace('-', '+').Replace('_', '/');

        switch (value.Length % 4)
        {
            case 2: value += "=="; break;
            case 3: value += "="; break;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value));
        }
        catch
        {
            return null;
        }
    }

    public static bool Allowed(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out Uri uri) && Allowed(uri);
    }

    public static bool Allowed(Uri uri)
    {
        if (uri == null || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return false;

        return uri.Host.Equals("interkh.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".interkh.com", StringComparison.OrdinalIgnoreCase);
    }

    // Формат адреса сегмента из cdn.js Lift. По прямой ссылке CDN может вернуть заставку с HTTP 200.
    internal static Uri SegmentUri(Uri uri)
    {
        if (!Allowed(uri) || uri.AbsolutePath.StartsWith("/x-en-x/", StringComparison.Ordinal))
            return uri;

        const string letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        const string alphabet = "DlChEXitLONYRkFjAsnBbymWzSHMqKPgQZpvwerofJTVdIuUcxaG";
        long hour = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1800) / 3600;
        var path = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{hour}/{uri.PathAndQuery}")).ToCharArray();
        for (int i = 0; i < path.Length; i++)
        {
            int index = letters.IndexOf(path[i]);
            if (index >= 0)
                path[i] = alphabet[index];
        }

        return new Uri(uri, "/x-en-x/" + new string(path));
    }

    public static void AddHeaders(HttpRequestMessage request, ModuleConf init)
    {
        if (init?.headers_stream == null)
            return;

        foreach (var header in init.headers_stream)
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    /// <summary>
    /// GET к CDN. Редиректы проходятся вручную: каждый адрес обязан пройти Allowed,
    /// иначе анонимный клиент получил бы ответ постороннего хоста.
    /// </summary>
    public static async Task<HttpResponseMessage> Send(string url, ModuleConf init, string range, CancellationToken ct)
    {
        for (int hop = 0; hop < 5 && Allowed(url); hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            AddHeaders(request, init);

            if (!string.IsNullOrEmpty(range))
                request.Headers.TryAddWithoutValidation("Range", range);

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

            if (response.Headers.Location == null || (int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                return response;

            using (response)
            {
                var next = new Uri(new Uri(url), response.Headers.Location);

                // как и встроенный обработчик редиректов, с https на http не переходим
                if (next.Scheme != Uri.UriSchemeHttps && url.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
                    return null;

                url = next.AbsoluteUri;
            }
        }

        return null;
    }

    public static async Task<string> FetchString(string url, ModuleConf init, CancellationToken ct = default)
    {
        try
        {
            using var response = await Send(url, init, null, ct);

            if (response == null || !response.IsSuccessStatusCode)
                return null;

            // манифест целиком читается в память: предел тот же, что у /proxy-dash
            int max = CoreInit.conf.serverproxy.maxlength_m3u;
            if (response.Content.Headers.ContentLength > max)
                return null;

            using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int read;

            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                if (ms.Length + read > max)
                    return null;

                ms.Write(buffer, 0, read);
            }

            // кодировка из Content-Type, как делал ReadAsStringAsync; без неё или с неизвестной - UTF-8
            Encoding encoding = Encoding.UTF8;
            string charset = response.Content.Headers.ContentType?.CharSet?.Trim('"');

            if (!string.IsNullOrEmpty(charset))
            {
                try { encoding = Encoding.GetEncoding(charset); } catch { }
            }

            // StreamReader снимает BOM, с которым XDocument.Parse не разбирает манифест
            ms.Position = 0;
            using var reader = new StreamReader(ms, encoding);
            return reader.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }

    // Lift uses lang="ruN" for the zero-based audio.names index.
    // AdaptationSet.id is NOT the audio index.
    public static string SelectAudio(string mpd, int audio)
    {
        if (audio < 0)
            return null;

        try
        {
            var doc = XDocument.Parse(mpd, LoadOptions.PreserveWhitespace);
            var periods = doc.Descendants().Where(e => e.Name.LocalName == "Period").ToList();
            if (periods.Count == 0)
                return null;

            string lang = "ru" + audio.ToString(System.Globalization.CultureInfo.InvariantCulture);
            bool found = false;
            foreach (var period in periods)
            {
                var sets = period.Elements().Where(e => e.Name.LocalName == "AdaptationSet").ToList();
                var tracks = sets.Where(e =>
                    string.Equals((string)e.Attribute("contentType"), "audio", StringComparison.OrdinalIgnoreCase)
                    || ((string)e.Attribute("mimeType") ?? "").StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
                    || e.Elements().Any(r => r.Name.LocalName == "Representation"
                        && ((string)r.Attribute("mimeType") ?? "").StartsWith("audio/", StringComparison.OrdinalIgnoreCase))).ToList();

                if (tracks.Count == 0)
                    continue;

                var keep = tracks.Where(e => string.Equals((string)e.Attribute("lang"), lang, StringComparison.OrdinalIgnoreCase)).ToList();
                if (keep.Count != 1)
                    return null;

                found = true;
                foreach (var track in tracks)
                    if (track != keep[0])
                        track.Remove();
            }
            return found ? doc.ToString(SaveOptions.DisableFormatting) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Переписывает BaseURL манифеста на адреса этого прокси.</summary>
    public static string RewriteMpd(string mpd, string proxyBase, string mpdUrl)
    {
        if (string.IsNullOrWhiteSpace(mpd))
            return mpd;

        bool replaced = false;

        string result = Regex.Replace(mpd, @"<BaseURL>([^<]*)</BaseURL>", match =>
        {
            string raw = WebUtility.HtmlDecode(match.Groups[1].Value.Trim());

            if (string.IsNullOrWhiteSpace(raw))
                return match.Value;

            string absolute = raw;

            if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri uri))
            {
                if (!Uri.TryCreate(new Uri(mpdUrl), raw, out uri))
                    return match.Value;

                absolute = uri.ToString();
            }

            if (!Allowed(uri))
                return match.Value;

            replaced = true;
            return $"<BaseURL>{proxyBase}{Token(absolute)}/</BaseURL>";
        });

        if (replaced)
            return result;

        // BaseURL не было — подставляем каталог самого манифеста.
        if (Uri.TryCreate(mpdUrl, UriKind.Absolute, out Uri manifestUri))
        {
            string directory = manifestUri.AbsoluteUri.Substring(0, manifestUri.AbsoluteUri.LastIndexOf('/') + 1);
            string baseTag = $"<BaseURL>{proxyBase}{Token(directory)}/</BaseURL>";

            result = Regex.Replace(result, @"(<MPD\b[^>]*>)", "$1" + baseTag, RegexOptions.IgnoreCase);
        }

        return result;
    }
}

[AllowAnonymous]
public class LiftDashController : Controller
{
    void Cors()
    {
        Response.Headers["Access-Control-Allow-Origin"] = "*";
        Response.Headers["Access-Control-Allow-Methods"] = "GET, HEAD, OPTIONS";
        Response.Headers["Access-Control-Allow-Headers"] = "Range, Content-Type";
        Response.Headers["Access-Control-Expose-Headers"] = "Content-Length, Content-Range, Accept-Ranges";

        // ответ CDN отдаётся с адреса Lampac: как страница он открывается без скриптов и cookie
        Response.Headers.ContentSecurityPolicy = "sandbox";
    }

    string ProxyBase => CoreInit.Host(HttpContext, DashProxy.Prefix);

    [HttpGet]
    [Route("lift-dash/{token}/manifest.mpd")]
    [Route("lift-dash/{token}/audio/{audio:int}/manifest.mpd")]
    public async Task<IActionResult> Manifest(string token, int? audio = null)
    {
        Cors();

        string mpdUrl = DashProxy.Untoken(token);

        if (!DashProxy.Allowed(mpdUrl))
            return NotFound();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(30));

        string mpd = await DashProxy.FetchString(mpdUrl, ModInit.conf, cts.Token);

        if (string.IsNullOrWhiteSpace(mpd))
            return StatusCode(502);

        // Rewrite first: preserve the old BaseURL resolver and segment URLs.
        string result = DashProxy.RewriteMpd(mpd, ProxyBase, mpdUrl);
        if (audio.HasValue)
        {
            result = DashProxy.SelectAudio(result, audio.Value);
            if (string.IsNullOrWhiteSpace(result))
                return StatusCode(422);
        }

        return Content(result, "application/dash+xml; charset=utf-8");
    }

    [HttpGet]
    [Route("lift-dash/{token}/{**path}")]
    public async Task Proxy(string token, string path)
    {
        Cors();

        string baseUrl = DashProxy.Untoken(token);

        if (!DashProxy.Allowed(baseUrl))
        {
            Response.StatusCode = 404;
            return;
        }

        string target = baseUrl.TrimEnd('/') + "/" + (path ?? string.Empty) + Request.QueryString;

        if (!Uri.TryCreate(target, UriKind.Absolute, out var segment) || !DashProxy.Allowed(segment))
        {
            Response.StatusCode = 404;
            return;
        }

        try
        {
            using var response = await DashProxy.Send(DashProxy.SegmentUri(segment).AbsoluteUri, ModInit.conf, Request.Headers.Range.ToString(), HttpContext.RequestAborted);

            if (response == null)
            {
                Response.StatusCode = 502;
                return;
            }

            Response.StatusCode = (int)response.StatusCode;

            if (response.Content.Headers.ContentType != null)
                Response.ContentType = response.Content.Headers.ContentType.ToString();

            if (response.Content.Headers.ContentLength.HasValue)
                Response.ContentLength = response.Content.Headers.ContentLength.Value;

            if (response.Content.Headers.ContentRange != null)
                Response.Headers["Content-Range"] = response.Content.Headers.ContentRange.ToString();

            Response.Headers["Accept-Ranges"] = "bytes";

            await response.Content.CopyToAsync(Response.Body, HttpContext.RequestAborted);
        }
        catch
        {
            if (!Response.HasStarted)
                Response.StatusCode = 502;
        }
    }

    [HttpOptions]
    [Route("lift-dash/{token}/{**path}")]
    public IActionResult Options(string token, string path)
    {
        Cors();
        return NoContent();
    }
}

