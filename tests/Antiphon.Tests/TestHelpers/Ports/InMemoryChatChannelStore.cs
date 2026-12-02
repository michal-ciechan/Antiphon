using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9: in-memory <see cref="IChatChannelStore"/>, one unit of work over its own
/// <see cref="Channels"/> and <see cref="Agents"/> tables. Tracked reads hand out (and remember) the store's own
/// copies, untracked reads fresh copies; <see cref="SaveAsync"/> writes back every tracked row and inserts added
/// channels, refusing a duplicate (Provider, ExternalId), the unique index. The reply stamp writes storage directly,
/// as the EF store's set-based update does.
/// </summary>
internal sealed class InMemoryChatChannelStore : IChatChannelStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ChatChannel> _trackedChannels = [];
    private readonly Dictionary<Guid, Agent> _trackedAgents = [];
    private readonly List<ChatChannel> _added = [];

    public InMemoryRows<ChatChannel> Channels { get; } = new(channel => channel.Id);
    public InMemoryRows<Agent> Agents { get; } = new(agent => agent.Id);

    public Task<IReadOnlyList<ChatChannel>> ListWithAgentsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ChatChannel>>(Channels.Snapshot()
            .Select(WithAgentCopy)
            .OrderByDescending(c => c.LastMessageAt ?? c.CreatedAt)
            .ToList());

    public Task<IReadOnlyList<ChatChannel>> ListAsync(CancellationToken ct) =>
        Task.FromResult(Channels.Snapshot());

    public Task<ChatChannel?> FindAsync(Guid channelId, CancellationToken ct) =>
        Task.FromResult(Channels.FirstOrDefault(c => c.Id == channelId));

    public Task<ChatChannel?> FindTrackedAsync(Guid channelId, CancellationToken ct) =>
        Task.FromResult(Track(c => c.Id == channelId));

    public Task<ChatChannel?> FindByConversationAsync(string provider, string conversationId, CancellationToken ct) =>
        Task.FromResult(Track(c => string.Equals(c.Provider, provider, StringComparison.Ordinal)
            && string.Equals(c.ExternalId, conversationId, StringComparison.Ordinal)));

    public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) => Task.FromResult(TrackAgent(agentId));

    public Task<Agent?> FindAgentWithBoardAsync(Guid agentId, CancellationToken ct) =>
        throw new NotSupportedException("No in-memory board rows: outbound profile validation needs the EF store.");

    public Agent? FindAgentSnapshot(Guid agentId) => Agents.FirstOrDefault(a => a.Id == agentId);

    public Task<bool> AnyChannelBoundToAsync(Guid agentId, CancellationToken ct) =>
        Task.FromResult(Channels.Any(c => c.AgentId == agentId));

    public void Add(ChatChannel channel)
    {
        lock (_gate)
        {
            if (channel.Id == Guid.Empty)
                channel.Id = Guid.NewGuid();
            _added.Add(channel);
        }
    }

    public Task SaveAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var channel in _trackedChannels.Values)
                if (!Channels.Update(channel))
                    throw new InvalidOperationException($"Channel {channel.Id} no longer exists.");
            foreach (var agent in _trackedAgents.Values)
                if (!Agents.Update(agent))
                    throw new InvalidOperationException($"Agent {agent.Id} no longer exists.");
            foreach (var channel in _added)
            {
                if (!Channels.TryInsert(channel, existing => existing.Provider == channel.Provider
                        && existing.ExternalId == channel.ExternalId))
                    throw new InvalidOperationException(
                        $"A channel for {channel.Provider}/{channel.ExternalId} already exists.");
                _trackedChannels[channel.Id] = channel;
            }
            _added.Clear();
        }
        return Task.CompletedTask;
    }

    public Task StampLastReplyAsync(
        string provider, string conversationId, DateTime at, string? preview, CancellationToken ct)
    {
        foreach (var row in Channels.Snapshot().Where(c => c.Provider == provider && c.ExternalId == conversationId))
            Channels.Edit(row.Id, stored =>
            {
                stored.LastReplyAt = at;
                stored.LastReplyPreview = preview;
                stored.UpdatedAt = at;
            });
        return Task.CompletedTask;
    }

    private ChatChannel? Track(Func<ChatChannel, bool> match)
    {
        lock (_gate)
        {
            var tracked = _trackedChannels.Values.FirstOrDefault(match) ?? _added.FirstOrDefault(match);
            if (tracked is not null)
                return tracked;
            var row = Channels.FirstOrDefault(match);
            if (row is null)
                return null;
            row.Agent = row.AgentId is Guid agentId ? TrackAgent(agentId) : null;
            _trackedChannels[row.Id] = row;
            return row;
        }
    }

    private Agent? TrackAgent(Guid agentId)
    {
        lock (_gate)
        {
            if (_trackedAgents.TryGetValue(agentId, out var tracked))
                return tracked;
            var row = Agents.FirstOrDefault(a => a.Id == agentId);
            if (row is not null)
                _trackedAgents[agentId] = row;
            return row;
        }
    }

    private ChatChannel WithAgentCopy(ChatChannel channel)
    {
        channel.Agent = channel.AgentId is Guid agentId ? Agents.FirstOrDefault(a => a.Id == agentId) : null;
        return channel;
    }
}
