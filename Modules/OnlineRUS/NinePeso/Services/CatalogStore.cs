using Newtonsoft.Json;
using Shared;
using Shared.Services.Utilities;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace NinePeso;

public sealed class CatalogData
{
    public int version { get; set; }
    public Dictionary<string, int> progress { get; set; }
    public Dictionary<int, CatalogRecord> movies { get; set; }
    public Dictionary<int, CatalogRecord> tv_series { get; set; }
}

public sealed record CatalogEntry(bool Serial, CatalogRecord Record);

public sealed class CatalogSnapshot
{
    readonly CatalogData data;
    readonly Dictionary<string, List<CatalogEntry>> index;
    IEnumerable<CatalogEntry> Entries() =>
        data.movies.Values.Select(r => new CatalogEntry(false, r))
        .Concat(data.tv_series.Values.Select(r => new CatalogEntry(true, r)));

    internal CatalogSnapshot(CatalogData data, bool indexed)
    {
        this.data = data;
        if (!indexed) return;
        index = new Dictionary<string, List<CatalogEntry>>(StringComparer.Ordinal);
        foreach (var entry in Entries())
            foreach (string key in Keys(entry.Record).Distinct())
            {
                if (!index.TryGetValue(key, out var list))
                    index[key] = list = new List<CatalogEntry>();
                list.Add(entry);
            }
    }

    static IEnumerable<string> Keys(CatalogRecord r)
    {
        if (long.TryParse(r.kinopoisk_id, out var kp) && kp > 0)
            yield return "kp:" + kp;
        if (!string.IsNullOrWhiteSpace(r.imdb_id))
            yield return "imdb:" + r.imdb_id.Trim().ToLowerInvariant();
        var title = SearchNameTo.Convert(r.ru_title);
        var original = SearchNameTo.Convert(r.orig_title);
        if (title != null) yield return "name:" + title;
        if (original != null) yield return "name:" + original;
    }

    IEnumerable<CatalogEntry> Lookup(string key)
    {
        if (index != null)
            return index.TryGetValue(key, out var entries) ? entries : Array.Empty<CatalogEntry>();
        return Entries().Where(e => Keys(e.Record).Contains(key));
    }

    static bool Kind(CatalogEntry e, int serial) =>
        serial < 0 || e.Serial == (serial > 0);

    public List<CatalogEntry> Find(long kp, string imdb, string title, string original,
        int year, int serial, int id)
    {
        if (id > 0)
        {
            var result = new List<CatalogEntry>(2);
            if (serial <= 0 && data.movies.TryGetValue(id, out var movie))
                result.Add(new CatalogEntry(false, movie));
            if (serial != 0 && data.tv_series.TryGetValue(id, out var series))
                result.Add(new CatalogEntry(true, series));
            return result;
        }

        imdb = imdb?.Trim().ToLowerInvariant();
        var byKp = kp > 0 ? Lookup("kp:" + kp).Where(e => Kind(e, serial)).ToList() : new List<CatalogEntry>();
        var byImdb = !string.IsNullOrEmpty(imdb) ? Lookup("imdb:" + imdb).Where(e => Kind(e, serial)).ToList() : new List<CatalogEntry>();
        if (byKp.Count > 0 && byImdb.Count > 0)
        {
            var both = byKp.Intersect(byImdb).ToList();
            if (both.Count > 0) return both;
            // Conflicting external IDs must not silently select another title.
            return new();
        }
        bool Compatible(CatalogEntry e) =>
            (kp <= 0 || !long.TryParse(e.Record.kinopoisk_id, out var actual) || actual <= 0 || actual == kp) &&
            (string.IsNullOrEmpty(imdb) || string.IsNullOrWhiteSpace(e.Record.imdb_id) ||
                string.Equals(imdb, e.Record.imdb_id.Trim(), StringComparison.OrdinalIgnoreCase));
        var exact = byKp.Concat(byImdb).Where(Compatible).Distinct().ToList();
        if (exact.Count > 0) return exact;
        var titles = new[] { SearchNameTo.Convert(title), SearchNameTo.Convert(original) }
            .Where(x => x != null).Distinct();
        return titles.SelectMany(x => Lookup("name:" + x))
            .Where(e => Kind(e, serial) && Compatible(e) &&
                (year <= 0 || CatalogRecord.ReleaseYear(e.Record.released) == year.ToString()))
            .Distinct().Take(100).ToList();
    }

    public IEnumerable<CatalogEntry> Search(string title)
    {
        string q = SearchNameTo.Convert(title);
        if (q == null) return Array.Empty<CatalogEntry>();
        return Lookup("name:" + q)
            .Concat(Entries().Where(e => SearchNameTo.Contains(e.Record.ru_title, q) ||
                SearchNameTo.Contains(e.Record.orig_title, q)))
            .Distinct().Take(100);
    }
}

public static class CatalogStore
{
    internal const string Path = "data/9peso.json";
    static CatalogSnapshot snapshot;
    static readonly object gate = new();

    internal static CatalogData Read()
    {
        using var file = File.OpenRead(Path);
        using var reader = new StreamReader(file);
        using var json = new JsonTextReader(reader) { DateParseHandling = DateParseHandling.None };
        var serializer = new Newtonsoft.Json.JsonSerializer { CheckAdditionalContent = true };
        var data = serializer.Deserialize<CatalogData>(json);
        if (data?.version != 1 || data.progress == null ||
            data.movies == null || data.tv_series == null ||
            data.movies.Count == 0 || data.tv_series.Count == 0 ||
            data.progress.Values.Any(v => v < 0))
            throw new InvalidDataException("Unsupported NinePeso catalog");
        foreach (var records in new[] { data.movies, data.tv_series })
            if (records.Any(p => p.Key <= 0 || p.Value == null || p.Value.id != p.Key))
                throw new InvalidDataException("Invalid NinePeso catalog ID");
        return data;
    }

    public static CatalogSnapshot Get()
    {
        bool low = CoreInit.conf.lowMemoryMode;
        if (!low && Volatile.Read(ref snapshot) is CatalogSnapshot cached) return cached;
        lock (gate)
        {
            if (!low && snapshot != null) return snapshot;
            if (low) Volatile.Write(ref snapshot, null);
            try
            {
                var value = new CatalogSnapshot(Read(), !low);
                if (!low) Volatile.Write(ref snapshot, value);
                return value;
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "NinePeso: cannot load {Catalog}", Path);
                return null;
            }
        }
    }

    internal static void Save(CatalogData data)
    {
        lock (gate)
        {
            bool low = CoreInit.conf.lowMemoryMode;
            var next = low ? null : new CatalogSnapshot(data, true);
            string tmp = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
                {
                    using (var writer = new StreamWriter(file, new System.Text.UTF8Encoding(false), 65536, true))
                    using (var json = new JsonTextWriter(writer))
                        new Newtonsoft.Json.JsonSerializer().Serialize(json, data);
                    file.Flush(true);
                }
                File.Move(tmp, Path, true);
                Volatile.Write(ref snapshot, next);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
    }

    internal static void Clear() => Volatile.Write(ref snapshot, null);
}
