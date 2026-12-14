using EcoMode.Services;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Shared;
using Shared.Attributes;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EcoMode.Controllers;

[Authorization(redirectUri: "/adminpanel/auth")]
public class EcoModeController : BaseController
{
    static readonly JsonSerializerSettings JsonSettings = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        NullValueHandling = NullValueHandling.Ignore
    };

    [HttpGet]
    [Route("/ecomode")]
    public ActionResult Index() => ServeAsset("index.html", "text/html; charset=utf-8");

    [HttpGet]
    [Route("/ecomode/style.css")]
    public ActionResult Style() => ServeAsset("style.css", "text/css; charset=utf-8");

    [HttpGet]
    [Route("/ecomode/app.js")]
    public ActionResult Script() => ServeAsset("app.js", "application/javascript; charset=utf-8");

    [HttpGet]
    [Route("/ecomode/api/status")]
    public async Task<ActionResult> Status()
        => JsonOk(await EcoModeManager.GetStatusAsync().ConfigureAwait(false));

    [HttpPost]
    [Route("/ecomode/api/sleep")]
    public async Task<ActionResult> Sleep(CancellationToken ct)
    {
        var body = await ReadBodyAsync<TargetBody>(ct).ConfigureAwait(false);
        return JsonOk(await EcoModeManager.SleepAsync(body?.target, body?.force == true).ConfigureAwait(false));
    }

    [HttpPost]
    [Route("/ecomode/api/wake")]
    public async Task<ActionResult> Wake(CancellationToken ct)
    {
        var body = await ReadBodyAsync<TargetBody>(ct).ConfigureAwait(false);
        return JsonOk(await EcoModeManager.WakeAsync(body?.target).ConfigureAwait(false));
    }

    [HttpPost]
    [Route("/ecomode/api/gc")]
    public async Task<ActionResult> Compact()
        => JsonOk(await EcoModeManager.CompactNowAsync().ConfigureAwait(false));

    ActionResult ServeAsset(string fileName, string contentType)
    {
        if (string.IsNullOrEmpty(ModInit.modpath))
            return StatusCode(500);

        string path = Path.Combine(ModInit.modpath, "wwwroot", fileName);
        if (!System.IO.File.Exists(path))
            return StatusCode(404);

        return Content(System.IO.File.ReadAllText(path, Encoding.UTF8), contentType);
    }

    async Task<T?> ReadBodyAsync<T>(CancellationToken ct) where T : class
    {
        try
        {
            using var reader = new StreamReader(Request.Body, Encoding.UTF8, false, leaveOpen: true);
            string raw = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(raw) ? null : JsonConvert.DeserializeObject<T>(raw);
        }
        catch
        {
            return null;
        }
    }

    ContentResult JsonOk(object data) => new()
    {
        Content = JsonConvert.SerializeObject(data, JsonSettings),
        ContentType = "application/json; charset=utf-8",
        StatusCode = 200
    };

    sealed class TargetBody
    {
        public string? target { get; set; }
        public bool force { get; set; }
    }
}
