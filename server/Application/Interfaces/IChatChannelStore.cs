using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the chat channel and agent rows <c>ChatChannelService</c> reads and writes. One unit of work:
/// a tracked read returns the store's own instance (with its <see cref="ChatChannel.Agent"/> loaded where named), and
/// <see cref="SaveAsync"/> commits the changes to what it returned plus any added channel. Untracked reads are copies.
/// (Provider, ExternalId) is unique.
/// </summary>
public interface IChatChannelStore
{
    /// <summary>Every channel with its agent, untracked, newest activity (LastMessageAt, else CreatedAt) first.</summary>
    Task<IReadOnlyList<ChatChannel>> ListWithAgentsAsync(CancellationToken ct);

    /// <summary>Every channel, untracked, in no particular order.</summary>
    Task<IReadOnlyList<ChatChannel>> ListAsync(CancellationToken ct);

    /// <summary>The channel, untracked, or null.</summary>
    Task<ChatChannel?> FindAsync(Guid channelId, CancellationToken ct);

    /// <summary>The channel with its agent, tracked, or null.</summary>
    Task<ChatChannel?> FindTrackedAsync(Guid channelId, CancellationToken ct);

    /// <summary>The channel of an external conversation (ordinal provider and id) with its agent, tracked, or null.</summary>
    Task<ChatChannel?> FindByConversationAsync(string provider, string conversationId, CancellationToken ct);

    /// <summary>The agent, tracked, or null.</summary>
    Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct);

    /// <summary>The agent with its board, tracked, or null. More than one match throws, as a single-row read would.</summary>
    Task<Agent?> FindAgentWithBoardAsync(Guid agentId, CancellationToken ct);

    /// <summary>The agent, untracked, or null. Synchronous: profile previews are built inside a DTO projection.</summary>
    Agent? FindAgentSnapshot(Guid agentId);

    /// <summary>Whether any channel is bound to the agent.</summary>
    Task<bool> AnyChannelBoundToAsync(Guid agentId, CancellationToken ct);

    /// <summary>Adds a channel for the next <see cref="SaveAsync"/>.</summary>
    void Add(ChatChannel channel);

    Task SaveAsync(CancellationToken ct);

    /// <summary>
    /// Sets LastReplyAt, LastReplyPreview and UpdatedAt on the conversation's channel directly in storage, without
    /// loading it (a set-based update: a tracked instance of the row is not refreshed).
    /// </summary>
    Task StampLastReplyAsync(string provider, string conversationId, DateTime at, string? preview, CancellationToken ct);
}
