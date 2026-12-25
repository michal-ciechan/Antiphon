using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IReviewWorkflowExecutorStore"/> over the scope's context. Each query is the one
/// the executor ran, over a parameter of the name it captured (<c>staleBefore</c>, <c>runId</c>, <c>now</c>, <c>reason</c>,
/// <c>pending</c>, <c>walk</c>, <c>advanced</c>, <c>summary</c>, <c>run</c>), so its SQL and parameter names are unchanged;
/// the outbox capture still runs on this context, so its rows are saved with the change they record.
/// </summary>
public sealed class ReviewWorkflowExecutorStore(AppDbContext db) : IReviewWorkflowExecutorStore
{
    public IReviewCredentialSpendReader CredentialSpend { get; } = new ReviewCredentialSpendReader(db);

    /// <summary>Runs that are queued, or running under a lapsed lease. Parked and finished runs wait for an event.</summary>
    private static IQueryable<ReviewRun> Claimable(IQueryable<ReviewRun> runs, DateTime staleBefore) =>
        runs.Where(r => r.Status == ReviewRunStatus.Queued || (r.Status == ReviewRunStatus.Running && r.UpdatedAt < staleBefore));

    public Task<List<Guid>> ClaimableRunIdsAsync(DateTime staleBefore, CancellationToken ct) =>
        InClaimOrder(Claimable(db.ReviewRuns.AsNoTracking(), staleBefore).Where(r => r.Iterations.Any(i => i.HeadSha != null)))
            .Select(r => r.Id)
            .Take(IReviewWorkflowExecutorStore.MaxRunsPerPass)
            .ToListAsync(ct);

    /// <summary>
    /// CARD-2524: live runs first, then eval and other dry runs; each oldest update first. A queued live run is never walked after a
    /// queued eval run, nor left out of a pass that eval runs fill. GitHub #293: the runs list's queue positions read the same order.
    /// </summary>
    internal static IOrderedQueryable<ReviewRun> InClaimOrder(IQueryable<ReviewRun> runs) =>
        runs.OrderBy(r => r.DryRun || r.EvalId != null).ThenBy(r => r.UpdatedAt);

    public Task<int> ClaimAsync(Guid runId, Guid claimId, DateTime now, DateTime staleBefore, CancellationToken ct) =>
        Claimable(db.ReviewRuns, staleBefore).Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReviewRunStatus.Running)
                .SetProperty(r => r.UpdatedAt, now).SetProperty(r => r.ExecutorClaimId, (Guid?)claimId), ct);

    public Task<int> ClaimQueuedAsync(Guid runId, Guid claimId, DateTime now, DateTime staleBefore, CancellationToken ct) =>
        Claimable(db.ReviewRuns, staleBefore).Where(r => r.Id == runId).Where(r => r.Status == ReviewRunStatus.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReviewRunStatus.Running).SetProperty(r => r.UpdatedAt, now)
                .SetProperty(r => r.ExecutorClaimId, (Guid?)claimId), ct);

    public Task<int> ReclaimRunningAsync(Guid runId, Guid claimId, DateTime now, DateTime staleBefore, CancellationToken ct) =>
        Claimable(db.ReviewRuns, staleBefore).Where(r => r.Id == runId).Where(r => r.Status == ReviewRunStatus.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.UpdatedAt, now).SetProperty(r => r.ExecutorClaimId, (Guid?)claimId), ct);

    public Task<ReviewRunClaimState> ClaimStateAsync(Guid runId, CancellationToken ct) =>
        db.ReviewRuns.Where(r => r.Id == runId).Select(r => new ReviewRunClaimState
        {
            Status = r.Status, Stage = r.Stage, Round = r.Round, DryRun = r.DryRun,
            // Use the same frontier ordering as the walk, excluding reviewer children.
            ResumingPoll = r.Nodes
                .Where(n => n.ItemKey == null && !r.Iterations.Any(i => i.Iteration > n.Iteration))
                .OrderByDescending(n => n.Sequence)
                .ThenByDescending(n => n.StartedAt ?? DateTime.MaxValue)
                .Select(n => n.Kind == ReviewNodeKind.FanOut && n.Status == ReviewNodeStatus.Waiting)
                .FirstOrDefault(),
        }).SingleAsync(ct);

    public void EnqueueOutbox(Guid runId, string type, object data) => ReviewOutboxCapture.Enqueue(db, runId, type, data);

    public Task<int> FailRunningNodesAsync(Guid runId, string reason, DateTime now, bool emitEvents, CancellationToken ct)
    {
        var running = db.ReviewNodeExecutions.Where(n => n.RunId == runId && n.Status == ReviewNodeStatus.Running);
        return ReviewOutboxCapture.UpdateNodesAsync(db, running, emitEvents,
            nodes => nodes.ExecuteUpdateAsync(update => update.SetProperty(n => n.Status, ReviewNodeStatus.Failed)
                .SetProperty(n => n.Summary, reason).SetProperty(n => n.CompletedAt, now), ct), ct);
    }

    public Task<ReviewRun?> TrackedOpenRunAsync(Guid runId, CancellationToken ct) =>
        db.ReviewRuns.SingleOrDefaultAsync(r => r.Id == runId
            && r.Status != ReviewRunStatus.Closed && r.Status != ReviewRunStatus.Merged, ct);

    public Task<ReviewRun> TrackedWalkRunAsync(Guid runId, CancellationToken ct) =>
        db.ReviewRuns.Include(r => r.Subject).Include(r => r.Iterations).Include(r => r.Nodes)
            .AsSplitQuery().SingleAsync(r => r.Id == runId, ct);

    public void AddIteration(ReviewIteration iteration) => db.ReviewIterations.Add(iteration);

    public Task<ReviewPendingRevisionRow?> PendingRevisionAsync(Guid pending, CancellationToken ct) =>
        db.ReviewWorkflowRevisions.AsNoTracking().Where(w => w.Id == pending)
            .Select(w => new ReviewPendingRevisionRow { Id = w.Id, Name = w.Name, Hash = w.Hash }).FirstOrDefaultAsync(ct);

    public Task<ReviewRunProgressRow> RunProgressAsync(ReviewWalkKey walk, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking().Where(r => r.Id == walk.Run.Id)
            .Select(r => new ReviewRunProgressRow { Status = r.Status, Latest = r.Iterations.Max(i => i.Iteration) })
            .SingleAsync(ct);

    public Task<int> RetireNodesAsync(ReviewWalkKey walk, bool advanced, string summary, DateTime now, bool emitEvents, CancellationToken ct)
    {
        var retiring = db.ReviewNodeExecutions
            .Where(node => node.RunId == walk.Run.Id && node.Iteration == walk.Iteration.Iteration
                && (node.Status == ReviewNodeStatus.Running
                    || advanced && node.Kind == ReviewNodeKind.Agent && node.ItemKey != null
                    && (node.Status == ReviewNodeStatus.Pending || node.Status == ReviewNodeStatus.Waiting)));
        return ReviewOutboxCapture.UpdateNodesAsync(db, retiring, emitEvents,
            nodes => nodes.ExecuteUpdateAsync(update => update
                .SetProperty(node => node.Status, ReviewNodeStatus.Skipped)
                .SetProperty(node => node.Outcome, node => advanced && node.Kind == ReviewNodeKind.Agent && node.ItemKey != null
                    ? ReviewNodeExecution.SupersededOutcome : node.Outcome)
                .SetProperty(node => node.CompletedAt, now)
                .SetProperty(node => node.Summary, summary), ct), ct);
    }

    public Task<int> ResumeRunningNodesAsync(ReviewWalkKey walk, string summary, bool emitEvents, CancellationToken ct)
    {
        var running = db.ReviewNodeExecutions.Where(node => node.RunId == walk.Run.Id && node.Iteration == walk.Iteration.Iteration
            && node.ItemKey == null && node.Status == ReviewNodeStatus.Running);
        return ReviewOutboxCapture.UpdateNodesAsync(db, running, emitEvents,
            nodes => nodes.ExecuteUpdateAsync(update => update
                .SetProperty(node => node.Status, ReviewNodeStatus.Pending)
                .SetProperty(node => node.StartedAt, (DateTime?)null)
                .SetProperty(node => node.CompletedAt, (DateTime?)null)
                .SetProperty(node => node.Outcome, (string?)null)
                .SetProperty(node => node.Summary, summary), ct), ct);
    }

    public Task<List<ReviewFinding>> FindingsAsync(ReviewRun run, CancellationToken ct) =>
        db.ReviewFindings.AsNoTracking().Where(f => f.RunId == run.Id).ToListAsync(ct);

    public Task<string?> EvalIdAsync(Guid runId, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.EvalId).FirstOrDefaultAsync(ct);

    public async Task<decimal> TerminalSpendAsync(string evalId, CancellationToken ct) =>
        (await db.ReviewRuns.AsNoTracking()
            .Where(r => r.EvalId == evalId && r.Status != ReviewRunStatus.Queued && r.Status != ReviewRunStatus.Running)
            .SumAsync(r => (decimal?)r.CostUsd, ct) ?? 0m)
        // GitHub #387: the eval's reply-intent cases spend under the same ceiling.
        + (await db.ReviewEvalReplyRuns.AsNoTracking().Where(r => r.EvalId == evalId).SumAsync(r => (decimal?)r.CostUsd, ct) ?? 0m);

    public Task<int> SkipQueuedAsync(Guid runId, DateTime now, CancellationToken ct) =>
        db.ReviewRuns.Where(r => r.Id == runId && r.Status == ReviewRunStatus.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReviewRunStatus.SkippedBudget)
                .SetProperty(r => r.Stage, ReviewStage.Done)
                .SetProperty(r => r.UpdatedAt, now), ct);

    public async Task<(ReviewRun? Run, ReviewVerifyPayment? Receipt)> ReadVerifyPaymentAsync(VerifyPayment payment, CancellationToken ct)
    {
        var run = await db.ReviewRuns.SingleOrDefaultAsync(r => r.Id == payment.RunId
            && r.Nodes.Any(n => n.Id == payment.ExecutionId), ct);
        var receipt = await db.ReviewVerifyPayments.AsNoTracking().SingleOrDefaultAsync(p => p.AttemptId == payment.AttemptId, ct);
        return (run, receipt);
    }

    public async Task StageVerifyPaymentAsync(ReviewRun run, VerifyPayment payment, bool runOnly, CancellationToken ct)
    {
        // Positive prices make the indexed maximum the latest exact balance. Only the first receipt
        // needs the ledger seed, which includes any payments made before the table existed.
        var prior = await db.ReviewVerifyPayments
            .Where(p => p.RunId == run.Id && p.ExecutionId == payment.ExecutionId)
            .MaxAsync(p => (decimal?)p.ThroughUsd, ct) ?? payment.PriorUsd;
        db.ReviewVerifyPayments.Add(new ReviewVerifyPayment
        {
            AttemptId = payment.AttemptId, RunId = run.Id, ExecutionId = payment.ExecutionId, ClaimId = payment.ClaimId,
            CostUsd = payment.CostUsd, ThroughUsd = prior + payment.CostUsd, RunOnly = runOnly,
        });
        run.CostUsd += VerifyPayment.StoredDelta(prior, payment.CostUsd);
    }
}

/// <summary>GitHub #157: <see cref="IReviewCredentialSpendReader"/> over the context (<see cref="ReviewCredentialSpendQuery"/>).</summary>
public sealed class ReviewCredentialSpendReader(AppDbContext db) : IReviewCredentialSpendReader
{
    public Task<decimal> SpentAsync(string? profile, int? days, DateTime now, CancellationToken ct) =>
        ReviewCredentialSpendQuery.SpentAsync(db, profile, days, now, ct);
}
