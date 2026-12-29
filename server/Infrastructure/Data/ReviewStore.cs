using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9: <see cref="IReviewStore"/> over the caller's <see cref="AppDbContext"/>. The queries are the
/// ones <c>ReviewReadScope</c> and its consumers composed on its <see cref="IQueryable{T}"/>s; the scope filter is
/// still a subquery inside each statement.
/// </summary>
public sealed class ReviewStore(AppDbContext db) : IReviewStore
{
    private IQueryable<ReviewRun> ScopedRuns(ReviewRunScope scope)
    {
        var runs = db.ReviewRuns.AsQueryable();
        if (scope.RepositoryKeys is not { } grants)
            return runs;

        var keys = grants.ToArray();
        return runs.Where(run => run.Subject.Host == ReviewHost.GitHub && run.Subject.ProviderRepositoryKey != null
            && keys.Contains(run.Subject.ProviderRepositoryKey));
    }

    public Task<List<ReviewQueuedRun>> QueuedRunsAsync(CancellationToken ct) =>
        ReviewWorkflowExecutorStore.InClaimOrder(db.ReviewRuns.AsNoTracking()
                .Where(r => r.Status == ReviewRunStatus.Queued && r.Iterations.Any(i => i.HeadSha != null)))
            .Select(r => new ReviewQueuedRun(r.Id, r.DryRun || r.EvalId != null))
            .Take(IReviewStore.MaxQueuedRuns)
            .ToListAsync(ct);

    private IQueryable<ReviewRun> Runs(ReviewRunScope scope, bool tracked = false)
    {
        var runs = ScopedRuns(scope);
        return tracked ? runs.AsTracking() : runs.AsNoTracking();
    }

    // A tracking annotation in a subquery can change tracking for the outer EF query.
    private IQueryable<Guid> RunIds(ReviewRunScope scope) => ScopedRuns(scope).Select(run => run.Id);

    public Task<bool> RunVisibleAsync(ReviewRunScope scope, Guid runId, CancellationToken ct) =>
        Runs(scope).AnyAsync(run => run.Id == runId, ct);

    public async Task<IReadOnlyList<ReviewPendingRoundRow>> PendingRoundsAsync(CancellationToken ct) =>
        await db.ReviewRuns.AsNoTracking()
            .Where(r => r.PendingRoundDueAt != null && r.PendingRoundHead != null && r.Status != ReviewRunStatus.Merged
                        && r.Status != ReviewRunStatus.Closed && r.Status != ReviewRunStatus.SkippedBudget)
            .OrderBy(r => r.PendingRoundDueAt)
            .Select(r => new ReviewPendingRoundRow(r.Id, r.PendingRoundHead!, r.PendingRoundDueAt!.Value, r.PendingRoundPushes))
            .ToListAsync(ct);

    public async Task<IReadOnlyList<Guid>> AwaitingChecksRunIdsAsync(CancellationToken ct) =>
        await db.ReviewRuns.AsNoTracking().Where(r => r.Status == ReviewRunStatus.AwaitingChecks).OrderBy(r => r.Id).Select(r => r.Id)
            .ToListAsync(ct);

    public Task<ReviewRun?> FindRunAsync(ReviewRunScope scope, Guid runId, ReviewRunGraph graph, bool tracked, CancellationToken ct)
    {
        var runs = Runs(scope, tracked);
        runs = graph switch
        {
            ReviewRunGraph.Run => runs,
            ReviewRunGraph.Subject => runs.Include(r => r.Subject),
            ReviewRunGraph.Walk => runs.Include(r => r.Subject).Include(r => r.Iterations).Include(r => r.Nodes).AsSplitQuery(),
            ReviewRunGraph.Detail => runs.Include(r => r.Subject).Include(r => r.Iterations).Include(r => r.Nodes)
                .Include(r => r.Gates).ThenInclude(g => g.Passes).AsSplitQuery(),
            _ => throw new ArgumentOutOfRangeException(nameof(graph), graph, null),
        };
        return runs.SingleOrDefaultAsync(r => r.Id == runId, ct);
    }

    public Task<List<ReviewRun>> ListRunsAsync(ReviewRunScope scope, ReviewRunFilter filter, CancellationToken ct) =>
        Filtered(Runs(scope).Include(r => r.Subject).AsQueryable(), filter).OrderByDescending(r => r.UpdatedAt).ToListAsync(ct);

    public Task<int> CountRunsAsync(ReviewRunScope scope, ReviewRunFilter filter, CancellationToken ct) =>
        Filtered(Runs(scope), filter).CountAsync(ct);

    private static IQueryable<ReviewRun> Filtered(IQueryable<ReviewRun> query, ReviewRunFilter filter)
    {
        if (filter.Statuses is { Count: > 0 } statuses)
        {
            var list = statuses.Distinct().ToArray();
            query = query.Where(r => list.Contains(r.Status));
        }
        if (filter.Activity is { } activity)
            query = query.Where(ReviewRunActivityRule.For(activity, filter.FailedActiveSince ?? DateTime.MinValue));
        if (filter.Gate is { } kind)
            query = query.Where(r => r.Gates.Any(g => g.Status != ReviewQueueItemStatus.Done && g.Kind == kind));
        if (filter.Status is { } s)
            query = query.Where(r => r.Status == s);
        if (filter.Stage is { } st)
            query = query.Where(r => r.Stage == st);
        // GitHub #165: eval labels.
        if (filter.Eval is { Any: true } eval)
        {
            query = query.Where(r => r.EvalId != null);
            var (evalId, suite, evalCase, variant) = (eval.EvalId?.Trim(), eval.Suite?.Trim(), eval.Case?.Trim(), eval.Variant?.Trim());
            if (!string.IsNullOrEmpty(evalId))
                query = query.Where(r => r.EvalId == evalId);
            if (!string.IsNullOrEmpty(suite))
                query = query.Where(r => r.EvalSuite == suite);
            if (!string.IsNullOrEmpty(evalCase))
                query = query.Where(r => r.EvalCase == evalCase);
            if (!string.IsNullOrEmpty(variant))
                query = query.Where(r => r.EvalVariant == variant);
        }
        if (!string.IsNullOrWhiteSpace(filter.Repo))
        {
            var repo = filter.Repo;
            query = query.Where(r => r.Subject.Repo == repo);
        }
        if (!string.IsNullOrWhiteSpace(filter.Author))
        {
            var author = filter.Author.Trim().TrimStart('@').Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            query = query.Where(r => EF.Functions.ILike(r.Subject.AuthorLogin, author, "\\"));
        }
        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var q = filter.Search;
            var pattern = "%" + q.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            var number = int.TryParse(q.Trim().TrimStart('#'), out var n) ? n : (int?)null;
            query = query.Where(r => EF.Functions.ILike(r.Subject.Title, pattern, "\\")
                || EF.Functions.ILike(r.Subject.Repo, pattern, "\\")
                || EF.Functions.ILike(r.Subject.AuthorLogin, pattern, "\\")
                || (number != null && r.Subject.PrNumber == number));
        }

        return query;
    }

    public Task<List<ReviewRun>> RunsAsync(ReviewRunScope scope, IReadOnlyCollection<Guid> runIds, CancellationToken ct) =>
        Runs(scope).Include(r => r.Subject).Where(r => runIds.Contains(r.Id)).OrderByDescending(r => r.UpdatedAt).ToListAsync(ct);

    public Task<ReviewRunHeader?> RunHeaderAsync(ReviewRunScope scope, Guid runId, CancellationToken ct) =>
        Runs(scope).Where(r => r.Id == runId)
            .Select(r => new ReviewRunHeader(r.Subject.Host, r.Subject.Repo, r.Subject.AuthorLogin, r.WorkflowRevisionId))
            .SingleOrDefaultAsync(ct);

    public Task<List<ReviewFinding>> FindingsAsync(ReviewRunScope scope, Guid runId, ReviewFindingStatus? status, CancellationToken ct)
    {
        var runIds = RunIds(scope);
        var query = db.ReviewFindings.AsNoTracking().Include(f => f.Events)
            .Where(f => f.RunId == runId && runIds.Contains(f.RunId));
        if (status is { } s)
            query = query.Where(f => f.Status == s);
        return query.ToListAsync(ct);
    }

    public Task<ReviewFinding?> FindFindingAsync(ReviewRunScope scope, Guid findingId, CancellationToken ct)
    {
        var runIds = RunIds(scope);
        return db.ReviewFindings.Where(f => runIds.Contains(f.RunId)).Include(f => f.Events)
            .SingleOrDefaultAsync(f => f.Id == findingId, ct);
    }

    public Task<Dictionary<Guid, ReviewFinding>> FindFindingsAsync(ReviewRunScope scope, IReadOnlyCollection<Guid> findingIds,
        CancellationToken ct)
    {
        var runIds = RunIds(scope);
        return db.ReviewFindings.Where(f => findingIds.Contains(f.Id) && runIds.Contains(f.RunId))
            .Include(f => f.Events).ToDictionaryAsync(f => f.Id, ct);
    }

    public Task<List<ReviewGate>> OpenGatesAsync(ReviewRunScope scope, ReviewGateQueue queue, string me,
        IReadOnlyCollection<string> teams, CancellationToken ct)
    {
        var runIdsInScope = RunIds(scope);
        var teamKeys = teams.ToList();
        var query = db.ReviewGates.AsNoTracking().Include(g => g.Passes)
            .Where(g => g.Status != ReviewQueueItemStatus.Done && runIdsInScope.Contains(g.RunId));
        query = queue switch
        {
            ReviewGateQueue.Mine => query.Where(g => (g.AssigneeLogin != null && g.AssigneeLogin.ToLower() == me)
                || (g.AssigneeLogin == null && g.TeamKey != null && teamKeys.Contains(g.TeamKey))),
            ReviewGateQueue.Teams => teamKeys.Count > 0
                ? query.Where(g => g.TeamKey != null && teamKeys.Contains(g.TeamKey))
                : query.Where(g => g.TeamKey != null),
            _ => query,
        };
        return query.OrderBy(g => g.OpenedAt).ToListAsync(ct);
    }

    public Task<ReviewGate?> FindGateAsync(ReviewRunScope scope, Guid gateId, CancellationToken ct)
    {
        var runIds = RunIds(scope);
        return db.ReviewGates.Where(g => runIds.Contains(g.RunId)).Include(g => g.Passes)
            .SingleOrDefaultAsync(g => g.Id == gateId, ct);
    }

    public async Task<ReviewKpiTotals> KpisAsync(ReviewRunScope scope, DateTime since,
        IReadOnlyCollection<ReviewRunStatus> activeStatuses, IReadOnlyCollection<ReviewFindingStatus> acceptedStatuses,
        CancellationToken ct)
    {
        var active = activeStatuses.ToArray();
        var accepted = acceptedStatuses.ToArray();
        var runs = Runs(scope);
        var runIds = runs.Select(r => r.Id);
        var nodes = db.ReviewNodeExecutions.AsNoTracking().Where(n => runIds.Contains(n.RunId));
        var inReview = await runs.CountAsync(r => active.Contains(r.Status), ct);
        var waitingOnHumans = await runs.CountAsync(r => r.Status == ReviewRunStatus.AtGate || r.WaitingOn == ReviewWaitingOn.Humans, ct);
        var averageRounds = await runs.AverageAsync(r => (double?)r.Round, ct) ?? 0;
        var costToday = await nodes.Where(n => (n.CompletedAt ?? n.StartedAt) >= since).SumAsync(n => n.CostUsd, ct);
        // GitHub #214: over the executions, the reviewer fan-out items included (as the run API counts each run).
        var totalCost = await nodes.SumAsync(n => n.CostUsd, ct);
        var acceptedCount = await db.ReviewFindings.CountAsync(f => runIds.Contains(f.RunId) && accepted.Contains(f.Status), ct);
        var usage = await nodes
            .Where(n => n.Model != null)
            .GroupBy(n => new { n.Model, n.Provider, n.Transport })
            .Select(g => new { g.Key.Model, g.Key.Provider, g.Key.Transport, Calls = g.Count(), Cost = g.Sum(n => n.CostUsd) })
            .ToListAsync(ct);
        return new ReviewKpiTotals(inReview, waitingOnHumans, averageRounds, costToday, totalCost, acceptedCount,
            usage.Select(u => new ReviewModelUsage(u.Model!, u.Provider, u.Transport, u.Calls, u.Cost)).ToList());
    }

    public Task<string?> ExecutionSummaryWindowAsync(ReviewRunScope scope, Guid runId, Guid executionId, int offset, int length,
        CancellationToken ct)
    {
        var runIds = RunIds(scope);
        return db.ReviewNodeExecutions.AsNoTracking()
            .Where(execution => execution.Id == executionId && execution.RunId == runId && runIds.Contains(execution.RunId))
            .Select(execution => execution.Summary!.Substring(offset, length))
            .SingleOrDefaultAsync(ct);
    }

    public Task<ReviewExecutionRef?> FindExecutionAsync(ReviewRunScope scope, Guid runId, Guid executionId, CancellationToken ct)
    {
        var runIds = RunIds(scope);
        return (from execution in db.ReviewNodeExecutions.AsNoTracking()
                join run in db.ReviewRuns on execution.RunId equals run.Id
                where execution.Id == executionId && execution.RunId == runId && runIds.Contains(execution.RunId)
                select new ReviewExecutionRef(execution.Id, execution.RunId, execution.Iteration, execution.Kind,
                    execution.ItemKey, execution.Transport, execution.OutputJson,
                    new ReviewArtifactLocation(run.Id, execution.Id, execution.Iteration, execution.StartedAt,
                        run.StartedAt, run.Subject.Repo, run.Subject.PrNumber, execution.NodeId, execution.ItemKey)))
            .SingleOrDefaultAsync(ct);
    }

    public Task<bool> ContextPackExistsAsync(Guid runId, int iteration, string group, CancellationToken ct) =>
        db.ReviewContextPacks.AnyAsync(pack => pack.RunId == runId && pack.Iteration == iteration && pack.GroupKey == group, ct);

    private IQueryable<AgentTask> ReviewerTasks(Guid runId, Guid executionId) => db.AgentTasks.AsNoTracking()
        .Where(task => task.ReviewerRunId == runId && task.ReviewerNodeId == executionId);

    public Task<Dictionary<Guid, bool>> ReviewerTaskAnswersAsync(Guid runId, Guid executionId, IReadOnlyCollection<Guid> taskIds,
        CancellationToken ct) =>
        ReviewerTasks(runId, executionId).Where(task => taskIds.Contains(task.Id))
            .ToDictionaryAsync(task => task.Id, task => task.Result != null || task.ResultFilePath != null, ct);

    public Task<ReviewerTaskText?> ReviewerTaskAsync(Guid runId, Guid executionId, Guid taskId, CancellationToken ct) =>
        ReviewerTasks(runId, executionId).Where(task => task.Id == taskId)
            .Select(task => new ReviewerTaskText(task.Id, task.Status, task.Goal, task.Result, task.ResultFilePath))
            .SingleOrDefaultAsync(ct);

    public Task<List<Guid>> ReviewerTaskIdsAsync(ReviewRunScope scope, Guid? taskId, string? idPrefix, int take, CancellationToken ct)
    {
        var runIds = RunIds(scope);
        var tasks = db.AgentTasks.AsNoTracking()
            .Where(task => task.ReviewerRunId != null && runIds.Contains(task.ReviewerRunId.Value));
        if (taskId is { } full)
            tasks = tasks.Where(task => task.Id == full);
        else if (idPrefix is { } prefix)
            tasks = tasks.Where(task => task.Id.ToString().StartsWith(prefix));
        return tasks.Select(task => task.Id).Take(take).ToListAsync(ct);
    }

    public async Task<List<ReviewerSessionTranscript>> ReviewerSessionsAsync(ReviewRunScope scope, Guid runId, int maxTasks,
        int maxRowsPerSession, CancellationToken ct, bool includeText = false)
    {
        // The same grant as the run read: the run must pass the scope filter inside the statement.
        var runIds = RunIds(scope);
        var tasks = await (
                from task in db.AgentTasks.AsNoTracking()
                join session in db.AgentSessions.AsNoTracking() on task.AgentSessionId equals (Guid?)session.Id
                where task.ReviewerRunId == runId && task.ReviewerNodeId != null && runIds.Contains(runId)
                orderby task.ReviewerNodeId, task.ReviewerAttempt, task.Id
                select new
                {
                    task.Id, NodeId = task.ReviewerNodeId!.Value, task.ReviewerAttempt, SessionId = session.Id, session.AgentKind,
                    task.CreatedAt, task.DispatchedAt, task.CompletedAt,
                })
            .Take(Math.Max(0, maxTasks)).ToListAsync(ct);

        var result = new List<ReviewerSessionTranscript>(tasks.Count);
        var rowCap = Math.Max(0, maxRowsPerSession);
        foreach (var task in tasks)
        {
            // Windowed to the task, so a pooled session's earlier or later tasks never appear.
            var windowStart = task.DispatchedAt ?? task.CreatedAt;
            var entries = db.TranscriptEntries.AsNoTracking()
                .Where(t => t.AgentSessionId == task.SessionId && (t.Timestamp ?? t.CreatedAt) >= windowStart);
            if (task.CompletedAt is { } to)
                entries = entries.Where(t => (t.Timestamp ?? t.CreatedAt) <= to);
            var rows = await entries.OrderBy(t => t.Sequence).Take(rowCap + 1)
                .Select(t => new ReviewerTranscriptRow(
                    t.Sequence, t.Kind, t.Timestamp ?? t.CreatedAt, t.Uuid, t.ApiCallId, t.Model, t.StopReason,
                    t.ToolName, t.ToolUseId, t.ToolIsError,
                    t.Kind == TranscriptKinds.ToolCall ? t.ToolInput : null,
                    t.Text == null ? 0 : t.Text.Length,
                    t.Kind == TranscriptKinds.CompactBoundary ? t.Text : null,
                    t.InputTokens, t.OutputTokens, t.CacheReadTokens, t.CacheCreationTokens,
                    t.IsApiError, t.ApiErrorClass, t.ApiErrorStatus, includeText ? t.Text : null))
                .ToListAsync(ct);
            var truncated = rows.Count > rowCap;
            if (truncated)
                rows.RemoveRange(rowCap, rows.Count - rowCap);
            result.Add(new ReviewerSessionTranscript(task.NodeId, task.Id, task.ReviewerAttempt ?? 1, task.SessionId, task.AgentKind,
                task.CompletedAt is not null, task.CompletedAt, rows, truncated));
        }
        return result;
    }

    public Task<string?> ContextPackAsync(ReviewRunScope scope, Guid runId, int iteration, string group, CancellationToken ct)
    {
        var packs = db.ReviewContextPacks.AsNoTracking()
            .Where(pack => pack.RunId == runId && pack.Iteration == iteration && pack.GroupKey == group);
        if (!scope.IsInstance)
        {
            var runIds = RunIds(scope);
            packs = packs.Where(pack => runIds.Contains(pack.RunId));
        }
        return packs.Select(pack => pack.Content).SingleOrDefaultAsync(ct);
    }

    public async Task<string?> TaskContextPackAsync(string tokenHash, Guid runId, int iteration, string group, int maxAttempts,
        CancellationToken ct)
    {
        var activeBindings =
            from task in db.AgentTasks.AsNoTracking()
            join node in db.ReviewNodeExecutions on task.ReviewerNodeId equals (Guid?)node.Id
            join run in db.ReviewRuns on node.RunId equals run.Id
            where task.TokenHash == tokenHash
                && (task.Status == AgentTaskStatus.Dispatched || task.Status == AgentTaskStatus.Working)
                && task.ReviewerRunId == run.Id
                && task.ReviewerAttempt >= 1 && task.ReviewerAttempt <= maxAttempts
                && node.Kind == ReviewNodeKind.Agent && node.ItemKey != null
                && (node.Status == ReviewNodeStatus.Running || node.Status == ReviewNodeStatus.Waiting)
                && node.Iteration == run.Iterations.Max(current => (int?)current.Iteration)
                && run.Status != ReviewRunStatus.Closed && run.Status != ReviewRunStatus.Merged
                && run.Status != ReviewRunStatus.SkippedBudget
                && db.AgentSessions.Any(session => session.Id == task.AgentSessionId && session.Status == SessionStatus.Running)
            select new { TaskId = task.Id, NodeId = node.Id, RunId = run.Id, node.Iteration, GroupKey = node.ItemKey };

        // Resolve the credential's own binding before using any coordinates supplied by the caller.
        var binding = await activeBindings.SingleOrDefaultAsync(ct);
        if (binding is null || binding.RunId != runId || binding.Iteration != iteration
            || !string.Equals(binding.GroupKey, group, StringComparison.Ordinal))
            return null;

        return await db.ReviewContextPacks.AsNoTracking()
            .Where(pack => pack.RunId == binding.RunId && pack.Iteration == binding.Iteration && pack.GroupKey == binding.GroupKey
                && activeBindings.Any(active => active.TaskId == binding.TaskId && active.NodeId == binding.NodeId
                    && active.RunId == pack.RunId && active.Iteration == pack.Iteration && active.GroupKey == pack.GroupKey))
            .Select(pack => pack.Content).SingleOrDefaultAsync(ct);
    }

    public Task<string?> PinnedGraphJsonAsync(Guid id, CancellationToken ct) =>
        db.ReviewWorkflowRevisions.AsNoTracking()
            .Where(revision => revision.Id == id).Select(revision => revision.GraphJson).SingleOrDefaultAsync(ct);

    public Task<ReviewWorkflowRevision?> FindRevisionAsync(ReviewRunScope scope, Guid revisionId, CancellationToken ct)
    {
        var revisions = db.ReviewWorkflowRevisions.AsNoTracking().Where(revision => revision.Id == revisionId);
        if (!scope.IsInstance)
        {
            // An immutable revision can be referenced from several repositories. A saved one is also
            // readable at the instance scope and on its granted repository (GH-62 S2).
            var runs = Runs(scope);
            var keys = scope.RepositoryKeys!.ToArray();
            revisions = revisions.Where(revision => runs.Any(run => run.WorkflowRevisionId == revision.Id)
                || revision.Scope == ReviewWorkflowScope.Instance
                || (revision.Scope == ReviewWorkflowScope.Repository && keys.Contains(revision.RepositoryKey)));
        }

        return revisions.SingleOrDefaultAsync(ct);
    }
}
