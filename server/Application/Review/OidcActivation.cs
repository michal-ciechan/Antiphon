using System.Net;
using System.Security.Claims;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>Resolves the addresses an OIDC provider host name answers with. DNS is infrastructure; this is the seam.</summary>
public interface IOidcAddressResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
}

/// <summary>A purpose-scoped, ten-minute envelope for one OIDC sign-in attempt (CARD-2188 S2, D-4).</summary>
public interface IOidcAttemptProtector
{
    string Protect(OidcSignInAttempt attempt);
    OidcSignInAttempt? Unprotect(string? payload);
}

/// <summary>Restart-stable single use of an attempt's state (CARD-2188 S2, D-3). False means the attempt must stop.</summary>
public interface IOidcAttemptConsumption
{
    bool TryConsume(OidcSignInAttempt attempt);
}

/// <summary>The S2 boundaries a later OIDC callback composes. S2 has no production caller; S3 wires it.</summary>
public static class OidcActivation
{
    // CARD-2188 S2 red stub.
    public static async Task<OidcAuthorizeResult> BeginAsync(IOidcSignIn client, IOidcAddressResolver resolver,
        ReviewAuthSettings auth, string? secret, string? publicBaseUrl, string requestOrigin, string localReturnPath,
        CancellationToken ct)
    {
        await resolver.ResolveAsync(auth.Authority ?? "", ct);
        return new OidcAuthorizeResult(new Uri("https://idp.example/authorize"), null, null);
    }

    // CARD-2188 S2 red stub.
    public static OidcSignInAttempt? ClaimAttempt(IOidcAttemptProtector protector, IOidcAttemptConsumption consumption,
        string? payload)
    {
        var attempt = protector.Unprotect(payload);
        return attempt is not null && consumption.TryConsume(attempt) ? attempt : null;
    }
}

/// <summary>Which DNS answers an OIDC request may dial (CARD-2188 S2, D-7).</summary>
public static class OidcEgressPolicy
{
    public const string Refused = "egress-refused";

    // CARD-2188 S2 red stub: permissive for every answer except loopback behind a non-loopback name.
    public static bool Allow(string? host, IReadOnlyCollection<IPAddress>? answers) =>
        answers is null || answers.All(a => !IPAddress.IsLoopback(a) || host is "127.0.0.1" or "localhost");
}

/// <summary>Issuer-and-subject account linking (CARD-2188 S2, D-5 and D-6).</summary>
public static class OidcAccountLink
{
    // CARD-2188 S2 red stub.
    public static string? LoginFor(ReviewAuthSettings auth, OidcSignInResult result) =>
        string.IsNullOrEmpty(result.Login) ? result.Email : result.Login;
}

/// <summary>The session principal for a completed OIDC sign-in (CARD-2188 S2, D-9).</summary>
public static class OidcSessionAdmission
{
    // CARD-2188 S2 red stub.
    public static ClaimsPrincipal? TryCreate(string? configuredAuthority, OidcSignInResult result, string? linkedLogin) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "signed-in")], ReviewViewer.AuthScheme));
}
