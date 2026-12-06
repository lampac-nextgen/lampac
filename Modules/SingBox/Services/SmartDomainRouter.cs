using SingBox.Models;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SingBox.Services;

internal enum ProbeClass
{
    Ok,
    NotFound,
    Denied,
    Failed
}

internal enum ResolvedMode
{
    Bypass,
    Direct,
    Pinned,
    Smart
}

internal sealed record RawProbeResult(
    string OutboundId,
    ProbeClass Class,
    int? StatusCode,
    int LatencyMs,
    string? Reason
);

internal sealed record RouteResolution(
    ResolvedMode Mode,
    string? OutboundId,
    RouteRule? Rule,
    string Domain,
    string BindingKey
);

internal static class SmartDomainRouter
{
    static readonly ConcurrentDictionary<string, SemaphoreSlim> _domainLocks = new(StringComparer.OrdinalIgnoreCase);

    internal static Func<string, string, int, CancellationToken, Task<RawProbeResult>>? CustomProbeDelegate { get; set; }

    public static RouteResolution Resolve(string url, string? providerName = null)
    {
        var state = StateStore.State;
        string domain = ExtractHost(url);
        if (string.IsNullOrEmpty(domain))
            return new RouteResolution(ResolvedMode.Bypass, null, null, "", "");

        if (IsBypassDomain(domain, state.smart))
            return new RouteResolution(ResolvedMode.Direct, "direct", null, domain, domain);

        RouteRule? rule = MatchRule(state.routes, url, domain, providerName);
        string bindingKey = GetBindingKey(domain, rule);
        if (rule != null)
        {
            if (rule.mode == "direct")
                return new RouteResolution(ResolvedMode.Direct, "direct", rule, domain, bindingKey);

            if (rule.mode == "outbound" && !string.IsNullOrWhiteSpace(rule.outboundId))
            {
                bool exists = string.Equals(rule.outboundId, "direct", StringComparison.OrdinalIgnoreCase) ||
                    state.profiles.Any(p => p.enabled && string.Equals(p.id, rule.outboundId, StringComparison.OrdinalIgnoreCase));
                if (exists)
                    return new RouteResolution(ResolvedMode.Pinned, rule.outboundId, rule, domain, bindingKey);
            }

            if (rule.mode == "smart" && state.smart.enable)
                return ResolveSmartCached(domain, bindingKey, rule, state);
        }

        if (state.smart.enable && state.smart.globalSmartMode)
            return ResolveSmartCached(domain, domain, null, state);

        return new RouteResolution(ResolvedMode.Bypass, null, null, domain, domain);
    }

    internal static RouteRule? MatchProviderRule(string? providerName)
    {
        if (string.IsNullOrWhiteSpace(providerName))
            return null;

        var rules = StateStore.State.routes;
        if (rules == null || rules.Count == 0)
            return null;

        return rules.FirstOrDefault(r =>
            r.enabled &&
            r.matchType == "provider" &&
            string.Equals(r.pattern?.Trim(), providerName.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    internal static string GetBindingKey(string domain, RouteRule? rule)
    {
        if (rule != null && rule.matchType == "provider" && !string.IsNullOrWhiteSpace(rule.pattern))
            return $"provider:{rule.pattern.Trim().ToLowerInvariant()}";
        return domain;
    }

    static RouteResolution ResolveSmartCached(string domain, string bindingKey, RouteRule? rule, SingBoxState state)
    {
        var binding = StateStore.GetBinding(bindingKey);
        if (binding != null && !string.IsNullOrWhiteSpace(binding.activeOutboundId))
        {
            if (IsCandidateAllowed(binding.activeOutboundId, state, rule) &&
                !IsOnCooldown(binding, binding.activeOutboundId))
            {
                bool stale = !binding.pinnedManually &&
                    state.smart.reprobeIntervalMinutes > 0 &&
                    binding.lastProbedAt.HasValue &&
                    binding.lastProbedAt.Value.AddMinutes(state.smart.reprobeIntervalMinutes) < DateTimeOffset.UtcNow;

                if (!stale)
                    return new RouteResolution(ResolvedMode.Smart, binding.activeOutboundId, rule, domain, bindingKey);
            }
        }

        return new RouteResolution(ResolvedMode.Smart, null, rule, domain, bindingKey);
    }

    public static async Task<DomainBinding> EnsureSelectedAsync(
        string url,
        RouteRule? rule = null,
        bool forceReprobe = false,
        bool waitAll = false,
        CancellationToken ct = default)
    {
        string domain = ExtractHost(url);
        if (string.IsNullOrEmpty(domain))
            throw new ArgumentException("invalid url", nameof(url));

        string bindingKey = GetBindingKey(domain, rule);
        var state = StateStore.SnapshotState();
        var existing = StateStore.GetBinding(bindingKey);

        if (!forceReprobe && existing != null && !string.IsNullOrWhiteSpace(existing.activeOutboundId))
        {
            if (IsCandidateAllowed(existing.activeOutboundId, state, rule) &&
                !IsOnCooldown(existing, existing.activeOutboundId))
            {
                bool stale = !existing.pinnedManually &&
                    state.smart.reprobeIntervalMinutes > 0 &&
                    existing.lastProbedAt.HasValue &&
                    existing.lastProbedAt.Value.AddMinutes(state.smart.reprobeIntervalMinutes) < DateTimeOffset.UtcNow;

                if (!stale)
                    return existing;
            }
        }

        SemaphoreSlim sem = _domainLocks.GetOrAdd(bindingKey, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            state = StateStore.SnapshotState();
            existing = StateStore.GetBinding(bindingKey);

            if (!forceReprobe && existing != null && !string.IsNullOrWhiteSpace(existing.activeOutboundId) &&
                IsCandidateAllowed(existing.activeOutboundId, state, rule) &&
                !IsOnCooldown(existing, existing.activeOutboundId))
            {
                bool stale = !existing.pinnedManually &&
                    state.smart.reprobeIntervalMinutes > 0 &&
                    existing.lastProbedAt.HasValue &&
                    existing.lastProbedAt.Value.AddMinutes(state.smart.reprobeIntervalMinutes) < DateTimeOffset.UtcNow;

                if (!stale)
                    return existing;
            }

            return await ProbeAllUnlockedAsync(bindingKey, domain, url, state, rule, existing, waitAll, ct).ConfigureAwait(false);
        }
        finally
        {
            sem.Release();
        }
    }

    static async Task<DomainBinding> ProbeAllUnlockedAsync(
        string bindingKey,
        string domain,
        string probeUrl,
        SingBoxState state,
        RouteRule? rule,
        DomainBinding? previous,
        bool waitAll,
        CancellationToken ct)
    {
        var candidates = GetCandidates(state, rule);
        if (!waitAll && previous != null && candidates.Count > 1)
        {
            var nonCooled = candidates.Where(id => !IsOnCooldown(previous, id)).ToList();
            if (nonCooled.Count > 0)
                candidates = nonCooled;
        }
        int timeoutMs = Math.Clamp(state.smart.probeTimeoutMs, 1000, 30000);
        int directGraceMs = Math.Clamp(state.smart.directGraceMs, 0, 2000);
        int notFoundGraceMs = Math.Clamp(state.smart.notFoundGraceMs, 0, 3000);

        string normalizedUrl = probeUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            probeUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? probeUrl
            : $"https://{domain}/";

        var probeCts = waitAll
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : new CancellationTokenSource();
        probeCts.CancelAfter(timeoutMs);

        var pending = candidates
            .Select(id => ProbeSingleAsync(id, normalizedUrl, state.smart, timeoutMs, probeCts.Token))
            .ToList();

        if (waitAll)
        {
            try
            {
                RawProbeResult[] all = await Task.WhenAll(pending).ConfigureAwait(false);
                return PersistConsensus(bindingKey, normalizedUrl, state, previous, all.ToList(), isFinal: true, clearCooldowns: true);
            }
            finally
            {
                probeCts.Dispose();
            }
        }

        bool hasDirectCandidate = candidates.Any(c => string.Equals(c, "direct", StringComparison.OrdinalIgnoreCase));
        var completed = new List<RawProbeResult>(candidates.Count);
        DateTimeOffset? firstOkAt = null;
        DateTimeOffset? firstNotFoundAt = null;

        while (pending.Count > 0)
        {
            bool hasOk = firstOkAt.HasValue;
            bool directDone = !hasDirectCandidate || completed.Any(r => string.Equals(r.OutboundId, "direct", StringComparison.OrdinalIgnoreCase));

            if (hasOk && (!state.smart.preferDirect || directDone))
                break;

            DateTimeOffset? deadline = null;
            if (hasOk && state.smart.preferDirect && !directDone)
                deadline = firstOkAt!.Value.AddMilliseconds(directGraceMs);
            else if (!hasOk && firstNotFoundAt.HasValue)
                deadline = firstNotFoundAt.Value.AddMilliseconds(notFoundGraceMs);

            Task? delayTask = null;
            if (deadline.HasValue)
            {
                int remainingMs = (int)(deadline.Value - DateTimeOffset.UtcNow).TotalMilliseconds;
                if (remainingMs <= 0)
                    break;
                delayTask = Task.Delay(remainingMs, ct);
            }

            Task finished;
            if (delayTask != null)
            {
                var allWait = new List<Task>(pending.Count + 1);
                allWait.AddRange(pending);
                allWait.Add(delayTask);
                finished = await Task.WhenAny(allWait).ConfigureAwait(false);
                if (ReferenceEquals(finished, delayTask))
                    break;
            }
            else
            {
                finished = await Task.WhenAny(pending).ConfigureAwait(false);
            }

            if (finished is Task<RawProbeResult> probeTask)
            {
                pending.Remove(probeTask);
                RawProbeResult res;
                try { res = await probeTask.ConfigureAwait(false); }
                catch (Exception ex) { res = new RawProbeResult("unknown", ProbeClass.Failed, null, timeoutMs, ex.Message); }

                completed.Add(res);
                if (res.Class == ProbeClass.Ok)
                    firstOkAt ??= DateTimeOffset.UtcNow;
                else if (res.Class == ProbeClass.NotFound)
                    firstNotFoundAt ??= DateTimeOffset.UtcNow;
            }
        }

        var fastBinding = PersistConsensus(bindingKey, normalizedUrl, state, previous, completed, isFinal: pending.Count == 0, clearCooldowns: false);

        if (pending.Count > 0)
        {
            var initialSnapshot = completed.ToList();
            var remainingTasks = pending.ToList();
            _ = Task.Run(async () =>
            {
                try
                {
                    RawProbeResult[] rest = await Task.WhenAll(remainingTasks).ConfigureAwait(false);
                    var full = new List<RawProbeResult>(initialSnapshot.Count + rest.Length);
                    full.AddRange(initialSnapshot);
                    full.AddRange(rest);
                    MergeBackgroundConsensus(bindingKey, normalizedUrl, state, full);
                }
                catch { }
                finally
                {
                    probeCts.Dispose();
                }
            });
        }
        else
        {
            probeCts.Dispose();
        }

        return fastBinding;
    }

    static DomainBinding PersistConsensus(
        string domain,
        string normalizedUrl,
        SingBoxState state,
        DomainBinding? previous,
        List<RawProbeResult> results,
        bool isFinal,
        bool clearCooldowns)
    {
        (List<string> available, List<ProbeOutcome> outcomes, string? selected) =
            FinalizeConsensus(state.smart, state.profiles, results);

        var binding = previous ?? new DomainBinding { domain = domain };
        binding.probes = outcomes;
        binding.availableOutbounds = available;
        binding.lastProbeUrl = normalizedUrl;
        binding.lastProbedAt = DateTimeOffset.UtcNow;

        if (clearCooldowns)
        {
            binding.cooldowns.Clear();
        }
        else if (binding.cooldowns.Count > 0)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            foreach (var expired in binding.cooldowns.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
                binding.cooldowns.Remove(expired);
        }

        if (!binding.pinnedManually || string.IsNullOrWhiteSpace(binding.activeOutboundId))
            binding.activeOutboundId = available.FirstOrDefault(id => !IsOnCooldown(binding, id)) ?? selected;

        binding.lastError = binding.activeOutboundId == null ? "no working outbound found" : null;

        StateStore.UpsertBinding(binding);
        SingBoxProcessManager.AppendLog(
            $"smart probe{(isFinal ? "" : " (fast)")} [{domain}]: active={binding.activeOutboundId ?? "none"}, available=[{string.Join(",", available)}]");
        return binding;
    }

    static void MergeBackgroundConsensus(
        string domain,
        string normalizedUrl,
        SingBoxState state,
        List<RawProbeResult> fullResults)
    {
        (List<string> available, List<ProbeOutcome> outcomes, string? selected) =
            FinalizeConsensus(state.smart, state.profiles, fullResults);

        var current = StateStore.GetBinding(domain) ?? new DomainBinding { domain = domain };
        current.probes = outcomes;
        current.availableOutbounds = available;
        current.lastProbeUrl = normalizedUrl;
        current.lastProbedAt = DateTimeOffset.UtcNow;

        if (!current.pinnedManually)
        {
            bool activeStillAvailable = !string.IsNullOrWhiteSpace(current.activeOutboundId) &&
                available.Contains(current.activeOutboundId, StringComparer.OrdinalIgnoreCase) &&
                !IsOnCooldown(current, current.activeOutboundId);

            if (!activeStillAvailable)
                current.activeOutboundId = available.FirstOrDefault(id => !IsOnCooldown(current, id)) ?? selected;
        }

        current.lastError = current.activeOutboundId == null ? "no working outbound found" : null;
        StateStore.UpsertBinding(current);
        SingBoxProcessManager.AppendLog(
            $"smart consensus [{domain}]: active={current.activeOutboundId ?? "none"}, available=[{string.Join(",", available)}]");
    }

    internal static (List<string> available, List<ProbeOutcome> outcomes, string? selected) FinalizeConsensus(
        SmartRoutingPolicy policy,
        List<VpnProfile> profiles,
        List<RawProbeResult> rawResults)
    {
        bool anyHealthy = rawResults.Any(r => r.Class == ProbeClass.Ok);
        var profileMap = profiles.ToDictionary(p => p.id, p => p, StringComparer.OrdinalIgnoreCase);

        var outcomes = new List<ProbeOutcome>(rawResults.Count);
        var working = new List<(string id, bool isDirect, int priority, int latency, int failures)>();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        foreach (var r in rawResults)
        {
            bool available;
            bool softBlocked404 = false;
            string? reason = r.Reason;

            if (r.Class == ProbeClass.Ok)
            {
                available = true;
            }
            else if (r.Class == ProbeClass.NotFound)
            {
                if (policy.comparative404Detection && anyHealthy)
                {
                    available = false;
                    softBlocked404 = true;
                    reason = $"soft-block: status {r.StatusCode} while other outbounds returned 2xx/3xx";
                }
                else
                {
                    available = true;
                    reason = $"status {r.StatusCode} accepted (no outbound returned 2xx/3xx)";
                }
            }
            else
            {
                available = false;
            }

            outcomes.Add(new ProbeOutcome
            {
                outboundId = r.OutboundId,
                available = available,
                softBlocked404 = softBlocked404,
                statusCode = r.StatusCode,
                latencyMs = r.LatencyMs,
                reason = reason,
                checkedAt = now
            });

            if (available)
            {
                bool isDirect = string.Equals(r.OutboundId, "direct", StringComparison.OrdinalIgnoreCase);
                profileMap.TryGetValue(r.OutboundId, out var prof);
                int prio = prof?.priority ?? 100;
                int failures = Math.Max(0, prof?.consecutiveFailures ?? 0);
                working.Add((r.OutboundId, isDirect, prio, Math.Max(0, r.LatencyMs), failures));
            }
        }

        int minVpnPriority = working.Where(w => !w.isDirect).Select(w => w.priority).DefaultIfEmpty(0).Min();

        double Score((string id, bool isDirect, int priority, int latency, int failures) w)
        {
            if (w.isDirect)
                return policy.preferDirect ? double.NegativeInfinity : double.PositiveInfinity;
            return w.latency + Math.Max(0, w.priority - minVpnPriority) * 0.25 + w.failures * 500.0;
        }

        List<string> availableIds = working
            .OrderBy(Score)
            .ThenBy(w => w.latency)
            .ThenBy(w => w.priority)
            .ThenBy(w => w.id, StringComparer.OrdinalIgnoreCase)
            .Select(w => w.id)
            .ToList();

        return (availableIds, outcomes, availableIds.FirstOrDefault());
    }

    internal static (ProbeClass cls, string? reason) EvaluateResponse(
        SmartRoutingPolicy policy,
        int statusCode,
        IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
    {
        if (policy.denyHeaders != null && policy.denyHeaders.Count > 0)
        {
            foreach (var h in headers)
            {
                foreach (var rule in policy.denyHeaders)
                {
                    if (string.IsNullOrWhiteSpace(rule.name))
                        continue;

                    if (!string.Equals(h.Key, rule.name, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (string.IsNullOrWhiteSpace(rule.contains))
                        return (ProbeClass.Denied, $"denied header {h.Key}");

                    foreach (string val in h.Value)
                    {
                        if (val.Contains(rule.contains, StringComparison.OrdinalIgnoreCase))
                            return (ProbeClass.Denied, $"denied header {h.Key}: {rule.contains}");
                    }
                }
            }
        }

        if (statusCode is >= 200 and < 400)
            return (ProbeClass.Ok, null);

        if (statusCode is 401 or 404 or 405 or 410)
            return (ProbeClass.NotFound, $"status {statusCode}");

        if (policy.denyStatusCodes != null && policy.denyStatusCodes.Contains(statusCode))
            return (ProbeClass.Denied, $"denied status {statusCode}");

        return (ProbeClass.Failed, $"status {statusCode}");
    }

    static async Task<RawProbeResult> ProbeSingleAsync(
        string outboundId,
        string url,
        SmartRoutingPolicy policy,
        int timeoutMs,
        CancellationToken ct)
    {
        if (CustomProbeDelegate != null)
            return await CustomProbeDelegate(outboundId, url, timeoutMs, ct).ConfigureAwait(false);

        var sw = Stopwatch.StartNew();
        try
        {
            var proxy = SingBoxProcessManager.CreateWebProxyForOutbound(outboundId);
            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                UseProxy = proxy != null,
                Proxy = proxy
            };

            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(timeoutMs) };
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            req.Headers.TryAddWithoutValidation("Range", "bytes=0-1023");

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            sw.Stop();

            int code = (int)resp.StatusCode;
            var allHeaders = resp.Headers.Concat(resp.Content.Headers);
            (ProbeClass cls, string? reason) = EvaluateResponse(policy, code, allHeaders);

            return new RawProbeResult(outboundId, cls, code, (int)sw.ElapsedMilliseconds, reason);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new RawProbeResult(outboundId, ProbeClass.Failed, null, (int)sw.ElapsedMilliseconds, ex.Message);
        }
    }

    public static string? ReportFailure(string domain, string failedOutboundId, string reason, RouteRule? rule = null)
    {
        if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(failedOutboundId))
            return null;

        string host = domain.Trim().ToLowerInvariant();
        var state = StateStore.SnapshotState();
        var binding = StateStore.GetBinding(host) ?? new DomainBinding { domain = host };

        binding.failCount++;
        binding.lastError = $"{failedOutboundId}: {reason}";

        if (binding.pinnedManually)
        {
            StateStore.UpsertBinding(binding);
            return binding.activeOutboundId;
        }

        int cooldownSec = Math.Max(5, state.smart.cooldownSeconds);
        binding.cooldowns[failedOutboundId] = DateTimeOffset.UtcNow.AddSeconds(cooldownSec);

        string? next = binding.availableOutbounds.FirstOrDefault(id =>
            !string.Equals(id, failedOutboundId, StringComparison.OrdinalIgnoreCase) &&
            IsCandidateAllowed(id, state, rule) &&
            !IsOnCooldown(binding, id));

        binding.activeOutboundId = next;
        StateStore.UpsertBinding(binding);

        SingBoxProcessManager.AppendLog($"smart failover [{host}]: {failedOutboundId} failed ({reason}) -> next={next ?? "reprobe"}");
        return next;
    }

    public static int FailoverFromOutbound(string failedOutboundId, string reason)
    {
        if (string.IsNullOrWhiteSpace(failedOutboundId))
            return 0;

        int affected = 0;
        var bindings = StateStore.GetBindings();
        foreach (var b in bindings)
        {
            if (b.pinnedManually)
                continue;

            if (string.Equals(b.activeOutboundId, failedOutboundId, StringComparison.OrdinalIgnoreCase))
            {
                ReportFailure(b.domain, failedOutboundId, reason);
                affected++;
            }
        }
        return affected;
    }

    public static void ClearOutboundCooldowns(string outboundId)
    {
        if (string.IsNullOrWhiteSpace(outboundId))
            return;

        foreach (var b in StateStore.GetBindings())
        {
            if (b.cooldowns != null && b.cooldowns.Remove(outboundId))
                StateStore.UpsertBinding(b);
        }
    }

    public static void ReportLiveResponse(string url, string? outboundId, int statusCode, IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
    {
        if (string.IsNullOrWhiteSpace(outboundId))
            return;

        string domain = ExtractHost(url);
        if (string.IsNullOrEmpty(domain))
            return;

        var policy = StateStore.State.smart;
        (ProbeClass cls, string? reason) = EvaluateResponse(policy, statusCode, headers);
        if (cls == ProbeClass.Denied)
            ReportFailure(domain, outboundId, reason ?? $"status {statusCode}");
    }

    public static async Task<object> TestProfileAsync(string profileId, string? testUrl = null, CancellationToken ct = default)
    {
        string url = string.IsNullOrWhiteSpace(testUrl) ? "https://api.ipify.org" : testUrl.Trim();
        var sw = Stopwatch.StartNew();
        try
        {
            var proxy = SingBoxProcessManager.CreateWebProxyForOutbound(profileId);
            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                UseProxy = proxy != null,
                Proxy = proxy
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            string body = (await client.GetStringAsync(url, ct).ConfigureAwait(false)).Trim();
            sw.Stop();

            string ip = body.Length <= 64 ? body : body[..64];
            if (!string.Equals(profileId, "direct", StringComparison.OrdinalIgnoreCase))
            {
                StateStore.UpdateState(s =>
                {
                    var p = s.profiles.FirstOrDefault(x => string.Equals(x.id, profileId, StringComparison.OrdinalIgnoreCase));
                    if (p != null)
                    {
                        p.lastPingMs = (int)sw.ElapsedMilliseconds;
                        p.lastExternalIp = ip;
                        p.lastError = null;
                        p.lastTestedAt = DateTimeOffset.UtcNow;
                    }
                });
            }

            return new { ok = true, id = profileId, latencyMs = (int)sw.ElapsedMilliseconds, ip };
        }
        catch (Exception ex)
        {
            sw.Stop();
            if (!string.Equals(profileId, "direct", StringComparison.OrdinalIgnoreCase))
            {
                StateStore.UpdateState(s =>
                {
                    var p = s.profiles.FirstOrDefault(x => string.Equals(x.id, profileId, StringComparison.OrdinalIgnoreCase));
                    if (p != null)
                    {
                        p.lastPingMs = null;
                        p.lastError = ex.Message;
                        p.lastTestedAt = DateTimeOffset.UtcNow;
                    }
                });
            }

            return new { ok = false, id = profileId, latencyMs = (int)sw.ElapsedMilliseconds, error = ex.Message };
        }
    }

    internal static List<string> GetCandidates(SingBoxState state, RouteRule? rule)
    {
        var list = new List<string>();
        bool includeDirect = rule?.includeDirect ?? state.smart.includeDirect;

        if (includeDirect)
            list.Add("direct");

        IEnumerable<VpnProfile> profiles = state.profiles.Where(p => p.enabled);
        if (rule?.smartPool != null && rule.smartPool.Count > 0)
        {
            var poolSet = new HashSet<string>(rule.smartPool, StringComparer.OrdinalIgnoreCase);
            profiles = profiles.Where(p => poolSet.Contains(p.id));
        }

        foreach (var p in profiles.OrderBy(p => p.priority).ThenBy(p => p.id, StringComparer.OrdinalIgnoreCase))
            list.Add(p.id);

        return list;
    }

    static bool IsCandidateAllowed(string outboundId, SingBoxState state, RouteRule? rule)
    {
        if (string.Equals(outboundId, "direct", StringComparison.OrdinalIgnoreCase))
            return rule?.includeDirect ?? state.smart.includeDirect;

        if (rule?.smartPool != null && rule.smartPool.Count > 0 &&
            !rule.smartPool.Contains(outboundId, StringComparer.OrdinalIgnoreCase))
            return false;

        return state.profiles.Any(p => p.enabled && string.Equals(p.id, outboundId, StringComparison.OrdinalIgnoreCase));
    }

    static bool IsOnCooldown(DomainBinding binding, string outboundId)
    {
        return binding.cooldowns != null &&
            binding.cooldowns.TryGetValue(outboundId, out DateTimeOffset until) &&
            until > DateTimeOffset.UtcNow;
    }

    internal static RouteRule? MatchRule(List<RouteRule> rules, string url, string domain, string? providerName)
    {
        if (rules == null || rules.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(providerName))
        {
            var byProvider = rules.FirstOrDefault(r =>
                r.enabled &&
                r.matchType == "provider" &&
                string.Equals(r.pattern?.Trim(), providerName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byProvider != null)
                return byProvider;
        }

        var byDomain = rules.FirstOrDefault(r =>
            r.enabled &&
            r.matchType == "domain" &&
            DomainMatches(domain, r.pattern));
        if (byDomain != null)
            return byDomain;

        foreach (var r in rules)
        {
            if (!r.enabled || r.matchType != "regex" || string.IsNullOrWhiteSpace(r.pattern))
                continue;
            try
            {
                if (Regex.IsMatch(url, r.pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)))
                    return r;
            }
            catch { }
        }

        return rules.FirstOrDefault(r => r.enabled && r.matchType == "default");
    }

    internal static bool DomainMatches(string domain, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return false;

        string p = pattern.Trim().ToLowerInvariant();
        if (p == "*")
            return true;

        if (p.StartsWith("*."))
        {
            string suffix = p[1..];
            return domain.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                domain.Equals(p[2..], StringComparison.OrdinalIgnoreCase);
        }

        return domain.Equals(p, StringComparison.OrdinalIgnoreCase) ||
            domain.EndsWith("." + p, StringComparison.OrdinalIgnoreCase);
    }

    static bool IsBypassDomain(string domain, SmartRoutingPolicy policy)
    {
        if (IPAddress.TryParse(domain, out var ip) && IsPrivateOrLoopback(ip))
            return true;

        return policy.bypassDomains != null &&
            policy.bypassDomains.Any(b => DomainMatches(domain, b));
    }

    static bool IsPrivateOrLoopback(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip))
            return true;

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            return b[0] == 10 ||
                b[0] == 127 ||
                (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                (b[0] == 192 && b[1] == 168) ||
                (b[0] == 169 && b[1] == 254);
        }

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            byte[] b = ip.GetAddressBytes();
            return ip.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC;
        }

        return false;
    }

    public static string ExtractHost(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "";

        if (Uri.TryCreate(url, UriKind.Absolute, out var u))
            return u.Host.ToLowerInvariant();

        if (Uri.TryCreate("https://" + url, UriKind.Absolute, out var u2))
            return u2.Host.ToLowerInvariant();

        return "";
    }
}
