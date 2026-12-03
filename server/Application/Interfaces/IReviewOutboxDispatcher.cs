namespace Antiphon.Server.Application.Interfaces;

internal interface IReviewOutboxDispatcher
{
    Task RecordHostIntentAsync(Guid? runId, CodeHostWriteIntent intent, CancellationToken ct);
    Task RecordHostOutcomeAsync(Guid? runId, CodeHostWriteIntent intent, object data, CancellationToken ct);
    Task<IReadOnlyList<PendingCodeHostWrite>> ListPendingHostWritesAsync(DateTime before, CancellationToken ct);
    Task CaptureModelCallAsync(Guid runId, Guid? callId, object data, CancellationToken ct);
    Task ObserveConfigAsync(string partitionKey, string type, string? repo, string fingerprint, object metadata, CancellationToken ct);

    // A successful callback acknowledges the event, including when the caller filters it out.
    Task<bool> DispatchNextAsync(Func<ReviewOutboxMessage, CancellationToken, Task> publish, CancellationToken ct);
    Task<bool> DispatchNextAsync(Func<ReviewOutboxMessage, CancellationToken, Task> publish, int maxAttempts,
        Action onFailure, CancellationToken ct);
    Task<int> PruneAsync(DateTime publishedBefore, CancellationToken ct);
    Task<ReviewOutboxStats> GetStatsAsync(CancellationToken ct);
    Task<IReadOnlyList<ReviewDeadLetter>> ListDeadLettersAsync(long after, int limit, CancellationToken ct);
    Task<bool> RetryDeadLetterAsync(Guid id, CancellationToken ct);
    Task<int?> ReplayAsync(Guid runId, CancellationToken ct);
}

internal sealed record PendingCodeHostWrite(Guid? RunId, CodeHostWriteIntent Intent);

internal sealed record ReviewOutboxMessage(
    Guid Id, Guid RunId, string Type, DateTime OccurredAt, string Data, string? Repo, int? PrNumber, string? Url,
    string? PartitionKey = null);

internal sealed record ReviewOutboxStats(long Pending, long DeadLetters, DateTime? OldestUnpublished);
internal sealed record ReviewDeadLetter(long Sequence, Guid Id, Guid? RunId, string Type, string? PartitionKey,
    DateTime OccurredAt, DateTime DeadLetteredAt, int Attempts, string? LastError);

// A transport supplies only a public, bounded error code. Provider messages can contain secrets.
internal sealed class ReviewOutboxPublishException(string errorCode) : Exception(errorCode);
