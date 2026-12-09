using Microsoft.AspNetCore.Http;
using Shared;
using Shared.Models.Events;
using System;
using System.Net;
using System.Runtime;
using System.Threading;
using System.Threading.Tasks;

namespace Core.Services;

public static class GCMode
{
    private static int collect;
    private static long _lastGcTicks = DateTime.UtcNow.Ticks;
    private static long _lastRequestTicks;
    private static Timer _timer;
    private static long _workTimer;
    private static long _keepAliveTimeout = TimeSpan.FromSeconds(90).Ticks;

    // Chromium's own health check (CronBrowserDisconnected) hits this every minute,
    // which would otherwise keep the 90s idle window from ever elapsing.
    static bool IsChromiumPing(HttpContext ctx) =>
        ctx != null
        && ctx.Request.Path == "/api/chromium/ping"
        && ctx.Connection.RemoteIpAddress is { } ip
        && IPAddress.IsLoopback(ip);

    public static void Initialization()
    {
        if (CoreInit.conf.lowMemoryMode)
        {
            EventListener.Middleware += (first, e) =>
            {
                if (first && !IsChromiumPing(e.httpContext))
                {
                    Interlocked.Exchange(ref _lastRequestTicks, DateTime.UtcNow.Ticks);
                    Interlocked.Exchange(ref collect, 1);
                }

                return true;
            };

            _timer = new Timer(_ =>
            {
                if (Interlocked.Exchange(ref _workTimer, 1) == 1)
                    return;

                try
                {
                    if (Volatile.Read(ref collect) == 0)
                        return;

                    var nowTicks = DateTime.UtcNow.Ticks;
                    var lastGcTicks = Interlocked.Read(ref _lastGcTicks);
                    var lastRequestTicks = Interlocked.Read(ref _lastRequestTicks);

                    if (lastRequestTicks < (nowTicks - _keepAliveTimeout)) // Kestrel KeepAliveTimeout
                    {
                        Interlocked.Exchange(ref _lastGcTicks, nowTicks);
                        Interlocked.Exchange(ref collect, 0);

                        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
                        GC.WaitForPendingFinalizers();
                        GC.Collect();
                    }
                }
                finally
                {
                    Volatile.Write(ref _workTimer, 0);
                }
            }, null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
        }
    }
}
