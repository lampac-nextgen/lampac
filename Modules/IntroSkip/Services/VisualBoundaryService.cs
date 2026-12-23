using IntroSkip.Models;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace IntroSkip.Services;

public static class VisualBoundaryService
{
    public const int Width = 32;
    public const int Height = 18;
    public const int FrameBytes = Width * Height;
    public const int Fps = 4;

    const int LagSlack = 3;
    const int MaxGapSeconds = 2;
    const double SecondThreshold = 0.6;
    const double SnapToStartSeconds = 2.0;

    public static async Task<byte[]?> ExtractFramesAsync(string input, double durationSeconds, IntroSkipConf conf, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = AudioFingerprintService.ResolveFfmpegPath(conf),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        void Add(params string[] args)
        {
            foreach (string a in args)
                psi.ArgumentList.Add(a);
        }

        Add("-v", "error", "-nostdin", "-protocol_whitelist", "file,http,https,tcp,tls,crypto");
        if (input.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            Add("-headers", "X-IntroSkip-Bypass: 1\r\n");
        Add("-i", input,
            "-t", durationSeconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-map", "0:v:0", "-an", "-sn", "-dn",
            "-vf", $"fps={Fps},scale={Width}:{Height}:flags=area,format=gray",
            "-f", "rawvideo", "pipe:1");

        using var proc = Process.Start(psi);
        if (proc == null)
            return null;

        try
        {
            using var ms = new MemoryStream();
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.StandardOutput.BaseStream.CopyToAsync(ms, ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            await stderrTask.ConfigureAwait(false);
            return ms.Length >= FrameBytes * Fps ? ms.ToArray() : null;
        }
        catch
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
            return null;
        }
    }

    public static FingerprintMatch Extend(byte[] framesA, byte[] framesB, FingerprintMatch match)
    {
        double lag = match.StartB - match.StartA;
        int lagFrames = (int)Math.Round(lag * Fps);
        int secondsA = framesA.Length / FrameBytes / Fps;

        int start = (int)Math.Ceiling(match.StartA);
        int gap = 0;
        for (int s = start - 1; s >= 0 && gap <= MaxGapSeconds; s--)
        {
            if (SecondSimilarity(framesA, framesB, s, lagFrames) >= SecondThreshold)
            {
                start = s;
                gap = 0;
            }
            else
            {
                gap++;
            }
        }

        int end = (int)Math.Floor(match.EndA);
        gap = 0;
        for (int s = end; s < secondsA && gap <= MaxGapSeconds; s++)
        {
            if (SecondSimilarity(framesA, framesB, s, lagFrames) >= SecondThreshold)
            {
                end = s + 1;
                gap = 0;
            }
            else
            {
                gap++;
            }
        }

        double startA = Math.Min(match.StartA, start);
        double endA = Math.Max(match.EndA, end);
        double startB = Math.Max(0, startA + lag);
        if (startA <= SnapToStartSeconds && startB <= SnapToStartSeconds)
            startA = startB = 0;

        return match with
        {
            StartA = Math.Round(startA, 2),
            EndA = Math.Round(endA, 2),
            StartB = Math.Round(startB, 2),
            EndB = Math.Round(endA + lag, 2)
        };
    }

    static double SecondSimilarity(byte[] a, byte[] b, int second, int lagFrames)
    {
        int countA = a.Length / FrameBytes;
        int countB = b.Length / FrameBytes;
        double sum = 0;
        int n = 0;

        for (int i = second * Fps; i < (second + 1) * Fps && i < countA; i++)
        {
            double best = -1;
            for (int d = -LagSlack; d <= LagSlack; d++)
            {
                int j = i + lagFrames + d;
                if (j >= 0 && j < countB)
                    best = Math.Max(best, FrameSimilarity(a.AsSpan(i * FrameBytes, FrameBytes), b.AsSpan(j * FrameBytes, FrameBytes)));
            }
            sum += best;
            n++;
        }

        return n > 0 ? sum / n : -1;
    }

    static double FrameSimilarity(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        double sumA = 0, sumB = 0, sumAA = 0, sumBB = 0, sumAB = 0;
        for (int i = 0; i < a.Length; i++)
        {
            double x = a[i], y = b[i];
            sumA += x;
            sumB += y;
            sumAA += x * x;
            sumBB += y * y;
            sumAB += x * y;
        }

        double n = a.Length;
        double meanA = sumA / n, meanB = sumB / n;
        double stdA = Math.Sqrt(Math.Max(0, sumAA / n - meanA * meanA));
        double stdB = Math.Sqrt(Math.Max(0, sumBB / n - meanB * meanB));

        if (stdA < 4 && stdB < 4)
            return Math.Abs(meanA - meanB) < 12 ? 1 : 0;
        if (Math.Min(stdA, stdB) < 2)
            return 0;

        return (sumAB / n - meanA * meanB) / (stdA * stdB);
    }
}
