using System.Collections.Generic;

namespace EcoMode.Models;

public sealed class EcoModeConf
{
    public bool enable { get; set; } = false;

    public int idleMinutes { get; set; } = 15;

    public int chromiumIdleMinutes { get; set; } = 10;

    public int firefoxIdleMinutes { get; set; } = 10;

    public int torrServerIdleMinutes { get; set; } = 15;

    public bool wakeTorrServerOnEcho { get; set; } = false;

    public bool sleepOnStartup { get; set; } = false;

    public int startupGraceSeconds { get; set; } = 20;

    public bool compactCacheOnSleep { get; set; } = true;

    public double compactCachePercent { get; set; } = 0.75;

    public bool aggressiveGcOnSleep { get; set; } = true;

    public int checkIntervalSeconds { get; set; } = 30;

    public List<string> ignoreActivityPaths { get; set; } = new()
    {
        "/ecomode",
        "/api/chromium/ping",
        "/ts/echo",
        "/ts/gst/echo",
        "/favicon.ico",
        "/singbox/api/logs"
    };

    public List<string> ignoreUserAgents { get; set; } = new()
    {
        "kube-probe/",
        "HealthCheck",
        "Uptime-Kuma"
    };
}
