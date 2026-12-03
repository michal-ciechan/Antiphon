namespace Antiphon.Server.Application.Interfaces;

public readonly record struct ReviewArtifactLocation(Guid RunId, Guid ExecutionId, int Iteration, DateTime StartedAt);

public interface IReviewArtifactStore
{
    bool Enabled { get; }
    int MaxBytes { get; }
    Task WriteAsync(ReviewArtifactLocation location, int attempt, string part, string text, CancellationToken ct);
    IReadOnlyList<int> Attempts(ReviewArtifactLocation location, string part);
    Task<string?> ReadAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct);
}
