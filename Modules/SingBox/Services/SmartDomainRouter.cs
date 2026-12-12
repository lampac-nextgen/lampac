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
    static readonly ConcurrentDictionary<string, byte> _refreshing = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, (int count, DateTimeOffset since)> _denyCounters = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, string> _providerApi = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, List<(string exit, DateTimeOffset at)>> _streamDenyExits = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, (int strikes, DateTimeOffset last)> _streamPenalty = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, DateTimeOffset> _streamSuppressedUntil = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, byte> _streamVerifying = new(StringComparer.OrdinalIgnoreCase);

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
        string bindingKey = GetBindingKey(domain, rule, providerName, state.smart);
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
                return ResolveSmartCached(domain, bindingKey, rule, state, url);
        }

        if (state.smart.enable && state.smart.globalSmartMode)
            return ResolveSmartCached(domain, GetBindingKey(domain, null, providerName, state.smart), null, state, url);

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

    internal static string GetBindingKey(string domain, RouteRule? rule, string? providerName = null, SmartRoutingPolicy? policy = null)
    {
        if (rule != null && rule.matchType == "provider" && !string.IsNullOrWhiteSpace(rule.pattern))
            return ProviderKey(rule.pattern);

        if ((rule == null || rule.matchType == "default") &&
            !string.IsNullOrWhiteSpace(providerName) &&
            (policy ?? StateStore.State.smart).providerAffinity)
            return ProviderKey(providerName);

        return domain;
    }

    internal static string ProviderKey(string provider) => $"provider:{provider.Trim().ToLowerInvariant()}";

    internal static bool IsProviderKey(string? key) => key != null && key.StartsWith("provider:", StringComparison.OrdinalIgnoreCase);

    public static void RegisterProviderApi(string? provider, string? host)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(host) || host.Contains('{'))
            return;

        string h = host.Trim();
        if (!h.Contains("://", StringComparison.Ordinal))
            h = "https://" + h;

        if (!Uri.TryCreate(h, UriKind.Absolute, out var u) || string.IsNullOrEmpty(u.Host) ||
            (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            return;

        _providerApi[ProviderKey(provider)] = $"{u.Scheme}://{u.Authority}/";
    }

    internal static string? ProviderApiUrl(string? provider)
        => !string.IsNullOrWhiteSpace(provider) && _providerApi.TryGetValue(ProviderKey(provider), out string? url) ? url : null;

    internal static string RootUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps) && !string.IsNullOrEmpty(u.Host))
            return $"{u.Scheme}://{u.Authority}/";

        string host = ExtractHost(url);
        return string.IsNullOrEmpty(host) ? url : $"https://{host}/";
    }

    static string ProbeUrlFor(string bindingKey, DomainBinding? existing, string fallbackUrl)
    {
        if (IsProviderKey(bindingKey) && _providerApi.TryGetValue(bindingKey, out string? api))
            return api;

        return RootUrl(!string.IsNullOrWhiteSpace(existing?.lastProbeUrl) ? existing.lastProbeUrl : fallbackUrl);
    }

    internal static bool IsHintUsable(string? outboundId)
    {
        if (string.IsNullOrWhiteSpace(outboundId))
            return false;

        var state = StateStore.State;
        if (string.Equals(outboundId, "direct", StringComparison.OrdinalIgnoreCase))
            return state.smart.includeDirect;

        var profile = state.profiles.FirstOrDefault(p => p.enabled && string.Equals(p.id, outboundId, StringComparison.OrdinalIgnoreCase));
        return profile != null && !IsDown(profile, state);
    }

    internal static string ApiBindingKey(string provider)
    {
        string? api = ProviderApiUrl(provider);
        if (api != null)
        {
            var res = Resolve(api, provider);
            if (!string.IsNullOrEmpty(res.BindingKey))
                return res.BindingKey;
        }
        return ProviderBindingKey(provider);
    }

    static string ProviderBindingKey(string provider)
        => MatchProviderRule(provider) != null || StateStore.State.smart.providerAffinity ? ProviderKey(provider) : "";

    internal static string? CurrentApiExit(string provider)
    {
        string? api = ProviderApiUrl(provider);
        if (api == null)
        {
            var binding = StateStore.GetBinding(ProviderBindingKey(provider));
            return binding?.activeOutboundId != null && IsHintUsable(binding.activeOutboundId) && !IsOnCooldown(binding, binding.activeOutboundId)
                ? binding.activeOutboundId
                : null;
        }

        RouteResolution res = Resolve(api, provider);

        if (res.Mode is ResolvedMode.Direct or ResolvedMode.Bypass || string.IsNullOrEmpty(res.BindingKey))
            return null;

        if (res.Mode == ResolvedMode.Pinned)
            return res.OutboundId;

        var live = SmartRouterProxy.GetRoute(ExtractHost(api), res.BindingKey, null, TimeSpan.Zero);
        return live?.OutboundId ?? res.OutboundId;
    }

    internal static RouteRule? DefaultRule(SingBoxState state)
        => state.routes.FirstOrDefault(r => r.enabled && r.matchType == "default");

    internal static RouteRule? RuleForBindingKey(string key, SingBoxState state)
    {
        if (IsProviderKey(key))
        {
            string name = key["provider:".Length..].Trim();
            return state.routes.FirstOrDefault(r =>
                    r.enabled &&
                    r.matchType == "provider" &&
                    string.Equals(r.pattern?.Trim(), name, StringComparison.OrdinalIgnoreCase))
                ?? DefaultRule(state);
        }

        return MatchRule(state.routes, $"https://{key}/", key, null);
    }

    static bool IsStale(DomainBinding binding, SingBoxState state)
    {
        return !binding.pinnedManually &&
            state.smart.reprobeIntervalMinutes > 0 &&
            binding.lastProbedAt.HasValue &&
            binding.lastProbedAt.Value.AddMinutes(state.smart.reprobeIntervalMinutes) < DateTimeOffset.UtcNow;
    }

    static RouteResolution ResolveSmartCached(string domain, string bindingKey, RouteRule? rule, SingBoxState state, string url)
    {
        var binding = StateStore.GetBinding(bindingKey);
        if (binding != null && !string.IsNullOrWhiteSpace(binding.activeOutboundId) &&
            IsCandidateAllowed(binding.activeOutboundId, state, rule) &&
            !IsOnCooldown(binding, binding.activeOutboundId))
        {
            if (IsStale(binding, state))
                ScheduleRefresh(bindingKey, ProbeUrlFor(bindingKey, binding, url), rule);

            return new RouteResolution(ResolvedMode.Smart, binding.activeOutboundId, rule, domain, bindingKey);
        }

        return new RouteResolution(ResolvedMode.Smart, null, rule, domain, bindingKey);
    }

    static void ScheduleRefresh(string bindingKey, string url, RouteRule? rule, bool force = false)
    {
        if (!_refreshing.TryAdd(bindingKey, 0))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                var state = StateStore.SnapshotState();
                var existing = StateStore.GetBinding(bindingKey);
                if (existing == null || (!force && !IsStale(existing, state)))
                    return;

                string probeUrl = NormalizeProbeUrl(url, ExtractHost(url));
                int timeoutMs = Math.Clamp(state.smart.probeTimeoutMs, 1000, 30000);
                using var cts = new CancellationTokenSource(timeoutMs);
                RawProbeResult[] results = await Task.WhenAll(GetCandidates(state, rule)
                    .Select(id => ProbeSingleAsync(id, probeUrl, state.smart, timeoutMs, cts.Token))).ConfigureAwait(false);
                MergeBackgroundConsensus(bindingKey, probeUrl, state, rule, results.ToList());
            }
            catch { }
            finally
            {
                _refreshing.TryRemove(bindingKey, out _);
            }
        });
    }

    static string NormalizeProbeUrl(string probeUrl, string domain)
    {
        return probeUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            probeUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? probeUrl
            : $"https://{domain}/";
    }

    public static async Task<DomainBinding> EnsureSelectedAsync(
        string url,
        RouteRule? rule = null,
        bool forceReprobe = false,
        bool waitAll = false,
        CancellationToken ct = default,
        string? bindingKey = null)
    {
        string domain = ExtractHost(url);
        if (string.IsNullOrEmpty(domain))
            throw new ArgumentException("invalid url", nameof(url));

        bindingKey = string.IsNullOrWhiteSpace(bindingKey) ? GetBindingKey(domain, rule) : bindingKey.Trim().ToLowerInvariant();
        var state = StateStore.SnapshotState();
        var existing = StateStore.GetBinding(bindingKey);

        if (IsProviderKey(bindingKey))
        {
            url = ProbeUrlFor(bindingKey, existing, url);
            domain = ExtractHost(url);
        }

        if (!forceReprobe && existing != null && !string.IsNullOrWhiteSpace(existing.activeOutboundId))
        {
            if (IsCandidateAllowed(existing.activeOutboundId, state, rule) &&
                !IsOnCooldown(existing, existing.activeOutboundId) &&
                !IsStale(existing, state))
                return existing;
        }

        SemaphoreSlim sem = _domainLocks.GetOrAdd(bindingKey, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            state = StateStore.SnapshotState();
            existing = StateStore.GetBinding(bindingKey);

            if (!forceReprobe && existing != null && !string.IsNullOrWhiteSpace(existing.activeOutboundId) &&
                IsCandidateAllowed(existing.activeOutboundId, state, rule) &&
                !IsOnCooldown(existing, existing.activeOutboundId) &&
                !IsStale(existing, state))
                return existing;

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

        string normalizedUrl = NormalizeProbeUrl(probeUrl, domain);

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
                return PersistConsensus(bindingKey, normalizedUrl, state, rule, all.ToList(), isFinal: true, clearCooldowns: true, sticky: false);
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

        var fastBinding = PersistConsensus(bindingKey, normalizedUrl, state, rule, completed, isFinal: pending.Count == 0, clearCooldowns: false, sticky: true);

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
                    MergeBackgroundConsensus(bindingKey, normalizedUrl, state, rule, full);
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
        RouteRule? rule,
        List<RawProbeResult> results,
        bool isFinal,
        bool clearCooldowns,
        bool sticky)
    {
        (List<string> available, List<ProbeOutcome> outcomes, string? selected) =
            FinalizeConsensus(state.smart, state.profiles, results);

        var binding = StateStore.UpdateBinding(domain, b =>
        {
            b.probes = outcomes;
            b.availableOutbounds = available;
            b.lastProbeUrl = normalizedUrl;
            b.lastProbedAt = DateTimeOffset.UtcNow;

            if (clearCooldowns)
            {
                b.cooldowns.Clear();
            }
            else if (b.cooldowns.Count > 0)
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                foreach (var expired in b.cooldowns.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
                    b.cooldowns.Remove(expired);
            }

            if (!b.pinnedManually || string.IsNullOrWhiteSpace(b.activeOutboundId))
            {
                bool keep = sticky &&
                    !string.IsNullOrWhiteSpace(b.activeOutboundId) &&
                    available.Contains(b.activeOutboundId, StringComparer.OrdinalIgnoreCase) &&
                    !IsOnCooldown(b, b.activeOutboundId);

                if (!keep)
                    b.activeOutboundId = available.FirstOrDefault(id => !IsOnCooldown(b, id)) ?? selected ?? FallbackOutbound(state, rule, b);
            }

            b.lastError = available.Count == 0 ? "no working outbound found" : null;
            return true;
        })!;

        SingBoxProcessManager.AppendLog(
            $"smart probe{(isFinal ? "" : " (fast)")} [{domain}]: active={binding.activeOutboundId ?? "none"}, available=[{string.Join(",", available)}]");
        return binding;
    }

    static void MergeBackgroundConsensus(
        string domain,
        string normalizedUrl,
        SingBoxState state,
        RouteRule? rule,
        List<RawProbeResult> fullResults)
    {
        (List<string> available, List<ProbeOutcome> outcomes, string? selected) =
            FinalizeConsensus(state.smart, state.profiles, fullResults);

        var current = StateStore.UpdateBinding(domain, b =>
        {
            b.probes = outcomes;
            b.availableOutbounds = available;
            b.lastProbeUrl = normalizedUrl;
            b.lastProbedAt = DateTimeOffset.UtcNow;

            if (!b.pinnedManually)
            {
                bool activeStillAvailable = !string.IsNullOrWhiteSpace(b.activeOutboundId) &&
                    available.Contains(b.activeOutboundId, StringComparer.OrdinalIgnoreCase) &&
                    !IsOnCooldown(b, b.activeOutboundId);

                if (!activeStillAvailable)
                    b.activeOutboundId = available.FirstOrDefault(id => !IsOnCooldown(b, id)) ?? selected ?? FallbackOutbound(state, rule, b);
            }

            b.lastError = available.Count == 0 ? "no working outbound found" : null;
            return true;
        })!;

        SingBoxProcessManager.AppendLog(
            $"smart consensus [{domain}]: active={current.activeOutboundId ?? "none"}, available=[{string.Join(",", available)}]");
    }

    static string? FallbackOutbound(SingBoxState state, RouteRule? rule, DomainBinding binding)
    {
        if (!string.IsNullOrWhiteSpace(binding.activeOutboundId) &&
            IsCandidateAllowed(binding.activeOutboundId, state, rule) &&
            !IsOnCooldown(binding, binding.activeOutboundId))
            return binding.activeOutboundId;

        var profileMap = state.profiles.ToDictionary(p => p.id, p => p, StringComparer.OrdinalIgnoreCase);
        return GetCandidates(state, rule)
            .Where(id => !IsOnCooldown(binding, id))
            .OrderBy(id => profileMap.TryGetValue(id, out var p) && p.lastPingMs.HasValue ? p.lastPingMs.Value : int.MaxValue)
            .FirstOrDefault();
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

    public static string? ReportFailure(string domain, string failedOutboundId, string reason, RouteRule? rule = null, TimeSpan? cooldown = null)
    {
        if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(failedOutboundId))
            return null;

        string host = domain.Trim().ToLowerInvariant();
        var state = StateStore.SnapshotState();
        rule ??= RuleForBindingKey(host, state);

        bool switched = false;
        bool unprobed = false;
        string? previous = null;

        var binding = StateStore.UpdateBinding(host, b =>
        {
            b.failCount++;
            b.lastError = $"{failedOutboundId}: {reason}";

            if (b.pinnedManually)
                return true;

            DateTimeOffset until = DateTimeOffset.UtcNow + (cooldown ?? TimeSpan.FromSeconds(Math.Max(5, state.smart.cooldownSeconds)));
            if (!b.cooldowns.TryGetValue(failedOutboundId, out DateTimeOffset current) || current < until)
                b.cooldowns[failedOutboundId] = until;

            previous = b.activeOutboundId;
            if (!string.IsNullOrWhiteSpace(b.activeOutboundId) &&
                !string.Equals(b.activeOutboundId, failedOutboundId, StringComparison.OrdinalIgnoreCase))
                return true;

            string? next = b.availableOutbounds.FirstOrDefault(id =>
                !string.Equals(id, failedOutboundId, StringComparison.OrdinalIgnoreCase) &&
                IsCandidateAllowed(id, state, rule) &&
                !IsOnCooldown(b, id));

            if (next == null)
            {
                next = FallbackOutbound(state, rule, b);
                if (string.Equals(next, failedOutboundId, StringComparison.OrdinalIgnoreCase))
                    next = null;
                unprobed = next != null;
            }

            b.activeOutboundId = next;
            switched = true;
            return true;
        })!;

        if (!switched)
            return binding.activeOutboundId;

        int closed = string.Equals(previous, failedOutboundId, StringComparison.OrdinalIgnoreCase)
            ? SmartRouterProxy.CancelRelays(r => !r.Hinted &&
                string.Equals(r.BindingKey, host, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.OutboundId, failedOutboundId, StringComparison.OrdinalIgnoreCase))
            : 0;

        SingBoxProcessManager.AppendLog(
            $"smart failover [{host}]: {failedOutboundId} failed ({reason}) -> next={binding.activeOutboundId ?? "reprobe"}" +
            (unprobed ? " (unprobed)" : "") +
            (closed > 0 ? $", closed {closed} tunnel(s)" : ""));

        if (unprobed)
            ScheduleRefresh(host, ProbeUrlFor(host, binding, binding.lastProbeUrl ?? $"https://{binding.domain}/"), rule, force: true);

        return binding.activeOutboundId;
    }

    public static int FailoverFromOutbound(string failedOutboundId, string reason, bool closeTunnels = true)
    {
        if (string.IsNullOrWhiteSpace(failedOutboundId))
            return 0;

        int affected = 0;
        foreach (var b in StateStore.GetBindings())
        {
            if (b.pinnedManually)
                continue;

            if (string.Equals(b.activeOutboundId, failedOutboundId, StringComparison.OrdinalIgnoreCase))
            {
                ReportFailure(b.domain, failedOutboundId, reason);
                affected++;
            }
        }

        if (closeTunnels)
        {
            int closed = SmartRouterProxy.CancelRelays(r => string.Equals(r.OutboundId, failedOutboundId, StringComparison.OrdinalIgnoreCase));
            if (closed > 0)
                SingBoxProcessManager.AppendLog($"keepalive: closed {closed} tunnel(s) through {failedOutboundId}");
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

    static int CountDeny(string key, TimeSpan window)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return _denyCounters.AddOrUpdate(
            key,
            _ => (1, now),
            (_, v) => now - v.since > window ? (1, now) : (v.count + 1, v.since)).count;
    }

    static bool IsActive(DomainBinding? binding, string outboundId)
        => binding != null && !binding.pinnedManually &&
            string.Equals(binding.activeOutboundId, outboundId, StringComparison.OrdinalIgnoreCase);

    public static void ReportApiResponse(string bindingKey, string? outboundId, int statusCode, IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
    {
        if (string.IsNullOrWhiteSpace(bindingKey) || string.IsNullOrWhiteSpace(outboundId))
            return;

        string counterKey = $"api|{bindingKey}|{outboundId}";
        if (statusCode is >= 200 and < 300)
        {
            _denyCounters.TryRemove(counterKey, out _);
            return;
        }

        var policy = StateStore.State.smart;
        string? reason = LiveBlockReason(policy, statusCode, headers);
        if (reason == null || !IsActive(StateStore.GetBinding(bindingKey), outboundId))
            return;

        int threshold = Math.Clamp(policy.apiDenyThreshold, 1, 100);
        int count = CountDeny(counterKey, TimeSpan.FromSeconds(Math.Clamp(policy.apiDenyWindowSeconds, 5, 3600)));
        if (count < threshold)
            return;

        _denyCounters.TryRemove(counterKey, out _);
        ReportFailure(bindingKey, outboundId, $"live {reason} ({count}x)");
    }

    static string? LiveBlockReason(SmartRoutingPolicy policy, int statusCode, IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
    {
        var list = headers as IList<KeyValuePair<string, IEnumerable<string>>> ?? headers.ToList();
        (ProbeClass cls, string? reason) = EvaluateResponse(policy, statusCode, list);
        if (cls != ProbeClass.Denied)
            return null;

        bool byHeader = reason != null && reason.StartsWith("denied header", StringComparison.Ordinal);
        if (!byHeader && statusCode == 429 && list.Any(h => string.Equals(h.Key, "Retry-After", StringComparison.OrdinalIgnoreCase)))
            return null;

        return statusCode < 500 || byHeader ? reason ?? $"status {statusCode}" : null;
    }

    public static void ReportStreamResponse(string apiKey, string? exit, int statusCode, IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(exit))
            return;

        string counterKey = $"stream|{apiKey}|{exit}";
        if (statusCode is >= 200 and < 300)
        {
            _denyCounters.TryRemove(counterKey, out _);
            return;
        }

        var policy = StateStore.State.smart;
        string? reason = LiveBlockReason(policy, statusCode, headers);
        if (reason == null || !IsActive(StateStore.GetBinding(apiKey), exit))
            return;

        if (_streamSuppressedUntil.TryGetValue(apiKey, out DateTimeOffset until) && until > DateTimeOffset.UtcNow)
            return;

        int threshold = Math.Clamp(policy.streamDenyThreshold, 1, 100);
        int count = CountDeny(counterKey, TimeSpan.FromSeconds(Math.Clamp(policy.streamDenyWindowSeconds, 5, 3600)));
        if (count < threshold)
            return;

        _denyCounters.TryRemove(counterKey, out _);
        if (!_streamVerifying.TryAdd(apiKey, 0))
            return;

        _ = Task.Run(async () =>
        {
            try { await HandleStreamDenyAsync(apiKey, exit, reason, count).ConfigureAwait(false); }
            catch { }
            finally { _streamVerifying.TryRemove(apiKey, out _); }
        });
    }

    static async Task HandleStreamDenyAsync(string apiKey, string exit, string reason, int count)
    {
        var state = StateStore.SnapshotState();
        var binding = StateStore.GetBinding(apiKey);
        if (!IsActive(binding, exit))
            return;

        string probeUrl = ProbeUrlFor(apiKey, binding, binding!.lastProbeUrl ?? "");
        if (probeUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            int timeoutMs = Math.Clamp(state.smart.probeTimeoutMs, 1000, 30000);
            using var cts = new CancellationTokenSource(timeoutMs);
            RawProbeResult check = await ProbeSingleAsync(exit, probeUrl, state.smart, timeoutMs, cts.Token).ConfigureAwait(false);
            if (check.Class is ProbeClass.Denied or ProbeClass.Failed)
            {
                ReportFailure(apiKey, exit, $"stream {reason} ({count}x), api check via {exit}: {check.Reason ?? check.Class.ToString()}");
                return;
            }
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var memory = TimeSpan.FromMinutes(Math.Clamp(state.smart.streamDenyMemoryMinutes, 1, 1440));
        var history = _streamDenyExits.GetOrAdd(apiKey, _ => new List<(string exit, DateTimeOffset at)>());
        List<string> others;
        lock (history)
        {
            history.RemoveAll(h => now - h.at > memory);
            others = history
                .Where(h => !string.Equals(h.exit, exit, StringComparison.OrdinalIgnoreCase))
                .Select(h => h.exit)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (others.Count == 0)
                history.Add((exit, now));
            else
                history.Clear();
        }

        if (others.Count > 0)
        {
            _streamSuppressedUntil[apiKey] = now + memory;
            SingBoxProcessManager.AppendLog(
                $"smart stream [{apiKey}]: {reason} via {exit} and {string.Join(",", others)} within {memory.TotalMinutes:0} min, deny is exit-independent, not switching");
            return;
        }

        var strikes = _streamPenalty.AddOrUpdate(
            $"{apiKey}|{exit}",
            _ => (1, now),
            (_, v) => now - v.last > TimeSpan.FromHours(24) ? (1, now) : (Math.Min(v.strikes + 1, 16), now)).strikes;

        double baseSec = Math.Max(300, state.smart.cooldownSeconds);
        double maxSec = Math.Clamp(state.smart.streamPenaltyMaxMinutes, 5, 10080) * 60.0;
        var penalty = TimeSpan.FromSeconds(Math.Min(maxSec, baseSec * Math.Pow(2, strikes - 1)));

        ReportFailure(apiKey, exit, $"stream {reason} ({count}x), api ok, penalty {penalty.TotalMinutes:0} min", cooldown: penalty);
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

        var ordered = profiles.OrderBy(p => p.priority).ThenBy(p => p.id, StringComparer.OrdinalIgnoreCase).ToList();
        var healthy = ordered.Where(p => !IsDown(p, state)).ToList();
        foreach (var p in healthy.Count > 0 ? healthy : ordered)
            list.Add(p.id);

        return list;
    }

    static bool IsDown(VpnProfile profile, SingBoxState state)
    {
        var ka = state.keepalive;
        return ka != null && ka.enable && profile.consecutiveFailures >= Math.Max(1, ka.failThreshold);
    }

    static bool IsCandidateAllowed(string outboundId, SingBoxState state, RouteRule? rule)
    {
        if (string.Equals(outboundId, "direct", StringComparison.OrdinalIgnoreCase))
            return rule?.includeDirect ?? state.smart.includeDirect;

        if (rule?.smartPool != null && rule.smartPool.Count > 0 &&
            !rule.smartPool.Contains(outboundId, StringComparer.OrdinalIgnoreCase))
            return false;

        var profile = state.profiles.FirstOrDefault(p => p.enabled && string.Equals(p.id, outboundId, StringComparison.OrdinalIgnoreCase));
        if (profile == null)
            return false;

        return !IsDown(profile, state) || state.profiles.All(p => !p.enabled || IsDown(p, state));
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
