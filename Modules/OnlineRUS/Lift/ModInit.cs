using Microsoft.AspNetCore.Http;
using Shared;
using Shared.Models.Base;
using Shared.Models.Module;
using Shared.Models.Module.Interfaces;
using Shared.Models.Events;
using Shared.Services;
using System.Collections.Generic;

namespace Lift;

public class ModInit : IModuleLoaded, IModuleOnline, IModuleOnlineSpider
{
    public static ModuleConf conf;
    public static string path;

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
    }

    public void Dispose()
    {
        EventListener.UpdateInitFile -= updateConf;
    }

    void updateConf()
    {
        conf = ModuleInvoke.Init("Lift", new ModuleConf("Lift", "https://api.embandr.ws", streamproxy: true)
        {
            displayindex = 560,
            rch_access = "apk",
            stream_access = "apk,cors,web",
            httptimeout = 20,
            dash = true,
            headers = new Dictionary<string, string>
            {
                ["Accept"] = "application/json"
            }
        });
    }
}
