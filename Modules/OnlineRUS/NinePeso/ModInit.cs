using Microsoft.AspNetCore.Http;
using Shared;
using Shared.Models.Base;
using Shared.Models.Events;
using Shared.Models.Module;
using Shared.Models.Module.Interfaces;
using Shared.Services;
using System.Collections.Generic;

namespace NinePeso;

public class ModInit : IModuleLoaded, IModuleOnline, IModuleOnlineSpider
{
    public static ModuleConf conf;
    CatalogUpdater updater;

    public List<ModuleOnlineItem> Invoke(
        HttpContext httpContext, RequestModel requestInfo, string host, OnlineEventsModel args)
    {
        return new List<ModuleOnlineItem> { new(conf) };
    }

    public List<ModuleOnlineSpiderItem> Spider(HttpContext httpContext, RequestModel requestInfo, string host, OnlineSpiderModel args)
        => new List<ModuleOnlineSpiderItem> { new(conf, "ninepeso-spider") };

    public void Loaded(InitspaceModel baseconf)
    {
        CoreInit.conf.online.with_search.Add("ninepeso");

        updateConf();
        EventListener.UpdateInitFile += updateConf;
        EventListener.OnlineApiQuality += onlineApiQuality;
        if (!CoreInit.conf.lowMemoryMode)
            CatalogStore.Get();
        updater = new CatalogUpdater();
    }

    public void Dispose()
    {
        EventListener.UpdateInitFile -= updateConf;
        EventListener.OnlineApiQuality -= onlineApiQuality;
        updater?.Dispose();
        CatalogStore.Clear();
    }

    void updateConf()
    {
        conf = ModuleInvoke.Init("NinePeso", new ModuleConf()
        {
            displayindex = 550,
            // TV responses include all episodes/translations and often exceed
            // the BaseSettings default 8-second HTTP timeout.
            httptimeout = 30,
            httpversion = 2,
            rch_access = "apk",
            stream_access = "apk,cors,web",
            headers = HeadersModel.Init(Http.defaultFullHeaders,
                ("referer", "https://videobalanser.cc/")
            ).ToDictionary(),
            headers_stream = HeadersModel.Init(Http.defaultFullHeaders,
                ("origin", "https://videobalanser.cc"),
                ("referer", "https://videobalanser.cc/")
            ).ToDictionary()
        });
    }

    string onlineApiQuality(EventOnlineApiQuality e)
        => e.balanser == "ninepeso" ? " ~ 1080p" : null;
}
