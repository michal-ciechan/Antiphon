namespace Antiphon.Server.Application.Services;

/// <summary>The ledger operations used during a watchdog scan.</summary>
public interface IExpectationWatchdogLedger
{
    Task<Guid> OpenEpisodeAsync(ExpectationEpisodeOpen request, CancellationToken ct);

    Task<ExpectationNudgeCommit?> CommitAggregateNudgeAsync(ExpectationAggregateNudgeRequest request, CancellationToken ct);

    Task<int> ResolveClearedAsync(string directiveId, string configDigest, IReadOnlyCollection<string> observedSubjects,
        IReadOnlyCollection<string> unknownSubjects, bool preserveAll, DateTime? previousSuccessfulScanAt,
        DateTime observedAt, IReadOnlyCollection<string> unobservedSubjects, CancellationToken ct);

    Task RecordObservationAsync(string directiveId, string configDigest, DateTime observedAt, bool successful,
        string? error, CancellationToken ct);

    Task ResolveDigestMismatchesAsync(string directiveId, string configDigest, DateTime observedAt, CancellationToken ct);
}
