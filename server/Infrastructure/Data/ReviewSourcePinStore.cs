using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="IReviewSourcePinStore"/> over the caller's <see cref="AppDbContext"/>.</summary>
public sealed class ReviewSourcePinStore(AppDbContext db) : IReviewSourcePinStore
{
    public async Task<IReadOnlyList<ReviewSourcePinEvent>> EventsForAsync(
        IReadOnlyCollection<string> sourceNames, CancellationToken ct) =>
        await db.ReviewSourcePinEvents.AsNoTracking().Where(e => sourceNames.Contains(e.SourceName)).ToListAsync(ct);

    public async Task<IReadOnlyList<ReviewSourcePinEvent>> HistoryAsync(string sourceName, CancellationToken ct) =>
        await db.ReviewSourcePinEvents.AsNoTracking().Where(e => e.SourceName == sourceName)
            .OrderByDescending(e => e.At).ToListAsync(ct);

    public async Task AddAsync(ReviewSourcePinEvent pinEvent, CancellationToken ct)
    {
        db.ReviewSourcePinEvents.Add(pinEvent);
        await db.SaveChangesAsync(ct);
    }
}
