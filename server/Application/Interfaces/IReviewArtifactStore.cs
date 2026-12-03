using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public readonly record struct ReviewArtifactLocation(Guid RunId, Guid ExecutionId, int Iteration, DateTime? StartedAt,
    DateTime? RunStartedAt = null, string? Repo = null, int? PrNumber = null, string? NodeId = null, string? ItemKey = null)
{
    public static ReviewArtifactLocation For(ReviewRun run, ReviewNodeExecution execution) =>
        new(run.Id, execution.Id, execution.Iteration, execution.StartedAt, run.StartedAt, run.Subject.Repo,
            run.Subject.PrNumber, execution.NodeId, execution.ItemKey);
}

public readonly record struct ReviewArtifactPart(int Attempt, string Part);

public static class ReviewArtifactParts
{
    public const string Transcript = "transcript";
}

public interface IReviewArtifactStore
{
    bool Enabled { get; }
    int MaxBytes { get; }
    Task WriteAsync(ReviewArtifactLocation location, int attempt, string part, string text, CancellationToken ct);
    Task<IReadOnlyList<ReviewArtifactPart>> ListAsync(ReviewArtifactLocation location, CancellationToken ct);
    Task<string?> ReadAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct);
    Task DeleteAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct);
    Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct);
}
