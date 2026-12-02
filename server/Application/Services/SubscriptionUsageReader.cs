using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Read-only seam for CARD-0136. Latest <c>Parsed</c> sample per (Provider, SubscriptionKey).
/// This card builds no threshold, no alert, no switching, and no dispatch pause.
/// </summary>
public sealed class SubscriptionUsageReader
{
    private readonly ISubscriptionUsageSampleReader _samples;
    private readonly TimeProvider _time;

    public SubscriptionUsageReader(ISubscriptionUsageSampleReader samples, TimeProvider time)
    {
        _samples = samples;
        _time = time;
    }

    public async Task<IReadOnlyList<SubscriptionUsageSnapshot>> GetLatestAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var parsed = await _samples.ParsedAsync(ct);

        return parsed
            .GroupBy(s => (s.Provider, s.SubscriptionKey))
            .Select(g => g.OrderByDescending(x => x.ObservedAt).First())
            .Select(s => ToSnapshot(s, now))
            .ToList();
    }

    public async Task<SubscriptionUsageSnapshot?> GetLatestAsync(
        AgentKind provider, string subscriptionKey, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var row = await _samples.LatestParsedAsync(provider, subscriptionKey, ct);
        return row is null ? null : ToSnapshot(row, now);
    }

    private static SubscriptionUsageSnapshot ToSnapshot(
        Domain.Entities.SubscriptionUsageSample s, DateTime now) =>
        new(
            s.Provider,
            s.SubscriptionKey,
            s.PlanLabel,
            s.RemainingPercent!.Value,
            s.ResetsAt,
            s.ObservedAt,
            Age: now - s.ObservedAt);
}
