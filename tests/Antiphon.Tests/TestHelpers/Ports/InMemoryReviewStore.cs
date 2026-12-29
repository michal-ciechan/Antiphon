using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9: in-memory <see cref="IReviewStore"/>. A run is stored as its object graph (subject, iterations,
/// nodes, gates and passes); findings, context packs, revisions, agent tasks and sessions are flat lists. Reads
/// return the stored instances whether or not they are tracked, so a caller that mutates an untracked read would
/// change the store: the ported read services never do, and <c>ReviewService</c> (which mutates tracked reads and
/// saves) still runs on Postgres. The search filter compares case-insensitively (ordinal), as <c>ILIKE</c> does for
/// ASCII; the summary window counts Unicode scalars, as PostgreSQL <c>substr</c> does.
/// </summary>
internal sealed class InMemoryReviewStore : IReviewStore
{
    public List<ReviewRun> Runs { get; } = [];
    public List<ReviewFinding> Findings { get; } = [];
    public List<ReviewContextPack> Packs { get; } = [];
    public List<ReviewWorkflowRevision> Revisions { get; } = [];
    public List<AgentTask> Tasks { get; } = [];
    public List<AgentSession> Sessions { get; } = [];
    public List<TranscriptEntry> Transcripts { get; } = [];

    private static bool InScope(ReviewRunScope scope, ReviewRun run) => scope.RepositoryKeys is not { } keys
        || (run.Subject.Host == ReviewHost.GitHub && run.Subject.ProviderRepositoryKey is { } key && keys.Contains(key));

    private IEnumerable<ReviewRun> Scoped(ReviewRunScope scope) => Runs.Where(run => InScope(scope, run));

    private bool RunInScope(ReviewRunScope scope, Guid runId) => Scoped(scope).Any(run => run.Id == runId);

    private IEnumerable<ReviewNodeExecution> Nodes => Runs.SelectMany(run => run.Nodes);

    private IEnumerable<ReviewGate> Gates => Runs.SelectMany(run => run.Gates);

    public Task<bool> RunVisibleAsync(ReviewRunScope scope, Guid runId, CancellationToken ct) =>
        Task.FromResult(RunInScope(scope, runId));

    public Task<ReviewRun?> FindRunAsync(ReviewRunScope scope, Guid runId, ReviewRunGraph graph, bool tracked, CancellationToken ct) =>
        Task.FromResult(Scoped(scope).SingleOrDefault(run => run.Id == runId));

    public Task<List<ReviewRun>> ListRunsAsync(ReviewRunScope scope, ReviewRunFilter filter, CancellationToken ct) =>
        Task.FromResult(Filtered(scope, filter).OrderByDescending(r => r.UpdatedAt).ToList());

    public Task<IReadOnlyList<ReviewPendingRoundRow>> PendingRoundsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ReviewPendingRoundRow>>(Runs
            .Where(r => r.PendingRoundDueAt is not null && r.PendingRoundHead is not null && !ReviewRunActivityRule.IsTerminal(r.Status))
            .OrderBy(r => r.PendingRoundDueAt)
            .Select(r => new ReviewPendingRoundRow(r.Id, r.PendingRoundHead!, r.PendingRoundDueAt!.Value, r.PendingRoundPushes)).ToList());

    public Task<IReadOnlyList<Guid>> AwaitingChecksRunIdsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Guid>>(Runs.Where(r => r.Status == ReviewRunStatus.AwaitingChecks).OrderBy(r => r.Id).Select(r => r.Id).ToList());

    public Task<int> CountRunsAsync(ReviewRunScope scope, ReviewRunFilter filter, CancellationToken ct) =>
        Task.FromResult(Filtered(scope, filter).Count());

    public Task<List<ReviewQueuedRun>> QueuedRunsAsync(CancellationToken ct) =>
        Task.FromResult(Runs.Where(r => r.Status == ReviewRunStatus.Queued && r.Iterations.Any(i => i.HeadSha != null))
            .OrderBy(r => r.DryRun || r.EvalId != null).ThenBy(r => r.UpdatedAt)
            .Select(r => new ReviewQueuedRun(r.Id, r.DryRun || r.EvalId != null)).Take(IReviewStore.MaxQueuedRuns).ToList());

    private IEnumerable<ReviewRun> Filtered(ReviewRunScope scope, ReviewRunFilter filter)
    {
        var runs = Scoped(scope);
        if (filter.Statuses is { Count: > 0 } statuses)
            runs = runs.Where(r => statuses.Contains(r.Status));
        if (filter.Activity is { } activity)
            runs = runs.Where(ReviewRunActivityRule.For(activity, filter.FailedActiveSince ?? DateTime.MinValue).Compile());
        if (filter.Gate is { } kind)
            runs = runs.Where(r => r.Gates.Any(g => g.Status != ReviewQueueItemStatus.Done && g.Kind == kind));
        if (filter.Status is { } status)
            runs = runs.Where(r => r.Status == status);
        if (filter.Stage is { } stage)
            runs = runs.Where(r => r.Stage == stage);
        if (!string.IsNullOrWhiteSpace(filter.Repo))
            runs = runs.Where(r => r.Subject.Repo == filter.Repo);
        if (filter.Eval is { Any: true } eval)
            runs = runs.Where(r => r.EvalId != null
                && (string.IsNullOrWhiteSpace(eval.EvalId) || r.EvalId == eval.EvalId.Trim())
                && (string.IsNullOrWhiteSpace(eval.Suite) || r.EvalSuite == eval.Suite.Trim())
                && (string.IsNullOrWhiteSpace(eval.Case) || r.EvalCase == eval.Case.Trim())
                && (string.IsNullOrWhiteSpace(eval.Variant) || r.EvalVariant == eval.Variant.Trim()));
        if (!string.IsNullOrWhiteSpace(filter.Author))
        {
            var author = filter.Author.Trim().TrimStart('@');
            runs = runs.Where(r => string.Equals(r.Subject.AuthorLogin, author, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var text = filter.Search.Trim();
            var number = int.TryParse(text.TrimStart('#'), out var n) ? n : (int?)null;
            bool Has(string value) => value.Contains(text, StringComparison.OrdinalIgnoreCase);
            runs = runs.Where(r => Has(r.Subject.Title) || Has(r.Subject.Repo) || Has(r.Subject.AuthorLogin)
                || (number != null && r.Subject.PrNumber == number));
        }

        return runs;
    }

    public Task<List<ReviewRun>> RunsAsync(ReviewRunScope scope, IReadOnlyCollection<Guid> runIds, CancellationToken ct) =>
        Task.FromResult(Scoped(scope).Where(r => runIds.Contains(r.Id)).OrderByDescending(r => r.UpdatedAt).ToList());

    public Task<ReviewRunHeader?> RunHeaderAsync(ReviewRunScope scope, Guid runId, CancellationToken ct) =>
        Task.FromResult(Scoped(scope).Where(r => r.Id == runId)
            .Select(r => new ReviewRunHeader(r.Subject.Host, r.Subject.Repo, r.Subject.AuthorLogin, r.WorkflowRevisionId))
            .SingleOrDefault());

    public Task<List<ReviewFinding>> FindingsAsync(ReviewRunScope scope, Guid runId, ReviewFindingStatus? status, CancellationToken ct) =>
        Task.FromResult(Findings.Where(f => f.RunId == runId && RunInScope(scope, f.RunId) && (status is null || f.Status == status))
            .ToList());

    public Task<ReviewFinding?> FindFindingAsync(ReviewRunScope scope, Guid findingId, CancellationToken ct) =>
        Task.FromResult(Findings.SingleOrDefault(f => f.Id == findingId && RunInScope(scope, f.RunId)));

    public Task<Dictionary<Guid, ReviewFinding>> FindFindingsAsync(ReviewRunScope scope, IReadOnlyCollection<Guid> findingIds,
        CancellationToken ct) =>
        Task.FromResult(Findings.Where(f => findingIds.Contains(f.Id) && RunInScope(scope, f.RunId)).ToDictionary(f => f.Id));

    public Task<List<ReviewGate>> OpenGatesAsync(ReviewRunScope scope, ReviewGateQueue queue, string me, IReadOnlyCollection<string> teams,
        CancellationToken ct)
    {
        var gates = Gates.Where(g => g.Status != ReviewQueueItemStatus.Done && RunInScope(scope, g.RunId));
        gates = queue switch
        {
            ReviewGateQueue.Mine => gates.Where(g => (g.AssigneeLogin != null && g.AssigneeLogin.ToLowerInvariant() == me)
                || (g.AssigneeLogin == null && g.TeamKey != null && teams.Contains(g.TeamKey))),
            ReviewGateQueue.Teams => teams.Count > 0
                ? gates.Where(g => g.TeamKey != null && teams.Contains(g.TeamKey))
                : gates.Where(g => g.TeamKey != null),
            _ => gates,
        };
        return Task.FromResult(gates.OrderBy(g => g.OpenedAt).ToList());
    }

    public Task<ReviewGate?> FindGateAsync(ReviewRunScope scope, Guid gateId, CancellationToken ct) =>
        Task.FromResult(Gates.SingleOrDefault(g => g.Id == gateId && RunInScope(scope, g.RunId)));

    public Task<ReviewKpiTotals> KpisAsync(ReviewRunScope scope, DateTime since, IReadOnlyCollection<ReviewRunStatus> activeStatuses,
        IReadOnlyCollection<ReviewFindingStatus> acceptedStatuses, CancellationToken ct)
    {
        var runs = Scoped(scope).ToList();
        var ids = runs.Select(r => r.Id).ToHashSet();
        var nodes = Nodes.Where(n => ids.Contains(n.RunId)).ToList();
        var usage = nodes.Where(n => n.Model != null)
            .GroupBy(n => (n.Model, n.Provider, n.Transport))
            .Select(g => new ReviewModelUsage(g.Key.Model!, g.Key.Provider, g.Key.Transport, g.Count(), g.Sum(n => n.CostUsd)))
            .ToList();
        return Task.FromResult(new ReviewKpiTotals(
            runs.Count(r => activeStatuses.Contains(r.Status)),
            runs.Count(r => r.Status == ReviewRunStatus.AtGate || r.WaitingOn == ReviewWaitingOn.Humans),
            runs.Count == 0 ? 0 : runs.Average(r => r.Round),
            nodes.Where(n => (n.CompletedAt ?? n.StartedAt) >= since).Sum(n => n.CostUsd),
            nodes.Sum(n => n.CostUsd),
            Findings.Count(f => ids.Contains(f.RunId) && acceptedStatuses.Contains(f.Status)),
            usage));
    }

    public Task<string?> ExecutionSummaryWindowAsync(ReviewRunScope scope, Guid runId, Guid executionId, int offset, int length,
        CancellationToken ct)
    {
        var node = Nodes.SingleOrDefault(n => n.Id == executionId && n.RunId == runId && RunInScope(scope, n.RunId));
        if (node?.Summary is not { } summary)
            return Task.FromResult<string?>(null);
        var runes = summary.EnumerateRunes().Skip(offset).Take(length);
        var window = new StringBuilder();
        foreach (var rune in runes)
            window.Append(rune.ToString());
        return Task.FromResult<string?>(window.ToString());
    }

    public Task<ReviewExecutionRef?> FindExecutionAsync(ReviewRunScope scope, Guid runId, Guid executionId, CancellationToken ct) =>
        Task.FromResult(Scoped(scope).Where(run => run.Id == runId)
            .SelectMany(run => run.Nodes.Where(n => n.Id == executionId)
                .Select(n => new ReviewExecutionRef(n.Id, n.RunId, n.Iteration, n.Kind, n.ItemKey, n.Transport, n.OutputJson,
                    ReviewArtifactLocation.For(run, n))))
            .SingleOrDefault());

    public Task<bool> ContextPackExistsAsync(Guid runId, int iteration, string group, CancellationToken ct) =>
        Task.FromResult(Packs.Any(p => p.RunId == runId && p.Iteration == iteration && p.GroupKey == group));

    private IEnumerable<AgentTask> ReviewerTasks(Guid runId, Guid executionId) =>
        Tasks.Where(t => t.ReviewerRunId == runId && t.ReviewerNodeId == executionId);

    public Task<Dictionary<Guid, bool>> ReviewerTaskAnswersAsync(Guid runId, Guid executionId, IReadOnlyCollection<Guid> taskIds,
        CancellationToken ct) =>
        Task.FromResult(ReviewerTasks(runId, executionId).Where(t => taskIds.Contains(t.Id))
            .ToDictionary(t => t.Id, t => t.Result != null || t.ResultFilePath != null));

    public Task<ReviewerTaskText?> ReviewerTaskAsync(Guid runId, Guid executionId, Guid taskId, CancellationToken ct) =>
        Task.FromResult(ReviewerTasks(runId, executionId).Where(t => t.Id == taskId)
            .Select(t => new ReviewerTaskText(t.Id, t.Status, t.Goal, t.Result, t.ResultFilePath)).SingleOrDefault());

    public Task<List<Guid>> ReviewerTaskIdsAsync(ReviewRunScope scope, Guid? taskId, string? idPrefix, int take, CancellationToken ct) =>
        Task.FromResult(Tasks
            .Where(t => t.ReviewerRunId is { } run && RunInScope(scope, run))
            .Where(t => taskId is { } full ? t.Id == full : idPrefix is null || t.Id.ToString().StartsWith(idPrefix, StringComparison.Ordinal))
            .Select(t => t.Id).Take(take).ToList());

    public Task<List<ReviewerSessionTranscript>> ReviewerSessionsAsync(ReviewRunScope scope, Guid runId, int maxTasks,
        int maxRowsPerSession, CancellationToken ct, bool includeText = false)
    {
        if (!RunInScope(scope, runId))
            return Task.FromResult(new List<ReviewerSessionTranscript>());
        var rowCap = Math.Max(0, maxRowsPerSession);
        var result =
            (from task in Tasks
             join session in Sessions on task.AgentSessionId equals (Guid?)session.Id
             where task.ReviewerRunId == runId && task.ReviewerNodeId != null
             orderby task.ReviewerNodeId, task.ReviewerAttempt, task.Id
             select (Task: task, Session: session))
            .Take(Math.Max(0, maxTasks))
            .Select(pair =>
            {
                var (task, session) = pair;
                var windowStart = task.DispatchedAt ?? task.CreatedAt;
                var rows = Transcripts
                    .Where(t => t.AgentSessionId == session.Id && (t.Timestamp ?? t.CreatedAt) >= windowStart
                        && (task.CompletedAt is not { } to || (t.Timestamp ?? t.CreatedAt) <= to))
                    .OrderBy(t => t.Sequence).Take(rowCap + 1).Select(t => ReviewerTranscriptRow.From(t, includeText)).ToList();
                var truncated = rows.Count > rowCap;
                if (truncated)
                    rows.RemoveRange(rowCap, rows.Count - rowCap);
                return new ReviewerSessionTranscript(task.ReviewerNodeId!.Value, task.Id, task.ReviewerAttempt ?? 1, session.Id,
                    session.AgentKind, task.CompletedAt is not null, task.CompletedAt, rows, truncated);
            })
            .ToList();
        return Task.FromResult(result);
    }

    public Task<string?> ContextPackAsync(ReviewRunScope scope, Guid runId, int iteration, string group, CancellationToken ct) =>
        Task.FromResult(Packs.Where(p => p.RunId == runId && p.Iteration == iteration && p.GroupKey == group && RunInScope(scope, p.RunId))
            .Select(p => p.Content).SingleOrDefault());

    public Task<string?> TaskContextPackAsync(string tokenHash, Guid runId, int iteration, string group, int maxAttempts, CancellationToken ct)
    {
        var bindings =
            (from task in Tasks
             join node in Nodes on task.ReviewerNodeId equals node.Id
             join run in Runs on node.RunId equals run.Id
             where task.TokenHash == tokenHash
                 && task.Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working
                 && task.ReviewerRunId == run.Id
                 && task.ReviewerAttempt >= 1 && task.ReviewerAttempt <= maxAttempts
                 && node.Kind == ReviewNodeKind.Agent && node.ItemKey != null
                 && node.Status is ReviewNodeStatus.Running or ReviewNodeStatus.Waiting
                 && node.Iteration == run.Iterations.Max(current => (int?)current.Iteration)
                 && run.Status is not (ReviewRunStatus.Closed or ReviewRunStatus.Merged or ReviewRunStatus.SkippedBudget)
                 && Sessions.Any(session => session.Id == task.AgentSessionId && session.Status == SessionStatus.Running)
             select (node.RunId, node.Iteration, GroupKey: node.ItemKey)).ToList();
        if (bindings.Count > 1)
            throw new InvalidOperationException("Sequence contains more than one element");
        if (bindings.Count == 0 || bindings[0].RunId != runId || bindings[0].Iteration != iteration
            || !string.Equals(bindings[0].GroupKey, group, StringComparison.Ordinal))
            return Task.FromResult<string?>(null);
        return Task.FromResult(Packs.Where(p => p.RunId == runId && p.Iteration == iteration && p.GroupKey == group)
            .Select(p => p.Content).SingleOrDefault());
    }

    public Task<string?> PinnedGraphJsonAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(Revisions.SingleOrDefault(r => r.Id == id)?.GraphJson);

    public Task<ReviewWorkflowRevision?> FindRevisionAsync(ReviewRunScope scope, Guid revisionId, CancellationToken ct)
    {
        var revision = Revisions.SingleOrDefault(r => r.Id == revisionId);
        if (revision is null || scope.RepositoryKeys is not { } keys)
            return Task.FromResult(revision);
        var visible = Scoped(scope).Any(run => run.WorkflowRevisionId == revision.Id)
            || revision.Scope == ReviewWorkflowScope.Instance
            || (revision.Scope == ReviewWorkflowScope.Repository && revision.RepositoryKey is { } key && keys.Contains(key));
        return Task.FromResult(visible ? revision : null);
    }
}
