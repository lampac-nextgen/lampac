using Newtonsoft.Json.Linq;
using OidcAuth.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace OidcAuth.Services
{
    internal static class OidcFlowService
    {
        static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

        public static string RandomBase64Url(int bytesCount)
            => Base64UrlEncode(RandomNumberGenerator.GetBytes(bytesCount));

        public static string CodeChallenge(string codeVerifier)
            => Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));

        public static string BuildAuthorizeUrl(DiscoveryDocument doc, OidcAuthConf conf, string redirectUri, string state, string nonce, string codeChallenge, string? scopesOverride = null)
        {
            string scope = !string.IsNullOrWhiteSpace(scopesOverride)
                ? scopesOverride.Trim()
                : (string.IsNullOrWhiteSpace(conf.scopes) ? "openid" : conf.scopes);
            var query = new List<string>
            {
                "response_type=code",
                "client_id=" + Uri.EscapeDataString(conf.clientId),
                "redirect_uri=" + Uri.EscapeDataString(redirectUri),
                "scope=" + Uri.EscapeDataString(scope),
                "state=" + Uri.EscapeDataString(state),
                "nonce=" + Uri.EscapeDataString(nonce),
                "code_challenge=" + Uri.EscapeDataString(codeChallenge),
                "code_challenge_method=S256"
            };

            string sep = doc.authorization_endpoint.Contains('?') ? "&" : "?";
            return doc.authorization_endpoint + sep + string.Join("&", query);
        }

        internal static string ResolveClientAuthMethod(OidcAuthConf conf, DiscoveryDocument doc)
        {
            string configured = (conf.clientAuthMethod ?? "auto").Trim().ToLowerInvariant();
            if (configured is "client_secret_basic" or "client_secret_post" or "none")
                return configured;

            if (string.IsNullOrWhiteSpace(conf.clientSecret))
                return "none";

            var supported = doc.token_endpoint_auth_methods_supported;
            if (supported == null || supported.Count == 0)
                return "client_secret_basic";

            if (supported.Any(m => string.Equals(m, "client_secret_basic", StringComparison.OrdinalIgnoreCase)))
                return "client_secret_basic";

            if (supported.Any(m => string.Equals(m, "client_secret_post", StringComparison.OrdinalIgnoreCase)))
                return "client_secret_post";

            return "client_secret_basic";
        }

        internal static HttpRequestMessage BuildTokenRequest(OidcAuthConf conf, DiscoveryDocument doc, string code, string redirectUri, string codeVerifier)
        {
            string authMethod = ResolveClientAuthMethod(conf, doc);

            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = redirectUri,
                ["code_verifier"] = codeVerifier
            };

            var request = new HttpRequestMessage(HttpMethod.Post, doc.token_endpoint);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (authMethod == "client_secret_basic" && !string.IsNullOrWhiteSpace(conf.clientSecret))
            {
                string raw = $"{Uri.EscapeDataString(conf.clientId)}:{Uri.EscapeDataString(conf.clientSecret)}";
                string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", encoded);
            }
            else if (authMethod == "client_secret_post")
            {
                form["client_id"] = conf.clientId;
                if (!string.IsNullOrWhiteSpace(conf.clientSecret))
                    form["client_secret"] = conf.clientSecret;
            }
            else
            {
                form["client_id"] = conf.clientId;
            }

            request.Content = new FormUrlEncodedContent(form);
            return request;
        }

        public static async Task<(string accessToken, string? idToken)> ExchangeCodeAsync(OidcAuthConf conf, DiscoveryDocument doc, string code, string redirectUri, string codeVerifier)
        {
            using var request = BuildTokenRequest(conf, doc, code, redirectUri, codeVerifier);
            using var response = await _http.SendAsync(request).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"token endpoint returned {(int)response.StatusCode}");

            var json = JObject.Parse(body);

            string? accessToken = json.Value<string>("access_token");
            if (string.IsNullOrEmpty(accessToken))
                throw new InvalidOperationException("token endpoint response has no access_token");

            return (accessToken, json.Value<string>("id_token"));
        }

        public static async Task ValidateIdTokenAsync(string? idToken, OidcAuthConf conf, DiscoveryDocument doc, string nonce)
        {
            if (string.IsNullOrEmpty(idToken))
            {
                if (conf.verifyIdTokenSignature)
                    throw new InvalidOperationException("id_token is required when verifyIdTokenSignature is enabled");
                return;
            }

            if (conf.verifyIdTokenSignature)
                await JwksVerifier.VerifyAsync(idToken, doc).ConfigureAwait(false);

            ValidateIdTokenClaims(idToken, conf, doc, nonce);
        }

        internal static void ValidateIdTokenClaims(string idToken, OidcAuthConf conf, DiscoveryDocument? doc, string nonce)
        {
            JObject payload;
            try
            {
                payload = JwtPayload(idToken);
            }
            catch
            {
                throw new InvalidOperationException("malformed id_token");
            }

            string? iss = payload.Value<string>("iss")?.Trim().TrimEnd('/');
            string expectedAuthority = conf.authority.Trim().TrimEnd('/');
            string? expectedIssuer = doc?.issuer?.Trim().TrimEnd('/');

            bool issOk = string.Equals(iss, expectedAuthority, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(expectedIssuer) && string.Equals(iss, expectedIssuer, StringComparison.OrdinalIgnoreCase));

            if (!issOk)
                throw new InvalidOperationException("id_token iss mismatch");

            var aud = payload["aud"];
            bool audOk = aud?.Type switch
            {
                JTokenType.Array => aud.Any(t => string.Equals((string?)t, conf.clientId, StringComparison.Ordinal)),
                JTokenType.String => string.Equals((string?)aud, conf.clientId, StringComparison.Ordinal),
                _ => false
            };
            if (!audOk)
                throw new InvalidOperationException("id_token aud mismatch");

            long? exp = payload.Value<long?>("exp");
            if (exp.HasValue && DateTimeOffset.FromUnixTimeSeconds(exp.Value) < DateTimeOffset.UtcNow)
                throw new InvalidOperationException("id_token expired");

            if (!string.IsNullOrEmpty(nonce))
            {
                string? tokenNonce = payload.Value<string>("nonce");
                if (!string.Equals(tokenNonce, nonce, StringComparison.Ordinal))
                    throw new InvalidOperationException("id_token nonce mismatch");
            }
        }

        public static async Task<JObject> GetUserinfoAsync(DiscoveryDocument doc, string accessToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, doc.userinfo_endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var response = await _http.SendAsync(request).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"userinfo endpoint returned {(int)response.StatusCode}");

            return JObject.Parse(body);
        }

        public static JObject JwtPayload(string jwt)
        {
            string[] parts = jwt.Split('.');
            if (parts.Length < 2)
                throw new InvalidOperationException("malformed jwt");

            return JObject.Parse(Base64UrlDecodeToString(parts[1]));
        }

        public static byte[] Base64UrlDecodeToBytes(string input)
        {
            string s = input.Replace('-', '+').Replace('_', '/');
            switch (s.Length % 4)
            {
                case 2: s += "=="; break;
                case 3: s += "="; break;
                case 1: s += "==="; break;
            }

            return Convert.FromBase64String(s);
        }

        public static string Base64UrlDecodeToString(string input)
            => Encoding.UTF8.GetString(Base64UrlDecodeToBytes(input));

        public static string Base64UrlEncode(byte[] data)
            => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
