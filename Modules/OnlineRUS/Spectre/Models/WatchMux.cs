using System;
using System.Net;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace Spectre;

public class WatchMux : IDisposable
{
    public string streamId { get; set; }

    public string wsBaseUri { get; set; }

    public IWebProxy proxy { get; set; }

    public ClientWebSocket ws;

    public CancellationTokenSource wscts { get; set; }

    public DateTime lastreq { get; set; }

    public volatile string edge_hash;

    public volatile string playlist_hash;

    public string[] pnc { get; set; }

    int pncIndex;

    public volatile string active_resolution;

    public string resolution { get; set; }

    public string track_id { get; set; } = "1";

    public string requestOrigin { get; set; }

    public string requestReferer { get; set; }

    public int pnw_sec { get; set; }

    public int ttl_sec { get; set; } = 60;

    public DateTime edge_hash_at { get; set; }

    public int current_time { get; set; }

    public int last_time { get; set; }

    public volatile bool disposed;

    public readonly SemaphoreSlim stateLock = new(1, 1);

    public readonly SemaphoreSlim sendLock = new(1, 1);

    public TaskCompletionSource<bool> configWaiter;

    public string NextPlaylistToken()
    {
        if (!string.IsNullOrEmpty(playlist_hash))
            return playlist_hash;

        if (pnc is { Length: > 0 })
        {
            uint idx = (uint)Interlocked.Increment(ref pncIndex) - 1;
            return pnc[idx % (uint)pnc.Length];
        }

        return edge_hash;
    }

    public int RefreshIntervalSeconds()
    {
        int ttl = ttl_sec > 0 ? ttl_sec : 60;
        if (pnw_sec > 0 && ttl > pnw_sec)
            return Math.Max(30, pnw_sec - 30);

        return Math.Max(30, ttl);
    }

    public bool IsTokenStale()
    {
        if (string.IsNullOrEmpty(edge_hash) || edge_hash_at == default)
            return true;

        int refresh = RefreshIntervalSeconds();
        int maxAge = pnw_sec > 0
            ? Math.Min(refresh + 20, Math.Max(20, pnw_sec - 5))
            : refresh + 20;

        return (DateTime.UtcNow - edge_hash_at).TotalSeconds > maxAge;
    }

    public void CompleteConfigWaiter(bool success)
    {
        Interlocked.Exchange(ref configWaiter, null)?.TrySetResult(success);
    }

    public void CloseSocket()
    {
        var socket = Interlocked.Exchange(ref ws, null);
        if (socket == null)
            return;

        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                socket.Abort();
        }
        catch { }

        try
        {
            socket.Dispose();
        }
        catch { }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        edge_hash = null;
        playlist_hash = null;
        active_resolution = null;
        resolution = null;
        lastreq = default;

        CompleteConfigWaiter(false);

        try
        {
            wscts?.Cancel();
        }
        catch { }

        CloseSocket();

        try
        {
            wscts?.Dispose();
        }
        catch { }

        wscts = null;
    }
}
