using IntroSkip.Models;
using IntroSkip.Services;
using Shared.Models.Events;
using Shared.Models.Module;
using Shared.Models.Module.Interfaces;
using Shared.Services;

namespace IntroSkip;

public class ModInit : IModuleLoaded
{
    public static IntroSkipConf conf = new();
    public static string? modpath;

    public void Loaded(InitspaceModel initspace)
    {
        modpath = initspace.path;
        UpdateConf();
        EventListener.UpdateInitFile += UpdateConf;
        EventListener.OnlineContentTpl += PlaybackHookService.OnOnlineContentTpl;
        EventListener.VideoTpl += PlaybackHookService.OnVideoTpl;
        EventListener.ProxyApiOverride += PlaybackHookService.OnProxyApiOverride;
    }

    public void Dispose()
    {
        EventListener.UpdateInitFile -= UpdateConf;
        EventListener.OnlineContentTpl -= PlaybackHookService.OnOnlineContentTpl;
        EventListener.VideoTpl -= PlaybackHookService.OnVideoTpl;
        EventListener.ProxyApiOverride -= PlaybackHookService.OnProxyApiOverride;
    }

    public static void UpdateConf()
    {
        var loaded = ModuleInvoke.Init("IntroSkip", new IntroSkipConf());
        SkipStore.Initialize(loaded);
        SkipStore.ApplyRuntimeOverrides(loaded);
        conf = loaded;
        IntroAnalyzerService.Reconfigure(conf);
    }
}
