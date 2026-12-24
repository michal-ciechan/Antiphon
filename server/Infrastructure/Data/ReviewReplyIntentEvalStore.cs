using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #387: <see cref="IReviewReplyIntentEvalStore"/> over the scoped <see cref="AppDbContext"/>.</summary>
public sealed class ReviewReplyIntentEvalStore(AppDbContext db) : IReviewReplyIntentEvalStore
{
    public async Task AddAsync(IReadOnlyList<ReviewEvalReplyRun> runs, CancellationToken ct)
    {
        db.ReviewEvalReplyRuns.AddRange(runs);
        await db.SaveChangesAsync(ct);
        foreach (var run in runs)
            db.Entry(run).State = EntityState.Detached;
    }

    public async Task<ReviewEvalReplyRun?> ClaimNextAsync(DateTime now, DateTime staleBefore, CancellationToken ct)
    {
        while (true)
        {
            var open = db.ReviewEvalReplyRuns.Where(r => r.Status == ReviewRunStatus.Queued
                || (r.Status == ReviewRunStatus.Running && r.ClaimedAt < staleBefore));
            var id = await open.OrderBy(r => r.CreatedAt).ThenBy(r => r.Case).ThenBy(r => r.Repeat).Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct);
            if (id is null)
                return null;
            var claimed = await open.Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReviewRunStatus.Running)
                .SetProperty(r => r.ClaimedAt, now).SetProperty(r => r.UpdatedAt, now), ct);
            if (claimed == 1)
                return await db.ReviewEvalReplyRuns.AsNoTracking().SingleAsync(r => r.Id == id, ct);
        }
    }

    public async Task<bool> FinishAsync(ReviewEvalReplyRun run, CancellationToken ct) =>
        await db.ReviewEvalReplyRuns.Where(r => r.Id == run.Id && r.Status == ReviewRunStatus.Running && r.ClaimedAt == run.ClaimedAt)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, run.Status).SetProperty(r => r.ResultJson, run.ResultJson)
                .SetProperty(r => r.CostUsd, run.CostUsd).SetProperty(r => r.SavedUsd, run.SavedUsd)
                .SetProperty(r => r.CredentialProfile, run.CredentialProfile).SetProperty(r => r.UpdatedAt, run.UpdatedAt), ct) == 1;
}
