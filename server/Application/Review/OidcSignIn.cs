using Antiphon.Server.Application.Settings;
using Microsoft.AspNetCore.Http;

namespace Antiphon.Server.Application.Review;

public interface IOidcSignIn
{
    Task<OidcAuthorizeResult> BuildAuthorizeAsync(string requestOrigin, string localReturnPath, CancellationToken ct);
    Task<OidcSignInResult> CompleteAsync(OidcSignInAttempt attempt, string requestOrigin,
        string? code, string? state, string? error, CancellationToken ct);
}

public sealed record OidcSignInAttempt(
    string State, string Nonce, string CodeVerifier, string CodeChallenge, string RedirectUri, string ReturnPath)
{
    public override string ToString() => nameof(OidcSignInAttempt);
}

public sealed record OidcAuthorizeResult(Uri? Location, OidcSignInAttempt? Attempt, string? Reason)
{
    public override string ToString() => nameof(OidcAuthorizeResult);
}

public enum OidcSessionAction { Keep, Replace }

public sealed record OidcSignInResult(bool Succeeded, string? Reason, string? Login = null,
    string? LoginSource = null, string? Subject = null, string? DisplayName = null, string? Email = null,
    string? Issuer = null, OidcSessionAction SessionAction = OidcSessionAction.Keep);

public sealed record OidcSignInDecision(string Source, string? Login);

public static class OidcSignInPrecedence
{
    public static OidcSignInDecision Decide(string? mode, string? authenticatedByoaLogin, string? authenticatedSessionLogin,
        string? headerLogin) => new("header", headerLogin);
}

public sealed record OidcStateCookie(bool HttpOnly, SameSiteMode SameSite, bool Secure, string Path, TimeSpan MaxAge)
{
    public const string Purpose = "Antiphon.Review.SignIn.OidcState";

    public static OidcStateCookie Describe(bool requestIsHttps, string? publicBaseUrl) =>
        new(false, SameSiteMode.None, false, OidcRoutes.Prefix, TimeSpan.FromMinutes(10));
}

public sealed record OidcLogout(bool ClearSession, string? Redirect)
{
    public static OidcLogout Describe() => new(false, "https://idp.example/session-end");
}

public static class OidcRoutes
{
    public const string Prefix = "/api/review-auth";
    public const string CallbackPath = Prefix + "/callback";
    public static IReadOnlyList<string> OpenPaths { get; } = [];
}

public static class OidcConfigurationProblem
{
    public static string? Check(ReviewAuthSettings auth, string? secret, string? publicBaseUrl,
        string requestOrigin, string? redirectUri) => null;
}
