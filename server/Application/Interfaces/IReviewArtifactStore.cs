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

    private const string CallPrefix = "call-";
    private const string CallRequestSuffix = "-request";
    private const string CallResponseSuffix = "-response";

    /// <summary>GitHub #171: one model call's record (<c>call-{callId}</c>, JSON): ids, usage split, cost, outcome.</summary>
    public static string CallRecord(Guid callId) => CallPrefix + callId.ToString("N");

    /// <summary>GitHub #171: the exact request a model call sent (<c>call-{callId}-request</c>), redacted.</summary>
    public static string CallRequest(Guid callId) => CallRecord(callId) + CallRequestSuffix;

    /// <summary>GitHub #171: the raw response or error body a model call got (<c>call-{callId}-response</c>), redacted.</summary>
    public static string CallResponse(Guid callId) => CallRecord(callId) + CallResponseSuffix;

    /// <summary>GitHub #171: true for a model-call record, request or response part.</summary>
    public static bool IsCall(string part) => TryParseCall(part, out _, out _);

    /// <summary>GitHub #171: the call id a call part names and which piece it is (<c>record</c>, <c>request</c> or <c>response</c>).</summary>
    public static bool TryParseCall(string part, out Guid callId, out string piece)
    {
        callId = Guid.Empty;
        piece = "";
        if (!part.StartsWith(CallPrefix, StringComparison.Ordinal) || part.Length < CallPrefix.Length + 32)
            return false;
        var rest = part.AsSpan(CallPrefix.Length + 32);
        piece = rest.Length == 0 ? "record" : rest.SequenceEqual(CallRequestSuffix) ? "request"
            : rest.SequenceEqual(CallResponseSuffix) ? "response" : "";
        return piece.Length > 0 && Guid.TryParseExact(part.AsSpan(CallPrefix.Length, 32), "N", out callId);
    }
}

/// <summary>
/// GitHub #134: one run's stored artifacts. <see cref="OldestDate"/> is the earliest dated location (or first write) of
/// any of its parts; <see cref="LastWrittenAt"/> is the latest time the store can vouch a part was written (the end of
/// the newest dated folder, or the newest write, whichever is later). <see cref="Bytes"/> is the size as stored.
/// </summary>
public sealed record ReviewArtifactRunUsage(Guid RunId, DateOnly OldestDate, DateTime LastWrittenAt, long Bytes, int Files);

/// <summary>
/// GitHub #134: what a store holds, by run. <see cref="FreeBytes"/> and <see cref="VolumeBytes"/> describe the volume
/// under a file store's root; null for a store with no local volume.
/// </summary>
public sealed record ReviewArtifactInventory(IReadOnlyList<ReviewArtifactRunUsage> Runs, long? FreeBytes = null, long? VolumeBytes = null)
{
    public static ReviewArtifactInventory Empty { get; } = new([]);

    public long TotalBytes => Runs.Sum(run => run.Bytes);
    public int FileCount => Runs.Sum(run => run.Files);
    public DateOnly? OldestDate => Runs.Count == 0 ? null : Runs.Min(run => run.OldestDate);
}

/// <summary>
/// GitHub #134: what deleting one run's artifacts removed. <see cref="Kept"/> counts entries left in place because they
/// are outside the store's layout or are links; <see cref="Error"/> is set when the run's deletion failed part way.
/// </summary>
public sealed record ReviewArtifactRunDeletion(Guid RunId, int Files, long Bytes, int Kept = 0, string? Error = null);

public interface IReviewArtifactStore
{
    bool Enabled { get; }
    int MaxBytes { get; }
    Task WriteAsync(ReviewArtifactLocation location, int attempt, string part, string text, CancellationToken ct);
    Task<IReadOnlyList<ReviewArtifactPart>> ListAsync(ReviewArtifactLocation location, CancellationToken ct);
    Task<string?> ReadAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct);
    Task DeleteAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct);
    Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct);

    /// <summary>GitHub #134: whether this store can list its artifacts by run and delete whole runs (the pruner).</summary>
    bool CanPrune => false;

    /// <summary>GitHub #134: the store's artifacts grouped by run. Only called when <see cref="CanPrune"/>.</summary>
    Task<ReviewArtifactInventory> InventoryAsync(CancellationToken ct) =>
        throw new NotSupportedException("This review artifact store cannot list artifacts by run.");

    /// <summary>
    /// GitHub #134: deletes every stored part of the named runs and nothing else; one result per named run (zero when it
    /// had none). A failure on one run is reported on its result and does not stop the others. Only called when
    /// <see cref="CanPrune"/>.
    /// </summary>
    Task<IReadOnlyList<ReviewArtifactRunDeletion>> DeleteRunsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) =>
        throw new NotSupportedException("This review artifact store cannot delete whole runs.");
}
