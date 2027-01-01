using IntroSkip.Models;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IntroSkip.Services;

public record BlurBumperSource(string Id, string Type, IReadOnlyList<string> SegmentUris, string? KeyLine, string? InitSegmentUri = null);
public record ResumeBridgeSource(string Id, string InitSegmentUri, IReadOnlyList<string> SegmentUris);

public static class SkipBumperService
{
    static readonly ConcurrentDictionary<string, Task<string?>> InFlight = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, BlurBumperSource> BlurSources = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, ResumeBridgeSource> ResumeSources = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, byte[]> ResumeCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, string> OverlayPngCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly SemaphoreSlim EncodeGate = new(2, 2);
    static readonly HttpClient TsClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    public static string NormalizeStyle(string? style)
    {
        return (style ?? "").Trim().ToLowerInvariant() switch
        {
            "card" => "card",
            "blur" => "blur",
            _ => "hard"
        };
    }

    public static string NormalizeType(string? type)
    {
        return (type ?? "op").Trim().ToLowerInvariant() switch
        {
            "ed" => "ed",
            "recap" => "recap",
            _ => "op"
        };
    }

    public static double ClampDuration(IntroSkipConf conf)
        => Math.Clamp(conf.transitionDurationSeconds, 1.0, 4.0);

    public static string ComputeSourceId(string episodeKey, string type, double cutStart, double cutEnd)
    {
        int s = (int)Math.Round(cutStart);
        int e = (int)Math.Round(cutEnd);
        string raw = $"{episodeKey.Trim().ToLowerInvariant()}|{NormalizeType(type)}|{s}-{e}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant()[..16];
    }

    public static string RegisterBlurSource(string episodeKey, string type, double cutStart, double cutEnd, IReadOnlyList<string> segmentUris, string? keyLine, IntroSkipConf conf, string? initSegmentUri = null, string? variantTag = null)
    {
        string normType = NormalizeType(type);
        string id = ComputeSourceId(string.IsNullOrEmpty(variantTag) ? episodeKey : $"{episodeKey}|{variantTag}", normType, cutStart, cutEnd);
        var src = new BlurBumperSource(id, normType, segmentUris.ToList(), keyLine, initSegmentUri);
        BlurSources[id] = src;

        if (BlurSources.Count > 2000)
        {
            foreach (var k in BlurSources.Keys.Take(400))
                BlurSources.TryRemove(k, out _);
        }

        _ = GetOrBuildBlurBumperAsync(id, conf, CancellationToken.None);
        return id;
    }

    static readonly ConcurrentDictionary<string, byte> PrewarmedEpisodes = new(StringComparer.OrdinalIgnoreCase);

    public static void EnqueuePrewarm(EpisodeSourceRef? src, EpisodeSkipRecord? rec, IntroSkipConf conf)
    {
        if (src == null || rec == null || rec.disabled || rec.intervals.Count == 0)
            return;
        if (!conf.ShouldCutStream || !conf.cutHls)
            return;

        string? mediaId = SkipStore.ResolveMediaId(src.streamUrl);
        var cuttable = SkipStore.SelectCuttableIntervals(rec, mediaId, rec.durationSeconds, conf);
        if (cuttable.Count == 0)
            return;

        string style = NormalizeStyle(conf.transitionStyle);
        if (style == "hard")
            return;

        foreach (var iv in cuttable)
            _ = GetOrBuildCardBumperAsync(iv.type, conf, CancellationToken.None);

        if (style != "blur")
            return;

        string prewarmKey = $"{src.key}|{mediaId ?? ""}|{cuttable.Count}";
        if (!PrewarmedEpisodes.TryAdd(prewarmKey, 0))
            return;

        if (PrewarmedEpisodes.Count > 2000)
        {
            foreach (var k in PrewarmedEpisodes.Keys.Take(400))
                PrewarmedEpisodes.TryRemove(k, out _);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                string? url = await IntroAnalyzerService.ResolvePlayableUrlAsync(src, cts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(url))
                {
                    PrewarmedEpisodes.TryRemove(prewarmKey, out _);
                    return;
                }

                var fetched = await IntroAnalyzerService.FetchMediaPlaylistForPrewarmAsync(url, cts.Token).ConfigureAwait(false);
                if (fetched == null)
                {
                    PrewarmedEpisodes.TryRemove(prewarmKey, out _);
                    return;
                }

                double playlistDur = HlsSplicerService.ComputePlaylistDuration(fetched.Value.text);
                var verifiedIntervals = SkipStore.SelectCuttableIntervals(rec, SkipStore.ResolveMediaId(url), playlistDur, conf);
                if (verifiedIntervals.Count == 0)
                    return;

                var samples = HlsSplicerService.CollectBumperSamples(fetched.Value.text, fetched.Value.finalUri, verifiedIntervals, conf);
                foreach (var sample in samples)
                {
                    if (sample.SegmentUris.Count > 0)
                        RegisterBlurSource(src.key, sample.Type, sample.CutStart, sample.CutEnd, sample.SegmentUris, sample.KeyLine, conf, sample.InitSegmentUri);
                }
            }
            catch
            {
                PrewarmedEpisodes.TryRemove(prewarmKey, out _);
            }
        });
    }

    public static Task<string?> GetOrBuildCardBumperAsync(string type, IntroSkipConf conf, CancellationToken ct)
    {
        string normType = NormalizeType(type);
        double dur = ClampDuration(conf);
        int durMs = (int)Math.Round(dur * 1000);
        string dir = EnsureCacheDir(conf);
        string outPath = Path.Combine(dir, $"card_v3_{normType}_{durMs}.ts");

        if (File.Exists(outPath) && new FileInfo(outPath).Length > 1024)
            return Task.FromResult<string?>(outPath);

        string flightKey = "card:" + outPath;
        return InFlight.GetOrAdd(flightKey, _ => BuildCardInternalAsync(normType, dur, outPath, conf, ct, flightKey));
    }

    public static Task<string?> GetOrBuildBlurBumperAsync(string id, IntroSkipConf conf, CancellationToken ct)
    {
        if (!BlurSources.TryGetValue(id, out var src) || src.SegmentUris.Count == 0)
            return Task.FromResult<string?>(null);

        double dur = ClampDuration(conf);
        int durMs = (int)Math.Round(dur * 1000);
        string dir = EnsureCacheDir(conf);
        string outPath = Path.Combine(dir, $"blur_v3_{id}_{durMs}.ts");

        if (File.Exists(outPath) && new FileInfo(outPath).Length > 1024)
            return Task.FromResult<string?>(outPath);

        string flightKey = "blur:" + outPath;
        return InFlight.GetOrAdd(flightKey, _ => BuildBlurFromHlsInternalAsync(src, dur, outPath, conf, ct, flightKey));
    }

    public static Task<string?> BuildBlurFromFileAsync(string inputFile, string type, double seekSeconds, IntroSkipConf conf, CancellationToken ct)
    {
        string normType = NormalizeType(type);
        double dur = ClampDuration(conf);
        int durMs = (int)Math.Round(dur * 1000);
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{inputFile}|{normType}|{seekSeconds:0.##}|{durMs}"))).ToLowerInvariant()[..16];
        string dir = EnsureCacheDir(conf);
        string outPath = Path.Combine(dir, $"blurf_v3_{hash}.ts");

        if (File.Exists(outPath) && new FileInfo(outPath).Length > 1024)
            return Task.FromResult<string?>(outPath);

        string flightKey = "blurf:" + outPath;
        return InFlight.GetOrAdd(flightKey, _ => BuildBlurDirectInternalAsync(inputFile, normType, seekSeconds, dur, outPath, conf, ct, flightKey));
    }

    public static async Task<string?> ResolveBumperFileAsync(string style, string type, string? id, IntroSkipConf conf, CancellationToken ct)
    {
        string normStyle = NormalizeStyle(style);
        string normType = NormalizeType(type);

        if (normStyle == "blur" && !string.IsNullOrWhiteSpace(id))
        {
            double dur = ClampDuration(conf);
            int durMs = (int)Math.Round(dur * 1000);
            string directPath = Path.Combine(EnsureCacheDir(conf), $"blur_v3_{id}_{durMs}.ts");
            if (File.Exists(directPath) && new FileInfo(directPath).Length > 1024)
                return directPath;

            var blurTask = GetOrBuildBlurBumperAsync(id, conf, ct);
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromMilliseconds(1200));
            try
            {
                var finished = await Task.WhenAny(blurTask, Task.Delay(Timeout.Infinite, waitCts.Token)).ConfigureAwait(false);
                if (finished == blurTask)
                {
                    string? blurPath = await blurTask.ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(blurPath) && File.Exists(blurPath))
                        return blurPath;
                }
            }
            catch { }
        }

        return await GetOrBuildCardBumperAsync(normType, conf, ct).ConfigureAwait(false);
    }

    static async Task<string?> BuildCardInternalAsync(string type, double dur, string outPath, IntroSkipConf conf, CancellationToken ct, string flightKey)
    {
        await EncodeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(outPath) && new FileInfo(outPath).Length > 1024)
                return outPath;

            string overlayPng = EnsureOverlayPng(type, conf);
            string tmpPath = outPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp.ts";
            string durStr = dur.ToString("0.###", CultureInfo.InvariantCulture);
            string fadeOutStart = Math.Max(0.2, dur - 0.25).ToString("0.###", CultureInfo.InvariantCulture);

            var args = new List<string>
            {
                "-y", "-v", "error", "-nostdin",
                "-f", "lavfi", "-i", $"color=c=#0a0c12:s=1280x720:r=25:d={durStr}",
                "-loop", "1", "-t", durStr, "-i", overlayPng,
                "-f", "lavfi", "-t", durStr, "-i", "anullsrc=channel_layout=stereo:sample_rate=48000",
                "-filter_complex", $"[1:v]scale=-2:108:flags=lanczos[ico];[0:v][ico]overlay=(W-w)/2:(H-h)/2:format=auto,fade=t=in:st=0:d=0.2,fade=t=out:st={fadeOutStart}:d=0.25[v]",
                "-map", "[v]", "-map", "2:a",
                "-c:v", "libx264", "-profile:v", "main", "-level:v", "4.0",
                "-x264-params", "aud=1:sps-id=2:keyint=25:min-keyint=25:bframes=0",
                "-preset", "ultrafast", "-tune", "stillimage", "-crf", "24",
                "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "128k", "-ar", "48000", "-ac", "2",
                "-muxdelay", "0", "-muxpreload", "0",
                "-mpegts_pmt_start_pid", "4095", "-mpegts_start_pid", "256",
                "-t", durStr, "-f", "mpegts", tmpPath
            };

            bool ok = await RunFfmpegAsync(conf, args, ct).ConfigureAwait(false);
            if (!ok || !File.Exists(tmpPath) || new FileInfo(tmpPath).Length < 1024)
            {
                TryDelete(tmpPath);
                return null;
            }

            File.Move(tmpPath, outPath, overwrite: true);
            EnforceCacheBudget(conf);
            return outPath;
        }
        catch
        {
            return null;
        }
        finally
        {
            EncodeGate.Release();
            InFlight.TryRemove(flightKey, out _);
        }
    }

    static async Task<string?> BuildBlurFromHlsInternalAsync(BlurBumperSource src, double dur, string outPath, IntroSkipConf conf, CancellationToken ct, string flightKey)
    {
        string tmpM3u8 = Path.Combine(Path.GetTempPath(), $"introskip_blur_{src.Id}_{Guid.NewGuid():N}.m3u8");
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("#EXTM3U");
            sb.AppendLine("#EXT-X-VERSION:3");
            sb.AppendLine("#EXT-X-TARGETDURATION:15");
            sb.AppendLine("#EXT-X-MEDIA-SEQUENCE:0");
            if (!string.IsNullOrWhiteSpace(src.KeyLine))
                sb.AppendLine(src.KeyLine);
            bool hasInit = !string.IsNullOrWhiteSpace(src.InitSegmentUri) &&
                           !src.SegmentUris.Any(u => string.Equals(u, src.InitSegmentUri, StringComparison.OrdinalIgnoreCase));
            if (hasInit)
            {
                sb.AppendLine("#EXTINF:6.000,");
                sb.AppendLine(IntroAnalyzerService.ToLoopbackUrl(src.InitSegmentUri!));
                sb.AppendLine("#EXT-X-DISCONTINUITY");
            }
            foreach (var seg in src.SegmentUris)
            {
                sb.AppendLine("#EXTINF:6.000,");
                sb.AppendLine(IntroAnalyzerService.ToLoopbackUrl(seg));
            }
            sb.AppendLine("#EXT-X-ENDLIST");
            await File.WriteAllTextAsync(tmpM3u8, sb.ToString(), new UTF8Encoding(false), ct).ConfigureAwait(false);

            var built = await BuildBlurDirectInternalAsync(tmpM3u8, src.Type, hasInit ? 6.0 : 0, dur, outPath, conf, ct, flightKey).ConfigureAwait(false);
            if (built != null || !hasInit)
                return built;

            var sbNoInit = new StringBuilder();
            sbNoInit.AppendLine("#EXTM3U");
            sbNoInit.AppendLine("#EXT-X-VERSION:3");
            sbNoInit.AppendLine("#EXT-X-TARGETDURATION:15");
            sbNoInit.AppendLine("#EXT-X-MEDIA-SEQUENCE:0");
            if (!string.IsNullOrWhiteSpace(src.KeyLine))
                sbNoInit.AppendLine(src.KeyLine);
            foreach (var seg in src.SegmentUris)
            {
                sbNoInit.AppendLine("#EXTINF:6.000,");
                sbNoInit.AppendLine(IntroAnalyzerService.ToLoopbackUrl(seg));
            }
            sbNoInit.AppendLine("#EXT-X-ENDLIST");
            await File.WriteAllTextAsync(tmpM3u8, sbNoInit.ToString(), new UTF8Encoding(false), ct).ConfigureAwait(false);
            return await BuildBlurDirectInternalAsync(tmpM3u8, src.Type, 0, dur, outPath, conf, ct, flightKey).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(tmpM3u8);
        }
    }

    static async Task<string?> BuildBlurDirectInternalAsync(string input, string type, double seekSeconds, double dur, string outPath, IntroSkipConf conf, CancellationToken ct, string flightKey)
    {
        await EncodeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(outPath) && new FileInfo(outPath).Length > 1024)
                return outPath;

            string overlayPng = EnsureOverlayPng(type, conf);
            string tmpPath = outPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp.ts";
            string durStr = dur.ToString("0.###", CultureInfo.InvariantCulture);
            string srcReadDur = (dur * 4.2).ToString("0.###", CultureInfo.InvariantCulture);
            string fadeOutStart = Math.Max(0.2, dur - 0.22).ToString("0.###", CultureInfo.InvariantCulture);

            var args = new List<string>
            {
                "-y", "-v", "error", "-nostdin",
                "-protocol_whitelist", "file,http,https,tcp,tls,crypto"
            };
            if (seekSeconds > 0)
            {
                args.Add("-ss");
                args.Add(seekSeconds.ToString("0.###", CultureInfo.InvariantCulture));
            }
            string filterComplex =
                $"[0:v]setpts=0.25*(PTS-STARTPTS),fps=25,scale=trunc(iw/2)*2:trunc(ih/2)*2,split=2[ref][small];" +
                $"[small]scale=max(64\\,trunc(iw/4/2)*2):max(36\\,trunc(ih/4/2)*2):flags=fast_bilinear,boxblur=6:2[bl];" +
                $"[bl][ref]scale2ref=w=iw:h=ih:flags=bilinear[bg][ref2];[ref2]nullsink;" +
                $"[bg]drawbox=x=0:y=0:w=iw:h=ih:color=black@0.38:t=fill,tpad=stop_mode=clone:stop_duration={durStr},trim=duration={durStr},setpts=PTS-STARTPTS[dark];" +
                $"[1:v][dark]scale2ref=w=max(24\\,trunc(oh*mdar/2)*2):h=max(16\\,trunc(ih*0.14/2)*2):flags=lanczos[ico][dark2];" +
                $"[dark2][ico]overlay=(W-w)/2:(H-h)/2:format=auto,fade=t=in:st=0:d=0.18,fade=t=out:st={fadeOutStart}:d=0.22[v]";

            args.AddRange(new[]
            {
                "-t", srcReadDur, "-i", input,
                "-loop", "1", "-t", durStr, "-i", overlayPng,
                "-f", "lavfi", "-t", durStr, "-i", "anullsrc=channel_layout=stereo:sample_rate=48000",
                "-filter_complex", filterComplex,
                "-map", "[v]", "-map", "2:a",
                "-threads", "2",
                "-c:v", "libx264", "-profile:v", "main", "-level:v", "4.0",
                "-x264-params", "aud=1:sps-id=2:keyint=25:min-keyint=25:bframes=0",
                "-preset", "ultrafast", "-crf", "26",
                "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "128k", "-ar", "48000", "-ac", "2",
                "-muxdelay", "0", "-muxpreload", "0",
                "-mpegts_pmt_start_pid", "4095", "-mpegts_start_pid", "256",
                "-t", durStr, "-f", "mpegts", tmpPath
            });

            bool ok = await RunFfmpegAsync(conf, args, ct).ConfigureAwait(false);
            if (!ok || !File.Exists(tmpPath) || new FileInfo(tmpPath).Length < 1024)
            {
                TryDelete(tmpPath);
                return null;
            }

            File.Move(tmpPath, outPath, overwrite: true);
            EnforceCacheBudget(conf);
            return outPath;
        }
        catch
        {
            return null;
        }
        finally
        {
            EncodeGate.Release();
            InFlight.TryRemove(flightKey, out _);
        }
    }

    static async Task<bool> RunFfmpegAsync(IntroSkipConf conf, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = AudioFingerprintService.ResolveFfmpegPath(conf),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi);
        if (proc == null)
            return false;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            await errTask.ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            return false;
        }
    }

    static string EnsureCacheDir(IntroSkipConf conf)
    {
        string dir = string.IsNullOrWhiteSpace(conf.bumperCacheDir) ? "cache/introskip/bumpers" : conf.bumperCacheDir;
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string EnsureOverlayPng(string type, IntroSkipConf conf)
    {
        string normType = NormalizeType(type);
        string dir = EnsureCacheDir(conf);
        string path = Path.Combine(dir, $"overlay_v2_{normType}.png");
        if (OverlayPngCache.TryGetValue(path, out var cached) && File.Exists(cached))
            return cached;

        if (!File.Exists(path) || new FileInfo(path).Length < 128)
        {
            byte[] png = BuildOverlayPng(normType);
            string tmp = path + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
            File.WriteAllBytes(tmp, png);
            File.Move(tmp, path, overwrite: true);
        }

        OverlayPngCache[path] = path;
        return path;
    }

    public static byte[] BuildOverlayPng(string type)
    {
        const int w = 240;
        const int h = 140;
        byte[] rgba = new byte[w * h * 4];

        float cx = w * 0.5f;
        float cy = h * 0.5f;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float px = x + 0.5f;
                float py = y + 0.5f;

                float dIcon = SdSkipIcon(px, py, cx, cy);
                float dShadow = SdSkipIcon(px, py - 2.5f, cx, cy);

                float outR = 0, outG = 0, outB = 0, outA = 0;

                if (dShadow < 10f)
                {
                    float s = Math.Clamp(1f - Math.Max(0f, dShadow) / 10f, 0f, 1f);
                    float shadowAlpha = s * s * 0.32f;
                    if (shadowAlpha > 0f)
                        BlendOver(ref outR, ref outG, ref outB, ref outA, 0f, 0f, 0f, shadowAlpha);
                }

                float iconAlpha = SmoothStep(1.0f, -0.8f, dIcon) * 0.80f;
                if (iconAlpha > 0f)
                    BlendOver(ref outR, ref outG, ref outB, ref outA, 255f, 255f, 255f, iconAlpha);

                int idx = (y * w + x) * 4;
                rgba[idx] = (byte)Math.Clamp(Math.Round(outR), 0, 255);
                rgba[idx + 1] = (byte)Math.Clamp(Math.Round(outG), 0, 255);
                rgba[idx + 2] = (byte)Math.Clamp(Math.Round(outB), 0, 255);
                rgba[idx + 3] = (byte)Math.Clamp(Math.Round(outA * 255f), 0, 255);
            }
        }

        return EncodePngRgba(w, h, rgba);
    }

    static float SdSkipIcon(float px, float py, float cx, float cy)
    {
        float halfH = 42f;
        float triW = 60f;
        float r = 4f;
        float dTri1 = SdRightTriangle(px, py, cx - 78f, cy - halfH, cx - 78f + triW, cy, cx - 78f, cy + halfH) - r;
        float dTri2 = SdRightTriangle(px, py, cx - 12f, cy - halfH, cx - 12f + triW, cy, cx - 12f, cy + halfH) - r;
        float dBar = SdRoundedBox(px - (cx + 68f), py - cy, 8.5f, halfH + r, 5f);
        return Math.Min(Math.Min(dTri1, dTri2), dBar);
    }

    static void BlendOver(ref float dstR, ref float dstG, ref float dstB, ref float dstA, float srcR, float srcG, float srcB, float srcA)
    {
        float outA = srcA + dstA * (1f - srcA);
        if (outA <= 1e-6f)
            return;
        dstR = (srcR * srcA + dstR * dstA * (1f - srcA)) / outA;
        dstG = (srcG * srcA + dstG * dstA * (1f - srcA)) / outA;
        dstB = (srcB * srcA + dstB * dstA * (1f - srcA)) / outA;
        dstA = outA;
    }

    static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    static float SdRoundedBox(float px, float py, float bx, float by, float r)
    {
        float qx = Math.Abs(px) - bx + r;
        float qy = Math.Abs(py) - by + r;
        float outDist = MathF.Sqrt(Math.Max(qx, 0f) * Math.Max(qx, 0f) + Math.Max(qy, 0f) * Math.Max(qy, 0f));
        return outDist + Math.Min(Math.Max(qx, qy), 0f) - r;
    }

    static float SdRightTriangle(float px, float py, float x0, float y0, float x1, float y1, float x2, float y2)
    {
        float d0 = DistToSegment(px, py, x0, y0, x1, y1);
        float d1 = DistToSegment(px, py, x1, y1, x2, y2);
        float d2 = DistToSegment(px, py, x2, y2, x0, y0);
        float d = Math.Min(d0, Math.Min(d1, d2));

        float c0 = (x1 - x0) * (py - y0) - (y1 - y0) * (px - x0);
        float c1 = (x2 - x1) * (py - y1) - (y2 - y1) * (px - x1);
        float c2 = (x0 - x2) * (py - y2) - (y0 - y2) * (px - x2);
        bool inside = (c0 >= 0 && c1 >= 0 && c2 >= 0) || (c0 <= 0 && c1 <= 0 && c2 <= 0);
        return inside ? -d : d;
    }

    static float DistToSegment(float px, float py, float ax, float ay, float bx, float by)
    {
        float pax = px - ax;
        float pay = py - ay;
        float bax = bx - ax;
        float bay = by - ay;
        float denom = bax * bax + bay * bay;
        float h = denom > 1e-6f ? Math.Clamp((pax * bax + pay * bay) / denom, 0f, 1f) : 0f;
        float dx = pax - bax * h;
        float dy = pay - bay * h;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    static byte[] EncodePngRgba(int width, int height, byte[] rgba)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

        byte[] ihdr = new byte[13];
        WriteBigEndianInt(ihdr, 0, width);
        WriteBigEndianInt(ihdr, 4, height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(ms, "IHDR", ihdr);

        byte[] raw = new byte[height * (1 + width * 4)];
        int rowBytes = width * 4;
        for (int y = 0; y < height; y++)
        {
            raw[y * (rowBytes + 1)] = 0;
            Buffer.BlockCopy(rgba, y * rowBytes, raw, y * (rowBytes + 1) + 1, rowBytes);
        }

        byte[] compressed;
        using (var cms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(cms, CompressionLevel.Fastest, leaveOpen: true))
                zlib.Write(raw, 0, raw.Length);
            compressed = cms.ToArray();
        }

        WriteChunk(ms, "IDAT", compressed);
        WriteChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    static void WriteChunk(Stream s, string type, byte[] data)
    {
        byte[] lenBytes = new byte[4];
        WriteBigEndianInt(lenBytes, 0, data.Length);
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);

        s.Write(lenBytes);
        s.Write(typeBytes);
        s.Write(data);

        uint crc = ComputeCrc32(typeBytes, data);
        byte[] crcBytes = new byte[4];
        WriteBigEndianInt(crcBytes, 0, (int)crc);
        s.Write(crcBytes);
    }

    static void WriteBigEndianInt(byte[] buf, int offset, int value)
    {
        buf[offset] = (byte)((value >> 24) & 0xFF);
        buf[offset + 1] = (byte)((value >> 16) & 0xFF);
        buf[offset + 2] = (byte)((value >> 8) & 0xFF);
        buf[offset + 3] = (byte)(value & 0xFF);
    }

    static readonly uint[] CrcTable = BuildCrcTable();

    static uint[] BuildCrcTable()
    {
        uint[] table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    static uint ComputeCrc32(byte[] typeBytes, byte[] data)
    {
        uint c = 0xFFFFFFFFu;
        for (int i = 0; i < typeBytes.Length; i++)
            c = CrcTable[(c ^ typeBytes[i]) & 0xFF] ^ (c >> 8);
        for (int i = 0; i < data.Length; i++)
            c = CrcTable[(c ^ data[i]) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    static void EnforceCacheBudget(IntroSkipConf conf)
    {
        try
        {
            string dir = EnsureCacheDir(conf);
            long maxBytes = Math.Max(32L, conf.bumperCacheMaxMb) * 1024L * 1024L;
            var files = new DirectoryInfo(dir)
                .GetFiles("blur*.ts")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            long total = 0;
            foreach (var f in files)
            {
                total += f.Length;
                if (total > maxBytes)
                    TryDelete(f.FullName);
            }
        }
        catch { }
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public static string RegisterResumeSource(string episodeKey, string variantTag, string initSegmentUri, IReadOnlyList<string> segmentUris)
    {
        string raw = $"{episodeKey.Trim().ToLowerInvariant()}|{variantTag}|{string.Join("|", segmentUris.Select(SkipStore.BuildMediaId))}";
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant()[..16];
        ResumeSources[id] = new ResumeBridgeSource(id, initSegmentUri, segmentUris.ToList());
        if (ResumeSources.Count > 2000)
        {
            foreach (var k in ResumeSources.Keys.Take(400))
                ResumeSources.TryRemove(k, out _);
        }
        return id;
    }

    public static async Task<byte[]?> ResolveResumeSegmentBytesAsync(string? id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id) || !ResumeSources.TryGetValue(id, out var src) || src.SegmentUris.Count == 0)
            return null;

        if (ResumeCache.TryGetValue(id, out var cached))
            return cached;

        var rawSegments = new List<byte[]>(src.SegmentUris.Count);
        foreach (var uri in src.SegmentUris)
        {
            byte[]? data = await FetchLoopbackBytesAsync(uri, ct).ConfigureAwait(false);
            if (data != null && data.Length >= 188)
                rawSegments.Add(data);
        }

        if (rawSegments.Count == 0)
            return null;

        if (rawSegments[0][0] != 0x47)
            return rawSegments[0];

        int totalLen = rawSegments.Sum(b => (b.Length / 188) * 188);
        byte[] combined = new byte[totalLen];
        int offset = 0;
        foreach (var b in rawSegments)
        {
            int validLen = (b.Length / 188) * 188;
            Buffer.BlockCopy(b, 0, combined, offset, validLen);
            offset += validLen;
        }

        byte[]? initBytes = null;
        if (!string.IsNullOrWhiteSpace(src.InitSegmentUri))
            initBytes = await FetchLoopbackBytesAsync(src.InitSegmentUri, ct).ConfigureAwait(false);

        byte[] aligned = AlignMpegTsToFirstKeyframe(combined, initBytes);
        if (ResumeCache.Count > 48)
        {
            foreach (var k in ResumeCache.Keys.Take(16))
                ResumeCache.TryRemove(k, out _);
        }
        ResumeCache[id] = aligned;
        return aligned;
    }

    static async Task<byte[]?> FetchLoopbackBytesAsync(string url, CancellationToken ct)
    {
        try
        {
            string current = IntroAnalyzerService.ToLoopbackUrl(url);
            for (int hop = 0; hop < 5; hop++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, current);
                req.Headers.TryAddWithoutValidation("X-IntroSkip-Bypass", "1");
                using var resp = await TsClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if ((int)resp.StatusCode is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
                {
                    var loc = resp.Headers.Location;
                    string nextUrl = loc.IsAbsoluteUri ? loc.AbsoluteUri : new Uri(new Uri(current), loc).AbsoluteUri;
                    current = IntroAnalyzerService.ToLoopbackUrl(nextUrl);
                    continue;
                }
                if (!resp.IsSuccessStatusCode)
                    return null;
                return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            }
        }
        catch { }
        return null;
    }

    static byte[] AlignMpegTsToFirstKeyframe(byte[] tsData, byte[]? initTsData)
    {
        (int pmtPid, int videoPid, int audioPid) = ParseMpegTsPids(tsData);
        if (videoPid < 0)
            return tsData;

        var psiPackets = new List<byte[]>();
        CollectPsiPackets(tsData, pmtPid, psiPackets);

        int idrOffset = -1;
        bool hasSpsInIdr = false;
        long idrPts = -1;

        for (int pos = 0; pos <= tsData.Length - 188; pos += 188)
        {
            if (tsData[pos] != 0x47)
                continue;
            bool pusi = (tsData[pos + 1] & 0x40) != 0;
            int pid = ((tsData[pos + 1] & 0x1F) << 8) | tsData[pos + 2];
            if (!pusi || pid != videoPid)
                continue;

            var pes = ExtractVideoPes(tsData, pos, videoPid);
            if (ScanAnnexBNals(pes, out bool foundIdr, out bool foundSps) && foundIdr)
            {
                idrOffset = pos;
                hasSpsInIdr = foundSps;
                idrPts = TryParsePesPts(tsData.AsSpan(pos, 188));
                break;
            }
        }

        if (idrOffset < 0)
            return tsData;

        using var ms = new MemoryStream(tsData.Length - idrOffset + 2048);
        foreach (var p in psiPackets)
            ms.Write(p, 0, 188);

        if (!hasSpsInIdr && initTsData != null && initTsData.Length >= 188)
        {
            byte[]? spsPpsAnnexB = ExtractFirstSpsPpsFromInit(initTsData, videoPid);
            if (spsPpsAnnexB != null && spsPpsAnnexB.Length > 0)
            {
                byte ccBefore = (byte)((tsData[idrOffset + 3] - 1) & 0x0F);
                byte[] spsPkt = BuildFillerVideoPsiPacket(videoPid, ccBefore, spsPpsAnnexB, idrPts);
                ms.Write(spsPkt, 0, 188);
            }
        }

        bool keepAudio = idrPts < 0 || audioPid < 0;
        for (int pos = idrOffset; pos <= tsData.Length - 188; pos += 188)
        {
            if (tsData[pos] != 0x47)
                continue;
            int pid = ((tsData[pos + 1] & 0x1F) << 8) | tsData[pos + 2];
            if (pid == audioPid && !keepAudio)
            {
                bool pusi = (tsData[pos + 1] & 0x40) != 0;
                if (pusi)
                {
                    long apts = TryParsePesPts(tsData.AsSpan(pos, 188));
                    if (apts >= 0 && apts >= idrPts - 3600)
                        keepAudio = true;
                }
                if (!keepAudio)
                    continue;
            }
            ms.Write(tsData, pos, 188);
        }

        return ms.ToArray();
    }

    static (int pmtPid, int videoPid, int audioPid) ParseMpegTsPids(byte[] ts)
    {
        int pmtPid = -1;
        int videoPid = -1;
        int audioPid = -1;

        for (int pos = 0; pos <= ts.Length - 188; pos += 188)
        {
            if (ts[pos] != 0x47)
                continue;
            bool pusi = (ts[pos + 1] & 0x40) != 0;
            int pid = ((ts[pos + 1] & 0x1F) << 8) | ts[pos + 2];
            int afc = (ts[pos + 3] >> 4) & 0x03;
            int pStart = 4 + (afc is 2 or 3 ? 1 + ts[pos + 4] : 0);
            if (afc == 2 || pStart >= 188 || !pusi)
                continue;

            int secStart = pStart + 1 + ts[pos + pStart];
            if (secStart + 8 >= 188)
                continue;

            if (pid == 0 && pmtPid < 0 && ts[pos + secStart] == 0x00)
            {
                int secLen = ((ts[pos + secStart + 1] & 0x0F) << 8) | ts[pos + secStart + 2];
                int end = Math.Min(188, secStart + 3 + secLen - 4);
                for (int k = secStart + 8; k + 3 < end; k += 4)
                {
                    int progNum = (ts[pos + k] << 8) | ts[pos + k + 1];
                    int pPid = ((ts[pos + k + 2] & 0x1F) << 8) | ts[pos + k + 3];
                    if (progNum != 0)
                    {
                        pmtPid = pPid;
                        break;
                    }
                }
            }
            else if (pmtPid >= 0 && pid == pmtPid && ts[pos + secStart] == 0x02)
            {
                int secLen = ((ts[pos + secStart + 1] & 0x0F) << 8) | ts[pos + secStart + 2];
                int progInfoLen = ((ts[pos + secStart + 10] & 0x0F) << 8) | ts[pos + secStart + 11];
                int end = Math.Min(188, secStart + 3 + secLen - 4);
                int k = secStart + 12 + progInfoLen;
                while (k + 4 < end)
                {
                    byte stype = ts[pos + k];
                    int epid = ((ts[pos + k + 1] & 0x1F) << 8) | ts[pos + k + 2];
                    int esLen = ((ts[pos + k + 3] & 0x0F) << 8) | ts[pos + k + 4];
                    if (stype == 0x1B && videoPid < 0)
                        videoPid = epid;
                    else if (stype is 0x0F or 0x11 or 0x03 or 0x04 or 0x81 && audioPid < 0)
                        audioPid = epid;
                    k += 5 + esLen;
                }
                if (videoPid >= 0)
                    break;
            }
        }

        if (videoPid < 0)
            videoPid = 0x100;
        return (pmtPid, videoPid, audioPid);
    }

    static void CollectPsiPackets(byte[] ts, int pmtPid, List<byte[]> list)
    {
        bool gotPat = false;
        bool gotPmt = pmtPid < 0;
        for (int pos = 0; pos <= ts.Length - 188 && (!gotPat || !gotPmt); pos += 188)
        {
            if (ts[pos] != 0x47)
                continue;
            bool pusi = (ts[pos + 1] & 0x40) != 0;
            int pid = ((ts[pos + 1] & 0x1F) << 8) | ts[pos + 2];
            if (!pusi)
                continue;
            if (pid == 0 && !gotPat)
            {
                byte[] pkt = new byte[188];
                Buffer.BlockCopy(ts, pos, pkt, 0, 188);
                list.Add(pkt);
                gotPat = true;
            }
            else if (pid == pmtPid && !gotPmt)
            {
                byte[] pkt = new byte[188];
                Buffer.BlockCopy(ts, pos, pkt, 0, 188);
                list.Add(pkt);
                gotPmt = true;
            }
        }
    }

    static byte[] ExtractVideoPes(byte[] ts, int startPos, int videoPid)
    {
        using var ms = new MemoryStream(8192);
        for (int pos = startPos; pos <= ts.Length - 188; pos += 188)
        {
            if (ts[pos] != 0x47)
                continue;
            int pid = ((ts[pos + 1] & 0x1F) << 8) | ts[pos + 2];
            if (pid != videoPid)
                continue;
            bool pusi = (ts[pos + 1] & 0x40) != 0;
            if (pos > startPos && pusi)
                break;
            int afc = (ts[pos + 3] >> 4) & 0x03;
            int pStart = 4 + (afc is 2 or 3 ? 1 + ts[pos + 4] : 0);
            if (afc != 2 && pStart < 188)
                ms.Write(ts, pos + pStart, 188 - pStart);
            if (ms.Length > 65536)
                break;
        }
        return ms.ToArray();
    }

    static bool ScanAnnexBNals(ReadOnlySpan<byte> pes, out bool foundIdr, out bool foundSps)
    {
        foundIdr = false;
        foundSps = false;
        int offset = 0;
        if (pes.Length >= 9 && pes[0] == 0 && pes[1] == 0 && pes[2] == 1)
            offset = Math.Min(pes.Length, 9 + pes[8]);

        for (int i = offset; i <= pes.Length - 4; i++)
        {
            if (pes[i] == 0 && pes[i + 1] == 0 && pes[i + 2] == 1)
            {
                int nalType = pes[i + 3] & 0x1F;
                if (nalType == 7)
                    foundSps = true;
                else if (nalType == 5)
                    foundIdr = true;
                if (foundIdr && foundSps)
                    return true;
            }
        }
        return foundIdr || foundSps;
    }

    static byte[]? ExtractFirstSpsPpsFromInit(byte[] initTs, int videoPid)
    {
        for (int pos = 0; pos <= initTs.Length - 188; pos += 188)
        {
            if (initTs[pos] != 0x47)
                continue;
            bool pusi = (initTs[pos + 1] & 0x40) != 0;
            int pid = ((initTs[pos + 1] & 0x1F) << 8) | initTs[pos + 2];
            if (!pusi || pid != videoPid)
                continue;

            var pes = ExtractVideoPes(initTs, pos, videoPid);
            int offset = (pes.Length >= 9 && pes[0] == 0 && pes[1] == 0 && pes[2] == 1) ? 9 + pes[8] : 0;
            using var outNals = new MemoryStream(128);
            int i = offset;
            while (i <= pes.Length - 4)
            {
                int sc = FindStartCode(pes, i);
                if (sc < 0)
                    break;
                int hdrIdx = pes[sc + 2] == 1 ? sc + 3 : sc + 4;
                if (hdrIdx >= pes.Length)
                    break;
                int nextSc = FindStartCode(pes, hdrIdx);
                int nalEnd = nextSc >= 0 ? nextSc : pes.Length;
                int nalType = pes[hdrIdx] & 0x1F;
                if (nalType is 7 or 8)
                {
                    outNals.Write(new byte[] { 0, 0, 0, 1 });
                    outNals.Write(pes, hdrIdx, nalEnd - hdrIdx);
                }
                i = nalEnd;
            }
            if (outNals.Length > 0 && outNals.Length <= 140)
                return outNals.ToArray();
        }
        return null;
    }

    static int FindStartCode(byte[] buf, int from)
    {
        for (int i = from; i <= buf.Length - 4; i++)
        {
            if (buf[i] == 0 && buf[i + 1] == 0)
            {
                if (buf[i + 2] == 1)
                    return i;
                if (buf[i + 2] == 0 && buf[i + 3] == 1)
                    return i;
            }
        }
        return -1;
    }

    static byte[] BuildFillerVideoPsiPacket(int videoPid, byte cc, byte[] annexBSpsPps, long pts)
    {
        long safePts = pts >= 0 ? pts : 0;
        byte[] pesHdr = new byte[14];
        pesHdr[0] = 0x00; pesHdr[1] = 0x00; pesHdr[2] = 0x01;
        pesHdr[3] = 0xE0;
        pesHdr[6] = 0x80;
        pesHdr[7] = 0x80;
        pesHdr[8] = 0x05;
        pesHdr[9] = (byte)(0x21 | (((safePts >> 30) & 0x07) << 1));
        pesHdr[10] = (byte)((safePts >> 22) & 0xFF);
        pesHdr[11] = (byte)(0x01 | (((safePts >> 15) & 0x7F) << 1));
        pesHdr[12] = (byte)((safePts >> 7) & 0xFF);
        pesHdr[13] = (byte)(0x01 | ((safePts & 0x7F) << 1));

        int payloadLen = pesHdr.Length + annexBSpsPps.Length;
        byte[] pkt = new byte[188];
        pkt[0] = 0x47;
        pkt[1] = (byte)(0x40 | ((videoPid >> 8) & 0x1F));
        pkt[2] = (byte)(videoPid & 0xFF);
        int stuff = 184 - payloadLen;
        if (stuff > 0)
        {
            pkt[3] = (byte)(0x30 | (cc & 0x0F));
            pkt[4] = (byte)(stuff - 1);
            if (stuff >= 2)
            {
                pkt[5] = 0x00;
                for (int s = 6; s < 4 + stuff; s++)
                    pkt[s] = 0xFF;
            }
            Buffer.BlockCopy(pesHdr, 0, pkt, 4 + stuff, pesHdr.Length);
            Buffer.BlockCopy(annexBSpsPps, 0, pkt, 4 + stuff + pesHdr.Length, annexBSpsPps.Length);
        }
        else
        {
            pkt[3] = (byte)(0x10 | (cc & 0x0F));
            Buffer.BlockCopy(pesHdr, 0, pkt, 4, pesHdr.Length);
            Buffer.BlockCopy(annexBSpsPps, 0, pkt, 4 + pesHdr.Length, Math.Min(184 - pesHdr.Length, annexBSpsPps.Length));
        }
        return pkt;
    }

    static long TryParsePesPts(ReadOnlySpan<byte> pkt)
    {
        int afc = (pkt[3] >> 4) & 0x03;
        int pos = 4 + (afc is 2 or 3 ? 1 + pkt[4] : 0);
        if (afc == 2 || pos + 14 > 188)
            return -1;
        var p = pkt[pos..];
        if (p[0] == 0 && p[1] == 0 && p[2] == 1 && (p[7] & 0x80) != 0)
        {
            return (((long)(p[9] >> 1) & 0x07) << 30) |
                   ((long)p[10] << 22) |
                   (((long)(p[11] >> 1) & 0x7F) << 15) |
                   ((long)p[12] << 7) |
                   ((long)(p[13] >> 1) & 0x7F);
        }
        return -1;
    }
}
