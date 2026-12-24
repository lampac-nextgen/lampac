using IntroSkip.Models;
using Shared.Models.Proxy;
using Shared.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace IntroSkip.Services;

public record HlsSegmentEntry(double Start, double Duration, string RawUri, string ResolvedUri, List<string> PrefixLines);

public record EffectiveCut(double Start, double End, string Type);

public record BumperSampleBatch(string Type, double CutStart, double CutEnd, List<string> SegmentUris, string? KeyLine, string? InitSegmentUri = null);

public record HlsSpliceResult(
    string PlaylistText,
    bool IsMasterPlaylist,
    int TotalSegments,
    int DroppedSegments,
    double TotalDurationSeconds,
    double CutSeconds,
    List<string> VariantUrls,
    int InsertedBumpers = 0);

public static class HlsSplicerService
{
    public static HlsSpliceResult SpliceAndRewrite(
        string rawPlaylist,
        Uri baseUri,
        IReadOnlyList<SkipInterval> intervals,
        IntroSkipConf conf,
        ProxyLinkModel? decryptLink,
        string? proxyPrefix,
        string? episodeKeyForVariants = null,
        Func<string, double, double, IReadOnlyList<string>, string?, string?, string?>? bumperUrlFactory = null,
        string? mediaIdForVariants = null,
        Func<string, IReadOnlyList<string>, (string url, bool dropNext)>? resumeSegmentUrlFactory = null)
    {
        var lines = rawPlaylist.Replace("\r\n", "\n").Split('\n');
        bool isMaster = lines.Any(l => l.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase));

        if (isMaster)
            return RewriteMasterPlaylist(lines, baseUri, decryptLink, proxyPrefix, episodeKeyForVariants, mediaIdForVariants);

        var headerLines = new List<string>();
        var segments = new List<HlsSegmentEntry>();
        var pendingPrefix = new List<string>();
        bool seenFirstSegment = false;
        double cursor = 0;
        double pendingDur = -1;
        bool hasEndList = false;

        foreach (var rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
                continue;

            if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase))
            {
                hasEndList = true;
                continue;
            }

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                seenFirstSegment = true;
                pendingDur = ParseExtInfDuration(line);
                pendingPrefix.Add(line);
                continue;
            }

            if (line.StartsWith('#'))
            {
                string rewrittenTag = RewriteTagUriAttribute(line, baseUri, decryptLink, proxyPrefix);
                if (!seenFirstSegment)
                    headerLines.Add(rewrittenTag);
                else
                    pendingPrefix.Add(rewrittenTag);
                continue;
            }

            string resolved = ResolveUri(baseUri, line);
            double dur = pendingDur > 0 ? pendingDur : 0;
            segments.Add(new HlsSegmentEntry(cursor, dur, line, resolved, new List<string>(pendingPrefix)));
            cursor += dur;
            pendingPrefix.Clear();
            pendingDur = -1;
        }

        var effectiveCuts = BuildTypedEffectiveCuts(intervals, cursor, conf);
        var sb = new StringBuilder(rawPlaylist.Length + 1024);
        string? activeKeyLine = null;

        foreach (var h in headerLines)
        {
            if (h.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
                activeKeyLine = h;
            sb.Append(h).Append('\n');
        }

        int dropped = 0;
        int insertedBumpers = 0;
        double cutSeconds = 0;
        bool keptAny = false;
        bool previousWasDropped = false;
        EffectiveCut? droppedCut = null;
        string? keyLineDuringDrop = null;
        var droppedSegUrls = new List<string>();
        string? firstPlainSegUrl = null;
        string transitionStyle = SkipBumperService.NormalizeStyle(conf.transitionStyle);
        double bumperDur = SkipBumperService.ClampDuration(conf);

        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            string segUrl = decryptLink != null && !string.IsNullOrEmpty(proxyPrefix)
                ? ProxyLink.Encrypt(seg.ResolvedUri, decryptLink, prefix: [proxyPrefix])
                : seg.ResolvedUri;

            bool segEncrypted = IsEncryptedKeyLine(activeKeyLine) ||
                                seg.PrefixLines.Any(p => p.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase) && IsEncryptedKeyLine(p));
            if (firstPlainSegUrl == null && !segEncrypted)
                firstPlainSegUrl = segUrl;

            EffectiveCut? matchedCut = FindDroppedCut(seg.Start, seg.Start + seg.Duration, effectiveCuts);
            if (matchedCut != null)
            {
                dropped++;
                cutSeconds += seg.Duration;
                if (!previousWasDropped)
                {
                    droppedCut = matchedCut;
                    keyLineDuringDrop = activeKeyLine;
                    droppedSegUrls.Clear();
                }
                previousWasDropped = true;

                foreach (var p in seg.PrefixLines)
                {
                    if (p.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
                    {
                        activeKeyLine = p;
                        keyLineDuringDrop = p;
                        sb.Append(p).Append('\n');
                    }
                    else if (p.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
                    {
                        sb.Append(p).Append('\n');
                    }
                }

                droppedSegUrls.Add(segUrl);
                continue;
            }

            if (previousWasDropped)
            {
                string? bumperUrl = null;
                if (transitionStyle != "hard" && bumperUrlFactory != null && droppedCut != null && droppedSegUrls.Count > 0)
                {
                    var sampleUris = PickSampleSegments(droppedSegUrls, 2);
                    bumperUrl = bumperUrlFactory(
                        droppedCut.Type,
                        droppedCut.Start,
                        droppedCut.End,
                        sampleUris,
                        IsEncryptedKeyLine(keyLineDuringDrop) ? keyLineDuringDrop : null,
                        firstPlainSegUrl);
                }

                if (!string.IsNullOrEmpty(bumperUrl))
                {
                    bool encryptedBefore = IsEncryptedKeyLine(activeKeyLine);
                    if (keptAny)
                        sb.Append("#EXT-X-DISCONTINUITY\n");
                    if (encryptedBefore)
                        sb.Append("#EXT-X-KEY:METHOD=NONE\n");
                    sb.Append("#EXTINF:")
                        .Append(bumperDur.ToString("0.000", CultureInfo.InvariantCulture))
                        .Append(",\n")
                        .Append(bumperUrl)
                        .Append('\n');
                    sb.Append("#EXT-X-DISCONTINUITY\n");

                    bool segDeclaresKey = seg.PrefixLines.Any(p => p.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase));
                    if (encryptedBefore && !segDeclaresKey)
                        sb.Append(activeKeyLine).Append('\n');

                    insertedBumpers++;
                }
                else if (keptAny)
                {
                    sb.Append("#EXT-X-DISCONTINUITY\n");
                }

                bool skipNextSeg = false;
                if (!segEncrypted &&
                    resumeSegmentUrlFactory != null &&
                    !seg.PrefixLines.Any(p => p.StartsWith("#EXT-X-BYTERANGE:", StringComparison.OrdinalIgnoreCase) ||
                                              p.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase)))
                {
                    var lookahead = new List<string> { segUrl };
                    if (i + 1 < segments.Count)
                    {
                        var nextSeg = segments[i + 1];
                        if (FindDroppedCut(nextSeg.Start, nextSeg.Start + nextSeg.Duration, effectiveCuts) == null &&
                            !nextSeg.PrefixLines.Any(p => p.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase) && IsEncryptedKeyLine(p)))
                        {
                            string nextUrl = decryptLink != null && !string.IsNullOrEmpty(proxyPrefix)
                                ? ProxyLink.Encrypt(nextSeg.ResolvedUri, decryptLink, prefix: [proxyPrefix])
                                : nextSeg.ResolvedUri;
                            lookahead.Add(nextUrl);
                        }
                    }

                    var (resumedUrl, dropNext) = resumeSegmentUrlFactory(firstPlainSegUrl ?? segUrl, lookahead);
                    segUrl = resumedUrl;
                    if (dropNext && lookahead.Count >= 2)
                    {
                        double combinedDur = seg.Duration + segments[i + 1].Duration;
                        for (int pi = 0; pi < seg.PrefixLines.Count; pi++)
                        {
                            if (seg.PrefixLines[pi].StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
                                seg.PrefixLines[pi] = $"#EXTINF:{combinedDur.ToString("0.000", CultureInfo.InvariantCulture)},";
                        }
                        skipNextSeg = true;
                    }
                }

                previousWasDropped = false;
                droppedSegUrls.Clear();

                keptAny = true;
                foreach (var p in seg.PrefixLines)
                {
                    if (p.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
                        activeKeyLine = p;
                    sb.Append(p).Append('\n');
                }
                sb.Append(segUrl).Append('\n');

                if (skipNextSeg)
                    i++;
                continue;
            }

            keptAny = true;

            foreach (var p in seg.PrefixLines)
            {
                if (p.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
                    activeKeyLine = p;
                sb.Append(p).Append('\n');
            }

            sb.Append(segUrl).Append('\n');
        }

        if (hasEndList)
            sb.Append("#EXT-X-ENDLIST\n");

        return new HlsSpliceResult(
            sb.ToString(),
            false,
            segments.Count,
            dropped,
            Math.Round(cursor, 2),
            Math.Round(cutSeconds, 2),
            new List<string>(),
            insertedBumpers);
    }

    public static (string? tempPlaylistPath, double sliceStartSeconds, double totalDurationSeconds) BuildLocalSlicePlaylist(
        string rawPlaylist,
        Uri baseUri,
        bool fromEnd,
        double maxSliceSeconds,
        ProxyLinkModel? decryptLink,
        string? loopbackProxyPrefix)
    {
        var lines = rawPlaylist.Replace("\r\n", "\n").Split('\n');
        var headerLines = new List<string>();
        var segments = new List<HlsSegmentEntry>();
        var pendingPrefix = new List<string>();
        bool seenFirstSegment = false;
        double cursor = 0;
        double pendingDur = -1;

        foreach (var rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase))
                continue;

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                seenFirstSegment = true;
                pendingDur = ParseExtInfDuration(line);
                pendingPrefix.Add(line);
                continue;
            }

            if (line.StartsWith('#'))
            {
                string rewrittenTag = RewriteTagUriAttribute(line, baseUri, decryptLink, loopbackProxyPrefix);
                if (!seenFirstSegment)
                    headerLines.Add(rewrittenTag);
                else
                    pendingPrefix.Add(rewrittenTag);
                continue;
            }

            string resolved = ResolveUri(baseUri, line);
            double dur = pendingDur > 0 ? pendingDur : 0;
            segments.Add(new HlsSegmentEntry(cursor, dur, line, resolved, new List<string>(pendingPrefix)));
            cursor += dur;
            pendingPrefix.Clear();
            pendingDur = -1;
        }

        if (segments.Count == 0)
            return (null, 0, 0);

        List<HlsSegmentEntry> chosen;
        double sliceOffset;

        if (!fromEnd)
        {
            chosen = new List<HlsSegmentEntry>();
            double acc = 0;
            foreach (var seg in segments)
            {
                chosen.Add(seg);
                acc += seg.Duration;
                if (acc >= maxSliceSeconds)
                    break;
            }
            sliceOffset = chosen[0].Start;
        }
        else
        {
            double cutoff = Math.Max(0, cursor - maxSliceSeconds);
            chosen = segments.Where(s => s.Start + s.Duration >= cutoff).ToList();
            if (chosen.Count == 0)
                chosen = segments.TakeLast(1).ToList();
            sliceOffset = chosen[0].Start;
        }

        var sb = new StringBuilder();
        foreach (var h in headerLines)
            sb.Append(h).Append('\n');

        foreach (var seg in chosen)
        {
            foreach (var p in seg.PrefixLines)
                sb.Append(p).Append('\n');

            string segUrl = decryptLink != null && !string.IsNullOrEmpty(loopbackProxyPrefix)
                ? ProxyLink.Encrypt(seg.ResolvedUri, decryptLink, prefix: [loopbackProxyPrefix])
                : IntroAnalyzerService.ToLoopbackUrl(seg.ResolvedUri);

            sb.Append(segUrl).Append('\n');
        }
        sb.Append("#EXT-X-ENDLIST\n");

        string tmpPath = Path.Combine(Path.GetTempPath(), $"introskip_{Guid.NewGuid():N}.m3u8");
        File.WriteAllText(tmpPath, sb.ToString(), new UTF8Encoding(false));
        return (tmpPath, sliceOffset, cursor);
    }

    public static string? PickFirstVariantUrl(string rawMasterPlaylist, Uri baseUri)
    {
        var lines = rawMasterPlaylist.Replace("\r\n", "\n").Split('\n');
        bool nextIsVariant = false;
        foreach (var raw in lines)
        {
            string line = raw.Trim();
            if (string.IsNullOrEmpty(line))
                continue;
            if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                nextIsVariant = true;
                continue;
            }
            if (nextIsVariant && !line.StartsWith('#'))
                return ResolveUri(baseUri, line);
        }

        return null;
    }

    public static double ComputePlaylistDuration(string rawPlaylist)
    {
        if (string.IsNullOrWhiteSpace(rawPlaylist))
            return 0;

        var lines = rawPlaylist.Replace("\r\n", "\n").Split('\n');
        if (lines.Any(l => l.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase)))
            return 0;

        double total = 0;
        foreach (var rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                double d = ParseExtInfDuration(line);
                if (d > 0)
                    total += d;
            }
        }
        return Math.Round(total, 2);
    }

    static HlsSpliceResult RewriteMasterPlaylist(
        string[] lines,
        Uri baseUri,
        ProxyLinkModel? decryptLink,
        string? proxyPrefix,
        string? episodeKeyForVariants,
        string? mediaIdForVariants)
    {
        var sb = new StringBuilder();
        var variants = new List<string>();

        foreach (var rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
                continue;

            if (line.StartsWith('#'))
            {
                sb.Append(RewriteTagUriAttribute(line, baseUri, decryptLink, proxyPrefix)).Append('\n');
                continue;
            }

            string resolved = ResolveUri(baseUri, line);
            variants.Add(resolved);
            if (!string.IsNullOrEmpty(episodeKeyForVariants))
                SkipStore.BindUrl(resolved, episodeKeyForVariants);
            if (!string.IsNullOrEmpty(mediaIdForVariants))
                SkipStore.BindMediaId(resolved, mediaIdForVariants);

            string outUrl = decryptLink != null && !string.IsNullOrEmpty(proxyPrefix)
                ? ProxyLink.Encrypt(resolved, decryptLink, prefix: [proxyPrefix])
                : resolved;

            if (!string.IsNullOrEmpty(episodeKeyForVariants))
                SkipStore.BindUrl(outUrl, episodeKeyForVariants);
            if (!string.IsNullOrEmpty(mediaIdForVariants))
                SkipStore.BindMediaId(outUrl, mediaIdForVariants);

            sb.Append(outUrl).Append('\n');
        }

        return new HlsSpliceResult(sb.ToString(), true, 0, 0, 0, 0, variants);
    }

    public static List<(double start, double end)> BuildEffectiveCuts(
        IReadOnlyList<SkipInterval> intervals,
        double totalDuration,
        IntroSkipConf conf)
        => BuildTypedEffectiveCuts(intervals, totalDuration, conf).Select(c => (c.Start, c.End)).ToList();

    public static List<EffectiveCut> BuildTypedEffectiveCuts(
        IReadOnlyList<SkipInterval> intervals,
        double totalDuration,
        IntroSkipConf conf)
    {
        var cuts = new List<EffectiveCut>();
        if (intervals == null || intervals.Count == 0)
            return cuts;

        double pad = Math.Max(0, conf.boundaryPaddingSeconds);

        foreach (var iv in intervals)
        {
            string t = (iv.type ?? "").ToLowerInvariant();
            bool enabled = t switch
            {
                "op" => conf.skipOpening,
                "ed" => conf.skipEnding,
                "recap" => conf.skipRecap,
                _ => false
            };

            if (!enabled)
                continue;

            double s = iv.start <= 0 ? 0 : iv.start + pad;
            double e = iv.end - pad;

            if (t == "ed" && !conf.leavePostCredits && totalDuration > 0)
                e = totalDuration + 10;

            if (e > s + 2.0)
                cuts.Add(new EffectiveCut(s, e, t));
        }

        return MergeTypedRanges(cuts);
    }

    public static List<BumperSampleBatch> CollectBumperSamples(
        string rawPlaylist,
        Uri baseUri,
        IReadOnlyList<SkipInterval> intervals,
        IntroSkipConf conf)
    {
        var result = new List<BumperSampleBatch>();
        var lines = rawPlaylist.Replace("\r\n", "\n").Split('\n');
        if (lines.Any(l => l.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase)))
            return result;

        var segments = new List<HlsSegmentEntry>();
        var pendingPrefix = new List<string>();
        double cursor = 0;
        double pendingDur = -1;
        string? activeKey = null;

        foreach (var rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase))
                continue;

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                pendingDur = ParseExtInfDuration(line);
                continue;
            }

            if (line.StartsWith('#'))
            {
                if (line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
                    pendingPrefix.Add(RewriteTagUriAttribute(line, baseUri, null, null));
                continue;
            }

            string resolved = ResolveUri(baseUri, line);
            double dur = pendingDur > 0 ? pendingDur : 0;
            segments.Add(new HlsSegmentEntry(cursor, dur, line, resolved, new List<string>(pendingPrefix)));
            cursor += dur;
            pendingPrefix.Clear();
            pendingDur = -1;
        }

        var cuts = BuildTypedEffectiveCuts(intervals, cursor, conf);
        if (cuts.Count == 0)
            return result;

        bool inDrop = false;
        EffectiveCut? curCut = null;
        string? dropKey = null;
        var batch = new List<string>();

        string? firstPlainResolved = null;
        foreach (var seg in segments)
        {
            foreach (var p in seg.PrefixLines)
            {
                if (p.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
                    activeKey = p;
            }

            if (firstPlainResolved == null && !IsEncryptedKeyLine(activeKey))
                firstPlainResolved = seg.ResolvedUri;

            var matched = FindDroppedCut(seg.Start, seg.Start + seg.Duration, cuts);
            if (matched != null)
            {
                if (!inDrop)
                {
                    inDrop = true;
                    curCut = matched;
                    dropKey = activeKey;
                    batch.Clear();
                }
                batch.Add(seg.ResolvedUri);
            }
            else if (inDrop && curCut != null && batch.Count > 0)
            {
                result.Add(new BumperSampleBatch(
                    curCut.Type,
                    curCut.Start,
                    curCut.End,
                    PickSampleSegments(batch, 2),
                    IsEncryptedKeyLine(dropKey) ? dropKey : null,
                    firstPlainResolved));
                inDrop = false;
                batch.Clear();
            }
        }

        return result;
    }

    static EffectiveCut? FindDroppedCut(double segStart, double segEnd, List<EffectiveCut> cuts)
    {
        double segLen = segEnd - segStart;
        if (segLen <= 0 || cuts.Count == 0)
            return null;

        foreach (var c in cuts)
        {
            if (segStart >= c.Start && segEnd <= c.End)
                return c;

            double overlap = Math.Min(segEnd, c.End) - Math.Max(segStart, c.Start);
            if (overlap <= 0)
                continue;

            bool touchesCutStart = segStart < c.Start && segEnd <= c.End;
            if (touchesCutStart && (c.Start - segStart) <= 1.8 && overlap >= segLen * 0.65)
                return c;

            if (segLen > 6.5 && overlap / segLen >= 0.80)
                return c;
        }

        return null;
    }

    static List<EffectiveCut> MergeTypedRanges(List<EffectiveCut> ranges)
    {
        if (ranges.Count <= 1)
            return ranges;

        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<EffectiveCut> { ranges[0] };
        for (int i = 1; i < ranges.Count; i++)
        {
            var last = merged[^1];
            var cur = ranges[i];
            if (cur.Start <= last.End)
                merged[^1] = new EffectiveCut(last.Start, Math.Max(last.End, cur.End), last.Type);
            else
                merged.Add(cur);
        }

        return merged;
    }

    static bool IsEncryptedKeyLine(string? keyLine)
    {
        if (string.IsNullOrWhiteSpace(keyLine))
            return false;
        return !keyLine.Contains("METHOD=NONE", StringComparison.OrdinalIgnoreCase);
    }

    static List<string> PickSampleSegments(List<string> segs, int maxCount)
    {
        if (segs.Count <= maxCount)
            return new List<string>(segs);

        int start = Math.Max(0, (int)(segs.Count * 0.25));
        int take = Math.Min(maxCount, segs.Count - start);
        return segs.GetRange(start, take);
    }

    static double ParseExtInfDuration(string line)
    {
        int colon = line.IndexOf(':');
        if (colon < 0)
            return 0;

        string rest = line[(colon + 1)..];
        int comma = rest.IndexOf(',');
        if (comma >= 0)
            rest = rest[..comma];

        return double.TryParse(rest.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;
    }

    static string ResolveUri(Uri baseUri, string line)
    {
        if (line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return line;

        return new Uri(baseUri, line).AbsoluteUri;
    }

    static string RewriteTagUriAttribute(string line, Uri baseUri, ProxyLinkModel? decryptLink, string? proxyPrefix)
    {
        int idx = line.IndexOf("URI=\"", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return line;

        int valStart = idx + 5;
        int valEnd = line.IndexOf('"', valStart);
        if (valEnd <= valStart)
            return line;

        string rawUri = line[valStart..valEnd];
        string resolved = ResolveUri(baseUri, rawUri);
        string outUri = decryptLink != null && !string.IsNullOrEmpty(proxyPrefix)
            ? ProxyLink.Encrypt(resolved, decryptLink, prefix: [proxyPrefix])
            : resolved;

        return string.Concat(line.AsSpan(0, valStart), outUri, line.AsSpan(valEnd));
    }
}
