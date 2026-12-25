using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IChannelOutboundStore
{
    Task<ChatChannel?> FindCaptureChannelAsync(string provider, string conversationId, CancellationToken ct);
    Task<ChatChannel?> FindSendChannelAsync(string provider, string conversationId, CancellationToken ct);
    Task<ChatChannel?> FindChannelAsync(Guid channelId, CancellationToken ct);
    Task<ChannelOutboundDelivery> ReadDeliveryAsync(Guid id, CancellationToken ct);
    Task<ChannelOutboundDelivery?> FindTailAsync(Guid rootId, long firstTextSequence, CancellationToken ct);
    Task<ChannelOutboundDelivery?> FindRootAsync(Guid sessionId, long promptSequence, Guid channelId, CancellationToken ct);
    Task<string?> FindCaptureBundleAsync(Guid id, CancellationToken ct);
    Task<string?> FindSourceBundleAsync(Guid id, CancellationToken ct);
    Task<Guid> FindProjectAsync(Guid? agentId, CancellationToken ct);
    Task<Guid?> FindOptionalProjectAsync(Guid? agentId, CancellationToken ct);
    Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct);
    Task<string> ReadSessionCwdAsync(Guid sessionId, CancellationToken ct);
    void Add(ChannelOutboundDelivery delivery);
    Task MarkSuppressedAsync(Guid[] memberIds, Guid deliveryId, DateTime now, CancellationToken ct);
    Task<int> AdvanceRootAsync(ChannelOutboundDelivery root, long lastTextSequence, CancellationToken ct);
    Task CloseTailAsync(ChannelOutboundDelivery root, DateTime? terminalGeneration, DateTime closedAt, CancellationToken ct);
    Task<ChannelOutboundDelivery?> FindTrackedDeliveryAsync(Guid id, CancellationToken ct);
    Task<bool> HasOlderIntentAsync(Guid channelId, CancellationToken ct);
    Task<ChannelOutboundDelivery?> FindBySourceKeyAsync(string key, CancellationToken ct);
    Task<int> CountPendingAsync(Guid channelId, CancellationToken ct);
    Task SetDirectClaimAsync(Guid[] memberIds, long promptSequence, long lastTextSequence, string provider, string? conversationId, string? replyHandle, CancellationToken ct);
    Task CompleteDirectClaimAsync(Guid[] memberIds, long promptSequence, long lastTextSequence, CancellationToken ct);
    Task ReleaseDirectTailAsync(Guid[] memberIds, long lastTextSequence, long firstTextSequence, CancellationToken ct);
    Task ReleaseDirectRootAsync(Guid[] memberIds, DateTime now, CancellationToken ct);
    Task<SessionQueuedMessage> LockSourceMemberAsync(Guid id, CancellationToken ct);
    Task<int> ClaimSourceMembersAsync(Guid[] memberIds, Guid? deliveryId, DateTime? settledAt, CancellationToken ct);
    bool IsDuplicateKey(Exception exception);
    Task LockChannelAsync(Guid channelId, CancellationToken ct);
}
