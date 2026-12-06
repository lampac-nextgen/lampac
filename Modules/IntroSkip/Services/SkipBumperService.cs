using IntroSkip.Models;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IntroSkip.Services;

public record BlurBumperSource(string Id, string Type, IReadOnlyList<string> SegmentUris, string? KeyLine);

public static class SkipBumperService
{
    static readonly ConcurrentDictionary<string, Task<string?>> InFlight = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, BlurBumperSource> BlurSources = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, string> OverlayPngCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly SemaphoreSlim EncodeGate = new(2, 2);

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

    public static string ComputeSourceId(string episodeKey, string type, IReadOnlyList<string> segmentUris)
    {
        string raw = $"{episodeKey}|{NormalizeType(type)}|{string.Join("|", segmentUris)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant()[..16];
    }

    public static string RegisterBlurSource(string episodeKey, string type, IReadOnlyList<string> segmentUris, string? keyLine, IntroSkipConf conf)
    {
        string normType = NormalizeType(type);
        string id = ComputeSourceId(episodeKey, normType, segmentUris);
        var src = new BlurBumperSource(id, normType, segmentUris.ToList(), keyLine);
        BlurSources[id] = src;

        if (BlurSources.Count > 2000)
        {
            foreach (var k in BlurSources.Keys.Take(400))
                BlurSources.TryRemove(k, out _);
        }

        _ = GetOrBuildBlurBumperAsync(id, conf, CancellationToken.None);
        return id;
    }

    public static Task<string?> GetOrBuildCardBumperAsync(string type, IntroSkipConf conf, CancellationToken ct)
    {
        string normType = NormalizeType(type);
        double dur = ClampDuration(conf);
        int durMs = (int)Math.Round(dur * 1000);
        string dir = EnsureCacheDir(conf);
        string outPath = Path.Combine(dir, $"card_{normType}_{durMs}.ts");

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
        string outPath = Path.Combine(dir, $"blur_{id}_{durMs}.ts");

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
        string outPath = Path.Combine(dir, $"blurf_{hash}.ts");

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
            var blurTask = GetOrBuildBlurBumperAsync(id, conf, ct);
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromMilliseconds(2200));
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
                "-f", "lavfi", "-i", $"color=c=#0b1020:s=640x360:r=24:d={durStr}",
                "-loop", "1", "-t", durStr, "-i", overlayPng,
                "-f", "lavfi", "-t", durStr, "-i", "anullsrc=channel_layout=stereo:sample_rate=48000",
                "-filter_complex", $"[0:v][1:v]overlay=(W-w)/2:(H-h)/2:format=auto,fade=t=in:st=0:d=0.2,fade=t=out:st={fadeOutStart}:d=0.25[v]",
                "-map", "[v]", "-map", "2:a",
                "-c:v", "libx264", "-preset", "ultrafast", "-tune", "stillimage", "-crf", "24",
                "-pix_fmt", "yuv420p", "-g", "24",
                "-c:a", "aac", "-b:a", "96k", "-ar", "48000", "-ac", "2",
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
            foreach (var seg in src.SegmentUris)
            {
                sb.AppendLine("#EXTINF:6.000,");
                sb.AppendLine(IntroAnalyzerService.ToLoopbackUrl(seg));
            }
            sb.AppendLine("#EXT-X-ENDLIST");
            await File.WriteAllTextAsync(tmpM3u8, sb.ToString(), ct).ConfigureAwait(false);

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
            args.AddRange(new[]
            {
                "-t", srcReadDur, "-i", input,
                "-loop", "1", "-t", durStr, "-i", overlayPng,
                "-f", "lavfi", "-t", durStr, "-i", "anullsrc=channel_layout=stereo:sample_rate=48000",
                "-filter_complex",
                $"[0:v]setpts=0.25*(PTS-STARTPTS),fps=24,scale=640:360:force_original_aspect_ratio=decrease,pad=640:360:(ow-iw)/2:(oh-ih)/2:color=#0b1020,boxblur=10:2,eq=brightness=-0.12:saturation=0.85,tpad=stop_mode=clone:stop_duration={durStr},trim=duration={durStr},setpts=PTS-STARTPTS[bg];[bg][1:v]overlay=(W-w)/2:(H-h)/2:format=auto,fade=t=in:st=0:d=0.18,fade=t=out:st={fadeOutStart}:d=0.22[v]",
                "-map", "[v]", "-map", "2:a",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "28",
                "-pix_fmt", "yuv420p", "-g", "24",
                "-c:a", "aac", "-b:a", "96k", "-ar", "48000", "-ac", "2",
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
        string path = Path.Combine(dir, $"overlay_{normType}.png");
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
        const int w = 220;
        const int h = 116;
        byte[] rgba = new byte[w * h * 4];

        (byte r1, byte g1, byte b1, byte r2, byte g2, byte b2) = NormalizeType(type) switch
        {
            "ed" => ((byte)245, (byte)158, (byte)11, (byte)251, (byte)113, (byte)133),
            "recap" => ((byte)16, (byte)185, (byte)129, (byte)56, (byte)189, (byte)248),
            _ => ((byte)129, (byte)140, (byte)248, (byte)56, (byte)189, (byte)248)
        };

        float cx = w * 0.5f;
        float cy = h * 0.5f;
        float pillHalfW = 94f;
        float pillHalfH = 44f;
        float pillR = 24f;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float px = x + 0.5f;
                float py = y + 0.5f;
                float tGrad = Math.Clamp((px - (cx - pillHalfW)) / (2f * pillHalfW), 0f, 1f);
                float ar = r1 + (r2 - r1) * tGrad;
                float ag = g1 + (g2 - g1) * tGrad;
                float ab = b1 + (b2 - b1) * tGrad;

                float dPill = SdRoundedBox(px - cx, py - cy, pillHalfW, pillHalfH, pillR);

                float outR = 0, outG = 0, outB = 0, outA = 0;

                if (dPill < 10f && dPill > 0f)
                {
                    float glow = (1f - dPill / 10f);
                    glow *= glow * 0.28f;
                    BlendOver(ref outR, ref outG, ref outB, ref outA, ar, ag, ab, glow);
                }

                float fillAlpha = SmoothStep(0.8f, -0.8f, dPill) * 0.82f;
                if (fillAlpha > 0f)
                    BlendOver(ref outR, ref outG, ref outB, ref outA, 12f, 17f, 30f, fillAlpha);

                float borderAlpha = SmoothStep(1.6f, 0.2f, Math.Abs(dPill + 0.6f)) * 0.72f;
                if (borderAlpha > 0f)
                    BlendOver(ref outR, ref outG, ref outB, ref outA, ar, ag, ab, borderAlpha);

                float dBar = SdRoundedBox(px - cx, py - (cy + 27f), 54f, 2.2f, 2.2f);
                float barAlpha = SmoothStep(0.8f, -0.8f, dBar) * 0.90f;
                if (barAlpha > 0f)
                    BlendOver(ref outR, ref outG, ref outB, ref outA, ar, ag, ab, barAlpha);

                float iconY = cy - 5f;
                float dTri1 = SdRightTriangle(px, py, cx - 34f, iconY - 16f, cx - 8f, iconY, cx - 34f, iconY + 16f);
                float dTri2 = SdRightTriangle(px, py, cx - 6f, iconY - 16f, cx + 20f, iconY, cx - 6f, iconY + 16f);
                float dSkipBar = SdRoundedBox(px - (cx + 28f), py - iconY, 4.0f, 16f, 2.2f);
                float dIcon = Math.Min(Math.Min(dTri1, dTri2), dSkipBar);

                float iconAlpha = SmoothStep(0.9f, -0.7f, dIcon);
                if (iconAlpha > 0f)
                    BlendOver(ref outR, ref outG, ref outB, ref outA, 248f, 250f, 252f, iconAlpha);

                int idx = (y * w + x) * 4;
                rgba[idx] = (byte)Math.Clamp(Math.Round(outR), 0, 255);
                rgba[idx + 1] = (byte)Math.Clamp(Math.Round(outG), 0, 255);
                rgba[idx + 2] = (byte)Math.Clamp(Math.Round(outB), 0, 255);
                rgba[idx + 3] = (byte)Math.Clamp(Math.Round(outA * 255f), 0, 255);
            }
        }

        return EncodePngRgba(w, h, rgba);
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
}
