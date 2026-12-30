using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;

namespace Shared.Services.Utilities;

public static class SafeHttpUrl
{
    // ponytail: hostname literals only, no DNS resolve. Upgrade: resolve A/AAAA and reject private.
    static SafeHttpUrl()
    {
        if (IsSafe("http://127.0.0.1") ||
            IsSafe("http://10.1.1.1") ||
            IsSafe("http://169.254.169.254") ||
            IsSafe("http://localhost/x") ||
            IsSafe("http://[::1]/") ||
            IsSafe("http://user:pass@example.com/a") ||
            !IsSafe("https://example.com/a"))
            throw new InvalidOperationException("SafeHttpUrl self-check failed");
    }

    public static bool IsSafe(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        string hostname;
        try
        {
            hostname = uri.IdnHost.TrimEnd('.');
        }
        catch (UriFormatException)
        {
            return false;
        }

        if (string.IsNullOrEmpty(hostname) ||
            hostname.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            hostname.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            hostname.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !IPAddress.TryParse(hostname, out IPAddress address) || !IsPrivateAddress(address);
    }

    /// <summary>
    /// ConnectCallback для SocketsHttpHandler. IsSafe видит только текст url: имя, которое резолвится
    /// в 127.0.0.1 или 10.x, и редирект на такой адрес он не ловит. Здесь проверяется адрес,
    /// с которым реально устанавливается соединение.
    /// </summary>
    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        Exception last = null;

        bool toProxy = IsEnvironmentProxy(context.DnsEndPoint);

        foreach (IPAddress address in await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false))
        {
            if (!toProxy && !IsConnectAllowed(context.DnsEndPoint.Host, address))
                continue;

            Socket socket = null;

            try
            {
                socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                socket?.Dispose();
                last = ex;
            }
        }

        throw last ?? new HttpRequestException($"address of {context.DnsEndPoint.Host} is not allowed");
    }

    /// <summary>
    /// Частные адреса, соединение с которыми разрешил оператор: имя хоста, ip или подсеть (serverproxy.allow_private).
    /// </summary>
    public static Func<IEnumerable<string>> AllowPrivate { get; set; }

    static bool IsConnectAllowed(string host, IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (!IsPrivateAddress(address) || fakeIp.Contains(address))
            return true;

        foreach (string entry in AllowPrivate?.Invoke() ?? [])
        {
            if (string.Equals(entry, host, StringComparison.OrdinalIgnoreCase) ||
                (IPAddress.TryParse(entry, out IPAddress ip) && ip.Equals(address)) ||
                (System.Net.IPNetwork.TryParse(entry, out var network) && network.Contains(address)))
                return true;
        }

        return false;
    }

    // DNS в режиме fake-ip (sing-box, Clash, podkop) отвечает адресами отсюда на любое имя, настоящий адрес знает только он
    static readonly System.Net.IPNetwork fakeIp = System.Net.IPNetwork.Parse("198.18.0.0/15");

    /// <summary>
    /// Прокси из переменных окружения часто стоит на loopback или в локальной сети: соединение с ним разрешено,
    /// имя назначения резолвит он сам - как и при WebProxy из конфигурации. Адрес запроса здесь не помогает:
    /// при https через прокси это служебный CONNECT, поэтому сравниваются оба прокси, для http и для https.
    /// </summary>
    static bool IsEnvironmentProxy(DnsEndPoint endPoint)
    {
        foreach (string url in new[] { "http://example.com/", "https://example.com/" })
        {
            Uri proxy = HttpClient.DefaultProxy.GetProxy(new Uri(url));
            if (proxy != null && proxy.Port == endPoint.Port && string.Equals(proxy.IdnHost, endPoint.Host, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    static bool IsPrivateAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address))
            return true;

        byte[] bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            byte a = bytes[0];
            byte b = bytes[1];

            return a == 0 || a == 10 || a == 127 ||
                   (a == 100 && b >= 64 && b <= 127) ||
                   (a == 169 && b == 254) ||
                   (a == 172 && b >= 16 && b <= 31) ||
                   (a == 192 && b == 0 && (bytes[2] == 0 || bytes[2] == 2)) || // остальная 192.0.0.0/16 публичная
                   (a == 192 && b == 168) ||
                   (a == 198 && (b == 18 || b == 19)) ||
                   a >= 224;
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return true;

        return address.Equals(IPAddress.IPv6Any) ||
               address.Equals(IPAddress.IPv6None) ||
               address.IsIPv6LinkLocal ||
               address.IsIPv6SiteLocal ||
               address.IsIPv6Multicast ||
               (bytes[0] & 0xfe) == 0xfc;
    }
}
