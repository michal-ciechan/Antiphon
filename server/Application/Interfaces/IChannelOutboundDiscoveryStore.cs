using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the two keyset-paged, untracked reads behind <c>ChannelOutboundDiscoveryService</c>, on the
/// context of the scope each tick opens. A null <c>afterCreatedAt</c> starts from the beginning; otherwise rows strictly
/// after (<c>afterCreatedAt</c>, <c>afterId</c>) in (CreatedAt, Id) order.
/// </summary>
public interface IChannelOutboundDiscoveryStore
{
    /// <summary>The next page of discovery sources (<c>ChannelOutboundEvidence.DiscoverySources</c>).</summary>
    Task<List<SessionQueuedMessage>> ListSourcesAsync(DateTime? afterCreatedAt, Guid afterId, int take, CancellationToken ct);

    /// <summary>
    /// The next page of open capture roots: captured, rootless, reserved, tail not closed, send kind "main" or "machine".
    /// </summary>
    Task<List<ChannelOutboundDelivery>> ListOpenRootsAsync(DateTime? afterCreatedAt, Guid afterId, int take, CancellationToken ct);
}
