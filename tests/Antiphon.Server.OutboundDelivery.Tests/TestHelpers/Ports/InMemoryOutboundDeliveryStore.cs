using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>Models single-writer legacy publication. Lease races and locks use PostgreSQL witnesses.</summary>
internal sealed class InMemoryOutboundDeliveryStore : IChannelOutboundDeliveryStore
{
    private readonly InMemoryRows<ChannelOutboundDelivery> _deliveries;
    private readonly InMemoryRows<SessionQueuedMessage> _members;
    private readonly InMemoryRows<ChatChannel> _channels;
    private readonly Dictionary<Guid, ChannelOutboundDelivery> _trackedDeliveries = [];
    private readonly Dictionary<Guid, SessionQueuedMessage> _trackedMembers = [];
    private readonly Dictionary<Guid, ChatChannel> _trackedChannels = [];

    public InMemoryOutboundDeliveryStore(InMemoryUnitOfWork work, Guid projectId, ChatChannel channel)
    {
        ProjectId = projectId;
        _deliveries = work.Database.Table(new InMemoryRows<ChannelOutboundDelivery>(d => d.Id), d => d.Id);
        _members = work.Database.Table(new InMemoryRows<SessionQueuedMessage>(m => m.Id), m => m.Id);
        _channels = work.Database.Table(new InMemoryRows<ChatChannel>(c => c.Id), c => c.Id);
        _channels.Insert(channel);
        work.Participate(
            () =>
            {
                foreach (var row in _trackedDeliveries.Values) _deliveries.Update(row);
                foreach (var row in _trackedMembers.Values) _members.Update(row);
                foreach (var row in _trackedChannels.Values) _channels.Update(row);
            },
            () =>
            {
                _trackedDeliveries.Clear();
                _trackedMembers.Clear();
                _trackedChannels.Clear();
            });
    }

    private Guid ProjectId { get; }
    public InMemoryRows<ChannelOutboundDelivery> Deliveries => _deliveries;
    public InMemoryRows<SessionQueuedMessage> Members => _members;
    public InMemoryRows<ChatChannel> Channels => _channels;
    public InMemoryRows<AgentTask> Tasks { get; } = new(t => t.Id);

    public Task<List<OutboundSendCandidate>> ReadSendPageAsync(DateTime now, bool canPrepare, bool unified,
        DateTime? after, Guid? afterId, int pageSize, CancellationToken ct) =>
        Task.FromResult(_deliveries.Snapshot()
            .Where(d => d.State is ChannelOutboundDeliveryState.Converting or ChannelOutboundDeliveryState.Ready
                && (d.LeaseUntil is null || d.LeaseUntil <= now))
            .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).Take(pageSize)
            .Select(d => new OutboundSendCandidate(d.Id, d.Version, d.State, d.CreatedAt)).ToList());

    public Task<int> ClaimAsync(Guid id, long version, Guid owner, DateTime now, DateTime leaseUntil, CancellationToken ct) =>
        Task.FromResult(_deliveries.UpdateWhere(d => d.Id == id && d.Version == version
            && (d.LeaseUntil is null || d.LeaseUntil <= now), d =>
        {
            d.Version++;
            d.LeaseOwner = owner;
            d.LeaseUntil = leaseUntil;
        }));

    public async Task<ChannelOutboundDelivery> ReadDeliveryAsync(Guid id, CancellationToken ct) =>
        await FindDeliveryAsync(id, ct) ?? throw new InvalidOperationException("Missing delivery.");

    public Task<ChannelOutboundDelivery?> FindDeliveryAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(_trackedDeliveries.TryGetValue(id, out var tracked)
            ? tracked
            : _deliveries.FirstOrDefault(d => d.Id == id) is { } row ? _trackedDeliveries[id] = row : null);

    public Task ReleaseAsync(Guid id, Guid owner, CancellationToken ct)
    {
        _deliveries.UpdateWhere(d => d.Id == id && d.LeaseOwner == owner
            && d.State != ChannelOutboundDeliveryState.Publishing, d =>
        {
            d.LeaseOwner = null;
            d.LeaseUntil = null;
        });
        return Task.CompletedTask;
    }

    public Task<bool> OwnsLeaseAsync(Guid id, long version, Guid owner, DateTime now,
        ChannelOutboundDeliveryState? state, CancellationToken ct) =>
        Task.FromResult(_deliveries.Any(d => d.Id == id && d.Version == version && d.LeaseOwner == owner
            && d.LeaseUntil > now && (state is null || d.State == state)));

    public Task<AgentTask?> FindTaskAsync(Guid id, bool tracked, CancellationToken ct) =>
        tracked ? throw new NotSupportedException() : Task.FromResult(Tasks.FirstOrDefault(t => t.Id == id));

    public Task<bool> HasEarlierUnsettledAsync(ChannelOutboundDelivery delivery, CancellationToken ct) =>
        Task.FromResult(_deliveries.Any(d => d.ChannelId == delivery.ChannelId
            && (d.CreatedAt < delivery.CreatedAt || d.CreatedAt == delivery.CreatedAt && d.Id.CompareTo(delivery.Id) < 0)
            && d.State is not (ChannelOutboundDeliveryState.Published or ChannelOutboundDeliveryState.Suppressed
                or ChannelOutboundDeliveryState.Failed)));

    public Task<List<SessionQueuedMessage>> ReadMembersAsync(Guid id, CancellationToken ct)
    {
        var rows = _members.Snapshot().Where(m => m.ChannelOutboundDeliveryId == id).ToList();
        foreach (var row in rows) _trackedMembers.Add(row.Id, row);
        return Task.FromResult(rows);
    }

    public Task<ChatChannel> ReadChannelAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(_trackedChannels[id] = _channels.Snapshot().Single(c => c.Id == id));

    public Task<ChatChannel?> FindChannelAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(_channels.FirstOrDefault(c => c.Id == id));

    public Task<Guid?> FindProjectAsync(Guid? agentId, CancellationToken ct) =>
        Task.FromResult<Guid?>(_channels.Any(c => c.AgentId == agentId) ? ProjectId : null);

    public bool IsConcurrencyConflict(Exception error) => false;

    public Task<List<OutboundRepairCandidate>> ReadRepairPageAsync(DateTime? after, Guid? afterId, int pageSize, CancellationToken ct) => throw new NotSupportedException();
    public Task LockDestinationAsync(Guid channelId, CancellationToken ct) => throw new NotSupportedException();
    public Task<int> CountPendingAsync(Guid channelId, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> ConversionCapacityExhaustedAsync(Guid converterId, CancellationToken ct) => throw new NotSupportedException();
    public Task<IAsyncDisposable> AcquireConversionLockAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task CancelQueuedConversionAsync(Guid taskId, DateTime completedAt, CancellationToken ct) => throw new NotSupportedException();
    public Task<ChannelOutboundDelivery> LockPublicationAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
    public Task RetryPublicationAsync(ChannelOutboundDelivery delivery, Guid owner, DateTime now, ChannelOutboundDeliveryState state, string reason, DateTime? due, CancellationToken ct) => throw new NotSupportedException();
}
