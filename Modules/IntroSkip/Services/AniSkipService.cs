using IntroSkip.Models;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace IntroSkip.Services;

public static class AniSkipService
{
    static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    public static async Task<int?> ResolveMalIdAsync(string showKey, string? tmdbId, string? imdbId, CancellationToken ct)
    {
        if (SkipStore.TryGetMalId(showKey, out int cached))
            return cached;

        try
        {
            string? url = null;
            if (!string.IsNullOrWhiteSpace(tmdbId) && tmdbId != "0")
                url = $"https://arm.haglund.dev/api/v2/themoviedb?id={Uri.EscapeDataString(tmdbId)}&include=myanimelist";
            else if (!string.IsNullOrWhiteSpace(imdbId))
                url = $"https://arm.haglund.dev/api/v2/imdb?id={Uri.EscapeDataString(imdbId)}&include=myanimelist";

            if (url == null)
                return null;

            using var resp = await Client.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var token = JToken.Parse(body);

            int? malId = null;
            if (token is JArray arr)
            {
                foreach (var item in arr)
                {
                    int? id = item["myanimelist"]?.Value<int?>();
                    if (id > 0)
                    {
                        malId = id;
                        break;
                    }
                }
            }
            else if (token is JObject obj)
            {
                int? id = obj["myanimelist"]?.Value<int?>();
                if (id > 0)
                    malId = id;
            }

            if (malId.HasValue)
                SkipStore.SetMalId(showKey, malId.Value);

            return malId;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<List<SkipInterval>> FetchSkipTimesAsync(int malId, int episode, double episodeLengthSeconds, CancellationToken ct)
    {
        var result = new List<SkipInterval>();
        if (malId <= 0 || episode <= 0)
            return result;

        try
        {
            string epLen = episodeLengthSeconds > 0
                ? episodeLengthSeconds.ToString("0.##", CultureInfo.InvariantCulture)
                : "0";

            string url = $"https://api.aniskip.com/v2/skip-times/{malId}/{episode}" +
                         $"?types=op&types=mixed-op&types=ed&types=mixed-ed&types=recap&episodeLength={epLen}";

            using var resp = await Client.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return result;

            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var root = JObject.Parse(body);
            if (root["found"]?.Value<bool>() != true)
                return result;

            if (root["results"] is not JArray arr)
                return result;

            var byType = new Dictionary<string, (SkipInterval iv, bool exact)>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in arr)
            {
                string rawType = (item["skipType"]?.Value<string>() ?? "").ToLowerInvariant();
                (string? normType, bool exact) = rawType switch
                {
                    "op" => ("op", true),
                    "mixed-op" => ("op", false),
                    "ed" => ("ed", true),
                    "mixed-ed" => ("ed", false),
                    "recap" => ("recap", true),
                    _ => (null, false)
                };
                if (normType == null)
                    continue;

                double refLen = item["episodeLength"]?.Value<double>() ?? 0;
                if (episodeLengthSeconds > 0 && refLen > 0 && Math.Abs(episodeLengthSeconds - refLen) > 12.0)
                    continue;

                var interval = item["interval"];
                double start = interval?["startTime"]?.Value<double>() ?? -1;
                double end = interval?["endTime"]?.Value<double>() ?? -1;
                if (start < 0 || end <= start + 3)
                    continue;

                double span = end - start;
                if (normType == "op" && ((start <= 2.0 && span > 110.0) || span > 130.0 || (refLen > 0 && start > refLen * 0.6)))
                    continue;
                if (normType == "ed" && ((refLen > 0 && start < refLen * 0.5) || span > 160.0))
                    continue;
                if (normType == "recap" && span > 120.0)
                    continue;

                var candidate = new SkipInterval
                {
                    type = normType,
                    start = Math.Round(start, 2),
                    end = Math.Round(end, 2),
                    source = "aniskip",
                    confidence = 0.95,
                    mediaDuration = refLen > 0 ? Math.Round(refLen, 2) : 0
                };

                if (!byType.TryGetValue(normType, out var existing) || (exact && !existing.exact))
                    byType[normType] = (candidate, exact);
            }

            foreach (var entry in byType.Values)
                result.Add(entry.iv);
        }
        catch { }

        return result;
    }
}
