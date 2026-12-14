using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared;
using Shared.Models.AppConf;
using Shared.Models.Events;
using Shared.Models.Module;
using Shared.Models.Module.Interfaces;
using Shared.Services;
using Shared.Services.Utilities;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace TorrServer;

public class ModInit : IModuleLoaded
{
    #region static
    public static string modpath;
    public static ModuleConf conf;
    static readonly Serilog.ILogger Log = Serilog.Log.ForContext<ModInit>();

    static bool IsShutdown;

    public static string tspass = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static string homedir;

    public static string tspath;

    public static Process tsprocess;

    static volatile bool _sleeping;

    static volatile bool _wakeOnEcho;

    static readonly SemaphoreSlim _wakeSignal = new(0, 1);

    static readonly SemaphoreSlim _stateLock = new(1, 1);

    static int _activeRequests;

    static long _lastActivityUtcTicks = DateTimeOffset.UtcNow.Ticks;

    static string _cachedEcho = "MatriX";

    static readonly HttpClient _probeClient = new() { Timeout = TimeSpan.FromSeconds(2) };

    public static bool IsSleeping => _sleeping;

    public static bool WakeOnEcho => _wakeOnEcho;

    public static string CachedEcho
    {
        get => _cachedEcho;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
                _cachedEcho = value.Trim();
        }
    }

    public static int ActiveRequests => Math.Max(0, Volatile.Read(ref _activeRequests));

    public static DateTimeOffset LastActivityUtc => new(Interlocked.Read(ref _lastActivityUtcTicks), TimeSpan.Zero);

    public static bool IsProcessRunning
    {
        get
        {
            try
            {
                var p = tsprocess;
                return p != null && !p.HasExited;
            }
            catch
            {
                return false;
            }
        }
    }

    public static void BeginRequest()
    {
        Interlocked.Exchange(ref _lastActivityUtcTicks, DateTimeOffset.UtcNow.Ticks);
        Interlocked.Increment(ref _activeRequests);
    }

    public static void EndRequest()
    {
        Interlocked.Exchange(ref _lastActivityUtcTicks, DateTimeOffset.UtcNow.Ticks);
        Interlocked.Decrement(ref _activeRequests);
    }

    public static async Task<bool> SleepAsync(bool force = false)
    {
        if (IsShutdown)
            return false;

        if (!force && ActiveRequests > 0)
            return false;

        await _stateLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsShutdown)
                return false;

            if (!force && ActiveRequests > 0)
                return false;

            _sleeping = true;

            var p = tsprocess;
            tsprocess = null;
            if (p != null)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.Kill(true);
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); } catch { }
                    }
                }
                catch { }
                try { p.Dispose(); } catch { }
            }

            Console.WriteLine("TorrServer: EcoMode sleep");
            return true;
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public static async Task<bool> EnsureRunningAsync(CancellationToken ct = default)
    {
        if (IsShutdown || string.IsNullOrEmpty(tspath) || !File.Exists(tspath))
            return false;

        Interlocked.Exchange(ref _lastActivityUtcTicks, DateTimeOffset.UtcNow.Ticks);

        if (!_sleeping && IsProcessRunning)
            return true;

        await _stateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_sleeping && IsProcessRunning)
                return true;

            _sleeping = false;
            if (_wakeSignal.CurrentCount == 0)
                _wakeSignal.Release();
        }
        finally
        {
            _stateLock.Release();
        }

        string echoUrl = $"http://{CoreInit.conf.listen.localhost}:{conf.tsport}/echo";
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(10);

        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested && !IsShutdown)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, echoUrl);
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", CrypTo.Base64($"ts:{tspass}"));
                using var resp = await _probeClient.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(body))
                        CachedEcho = body;
                    return true;
                }
            }
            catch { }

            try { await Task.Delay(150, ct).ConfigureAwait(false); }
            catch { break; }
        }

        return IsProcessRunning;
    }

    static long? TryGetMemoryBytes()
    {
        try
        {
            var p = tsprocess;
            if (p != null && !p.HasExited)
            {
                p.Refresh();
                return p.WorkingSet64;
            }
        }
        catch { }
        return null;
    }

    static async Task OnEcoModeAsync(EventEcoMode e)
    {
        if (e == null || !e.Matches("torrserver"))
            return;

        _wakeOnEcho = e.WakeOnEcho;

        if (e.Action == EcoModeAction.Sleep)
            await SleepAsync(e.Force).ConfigureAwait(false);
        else if (e.Action == EcoModeAction.Wake)
            await EnsureRunningAsync().ConfigureAwait(false);

        bool running = IsProcessRunning;
        e.Subsystems.Add(new EcoSubsystemInfo
        {
            id = "torrserver",
            name = "TorrServer",
            enabled = !string.IsNullOrEmpty(tspath) && File.Exists(tspath),
            running = running,
            sleeping = _sleeping && !running,
            activeJobs = ActiveRequests,
            lastActivityUtc = LastActivityUtc,
            memoryBytes = running ? TryGetMemoryBytes() : 0,
            note = _sleeping ? (_wakeOnEcho ? "sleeping" : "sleeping (cached /ts/echo)") : $"port {conf?.tsport}"
        });
    }
    #endregion

    #region loaded
    public void Loaded(InitspaceModel baseconf)
    {
        modpath = baseconf.path;

        updateConf();
        EventListener.UpdateInitFile += updateConf;
        EventListener.EcoMode += OnEcoModeAsync;

        foreach (var m in conf.limit_map)
            CoreInit.conf.WAF.limit_map.Insert(0, m);

        CoreInit.BaseModPathWhiteList.Add("/ts/");

        #region homedir
        homedir = Directory.GetCurrentDirectory();
        if (string.IsNullOrWhiteSpace(homedir) || homedir == "/")
            homedir = string.Empty;

        homedir = Path.Combine(homedir, "data", "ts");
        #endregion

        #region tspath
        if (Environment.OSVersion.Platform == PlatformID.Win32NT)
        {
            tspath = Path.Combine(homedir, "TorrServer-windows-amd64.exe");
        }
        else
        {
            tspath = Path.Combine(homedir, "TorrServer-linux");

            if (File.Exists(tspath))
                Bash.Comand($"chmod +x {tspath}");
        }

        if (!File.Exists(tspath))
        {
            Directory.CreateDirectory(homedir);
            File.Copy($"{modpath}/settings.json", Path.Combine(homedir, "settings.json"), true);
        }
        #endregion

        #region gst-libs
        if (Environment.OSVersion.Platform == PlatformID.Win32NT)
        {
            string settingPath = Path.Combine(homedir, "settings.json");

            if (File.Exists(settingPath) && Directory.Exists(Path.Combine("module", "GStreamer", "gst-libs", "win-x86_64")))
            {
                try
                {
                    var settings = JsonConvert.DeserializeObject<JObject>(File.ReadAllText(settingPath));
                    if (!settings.ContainsKey("gst"))
                    {
                        settings.Add("gst", new JObject()
                        {
                            ["gstVersion"] = 1.28,
                            ["gstPath"] = Path.Combine(Directory.GetCurrentDirectory(), "module", "GStreamer", "gst-libs", "win-x86_64")
                        });

                        File.WriteAllText(settingPath, JsonConvert.SerializeObject(settings, Formatting.Indented));
                    }
                }
                catch { }
            }
        }
        #endregion

        Version.TryParse(
            conf.releases.Replace("MatriX.", "", StringComparison.Ordinal).Trim(),
            out Version targetVersion
        );

        File.WriteAllText(Path.Combine(homedir, "accs.db"), $"{{\"ts\":\"{tspass}\"}}");

        ThreadPool.QueueUserWorkItem(async _ =>
        {
            #region downloadUrl
            string downloadUrl;
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                downloadUrl = "https://github.com/YouROK/TorrServer/releases/latest/download/";
                if (conf.releases != "latest")
                    downloadUrl = $"https://github.com/YouROK/TorrServer/releases/download/{conf.releases}/";

                if (conf.releases == "latest" || targetVersion >= new Version(141, 10))
                {
                    downloadUrl += "TorrServer-gst-windows-amd64.exe";
                }
                else
                {
                    downloadUrl += "TorrServer-windows-amd64.exe";
                }
            }
            else
            {
                string uname = (await Bash.ComandAsync("uname -m")) ?? string.Empty;
                string arch = uname.Contains("x86_64") ? "amd64" : (uname.Contains("i386") || uname.Contains("i686")) ? "386" : uname.Contains("aarch64") ? "arm64" : uname.Contains("armv7") ? "arm7" : uname.Contains("armv6") ? "arm5" : "amd64";

                downloadUrl = "https://github.com/YouROK/TorrServer/releases/latest/download/";
                if (conf.releases != "latest")
                    downloadUrl = $"https://github.com/YouROK/TorrServer/releases/download/{conf.releases}/";

                if (conf.releases == "latest" || targetVersion >= new Version(141, 10))
                {
                    if (arch is "amd64" or "arm64")
                        downloadUrl += $"TorrServer-gst-linux-{arch}";
                    else
                        downloadUrl += $"TorrServer-linux-{arch}";
                }
                else
                {
                    downloadUrl += $"TorrServer-linux-{arch}";
                }
            }
            #endregion

            #region updatet/install
            async Task install()
            {
                try
                {
                    if (conf.releases == "latest")
                    {
                        var root = await Http.Get<JObject>("https://api.github.com/repos/YouROK/TorrServer/releases/latest");
                        if (root != null && root.ContainsKey("tag_name"))
                        {
                            string tagname = root.Value<string>("tag_name");
                            if (!string.IsNullOrEmpty(tagname))
                            {
                                if (!File.Exists($"{homedir}/tagname") || tagname != File.ReadAllText($"{homedir}/tagname"))
                                {
                                    if (File.Exists(tspath))
                                        File.Delete(tspath);

                                    File.WriteAllText($"{homedir}/tagname", tagname);
                                }
                            }
                        }
                    }

                    if (!File.Exists(tspath))
                    {
                        if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                        {
                            tsprocess?.Dispose();
                            bool success = await Http.DownloadFile(downloadUrl, tspath, timeoutSeconds: 200);
                            if (!success)
                                File.Delete(tspath);
                        }
                        else
                        {
                            tsprocess?.Dispose();
                            bool success = await Http.DownloadFile(downloadUrl, tspath, timeoutSeconds: 200);
                            if (success)
                                Bash.Comand($"chmod +x {tspath}");
                            else
                                Bash.Comand($"rm -f {tspath}");
                        }
                    }
                }
                catch (System.Exception ex)
                {
                    Log.Error(ex, "CatchId={CatchId}", "id_h3zt61bu");
                }
            }

            await install();

            if (!File.Exists(tspath))
            {
                await Task.Delay(10_000);
                await install();
            }

            if (conf.checkfile)
            {
                var response = await Http.ResponseHeaders(downloadUrl, timeoutSeconds: 10, allowAutoRedirect: true);
                if (response != null && response.Content.Headers.ContentLength.HasValue && new FileInfo(tspath).Length != response.Content.Headers.ContentLength.Value)
                {
                    File.Delete(tspath);
                    await Task.Delay(10_000);
                    await install();
                }
            }
            #endregion

            while (!IsShutdown && File.Exists(tspath))
            {
                if (_sleeping)
                {
                    try { await _wakeSignal.WaitAsync(); } catch { }
                    continue;
                }

                if (!CoreInit.Win32NT)
                    await Bash.ComandAsync($"pkill -f ' -p {conf.tsport} '");

                try
                {
                    var proc = new Process();
                    proc.StartInfo.UseShellExecute = false;
                    proc.StartInfo.RedirectStandardOutput = true;
                    proc.StartInfo.RedirectStandardError = true;
                    proc.StartInfo.FileName = tspath;
                    proc.StartInfo.Arguments = $"--httpauth -p {conf.tsport} -d \"{homedir}\"";

                    proc.Start();
                    tsprocess = proc;

                    proc.OutputDataReceived += (sender, args) => { };
                    proc.ErrorDataReceived += (sender, args) => { };
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    await proc.WaitForExitAsync();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "CatchId={CatchId}", "id_7p35pgty");
                }

                if (_sleeping || IsShutdown)
                    continue;

                await Task.Delay(10_000);
            }
        });
    }
    #endregion

    #region Dispose
    public void Dispose()
    {
        try
        {
            IsShutdown = true;
            _sleeping = false;
            if (_wakeSignal.CurrentCount == 0)
                _wakeSignal.Release();
            tsprocess?.Kill(true);
        }
        catch (System.Exception ex)
        {
            Log.Error(ex, "CatchId={CatchId}", "id_g06k67q3");
        }

        EventListener.EcoMode -= OnEcoModeAsync;
        EventListener.UpdateInitFile -= updateConf;
    }
    #endregion

    void updateConf()
    {
        conf = ModuleInvoke.Init("TorrServer", new ModuleConf()
        {
            tsport = 9085,
            releases = "MatriX.135",
            defaultPasswd = "ts",
            checkfile = true,
            limit_map = new List<WafLimitRootMap>()
            {
                new("^/ts/", new WafLimitMap { limit = 50, second = 1 })
            }
        });
    }
}
