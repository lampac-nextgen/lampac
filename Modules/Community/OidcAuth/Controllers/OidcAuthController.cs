using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using OidcAuth.Models;
using OidcAuth.Services;
using Shared;
using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using IO = System.IO;

namespace OidcAuth.Controllers
{
    [AllowAnonymous]
    public class OidcAuthController : BaseController
    {
        static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            NullValueHandling = NullValueHandling.Ignore
        };

        public sealed class LinkBody
        {
            public string? uid { get; set; }
        }

        [HttpGet]
        [Route("/oidc/config")]
        public ActionResult Config()
        {
            bool enabled = IsEnabled(out _);
            bool adminEnabled = enabled && IsAdminEnabled(out _);
            return JsonOk(new
            {
                enabled,
                name = ModInit.conf?.name ?? "OIDC",
                loginPath = "/oidc/login",
                denyInstalled = ModInit.DenyInstalled(),
                clientAuthMethod = ModInit.conf?.clientAuthMethod ?? "auto",
                verifyIdTokenSignature = ModInit.conf?.verifyIdTokenSignature ?? false,
                bindExistingUid = ModInit.conf?.bindExistingUid ?? true,
                allowDeviceApprove = ModInit.conf?.allowDeviceApprove ?? true,
                admin = new
                {
                    enabled = adminEnabled,
                    disablePasswordLogin = adminEnabled && (ModInit.conf?.admin?.disablePasswordLogin == true),
                    loginPath = "/oidc/admin/login",
                    logoutPath = "/oidc/admin/logout",
                    statusPath = "/oidc/admin/status",
                    name = ModInit.conf?.name ?? "OIDC"
                }
            });
        }

        [HttpGet]
        [Route("/oidc/admin/login")]
        public async Task<ActionResult> AdminLogin(string returnUrl)
        {
            if (!IsAdminEnabled(out string? error))
                return TextError(400, error ?? "oidc admin: disabled");

            DiscoveryDocument? doc = await OidcDiscovery.GetAsync().ConfigureAwait(false);
            if (doc == null)
                return TextError(503, "oidc: discovery unavailable");

            string state = OidcFlowService.RandomBase64Url(32);
            string nonce = OidcFlowService.RandomBase64Url(16);
            string verifier = OidcFlowService.RandomBase64Url(64);

            PendingFlowStore.Add(state, new PendingFlow
            {
                Nonce = nonce,
                CodeVerifier = verifier,
                ReturnUrl = SafeReturnUrl(returnUrl, "/adminpanel"),
                IsAdmin = true
            });

            string url = OidcFlowService.BuildAuthorizeUrl(
                doc,
                ModInit.conf,
                RedirectBase() + "/oidc/callback",
                state,
                nonce,
                OidcFlowService.CodeChallenge(verifier),
                AdminPolicyEvaluator.ResolveAdminScopes(ModInit.conf));

            return Redirect(url);
        }

        [HttpGet]
        [Route("/oidc/admin/status")]
        public ActionResult AdminStatus()
        {
            string cookieName = AdminCookieName();
            if (IsAdminEnabled(out _) &&
                Request.Cookies.TryGetValue(cookieName, out string? token) &&
                AdminSessionService.TryValidate(token, out var session) &&
                session != null)
            {
                return JsonOk(new
                {
                    authenticated = true,
                    sub = session.sub,
                    email = session.email,
                    name = session.name,
                    expiresAt = DateTimeOffset.FromUnixTimeSeconds(session.exp)
                });
            }

            return JsonOk(new { authenticated = false });
        }

        [HttpGet]
        [HttpPost]
        [Route("/oidc/admin/logout")]
        public async Task<ActionResult> AdminLogout(string returnUrl, bool idp = false)
        {
            string cookieName = AdminCookieName();
            if (Request.Cookies.TryGetValue(cookieName, out string? token))
                AdminSessionService.Revoke(token);

            Response.Cookies.Delete(cookieName, new CookieOptions { Path = "/", IsEssential = true });
            Response.Cookies.Delete("accspasswd", new CookieOptions { Path = "/", IsEssential = true });

            if (idp && IsEnabled(out _))
            {
                DiscoveryDocument? doc = await OidcDiscovery.GetAsync().ConfigureAwait(false);
                if (doc?.end_session_endpoint != null)
                {
                    string postLogout = RedirectBase() + SafeReturnUrl(returnUrl, "/adminpanel/auth");
                    string sep = doc.end_session_endpoint.Contains('?') ? "&" : "?";
                    return Redirect(
                        $"{doc.end_session_endpoint}{sep}post_logout_redirect_uri={Uri.EscapeDataString(postLogout)}" +
                        $"&client_id={Uri.EscapeDataString(ModInit.conf.clientId)}");
                }
            }

            return Redirect(SafeReturnUrl(returnUrl, "/adminpanel/auth"));
        }

        [HttpGet]
        [Route("/oidc/login")]
        public async Task<ActionResult> Login(string uid, string returnUrl, string link)
        {
            if (!IsEnabled(out string? error))
                return TextError(400, error ?? "oidc: disabled");

            DiscoveryDocument? doc = await OidcDiscovery.GetAsync().ConfigureAwait(false);
            if (doc == null)
                return TextError(503, "oidc: discovery unavailable");

            string state = OidcFlowService.RandomBase64Url(32);
            string nonce = OidcFlowService.RandomBase64Url(16);
            string verifier = OidcFlowService.RandomBase64Url(64);

            string? linkCode = string.IsNullOrWhiteSpace(link) ? null : link.Trim();
            if (linkCode != null && !LinkStore.Exists(linkCode))
                return TextError(400, "oidc: unknown link code");

            string? deviceUid = !string.IsNullOrWhiteSpace(uid)
                ? uid.Trim()
                : LinkStore.GetDeviceUid(linkCode);

            PendingFlowStore.Add(state, new PendingFlow
            {
                DeviceUid = deviceUid,
                Nonce = nonce,
                CodeVerifier = verifier,
                ReturnUrl = SafeReturnUrl(returnUrl),
                LinkCode = linkCode
            });

            string url = OidcFlowService.BuildAuthorizeUrl(
                doc,
                ModInit.conf,
                RedirectBase() + "/oidc/callback",
                state,
                nonce,
                OidcFlowService.CodeChallenge(verifier));

            return Redirect(url);
        }

        [HttpGet]
        [Route("/oidc/callback")]
        public async Task<ActionResult> Callback(string code, string state, string error, string error_description)
        {
            if (!IsEnabled(out string? cfgError))
                return TextError(400, cfgError ?? "oidc: disabled");

            if (!string.IsNullOrEmpty(error))
                return TextError(400, $"oidc: {error} {error_description}".Trim());

            PendingFlow? flow = PendingFlowStore.Take(state);
            if (flow == null)
                return TextError(400, "oidc: unknown or expired state");

            if (string.IsNullOrEmpty(code))
                return TextError(400, "oidc: code is missing");

            DiscoveryDocument? doc = await OidcDiscovery.GetAsync().ConfigureAwait(false);
            if (doc == null)
                return TextError(503, "oidc: discovery unavailable");

            try
            {
                OidcAuthConf conf = ModInit.conf;

                (string accessToken, string? idToken) = await OidcFlowService
                    .ExchangeCodeAsync(conf, doc, code, RedirectBase() + "/oidc/callback", flow.CodeVerifier)
                    .ConfigureAwait(false);

                await OidcFlowService.ValidateIdTokenAsync(idToken, conf, doc, flow.Nonce).ConfigureAwait(false);

                JObject? idPayload = null;
                if (!string.IsNullOrEmpty(idToken))
                {
                    try { idPayload = OidcFlowService.JwtPayload(idToken); }
                    catch { }
                }

                JObject userinfo = await OidcFlowService.GetUserinfoAsync(doc, accessToken).ConfigureAwait(false);

                string? sub = userinfo.Value<string>("sub");
                if (string.IsNullOrWhiteSpace(sub))
                    return TextError(400, "oidc: userinfo has no sub");

                if (sub.Contains('@'))
                    Console.WriteLine("OidcAuth: sub looks like an email - check provider Subject Mode (hashed user id or UUID, not username/email).");

                string? email = userinfo.Value<string>("email") ?? idPayload?.Value<string>("email");
                string? username = FirstNonEmpty(
                    userinfo.Value<string>("preferred_username"),
                    userinfo.Value<string>("nickname"),
                    userinfo.Value<string>("name"),
                    idPayload?.Value<string>("preferred_username"),
                    idPayload?.Value<string>("name"));

                if (flow.IsAdmin)
                {
                    if (!IsAdminEnabled(out string? adminErr))
                        return TextError(403, adminErr ?? "oidc admin: disabled");

                    var access = AdminPolicyEvaluator.Evaluate(conf.admin, userinfo, idPayload);
                    if (!access.Allowed)
                    {
                        Console.WriteLine($"OidcAuth: admin access denied for sub={sub} ({access.Reason})");
                        return AdminDeniedPage();
                    }

                    int sessionHours = conf.admin.sessionHours > 0 ? conf.admin.sessionHours : 24;
                    string sessionToken = AdminSessionService.CreateToken(sub, email, username, sessionHours);
                    bool secure = Request.IsHttps || RedirectBase().StartsWith("https://", StringComparison.OrdinalIgnoreCase);

                    Response.Cookies.Append(AdminCookieName(), sessionToken, new CookieOptions
                    {
                        HttpOnly = true,
                        Secure = secure,
                        SameSite = SameSiteMode.Lax,
                        IsEssential = true,
                        Path = "/",
                        MaxAge = TimeSpan.FromHours(Math.Clamp(sessionHours, 1, 24 * 180))
                    });

                    return Redirect(SafeReturnUrl(flow.ReturnUrl, "/adminpanel"));
                }

                (string uid, _) = AccsdbUserSync.ResolveOrRegister(conf, sub, email, username, flow.DeviceUid);

                if (flow.LinkCode != null)
                {
                    if (!LinkStore.Bind(flow.LinkCode, uid))
                        return TextError(410, "oidc: link expired");

                    return QrSuccessPage();
                }

                string target = flow.ReturnUrl ?? "/";
                string sep = target.Contains('?') ? "&" : "?";
                return Redirect($"{target}{sep}oidc=ok&uid={Uri.EscapeDataString(uid)}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"OidcAuth: callback failed: {ex.Message}");
                return TextError(400, "oidc: login failed");
            }
        }

        [HttpPost]
        [Route("/oidc/link")]
        public async Task<ActionResult> CreateLink(string? uid)
        {
            if (!IsEnabled(out string? error))
                return JsonError(400, error ?? "oidc: disabled");

            string? deviceUid = uid;
            if (string.IsNullOrWhiteSpace(deviceUid) && Request.ContentLength is > 0 and < 4096)
            {
                try
                {
                    using var reader = new IO.StreamReader(Request.Body);
                    string raw = await reader.ReadToEndAsync().ConfigureAwait(false);
                    var body = JsonConvert.DeserializeObject<LinkBody>(raw);
                    deviceUid = body?.uid;
                }
                catch { }
            }

            string code = LinkStore.Create(deviceUid);

            return JsonOk(new
            {
                link = code,
                url = $"{RedirectBase()}/oidc/link/{code}",
                qrUrl = $"/oidc/link/{code}/qr.svg"
            });
        }

        [HttpGet]
        [Route("/oidc/link/{code}/qr.svg")]
        public ActionResult LinkQrSvg(string code)
        {
            if (!IsEnabled(out _) || !LinkStore.Exists(code))
                return StatusCode(404);

            string targetUrl = $"{RedirectBase()}/oidc/link/{Uri.EscapeDataString(code)}";
            string svg = QrSvgGenerator.RenderSvg(targetUrl);

            Response.Headers["Cache-Control"] = "no-store";
            return Content(svg, "image/svg+xml; charset=utf-8");
        }

        [HttpGet]
        [Route("/oidc/link/{code}")]
        public ActionResult OpenLink(string code)
        {
            if (!IsEnabled(out _) || !LinkStore.Exists(code))
                return TextError(404, "oidc: link expired or unknown");

            if (!ModInit.conf.allowDeviceApprove)
                return Redirect($"/oidc/login?link={Uri.EscapeDataString(code)}&returnUrl=/");

            Response.Headers["Cache-Control"] = "no-store";
            return QrApprovePage(code, ModInit.conf.name ?? "OIDC");
        }

        [HttpPost]
        [Route("/oidc/link/{code}/approve")]
        public async Task<ActionResult> ApproveLink(string code, string? uid)
        {
            if (!IsEnabled(out string? error))
                return JsonError(400, error ?? "oidc: disabled");

            if (!ModInit.conf.allowDeviceApprove)
                return JsonError(403, "oidc: device approve disabled");

            if (!LinkStore.Exists(code))
                return JsonError(410, "oidc: link expired or unknown");

            string? candidateUid = uid;
            if (string.IsNullOrWhiteSpace(candidateUid) && Request.ContentLength is > 0 and < 4096)
            {
                try
                {
                    using var reader = new IO.StreamReader(Request.Body);
                    string raw = await reader.ReadToEndAsync().ConfigureAwait(false);
                    var body = JsonConvert.DeserializeObject<LinkBody>(raw);
                    candidateUid = body?.uid;
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(candidateUid))
                return JsonError(401, "oidc: missing uid");

            var user = CoreInit.conf.accsdb.findUser(candidateUid.Trim());
            if (user == null || user.ban || user.expires <= DateTime.Now)
                return JsonError(401, "oidc: unauthorized device");

            if (!LinkStore.Bind(code, user.id))
                return JsonError(410, "oidc: link expired");

            return JsonOk(new { ok = true });
        }

        [HttpGet]
        [Route("/oidc/link/{code}/status")]
        public ActionResult LinkStatus(string code)
        {
            if (!IsEnabled(out _))
                return JsonError(400, "oidc: disabled");

            string uid = LinkStore.Take(code) ?? string.Empty;

            return JsonOk(new { uid });
        }

        [HttpGet]
        [Route("/oidc/status")]
        public ActionResult Status(string uid)
        {
            bool ok = false;
            string? label = null;

            if (!string.IsNullOrWhiteSpace(uid))
            {
                var user = CoreInit.conf.accsdb.findUser(uid);
                ok = user != null && !user.ban && user.expires > DateTime.Now;
                if (ok)
                    label = AccsdbUserSync.GetDisplayLabel(user);
            }

            return JsonOk(new { ok, label });
        }

        [HttpGet]
        [Route("/oidc/logout")]
        public async Task<ActionResult> Logout()
        {
            if (!IsEnabled(out _))
                return Redirect("/");

            DiscoveryDocument? doc = await OidcDiscovery.GetAsync().ConfigureAwait(false);
            if (doc?.end_session_endpoint == null)
                return Redirect("/");

            string postLogout = RedirectBase() + "/";
            string sep = doc.end_session_endpoint.Contains('?') ? "&" : "?";

            return Redirect(
                $"{doc.end_session_endpoint}{sep}post_logout_redirect_uri={Uri.EscapeDataString(postLogout)}" +
                $"&client_id={Uri.EscapeDataString(ModInit.conf.clientId)}");
        }

        [HttpGet]
        [Route("/oidc/deny.js")]
        public ActionResult DenyJs()
        {
            try
            {
                if (string.IsNullOrEmpty(ModInit.modpath))
                    return StatusCode(404);

                string source = IO.Path.Combine(ModInit.modpath, "plugins", "deny.js");
                if (!IO.File.Exists(source))
                    return StatusCode(404);

                return new ContentResult
                {
                    Content = IO.File.ReadAllText(source),
                    ContentType = "text/javascript; charset=utf-8",
                    StatusCode = 200
                };
            }
            catch
            {
                return StatusCode(404);
            }
        }

        ContentResult QrApprovePage(string code, string providerName)
        {
            string preferred = Request.Headers.AcceptLanguage.ToString().Split(',')[0];
            (string lang, string title, string checking, string subtitle, string approveBtn, string ssoBtn, string doneTitle, string doneMsg, string errMsg, string codeLabel) = preferred switch
            {
                var value when value.StartsWith("ru", StringComparison.OrdinalIgnoreCase) => (
                    "ru",
                    "Подтверждение входа",
                    "Проверяем текущую сессию…",
                    "Подтвердите вход на телевизоре с аккаунта на этом устройстве или войдите через провайдера.",
                    "Подтвердить с этого устройства",
                    $"Войти через {providerName}",
                    "Вход подтверждён",
                    "Вернитесь к экрану телевизора. Авторизация продолжится автоматически.",
                    "Не удалось подтвердить вход. Код мог истечь — попробуйте отсканировать QR снова.",
                    "Код устройства"
                ),
                var value when value.StartsWith("uk", StringComparison.OrdinalIgnoreCase) => (
                    "uk",
                    "Підтвердження входу",
                    "Перевіряємо поточну сесію…",
                    "Підтвердіть вхід на телевізорі з облікового запису на цьому пристрої або увійдіть через провайдера.",
                    "Підтвердити з цього пристрою",
                    $"Увійти через {providerName}",
                    "Вхід підтверджено",
                    "Поверніться до телевізора. Вхід продовжиться автоматично.",
                    "Не вдалося підтвердити вхід. Код міг закінчитися — спробуйте відсканувати QR ще раз.",
                    "Код пристрою"
                ),
                var value when value.StartsWith("zh", StringComparison.OrdinalIgnoreCase) => (
                    "zh",
                    "确认登录",
                    "正在检查当前会话…",
                    "使用此设备已登录的账号确认电视登录，或通过身份提供商重新登录。",
                    "使用此设备确认登录",
                    $"使用 {providerName} 登录",
                    "登录已确认",
                    "请返回电视屏幕。登录将自动继续。",
                    "无法确认登录。二维码可能已过期，请重新扫描。",
                    "设备代码"
                ),
                _ => (
                    "en",
                    "Confirm sign-in",
                    "Checking current session…",
                    "Approve TV sign-in using the account already signed in on this device, or sign in via provider.",
                    "Approve from this device",
                    $"Sign in with {providerName}",
                    "Sign-in approved",
                    "Return to your TV. Sign-in will continue automatically.",
                    "Could not approve sign-in. The code may have expired — scan the QR again.",
                    "Device code"
                )
            };

            string safeCode = WebUtility.HtmlEncode(code);
            string codeJs = JsonConvert.SerializeObject(code);
            string loginUrlJs = JsonConvert.SerializeObject($"/oidc/login?link={Uri.EscapeDataString(code)}&returnUrl=/");
            string doneTitleJs = JsonConvert.SerializeObject(doneTitle);
            string doneMsgJs = JsonConvert.SerializeObject(doneMsg);
            string errMsgJs = JsonConvert.SerializeObject(errMsg);

            string html = $@"<!doctype html>
<html lang=""{lang}"">
<head>
<meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<title>{WebUtility.HtmlEncode(title)}</title>
<style>
  *{{box-sizing:border-box}}
  body{{margin:0;min-height:100vh;display:grid;place-items:center;padding:24px;background:radial-gradient(80% 70% at 80% 20%,#29232e 0%,#111116 55%,#0a0a0b 100%);color:#fafafa;font:16px/1.5 -apple-system,BlinkMacSystemFont,""Segoe UI"",system-ui,sans-serif}}
  .card{{width:100%;max-width:420px;padding:28px 24px;border:1px solid rgba(255,255,255,.14);border-radius:24px;background:rgba(20,20,24,.82);backdrop-filter:blur(16px);box-shadow:0 20px 60px rgba(0,0,0,.45)}}
  .brand{{display:flex;align-items:center;gap:10px;font-size:13px;font-weight:700;letter-spacing:.12em;text-transform:uppercase;color:#a5a5ad;margin-bottom:16px}}
  h1{{margin:0 0 8px;font-size:24px;line-height:1.25}}
  p{{margin:0 0 18px;color:#c7c7cc;font-size:15px}}
  .pill{{display:flex;justify-content:space-between;align-items:center;padding:12px 16px;border-radius:14px;background:rgba(255,255,255,.06);border:1px solid rgba(255,255,255,.1);margin-bottom:14px;font-size:14px}}
  .pill strong{{font-family:ui-monospace,SFMono-Regular,Menlo,monospace;letter-spacing:.14em;font-size:16px;color:#fff}}
  .acct{{padding:10px 14px;border-radius:12px;background:rgba(109,93,251,.16);border:1px solid rgba(139,127,255,.35);color:#e4e2ff;font-size:14px;margin-bottom:18px;word-break:break-all}}
  .btn{{display:flex;align-items:center;justify-content:center;gap:8px;width:100%;min-height:48px;padding:12px 18px;border-radius:999px;border:1px solid transparent;font:600 15px/1.2 inherit;cursor:pointer;text-decoration:none;transition:background .15s,border-color .15s,opacity .15s}}
  .btn-primary{{background:#6d5dfb;color:#fff;margin-bottom:10px}}
  .btn-primary:hover{{background:#7d6fff}}
  .btn-secondary{{background:rgba(255,255,255,.07);border-color:rgba(255,255,255,.16);color:#fafafa}}
  .btn-secondary:hover{{background:rgba(255,255,255,.12)}}
  .btn:disabled{{opacity:.55;cursor:default}}
  .err{{margin-top:12px;color:#ff9185;font-size:14px;min-height:20px}}
  .hidden{{display:none}}
</style>
</head>
<body>
<div class=""card"">
  <div class=""brand"">Lampac · OIDC</div>
  <div id=""state-loading"">
    <h1>{WebUtility.HtmlEncode(title)}</h1>
    <p>{WebUtility.HtmlEncode(checking)}</p>
    <a class=""btn btn-secondary"" href=""/oidc/login?link={Uri.EscapeDataString(code)}&amp;returnUrl=/"">{WebUtility.HtmlEncode(ssoBtn)}</a>
  </div>
  <div id=""state-ready"" class=""hidden"">
    <h1>{WebUtility.HtmlEncode(title)}</h1>
    <p>{WebUtility.HtmlEncode(subtitle)}</p>
    <div class=""pill""><span>{WebUtility.HtmlEncode(codeLabel)}</span><strong>{safeCode}</strong></div>
    <div id=""acct-box"" class=""acct hidden""></div>
    <button id=""btn-approve"" type=""button"" class=""btn btn-primary"">{WebUtility.HtmlEncode(approveBtn)}</button>
    <a class=""btn btn-secondary"" href=""/oidc/login?link={Uri.EscapeDataString(code)}&amp;returnUrl=/"">{WebUtility.HtmlEncode(ssoBtn)}</a>
    <div id=""err-box"" class=""err""></div>
  </div>
  <div id=""state-done"" class=""hidden"">
    <h1 id=""done-title""></h1>
    <p id=""done-msg""></p>
  </div>
</div>
<script>
(function(){{
  var code = {codeJs};
  var loginUrl = {loginUrlJs};
  var doneTitle = {doneTitleJs};
  var doneMsg = {doneMsgJs};
  var errMsg = {errMsgJs};

  function readStoredUid(){{
    try {{
      var raw = localStorage.getItem('lampac_unic_id');
      if (!raw) return '';
      raw = raw.trim();
      if (raw.length >= 2 && raw[0] === '""' && raw[raw.length - 1] === '""')
        raw = JSON.parse(raw);
      return typeof raw === 'string' ? raw.trim() : '';
    }} catch (e) {{ return ''; }}
  }}

  var uid = readStoredUid();
  if (!uid) {{
    window.location.replace(loginUrl);
    return;
  }}

  fetch('/oidc/status?uid=' + encodeURIComponent(uid), {{ cache: 'no-store' }})
    .then(function(r){{ return r.json(); }})
    .then(function(data){{
      if (!data || !data.ok) {{
        window.location.replace(loginUrl);
        return;
      }}
      document.getElementById('state-loading').classList.add('hidden');
      document.getElementById('state-ready').classList.remove('hidden');
      if (data.label) {{
        var acct = document.getElementById('acct-box');
        acct.textContent = data.label;
        acct.classList.remove('hidden');
      }}
      var btn = document.getElementById('btn-approve');
      btn.addEventListener('click', function(){{
        btn.disabled = true;
        document.getElementById('err-box').textContent = '';
        fetch('/oidc/link/' + encodeURIComponent(code) + '/approve', {{
          method: 'POST',
          headers: {{ 'Content-Type': 'application/json' }},
          body: JSON.stringify({{ uid: uid }})
        }})
          .then(function(r){{ return r.json().then(function(j){{ return {{ status: r.status, body: j }}; }}); }})
          .then(function(res){{
            if (res.status >= 200 && res.status < 300 && res.body && res.body.ok) {{
              document.getElementById('state-ready').classList.add('hidden');
              document.getElementById('done-title').textContent = doneTitle;
              document.getElementById('done-msg').textContent = doneMsg;
              document.getElementById('state-done').classList.remove('hidden');
            }} else {{
              btn.disabled = false;
              document.getElementById('err-box').textContent = errMsg;
            }}
          }})
          .catch(function(){{
            btn.disabled = false;
            document.getElementById('err-box').textContent = errMsg;
          }});
      }});
    }})
    .catch(function(){{ window.location.replace(loginUrl); }});
}})();
</script>
</body>
</html>";

            return Content(html, "text/html; charset=utf-8");
        }

        ContentResult QrSuccessPage()
        {
            string preferred = Request.Headers.AcceptLanguage.ToString().Split(',')[0];
            (string lang, string title, string message) = preferred switch
            {
                var value when value.StartsWith("ru", StringComparison.OrdinalIgnoreCase)
                    => ("ru", "Вход выполнен", "Вернитесь к экрану телевизора. Авторизация продолжится автоматически."),
                var value when value.StartsWith("uk", StringComparison.OrdinalIgnoreCase)
                    => ("uk", "Вхід виконано", "Поверніться до телевізора. Вхід продовжиться автоматично."),
                var value when value.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                    => ("zh", "登录成功", "请返回电视屏幕。登录将自动继续。"),
                _ => ("en", "Signed in", "Return to your TV. Sign-in will continue automatically.")
            };

            string html = $"<!doctype html><html lang=\"{lang}\"><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>{title}</title><body style=\"background:#15191f;color:#fff;font:18px system-ui;display:grid;place-items:center;min-height:90vh;text-align:center\"><div><h1>{title}</h1><p>{message}</p></div></body></html>";
            return Content(html, "text/html; charset=utf-8");
        }

        ContentResult AdminDeniedPage()
        {
            string preferred = Request.Headers.AcceptLanguage.ToString().Split(',')[0];
            bool ru = preferred.StartsWith("ru", StringComparison.OrdinalIgnoreCase);
            string title = ru ? "Доступ запрещён" : "Access denied";
            string msg = ru
                ? "У вашей учётной записи OIDC нет прав администратора Lampac."
                : "Your OIDC account does not have Lampac administrator permissions.";
            string back = ru ? "На главную" : "Back to home";

            string html = $"<!doctype html><html lang=\"{(ru ? "ru" : "en")}\"><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>{title}</title><body style=\"background:#0c0e12;color:#e8ecf2;font:16px system-ui;display:grid;place-items:center;min-height:90vh;text-align:center\"><div><h1 style=\"margin:0 0 12px\">{title}</h1><p style=\"color:#9aa4b2;margin:0 0 20px\">{msg}</p><a href=\"/\" style=\"color:#6ea8fe\">{back}</a></div></body></html>";
            return new ContentResult
            {
                Content = html,
                ContentType = "text/html; charset=utf-8",
                StatusCode = 403
            };
        }

        static bool IsAdminEnabled(out string? error)
        {
            if (!IsEnabled(out error))
                return false;

            var admin = ModInit.conf?.admin;
            if (admin == null || !admin.enable)
            {
                error = "oidc admin: disabled";
                return false;
            }

            if (!AdminPolicyEvaluator.HasAnyRule(admin))
            {
                error = "oidc admin: no allowlist configured";
                return false;
            }

            return true;
        }

        static string AdminCookieName()
        {
            string? name = ModInit.conf?.admin?.cookieName?.Trim();
            return string.IsNullOrEmpty(name) ? "oidc_admin" : name;
        }

        static bool IsEnabled(out string? error)
        {
            error = null;
            OidcAuthConf conf = ModInit.conf;

            if (conf == null || !conf.enable)
            {
                error = "oidc: disabled";
                return false;
            }

            if (string.IsNullOrWhiteSpace(conf.authority) || string.IsNullOrWhiteSpace(conf.clientId))
            {
                error = "oidc: not configured (authority/clientId)";
                return false;
            }

            return true;
        }

        string RedirectBase()
        {
            string? publicUrl = ModInit.conf.publicUrl?.Trim();
            if (!string.IsNullOrEmpty(publicUrl))
                return publicUrl.TrimEnd('/');

            return $"{Request.Scheme}://{Request.Host}";
        }

        static string SafeReturnUrl(string? returnUrl, string fallback = "/")
        {
            if (string.IsNullOrWhiteSpace(returnUrl))
                return fallback;

            returnUrl = returnUrl.Trim();

            // browsers read "/\host" as "//host" and drop tabs and line breaks
            if (!returnUrl.StartsWith('/') || returnUrl.StartsWith("//") || returnUrl.Contains('\\') || returnUrl.Any(char.IsControl))
                return fallback;

            return returnUrl;
        }

        static string? FirstNonEmpty(params string?[] values)
            => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

        ContentResult JsonOk(object data)
        {
            return new ContentResult
            {
                Content = JsonConvert.SerializeObject(data, JsonSettings),
                ContentType = "application/json; charset=utf-8",
                StatusCode = 200
            };
        }

        ContentResult JsonError(int status, string error)
        {
            return new ContentResult
            {
                Content = JsonConvert.SerializeObject(new { error }, JsonSettings),
                ContentType = "application/json; charset=utf-8",
                StatusCode = status
            };
        }

        ContentResult TextError(int status, string? message)
        {
            return new ContentResult
            {
                Content = message,
                ContentType = "text/plain; charset=utf-8",
                StatusCode = status
            };
        }
    }
}
