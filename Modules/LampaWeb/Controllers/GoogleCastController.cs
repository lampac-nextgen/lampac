using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Newtonsoft.Json;
using Shared;

namespace LampaWeb;

public sealed class GoogleCastController : BaseController
{
    static string SenderOrigin => ModInit.conf.googleCastSenderOrigin;
    static string ReceiverOrigin => ModInit.conf.googleCastReceiverOrigin;
    const int MaxPlaylist = 65536;
    static readonly MemoryCache playlists = new(new MemoryCacheOptions { SizeLimit = 4 * 1024 * 1024 });

    [HttpGet, AllowAnonymous, Route("googlecast.js")]
    public IActionResult Sender()
    {
        if (!ModInit.conf.initPlugins.googlecast) return NotFound();
        string scripts = Path.Combine(ModInit.modpath, "plugins");
        // Escape slashes so reverse proxies that rewrite media links leave these two origins intact.
        string origins = Uri.TryCreate(SenderOrigin, UriKind.Absolute, out var sender) &&
            sender.Authority.Equals(Request.Host.Value, StringComparison.OrdinalIgnoreCase)
            ? JsonConvert.SerializeObject(new[] { SenderOrigin, ReceiverOrigin }).Replace("/", "\\/") : "[]";
        string configure = $";(function(o){{if(o[0] && o[1] && location.origin===o[0]) window.LampaCastMedia.receiverOrigin=o[1];}})({origins});\n";
        return Content(System.IO.File.ReadAllText(Path.Combine(scripts, "google-cast-media.js")) +
            "\n" + configure + System.IO.File.ReadAllText(Path.Combine(scripts, "google-cast.js")),
            "application/javascript; charset=utf-8");
    }

    public sealed class MasterRequest { public string Playlist { get; set; } }

    [HttpPost, Route("googlecast/playlist"), RequestSizeLimit(MaxPlaylist * 2)]
    public IActionResult CreateMaster([FromBody] MasterRequest body)
    {
        if (!ModInit.conf.initPlugins.googlecast) return NotFound();
        if (!Uri.TryCreate(Request.Headers["Origin"].ToString(), UriKind.Absolute, out var origin) ||
            origin.Scheme != "https" || !origin.Authority.Equals(Request.Host.Value, StringComparison.OrdinalIgnoreCase))
            return StatusCode(403);

        string master = body?.Playlist;
        if (!ValidMaster(master, origin.GetLeftPart(UriPartial.Authority) == SenderOrigin ? ReceiverOrigin : null))
            return BadRequest();

        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        playlists.Set(id, master, new MemoryCacheEntryOptions {
            Size = master.Length * 2 + 128, AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(24)
        });
        if (!playlists.TryGetValue(id, out _)) return StatusCode(503);
        Response.Headers["Cache-Control"] = "no-store";
        return Ok(new { path = $"/googlecast/playlist/{id}.m3u8" });
    }

    [AllowAnonymous, HttpGet, Route("googlecast/playlist/{id}.m3u8")]
    public IActionResult ReadMaster(string id)
    {
        if (!ModInit.conf.initPlugins.googlecast) return NotFound();
        if (id?.Length != 48 || !playlists.TryGetValue(id, out string master)) return NotFound();
        Response.Headers["Access-Control-Allow-Origin"] = "*";
        Response.Headers["Cache-Control"] = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Content(master, "application/vnd.apple.mpegurl");
    }

    // The receiver downloads the renditions itself. Only master playlists can be stored here.
    static bool ValidMaster(string master, string allowedHttpOrigin)
    {
        if (string.IsNullOrEmpty(master) || master.Length > MaxPlaylist || master.Contains('\r') ||
            !master.StartsWith("#EXTM3U\n", StringComparison.Ordinal)) return false;
        bool needsUrl = false, hasVariant = false;
        bool Allowed(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            string.IsNullOrEmpty(uri.UserInfo) && (uri.Scheme == "https" ||
            (uri.Scheme == "http" && uri.GetLeftPart(UriPartial.Authority) == allowedHttpOrigin));
        foreach (string line in master.Split('\n').Skip(1))
        {
            if (line.Length == 0) continue;
            if (line.Any(char.IsControl) || line.Contains('<') || line.Contains('>')) return false;
            if (needsUrl)
            {
                if (!Allowed(line)) return false;
                hasVariant = true;
                needsUrl = false;
            }
            else if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) needsUrl = true;
            else if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
            {
                int at = "#EXT-X-MEDIA:".Length;
                while (at < line.Length)
                {
                    var m = mediaAttribute.Match(line, at);
                    if (!m.Success) return false;
                    if (m.Groups[1].Value == "URI" &&
                        (!m.Groups[2].Success || !Allowed(m.Groups[2].Value))) return false;
                    at += m.Length;
                }
            }
            else if (line != "#EXT-X-INDEPENDENT-SEGMENTS" && !Regex.IsMatch(line, @"^#EXT-X-VERSION:\d+$"))
                return false;
        }
        return hasVariant && !needsUrl;
    }

    static readonly Regex mediaAttribute = new("\\G([A-Z0-9-]+)=(?:\"([^\"]*)\"|[^,\\s\"]+)(?:,|$)");
}
