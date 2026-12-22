using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;

namespace SingBox.Models;

public class SingBoxState
{
    public List<VpnProfile> profiles { get; set; } = new();

    public List<RouteRule> routes { get; set; } = new();

    public SmartRoutingPolicy smart { get; set; } = new();

    public KeepalivePolicy keepalive { get; set; } = new();

    public string? customConfigJson { get; set; }

    public Dictionary<string, CanvasNodePos> canvas { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public class VpnProfile
{
    public string id { get; set; } = "";

    public string name { get; set; } = "";

    public bool enabled { get; set; } = true;

    public bool external { get; set; } = false;

    public int priority { get; set; } = 100;

    public string protocol { get; set; } = "";

    public string? uri { get; set; }

    public string? subscriptionUrl { get; set; }

    public JObject outbound { get; set; } = new();

    public int? lastPingMs { get; set; }

    public string? lastExternalIp { get; set; }

    public string? lastError { get; set; }

    public DateTimeOffset? lastTestedAt { get; set; }

    public int consecutiveFailures { get; set; }
}

public class RouteRule
{
    public string id { get; set; } = "";

    public bool enabled { get; set; } = true;

    public string matchType { get; set; } = "provider";

    public string pattern { get; set; } = "";

    public string mode { get; set; } = "smart";

    public string? outboundId { get; set; }

    public List<string> smartPool { get; set; } = new();

    public bool? includeDirect { get; set; }

    public bool proxyStreams { get; set; } = true;
}

public class SmartRoutingPolicy
{
    public bool enable { get; set; } = true;

    public bool globalSmartMode { get; set; } = true;

    public bool includeDirect { get; set; } = false;

    public bool preferDirect { get; set; } = false;

    public bool comparative404Detection { get; set; } = true;

    public int probeTimeoutMs { get; set; } = 6000;

    public int directGraceMs { get; set; } = 200;

    public int notFoundGraceMs { get; set; } = 800;

    public int cooldownSeconds { get; set; } = 120;

    public int reprobeIntervalMinutes { get; set; } = 60;

    public bool providerAffinity { get; set; } = true;

    public int connectTimeoutMs { get; set; } = 5000;

    public int streamDenyThreshold { get; set; } = 3;

    public int streamDenyWindowSeconds { get; set; } = 60;

    public int streamDenyMemoryMinutes { get; set; } = 30;

    public int streamPenaltyMaxMinutes { get; set; } = 360;

    public int apiDenyThreshold { get; set; } = 2;

    public int apiDenyWindowSeconds { get; set; } = 120;

    public int relayIdleTimeoutSeconds { get; set; } = 300;

    public List<int> denyStatusCodes { get; set; } = new()
    {
        401, 403, 407, 429, 451, 502, 503, 504, 520, 521, 522, 523, 524, 525, 526
    };

    public List<HeaderDenyRule> denyHeaders { get; set; } = new()
    {
        new() { name = "cf-mitigated", contains = "challenge" },
        new() { name = "x-access-denied", contains = "" },
        new() { name = "x-geo-block", contains = "" },
        new() { name = "x-geoblock", contains = "" },
        new() { name = "x-blocked", contains = "" },
        new() { name = "x-block-reason", contains = "" },
        new() { name = "location", contains = "access-denied" },
        new() { name = "location", contains = "geoblock" },
        new() { name = "location", contains = "warning.rt" },
        new() { name = "location", contains = "zapret" }
    };

    public List<string> bypassDomains { get; set; } = new()
    {
        "localhost",
        "127.0.0.1",
        "::1"
    };
}

public class KeepalivePolicy
{
    public bool enable { get; set; } = true;

    public int intervalSeconds { get; set; } = 30;

    public string probeUrl { get; set; } = "http://connectivitycheck.gstatic.com/generate_204";

    public int timeoutMs { get; set; } = 5000;

    public int failThreshold { get; set; } = 2;

    public bool restartProcessOnAllFailed { get; set; } = true;

    public int restartBackoffSeconds { get; set; } = 30;

    public int wireguardKeepaliveSeconds { get; set; } = 15;

    public string? clashApiUrl { get; set; }
}

public class HeaderDenyRule
{
    public string name { get; set; } = "";

    public string contains { get; set; } = "";
}

public class CanvasNodePos
{
    public double x { get; set; }

    public double y { get; set; }
}

public class DomainBinding
{
    public string domain { get; set; } = "";

    public string? activeOutboundId { get; set; }

    public bool pinnedManually { get; set; }

    public List<string> availableOutbounds { get; set; } = new();

    public List<ProbeOutcome> probes { get; set; } = new();

    public Dictionary<string, DateTimeOffset> cooldowns { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string? lastProbeUrl { get; set; }

    public DateTimeOffset? lastProbedAt { get; set; }

    public string? lastError { get; set; }

    public int failCount { get; set; }
}

public class ProbeOutcome
{
    public string outboundId { get; set; } = "";

    public bool available { get; set; }

    public bool softBlocked404 { get; set; }

    public int? statusCode { get; set; }

    public int latencyMs { get; set; }

    public string? reason { get; set; }

    public DateTimeOffset checkedAt { get; set; }
}
