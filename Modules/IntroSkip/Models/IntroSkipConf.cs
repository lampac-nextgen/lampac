using System.Collections.Generic;

namespace IntroSkip.Models;

public class IntroSkipConf
{
    public bool enable { get; set; } = false;

    public string mode { get; set; } = "both";

    public string transitionStyle { get; set; } = "card";

    public double transitionDurationSeconds { get; set; } = 2.0;

    public bool cutHls { get; set; } = true;

    public bool cutMp4 { get; set; } = false;

    public bool injectSkipMarkers { get; set; } = true;

    public bool skipOpening { get; set; } = true;

    public bool skipEnding { get; set; } = true;

    public bool skipRecap { get; set; } = true;

    public bool leavePostCredits { get; set; } = true;

    public double boundaryPaddingSeconds { get; set; } = 1.5;

    public bool waitOnFirstPlay { get; set; } = true;

    public int waitTimeoutSeconds { get; set; } = 18;

    public bool preAnalyzeOnSeasonOpen { get; set; } = true;

    public int preAnalyzeNextEpisodes { get; set; } = 2;

    public bool useAniSkip { get; set; } = true;

    public bool useAudioFingerprint { get; set; } = true;

    public bool preferAudioOverAniSkip { get; set; } = false;

    public int openingScanSeconds { get; set; } = 300;

    public int endingScanSeconds { get; set; } = 300;

    public int minMatchSeconds { get; set; } = 15;

    public int maxMatchSeconds { get; set; } = 150;

    public double fingerprintSimilarityThreshold { get; set; } = 0.72;

    public int maxConcurrentJobs { get; set; } = 2;

    public string ffmpegPath { get; set; } = "";

    public string ffprobePath { get; set; } = "";

    public string dataDir { get; set; } = "data/introskip";

    public string mp4CacheDir { get; set; } = "cache/introskip";

    public double mp4CacheMaxGb { get; set; } = 10.0;

    public int mp4CacheRetentionHours { get; set; } = 24;

    public string bumperCacheDir { get; set; } = "cache/introskip/bumpers";

    public int bumperCacheMaxMb { get; set; } = 256;

    public List<string> allowPlugins { get; set; } = new();

    public List<string> ignorePlugins { get; set; } = new();

    public bool ShouldCutStream =>
        enable && mode is "cut" or "both" && (cutHls || cutMp4);

    public bool ShouldInjectMarkers =>
        enable && mode is "markers" or "both" && injectSkipMarkers;

    public IntroSkipConf WithClientPref(ClientPref? pref)
    {
        if (pref == null)
            return this;

        var clone = (IntroSkipConf)MemberwiseClone();
        if (!string.IsNullOrWhiteSpace(pref.mode))
            clone.mode = pref.mode;
        if (!string.IsNullOrWhiteSpace(pref.transitionStyle))
            clone.transitionStyle = pref.transitionStyle;
        if (pref.skipOpening.HasValue)
            clone.skipOpening = pref.skipOpening.Value;
        if (pref.skipEnding.HasValue)
            clone.skipEnding = pref.skipEnding.Value;
        return clone;
    }
}
