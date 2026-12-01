using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the gateway's inbound-unconsumed incidents (CARD-0245 S2b). One row per
/// (<see cref="ChannelIngressIncident.Topic"/>, <see cref="ChannelIngressIncident.Partition"/>,
/// <see cref="ChannelIngressIncident.Offset"/>), enforced by a unique key.
/// </summary>
public interface IChannelIngressIncidentStore
{
    /// <summary>
    /// Inserts and commits <paramref name="incident"/>. False when a row with the same topic, partition and offset
    /// already exists, including one a concurrent writer inserted first.
    /// </summary>
    Task<bool> TryAddAsync(ChannelIngressIncident incident, CancellationToken ct);
}
