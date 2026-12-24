using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IReviewWalkStore"/> over the walk's context. Each query is the one the walk or
/// its step ran, over a parameter of the name the step captured (<c>walk</c>, <c>run</c>, <c>node</c>, <c>execution</c>,
/// <c>open</c>, <c>keys</c>, <c>iteration</c>, <c>original</c>, <c>candidate</c>, <c>subject</c>, <c>earlier</c>, <c>path</c>),
/// so its SQL and parameter names are unchanged.
/// </summary>
public sealed class ReviewWalkStore(AppDbContext db, IReviewSourcePinStore? pins = null) : IReviewWalkStore
{
    public IReviewSourcePinStore SourcePins { get; } = pins ?? new ReviewSourcePinStore(db);

    public IReviewContextReadStore ContextReads { get; } = new ReviewContextReadStore(db);

    public IReviewModelCacheReadStore CacheReads { get; } = new ReviewModelCacheReadStore(db);

    public Task LockRunWriteAsync(Guid runId, CancellationToken ct) => LockRunWriteAsync(db, runId, ct);

    /// <summary>The run's write lock on <paramref name="db"/>'s current transaction (the services still on the context call it too).</summary>
    public static Task LockRunWriteAsync(AppDbContext db, Guid runId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"ReviewRuns\" WHERE \"Id\" = {runId} FOR NO KEY UPDATE", ct);

    public async Task<bool> HoldsClaimAsync(Guid runId, Guid claimId, CancellationToken ct)
    {
        var stored = await db.ReviewRuns.Where(r => r.Id == runId && r.ExecutorClaimId == claimId)
            .Select(r => (decimal?)r.CostUsd).SingleOrDefaultAsync(ct);
        if (stored is not { } committed)
            return false;

        // Both walk saves hold the run lock here. A fenced executor may have added spend since the last save.
        // Move the baseline too, so checking the claim again before saving cannot count that spend twice.
        var cost = db.ReviewRuns.Local.FindEntry(runId)?.Property(r => r.CostUsd);
        if (cost is not null && cost.OriginalValue != committed)
        {
            var pending = cost.CurrentValue - cost.OriginalValue;
            cost.OriginalValue = committed;
            cost.CurrentValue = committed + pending;
        }
        return true;
    }

    public Task<bool> ReviewerIterationCurrentAsync(ReviewRun run, ReviewIteration iteration, CancellationToken ct) =>
        new WalkState(db, run, iteration).CurrentAsync(ct);

    public Task<ReviewRunStatus> RunStatusAsync(ReviewRun run, CancellationToken ct) => new WalkState(db, run, null!).StatusAsync(ct);

    public async Task RebaseRunCostAsync(ReviewRun run, CancellationToken ct)
    {
        var entry = db.Entry(run);
        if (entry.State == EntityState.Detached)
            return;

        var cost = entry.Property(r => r.CostUsd);
        var pending = cost.CurrentValue - cost.OriginalValue;
        var stored = await db.ReviewRuns.AsNoTracking().Where(r => r.Id == run.Id).Select(r => r.CostUsd).SingleAsync(ct);

        // Move the baseline too so a retry after a failed save still adds only this walk's cost.
        cost.OriginalValue = stored;
        cost.CurrentValue = stored + pending;
        cost.IsModified = pending != 0m;
    }

    public void AddNodeExecution(ReviewNodeExecution execution) => db.ReviewNodeExecutions.Add(execution);

    public void AddGate(ReviewGate gate) => db.ReviewGates.Add(gate);

    public void AddFinding(ReviewFinding finding) => db.ReviewFindings.Add(finding);

    public void AddFindingEvent(ReviewFindingEvent evt) => db.ReviewFindingEvents.Add(evt);

    public Task<List<ReviewFinding>> TrackedFindingsAsync(ReviewRun run, CancellationToken ct) =>
        db.ReviewFindings.Where(f => f.RunId == run.Id).ToListAsync(ct);

    public Task<List<ReviewFinding>> TrackedFindingsWithEventsAsync(ReviewWalkKey walk, CancellationToken ct) =>
        db.ReviewFindings.Include(f => f.Events).Where(f => f.RunId == walk.Run.Id).ToListAsync(ct);

    public Task<List<ReviewFinding>> TrackedOpenFindingsAsync(ReviewWalkKey walk, List<ReviewFindingStatus> open, CancellationToken ct) =>
        db.ReviewFindings.Where(f => f.RunId == walk.Run.Id && open.Contains(f.Status)).OrderBy(f => f.CreatedAt).ToListAsync(ct);

    public Task<List<ReviewFinding>> TrackedOpenFindingsWithEventsAsync(ReviewWalkKey walk, List<ReviewFindingStatus> open, CancellationToken ct) =>
        db.ReviewFindings.Include(f => f.Events)
            .Where(f => f.RunId == walk.Run.Id && open.Contains(f.Status)).OrderBy(f => f.CreatedAt).ToListAsync(ct);

    public Task<int> ConcededDisputesAsync(ReviewRun run, CancellationToken ct) =>
        db.ReviewFindings.CountAsync(f => f.RunId == run.Id && f.Status == ReviewFindingStatus.Dismissed
            && f.Events.Any(e => e.Action == ReviewFindingAction.Dispute), ct);

    public Task<Dictionary<string, ReviewFinding>> FindingsByKeyAsync(ReviewWalkKey walk, List<string> keys, CancellationToken ct) =>
        db.ReviewFindings.AsNoTracking().Where(f => f.RunId == walk.Run.Id && keys.Contains(f.Key))
            .ToDictionaryAsync(f => f.Key, StringComparer.Ordinal, ct);

    public Task<List<ReviewFinding>> EarlierRoundFindingsAsync(ReviewWalkKey walk, CancellationToken ct) =>
        db.ReviewFindings.AsNoTracking().Where(f => f.RunId == walk.Run.Id && f.RoundRaised < walk.Run.Round).ToListAsync(ct);

    public Task<ReviewGate?> TrackedOpenGateAsync(ReviewWalkKey walk, ReviewWalkNodeKey node, CancellationToken ct) =>
        db.ReviewGates.FirstOrDefaultAsync(g => g.RunId == walk.Run.Id && g.NodeId == node.Id
            && g.Iteration == walk.Iteration.Iteration && g.Status != ReviewQueueItemStatus.Done, ct);

    public Task<ReviewGate?> LastDecidedGateAsync(ReviewWalkKey walk, CancellationToken ct) =>
        db.ReviewGates.AsNoTracking()
            .Where(g => g.RunId == walk.Run.Id && g.Decision != null && (g.Kind == ReviewGateKind.ApprovalGate || g.Kind == ReviewGateKind.ReviewGate))
            .OrderByDescending(g => g.Iteration).ThenByDescending(g => g.DecidedAt).FirstOrDefaultAsync(ct);

    public Task<ReviewGate?> ApprovingGateAsync(ReviewWalkKey walk, ReviewNodeExecution execution, CancellationToken ct) =>
        db.ReviewGates.AsNoTracking()
            .Where(g => g.RunId == walk.Run.Id && g.NodeId == execution.NodeId && g.Iteration == execution.Iteration && g.Decision == ReviewGateDecision.Approve
                && g.UndoneAt == null)
            .OrderByDescending(g => g.DecidedAt).FirstOrDefaultAsync(ct);

    public Task<Dictionary<string, ReviewContextPack>> ContextPacksAsync(ReviewWalkKey walk, CancellationToken ct) =>
        db.ReviewContextPacks.AsNoTracking()
            .Where(p => p.RunId == walk.Run.Id && p.Iteration == walk.Iteration.Iteration)
            .ToDictionaryAsync(p => p.GroupKey, ct);

    public Task<List<ReviewContextPack>> TrackedContextPacksAsync(ReviewWalkKey walk, int iteration, CancellationToken ct) =>
        db.ReviewContextPacks.Where(p => p.RunId == walk.Run.Id && p.Iteration == iteration).ToListAsync(ct);

    public void AddContextPack(ReviewContextPack pack) => db.ReviewContextPacks.Add(pack);

    public void RemoveContextPack(ReviewContextPack pack) => db.ReviewContextPacks.Remove(pack);

    public Task DeletePackLedgerAsync(ReviewWalkKey walk, int iteration, CancellationToken ct) =>
        db.ReviewPackLedgerEntries.Where(l => l.RunId == walk.Run.Id && l.Iteration == iteration).ExecuteDeleteAsync(ct);

    public void AddPackLedgerEntry(ReviewPackLedgerEntry entry) => db.ReviewPackLedgerEntries.Add(entry);

    public Task<List<string>> DiffLedgerPathsAsync(ReviewWalkKey walk, int iteration, CancellationToken ct) =>
        db.ReviewPackLedgerEntries.AsNoTracking()
            .Where(l => l.RunId == walk.Run.Id && l.Iteration == iteration && l.Included && l.Source == "diff")
            .Select(l => l.Path).ToListAsync(ct);

    public Task<int> PinTemplateSnapshotAsync(ReviewWalkKey walk, string? original, string candidate, CancellationToken ct) =>
        db.ReviewRuns.Where(row => row.Id == walk.Run.Id && row.TemplateSnapshotJson == original)
            .ExecuteUpdateAsync(write => write.SetProperty(row => row.TemplateSnapshotJson, candidate), ct);

    public Task<string?> TemplateSnapshotAsync(ReviewWalkKey walk, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking().Where(row => row.Id == walk.Run.Id)
            .Select(row => row.TemplateSnapshotJson).SingleAsync(ct);

    public Task<Guid?> ApprovedAtHeadAsync(ReviewRun run, string headSha, CancellationToken ct) =>
        run.Subject.PrNumber is { } number
            ? ReviewHeadRunQueries.ApprovedAtHeadAsync(db, run.Subject.Host, run.Subject.Repo, run.Subject.ProviderRepositoryKey, number, headSha, null, ct)
            : Task.FromResult<Guid?>(null);

    public Task<ReviewEarlierRunRow?> EarlierRunAsync(ReviewWalkKey walk, ReviewSubject subject, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking()
            .Where(run => !run.DryRun && run.Id != walk.Run.Id && run.StartedAt < walk.Run.StartedAt
                && (run.SubjectId == subject.Id || subject.ProviderRepositoryKey != null
                    && run.GitHubRepositoryKey == subject.ProviderRepositoryKey && run.GitHubPrNumber == subject.PrNumber))
            .OrderByDescending(run => run.StartedAt).ThenBy(run => run.Id)
            .Select(run => new ReviewEarlierRunRow(run.Id, run.Status, run.Categories, run.NeedsHumanApproval)).FirstOrDefaultAsync(ct);

    public Task<List<ReviewEarlierVerdictRow>> EarlierVerdictsAsync(ReviewEarlierRunRow earlier, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking()
            .Where(node => node.RunId == earlier.Id && node.Outcome != null)
            .OrderByDescending(node => node.CompletedAt).ThenBy(node => node.Id)
            .Select(node => new ReviewEarlierVerdictRow(node.Outcome, node.Status)).Take(32).ToListAsync(ct);

    public Task<List<ReviewEarlierFindingRow>> EarlierFindingsAsync(ReviewWalkKey walk, ReviewSubject subject, string path, CancellationToken ct)
    {
        var earlier = db.ReviewRuns.AsNoTracking()
            .Where(run => !run.DryRun && run.Id != walk.Run.Id && run.StartedAt < walk.Run.StartedAt
                && (run.SubjectId == subject.Id || subject.ProviderRepositoryKey != null
                    && run.GitHubRepositoryKey == subject.ProviderRepositoryKey));
        return (from finding in db.ReviewFindings.AsNoTracking()
                join run in earlier on finding.RunId equals run.Id
                where finding.FilePath == path
                orderby finding.UpdatedAt descending, finding.Id
                select new ReviewEarlierFindingRow(
                    run.GitHubPrNumber,
                    finding.CheckId,
                    finding.Title,
                    finding.Status,
                    finding.LineStart,
                    finding.Events.OrderByDescending(entry => entry.CreatedAt)
                        .ThenBy(entry => entry.Id).Select(entry => new ReviewEarlierFindingAction(entry.Action, entry.ReasonCategory)).FirstOrDefault()))
            .Take(50).ToListAsync(ct);
    }

    /// <summary>
    /// The walk's own run and iteration, read as the walk read them: through its <c>Run</c> and <c>Iteration</c> members
    /// (not a captured local), so the parameters keep the names <c>Run_Id</c> and <c>Iteration_Iteration</c>.
    /// </summary>
    private sealed class WalkState(AppDbContext db, ReviewRun run, ReviewIteration iteration)
    {
        private AppDbContext Db { get; } = db;
        private ReviewRun Run { get; } = run;
        private ReviewIteration Iteration { get; } = iteration;

        public Task<bool> CurrentAsync(CancellationToken ct) =>
            Db.ReviewRuns.AsNoTracking().AnyAsync(row => row.Id == Run.Id
                && row.Status != ReviewRunStatus.Closed && row.Status != ReviewRunStatus.Merged
                && row.Status != ReviewRunStatus.SkippedBudget
                && row.Iterations.Max(iteration => (int?)iteration.Iteration) == Iteration.Iteration, ct);

        public Task<ReviewRunStatus> StatusAsync(CancellationToken ct) =>
            Db.ReviewRuns.AsNoTracking().Where(row => row.Id == Run.Id).Select(row => row.Status).SingleAsync(ct);
    }
}
