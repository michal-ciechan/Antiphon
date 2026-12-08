using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IReviewEvalScoreStore"/> over the context. Each query is the one
/// <c>ReviewEvalService</c> ran, over a parameter of the name and type it captured, so its SQL is unchanged.
/// </summary>
public sealed class ReviewEvalScoreStore(AppDbContext db) : IReviewEvalScoreStore
{
    public IReviewContextReadStore ContextReads { get; } = new ReviewContextReadStore(db);

    public IReviewModelCacheReadStore CacheReads { get; } = new ReviewModelCacheReadStore(db);

    public Task<ReviewRun?> ImportRunAsync(ReviewEvalRunRequest request, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking().Include(r => r.Subject).SingleOrDefaultAsync(r => r.Id == request.RunId, ct);

    public Task<List<ReviewEvalImportFindingRow>> ImportFindingsAsync(ReviewRun run, CancellationToken ct) =>
        db.ReviewFindings.AsNoTracking().Where(f => f.RunId == run.Id)
            .Select(f => new ReviewEvalImportFindingRow { FilePath = f.FilePath, LineStart = f.LineStart, Severity = f.Severity, Status = f.Status, Flags = f.Flags })
            .ToListAsync(ct);

    public Task<Dictionary<Guid, ReviewRun>> ArtifactRunsAsync(List<Guid> ids, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking().Include(r => r.Subject).Include(r => r.Nodes)
            .AsSplitQuery().Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);

    public Task<List<ReviewEvalTriggerRow>> FirstIterationsAsync(string prefix, CancellationToken ct) =>
        db.ReviewIterations.AsNoTracking()
            .Where(i => i.Iteration == 1 && i.Trigger.StartsWith(prefix))
            .Select(i => new ReviewEvalTriggerRow { RunId = i.RunId, Trigger = i.Trigger })
            .ToListAsync(ct);

    public Task<List<ReviewEvalTemplateRunRow>> TemplateRunsAsync(Guid[] runIds, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking().Where(run => run.DryRun && runIds.Contains(run.Id))
            .Select(run => new ReviewEvalTemplateRunRow { Id = run.Id, TemplateSnapshotJson = run.TemplateSnapshotJson }).ToListAsync(ct);

    public Task<List<ReviewEvalWarningRow>> SucceededWarningsAsync(Guid[] runIds, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking()
            .Where(node => runIds.Contains(node.RunId) && node.Status == ReviewNodeStatus.Succeeded && node.Warnings != null)
            .Select(node => new ReviewEvalWarningRow { RunId = node.RunId, Warnings = node.Warnings }).ToListAsync(ct);

    public Task<Dictionary<Guid, ReviewRun>> RunsAsync(List<Guid> runIds, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking().Include(r => r.Subject).Where(r => runIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);

    public Task<List<ReviewFinding>> FindingsAsync(List<Guid> runIds, CancellationToken ct) =>
        db.ReviewFindings.AsNoTracking().Where(f => runIds.Contains(f.RunId)).ToListAsync(ct);

    public Task<List<ReviewNodeExecution>> DecisionsAsync(List<Guid> runIds, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => runIds.Contains(n.RunId) && n.Kind == ReviewNodeKind.Decision && n.OutputJson != null && n.Status == ReviewNodeStatus.Succeeded)
            .ToListAsync(ct);

    public Task<Dictionary<Guid, decimal>> SavedAsync(List<Guid> runIds, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => runIds.Contains(n.RunId) && n.CacheSavedUsd != 0)
            .GroupBy(n => n.RunId)
            .Select(g => new ReviewEvalSavedRow { RunId = g.Key, Saved = g.Sum(n => n.CacheSavedUsd) })
            .ToDictionaryAsync(g => g.RunId, g => g.Saved, ct);

    public Task<List<ReviewNodeExecution>> FanOutsAsync(List<Guid> runIds, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => runIds.Contains(n.RunId) && n.Kind == ReviewNodeKind.FanOut && n.ItemKey == null && n.OutputJson != null)
            .ToListAsync(ct);

    public Task<List<ReviewNodeExecution>> CappedAsync(List<Guid> runIds, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => runIds.Contains(n.RunId) && (n.Outcome == ReviewNodeExecution.CappedOutcome
                || n.Kind == ReviewNodeKind.Agent && n.Status == ReviewNodeStatus.Succeeded && n.ItemKey != null
                && n.OutputJson != null && EF.Functions.JsonContains(n.OutputJson, """{"model":{"kind":"chain"}}""")))
            .ToListAsync(ct);

    public Task<List<ReviewNodeExecution>> EvidenceAsync(Guid runId, List<string> evidenceIds, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => n.RunId == runId && evidenceIds.Contains(n.NodeId) && n.ItemKey == null
                && n.Status == ReviewNodeStatus.Succeeded && n.OutputJson != null)
            .ToListAsync(ct);

    public Task<Dictionary<Guid, long>> PackTokensAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) =>
        db.ReviewContextPacks.AsNoTracking().Where(p => runIds.Contains(p.RunId))
            .GroupBy(p => p.RunId).Select(g => new ReviewEvalPackTokensRow { RunId = g.Key, Tokens = g.Sum(p => (long)p.TokenEstimate) })
            .ToDictionaryAsync(g => g.RunId, g => g.Tokens, ct);

    public Task<Dictionary<Guid, ReviewEvalNodeTokensRow>> NodeTokensAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking().Where(n => runIds.Contains(n.RunId))
            .GroupBy(n => n.RunId)
            .Select(g => new ReviewEvalNodeTokensRow
            {
                RunId = g.Key,
                CacheRead = g.Sum(n => n.PromptCacheReadTokens ?? 0),
                CacheWrite = g.Sum(n => n.PromptCacheWriteTokens ?? 0),
                Total = g.Sum(n => n.InputTokens + n.OutputTokens),
                // GitHub #173 follow-up: the reviewer executions alone, for the CLI-vs-API A/B.
                ReviewerCalls = g.Count(n => n.Kind == ReviewNodeKind.Agent && n.ItemKey != null),
                ReviewerUncached = g.Sum(n => n.Kind == ReviewNodeKind.Agent && n.ItemKey != null ? n.UncachedInputTokens ?? 0 : 0),
                ReviewerCacheWrite = g.Sum(n => n.Kind == ReviewNodeKind.Agent && n.ItemKey != null ? n.PromptCacheWriteTokens ?? 0 : 0),
                ReviewerCacheRead = g.Sum(n => n.Kind == ReviewNodeKind.Agent && n.ItemKey != null ? n.PromptCacheReadTokens ?? 0 : 0),
                ReviewerOutput = g.Sum(n => n.Kind == ReviewNodeKind.Agent && n.ItemKey != null ? n.OutputTokens : 0),
                ReviewerCost = g.Sum(n => n.Kind == ReviewNodeKind.Agent && n.ItemKey != null ? n.CostUsd : 0m),
            })
            .ToDictionaryAsync(g => g.RunId, ct);

    public Task<List<ReviewEvalPricingRow>> PricingAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => runIds.Contains(n.RunId) && (n.CostSource != null || n.CostUsd != 0) && n.CacheStatus != "hit")
            .GroupBy(n => new { n.RunId, Source = n.CostSource ?? ReviewEvalPricingRow.Unrecorded, n.CostTable })
            .Select(g => new ReviewEvalPricingRow
            {
                RunId = g.Key.RunId,
                Source = g.Key.Source,
                Table = g.Key.CostTable,
                Calls = g.Count(),
                CostUsd = g.Sum(n => n.CostUsd),
            })
            .ToListAsync(ct);

    public Task<Dictionary<Guid, decimal>> RunCostsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct) =>
        db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => runIds.Contains(n.RunId))
            .GroupBy(n => n.RunId)
            .Select(g => new ReviewEvalRunCostRow { RunId = g.Key, CostUsd = g.Sum(n => n.CostUsd) })
            .ToDictionaryAsync(g => g.RunId, g => g.CostUsd, ct);
}
