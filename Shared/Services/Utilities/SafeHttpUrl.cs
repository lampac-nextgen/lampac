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

        // прокси из переменных окружения (HTTPS_PROXY и т.п.) часто стоит на loopback или в локальной сети:
        // соединение с ним разрешено, имя назначения резолвит он сам - как и при WebProxy из конфигурации
        Uri target = context.InitialRequestMessage?.RequestUri;
        Uri envProxy = target != null && !HttpClient.DefaultProxy.IsBypassed(target) ? HttpClient.DefaultProxy.GetProxy(target) : null;
        bool toProxy = envProxy != null && envProxy.Port == context.DnsEndPoint.Port &&
            string.Equals(envProxy.IdnHost, context.DnsEndPoint.Host, StringComparison.OrdinalIgnoreCase);

        foreach (IPAddress address in await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false))
        {
            if (!toProxy && IsPrivateAddress(address))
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
