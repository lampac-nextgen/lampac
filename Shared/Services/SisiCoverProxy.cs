using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Shared.Services;

// Image URLs carry only a route reference. Keep proxy credentials and request headers on the server.
public sealed class SisiCoverProxy
{
    public const string Prefix = "sisi-cover:";
    static readonly Lazy<byte[]> cacheKey = new(() => HMACSHA256.HashData(AesPool.Instance.Aes.Key, "SISI cover route"u8));

    public string Plugin { get; }
    public WebProxy Proxy { get; }
    public IReadOnlyList<HeadersModel> Headers { get; }

    SisiCoverProxy(string plugin, WebProxy proxy, IReadOnlyList<HeadersModel> headers)
        => (Plugin, Proxy, Headers) = (plugin, proxy, headers);

    public static string Register(string plugin, WebProxy proxy, IReadOnlyList<HeadersModel> headers)
    {
        headers = headers?.Where(h => h?.name != null && !string.IsNullOrEmpty(h.val) &&
            !h.val.Contains('\r') && !h.val.Contains('\n') &&
            (h.name.Equals("Referer", StringComparison.OrdinalIgnoreCase) ||
             h.name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) ||
             h.name.Equals("Accept", StringComparison.OrdinalIgnoreCase))).ToArray();
        var credentials = proxy.Credentials as NetworkCredential;
        var identity = JsonSerializer.SerializeToUtf8Bytes(new
        {
            plugin, address = proxy.Address.AbsoluteUri, user = credentials?.UserName, password = credentials?.Password, headers
        });
        var id = Prefix + Convert.ToHexString(HMACSHA256.HashData(cacheKey.Value, identity));
        HybridCache.GetMemory().Set(id, new SisiCoverProxy(plugin, proxy, headers), TimeSpan.FromDays(2));
        return id;
    }

    public static SisiCoverProxy Resolve(string id) => HybridCache.GetMemory().Get<SisiCoverProxy>(id);

    public static Func<HttpContext, PathString, Stream, Task<bool>> CopyNative { private get; set; }

    // An optional bookmark download can replay its own native image path locally.
    // No request is made to a client-supplied server or to a loopback address.
    public static async Task<bool?> SaveBookmark(HttpContext viewer, string origin, string picture, string original, string file)
    {
        if (CopyNative == null || !Uri.TryCreate(origin.TrimEnd('/') + "/", UriKind.Absolute, out var server) ||
            !Uri.TryCreate(picture, UriKind.Absolute, out var image) || image.UserInfo.Length != 0 || !server.IsBaseOf(image))
            return null;

        string path = image.AbsolutePath[server.AbsolutePath.Length..];
        int slash = path.IndexOf('/');
        if (slash < 0 || (path[..slash] != "proxyimg" && !path.StartsWith("proxyimg:", StringComparison.Ordinal)) ||
            path.IndexOf('/', slash + 1) != -1)
            return null;

        string ip = viewer.Features.Get<RequestModel>()?.IP;
        if (string.IsNullOrEmpty(ip))
            return false;
        var link = ProxyLink.Decrypt(path.AsSpan(slash + 1), ip);
        if (link == null)
            return false;
        if (link.plugin?.StartsWith(Prefix, StringComparison.Ordinal) != true)
            return null;
        if (link.uri != original || Resolve(link.plugin) is not { } cover || !Allows(cover.Plugin, original))
            return false;

        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!await CopyNative(viewer, new PathString("/" + path), output).ConfigureAwait(false))
                    return false;
            }
            File.Move(temporary, file, overwrite: true);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (OperationCanceledException) { return false; }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static bool Allows(string plugin, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsDefaultPort ||
            uri.Scheme != "https" || uri.UserInfo.Length != 0 || url.Length > 6000)
            return false;

        static bool Matches(string host, string domain)
            => host == domain || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

        string host = uri.Host;
        return plugin switch
        {
            "PornHub" => Matches(host, "phncdn.com"),
            "Porntrex" => Matches(host, "porntrex.com") || Matches(host, "cdntrex.com"),
            "Tizam" => Matches(host, "tizam.org") || Matches(host, "tizam.pw") ||
                       Matches(host, "tizam.cc") || Matches(host, "tizam.me"),
            _ => false
        };
    }
}
