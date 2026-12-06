using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace OidcAuth.Services
{
    internal static class LinkStore
    {
        const int LifetimeMinutes = 10;

        sealed class LinkEntry
        {
            public DateTimeOffset Expires { get; set; }
            public string? DeviceUid { get; set; }
            public string? BoundUid { get; set; }
        }

        static readonly object _sync = new();
        static readonly Dictionary<string, LinkEntry> _codes = new();

        const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

        public static string Create(string? deviceUid = null)
        {
            Span<byte> bytes = stackalloc byte[6];
            var chars = new char[6];

            string code;
            lock (_sync)
            {
                Sweep();
                do
                {
                    RandomNumberGenerator.Fill(bytes);
                    for (int i = 0; i < bytes.Length; i++)
                        chars[i] = Alphabet[bytes[i] % Alphabet.Length];
                    code = new string(chars);
                }
                while (_codes.ContainsKey(code));

                _codes.Add(code, new LinkEntry
                {
                    Expires = DateTimeOffset.UtcNow.AddMinutes(LifetimeMinutes),
                    DeviceUid = string.IsNullOrWhiteSpace(deviceUid) ? null : deviceUid.Trim()
                });
            }
            return code;
        }

        public static bool Exists(string code)
        {
            lock (_sync)
                return !string.IsNullOrEmpty(code) && _codes.TryGetValue(code, out var entry) &&
                       entry.Expires > DateTimeOffset.UtcNow && entry.BoundUid == null;
        }

        public static string? GetDeviceUid(string? code)
        {
            if (string.IsNullOrEmpty(code))
                return null;

            lock (_sync)
            {
                if (_codes.TryGetValue(code, out var entry) && entry.Expires > DateTimeOffset.UtcNow)
                    return entry.DeviceUid;
                return null;
            }
        }

        public static bool Bind(string code, string uid)
        {
            lock (_sync)
            {
                if (!Exists(code) || string.IsNullOrEmpty(uid))
                    return false;

                _codes[code].BoundUid = uid;
                return true;
            }
        }

        public static string? Take(string code)
        {
            lock (_sync)
            {
                if (string.IsNullOrEmpty(code) || !_codes.TryGetValue(code, out var entry))
                    return null;

                if (entry.Expires <= DateTimeOffset.UtcNow)
                {
                    _codes.Remove(code);
                    return null;
                }

                if (entry.BoundUid != null)
                    _codes.Remove(code);
                return entry.BoundUid;
            }
        }

        static void Sweep()
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var expired = new List<string>();
            foreach (var kv in _codes)
                if (kv.Value.Expires <= now)
                    expired.Add(kv.Key);
            foreach (string code in expired)
                _codes.Remove(code);
        }
    }
}
