using Microsoft.AspNetCore.Http;
using Newtonsoft.Json.Linq;
using Shared;
using Shared.Models.Base;
using Shared.Models.Module;
using Shared.Models.Module.Interfaces;
using Shared.Models.Events;
using Shared.Services;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Lift;

public class ModInit : IModuleLoaded, IModuleOnline, IModuleOnlineSpider
{
    public static ModuleConf conf;
    public static string path;

    const string liftUA = "Mozilla/5.0 (Linux; Android 14; SM-S921B) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Mobile Safari/537.36";

    public List<ModuleOnlineItem> Invoke(HttpContext httpContext, RequestModel requestInfo, string host, OnlineEventsModel args)
    {
        return new List<ModuleOnlineItem>()
        {
            new(conf)
        };
    }

    public List<ModuleOnlineSpiderItem> Spider(HttpContext httpContext, RequestModel requestInfo, string host, OnlineSpiderModel args)
    {
        return new List<ModuleOnlineSpiderItem>()
        {
            new(conf, "lift-search")
        };
    }

    public void Loaded(InitspaceModel baseconf)
    {
        path = baseconf.path;

        CoreInit.conf.online.with_search.Add("lift");

        updateConf();
        EventListener.UpdateInitFile += updateConf;
        EventListener.ProxyApiCreateHttpRequest += OnStreamRequest;
    }

    public void Dispose()
    {
        EventListener.UpdateInitFile -= updateConf;
        EventListener.ProxyApiCreateHttpRequest -= OnStreamRequest;
    }

    static Task OnStreamRequest(EventProxyApiCreateHttpRequest e)
    {
        if (string.Equals(e.plugin, "lift", StringComparison.OrdinalIgnoreCase)
            && e.requestMessage.RequestUri is Uri uri && uri.AbsolutePath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
            e.requestMessage.RequestUri = DashProxy.SegmentUri(uri);

        return Task.CompletedTask;
    }

    void updateConf()
    {
        conf = ModuleInvoke.Init("Lift", new ModuleConf("Lift", "https://api.zenithjs.ws", streamproxy: true)
        {
            displayindex = 560,
            rch_access = "apk",
            stream_access = "apk,cors,web",
            httptimeout = 20,
            dash = true,
            embedhost = "https://api.zenithjs.ws",
            consumerhost = "lift.com",
            embedreferer = "https://lift3.ws",
            primaryhosts = new[]
            {
                "https://lateremb.ws",
                "https://embandr.ws",
                "https://twemd.ws",
                "https://faphz.com",
                "https://niteface.ws",
                "https://tfil.net"
            },
            sourcecraft = "https://borov.sourcecraft.site/domains/domains.txt",
            gistid = "39683e108576be2ef26947055217a29c",
            headers = new Dictionary<string, string>
            {
                ["User-Agent"] = liftUA,
                ["Accept"] = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
                ["Accept-Language"] = "ru-RU,ru;q=0.9,en;q=0.8"
            },
            headers_stream = new Dictionary<string, string>
            {
                ["User-Agent"] = liftUA,
                ["Accept"] = "*/*",
                ["Accept-Language"] = "ru-RU,ru;q=0.9,en;q=0.8",
                ["Origin"] = "https://api.zenithjs.ws",
                ["Referer"] = "https://api.zenithjs.ws/",
                ["Sec-Fetch-Dest"] = "empty",
                ["Sec-Fetch-Mode"] = "cors",
                ["Sec-Fetch-Site"] = "cross-site"
            }
        });
    }


}
