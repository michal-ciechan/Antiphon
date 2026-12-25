using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>One live, priced Verify finish and its exact ledger balance before the call.</summary>
public sealed record VerifyPayment(Guid AttemptId, Guid RunId, Guid ExecutionId, Guid ClaimId, decimal CostUsd, decimal PriorUsd)
{
    internal bool IsValid => AttemptId != Guid.Empty && RunId != Guid.Empty && ExecutionId != Guid.Empty
        && ClaimId != Guid.Empty && CostUsd > 0m && PriorUsd >= 0m;

    // The node and run columns are numeric(18,6). Each has its own exact cumulative balance.
    internal static decimal StoredDelta(decimal prior, decimal price) =>
        Math.Round(prior + price, 6, MidpointRounding.AwayFromZero) - Math.Round(prior, 6, MidpointRounding.AwayFromZero);
}

internal enum VerifySettlement { Unresolved, AlreadyRecorded, Recorded }

// The rows below are projected by member initialisation under the anonymous types' member names, so the SQL is unchanged.

/// <summary>What a claim reads back for its outbox event: the run's state and whether the walk resumes a polling fan-out.</summary>
public sealed record ReviewRunClaimState
{
    public ReviewRunStatus Status { get; init; }
    public ReviewStage Stage { get; init; }
    public int Round { get; init; }
    public bool DryRun { get; init; }
    public bool ResumingPoll { get; init; }
}

/// <summary>The run's committed status and latest iteration, as the walk's supersede check reads them.</summary>
public sealed record ReviewRunProgressRow
{
    public ReviewRunStatus Status { get; init; }
    public int Latest { get; init; }
}

/// <summary>A workflow revision a run switches to as its next round starts.</summary>
public sealed record ReviewPendingRevisionRow
{
    public Guid Id { get; init; }
    public string Name { get; init; } = "";
    public string Hash { get; init; } = "";
}

/// <summary>GitHub #157: a credential profile's spend (the cost recorded on every node execution that ran under it).</summary>
public interface IReviewCredentialSpendReader
{
    /// <summary>
    /// The cost under <paramref name="profile"/> (null: <c>Default</c>) of executions completed (or, still running, started) in
    /// the last <paramref name="days"/> days before <paramref name="now"/>; all time when <paramref name="days"/> is null.
    /// </summary>
    Task<decimal> SpentAsync(string? profile, int? days, DateTime now, CancellationToken ct);
}

/// <summary>
/// CARD-1729 Phase 9, round (d): the review workflow executor's own reads and writes (design 3.4): the lease claim, the
/// failed-run and superseded-node writes with their outbox capture, and the walk's run load. The walk's steps use
/// <see cref="IReviewWalkStore"/>. Both are over the scope's unit of work, so an outbox row the store enqueues is saved by the
/// same save, in the same transaction, as the change it records. Tracked reads say so; every other read is untracked.
/// </summary>
public interface IReviewWorkflowExecutorStore
{
    /// <summary>The credential spend reads a step's credential scope checks (GitHub #157).</summary>
    IReviewCredentialSpendReader CredentialSpend { get; }

    /// <summary>The most runs one executor pass claims.</summary>
    const int MaxRunsPerPass = 20;

    /// <summary>
    /// Up to <see cref="MaxRunsPerPass"/> claimable runs (queued, or running with <c>UpdatedAt</c> before
    /// <paramref name="staleBefore"/>) that pinned a head: live runs first, then eval and other dry runs (CARD-2524), each oldest update first.
    /// </summary>
    Task<List<Guid>> ClaimableRunIdsAsync(DateTime staleBefore, CancellationToken ct);

    /// <summary>
    /// Claims the run if it is claimable: Running, updated at <paramref name="now"/>, its executor claim <paramref name="claimId"/>
    /// (CARD-2309). Returns the rows changed.
    /// </summary>
    Task<int> ClaimAsync(Guid runId, Guid claimId, DateTime now, DateTime staleBefore, CancellationToken ct);

    /// <summary>Claims the run only if it is queued, under <paramref name="claimId"/>. Returns the rows changed.</summary>
    Task<int> ClaimQueuedAsync(Guid runId, Guid claimId, DateTime now, DateTime staleBefore, CancellationToken ct);

    /// <summary>Renews a running run's lapsed lease under <paramref name="claimId"/>. Returns the rows changed.</summary>
    Task<int> ReclaimRunningAsync(Guid runId, Guid claimId, DateTime now, DateTime staleBefore, CancellationToken ct);

    /// <summary>The claimed run's state for its status event.</summary>
    Task<ReviewRunClaimState> ClaimStateAsync(Guid runId, CancellationToken ct);

    /// <summary>Adds a review outbox event (tracked, saved with the next save); an identical pending one is not added twice.</summary>
    void EnqueueOutbox(Guid runId, string type, object data);

    /// <summary>
    /// Marks the run's Running node executions Failed with <paramref name="reason"/> at <paramref name="now"/>, at once and outside
    /// the tracker; with <paramref name="emitEvents"/>, each updated node's outbox event is added for the next save.
    /// </summary>
    Task<int> FailRunningNodesAsync(Guid runId, string reason, DateTime now, bool emitEvents, CancellationToken ct);

    /// <summary>The run, tracked, unless it is closed or merged.</summary>
    Task<ReviewRun?> TrackedOpenRunAsync(Guid runId, CancellationToken ct);

    /// <summary>The run with its subject, iterations and node executions, tracked.</summary>
    Task<ReviewRun> TrackedWalkRunAsync(Guid runId, CancellationToken ct);

    void AddIteration(ReviewIteration iteration);

    /// <summary>The revision <paramref name="pending"/>, or null.</summary>
    Task<ReviewPendingRevisionRow?> PendingRevisionAsync(Guid pending, CancellationToken ct);

    /// <summary>The walk's run's committed status and latest iteration.</summary>
    Task<ReviewRunProgressRow> RunProgressAsync(ReviewWalkKey walk, CancellationToken ct);

    /// <summary>
    /// Skips the walk's iteration's Running node executions (and, when <paramref name="advanced"/>, its pending or waiting
    /// reviewer children, as superseded) with <paramref name="summary"/> at <paramref name="now"/>, at once and outside the
    /// tracker; with <paramref name="emitEvents"/>, each updated node's outbox event is added for the next save.
    /// </summary>
    Task<int> RetireNodesAsync(ReviewWalkKey walk, bool advanced, string summary, DateTime now, bool emitEvents, CancellationToken ct);

    /// <summary>
    /// GitHub #328: puts the walk's iteration's Running top-level node executions back to Pending (start and end cleared, the
    /// <paramref name="summary"/> says why), at once and outside the tracker, so the next walk runs them again instead of following
    /// them; reviewer children are left to their sessions. A pending node has no outbox event (it emits started again when it re-runs).
    /// </summary>
    Task<int> ResumeRunningNodesAsync(ReviewWalkKey walk, string summary, bool emitEvents, CancellationToken ct);

    /// <summary>The run's findings.</summary>
    Task<List<ReviewFinding>> FindingsAsync(ReviewRun run, CancellationToken ct);

    /// <summary>GitHub #94: the run's eval id, or null when the run is not an eval case.</summary>
    Task<string?> EvalIdAsync(Guid runId, CancellationToken ct);

    /// <summary>
    /// GitHub #94: <c>CostUsd</c> summed for <paramref name="evalId"/> over rows whose status is neither Queued nor Running.
    /// The comparison is inlined so the query translates; it does not call <c>ReviewEvalBudget.CountsTowardSpend</c>.
    /// </summary>
    Task<decimal> TerminalSpendAsync(string evalId, CancellationToken ct);

    /// <summary>
    /// GitHub #94: marks a still-queued run <see cref="ReviewRunStatus.SkippedBudget"/> (stage Done) at <paramref name="now"/>.
    /// Returns the rows changed; zero means the row was no longer queued.
    /// </summary>
    Task<int> SkipQueuedAsync(Guid runId, DateTime now, CancellationToken ct);

    /// <summary>Under the run lock, load the execution's tracked run and look up the original attempt across all claims.</summary>
    Task<(ReviewRun? Run, ReviewVerifyPayment? Receipt)> ReadVerifyPaymentAsync(VerifyPayment payment, CancellationToken ct);

    /// <summary>Stage the receipt and run delta together. The caller holds the run lock through save and commit.</summary>
    Task StageVerifyPaymentAsync(ReviewRun run, VerifyPayment payment, bool runOnly, CancellationToken ct);
}
