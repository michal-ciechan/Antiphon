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
    public const string PromptSpans = "input-spans";
    public const string Pack = "pack";
    public const string PackSpans = "pack-spans";
    public const string OutputMetadata = "output-metadata";
    public const string TemplateRender = "template-render";
    public const string EvalState = "eval-state";
    private const string EvalChunkPrefix = "eval-state-";

    public static string EvalChunk(Guid generation) => EvalChunkPrefix + generation.ToString("N");
    public static bool IsEvalChunk(string part) => part.StartsWith(EvalChunkPrefix, StringComparison.Ordinal)
        && Guid.TryParseExact(part.AsSpan(EvalChunkPrefix.Length), "N", out _);
    public const string Transcript = "transcript";
    public const string NativeTranscript = "transcript-native";
    private const string RangePrefix = "transcript-range-";

    public static string TranscriptRange(Guid id) => RangePrefix + id.ToString("N");

    public static bool IsTranscript(string part) => part is Transcript or NativeTranscript
        || part.StartsWith(RangePrefix, StringComparison.Ordinal)
           && Guid.TryParseExact(part.AsSpan(RangePrefix.Length), "N", out _);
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
