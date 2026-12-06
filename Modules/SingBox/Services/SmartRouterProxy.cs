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
                string? providerHint = ExtractProxyUser(headers);

                if (string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    (string host, int port) = ParseHostPort(target, 443);
                    await HandleConnectAsync(clientStream, host, port, providerHint, ct).ConfigureAwait(false);
                }
                else
                {
                    await HandleHttpForwardAsync(clientStream, method, target, version, headers, extraBody, providerHint, ct).ConfigureAwait(false);
                }
            }
            catch { }
        }
    }

    static async Task HandleConnectAsync(NetworkStream clientStream, string host, int port, string? providerHint, CancellationToken ct)
    {
        string probeUrl = port == 443 ? $"https://{host}/" : $"https://{host}:{port}/";
        RouteResolution resolution = SmartDomainRouter.Resolve(probeUrl, providerHint);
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
                    SmartDomainRouter.ReportFailure(host, outboundId, ex.Message, resolution.Rule);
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
        CancellationToken ct)
    {
        if (!Uri.TryCreate(target, UriKind.Absolute, out Uri? uri))
        {
            byte[] bad = Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n");
            await clientStream.WriteAsync(bad, ct).ConfigureAwait(false);
            return;
        }

        RouteResolution resolution = SmartDomainRouter.Resolve(target, providerHint);
        TcpClient? upstream = null;
        string usedOutbound = "direct";

        for (int attempt = 0; attempt < 3; attempt++)
        {
            usedOutbound = await PickOutboundAsync(resolution, target, attempt > 0, ct).ConfigureAwait(false);
            try
            {
                if (string.Equals(usedOutbound, "direct", StringComparison.OrdinalIgnoreCase))
                {
                    upstream = new TcpClient();
                    await upstream.ConnectAsync(uri.Host, uri.Port, ct).ConfigureAwait(false);
                }
                else
                {
                    int inPort = ModInit.conf.inboundPort > 0 ? ModInit.conf.inboundPort : 10880;
                    upstream = new TcpClient();
                    await upstream.ConnectAsync(IPAddress.Loopback, inPort, ct).ConfigureAwait(false);
                }
                break;
            }
            catch (Exception ex)
            {
                upstream?.Dispose();
                upstream = null;
                if (resolution.Mode == ResolvedMode.Smart)
                {
                    SmartDomainRouter.ReportFailure(uri.Host, usedOutbound, ex.Message, resolution.Rule);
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
            bool viaSingBox = !string.Equals(usedOutbound, "direct", StringComparison.OrdinalIgnoreCase);

            var sb = new StringBuilder();
            string pathAndQuery = viaSingBox ? target : uri.PathAndQuery;
            sb.Append($"{method} {pathAndQuery} {version}\r\n");

            if (viaSingBox)
            {
                string auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{usedOutbound}:{SingBoxProcessManager.SessionPassword}"));
                sb.Append($"Proxy-Authorization: Basic {auth}\r\n");
            }

            foreach (string h in headers)
            {
                if (h.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase) ||
                    h.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase))
                    continue;
                sb.Append(h).Append("\r\n");
            }
            sb.Append("\r\n");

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

        if (string.Equals(outboundId, "direct", StringComparison.OrdinalIgnoreCase))
        {
            var direct = new TcpClient();
            await direct.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            return direct;
        }

        int inPort = ModInit.conf.inboundPort > 0 ? ModInit.conf.inboundPort : 10880;
        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, inPort, timeoutCts.Token).ConfigureAwait(false);
            var stream = tcp.GetStream();

            string auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{outboundId}:{SingBoxProcessManager.SessionPassword}"));
            string connectReq = $"CONNECT {host}:{port} HTTP/1.1\r\nHost: {host}:{port}\r\nProxy-Authorization: Basic {auth}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(connectReq), timeoutCts.Token).ConfigureAwait(false);

            (string? statusLine, _, _) = await ReadHttpHeaderBlockAsync(stream, timeoutCts.Token).ConfigureAwait(false);
            if (statusLine == null || !statusLine.Contains(" 200", StringComparison.Ordinal))
                throw new IOException($"sing-box CONNECT rejected: {statusLine ?? "EOF"}");

            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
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

    static string? ExtractProxyUser(List<string> headers)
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
                if (!string.IsNullOrWhiteSpace(user) && !string.Equals(user, "smart", StringComparison.OrdinalIgnoreCase))
                    return user;
            }
            catch { }
        }
        return null;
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
