using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="IReviewLearnCaseReadStore"/> over the scope's context.</summary>
public class ReviewLearnCaseReadStore(AppDbContext db) : IReviewLearnCaseReadStore
{
    public Task<Dictionary<Guid, ReviewFinding>> FindingsByIdAsync(List<Guid> findingIds, CancellationToken ct) =>
        db.ReviewFindings.AsNoTracking().Where(f => findingIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, ct);

    public Task<Dictionary<Guid, ReviewRun>> RunsWithIterationsAsync(List<Guid> runIds, CancellationToken ct) =>
        db.ReviewRuns.AsNoTracking().Include(r => r.Subject).Include(r => r.Iterations).Where(r => runIds.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, ct);

    public Task<Dictionary<Guid, ReviewFindingEvent>> EventsByIdAsync(List<Guid> eventIds, CancellationToken ct) =>
        db.ReviewFindingEvents.AsNoTracking().Where(e => eventIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
}
