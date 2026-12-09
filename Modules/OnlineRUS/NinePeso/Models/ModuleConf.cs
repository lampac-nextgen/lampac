using Shared.Models.Online.Settings;

namespace NinePeso;

public class ModuleConf : OnlinesSettings
{
    public ModuleConf() : base("NinePeso", "https://videobalanser.cc",
        "https://videobalanser.cc", streamproxy: true) { }

    public bool catalogUpdate { get; set; } = true;
    public int catalogIntervalMinutes { get; set; } = 30;
    public int catalogTail { get; set; } = 20;
    public int catalogHoles { get; set; } = 5;
    public int catalogRefresh { get; set; } = 5;
    public int catalogDelayMs { get; set; } = 2000;
}
