using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9, round (d): <see cref="IReviewFindingSyncStore"/>, the sync's three reads with their captured names.</summary>
public sealed class ReviewFindingSyncStore(AppDbContext db) : IReviewFindingSyncStore
{
    public Task<List<Guid>> PendingFindingIdsAsync(CancellationToken ct) =>
        db.ReviewFindingEvents
            .Where(e => e.SyncState == ReviewSyncState.Pending)
            .Join(db.ReviewFindings, e => e.FindingId, f => f.Id, (e, f) => new { Event = e, f.RunId })
            .Where(x => db.ReviewIterations.Any(i => i.RunId == x.RunId && i.HeadSha != null))
            .OrderBy(x => x.Event.CreatedAt)
            .Take(IReviewFindingSyncStore.MaxEventsPerPass)
            .Select(x => x.Event.FindingId)
            .Distinct()
            .ToListAsync(ct);

    public Task<List<ReviewFinding>> TrackedFindingsAsync(List<Guid> pending, CancellationToken ct) =>
        db.ReviewFindings.Include(f => f.Events).Where(f => pending.Contains(f.Id)).ToListAsync(ct);

    public Task<Dictionary<Guid, ReviewFindingSyncRun>> RunsAsync(List<Guid> runIds, CancellationToken ct) =>
        db.ReviewRuns.Where(r => runIds.Contains(r.Id)).Select(r => new ReviewFindingSyncRun(
                r.Id, r.Subject, r.EffectivePolicy,
                r.Iterations.OrderByDescending(i => i.Iteration).Select(i => i.HeadSha).FirstOrDefault()))
            .ToDictionaryAsync(r => r.Id, ct);
}
