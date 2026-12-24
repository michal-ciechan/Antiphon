using Antiphon.Server.Application.Core;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #209: one earlier run of a pull request at the same head, as the duplicate-run rule reads it.</summary>
public sealed record ReviewHeadRunHit(Guid Id, bool DryRun, ReviewRunStatus Status, List<string> DryRunWrites, DateTime StartedAt);

/// <summary>Cost and tokens recorded on node executions of one credential profile (null is <c>Default</c>).</summary>
public sealed record ReviewCredentialUsageRow(string? Profile, decimal Cost, long Input, long Output, int Count);

/// <summary>A workflow revision's identity, without its graph.</summary>
public sealed record ReviewRevisionRef(Guid Id, string Name, string Hash);

/// <summary>A named workflow revision, including the graph a guard reads and who saved it.</summary>
public sealed record ReviewRevisionDetail(Guid Id, string Name, string Hash, ReviewWorkflowScope? Scope, string? RepositoryKey, string GraphJson,
    string? AuthorLogin = null);

/// <summary>GitHub #226: one person an open gate's ask is addressed to by name.</summary>
/// <param name="Reason">GitHub #361: why the ask names this login (AskService.GateAsk: assigned, code owner, team, starter, widened).</param>
public sealed record ReviewGateAskRecipient(string SubjectId, string Login, string? Reason = null);

/// <summary>The newest saved instance or repository revision a new run may pin. The graph is loaded only when a guard needs it.</summary>
public sealed record ReviewSavedRevision(Guid Id, string Name, string Hash, ReviewWorkflowScope? Scope, string? GraphJson);

/// <summary>An unscoped revision's identity and hash.</summary>
public sealed record ReviewRevisionHash(Guid Id, string Hash);

/// <summary>A run's pinned revision, stamped policy and repository, for the findings list.</summary>
public sealed record ReviewRunPolicyHeader(Guid? WorkflowRevisionId, string? EffectivePolicy, string Repo, int Round);

/// <summary>
/// Open includes below-bar findings and advice. Severity counts exclude out-of-diff advice (GitHub #348).
/// </summary>
public sealed record ReviewOpenFindingCounts(Guid RunId, int Open, int Blockers, int BelowBar = 0, int Advice = 0)
{
    /// <summary>GitHub #280: the open majors, minors and nits.</summary>
    public int Majors { get; init; }
    public int Minors { get; init; }
    public int Nits { get; init; }

    /// <summary>The stored placement of a finding below its round's bar (<c>ReviewPlacementNames.BelowBar</c>).</summary>
    public const string BelowBarPlacement = "below-bar";

    /// <summary>The flag on a worth-advice major (<c>ReviewRoundsPolicy.WorthAdviceFlag</c>).</summary>
    public const string WorthAdviceFlag = "worth-advice";

    /// <summary>GitHub #348: only the engine can mark an outside finding as nonblocking summary advice.</summary>
    public const string OutOfDiffAdviceFlag = "out-of-diff-advice";
}

/// <summary>One run's actual or estimated node cost.</summary>
public sealed record ReviewRunCostPart(Guid RunId, bool Estimated, decimal Cost)
{
    /// <summary>GitHub #279: spent by executions a push superseded (or a close stopped).</summary>
    public bool Superseded { get; init; }
}

/// <summary>
/// The cost sources the data layer writes (it cannot see <c>ReviewModelPricing</c>, which names the rest): <see cref="Mixed"/> when two
/// figures priced differently are added, <see cref="Unpriced"/> for no figure, GitHub #279 <see cref="Estimate"/> for a stopped call's estimate.
/// </summary>
public static class ReviewCostSources
{
    public const string Mixed = "mixed";
    public const string Unpriced = "unpriced";
    public const string Estimate = "estimate";
}

/// <summary>GitHub #279: a reviewer fan-out item still pending, running or waiting, with its stored output (where its runner handle is).</summary>
public sealed record ReviewOpenReviewerRow(Guid Id, string? OutputJson);

/// <summary>
/// GitHub #279: a recent priced call of one model, to price a stopped call's tokens at the same rate: its cost and its tokens (the
/// prompt-cache split null when it recorded none).
/// </summary>
public sealed record ReviewPricedCallSample(decimal CostUsd, long InputTokens, long OutputTokens, long? CacheReadTokens, long? CacheWriteTokens,
    long? UncachedInputTokens);

/// <summary>A model a run's node executions recorded.</summary>
public sealed record ReviewRunModel(Guid RunId, string? Model);

/// <summary>A reviewer task the live execution read joins, with its windowed token counters summed.</summary>
public sealed record ReviewLiveTaskRow(
    Guid Id, AgentTaskStatus Status, DateTime? DispatchedAt, Guid? AgentSessionId, string? RequestedModelAlias,
    AgentKind AgentKind, AgentModelLevel ModelLevel, long InputTokens, long OutputTokens);

/// <summary>A saved finding event the bot-reply dedupe reads. Untracked.</summary>
public sealed record ReviewSavedFindingEvent(Guid FindingId, string ActorLogin, ReviewFindingAction Action, string? Text, DateTime CreatedAt);

/// <summary>A finding's saved status. Untracked.</summary>
public sealed record ReviewFindingStatusRow(Guid Id, ReviewFindingStatus Status);

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>ReviewService</c> still reads and writes on the caller's context. Scoped reads
/// that <see cref="IReviewStore"/> already owns stay there. Tracked reads are the ones the service mutates and the
/// caller's <see cref="IUnitOfWork"/> saves. The run write lock is <c>SELECT 1 FROM "ReviewRuns" WHERE "Id" = {id}
/// FOR NO KEY UPDATE</c>. Retiring nodes is the <c>ExecuteUpdate</c> the outbox capture wraps. The open-run unique
/// index stays <c>IX_ReviewRuns_OpenPullRequest</c>.
/// </summary>
public interface IReviewServiceStore : IReviewCredentialSpendReader
{
    /// <summary>The transcript usage reader on this context.</summary>
    ITranscriptUsageReader Usage { get; }

    /// <summary>Whether the change tracker holds a pending insert, update or delete.</summary>
    bool HasChanges { get; }

    /// <summary>
    /// <c>SELECT 1 FROM "ReviewRuns" WHERE "Id" = runId FOR NO KEY UPDATE</c>, held until the current transaction ends.
    /// </summary>
    Task LockRunWriteAsync(Guid runId, CancellationToken ct);

    /// <summary>How many of the run's findings carry <paramref name="flag"/>.</summary>
    Task<int> CountFindingsWithFlagAsync(Guid runId, string flag, CancellationToken ct);

    /// <summary>The newest runs (at most 50) of the pull request whose head is <paramref name="headSha"/>, newest first.</summary>
    Task<List<ReviewHeadRunHit>> RunsAtHeadAsync(ReviewHost host, string repo, string? repositoryKey, int prNumber, string headSha, CancellationToken ct);

    /// <summary>
    /// The newest other run of the pull request that approved <paramref name="headSha"/> on the code host, or null.
    /// </summary>
    Task<Guid?> ApprovedAtHeadAsync(ReviewHost host, string repo, string? repositoryKey, int prNumber, string headSha, Guid? exclude, CancellationToken ct);

    /// <summary>The non-closed run of the GitHub pull request, or null. Untracked. Throws if two such rows exist, as <c>SingleOrDefault</c> did.</summary>
    Task<Guid?> FindOpenRunAsync(string repositoryKey, int prNumber, CancellationToken ct);

    /// <summary>
    /// Adds the subject and the run and saves them. Returns false when <paramref name="captureOpenConflict"/> and the
    /// open-run unique index refuses the insert and no transaction is open; the tracker is then cleared. The same
    /// refusal inside a transaction throws, and so does any other failure.
    /// </summary>
    Task<bool> TryInsertOpenRunAsync(ReviewSubject subject, ReviewRun run, bool captureOpenConflict, CancellationToken ct);

    /// <summary>Node executions with a non-zero cost or token count, grouped by credential profile. Untracked.</summary>
    Task<List<ReviewCredentialUsageRow>> CredentialUsageAsync(CancellationToken ct);

    /// <summary>Whether the run has an iteration newer than <paramref name="iteration"/>.</summary>
    Task<bool> NewerIterationAsync(Guid runId, int iteration, CancellationToken ct);

    /// <summary>
    /// Agent fan-out nodes of earlier iterations that are still pending, running or waiting become skipped and
    /// superseded. The outbox capture runs when <paramref name="captureOutbox"/> (the same update the refresh used).
    /// </summary>
    Task RetireAgentItemsBeforeAsync(Guid runId, int number, DateTime now, bool captureOutbox, CancellationToken ct);

    /// <summary>
    /// GitHub #279: the run's agent fan-out items still pending, running or waiting (of iterations before <paramref name="before"/>
    /// when given), as the retirement that follows will select them.
    /// </summary>
    Task<List<ReviewOpenReviewerRow>> OpenReviewersAsync(Guid runId, int? before, CancellationToken ct);

    /// <summary>
    /// GitHub #279: adds a stopped reviewer call's usage to its retired execution and its cost to the run, in place (the caller holds the
    /// run write lock). The outbox capture runs when <paramref name="captureOutbox"/>.
    /// </summary>
    Task AddStoppedUsageAsync(Guid runId, Guid executionId, ReviewAgentUsage usage, bool captureOutbox, CancellationToken ct);

    /// <summary>GitHub #279: the latest measured, priced call of <paramref name="model"/> (the run's own first); null when there is none.</summary>
    Task<ReviewPricedCallSample?> LatestPricedCallAsync(Guid runId, string model, CancellationToken ct);

    /// <summary>The run's gates that are not Done, tracked.</summary>
    Task<List<ReviewGate>> OpenGatesTrackedAsync(Guid runId, CancellationToken ct);

    /// <summary>GitHub #346: who decided each of the run's decided gates (a login, or a display name for some older decisions).</summary>
    Task<List<string>> GateDecidersAsync(Guid runId, CancellationToken ct);

    void AddIteration(ReviewIteration iteration);

    void AddNodeExecution(ReviewNodeExecution node);

    void AddFinding(ReviewFinding finding);

    void AddFindingEvent(ReviewFindingEvent evt);

    void AddLearnSignal(ReviewLearnSignal signal);

    /// <summary><c>DbContext.Add</c>: a client-set key is inserted, and a navigation that already holds the instance is not duplicated.</summary>
    void Add(object entity);

    /// <summary>The run, tracked, with no graph. Throws when the row is missing, as <c>SingleAsync</c> did.</summary>
    Task<ReviewRun> GetRunTrackedAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Pending, running and waiting nodes become skipped. An agent fan-out's outcome becomes <c>superseded</c>; every
    /// summary gains <paramref name="closed"/>. The outbox capture runs when <paramref name="captureOutbox"/>.
    /// </summary>
    Task RetireOpenNodesAsync(Guid runId, DateTime now, string closed, bool captureOutbox, CancellationToken ct);

    /// <summary>The highest node sequence of the run, or 0 when it has none.</summary>
    Task<int> MaxNodeSequenceAsync(Guid runId, CancellationToken ct);

    /// <summary>GitHub #373: how long the posted rounds of the repository's last 20 other live runs took, start to posted.</summary>
    Task<List<double>> RecentRoundSecondsAsync(Guid exceptRunId, ReviewHost host, string repo, CancellationToken ct);

    /// <summary>The revision's identity, or null. Untracked.</summary>
    Task<ReviewRevisionRef?> FindRevisionRefAsync(Guid id, CancellationToken ct);

    /// <summary>The run and its subject, tracked. Throws when the row is missing, as <c>SingleAsync</c> did.</summary>
    Task<ReviewRun> GetRunWithSubjectTrackedAsync(Guid id, CancellationToken ct);

    /// <summary>Reloads the run from the database, over the tracked instance.</summary>
    Task ReloadRunAsync(ReviewRun run, CancellationToken ct);

    /// <summary>The run with its subject, iterations and nodes (split query), tracked. Throws when the row is missing.</summary>
    Task<ReviewRun> GetRunForPromotionTrackedAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Saves. An open-run unique-index refusal becomes
    /// <see cref="Antiphon.Server.Application.Exceptions.ConflictException"/> with the database exception attached.
    /// Any other failure throws as <c>SaveChanges</c> did.
    /// </summary>
    Task SavePromotionAsync(CancellationToken ct);

    /// <summary>The run with its subject and iterations (split query), untracked. Throws when the row is missing.</summary>
    Task<ReviewRun> GetRunForStatusReplayAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Settled dry runs of a pull request that are not eval iterations, newest first, at most <paramref name="take"/>.
    /// <paramref name="repo"/> is matched case-insensitively. A scope with repository keys keeps GitHub runs of those keys.
    /// </summary>
    Task<List<ReviewRun>> ListClosedDryRunsAsync(ReviewRunScope scope, string? repo, string evalTriggerPrefix, int take, CancellationToken ct);

    /// <summary>How many findings of each run have a status in <paramref name="open"/>.</summary>
    Task<Dictionary<Guid, int>> CountOpenFindingsAsync(IReadOnlyCollection<Guid> runIds, IReadOnlyCollection<ReviewFindingStatus> open, CancellationToken ct);

    /// <summary>The run's status as committed. Throws when the row is missing, as <c>SingleAsync</c> did.</summary>
    Task<ReviewRunStatus> RunStatusAsync(Guid runId, CancellationToken ct);

    /// <summary>Added bot finding events in the change tracker (<paramref name="botLogin"/> is the actor).</summary>
    List<ReviewFindingEvent> AddedBotEvents(string botLogin);

    /// <summary>Saved events of the findings, untracked.</summary>
    Task<List<ReviewSavedFindingEvent>> SavedFindingEventsAsync(IReadOnlyCollection<Guid> findingIds, CancellationToken ct);

    /// <summary>Saved statuses of the findings, untracked.</summary>
    Task<List<ReviewFindingStatusRow>> FindingStatusesAsync(IReadOnlyCollection<Guid> findingIds, CancellationToken ct);

    /// <summary>Drops the event from its tracked finding's events and detaches it, so the save does not insert it.</summary>
    void DetachFindingEvent(ReviewFindingEvent evt);

    /// <summary>The run's iterations, read only.</summary>
    Task<List<ReviewIteration>> IterationsAsync(Guid runId, CancellationToken ct);

    /// <summary>The run's findings with their events, tracked.</summary>
    Task<List<ReviewFinding>> FindingsWithEventsTrackedAsync(Guid runId, CancellationToken ct);

    /// <summary>The run's findings that have no external comment id yet, tracked.</summary>
    Task<List<ReviewFinding>> FindingsWithoutExternalCommentTrackedAsync(Guid runId, CancellationToken ct);

    /// <summary>The named revision, or null. Untracked.</summary>
    Task<ReviewRevisionDetail?> FindRevisionDetailAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// The newest saved instance revision, or the repository revision when <paramref name="repositoryKey"/> is set
    /// (repository first). <paramref name="includeGraph"/> loads the graph; otherwise it is null.
    /// </summary>
    Task<ReviewSavedRevision?> NewestSavedRevisionAsync(string? repositoryKey, bool includeGraph, CancellationToken ct);

    /// <summary>The newest unscoped revision whose name starts with <paramref name="prefix"/>, or null. Untracked.</summary>
    Task<ReviewRevisionHash?> NewestUnscopedByPrefixAsync(string prefix, CancellationToken ct);

    /// <summary>
    /// The unscoped revision of <paramref name="hash"/>, inserting <paramref name="graphJson"/> when it is new. A
    /// concurrent insert of the same hash returns that row; the new one is detached and any other failure throws.
    /// </summary>
    Task<Guid> EnsureUnscopedRevisionAsync(string name, string hash, string graphJson, DateTime createdAt, CancellationToken ct);

    /// <summary>The run's pinned revision, stamped policy and repository. Throws when the row is missing.</summary>
    Task<ReviewRunPolicyHeader> RunPolicyHeaderAsync(Guid runId, CancellationToken ct);

    /// <summary>Succeeded top-level executions of <paramref name="nodeIds"/> with output, untracked, newest iteration and sequence first.</summary>
    Task<List<ReviewNodeExecution>> PublishExecutionsAsync(Guid runId, IReadOnlyCollection<string> nodeIds, CancellationToken ct);

    /// <summary>The run's pinned workflow revision. Throws when the row is missing.</summary>
    Task<Guid?> WorkflowRevisionIdAsync(Guid runId, CancellationToken ct);

    /// <summary>Top-level executions of <paramref name="nodeIds"/> with output, untracked.</summary>
    Task<List<ReviewNodeExecution>> NodeExecutionsWithOutputAsync(Guid runId, IReadOnlyCollection<string> nodeIds, CancellationToken ct);

    /// <summary>The graphs of the revisions, untracked.</summary>
    Task<List<(Guid Id, string GraphJson)>> RevisionGraphsAsync(IReadOnlyCollection<Guid> revisionIds, CancellationToken ct);

    /// <summary>The gate, tracked. Throws when the row is missing, as <c>SingleAsync</c> did.</summary>
    Task<ReviewGate> GetGateTrackedAsync(Guid id, CancellationToken ct);

    /// <summary>The gate's committed status. Throws when the row is missing.</summary>
    Task<ReviewQueueItemStatus> GateStatusAsync(Guid gateId, CancellationToken ct);

    Task<List<ReviewOpenFindingCounts>> OpenFindingCountsAsync(IReadOnlyCollection<Guid> runIds, IReadOnlyCollection<ReviewFindingStatus> open, CancellationToken ct);

    Task<List<ReviewRunCostPart>> RunCostsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);

    Task<List<ReviewRunModel>> RunModelsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);

    /// <summary>Open (not Done) gates of the runs, untracked.</summary>
    Task<List<ReviewGate>> OpenGatesOfRunsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);

    /// <summary>
    /// CARD-2540 (GitHub #297): the active pauses (<see cref="ReviewPause"/>) of the pull requests in <paramref name="prs"/>, by
    /// repository identity and PR number, oldest first.
    /// </summary>
    Task<IReadOnlyList<ReviewTriggerOverride>> ActivePausesAsync(IReadOnlyCollection<(string RepositoryKey, int Pr)> prs, CancellationToken ct);

    /// <summary>
    /// Running nodes, and waiting fan-out nodes, of the runs, whose iteration is still the latest. Untracked.
    /// An empty list returns nothing.
    /// </summary>
    Task<List<ReviewNodeExecution>> LiveNodesAsync(IReadOnlyCollection<Guid> executingIds, CancellationToken ct);

    /// <summary>GitHub #285: the failed nodes of the runs (for a failed run's reason in the runs list). Untracked; an empty list returns nothing.</summary>
    Task<List<ReviewNodeExecution>> FailedNodesAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);

    /// <summary>The tasks, untracked, with their summed input tokens. An empty list returns nothing.</summary>
    Task<List<ReviewLiveTaskRow>> LiveTasksAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct);

    /// <summary>Learn signals of kind <paramref name="kind"/> on the findings that name an event, untracked.</summary>
    Task<List<ReviewLearnSignal>> LearnSignalsAsync(IReadOnlyCollection<Guid> findingIds, string kind, CancellationToken ct);

    /// <summary>The newest learn signal of the finding event, or null. Untracked.</summary>
    Task<Guid?> LatestLearnSignalIdAsync(Guid eventId, CancellationToken ct);

    /// <summary>CARD-2164: the overlay re-merge ledger's rows on this context.</summary>
    IReviewWorkflowOverlayStore OverlayStore { get; }

    /// <summary>GitHub #192: the learn-proposal merge reads on this context, for the <c>LearnProposal</c> gate decision.</summary>
    IReviewLearnMergeStore LearnMerges { get; }

    /// <summary>CARD-2410: the run's committed behind-head sha, untracked. Throws when the row is missing.</summary>
    Task<string?> RunBehindHeadShaAsync(Guid runId, CancellationToken ct);

    /// <summary>GitHub #297: records how many commits the run's behind head adds, while <paramref name="head"/> is still that head.</summary>
    Task<int> SetBehindCommitsAsync(Guid runId, string head, int commits, CancellationToken ct);

    /// <summary>GitHub #228: the run's open DisputedFindings gate, tracked, or null.</summary>
    Task<ReviewGate?> OpenDisputedFindingsGateTrackedAsync(Guid runId, CancellationToken ct);

    /// <summary>CARD-2410: the gate's committed reasons, untracked. Throws when the row is missing.</summary>
    Task<List<string>> GateReasonsAsync(Guid gateId, CancellationToken ct);

    /// <summary>The run's finding of <paramref name="key"/> with its events, tracked, or null.</summary>
    Task<ReviewFinding?> FindingWithEventsTrackedAsync(Guid runId, string key, CancellationToken ct);

    /// <summary>The run's findings of <paramref name="keys"/> with their events, tracked.</summary>
    Task<List<ReviewFinding>> FindingsWithEventsByKeysTrackedAsync(Guid runId, IReadOnlyCollection<string> keys, CancellationToken ct);

    /// <summary>
    /// GitHub #235: logins with an effective membership (a manual include, else a synced row with no override) of a
    /// team whose lower-cased key is in <paramref name="lowerTeamKeys"/>. Untracked.
    /// </summary>
    Task<List<string>> EffectiveTeamMemberLoginsAsync(IReadOnlyCollection<string> lowerTeamKeys, CancellationToken ct);

    /// <summary>GitHub #226: recipients of open asks of <paramref name="subjectKind"/> on the gates, untracked.</summary>
    Task<List<ReviewGateAskRecipient>> OpenGateAskRecipientsAsync(string subjectKind, IReadOnlyCollection<string> gateIds, CancellationToken ct);
}
