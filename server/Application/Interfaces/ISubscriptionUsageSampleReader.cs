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

    /// <summary>The newest such sample for the provider and subscription key (ordinal), or null.</summary>
    Task<SubscriptionUsageSample?> LatestParsedAsync(AgentKind provider, string subscriptionKey, CancellationToken ct);
}
