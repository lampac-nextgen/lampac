#:sdk Microsoft.NET.Sdk.Web
#:project ../../Modules/Adult/PornHub/PornHub.csproj
#:project ../../Modules/Adult/Chaturbate/Chaturbate.csproj

// dotnet run --file Core/tests/sisi-providers.cs
// The strings below model old and new player responses. No network requests are made.
using Chaturbate;
using Microsoft.AspNetCore.Mvc;
using PornHub;
using Shared.Services;
using System;
using System.Linq;
using System.Reflection;

const string clip = "https://cdn.example/media.m3u8";
const string metadata = "https://www.pornhub.com/video/get_media?id=fixture";
var html = $$"""
    <script>var player = {"mediaDefinitions":[
      {"format":"hls","quality":"720","videoUrl":"{{clip}}"},
      {"format":"hls","quality":[720,1080],"videoUrl":"{{clip}}"},
      {"format":"mp4","remote":true,"videoUrl":"{{metadata}}"}
    ]};</script>
    """;
var stream = PornHubTo.StreamLinks(html, "phub/vidosik", "phub", out var endpoint);
Check(stream?.qualitys["720p"] == clip && endpoint == metadata, "structured player tracks");

Check(stream?.qualitys["auto"] == clip, "adaptive renditions");

var legacy = $$"""{"videoUrl":"{{clip}}","quality":"720"}""";
Check(PornHubTo.StreamLinks(legacy, "phubprem/vidosik", "phubprem")?.qualitys["720p"] == clip, "legacy player tracks");
Check(PornHubTo.Mp4Tracks($$"""[{"quality":1080,"videoUrl":"{{clip}}"}]""")["1080p"] == clip, "MP4 list");
Check(PornHubTo.StreamLinks("empty watch page", "phub/vidosik", "phub") == null, "missing player");
Check(PornHubTo.StreamLinksUri("https://example.test", "a&b").EndsWith("a%26b"), "encoded view key");

var resolver = typeof(ChaturbateController).GetMethod(nameof(ChaturbateController.Vidosik));
Check(resolver?.GetCustomAttribute<ResponseCacheAttribute>()?.NoStore == true &&
    !resolver.GetCustomAttributesData().Any(a => a.AttributeType.Name == "StaticacheAttribute"), "uncached live resolver");
Check(SisiCoverProxy.Allows("Tizam", "https://tv4.tizam.org/covers/1.jpg"), "Tizam cover");
Check(SisiCoverProxy.Allows("Porntrex", "https://ptx.cdntrex.com/covers/2.jpg"), "Porntrex cover");
Check(!SisiCoverProxy.Allows("PornHub", "https://ptx.cdntrex.com/covers/2.jpg"), "provider allowlists are separate");
Console.WriteLine("SISI provider checks passed");

static void Check(bool success, string name)
{
    if (!success)
        throw new InvalidOperationException(name);
}
