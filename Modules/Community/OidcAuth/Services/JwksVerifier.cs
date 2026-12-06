using Newtonsoft.Json.Linq;
using Shared.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OidcAuth.Services
{
    internal static class JwksVerifier
    {
        static readonly SemaphoreSlim _lock = new(1, 1);

        static string? _cachedUri;
        static JArray? _cachedKeys;
        static DateTimeOffset _cacheExpires;
        static DateTimeOffset _lastForceRefresh;

        public static void ClearCache()
        {
            _cachedUri = null;
            _cachedKeys = null;
            _cacheExpires = DateTimeOffset.MinValue;
            _lastForceRefresh = DateTimeOffset.MinValue;
        }

        public static async Task VerifyAsync(string jwt, DiscoveryDocument doc)
        {
            if (string.IsNullOrWhiteSpace(doc.jwks_uri))
                throw new InvalidOperationException("discovery document has no jwks_uri");

            (string alg, string? kid, byte[] signingInput, byte[] signature) = ParseJwt(jwt);

            JArray keys = await GetKeysAsync(doc.jwks_uri, forceRefresh: false).ConfigureAwait(false);
            if (VerifyAgainstKeys(keys, alg, kid, signingInput, signature))
                return;

            if (_lastForceRefresh.AddSeconds(30) < DateTimeOffset.UtcNow)
            {
                keys = await GetKeysAsync(doc.jwks_uri, forceRefresh: true).ConfigureAwait(false);
                if (VerifyAgainstKeys(keys, alg, kid, signingInput, signature))
                    return;
            }

            throw new InvalidOperationException("id_token signature verification failed");
        }

        internal static bool VerifyWithJwksJson(string jwt, string jwksJson)
        {
            (string alg, string? kid, byte[] signingInput, byte[] signature) = ParseJwt(jwt);
            JObject doc = JObject.Parse(jwksJson);
            if (doc["keys"] is not JArray keys || keys.Count == 0)
                return false;

            return VerifyAgainstKeys(keys, alg, kid, signingInput, signature);
        }

        static (string alg, string? kid, byte[] signingInput, byte[] signature) ParseJwt(string jwt)
        {
            string[] parts = jwt.Split('.');
            if (parts.Length != 3 || string.IsNullOrEmpty(parts[0]) || string.IsNullOrEmpty(parts[1]) || string.IsNullOrEmpty(parts[2]))
                throw new InvalidOperationException("malformed jwt");

            JObject header = JObject.Parse(OidcFlowService.Base64UrlDecodeToString(parts[0]));
            string alg = header.Value<string>("alg") ?? "";
            string? kid = header.Value<string>("kid");

            if (alg is not ("RS256" or "RS384" or "RS512" or "PS256" or "PS384" or "PS512" or "ES256" or "ES384" or "ES512"))
                throw new InvalidOperationException($"unsupported jwt alg: {alg}");

            byte[] signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
            byte[] signature = OidcFlowService.Base64UrlDecodeToBytes(parts[2]);

            return (alg, kid, signingInput, signature);
        }

        static async Task<JArray> GetKeysAsync(string jwksUri, bool forceRefresh)
        {
            if (!forceRefresh &&
                _cachedKeys != null &&
                string.Equals(_cachedUri, jwksUri, StringComparison.Ordinal) &&
                _cacheExpires > DateTimeOffset.UtcNow)
                return _cachedKeys;

            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!forceRefresh &&
                    _cachedKeys != null &&
                    string.Equals(_cachedUri, jwksUri, StringComparison.Ordinal) &&
                    _cacheExpires > DateTimeOffset.UtcNow)
                    return _cachedKeys;

                if (forceRefresh)
                    _lastForceRefresh = DateTimeOffset.UtcNow;

                string json = await Http.Get(jwksUri, timeoutSeconds: 10).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(json))
                    throw new InvalidOperationException("jwks endpoint returned empty response");

                JObject parsed = JObject.Parse(json);
                if (parsed["keys"] is not JArray keys || keys.Count == 0)
                    throw new InvalidOperationException("jwks document has no keys");

                _cachedUri = jwksUri;
                _cachedKeys = keys;
                _cacheExpires = DateTimeOffset.UtcNow.AddHours(1);
                return keys;
            }
            finally
            {
                _lock.Release();
            }
        }

        static bool VerifyAgainstKeys(JArray keys, string alg, string? kid, byte[] signingInput, byte[] signature)
        {
            IEnumerable<JObject> candidates = keys.OfType<JObject>().Where(k =>
            {
                string? use = k.Value<string>("use");
                if (!string.IsNullOrEmpty(use) && !string.Equals(use, "sig", StringComparison.OrdinalIgnoreCase))
                    return false;

                if (!string.IsNullOrEmpty(kid))
                    return string.Equals(k.Value<string>("kid"), kid, StringComparison.Ordinal);

                return true;
            });

            foreach (JObject jwk in candidates)
            {
                try
                {
                    if (VerifyWithKey(jwk, alg, signingInput, signature))
                        return true;
                }
                catch { }
            }

            return false;
        }

        static bool VerifyWithKey(JObject jwk, string alg, byte[] signingInput, byte[] signature)
        {
            string? kty = jwk.Value<string>("kty");

            if (alg.StartsWith("RS", StringComparison.Ordinal) || alg.StartsWith("PS", StringComparison.Ordinal))
            {
                if (!string.Equals(kty, "RSA", StringComparison.OrdinalIgnoreCase))
                    return false;

                string? n = jwk.Value<string>("n");
                string? e = jwk.Value<string>("e");
                if (string.IsNullOrEmpty(n) || string.IsNullOrEmpty(e))
                    return false;

                var rsaParams = new RSAParameters
                {
                    Modulus = OidcFlowService.Base64UrlDecodeToBytes(n),
                    Exponent = OidcFlowService.Base64UrlDecodeToBytes(e)
                };

                HashAlgorithmName hash = alg[2..] switch
                {
                    "256" => HashAlgorithmName.SHA256,
                    "384" => HashAlgorithmName.SHA384,
                    "512" => HashAlgorithmName.SHA512,
                    _ => throw new InvalidOperationException("unsupported rsa alg")
                };

                RSASignaturePadding padding = alg.StartsWith("PS", StringComparison.Ordinal)
                    ? RSASignaturePadding.Pss
                    : RSASignaturePadding.Pkcs1;

                using var rsa = RSA.Create();
                rsa.ImportParameters(rsaParams);
                return rsa.VerifyData(signingInput, signature, hash, padding);
            }

            if (alg.StartsWith("ES", StringComparison.Ordinal))
            {
                if (!string.Equals(kty, "EC", StringComparison.OrdinalIgnoreCase))
                    return false;

                string? crv = jwk.Value<string>("crv");
                string? x = jwk.Value<string>("x");
                string? y = jwk.Value<string>("y");
                if (string.IsNullOrEmpty(crv) || string.IsNullOrEmpty(x) || string.IsNullOrEmpty(y))
                    return false;

                (ECCurve curve, HashAlgorithmName hash) = (alg, crv) switch
                {
                    ("ES256", "P-256") => (ECCurve.NamedCurves.nistP256, HashAlgorithmName.SHA256),
                    ("ES384", "P-384") => (ECCurve.NamedCurves.nistP384, HashAlgorithmName.SHA384),
                    ("ES512", "P-521") => (ECCurve.NamedCurves.nistP521, HashAlgorithmName.SHA512),
                    _ => throw new InvalidOperationException("curve/alg mismatch")
                };

                var ecParams = new ECParameters
                {
                    Curve = curve,
                    Q = new ECPoint
                    {
                        X = OidcFlowService.Base64UrlDecodeToBytes(x),
                        Y = OidcFlowService.Base64UrlDecodeToBytes(y)
                    }
                };

                using var ecdsa = ECDsa.Create();
                ecdsa.ImportParameters(ecParams);
                return ecdsa.VerifyData(signingInput, signature, hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }

            return false;
        }
    }
}
