#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Microsoft.Extensions.Logging;
using QRAuth.Models;

namespace QRAuth.Services
{
    /// <summary>Access to the shared users.json. Reads are used for the QR-confirm lookup and
    /// the admin /users listing; AddUser/RevokeByToken back the grant/revoke bot flows. Anything
    /// else about a record (editing group/expiry by hand) is still done by hand.</summary>
    public class UsersRepository
    {
        static readonly object _writeLock = new();

        // default JSON encoder escapes Cyrillic (and most non-ASCII) as \uXXXX — unreadable
        // when someone opens users.json by hand to check a comment
        static readonly JsonSerializerOptions _writeOptions = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.Cyrillic)
        };

        readonly string _path;
        readonly ILogger<UsersRepository> _logger;

        public UsersRepository(string path, ILogger<UsersRepository> logger)
        {
            _path = path;
            _logger = logger;
        }

        public List<LampacUser> ReadAll()
        {
            // shares _writeLock with Add/RevokeByToken/UnbanByToken so a read never lands
            // mid File.WriteAllText and sees a truncated file (Monitor is reentrant, so a
            // write's own ReadAll-then-mutate-then-write nests fine on the same thread)
            lock (_writeLock)
            {
                try
                {
                    if (!File.Exists(_path)) return new();
                    var json = File.ReadAllText(_path);
                    return JsonSerializer.Deserialize<List<LampacUser>>(json) ?? new();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[QRAuthBot] ReadUsers error");
                    return new();
                }
            }
        }

        public LampacUser? GetByTgId(long tgId) =>
            ReadAll().FirstOrDefault(u => ResolveTgId(u) == tgId);

        public LampacUser? GetByToken(string token) =>
            ReadAll().FirstOrDefault(u => u.Id == token);

        // Lampac core's Accsdb middleware still gates access on `expires` (see
        // lampac/Core/Middlewares/Accsdb.cs) — it's not a field we can drop from the record.
        // We just stop offering any control over it: every grant gets this fixed far-future
        // value, so the only thing that can ever end access is Ban (RevokeByToken).
        static readonly string NoExpiry = DateTime.UtcNow.AddYears(100).ToString("O");

        /// <summary>Comment shown to admins and used as the durable Telegram identity:
        /// current Telegram username plus the immutable Telegram ID, because usernames can
        /// change and external users.json writers (AdminPanel) preserve comment but not
        /// the QRAuth-specific tg_id field. Falls back to the ID when no username is available.</summary>
        public static string FormatComment(string? username, long tgId)
        {
            string name = (username ?? "").Trim().TrimStart('@');
            return name.Length > 0 ? $"@{name} / {tgId}" : tgId.ToString();
        }

        /// <summary>Parses the Telegram id from a comment written by FormatComment:
        /// "@username / 123" or "123". Returns 0 if the comment has no Telegram id.</summary>
        public static long ParseTgIdFromComment(string? comment)
        {
            if (string.IsNullOrWhiteSpace(comment))
                return 0;

            string s = comment.Trim();
            int slash = s.LastIndexOf('/');
            if (slash >= 0)
                s = s[(slash + 1)..].Trim();

            return long.TryParse(s, out long id) && id > 0 ? id : 0;
        }

        /// <summary>Resolves the record's Telegram id from comment first, falling back to
        /// the legacy tg_id JSON field for rows whose comment has not been refreshed yet.</summary>
        public static long ResolveTgId(LampacUser user)
        {
            long fromComment = ParseTgIdFromComment(user.Comment);
            return fromComment > 0 ? fromComment : (user.TgId ?? 0);
        }

        /// <summary>Writes users.json without legacy tg_id fields. Rows that only had the old
        /// tg_id field get it folded into comment first so no Telegram identity is lost.</summary>
        void WriteAllUnlocked(List<LampacUser> users)
        {
            foreach (var user in users)
            {
                long tgId = ResolveTgId(user);
                if (tgId > 0 && ParseTgIdFromComment(user.Comment) == 0)
                {
                    string existing = (user.Comment ?? "").Trim();
                    user.Comment = existing.Length > 0 ? $"{existing} / {tgId}" : tgId.ToString();
                }
                user.TgId = null;
            }

            File.WriteAllText(_path, JsonSerializer.Serialize(users, _writeOptions));
        }

        /// <summary>Refreshes the comment for Telegram-owned records when the user's
        /// username changed. Writes only if something actually changed.</summary>
        public bool UpdateComment(long tgId, string? username)
        {
            if (tgId <= 0)
                return false;

            string comment = FormatComment(username, tgId);
            lock (_writeLock)
            {
                var users = ReadAll();
                bool changed = false;
                foreach (var user in users)
                {
                    if (ResolveTgId(user) != tgId)
                        continue;

                    bool changedRow = false;
                    if (!string.Equals(user.Comment, comment, StringComparison.Ordinal))
                    {
                        user.Comment = comment;
                        changedRow = true;
                    }
                    // Force a rewrite when a legacy tg_id field is still present so WriteAllUnlocked drops it.
                    if (user.TgId.HasValue)
                    {
                        user.TgId = null;
                        changedRow = true;
                    }
                    changed |= changedRow;
                }

                if (!changed)
                    return false;

                WriteAllUnlocked(users);
                return true;
            }
        }

        /// <summary>Grants a fresh token to a Telegram id, replacing any existing record for
        /// that id. Returns the generated token (the password the user logs in with).</summary>
        public string AddUser(long tgId, string? username)
        {
            lock (_writeLock)
            {
                var users = ReadAll();
                users.RemoveAll(u => ResolveTgId(u) == tgId);

                var token = GenerateToken();
                users.Add(new LampacUser
                {
                    Id = token,
                    Group = 1,
                    Expires = NoExpiry,
                    Comment = FormatComment(username, tgId)
                });

                WriteAllUnlocked(users);
                return token;
            }
        }

        /// <summary>Blocks access by setting ban=true on the record with this exact token (the
        /// "id" field — i.e. the login password), not by deleting the row. Deleting doesn't
        /// work: Lampac's own 1s users.json poller (Program.cs:UpdateUsersDb) only ever upserts
        /// into its in-memory user cache, it never prunes an entry whose row disappeared — so a
        /// removed user stays cached as authorized, still logged in, until the process restarts.
        /// Flipping ban=true on the EXISTING row is what actually mutates that same cached
        /// object in place, which the Accsdb middleware then denies on the very next request.
        /// Keyed by token, not tg_id: hand-added accounts (family members with no Telegram of
        /// their own) can all share tg_id=0, so tg_id alone can't pick out a single record.
        /// Returns false if there was nothing to block.</summary>
        public bool RevokeByToken(string token)
        {
            lock (_writeLock)
            {
                var users = ReadAll();
                var user = users.FirstOrDefault(u => u.Id == token);
                if (user == null)
                    return false;

                user.Ban = true;
                user.BanMsg = "Доступ заблокирован администратором";

                WriteAllUnlocked(users);
                return true;
            }
        }

        /// <summary>Reverses RevokeByToken — clears ban so the same cached-mutation path
        /// restores access on Lampac's next ~1s poll. Returns false if there was nothing to
        /// unblock.</summary>
        public bool UnbanByToken(string token)
        {
            lock (_writeLock)
            {
                var users = ReadAll();
                var user = users.FirstOrDefault(u => u.Id == token);
                if (user == null)
                    return false;

                user.Ban = false;
                user.BanMsg = "";

                WriteAllUnlocked(users);
                return true;
            }
        }

        static string GenerateToken()
        {
            Span<byte> bytes = stackalloc byte[9];
            RandomNumberGenerator.Fill(bytes);
            return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }
    }
}
