using Newtonsoft.Json;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace OidcAuth.Services;

internal sealed class AdminSession
{
    public string sub { get; set; } = "";
    public string? email { get; set; }
    public string? name { get; set; }
    public string jti { get; set; } = "";
    public long iat { get; set; }
    public long exp { get; set; }
}

internal static class AdminSessionService
{
    static readonly object _keyLock = new();
    static byte[]? _signingKey;
    static readonly ConcurrentDictionary<string, long> _revoked = new(StringComparer.Ordinal);
    static DateTimeOffset _nextSweep = DateTimeOffset.MinValue;

    static string KeyPath => Path.GetFullPath(Path.Combine("data", "oidc", "admin-session.key"));

    static byte[] GetSigningKey()
    {
        var existing = _signingKey;
        if (existing != null)
            return existing;

        lock (_keyLock)
        {
            if (_signingKey != null)
                return _signingKey;

            try
            {
                if (File.Exists(KeyPath))
                {
                    byte[] loaded = Convert.FromBase64String(File.ReadAllText(KeyPath, Encoding.UTF8).Trim());
                    if (loaded.Length >= 32)
                    {
                        _signingKey = loaded;
                        return _signingKey;
                    }
                }
            }
            catch { }

            byte[] fresh = RandomNumberGenerator.GetBytes(32);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(KeyPath)!);
                File.WriteAllText(KeyPath, Convert.ToBase64String(fresh), new UTF8Encoding(false));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(KeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch { }

            _signingKey = fresh;
            return _signingKey;
        }
    }

    internal static void ResetForTests(byte[]? customKey = null)
    {
        lock (_keyLock)
            _signingKey = customKey;
        _revoked.Clear();
    }

    public static string CreateToken(string sub, string? email, string? name, int sessionHours)
    {
        int hours = Math.Clamp(sessionHours <= 0 ? 24 : sessionHours, 1, 24 * 180);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var session = new AdminSession
        {
            sub = sub,
            email = email,
            name = name,
            jti = OidcFlowService.RandomBase64Url(16),
            iat = now,
            exp = now + (long)hours * 3600
        };

        byte[] payloadBytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(session));
        string payloadB64 = OidcFlowService.Base64UrlEncode(payloadBytes);
        byte[] sig = HMACSHA256.HashData(GetSigningKey(), Encoding.ASCII.GetBytes(payloadB64));
        return payloadB64 + "." + OidcFlowService.Base64UrlEncode(sig);
    }

    public static bool TryValidate(string? token, out AdminSession? session)
    {
        session = null;
        if (string.IsNullOrWhiteSpace(token))
            return false;

        int dot = token.IndexOf('.');
        if (dot <= 0 || dot >= token.Length - 1 || token.IndexOf('.', dot + 1) >= 0)
            return false;

        string payloadB64 = token[..dot];
        string sigB64 = token[(dot + 1)..];

        byte[] providedSig;
        try
        {
            providedSig = Base64UrlDecodeBytes(sigB64);
        }
        catch
        {
            return false;
        }

        byte[] expectedSig = HMACSHA256.HashData(GetSigningKey(), Encoding.ASCII.GetBytes(payloadB64));
        if (providedSig.Length != expectedSig.Length || !CryptographicOperations.FixedTimeEquals(providedSig, expectedSig))
            return false;

        try
        {
            string json = OidcFlowService.Base64UrlDecodeToString(payloadB64);
            var parsed = JsonConvert.DeserializeObject<AdminSession>(json);
            if (parsed == null || string.IsNullOrWhiteSpace(parsed.sub) || string.IsNullOrWhiteSpace(parsed.jti))
                return false;

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (parsed.exp <= now)
                return false;

            if (_revoked.ContainsKey(parsed.jti))
                return false;

            session = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void Revoke(string? token)
    {
        if (TryValidate(token, out var session) && session != null)
        {
            SweepRevoked();
            _revoked[session.jti] = session.exp;
        }
    }

    static void SweepRevoked()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_nextSweep > now)
            return;

        _nextSweep = now.AddMinutes(5);
        long nowUnix = now.ToUnixTimeSeconds();
        foreach (var kv in _revoked)
        {
            if (kv.Value <= nowUnix)
                _revoked.TryRemove(kv.Key, out _);
        }
    }

    static byte[] Base64UrlDecodeBytes(string input)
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
}
