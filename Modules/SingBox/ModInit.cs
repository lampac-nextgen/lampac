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
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SingBox;

public class ModInit : IModuleLoaded
{
    public static SingBoxConf conf = new();
    public static string? modpath;

    public void Loaded(InitspaceModel initspace)
    {
        modpath = initspace.path;

        StateStore.Load();
        UpdateConf();

        EventListener.UpdateInitFile += UpdateConf;
        EventListener.HttpHandler += OnHttpHandler;
        EventListener.HttpResponse += OnHttpResponse;
        EventListener.HostStreamProxy += OnHostStreamProxy;
    }

    public void Dispose()
    {
        EventListener.UpdateInitFile -= UpdateConf;
        EventListener.HttpHandler -= OnHttpHandler;
        EventListener.HttpResponse -= OnHttpResponse;
        EventListener.HostStreamProxy -= OnHostStreamProxy;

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

        foreach (var profile in state.profiles.Where(p => p.enabled))
        {
            bool isExt = SingBoxProcessManager.IsExternalProfile(profile, conf);
            string proxyUrl = isExt
                ? $"http://out/{profile.id}:{secret}@127.0.0.1:{routerPort}"
                : $"http://{profile.id}:{secret}@127.0.0.1:{inPort}";
            kept.Add(new ProxySettings
            {
                name = $"singbox:{profile.id}",
                list = [proxyUrl]
            });
        }

        CoreInit.conf.globalproxy = kept.ToArray();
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

        string domain = SmartDomainRouter.ExtractHost(e.url);
        if (string.IsNullOrEmpty(domain))
            return Task.CompletedTask;

        var binding = StateStore.GetBinding(domain);
        if (binding == null || string.IsNullOrWhiteSpace(binding.activeOutboundId))
            return Task.CompletedTask;

        var headers = e.response.Headers.Concat(e.response.Content.Headers);
        SmartDomainRouter.ReportLiveResponse(e.url, binding.activeOutboundId, (int)e.response.StatusCode, headers);
        return Task.CompletedTask;
    }

    static string? OnHostStreamProxy(EventHostStreamProxy e)
    {
        if (!conf.enable || !conf.interceptStreamProxy || e.conf == null)
            return null;

        string url = e.uri ?? "";
        var res = SmartDomainRouter.Resolve(url, e.conf.plugin);
        if (res.Rule == null || !res.Rule.proxyStreams)
            return null;

        if (res.Mode == ResolvedMode.Pinned && !string.IsNullOrWhiteSpace(res.OutboundId) &&
            !string.Equals(res.OutboundId, "direct", StringComparison.OrdinalIgnoreCase))
        {
            e.conf.streamproxy = true;
            e.conf.useproxystream = true;
            e.conf.globalnameproxy = $"singbox:{res.OutboundId}";
        }
        else if (res.Mode == ResolvedMode.Smart)
        {
            e.conf.streamproxy = true;
            e.conf.useproxystream = true;
            e.conf.globalnameproxy = "singbox:smart";
        }

        return null;
    }
}
