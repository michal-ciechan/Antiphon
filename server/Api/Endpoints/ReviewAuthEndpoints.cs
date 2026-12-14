using System.Net;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// <c>GET /api/review-auth/status</c>. <paramref name="GatewayMode"/> is the resolved
/// <c>Byoa:Gateway:Mode</c> (<c>direct</c>, <c>sign-in</c> or <c>header-identity</c>). GitHub #223: the UI
/// treats a 401 that is not <c>sign_in_required</c> as an expired gateway session only when this is
/// <c>header-identity</c>.
/// </summary>
public sealed record ReviewAuthStatusDto(string Mode, bool SignedIn, string? Login, string? DisplayName, string GatewayMode);

/// <summary>
/// Sign-in with GitHub (<c>Review:Auth</c>, getting-started section 7.1). <c>login</c> sends the browser to
/// GitHub with a one-time state held in a short-lived protected cookie; <c>callback</c> checks the state,
/// trades the code for the user's login, asks <see cref="ReviewSignInService"/> whether they may sign in,
/// and sets the session cookie. <c>logout</c> clears it. These routes stay open while every other
/// <c>/api</c> route needs a session (<see cref="Middleware.ReviewSignInGateMiddleware"/>). CARD-2188 S3: with
/// <c>Review:Auth:Mode</c> Oidc the same four routes branch to a generic OpenID Connect provider: <c>login</c> keeps the
/// attempt in its own protected cookie, <c>callback</c> runs <see cref="OidcCallbackFlow"/> (claim, exchange, link, grant,
/// admit) and pages show only a reason code, and <c>logout</c> clears the session without a provider redirect.
/// </summary>
public static class ReviewAuthEndpoints
{
    public const string Prefix = "/api/review-auth";
    public const string CallbackPath = Prefix + "/callback";
    public const string StateCookie = "antiphon.review.signin";
    private const string StatePurpose = "Antiphon.Review.SignIn.State";
    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);

    /// <summary>CARD-2188 S3: the OIDC attempt cookie, attributes from <see cref="OidcStateCookie.Describe"/>.</summary>
    public const string OidcStateCookieName = "antiphon.review.oidc-state";

    // The reason codes an OIDC page may show (S1 client and S3 flow); any other code renders as "failed".
    private static readonly HashSet<string> OidcReasons = new(StringComparer.Ordinal)
    {
        "configuration", "scope-rejected", "cancelled", "state-mismatch", "pkce-mismatch", "idp-unreachable",
        "signature-invalid", "issuer-mismatch", "audience-mismatch", "lifetime", "nonce-mismatch", "claim-missing",
        "claim-bounds", "login-invalid", "discovery-bounds", "jwks-bounds", "redirect-refused", OidcEgressPolicy.Refused,
        OidcCallbackFlow.StateExpired, OidcCallbackFlow.NoLogin, OidcCallbackFlow.NoAccess, OidcCallbackFlow.AdmissionRefused,
        OidcCallbackFlow.Failed,
    };

    public static void MapReviewAuthEndpoints(this WebApplication app)
    {
        var auth = app.MapGroup(Prefix).WithTags("Review sign-in");

        auth.MapGet("/status", (HttpContext http, IOptions<ReviewSettings> settings, IOptions<ByoaSettings> byoa, ReviewViewer viewer) =>
        {
            var review = settings.Value;
            // CARD-2188 S3: sign-in is on in GitHub and OIDC mode alike.
            var gitHub = review.Auth.SignInRequired;
            var signedIn = gitHub && http.User.Identity is { IsAuthenticated: true, AuthenticationType: ReviewViewer.AuthScheme };
            // Same rule as GET /api/byoa/auth (GitHub #96 / #208): an explicit Byoa:Gateway:Mode wins, else
            // header-identity when the trusted viewer header is on this request.
            var headerName = string.IsNullOrWhiteSpace(review.ViewerHeaderName) ? ReviewViewer.HeaderName : review.ViewerHeaderName.Trim();
            var headerPresent = !string.IsNullOrWhiteSpace(http.Request.Headers[headerName].ToString());
            var gatewayMode = ByoaAuth.ResolveMode(byoa.Value.Gateway.Mode, gitHub, review.AllowViewerHeader && !gitHub, headerPresent);
            var mode = review.Auth.IsGitHub ? ReviewAuthModes.GitHub : review.Auth.IsOidc ? ReviewAuthModes.Oidc : ReviewAuthModes.None;
            return Results.Ok(new ReviewAuthStatusDto(mode, signedIn,
                !gitHub || signedIn ? viewer.Login : null, !gitHub || signedIn ? viewer.DisplayName : null, gatewayMode));
        });

        auth.MapGet("/login", async (string? returnUrl, HttpContext http, IOptions<ReviewSettings> settings, IGitHubSignIn gitHub,
            ReviewSignInProtection protection, ILoggerFactory loggers, CancellationToken ct) =>
        {
            if (settings.Value.Auth.IsOidc)
                return await OidcLoginAsync(returnUrl, http, settings.Value, loggers, ct);
            if (!settings.Value.Auth.IsGitHub)
                return Page(HttpStatusCode.NotFound, "Sign-in is off", "This Antiphon has no sign-in (Review:Auth:Mode is None).", null);
            var state = Base64Url(RandomNumberGenerator.GetBytes(32));
            var target = LocalReturnUrl(returnUrl);
            var sealedState = protection.Provider.CreateProtector(StatePurpose).ToTimeLimitedDataProtector()
                .Protect($"{state}\n{target}", StateLifetime);
            http.Response.Cookies.Append(StateCookie, sealedState, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = http.Request.IsHttps || IsHttps(settings.Value.PublicBaseUrl),
                Path = Prefix,
                MaxAge = StateLifetime,
            });
            return Results.Redirect(gitHub.AuthorizeUrl(state, CallbackUrl(http, settings.Value)).ToString());
        });

        auth.MapGet("/callback", async (string? code, string? state, string? error, HttpContext http, IOptions<ReviewSettings> settings,
            IGitHubSignIn gitHub, ReviewSignInService signIn, ReviewSignInProtection protection, ILoggerFactory loggers,
            CancellationToken ct) =>
        {
            var logger = loggers.CreateLogger(typeof(ReviewAuthEndpoints).FullName!);
            if (settings.Value.Auth.IsOidc)
                return await OidcCallbackAsync(code, state, error, http, settings.Value, logger, ct);
            if (!settings.Value.Auth.IsGitHub)
                return Page(HttpStatusCode.NotFound, "Sign-in is off", "This Antiphon has no sign-in (Review:Auth:Mode is None).", null);
            var sealedState = http.Request.Cookies[StateCookie];
            http.Response.Cookies.Delete(StateCookie, new CookieOptions { Path = Prefix });
            if (!string.IsNullOrWhiteSpace(error))
                return Page(HttpStatusCode.BadRequest, "Sign-in cancelled", $"GitHub did not sign you in ({error}).", "Try again");

            string? returnUrl = null;
            try
            {
                var opened = string.IsNullOrEmpty(sealedState)
                    ? null
                    : protection.Provider.CreateProtector(StatePurpose).ToTimeLimitedDataProtector().Unprotect(sealedState);
                var parts = opened?.Split('\n', 2);
                if (parts is [var expected, var target] && state is not null
                    && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(state)))
                    returnUrl = LocalReturnUrl(target);
            }
            catch (CryptographicException)
            {
            }

            if (returnUrl is null || string.IsNullOrWhiteSpace(code))
                return Page(HttpStatusCode.BadRequest, "Sign-in expired",
                    "This sign-in link has expired or was started in another browser.", "Start again");

            GitHubSignInUser user;
            try
            {
                var token = await gitHub.ExchangeCodeAsync(code, CallbackUrl(http, settings.Value), ct);
                user = await gitHub.GetUserAsync(token, ct);
            }
            catch (GitHubSignInException ex)
            {
                logger.LogWarning("Sign-in failed at GitHub: {Reason}", ex.Message);
                return Page(HttpStatusCode.BadGateway, "Sign-in failed", ex.Message, "Try again");
            }

            var decision = await signIn.DecideAsync(user, ct);
            if (!decision.Allowed)
            {
                http.Response.Headers.CacheControl = "no-store";
                return Page(HttpStatusCode.Forbidden, "No access", "This account does not have access to Antiphon.", null);
            }

            await http.SignInAsync(ReviewViewer.AuthScheme, ReviewSignInService.Principal(user, decision),
                new AuthenticationProperties { IsPersistent = true });
            logger.LogInformation("Signed in @{Login} ({Scope})", user.Login,
                decision.AllRepos ? "every repo" : $"{decision.RepositoryKeys.Count} repo(s)");
            return Results.Redirect(returnUrl);
        });

        auth.MapPost("/logout", async (HttpContext http, IOptions<ReviewSettings> settings) =>
        {
            await http.SignOutAsync(ReviewViewer.AuthScheme);
            // CARD-2188 S3 (D-11): no end-session redirect; the provider's own session is left as it is.
            if (settings.Value.Auth.IsOidc)
                return Page(HttpStatusCode.OK, "Signed out",
                    "You are signed out of Antiphon. Your identity provider session is unchanged.", "Sign in again");
            return Page(HttpStatusCode.OK, "Signed out",
                "You are signed out of Antiphon. While you are signed in to GitHub, signing in again takes one click.", "Sign in again");
        });
    }

    // CARD-2188 S3 (D-11). OIDC services are resolved here only, so None and GitHub never construct them.
    private static async Task<IResult> OidcLoginAsync(string? returnUrl, HttpContext http, ReviewSettings review,
        ILoggerFactory loggers, CancellationToken ct)
    {
        var services = http.RequestServices;
        var target = LocalReturnUrl(returnUrl);
        var begun = await OidcActivation.BeginAsync(services.GetRequiredService<IOidcSignIn>(),
            services.GetRequiredService<IOidcAddressResolver>(), review.Auth, review.Auth.ClientSecret, review.PublicBaseUrl,
            RequestOrigin(http), target, ct);
        if (begun.Location is null || begun.Attempt is null)
        {
            var reason = OidcReason(begun.Reason);
            loggers.CreateLogger(typeof(ReviewAuthEndpoints).FullName!).LogWarning("OIDC sign-in refused: {Reason}", reason);
            return Page(HttpStatusCode.BadGateway, "Sign-in unavailable", $"Antiphon could not start sign-in ({reason}).", "Try again");
        }

        var payload = services.GetRequiredService<IOidcAttemptProtector>().Protect(begun.Attempt);
        var cookie = OidcStateCookie.Describe(http.Request.IsHttps, review.PublicBaseUrl);
        http.Response.Cookies.Append(OidcStateCookieName, payload, new CookieOptions
        {
            HttpOnly = cookie.HttpOnly,
            SameSite = cookie.SameSite,
            Secure = cookie.Secure,
            Path = cookie.Path,
            MaxAge = cookie.MaxAge,
        });
        return Results.Redirect(begun.Location.AbsoluteUri);
    }

    private static async Task<IResult> OidcCallbackAsync(string? code, string? state, string? error, HttpContext http,
        ReviewSettings review, ILogger logger, CancellationToken ct)
    {
        var services = http.RequestServices;
        var payload = http.Request.Cookies[OidcStateCookieName];
        http.Response.Cookies.Delete(OidcStateCookieName, new CookieOptions { Path = OidcRoutes.Prefix });
        // The provider's error text, the code and any token never reach a page or the log: only the outcome's reason code.
        var outcome = await OidcCallbackFlow.CompleteAsync(review.Auth, services.GetRequiredService<IOidcSignIn>(),
            services.GetRequiredService<IOidcAttemptProtector>(), services.GetRequiredService<IOidcAttemptConsumption>(),
            payload, RequestOrigin(http), code, state, error, ct);
        if (outcome.Principal is not { } principal || outcome.Reason != OidcCallbackFlow.SignedIn)
        {
            var reason = OidcReason(outcome.Reason);
            logger.LogWarning("OIDC sign-in refused: {Reason}", reason);
            switch (reason)
            {
                case OidcCallbackFlow.StateExpired:
                    return Page(HttpStatusCode.BadRequest, "Sign-in expired",
                        $"This sign-in link has expired or was started in another browser ({reason}).", "Start again");
                case "cancelled":
                    return Page(HttpStatusCode.BadRequest, "Sign-in cancelled",
                        $"Your identity provider did not sign you in ({reason}).", "Try again");
                case OidcCallbackFlow.NoLogin or OidcCallbackFlow.NoAccess or OidcCallbackFlow.AdmissionRefused:
                    http.Response.Headers.CacheControl = "no-store";
                    return Page(HttpStatusCode.Forbidden, "No access",
                        $"This account does not have access to Antiphon ({reason}).", null);
                default:
                    return Page(HttpStatusCode.BadGateway, "Sign-in failed", $"Sign-in failed ({reason}).", "Try again");
            }
        }

        // One SignInAsync writes a fresh ticket; its cookie replaces any session this browser already had.
        await http.SignInAsync(ReviewViewer.AuthScheme, principal, new AuthenticationProperties { IsPersistent = true });
        logger.LogInformation("Signed in {Login} with OIDC", principal.Identity?.Name);
        return Results.Redirect(LocalReturnUrl(outcome.ReturnPath));
    }

    private static string RequestOrigin(HttpContext http) => $"{http.Request.Scheme}://{http.Request.Host}";

    private static string OidcReason(string? reason) =>
        reason is not null && OidcReasons.Contains(reason) ? reason : OidcCallbackFlow.Failed;

    /// <summary>The callback GitHub returns to: under <c>Review:PublicBaseUrl</c> when set (behind a proxy), else this request's origin.</summary>
    public static string CallbackUrl(HttpContext http, ReviewSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.PublicBaseUrl)
            ? settings.PublicBaseUrl.TrimEnd('/') + CallbackPath
            : $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}{CallbackPath}";

    /// <summary>A path on this site only (never <c>//host</c> or <c>/\host</c>); anything else is the home page.</summary>
    public static string LocalReturnUrl(string? returnUrl) =>
        !string.IsNullOrEmpty(returnUrl) && returnUrl[0] == '/' && (returnUrl.Length == 1 || (returnUrl[1] != '/' && returnUrl[1] != '\\'))
            && !returnUrl.Any(char.IsControl)
            ? returnUrl
            : "/";

    private static bool IsHttps(string? url) => url?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true;

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>A small HTML page for the browser-facing routes, with a link to start sign-in when <paramref name="action"/> is set.</summary>
    private static IResult Page(HttpStatusCode status, string title, string message, string? action)
    {
        var link = action is null ? "" : $"<p><a href=\"{Prefix}/login\">{WebUtility.HtmlEncode(action)}</a></p>";
        var html = $$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Antiphon: {{WebUtility.HtmlEncode(title)}}</title>
            <style>body{font-family:system-ui,sans-serif;max-width:36rem;margin:4rem auto;padding:0 1rem;line-height:1.5;color:#222;background:#fff}
            @media (prefers-color-scheme: dark){body{color:#ddd;background:#1a1b1e}a{color:#74c0fc} }</style></head>
            <body><h1>{{WebUtility.HtmlEncode(title)}}</h1><p>{{WebUtility.HtmlEncode(message)}}</p>{{link}}</body></html>
            """;
        return Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, (int)status);
    }
}
