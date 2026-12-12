using Newtonsoft.Json;
using SingBox.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace SingBox.Services;

internal static class StateStore
{
    static readonly object Sync = new();

    static readonly JsonSerializerSettings JsonSettings = new()
    {
        Formatting = Formatting.Indented,
        NullValueHandling = NullValueHandling.Ignore,
        ObjectCreationHandling = ObjectCreationHandling.Replace
    };

    static SingBoxState _state = new();
    static Dictionary<string, DomainBinding> _bindings = new(StringComparer.OrdinalIgnoreCase);

    public static string DataDir => Path.GetFullPath(Path.Combine("data", "singbox"));
    public static string StatePath => Path.Combine(DataDir, "state.json");
    public static string BindingsPath => Path.Combine(DataDir, "bindings.json");
    public static string GeneratedConfigPath => Path.Combine(DataDir, "config.json");

    public static SingBoxState State
    {
        get { lock (Sync) return _state; }
    }

    public static void Load()
    {
        lock (Sync)
        {
            Directory.CreateDirectory(DataDir);

            if (File.Exists(StatePath))
            {
                try
                {
                    var loaded = JsonConvert.DeserializeObject<SingBoxState>(File.ReadAllText(StatePath, Encoding.UTF8), JsonSettings);
                    if (loaded != null)
                        _state = NormalizeState(loaded);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[SingBox] failed to load state.json: {ex.Message}");
                    _state = NormalizeState(new SingBoxState());
                }
            }
            else
            {
                _state = NormalizeState(new SingBoxState());
            }

            if (File.Exists(BindingsPath))
            {
                try
                {
                    var list = JsonConvert.DeserializeObject<List<DomainBinding>>(File.ReadAllText(BindingsPath, Encoding.UTF8));
                    _bindings = new Dictionary<string, DomainBinding>(StringComparer.OrdinalIgnoreCase);
                    if (list != null)
                    {
                        foreach (var b in list)
                        {
                            if (!string.IsNullOrWhiteSpace(b?.domain))
                                _bindings[b.domain.Trim().ToLowerInvariant()] = b;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[SingBox] failed to load bindings.json: {ex.Message}");
                    _bindings = new Dictionary<string, DomainBinding>(StringComparer.OrdinalIgnoreCase);
                }
            }
        }
    }

    public static SingBoxState SnapshotState()
    {
        lock (Sync)
        {
            string json = JsonConvert.SerializeObject(_state, JsonSettings);
            return JsonConvert.DeserializeObject<SingBoxState>(json, JsonSettings) ?? new SingBoxState();
        }
    }

    public static SingBoxState UpdateState(Action<SingBoxState> mutator)
    {
        lock (Sync)
        {
            mutator(_state);
            _state = NormalizeState(_state);
            WriteAtomic(StatePath, JsonConvert.SerializeObject(_state, JsonSettings));
            return SnapshotStateUnlocked();
        }
    }

    public static SingBoxState ReplaceState(SingBoxState next)
    {
        lock (Sync)
        {
            _state = NormalizeState(next ?? new SingBoxState());
            WriteAtomic(StatePath, JsonConvert.SerializeObject(_state, JsonSettings));
            return SnapshotStateUnlocked();
        }
    }

    public static List<DomainBinding> GetBindings()
    {
        lock (Sync)
        {
            return _bindings.Values
                .OrderBy(b => b.domain, StringComparer.OrdinalIgnoreCase)
                .Select(CloneBinding)
                .ToList();
        }
    }

    public static DomainBinding? GetBinding(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
            return null;

        lock (Sync)
        {
            return _bindings.TryGetValue(domain.Trim().ToLowerInvariant(), out var b)
                ? CloneBinding(b)
                : null;
        }
    }

    public static void UpsertBinding(DomainBinding binding)
    {
        if (string.IsNullOrWhiteSpace(binding.domain))
            return;

        string key = binding.domain.Trim().ToLowerInvariant();
        binding.domain = key;

        lock (Sync)
        {
            _bindings[key] = CloneBinding(binding);
            SaveBindingsUnlocked();
        }
    }

    public static DomainBinding? UpdateBinding(string domain, Func<DomainBinding, bool> mutator, bool create = true)
    {
        if (string.IsNullOrWhiteSpace(domain))
            return null;

        string key = domain.Trim().ToLowerInvariant();
        lock (Sync)
        {
            DomainBinding b;
            if (_bindings.TryGetValue(key, out var current))
                b = CloneBinding(current);
            else if (create)
                b = new DomainBinding { domain = key };
            else
                return null;

            b.domain = key;
            if (mutator(b))
            {
                _bindings[key] = CloneBinding(b);
                SaveBindingsUnlocked();
            }
            return b;
        }
    }

    public static bool RemoveBinding(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
            return false;

        lock (Sync)
        {
            bool removed = _bindings.Remove(domain.Trim().ToLowerInvariant());
            if (removed)
                SaveBindingsUnlocked();
            return removed;
        }
    }

    public static void ClearBindings()
    {
        lock (Sync)
        {
            _bindings.Clear();
            SaveBindingsUnlocked();
        }
    }

    static SingBoxState SnapshotStateUnlocked()
    {
        string json = JsonConvert.SerializeObject(_state, JsonSettings);
        return JsonConvert.DeserializeObject<SingBoxState>(json) ?? new SingBoxState();
    }

    static DomainBinding CloneBinding(DomainBinding b)
    {
        string json = JsonConvert.SerializeObject(b);
        return JsonConvert.DeserializeObject<DomainBinding>(json) ?? new DomainBinding { domain = b.domain };
    }

    static void SaveBindingsUnlocked()
    {
        var list = _bindings.Values.OrderBy(b => b.domain, StringComparer.OrdinalIgnoreCase).ToList();
        WriteAtomic(BindingsPath, JsonConvert.SerializeObject(list, JsonSettings));
    }

    static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, content, Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }

    static SingBoxState NormalizeState(SingBoxState state)
    {
        state.profiles ??= new List<VpnProfile>();
        state.routes ??= new List<RouteRule>();
        state.smart ??= new SmartRoutingPolicy();
        state.smart.denyStatusCodes ??= new List<int>();
        state.smart.denyHeaders ??= new List<HeaderDenyRule>();
        state.smart.bypassDomains ??= new List<string>();
        state.keepalive ??= new KeepalivePolicy();
        if (string.IsNullOrWhiteSpace(state.keepalive.probeUrl))
            state.keepalive.probeUrl = "http://connectivitycheck.gstatic.com/generate_204";
        state.keepalive.intervalSeconds = Math.Clamp(state.keepalive.intervalSeconds, 10, 3600);
        state.keepalive.timeoutMs = Math.Clamp(state.keepalive.timeoutMs, 1000, 30000);
        state.keepalive.failThreshold = Math.Clamp(state.keepalive.failThreshold, 1, 20);
        state.keepalive.restartBackoffSeconds = Math.Clamp(state.keepalive.restartBackoffSeconds, 5, 3600);
        state.keepalive.wireguardKeepaliveSeconds = Math.Clamp(state.keepalive.wireguardKeepaliveSeconds, 0, 300);
        state.canvas ??= new Dictionary<string, CanvasNodePos>(StringComparer.OrdinalIgnoreCase);

        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "direct", "block", "smart" };

        foreach (var p in state.profiles)
        {
            p.id = SanitizeId(p.id, usedIds, p.name, p.protocol);
            usedIds.Add(p.id);
            if (string.IsNullOrWhiteSpace(p.name))
                p.name = p.id;
            p.outbound ??= new Newtonsoft.Json.Linq.JObject();
            p.outbound["tag"] = p.id;
            if (string.IsNullOrWhiteSpace(p.protocol))
                p.protocol = p.outbound.Value<string>("type") ?? "custom";
        }

        var usedRuleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in state.routes)
        {
            r.id = SanitizeId(r.id, usedRuleIds, r.pattern, "rule");
            usedRuleIds.Add(r.id);
            r.matchType = (r.matchType ?? "provider").Trim().ToLowerInvariant();
            if (r.matchType is not ("provider" or "domain" or "regex" or "default"))
                r.matchType = "provider";
            r.mode = (r.mode ?? "smart").Trim().ToLowerInvariant();
            if (r.mode is not ("outbound" or "smart" or "direct"))
                r.mode = "smart";
            r.smartPool ??= new List<string>();
        }

        return state;
    }

    internal static string SanitizeId(string? raw, HashSet<string> used, string? fallback1, string? fallback2)
    {
        string seed = !string.IsNullOrWhiteSpace(raw)
            ? raw
            : !string.IsNullOrWhiteSpace(fallback1)
                ? fallback1
                : fallback2 ?? "vpn";

        var sb = new StringBuilder(seed.Length);
        foreach (char c in seed.Trim().ToLowerInvariant())
        {
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_')
                sb.Append(c);
            else if (c == ' ' || c == '.')
                sb.Append('-');
        }

        string baseId = sb.ToString().Trim('-', '_');
        if (string.IsNullOrEmpty(baseId))
            baseId = "node";

        string candidate = baseId;
        int n = 2;
        while (used.Contains(candidate))
            candidate = $"{baseId}-{n++}";

        return candidate;
    }
}
