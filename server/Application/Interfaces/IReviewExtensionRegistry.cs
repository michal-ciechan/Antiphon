using System.Text.Json;

namespace Antiphon.Server.Application.Interfaces;

public interface IReviewExtensionRegistry
{
    Task<ReviewExtensionResult> InvokeAsync(string name, string? repositoryKey, CancellationToken ct);
}

public sealed record ReviewExtensionResult(string Status, JsonElement? Value = null);
