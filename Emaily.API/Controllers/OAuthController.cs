using Emaily.BLL.DTOs;
using Emaily.BLL.DTOs.Service;
using Emaily.BLL.Helpers.Interfaces;
using Emaily.BLL.Interfaces;
using Emaily.DAL.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Emaily.Api.Controllers
{
    [Route("api/oauth")]
    [ApiController]
    [EnableRateLimiting("forOAuth")]
    public class OAuthController : ControllerBase
    {
        private static readonly TimeSpan LinkLifetime = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan BindingLifetime = TimeSpan.FromMinutes(5);

        private const string BindingCookiePrefix = "oauth_bind_";

        private readonly IOAuthLinkState _linkState;
        private readonly IServiceManager _serviceManager;
        private readonly IHttpClientFactory _httpClientFactory;

        private readonly string ClientOrigin;

        public OAuthController(
            IConfiguration configuration,
            IOAuthLinkState linkState,
            IServiceManager serviceManager,
            IHttpClientFactory httpClientFactory)
        {
            _linkState = linkState;
            _serviceManager = serviceManager;
            _httpClientFactory = httpClientFactory;

            ClientOrigin = configuration["ClientUrl"] ?? string.Empty;
        }

        [Authorize]
        [HttpPost("start")]
        public IActionResult Start([FromQuery] string provider, [FromQuery] string? serviceId, [FromBody] OAuthStartRequest request)
        {
            NoStore();

            if (provider != ServiceOauth.OauthProviders.Google &&
                provider != ServiceOauth.OauthProviders.Microsoft)
                return BadRequest("Invalid provider. Supported providers are Google and Microsoft.");

            if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
                return Unauthorized();

            var clientOrigin = ResolveClientOrigin();
            if (clientOrigin is null)
                return BadRequest("This origin is not allowed to start an OAuth flow.");

            var requestedName = request?.FromName;
            if (requestedName is not null &&
                (requestedName.Contains('\r') || requestedName.Contains('\n')))
                return BadRequest("The sender name cannot contain line breaks.");

            var fromName = string.IsNullOrWhiteSpace(requestedName) ? null : requestedName.Trim();

            var isRelink = !string.IsNullOrWhiteSpace(serviceId);

            // كل تدفق له كوكي ربط خاصة بيه: تدفق تاني ميفسدش الأول
            var flowId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            var bindingId = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

            var cookieOptions = BindingCookieOptions();
            cookieOptions.MaxAge = BindingLifetime;
            Response.Cookies.Append(BindingCookiePrefix + flowId, bindingId, cookieOptions);

            var intent = new OAuthIntent
            {
                UserId = userId,
                Provider = provider,
                ClientOrigin = clientOrigin,
                FromName = fromName,
                Intent = isRelink ? "Relink" : "Add",
                ServiceId = isRelink ? serviceId : null,
                NewServiceId = isRelink ? null : "s_" + Guid.NewGuid().ToString("N"),
                FlowId = flowId,
                BindingHash = Sha256Hex(bindingId)
            };

            var state = _linkState.Protect(intent, LinkLifetime);

            return Ok(new { state, expiresInSeconds = (int)LinkLifetime.TotalSeconds });
        }


        [HttpPost("launch")]
        [IgnoreAntiforgeryToken]
        public IActionResult Launch([FromForm] string? state)
        {
            NoStore();

            if (string.IsNullOrWhiteSpace(state))
                return BadRequest("This authorization link is invalid or expired. Start again from the app.");

            var intent = _linkState.Unprotect(state);
            if (intent is null)
                return BadRequest("This authorization link is invalid or expired. Start again from the app.");

            var requestOrigin = Request.Headers.Origin.ToString().TrimEnd('/');
            if (string.IsNullOrEmpty(requestOrigin) ||
                !string.Equals(requestOrigin, intent.ClientOrigin, StringComparison.OrdinalIgnoreCase))
                return BadRequest("This authorization request did not come from the expected application origin.");

            //  ربط المتصفح: الكوكي الخاصة بالتدفق ده لازم تكون موجودة ومطابقة
            var cookieName = BindingCookiePrefix + intent.FlowId;
            var cookieValue = Request.Cookies[cookieName];
            if (string.IsNullOrEmpty(cookieValue) || !HashMatches(cookieValue, intent.BindingHash))
                return BadRequest("This authorization must be started and completed in the same browser. Start again from the app.");

            if (intent.Provider != ServiceOauth.OauthProviders.Google &&
                intent.Provider != ServiceOauth.OauthProviders.Microsoft)
                return BadRequest("Invalid provider.");

            if (!string.Equals(intent.ClientOrigin, ClientOrigin, StringComparison.OrdinalIgnoreCase))
                return BadRequest("This origin is not allowed to start an OAuth flow.");

            if (_linkState.IsOAuthLinkStateRevoked(state))
                return BadRequest("This authorization link was already used. Start again from the app.");
            _linkState.RevokeOAuthLinkState(state, LinkLifetime);

            // الكوكي خلصت مهمتها
            Response.Cookies.Delete(cookieName, BindingCookieOptions());

            // من هنا الـ ExternalCookie هو اللي بيحمل التدفق للـ callback (نفس المتصفح، ومشفّر)
            var properties = new AuthenticationProperties
            {
                RedirectUri = Url.Action(nameof(Callback)),
                Items =
                {
                    { "LoginProvider", intent.Provider },
                    { "oauthUser", intent.UserId.ToString() },
                    { "oauthOrigin", intent.ClientOrigin },
                    { "oauthFromName", intent.FromName ?? string.Empty },
                    { "oauthServiceId", intent.ServiceId ?? string.Empty },
                    { "oauthNewServiceId", intent.NewServiceId ?? string.Empty }
                }
            };

            return Challenge(properties, intent.Provider);
        }


        [HttpGet("callback")]
        public async Task<IActionResult> Callback(CancellationToken ct)
        {
            var auth = await HttpContext.AuthenticateAsync("ExternalCookie");
            if (!auth.Succeeded)
                return RenderBridge(null, false, "OAuth authentication failed or was canceled by the user.");

            var userIdRaw = auth.Properties.Items.TryGetValue("oauthUser", out var u) ? u : null;
            var clientOrigin = auth.Properties.Items.TryGetValue("oauthOrigin", out var o) ? o : null;
            var provider = auth.Properties.Items.TryGetValue("LoginProvider", out var p) ? p : null;
            var serviceId = auth.Properties.Items.TryGetValue("oauthServiceId", out var sid) ? sid : null;
            var newServiceId = auth.Properties.Items.TryGetValue("oauthNewServiceId", out var nid) ? nid : null;

            var accessToken = auth.Properties.GetTokenValue("access_token") ?? string.Empty;
            var refreshToken = auth.Properties.GetTokenValue("refresh_token") ?? string.Empty;
            var tokenExpiry = auth.Properties.ExpiresUtc?.UtcDateTime;

            var requestedName = auth.Properties.Items.TryGetValue("oauthFromName", out var name) ? name : null;
            var displayName = auth.Principal?.FindFirstValue(ClaimTypes.Name);

            // الكوكي بتتشال بعد الاستخدام، فإعادة تحميل الـ callback مش هتكرر الحفظ
            await HttpContext.SignOutAsync("ExternalCookie");

            if (!Guid.TryParse(userIdRaw, out var userId) ||
                string.IsNullOrEmpty(clientOrigin) ||
                string.IsNullOrEmpty(provider) ||
                !string.Equals(clientOrigin, ClientOrigin, StringComparison.OrdinalIgnoreCase))
                return RenderBridge(null, false, "This authorization flow is not valid.");

            if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(refreshToken))
                return RenderBridge(clientOrigin, false, "The provider did not return a usable token set. Authorize the account again.");

            var mailbox = await ResolveMailboxAsync(provider, accessToken, auth.Principal, ct);
            if (mailbox is null)
                return RenderBridge(clientOrigin, false,
                    provider == ServiceOauth.OauthProviders.Microsoft
                        ? "Microsoft did not return a primary mailbox address for this account type. Use a work or school account, or contact support."
                        : "The provider did not return the connected mailbox address. Authorize the account again.");

            var result = await _serviceManager.SaveOAuthServiceAsync(userId, new OAuthServiceInput
            {
                Provider = provider,
                FromEmail = mailbox,
                FromName = !string.IsNullOrWhiteSpace(requestedName)? requestedName : (string.IsNullOrWhiteSpace(displayName) ? mailbox.Split('@')[0] : displayName),
                AccessToken = accessToken,
                RefreshToken = refreshToken,
                TokenExpiry = tokenExpiry,
                ServiceId = string.IsNullOrEmpty(serviceId) ? null : serviceId,
                NewServiceId = string.IsNullOrEmpty(newServiceId) ? null : newServiceId
            });

            return result.IsSuccess
                ? RenderBridge(clientOrigin, true, null)
                : RenderBridge(clientOrigin, false, result.ErrorMessage);
        }

        private string? ResolveClientOrigin()
        {
            var origin = Request.Headers.Origin.ToString().TrimEnd('/');

            if (string.IsNullOrEmpty(origin))
                return string.IsNullOrEmpty(ClientOrigin) ? null : ClientOrigin;

            return string.Equals(origin, ClientOrigin, StringComparison.OrdinalIgnoreCase) ? origin : null;
        }

        private static string Sha256Hex(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

        private static bool HashMatches(string cookieValue, string expectedHash) =>
            CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(Sha256Hex(cookieValue)),
                Encoding.UTF8.GetBytes(expectedHash));

        private CookieOptions BindingCookieOptions() => new()
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.None,
            Path = "/api/oauth",
            IsEssential = true
        };

        private void NoStore()
        {
            Response.Headers["Cache-Control"] = "no-store";
            Response.Headers["Referrer-Policy"] = "no-referrer";
        }


        private async Task<string?> ResolveMailboxAsync(
            string? provider, string accessToken, ClaimsPrincipal? principal, CancellationToken ct)
        {
            if (provider == ServiceOauth.OauthProviders.Google)
                return NormalizeEmail(principal?.FindFirstValue(ClaimTypes.Email));

            if (provider == ServiceOauth.OauthProviders.Microsoft)
            {
                // Graph /me محتاج User.Read (اتضاف في Program.cs).
                // بنطلب mail بس: هو العنوان الأساسي القابل للإرسال.
                var client = _httpClientFactory.CreateClient();
                using var request = new HttpRequestMessage(
                    HttpMethod.Get, "https://graph.microsoft.com/v1.0/me?$select=mail");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

                using var response = await client.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode) return null;

                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var mail = doc.RootElement.TryGetProperty("mail", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() : null;

                // قفل آمن: مفيش mail = مفيش هوية صندوق متحققة، ومش بنستخدم UPN بدالها
                return NormalizeEmail(mail);
            }

            return null;
        }

        private static string? NormalizeEmail(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || !value.Contains('@')) return null;
            return value.Trim().ToLowerInvariant();
        }

        private ContentResult RenderBridge(string? clientOrigin, bool success, string? message)
        {
            NoStore();

            var payload = JsonSerializer
                .Serialize<object>(success
                    ? new { type = "oauth_done" }
                    : new { type = "oauth_error", message = message ?? "The authorization failed." })
                .Replace("<", "\\u003c");

            var title = success ? "Authorization Successful" : "Authorization Failed";
            var text = success
                ? "Authorization successful. Closing window..."
                : "Authorization failed. You can close this window and try again.";

            var script = string.IsNullOrEmpty(clientOrigin)
                ? string.Empty
                : $@"
                <script>
                    var payload = {payload};
                    if (window.opener) {{
                        window.opener.postMessage(payload, {JsonSerializer.Serialize(clientOrigin)});
                        window.close();
                    }}
                </script>";

            var html = $@"
            <!DOCTYPE html>
            <html>
            <head>
                <title>{title}</title>
                <style>
                    body {{ font-family: sans-serif; display: flex; justify-content: center; align-items: center; height: 100vh; background-color: #0e1526; color: #fff; }}
                </style>
            </head>
            <body>
                <p>{text}</p>
                {script}
            </body>
            </html>";

            Response.Headers["Content-Security-Policy"] =
                "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; frame-ancestors 'none'";

            return Content(html, "text/html");
        }
    }
}
