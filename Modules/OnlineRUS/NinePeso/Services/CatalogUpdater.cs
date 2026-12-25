using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace NinePeso;

public sealed class CatalogUpdater : IDisposable
{
    readonly CancellationTokenSource stop = new();
    readonly HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 64 * 1024 * 1024
    };
    readonly Timer timer;
    int running;
    int disposed;

    public CatalogUpdater()
    {
        timer = new Timer(Tick, null, TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
    }

    async void Tick(object state)
    {
        if (Volatile.Read(ref disposed) != 0 || Interlocked.Exchange(ref running, 1) != 0)
            return;
        try
        {
            var conf = ModInit.conf;
            if (conf?.enable == true && conf.catalogUpdate)
            {
                Console.WriteLine("NinePeso catalog: update started");
                await Update(conf, stop.Token);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"NinePeso catalog: update stopped: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref running, 0);
            if (Volatile.Read(ref disposed) == 0)
            {
                try
                {
                    timer.Change(TimeSpan.FromMinutes(Math.Clamp(ModInit.conf?.catalogIntervalMinutes ?? 30, 15, 1440)),
                        Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException) { }
            }
        }
    }

    async Task Update(ModuleConf conf, CancellationToken ct)
    {
        // No requests are issued unless a valid seed catalog already exists.
        var db = CatalogStore.Read();
        int added = 0, changed = 0, requests = 0;
        bool dirty = false, completed = false;
        try
        {
            await Scan("movies", "movies", db.movies);
            await Scan("tv_series", "tv-series", db.tv_series);
            completed = true;
        }
        finally
        {
            bool saved = dirty && !ct.IsCancellationRequested;
            if (saved)
                CatalogStore.Save(db);
            string status = completed ? "completed" : ct.IsCancellationRequested ? "cancelled" : "interrupted";
            Console.WriteLine($"NinePeso catalog: {status}; {added} added, {changed} updated, {requests} requests; movies={db.movies.Count}, series={db.tv_series.Count}; saved={saved}");
        }

        async Task Scan(string kind, string endpoint, Dictionary<int, CatalogRecord> records)
        {
            int max = records.Keys.DefaultIfEmpty(0).Max();
            int holesEnd = Math.Max(max, db.progress.GetValueOrDefault(kind));
            var seen = new HashSet<int>();
            void Cursor(string key, int value)
            {
                if (db.progress.GetValueOrDefault(key, -1) != value)
                {
                    db.progress[key] = value;
                    dirty = true;
                }
            }
            async Task Probe(int id)
            {
                if (id <= 0 || !seen.Add(id)) return;
                await Task.Delay(Math.Clamp(conf.catalogDelayMs, 1000, 60000), ct);
                requests++;
                using var req = new HttpRequestMessage(HttpMethod.Get,
                    $"{conf.apihost.TrimEnd('/')}/api/{endpoint}/{id}/");
                req.Headers.Accept.ParseAdd("application/json");
                req.Headers.UserAgent.ParseAdd("Lampac-9peso-index/1.0");
                req.Headers.Referrer = new Uri(conf.apihost.TrimEnd('/') + "/");
                using var response = await client.SendAsync(req, ct);
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                    return; // Never remove an existing record on 404/410.
                response.EnsureSuccessStatusCode(); // Stop cycle on 429, 403, 5xx etc.
                var raw = await response.Content.ReadAsStringAsync(ct);
                using var reader = new JsonTextReader(new StringReader(raw)) { DateParseHandling = DateParseHandling.None };
                var json = JObject.Load(reader);
                if (json.Value<int?>("id") != id)
                    throw new InvalidOperationException("NinePeso metadata ID mismatch");
                var record = json.ToObject<CatalogRecord>();
                record.orig_title = string.IsNullOrWhiteSpace(record.orig_title)
                    ? json.Value<string>("original_title") : record.orig_title;
                if (string.IsNullOrWhiteSpace(record.ru_title) && string.IsNullOrWhiteSpace(record.orig_title))
                    throw new InvalidOperationException("NinePeso metadata without title");
                if (!records.TryGetValue(id, out var old))
                {
                    records[id] = record;
                    added++; dirty = true;
                }
                else if (old.kinopoisk_id != record.kinopoisk_id || old.imdb_id != record.imdb_id ||
                    old.ru_title != record.ru_title || old.orig_title != record.orig_title || old.released != record.released)
                {
                    records[id] = record;
                    changed++; dirty = true;
                }
            }

            // Prioritize the IDs immediately after the highest existing record.
            int tail = Math.Clamp(conf.catalogTail, 0, 50);
            for (int i = 1; i <= tail; i++)
            {
                int id = checked(max + i);
                await Probe(id);
                Cursor(kind + "_tail", id);
                Cursor(kind, Math.Max(db.progress.GetValueOrDefault(kind), id));
            }
            // Revisit previously scanned gaps, including the historical builder range.
            // The saved upper bound is not a forward-scan starting point.
            int hole = db.progress.GetValueOrDefault(kind + "_holes");
            if (hole < 0 || hole > holesEnd) hole = 0;
            int probes = 0;
            for (int visited = 0; visited < holesEnd && probes < Math.Clamp(conf.catalogHoles, 0, 20); visited++)
            {
                hole = hole >= holesEnd ? 1 : hole + 1;
                if (!records.ContainsKey(hole) && !seen.Contains(hole))
                {
                    await Probe(hole);
                    probes++;
                }
                Cursor(kind + "_holes", hole);
            }
            var ids = records.Keys.OrderBy(x => x).ToArray();
            int refresh = db.progress.GetValueOrDefault(kind + "_refresh");
            int start = Array.FindIndex(ids, x => x > refresh);
            if (start < 0) start = 0;
            for (int i = 0; i < Math.Min(ids.Length, Math.Clamp(conf.catalogRefresh, 0, 10)); i++)
            {
                int id = ids[(start + i) % ids.Length];
                await Probe(id);
                Cursor(kind + "_refresh", id);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        timer.Dispose();
        stop.Cancel();
        client.Dispose();
    }
}
