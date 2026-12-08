using System;
using System.Collections.Generic;

namespace IntroSkip.Models;

public class SkipInterval
{
    public string type { get; set; } = "op";
    public double start { get; set; }
    public double end { get; set; }
    public string source { get; set; } = "audio";
    public double confidence { get; set; }
    public string? mediaId { get; set; }
    public double mediaDuration { get; set; }

    public double Duration => Math.Max(0, end - start);
}

public class EpisodeSkipRecord
{
    public string key { get; set; } = "";
    public string showKey { get; set; } = "";
    public string title { get; set; } = "";
    public string plugin { get; set; } = "";
    public string voice { get; set; } = "";
    public int season { get; set; }
    public int episode { get; set; }
    public string? tmdbId { get; set; }
    public string? imdbId { get; set; }
    public int? malId { get; set; }
    public double durationSeconds { get; set; }
    public string? audioVerifiedMediaId { get; set; }
    public List<SkipInterval> intervals { get; set; } = new();
    public string status { get; set; } = "pending";
    public string? error { get; set; }
    public bool disabled { get; set; }
    public DateTime updatedAtUtc { get; set; } = DateTime.UtcNow;
}

public class EpisodeSourceRef
{
    public string key { get; set; } = "";
    public string showKey { get; set; } = "";
    public string title { get; set; } = "";
    public string plugin { get; set; } = "";
    public string voice { get; set; } = "";
    public int season { get; set; }
    public int episode { get; set; }
    public string? tmdbId { get; set; }
    public string? imdbId { get; set; }
    public bool isAnime { get; set; }
    public string method { get; set; } = "play";
    public string? streamUrl { get; set; }
    public string? callUrl { get; set; }
    public string? cookieHeader { get; set; }
    public string? clientUid { get; set; }
    public string? hostBase { get; set; }
    public DateTime seenAtUtc { get; set; } = DateTime.UtcNow;
}

public class JobInfo
{
    public string key { get; set; } = "";
    public string title { get; set; } = "";
    public int season { get; set; }
    public int episode { get; set; }
    public string state { get; set; } = "queued";
    public string? detail { get; set; }
    public DateTime startedAtUtc { get; set; } = DateTime.UtcNow;
}

public class ClientPref
{
    public string uid { get; set; } = "";
    public bool enabled { get; set; } = true;
    public DateTime updatedAtUtc { get; set; } = DateTime.UtcNow;
}
