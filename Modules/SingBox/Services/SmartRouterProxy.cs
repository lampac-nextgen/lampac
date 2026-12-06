using SingBox.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SingBox.Services;

internal static class SmartRouterProxy
{
    static readonly object _lock = new();
    static TcpListener? _listener;
    static CancellationTokenSource? _cts;
    static int _port;

    public static bool IsRunning => _listener != null && _cts != null && !_cts.IsCancellationRequested;
    public static int Port => _port;

    public static WebProxy CreateWebProxy(string? providerHint = null)
    {
        int port = _port > 0 ? _port : (ModInit.conf.routerPort > 0 ? ModInit.conf.routerPort : 10881);
        var cred = new NetworkCredential(providerHint ?? "smart", SingBoxProcessManager.SessionPassword);
        return new WebProxy($"http://127.0.0.1:{port}", false, null, cred);
    }

    public static WebProxy CreateWebProxyForOutbound(string outboundId)
    {
        int port = _port > 0 ? _port : (ModInit.conf.routerPort > 0 ? ModInit.conf.routerPort : 10881);
        var cred = new NetworkCredential($"out_{outboundId.Trim()}", SingBoxProcessManager.SessionPassword);
        return new WebProxy($"http://127.0.0.1:{port}", false, null, cred);
    }

    public static void Start(int port)
    {
        lock (_lock)
        {
            if (IsRunning && _port == port)
                return;

            StopUnlocked();

            _port = port > 0 ? port : 10881;
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, _port);
            _listener.Start();

            var token = _cts.Token;
            _ = Task.Run(() => AcceptLoopAsync(_listener, token), token);
            SingBoxProcessManager.AppendLog($"smart-router proxy listening on 127.0.0.1:{_port}");
        }
    }

    public static void Stop()
    {
        lock (_lock)
            StopUnlocked();
    }

    static void StopUnlocked()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _cts?.Dispose(); } catch { }
        _listener = null;
        _cts = null;
    }

    static async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    static async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                await using NetworkStream clientStream = client.GetStream();

                (string? requestLine, List<string> headers, byte[] extraBody) = await ReadHttpHeaderBlockAsync(clientStream, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(requestLine))
                    return;

                string[] parts = requestLine.Split(' ', 3);
                if (parts.Length < 3)
                    return;

                string method = parts[0];
                string target = parts[1];
                string version = parts[2];
                (bool hasAuth, string? providerHint, string? forcedOutbound) = ExtractProxyHint(headers);
                if (!hasAuth)
                {
                    byte[] authReq = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 407 Proxy Authentication Required\r\n" +
                        "Proxy-Authenticate: Basic realm=\"SingBox\"\r\n" +
                        "Content-Length: 0\r\n" +
                        "Connection: close\r\n\r\n");
                    await clientStream.WriteAsync(authReq, ct).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    (string host, int port) = ParseHostPort(target, 443);
                    await HandleConnectAsync(clientStream, host, port, providerHint, forcedOutbound, ct).ConfigureAwait(false);
                }
                else
                {
                    await HandleHttpForwardAsync(clientStream, method, target, version, headers, extraBody, providerHint, forcedOutbound, ct).ConfigureAwait(false);
                }
            }
            catch { }
        }
    }

    static async Task HandleConnectAsync(NetworkStream clientStream, string host, int port, string? providerHint, string? forcedOutbound, CancellationToken ct)
    {
        string probeUrl = port == 443 ? $"https://{host}/" : $"https://{host}:{port}/";
        RouteResolution resolution = !string.IsNullOrWhiteSpace(forcedOutbound)
            ? new RouteResolution(ResolvedMode.Pinned, forcedOutbound, null, host, host)
            : SmartDomainRouter.Resolve(probeUrl, providerHint);
        TcpClient? upstream = null;
        string? usedOutbound = null;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            string outboundId = await PickOutboundAsync(resolution, probeUrl, attempt > 0, ct).ConfigureAwait(false);
            usedOutbound = outboundId;

            try
            {
                upstream = await ConnectTunnelAsync(host, port, outboundId, ct).ConfigureAwait(false);
                break;
            }
            catch (Exception ex)
            {
                upstream?.Dispose();
                upstream = null;

                if (resolution.Mode == ResolvedMode.Smart)
                {
                    SmartDomainRouter.ReportFailure(resolution.BindingKey, outboundId, ex.Message, resolution.Rule);
                    resolution = SmartDomainRouter.Resolve(probeUrl, providerHint);
                    continue;
                }
                break;
            }
        }

        if (upstream == null)
        {
            byte[] badGw = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await clientStream.WriteAsync(badGw, ct).ConfigureAwait(false);
            return;
        }

        using (upstream)
        {
            upstream.NoDelay = true;
            await using NetworkStream upStream = upstream.GetStream();

            byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
            await clientStream.WriteAsync(ok, ct).ConfigureAwait(false);

            using var relayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task t1 = RelayAsync(clientStream, upStream, relayCts);
            Task t2 = RelayAsync(upStream, clientStream, relayCts);
            await Task.WhenAny(t1, t2).ConfigureAwait(false);
            relayCts.Cancel();
            try { await Task.WhenAll(t1, t2).ConfigureAwait(false); } catch { }
            _ = usedOutbound;
        }
    }

    static async Task HandleHttpForwardAsync(
        NetworkStream clientStream,
        string method,
        string target,
        string version,
        List<string> headers,
        byte[] extraBody,
        string? providerHint,
        string? forcedOutbound,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(target, UriKind.Absolute, out Uri? uri))
        {
            byte[] bad = Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n");
            await clientStream.WriteAsync(bad, ct).ConfigureAwait(false);
            return;
        }

        RouteResolution resolution = !string.IsNullOrWhiteSpace(forcedOutbound)
            ? new RouteResolution(ResolvedMode.Pinned, forcedOutbound, null, uri.Host, uri.Host)
            : SmartDomainRouter.Resolve(target, providerHint);
        TcpClient? upstream = null;
        UpstreamProxyTarget? httpProxyTarget = null;
        string usedOutbound = "direct";

        for (int attempt = 0; attempt < 3; attempt++)
        {
            usedOutbound = await PickOutboundAsync(resolution, target, attempt > 0, ct).ConfigureAwait(false);
            try
            {
                UpstreamProxyTarget? up = SingBoxProcessManager.ResolveUpstream(usedOutbound);
                if (up == null)
                {
                    httpProxyTarget = null;
                    upstream = new TcpClient();
                    await upstream.ConnectAsync(uri.Host, uri.Port, ct).ConfigureAwait(false);
                }
                else if (string.Equals(up.Scheme, "socks5", StringComparison.OrdinalIgnoreCase))
                {
                    httpProxyTarget = null;
                    upstream = await ConnectSocks5Async(up, uri.Host, uri.Port, ct).ConfigureAwait(false);
                }
                else
                {
                    httpProxyTarget = up;
                    upstream = new TcpClient();
                    await upstream.ConnectAsync(up.Host, up.Port, ct).ConfigureAwait(false);
                }
                break;
            }
            catch (Exception ex)
            {
                upstream?.Dispose();
                upstream = null;
                if (resolution.Mode == ResolvedMode.Smart)
                {
                    SmartDomainRouter.ReportFailure(resolution.BindingKey, usedOutbound, ex.Message, resolution.Rule);
                    resolution = SmartDomainRouter.Resolve(target, providerHint);
                    continue;
                }
                break;
            }
        }

        if (upstream == null)
        {
            byte[] badGw = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n");
            await clientStream.WriteAsync(badGw, ct).ConfigureAwait(false);
            return;
        }

        using (upstream)
        {
            await using NetworkStream upStream = upstream.GetStream();
            bool viaHttpProxy = httpProxyTarget != null;

            var sb = new StringBuilder();
            string pathAndQuery = viaHttpProxy ? target : uri.PathAndQuery;
            sb.Append($"{method} {pathAndQuery} {version}\r\n");

            if (viaHttpProxy && (!string.IsNullOrEmpty(httpProxyTarget!.Username) || !string.IsNullOrEmpty(httpProxyTarget.Password)))
            {
                string auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{httpProxyTarget.Username ?? ""}:{httpProxyTarget.Password ?? ""}"));
                sb.Append($"Proxy-Authorization: Basic {auth}\r\n");
            }

            foreach (string h in headers)
            {
                if (h.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase) ||
                    h.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase) ||
                    h.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase))
                    continue;
                sb.Append(h).Append("\r\n");
            }
            sb.Append("Connection: close\r\n\r\n");

            byte[] reqBytes = Encoding.ASCII.GetBytes(sb.ToString());
            await upStream.WriteAsync(reqBytes, ct).ConfigureAwait(false);
            if (extraBody.Length > 0)
                await upStream.WriteAsync(extraBody, ct).ConfigureAwait(false);

            using var relayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task t1 = RelayAsync(clientStream, upStream, relayCts);
            Task t2 = RelayAsync(upStream, clientStream, relayCts);
            await Task.WhenAny(t1, t2).ConfigureAwait(false);
            relayCts.Cancel();
            try { await Task.WhenAll(t1, t2).ConfigureAwait(false); } catch { }
        }
    }

    static async Task<string> PickOutboundAsync(RouteResolution resolution, string probeUrl, bool forceReprobe, CancellationToken ct)
    {
        if (resolution.Mode is ResolvedMode.Direct or ResolvedMode.Bypass)
            return "direct";

        if (resolution.Mode == ResolvedMode.Pinned && !string.IsNullOrWhiteSpace(resolution.OutboundId))
            return resolution.OutboundId;

        if (!forceReprobe && !string.IsNullOrWhiteSpace(resolution.OutboundId))
            return resolution.OutboundId;

        var binding = await SmartDomainRouter.EnsureSelectedAsync(probeUrl, resolution.Rule, forceReprobe, waitAll: false, ct: ct).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(binding.activeOutboundId) ? binding.activeOutboundId : "direct";
    }

    static async Task<TcpClient> ConnectTunnelAsync(string host, int port, string outboundId, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        UpstreamProxyTarget? target = SingBoxProcessManager.ResolveUpstream(outboundId);
        if (target == null)
        {
            var direct = new TcpClient();
            await direct.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            return direct;
        }

        if (string.Equals(target.Scheme, "socks5", StringComparison.OrdinalIgnoreCase))
            return await ConnectSocks5Async(target, host, port, timeoutCts.Token).ConfigureAwait(false);

        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(target.Host, target.Port, timeoutCts.Token).ConfigureAwait(false);
            var stream = tcp.GetStream();

            var req = new StringBuilder();
            req.Append($"CONNECT {host}:{port} HTTP/1.1\r\nHost: {host}:{port}\r\n");
            if (!string.IsNullOrEmpty(target.Username) || !string.IsNullOrEmpty(target.Password))
            {
                string auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{target.Username ?? ""}:{target.Password ?? ""}"));
                req.Append($"Proxy-Authorization: Basic {auth}\r\n");
            }
            req.Append("\r\n");

            await stream.WriteAsync(Encoding.ASCII.GetBytes(req.ToString()), timeoutCts.Token).ConfigureAwait(false);

            (string? statusLine, _, _) = await ReadHttpHeaderBlockAsync(stream, timeoutCts.Token).ConfigureAwait(false);
            if (statusLine == null || !statusLine.Contains(" 200", StringComparison.Ordinal))
                throw new IOException($"upstream CONNECT rejected: {statusLine ?? "EOF"}");

            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    internal static async Task<TcpClient> ConnectSocks5Async(UpstreamProxyTarget proxy, string targetHost, int targetPort, CancellationToken ct)
    {
        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(proxy.Host, proxy.Port, ct).ConfigureAwait(false);
            tcp.NoDelay = true;
            var stream = tcp.GetStream();

            bool hasAuth = !string.IsNullOrEmpty(proxy.Username) || !string.IsNullOrEmpty(proxy.Password);
            byte[] greeting = hasAuth
                ? new byte[] { 0x05, 0x02, 0x00, 0x02 }
                : new byte[] { 0x05, 0x01, 0x00 };

            await stream.WriteAsync(greeting, ct).ConfigureAwait(false);

            byte[] methodResp = new byte[2];
            await ReadExactAsync(stream, methodResp, ct).ConfigureAwait(false);
            if (methodResp[0] != 0x05)
                throw new IOException($"invalid SOCKS5 version: {methodResp[0]}");

            if (methodResp[1] == 0x02)
            {
                byte[] uBytes = Encoding.UTF8.GetBytes(proxy.Username ?? "");
                byte[] pBytes = Encoding.UTF8.GetBytes(proxy.Password ?? "");
                if (uBytes.Length > 255 || pBytes.Length > 255)
                    throw new IOException("SOCKS5 credentials exceed 255 bytes");

                byte[] authReq = new byte[3 + uBytes.Length + pBytes.Length];
                authReq[0] = 0x01;
                authReq[1] = (byte)uBytes.Length;
                Buffer.BlockCopy(uBytes, 0, authReq, 2, uBytes.Length);
                authReq[2 + uBytes.Length] = (byte)pBytes.Length;
                Buffer.BlockCopy(pBytes, 0, authReq, 3 + uBytes.Length, pBytes.Length);

                await stream.WriteAsync(authReq, ct).ConfigureAwait(false);

                byte[] authResp = new byte[2];
                await ReadExactAsync(stream, authResp, ct).ConfigureAwait(false);
                if (authResp[1] != 0x00)
                    throw new IOException($"SOCKS5 auth failed (status={authResp[1]})");
            }
            else if (methodResp[1] != 0x00)
            {
                throw new IOException($"SOCKS5 unsupported auth method: {methodResp[1]}");
            }

            byte[] addrPayload;
            byte atyp;
            if (IPAddress.TryParse(targetHost, out IPAddress? ip))
            {
                addrPayload = ip.GetAddressBytes();
                atyp = ip.AddressFamily == AddressFamily.InterNetwork ? (byte)0x01 : (byte)0x04;
            }
            else
            {
                byte[] dom = Encoding.ASCII.GetBytes(targetHost);
                if (dom.Length > 255)
                    throw new IOException("SOCKS5 domain too long");
                addrPayload = new byte[1 + dom.Length];
                addrPayload[0] = (byte)dom.Length;
                Buffer.BlockCopy(dom, 0, addrPayload, 1, dom.Length);
                atyp = 0x03;
            }

            byte[] connectReq = new byte[4 + addrPayload.Length + 2];
            connectReq[0] = 0x05;
            connectReq[1] = 0x01;
            connectReq[2] = 0x00;
            connectReq[3] = atyp;
            Buffer.BlockCopy(addrPayload, 0, connectReq, 4, addrPayload.Length);
            connectReq[^2] = (byte)((targetPort >> 8) & 0xFF);
            connectReq[^1] = (byte)(targetPort & 0xFF);

            await stream.WriteAsync(connectReq, ct).ConfigureAwait(false);

            byte[] respHead = new byte[4];
            await ReadExactAsync(stream, respHead, ct).ConfigureAwait(false);
            if (respHead[0] != 0x05 || respHead[1] != 0x00)
                throw new IOException($"SOCKS5 CONNECT failed (rep={respHead[1]})");

            int skipLen = respHead[3] switch
            {
                0x01 => 4 + 2,
                0x04 => 16 + 2,
                0x03 => await ReadSingleByteAsync(stream, ct).ConfigureAwait(false) + 2,
                _ => throw new IOException($"SOCKS5 invalid reply atyp={respHead[3]}")
            };

            byte[] discard = new byte[skipLen];
            await ReadExactAsync(stream, discard, ct).ConfigureAwait(false);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n <= 0)
                throw new EndOfStreamException("unexpected EOF from SOCKS5 server");
            offset += n;
        }
    }

    static async Task<int> ReadSingleByteAsync(Stream stream, CancellationToken ct)
    {
        byte[] b = new byte[1];
        await ReadExactAsync(stream, b, ct).ConfigureAwait(false);
        return b[0];
    }

    static async Task RelayAsync(Stream src, Stream dst, CancellationTokenSource cts)
    {
        try
        {
            await src.CopyToAsync(dst, 16384, cts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    static async Task<(string? firstLine, List<string> headers, byte[] extra)> ReadHttpHeaderBlockAsync(Stream stream, CancellationToken ct)
    {
        var ms = new MemoryStream();
        byte[] buf = new byte[4096];
        int headerEnd = -1;

        while (ms.Length < 32768)
        {
            int read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (read <= 0)
                break;

            ms.Write(buf, 0, read);
            byte[] arr = ms.ToArray();
            headerEnd = FindHeaderTerminator(arr);
            if (headerEnd >= 0)
            {
                string headText = Encoding.ASCII.GetString(arr, 0, headerEnd);
                string[] lines = headText.Split("\r\n", StringSplitOptions.None);
                string? first = lines.Length > 0 ? lines[0] : null;
                var hdrs = new List<string>();
                for (int i = 1; i < lines.Length; i++)
                {
                    if (!string.IsNullOrEmpty(lines[i]))
                        hdrs.Add(lines[i]);
                }

                int bodyOffset = headerEnd + 4;
                byte[] extra = bodyOffset < arr.Length ? arr[bodyOffset..] : Array.Empty<byte>();
                return (first, hdrs, extra);
            }
        }

        return (null, new List<string>(), Array.Empty<byte>());
    }

    static int FindHeaderTerminator(byte[] data)
    {
        for (int i = 0; i <= data.Length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    static (bool hasAuth, string? providerHint, string? forcedOutbound) ExtractProxyHint(List<string> headers)
    {
        foreach (string h in headers)
        {
            if (!h.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase))
                continue;

            string val = h["Proxy-Authorization:".Length..].Trim();
            if (!val.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(val[6..].Trim()));
                int colon = decoded.IndexOf(':');
                string user = colon >= 0 ? decoded[..colon] : decoded;
                if (string.IsNullOrWhiteSpace(user) || string.Equals(user, "smart", StringComparison.OrdinalIgnoreCase))
                    return (true, null, null);

                if (user.StartsWith("out_", StringComparison.OrdinalIgnoreCase))
                    return (true, null, user[4..].Trim());

                if (user.StartsWith("out/", StringComparison.OrdinalIgnoreCase))
                    return (true, null, user[4..].Trim());

                return (true, user, null);
            }
            catch { }
        }
        return (false, null, null);
    }

    static (string host, int port) ParseHostPort(string target, int defaultPort)
    {
        if (target.StartsWith('['))
        {
            int end = target.IndexOf(']');
            string h = target[1..end];
            string rest = target[(end + 1)..];
            int p = rest.StartsWith(':') && int.TryParse(rest[1..], out int parsed) ? parsed : defaultPort;
            return (h, p);
        }

        int colon = target.LastIndexOf(':');
        if (colon > 0 && int.TryParse(target[(colon + 1)..], out int port))
            return (target[..colon], port);

        return (target, defaultPort);
    }
}
