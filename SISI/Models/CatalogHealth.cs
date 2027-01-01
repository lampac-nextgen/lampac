using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Shared.Models.Events;

namespace SISI;

internal static class CatalogHealth
{
    sealed class Sample
    {
        public string Site;
        public string Lease;
        public long Started;
        public long Checked;
        public bool? Available;
    }

    static readonly object gate = new();
    static readonly Dictionary<string, Sample> samples = new();
    static readonly object requestKey = new();
    static readonly object successKey = new();
    static long nextProbe;
    const int leaseMs = 30000;
    const int lifetimeMs = 600000;

    // Clients fetch only URLs already granted by the normal menu. No loopback HTTP, accounts or tokens
    // are forwarded by the server. An expiring lease paces probes across simultaneous viewers.
    internal static object Read(IEnumerable<(string Id, string Route)> sites, string scope, string excluded)
    {
        var exclude = (excluded ?? "").Split(',').ToHashSet(StringComparer.Ordinal);
        var catalog = new Dictionary<string, object>();
        var leases = new Dictionary<string, string>();
        bool checking = false;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate)
        {
            foreach (var expired in samples.Where(kv => Math.Max(kv.Value.Checked, kv.Value.Started) + lifetimeMs <= now).Select(kv => kv.Key).ToArray())
                samples.Remove(expired);
            int active = samples.Values.Count(s => s.Lease != null && now - s.Started < leaseMs);
            foreach (var (id, route) in sites)
            {
                if (exclude.Contains(id)) continue;
                var key = $"{scope}/{id}/{route}";
                if (samples.TryGetValue(key, out var s))
                {
                    if (s.Checked > 0)
                    {
                        if (s.Available.HasValue)
                            catalog[id] = new { available = s.Available.Value, @checked = s.Checked, route };
                        continue;
                    }
                    if (now - s.Started < leaseMs) { checking = true; continue; }
                }
                checking = true;
                if (leases.Count > 0 || now < nextProbe || active >= 2 || samples.Count >= 512)
                    continue;
                var lease = Guid.NewGuid().ToString("N");
                samples[key] = new Sample { Site = id, Lease = lease, Started = now };
                leases[id] = lease;
                nextProbe = now + 1000;
            }
        }
        return new { catalog, checking, probes = leases.Keys, leases };
    }

    internal static void Clear()
    {
        lock (gate) samples.Clear();
    }

    internal static bool AllowStaticCache(EventStaticache data)
    {
        var http = data.httpContext;
        if (http.Request.Query.ContainsKey("_sisi_probe") && FindLease(http) != null)
            return false;
        var managed = SisiRoutes.Current.Sites;
        if (managed.Count == 0) return true;
        // Native provider/controller names identify the module even for subroutes and aliases.
        // Keep per-provider parsed caches (keyed by revision), never serve an old final URL.
        var type = http.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerTypeInfo;
        return type == null || (!managed.ContainsKey(type.Name) &&
            (type.Namespace == null || !managed.ContainsKey(type.Namespace)));
    }

    static Sample FindLease(HttpContext http)
    {
        if (!http.Request.Query.TryGetValue("_sisi_probe", out var lease) || lease.Count != 1)
            return null;
        string id = http.Request.Path.Value.Trim('/');
        lock (gate)
            return samples.Values.FirstOrDefault(s => s.Site == id && s.Lease != null && s.Lease == lease[0] &&
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - s.Started < leaseMs);
    }

    internal static ActionResult Observe(EventBadInitialization data)
    {
        var http = data.httpContext;
        if (data.init is not SisiSettings) return null;
        var target = FindLease(http);
        if (target == null) return null;
        http.Items[requestKey] = target;
        http.Response.OnCompleted(() =>
        {
            lock (gate)
            {
                // RCH challenges and redirects are unknown until the actual playlist is returned.
                bool ok = http.Items.ContainsKey(successKey);
                bool failed = http.Response.StatusCode >= 400;
                if (ok || failed)
                {
                    target.Available = ok && !failed;
                    target.Checked = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    target.Lease = null;
                }
            }
            return Task.CompletedTask;
        });
        return null;
    }

    internal static ActionResult Playlist(EventSisiPlaylistResult data)
    {
        if (data.httpContext.Items.ContainsKey(requestKey))
            data.httpContext.Items[successKey] = true;
        return null;
    }
}
