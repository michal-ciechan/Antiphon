using System.Security.Claims;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// Who is looking at the review UI and acting on it (api.md <c>GET /api/review-me</c>). With sign-in on
/// (<c>Review:Auth:Mode</c> GitHub or Oidc), the signed-in login, reading runs by ID and deciding gates only on
/// <see cref="RepositoryKeys"/> (every repo for an OIDC session); the header is never an authenticator then. With it off: <c>Review:DefaultViewerLogin</c>, else the current user, overridden
/// by the <c>X-Review-Viewer</c> header only while <c>Review:AllowViewerHeader</c> is on (development).
/// </summary>
/// <param name="RepositoryKeys">The issuer-bound repositories the viewer may access. Null means every repository.</param>
public sealed record ReviewViewer(string Login, string? DisplayName, IReadOnlyList<string> Teams, IReadOnlySet<string>? RepositoryKeys = null)
{
    /// <summary>GitHub #97: the identity the viewer was known by before mapping (the header, default or current user).</summary>
    public string Identity { get; init; } = Login;

    /// <summary>GitHub #97: how <see cref="Login"/> was found: code-host sign-in, OIDC sign-in, override, resolver, rule or identity.</summary>
    public string LoginSource { get; init; } = "identity";

    /// <summary>True only when a signed-in session or BYOA key supplied this viewer's identity.</summary>
    internal bool IsAuthenticated { get; private init; }

    /// <summary>GitHub #376: the name a change is recorded under when sign-in proves who made it; else null.</summary>
    internal string? SignedInActor => IsAuthenticated ? Login + Via(ByoaKeyId) : null;

    public const string HeaderName = "X-Review-Viewer";

    /// <summary>The session cookie's authentication scheme.</summary>
    public const string AuthScheme = "ReviewSignIn";

    /// <summary>One claim per repo the viewer may decide on.</summary>
    public const string RepoClaim = "antiphon:review-repo-identity";

    public const string WritableRepoClaim = "antiphon:review-writable-repo-identity";

    public IReadOnlySet<string>? WritableRepositoryKeys { get; init; }

    public const string IssuerClaim = "antiphon:review-issuer";

    /// <summary>Present ("true") when the viewer may decide on every repo.</summary>
    public const string AllReposClaim = "antiphon:review-all-repos";

    public const string DisplayNameClaim = "antiphon:display-name";

    /// <summary>CARD-2188 S3: <see cref="LoginSource"/> for an OIDC session.</summary>
    public const string OidcSignInSource = "OIDC sign-in";

    /// <summary>
    /// The mapped login a trusted-proxy header names, or null when the header is off, sign-in (GitHub or OIDC) is on,
    /// the header is missing or blank, or mapping yields an empty login. <see cref="Resolve"/> uses this for the
    /// header branch and still maps that same raw header itself. A null mapper keeps the trimmed header.
    /// </summary>
    public static string? HeaderViewerLogin(ReviewSettings settings, string? header, ReviewIdentityMapper? mapper = null)
    {
        if (!settings.AllowViewerHeader || settings.Auth.SignInRequired || string.IsNullOrWhiteSpace(header))
            return null;

        var trimmed = header.Trim();
        var login = mapper is null ? trimmed : mapper.Map(trimmed).Login;
        return string.IsNullOrEmpty(login) ? null : login;
    }

    /// <summary>
    /// CARD-2225 S2: the request's one mapping of an admitted trusted-proxy header, or null when the header branch does not
    /// apply (the same conditions as <see cref="HeaderViewerLogin"/>).
    /// </summary>
    public static async Task<ReviewProxyIdentity?> MapHeaderAsync(ReviewSettings settings, string? header, ReviewIdentityMapper? mapper,
        CancellationToken ct)
    {
        if (!settings.AllowViewerHeader || settings.Auth.SignInRequired || string.IsNullOrWhiteSpace(header))
            return null;
        var trimmed = header.Trim();
        return new ReviewProxyIdentity(trimmed,
            mapper is null ? new ReviewMappedLogin(trimmed, "identity") : await mapper.MapAsync(trimmed, null, ct));
    }

    public static ReviewViewer Resolve(ReviewSettings settings, string? header, string fallbackLogin, ClaimsPrincipal? user = null,
        ReviewIdentityMapper? mapper = null, string? displayNameHeader = null, string? emailHeader = null,
        ReviewProxyIdentity? proxy = null)
    {
        // GitHub #113: a BYOA key acts as the viewer who made it, with that viewer's repositories at the time. It wins
        // over the proxy header and the default viewer, in every sign-in mode.
        if (user?.Identity is { IsAuthenticated: true, AuthenticationType: ByoaAuth.Scheme } byoa && !string.IsNullOrWhiteSpace(byoa.Name))
        {
            return FromPrincipal(settings, user, byoa.Name!) with
            {
                Identity = user.FindFirst(ByoaAuth.IdentityClaim)?.Value ?? byoa.Name!,
                LoginSource = ByoaAuth.LoginSource,
                ByoaKeyId = Guid.TryParse(user.FindFirst(ByoaAuth.KeyIdClaim)?.Value, out var keyId) ? keyId : null,
            };
        }

        // CARD-2188 S3: an OIDC session is the same cookie scheme; ReviewSessionValidation has already matched its issuer.
        if (settings.Auth.SignInRequired && user?.Identity is { IsAuthenticated: true, AuthenticationType: AuthScheme } identity
            && !string.IsNullOrWhiteSpace(identity.Name))
            return FromPrincipal(settings, user, identity.Name!) with
            {
                LoginSource = settings.Auth.IsOidc ? OidcSignInSource : "code-host sign-in",
            };

        // CARD-2225 S2: the request's one mapping of this same admitted header, when the middleware made it; else the
        // helper decides the header branch and Resolve maps the raw header itself.
        var trimmedHeader = string.IsNullOrWhiteSpace(header) ? null : header.Trim();
        var requestMapping = settings.AllowViewerHeader && !settings.Auth.SignInRequired && trimmedHeader is not null
            && proxy is not null && string.Equals(proxy.Identity, trimmedHeader, StringComparison.Ordinal)
            ? proxy.Mapped
            : null;
        var headerLogin = requestMapping is not null
            ? (string.IsNullOrEmpty(requestMapping.Login) ? null : requestMapping.Login)
            : HeaderViewerLogin(settings, header, mapper);
        var name = headerLogin is not null
            ? trimmedHeader!
            : !string.IsNullOrWhiteSpace(settings.DefaultViewerLogin) ? settings.DefaultViewerLogin.Trim() : fallbackLogin;
        // GitHub #97: an identity-provider name becomes the code-host login that runs, owners and gates use.
        var mapped = headerLogin is not null && requestMapping is not null
            ? requestMapping
            : mapper?.Map(name) ?? new ReviewMappedLogin(name, "identity");
        var login = mapped.Login;
        if (!settings.Viewers.TryGetValue(login, out var configured))
            settings.Viewers.TryGetValue(name, out configured);
        // GitHub #96: a trusted proxy's display-name and e-mail headers count only for a header-named viewer.
        var fromHeader = headerLogin is not null;
        var displayName = configured?.DisplayName ?? (fromHeader && !string.IsNullOrWhiteSpace(displayNameHeader) ? displayNameHeader.Trim() : null);
        return new ReviewViewer(login, displayName, configured?.Teams ?? [])
        {
            Identity = name,
            LoginSource = mapped.Source,
            Email = fromHeader && !string.IsNullOrWhiteSpace(emailHeader) ? emailHeader.Trim() : null,
        };
    }

    /// <summary>GitHub #96: the e-mail address a trusted proxy sent for the viewer, if any.</summary>
    public string? Email { get; init; }

    /// <summary>
    /// GitHub #133: the BYOA key the viewer is acting through, or null for a person acting directly. What the viewer does
    /// with it is stored and shown "via BYOA" (finding responses, gate decisions and the code-host text they produce).
    /// </summary>
    public Guid? ByoaKeyId { get; init; }

    /// <summary>The suffix that marks an action taken through a BYOA key: <c>" via BYOA"</c>, or empty.</summary>
    public const string ViaByoaSuffix = " via BYOA";

    public static string Via(Guid? byoaKeyId) => byoaKeyId is null ? "" : ViaByoaSuffix;

    private static ReviewViewer FromPrincipal(ReviewSettings settings, ClaimsPrincipal user, string login)
    {
        settings.Viewers.TryGetValue(login, out var known);
        var displayName = known?.DisplayName ?? user.FindFirst(DisplayNameClaim)?.Value;
        IReadOnlySet<string>? repos = user.HasClaim(AllReposClaim, "true")
            ? null
            : user.FindAll(RepoClaim).Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
        return new ReviewViewer(login, string.IsNullOrWhiteSpace(displayName) ? null : displayName, known?.Teams ?? [], repos)
        {
            IsAuthenticated = true,
            WritableRepositoryKeys = user.FindAll(WritableRepoClaim).Select(c => c.Value).ToHashSet(StringComparer.Ordinal),
        };
    }

    public ReviewViewerDto ToDto() => new(Login, DisplayName, Teams) { Identity = Identity, LoginSource = LoginSource, Email = Email };
}

/// <summary>
/// CARD-2225 S2: a trusted proxy's admitted identity and the login it mapped to, computed once per request by the
/// pre-authentication middleware and reused by the scoped viewer, so the audit actor and the viewer never disagree.
/// </summary>
public sealed record ReviewProxyIdentity(string Identity, ReviewMappedLogin Mapped)
{
    /// <summary>The <c>HttpContext.Items</c> key the middleware stores this under.</summary>
    public const string ItemKey = "Antiphon.ReviewProxyIdentity";
}
