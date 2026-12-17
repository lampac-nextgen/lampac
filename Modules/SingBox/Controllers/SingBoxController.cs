using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using Shared;
using Shared.Attributes;
using Shared.Models.Module.Interfaces;
using SingBox.Models;
using SingBox.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SingBox.Controllers;

[Authorization(redirectUri: "/adminpanel/auth")]
public class SingBoxController : BaseController
{
    static readonly JsonSerializerSettings JsonSettings = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        NullValueHandling = NullValueHandling.Ignore
    };

    static readonly Lazy<HashSet<string>> CoreConfKeys = new(() =>
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in typeof(CoreInit).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            set.Add(p.Name);
        foreach (var f in typeof(CoreInit).GetFields(BindingFlags.Public | BindingFlags.Instance))
            set.Add(f.Name);
        return set;
    });

    public sealed class ImportBody
    {
        public string? text { get; set; }
        public string? subscriptionUrl { get; set; }
        public bool replaceBySubscription { get; set; }
    }

    public sealed class ProbeBody
    {
        public string? domain { get; set; }
        public string? url { get; set; }
    }

    public sealed class PinBody
    {
        public string? domain { get; set; }
        public string? outboundId { get; set; }
        public bool pinned { get; set; } = true;
    }

    public sealed class CustomConfigBody
    {
        public string? json { get; set; }
    }

    public sealed class TestProfileBody
    {
        public string? testUrl { get; set; }
    }

    [HttpGet]
    [Route("/singbox")]
    public ActionResult Index()
        => UiAsset("index.html", "text/html; charset=utf-8");

    [HttpGet]
    [Route("/singbox/style.css")]
    public ActionResult Style()
        => UiAsset("style.css", "text/css; charset=utf-8");

    [HttpGet]
    [Route("/singbox/app.js")]
    public ActionResult Script()
        => UiAsset("app.js", "application/javascript; charset=utf-8");

    ActionResult UiAsset(string fileName, string contentType)
    {
        string path = Path.Combine(ModInit.modpath ?? "", "wwwroot", fileName);
        if (!System.IO.File.Exists(path))
            return StatusCode(404, $"SingBox UI asset missing: {fileName}");

        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        return Content(System.IO.File.ReadAllText(path, Encoding.UTF8), contentType);
    }

    [HttpGet]
    [Route("/singbox/api/overview")]
    public ActionResult Overview()
    {
        var state = StateStore.SnapshotState();
        string generated = "";
        try
        {
            generated = SingBoxConfigBuilder.BuildJson(ModInit.conf, state, SingBoxProcessManager.SessionPassword);
        }
        catch (Exception ex)
        {
            generated = $"// invalid config: {ex.Message}";
        }

        var safeConf = new
        {
            ModInit.conf.enable,
            ModInit.conf.manageProcess,
            externalInboundUrl = ScrubUrlCredentials(ModInit.conf.externalInboundUrl),
            hasExternalPassword = !string.IsNullOrEmpty(ModInit.conf.externalPassword),
            ModInit.conf.binaryPath,
            ModInit.conf.autoDownload,
            ModInit.conf.releaseVersion,
            ModInit.conf.inboundPort,
            ModInit.conf.routerPort,
            ModInit.conf.clashApiPort,
            ModInit.conf.interceptHttp,
            ModInit.conf.interceptStreamProxy,
            ModInit.conf.registerGlobalProxies,
            ModInit.conf.logLevel
        };

        return JsonOk(new
        {
            status = SingBoxProcessManager.GetStatus(),
            conf = safeConf,
            state,
            bindings = StateStore.GetBindings(),
            providers = DiscoverLampacProviders(),
            generatedConfig = generated
        });
    }

    [HttpPost]
    [HttpPut]
    [Route("/singbox/api/state")]
    public async Task<ActionResult> SaveState(CancellationToken ct)
    {
        var next = await ReadBodyAsync<SingBoxState>(ct).ConfigureAwait(false);
        if (next == null)
            return JsonError(400, "empty state");

        if (!string.IsNullOrWhiteSpace(next.customConfigJson))
        {
            try { JToken.Parse(next.customConfigJson); }
            catch (Exception ex) { return JsonError(400, $"invalid customConfigJson: {ex.Message}"); }
        }

        var saved = StateStore.ReplaceState(next);
        ModInit.SyncGlobalProxies();
        (bool ok, string? error) = await SingBoxProcessManager.ApplyAndRestartAsync(ct).ConfigureAwait(false);

        return JsonOk(new { ok, error, state = saved, status = SingBoxProcessManager.GetStatus() });
    }

    [HttpPost]
    [Route("/singbox/api/canvas")]
    public ActionResult SaveCanvas([FromBody] Dictionary<string, CanvasNodePos> positions)
    {
        if (positions == null)
            return JsonError(400, "positions required");

        StateStore.UpdateState(s =>
        {
            foreach (var kv in positions)
                s.canvas[kv.Key] = kv.Value;
        });

        return JsonOk(new { ok = true });
    }

    [HttpPost]
    [Route("/singbox/api/profiles/import")]
    public async Task<ActionResult> ImportProfiles([FromBody] ImportBody body, CancellationToken ct)
    {
        if (body == null)
            return JsonError(400, "empty body");

        string? raw = body.text;
        string? subUrl = body.subscriptionUrl?.Trim();

        if (string.IsNullOrWhiteSpace(raw) && !string.IsNullOrWhiteSpace(subUrl))
        {
            if (!Uri.TryCreate(subUrl, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
                return JsonError(400, "invalid subscriptionUrl");

            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("sing-box/1.11");
                raw = await http.GetStringAsync(u, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return JsonError(502, $"failed to fetch subscription: {ex.Message}");
            }
        }

        if (string.IsNullOrWhiteSpace(raw))
            return JsonError(400, "provide text or subscriptionUrl");

        List<VpnProfile> parsed;
        try
        {
            parsed = UriOutboundParser.ParseMany(raw);
        }
        catch (Exception ex)
        {
            return JsonError(400, $"parse failed: {ex.Message}");
        }

        if (parsed.Count == 0)
            return JsonError(400, "no supported VPN links or outbounds found");

        if (!string.IsNullOrWhiteSpace(subUrl))
        {
            foreach (var p in parsed)
                p.subscriptionUrl = subUrl;
        }

        var saved = StateStore.UpdateState(s =>
        {
            if (body.replaceBySubscription && !string.IsNullOrWhiteSpace(subUrl))
                s.profiles.RemoveAll(p => string.Equals(p.subscriptionUrl, subUrl, StringComparison.OrdinalIgnoreCase));

            int nextPrio = s.profiles.Count > 0 ? s.profiles.Max(p => p.priority) + 10 : 10;
            foreach (var p in parsed)
            {
                p.priority = nextPrio;
                nextPrio += 10;
                s.profiles.Add(p);
            }
        });

        ModInit.SyncGlobalProxies();
        (bool ok, string? error) = await SingBoxProcessManager.ApplyAndRestartAsync(ct).ConfigureAwait(false);

        return JsonOk(new { ok, error, imported = parsed.Count, state = saved });
    }

    [HttpPost]
    [Route("/singbox/api/profiles")]
    public async Task<ActionResult> UpsertProfile(CancellationToken ct)
    {
        var profile = await ReadBodyAsync<VpnProfile>(ct).ConfigureAwait(false);
        if (profile == null)
            return JsonError(400, "empty profile");

        if ((profile.outbound == null || !profile.outbound.HasValues) && !string.IsNullOrWhiteSpace(profile.uri))
        {
            try
            {
                var parsed = UriOutboundParser.ParseSingle(profile.uri);
                profile.outbound = parsed.outbound;
                if (string.IsNullOrWhiteSpace(profile.protocol))
                    profile.protocol = parsed.protocol;
                if (string.IsNullOrWhiteSpace(profile.name))
                    profile.name = parsed.name;
            }
            catch (Exception ex)
            {
                return JsonError(400, ex.Message);
            }
        }

        if (profile.outbound == null || string.IsNullOrWhiteSpace(profile.outbound.Value<string>("type")))
            return JsonError(400, "outbound.type is required");

        var saved = StateStore.UpdateState(s =>
        {
            int idx = string.IsNullOrWhiteSpace(profile.id)
                ? -1
                : s.profiles.FindIndex(p => string.Equals(p.id, profile.id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
                s.profiles[idx] = profile;
            else
                s.profiles.Add(profile);
        });

        ModInit.SyncGlobalProxies();
        (bool ok, string? error) = await SingBoxProcessManager.ApplyAndRestartAsync(ct).ConfigureAwait(false);
        return JsonOk(new { ok, error, state = saved });
    }

    [HttpDelete("/singbox/api/profiles/{id}")]
    [HttpPost("/singbox/api/profiles/{id}/delete")]
    public async Task<ActionResult> DeleteProfile(string id, CancellationToken ct)
    {
        var saved = StateStore.UpdateState(s =>
        {
            s.profiles.RemoveAll(p => string.Equals(p.id, id, StringComparison.OrdinalIgnoreCase));
            foreach (var r in s.routes)
            {
                if (string.Equals(r.outboundId, id, StringComparison.OrdinalIgnoreCase))
                    r.outboundId = null;
                r.smartPool.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
            }
        });

        ModInit.SyncGlobalProxies();
        (bool ok, string? error) = await SingBoxProcessManager.ApplyAndRestartAsync(ct).ConfigureAwait(false);
        return JsonOk(new { ok, error, state = saved });
    }

    [HttpPost]
    [Route("/singbox/api/profiles/{id}/test")]
    public async Task<ActionResult> TestProfile(string id, [FromBody] TestProfileBody? body, CancellationToken ct)
    {
        var res = await SmartDomainRouter.TestProfileAsync(id, body?.testUrl, ct).ConfigureAwait(false);
        return JsonOk(res);
    }

    [HttpPost]
    [Route("/singbox/api/profiles/test-all")]
    public async Task<ActionResult> TestAllProfiles([FromBody] TestProfileBody? body, CancellationToken ct)
    {
        var state = StateStore.SnapshotState();
        var ids = new List<string>();
        if (state.smart.includeDirect)
            ids.Add("direct");
        ids.AddRange(state.profiles.Where(p => p.enabled).Select(p => p.id));

        var tasks = ids.Select(id => SmartDomainRouter.TestProfileAsync(id, body?.testUrl, ct));
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return JsonOk(new { results, state = StateStore.SnapshotState() });
    }

    [HttpPost]
    [Route("/singbox/api/routes")]
    public ActionResult UpsertRoute([FromBody] RouteRule rule)
    {
        if (rule == null)
            return JsonError(400, "empty rule");

        var saved = StateStore.UpdateState(s =>
        {
            int idx = string.IsNullOrWhiteSpace(rule.id)
                ? -1
                : s.routes.FindIndex(r => string.Equals(r.id, rule.id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
                s.routes[idx] = rule;
            else
                s.routes.Add(rule);
        });

        ModInit.SyncGlobalProxies();
        return JsonOk(new { ok = true, state = saved });
    }

    [HttpDelete("/singbox/api/routes/{id}")]
    [HttpPost("/singbox/api/routes/{id}/delete")]
    public ActionResult DeleteRoute(string id)
    {
        var saved = StateStore.UpdateState(s =>
            s.routes.RemoveAll(r => string.Equals(r.id, id, StringComparison.OrdinalIgnoreCase)));
        ModInit.SyncGlobalProxies();
        return JsonOk(new { ok = true, state = saved });
    }

    [HttpGet]
    [Route("/singbox/api/bindings")]
    public ActionResult GetBindings()
        => JsonOk(new { bindings = StateStore.GetBindings() });

    [HttpPost]
    [Route("/singbox/api/bindings/probe")]
    public async Task<ActionResult> ProbeDomain([FromBody] ProbeBody body, CancellationToken ct)
    {
        string? key = SmartDomainRouter.IsProviderKey(body?.domain?.Trim()) ? body!.domain!.Trim().ToLowerInvariant() : null;
        string target = !string.IsNullOrWhiteSpace(body?.url)
            ? body.url.Trim()
            : key != null
                ? StateStore.GetBinding(key)?.lastProbeUrl ?? ""
                : (!string.IsNullOrWhiteSpace(body?.domain) ? $"https://{body.domain.Trim()}/" : "");

        if (string.IsNullOrWhiteSpace(target))
            return JsonError(400, "domain or url is required");

        RouteRule? rule = key != null ? SmartDomainRouter.RuleForBindingKey(key, StateStore.SnapshotState()) : null;
        var binding = await SmartDomainRouter.EnsureSelectedAsync(target, rule, forceReprobe: true, waitAll: true, ct: ct, bindingKey: key).ConfigureAwait(false);
        return JsonOk(new { ok = true, binding, bindings = StateStore.GetBindings() });
    }

    [HttpPost]
    [Route("/singbox/api/bindings/pin")]
    public ActionResult PinDomain([FromBody] PinBody body)
    {
        if (string.IsNullOrWhiteSpace(body?.domain))
            return JsonError(400, "domain required");

        string host = SmartDomainRouter.IsProviderKey(body.domain.Trim())
            ? body.domain.Trim().ToLowerInvariant()
            : SmartDomainRouter.ExtractHost(body.domain);
        if (string.IsNullOrEmpty(host))
            return JsonError(400, "invalid domain");

        var b = StateStore.GetBinding(host) ?? new DomainBinding { domain = host };
        b.activeOutboundId = string.IsNullOrWhiteSpace(body.outboundId) ? null : body.outboundId.Trim();
        b.pinnedManually = body.pinned && b.activeOutboundId != null;
        b.cooldowns.Clear();
        StateStore.UpsertBinding(b);

        return JsonOk(new { ok = true, binding = b, bindings = StateStore.GetBindings() });
    }

    [HttpDelete("/singbox/api/bindings/{domain}")]
    [HttpPost("/singbox/api/bindings/{domain}/delete")]
    public ActionResult DeleteBinding(string domain)
    {
        StateStore.RemoveBinding(domain);
        return JsonOk(new { ok = true, bindings = StateStore.GetBindings() });
    }

    [HttpPost]
    [Route("/singbox/api/bindings/clear")]
    public ActionResult ClearBindings()
    {
        StateStore.ClearBindings();
        return JsonOk(new { ok = true, bindings = StateStore.GetBindings() });
    }

    [HttpPost]
    [HttpPut]
    [Route("/singbox/api/config/custom")]
    public async Task<ActionResult> SaveCustomConfig(CancellationToken ct)
    {
        var body = await ReadBodyAsync<CustomConfigBody>(ct).ConfigureAwait(false);
        string? raw = string.IsNullOrWhiteSpace(body?.json) ? null : body.json.Trim();
        if (raw != null)
        {
            try { JToken.Parse(raw); }
            catch (Exception ex) { return JsonError(400, $"invalid JSON: {ex.Message}"); }
        }

        var saved = StateStore.UpdateState(s => s.customConfigJson = raw);
        (bool ok, string? error) = await SingBoxProcessManager.ApplyAndRestartAsync(ct).ConfigureAwait(false);
        string generated = SingBoxConfigBuilder.BuildJson(ModInit.conf, saved, SingBoxProcessManager.SessionPassword);

        return JsonOk(new { ok, error, generatedConfig = generated, status = SingBoxProcessManager.GetStatus() });
    }

    [HttpPost]
    [Route("/singbox/api/process/restart")]
    public async Task<ActionResult> RestartProcess(CancellationToken ct)
    {
        (bool ok, string? error) = await SingBoxProcessManager.ApplyAndRestartAsync(ct).ConfigureAwait(false);
        return JsonOk(new { ok, error, status = SingBoxProcessManager.GetStatus() });
    }

    [HttpPost]
    [Route("/singbox/api/keepalive/check")]
    public async Task<ActionResult> CheckKeepalive(CancellationToken ct)
    {
        var result = await VpnKeepaliveService.RunCheckNowAsync(ct).ConfigureAwait(false);
        return JsonOk(new { ok = true, result, state = StateStore.SnapshotState(), bindings = StateStore.GetBindings() });
    }

    static string ScrubUrlCredentials(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        return Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var u)
            ? $"{u.Scheme}://{u.Host}:{u.Port}"
            : "";
    }

    [HttpGet]
    [Route("/singbox/api/logs")]
    public ActionResult Logs()
        => JsonOk(new { logs = SingBoxProcessManager.GetLogs(), status = SingBoxProcessManager.GetStatus() });

    static List<string> DiscoverLampacProviders()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (CoreInit.modules != null)
            {
                foreach (var mod in CoreInit.modules)
                {
                    if (mod == null || !mod.enable || mod.assembly == null || string.IsNullOrWhiteSpace(mod.name))
                        continue;

                    Type[] types;
                    try { types = mod.assembly.GetTypes(); }
                    catch (ReflectionTypeLoadException rtle) { types = rtle.Types.Where(t => t != null).ToArray()!; }
                    catch { continue; }

                    bool isProviderModule = types.Any(t =>
                        t.IsClass && !t.IsAbstract && (
                            typeof(IModuleOnline).IsAssignableFrom(t) ||
                            typeof(IModuleOnlineAsync).IsAssignableFrom(t) ||
                            typeof(IModuleSisi).IsAssignableFrom(t) ||
                            typeof(IModuleSisiAsync).IsAssignableFrom(t)));

                    if (isProviderModule)
                        names.Add(mod.name);
                }
            }
        }
        catch { }

        try
        {
            if (CoreInit.CurrentConf != null)
            {
                var coreKeys = CoreConfKeys.Value;
                foreach (var prop in CoreInit.CurrentConf.Properties())
                {
                    if (coreKeys.Contains(prop.Name))
                        continue;

                    if (prop.Value is JObject obj &&
                        (obj["useproxy"] != null || obj["streamproxy"] != null || obj["useproxystream"] != null || obj["globalnameproxy"] != null))
                        names.Add(prop.Name);
                }
            }
        }
        catch { }

        return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    async Task<T?> ReadBodyAsync<T>(CancellationToken ct) where T : class
    {
        try
        {
            using var reader = new StreamReader(Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            string raw = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            return JsonConvert.DeserializeObject<T>(raw, new JsonSerializerSettings
            {
                ObjectCreationHandling = ObjectCreationHandling.Replace
            });
        }
        catch
        {
            return null;
        }
    }

    ContentResult JsonOk(object data) => new()
    {
        Content = JsonConvert.SerializeObject(data, JsonSettings),
        ContentType = "application/json; charset=utf-8",
        StatusCode = 200
    };

    ContentResult JsonError(int status, string error) => new()
    {
        Content = JsonConvert.SerializeObject(new { ok = false, error }, JsonSettings),
        ContentType = "application/json; charset=utf-8",
        StatusCode = status
    };
}
