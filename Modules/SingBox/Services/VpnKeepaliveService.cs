using SingBox.Models;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SingBox.Services;

internal sealed record KeepaliveProbeResult(bool Ok, int LatencyMs, string? Error);

internal static class VpnKeepaliveService
{
    static readonly object _lock = new();
    static readonly SemaphoreSlim _checkLock = new(1, 1);
    static readonly ConcurrentDictionary<string, int> _failures = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, byte> _reportedDown = new(StringComparer.OrdinalIgnoreCase);

    static CancellationTokenSource? _cts;
    static DateTimeOffset? _lastCheckAt;
    static DateTimeOffset? _lastRestartAt;
    static string? _lastRestartReason;
    static long _totalChecks;
    static long _autoRestarts;

    internal static Func<string, string, int, CancellationToken, Task<KeepaliveProbeResult>>? CustomProbeDelegate { get; set; }
    internal static Func<CancellationToken, Task<(bool ok, string? error)>>? CustomRestartDelegate { get; set; }

    public static bool IsRunning => _cts != null && !_cts.IsCancellationRequested;

    public static object GetStatus()
    {
        var policy = StateStore.State.keepalive ?? new KeepalivePolicy();
        var unhealthy = _failures
            .Where(kv => kv.Value >= Math.Max(1, policy.failThreshold))
            .Select(kv => new { id = kv.Key, consecutiveFailures = kv.Value })
            .OrderBy(x => x.id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new
        {
            enabled = policy.enable,
            running = IsRunning,
            intervalSeconds = policy.intervalSeconds,
            probeUrl = policy.probeUrl,
            failThreshold = policy.failThreshold,
            lastCheckAt = _lastCheckAt,
            totalChecks = Interlocked.Read(ref _totalChecks),
            autoRestarts = Interlocked.Read(ref _autoRestarts),
            lastRestartAt = _lastRestartAt,
            lastRestartReason = _lastRestartReason,
            unhealthy
        };
    }

    public static void Start()
    {
        lock (_lock)
        {
            if (IsRunning)
                return;

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _ = Task.Run(() => LoopAsync(token), token);
        }
    }

    public static void Stop()
    {
        lock (_lock)
        {
            try { _cts?.Cancel(); } catch { }
            try { _cts?.Dispose(); } catch { }
            _cts = null;
        }
    }

    public static void ResetStats()
    {
        _failures.Clear();
        _lastCheckAt = null;
        _lastRestartAt = null;
        _lastRestartReason = null;
        Interlocked.Exchange(ref _totalChecks, 0);
        Interlocked.Exchange(ref _autoRestarts, 0);
    }

    static async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunCheckNowAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                SingBoxProcessManager.AppendLog($"keepalive error: {ex.Message}");
            }

            int interval = Math.Clamp(StateStore.State.keepalive?.intervalSeconds ?? 30, 10, 3600);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public static async Task<object> RunCheckNowAsync(CancellationToken ct = default)
    {
        if (!await _checkLock.WaitAsync(0, ct).ConfigureAwait(false))
            return new { skipped = true, status = GetStatus() };

        try
        {
            var conf = ModInit.conf;
            var state = StateStore.SnapshotState();
            var policy = state.keepalive ?? new KeepalivePolicy();

            if (!conf.enable || !policy.enable)
                return new { skipped = true, status = GetStatus() };

            Interlocked.Increment(ref _totalChecks);
            _lastCheckAt = DateTimeOffset.UtcNow;

            bool needsManaged = SingBoxProcessManager.NeedsManagedProcess(conf, state);
            if (needsManaged && !SingBoxProcessManager.IsRunning && CanRestartNow(policy))
            {
                await TriggerManagedRestartAsync("managed sing-box process not running", ct).ConfigureAwait(false);
            }

            var enabledProfiles = state.profiles.Where(p => p.enabled).ToList();
            if (enabledProfiles.Count == 0)
                return new { checkedCount = 0, status = GetStatus() };

            int threshold = Math.Clamp(policy.failThreshold, 1, 20);
            int timeoutMs = Math.Clamp(policy.timeoutMs, 1000, 30000);
            string probeUrl = string.IsNullOrWhiteSpace(policy.probeUrl)
                ? "http://connectivitycheck.gstatic.com/generate_204"
                : policy.probeUrl.Trim();

            using var gate = new SemaphoreSlim(6, 6);
            var tasks = enabledProfiles.Select(async profile =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var res = await ProbeProfileAsync(profile, probeUrl, policy.clashApiUrl, timeoutMs, ct).ConfigureAwait(false);
                    return (profile, res);
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var newlyFailed = new List<(string id, int count, string error)>();
            var recovered = new List<string>();
            int managedTotal = 0;
            int managedFailed = 0;

            foreach (var (profile, res) in results)
            {
                bool isExternal = SingBoxProcessManager.IsExternalProfile(profile, conf);
                if (!isExternal)
                    managedTotal++;

                int prev = _failures.TryGetValue(profile.id, out int oldCount) ? oldCount : Math.Max(0, profile.consecutiveFailures);

                if (res.Ok)
                {
                    _failures[profile.id] = 0;
                    if (prev >= threshold)
                        recovered.Add(profile.id);
                }
                else
                {
                    int next = prev + 1;
                    _failures[profile.id] = next;
                    if (next >= threshold)
                    {
                        if (!isExternal)
                            managedFailed++;
                        newlyFailed.Add((profile.id, next, res.Error ?? "probe failed"));
                    }
                }
            }

            StateStore.UpdateState(s =>
            {
                foreach (var (profile, res) in results)
                {
                    var target = s.profiles.FirstOrDefault(p => string.Equals(p.id, profile.id, StringComparison.OrdinalIgnoreCase));
                    if (target == null)
                        continue;

                    target.lastTestedAt = now;
                    target.consecutiveFailures = _failures.TryGetValue(profile.id, out int c) ? c : 0;
                    if (res.Ok)
                    {
                        target.lastPingMs = res.LatencyMs;
                        target.lastError = null;
                    }
                    else
                    {
                        target.lastPingMs = null;
                        target.lastError = res.Error;
                    }
                }
            });

            foreach (string id in recovered)
            {
                _reportedDown.TryRemove(id, out _);
                SmartDomainRouter.ClearOutboundCooldowns(id);
                SingBoxProcessManager.AppendLog($"keepalive: {id} recovered");
            }

            foreach (var (id, count, error) in newlyFailed)
            {
                bool crossed = count == threshold || !_reportedDown.ContainsKey(id);
                _reportedDown[id] = 0;
                int moved = SmartDomainRouter.FailoverFromOutbound(id, $"keepalive failed ({count}x): {error}", closeTunnels: crossed);
                if (crossed || moved > 0)
                    SingBoxProcessManager.AppendLog($"keepalive: {id} down ({count}x: {error}), failed over {moved} binding(s)");
            }

            if (needsManaged && policy.restartProcessOnAllFailed &&
                managedTotal > 0 && managedFailed == managedTotal && CanRestartNow(policy))
            {
                await TriggerManagedRestartAsync($"all {managedTotal} managed outbound(s) failed keepalive", ct).ConfigureAwait(false);
                foreach (var p in enabledProfiles.Where(p => !SingBoxProcessManager.IsExternalProfile(p, conf)))
                    _failures[p.id] = 0;
            }

            return new
            {
                checkedCount = results.Length,
                healthy = results.Count(r => r.res.Ok),
                failed = results.Count(r => !r.res.Ok),
                status = GetStatus()
            };
        }
        finally
        {
            _checkLock.Release();
        }
    }

    static bool CanRestartNow(KeepalivePolicy policy)
    {
        if (!_lastRestartAt.HasValue)
            return true;

        int backoff = Math.Clamp(policy.restartBackoffSeconds, 5, 3600);
        return _lastRestartAt.Value.AddSeconds(backoff) <= DateTimeOffset.UtcNow;
    }

    static async Task TriggerManagedRestartAsync(string reason, CancellationToken ct)
    {
        _lastRestartAt = DateTimeOffset.UtcNow;
        _lastRestartReason = reason;
        Interlocked.Increment(ref _autoRestarts);
        SingBoxProcessManager.AppendLog($"keepalive auto-restart: {reason}");

        if (CustomRestartDelegate != null)
            await CustomRestartDelegate(ct).ConfigureAwait(false);
        else
            await SingBoxProcessManager.ApplyAndRestartAsync(ct).ConfigureAwait(false);
    }

    static async Task<KeepaliveProbeResult> ProbeProfileAsync(
        VpnProfile profile,
        string probeUrl,
        string? clashApiUrl,
        int timeoutMs,
        CancellationToken ct)
    {
        if (CustomProbeDelegate != null)
            return await CustomProbeDelegate(profile.id, probeUrl, timeoutMs, ct).ConfigureAwait(false);

        var sw = Stopwatch.StartNew();
        try
        {
            if (!string.IsNullOrWhiteSpace(clashApiUrl))
            {
                string tag = profile.outbound?.Value<string>("tag") ?? profile.id;
                string api = $"{clashApiUrl.TrimEnd('/')}/proxies/{Uri.EscapeDataString(tag)}/delay?timeout={timeoutMs}&url={Uri.EscapeDataString(probeUrl)}";
                using var clashClient = new HttpClient { Timeout = TimeSpan.FromMilliseconds(timeoutMs + 2000) };
                using var clashResp = await clashClient.GetAsync(api, ct).ConfigureAwait(false);
                sw.Stop();
                if (clashResp.IsSuccessStatusCode)
                    return new KeepaliveProbeResult(true, (int)sw.ElapsedMilliseconds, null);
                return new KeepaliveProbeResult(false, (int)sw.ElapsedMilliseconds, $"clash delay HTTP {(int)clashResp.StatusCode}");
            }

            var proxy = SingBoxProcessManager.CreateWebProxyForOutbound(profile.id);
            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                UseProxy = proxy != null,
                Proxy = proxy
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(timeoutMs) };
            using var req = new HttpRequestMessage(HttpMethod.Get, probeUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", "Lampac-SingBox-Keepalive/1.0");
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            sw.Stop();

            int code = (int)resp.StatusCode;
            if (code is >= 200 and < 400)
                return new KeepaliveProbeResult(true, (int)sw.ElapsedMilliseconds, null);

            return new KeepaliveProbeResult(false, (int)sw.ElapsedMilliseconds, $"HTTP {code}");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new KeepaliveProbeResult(false, (int)sw.ElapsedMilliseconds, ex.Message);
        }
    }
}
