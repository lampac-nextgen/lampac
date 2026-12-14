using EcoMode.Models;
using EcoMode.Services;
using Shared.Models.Events;
using Shared.Models.Module;
using Shared.Models.Module.Interfaces;
using Shared.Services;

namespace EcoMode;

public class ModInit : IModuleLoaded
{
    public static EcoModeConf conf = new();
    public static string? modpath;

    public void Loaded(InitspaceModel initspace)
    {
        modpath = initspace.path;
        UpdateConf();
        EventListener.UpdateInitFile += UpdateConf;
        EventListener.Middleware += OnMiddleware;
    }

    public void Dispose()
    {
        EventListener.UpdateInitFile -= UpdateConf;
        EventListener.Middleware -= OnMiddleware;
        EcoModeManager.Stop();
    }

    void UpdateConf()
    {
        conf = ModuleInvoke.Init("EcoMode", new EcoModeConf());
        if (conf.enable)
            EcoModeManager.Start();
        else
            EcoModeManager.Stop();
    }

    static bool OnMiddleware(bool first, EventMiddleware e)
    {
        if (first && conf != null && conf.enable && e?.httpContext != null)
        {
            string? path = e.httpContext.Request.Path.Value;
            string? ua = e.httpContext.Request.Headers.UserAgent.ToString();
            EcoModeManager.RecordHttpActivity(path, ua);
        }

        return true;
    }
}
