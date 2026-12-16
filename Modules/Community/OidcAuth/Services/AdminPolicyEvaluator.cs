using Newtonsoft.Json.Linq;
using OidcAuth.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace OidcAuth.Services;

internal sealed record AdminAccessResult(bool Allowed, string Reason);

internal static class AdminPolicyEvaluator
{
    public static bool HasAnyRule(OidcAdminConf? admin)
    {
        if (admin == null)
            return false;

        return HasNonEmpty(admin.allowedGroups)
            || HasNonEmpty(admin.allowedEmails)
            || HasNonEmpty(admin.allowedSubjects)
            || HasNonEmpty(admin.allowedDomains);
    }

    public static string ResolveAdminScopes(OidcAuthConf conf)
    {
        if (!string.IsNullOrWhiteSpace(conf.admin?.scopes))
            return conf.admin.scopes.Trim();

        string baseScopes = string.IsNullOrWhiteSpace(conf.scopes) ? "openid profile email" : conf.scopes.Trim();
        if (HasNonEmpty(conf.admin?.allowedGroups))
        {
            var tokens = baseScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            string claim = (conf.admin?.groupsClaim ?? "groups").Trim();
            if (claim.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Any(c => string.Equals(c, "groups", StringComparison.OrdinalIgnoreCase))
                && !tokens.Any(t => string.Equals(t, "groups", StringComparison.OrdinalIgnoreCase)))
            {
                tokens.Add("groups");
                return string.Join(' ', tokens);
            }
        }

        return baseScopes;
    }

    public static AdminAccessResult Evaluate(OidcAdminConf? admin, JObject? userinfo, JObject? idTokenPayload)
    {
        if (admin == null || !admin.enable)
            return new AdminAccessResult(false, "admin OIDC disabled");

        if (!HasAnyRule(admin))
            return new AdminAccessResult(false, "no admin allowlist configured");

        string? sub = FirstString(userinfo, idTokenPayload, "sub");
        if (!string.IsNullOrWhiteSpace(sub) && HasNonEmpty(admin.allowedSubjects))
        {
            if (admin.allowedSubjects.Any(s => !string.IsNullOrWhiteSpace(s) &&
                string.Equals(s.Trim(), sub, StringComparison.Ordinal)))
                return new AdminAccessResult(true, "matched allowedSubjects");
        }

        if (HasNonEmpty(admin.allowedGroups))
        {
            var userGroups = ExtractGroups(admin.groupsClaim, userinfo, idTokenPayload);
            foreach (string allowed in admin.allowedGroups)
            {
                if (string.IsNullOrWhiteSpace(allowed))
                    continue;
                if (userGroups.Contains(allowed.Trim()))
                    return new AdminAccessResult(true, $"matched allowedGroups ({allowed.Trim()})");
            }
        }

        string? email = FirstString(userinfo, idTokenPayload, "email");
        bool emailVerified = IsEmailVerified(userinfo, idTokenPayload);
        bool emailUsable = !string.IsNullOrWhiteSpace(email) && (!admin.requireVerifiedEmail || emailVerified);

        if (emailUsable)
        {
            if (HasNonEmpty(admin.allowedEmails))
            {
                if (admin.allowedEmails.Any(e => !string.IsNullOrWhiteSpace(e) &&
                    string.Equals(e.Trim(), email, StringComparison.OrdinalIgnoreCase)))
                    return new AdminAccessResult(true, "matched allowedEmails");
            }

            if (HasNonEmpty(admin.allowedDomains))
            {
                string? emailDomain = ExtractEmailDomain(email!);
                if (!string.IsNullOrEmpty(emailDomain))
                {
                    foreach (string rawDom in admin.allowedDomains)
                    {
                        string dom = (rawDom ?? "").Trim().TrimStart('@').ToLowerInvariant();
                        if (!string.IsNullOrEmpty(dom) && string.Equals(emailDomain, dom, StringComparison.OrdinalIgnoreCase))
                            return new AdminAccessResult(true, $"matched allowedDomains ({dom})");
                    }
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(email) && admin.requireVerifiedEmail && !emailVerified &&
                 (HasNonEmpty(admin.allowedEmails) || HasNonEmpty(admin.allowedDomains)))
        {
            return new AdminAccessResult(false, "email is not verified");
        }

        return new AdminAccessResult(false, "claims did not match any admin rule");
    }

    internal static HashSet<string> ExtractGroups(string? groupsClaimSpec, params JObject?[] sources)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string spec = string.IsNullOrWhiteSpace(groupsClaimSpec) ? "groups" : groupsClaimSpec;

        foreach (string rawPath in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var src in sources)
            {
                if (src == null)
                    continue;

                JToken? tok = ResolvePath(src, rawPath);
                CollectStrings(tok, result);
            }
        }

        return result;
    }

    static JToken? ResolvePath(JObject root, string path)
    {
        JToken? current = root;
        foreach (string seg in path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (current is JObject obj)
                current = obj.GetValue(seg, StringComparison.OrdinalIgnoreCase);
            else
                return null;
        }
        return current;
    }

    static void CollectStrings(JToken? token, HashSet<string> target)
    {
        if (token == null)
            return;

        if (token.Type == JTokenType.String)
        {
            string s = token.Value<string>() ?? "";
            foreach (string part in s.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                target.Add(part);
        }
        else if (token is JArray arr)
        {
            foreach (var item in arr)
            {
                if (item.Type == JTokenType.String)
                {
                    string v = (item.Value<string>() ?? "").Trim();
                    if (!string.IsNullOrEmpty(v))
                        target.Add(v);
                }
            }
        }
    }

    static bool IsEmailVerified(params JObject?[] sources)
    {
        foreach (var src in sources)
        {
            if (src == null)
                continue;
            var tok = src.GetValue("email_verified", StringComparison.OrdinalIgnoreCase);
            if (tok == null)
                continue;
            if (tok.Type == JTokenType.Boolean)
                return tok.Value<bool>();
            if (tok.Type == JTokenType.String && bool.TryParse(tok.Value<string>(), out bool parsed))
                return parsed;
        }
        return false;
    }

    static string? FirstString(JObject? a, JObject? b, string key)
    {
        string? va = a?.GetValue(key, StringComparison.OrdinalIgnoreCase)?.Value<string>()?.Trim();
        if (!string.IsNullOrEmpty(va))
            return va;
        string? vb = b?.GetValue(key, StringComparison.OrdinalIgnoreCase)?.Value<string>()?.Trim();
        return string.IsNullOrEmpty(vb) ? null : vb;
    }

    internal static string? ExtractEmailDomain(string email)
    {
        int at = email.LastIndexOf('@');
        if (at <= 0 || at >= email.Length - 1)
            return null;
        string dom = email[(at + 1)..].Trim().ToLowerInvariant();
        if (dom.Contains('@') || dom.Contains(' ') || !dom.Contains('.'))
            return null;
        return dom;
    }

    static bool HasNonEmpty(List<string>? items)
        => items != null && items.Any(x => !string.IsNullOrWhiteSpace(x));
}
