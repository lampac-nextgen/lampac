using System.Collections.Generic;

namespace Lift;

public class PlaylistModel : Media
{
    public long franchise_id { get; set; }
    public SerialModel[] seasons { get; set; }
    public int height { get; set; }
    public List<Quality> qualities { get; set; }
}

public class Media
{
    public Streams streams { get; set; }
    public Audio audio { get; set; }
    public Cc[] cc { get; set; }

    public string dash => DashProxy.Allowed(streams?.dash_vp9) ? streams.dash_vp9
        : DashProxy.Allowed(streams?.dash_av1) ? streams.dash_av1 : null;
    public string hls => DashProxy.Allowed(streams?.hls) ? streams.hls : null;
}

public class Streams
{
    public string hls { get; set; }
    public string dash_vp9 { get; set; }
    public string dash_av1 { get; set; }
}

public class SerialModel
{
    public int season { get; set; }
    public Episode[] episodes { get; set; }
}

public class Episode : Media
{
    public string episode { get; set; }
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

