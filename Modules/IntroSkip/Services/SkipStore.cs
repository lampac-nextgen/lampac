using IntroSkip.Models;
using Newtonsoft.Json;
using Shared.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace IntroSkip.Services;

public static class SkipStore
{
    static readonly object FileLock = new();
    static readonly ConcurrentDictionary<string, EpisodeSkipRecord> Records = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, EpisodeSourceRef> EpisodeRefs = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, ConcurrentDictionary<int, EpisodeSourceRef>> SeasonMap = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, string> UrlToEpisodeKey = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, string> UrlToMediaId = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, string> UrlToClientUid = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, string> IpToClientUid = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, int> MalIdCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, (string? tmdbId, string? imdbId)> TitleMetaCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, ClientPref> ClientPrefs = new(StringComparer.OrdinalIgnoreCase);

    static string? _recordsFile;
    static string? _overridesFile;
    static string? _clientPrefsFile;

    public static void Initialize(IntroSkipConf conf)
    {
        string dir = string.IsNullOrWhiteSpace(conf.dataDir) ? "data/introskip" : conf.dataDir;
        Directory.CreateDirectory(dir);
        _recordsFile = Path.Combine(dir, "records.json");
        _overridesFile = Path.Combine(dir, "overrides.json");
        _clientPrefsFile = Path.Combine(dir, "client_prefs.json");
        LoadRecords();
        LoadClientPrefs();
    }

    public static void ApplyRuntimeOverrides(IntroSkipConf conf)
    {
        if (string.IsNullOrWhiteSpace(_overridesFile) || !File.Exists(_overridesFile))
            return;

        try
        {
            string raw = File.ReadAllText(_overridesFile);
            if (!string.IsNullOrWhiteSpace(raw))
                JsonConvert.PopulateObject(raw, conf);
        }
        catch { }
    }

    public static void SaveRuntimeOverrides(object patch)
    {
        if (string.IsNullOrWhiteSpace(_overridesFile))
            return;

        lock (FileLock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_overridesFile);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                string tmp = _overridesFile + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(patch, Formatting.Indented));
                File.Move(tmp, _overridesFile, overwrite: true);
            }
            catch { }
        }
    }

    static void LoadRecords()
    {
        if (string.IsNullOrWhiteSpace(_recordsFile) || !File.Exists(_recordsFile))
            return;

        lock (FileLock)
        {
            try
            {
                var list = JsonConvert.DeserializeObject<List<EpisodeSkipRecord>>(File.ReadAllText(_recordsFile));
                if (list == null)
                    return;

                foreach (var rec in list)
                {
                    if (!string.IsNullOrWhiteSpace(rec.key))
                    {
                        Records[rec.key] = rec;
                        RememberTitleMeta(rec.title, rec.tmdbId, rec.imdbId);
                        if (rec.malId > 0 && !string.IsNullOrWhiteSpace(rec.showKey))
                            MalIdCache[rec.showKey] = rec.malId.Value;
                    }
                }
            }
            catch { }
        }
    }

    public static void SaveRecords()
    {
        if (string.IsNullOrWhiteSpace(_recordsFile))
            return;

        lock (FileLock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_recordsFile);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                var snapshot = Records.Values
                    .OrderByDescending(r => r.updatedAtUtc)
                    .Take(5000)
                    .ToList();

                string tmp = _recordsFile + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(snapshot, Formatting.Indented));
                File.Move(tmp, _recordsFile, overwrite: true);
            }
            catch { }
        }
    }

    public static string BuildShowKey(string? tmdbId, string? imdbId, string? title)
    {
        if (!string.IsNullOrWhiteSpace(tmdbId) && tmdbId != "0")
            return $"tmdb:{tmdbId.Trim()}";
        if (!string.IsNullOrWhiteSpace(imdbId))
            return $"imdb:{imdbId.Trim().ToLowerInvariant()}";
        return $"title:{(title ?? "unknown").Trim().ToLowerInvariant()}";
    }

    public static string BuildSeasonKey(string showKey, string plugin, string voice, int season)
        => $"{showKey}|{plugin.Trim().ToLowerInvariant()}|{voice.Trim().ToLowerInvariant()}|s{season}";

    public static string BuildEpisodeKey(string showKey, string plugin, string voice, int season, int episode)
        => $"{BuildSeasonKey(showKey, plugin, voice, season)}|e{episode}";

    public static EpisodeSkipRecord? GetRecord(string key)
        => Records.TryGetValue(key, out var rec) ? rec : null;

    public static IReadOnlyList<EpisodeSkipRecord> ListRecords()
        => Records.Values.OrderByDescending(r => r.updatedAtUtc).ToList();

    public static void UpsertRecord(EpisodeSkipRecord rec)
    {
        rec.updatedAtUtc = DateTime.UtcNow;
        Records[rec.key] = rec;
        SaveRecords();
    }

    public static bool DeleteRecord(string key)
    {
        bool removed = Records.TryRemove(key, out _);
        if (removed)
            SaveRecords();
        return removed;
    }

    public static void ClearRecords()
    {
        Records.Clear();
        SaveRecords();
    }

    public static void RegisterEpisodeSource(EpisodeSourceRef src)
    {
        if (string.IsNullOrWhiteSpace(src.key))
            return;

        src.seenAtUtc = DateTime.UtcNow;
        EpisodeRefs.AddOrUpdate(src.key, src, (_, existing) =>
        {
            if (string.IsNullOrWhiteSpace(src.streamUrl))
                src.streamUrl = existing.streamUrl;
            if (string.IsNullOrWhiteSpace(src.callUrl))
                src.callUrl = existing.callUrl;
            if (string.IsNullOrWhiteSpace(src.cookieHeader))
                src.cookieHeader = existing.cookieHeader;
            if (string.IsNullOrWhiteSpace(src.clientUid))
                src.clientUid = existing.clientUid;
            if (string.IsNullOrWhiteSpace(src.tmdbId))
                src.tmdbId = existing.tmdbId;
            if (string.IsNullOrWhiteSpace(src.imdbId))
                src.imdbId = existing.imdbId;
            return src;
        });

        string seasonKey = BuildSeasonKey(src.showKey, src.plugin, src.voice, src.season);
        var eps = SeasonMap.GetOrAdd(seasonKey, _ => new ConcurrentDictionary<int, EpisodeSourceRef>());
        eps[src.episode] = EpisodeRefs[src.key];

        if (!string.IsNullOrWhiteSpace(src.streamUrl))
            BindUrl(src.streamUrl, src.key, src.clientUid);

        RememberTitleMeta(src.title, src.tmdbId, src.imdbId);
    }

    public static void RememberTitleMeta(string? title, string? tmdbId, string? imdbId)
    {
        if (string.IsNullOrWhiteSpace(title))
            return;
        string cleanTmdb = !string.IsNullOrWhiteSpace(tmdbId) && tmdbId != "0" ? tmdbId.Trim() : "";
        string cleanImdb = !string.IsNullOrWhiteSpace(imdbId) ? imdbId.Trim() : "";
        if (string.IsNullOrEmpty(cleanTmdb) && string.IsNullOrEmpty(cleanImdb))
            return;

        string key = NormalizeTitleKey(title);
        if (string.IsNullOrEmpty(key))
            return;

        TitleMetaCache.AddOrUpdate(
            key,
            (string.IsNullOrEmpty(cleanTmdb) ? null : cleanTmdb, string.IsNullOrEmpty(cleanImdb) ? null : cleanImdb),
            (_, old) => (
                !string.IsNullOrEmpty(cleanTmdb) ? cleanTmdb : old.tmdbId,
                !string.IsNullOrEmpty(cleanImdb) ? cleanImdb : old.imdbId
            ));
    }

    public static (string? tmdbId, string? imdbId) LookupTitleMeta(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return (null, null);
        string key = NormalizeTitleKey(title);
        return !string.IsNullOrEmpty(key) && TitleMetaCache.TryGetValue(key, out var meta) ? meta : (null, null);
    }

    static string NormalizeTitleKey(string title)
    {
        string t = title.Trim().ToLowerInvariant();
        int paren = t.LastIndexOf('(');
        if (paren > 2 && t.EndsWith("серия)", StringComparison.OrdinalIgnoreCase))
            t = t[..paren].Trim();
        return t;
    }

    public static void BindUrl(string url, string episodeKey, string? clientUid = null)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(episodeKey))
            return;

        string norm = NormalizeUrlKey(url);
        if (!string.IsNullOrEmpty(norm))
        {
            UrlToEpisodeKey[norm] = episodeKey;
            if (!string.IsNullOrWhiteSpace(clientUid))
                UrlToClientUid[norm] = clientUid.Trim();
        }

        if (UrlToEpisodeKey.Count > 20000)
        {
            foreach (var k in UrlToEpisodeKey.Keys.Take(5000))
                UrlToEpisodeKey.TryRemove(k, out _);
        }
        if (UrlToClientUid.Count > 20000)
        {
            foreach (var k in UrlToClientUid.Keys.Take(5000))
                UrlToClientUid.TryRemove(k, out _);
        }
    }

    public static void BindClientIp(string? ip, string? clientUid)
    {
        if (string.IsNullOrWhiteSpace(ip) || string.IsNullOrWhiteSpace(clientUid))
            return;
        IpToClientUid[ip.Trim()] = clientUid.Trim();
        if (IpToClientUid.Count > 2000)
        {
            foreach (var k in IpToClientUid.Keys.Take(400))
                IpToClientUid.TryRemove(k, out _);
        }
    }

    public static string? ResolveClientUidByUrlOrIp(string? url, string? ip)
    {
        if (!string.IsNullOrWhiteSpace(url))
        {
            string norm = NormalizeUrlKey(url);
            if (!string.IsNullOrEmpty(norm) && UrlToClientUid.TryGetValue(norm, out var u))
                return u;
        }
        if (!string.IsNullOrWhiteSpace(ip) && IpToClientUid.TryGetValue(ip.Trim(), out var ipUid))
            return ipUid;
        return null;
    }

    public static string? ResolveEpisodeKeyByUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        string norm = NormalizeUrlKey(url);
        return !string.IsNullOrEmpty(norm) && UrlToEpisodeKey.TryGetValue(norm, out var key) ? key : null;
    }

    public static void BindMediaId(string? url, string? mediaId)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(mediaId))
            return;

        string norm = NormalizeUrlKey(url);
        if (!string.IsNullOrEmpty(norm))
            UrlToMediaId[norm] = mediaId.Trim();

        if (UrlToMediaId.Count > 20000)
        {
            foreach (var k in UrlToMediaId.Keys.Take(5000))
                UrlToMediaId.TryRemove(k, out _);
        }
    }

    public static string? ResolveMediaId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        string norm = NormalizeUrlKey(url);
        if (!string.IsNullOrEmpty(norm) && UrlToMediaId.TryGetValue(norm, out var bound))
            return bound;

        string built = BuildMediaId(norm);
        return string.IsNullOrEmpty(built) ? null : built;
    }

    static readonly HashSet<string> VolatileMediaQueryParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "token", "auth", "sign", "sig", "signature", "md5", "hmac",
        "expires", "expire", "exp", "hdnts", "st", "uid", "account_email",
        "nws_id", "ip", "validfrom", "validto", "key", "apikey", "play", "preload",
        "x-amz-signature", "x-amz-credential", "x-amz-date", "x-amz-expires",
        "x-amz-security-token", "x-amz-signedheaders", "x-amz-algorithm"
    };

    static readonly Regex SignedPathSegment = new(@"/[0-9a-z]{16,}(:|%3a)\d{10}((:|%3a)[^/]*)?/", RegexOptions.Compiled);

    public static string BuildMediaId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "";

        string s = NormalizeUrlKey(url);
        if (string.IsNullOrWhiteSpace(s))
            return "";

        int proxyIdx = s.IndexOf("/proxy/", StringComparison.OrdinalIgnoreCase);
        if (proxyIdx >= 0)
        {
            string token = s[(proxyIdx + 7)..];
            int qInTok = token.IndexOf('?');
            if (qInTok >= 0)
                token = token[..qInTok];
            var dec = ProxyLink.Decrypt(token.AsSpan(), null);
            if (!string.IsNullOrWhiteSpace(dec?.uri))
                return BuildMediaId(dec.uri);
        }

        string canonical;
        if ((s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
            Uri.TryCreate(s, UriKind.Absolute, out var uri))
        {
            string path = SignedPathSegment.Replace(uri.AbsolutePath.Trim().ToLowerInvariant(), "/");
            string query = uri.Query.TrimStart('?');
            if (string.IsNullOrEmpty(query))
            {
                canonical = path;
            }
            else
            {
                var kept = new List<string>();
                foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = pair.IndexOf('=');
                    string name = (eq >= 0 ? pair[..eq] : pair).Trim().ToLowerInvariant();
                    if (string.IsNullOrEmpty(name) || VolatileMediaQueryParams.Contains(name))
                        continue;
                    string val = eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' ')) : "";
                    kept.Add($"{name}={val}");
                }
                kept.Sort(StringComparer.OrdinalIgnoreCase);
                canonical = kept.Count > 0 ? $"{path}?{string.Join("&", kept)}" : path;
            }
        }
        else
        {
            canonical = s.Trim().ToLowerInvariant();
        }

        if (string.IsNullOrEmpty(canonical))
            return "";

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant()[..16];
    }

    public static bool HasAudioVerifiedForMedia(EpisodeSkipRecord? rec, string? mediaId)
    {
        if (rec == null || string.IsNullOrWhiteSpace(mediaId))
            return false;

        if (string.Equals(rec.audioVerifiedMediaId, mediaId, StringComparison.OrdinalIgnoreCase))
            return true;

        return rec.intervals.Any(iv =>
            string.Equals(iv.source, "audio", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(iv.mediaId, mediaId, StringComparison.OrdinalIgnoreCase));
    }

    public static List<SkipInterval> SelectCuttableIntervals(
        EpisodeSkipRecord? rec,
        string? mediaId,
        double actualDurationSeconds,
        IntroSkipConf conf)
    {
        if (rec == null || rec.disabled || rec.intervals.Count == 0)
            return new List<SkipInterval>();

        if (!conf.cutOnlyAudioVerified)
            return rec.intervals.ToList();

        if (string.IsNullOrWhiteSpace(mediaId))
            return new List<SkipInterval>();

        var matched = new List<SkipInterval>();
        foreach (var iv in rec.intervals)
        {
            if (!string.Equals(iv.source, "audio", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.IsNullOrWhiteSpace(iv.mediaId) ||
                !string.Equals(iv.mediaId, mediaId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (actualDurationSeconds > 0 && iv.mediaDuration > 0 &&
                Math.Abs(iv.mediaDuration - actualDurationSeconds) > 1.5)
                continue;
            matched.Add(iv);
        }

        return matched;
    }

    public static bool HasCuttableIntervals(
        EpisodeSkipRecord? rec,
        string? mediaId,
        double actualDurationSeconds,
        IntroSkipConf conf)
        => SelectCuttableIntervals(rec, mediaId, actualDurationSeconds, conf).Count > 0;

    public static EpisodeSourceRef? GetEpisodeSource(string episodeKey)
        => EpisodeRefs.TryGetValue(episodeKey, out var src) ? src : null;

    public static EpisodeSourceRef? FindNeighbor(EpisodeSourceRef current)
    {
        string seasonKey = BuildSeasonKey(current.showKey, current.plugin, current.voice, current.season);
        if (!SeasonMap.TryGetValue(seasonKey, out var eps))
            return null;

        if (eps.TryGetValue(current.episode + 1, out var next))
            return next;
        if (eps.TryGetValue(current.episode - 1, out var prev))
            return prev;

        foreach (var kv in eps.OrderBy(k => Math.Abs(k.Key - current.episode)))
        {
            if (kv.Key != current.episode)
                return kv.Value;
        }

        return null;
    }

    public static IReadOnlyList<EpisodeSourceRef> GetSeasonEpisodes(string showKey, string plugin, string voice, int season)
    {
        string seasonKey = BuildSeasonKey(showKey, plugin, voice, season);
        if (!SeasonMap.TryGetValue(seasonKey, out var eps))
            return Array.Empty<EpisodeSourceRef>();

        return eps.OrderBy(k => k.Key).Select(k => k.Value).ToList();
    }

    public static bool TryGetMalId(string showKey, out int malId)
        => MalIdCache.TryGetValue(showKey, out malId);

    public static void SetMalId(string showKey, int malId)
    {
        if (malId > 0)
            MalIdCache[showKey] = malId;
    }

    public static ClientPref? GetClientPref(string? uid)
        => !string.IsNullOrWhiteSpace(uid) && ClientPrefs.TryGetValue(uid.Trim(), out var pref) ? pref : null;

    public static void SetClientPref(ClientPref pref)
    {
        if (string.IsNullOrWhiteSpace(pref.uid))
            return;

        pref.uid = pref.uid.Trim();
        pref.updatedAtUtc = DateTime.UtcNow;
        ClientPrefs[pref.uid] = pref;
        SaveClientPrefs();
    }

    public static bool DeleteClientPref(string? uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
            return false;

        bool removed = ClientPrefs.TryRemove(uid.Trim(), out _);
        if (removed)
            SaveClientPrefs();
        return removed;
    }

    public static IntroSkipConf ResolveConfForClient(IntroSkipConf baseConf, string? uid)
        => baseConf.WithClientPref(GetClientPref(uid));

    static void LoadClientPrefs()
    {
        if (string.IsNullOrWhiteSpace(_clientPrefsFile) || !File.Exists(_clientPrefsFile))
            return;

        lock (FileLock)
        {
            try
            {
                var list = JsonConvert.DeserializeObject<List<ClientPref>>(File.ReadAllText(_clientPrefsFile));
                if (list == null)
                    return;

                foreach (var p in list)
                {
                    if (!string.IsNullOrWhiteSpace(p.uid))
                        ClientPrefs[p.uid] = p;
                }
            }
            catch { }
        }
    }

    static void SaveClientPrefs()
    {
        if (string.IsNullOrWhiteSpace(_clientPrefsFile))
            return;

        lock (FileLock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_clientPrefsFile);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                var snapshot = ClientPrefs.Values
                    .OrderByDescending(p => p.updatedAtUtc)
                    .Take(500)
                    .ToList();
                string tmp = _clientPrefsFile + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(snapshot, Formatting.Indented));
                File.Move(tmp, _clientPrefsFile, overwrite: true);
            }
            catch { }
        }
    }

    public static string NormalizeUrlKey(string url)
    {
        string s = url.Trim();
        int orIdx = s.IndexOf(" or ", StringComparison.OrdinalIgnoreCase);
        if (orIdx > 0)
            s = s[..orIdx].Trim();
        int hashIdx = s.IndexOf('#');
        if (hashIdx > 0)
            s = s[..hashIdx];
        return s;
    }

    public static string NormalizeCallKey(string urlOrPathAndQuery)
    {
        if (string.IsNullOrWhiteSpace(urlOrPathAndQuery))
            return "";

        string s = urlOrPathAndQuery.Trim();
        if ((s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
            Uri.TryCreate(s, UriKind.Absolute, out var abs))
            s = abs.PathAndQuery;

        int qIdx = s.IndexOf('?');
        if (qIdx < 0)
            return s.ToLowerInvariant();

        string path = s[..qIdx].ToLowerInvariant();
        string query = s[(qIdx + 1)..];
        var kept = new List<string>();
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string name = (eq >= 0 ? pair[..eq] : pair).ToLowerInvariant();
            if (name is "uid" or "account_email" or "token" or "nws_id" or "rjson" or "anime" or "play" or "m3u" or "preload")
                continue;
            string val = eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' ')) : "";
            kept.Add($"{name}={val}");
        }

        kept.Sort(StringComparer.OrdinalIgnoreCase);
        return kept.Count > 0 ? $"call:{path}?{string.Join("&", kept)}" : $"call:{path}";
    }
}
