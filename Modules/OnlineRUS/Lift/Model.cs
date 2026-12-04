using System.Collections.Generic;

namespace Lift;

public class EmbedModel
{
    public Movie movie { get; set; }

    public SerialModel[] serial { get; set; }

    /// <summary>Максимальная эффективная высота (для бейджа), 0 — неизвестно.</summary>
    public int height { get; set; }
}

public class Movie
{
    public string name { get; set; }

    public string voicename { get; set; }

    public string[] voices { get; set; }

    public string hls { get; set; }

    public string dash { get; set; }

    public Cc[] cc { get; set; }

    /// <summary>Варианты качества из master.m3u8 (только для фильмов).</summary>
    public List<Quality> qualities { get; set; }

    /// <summary>Качества из DASH-манифеста (VP9).</summary>
    public List<Quality> dashqualities { get; set; }
}

public class SerialModel
{
    public int season { get; set; }

    public Episode[] episodes { get; set; }
}

public class Episode
{
    public string episode { get; set; }

    public string hls { get; set; }

    public string dasha { get; set; }

    public string dash { get; set; }

    public Cc[] cc { get; set; }

    public Audio audio { get; set; }
}

public class Audio
{
    public string[] names { get; set; }
}

public class Cc
{
    public string url { get; set; }

    public string name { get; set; }
}

public class Quality
{
    public string label { get; set; }

    public string url { get; set; }

    public int height { get; set; }

    public int width { get; set; }
}

public class LiftSearchResponse
{
    public int totalCount { get; set; }

    public List<LiftItem> items { get; set; }
}

public class LiftItem
{
    public long id { get; set; }

    public int type { get; set; }

    public string name { get; set; }

    public string origin_name { get; set; }

    public string poster { get; set; }

    public int year { get; set; }

    public string quality { get; set; }

    public double? kp_rating { get; set; }

    public double? imdb_rating { get; set; }
}

