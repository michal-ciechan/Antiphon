using System.Text.Json;

namespace Antiphon.Server.Application.Interfaces;

public interface IReviewExtensionRegistry
{
    string? ResolveKind(string name);

    IReadOnlyList<ReviewExtensionDescriptor> List(string? repositoryKey) => [];

    Task<ReviewExtensionResult> InvokeAsync(string name, ReviewExtensionRequest request, CancellationToken ct);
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

public sealed record ReviewExtensionDescriptor(string Name, string? Kind, JsonElement? InputSchema,
    JsonElement? OutputSchema, bool Enabled, bool TestEnabled);
