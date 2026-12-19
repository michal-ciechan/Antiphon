using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the parsed subscription-usage samples <c>SubscriptionUsageReader</c> projects. Only samples with
/// <see cref="SubscriptionUsageParseStatus.Parsed"/> and a remaining percentage are returned, untracked.
/// </summary>
public interface ISubscriptionUsageSampleReader
{
    /// <summary>Every parsed sample with a remaining percentage, in no particular order.</summary>
    Task<IReadOnlyList<SubscriptionUsageSample>> ParsedAsync(CancellationToken ct);

    /// <summary>
    /// CARD-2246: the newest such sample for each (provider, subscription key (ordinal)), in no particular order.
    /// When two samples share the newest <c>ObservedAt</c>, either one may be returned.
    /// </summary>
    Task<IReadOnlyList<SubscriptionUsageSample>> LatestParsedPerKeyAsync(CancellationToken ct);

    /// <summary>The newest such sample for the provider and subscription key (ordinal), or null.</summary>
    Task<SubscriptionUsageSample?> LatestParsedAsync(AgentKind provider, string subscriptionKey, CancellationToken ct);
}
