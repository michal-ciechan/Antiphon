using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="IReviewLearnBackfillStore"/> over the scope's context.</summary>
public sealed class ReviewLearnBackfillStore(AppDbContext db) : ReviewLearnCaseReadStore(db), IReviewLearnBackfillStore
{
    private readonly AppDbContext _db = db;

    public async Task<(int Total, List<ReviewFindingEvent> Events)> UnsignalledRepliesAsync(string markerPrefix, string? repo, DateTime? since,
        CancellationToken ct)
    {
        var db = _db;
        var query = db.ReviewFindingEvents.Where(e => e.Text != null && e.Text.Contains(markerPrefix)
            && !db.ReviewLearnSignals.Any(s => s.FindingEventId == e.Id)
            && db.ReviewFindings.Any(f => f.Id == e.FindingId && !f.Flags.Contains(IReviewLearnBackfillStore.ExternalFlag)
                && (repo == null || db.ReviewRuns.Any(r => r.Id == f.RunId && r.Subject.Repo == repo))));
        if (since is { } from)
            query = query.Where(e => e.CreatedAt >= from);
        var total = await query.CountAsync(ct);
        var events = await query.OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).Take(IReviewLearnBackfillStore.MaxReplies).ToListAsync(ct);
        return (total, events);
    }

    public Task<Dictionary<Guid, ReviewRun>> RunsWithSubjectAsync(List<Guid> runIds, CancellationToken ct) =>
        _db.ReviewRuns.AsNoTracking().Include(r => r.Subject).Where(r => runIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);

    public void AddSignal(ReviewLearnSignal signal) => _db.ReviewLearnSignals.Add(signal);
}
