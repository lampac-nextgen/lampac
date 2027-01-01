using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SingBox.Models;
using System;
using System.Linq;

namespace SingBox.Services;

internal static class SingBoxConfigBuilder
{
    public static string BuildJson(SingBoxConf conf, SingBoxState state, string sessionPassword)
    {
        if (!string.IsNullOrWhiteSpace(state.customConfigJson))
        {
            JToken.Parse(state.customConfigJson);
            return state.customConfigJson;
        }

        var enabledProfiles = state.profiles
            .Where(p => p.enabled && !p.external && p.outbound != null && !string.IsNullOrWhiteSpace(p.outbound.Value<string>("type")))
            .OrderBy(p => p.priority)
            .ThenBy(p => p.id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var users = new JArray
        {
            new JObject { ["username"] = "direct", ["password"] = sessionPassword }
        };

        var outbounds = new JArray();
        var rules = new JArray
        {
            new JObject { ["auth_user"] = new JArray("direct"), ["outbound"] = "direct" }
        };

        int wgKeepalive = state.keepalive?.wireguardKeepaliveSeconds ?? 15;

        foreach (var profile in enabledProfiles)
        {
            users.Add(new JObject
            {
                ["username"] = profile.id,
                ["password"] = sessionPassword
            });

            var ob = (JObject)profile.outbound.DeepClone();
            ob["tag"] = profile.id;

            string? obType = ob.Value<string>("type");
            if (wgKeepalive > 0 && string.Equals(obType, "wireguard", StringComparison.OrdinalIgnoreCase))
            {
                if (ob["peers"] is JArray peers && peers.Count > 0)
                {
                    foreach (var peer in peers.OfType<JObject>())
                    {
                        if (peer["persistent_keepalive_interval"] == null)
                            peer["persistent_keepalive_interval"] = wgKeepalive;
                    }
                }
                else if (ob["persistent_keepalive_interval"] == null)
                {
                    ob["persistent_keepalive_interval"] = wgKeepalive;
                }
            }

            outbounds.Add(ob);

            rules.Add(new JObject
            {
                ["auth_user"] = new JArray(profile.id),
                ["outbound"] = profile.id
            });
        }

        outbounds.Add(new JObject { ["type"] = "direct", ["tag"] = "direct" });
        outbounds.Add(new JObject { ["type"] = "block", ["tag"] = "block" });

        var root = new JObject
        {
            ["log"] = new JObject
            {
                ["level"] = string.IsNullOrWhiteSpace(conf.logLevel) ? "warn" : conf.logLevel,
                ["timestamp"] = true
            },
            ["inbounds"] = new JArray
            {
                new JObject
                {
                    ["type"] = "mixed",
                    ["tag"] = "lampac-mixed",
                    ["listen"] = "127.0.0.1",
                    ["listen_port"] = conf.inboundPort > 0 ? conf.inboundPort : 10880,
                    ["users"] = users
                }
            },
            ["outbounds"] = outbounds,
            ["route"] = new JObject
            {
                ["rules"] = rules,
                ["final"] = "direct"
            }
        };

        if (conf.clashApiPort > 0)
        {
            root["experimental"] = new JObject
            {
                ["clash_api"] = new JObject
                {
                    ["external_controller"] = $"127.0.0.1:{conf.clashApiPort}"
                }
            };
        }

        return root.ToString(Formatting.Indented);
    }
}
