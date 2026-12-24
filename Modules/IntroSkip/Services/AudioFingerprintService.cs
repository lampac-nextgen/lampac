using IntroSkip.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace IntroSkip.Services;

public record AudioFingerprintData(float[] Features, float[] Rms, int BandCount, double FrameDurationSeconds)
{
    public int FrameCount => Rms.Length;
}

public record FingerprintMatch(double StartA, double EndA, double StartB, double EndB, double Confidence);

public static class AudioFingerprintService
{
    public const int SampleRate = 8000;
    public const int FrameSize = 1024;
    public const int HopSize = 1024;
    public const double FrameDuration = (double)HopSize / SampleRate;
    public const int DefaultBandCount = 24;

    static readonly float[] HannWindow = BuildHannWindow(FrameSize);
    static readonly int[] BandBins = BuildLogBandBins(FrameSize, SampleRate, 150.0, 3800.0, DefaultBandCount);

    public static string ResolveFfmpegPath(IntroSkipConf conf)
    {
        if (!string.IsNullOrWhiteSpace(conf.ffmpegPath) && File.Exists(conf.ffmpegPath))
            return conf.ffmpegPath;

        foreach (var candidate in new[] { "data/ffmpeg", "/lampac/data/ffmpeg", "/usr/bin/ffmpeg", "/opt/homebrew/bin/ffmpeg" })
        {
            if (File.Exists(candidate))
                return candidate;
        }

        return "ffmpeg";
    }

    public static string ResolveFfprobePath(IntroSkipConf conf)
    {
        if (!string.IsNullOrWhiteSpace(conf.ffprobePath) && File.Exists(conf.ffprobePath))
            return conf.ffprobePath;

        foreach (var candidate in new[] { "data/ffprobe", "/lampac/data/ffprobe", "/usr/bin/ffprobe", "/opt/homebrew/bin/ffprobe" })
        {
            if (File.Exists(candidate))
                return candidate;
        }

        return "ffprobe";
    }

    public static async Task<double> ProbeDurationAsync(string inputUrl, IntroSkipConf conf, CancellationToken ct)
    {
        string ffprobe = ResolveFfprobePath(conf);
        var psi = new ProcessStartInfo
        {
            FileName = ffprobe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        if (inputUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            inputUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add("-headers");
            psi.ArgumentList.Add("X-IntroSkip-Bypass: 1\r\n");
        }
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("format=duration");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
        psi.ArgumentList.Add(inputUrl);

        using var proc = Process.Start(psi);
        if (proc == null)
            return 0;

        try
        {
            string output = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dur) && dur > 0)
                return dur;
        }
        catch
        {
            TryKill(proc);
        }

        return 0;
    }

    public static async Task<AudioFingerprintData?> ExtractFingerprintFromUrlAsync(
        string inputPathOrUrl,
        double startSeconds,
        double durationSeconds,
        bool fromEnd,
        IntroSkipConf conf,
        CancellationToken ct)
    {
        string ffmpeg = ResolveFfmpegPath(conf);
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-protocol_whitelist");
        psi.ArgumentList.Add("file,http,https,tcp,tls,crypto");
        if (inputPathOrUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            inputPathOrUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add("-headers");
            psi.ArgumentList.Add("X-IntroSkip-Bypass: 1\r\n");
        }

        if (fromEnd && durationSeconds > 0)
        {
            psi.ArgumentList.Add("-sseof");
            psi.ArgumentList.Add((-durationSeconds).ToString("0.###", CultureInfo.InvariantCulture));
        }
        else if (startSeconds > 0)
        {
            psi.ArgumentList.Add("-ss");
            psi.ArgumentList.Add(startSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        }

        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(inputPathOrUrl);

        if (!fromEnd && durationSeconds > 0)
        {
            psi.ArgumentList.Add("-t");
            psi.ArgumentList.Add(durationSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        }

        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-sn");
        psi.ArgumentList.Add("-dn");
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add(SampleRate.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("s16le");
        psi.ArgumentList.Add("pipe:1");

        using var proc = Process.Start(psi);
        if (proc == null)
            return null;

        try
        {
            using var ms = new MemoryStream(capacity: (int)(durationSeconds * SampleRate * 2) + 65536);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.StandardOutput.BaseStream.CopyToAsync(ms, ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            await stderrTask.ConfigureAwait(false);

            byte[] pcm = ms.ToArray();
            if (pcm.Length < FrameSize * 2 * 4)
                return null;

            return ComputeFingerprintFromPcm16(pcm);
        }
        catch
        {
            TryKill(proc);
            return null;
        }
    }

    public static AudioFingerprintData ComputeFingerprintFromPcm16(ReadOnlySpan<byte> pcm16)
    {
        int sampleCount = pcm16.Length / 2;
        float[] samples = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            short s = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            samples[i] = s / 32768f;
        }

        return ComputeFingerprint(samples);
    }

    public static AudioFingerprintData ComputeFingerprint(ReadOnlySpan<float> samples)
    {
        int frameCount = samples.Length >= FrameSize
            ? 1 + (samples.Length - FrameSize) / HopSize
            : 0;

        if (frameCount <= 1)
            return new AudioFingerprintData(Array.Empty<float>(), Array.Empty<float>(), DefaultBandCount, FrameDuration);

        const int bands = DefaultBandCount;
        float[] features = new float[frameCount * bands];
        float[] rms = new float[frameCount];
        double[] re = new double[FrameSize];
        double[] im = new double[FrameSize];
        double[] bandPsd = new double[bands];
        double[] logBand = new double[bands];

        for (int f = 0; f < frameCount; f++)
        {
            int offset = f * HopSize;
            double sumSq = 0;
            for (int n = 0; n < FrameSize; n++)
            {
                float x = samples[offset + n];
                sumSq += x * x;
                re[n] = x * HannWindow[n];
                im[n] = 0;
            }

            float frameRms = (float)Math.Sqrt(sumSq / FrameSize);
            rms[f] = frameRms;
            if (frameRms < 1e-4f)
                continue;

            FftInPlace(re, im);

            double meanPsd = 0;
            for (int b = 0; b < bands; b++)
            {
                int lo = BandBins[b];
                int hi = BandBins[b + 1];
                int width = Math.Max(1, hi - lo);
                double energy = 0;
                for (int k = lo; k < hi; k++)
                    energy += re[k] * re[k] + im[k] * im[k];
                double psd = energy / width;
                bandPsd[b] = psd;
                meanPsd += psd;
            }

            meanPsd /= bands;
            if (meanPsd <= 1e-12)
                continue;

            double meanLog = 0;
            for (int b = 0; b < bands; b++)
            {
                double v = Math.Log(bandPsd[b] / meanPsd + 0.02);
                logBand[b] = v;
                meanLog += v;
            }
            meanLog /= bands;

            double normSq = 0;
            for (int b = 0; b < bands; b++)
            {
                double d = logBand[b] - meanLog;
                logBand[b] = d;
                normSq += d * d;
            }

            if (normSq <= 1e-9)
                continue;

            double invNorm = 1.0 / Math.Sqrt(normSq);
            int dst = f * bands;
            for (int b = 0; b < bands; b++)
                features[dst + b] = (float)(logBand[b] * invNorm);
        }

        return new AudioFingerprintData(features, rms, bands, FrameDuration);
    }

    public static FingerprintMatch? FindBestMatch(
        AudioFingerprintData fpA,
        AudioFingerprintData fpB,
        double minSeconds,
        double maxSeconds,
        double similarityThreshold = 0.72)
    {
        int lenA = fpA.FrameCount;
        int lenB = fpB.FrameCount;
        int bands = fpA.BandCount;
        if (bands <= 0 || bands != fpB.BandCount)
            return null;

        int minFrames = Math.Max(4, (int)Math.Floor(minSeconds / fpA.FrameDurationSeconds));
        int maxFrames = Math.Max(minFrames, (int)Math.Ceiling(maxSeconds / fpA.FrameDurationSeconds));

        if (lenA < minFrames + 2 || lenB < minFrames + 2)
            return null;

        int smoothWindow = Math.Max(5, (int)Math.Round(2.0 / fpA.FrameDurationSeconds));
        int maxGapFrames = Math.Max(4, (int)Math.Round(2.5 / fpA.FrameDurationSeconds));
        const float silenceRms = 0.004f;

        int maxLag = lenB - minFrames;
        int minLag = -(lenA - minFrames);

        const int coarseStride = 3;
        int coarseWin = Math.Max(3, minFrames / coarseStride);
        double coarseFloor = Math.Max(0.35, similarityThreshold - 0.18);
        var topLags = new List<(int lag, double peak)>(64);
        double[] coarseRing = new double[coarseWin];

        for (int lag = minLag; lag <= maxLag; lag++)
        {
            int startI = Math.Max(0, -lag);
            int endI = Math.Min(lenA - 1, lenB - 1 - lag);
            int span = endI - startI + 1;
            if (span < minFrames)
                continue;

            int samples = 0;
            double winSum = 0;
            double peak = -1;
            int activeCount = 0;

            for (int k = 0; k < span; k += coarseStride)
            {
                int i = startI + k;
                int j = i + lag;
                double sim;
                if (fpA.Rms[i] < silenceRms && fpB.Rms[j] < silenceRms)
                {
                    sim = 0.0;
                }
                else
                {
                    activeCount++;
                    sim = DotProduct(fpA.Features, i * bands, fpB.Features, j * bands, bands);
                }

                int slot = samples % coarseWin;
                if (samples >= coarseWin)
                    winSum -= coarseRing[slot];
                coarseRing[slot] = sim;
                winSum += sim;
                samples++;

                if (samples >= coarseWin)
                {
                    double avg = winSum / coarseWin;
                    if (avg > peak)
                        peak = avg;
                }
            }

            if (activeCount >= coarseWin / 2 && peak >= coarseFloor)
                topLags.Add((lag, peak));
        }

        if (topLags.Count == 0)
            return null;

        topLags.Sort((a, b) => b.peak.CompareTo(a.peak));

        var candidateLags = new HashSet<int>();
        int take = Math.Min(40, topLags.Count);
        for (int t = 0; t < take; t++)
        {
            int lag = topLags[t].lag;
            for (int d = -1; d <= 1; d++)
            {
                int l = lag + d;
                if (l >= minLag && l <= maxLag)
                    candidateLags.Add(l);
            }
        }

        FingerprintMatch? best = null;
        double bestScore = 0;
        double[] diagSim = new double[Math.Max(lenA, lenB)];
        bool[] diagActive = new bool[Math.Max(lenA, lenB)];
        int subMinFrames = Math.Max(4, (int)Math.Floor(5.0 / fpA.FrameDurationSeconds));
        int maxBridgeFrames = Math.Max(maxGapFrames, (int)Math.Round(6.0 / fpA.FrameDurationSeconds));
        var lagRuns = new List<(int start, int end)>(8);

        foreach (int lag in candidateLags)
        {
            int startI = Math.Max(0, -lag);
            int endI = Math.Min(lenA - 1, lenB - 1 - lag);
            int span = endI - startI + 1;
            if (span < minFrames)
                continue;

            int activeTotal = 0;
            for (int k = 0; k < span; k++)
            {
                int i = startI + k;
                int j = i + lag;
                bool silent = fpA.Rms[i] < silenceRms && fpB.Rms[j] < silenceRms;
                diagActive[k] = !silent;
                if (silent)
                {
                    diagSim[k] = 0.0;
                }
                else
                {
                    activeTotal++;
                    diagSim[k] = DotProduct(fpA.Features, i * bands, fpB.Features, j * bands, bands);
                }
            }

            if (activeTotal < minFrames / 2)
                continue;

            lagRuns.Clear();
            double winSum = 0;
            int winActive = 0;
            int runStart = -1;
            int runLastGood = -1;
            int gap = 0;

            void CollectSubRun(int rs, int re)
            {
                while (rs < re && (!diagActive[rs] || diagSim[rs] < similarityThreshold - 0.08))
                    rs++;
                while (re > rs && (!diagActive[re] || diagSim[re] < similarityThreshold - 0.08))
                    re--;

                int len = re - rs + 1;
                if (len < subMinFrames)
                    return;

                double sum = 0;
                int act = 0;
                for (int m = rs; m <= re; m++)
                {
                    if (diagActive[m])
                    {
                        sum += diagSim[m];
                        act++;
                    }
                }

                if (act >= subMinFrames * 0.6 && sum / act >= similarityThreshold)
                    lagRuns.Add((rs, re));
            }

            for (int k = 0; k < span; k++)
            {
                if (diagActive[k])
                {
                    winSum += diagSim[k];
                    winActive++;
                }

                if (k >= smoothWindow)
                {
                    int old = k - smoothWindow;
                    if (diagActive[old])
                    {
                        winSum -= diagSim[old];
                        winActive--;
                    }
                }

                double avg = winActive >= smoothWindow / 2 ? winSum / winActive : 0.0;
                bool isGood = k >= smoothWindow - 1 && avg >= similarityThreshold;

                if (isGood)
                {
                    if (runStart < 0)
                        runStart = Math.Max(0, k - smoothWindow + 1);
                    runLastGood = k;
                    gap = 0;
                }
                else if (runStart >= 0)
                {
                    gap++;
                    if (gap > maxGapFrames || k == span - 1)
                    {
                        CollectSubRun(runStart, runLastGood);
                        EvaluateCandidate(
                            fpA, fpB, bands,
                            runStart, runLastGood, startI, lag, minFrames, maxFrames,
                            diagSim, diagActive, fpA.FrameDurationSeconds, similarityThreshold,
                            ref best, ref bestScore);
                        runStart = -1;
                        runLastGood = -1;
                        gap = 0;
                    }
                }
            }

            if (runStart >= 0)
            {
                CollectSubRun(runStart, runLastGood);
                EvaluateCandidate(
                    fpA, fpB, bands,
                    runStart, runLastGood, startI, lag, minFrames, maxFrames,
                    diagSim, diagActive, fpA.FrameDurationSeconds, similarityThreshold,
                    ref best, ref bestScore);
            }

            if (lagRuns.Count >= 2)
            {
                int mStart = lagRuns[0].start;
                int mEnd = lagRuns[0].end;
                for (int r = 1; r < lagRuns.Count; r++)
                {
                    var cur = lagRuns[r];
                    if (cur.start - mEnd <= maxBridgeFrames && (cur.end - mStart + 1) <= maxFrames)
                    {
                        mEnd = cur.end;
                        EvaluateCandidate(
                            fpA, fpB, bands,
                            mStart, mEnd, startI, lag, minFrames, maxFrames,
                            diagSim, diagActive, fpA.FrameDurationSeconds, similarityThreshold,
                            ref best, ref bestScore);
                    }
                    else
                    {
                        mStart = cur.start;
                        mEnd = cur.end;
                    }
                }
            }
        }

        return best;
    }

    static void EvaluateCandidate(
        AudioFingerprintData fpA,
        AudioFingerprintData fpB,
        int bands,
        int runStart,
        int runEnd,
        int startI,
        int lag,
        int minFrames,
        int maxFrames,
        double[] diagSim,
        bool[] diagActive,
        double frameDur,
        double threshold,
        ref FingerprintMatch? best,
        ref double bestScore)
    {
        while (runStart < runEnd && (!diagActive[runStart] || diagSim[runStart] < threshold - 0.08))
            runStart++;
        while (runEnd > runStart && (!diagActive[runEnd] || diagSim[runEnd] < threshold - 0.08))
            runEnd--;

        int frames = runEnd - runStart + 1;
        if (frames < minFrames || frames > maxFrames)
            return;

        double simSum = 0;
        int active = 0;
        for (int m = runStart; m <= runEnd; m++)
        {
            if (diagActive[m])
            {
                simSum += diagSim[m];
                active++;
            }
        }

        if (active < minFrames * 0.6)
            return;

        double confidence = simSum / active;
        if (confidence < threshold)
            return;

        int a0 = startI + runStart;
        int b0 = a0 + lag;
        int[] shifts = { Math.Max(7, frames / 5), Math.Max(13, frames / 3), Math.Max(19, frames / 2) };
        double ctrlSum = 0;
        int ctrlCount = 0;
        for (int s = 0; s < shifts.Length; s++)
        {
            int shift = shifts[s];
            for (int k = 0; k < frames; k += 2)
            {
                if (!diagActive[runStart + k])
                    continue;
                int ia = a0 + k;
                int jb = b0 + (k + shift) % frames;
                ctrlSum += DotProduct(fpA.Features, ia * bands, fpB.Features, jb * bands, bands);
                ctrlCount++;
            }
        }

        double ctrlSim = ctrlCount > 0 ? ctrlSum / ctrlCount : 0;
        if (confidence - ctrlSim < 0.18)
            return;

        double score = frames * (confidence - Math.Max(0.2, ctrlSim));
        if (score > bestScore)
        {
            bestScore = score;
            int a1 = startI + runEnd + 1;
            int b1 = a1 + lag;
            best = new FingerprintMatch(
                Math.Round(a0 * frameDur, 2),
                Math.Round(a1 * frameDur, 2),
                Math.Round(b0 * frameDur, 2),
                Math.Round(b1 * frameDur, 2),
                Math.Round(confidence, 3)
            );
        }
    }

    static double DotProduct(float[] a, int offA, float[] b, int offB, int len)
    {
        int i = 0;
        float sum = 0f;
        int vecLen = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && len >= vecLen)
        {
            var acc = Vector<float>.Zero;
            for (; i <= len - vecLen; i += vecLen)
                acc += new Vector<float>(a, offA + i) * new Vector<float>(b, offB + i);
            sum = Vector.Dot(acc, Vector<float>.One);
        }

        for (; i < len; i++)
            sum += a[offA + i] * b[offB + i];

        return sum;
    }

    static float[] BuildHannWindow(int size)
    {
        float[] w = new float[size];
        for (int i = 0; i < size; i++)
            w[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (size - 1))));
        return w;
    }

    static int[] BuildLogBandBins(int fftSize, int sampleRate, double minHz, double maxHz, int bands)
    {
        int[] bins = new int[bands + 1];
        double logMin = Math.Log(minHz);
        double logMax = Math.Log(maxHz);
        int maxBin = fftSize / 2 - 1;

        for (int i = 0; i <= bands; i++)
        {
            double hz = Math.Exp(logMin + (logMax - logMin) * i / bands);
            int bin = (int)Math.Round(hz * fftSize / sampleRate);
            bins[i] = Math.Clamp(bin, 1, maxBin);
            if (i > 0 && bins[i] <= bins[i - 1])
                bins[i] = Math.Min(maxBin, bins[i - 1] + 1);
        }

        return bins;
    }

    static void FftInPlace(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wlenRe = Math.Cos(ang);
            double wlenIm = Math.Sin(ang);
            int half = len >> 1;

            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0;
                double wIm = 0.0;
                for (int j = 0; j < half; j++)
                {
                    int uIdx = i + j;
                    int vIdx = uIdx + half;
                    double vRe = re[vIdx] * wRe - im[vIdx] * wIm;
                    double vIm = re[vIdx] * wIm + im[vIdx] * wRe;

                    re[vIdx] = re[uIdx] - vRe;
                    im[vIdx] = im[uIdx] - vIm;
                    re[uIdx] += vRe;
                    im[uIdx] += vIm;

                    double nextWRe = wRe * wlenRe - wIm * wlenIm;
                    wIm = wRe * wlenIm + wIm * wlenRe;
                    wRe = nextWRe;
                }
            }
        }
    }

    static void TryKill(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { }
    }
}
