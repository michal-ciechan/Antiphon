using System.Security.Claims;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>The result of one OIDC callback (CARD-2188 S3, D-3). A principal only when <see cref="Reason"/> is <c>signed-in</c>.</summary>
public sealed record OidcCallbackOutcome(ClaimsPrincipal? Principal, string? ReturnPath, string Reason)
{
    public override string ToString() => nameof(OidcCallbackOutcome);
}

/// <summary>The OIDC callback order (CARD-2188 S3, D-3): claim the attempt, exchange, link, grant, admit.</summary>
public static class OidcCallbackFlow
{
    public static Task<OidcCallbackOutcome> CompleteAsync(ReviewAuthSettings auth, IOidcSignIn client,
        IOidcAttemptProtector protector, IOidcAttemptConsumption consumption, string? statePayload, string requestOrigin,
        string? code, string? state, string? error, CancellationToken ct) =>
        Task.FromResult(new OidcCallbackOutcome(null, null, "not-implemented"));
}

/// <summary>Who may sign in with OIDC (CARD-2188 S3, D-6).</summary>
public static class OidcSignInGrant
{
    public static ReviewSignInDecision Decide(ReviewAuthSettings auth, string? login) => new(true, true, []);
}

/// <summary>Whether a session ticket matches the sign-in mode (CARD-2188 S3, D-7); the body of the cookie validator.</summary>
public static class ReviewSessionValidation
{
    public static bool Accepts(ReviewAuthSettings auth, ClaimsPrincipal? principal) =>
        !auth.IsGitHub || principal?.HasClaim(ReviewViewer.IssuerClaim, auth.Issuer().AbsoluteUri) == true;
}

/// <summary>The startup check for <c>Review:Auth</c> (CARD-2188 S3, D-5): the Core problem, then the OIDC provider rules.</summary>
public static class ReviewAuthStartup
{
    public static string? Problem(ReviewAuthSettings auth) => auth.Problem();
}
