using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IReviewServiceStore"/> over the review service's context. Each query is the
/// one <c>ReviewService</c> ran, so the SQL, the tracking and the open-run conflict handling stay the same.
/// </summary>
public sealed class ReviewServiceStore(AppDbContext db) : IReviewServiceStore
{
    public ITranscriptUsageReader Usage { get; } = new TranscriptUsageReader(db);

    public bool HasChanges => db.ChangeTracker.HasChanges();

    public Task LockRunWriteAsync(Guid runId, CancellationToken ct) => ReviewWalkStore.LockRunWriteAsync(db, runId, ct);

    public Task<int> CountFindingsWithFlagAsync(Guid runId, string flag, CancellationToken ct) =>
        db.ReviewFindings.CountAsync(f => f.RunId == runId && f.Flags.Contains(flag), ct);

    public async Task<List<ReviewHeadRunHit>> RunsAtHeadAsync(ReviewHost host, string repo, string? repositoryKey, int prNumber, string headSha, CancellationToken ct)
    {
        var rows = await ReviewHeadRunQueries.RunsAtHeadAsync(db, host, repo, repositoryKey, prNumber, headSha, ct);
        return rows.Select(r => new ReviewHeadRunHit(r.Id, r.DryRun, r.Status, r.DryRunWrites, r.StartedAt)).ToList();
    }

    public Task<Guid?> ApprovedAtHeadAsync(ReviewHost host, string repo, string? repositoryKey, int prNumber, string headSha, Guid? exclude, CancellationToken ct) =>
        ReviewHeadRunQueries.ApprovedAtHeadAsync(db, host, repo, repositoryKey, prNumber, headSha, exclude, ct);

    public Task<Guid?> FindOpenRunAsync(string repositoryKey, int prNumber, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking()
            .Where(r => r.GitHubRepositoryKey == repositoryKey && r.GitHubPrNumber == prNumber && r.Status != ReviewRunStatus.Closed)
            .Select(r => (Guid?)r.Id).SingleOrDefaultAsync(ct);

    public async Task<bool> TryInsertOpenRunAsync(ReviewSubject subject, ReviewRun run, bool captureOpenConflict, CancellationToken ct)
    {
        db.ReviewSubjects.Add(subject);
        db.ReviewRuns.Add(run);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (captureOpenConflict && IsOpenRunConflict(ex) && db.Database.CurrentTransaction is null)
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task<List<ReviewCredentialUsageRow>> CredentialUsageAsync(CancellationToken ct)
    {
        var rows = await db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => n.CostUsd != 0 || n.InputTokens != 0 || n.OutputTokens != 0)
            .GroupBy(n => n.CredentialProfile)
            .Select(g => new { Profile = g.Key, Cost = g.Sum(n => n.CostUsd), Input = g.Sum(n => n.InputTokens), Output = g.Sum(n => n.OutputTokens), Count = g.Count() })
            .ToListAsync(ct);
        return rows.Select(r => new ReviewCredentialUsageRow(r.Profile, r.Cost, r.Input, r.Output, r.Count)).ToList();
    }

    public Task<decimal> SpentAsync(string? profile, int? days, DateTime now, CancellationToken ct) =>
        ReviewCredentialSpendQuery.SpentAsync(db, profile, days, now, ct);

    public Task<bool> NewerIterationAsync(Guid runId, int iteration, CancellationToken ct) =>
        db.ReviewIterations.AnyAsync(row => row.RunId == runId && row.Iteration > iteration, ct);

    public Task RetireAgentItemsBeforeAsync(Guid runId, int number, DateTime now, bool captureOutbox, CancellationToken ct)
    {
        var retiring = db.ReviewNodeExecutions.Where(node => node.RunId == runId && node.Iteration < number
                && node.Kind == ReviewNodeKind.Agent && node.ItemKey != null
                && (node.Status == ReviewNodeStatus.Pending || node.Status == ReviewNodeStatus.Running
                    || node.Status == ReviewNodeStatus.Waiting));
        var summary = $"superseded by iteration {number}";
        return ReviewOutboxCapture.UpdateNodesAsync(db, retiring, captureOutbox,
            nodes => nodes.ExecuteUpdateAsync(update => update
                .SetProperty(node => node.Status, ReviewNodeStatus.Skipped)
                .SetProperty(node => node.Outcome, ReviewNodeExecution.SupersededOutcome)
                .SetProperty(node => node.CompletedAt, now)
                .SetProperty(node => node.Summary, summary), ct), ct);
    }

    public Task<List<ReviewOpenReviewerRow>> OpenReviewersAsync(Guid runId, int? before, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking()
            .Where(node => node.RunId == runId && (before == null || node.Iteration < before)
                && node.Kind == ReviewNodeKind.Agent && node.ItemKey != null
                && (node.Status == ReviewNodeStatus.Pending || node.Status == ReviewNodeStatus.Running
                    || node.Status == ReviewNodeStatus.Waiting))
            .Select(node => new ReviewOpenReviewerRow(node.Id, node.OutputJson))
            .ToListAsync(ct);

    public async Task AddStoppedUsageAsync(Guid runId, Guid executionId, ReviewAgentUsage usage, bool captureOutbox, CancellationToken ct)
    {
        var runNodes = db.ReviewNodeExecutions.Where(node => node.RunId == runId);
        if (usage.ForkBase is { } forkBase)
        {
            // Only the fork that ran the base reports it. Its parent is the preceding fan-out in that iteration,
            // even if the next iteration has already started by the time the stop returns.
            var fanOutId = await (from child in runNodes
                                  join parent in runNodes on child.Iteration equals parent.Iteration
                                  where child.Id == executionId && parent.Kind == ReviewNodeKind.FanOut && parent.Sequence < child.Sequence
                                  orderby parent.Sequence descending
                                  select (Guid?)parent.Id).FirstOrDefaultAsync(ct);
            if (fanOutId is { } id)
                await AddStoppedUsageAsync(runId, id, forkBase with { ForkBase = null }, captureOutbox, ct);
        }

        var (input, output, cost) = (usage.InputTokens, usage.OutputTokens, usage.CostUsd);
        var (read, write, uncached) = (usage.CacheReadTokens, usage.CacheWriteTokens, usage.UncachedInputTokens);
        var (source, estimate, mixed) = (usage.CostSource, ReviewCostSources.Estimate, ReviewCostSources.Mixed);
        await ReviewOutboxCapture.UpdateNodesAsync(db, runNodes.Where(node => node.Id == executionId),
            captureOutbox, nodes => nodes.ExecuteUpdateAsync(update => update
                .SetProperty(node => node.Provider, node => node.Provider ?? usage.Provider)
                .SetProperty(node => node.Model, node => node.Model ?? usage.Model)
                .SetProperty(node => node.Transport, node => node.Transport ?? (ReviewTransport?)usage.Transport)
                .SetProperty(node => node.InputTokens, node => node.InputTokens + input)
                .SetProperty(node => node.OutputTokens, node => node.OutputTokens + output)
                .SetProperty(node => node.PromptCacheReadTokens, node => read == null ? node.PromptCacheReadTokens : (node.PromptCacheReadTokens ?? 0) + read)
                .SetProperty(node => node.PromptCacheWriteTokens, node => write == null ? node.PromptCacheWriteTokens : (node.PromptCacheWriteTokens ?? 0) + write)
                .SetProperty(node => node.UncachedInputTokens, node => uncached == null ? node.UncachedInputTokens : (node.UncachedInputTokens ?? 0) + uncached)
                .SetProperty(node => node.CostUsd, node => node.CostUsd + cost)
                .SetProperty(node => node.CostBasis, usage.CostBasis)
                // An estimated part makes the whole figure an estimate; else the sources combine as ReviewModelPricing.Combine does.
                .SetProperty(node => node.CostSource, node => source == estimate ? estimate
                    : node.CostSource == null || node.CostSource == source ? source : mixed)
                .SetProperty(node => node.CostTable, node => node.CostTable ?? usage.CostTable)
                .SetProperty(node => node.CliName, node => usage.CliName ?? node.CliName)
                .SetProperty(node => node.CliVersion, node => usage.CliName == null ? node.CliVersion : usage.CliVersion), ct), ct);
        if (cost != 0)
            await db.ReviewRuns.Where(run => run.Id == runId).ExecuteUpdateAsync(update => update
                .SetProperty(run => run.CostUsd, run => run.CostUsd + cost), ct);
    }

    public async Task<ReviewPricedCallSample?> LatestPricedCallAsync(Guid runId, string model, CancellationToken ct) =>
        // The run's own calls first (its index), then any run's.
        await LatestPriced(db.ReviewNodeExecutions.Where(node => node.RunId == runId), model).FirstOrDefaultAsync(ct)
        ?? await LatestPriced(db.ReviewNodeExecutions, model).FirstOrDefaultAsync(ct);

    private static IQueryable<ReviewPricedCallSample> LatestPriced(IQueryable<ReviewNodeExecution> nodes, string model) =>
        nodes.AsNoTracking()
            .Where(node => node.Model == model && node.CostUsd > 0 && (node.InputTokens > 0 || node.OutputTokens > 0) && node.CompletedAt != null
                && node.CostSource != null && node.CostSource != ReviewCostSources.Estimate && node.CostSource != ReviewCostSources.Unpriced
                && (node.CacheStatus == null || node.CacheStatus != "hit"))
            .OrderByDescending(node => node.CompletedAt)
            .Select(node => new ReviewPricedCallSample(node.CostUsd, node.InputTokens, node.OutputTokens, node.PromptCacheReadTokens,
                node.PromptCacheWriteTokens, node.UncachedInputTokens));

    public Task<List<ReviewGate>> OpenGatesTrackedAsync(Guid runId, CancellationToken ct) =>
        db.ReviewGates.Where(g => g.RunId == runId && g.Status != ReviewQueueItemStatus.Done).ToListAsync(ct);

    public Task<List<string>> GateDecidersAsync(Guid runId, CancellationToken ct) =>
        db.ReviewGates.AsNoTracking().Where(g => g.RunId == runId && g.DecidedAt != null && g.DecidedBy != null)
            .Select(g => g.DecidedBy!).ToListAsync(ct);

    public void AddIteration(ReviewIteration iteration) => db.ReviewIterations.Add(iteration);

    public void AddNodeExecution(ReviewNodeExecution node) => db.ReviewNodeExecutions.Add(node);

    public void AddFinding(ReviewFinding finding) => db.ReviewFindings.Add(finding);

    public void AddFindingEvent(ReviewFindingEvent evt) => db.ReviewFindingEvents.Add(evt);

    public void AddLearnSignal(ReviewLearnSignal signal) => db.ReviewLearnSignals.Add(signal);

    public void Add(object entity) => db.Add(entity);

    public Task<ReviewRun> GetRunTrackedAsync(Guid id, CancellationToken ct) =>
        db.ReviewRuns.SingleAsync(r => r.Id == id, ct);

    public Task RetireOpenNodesAsync(Guid runId, DateTime now, string closed, bool captureOutbox, CancellationToken ct)
    {
        var retiring = db.ReviewNodeExecutions.Where(node => node.RunId == runId && (node.Status == ReviewNodeStatus.Pending
                || node.Status == ReviewNodeStatus.Running || node.Status == ReviewNodeStatus.Waiting));
        return ReviewOutboxCapture.UpdateNodesAsync(db, retiring, captureOutbox,
            nodes => nodes.ExecuteUpdateAsync(update => update
                .SetProperty(node => node.Status, ReviewNodeStatus.Skipped)
                .SetProperty(node => node.Outcome, node => node.Kind == ReviewNodeKind.Agent && node.ItemKey != null
                    ? ReviewNodeExecution.SupersededOutcome : node.Outcome)
                .SetProperty(node => node.CompletedAt, now)
                .SetProperty(node => node.Summary, node => node.Summary == null ? closed : node.Summary + "\n" + closed), ct), ct);
    }

    public async Task<List<double>> RecentRoundSecondsAsync(Guid exceptRunId, ReviewHost host, string repo, CancellationToken ct)
    {
        var runs = db.ReviewRuns.Where(run => run.Id != exceptRunId && !run.DryRun && run.EvalId == null
                && run.Subject.Host == host && run.Subject.Repo == repo)
            .OrderByDescending(run => run.UpdatedAt).Take(20).Select(run => run.Id);
        // "publish" is the built-in graph's id; a saved graph that renames it gives no guess.
        var rounds = await (from node in db.ReviewNodeExecutions.AsNoTracking()
                            join iteration in db.ReviewIterations on new { node.RunId, node.Iteration } equals new { iteration.RunId, iteration.Iteration }
                            where runs.Contains(node.RunId) && node.NodeId == "publish" && node.Status == ReviewNodeStatus.Succeeded && node.CompletedAt != null
                            select new { iteration.StartedAt, node.CompletedAt }).ToListAsync(ct);
        return rounds.Select(round => (round.CompletedAt!.Value - round.StartedAt).TotalSeconds).Where(seconds => seconds > 0).ToList();
    }

    public async Task<int> MaxNodeSequenceAsync(Guid runId, CancellationToken ct) =>
        await db.ReviewNodeExecutions.Where(node => node.RunId == runId).MaxAsync(node => (int?)node.Sequence, ct) ?? 0;

    public async Task<ReviewRevisionRef?> FindRevisionRefAsync(Guid id, CancellationToken ct)
    {
        var row = await db.ReviewWorkflowRevisions.AsNoTracking().Where(w => w.Id == id)
            .Select(w => new { w.Id, w.Name, w.Hash }).FirstOrDefaultAsync(ct);
        return row is null ? null : new ReviewRevisionRef(row.Id, row.Name, row.Hash);
    }

    public Task<ReviewRun> GetRunWithSubjectTrackedAsync(Guid id, CancellationToken ct) =>
        db.ReviewRuns.Include(r => r.Subject).SingleAsync(r => r.Id == id, ct);

    public Task ReloadRunAsync(ReviewRun run, CancellationToken ct) => db.Entry(run).ReloadAsync(ct);

    public Task<ReviewRun> GetRunForPromotionTrackedAsync(Guid id, CancellationToken ct) =>
        db.ReviewRuns.Include(r => r.Subject).Include(r => r.Iterations).Include(r => r.Nodes)
            .AsSplitQuery().SingleAsync(r => r.Id == id, ct);

    public async Task SavePromotionAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsOpenRunConflict(ex))
        {
            throw new ConflictException("A live review run opened on this PR while promoting; the dry run stays a dry run.", ex,
                "review_open_run_exists");
        }
    }

    public Task<ReviewRun> GetRunForStatusReplayAsync(Guid id, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking().Include(r => r.Subject).Include(r => r.Iterations).AsSplitQuery()
            .SingleAsync(r => r.Id == id, ct);

    public async Task<List<ReviewRun>> ListClosedDryRunsAsync(ReviewRunScope scope, string? repo, string evalTriggerPrefix, int take, CancellationToken ct)
    {
        var query = db.ReviewRuns.AsNoTracking().Include(r => r.Subject)
            .Where(r => r.DryRun && r.Subject.PrNumber != null && r.Status == ReviewRunStatus.Closed
                && !r.Iterations.Any(i => i.Trigger.StartsWith(evalTriggerPrefix)));
        if (scope.RepositoryKeys is { } grants)
        {
            var keys = grants.ToArray();
            query = query.Where(r => r.Subject.Host == ReviewHost.GitHub && r.Subject.ProviderRepositoryKey != null
                && keys.Contains(r.Subject.ProviderRepositoryKey));
        }

        if (!string.IsNullOrWhiteSpace(repo))
        {
            var repoKey = repo.Trim().ToLowerInvariant();
            query = query.Where(r => r.Subject.Repo.ToLower() == repoKey);
        }

        return await query.OrderByDescending(r => r.StartedAt).Take(take).ToListAsync(ct);
    }

    public Task<Dictionary<Guid, int>> CountOpenFindingsAsync(IReadOnlyCollection<Guid> runIds, IReadOnlyCollection<ReviewFindingStatus> open, CancellationToken ct) =>
        db.ReviewFindings.AsNoTracking()
            .Where(f => runIds.Contains(f.RunId) && open.Contains(f.Status))
            .GroupBy(f => f.RunId)
            .Select(g => new { RunId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.RunId, g => g.Count, ct);

    public Task<ReviewRunStatus> RunStatusAsync(Guid runId, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking().Where(row => row.Id == runId).Select(row => row.Status).SingleAsync(ct);

    public List<ReviewFindingEvent> AddedBotEvents(string botLogin) =>
        db.ChangeTracker.Entries<ReviewFindingEvent>()
            .Where(e => e.State == EntityState.Added && e.Entity.ActorLogin == botLogin).Select(e => e.Entity).ToList();

    public async Task<List<ReviewSavedFindingEvent>> SavedFindingEventsAsync(IReadOnlyCollection<Guid> findingIds, CancellationToken ct)
    {
        var rows = await db.ReviewFindingEvents.AsNoTracking().Where(e => findingIds.Contains(e.FindingId))
            .Select(e => new { e.FindingId, e.ActorLogin, e.Action, e.Text, e.CreatedAt }).ToListAsync(ct);
        return rows.Select(e => new ReviewSavedFindingEvent(e.FindingId, e.ActorLogin, e.Action, e.Text, e.CreatedAt)).ToList();
    }

    public async Task<List<ReviewFindingStatusRow>> FindingStatusesAsync(IReadOnlyCollection<Guid> findingIds, CancellationToken ct)
    {
        var rows = await db.ReviewFindings.AsNoTracking().Where(f => findingIds.Contains(f.Id))
            .Select(f => new { f.Id, f.Status }).ToListAsync(ct);
        return rows.Select(f => new ReviewFindingStatusRow(f.Id, f.Status)).ToList();
    }

    public void DetachFindingEvent(ReviewFindingEvent evt)
    {
        db.ReviewFindings.Local.FirstOrDefault(f => f.Id == evt.FindingId)?.Events.Remove(evt);
        db.Entry(evt).State = EntityState.Detached;
    }

    public Task<List<ReviewIteration>> IterationsAsync(Guid runId, CancellationToken ct) =>
        db.ReviewIterations.AsNoTracking().Where(i => i.RunId == runId).ToListAsync(ct);

    public Task<List<ReviewFinding>> FindingsWithEventsTrackedAsync(Guid runId, CancellationToken ct) =>
        db.ReviewFindings.Include(f => f.Events).Where(f => f.RunId == runId).ToListAsync(ct);

    public Task<List<ReviewFinding>> FindingsWithoutExternalCommentTrackedAsync(Guid runId, CancellationToken ct) =>
        db.ReviewFindings.Where(f => f.RunId == runId && f.ExternalCommentId == null).ToListAsync(ct);

    public async Task<ReviewRevisionDetail?> FindRevisionDetailAsync(Guid id, CancellationToken ct)
    {
        var row = await db.ReviewWorkflowRevisions.AsNoTracking().Where(w => w.Id == id)
            .Select(w => new { w.Id, w.Name, w.Hash, w.Scope, w.RepositoryKey, w.GraphJson, w.AuthorLogin }).FirstOrDefaultAsync(ct);
        return row is null ? null : new ReviewRevisionDetail(row.Id, row.Name, row.Hash, row.Scope, row.RepositoryKey, row.GraphJson, row.AuthorLogin);
    }

    public async Task<ReviewSavedRevision?> NewestSavedRevisionAsync(string? repositoryKey, bool includeGraph, CancellationToken ct)
    {
        var row = await db.ReviewWorkflowRevisions.AsNoTracking()
            .Where(w => w.Scope == ReviewWorkflowScope.Instance
                || (w.Scope == ReviewWorkflowScope.Repository && repositoryKey != null && w.RepositoryKey == repositoryKey))
            .OrderBy(w => w.Scope == ReviewWorkflowScope.Repository ? 0 : 1)
            .ThenByDescending(w => w.CreatedAt).ThenByDescending(w => w.Id)
            .Select(w => new { w.Id, w.Name, w.Hash, w.Scope, GraphJson = includeGraph ? w.GraphJson : null })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new ReviewSavedRevision(row.Id, row.Name, row.Hash, row.Scope, row.GraphJson);
    }

    public async Task<ReviewRevisionHash?> NewestUnscopedByPrefixAsync(string prefix, CancellationToken ct)
    {
        var row = await db.ReviewWorkflowRevisions.AsNoTracking().Where(w => w.Scope == null && w.Name.StartsWith(prefix))
            .OrderByDescending(w => w.CreatedAt).Select(w => new { w.Id, w.Hash }).FirstOrDefaultAsync(ct);
        return row is null ? null : new ReviewRevisionHash(row.Id, row.Hash);
    }

    public async Task<Guid> EnsureUnscopedRevisionAsync(string name, string hash, string graphJson, DateTime createdAt, CancellationToken ct)
    {
        var existing = await db.ReviewWorkflowRevisions.Where(w => w.Scope == null && w.Hash == hash).Select(w => (Guid?)w.Id).SingleOrDefaultAsync(ct);
        if (existing is { } id)
            return id;
        var revision = new ReviewWorkflowRevision
        {
            Id = Guid.NewGuid(),
            Name = name,
            Hash = hash,
            GraphJson = graphJson,
            CreatedAt = createdAt,
        };
        db.ReviewWorkflowRevisions.Add(revision);
        try
        {
            await db.SaveChangesAsync(ct);
            return revision.Id;
        }
        catch (DbUpdateException)
        {
            db.Entry(revision).State = EntityState.Detached;
            return await db.ReviewWorkflowRevisions.Where(w => w.Scope == null && w.Hash == hash).Select(w => w.Id).SingleAsync(ct);
        }
    }

    public async Task<ReviewRunPolicyHeader> RunPolicyHeaderAsync(Guid runId, CancellationToken ct)
    {
        var header = await db.ReviewRuns.AsNoTracking().Where(r => r.Id == runId)
            .Select(r => new { r.WorkflowRevisionId, r.EffectivePolicy, r.Subject.Repo, r.Round }).SingleAsync(ct);
        return new ReviewRunPolicyHeader(header.WorkflowRevisionId, header.EffectivePolicy, header.Repo, header.Round);
    }

    public Task<List<ReviewNodeExecution>> PublishExecutionsAsync(Guid runId, IReadOnlyCollection<string> nodeIds, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => n.RunId == runId && nodeIds.Contains(n.NodeId) && n.ItemKey == null
                && n.Status == ReviewNodeStatus.Succeeded && n.OutputJson != null)
            .OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence).ToListAsync(ct);

    public Task<Guid?> WorkflowRevisionIdAsync(Guid runId, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.WorkflowRevisionId).SingleAsync(ct);

    public Task<List<ReviewNodeExecution>> NodeExecutionsWithOutputAsync(Guid runId, IReadOnlyCollection<string> nodeIds, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => n.RunId == runId && nodeIds.Contains(n.NodeId) && n.ItemKey == null && n.OutputJson != null)
            .ToListAsync(ct);

    public async Task<List<(Guid Id, string GraphJson)>> RevisionGraphsAsync(IReadOnlyCollection<Guid> revisionIds, CancellationToken ct)
    {
        var rows = await db.ReviewWorkflowRevisions.AsNoTracking()
            .Where(revision => revisionIds.Contains(revision.Id))
            .Select(revision => new { revision.Id, revision.GraphJson }).ToListAsync(ct);
        return rows.Select(revision => (revision.Id, revision.GraphJson)).ToList();
    }

    public Task<ReviewGate> GetGateTrackedAsync(Guid id, CancellationToken ct) =>
        db.ReviewGates.SingleAsync(g => g.Id == id, ct);

    public Task<ReviewQueueItemStatus> GateStatusAsync(Guid gateId, CancellationToken ct) =>
        db.ReviewGates.AsNoTracking().Where(g => g.Id == gateId).Select(g => g.Status).SingleAsync(ct);

    public async Task<List<ReviewOpenFindingCounts>> OpenFindingCountsAsync(IReadOnlyCollection<Guid> runIds, IReadOnlyCollection<ReviewFindingStatus> open, CancellationToken ct)
    {
        var rows = await db.ReviewFindings.AsNoTracking()
            .Where(f => runIds.Contains(f.RunId) && open.Contains(f.Status))
            .Select(f => new
            {
                f.RunId, f.Severity, f.Placement,
                OutsideAdvice = f.Flags.Contains(ReviewOpenFindingCounts.OutOfDiffAdviceFlag),
                WorthAdvice = f.Flags.Contains(ReviewOpenFindingCounts.WorthAdviceFlag),
            })
            .GroupBy(f => f.RunId)
            .Select(g => new
            {
                RunId = g.Key, Open = g.Count(),
                BelowBar = g.Count(f => f.Placement == ReviewOpenFindingCounts.BelowBarPlacement),
                Advice = g.Count(f => f.OutsideAdvice ? f.Placement != ReviewOpenFindingCounts.BelowBarPlacement : f.WorthAdvice),
                Blockers = g.Count(f => !f.OutsideAdvice && f.Severity == ReviewSeverity.Blocker),
                Majors = g.Count(f => !f.OutsideAdvice && f.Severity == ReviewSeverity.Major),
                Minors = g.Count(f => !f.OutsideAdvice && f.Severity == ReviewSeverity.Minor),
                Nits = g.Count(f => !f.OutsideAdvice && f.Severity == ReviewSeverity.Nit),
            })
            .ToListAsync(ct);
        return rows.Select(r => new ReviewOpenFindingCounts(r.RunId, r.Open, r.Blockers, r.BelowBar, r.Advice)
        {
            Majors = r.Majors, Minors = r.Minors, Nits = r.Nits,
        }).ToList();
    }

    public async Task<List<ReviewRunCostPart>> RunCostsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct)
    {
        var rows = await db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => runIds.Contains(n.RunId) && n.CostUsd != 0)
            .GroupBy(n => new
            {
                n.RunId,
                Estimated = n.CostBasis == "api-equivalent",
                // GitHub #279: ReviewNodeExecution.IsSuperseded.
                Superseded = n.Status == ReviewNodeStatus.Superseded
                    || n.Status == ReviewNodeStatus.Skipped && n.Outcome == ReviewNodeExecution.SupersededOutcome,
            })
            .Select(g => new { g.Key.RunId, g.Key.Estimated, g.Key.Superseded, Cost = g.Sum(n => n.CostUsd) })
            .ToListAsync(ct);
        return rows.Select(r => new ReviewRunCostPart(r.RunId, r.Estimated, r.Cost) { Superseded = r.Superseded }).ToList();
    }

    public async Task<List<ReviewRunModel>> RunModelsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct)
    {
        var rows = await db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => runIds.Contains(n.RunId) && n.Model != null)
            .Select(n => new { n.RunId, n.Model })
            .Distinct()
            .ToListAsync(ct);
        return rows.Select(n => new ReviewRunModel(n.RunId, n.Model)).ToList();
    }

    public async Task<IReadOnlyList<ReviewTriggerOverride>> ActivePausesAsync(IReadOnlyCollection<(string RepositoryKey, int Pr)> prs,
        CancellationToken ct)
    {
        if (prs.Count == 0)
            return [];
        var keys = prs.Select(pr => pr.RepositoryKey).Distinct().ToArray();
        var numbers = prs.Select(pr => pr.Pr).Distinct().ToArray();
        var rows = await db.Set<ReviewTriggerStore.OverrideRow>().AsNoTracking()
            .Where(row => row.Pr != null && row.RemovedAt == null && keys.Contains(row.RepositoryId) && numbers.Contains(row.Pr.Value)
                && row.Fields.Contains(ReviewPause.Field))
            .OrderBy(row => row.CreatedAt).ThenBy(row => row.Id).ToListAsync(ct);
        var wanted = prs.ToHashSet();
        return rows.Where(row => wanted.Contains((row.RepositoryId, row.Pr!.Value))).Select(ReviewTriggerStore.ToOverride).ToArray();
    }

    public Task<List<ReviewGate>> OpenGatesOfRunsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) =>
        db.ReviewGates.AsNoTracking().Where(g => runIds.Contains(g.RunId) && g.Status != ReviewQueueItemStatus.Done).ToListAsync(ct);

    public Task<List<ReviewNodeExecution>> LiveNodesAsync(IReadOnlyCollection<Guid> executingIds, CancellationToken ct) =>
        executingIds.Count == 0
            ? Task.FromResult(new List<ReviewNodeExecution>())
            : db.ReviewNodeExecutions.AsNoTracking()
                .Where(n => executingIds.Contains(n.RunId) && (n.Status == ReviewNodeStatus.Running
                    || (n.ItemKey != null && n.Status == ReviewNodeStatus.Waiting)))
                .Where(n => !db.Set<ReviewIteration>().Any(i => i.RunId == n.RunId && i.Iteration > n.Iteration))
                .ToListAsync(ct);

    public Task<List<ReviewNodeExecution>> FailedNodesAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) =>
        runIds.Count == 0
            ? Task.FromResult(new List<ReviewNodeExecution>())
            : db.ReviewNodeExecutions.AsNoTracking().Where(n => runIds.Contains(n.RunId) && n.Status == ReviewNodeStatus.Failed).ToListAsync(ct);

    public async Task<List<ReviewLiveTaskRow>> LiveTasksAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct)
    {
        if (taskIds.Count == 0)
            return [];
        var rows = await db.AgentTasks.AsNoTracking()
            .Where(t => taskIds.Contains(t.Id))
            .Select(t => new { t.Id, t.Status, t.DispatchedAt, t.AgentSessionId, t.RequestedModelAlias, t.AgentKind, t.ModelLevel,
                InputTokens = t.TokensIn + t.CacheReadTokens + t.CacheCreationTokens, OutputTokens = t.TokensOut })
            .ToListAsync(ct);
        return rows.Select(t => new ReviewLiveTaskRow(t.Id, t.Status, t.DispatchedAt, t.AgentSessionId, t.RequestedModelAlias,
            t.AgentKind, t.ModelLevel, t.InputTokens, t.OutputTokens)).ToList();
    }

    public Task<List<ReviewLearnSignal>> LearnSignalsAsync(IReadOnlyCollection<Guid> findingIds, string kind, CancellationToken ct) =>
        db.ReviewLearnSignals.AsNoTracking()
            .Where(s => findingIds.Contains(s.FindingId) && s.Kind == kind && s.FindingEventId != null)
            .ToListAsync(ct);

    public Task<Guid?> LatestLearnSignalIdAsync(Guid eventId, CancellationToken ct) =>
        db.ReviewLearnSignals.AsNoTracking()
            .Where(x => x.FindingEventId == eventId).OrderByDescending(x => x.CreatedAt).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);

    public IReviewWorkflowOverlayStore OverlayStore { get; } = new ReviewWorkflowOverlayStore(db);

    public IReviewLearnMergeStore LearnMerges { get; } = new ReviewLearnMergeStore(db);

    public Task<string?> RunBehindHeadShaAsync(Guid runId, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking().Where(row => row.Id == runId).Select(row => row.BehindHeadSha).SingleAsync(ct);

    public Task<int> SetBehindCommitsAsync(Guid runId, string head, int commits, CancellationToken ct) =>
        db.ReviewRuns.Where(row => row.Id == runId && row.BehindHeadSha == head)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.BehindCommits, commits), ct);

    public Task<ReviewGate?> OpenDisputedFindingsGateTrackedAsync(Guid runId, CancellationToken ct) =>
        db.ReviewGates.FirstOrDefaultAsync(g => g.RunId == runId && g.Kind == ReviewGateKind.DisputedFindings
            && g.Status != ReviewQueueItemStatus.Done, ct);

    public Task<List<string>> GateReasonsAsync(Guid gateId, CancellationToken ct) =>
        db.ReviewGates.AsNoTracking().Where(g => g.Id == gateId).Select(g => g.Reasons).SingleAsync(ct);

    public Task<ReviewFinding?> FindingWithEventsTrackedAsync(Guid runId, string key, CancellationToken ct) =>
        db.ReviewFindings.Include(f => f.Events).FirstOrDefaultAsync(f => f.RunId == runId && f.Key == key, ct);

    public Task<List<ReviewFinding>> FindingsWithEventsByKeysTrackedAsync(Guid runId, IReadOnlyCollection<string> keys, CancellationToken ct) =>
        db.ReviewFindings.Include(f => f.Events).Where(f => f.RunId == runId && keys.Contains(f.Key)).ToListAsync(ct);

    public Task<List<string>> EffectiveTeamMemberLoginsAsync(IReadOnlyCollection<string> lowerTeamKeys, CancellationToken ct) =>
        db.Set<TeamMembership>().AsNoTracking()
            .Where(m => lowerTeamKeys.Contains(m.TeamKey.ToLower())
                && (m.Override == TeamMembership.OverrideInclude || (m.Override == null && m.Synced)))
            .Select(m => m.Login).ToListAsync(ct);

    public async Task<List<ReviewGateAskRecipient>> OpenGateAskRecipientsAsync(string subjectKind, IReadOnlyCollection<string> gateIds, CancellationToken ct)
    {
        var rows = await (
            from a in db.Set<Ask>().AsNoTracking()
            join r in db.Set<AskRecipient>().AsNoTracking() on a.Id equals r.AskId
            where a.SubjectKind == subjectKind && a.State == AskState.Open && gateIds.Contains(a.SubjectId)
            select new { a.SubjectId, r.Login, r.Reason }).ToListAsync(ct);
        return rows.Select(row => new ReviewGateAskRecipient(row.SubjectId, row.Login, row.Reason)).ToList();
    }

    private static bool IsOpenRunConflict(DbUpdateException error) =>
        error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: AppDbContext.OpenReviewRunIndex };
}
