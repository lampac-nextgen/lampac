using Newtonsoft.Json.Linq;
using SingBox.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SingBox.Services;

internal sealed record UpstreamProxyTarget(
    string Scheme,
    string Host,
    int Port,
    string? Username,
    string? Password,
    bool IsExternal
);

internal static class SingBoxProcessManager
{
    static readonly SemaphoreSlim _opLock = new(1, 1);
    static readonly object _logLock = new();
    static readonly LinkedList<string> _logs = new();
    const int MaxLogLines = 250;

    static Process? _process;
    static string? _binaryPath;
    static string? _version;
    static string? _lastError;
    static DateTimeOffset? _startedAt;
    static bool _isShutdown;

    public static readonly string SessionPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static bool IsRunning
    {
        get
        {
            var p = _process;
            try { return p != null && !p.HasExited; }
            catch { return false; }
        }
    }

    public static object GetStatus()
    {
        var conf = ModInit.conf;
        var state = StateStore.State;
        bool needsManaged = NeedsManagedProcess(conf, state);
        bool hasExternal = !conf.manageProcess || state.profiles.Any(p => p.enabled && IsExternalProfile(p, conf));
        string mode = !conf.manageProcess
            ? "external"
            : (needsManaged && hasExternal ? "hybrid" : (needsManaged ? "managed" : "standby"));

        return new
        {
            enabled = conf.enable,
            manageProcess = conf.manageProcess,
            mode,
            running = IsRunning || (!needsManaged && conf.enable && SmartRouterProxy.IsRunning),
            processRunning = IsRunning,
            pid = IsRunning ? _process?.Id : null,
            binaryPath = _binaryPath,
            version = _version,
            inboundPort = conf.inboundPort > 0 ? conf.inboundPort : 10880,
            routerPort = conf.routerPort > 0 ? conf.routerPort : 10881,
            startedAt = _startedAt,
            lastError = _lastError,
            keepalive = VpnKeepaliveService.GetStatus()
        };
    }

    public static List<string> GetLogs()
    {
        lock (_logLock)
            return _logs.ToList();
    }

    public static void AppendLog(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        lock (_logLock)
        {
            _logs.AddLast($"[{DateTimeOffset.Now:HH:mm:ss}] {line}");
            while (_logs.Count > MaxLogLines)
                _logs.RemoveFirst();
        }
    }

    public static bool IsExternalProfile(VpnProfile profile, SingBoxConf conf)
    {
        if (profile == null)
            return false;

        if (!conf.manageProcess || profile.external)
            return true;

        return false;
    }

    public static bool NeedsManagedProcess(SingBoxConf conf, SingBoxState state)
    {
        if (!conf.enable || !conf.manageProcess)
            return false;

        if (!string.IsNullOrWhiteSpace(state.customConfigJson))
            return true;

        return state.profiles.Any(p => p.enabled && !p.external && p.outbound != null && !string.IsNullOrWhiteSpace(p.outbound.Value<string>("type")));
    }

    public static UpstreamProxyTarget? ResolveUpstream(string? outboundId)
    {
        if (string.IsNullOrWhiteSpace(outboundId) ||
            string.Equals(outboundId, "direct", StringComparison.OrdinalIgnoreCase))
            return null;

        string id = outboundId.Trim();
        var conf = ModInit.conf;
        var state = StateStore.State;
        var profile = state.profiles.FirstOrDefault(p => string.Equals(p.id, id, StringComparison.OrdinalIgnoreCase));

        if (profile != null && IsExternalProfile(profile, conf))
        {
            var ob = profile.outbound;
            string obType = (ob?.Value<string>("type") ?? profile.protocol ?? "").Trim().ToLowerInvariant();
            string? server = ob?.Value<string>("server");
            int port = ob?.Value<int?>("server_port") ?? 0;
            bool hasTls = ob?["tls"]?["enabled"]?.Value<bool>() == true;
            string? user = ob?.Value<string>("username");
            string? pass = ob?.Value<string>("password");

            if (!string.IsNullOrWhiteSpace(server) && port > 0 && !hasTls && obType is "socks" or "http")
            {
                string scheme = obType == "socks" ? "socks5" : "http";
                if (string.IsNullOrEmpty(pass) && !string.IsNullOrEmpty(conf.externalPassword))
                    pass = conf.externalPassword;
                return new UpstreamProxyTarget(scheme, server.Trim(), port, user, pass, true);
            }

            var ext = ParseExternalInbound(conf, string.IsNullOrWhiteSpace(user) ? profile.id : user, pass);
            if (ext != null)
                return ext;
        }

        if (!conf.manageProcess)
        {
            var ext = ParseExternalInbound(conf, id, null);
            if (ext != null)
                return ext;
        }

        int inPort = conf.inboundPort > 0 ? conf.inboundPort : 10880;
        return new UpstreamProxyTarget("http", "127.0.0.1", inPort, id, SessionPassword, false);
    }

    static UpstreamProxyTarget? ParseExternalInbound(SingBoxConf conf, string defaultUser, string? passwordOverride)
    {
        if (string.IsNullOrWhiteSpace(conf.externalInboundUrl))
            return null;

        if (!Uri.TryCreate(conf.externalInboundUrl.Trim(), UriKind.Absolute, out var u))
            return null;

        string scheme = u.Scheme.ToLowerInvariant() switch
        {
            "socks" or "socks5" or "socks5h" => "socks5",
            "http" => "http",
            _ => "socks5"
        };

        int port = u.Port > 0 ? u.Port : (scheme == "socks5" ? 1080 : 8080);
        string? urlUser = null;
        string? urlPass = null;
        if (!string.IsNullOrEmpty(u.UserInfo))
        {
            string[] parts = u.UserInfo.Split(':', 2);
            urlUser = Uri.UnescapeDataString(parts[0]);
            if (parts.Length > 1)
                urlPass = Uri.UnescapeDataString(parts[1]);
        }

        string? user = !string.IsNullOrWhiteSpace(defaultUser) ? defaultUser : urlUser;
        string? pass = !string.IsNullOrEmpty(passwordOverride)
            ? passwordOverride
            : (!string.IsNullOrEmpty(conf.externalPassword) ? conf.externalPassword : urlPass);

        return new UpstreamProxyTarget(scheme, u.Host, port, user, pass, true);
    }

    public static WebProxy? CreateWebProxyForOutbound(string? outboundId)
    {
        var target = ResolveUpstream(outboundId);
        if (target == null)
            return null;

        var uri = $"{target.Scheme}://{target.Host}:{target.Port}";
        if (!string.IsNullOrEmpty(target.Username) || !string.IsNullOrEmpty(target.Password))
        {
            var cred = new NetworkCredential(target.Username ?? "", target.Password ?? "");
            return new WebProxy(uri, false, null, cred);
        }

        return new WebProxy(uri);
    }

    public static async Task<(bool ok, string? error)> ApplyAndRestartAsync(CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_isShutdown)
                return (false, "shutting down");

            var conf = ModInit.conf;
            if (!conf.enable)
            {
                StopUnlocked();
                return (true, null);
            }

            var state = StateStore.SnapshotState();
            if (!NeedsManagedProcess(conf, state))
            {
                StopUnlocked();
                _lastError = null;
                _startedAt ??= DateTimeOffset.UtcNow;
                AppendLog(!conf.manageProcess
                    ? $"external sing-box mode active ({SafeExternalHost(conf.externalInboundUrl)})"
                    : "all enabled profiles are external; local sing-box process standby");
                return (true, null);
            }

            string configJson;
            try
            {
                configJson = SingBoxConfigBuilder.BuildJson(conf, state, SessionPassword);
            }
            catch (Exception ex)
            {
                _lastError = $"Invalid config JSON: {ex.Message}";
                AppendLog(_lastError);
                return (false, _lastError);
            }

            Directory.CreateDirectory(StateStore.DataDir);
            await File.WriteAllTextAsync(StateStore.GeneratedConfigPath, configJson, Encoding.UTF8, ct).ConfigureAwait(false);

            string? bin = await ResolveOrDownloadBinaryAsync(conf, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(bin))
            {
                _lastError = "sing-box binary not found (set SingBox.binaryPath or enable autoDownload)";
                AppendLog(_lastError);
                return (false, _lastError);
            }

            _binaryPath = bin;
            StopUnlocked();

            var psi = new ProcessStartInfo
            {
                FileName = bin,
                Arguments = $"run -c \"{StateStore.GeneratedConfigPath}\"",
                WorkingDirectory = StateStore.DataDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) AppendLog(e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) AppendLog(e.Data); };
            proc.Exited += (_, _) => AppendLog($"sing-box exited (code={TryExitCode(proc)})");

            if (!proc.Start())
            {
                _lastError = "failed to start sing-box process";
                AppendLog(_lastError);
                return (false, _lastError);
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            _process = proc;
            _startedAt = DateTimeOffset.UtcNow;
            _lastError = null;
            AppendLog($"sing-box started (pid={proc.Id}, mixed=127.0.0.1:{(conf.inboundPort > 0 ? conf.inboundPort : 10880)})");

            _ = DetectVersionAsync(bin);
            return (true, null);
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            AppendLog($"start error: {ex.Message}");
            return (false, ex.Message);
        }
        finally
        {
            _opLock.Release();
        }
    }

    public static void Shutdown()
    {
        _isShutdown = true;
        try
        {
            _opLock.Wait(TimeSpan.FromSeconds(5));
            StopUnlocked();
        }
        catch { }
        finally
        {
            try { _opLock.Release(); } catch { }
        }
    }

    static void StopUnlocked()
    {
        var p = _process;
        _process = null;
        if (p == null)
            return;

        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(3000);
            }
        }
        catch { }
        finally
        {
            try { p.Dispose(); } catch { }
        }
    }

    static string SafeExternalHost(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "per-profile";
        return Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var u)
            ? $"{u.Scheme}://{u.Host}:{u.Port}"
            : "configured";
    }

    static int TryExitCode(Process p)
    {
        try { return p.ExitCode; }
        catch { return -1; }
    }

    static async Task DetectVersionAsync(string bin)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = bin,
                Arguments = "version",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return;
            string? firstLine = await p.StandardOutput.ReadLineAsync().ConfigureAwait(false);
            await p.WaitForExitAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(firstLine))
                _version = firstLine.Trim();
        }
        catch { }
    }

    static async Task<string?> ResolveOrDownloadBinaryAsync(SingBoxConf conf, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(conf.binaryPath) && File.Exists(conf.binaryPath))
            return Path.GetFullPath(conf.binaryPath);

        string exeName = OperatingSystem.IsWindows() ? "sing-box.exe" : "sing-box";
        string localBin = Path.Combine(StateStore.DataDir, exeName);
        if (File.Exists(localBin))
            return localBin;

        string? inPath = FindOnPath(exeName);
        if (!string.IsNullOrEmpty(inPath))
            return inPath;

        if (!conf.autoDownload)
            return null;

        return await DownloadLatestBinaryAsync(conf.releaseVersion, localBin, ct).ConfigureAwait(false);
    }

    static string? FindOnPath(string exeName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
            return null;

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string full = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(full))
                    return full;
            }
            catch { }
        }
        return null;
    }

    static async Task<string?> DownloadLatestBinaryAsync(string releaseVersion, string targetPath, CancellationToken ct)
    {
        string os = OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "darwin"
            : "linux";

        string arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "amd64",
            Architecture.Arm => "armv7",
            Architecture.X86 => "386",
            _ => "amd64"
        };

        string suffix = OperatingSystem.IsWindows() ? $"{os}-{arch}.zip" : $"{os}-{arch}.tar.gz";
        string apiUrl = string.IsNullOrWhiteSpace(releaseVersion) || string.Equals(releaseVersion, "latest", StringComparison.OrdinalIgnoreCase)
            ? "https://api.github.com/repos/SagerNet/sing-box/releases/latest"
            : $"https://api.github.com/repos/SagerNet/sing-box/releases/tags/{Uri.EscapeDataString(releaseVersion.Trim())}";

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Lampac-SingBox/1.0");

        AppendLog($"downloading sing-box ({suffix}) from GitHub...");
        string relJson = await http.GetStringAsync(apiUrl, ct).ConfigureAwait(false);
        var rel = JObject.Parse(relJson);
        var assets = rel["assets"] as JArray;
        string? downloadUrl = assets?
            .OfType<JObject>()
            .FirstOrDefault(a =>
            {
                string n = a.Value<string>("name") ?? "";
                return n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && !n.Contains("musl", StringComparison.OrdinalIgnoreCase);
            })?
            .Value<string>("browser_download_url");

        if (string.IsNullOrEmpty(downloadUrl))
        {
            AppendLog($"no matching sing-box release asset for {suffix}");
            return null;
        }

        string archivePath = Path.Combine(StateStore.DataDir, "sing-box-download" + (OperatingSystem.IsWindows() ? ".zip" : ".tar.gz"));
        using (var resp = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            await using var fs = File.Create(archivePath);
            await resp.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var zip = ZipFile.OpenRead(archivePath);
                var entry = zip.Entries.FirstOrDefault(e => e.Name.Equals("sing-box.exe", StringComparison.OrdinalIgnoreCase));
                if (entry == null) return null;
                entry.ExtractToFile(targetPath, overwrite: true);
            }
            else
            {
                await using var fs = File.OpenRead(archivePath);
                await using var gz = new GZipStream(fs, CompressionMode.Decompress);
                using var tar = new TarReader(gz);
                while (await tar.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false) is TarEntry entry)
                {
                    if (entry.EntryType == TarEntryType.RegularFile &&
                        Path.GetFileName(entry.Name).Equals("sing-box", StringComparison.Ordinal))
                    {
                        await entry.ExtractToFileAsync(targetPath, overwrite: true, ct).ConfigureAwait(false);
                        break;
                    }
                }

                if (File.Exists(targetPath))
                    File.SetUnixFileMode(targetPath,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }
        finally
        {
            try { File.Delete(archivePath); } catch { }
        }

        return File.Exists(targetPath) ? targetPath : null;
    }
}
