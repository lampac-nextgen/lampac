using Newtonsoft.Json.Linq;
using Shared.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OidcAuth.Services
{
    internal class DiscoveryDocument
    {
        public string issuer { get; set; } = "";
        public string authorization_endpoint { get; set; } = "";
        public string token_endpoint { get; set; } = "";
        public string userinfo_endpoint { get; set; } = "";
        public string? jwks_uri { get; set; }
        public string? end_session_endpoint { get; set; }
        public List<string> token_endpoint_auth_methods_supported { get; set; } = new();
    }

    internal static class OidcDiscovery
    {
        static readonly SemaphoreSlim _lock = new(1, 1);

        static string? _cachedAuthority;
        static DiscoveryDocument? _cached;
        static DateTimeOffset _cacheExpires;
        static DateTimeOffset _failBackoff;

        public static void ClearCache()
        {
            _cachedAuthority = null;
            _cached = null;
            _cacheExpires = DateTimeOffset.MinValue;
            _failBackoff = DateTimeOffset.MinValue;
        }

        public static async Task<DiscoveryDocument?> GetAsync()
        {
            string? authority = ModInit.conf?.authority?.Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(authority))
                return null;

            if (_cached != null &&
                string.Equals(_cachedAuthority, authority, StringComparison.OrdinalIgnoreCase) &&
                _cacheExpires > DateTimeOffset.Now)
                return _cached;

            if (string.Equals(_cachedAuthority, authority, StringComparison.OrdinalIgnoreCase) &&
                _failBackoff > DateTimeOffset.Now)
                return null;

            await _lock.WaitAsync().ConfigureAwait(false);

            try
            {
                if (_cached != null &&
                    string.Equals(_cachedAuthority, authority, StringComparison.OrdinalIgnoreCase) &&
                    _cacheExpires > DateTimeOffset.Now)
                    return _cached;

                _cachedAuthority = authority;

                string json = await Http.Get($"{authority}/.well-known/openid-configuration", timeoutSeconds: 10).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(json))
                {
                    Fail();
                    return null;
                }

                var j = JObject.Parse(json);

                var methods = j["token_endpoint_auth_methods_supported"] is JArray arr
                    ? arr.Select(t => (string?)t).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList()
                    : new List<string>();

                var doc = new DiscoveryDocument
                {
                    issuer = j.Value<string>("issuer") ?? authority,
                    authorization_endpoint = j.Value<string>("authorization_endpoint") ?? "",
                    token_endpoint = j.Value<string>("token_endpoint") ?? "",
                    userinfo_endpoint = j.Value<string>("userinfo_endpoint") ?? "",
                    jwks_uri = j.Value<string>("jwks_uri"),
                    end_session_endpoint = j.Value<string>("end_session_endpoint"),
                    token_endpoint_auth_methods_supported = methods
                };

                if (string.IsNullOrEmpty(doc.authorization_endpoint) ||
                    string.IsNullOrEmpty(doc.token_endpoint) ||
                    string.IsNullOrEmpty(doc.userinfo_endpoint))
                {
                    Console.WriteLine("OidcAuth: discovery document is incomplete");
                    Fail();
                    return null;
                }

                _cached = doc;
                _cacheExpires = DateTimeOffset.Now.AddHours(1);
                return doc;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"OidcAuth: discovery failed: {ex.Message}");
                Fail();
                return null;
            }
            finally
            {
                _lock.Release();
            }
        }

        static void Fail()
        {
            _failBackoff = DateTimeOffset.Now.AddSeconds(30);
        }
    }
}
