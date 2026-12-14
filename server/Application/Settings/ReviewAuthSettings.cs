using System.Text.Json.Serialization;

namespace Antiphon.Server.Application.Settings;

/// <summary>How people sign in to the review UI and API (<c>Review:Auth</c>).</summary>
public static class ReviewAuthModes
{
    /// <summary>No sign-in: every request acts as <c>Review:DefaultViewerLogin</c>.</summary>
    public const string None = "None";

    /// <summary>Sign in with GitHub; every <c>/api</c> and <c>/hubs</c> request needs a session.</summary>
    public const string GitHub = "GitHub";

    /// <summary>
    /// CARD-2188 S3: sign in with a generic OpenID Connect provider (<c>Review:Auth:Authority</c>); every <c>/api</c> and
    /// <c>/hubs</c> request needs a session, and startup refuses a setup that cannot fail closed.
    /// </summary>
    public const string Oidc = "Oidc";

    /// <summary>Blank, <c>None</c>, <c>GitHub</c> or <c>Oidc</c>, case-insensitive and trimmed.</summary>
    public static bool IsKnown(string? mode)
    {
        var value = mode?.Trim();
        return string.IsNullOrEmpty(value) || value.Equals(None, StringComparison.OrdinalIgnoreCase) ||
            value.Equals(GitHub, StringComparison.OrdinalIgnoreCase) || value.Equals(Oidc, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Sign-in with GitHub (<c>Review:Auth</c>). Off by default. With <see cref="Mode"/> <c>GitHub</c>, a
/// person signs in through a GitHub App's (or an OAuth App's) user authorization, and may sign in when
/// their login is in <see cref="AllowedLogins"/> or when they have at least
/// <see cref="RequiredRepoPermission"/> on one of the repos this instance reviews. They decide gates
/// only on those repos (an allowed login, on every repo). Repo access is read once, at sign-in. CARD-2188 S3: with
/// <see cref="Mode"/> <c>Oidc</c>, a person signs in with a generic OpenID Connect provider (<see cref="Authority"/>), as the
/// login an <see cref="OidcBindings"/> entry links to their issuer and subject, on every repo, when that login is in
/// <see cref="AllowedLogins"/> or <see cref="RequiredRepoPermission"/> is <c>none</c>.
/// </summary>
public sealed class ReviewAuthSettings
{
    public const string DefaultClientSecretConfigKey = "Review:Secrets:GitHubOAuthClientSecret";

    /// <summary><c>None</c> (default), <c>GitHub</c> or <c>Oidc</c>. Any other value stops the server at startup.</summary>
    public string Mode { get; set; } = ReviewAuthModes.None;

    /// <summary>The GitHub App's Client ID (<c>Iv23…</c>), or an OAuth App's client id.</summary>
    public string? ClientId { get; set; }

    /// <summary>The configuration key that holds the client secret; the value itself never sits in this section.</summary>
    public string ClientSecretConfigKey { get; set; } = DefaultClientSecretConfigKey;

    /// <summary>
    /// Resolved at startup by <see cref="ResolveClientSecret"/>: from <see cref="OidcClientSecretConfigKey"/> in OIDC mode,
    /// else from <see cref="ClientSecretConfigKey"/>. Never logged or serialised.
    /// </summary>
    [JsonIgnore]
    public string? ClientSecret { get; set; }

    public string? Authority { get; set; }
    public List<string> Scopes { get; set; } = ["openid", "profile"];
    public string LoginClaim { get; set; } = "preferred_username";
    public string? EmailClaim { get; set; } = "email";
    public string? DisplayNameClaim { get; set; } = "name";
    public string OidcClientSecretConfigKey { get; set; } = "Review:Secrets:OidcClientSecret";

    /// <summary>
    /// CARD-2188 S2: when true, an OIDC subject with no <see cref="OidcBindings"/> entry signs in as its mapped
    /// <see cref="LoginClaim"/>. Default false: an unbound subject gets no login, whatever <see cref="RequiredRepoPermission"/> says.
    /// </summary>
    public bool TrustLoginClaim { get; set; }

    /// <summary>CARD-2188 S2: issuer and subject pairs bound to a review login. Email never selects a binding.</summary>
    public List<OidcBinding> OidcBindings { get; set; } = [];

    /// <summary>GitHub's web root, where the browser signs in. For Enterprise Server, <c>https://&lt;host&gt;</c>.</summary>
    public string WebBaseUrl { get; set; } = "https://github.com";

    /// <summary>GitHub's API root for <c>GET /user</c>. Absent: <c>https://api.github.com</c>, or <c>{WebBaseUrl}/api/v3</c> for Enterprise Server.</summary>
    public string? ApiBaseUrl { get; set; }

    /// <summary>Logins that may sign in and decide gates on every repo, whatever their repo access.</summary>
    public List<string> AllowedLogins { get; set; } = [];

    /// <summary>
    /// The least access to a reviewed repo that lets a person sign in and decide its gates: <c>read</c>,
    /// <c>write</c> (default) or <c>admin</c>; <c>none</c> lets anyone with a GitHub account sign in and decide anywhere.
    /// </summary>
    public string RequiredRepoPermission { get; set; } = "write";

    /// <summary>
    /// A folder for the keys that protect the sign-in cookies, kept across restarts. Absent: the server's own
    /// data-protection key ring (<c>DataProtection:KeyRingPath</c>), which in a Linux container makes no keys without a
    /// certificate (<c>DataProtection:KeyProtection</c>). docker-compose.review.yml sets <c>/state/review-signin-keys</c>.
    /// </summary>
    public string? KeyRingPath { get; set; }

    /// <summary>How long a session lasts without use (sliding), in hours. Default 168 (a week).</summary>
    public int SessionHours { get; set; } = 168;

    [JsonIgnore]
    public bool IsGitHub => ReviewAuthModes.GitHub.Equals(Mode?.Trim(), StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsOidc => ReviewAuthModes.Oidc.Equals(Mode?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>CARD-2188 S3 (D-2): a session is required and the viewer header is not an authenticator.</summary>
    [JsonIgnore]
    public bool SignInRequired => IsGitHub || IsOidc;

    /// <summary>CARD-2188 S3 (D-8): the issuer a session or BYOA key must carry in this mode, or null when none applies.</summary>
    public string? SessionIssuer() =>
        IsGitHub ? Issuer().AbsoluteUri
        : IsOidc && !string.IsNullOrWhiteSpace(Authority) ? (Authority.EndsWith('/') ? Authority[..^1] : Authority)
        : null;

    /// <summary>
    /// CARD-2188 S3 (D-4): fills <see cref="ClientSecret"/> from configuration when it is empty: in OIDC mode from
    /// <see cref="OidcClientSecretConfigKey"/> only, otherwise from <see cref="ClientSecretConfigKey"/> only. It never falls
    /// back from one key to the other, so the GitHub secret is never sent to an OIDC token endpoint. Never logged.
    /// </summary>
    public void ResolveClientSecret(Func<string, string?> read)
    {
        if (!string.IsNullOrEmpty(ClientSecret))
            return;
        var key = IsOidc ? OidcClientSecretConfigKey : ClientSecretConfigKey;
        if (!string.IsNullOrWhiteSpace(key))
            ClientSecret = read(key);
    }

    [JsonIgnore]
    public bool ChecksRepoAccess => !RequiredRepoPermission.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);

    public bool IsAllowedLogin(string login) =>
        AllowedLogins.Any(l => string.Equals(l.Trim().TrimStart('@'), login, StringComparison.OrdinalIgnoreCase));

    public string ResolvedApiBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(ApiBaseUrl))
            return ApiBaseUrl.TrimEnd('/');
        var web = WebBaseUrl.TrimEnd('/');
        return web.Equals("https://github.com", StringComparison.OrdinalIgnoreCase) ? "https://api.github.com" : web + "/api/v3";
    }

    public Uri Issuer() => new(ResolvedApiBaseUrl().TrimEnd('/') + "/");

    /// <summary>
    /// A GitHub permission's rank: read (pull) 1, triage 2, write (push) 3, maintain 4, admin 5; none or anything unknown 0.
    /// CARD-2196: maintain no longer ranks with write, so requiring maintain refuses a writer.
    /// </summary>
    public static int Rank(string? permission) => permission?.Trim().ToLowerInvariant() switch
    {
        "admin" => 5,
        "maintain" => 4,
        "write" or "push" => 3,
        "triage" => 2,
        "read" or "pull" => 1,
        _ => 0,
    };

    /// <summary>Why the settings cannot work, or null.</summary>
    public string? Problem()
    {
        if (!ReviewAuthModes.IsKnown(Mode))
            return $"Review:Auth:Mode '{Mode}' is not None, GitHub or Oidc.";
        if (IsOidc)
            return OidcProblem();
        if (!IsGitHub)
            return null;
        if (string.IsNullOrWhiteSpace(ClientId))
            return "Review:Auth:Mode is GitHub but Review:Auth:ClientId is not set.";
        if (string.IsNullOrWhiteSpace(ClientSecret))
            return $"Review:Auth:Mode is GitHub but the client secret ({ClientSecretConfigKey}) is not set.";
        if (ChecksRepoAccess && Rank(RequiredRepoPermission) == 0)
            return $"Review:Auth:RequiredRepoPermission '{RequiredRepoPermission}' is not read, triage, write, maintain, admin or none.";
        if (SessionHours <= 0)
            return "Review:Auth:SessionHours must be positive.";
        return null;
    }

    // CARD-2188 S3 (D-5): an OIDC setup that cannot fail closed refuses to start. The provider URI, scope and login-claim
    // rules are Application's (OidcConfigurationProblem.CheckStartup, joined by ReviewAuthStartup).
    private string? OidcProblem()
    {
        if (string.IsNullOrWhiteSpace(Authority))
            return "Review:Auth:Mode is Oidc but Review:Auth:Authority is not set.";
        if (string.IsNullOrWhiteSpace(ClientId))
            return "Review:Auth:Mode is Oidc but Review:Auth:ClientId is not set.";
        if (string.IsNullOrWhiteSpace(ClientSecret))
            return $"Review:Auth:Mode is Oidc but the client secret ({OidcClientSecretConfigKey}) is not set.";
        if (string.IsNullOrWhiteSpace(KeyRingPath))
            return "Review:Auth:Mode is Oidc but Review:Auth:KeyRingPath is not set; consumed sign-in attempts must survive a restart.";
        var bindings = OidcBindings ?? [];
        for (var i = 0; i < bindings.Count; i++)
        {
            if (bindings[i] is not { } binding || string.IsNullOrWhiteSpace(binding.Issuer) ||
                string.IsNullOrWhiteSpace(binding.Subject) || string.IsNullOrWhiteSpace(binding.Login))
                return $"Review:Auth:OidcBindings[{i}] needs an Issuer, a Subject and a Login.";
        }
        if (ChecksRepoAccess && Rank(RequiredRepoPermission) == 0)
            return $"Review:Auth:RequiredRepoPermission '{RequiredRepoPermission}' is not read, triage, write, maintain, admin or none.";
        if (ChecksRepoAccess && !(AllowedLogins ?? []).Any(login => !string.IsNullOrWhiteSpace(login)))
            return $"Review:Auth:Mode is Oidc and RequiredRepoPermission is '{RequiredRepoPermission}', but OIDC sign-in does not read repo access: list Review:Auth:AllowedLogins or set RequiredRepoPermission to none.";
        if (SessionHours <= 0)
            return "Review:Auth:SessionHours must be positive.";
        return null;
    }
}

/// <summary>One OIDC account link (<c>Review:Auth:OidcBindings</c>): the issuer and the subject together name one login.</summary>
public sealed class OidcBinding
{
    public string? Issuer { get; set; }
    public string? Subject { get; set; }
    public string? Login { get; set; }
}
