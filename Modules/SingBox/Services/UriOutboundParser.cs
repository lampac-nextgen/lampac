using Newtonsoft.Json.Linq;
using SingBox.Models;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Text;
using System.Web;

namespace SingBox.Services;

internal static class UriOutboundParser
{
    public static List<VpnProfile> ParseMany(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return new List<VpnProfile>();

        string trimmed = input.Trim();

        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            return ParseRawJson(trimmed);

        string text = TryDecodeSubscriptionBase64(trimmed) ?? trimmed;
        var results = new List<VpnProfile>();

        foreach (string rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                continue;

            try
            {
                VpnProfile? parsed = ParseSingleUri(line);
                if (parsed != null)
                    results.Add(parsed);
            }
            catch { }
        }

        return results;
    }

    public static VpnProfile ParseSingle(string input)
    {
        var list = ParseMany(input);
        if (list.Count == 0)
            throw new InvalidOperationException("Unsupported or invalid VPN URI / JSON");

        return list[0];
    }

    static List<VpnProfile> ParseRawJson(string json)
    {
        var results = new List<VpnProfile>();
        JToken token = JToken.Parse(json);

        IEnumerable<JObject> objs = token switch
        {
            JArray arr => arr.OfType<JObject>(),
            JObject obj when obj["outbounds"] is JArray outArr => outArr.OfType<JObject>(),
            JObject obj => new[] { obj },
            _ => Array.Empty<JObject>()
        };

        foreach (JObject obj in objs)
        {
            string? type = obj.Value<string>("type");
            if (string.IsNullOrWhiteSpace(type) || type is "direct" or "block" or "dns" or "selector" or "urltest")
                continue;

            string tag = obj.Value<string>("tag") ?? $"{type}-{obj.Value<string>("server") ?? "node"}";
            results.Add(new VpnProfile
            {
                id = tag,
                name = tag,
                enabled = true,
                protocol = type.ToLowerInvariant(),
                outbound = (JObject)obj.DeepClone()
            });
        }

        return results;
    }

    static VpnProfile? ParseSingleUri(string uri)
    {
        int sep = uri.IndexOf("://", StringComparison.Ordinal);
        if (sep <= 0)
            return null;

        string scheme = uri[..sep].Trim().ToLowerInvariant();
        return scheme switch
        {
            "vless" => ParseVless(uri),
            "vmess" => ParseVmess(uri),
            "trojan" => ParseTrojan(uri),
            "ss" => ParseShadowsocks(uri),
            "hy2" or "hysteria2" => ParseHysteria2(uri),
            "tuic" => ParseTuic(uri),
            "wireguard" or "wg" => ParseWireGuard(uri),
            "socks" or "socks5" or "socks4" => ParseSocks(uri),
            "http" or "https" => ParseHttpProxy(uri),
            _ => null
        };
    }

    static VpnProfile ParseVless(string raw)
    {
        var u = new Uri(raw);
        var q = HttpUtility.ParseQueryString(u.Query);
        string name = DecodeFragment(u.Fragment) ?? $"vless-{u.Host}";

        var ob = new JObject
        {
            ["type"] = "vless",
            ["server"] = u.Host,
            ["server_port"] = u.Port > 0 ? u.Port : 443,
            ["uuid"] = Uri.UnescapeDataString(u.UserInfo)
        };

        string? flow = q["flow"];
        if (!string.IsNullOrWhiteSpace(flow))
            ob["flow"] = flow;

        ApplyTlsAndReality(ob, q, u.Host, defaultTls: false);
        ApplyTransport(ob, q, u.Host);

        return new VpnProfile { id = name, name = name, protocol = "vless", uri = raw, outbound = ob };
    }

    static VpnProfile ParseVmess(string raw)
    {
        string encoded = raw["vmess://".Length..].Trim();
        string decoded = DecodeBase64Flexible(encoded);
        var j = JObject.Parse(decoded);

        string server = j.Value<string>("add") ?? throw new InvalidOperationException("vmess missing add");
        int port = int.TryParse(j["port"]?.ToString(), out int p) ? p : 443;
        string name = j.Value<string>("ps") ?? $"vmess-{server}";

        var ob = new JObject
        {
            ["type"] = "vmess",
            ["server"] = server,
            ["server_port"] = port,
            ["uuid"] = j.Value<string>("id") ?? "",
            ["security"] = string.IsNullOrWhiteSpace(j.Value<string>("scy")) ? "auto" : j.Value<string>("scy"),
            ["alter_id"] = int.TryParse(j["aid"]?.ToString(), out int aid) ? aid : 0
        };

        string tlsVal = (j.Value<string>("tls") ?? "").Trim().ToLowerInvariant();
        if (tlsVal == "tls")
        {
            var tls = new JObject
            {
                ["enabled"] = true,
                ["server_name"] = FirstNonEmpty(j.Value<string>("sni"), j.Value<string>("host"), server)
            };
            string? alpn = j.Value<string>("alpn");
            if (!string.IsNullOrWhiteSpace(alpn))
                tls["alpn"] = new JArray(alpn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            string? fp = j.Value<string>("fp");
            if (!string.IsNullOrWhiteSpace(fp))
                tls["utls"] = new JObject { ["enabled"] = true, ["fingerprint"] = fp };
            ob["tls"] = tls;
        }

        string net = (j.Value<string>("net") ?? "tcp").Trim().ToLowerInvariant();
        string? path = j.Value<string>("path");
        string? host = j.Value<string>("host");

        if (net == "ws")
        {
            var tr = new JObject { ["type"] = "ws", ["path"] = string.IsNullOrWhiteSpace(path) ? "/" : path };
            if (!string.IsNullOrWhiteSpace(host))
                tr["headers"] = new JObject { ["Host"] = host };
            ob["transport"] = tr;
        }
        else if (net == "grpc")
        {
            ob["transport"] = new JObject { ["type"] = "grpc", ["service_name"] = path ?? "" };
        }
        else if (net == "httpupgrade")
        {
            var tr = new JObject { ["type"] = "httpupgrade", ["path"] = string.IsNullOrWhiteSpace(path) ? "/" : path };
            if (!string.IsNullOrWhiteSpace(host))
                tr["host"] = host;
            ob["transport"] = tr;
        }
        else if (net is "h2" or "http")
        {
            var tr = new JObject { ["type"] = "http", ["path"] = string.IsNullOrWhiteSpace(path) ? "/" : path };
            if (!string.IsNullOrWhiteSpace(host))
                tr["host"] = new JArray(host.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            ob["transport"] = tr;
        }

        return new VpnProfile { id = name, name = name, protocol = "vmess", uri = raw, outbound = ob };
    }

    static VpnProfile ParseTrojan(string raw)
    {
        var u = new Uri(raw);
        var q = HttpUtility.ParseQueryString(u.Query);
        string name = DecodeFragment(u.Fragment) ?? $"trojan-{u.Host}";

        var ob = new JObject
        {
            ["type"] = "trojan",
            ["server"] = u.Host,
            ["server_port"] = u.Port > 0 ? u.Port : 443,
            ["password"] = Uri.UnescapeDataString(u.UserInfo)
        };

        ApplyTlsAndReality(ob, q, u.Host, defaultTls: true);
        ApplyTransport(ob, q, u.Host);

        return new VpnProfile { id = name, name = name, protocol = "trojan", uri = raw, outbound = ob };
    }

    static VpnProfile ParseShadowsocks(string raw)
    {
        string body = raw["ss://".Length..].Trim();
        string? fragment = null;
        int hashIdx = body.IndexOf('#');
        if (hashIdx >= 0)
        {
            fragment = Uri.UnescapeDataString(body[(hashIdx + 1)..]);
            body = body[..hashIdx];
        }

        int qIdx = body.IndexOf('?');
        if (qIdx >= 0)
            body = body[..qIdx];

        string method;
        string password;
        string host;
        int port;

        int atIdx = body.LastIndexOf('@');
        if (atIdx >= 0)
        {
            string userPart = body[..atIdx];
            string hostPart = body[(atIdx + 1)..];
            string creds = userPart.Contains(':') ? Uri.UnescapeDataString(userPart) : DecodeBase64Flexible(userPart);
            int colon = creds.IndexOf(':');
            if (colon <= 0)
                throw new InvalidOperationException("ss invalid credentials");

            method = creds[..colon];
            password = creds[(colon + 1)..];
            (host, port) = SplitHostPort(hostPart, 8388);
        }
        else
        {
            string decoded = DecodeBase64Flexible(body);
            int lastAt = decoded.LastIndexOf('@');
            if (lastAt <= 0)
                throw new InvalidOperationException("ss invalid legacy format");

            string creds = decoded[..lastAt];
            int colon = creds.IndexOf(':');
            method = creds[..colon];
            password = creds[(colon + 1)..];
            (host, port) = SplitHostPort(decoded[(lastAt + 1)..], 8388);
        }

        string name = !string.IsNullOrWhiteSpace(fragment) ? fragment : $"ss-{host}";
        var ob = new JObject
        {
            ["type"] = "shadowsocks",
            ["server"] = host,
            ["server_port"] = port,
            ["method"] = method,
            ["password"] = password
        };

        return new VpnProfile { id = name, name = name, protocol = "shadowsocks", uri = raw, outbound = ob };
    }

    static VpnProfile ParseHysteria2(string raw)
    {
        string normalized = raw.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase)
            ? "hysteria2://" + raw["hy2://".Length..]
            : raw;

        var u = new Uri(normalized);
        var q = HttpUtility.ParseQueryString(u.Query);
        string name = DecodeFragment(u.Fragment) ?? $"hy2-{u.Host}";

        var ob = new JObject
        {
            ["type"] = "hysteria2",
            ["server"] = u.Host,
            ["server_port"] = u.Port > 0 ? u.Port : 443,
            ["password"] = Uri.UnescapeDataString(u.UserInfo)
        };

        if (int.TryParse(q["upmbps"], out int up) && up > 0)
            ob["up_mbps"] = up;
        if (int.TryParse(q["downmbps"], out int down) && down > 0)
            ob["down_mbps"] = down;

        string? obfs = q["obfs"];
        if (!string.IsNullOrWhiteSpace(obfs) && !string.Equals(obfs, "none", StringComparison.OrdinalIgnoreCase))
        {
            ob["obfs"] = new JObject
            {
                ["type"] = obfs,
                ["password"] = q["obfs-password"] ?? ""
            };
        }

        var tls = new JObject
        {
            ["enabled"] = true,
            ["server_name"] = FirstNonEmpty(q["sni"], u.Host)
        };
        if (IsTruthy(q["insecure"]) || IsTruthy(q["allowInsecure"]))
            tls["insecure"] = true;
        ob["tls"] = tls;

        return new VpnProfile { id = name, name = name, protocol = "hysteria2", uri = raw, outbound = ob };
    }

    static VpnProfile ParseTuic(string raw)
    {
        var u = new Uri(raw);
        var q = HttpUtility.ParseQueryString(u.Query);
        string name = DecodeFragment(u.Fragment) ?? $"tuic-{u.Host}";

        string[] parts = u.UserInfo.Split(':', 2);
        string uuid = Uri.UnescapeDataString(parts[0]);
        string password = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "";

        var ob = new JObject
        {
            ["type"] = "tuic",
            ["server"] = u.Host,
            ["server_port"] = u.Port > 0 ? u.Port : 443,
            ["uuid"] = uuid,
            ["password"] = password,
            ["congestion_control"] = FirstNonEmpty(q["congestion_control"], "bbr")
        };

        if (!string.IsNullOrWhiteSpace(q["udp_relay_mode"]))
            ob["udp_relay_mode"] = q["udp_relay_mode"];

        var tls = new JObject
        {
            ["enabled"] = true,
            ["server_name"] = FirstNonEmpty(q["sni"], u.Host)
        };
        if (!string.IsNullOrWhiteSpace(q["alpn"]))
            tls["alpn"] = new JArray(q["alpn"]!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (IsTruthy(q["allow_insecure"]) || IsTruthy(q["insecure"]))
            tls["insecure"] = true;
        ob["tls"] = tls;

        return new VpnProfile { id = name, name = name, protocol = "tuic", uri = raw, outbound = ob };
    }

    static VpnProfile ParseWireGuard(string raw)
    {
        string normalized = raw.StartsWith("wg://", StringComparison.OrdinalIgnoreCase)
            ? "wireguard://" + raw["wg://".Length..]
            : raw;

        var u = new Uri(normalized);
        var q = HttpUtility.ParseQueryString(u.Query);
        string name = DecodeFragment(u.Fragment) ?? $"wg-{u.Host}";

        string addresses = FirstNonEmpty(q["address"], q["local_address"], "10.0.0.2/32")!;
        var addrArr = new JArray(addresses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        var ob = new JObject
        {
            ["type"] = "wireguard",
            ["server"] = u.Host,
            ["server_port"] = u.Port > 0 ? u.Port : 51820,
            ["local_address"] = addrArr,
            ["private_key"] = Uri.UnescapeDataString(u.UserInfo),
            ["peer_public_key"] = FirstNonEmpty(q["publickey"], q["peer_public_key"], "")
        };

        string? psk = FirstNonEmpty(q["presharedkey"], q["pre_shared_key"]);
        if (!string.IsNullOrWhiteSpace(psk))
            ob["pre_shared_key"] = psk;

        if (int.TryParse(q["mtu"], out int mtu) && mtu > 0)
            ob["mtu"] = mtu;

        int keepalive = int.TryParse(FirstNonEmpty(q["keepalive"], q["persistent_keepalive"]), out int ka) && ka >= 0 ? ka : 15;
        if (keepalive > 0)
            ob["persistent_keepalive_interval"] = keepalive;

        string? reserved = q["reserved"];
        if (!string.IsNullOrWhiteSpace(reserved))
        {
            var nums = reserved.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => int.TryParse(s, out int v) ? (int?)v : null)
                .Where(v => v.HasValue)
                .Select(v => v!.Value)
                .ToArray();
            if (nums.Length == 3)
                ob["reserved"] = new JArray(nums);
        }

        return new VpnProfile { id = name, name = name, protocol = "wireguard", uri = raw, outbound = ob };
    }

    static VpnProfile ParseSocks(string raw)
    {
        var u = new Uri(raw);
        string name = DecodeFragment(u.Fragment) ?? $"socks-{u.Host}";
        var ob = new JObject
        {
            ["type"] = "socks",
            ["server"] = u.Host,
            ["server_port"] = u.Port > 0 ? u.Port : 1080,
            ["version"] = raw.StartsWith("socks4://", StringComparison.OrdinalIgnoreCase) ? "4a" : "5"
        };

        ApplyBasicUserInfo(ob, u.UserInfo);
        return new VpnProfile { id = name, name = name, protocol = "socks", uri = raw, outbound = ob };
    }

    static VpnProfile ParseHttpProxy(string raw)
    {
        var u = new Uri(raw);
        string name = DecodeFragment(u.Fragment) ?? $"http-{u.Host}";
        bool isHttps = u.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);

        var ob = new JObject
        {
            ["type"] = "http",
            ["server"] = u.Host,
            ["server_port"] = u.Port > 0 ? u.Port : (isHttps ? 443 : 8080)
        };

        ApplyBasicUserInfo(ob, u.UserInfo);
        if (isHttps)
            ob["tls"] = new JObject { ["enabled"] = true, ["server_name"] = u.Host };

        return new VpnProfile { id = name, name = name, protocol = "http", uri = raw, outbound = ob };
    }

    static void ApplyBasicUserInfo(JObject ob, string userInfo)
    {
        if (string.IsNullOrEmpty(userInfo))
            return;

        string[] parts = userInfo.Split(':', 2);
        ob["username"] = Uri.UnescapeDataString(parts[0]);
        if (parts.Length > 1)
            ob["password"] = Uri.UnescapeDataString(parts[1]);
    }

    static void ApplyTlsAndReality(JObject ob, NameValueCollection q, string host, bool defaultTls)
    {
        string security = (q["security"] ?? (defaultTls ? "tls" : "none")).Trim().ToLowerInvariant();
        if (security is not ("tls" or "reality"))
            return;

        var tls = new JObject
        {
            ["enabled"] = true,
            ["server_name"] = FirstNonEmpty(q["sni"], q["host"], host)
        };

        if (IsTruthy(q["allowInsecure"]) || IsTruthy(q["insecure"]))
            tls["insecure"] = true;

        string? alpn = q["alpn"];
        if (!string.IsNullOrWhiteSpace(alpn))
            tls["alpn"] = new JArray(alpn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        string? fp = FirstNonEmpty(q["fp"], security == "reality" ? "chrome" : null);
        if (!string.IsNullOrWhiteSpace(fp))
            tls["utls"] = new JObject { ["enabled"] = true, ["fingerprint"] = fp };

        if (security == "reality")
        {
            var reality = new JObject
            {
                ["enabled"] = true,
                ["public_key"] = q["pbk"] ?? ""
            };
            if (!string.IsNullOrWhiteSpace(q["sid"]))
                reality["short_id"] = q["sid"];
            tls["reality"] = reality;
        }

        ob["tls"] = tls;
    }

    static void ApplyTransport(JObject ob, NameValueCollection q, string defaultHost)
    {
        string type = (q["type"] ?? "tcp").Trim().ToLowerInvariant();
        if (type == "ws")
        {
            var tr = new JObject
            {
                ["type"] = "ws",
                ["path"] = FirstNonEmpty(q["path"], "/")
            };
            string? host = FirstNonEmpty(q["host"], defaultHost);
            if (!string.IsNullOrWhiteSpace(host))
                tr["headers"] = new JObject { ["Host"] = host };
            ob["transport"] = tr;
        }
        else if (type == "grpc")
        {
            ob["transport"] = new JObject
            {
                ["type"] = "grpc",
                ["service_name"] = FirstNonEmpty(q["serviceName"], q["path"], "")
            };
        }
        else if (type == "httpupgrade")
        {
            var tr = new JObject
            {
                ["type"] = "httpupgrade",
                ["path"] = FirstNonEmpty(q["path"], "/")
            };
            if (!string.IsNullOrWhiteSpace(q["host"]))
                tr["host"] = q["host"];
            ob["transport"] = tr;
        }
        else if (type is "http" or "h2")
        {
            var tr = new JObject
            {
                ["type"] = "http",
                ["path"] = FirstNonEmpty(q["path"], "/")
            };
            if (!string.IsNullOrWhiteSpace(q["host"]))
                tr["host"] = new JArray(q["host"]!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            ob["transport"] = tr;
        }
    }

    static (string host, int port) SplitHostPort(string input, int defaultPort)
    {
        if (input.StartsWith('['))
        {
            int endBracket = input.IndexOf(']');
            string h = input[1..endBracket];
            string rest = input[(endBracket + 1)..];
            int p = rest.StartsWith(':') && int.TryParse(rest[1..], out int parsed) ? parsed : defaultPort;
            return (h, p);
        }

        int colon = input.LastIndexOf(':');
        if (colon > 0 && int.TryParse(input[(colon + 1)..], out int port))
            return (input[..colon], port);

        return (input, defaultPort);
    }

    static string? DecodeFragment(string fragment)
    {
        if (string.IsNullOrWhiteSpace(fragment))
            return null;

        string clean = fragment.TrimStart('#');
        return string.IsNullOrWhiteSpace(clean) ? null : Uri.UnescapeDataString(clean).Trim();
    }

    static string? TryDecodeSubscriptionBase64(string text)
    {
        if (text.Contains("://", StringComparison.Ordinal))
            return null;

        try
        {
            string decoded = DecodeBase64Flexible(text);
            if (decoded.Contains("://", StringComparison.Ordinal))
                return decoded;
        }
        catch { }

        return null;
    }

    static string DecodeBase64Flexible(string input)
    {
        string s = input.Trim().Replace('-', '+').Replace('_', '/').Replace("\r", "").Replace("\n", "");
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        return Encoding.UTF8.GetString(Convert.FromBase64String(s));
    }

    static bool IsTruthy(string? v)
        => string.Equals(v, "1", StringComparison.Ordinal) || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);

    static string? FirstNonEmpty(params string?[] vals)
        => vals.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}
