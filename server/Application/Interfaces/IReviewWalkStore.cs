using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// The run and iteration a review walk is on, as its store reads see them. The walk's steps captured <c>walk.Run</c> and
/// <c>walk.Iteration</c> in their queries; a store method takes this key under the same name, so each query keeps its shape
/// and its SQL parameter names.
/// </summary>
public sealed record ReviewWalkKey(ReviewRun Run, ReviewIteration Iteration);

/// <summary>A workflow node's id, as a gate read captured it (<c>node.Id</c>).</summary>
public sealed record ReviewWalkNodeKey(string Id);

/// <summary>The earlier run of the same change a template reads (its status, categories and approval need).</summary>
public sealed record ReviewEarlierRunRow(Guid Id, ReviewRunStatus Status, List<string> Categories, bool? NeedsHumanApproval);

/// <summary>An outcome an earlier run's node executions recorded.</summary>
public sealed record ReviewEarlierVerdictRow(string? Outcome, ReviewNodeStatus Status);

/// <summary>The last response on an earlier finding.</summary>
public sealed record ReviewEarlierFindingAction(ReviewFindingAction Action, ReviewReasonCategory? ReasonCategory);

/// <summary>An earlier run's finding on one file, as a template reads it.</summary>
public sealed record ReviewEarlierFindingRow(int? GitHubPrNumber, string? CheckId, string Title, ReviewFindingStatus Status, int? LineStart,
    ReviewEarlierFindingAction? LastAction);

/// <summary>
/// CARD-1729 Phase 9, round (d): the review walk's reads and writes (design 3.4). One store serves the walk and its node
/// steps over the walk's own unit of work, so a tracked read, the rows a step adds and the walk's save stay one unit.
/// Tracked reads say so; every other read is untracked.
/// </summary>
public interface IReviewWalkStore
{
    /// <summary>The source pins a reviewer pack reads (GitHub #72).</summary>
    IReviewSourcePinStore SourcePins { get; }

    /// <summary>The reviewer context reads (GitHub #172).</summary>
    IReviewContextReadStore ContextReads { get; }

    /// <summary>The model-call cache explanation reads (GitHub #136).</summary>
    IReviewModelCacheReadStore CacheReads { get; }

    /// <summary>
    /// <c>SELECT 1 FROM "ReviewRuns" WHERE "Id" = runId FOR NO KEY UPDATE</c>: the run's write lock, held until the
    /// transaction ends, which serialises a walk's save with a close, a decision or another walk.
    /// </summary>
    Task LockRunWriteAsync(Guid runId, CancellationToken ct);

    /// <summary>
    /// CARD-2309: whether the run's stored executor claim is <paramref name="claimId"/>, read under the run's write lock (the caller
    /// takes it first). A run with no stored claim holds none. On a match, rebase the tracked run's pending spend on the
    /// committed total so a save preserves any late charges from a fenced executor.
    /// </summary>
    Task<bool> HoldsClaimAsync(Guid runId, Guid claimId, CancellationToken ct);

    /// <summary>Whether the run is neither closed nor merged and <paramref name="iteration"/> is still its latest iteration.</summary>
    Task<bool> ReviewerIterationCurrentAsync(ReviewRun run, ReviewIteration iteration, CancellationToken ct);

    /// <summary>The run's status as committed.</summary>
    Task<ReviewRunStatus> RunStatusAsync(ReviewRun run, CancellationToken ct);

    /// <summary>
    /// Under the run's write lock, just before saving, add the walk's pending cost to the stored total
    /// in the tracked run. Leave an untracked run alone.
    /// </summary>
    Task RebaseRunCostAsync(ReviewRun run, CancellationToken ct);

    void AddNodeExecution(ReviewNodeExecution execution);

    void AddGate(ReviewGate gate);

    void AddFinding(ReviewFinding finding);

    void AddFindingEvent(ReviewFindingEvent evt);

    /// <summary>The run's findings, tracked.</summary>
    Task<List<ReviewFinding>> TrackedFindingsAsync(ReviewRun run, CancellationToken ct);

    /// <summary>The run's findings with their events, tracked.</summary>
    Task<List<ReviewFinding>> TrackedFindingsWithEventsAsync(ReviewWalkKey walk, CancellationToken ct);

    /// <summary>The run's findings in <paramref name="open"/> statuses, oldest first, tracked.</summary>
    Task<List<ReviewFinding>> TrackedOpenFindingsAsync(ReviewWalkKey walk, List<ReviewFindingStatus> open, CancellationToken ct);

    /// <summary>The run's findings in <paramref name="open"/> statuses with their events, oldest first, tracked.</summary>
    Task<List<ReviewFinding>> TrackedOpenFindingsWithEventsAsync(ReviewWalkKey walk, List<ReviewFindingStatus> open, CancellationToken ct);

    /// <summary>How many of the run's dismissed findings were disputed first.</summary>
    Task<int> ConcededDisputesAsync(ReviewRun run, CancellationToken ct);

    /// <summary>The run's findings among <paramref name="keys"/>, by key (ordinal).</summary>
    Task<Dictionary<string, ReviewFinding>> FindingsByKeyAsync(ReviewWalkKey walk, List<string> keys, CancellationToken ct);

    /// <summary>GitHub #200: the run's findings raised before its current round, untracked.</summary>
    Task<List<ReviewFinding>> EarlierRoundFindingsAsync(ReviewWalkKey walk, CancellationToken ct);

    /// <summary>The walk's iteration's not-done gate of <paramref name="node"/>, tracked, or null.</summary>
    Task<ReviewGate?> TrackedOpenGateAsync(ReviewWalkKey walk, ReviewWalkNodeKey node, CancellationToken ct);

    /// <summary>GitHub #371: the run's latest decided approval or review gate, undone ones included, or null.</summary>
    Task<ReviewGate?> LastDecidedGateAsync(ReviewWalkKey walk, CancellationToken ct);

    /// <summary>The latest approving decision on <paramref name="execution"/>'s gate, or null.</summary>
    Task<ReviewGate?> ApprovingGateAsync(ReviewWalkKey walk, ReviewNodeExecution execution, CancellationToken ct);

    /// <summary>The walk's iteration's context packs, by group key.</summary>
    Task<Dictionary<string, ReviewContextPack>> ContextPacksAsync(ReviewWalkKey walk, CancellationToken ct);

    /// <summary>The context packs of <paramref name="iteration"/>, tracked.</summary>
    Task<List<ReviewContextPack>> TrackedContextPacksAsync(ReviewWalkKey walk, int iteration, CancellationToken ct);

    void AddContextPack(ReviewContextPack pack);

    void RemoveContextPack(ReviewContextPack pack);

    /// <summary>Deletes the pack ledger of <paramref name="iteration"/> at once, outside the tracker.</summary>
    Task DeletePackLedgerAsync(ReviewWalkKey walk, int iteration, CancellationToken ct);

    void AddPackLedgerEntry(ReviewPackLedgerEntry entry);

    /// <summary>The paths of <paramref name="iteration"/>'s ledger that the shared diff included.</summary>
    Task<List<string>> DiffLedgerPathsAsync(ReviewWalkKey walk, int iteration, CancellationToken ct);

    /// <summary>
    /// Stores <paramref name="candidate"/> as the run's template snapshot when the stored one is still
    /// <paramref name="original"/>, at once and outside the tracker; returns the rows changed.
    /// </summary>
    Task<int> PinTemplateSnapshotAsync(ReviewWalkKey walk, string? original, string candidate, CancellationToken ct);

    /// <summary>The run's stored template snapshot.</summary>
    Task<string?> TemplateSnapshotAsync(ReviewWalkKey walk, CancellationToken ct);

    /// <summary>The newest earlier non-dry run of the same change (same subject, or same provider repository and PR), or null.</summary>
    Task<ReviewEarlierRunRow?> EarlierRunAsync(ReviewWalkKey walk, ReviewSubject subject, CancellationToken ct);

    /// <summary>The newest 32 outcomes of <paramref name="earlier"/>'s node executions.</summary>
    Task<List<ReviewEarlierVerdictRow>> EarlierVerdictsAsync(ReviewEarlierRunRow earlier, CancellationToken ct);

    /// <summary>The newest 50 findings on <paramref name="path"/> in earlier non-dry runs of the subject or its provider repository.</summary>
    Task<List<ReviewEarlierFindingRow>> EarlierFindingsAsync(ReviewWalkKey walk, ReviewSubject subject, string path, CancellationToken ct);

    /// <summary>
    /// GitHub #209: the newest run of <paramref name="run"/>'s pull request (this run's earlier rounds included) that approved <paramref name="headSha"/> (a live run's
    /// bot approval, or a dry run's published approval), or null when none did.
    /// </summary>
    Task<Guid?> ApprovedAtHeadAsync(ReviewRun run, string headSha, CancellationToken ct) => Task.FromResult<Guid?>(null);
}
