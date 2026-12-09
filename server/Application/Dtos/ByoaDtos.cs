namespace Antiphon.Server.Application.Dtos;

/// <summary>
/// GitHub #113: <c>POST /api/byoa/keys</c>. <see cref="ExpiresInMinutes"/> null takes <c>Byoa:Keys:DefaultLifetime</c>
/// (none: the key does not expire); <see cref="NeverExpires"/> asks for no expiry explicitly (refused when the instance
/// sets <c>Byoa:Keys:MaxLifetime</c>). A <see cref="OneOff"/> key lives at most <c>Byoa:Keys:OneOffLifetimeMinutes</c>.
/// </summary>
public sealed record CreateByoaKeyRequest(
    string? Name,
    IReadOnlyList<string>? Scopes,
    int? ExpiresInMinutes = null,
    bool NeverExpires = false,
    int? RateLimitPerMinute = null,
    bool OneOff = false);

/// <summary>A BYOA key as listed. Never carries the key or its hash.</summary>
public sealed record ByoaKeyDto(
    Guid Id,
    string Name,
    string Prefix,
    IReadOnlyList<string> Scopes,
    string OwnerLogin,
    string? OwnerDisplayName,
    int RateLimitPerMinute,
    bool OneOff,
    DateTime CreatedAt,
    DateTime? ExpiresAt,
    DateTime? RevokedAt,
    DateTime? LastUsedAt,
    long RequestCount,
    string Status);

/// <summary>The create response: the key, shown this once, beside its listing.</summary>
public sealed record ByoaKeyCreatedDto(ByoaKeyDto Key, string Secret, string EnvironmentVariable, string Header);

/// <summary>One request made with a key (the key list's history and a run's BYOA activity).</summary>
public sealed record ByoaKeyRequestDto(
    Guid Id,
    Guid KeyId,
    string KeyName,
    string KeyPrefix,
    string OwnerLogin,
    string Method,
    string Path,
    int StatusCode,
    string? Scope,
    string Outcome,
    Guid? ReviewRunId,
    DateTime At,
    long DurationMs,
    string? Agent = null);

public sealed record ByoaScopeDto(string Name, string Area, string Description, IReadOnlyList<string> Routes);

/// <summary>
/// <c>GET /api/byoa/auth</c>: how an agent authenticates to this instance, so the drawer shows the right line.
/// </summary>
public sealed record ByoaAuthModeDto(
    string Mode,
    string KeyHeader,
    string KeyEnvironmentVariable,
    bool KeysReachApp,
    string? DeviceFlowCommand,
    string TokenHeader,
    string TokenEnvironmentVariable,
    string? BaseUrl,
    string? ViewerLogin,
    bool KeyAuthenticated,
    string? ProxyAuthorizationScheme = null,
    bool ForwardedAccessToken = false,
    string? GatewaySetup = null,
    string? CredentialSource = null,
    DateTime? ForwardedTokenExpiresAt = null,
    string? EnvoySnippet = null);

/// <summary>
/// GitHub #208: <c>POST /api/byoa/gateway-token</c>. <see cref="Access"/> is <c>read</c> (the default) or <c>change</c>;
/// it picks the token exchange's scope and is recorded with the issue.
/// </summary>
public sealed record CreateByoaGatewayCredentialRequest(string? Access = null);

/// <summary>
/// GitHub #208: a short-lived credential for one copied prompt behind a gateway that does not pass keys through. The
/// response is the only place <see cref="Token"/> appears (<c>Cache-Control: no-store</c>); the server records that it
/// was issued, never its value.
/// </summary>
public sealed record ByoaGatewayCredentialDto(
    string Source,
    string Token,
    string Header,
    string Scheme,
    string EnvironmentVariable,
    DateTime? ExpiresAt,
    string? Scope,
    string Access,
    DateTime IssuedAt);

/// <summary><c>GET /api/byoa/me</c> for a key-authenticated caller: which key it is and what it may do.</summary>
public sealed record ByoaWhoAmIDto(
    string Login,
    string? DisplayName,
    Guid? KeyId,
    string? KeyName,
    IReadOnlyList<string> Scopes,
    DateTime? ExpiresAt,
    int? RateLimitPerMinute);

public sealed record ByoaGuideSummaryDto(string Area, string Title, string Summary, IReadOnlyList<string> Scopes, string MarkdownUrl, string PageUrl);

/// <summary>
/// <c>GET /api/byoa</c>: the guide index. With <c>?q=</c> (GitHub #133), <see cref="Query"/> echoes the words and
/// <see cref="Hits"/> lists the guide actions that match all of them; both are null without <c>?q=</c>.
/// </summary>
public sealed record ByoaIndexDto(
    string KeyHeader,
    string KeyEnvironmentVariable,
    string ScopesUrl,
    string AuthUrl,
    IReadOnlyList<ByoaGuideSummaryDto> Guides,
    string? Query = null,
    IReadOnlyList<ByoaSearchHitDto>? Hits = null);

/// <summary>GitHub #133: one guide action that matched <c>GET /api/byoa?q=</c>.</summary>
public sealed record ByoaSearchHitDto(string Area, string GuideTitle, string Action, string Request, string Scope, string MarkdownUrl);
