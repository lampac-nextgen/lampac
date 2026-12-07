using Shared.Models.Online.Settings;

namespace CDNvideohub;

public class CDNvideohubSettings : OnlinesSettings
{
    public CDNvideohubSettings() : base("CDNvideohub", "https://plapi.cdnvideohub.com", streamproxy: true) { }

    public int pub { get; set; } = 270;
}

public class RootObject
{
    public bool isSerial { get; set; }
    public string vt { get; set; }

    public Item[] items { get; set; }
}

public class Item
{
    public short season { get; set; }

    public short episode { get; set; }

    public string voiceStudio { get; set; }

    public string voiceType { get; set; }

    public string vkId { get; set; }
}

public class VideoResponse
{
    public string status { get; set; }
    public VideoSources sources { get; set; }
    public string hlsUrl { get; set; }
}

public class VideoSources
{
    public string hlsUrl { get; set; }
}
