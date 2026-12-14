using System.Text.Json;

namespace Antiphon.Server.Application.Interfaces;

public interface IReviewExtensionRegistry
{
    string? ResolveKind(string name);

    IReadOnlyList<ReviewExtensionDescriptor> List(string? repositoryKey) => [];

    Task<ReviewExtensionResult> InvokeAsync(string name, ReviewExtensionRequest request, CancellationToken ct);

    /// <summary>
    /// CARD-2225 S2: an opaque value that changes whenever the named extension's configuration or its instance-scoped identity
    /// grant (<c>AllowIdentityResolution</c>) changes, or null when the extension may not resolve identities. Answers cached from
    /// one value are never served under another.
    /// </summary>
    string? IdentityAuthority(string name) => null;

    /// <summary>
    /// CARD-2225 S2: an instance-scoped identity lookup with no repository, pull request or SHAs. Admitted only by the
    /// extension's explicit identity grant, never by repository enablement, then held to the same schema, backend, host and
    /// size checks as <see cref="InvokeAsync"/>.
    /// </summary>
    Task<ReviewExtensionResult> InvokeIdentityAsync(string name, IReadOnlyDictionary<string, JsonElement> arguments,
        CancellationToken ct) => Task.FromResult(new ReviewExtensionResult("not-enabled"));
}

public sealed record ReviewExtensionRequest(
    IReadOnlyDictionary<string, JsonElement> Arguments,
    ReviewExtensionContext Context);

public sealed record ReviewExtensionContext(string? RepositoryKey, int? PullRequest, string? BaseSha, string? HeadSha, int Round);

public sealed record ReviewExtensionResult(string Status, JsonElement? Value = null, bool CacheHit = false)
{
    public string? Isolation { get; init; }
    public ReviewExtensionEvidence? Evidence { get; init; }
}

public sealed record ReviewExtensionEvidence(ReviewExtensionFinding[]? Findings, string? Decision);

public sealed record ReviewExtensionFinding(string Severity, string File, int Line, string Message, string RuleId);

/// <summary>
/// The findings-record rules (at most 32 findings; severity blocker, major, minor or nit; a repo-relative file; a line from 1; a
/// message and rule id within their bounds), shared by the extension registry and CARD-2424 command nodes (<c>findings</c> and
/// <c>jsonl</c> output), so the two cannot drift.
/// </summary>
public static class ReviewExtensionEvidenceRules
{
    public const int MaxFindings = 32;

    /// <summary>camelCase names; an unknown member is refused, not ignored.</summary>
    public static JsonSerializerOptions Json { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    public static bool IsValid(ReviewExtensionEvidence? evidence) =>
        evidence is not null && (evidence.Findings is not null || evidence.Decision is not null)
        && evidence.Decision is null or "approve" or "block" or "needs-human"
        && evidence.Findings is not { Length: > MaxFindings }
        && (evidence.Findings ?? []).All(IsValid);

    public static bool IsValid(ReviewExtensionFinding? finding) =>
        finding is not null
        && finding.Severity is "blocker" or "major" or "minor" or "nit"
        && finding.Line >= 1
        && !string.IsNullOrWhiteSpace(finding.Message) && finding.Message.Length <= 4000
        && !string.IsNullOrWhiteSpace(finding.RuleId) && finding.RuleId.Length <= 128
        && !string.IsNullOrWhiteSpace(finding.File) && finding.File.Length <= 1024
        && !finding.File.Any(c => char.IsControl(c) || c is '\\' or ':')
        && !finding.File.Split('/').Any(part => part is "" or "." or "..");
}

public sealed record ReviewExtensionDescriptor(string Name, string? Kind, JsonElement? InputSchema,
    JsonElement? OutputSchema, bool Enabled, bool TestEnabled);
