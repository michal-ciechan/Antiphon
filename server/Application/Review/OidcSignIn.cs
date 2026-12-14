using System.Diagnostics.CodeAnalysis;
using Antiphon.Server.Application.Settings;
using Microsoft.AspNetCore.Http;

namespace Antiphon.Server.Application.Review;

/// <summary>The provider boundary for the review sign-in flow. The caller owns browser state protection and consumption.</summary>
public interface IOidcSignIn
{
    /// <param name="requestOrigin">The origin of the current request, established by the web host.</param>
    /// <param name="localReturnPath">A return path already checked by the review endpoint's local path validator.</param>
    /// <param name="ct">The request cancellation token.</param>
    Task<OidcAuthorizeResult> BuildAuthorizeAsync(string requestOrigin, string localReturnPath, CancellationToken ct);

    /// <summary>Complete an attempt recovered from protected browser state after the caller has claimed it for one use.</summary>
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
    // The header is deliberately ignored by this sign-in policy. The signed-out result carries no identity.
    public static OidcSignInDecision Decide(string? mode, string? authenticatedByoaLogin, string? authenticatedSessionLogin,
        string? headerLogin)
    {
        if (!string.IsNullOrWhiteSpace(authenticatedByoaLogin))
            return new("byoa key", authenticatedByoaLogin);
        if (!string.IsNullOrWhiteSpace(authenticatedSessionLogin) &&
            (string.Equals(mode?.Trim(), ReviewAuthModes.GitHub, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(mode?.Trim(), ReviewAuthModes.Oidc, StringComparison.OrdinalIgnoreCase)))
            return new("session", authenticatedSessionLogin);
        return new("unsigned", null);
    }
}

public sealed record OidcStateCookie(bool HttpOnly, SameSiteMode SameSite, bool Secure, string Path, TimeSpan MaxAge)
{
    public const string Purpose = "Antiphon.Review.SignIn.OidcState";

    public static OidcStateCookie Describe(bool requestIsHttps, string? publicBaseUrl) =>
        new(true, SameSiteMode.Lax,
            requestIsHttps || publicBaseUrl?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true,
            OidcRoutes.Prefix, TimeSpan.FromMinutes(10));
}

public sealed record OidcLogout(bool ClearSession, string? Redirect)
{
    public static OidcLogout Describe() => new(true, null);
}

public static class OidcRoutes
{
    public const string Prefix = "/api/review-auth";
    public const string CallbackPath = Prefix + "/callback";
    public static IReadOnlyList<string> OpenPaths { get; } =
        Array.AsReadOnly(new[] { Prefix, "/api/version", "/api/byoa/guides", "/api/byoa" });
}

public static class OidcConfigurationProblem
{
    /// <summary>CARD-2188 S3 (D-5): the provider rules startup can check without a request (no callback comparison).</summary>
    public static string? CheckStartup(ReviewAuthSettings auth, string? secret)
    {
        if (!TryProviderUri(auth.Authority, out var issuer) || issuer.Query.Length != 0)
            return "configuration";
        if (string.IsNullOrWhiteSpace(auth.ClientId) || string.IsNullOrWhiteSpace(secret) ||
            string.IsNullOrWhiteSpace(auth.LoginClaim) ||
            string.Equals(auth.LoginClaim, "email", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(auth.LoginClaim, auth.EmailClaim, StringComparison.Ordinal))
            return "configuration";
        if (auth.Scopes is null || auth.Scopes.Any(scope => string.IsNullOrEmpty(scope) ||
            scope.Equals("offline_access", StringComparison.OrdinalIgnoreCase) ||
            scope.Any(c => c is < '!' or > '~' or '"' or '\\')))
            return "scope-rejected";
        return null;
    }

    public static string? Check(ReviewAuthSettings auth, string? secret, string? publicBaseUrl,
        string requestOrigin, string? redirectUri)
    {
        if (CheckStartup(auth, secret) is { } problem)
            return problem;
        var expected = CallbackUri(publicBaseUrl, requestOrigin);
        return expected is not null && string.Equals(redirectUri, expected, StringComparison.Ordinal)
            ? null
            : "configuration";
    }

    public static string? CallbackUri(string? publicBaseUrl, string requestOrigin)
    {
        var origin = IsOrigin(publicBaseUrl) ? publicBaseUrl : IsOrigin(requestOrigin) ? requestOrigin : null;
        return origin is null ? null : WithoutTrailingSlash(origin) + OidcRoutes.CallbackPath;
    }

    internal static string WithoutTrailingSlash(string value) => value.EndsWith('/') ? value[..^1] : value;

    internal static bool TryProviderUri(string? value, [NotNullWhen(true)] out Uri? uri)
    {
        if (TryHttpUri(value, out uri) &&
            (uri.Scheme == Uri.UriSchemeHttps ||
             IsHttpLoopback(value!)))
            return true;

        uri = null;
        return false;
    }

    private static bool IsHttpLoopback(string value)
    {
        var host = RawAuthority(value).Split(':', 2)[0];
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1";
    }

    private static bool IsOrigin(string? value)
    {
        if (!TryHttpUri(value, out var uri) || uri.Query.Length != 0)
            return false;
        // Inspect the original path too. Uri normalizes dot segments before reporting AbsolutePath.
        var start = value!.IndexOf("://", StringComparison.Ordinal) + 3;
        var path = value.IndexOf('/', start);
        return path < 0 || path == value.Length - 1;
    }

    private static bool TryHttpUri(string? value, [NotNullWhen(true)] out Uri? uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out uri) && uri.IsWellFormedOriginalString() &&
            uri.Scheme is "http" or "https" && uri.Host.Length != 0 &&
            !value!.Contains('#') && !RawAuthority(value).Contains('@'))
            return true;

        uri = null;
        return false;
    }

    private static string RawAuthority(string value)
    {
        var start = value.IndexOf("://", StringComparison.Ordinal) + 3;
        var end = value.IndexOfAny(['/', '?', '#'], start);
        return end < 0 ? value[start..] : value[start..end];
    }
}
