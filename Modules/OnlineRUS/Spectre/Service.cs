using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared.Models.Events;
using Shared.Services;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Spectre;

public static class Service
{
    static readonly Regex segRegex = new("/seg-([0-9]+)-", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly object last_time_lock = new();
    static readonly ConcurrentDictionary<string, WatchMux> watchs = new();
    static Timer timer;

    const string GuardToken = "Bearer pXzvbyDGLYyB6VkwsWZDv3iMKZtsXNzpzRyxZUcsKHXxsSeaYakbo3hw9mBFRc5VQTpqAX6BW8aDEqyLaHYcXSQiV6KHYTVTK6MYRphNAy5sBjtrevqkDzKmLqNdfMZGEU9NELjmtKfZy3RNGzCd767sNh1mXEj4tCcvqndHtzmwAbZNkhm4ghDEasodotMBewypNQ56uotJAQGX11csfeRfBAPk8DcUWWkkqzxca8vbnEw12vUFbBzT6hz8ZB3F3dzUhUXoL2cr1WM1bXQArRCS1MUNMz3X5WDMMQoZKxj2AMTRqp7QQX4dDB9B7VzEZTmyFULhm1AcHHMkoMvSVvKYoBoAKLycYAgMHeD4ECJcGEAGpnkJhrV57zQ7";

    public static void Start()
    {
        timer = new Timer(_ =>
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-15);
            foreach (var kvp in watchs)
            {
                var watch = kvp.Value;
                if (watch.lastreq != default && cutoff > watch.lastreq)
                {
                    if (watchs.TryRemove(kvp.Key, out WatchMux removed))
                        removed.Dispose();
                }
            }
        }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    public static void Stop()
    {
        timer?.Dispose();
        timer = null;

        foreach (var kvp in watchs)
        {
            if (watchs.TryRemove(kvp.Key, out WatchMux removed))
                removed.Dispose();
        }
    }


    #region ProxyApiCreateHttpRequest
    async public static Task ProxyApiCreateHttpRequest(EventProxyApiCreateHttpRequest e)
    {
        if (e.plugin == null || !e.plugin.Equals("spectre", StringComparison.OrdinalIgnoreCase))
            return;

        var streamdata = e.decryptLink?.userdata as StreamData;
        if (streamdata?.id == null || !watchs.TryGetValue(streamdata.id, out WatchMux watch) || watch == null || watch.disposed)
        {
            if (ModInit.conf?.debug == true)
                Console.WriteLine("Spectre: watch null");

            e.requestMessage.RequestUri = null;
            return;
        }

        watch.lastreq = DateTime.UtcNow;

        var ct = e.request?.HttpContext?.RequestAborted ?? CancellationToken.None;
        bool isPlaylist = e.uri != null && e.uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

        if (!await EnsureReadyAsync(watch, streamdata.resolution, ct).ConfigureAwait(false))
        {
            if (ModInit.conf?.debug == true)
                Console.WriteLine("Spectre: edge_hash unavailable");

            e.requestMessage.RequestUri = null;
            return;
        }

        string acceptsControls = isPlaylist
            ? watch.NextPlaylistToken()
            : watch.edge_hash;

        if (string.IsNullOrEmpty(acceptsControls))
        {
            e.requestMessage.RequestUri = null;
            return;
        }

        #region current_time
        if (!isPlaylist && e.uri != null)
        {
            var segMatch = segRegex.Match(e.uri.AbsolutePath);
            if (segMatch.Success && int.TryParse(segMatch.Groups[1].Value, out int seg))
            {
                if (25 >= seg)
                {
                    lock (last_time_lock)
                    {
                        watch.current_time = 0;
                        watch.last_time = 0;
                    }
                }
                else
                {
                    bool sendSeeked = false;

                    lock (last_time_lock)
                    {
                        watch.current_time = (seg - 25) * 6;
                        if (watch.last_time == 0)
                            watch.last_time = watch.current_time;

                        if (Math.Abs(watch.current_time - watch.last_time) > 90)
                            sendSeeked = true;

                        watch.last_time = watch.current_time;
                    }

                    if (sendSeeked)
                        await WsSendAsync(watch, "seeked", ct).ConfigureAwait(false);
                }
            }
        }
        #endregion

        #region requestMessage
        string[] range = e.requestMessage.Headers.TryGetValues("Range", out var rangeVals) ? rangeVals.ToArray() : null;
        string[] ifRange = e.requestMessage.Headers.TryGetValues("If-Range", out var ifRangeVals) ? ifRangeVals.ToArray() : null;

        e.requestMessage.Headers.Clear();

        e.requestMessage.Headers.TryAddWithoutValidation("Connection", "keep-alive");
        e.requestMessage.Headers.TryAddWithoutValidation("sec-ch-ua", Http.defaultUaHeaders["sec-ch-ua"]);
        e.requestMessage.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
        e.requestMessage.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
        e.requestMessage.Headers.TryAddWithoutValidation("User-Agent", Http.UserAgent);
        e.requestMessage.Headers.TryAddWithoutValidation("Accept", "*/*");
        e.requestMessage.Headers.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9,uk-UA;q=0.8,uk;q=0.7,en-US;q=0.6,en;q=0.5");
        e.requestMessage.Headers.TryAddWithoutValidation("Accepts-Controls", acceptsControls);
        e.requestMessage.Headers.TryAddWithoutValidation("Authorizations", GuardToken);
        e.requestMessage.Headers.TryAddWithoutValidation("Origin", watch.requestOrigin);
        e.requestMessage.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
        e.requestMessage.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
        e.requestMessage.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
        e.requestMessage.Headers.TryAddWithoutValidation("Referer", watch.requestReferer);
        e.requestMessage.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, deflate, br, zstd");

        if (range != null)
            e.requestMessage.Headers.TryAddWithoutValidation("Range", range);
        if (ifRange != null)
            e.requestMessage.Headers.TryAddWithoutValidation("If-Range", ifRange);

        if (e.requestMessage.Content?.Headers != null)
            e.requestMessage.Content.Headers.Clear();
        #endregion
    }
    #endregion

    #region AddOrUpdate
    async public static Task<bool> AddOrUpdate(string id, WatchMux watch, CancellationToken ct = default)
    {
        if (watch == null || string.IsNullOrEmpty(watch.wsBaseUri))
            return false;

        watch.lastreq = DateTime.UtcNow;
        watch.wscts = new CancellationTokenSource();

        if (!await EnsureReadyAsync(watch, watch.resolution, ct).ConfigureAwait(false))
        {
            watch.Dispose();
            return false;
        }

        _ = Task.Run(() => HeartbeatLoopAsync(watch), CancellationToken.None);

        watchs.AddOrUpdate(
            id,
            watch,
            (_, previous) =>
            {
                previous.Dispose();
                return watch;
            }
        );

        return true;
    }
    #endregion

    #region EnsureReadyAsync
    static async Task<bool> EnsureReadyAsync(WatchMux watch, string targetResolution, CancellationToken ct)
    {
        if (watch.disposed)
            return false;

        string desiredRes = !string.IsNullOrEmpty(targetResolution) ? targetResolution : watch.resolution;

        if (IsReadyFor(watch, desiredRes))
            return true;

        try
        {
            await watch.stateLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            if (watch.disposed)
                return false;

            if (IsReadyFor(watch, desiredRes))
                return true;

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, watch.wscts.Token);

            // First try on existing socket (or connect if closed), retry once with fresh socket on timeout/error.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (watch.disposed || linkedCts.IsCancellationRequested)
                    return false;

                if (attempt > 0)
                    watch.CloseSocket();

                if (watch.ws == null || watch.ws.State != WebSocketState.Open)
                {
                    if (!await ConnectSocketAsync(watch, linkedCts.Token).ConfigureAwait(false))
                        continue;
                }

                if (watch.resolution != desiredRes)
                {
                    watch.playlist_hash = null;
                    watch.resolution = desiredRes;
                }

                var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Interlocked.Exchange(ref watch.configWaiter, waiter)?.TrySetResult(false);

                if (!await WsSendAsync(watch, "playback_start", linkedCts.Token).ConfigureAwait(false))
                    continue;

                try
                {
                    bool ok = await waiter.Task.WaitAsync(TimeSpan.FromSeconds(10), linkedCts.Token).ConfigureAwait(false);
                    if (ok && !string.IsNullOrEmpty(watch.edge_hash) && watch.active_resolution == desiredRes)
                        return true;
                }
                catch (TimeoutException)
                {
                    if (ModInit.conf?.debug == true)
                        Console.WriteLine($"Spectre: config_update timeout (attempt {attempt + 1})");
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }

            return false;
        }
        finally
        {
            watch.stateLock.Release();
        }
    }

    static bool IsReadyFor(WatchMux watch, string desiredRes)
    {
        return !string.IsNullOrEmpty(watch.edge_hash)
            && (string.IsNullOrEmpty(desiredRes) || watch.active_resolution == desiredRes)
            && !watch.IsTokenStale()
            && watch.ws?.State == WebSocketState.Open;
    }
    #endregion

    #region WebSocket
    static async Task<bool> ConnectSocketAsync(WatchMux watch, CancellationToken ct)
    {
        ClientWebSocket ws = null;

        try
        {
            ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("User-Agent", Http.UserAgent);
            if (!string.IsNullOrEmpty(watch.requestOrigin))
                ws.Options.SetRequestHeader("Origin", watch.requestOrigin);
            if (watch.proxy != null)
                ws.Options.Proxy = watch.proxy;
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

            string uri = $"{watch.wsBaseUri}&t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(10));

            await ws.ConnectAsync(new Uri(uri), connectCts.Token).ConfigureAwait(false);

            var old = Interlocked.Exchange(ref watch.ws, ws);
            if (old != null && !ReferenceEquals(old, ws))
            {
                try { old.Abort(); old.Dispose(); } catch { }
            }

            _ = Task.Run(() => ReceiveLoopAsync(watch, ws, watch.wscts.Token), CancellationToken.None);
            return true;
        }
        catch (Exception ex)
        {
            if (ModInit.conf?.debug == true)
                Console.WriteLine("Spectre WS connect error: " + ex.Message);

            try { ws?.Dispose(); } catch { }
            return false;
        }
    }

    static async Task ReceiveLoopAsync(WatchMux watch, ClientWebSocket ws, CancellationToken ct)
    {
        var receiveBuffer = new byte[16 * 1024];

        try
        {
            while (!ct.IsCancellationRequested && !watch.disposed && ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(receiveBuffer), ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || watch.disposed)
                    return;

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (ModInit.conf?.debug == true)
                        Console.WriteLine("Spectre WS closed by server: " + result.CloseStatus);
                    return;
                }

                string message;
                if (result.EndOfMessage)
                {
                    message = Encoding.UTF8.GetString(receiveBuffer, 0, result.Count);
                }
                else
                {
                    using var ms = new MemoryStream();
                    ms.Write(receiveBuffer, 0, result.Count);
                    while (!result.EndOfMessage && !ct.IsCancellationRequested)
                    {
                        result = await ws.ReceiveAsync(new ArraySegment<byte>(receiveBuffer), ct).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                            return;
                        ms.Write(receiveBuffer, 0, result.Count);
                    }
                    message = Encoding.UTF8.GetString(ms.ToArray());
                }

                HandleWsMessage(watch, message);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ModInit.conf?.debug == true)
                Console.WriteLine("Spectre WS receive error: " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(watch.ws, ws))
                watch.CloseSocket();
            else
            {
                try { ws.Dispose(); } catch { }
            }

            watch.CompleteConfigWaiter(false);
        }
    }

    static void HandleWsMessage(WatchMux watch, string message)
    {
        if (string.IsNullOrEmpty(message))
            return;

        try
        {
            var jo = JObject.Parse(message);
            if (!string.Equals(jo.Value<string>("type"), "config_update", StringComparison.Ordinal))
                return;

            string hash = jo.Value<string>("edge_hash");
            if (string.IsNullOrEmpty(hash))
                return;

            watch.edge_hash = hash;
            watch.edge_hash_at = DateTime.UtcNow;
            watch.active_resolution = watch.resolution;

            string playlistHash = jo.Value<string>("playlist_hash");
            if (!string.IsNullOrEmpty(playlistHash))
                watch.playlist_hash = playlistHash;

            int ttl = jo.Value<int?>("ttl") ?? 0;
            if (ttl > 0)
                watch.ttl_sec = ttl;

            if (ModInit.conf?.debug == true)
                Console.WriteLine($"Spectre config_update: res={watch.active_resolution} ttl={watch.ttl_sec} edge={watch.edge_hash}");

            watch.CompleteConfigWaiter(true);
        }
        catch { }
    }

    static async Task HeartbeatLoopAsync(WatchMux watch)
    {
        var ct = watch.wscts.Token;

        while (!ct.IsCancellationRequested && !watch.disposed)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || watch.disposed)
                    return;

                if (watch.lastreq != default && (DateTime.UtcNow - watch.lastreq) > TimeSpan.FromMinutes(15))
                    return;

                if (watch.lastreq != default && (DateTime.UtcNow - watch.lastreq) > TimeSpan.FromMinutes(5))
                    continue;

                if (watch.ws == null || watch.ws.State != WebSocketState.Open)
                {
                    await EnsureReadyAsync(watch, watch.resolution, ct).ConfigureAwait(false);
                    continue;
                }

                if (watch.stateLock.CurrentCount == 0)
                    continue;

                await WsSendAsync(watch, "playing", ct).ConfigureAwait(false);

                if (watch.edge_hash_at != default &&
                    (DateTime.UtcNow - watch.edge_hash_at).TotalSeconds >= watch.RefreshIntervalSeconds())
                {
                    await WsSendAsync(watch, "playback_start", ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch { }
        }
    }
    #endregion

    #region WsSendAsync
    static async Task<bool> WsSendAsync(WatchMux watch, string type, CancellationToken ct)
    {
        var ws = watch.ws;
        if (ws == null || ws.State != WebSocketState.Open)
            return false;

        string payload = JsonConvert.SerializeObject(new
        {
            type = type,
            current_time = watch.current_time,
            resolution = watch.resolution ?? string.Empty,
            track_id = string.IsNullOrEmpty(watch.track_id) ? "1" : watch.track_id,
            speed = 1,
            subtitle = -1,
            ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        if (ModInit.conf?.debug == true)
            Console.WriteLine($"Spectre WS -> {type} (res={watch.resolution}, t={watch.current_time})");

        bool locked = false;
        try
        {
            await watch.sendLock.WaitAsync(ct).ConfigureAwait(false);
            locked = true;

            ws = watch.ws;
            if (ws == null || ws.State != WebSocketState.Open)
                return false;

            byte[] bytes = Encoding.UTF8.GetBytes(payload);
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (locked)
                watch.sendLock.Release();
        }
    }
    #endregion
}
