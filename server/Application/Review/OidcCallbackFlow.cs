using System.Security.Claims;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// The result of one OIDC callback (CARD-2188 S3, D-3). <see cref="Principal"/> is non-null only when <see cref="Reason"/>
/// is <see cref="OidcCallbackFlow.SignedIn"/>. <see cref="ReturnPath"/> is the attempt's path, or null when the attempt
/// could not be claimed; the endpoint checks it again before redirecting.
/// </summary>
public sealed record OidcCallbackOutcome(ClaimsPrincipal? Principal, string? ReturnPath, string Reason)
{
    public override string ToString() => nameof(OidcCallbackOutcome);
}

/// <summary>
/// The OIDC callback order (CARD-2188 S3, D-3), in one place so the endpoint only handles cookies and pages:
/// <list type="number">
/// <item><see cref="OidcActivation.ClaimAttempt"/>: unprotect, then consume. Nothing is exchanged for a payload that does
/// not open or a state already consumed (<c>state-expired</c>).</item>
/// <item><see cref="IOidcSignIn.CompleteAsync"/>: a failed result keeps its S1 reason.</item>
/// <item><see cref="OidcAccountLink.LoginFor"/>: no linked login is <c>no-login</c>. E-mail is never read.</item>
/// <item><see cref="OidcSignInGrant.Decide"/>: a refused grant is <c>no-access</c>.</item>
/// <item><see cref="OidcSessionAdmission.TryCreate"/> plus the all-repos claim: a Keep result or a foreign issuer is
/// <c>admission-refused</c>.</item>
/// </list>
/// A consumed attempt stays consumed whatever happens after step 1.
/// </summary>
public static class OidcCallbackFlow
{
    public const string SignedIn = "signed-in";
    public const string StateExpired = "state-expired";
    public const string NoLogin = "no-login";
    public const string NoAccess = "no-access";
    public const string AdmissionRefused = "admission-refused";
    public const string Failed = "failed";

    public static async Task<OidcCallbackOutcome> CompleteAsync(ReviewAuthSettings auth, IOidcSignIn client,
        IOidcAttemptProtector protector, IOidcAttemptConsumption consumption, string? statePayload, string requestOrigin,
        string? code, string? state, string? error, CancellationToken ct)
    {
        var attempt = OidcActivation.ClaimAttempt(protector, consumption, statePayload);
        if (attempt is null)
            return new(null, null, StateExpired);

        var result = await client.CompleteAsync(attempt, requestOrigin, code, state, error, ct);
        if (!result.Succeeded)
            return new(null, attempt.ReturnPath,
                string.IsNullOrWhiteSpace(result.Reason) || result.Reason == SignedIn ? Failed : result.Reason);

        var login = OidcAccountLink.LoginFor(auth, result);
        if (login is null)
            return new(null, attempt.ReturnPath, NoLogin);

        var grant = OidcSignInGrant.Decide(auth, login);
        if (!grant.Allowed)
            return new(null, attempt.ReturnPath, NoAccess);

        var principal = OidcSessionAdmission.TryCreate(auth.Authority, result, login);
        if (principal?.Identity is not ClaimsIdentity identity)
            return new(null, attempt.ReturnPath, AdmissionRefused);
        if (grant.AllRepos)
            identity.AddClaim(new Claim(ReviewViewer.AllReposClaim, "true"));
        return new(principal, attempt.ReturnPath, SignedIn);
    }
}

/// <summary>
/// Who may sign in with OIDC (CARD-2188 S3, D-6). A linked login signs in on every repo when it is in
/// <c>Review:Auth:AllowedLogins</c> or <c>RequiredRepoPermission</c> is <c>none</c>; OIDC sign-in reads no repo access, so
/// any other login is refused. Per-decision checks still apply (<c>HeaderViewerRequiredRepoPermission</c>).
/// </summary>
public static class OidcSignInGrant
{
    public static ReviewSignInDecision Decide(ReviewAuthSettings auth, string? login) =>
        !string.IsNullOrWhiteSpace(login) && (auth.IsAllowedLogin(login) || !auth.ChecksRepoAccess)
            ? new(true, true, [])
            : new(false, false, []);
}

/// <summary>
/// Whether a session ticket matches the sign-in mode (CARD-2188 S3, D-7); the body of the cookie handler's
/// <c>OnValidatePrincipal</c>. GitHub mode: the GitHub API issuer. OIDC mode: the configured authority (one trailing slash
/// aside) and a non-empty subject. None mode: every ticket, as before; no viewer reads a session then.
/// </summary>
public static class ReviewSessionValidation
{
    public static bool Accepts(ReviewAuthSettings auth, ClaimsPrincipal? principal)
    {
        if (auth.IsGitHub)
            return principal?.HasClaim(ReviewViewer.IssuerClaim, auth.Issuer().AbsoluteUri) == true;
        if (auth.IsOidc)
            return principal is not null &&
                OidcAccountLink.SameIssuer(auth.Authority, principal.FindFirst(ReviewViewer.IssuerClaim)?.Value) &&
                !string.IsNullOrWhiteSpace(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value);
        return true;
    }
}

/// <summary>
/// The startup check for <c>Review:Auth</c> (CARD-2188 S3, D-5): <see cref="ReviewAuthSettings.Problem"/>, then in OIDC
/// mode the provider rules of <see cref="OidcConfigurationProblem.CheckStartup"/>.
/// </summary>
public static class ReviewAuthStartup
{
    public static string? Problem(ReviewAuthSettings auth) =>
        auth.Problem() ??
        (auth.IsOidc && OidcConfigurationProblem.CheckStartup(auth, auth.ClientSecret) is { } code
            ? $"Review:Auth is Oidc but its provider settings are refused ({code}): Authority must be https (http only on localhost or 127.0.0.1), Scopes must not include offline_access, and LoginClaim must not be the e-mail claim."
            : null);
}
