using IntroSkip.Models;
using IntroSkip.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Shared;
using Shared.Attributes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace IntroSkip.Controllers;

public class IntroSkipClientController : BaseController
{
    static readonly JsonSerializerSettings JsonSettings = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        NullValueHandling = NullValueHandling.Ignore
    };

    [AllowAnonymous]
    [HttpGet]
    [Route("/introskip.js")]
    [Route("/introskip/js/{token}")]
    public ActionResult PluginJs(string? token)
    {
        Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
        string baseDir = ModInit.modpath ?? "module/IntroSkip";
        string path = Path.Combine(baseDir, "plugin.js");
        if (!System.IO.File.Exists(path))
            return NotFound();

        string js = System.IO.File.ReadAllText(path, Encoding.UTF8)
            .Replace("{localhost}", CoreInit.Host(HttpContext))
            .Replace("{token}", HttpUtility.UrlEncode(token ?? ""));
        return Content(js, "application/javascript; charset=utf-8");
    }

    [AllowAnonymous]
    [HttpGet]
    [HttpHead]
    [Route("/introskip/bumper/{style}/{type}.ts")]
    public async Task<IActionResult> Bumper(string style, string type, [FromQuery] string? id, CancellationToken ct)
    {
        string? filePath = await SkipBumperService.ResolveBumperFileAsync(style, type, id, ModInit.conf, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(filePath) || !System.IO.File.Exists(filePath))
            return NotFound();

        Response.Headers["Cache-Control"] = "public, max-age=3600";
        Response.Headers["Access-Control-Allow-Origin"] = "*";
        Response.Headers["PX-IntroSkip-Bumper"] = $"{SkipBumperService.NormalizeStyle(style)}:{SkipBumperService.NormalizeType(type)}";
        return PhysicalFile(Path.GetFullPath(filePath), "video/mp2t", enableRangeProcessing: true);
    }

    [AllowAnonymous]
    [HttpGet]
    [HttpHead]
    [Route("/introskip/resume/{id}.ts")]
    public async Task<IActionResult> ResumeSegment(string id, CancellationToken ct)
    {
        byte[]? bytes = await SkipBumperService.ResolveResumeSegmentBytesAsync(id, ct).ConfigureAwait(false);
        if (bytes == null || bytes.Length == 0)
            return NotFound();

        Response.Headers["Cache-Control"] = "public, max-age=600";
        Response.Headers["Access-Control-Allow-Origin"] = "*";
        Response.Headers["PX-IntroSkip-Resume"] = id;
        if (HttpMethods.IsHead(Request.Method))
        {
            Response.ContentType = "video/mp2t";
            Response.ContentLength = bytes.Length;
            return Ok();
        }
        return File(bytes, "video/mp2t");
    }

    [HttpGet]
    [Route("/introskip/api/client-pref")]
    public ActionResult GetClientPref([FromQuery] string? uid)
    {
        string? resolvedUid = !string.IsNullOrWhiteSpace(uid)
            ? uid.Trim()
            : PlaybackHookService.ResolveClientUid(HttpContext);

        var pref = SkipStore.GetClientPref(resolvedUid);
        bool serverEnabled = ModInit.conf.enable && ModInit.conf.mode != "off";
        bool effectiveEnabled = serverEnabled && (pref?.enabled ?? true);

        return Content(JsonConvert.SerializeObject(new
        {
            uid = resolvedUid,
            enabled = effectiveEnabled,
            serverEnabled,
            serverWillCut = ModInit.conf.ShouldCutStream,
            showUiToggle = ModInit.conf.showUiToggle
        }, JsonSettings), "application/json; charset=utf-8");
    }

    [HttpGet]
    [Route("/introskip/api/segments")]
    public ActionResult GetSegments([FromQuery] string? url, [FromQuery] string? uid)
    {
        if (string.IsNullOrWhiteSpace(url))
            return Content("{\"status\":\"none\"}", "application/json; charset=utf-8");

        string? resolvedUid = !string.IsNullOrWhiteSpace(uid)
            ? uid.Trim()
            : PlaybackHookService.ResolveClientUid(HttpContext, url);

        var conf = SkipStore.ResolveConfForClient(ModInit.conf, resolvedUid);
        if (!conf.enable || conf.mode == "off")
            return Content("{\"status\":\"off\"}", "application/json; charset=utf-8");

        string? epKey = SkipStore.ResolveEpisodeKeyByUrl(url);
        if (string.IsNullOrEmpty(epKey) && Uri.TryCreate(url, UriKind.Absolute, out var absUri))
            epKey = SkipStore.ResolveEpisodeKeyByUrl(absUri.PathAndQuery);

        if (string.IsNullOrEmpty(epKey))
            return Content("{\"status\":\"unknown\"}", "application/json; charset=utf-8");

        var rec = SkipStore.GetRecord(epKey);
        if (rec == null)
        {
            bool jobRunning = IntroAnalyzerService.IsJobActive(epKey);
            return Content(JsonConvert.SerializeObject(new { status = "pending", analyzing = jobRunning }, JsonSettings), "application/json; charset=utf-8");
        }
        if (rec.disabled)
            return Content("{\"status\":\"disabled\"}", "application/json; charset=utf-8");

        string? mediaId = SkipStore.ResolveMediaId(url);
        bool willCut = conf.ShouldCutStream &&
                       url.Contains("/proxy/", StringComparison.OrdinalIgnoreCase) &&
                       SkipStore.HasCuttableIntervals(rec, mediaId, rec.durationSeconds, conf);

        bool analyzing = IntroAnalyzerService.IsJobActive(epKey);
        var skips = PlaybackHookService.BuildClientSkipSegments(rec.intervals, mediaId, rec.durationSeconds, conf);
        return Content(JsonConvert.SerializeObject(new
        {
            status = rec.status,
            analyzing,
            willCut,
            durationMs = rec.durationSeconds > 0 ? (int)Math.Round(rec.durationSeconds * 1000) : 0,
            skip = skips
        }, JsonSettings), "application/json; charset=utf-8");
    }

    [HttpPost]
    [Route("/introskip/api/client-pref")]
    public async Task<ActionResult> SetClientPref(CancellationToken ct)
    {
        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        string raw = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        ClientPrefPatch? patch = null;
        try { patch = JsonConvert.DeserializeObject<ClientPrefPatch>(raw); } catch { }

        string? resolvedUid = !string.IsNullOrWhiteSpace(patch?.uid)
            ? patch!.uid!.Trim()
            : PlaybackHookService.ResolveClientUid(HttpContext);

        if (string.IsNullOrWhiteSpace(resolvedUid))
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return Content(JsonConvert.SerializeObject(new { error = "uid required" }, JsonSettings), "application/json; charset=utf-8");
        }

        string? clientIp = HttpContext.Features.Get<Shared.Models.Base.RequestModel>()?.IP ?? HttpContext.Connection.RemoteIpAddress?.ToString();
        SkipStore.BindClientIp(clientIp, resolvedUid);

        if (patch?.enabled.HasValue == true)
        {
            if (patch.enabled.Value)
                SkipStore.DeleteClientPref(resolvedUid);
            else
                SkipStore.SetClientPref(new ClientPref { uid = resolvedUid, enabled = false });
        }

        return GetClientPref(resolvedUid);
    }

    class ClientPrefPatch
    {
        public string? uid { get; set; }
        public bool? enabled { get; set; }
    }
}

[Authorization(redirectUri: "/adminpanel/auth")]
public class IntroSkipController : BaseController
{
    static readonly JsonSerializerSettings JsonSettings = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        NullValueHandling = NullValueHandling.Ignore
    };

    [HttpGet]
    [Route("/introskip")]
    public ActionResult Index() => ServeAsset("index.html", "text/html; charset=utf-8");

    [HttpGet]
    [Route("/introskip/style.css")]
    public ActionResult Style() => ServeAsset("style.css", "text/css; charset=utf-8");

    [HttpGet]
    [Route("/introskip/app.js")]
    public ActionResult Script() => ServeAsset("app.js", "application/javascript; charset=utf-8");

    [HttpGet]
    [Route("/introskip/api/status")]
    public ActionResult Status()
    {
        var records = SkipStore.ListRecords();
        var jobs = IntroAnalyzerService.GetActiveJobs();
        return JsonOk(new
        {
            conf = ModInit.conf,
            ffmpeg = AudioFingerprintService.ResolveFfmpegPath(ModInit.conf),
            ffprobe = AudioFingerprintService.ResolveFfprobePath(ModInit.conf),
            totalRecords = records.Count,
            activeJobs = jobs,
            records
        });
    }

    [HttpPost]
    [Route("/introskip/api/config")]
    public async Task<ActionResult> UpdateConfig(CancellationToken ct)
    {
        var patch = await ReadBodyAsync<ConfigPatch>(ct).ConfigureAwait(false);
        if (patch == null)
            return JsonError("invalid body");

        var c = ModInit.conf;
        if (patch.enable.HasValue) c.enable = patch.enable.Value;
        if (patch.showUiToggle.HasValue) c.showUiToggle = patch.showUiToggle.Value;
        if (!string.IsNullOrWhiteSpace(patch.mode) && patch.mode is "off" or "markers" or "cut" or "both") c.mode = patch.mode;
        if (!string.IsNullOrWhiteSpace(patch.transitionStyle) && patch.transitionStyle is "hard" or "card" or "blur") c.transitionStyle = patch.transitionStyle;
        if (patch.transitionDurationSeconds.HasValue) c.transitionDurationSeconds = Math.Clamp(patch.transitionDurationSeconds.Value, 1.0, 4.0);
        if (patch.cutHls.HasValue) c.cutHls = patch.cutHls.Value;
        if (patch.cutMp4.HasValue) c.cutMp4 = patch.cutMp4.Value;
        if (patch.cutOnlyAudioVerified.HasValue) c.cutOnlyAudioVerified = patch.cutOnlyAudioVerified.Value;
        if (patch.injectSkipMarkers.HasValue) c.injectSkipMarkers = patch.injectSkipMarkers.Value;
        if (patch.skipOpening.HasValue) c.skipOpening = patch.skipOpening.Value;
        if (patch.skipEnding.HasValue) c.skipEnding = patch.skipEnding.Value;
        if (patch.skipRecap.HasValue) c.skipRecap = patch.skipRecap.Value;
        if (patch.leavePostCredits.HasValue) c.leavePostCredits = patch.leavePostCredits.Value;
        if (patch.waitOnFirstPlay.HasValue) c.waitOnFirstPlay = patch.waitOnFirstPlay.Value;
        if (patch.waitTimeoutSeconds.HasValue) c.waitTimeoutSeconds = Math.Clamp(patch.waitTimeoutSeconds.Value, 0, 60);
        if (patch.preAnalyzeOnSeasonOpen.HasValue) c.preAnalyzeOnSeasonOpen = patch.preAnalyzeOnSeasonOpen.Value;
        if (patch.preAnalyzeNextEpisodes.HasValue) c.preAnalyzeNextEpisodes = Math.Clamp(patch.preAnalyzeNextEpisodes.Value, 0, 5);
        if (patch.useAniSkip.HasValue) c.useAniSkip = patch.useAniSkip.Value;
        if (patch.useAudioFingerprint.HasValue) c.useAudioFingerprint = patch.useAudioFingerprint.Value;
        if (patch.preferAudioOverAniSkip.HasValue) c.preferAudioOverAniSkip = patch.preferAudioOverAniSkip.Value;
        if (patch.boundaryPaddingSeconds.HasValue) c.boundaryPaddingSeconds = Math.Clamp(patch.boundaryPaddingSeconds.Value, 0, 10);

        SkipStore.SaveRuntimeOverrides(c);
        IntroAnalyzerService.Reconfigure(c);
        return JsonOk(new { ok = true, conf = c });
    }

    [HttpPost]
    [Route("/introskip/api/record/save")]
    public async Task<ActionResult> SaveRecord(CancellationToken ct)
    {
        var body = await ReadBodyAsync<SaveRecordBody>(ct).ConfigureAwait(false);
        if (body == null || string.IsNullOrWhiteSpace(body.key))
            return JsonError("key required");

        var rec = SkipStore.GetRecord(body.key);
        if (rec == null)
            return JsonError("record not found", 404);

        if (body.disabled.HasValue)
            rec.disabled = body.disabled.Value;

        if (body.intervals != null)
        {
            var cleaned = new List<SkipInterval>();
            foreach (var iv in body.intervals)
            {
                if (iv.end > iv.start && iv.start >= 0)
                {
                    cleaned.Add(new SkipInterval
                    {
                        type = string.IsNullOrWhiteSpace(iv.type) ? "op" : iv.type.ToLowerInvariant(),
                        start = Math.Round(iv.start, 2),
                        end = Math.Round(iv.end, 2),
                        source = "manual",
                        confidence = 1.0
                    });
                }
            }
            rec.intervals = cleaned;
            rec.status = "manual";
        }

        SkipStore.UpsertRecord(rec);
        return JsonOk(new { ok = true, record = rec });
    }

    [HttpPost]
    [Route("/introskip/api/record/delete")]
    public async Task<ActionResult> DeleteRecord(CancellationToken ct)
    {
        var body = await ReadBodyAsync<KeyBody>(ct).ConfigureAwait(false);
        if (body == null || string.IsNullOrWhiteSpace(body.key))
            return JsonError("key required");

        return JsonOk(new { ok = SkipStore.DeleteRecord(body.key) });
    }

    [HttpPost]
    [Route("/introskip/api/record/reanalyze")]
    public async Task<ActionResult> Reanalyze(CancellationToken ct)
    {
        var body = await ReadBodyAsync<KeyBody>(ct).ConfigureAwait(false);
        if (body == null || string.IsNullOrWhiteSpace(body.key))
            return JsonError("key required");

        var src = SkipStore.GetEpisodeSource(body.key);
        if (src == null)
            return JsonError("episode source not in memory (open season in Lampa first)", 404);

        IntroAnalyzerService.EnqueueBackground(src, force: true);
        return JsonOk(new { ok = true, queued = body.key });
    }

    [HttpPost]
    [Route("/introskip/api/clear")]
    public ActionResult ClearAll()
    {
        SkipStore.ClearRecords();
        return JsonOk(new { ok = true });
    }

    ActionResult ServeAsset(string fileName, string contentType)
    {
        string baseDir = ModInit.modpath ?? "module/IntroSkip";
        string path = Path.Combine(baseDir, "wwwroot", fileName);
        if (!System.IO.File.Exists(path))
            return NotFound();

        return Content(System.IO.File.ReadAllText(path, Encoding.UTF8), contentType);
    }

    async Task<T?> ReadBodyAsync<T>(CancellationToken ct) where T : class
    {
        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        string raw = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        try { return JsonConvert.DeserializeObject<T>(raw); }
        catch { return null; }
    }

    ActionResult JsonOk(object payload)
        => Content(JsonConvert.SerializeObject(payload, JsonSettings), "application/json; charset=utf-8");

    ActionResult JsonError(string message, int statusCode = 400)
    {
        Response.StatusCode = statusCode;
        return Content(JsonConvert.SerializeObject(new { error = message }, JsonSettings), "application/json; charset=utf-8");
    }

    class KeyBody
    {
        public string? key { get; set; }
    }

    class SaveRecordBody
    {
        public string? key { get; set; }
        public bool? disabled { get; set; }
        public List<SkipInterval>? intervals { get; set; }
    }

    class ConfigPatch
    {
        public bool? enable { get; set; }
        public bool? showUiToggle { get; set; }
        public string? mode { get; set; }
        public string? transitionStyle { get; set; }
        public double? transitionDurationSeconds { get; set; }
        public bool? cutHls { get; set; }
        public bool? cutMp4 { get; set; }
        public bool? cutOnlyAudioVerified { get; set; }
        public bool? injectSkipMarkers { get; set; }
        public bool? skipOpening { get; set; }
        public bool? skipEnding { get; set; }
        public bool? skipRecap { get; set; }
        public bool? leavePostCredits { get; set; }
        public bool? waitOnFirstPlay { get; set; }
        public int? waitTimeoutSeconds { get; set; }
        public bool? preAnalyzeOnSeasonOpen { get; set; }
        public int? preAnalyzeNextEpisodes { get; set; }
        public bool? useAniSkip { get; set; }
        public bool? useAudioFingerprint { get; set; }
        public bool? preferAudioOverAniSkip { get; set; }
        public double? boundaryPaddingSeconds { get; set; }
    }
}
