using Shared.Models.Module;

namespace SingBox.Models;

public class SingBoxConf : ModuleBaseConf
{
    public bool enable { get; set; }

    public string binaryPath { get; set; } = "";

    public bool autoDownload { get; set; } = true;

    public string releaseVersion { get; set; } = "latest";

    public int inboundPort { get; set; } = 10880;

    public int routerPort { get; set; } = 10881;

    public bool interceptHttp { get; set; } = true;

    public bool interceptStreamProxy { get; set; } = true;

    public bool registerGlobalProxies { get; set; } = true;

    public string logLevel { get; set; } = "warn";
}
