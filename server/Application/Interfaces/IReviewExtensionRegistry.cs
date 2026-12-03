using System.Text.Json;

namespace Antiphon.Server.Application.Interfaces;

public interface IReviewExtensionRegistry
{
    string? ResolveKind(string name);

    Task<ReviewExtensionResult> InvokeAsync(string name, ReviewExtensionRequest request, CancellationToken ct);
}

public sealed record ReviewExtensionRequest(
    IReadOnlyDictionary<string, JsonElement> Arguments,
    ReviewExtensionContext Context);

public sealed record ReviewExtensionContext(string? RepositoryKey, int? PullRequest, string? BaseSha, string? HeadSha, int Round);

public sealed record ReviewExtensionResult(string Status, JsonElement? Value = null, bool CacheHit = false);
