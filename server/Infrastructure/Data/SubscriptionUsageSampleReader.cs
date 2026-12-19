using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="ISubscriptionUsageSampleReader"/> over the caller's <see cref="AppDbContext"/>.</summary>
public sealed class SubscriptionUsageSampleReader(AppDbContext db) : ISubscriptionUsageSampleReader
{
    // CARD-2246: Postgres picks the newest row per key (ROW_NUMBER over (Provider, SubscriptionKey) by ObservedAt
    // descending, the order of IX_SubscriptionUsageSamples_Provider_SubscriptionKey_ObservedAt); only those rows leave
    // the database.
    public async Task<IReadOnlyList<SubscriptionUsageSample>> LatestParsedPerKeyAsync(CancellationToken ct) =>
        await Parsed()
            .GroupBy(s => new { s.Provider, s.SubscriptionKey })
            .Select(g => g.OrderByDescending(s => s.ObservedAt).First())
            .ToListAsync(ct);

    public Task<SubscriptionUsageSample?> LatestParsedAsync(
        AgentKind provider, string subscriptionKey, CancellationToken ct) =>
        Parsed()
            .Where(s => s.Provider == provider && s.SubscriptionKey == subscriptionKey)
            .OrderByDescending(s => s.ObservedAt)
            .FirstOrDefaultAsync(ct);

    private IQueryable<SubscriptionUsageSample> Parsed() =>
        db.SubscriptionUsageSamples.AsNoTracking()
            .Where(s => s.ParseStatus == SubscriptionUsageParseStatus.Parsed && s.RemainingPercent != null);
}
