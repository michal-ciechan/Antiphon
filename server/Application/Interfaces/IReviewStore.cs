using System.Linq.Expressions;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// The review runs a viewer may read: every run, or (GitHub sign-in) the GitHub runs whose subject's
/// provider repository key is one of <see cref="RepositoryKeys"/>. Null keys is the instance scope.
/// </summary>
public sealed record ReviewRunScope(IReadOnlyCollection<string>? RepositoryKeys)
{
    public static ReviewRunScope Instance { get; } = new((IReadOnlyCollection<string>?)null);

    public bool IsInstance => RepositoryKeys is null;
}

/// <summary>Pushes distinguishes A, B, A even when the maximum wait caps all three deadlines at the same instant.</summary>
public sealed record ReviewPendingRoundRow(Guid RunId, string Head, DateTime DueAt, int Pushes)
{
    // PostgreSQL stores the deadline at microsecond precision. A newly scheduled timer still has the original ticks.
    public bool Matches(ReviewRun run) =>
        run.PendingRoundDueAt is { } due && Matches(run.PendingRoundHead, due, run.PendingRoundPushes);

    public bool Matches(ReviewPendingRoundRow? other) =>
        other is not null && Matches(other.Head, other.DueAt, other.Pushes);

    private bool Matches(string? head, DateTime due, int pushes) =>
        pushes == Pushes && string.Equals(head, Head, StringComparison.OrdinalIgnoreCase)
        && due.Ticks / TimeSpan.TicksPerMicrosecond == DueAt.Ticks / TimeSpan.TicksPerMicrosecond;
}

/// <summary>What a run read loads with the run.</summary>
public enum ReviewRunGraph
{
    /// <summary>The run row only.</summary>
    Run,

    /// <summary>The run and its subject.</summary>
    Subject,

    /// <summary>The run, its subject, iterations and node executions (split query).</summary>
    Walk,

    /// <summary>As <see cref="Walk"/>, plus gates and their passes (split query).</summary>
    Detail,
}

/// <summary>
/// The run list filters; null or blank means no filter. <see cref="Search"/> matches title, repo, author (case-insensitive) or PR number.
/// GitHub #116: <see cref="Statuses"/> keeps runs with any of the listed statuses (null or empty: no filter), and
/// <see cref="Activity"/> keeps only active or only finished runs (<see cref="ReviewRunActivityRule"/>); a failed run is
/// active while its last update is at or after <see cref="FailedActiveSince"/>.
/// </summary>
public sealed record ReviewRunFilter(
    ReviewGateKind? Gate = null, ReviewRunStatus? Status = null, ReviewStage? Stage = null, string? Repo = null, string? Search = null,
    IReadOnlyCollection<ReviewRunStatus>? Statuses = null, ReviewRunActivity? Activity = null, DateTime? FailedActiveSince = null)
{
    /// <summary>GitHub #165: only the case runs of evals with these labels (each null: any).</summary>
    public ReviewRunEvalFilter? Eval { get; init; }

    /// <summary>GitHub #236: only runs whose PR author is this login (exact, case-insensitive); null or blank: any author.</summary>
    public string? Author { get; init; }
}

/// <summary>GitHub #165: the runs-list eval filters: an eval id, suite, case or variant (each null or blank: any).</summary>
/// <summary>GitHub #293: a queued run in claim order; <c>Background</c> for an eval or other dry run, which live runs go before.</summary>
public sealed record ReviewQueuedRun(Guid Id, bool Background);

public sealed record ReviewRunEvalFilter(string? EvalId = null, string? Suite = null, string? Case = null, string? Variant = null)
{
    public bool Any => !string.IsNullOrWhiteSpace(EvalId) || !string.IsNullOrWhiteSpace(Suite) || !string.IsNullOrWhiteSpace(Case)
        || !string.IsNullOrWhiteSpace(Variant);
}

/// <summary>GitHub #116: whether a run still needs attention on the runs list (active) or is history (finished).</summary>
public enum ReviewRunActivity
{
    Active,
    Finished,
}

/// <summary>
/// GitHub #116: the runs list's active/finished split. <c>Merged</c>, <c>Closed</c> (closed dry runs included) and
/// <c>SkippedBudget</c> are finished; <c>Failed</c> is active while its last update is at or after the window start
/// (<c>Review:RunsList:FailedActiveDays</c> before now), then finished; every other status is active. One expression, so the
/// database store and the in-memory test store agree, and Postgres can use the <c>(Status, UpdatedAt)</c> index.
/// A spend skip is finished the way a merge is: Refresh does not recheck it.
/// </summary>
public static class ReviewRunActivityRule
{
    /// <summary>Merged, closed, and spend-skipped. A failure is not terminal: Refresh may recheck it.</summary>
    public static bool IsTerminal(ReviewRunStatus status) =>
        status is ReviewRunStatus.Merged or ReviewRunStatus.Closed or ReviewRunStatus.SkippedBudget;

    public static Expression<Func<ReviewRun, bool>> Active(DateTime failedActiveSince) =>
        r => r.Status != ReviewRunStatus.Merged && r.Status != ReviewRunStatus.Closed && r.Status != ReviewRunStatus.SkippedBudget
            && (r.Status != ReviewRunStatus.Failed || r.UpdatedAt >= failedActiveSince);

    public static Expression<Func<ReviewRun, bool>> Finished(DateTime failedActiveSince) =>
        r => r.Status == ReviewRunStatus.Merged || r.Status == ReviewRunStatus.Closed || r.Status == ReviewRunStatus.SkippedBudget
            || (r.Status == ReviewRunStatus.Failed && r.UpdatedAt < failedActiveSince);

    public static Expression<Func<ReviewRun, bool>> For(ReviewRunActivity activity, DateTime failedActiveSince) =>
        activity == ReviewRunActivity.Active ? Active(failedActiveSince) : Finished(failedActiveSince);
}

/// <summary>The open-gate queue: every open gate, the viewer's (assigned to <c>Me</c>, or unassigned and owned by one of its teams), or team-owned ones.</summary>
public enum ReviewGateQueue
{
    All,
    Mine,
    Teams,
}

/// <summary>A run's subject coordinates and pinned workflow revision.</summary>
public sealed record ReviewRunHeader(ReviewHost Host, string Repo, string AuthorLogin, Guid? WorkflowRevisionId);

/// <summary>One node execution's identity and stored reviewer output, for the raw-artifact reads.</summary>
public sealed record ReviewExecutionRef(Guid Id, Guid RunId, int Iteration, ReviewNodeKind Kind, string? ItemKey,
    ReviewTransport? Transport, string? OutputJson, ReviewArtifactLocation Location);

/// <summary>A reviewer attempt's task: its brief (goal) and answer.</summary>
public sealed record ReviewerTaskText(Guid Id, AgentTaskStatus Status, string Goal, string? Result, string? ResultFilePath);

/// <summary>
/// GitHub #127: one session transcript row of a reviewer task, slimmed for the trace export. It keeps ids, kinds, times,
/// model, usage and tool coordinates; of the text it keeps only <see cref="TextChars"/>, a tool call's stored input
/// (already capped at 10,000 characters by the runner's normalizers, redacted before use) and a compaction boundary's
/// short marker text. <see cref="Time"/> is the record's own timestamp, else its ingestion time.
/// </summary>
public sealed record ReviewerTranscriptRow(
    long Sequence, string Kind, DateTime Time, string? Uuid, string? ApiCallId, string? Model, string? StopReason,
    string? ToolName, string? ToolUseId, bool? ToolIsError, string? ToolInput, int TextChars, string? BoundaryText,
    int? InputTokens, int? OutputTokens, int? CacheReadTokens, int? CacheCreationTokens,
    bool? IsApiError, string? ApiErrorClass, int? ApiErrorStatus, string? Text = null)
{
    /// <summary>The slim row of a stored entry, as the database store projects it.</summary>
    public static ReviewerTranscriptRow From(TranscriptEntry entry) => From(entry, includeText: false);

    /// <summary>
    /// GitHub #147: the slim row, and with <paramref name="includeText"/> also the row's full <see cref="Text"/>, for a trace
    /// export that asked for content.
    /// </summary>
    public static ReviewerTranscriptRow From(TranscriptEntry entry, bool includeText) => new(
        entry.Sequence, entry.Kind, entry.Timestamp ?? entry.CreatedAt, entry.Uuid, entry.ApiCallId, entry.Model, entry.StopReason,
        entry.ToolName, entry.ToolUseId, entry.ToolIsError,
        entry.Kind == TranscriptKinds.ToolCall ? entry.ToolInput : null,
        entry.Text?.Length ?? 0,
        entry.Kind == TranscriptKinds.CompactBoundary ? entry.Text : null,
        entry.InputTokens, entry.OutputTokens, entry.CacheReadTokens, entry.CacheCreationTokens,
        entry.IsApiError, entry.ApiErrorClass, entry.ApiErrorStatus, includeText ? entry.Text : null);
}

/// <summary>
/// GitHub #127: a reviewer task's session transcript, windowed to the task: rows from its dispatch (else its creation)
/// to its completion when it has one, so a pooled session's earlier or later tasks never appear.
/// <see cref="RowsTruncated"/> is true when the window held more rows than the store was asked for.
/// </summary>
public sealed record ReviewerSessionTranscript(
    Guid ExecutionId, Guid TaskId, int Attempt, Guid SessionId, AgentKind AgentKind, bool Finished, DateTime? CompletedAt,
    IReadOnlyList<ReviewerTranscriptRow> Rows, bool RowsTruncated);

/// <summary>Model usage across node executions.</summary>
public sealed record ReviewModelUsage(string Model, string? Provider, ReviewTransport? Transport, int Calls, decimal Cost);

/// <summary>The review KPI aggregates over one scope.</summary>
public sealed record ReviewKpiTotals(
    int InReview, int WaitingOnHumans, double AverageRounds, decimal CostToday, decimal TotalCost, int Accepted,
    IReadOnlyList<ReviewModelUsage> Usage);

/// <summary>
/// CARD-1729 Phase 9: the review engine's scoped reads (runs, findings, gates, executions, context packs,
/// workflow revisions) that <c>ReviewReadScope</c> used to hand out as <see cref="IQueryable{T}"/>s. Every
/// read takes the <see cref="ReviewRunScope"/> the caller resolved for its viewer, so the grant filter lives
/// in one place. Tracked reads return entities that the caller's unit of work saves; the EF store is built
/// over the caller's database context, so a tracked read and a later save share it.
/// </summary>
public interface IReviewStore
{
    /// <summary>Whether the run exists in scope.</summary>
    Task<bool> RunVisibleAsync(ReviewRunScope scope, Guid runId, CancellationToken ct);

    /// <summary>The run in scope with <paramref name="graph"/> loaded; tracked when <paramref name="tracked"/>.</summary>
    Task<ReviewRun?> FindRunAsync(ReviewRunScope scope, Guid runId, ReviewRunGraph graph, bool tracked, CancellationToken ct);

    /// <summary>GitHub #308: the unfinished runs with a pending (debounced) round, instance-wide, for the poller to re-arm at start.</summary>
    Task<IReadOnlyList<ReviewPendingRoundRow>> PendingRoundsAsync(CancellationToken ct);

    /// <summary>CARD-2535: the ids of the runs waiting on checks (<c>AwaitingChecks</c>), instance-wide, ordered by id.</summary>
    Task<IReadOnlyList<Guid>> AwaitingChecksRunIdsAsync(CancellationToken ct);

    /// <summary>The matching runs in scope with their subjects, untracked, most recently updated first.</summary>
    Task<List<ReviewRun>> ListRunsAsync(ReviewRunScope scope, ReviewRunFilter filter, CancellationToken ct);

    /// <summary>GitHub #116: how many runs in scope match the filter, without loading them.</summary>
    Task<int> CountRunsAsync(ReviewRunScope scope, ReviewRunFilter filter, CancellationToken ct);

    /// <summary>
    /// GitHub #293: the instance's queued runs in the order the review executor claims them (live runs first, then eval and other
    /// dry runs, each oldest update first; CARD-2524), whatever the viewer's scope: a position counts every run ahead. At most
    /// <see cref="MaxQueuedRuns"/>.
    /// </summary>
    Task<List<ReviewQueuedRun>> QueuedRunsAsync(CancellationToken ct);

    const int MaxQueuedRuns = 500;

    /// <summary>The named runs in scope with their subjects, untracked, most recently updated first.</summary>
    Task<List<ReviewRun>> RunsAsync(ReviewRunScope scope, IReadOnlyCollection<Guid> runIds, CancellationToken ct);

    /// <summary>The run's subject coordinates and pinned revision, or null when it is not in scope.</summary>
    Task<ReviewRunHeader?> RunHeaderAsync(ReviewRunScope scope, Guid runId, CancellationToken ct);

    /// <summary>The run's findings with their events, untracked, in no particular order.</summary>
    Task<List<ReviewFinding>> FindingsAsync(ReviewRunScope scope, Guid runId, ReviewFindingStatus? status, CancellationToken ct);

    /// <summary>The finding with its events, tracked, when its run is in scope.</summary>
    Task<ReviewFinding?> FindFindingAsync(ReviewRunScope scope, Guid findingId, CancellationToken ct);

    /// <summary>The named findings in scope with their events, tracked, by id.</summary>
    Task<Dictionary<Guid, ReviewFinding>> FindFindingsAsync(ReviewRunScope scope, IReadOnlyCollection<Guid> findingIds, CancellationToken ct);

    /// <summary>
    /// Open (not Done) gates in scope with their passes, untracked, oldest first. <paramref name="me"/> is
    /// compared lower-cased with the assignee; with no teams, <see cref="ReviewGateQueue.Teams"/> lists every team-owned gate.
    /// </summary>
    Task<List<ReviewGate>> OpenGatesAsync(ReviewRunScope scope, ReviewGateQueue queue, string me, IReadOnlyCollection<string> teams,
        CancellationToken ct);

    /// <summary>The gate with its passes, tracked, when its run is in scope.</summary>
    Task<ReviewGate?> FindGateAsync(ReviewRunScope scope, Guid gateId, CancellationToken ct);

    /// <summary>
    /// KPI aggregates over the runs in scope: runs with an <paramref name="activeStatuses"/> status, runs at a gate or
    /// waiting on humans, mean round, node cost since <paramref name="since"/>, run cost, findings with an
    /// <paramref name="acceptedStatuses"/> status, and per-model usage.
    /// </summary>
    Task<ReviewKpiTotals> KpisAsync(ReviewRunScope scope, DateTime since, IReadOnlyCollection<ReviewRunStatus> activeStatuses,
        IReadOnlyCollection<ReviewFindingStatus> acceptedStatuses, CancellationToken ct);

    /// <summary>
    /// <paramref name="length"/> Unicode scalars of the execution's summary from scalar <paramref name="offset"/>
    /// (PostgreSQL <c>substr</c>), or null when the execution is not in scope or has no summary.
    /// </summary>
    Task<string?> ExecutionSummaryWindowAsync(ReviewRunScope scope, Guid runId, Guid executionId, int offset, int length,
        CancellationToken ct);

    /// <summary>The execution of the run, when the run is in scope.</summary>
    Task<ReviewExecutionRef?> FindExecutionAsync(ReviewRunScope scope, Guid runId, Guid executionId, CancellationToken ct);

    /// <summary>Whether a context pack is stored for the run, iteration and group.</summary>
    Task<bool> ContextPackExistsAsync(Guid runId, int iteration, string group, CancellationToken ct);

    /// <summary>Of the execution's reviewer tasks named in <paramref name="taskIds"/>: whether each kept task has an answer.</summary>
    Task<Dictionary<Guid, bool>> ReviewerTaskAnswersAsync(Guid runId, Guid executionId, IReadOnlyCollection<Guid> taskIds,
        CancellationToken ct);

    /// <summary>The execution's reviewer task, or null when it is not kept.</summary>
    Task<ReviewerTaskText?> ReviewerTaskAsync(Guid runId, Guid executionId, Guid taskId, CancellationToken ct);

    /// <summary>
    /// Up to <paramref name="take"/> ids of reviewer tasks whose run is in scope, matching <paramref name="taskId"/>
    /// exactly or, without one, whose id text starts with the lower-case <paramref name="idPrefix"/>.
    /// </summary>
    Task<List<Guid>> ReviewerTaskIdsAsync(ReviewRunScope scope, Guid? taskId, string? idPrefix, int take, CancellationToken ct);

    /// <summary>
    /// GitHub #127: the session transcripts of the run's reviewer tasks (tasks whose reviewer run is
    /// <paramref name="runId"/> and that are bound to a session), when the run is in scope; empty otherwise. At most
    /// <paramref name="maxTasks"/> tasks (by execution, attempt and id) and <paramref name="maxRowsPerSession"/> rows each, in
    /// sequence order, each windowed to its task (see <see cref="ReviewerSessionTranscript"/>). GitHub #147:
    /// <paramref name="includeText"/> also loads each row's full text (<see cref="ReviewerTranscriptRow.Text"/>).
    /// </summary>
    Task<List<ReviewerSessionTranscript>> ReviewerSessionsAsync(ReviewRunScope scope, Guid runId, int maxTasks, int maxRowsPerSession,
        CancellationToken ct, bool includeText = false);

    /// <summary>The context pack's content when its run is in scope.</summary>
    Task<string?> ContextPackAsync(ReviewRunScope scope, Guid runId, int iteration, string group, CancellationToken ct);

    /// <summary>
    /// The pack bound to the task credential with <paramref name="tokenHash"/>: the task is dispatched or working,
    /// its attempt within 1..<paramref name="maxAttempts"/>, its agent node running or waiting on the run's latest
    /// iteration, the run open and the task's session running. The credential's own binding is resolved before the
    /// coordinates are compared, and a mismatch stops there (one query).
    /// </summary>
    Task<string?> TaskContextPackAsync(string tokenHash, Guid runId, int iteration, string group, int maxAttempts, CancellationToken ct);

    /// <summary>
    /// The workflow revision, untracked. Outside the instance scope it must be pinned by a run in scope, saved at the
    /// instance scope, or saved on one of the scope's repositories.
    /// </summary>
    Task<ReviewWorkflowRevision?> FindRevisionAsync(ReviewRunScope scope, Guid revisionId, CancellationToken ct);

    /// <summary>
    /// The graph of the workflow revision a run pinned, untracked and unscoped (the executor and the run services load the
    /// revision of a run they already hold), or null when there is no such revision.
    /// </summary>
    Task<string?> PinnedGraphJsonAsync(Guid id, CancellationToken ct);
}
