using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #165: <see cref="IReviewEvalStore"/> over the scoped <see cref="AppDbContext"/>.</summary>
public sealed class ReviewEvalStore(AppDbContext db) : IReviewEvalStore
{
    public async Task<IReadOnlyList<ReviewEvalVariant>> ListVariantsAsync(CancellationToken ct) =>
        await db.ReviewEvalVariants.AsNoTracking().OrderBy(v => v.Name).ToListAsync(ct);

    public Task<ReviewEvalVariant?> FindVariantAsync(string nameOrId, CancellationToken ct) =>
        Guid.TryParse(nameOrId, out var id)
            ? db.ReviewEvalVariants.AsNoTracking().FirstOrDefaultAsync(v => v.Id == id || v.Name == nameOrId, ct)
            : db.ReviewEvalVariants.AsNoTracking().FirstOrDefaultAsync(v => v.Name == nameOrId, ct);

    public async Task<ReviewEvalVariant> SaveVariantAsync(string name, string? description, string definitionJson, string actor, DateTime now,
        int? expectedRevision, CancellationToken ct)
    {
        var variant = await db.ReviewEvalVariants.FirstOrDefaultAsync(v => v.Name == name, ct);
        if (expectedRevision is { } expected && (variant?.Revision ?? 0) != expected)
            throw new InvalidOperationException($"Variant '{name}' is at revision {variant?.Revision ?? 0}, not {expected}.");
        if (variant is null)
        {
            variant = new ReviewEvalVariant { Id = Guid.NewGuid(), Name = name, CreatedAt = now };
            db.ReviewEvalVariants.Add(variant);
        }

        variant.Revision++;
        variant.Description = description;
        variant.DefinitionJson = definitionJson;
        variant.UpdatedBy = actor;
        variant.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        db.Entry(variant).State = EntityState.Detached;
        return variant;
    }

    public async Task<bool> DeleteVariantAsync(string name, CancellationToken ct) =>
        await db.ReviewEvalVariants.Where(v => v.Name == name).ExecuteDeleteAsync(ct) > 0;

    public async Task<IReadOnlyList<ReviewEvalRunRow>> EvalRunsAsync(string evalId, CancellationToken ct) =>
        await WithRepliesAsync(db.ReviewRuns.Where(r => r.EvalId == evalId), db.ReviewEvalReplyRuns.Where(r => r.EvalId == evalId), ct);

    /// <summary>The review runs and the reply-intent case runs (GitHub #387), by eval, case and repeat.</summary>
    private static async Task<IReadOnlyList<ReviewEvalRunRow>> WithRepliesAsync(IQueryable<ReviewRun> runs, IQueryable<ReviewEvalReplyRun> replies, CancellationToken ct)
    {
        var rows = await Rows(runs.AsNoTracking()).ToListAsync(ct);
        var asked = await replies.AsNoTracking().OrderBy(r => r.Case).ThenBy(r => r.Repeat).ToListAsync(ct);
        return asked.Count == 0 ? rows : rows.Concat(asked.Select(r => new ReviewEvalRunRow(r.EvalId, r.Suite, r.Case, r.Variant, r.Repeat, r.Id, r.Status, r.CostUsd,
                r.CreatedAt, r.UpdatedAt, r.CaseSnapshot, r.CaseHash) { Reply = new ReviewEvalReplyRow(r.ResultJson, r.SavedUsd) }))
            .OrderBy(r => r.Case, StringComparer.Ordinal).ThenBy(r => r.Repeat).ToList();
    }

    public async Task<IReadOnlyList<ReviewEvalRunRow>> RecentEvalRunsAsync(string? suite, string? variant, int evals, CancellationToken ct)
    {
        var runs = db.ReviewRuns.AsNoTracking().Where(r => r.EvalId != null);
        var replies = db.ReviewEvalReplyRuns.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(suite))
            (runs, replies) = (runs.Where(r => r.EvalSuite == suite), replies.Where(r => r.Suite == suite));
        if (!string.IsNullOrWhiteSpace(variant))
            (runs, replies) = (runs.Where(r => r.EvalVariant == variant), replies.Where(r => r.Variant == variant));
        var take = Math.Max(1, evals);
        var reviewed = await runs.GroupBy(r => r.EvalId).Select(g => new { Id = g.Key!, Started = g.Min(r => r.StartedAt) })
            .OrderByDescending(g => g.Started).Take(take).ToListAsync(ct);
        var asked = await replies.GroupBy(r => r.EvalId).Select(g => new { Id = g.Key, Started = g.Min(r => r.CreatedAt) })
            .OrderByDescending(g => g.Started).Take(take).ToListAsync(ct);
        var ids = reviewed.Concat(asked).GroupBy(g => g.Id).OrderByDescending(g => g.Min(e => e.Started)).Take(take).Select(g => g.Key).ToList();
        return await WithRepliesAsync(db.ReviewRuns.Where(r => r.EvalId != null && ids.Contains(r.EvalId)),
            db.ReviewEvalReplyRuns.Where(r => ids.Contains(r.EvalId)), ct);
    }

    public async Task<IReadOnlyList<ReviewEvalCaseHistory>> LatestCaseRunsAsync(string suite, IReadOnlyCollection<string> cases, string? variant,
        string epoch, int schemaVersion, DateTime now, CancellationToken ct)
    {
        var names = cases.ToList();
        var runs = await db.ReviewRuns.AsNoTracking()
            .Where(r => r.EvalId != null && r.EvalSuite == suite && r.EvalCase != null && names.Contains(r.EvalCase)
                && r.Status != ReviewRunStatus.Queued && r.Status != ReviewRunStatus.Running)
            .OrderByDescending(r => r.StartedAt)
            .Take(IReviewEvalStore.MaxPreviewRuns)
            .Select(r => new { r.Id, Case = r.EvalCase!, Repeat = r.EvalRepeat ?? 1, r.EvalVariant, r.EngineVersion, r.RunOverrides })
            .ToListAsync(ct);
        var latest = runs.GroupBy(r => (r.Case, r.Repeat)).Select(g => g.FirstOrDefault(r => r.EvalVariant == variant) ?? g.First()).ToList();
        var ids = latest.Select(r => r.Id).ToList();
        var steps = await db.ReviewNodeExecutions.AsNoTracking()
            .Where(e => ids.Contains(e.RunId) && (e.CacheKey != null || e.CostUsd > 0 || e.CacheSavedUsd > 0))
            .Select(e => new
            {
                e.RunId, e.NodeId, e.CacheKey, e.CostUsd, e.CacheSavedUsd,
                // GitHub #390: a fan-out item's answer, for the checks a reviewer rated.
                Output = e.ItemKey != null ? e.OutputJson : null,
                Usable = e.CacheKey != null && db.ReviewModelCacheEntries.Any(c => c.Key == e.CacheKey && c.Epoch == epoch
                    && c.SchemaVersion == schemaVersion && (c.ExpiresAt == null || c.ExpiresAt > now)),
            })
            .ToListAsync(ct);
        var byRun = steps.ToLookup(s => s.RunId);
        return latest.Select(r => new ReviewEvalCaseHistory(r.Case, r.Repeat, r.Id, r.EvalVariant,
                byRun[r.Id].Select(s => new ReviewEvalCacheStep(s.NodeId, s.CacheKey, s.Usable, s.CostUsd, s.CacheSavedUsd)
                {
                    Checks = ReviewEvalCacheStep.ReviewerChecks(s.Output),
                    CheckHashes = ReviewEvalCacheStep.KeyedCheckHashes(s.Output),
                }).ToList(),
                r.EngineVersion)
            {
                RunOverridesJson = r.RunOverrides,
            })
            .ToList();
    }

    // GitHub #214: a run's cost is summed over all its executions, the reviewer fan-out items included (the stored run cost left them out).
    private static IQueryable<ReviewEvalRunRow> Rows(IQueryable<ReviewRun> runs) =>
        runs.OrderBy(r => r.EvalCase).ThenBy(r => r.EvalRepeat).ThenBy(r => r.StartedAt)
            .Select(r => new ReviewEvalRunRow(r.EvalId!, r.EvalSuite ?? "", r.EvalCase ?? "", r.EvalVariant, r.EvalRepeat ?? 1, r.Id,
                r.Status, r.Nodes.Sum(n => n.CostUsd), r.StartedAt, r.UpdatedAt, r.EvalCaseSnapshot, r.EvalCaseHash));

    public async Task AddImportAsync(ReviewEvalImport import, CancellationToken ct)
    {
        db.ReviewEvalImports.Add(import);
        await db.SaveChangesAsync(ct);
        db.Entry(import).State = EntityState.Detached;
    }

    public Task<ReviewEvalImport?> FindImportAsync(string evalId, CancellationToken ct) =>
        db.ReviewEvalImports.AsNoTracking().FirstOrDefaultAsync(i => i.EvalId == evalId, ct);

    public async Task<IReadOnlyList<ReviewEvalImport>> RecentImportsAsync(string? suite, string? variant, int limit, CancellationToken ct)
    {
        var imports = db.ReviewEvalImports.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(suite))
            imports = imports.Where(i => i.Suite == suite);
        if (!string.IsNullOrWhiteSpace(variant))
            imports = imports.Where(i => i.Variant == variant);
        return await imports.OrderByDescending(i => i.ImportedAt).Take(Math.Max(1, limit)).ToListAsync(ct);
    }
}
