using Newtonsoft.Json;
using OidcAuth.Models;
using Shared;
using Shared.Models.Base;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OidcAuth.Services
{
    internal static class AccsdbUserSync
    {
        const string UsersFileName = "users.json";

        static readonly object FileLock = new();

        static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Ignore
        };

        public static (string uid, bool created) ResolveOrRegister(
            OidcAuthConf conf,
            string sub,
            string? email,
            string? username,
            string? deviceUid = null)
        {
            if (string.IsNullOrWhiteSpace(sub))
                throw new InvalidOperationException("empty sub");

            sub = sub.Trim();
            string? normalizedDeviceUid = NormalizeValidUid(deviceUid);
            var accsdb = CoreInit.conf?.accsdb;

            lock (FileLock)
                lock (accsdb ?? FileLock)
                {
                    List<AccsUser> list = ReadListUnlocked();

                    AccsUser? found = FindBySub(list, sub);
                    if (found != null)
                    {
                        bool dirty = EnsureLinkedParams(found, sub, email, username);
                        if (dirty)
                            WriteListUnlocked(list);

                        SyncInMemoryUnlocked(accsdb, found);
                        return (found.id, false);
                    }

                    if (conf.bindExistingUid && normalizedDeviceUid != null)
                    {
                        AccsUser? existing = FindById(list, normalizedDeviceUid);
                        if (existing != null && !existing.ban && !HasOidcSub(existing))
                        {
                            existing.ids ??= new List<string>();
                            if (!existing.ids.Any(i => string.Equals(i, sub, StringComparison.OrdinalIgnoreCase)))
                                existing.ids.Add(sub);

                            EnsureLinkedParams(existing, sub, email, username);
                            WriteListUnlocked(list);
                            SyncInMemoryUnlocked(accsdb, existing);
                            return (existing.id, false);
                        }

                        if (existing == null && !IsUidTaken(list, normalizedDeviceUid, accsdb))
                        {
                            var createdUser = BuildNewUser(conf, normalizedDeviceUid, sub, email, username);
                            list.Add(createdUser);
                            WriteListUnlocked(list);
                            SyncInMemoryUnlocked(accsdb, createdUser);
                            AppendUnlinkedLog(conf, sub, email, username, createdUser.id);
                            return (createdUser.id, true);
                        }
                    }

                    string uid = UidGenerator.New(candidate => IsUidTaken(list, candidate, accsdb));

                    var newUser = BuildNewUser(conf, uid, sub, email, username);
                    list.Add(newUser);
                    WriteListUnlocked(list);
                    SyncInMemoryUnlocked(accsdb, newUser);
                    AppendUnlinkedLog(conf, sub, email, username, uid);

                    return (uid, true);
                }
        }

        public static string? GetDisplayLabel(AccsUser? user)
        {
            if (user == null)
                return null;

            if (user.@params != null)
            {
                if (user.@params.TryGetValue("oidc_username", out object? uname) && !string.IsNullOrWhiteSpace(uname?.ToString()))
                    return uname.ToString()!.Trim();

                if (user.@params.TryGetValue("oidc_email", out object? email) && !string.IsNullOrWhiteSpace(email?.ToString()))
                    return email.ToString()!.Trim();
            }

            if (!string.IsNullOrWhiteSpace(user.comment))
            {
                string c = user.comment.Trim();
                if (c.StartsWith("oidc:", StringComparison.OrdinalIgnoreCase))
                    c = c.Substring(5).Trim();
                if (!string.IsNullOrEmpty(c))
                    return c;
            }

            return user.id;
        }

        internal static string? NormalizeValidUid(string? uid)
        {
            if (string.IsNullOrWhiteSpace(uid))
                return null;

            string trimmed = uid.Trim().ToLowerInvariant();
            if (trimmed.Length < 6 || trimmed.Length > 64)
                return null;

            foreach (char c in trimmed)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
                if (!ok)
                    return null;
            }

            return trimmed;
        }

        static AccsUser BuildNewUser(OidcAuthConf conf, string uid, string sub, string? email, string? username)
        {
            return new AccsUser
            {
                id = uid,
                ids = new List<string> { sub },
                group = conf.defaultGroup,
                expires = conf.defaultExpiresDays > 0
                    ? DateTime.Now.AddDays(conf.defaultExpiresDays)
                    : DateTime.MaxValue,
                comment = "oidc:" + (FirstNonEmpty(email, username) ?? sub),
                @params = BuildParams(sub, email, username)
            };
        }

        static bool IsUidTaken(List<AccsUser> list, string candidate, Shared.Models.AppConf.AccsConf? accsdb)
        {
            if (list.Any(u => u != null && (
                string.Equals(u.id, candidate, StringComparison.OrdinalIgnoreCase) ||
                (u.ids != null && u.ids.Any(i => string.Equals(i, candidate, StringComparison.OrdinalIgnoreCase))))))
                return true;

            return accsdb?.findUser(candidate) != null;
        }

        static AccsUser? FindById(List<AccsUser> list, string uid)
        {
            foreach (AccsUser u in list)
            {
                if (u != null && string.Equals(u.id, uid, StringComparison.OrdinalIgnoreCase))
                    return u;
            }
            return null;
        }

        static bool HasOidcSub(AccsUser user)
        {
            return user.@params != null &&
                user.@params.TryGetValue("oidc_sub", out object? p) &&
                !string.IsNullOrWhiteSpace(p?.ToString());
        }

        static AccsUser? FindBySub(List<AccsUser> list, string sub)
        {
            foreach (AccsUser u in list)
            {
                if (u == null)
                    continue;

                if (u.ids != null && u.ids.Any(i => string.Equals(i, sub, StringComparison.OrdinalIgnoreCase)))
                    return u;

                if (u.@params != null &&
                    u.@params.TryGetValue("oidc_sub", out object? p) &&
                    string.Equals(p?.ToString(), sub, StringComparison.OrdinalIgnoreCase))
                {
                    return u;
                }
            }

            return null;
        }

        static void SyncInMemoryUnlocked(Shared.Models.AppConf.AccsConf? accsdb, AccsUser row)
        {
            if (accsdb?.users == null || row == null)
                return;

            var cached = accsdb.findUser(row.id);
            if (cached != null)
            {
                cached.id = row.id;
                cached.ids = row.ids ?? new List<string>();
                cached.group = row.group;
                cached.expires = row.expires;
                cached.ban = row.ban;
                cached.comment = row.comment;
                cached.@params = row.@params;
            }
            else
            {
                accsdb.users.Add(row);
            }

            accsdb.RefreshUsers();
        }

        static bool EnsureLinkedParams(AccsUser user, string sub, string? email, string? username)
        {
            user.@params ??= new Dictionary<string, object>();

            bool dirty = false;

            if (!user.@params.ContainsKey("oidc_sub"))
            {
                user.@params["oidc_sub"] = sub;
                dirty = true;
            }

            if (!string.IsNullOrWhiteSpace(email) && !user.@params.ContainsKey("oidc_email"))
            {
                user.@params["oidc_email"] = email.Trim();
                dirty = true;
            }

            if (!string.IsNullOrWhiteSpace(username) && !user.@params.ContainsKey("oidc_username"))
            {
                user.@params["oidc_username"] = username.Trim();
                dirty = true;
            }

            return dirty;
        }

        static Dictionary<string, object> BuildParams(string sub, string? email, string? username)
        {
            var p = new Dictionary<string, object>
            {
                ["oidc_sub"] = sub
            };

            if (!string.IsNullOrWhiteSpace(email))
                p["oidc_email"] = email.Trim();

            if (!string.IsNullOrWhiteSpace(username))
                p["oidc_username"] = username.Trim();

            return p;
        }

        static void AppendUnlinkedLog(OidcAuthConf conf, string sub, string? email, string? username, string uid)
        {
            if (!conf.unlinkedLog)
                return;

            try
            {
                Directory.CreateDirectory("logs/oidc");
                File.AppendAllText(
                    Path.Combine("logs", "oidc", "unlinked.log"),
                    $"{DateTime.Now:dd-MM-yyyy HH:mm:ss}\tsub={sub}\temail={email}\tusername={username}\tuid={uid}\n");
            }
            catch { }
        }

        static string? FirstNonEmpty(params string?[] values)
            => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

        static List<AccsUser> ReadListUnlocked()
        {
            try
            {
                string full = Path.GetFullPath(UsersFileName);
                if (!File.Exists(full))
                    return new List<AccsUser>();

                string txt = File.ReadAllText(full);
                if (string.IsNullOrWhiteSpace(txt))
                    return new List<AccsUser>();

                return JsonConvert.DeserializeObject<List<AccsUser>>(txt) ?? new List<AccsUser>();
            }
            catch
            {
                return new List<AccsUser>();
            }
        }

        static void WriteListUnlocked(List<AccsUser> list)
        {
            string full = Path.GetFullPath(UsersFileName);
            string? dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(full, JsonConvert.SerializeObject(list, JsonSettings));
        }
    }
}
