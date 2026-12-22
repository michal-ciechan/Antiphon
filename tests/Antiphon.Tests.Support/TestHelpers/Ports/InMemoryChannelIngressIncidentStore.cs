using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9: in-memory <see cref="IChannelIngressIncidentStore"/>. It enforces the unique
/// (topic, partition, offset) key the EF store's index enforces, atomically.
/// </summary>
internal sealed class InMemoryChannelIngressIncidentStore : IChannelIngressIncidentStore
{
    public InMemoryRows<ChannelIngressIncident> Incidents { get; } = new(incident => incident.Id);

    public Task<bool> TryAddAsync(ChannelIngressIncident incident, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(incident);
        if (incident.Id == Guid.Empty)
            incident.Id = Guid.NewGuid();
        return Task.FromResult(Incidents.TryInsert(incident, existing => existing.Topic == incident.Topic
            && existing.Partition == incident.Partition && existing.Offset == incident.Offset));
    }
}
