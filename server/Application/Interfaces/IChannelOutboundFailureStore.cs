using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IChannelOutboundFailureStore
{
    Task<ChannelOutboundDelivery> LockDeliveryAsync(Guid id, CancellationToken ct);
    Task<SessionQueuedMessage?> LockSourceAsync(Guid id, CancellationToken ct);
    Task<List<SessionQueuedMessage>> ReadMembersAsync(Guid deliveryId, CancellationToken ct);
    Task<List<ChatChannel>> ReadDestinationsAsync(string[] keys, CancellationToken ct);
    Task LockDestinationAsync(Guid destinationId, CancellationToken ct);
    Task<Guid?> FindOwnerAsync(Guid id, CancellationToken ct);
    Task<Guid?> FindSessionOwnerAsync(string sessionId, CancellationToken ct);
    void AddLoss(AgentIncident incident, Alert alert);
}
