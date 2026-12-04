using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public sealed record OutboundSendCandidate(Guid Id, long Version, ChannelOutboundDeliveryState State, DateTime CreatedAt);
public sealed record OutboundRepairCandidate(Guid Id, DateTime CreatedAt);

public interface IChannelOutboundDeliveryStore
{
    Task<List<OutboundSendCandidate>> ReadSendPageAsync(DateTime now, bool canPrepare, bool unified, DateTime? after, Guid? afterId, int pageSize, CancellationToken ct);
    Task<List<OutboundRepairCandidate>> ReadRepairPageAsync(DateTime? after, Guid? afterId, int pageSize, CancellationToken ct);
    Task<int> ClaimAsync(Guid id, long version, Guid owner, DateTime now, DateTime leaseUntil, CancellationToken ct);
    Task<ChannelOutboundDelivery> ReadDeliveryAsync(Guid id, CancellationToken ct);
    Task<ChannelOutboundDelivery?> FindDeliveryAsync(Guid id, CancellationToken ct);
    Task ReleaseAsync(Guid id, Guid owner, CancellationToken ct);
    Task<bool> OwnsLeaseAsync(Guid id, long version, Guid owner, DateTime now, ChannelOutboundDeliveryState? state, CancellationToken ct);
    Task LockDestinationAsync(Guid channelId, CancellationToken ct);
    Task<int> CountPendingAsync(Guid channelId, CancellationToken ct);
    Task<bool> ConversionCapacityExhaustedAsync(Guid converterId, CancellationToken ct);
    Task<IAsyncDisposable> AcquireConversionLockAsync(CancellationToken ct);
    Task CancelQueuedConversionAsync(Guid taskId, DateTime completedAt, CancellationToken ct);
    Task<AgentTask?> FindTaskAsync(Guid id, bool tracked, CancellationToken ct);
    Task<bool> HasEarlierUnsettledAsync(ChannelOutboundDelivery delivery, CancellationToken ct);
    Task<List<SessionQueuedMessage>> ReadMembersAsync(Guid id, CancellationToken ct);
    Task<ChatChannel> ReadChannelAsync(Guid id, CancellationToken ct);
    Task<ChannelOutboundDelivery> LockPublicationAsync(Guid id, CancellationToken ct);
    Task RetryPublicationAsync(ChannelOutboundDelivery delivery, Guid owner, DateTime now, ChannelOutboundDeliveryState state, string reason, DateTime? due, CancellationToken ct);
    Task<ChatChannel?> FindChannelAsync(Guid id, CancellationToken ct);
    Task<Guid?> FindProjectAsync(Guid? agentId, CancellationToken ct);
    bool IsConcurrencyConflict(Exception error);
}
