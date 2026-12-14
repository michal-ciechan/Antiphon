using System.Security.Claims;
using System.Text.Encodings.Web;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Byoa;

/// <summary>
/// GitHub #113: authenticates a request that carries <c>X-Antiphon-Api-Key</c>, or (GitHub #133) the same key as
/// <c>Authorization: Bearer byoa_...</c> (<see cref="ByoaRequest.ReadKey"/>). A valid key becomes a principal of
/// authentication type <see cref="ByoaAuth.Scheme"/> named for the key's owner, with the owner's repository claims as
/// they were when the key was made (the same claims a review sign-in session carries) and one claim per scope.
/// <see cref="Middleware.ByoaKeyMiddleware"/> calls it only when the header is present and refuses the request on any
/// failure, so a bad key never falls back to the anonymous or default viewer.
/// </summary>
public sealed class ByoaKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ByoaKeyService keys,
    IOptionsMonitor<ReviewSettings> review)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var presented = ByoaRequest.ReadKey(Request);
        if (!presented.Present)
            return AuthenticateResult.NoResult();
        if (presented.Error is { } error)
            return Fail(ByoaKeyService.FailureInvalid, error);

        var settings = review.CurrentValue;
        // CARD-2188 S3 (D-8): in OIDC mode the authority, so a key made under no sign-in or GitHub sign-in is refused.
        var issuer = settings.Auth.SessionIssuer();
        var result = await keys.AuthenticateAsync(presented.Key, issuer, Context.RequestAborted);
        if (!result.Succeeded)
            return Fail(result.FailureCode!, result.FailureMessage!);

        var key = result.Key!;
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, key.OwnerLogin),
            new(ByoaAuth.KeyIdClaim, key.Id.ToString("D")),
            new(ByoaAuth.KeyNameClaim, key.Name),
            new(ByoaAuth.IdentityClaim, key.OwnerIdentity),
        };
        claims.AddRange(key.Scopes.Select(s => new Claim(ByoaAuth.ScopeClaim, s)));
        if (!string.IsNullOrWhiteSpace(key.OwnerDisplayName))
            claims.Add(new Claim(ReviewViewer.DisplayNameClaim, key.OwnerDisplayName));
        if (key.OwnerIssuer is not null)
            claims.Add(new Claim(ReviewViewer.IssuerClaim, key.OwnerIssuer));
        if (key.RepositoryKeys is null)
            claims.Add(new Claim(ReviewViewer.AllReposClaim, "true"));
        else
            claims.AddRange(key.RepositoryKeys.Select(r => new Claim(ReviewViewer.RepoClaim, r)));

        Context.Items[ByoaRequest.KeyItem] = key;
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, ByoaAuth.Scheme, ClaimTypes.Name, ClaimTypes.Role));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, ByoaAuth.Scheme));
    }

    private AuthenticateResult Fail(string code, string message)
    {
        Context.Items[ByoaRequest.FailureCodeItem] = code;
        return AuthenticateResult.Fail(message);
    }
}
