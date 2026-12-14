using EcoMode.Models;
using Microsoft.Extensions.Caching.Memory;
using Shared;
using Shared.Models.Events;
using Shared.PlaywrightCore;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Threading;
using System.Threading.Tasks;

namespace EcoMode.Services;

public sealed class EcoLogEntry
{
    public DateTimeOffset timeUtc { get; set; }
    public string target { get; set; } = "";
    public string action { get; set; } = "";
    public string detail { get; set; } = "";
}

public static class EcoModeManager
{
    static readonly object _logLock = new();
    static readonly Queue<EcoLogEntry> _logs = new();
    static readonly SemaphoreSlim _tickLock = new(1, 1);

    static Timer? _timer;
    static Timer? _startupTimer;
    static DateTimeOffset _startedUtc = DateTimeOffset.UtcNow;
    static long _lastGlobalActivityTicks = DateTimeOffset.UtcNow.Ticks;
    static long _lastMemoryTrimTicks = 0;
    static long _totalFreedBytesEstimate = 0;

    public static DateTimeOffset LastGlobalActivityUtc => new(Interlocked.Read(ref _lastGlobalActivityTicks), TimeSpan.Zero);

    public static DateTimeOffset? LastMemoryTrimUtc
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastMemoryTrimTicks);
            return ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
        }
    }

    public static void Start()
    {
        Stop();

        var conf = ModInit.conf;
        if (conf == null || !conf.enable)
            return;

        _startedUtc = DateTimeOffset.UtcNow;
        Interlocked.Exchange(ref _lastGlobalActivityTicks, _startedUtc.Ticks);

        int intervalSec = Math.Clamp(conf.checkIntervalSeconds, 5, 600);
        _timer = new Timer(_ => _ = TickAsync(), null, TimeSpan.FromSeconds(intervalSec), TimeSpan.FromSeconds(intervalSec));

        if (conf.sleepOnStartup)
        {
            int graceSec = Math.Clamp(conf.startupGraceSeconds, 2, 300);
            _startupTimer = new Timer(_ => _ = StartupSleepAsync(), null, TimeSpan.FromSeconds(graceSec), Timeout.InfiniteTimeSpan);
        }

        AppendLog("system", "start", $"EcoMode active (check={intervalSec}s, chromium={conf.chromiumIdleMinutes}m, firefox={conf.firefoxIdleMinutes}m, torrserver={conf.torrServerIdleMinutes}m, gc={conf.idleMinutes}m)");
    }

    public static void Stop()
    {
        var t = Interlocked.Exchange(ref _timer, null);
        t?.Dispose();

        var st = Interlocked.Exchange(ref _startupTimer, null);
        st?.Dispose();
    }

    public static void RecordHttpActivity(string? path, string? userAgent)
    {
        var conf = ModInit.conf;
        if (conf == null || !conf.enable)
            return;

        if (!string.IsNullOrEmpty(userAgent) && conf.ignoreUserAgents != null)
        {
            foreach (var ua in conf.ignoreUserAgents)
            {
                if (!string.IsNullOrEmpty(ua) && userAgent.Contains(ua, StringComparison.OrdinalIgnoreCase))
                    return;
            }
        }

        if (!string.IsNullOrEmpty(path) && conf.ignoreActivityPaths != null)
        {
            foreach (var prefix in conf.ignoreActivityPaths)
            {
                if (!string.IsNullOrEmpty(prefix) && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return;
            }
        }

        Interlocked.Exchange(ref _lastGlobalActivityTicks, DateTimeOffset.UtcNow.Ticks);
    }

    static async Task StartupSleepAsync()
    {
        var conf = ModInit.conf;
        if (conf == null || !conf.enable || !conf.sleepOnStartup)
            return;

        if (!await _tickLock.WaitAsync(0).ConfigureAwait(false))
            return;

        try
        {
            DateTimeOffset threshold = _startedUtc.AddSeconds(2);
            if (conf.chromiumIdleMinutes > 0 && CoreInit.conf?.chromium?.enable == true && Chromium.LastActivityUtc <= threshold)
                await SleepChromiumInternalAsync(force: false, reason: "startup").ConfigureAwait(false);

            if (conf.firefoxIdleMinutes > 0 && CoreInit.conf?.firefox?.enable == true && Firefox.LastActivityUtc <= threshold)
                await SleepFirefoxInternalAsync(force: false, reason: "startup").ConfigureAwait(false);

            if (conf.torrServerIdleMinutes > 0)
            {
                var subs = await QueryExternalSubsystemsAsync(EcoModeAction.Status, "torrserver", force: false).ConfigureAwait(false);
                var ts = subs.FirstOrDefault(s => string.Equals(s.id, "torrserver", StringComparison.OrdinalIgnoreCase));
                if (ts != null && ts.running && ts.activeJobs == 0 && (ts.lastActivityUtc == null || ts.lastActivityUtc <= threshold))
                    await SleepExternalSubsystemInternalAsync("torrserver", force: false, reason: "startup").ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            AppendLog("system", "error", $"startup sleep failed: {ex.Message}");
        }
        finally
        {
            _tickLock.Release();
        }
    }

    static async Task TickAsync()
    {
        var conf = ModInit.conf;
        if (conf == null || !conf.enable)
            return;

        if (!await _tickLock.WaitAsync(0).ConfigureAwait(false))
            return;

        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            bool sleptAny = false;

            if (conf.chromiumIdleMinutes > 0 && CoreInit.conf?.chromium?.enable == true && Chromium.IsRunning && Chromium.ActivePages == 0)
            {
                if (now - Chromium.LastActivityUtc >= TimeSpan.FromMinutes(conf.chromiumIdleMinutes))
                {
                    if (await SleepChromiumInternalAsync(force: false, reason: $"idle {conf.chromiumIdleMinutes}m").ConfigureAwait(false))
                        sleptAny = true;
                }
            }

            if (conf.firefoxIdleMinutes > 0 && CoreInit.conf?.firefox?.enable == true && Firefox.IsRunning && Firefox.ActivePages == 0)
            {
                if (now - Firefox.LastActivityUtc >= TimeSpan.FromMinutes(conf.firefoxIdleMinutes))
                {
                    if (await SleepFirefoxInternalAsync(force: false, reason: $"idle {conf.firefoxIdleMinutes}m").ConfigureAwait(false))
                        sleptAny = true;
                }
            }

            var external = await QueryExternalSubsystemsAsync(EcoModeAction.Status, null, force: false).ConfigureAwait(false);
            foreach (var sub in external)
            {
                if (!sub.enabled || !sub.running || sub.sleeping || sub.activeJobs > 0)
                    continue;

                int limitMin = string.Equals(sub.id, "torrserver", StringComparison.OrdinalIgnoreCase)
                    ? conf.torrServerIdleMinutes
                    : conf.idleMinutes;

                if (limitMin <= 0)
                    continue;

                DateTimeOffset last = sub.lastActivityUtc ?? _startedUtc;
                if (now - last >= TimeSpan.FromMinutes(limitMin))
                {
                    if (await SleepExternalSubsystemInternalAsync(sub.id, force: false, reason: $"idle {limitMin}m").ConfigureAwait(false))
                        sleptAny = true;
                }
            }

            if (conf.idleMinutes > 0)
            {
                DateTimeOffset lastGlobal = LastGlobalActivityUtc;
                DateTimeOffset? lastTrim = LastMemoryTrimUtc;
                bool idleLongEnough = now - lastGlobal >= TimeSpan.FromMinutes(conf.idleMinutes);
                bool needTrim = sleptAny || (idleLongEnough && (lastTrim == null || lastTrim < lastGlobal));

                if (needTrim)
                    CompactMemoryInternal(conf.compactCacheOnSleep, conf.compactCachePercent, conf.aggressiveGcOnSleep, sleptAny ? "post-sleep" : $"idle {conf.idleMinutes}m");
            }
            else if (sleptAny)
            {
                CompactMemoryInternal(conf.compactCacheOnSleep, conf.compactCachePercent, conf.aggressiveGcOnSleep, "post-sleep");
            }
        }
        catch (Exception ex)
        {
            AppendLog("system", "error", $"tick failed: {ex.Message}");
        }
        finally
        {
            _tickLock.Release();
        }
    }

    public static async Task<object> SleepAsync(string? target, bool force = false)
    {
        await _tickLock.WaitAsync().ConfigureAwait(false);
        try
        {
            string t = string.IsNullOrWhiteSpace(target) ? "all" : target.Trim().ToLowerInvariant();
            var changed = new List<string>();

            if (t is "all" or "chromium")
            {
                if (await SleepChromiumInternalAsync(force, "manual").ConfigureAwait(false))
                    changed.Add("chromium");
            }

            if (t is "all" or "firefox")
            {
                if (await SleepFirefoxInternalAsync(force, "manual").ConfigureAwait(false))
                    changed.Add("firefox");
            }

            if (t == "all")
            {
                var subs = await QueryExternalSubsystemsAsync(EcoModeAction.Status, null, force).ConfigureAwait(false);
                foreach (var sub in subs)
                {
                    if (sub.enabled && sub.running && await SleepExternalSubsystemInternalAsync(sub.id, force, "manual").ConfigureAwait(false))
                        changed.Add(sub.id);
                }
            }
            else if (t is not ("chromium" or "firefox"))
            {
                if (await SleepExternalSubsystemInternalAsync(t, force, "manual").ConfigureAwait(false))
                    changed.Add(t);
            }

            var conf = ModInit.conf ?? new EcoModeConf();
            if (t == "all" || changed.Count > 0)
                CompactMemoryInternal(conf.compactCacheOnSleep, conf.compactCachePercent, conf.aggressiveGcOnSleep, "manual");

            return new { ok = true, target = t, slept = changed, status = await GetStatusAsync().ConfigureAwait(false) };
        }
        finally
        {
            _tickLock.Release();
        }
    }

    public static async Task<object> WakeAsync(string? target)
    {
        await _tickLock.WaitAsync().ConfigureAwait(false);
        try
        {
            string t = string.IsNullOrWhiteSpace(target) ? "all" : target.Trim().ToLowerInvariant();
            var woke = new List<string>();

            if ((t is "all" or "chromium") && CoreInit.conf?.chromium?.enable == true)
            {
                if (await Chromium.EnsureStartedAsync().ConfigureAwait(false))
                {
                    woke.Add("chromium");
                    AppendLog("chromium", "wake", "started on demand");
                }
            }

            if ((t is "all" or "firefox") && CoreInit.conf?.firefox?.enable == true)
            {
                if (await Firefox.EnsureStartedAsync().ConfigureAwait(false))
                {
                    woke.Add("firefox");
                    AppendLog("firefox", "wake", "started on demand");
                }
            }

            if (t == "all")
            {
                var subs = await QueryExternalSubsystemsAsync(EcoModeAction.Wake, null, force: false).ConfigureAwait(false);
                foreach (var sub in subs.Where(s => s.running))
                {
                    woke.Add(sub.id);
                    AppendLog(sub.id, "wake", "started on demand");
                }
            }
            else if (t is not ("chromium" or "firefox"))
            {
                var subs = await QueryExternalSubsystemsAsync(EcoModeAction.Wake, t, force: false).ConfigureAwait(false);
                if (subs.Any(s => s.running))
                {
                    woke.Add(t);
                    AppendLog(t, "wake", "started on demand");
                }
            }

            Interlocked.Exchange(ref _lastGlobalActivityTicks, DateTimeOffset.UtcNow.Ticks);
            return new { ok = true, target = t, woke, status = await GetStatusAsync().ConfigureAwait(false) };
        }
        finally
        {
            _tickLock.Release();
        }
    }

    public static async Task<object> CompactNowAsync()
    {
        await _tickLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var conf = ModInit.conf ?? new EcoModeConf();
            long freed = CompactMemoryInternal(true, conf.compactCachePercent, true, "manual");
            return new { ok = true, freedBytes = freed, status = await GetStatusAsync().ConfigureAwait(false) };
        }
        finally
        {
            _tickLock.Release();
        }
    }

    public static async Task<object> GetStatusAsync()
    {
        var conf = ModInit.conf ?? new EcoModeConf();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        var subsystems = new List<EcoSubsystemInfo>();
        var procMem = ReadLinuxProcessTreeMemory();

        bool chromiumEnabled = CoreInit.conf?.chromium?.enable == true;
        subsystems.Add(new EcoSubsystemInfo
        {
            id = "chromium",
            name = "Chromium + Playwright",
            enabled = chromiumEnabled,
            running = Chromium.IsRunning,
            sleeping = Chromium.IsSleeping,
            activeJobs = Chromium.ActivePages,
            lastActivityUtc = Chromium.LastActivityUtc,
            memoryBytes = procMem.chromiumBytes,
            note = !chromiumEnabled ? "disabled in init.conf" : (Chromium.IsSleeping ? "sleeping (lazy-wake)" : $"contexts={Chromium.ContextsCount}")
        });

        bool firefoxEnabled = CoreInit.conf?.firefox?.enable == true;
        subsystems.Add(new EcoSubsystemInfo
        {
            id = "firefox",
            name = "Firefox / Camoufox",
            enabled = firefoxEnabled,
            running = Firefox.IsRunning,
            sleeping = Firefox.IsSleeping,
            activeJobs = Firefox.ActivePages,
            lastActivityUtc = Firefox.LastActivityUtc,
            memoryBytes = procMem.firefoxBytes,
            note = !firefoxEnabled ? "disabled in init.conf" : (Firefox.IsSleeping ? "sleeping (lazy-wake)" : $"contexts={Firefox.ContextsCount}")
        });

        var external = await QueryExternalSubsystemsAsync(EcoModeAction.Status, null, force: false).ConfigureAwait(false);
        subsystems.AddRange(external);

        long dotnetWorkingSet = 0;
        try
        {
            using var cur = Process.GetCurrentProcess();
            dotnetWorkingSet = cur.WorkingSet64;
        }
        catch { }

        long gcHeap = GC.GetTotalMemory(false);
        long childTotal = procMem.totalChildBytes ?? subsystems.Sum(s => s.memoryBytes ?? 0);

        List<EcoLogEntry> recentLogs;
        lock (_logLock)
            recentLogs = _logs.Reverse().Take(50).ToList();

        return new
        {
            enabled = conf.enable,
            startedUtc = _startedUtc,
            lastActivityUtc = LastGlobalActivityUtc,
            idleSeconds = Math.Max(0, (long)(now - LastGlobalActivityUtc).TotalSeconds),
            lastMemoryTrimUtc = LastMemoryTrimUtc,
            memory = new
            {
                dotnetWorkingSetBytes = dotnetWorkingSet,
                gcHeapBytes = gcHeap,
                childProcessesBytes = childTotal,
                totalEstimatedBytes = dotnetWorkingSet + childTotal,
                totalFreedEstimateBytes = Interlocked.Read(ref _totalFreedBytesEstimate)
            },
            config = new
            {
                conf.idleMinutes,
                conf.chromiumIdleMinutes,
                conf.firefoxIdleMinutes,
                conf.torrServerIdleMinutes,
                conf.wakeTorrServerOnEcho,
                conf.sleepOnStartup,
                conf.compactCacheOnSleep,
                conf.compactCachePercent,
                conf.aggressiveGcOnSleep,
                conf.checkIntervalSeconds
            },
            subsystems,
            logs = recentLogs
        };
    }

    static async Task<bool> SleepChromiumInternalAsync(bool force, string reason)
    {
        if (CoreInit.conf?.chromium?.enable != true)
            return false;

        if (Chromium.IsSleeping && !Chromium.IsRunning)
            return false;

        long before = ReadLinuxProcessTreeMemory().chromiumBytes ?? 0;
        bool ok = await Chromium.SleepAsync(force).ConfigureAwait(false);
        if (!ok)
            return false;

        long after = ReadLinuxProcessTreeMemory().chromiumBytes ?? 0;
        long freed = Math.Max(0, before - after);
        if (freed > 0)
            Interlocked.Add(ref _totalFreedBytesEstimate, freed);

        AppendLog("chromium", "sleep", freed > 0 ? $"{reason}, freed ~{freed / (1024 * 1024)} MiB" : reason);
        return true;
    }

    static async Task<bool> SleepFirefoxInternalAsync(bool force, string reason)
    {
        if (CoreInit.conf?.firefox?.enable != true)
            return false;

        if (Firefox.IsSleeping && !Firefox.IsRunning)
            return false;

        long before = ReadLinuxProcessTreeMemory().firefoxBytes ?? 0;
        bool ok = await Firefox.SleepAsync(force).ConfigureAwait(false);
        if (!ok)
            return false;

        long after = ReadLinuxProcessTreeMemory().firefoxBytes ?? 0;
        long freed = Math.Max(0, before - after);
        if (freed > 0)
            Interlocked.Add(ref _totalFreedBytesEstimate, freed);

        AppendLog("firefox", "sleep", freed > 0 ? $"{reason}, freed ~{freed / (1024 * 1024)} MiB" : reason);
        return true;
    }

    static async Task<bool> SleepExternalSubsystemInternalAsync(string id, bool force, string reason)
    {
        var beforeList = await QueryExternalSubsystemsAsync(EcoModeAction.Status, id, force: false).ConfigureAwait(false);
        var beforeSub = beforeList.FirstOrDefault(s => string.Equals(s.id, id, StringComparison.OrdinalIgnoreCase));
        if (beforeSub == null || !beforeSub.running)
            return false;

        long beforeMem = beforeSub.memoryBytes ?? 0;

        var afterList = await QueryExternalSubsystemsAsync(EcoModeAction.Sleep, id, force).ConfigureAwait(false);
        var afterSub = afterList.FirstOrDefault(s => string.Equals(s.id, id, StringComparison.OrdinalIgnoreCase));
        if (afterSub == null || afterSub.running)
            return false;

        if (beforeMem > 0)
            Interlocked.Add(ref _totalFreedBytesEstimate, beforeMem);

        AppendLog(id, "sleep", beforeMem > 0 ? $"{reason}, freed ~{beforeMem / (1024 * 1024)} MiB" : reason);
        return true;
    }

    static async Task<List<EcoSubsystemInfo>> QueryExternalSubsystemsAsync(EcoModeAction action, string? target, bool force)
    {
        var handlers = EventListener.EcoMode;
        if (handlers == null)
            return new List<EcoSubsystemInfo>();

        var conf = ModInit.conf ?? new EcoModeConf();
        var ev = new EventEcoMode(action, target, force, conf.wakeTorrServerOnEcho);

        foreach (Func<EventEcoMode, Task> handler in handlers.GetInvocationList())
        {
            try
            {
                var task = handler(ev);
                if (task != null)
                    await task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppendLog(target ?? "external", "error", ex.Message);
            }
        }

        return ev.Subsystems;
    }

    internal static long CompactMemoryInternal(bool compactCache, double cachePercent, bool aggressiveGc, string reason)
    {
        long beforeHeap = GC.GetTotalMemory(false);

        if (compactCache && Shared.Startup.memoryCache is MemoryCache mc)
        {
            double pct = Math.Clamp(cachePercent, 0.05, 1.0);
            try { mc.Compact(pct); } catch { }
        }

        if (aggressiveGc)
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
        }

        long afterHeap = GC.GetTotalMemory(false);
        long freed = Math.Max(0, beforeHeap - afterHeap);
        if (freed > 0)
            Interlocked.Add(ref _totalFreedBytesEstimate, freed);

        Interlocked.Exchange(ref _lastMemoryTrimTicks, DateTimeOffset.UtcNow.Ticks);
        AppendLog("memory", "compact", $"{reason}, heap {beforeHeap / (1024 * 1024)} -> {afterHeap / (1024 * 1024)} MiB");
        return freed;
    }

    static (long? chromiumBytes, long? firefoxBytes, long? totalChildBytes) ReadLinuxProcessTreeMemory()
    {
        if (!OperatingSystem.IsLinux())
            return (null, null, null);

        try
        {
            int selfPid = Environment.ProcessId;
            long chromium = 0;
            long firefox = 0;
            long totalChild = 0;

            foreach (string dir in Directory.EnumerateDirectories("/proc"))
            {
                string name = Path.GetFileName(dir);
                if (!int.TryParse(name, out int pid) || pid == selfPid)
                    continue;

                string statusPath = Path.Combine(dir, "status");
                string cmdPath = Path.Combine(dir, "cmdline");
                if (!File.Exists(statusPath))
                    continue;

                string statusText;
                try { statusText = File.ReadAllText(statusPath); } catch { continue; }

                long rssBytes = ParseVmRssBytes(statusText);
                if (rssBytes <= 0)
                    continue;

                string cmd = "";
                try { cmd = File.ReadAllText(cmdPath).Replace('\0', ' '); } catch { }

                if (cmd.Contains("chrome", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Contains("chromium", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Contains(".playwright", StringComparison.OrdinalIgnoreCase))
                {
                    chromium += rssBytes;
                    totalChild += rssBytes;
                }
                else if (cmd.Contains("firefox", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Contains("camoufox", StringComparison.OrdinalIgnoreCase))
                {
                    firefox += rssBytes;
                    totalChild += rssBytes;
                }
                else if (cmd.Contains("TorrServer", StringComparison.OrdinalIgnoreCase))
                {
                    totalChild += rssBytes;
                }
            }

            return (chromium, firefox, totalChild);
        }
        catch
        {
            return (null, null, null);
        }
    }

    static long ParseVmRssBytes(string statusText)
    {
        using var sr = new StringReader(statusText);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && long.TryParse(parts[1], out long kb))
                    return kb * 1024L;
                break;
            }
        }
        return 0;
    }

    static void AppendLog(string target, string action, string detail)
    {
        lock (_logLock)
        {
            _logs.Enqueue(new EcoLogEntry
            {
                timeUtc = DateTimeOffset.UtcNow,
                target = target,
                action = action,
                detail = detail
            });
            while (_logs.Count > 100)
                _logs.Dequeue();
        }
    }
}
