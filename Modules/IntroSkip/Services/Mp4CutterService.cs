using IntroSkip.Models;
using Microsoft.AspNetCore.Http;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IntroSkip.Services;

public static class Mp4CutterService
{
    static readonly ConcurrentDictionary<string, Task<string?>> InFlight = new(StringComparer.OrdinalIgnoreCase);

    public static List<(double start, double? end)> BuildKeepSegments(
        IReadOnlyList<SkipInterval> intervals,
        double totalDuration,
        IntroSkipConf conf)
    {
        var cuts = HlsSplicerService.BuildEffectiveCuts(intervals, totalDuration, conf);
        var keep = new List<(double start, double? end)>();
        if (cuts.Count == 0)
            return keep;

        double cursor = 0;
        foreach (var (cStart, cEnd) in cuts)
        {
            if (cStart > cursor + 1.0)
                keep.Add((cursor, cStart));
            cursor = Math.Max(cursor, cEnd);
        }

        if (totalDuration <= 0 || cursor < totalDuration - 1.0)
            keep.Add((cursor, null));

        return keep;
    }

    public static Task<string?> GetOrBuildCutMp4Async(
        string inputPathOrUrl,
        IReadOnlyList<SkipInterval> intervals,
        double totalDuration,
        IntroSkipConf conf,
        CancellationToken ct,
        string? extraHeaders = null)
    {
        var keep = BuildKeepSegments(intervals, totalDuration, conf);
        if (keep.Count == 0)
            return Task.FromResult<string?>(null);

        string cacheDir = string.IsNullOrWhiteSpace(conf.mp4CacheDir) ? "cache/introskip" : conf.mp4CacheDir;
        Directory.CreateDirectory(cacheDir);

        string sig = BuildSignature(inputPathOrUrl, keep);
        string outPath = Path.Combine(cacheDir, sig + ".mp4");
        if (File.Exists(outPath) && new FileInfo(outPath).Length > 0)
        {
            try { File.SetLastWriteTimeUtc(outPath, DateTime.UtcNow); } catch { }
            return Task.FromResult<string?>(outPath);
        }

        return InFlight.GetOrAdd(sig, _ => BuildCutMp4CoreAsync(inputPathOrUrl, keep, outPath, cacheDir, conf, extraHeaders, ct));
    }

    static async Task<string?> BuildCutMp4CoreAsync(
        string inputPathOrUrl,
        List<(double start, double? end)> keep,
        string outPath,
        string cacheDir,
        IntroSkipConf conf,
        string? extraHeaders,
        CancellationToken ct)
    {
        string workDir = Path.Combine(cacheDir, "tmp_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        string ffmpeg = AudioFingerprintService.ResolveFfmpegPath(conf);

        try
        {
            var partFiles = new List<string>(keep.Count);
            for (int i = 0; i < keep.Count; i++)
            {
                var (start, end) = keep[i];
                string partPath = Path.Combine(workDir, $"part_{i:D2}.ts");
                var psi = new ProcessStartInfo
                {
                    FileName = ffmpeg,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-y");
                psi.ArgumentList.Add("-v");
                psi.ArgumentList.Add("error");
                psi.ArgumentList.Add("-nostdin");
                if (!string.IsNullOrEmpty(extraHeaders))
                {
                    psi.ArgumentList.Add("-headers");
                    psi.ArgumentList.Add(extraHeaders);
                }
                if (start > 0)
                {
                    psi.ArgumentList.Add("-ss");
                    psi.ArgumentList.Add(start.ToString("0.###", CultureInfo.InvariantCulture));
                }
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(inputPathOrUrl);
                if (end.HasValue && end.Value > start)
                {
                    psi.ArgumentList.Add("-t");
                    psi.ArgumentList.Add((end.Value - start).ToString("0.###", CultureInfo.InvariantCulture));
                }
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("copy");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("mpegts");
                psi.ArgumentList.Add(partPath);

                if (!await RunProcessAsync(psi, ct).ConfigureAwait(false))
                    return null;

                if (File.Exists(partPath) && new FileInfo(partPath).Length > 0)
                    partFiles.Add(partPath);
            }

            if (partFiles.Count == 0)
                return null;

            string listFile = Path.Combine(workDir, "concat.txt");
            var sb = new StringBuilder();
            foreach (var pf in partFiles)
                sb.Append("file '").Append(pf.Replace("'", "'\\''")).Append("'\n");
            await File.WriteAllTextAsync(listFile, sb.ToString(), ct).ConfigureAwait(false);

            string tmpOut = outPath + ".tmp";
            var concatPsi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            concatPsi.ArgumentList.Add("-y");
            concatPsi.ArgumentList.Add("-v");
            concatPsi.ArgumentList.Add("error");
            concatPsi.ArgumentList.Add("-nostdin");
            concatPsi.ArgumentList.Add("-f");
            concatPsi.ArgumentList.Add("concat");
            concatPsi.ArgumentList.Add("-safe");
            concatPsi.ArgumentList.Add("0");
            concatPsi.ArgumentList.Add("-i");
            concatPsi.ArgumentList.Add(listFile);
            concatPsi.ArgumentList.Add("-c");
            concatPsi.ArgumentList.Add("copy");
            concatPsi.ArgumentList.Add("-movflags");
            concatPsi.ArgumentList.Add("+faststart");
            concatPsi.ArgumentList.Add("-f");
            concatPsi.ArgumentList.Add("mp4");
            concatPsi.ArgumentList.Add(tmpOut);

            if (!await RunProcessAsync(concatPsi, ct).ConfigureAwait(false))
            {
                try { File.Delete(tmpOut); } catch { }
                return null;
            }

            File.Move(tmpOut, outPath, overwrite: true);
            PruneCache(cacheDir, conf);
            return outPath;
        }
        catch
        {
            return null;
        }
        finally
        {
            InFlight.TryRemove(Path.GetFileNameWithoutExtension(outPath), out _);
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    public static async Task ServeFileWithRangeAsync(HttpContext httpContext, string filePath, string headerNote, CancellationToken ct)
    {
        var fi = new FileInfo(filePath);
        long totalLength = fi.Length;
        bool isHead = HttpMethods.IsHead(httpContext.Request.Method);

        httpContext.Response.Headers["accept-ranges"] = "bytes";
        httpContext.Response.Headers["PX-IntroSkip"] = headerNote;
        httpContext.Response.ContentType = "video/mp4";

        if (RangeHeaderValue.TryParse(httpContext.Request.Headers["Range"], out var range) && range.Ranges.Count > 0)
        {
            var r = range.Ranges.First();
            if (!TryResolveByteRange(r, totalLength, out long start, out long end))
            {
                httpContext.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                httpContext.Response.Headers["content-range"] = $"bytes */{totalLength}";
                return;
            }

            long len = end - start + 1;
            httpContext.Response.StatusCode = StatusCodes.Status206PartialContent;
            httpContext.Response.Headers["content-range"] = $"bytes {start}-{end}/{totalLength}";
            httpContext.Response.ContentLength = len;

            if (!isHead)
                await httpContext.Response.SendFileAsync(filePath, start, len, ct).ConfigureAwait(false);
            return;
        }

        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        httpContext.Response.ContentLength = totalLength;
        if (!isHead)
            await httpContext.Response.SendFileAsync(filePath, ct).ConfigureAwait(false);
    }

    static bool TryResolveByteRange(RangeItemHeaderValue item, long totalLength, out long start, out long end)
    {
        start = 0;
        end = -1;
        if (totalLength <= 0)
            return false;

        if (item.From.HasValue)
        {
            start = item.From.Value;
            if (start < 0 || start >= totalLength)
                return false;
            end = item.To.HasValue ? Math.Min(item.To.Value, totalLength - 1) : totalLength - 1;
            return end >= start;
        }

        if (item.To.HasValue)
        {
            if (item.To.Value <= 0)
                return false;
            start = Math.Max(0, totalLength - item.To.Value);
            end = totalLength - 1;
            return true;
        }

        return false;
    }

    static string BuildSignature(string input, List<(double start, double? end)> keep)
    {
        var sb = new StringBuilder(input);
        foreach (var (s, e) in keep)
            sb.Append('|').Append(s.ToString("0.#", CultureInfo.InvariantCulture)).Append('-').Append(e?.ToString("0.#", CultureInfo.InvariantCulture) ?? "end");

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..24].ToLowerInvariant();
    }

    static void PruneCache(string cacheDir, IntroSkipConf conf)
    {
        try
        {
            var files = new DirectoryInfo(cacheDir)
                .GetFiles("*.mp4")
                .OrderBy(f => f.LastWriteTimeUtc)
                .ToList();

            DateTime cutoff = DateTime.UtcNow.AddHours(-Math.Max(1, conf.mp4CacheRetentionHours));
            long maxBytes = (long)(Math.Max(0.5, conf.mp4CacheMaxGb) * 1024 * 1024 * 1024);
            long total = files.Sum(f => f.Length);

            foreach (var f in files)
            {
                if (f.LastWriteTimeUtc < cutoff || total > maxBytes)
                {
                    total -= f.Length;
                    try { f.Delete(); } catch { }
                }
            }
        }
        catch { }
    }

    static async Task<bool> RunProcessAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        using var proc = Process.Start(psi);
        if (proc == null)
            return false;

        try
        {
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            await errTask.ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
            return false;
        }
    }
}
