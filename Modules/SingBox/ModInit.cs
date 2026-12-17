using Shared;
using Shared.Models.AppConf;
using Shared.Models.Base;
using Shared.Models.Events;
using Shared.Models.Module;
using Shared.Models.Module.Interfaces;
using Shared.Services;
using SingBox.Models;
using SingBox.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace SingBox;

public class ModInit : IModuleLoaded
{
    public static SingBoxConf conf = new();
    public static string? modpath;

    static readonly object proxySync = new();
    static readonly ConcurrentDictionary<string, byte> implicitProviders = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConditionalWeakTable<BaseSettings, object> forcedStreamProxy = new();
    static readonly FieldInfo? httpClientHandlerField = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic);
    const string StreamTraceItem = "singbox:stream";

    public void Loaded(InitspaceModel initspace)
    {
        modpath = initspace.path;

        StateStore.Load();
        UpdateConf();

        EventListener.UpdateInitFile += UpdateConf;
        EventListener.LoadKitInit += OnLoadKitInit;
        EventListener.HttpHandler += OnHttpHandler;
        EventListener.HttpResponse += OnHttpResponse;
        EventListener.HostStreamProxy += OnHostStreamProxy;
        EventListener.ProxyApiCreateHttpRequest += OnProxyApiCreateHttpRequest;
    }

    public void Dispose()
    {
        EventListener.UpdateInitFile -= UpdateConf;
        EventListener.LoadKitInit -= OnLoadKitInit;
        EventListener.HttpHandler -= OnHttpHandler;
        EventListener.HttpResponse -= OnHttpResponse;
        EventListener.HostStreamProxy -= OnHostStreamProxy;
        EventListener.ProxyApiCreateHttpRequest -= OnProxyApiCreateHttpRequest;

        VpnKeepaliveService.Stop();
        SmartRouterProxy.Stop();
        SingBoxProcessManager.Shutdown();
    }

    void UpdateConf()
    {
        conf = ModuleInvoke.Init("SingBox", new SingBoxConf
        {
            enable = false,
            manageProcess = true,
            externalInboundUrl = "",
            externalPassword = "",
            binaryPath = "",
            autoDownload = true,
            releaseVersion = "latest",
            inboundPort = 10880,
            routerPort = 10881,
            clashApiPort = 0,
            interceptHttp = true,
            interceptStreamProxy = true,
            registerGlobalProxies = true,
            logLevel = "warn"
        });

        SyncGlobalProxies();

        if (conf.enable)
        {
            SmartRouterProxy.Start(conf.routerPort > 0 ? conf.routerPort : 10881);
            _ = SingBoxProcessManager.ApplyAndRestartAsync();
            VpnKeepaliveService.Start();
        }
        else
        {
            VpnKeepaliveService.Stop();
            SmartRouterProxy.Stop();
        }
    }

    public static void SyncGlobalProxies()
    {
        if (!conf.enable || !conf.registerGlobalProxies || CoreInit.conf == null)
            return;

        lock (proxySync)
            SyncGlobalProxiesUnlocked();
    }

    static void SyncGlobalProxiesUnlocked()
    {
        var state = StateStore.SnapshotState();
        int inPort = conf.inboundPort > 0 ? conf.inboundPort : 10880;
        int routerPort = conf.routerPort > 0 ? conf.routerPort : 10881;
        string secret = SingBoxProcessManager.SessionPassword;

        var kept = (CoreInit.conf.globalproxy ?? Array.Empty<ProxySettings>())
            .Where(p => p != null && (string.IsNullOrEmpty(p.name) || !p.name.StartsWith("singbox:", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        kept.Add(new ProxySettings
        {
            name = "singbox:smart",
            list = [$"http://smart:{secret}@127.0.0.1:{routerPort}"]
        });

        var providers = state.routes
            .Where(r => r.enabled && r.matchType == "provider" && !string.IsNullOrWhiteSpace(r.pattern))
            .Select(r => r.pattern.Trim())
            .Concat(implicitProviders.Keys)
            .Distinct(StringComparer.Ordinal);

        foreach (string provider in providers)
        {
            kept.Add(new ProxySettings
            {
                name = $"singbox:provider:{provider}",
                list = [$"http://{provider}:{secret}@127.0.0.1:{routerPort}"]
            });
        }

        foreach (var profile in state.profiles.Where(p => p.enabled))
        {
            bool isExt = SingBoxProcessManager.IsExternalProfile(profile, conf);
            string proxyUrl = isExt
                ? $"http://out_{profile.id}:{secret}@127.0.0.1:{routerPort}"
                : $"http://{profile.id}:{secret}@127.0.0.1:{inPort}";
            kept.Add(new ProxySettings
            {
                name = $"singbox:{profile.id}",
                list = [proxyUrl]
            });
        }

        CoreInit.conf.globalproxy = kept.ToArray();
    }

    static void OnLoadKitInit(EventLoadKit e)
    {
        if (!conf.enable || e.init == null || string.IsNullOrWhiteSpace(e.init.plugin))
            return;

        SmartDomainRouter.RegisterProviderApi(e.init.plugin, string.IsNullOrWhiteSpace(e.init.apihost) ? e.init.host : e.init.apihost);

        var rule = SmartDomainRouter.MatchProviderRule(e.init.plugin);
        if (rule == null)
        {
            ApplyProviderAffinity(e.init);
            return;
        }

        if (rule.mode == "direct")
        {
            e.init.useproxy = false;
            e.init.useproxystream = false;
            return;
        }

        if (rule.mode == "outbound" && !string.IsNullOrWhiteSpace(rule.outboundId))
        {
            if (string.Equals(rule.outboundId, "direct", StringComparison.OrdinalIgnoreCase))
            {
                e.init.useproxy = false;
                e.init.useproxystream = false;
                return;
            }

            e.init.useproxy = true;
            e.init.globalnameproxy = $"singbox:{rule.outboundId}";
            if (conf.interceptStreamProxy && rule.proxyStreams)
            {
                e.init.streamproxy = true;
                e.init.useproxystream = true;
            }
            return;
        }

        if (rule.mode == "smart" && StateStore.State.smart.enable)
        {
            e.init.useproxy = true;
            e.init.globalnameproxy = $"singbox:provider:{rule.pattern.Trim()}";
            if (conf.interceptStreamProxy && rule.proxyStreams)
                ForceStreamProxy(e.init);
        }
    }

    static void ApplyProviderAffinity(BaseSettings init)
    {
        var state = StateStore.State;
        if (!conf.registerGlobalProxies || !state.smart.enable || !state.smart.providerAffinity || init.rhub || init.useproxy)
            return;

        if (!string.IsNullOrEmpty(init.globalnameproxy) ||
            init.proxy?.list?.Length > 0 || !string.IsNullOrEmpty(init.proxy?.file) || !string.IsNullOrEmpty(init.proxy?.url))
            return;

        var fallback = SmartDomainRouter.DefaultRule(state);
        if (fallback != null ? fallback.mode != "smart" : !state.smart.globalSmartMode)
            return;

        string provider = init.plugin.Trim();
        if (provider.Length == 0 || provider.Length > 64 || !provider.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            return;

        string name = $"singbox:provider:{provider}";
        if (implicitProviders.TryAdd(provider, 0) || CoreInit.conf.globalproxy?.Any(p => p?.name == name) != true)
            SyncGlobalProxies();

        init.useproxy = true;
        init.globalnameproxy = name;
        if (conf.interceptStreamProxy && (fallback?.proxyStreams ?? true))
            ForceStreamProxy(init);
    }

    static void ForceStreamProxy(BaseSettings init)
    {
        if (!init.streamproxy && !init.useproxystream && !init.apnstream)
            forcedStreamProxy.AddOrUpdate(init, true);

        init.streamproxy = true;
        init.useproxystream = true;
    }

    static WebProxy? ClientProxy(HttpClient? client)
    {
        if (client == null || httpClientHandlerField == null)
            return null;

        try
        {
            var handler = httpClientHandlerField.GetValue(client) as HttpMessageHandler;
            for (int depth = 0; handler != null && depth < 8; depth++)
            {
                switch (handler)
                {
                    case HttpClientHandler h:
                        return h.UseProxy ? h.Proxy as WebProxy : null;
                    case SocketsHttpHandler sh:
                        return sh.UseProxy ? sh.Proxy as WebProxy : null;
                    case DelegatingHandler d:
                        handler = d.InnerHandler;
                        break;
                    default:
                        return null;
                }
            }
        }
        catch { }

        return null;
    }

    static void OnHttpHandler(EventHttpHandler e)
    {
        if (!conf.enable || !conf.interceptHttp || e.handler == null || string.IsNullOrEmpty(e.url))
            return;

        if (e.proxy != null)
            return;

        var res = SmartDomainRouter.Resolve(e.url);
        if (res.Mode == ResolvedMode.Bypass)
            return;

        if (res.Mode == ResolvedMode.Direct)
        {
            e.handler.UseProxy = false;
            e.handler.Proxy = null;
            return;
        }

        if (res.Mode == ResolvedMode.Pinned && !string.IsNullOrWhiteSpace(res.OutboundId))
        {
            var wp = SingBoxProcessManager.CreateWebProxyForOutbound(res.OutboundId);
            e.handler.UseProxy = wp != null;
            e.handler.Proxy = wp;
            return;
        }

        if (res.Mode == ResolvedMode.Smart)
        {
            e.handler.UseProxy = true;
            e.handler.Proxy = SmartRouterProxy.CreateWebProxy();
        }
    }

    static Task OnHttpResponse(EventHttpResponse e)
    {
        if (!conf.enable || !conf.interceptHttp || e.response == null || string.IsNullOrEmpty(e.url))
            return Task.CompletedTask;

        WebProxy? proxy = ClientProxy(e.client);
        if (!SmartRouterProxy.IsRouterProxy(proxy))
            return Task.CompletedTask;

        ProxyUser user = SmartRouterProxy.ParseProxy(proxy);
        if (!string.IsNullOrWhiteSpace(user.ForcedOutbound))
            return Task.CompletedTask;

        var res = SmartDomainRouter.Resolve(e.url, user.Provider);
        if (res.Mode != ResolvedMode.Smart)
            return Task.CompletedTask;

        var route = SmartRouterProxy.GetRoute(res.Domain, res.BindingKey, SmartDomainRouter.IsHintUsable(user.PreferredOutbound) ? user.PreferredOutbound : null);
        if (route == null)
            return Task.CompletedTask;

        var headers = e.response.Content != null
            ? e.response.Headers.Concat(e.response.Content.Headers)
            : e.response.Headers;
        SmartDomainRouter.ReportApiResponse(route.BindingKey, route.OutboundId, (int)e.response.StatusCode, headers);
        return Task.CompletedTask;
    }

    static Task OnProxyApiCreateHttpRequest(EventProxyApiCreateHttpRequest e)
    {
        if (!conf.enable || e.uri == null || e.request?.HttpContext == null)
            return Task.CompletedTask;

        ProxyUser user = SmartRouterProxy.ParseProxy(e.decryptLink?.proxy);
        if (string.IsNullOrWhiteSpace(user.Provider) || !string.IsNullOrWhiteSpace(user.ForcedOutbound))
            return Task.CompletedTask;

        var res = SmartDomainRouter.Resolve(e.uri.AbsoluteUri, user.Provider);
        if (res.Mode != ResolvedMode.Smart)
            return Task.CompletedTask;

        string? hint = SmartDomainRouter.IsHintUsable(user.PreferredOutbound) ? user.PreferredOutbound : null;
        string feedbackKey;
        if (hint != null)
            feedbackKey = SmartDomainRouter.ApiBindingKey(user.Provider);
        else if (string.IsNullOrWhiteSpace(user.PreferredOutbound) && !SmartDomainRouter.IsProviderKey(res.BindingKey))
            feedbackKey = res.BindingKey;
        else
            return Task.CompletedTask;

        var ctx = e.request.HttpContext;
        if (ctx.Items.ContainsKey(StreamTraceItem))
            return Task.CompletedTask;

        ctx.Items[StreamTraceItem] = true;
        string host = e.uri.Host;
        string bindingKey = res.BindingKey;

        try
        {
            ctx.Response.OnStarting(() =>
            {
                try
                {
                    var route = SmartRouterProxy.GetRoute(host, bindingKey, hint);
                    if (route != null && (hint == null || string.Equals(route.OutboundId, hint, StringComparison.OrdinalIgnoreCase)))
                    {
                        var headers = ctx.Response.Headers
                            .Select(h => new KeyValuePair<string, IEnumerable<string>>(h.Key, h.Value.ToArray()!))
                            .ToList();
                        SmartDomainRouter.ReportStreamResponse(feedbackKey, route.OutboundId, ctx.Response.StatusCode, headers);
                    }
                }
                catch { }
                return Task.CompletedTask;
            });
        }
        catch { }

        return Task.CompletedTask;
    }

    static string? OnHostStreamProxy(EventHostStreamProxy e)
    {
        if (!conf.enable || !conf.interceptStreamProxy || e.conf == null || string.IsNullOrEmpty(e.uri))
            return null;

        if (e.proxy != null)
            return PinRouterStreamProxy(e);

        var res = SmartDomainRouter.Resolve(e.uri, e.conf.plugin);
        if (res.Rule == null || !res.Rule.proxyStreams)
            return null;

        System.Net.WebProxy? streamProxy = null;
        if (res.Mode == ResolvedMode.Pinned && !string.IsNullOrWhiteSpace(res.OutboundId) &&
            !string.Equals(res.OutboundId, "direct", StringComparison.OrdinalIgnoreCase))
        {
            streamProxy = SmartRouterProxy.CreateWebProxyForOutbound(res.OutboundId);
        }
        else if (res.Mode == ResolvedMode.Smart)
        {
            streamProxy = SmartRouterProxy.CreateWebProxy(e.conf.plugin);
        }

        if (streamProxy == null)
            return null;

        var headers = e.headers;
        if (headers == null && e.conf.headers_stream != null && e.conf.headers_stream.Count > 0)
            headers = HeadersModel.InitOrNull(e.conf.headers_stream);

        string hostPrefix = e.httpContext != null ? CoreInit.Host(e.httpContext) : "";
        return ProxyLink.Encrypt(
            e.uri,
            e.requestInfo?.IP ?? "",
            headers,
            streamProxy,
            e.conf.plugin,
            prefix: [hostPrefix, "/proxy/"]
        );
    }

    static string? PinRouterStreamProxy(EventHostStreamProxy e)
    {
        if (!SmartRouterProxy.IsRouterProxy(e.proxy))
            return null;

        ProxyUser user = SmartRouterProxy.ParseProxy(e.proxy);
        if (!string.IsNullOrWhiteSpace(user.ForcedOutbound))
            return null;

        string? provider = user.Provider ?? e.conf.plugin;
        if (string.IsNullOrWhiteSpace(provider))
            return null;

        var res = SmartDomainRouter.Resolve(e.uri, provider);
        if (res.Mode is ResolvedMode.Direct or ResolvedMode.Bypass || (res.Rule != null && !res.Rule.proxyStreams))
        {
            if (!forcedStreamProxy.TryGetValue(e.conf, out _))
                return null;

            int cut = e.uri.IndexOfAny([' ', '#']);
            return cut > 0 ? e.uri[..cut] : e.uri;
        }

        if (res.Mode != ResolvedMode.Smart)
            return null;

        string? exit = SmartDomainRouter.CurrentApiExit(provider);
        if (string.IsNullOrWhiteSpace(exit))
            return null;

        e.proxy!.Credentials = new NetworkCredential(SmartRouterProxy.HintUser(provider, exit), SingBoxProcessManager.SessionPassword);
        return null;
    }
}
