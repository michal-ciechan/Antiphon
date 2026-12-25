using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ChannelOutboundStore(AppDbContext db) : IChannelOutboundStore
{
    public Task<ChatChannel?> FindCaptureChannelAsync(string provider, string conversationId, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking().SingleOrDefaultAsync(c =>
            c.Provider == provider && c.ExternalId == conversationId, ct);

    public Task<ChatChannel?> FindSendChannelAsync(string provider, string conversationId, CancellationToken ct) =>
        db.ChatChannels
            .SingleOrDefaultAsync(c => c.Provider == provider && c.ExternalId == conversationId, ct);

    public Task<ChatChannel?> FindChannelAsync(Guid channelId, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == channelId, ct);

    public Task<ChannelOutboundDelivery> ReadDeliveryAsync(Guid id, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == id, ct);

    public Task<ChannelOutboundDelivery?> FindTailAsync(Guid rootId, long firstTextSequence, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.AsNoTracking().SingleOrDefaultAsync(d =>
            d.RootDeliveryId == rootId && d.FirstTextSequence == firstTextSequence, ct);

    public Task<ChannelOutboundDelivery?> FindRootAsync(Guid sessionId, long promptSequence, Guid channelId, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.AsNoTracking().SingleOrDefaultAsync(d =>
            d.SourceSessionId == sessionId && d.PromptSequence == promptSequence
            && d.ChannelId == channelId && d.RootDeliveryId == null && d.CaptureJson != null
            && (d.SendKind == "main" || d.SendKind == "machine"), ct);

    public Task<string?> FindCaptureBundleAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id == id)
            .Select(t => t.DeliverableBundleDir).SingleOrDefaultAsync(ct);

    public Task<string?> FindSourceBundleAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id == id)
            .Select(t => t.DeliverableBundleDir).FirstOrDefaultAsync(ct);

    public Task<Guid> FindProjectAsync(Guid? agentId, CancellationToken ct) =>
        db.Agents.Where(a => a.Id == agentId)
            .Join(db.Boards, a => a.BoardId, b => b.Id, (a, b) => b.ProjectId).FirstOrDefaultAsync(ct);

    public Task<Guid?> FindOptionalProjectAsync(Guid? agentId, CancellationToken ct) =>
        db.Agents.Where(a => a.Id == agentId)
            .Join(db.Boards, a => a.BoardId, b => b.Id, (a, b) => (Guid?)b.ProjectId)
            .FirstOrDefaultAsync(ct);

    public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == agentId, ct);

    public Task<string> ReadSessionCwdAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.Where(s => s.Id == sessionId)
            .Select(s => s.Cwd).SingleAsync(ct);

    public void Add(ChannelOutboundDelivery delivery) =>
        db.ChannelOutboundDeliveries.Add(delivery);

    public Task MarkSuppressedAsync(Guid[] memberIds, Guid deliveryId, DateTime now, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => memberIds.Contains(m.Id)
            && m.ChannelOutboundDeliveryId == deliveryId)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.ChannelReplySettledAt, now), ct);

    public Task<int> AdvanceRootAsync(ChannelOutboundDelivery root, long lastTextSequence, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.Where(d => d.Id == root.Id
            && d.Version == root.Version && d.ReservedThroughSequence == root.ReservedThroughSequence)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ReservedThroughSequence, lastTextSequence)
                .SetProperty(d => d.Version, d => d.Version + 1), ct);

    public Task CloseTailAsync(ChannelOutboundDelivery root, DateTime? terminalGeneration, DateTime closedAt, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.Where(d => d.Id == root.Id && d.Version == root.Version
            && d.ReservedThroughSequence == root.ReservedThroughSequence && d.TailClosedAt == null
            && (terminalGeneration == null || db.AgentSessions.Any(s => s.Id == d.SourceSessionId
                && s.StartedAt == terminalGeneration
                && (s.Status == SessionStatus.Stopped || s.Status == SessionStatus.Failed))))
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.TailClosedAt, closedAt)
                .SetProperty(d => d.Version, d => d.Version + 1), ct);

    public Task<ChannelOutboundDelivery?> FindTrackedDeliveryAsync(Guid id, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.SingleOrDefaultAsync(d => d.Id == id, ct);

    public Task<bool> HasOlderIntentAsync(Guid channelId, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.AnyAsync(d =>
            d.ChannelId == channelId && d.State != ChannelOutboundDeliveryState.Published
            && d.State != ChannelOutboundDeliveryState.Suppressed
            && d.State != ChannelOutboundDeliveryState.Failed, ct);

    public Task<ChannelOutboundDelivery?> FindBySourceKeyAsync(string key, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.AsNoTracking()
            .SingleOrDefaultAsync(d => d.SourceKey == key, ct);

    public Task<int> CountPendingAsync(Guid channelId, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.CountAsync(d =>
            d.ChannelId == channelId && d.State == ChannelOutboundDeliveryState.Pending, ct);

    public Task SetDirectClaimAsync(Guid[] memberIds, long promptSequence, long lastTextSequence, string provider, string? conversationId, string? replyHandle, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => memberIds.Contains(m.Id)).ExecuteUpdateAsync(s =>
            s.SetProperty(m => m.DirectReplyPromptSequence, promptSequence)
                .SetProperty(m => m.DirectReplyPendingThroughSequence, lastTextSequence)
                .SetProperty(m => m.DirectReplyProvider, provider)
                .SetProperty(m => m.DirectReplyConversationId, conversationId)
                .SetProperty(m => m.DirectReplyHandle, replyHandle), ct);

    public Task CompleteDirectClaimAsync(Guid[] memberIds, long promptSequence, long lastTextSequence, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => memberIds.Contains(m.Id)
            && m.DirectReplyPromptSequence == promptSequence
            && m.DirectReplyPendingThroughSequence == lastTextSequence)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.DirectReplyThroughSequence, lastTextSequence)
                .SetProperty(m => m.DirectReplyPendingThroughSequence, (long?)null), ct);

    public Task ReleaseDirectTailAsync(Guid[] memberIds, long lastTextSequence, long firstTextSequence, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => memberIds.Contains(m.Id)
            && m.DirectReplyPendingThroughSequence == lastTextSequence
            && m.DirectReplyThroughSequence == firstTextSequence - 1)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.DirectReplyPendingThroughSequence, (long?)null), ct);

    public Task ReleaseDirectRootAsync(Guid[] memberIds, DateTime now, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => memberIds.Contains(m.Id)
            && m.ChannelReplySettledAt == now && m.ChannelOutboundDeliveryId == null)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.ChannelReplySettledAt, (DateTime?)null)
                .SetProperty(m => m.DirectReplyPromptSequence, (long?)null)
                .SetProperty(m => m.DirectReplyPendingThroughSequence, (long?)null)
                .SetProperty(m => m.DirectReplyProvider, (string?)null)
                .SetProperty(m => m.DirectReplyConversationId, (string?)null)
                .SetProperty(m => m.DirectReplyHandle, (string?)null),
                ct);

    public Task<SessionQueuedMessage> LockSourceMemberAsync(Guid id, CancellationToken ct) =>
        db.SessionQueuedMessages.FromSqlInterpolated(
            $"SELECT * FROM \"SessionQueuedMessages\" WHERE \"Id\" = {id} FOR UPDATE")
            .AsNoTracking().SingleAsync(ct);

    public Task<int> ClaimSourceMembersAsync(Guid[] memberIds, Guid? deliveryId, DateTime? settledAt, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => memberIds.Contains(m.Id)
            && m.ChannelOutboundDeliveryId == null && m.ChannelReplySettledAt == null
            && m.ChannelReplyDiscoveryClosedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.ChannelOutboundDeliveryId, deliveryId)
                .SetProperty(m => m.ChannelReplySettledAt, settledAt), ct);

    public bool IsDuplicateKey(Exception exception) =>
        exception is DbUpdateException { InnerException: Npgsql.PostgresException
            { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation } };

    public Task LockChannelAsync(Guid channelId, CancellationToken ct)
    {
        // The existing 64-bit key also serializes callers outside this store.
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("channel-outbound:" + channelId.ToString("N")));
        var key = BitConverter.ToInt64(bytes, 0);
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})", ct);
    }
}
