using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="ISubscriptionUsageSampleReader"/> over the caller's <see cref="AppDbContext"/>.</summary>
public sealed class SubscriptionUsageSampleReader(AppDbContext db) : ISubscriptionUsageSampleReader
{
    public async Task<IReadOnlyList<SubscriptionUsageSample>> ParsedAsync(CancellationToken ct) =>
        await db.SubscriptionUsageSamples.AsNoTracking()
            .Where(s => s.ParseStatus == SubscriptionUsageParseStatus.Parsed && s.RemainingPercent != null)
            .ToListAsync(ct);

    // CARD-2246 S1: the pre-fix behaviour moved behind the new seam (loads every retained sample).
    public async Task<IReadOnlyList<SubscriptionUsageSample>> LatestParsedPerKeyAsync(CancellationToken ct) =>
        (await ParsedAsync(ct))
            .GroupBy(s => (s.Provider, s.SubscriptionKey))
            .Select(g => g.OrderByDescending(x => x.ObservedAt).First())
            .ToList();

    public Task<SubscriptionUsageSample?> LatestParsedAsync(
        AgentKind provider, string subscriptionKey, CancellationToken ct) =>
        db.SubscriptionUsageSamples.AsNoTracking()
            .Where(s => s.Provider == provider
                && s.SubscriptionKey == subscriptionKey
                && s.ParseStatus == SubscriptionUsageParseStatus.Parsed
                && s.RemainingPercent != null)
            .OrderByDescending(s => s.ObservedAt)
            .FirstOrDefaultAsync(ct);
}
