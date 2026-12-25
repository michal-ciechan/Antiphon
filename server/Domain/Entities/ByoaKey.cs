namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #113: a personal BYOA (bring your own agent) key. It acts as the person who made it (the review viewer at
/// creation: login, identity, issuer and the repositories they could reach), limited to its scopes. Only the SHA-256 of
/// the key is stored (<see cref="KeyHash"/>, never returned or logged); <see cref="Prefix"/> is the first eight random
/// characters, shown in the key list and used to find the row. Table <c>ByoaKeys</c>.
/// </summary>
public class ByoaKey
{
    public const int NameMaxLength = 100;
    public const int PrefixMaxLength = 16;
    public const int KeyHashLength = 64;
    public const int LoginMaxLength = 200;
    public const int IssuerMaxLength = 500;

    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The first random characters of the key (not secret on their own).</summary>
    public string Prefix { get; set; } = string.Empty;

    /// <summary>SHA-256 hex of the whole key. Never returned by the API and never logged.</summary>
    public string KeyHash { get; set; } = string.Empty;

    /// <summary>JSON array of the key's scopes, normalised (docs/features/014-byoa/reference.md).</summary>
    public string ScopesJson { get; set; } = "[]";

    /// <summary>The code-host login the key acts as (the review viewer's login when it was made).</summary>
    public string OwnerLogin { get; set; } = string.Empty;

    /// <summary>The identity before login mapping (GitHub #97), for the audit.</summary>
    public string OwnerIdentity { get; set; } = string.Empty;

    public string? OwnerDisplayName { get; set; }

    /// <summary>The sign-in issuer when the key was made under GitHub sign-in; a key from another issuer is refused.</summary>
    public string? OwnerIssuer { get; set; }

    /// <summary>JSON array of the repositories the owner could reach when the key was made; null means every repository.</summary>
    public string? RepositoryKeysJson { get; set; }

    public int RateLimitPerMinute { get; set; }

    /// <summary>A short-lived key made for one copied prompt ("include a short-lived key").</summary>
    public bool OneOff { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>Null: the key does not expire (revocable).</summary>
    public DateTime? ExpiresAt { get; set; }

    public DateTime? RevokedAt { get; set; }

    public DateTime? LastUsedAt { get; set; }

    public long RequestCount { get; set; }

    public ICollection<ByoaKeyRequest> Requests { get; set; } = new List<ByoaKeyRequest>();
}

/// <summary>
/// GitHub #113: one request made with a BYOA key, attributed to the key and its owner. Refused requests (scope, rate
/// limit) are recorded too. <see cref="ReviewRunId"/> is set for <c>/api/review-runs/{id}/...</c> requests so the run's
/// Timeline can show what agents did. Table <c>ByoaKeyRequests</c>.
/// </summary>
public class ByoaKeyRequest
{
    public const int MethodMaxLength = 10;
    public const int PathMaxLength = 500;
    public const int ScopeMaxLength = 64;
    public const int OutcomeMaxLength = 32;
    public const int AgentMaxLength = 64;

    public Guid Id { get; set; }

    public Guid KeyId { get; set; }

    public string OwnerLogin { get; set; } = string.Empty;

    public string Method { get; set; } = string.Empty;

    /// <summary>The request path without its query string.</summary>
    public string Path { get; set; } = string.Empty;

    public int StatusCode { get; set; }

    /// <summary>The scope the request needed; null when any key would do.</summary>
    public string? Scope { get; set; }

    /// <summary><c>allowed</c>, <c>scope_denied</c> or <c>rate_limited</c>.</summary>
    public string Outcome { get; set; } = string.Empty;

    public Guid? ReviewRunId { get; set; }

    public DateTime At { get; set; }

    public long DurationMs { get; set; }

    /// <summary>
    /// GitHub #133: the agent's own name from the <c>X-Antiphon-Agent</c> header (<c>codex</c>, <c>claude-code</c>),
    /// printable ASCII and at most <see cref="AgentMaxLength"/> characters; null when not sent or not acceptable. A label
    /// the agent chose, not an identity: it grants nothing.
    /// </summary>
    public string? Agent { get; set; }

    public ByoaKey? Key { get; set; }
}
