namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #159: a stored LLM credential's metadata. Never the value: the fingerprint is its last 4 characters (for a value of 12 or
/// more) and the first 8 hex characters of its SHA-256. <see cref="Profile"/> is the credential profile name a run, eval, repo policy
/// or trigger selects it by.
/// </summary>
public sealed record ReviewStoredCredentialDto(
    Guid Id,
    string Profile,
    string Name,
    string OwnerKind,
    string Owner,
    string Provider,
    string? BaseUrl,
    IReadOnlyList<string> AllowedRepos,
    IReadOnlyList<string> AllowedProviders,
    IReadOnlyList<string> AllowedBaseUrls,
    DateTime? ExpiresAt,
    decimal? SpendCapUsd,
    int? SpendCapDays,
    bool OwnerRunsOnly,
    string Fingerprint,
    string Last4,
    string Sha256Prefix,
    string KeyWrapper,
    string Status,
    DateTime CreatedAt,
    string CreatedBy,
    DateTime? LastRotatedAt,
    DateTime? LastUsedAt,
    DateTime? LastTestedAt,
    DateTime? RevokedAt,
    string? RevokedBy,
    decimal SpentUsd,
    decimal? WindowSpentUsd,
    int Executions,
    bool CanManage,
    bool CanRevoke);

/// <summary>GitHub #159: <c>POST /api/credentials</c>. <see cref="Value"/> is write-only and never printed.</summary>
public sealed record CreateStoredCredentialRequest(
    string? Name,
    string? Value,
    string? Provider = null,
    string? OwnerTeam = null,
    string? BaseUrl = null,
    List<string>? AllowedRepos = null,
    List<string>? AllowedProviders = null,
    List<string>? AllowedBaseUrls = null,
    DateTimeOffset? ExpiresAt = null,
    decimal? SpendCapUsd = null,
    int? SpendCapDays = null,
    bool? OwnerRunsOnly = null)
{
    public override string ToString() => $"CreateStoredCredentialRequest {{ Name = {Name}, Provider = {Provider}, OwnerTeam = {OwnerTeam}, Value = [redacted] }}";
}

/// <summary>
/// GitHub #159: <c>PATCH /api/credentials/{id}</c>: <see cref="Value"/> rotates the secret (write-only, never printed); every other
/// member set replaces that part of the scope. <see cref="ClearExpiresAt"/> and <see cref="ClearSpendCap"/> remove them.
/// </summary>
public sealed record UpdateStoredCredentialRequest(
    string? Name = null,
    string? Value = null,
    string? BaseUrl = null,
    List<string>? AllowedRepos = null,
    List<string>? AllowedProviders = null,
    List<string>? AllowedBaseUrls = null,
    DateTimeOffset? ExpiresAt = null,
    bool? ClearExpiresAt = null,
    decimal? SpendCapUsd = null,
    int? SpendCapDays = null,
    bool? ClearSpendCap = null,
    bool? OwnerRunsOnly = null)
{
    public override string ToString() => $"UpdateStoredCredentialRequest {{ Name = {Name}, Rotates = {Value is not null}, Value = [redacted] }}";
}

/// <summary>GitHub #159: <c>POST /api/credentials/{id}/test</c>: the completion provider to call (else the credential's or the configured one).</summary>
public sealed record TestStoredCredentialRequest(string? Provider = null);

/// <summary>GitHub #159: what one cheap test call through the provider path answered. The message never holds the value.</summary>
public sealed record ReviewStoredCredentialTestDto(bool Ok, string Provider, string? Model, long LatencyMs, string? FailureKind, int? StatusCode,
    string Message, int RemainingThisHour);

public sealed record ReviewStoredCredentialEventDto(Guid Id, string Action, string Actor, Guid? RunId, string? Detail, DateTime CreatedAt);

/// <summary>GitHub #159: <c>POST /api/admin/credentials/rewrap</c>: data keys moved to the current master key, and the records that could not be.</summary>
public sealed record ReviewStoredCredentialRewrapDto(string KeyWrapper, int Rewrapped, int Skipped, IReadOnlyList<string> Problems);
