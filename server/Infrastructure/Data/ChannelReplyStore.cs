using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ChannelReplyStore(AppDbContext db) : IChannelReplyStore
{
    public IChannelOutboundTerminalTranscriptStore TerminalTranscript { get; } = new ChannelOutboundTerminalTranscriptStore(db);

    public IGrokRulesStore GrokRules { get; } = new GrokRulesStore(db);

    public IChannelOutboundFailureStore Failures { get; } = new ChannelOutboundFailureStore(db);

    public IUnitOfWork Work { get; } = new EfUnitOfWork(db);

    /// <summary>
    /// A channel message that has reached the agent and is still owed a reply (moved unchanged from
    /// <c>ChannelReplyDispatcher.OpenCorrelations</c>).
    ///
    /// <para><see cref="QueuedMessageStatus.Sent"/> is deliberate: a correlation becomes owed only
    /// once the agent has actually been handed the message (CARD-0055 makes Sent mean a matching
    /// <c>UserPrompt</c> transcript record exists). A row still Pending, or Canceled, is the INBOUND
    /// path's problem — the delivery verification, parking and incidents of CARD-0055 already own
    /// it, and reporting it here as a lost reply would double-count the same silence.</para>
    /// </summary>
    private IQueryable<SessionQueuedMessage> OpenCorrelations() =>
        db.SessionQueuedMessages
            .Where(m => m.Origin == QueuedMessageOrigin.Channel
                && m.ReviewThreadId == null
                && m.Status == QueuedMessageStatus.Sent
                && m.ConversationKey != null
                && !m.ConversationKey.StartsWith("review:")
                && m.ChannelReplySettledAt == null
                && m.ChannelOutboundDeliveryId == null);

    public Task<int> CountOpenCorrelationsAsync(Guid sessionId, CancellationToken ct) =>
        OpenCorrelations().CountAsync(m => m.AgentSessionId == sessionId, ct);

    public Task<List<SessionQueuedMessage>> ListOpenCorrelationsAsync(Guid sessionId, Guid[] ids, CancellationToken ct) =>
        OpenCorrelations().AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && ids.Contains(m.Id)).ToListAsync(ct);

    public Task<List<SessionQueuedMessage>> ListOpenCorrelationsInOrderAsync(Guid sessionId,
        IReadOnlyCollection<Guid> messageIds, CancellationToken ct) =>
        OpenCorrelations().AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && messageIds.Contains(m.Id))
            .OrderBy(m => m.Sequence).ToListAsync(ct);

    public Task<List<SessionQueuedMessage>> ListOpenCorrelationsTrackedAsync(Guid sessionId, CancellationToken ct) =>
        OpenCorrelations()
            .Where(m => m.AgentSessionId == sessionId)
            .OrderBy(m => m.Sequence)
            .ToListAsync(ct);

    public Task<List<SessionQueuedMessage>> ListStaleCorrelationsTrackedAsync(DateTime cutoff, Guid? sessionId,
        CancellationToken ct)
    {
        var query = OpenCorrelations().Where(m => (m.SentAt ?? m.CreatedAt) < cutoff);
        if (sessionId is Guid scoped)
            query = query.Where(m => m.AgentSessionId == scoped);
        return query.OrderBy(m => m.Sequence).ToListAsync(ct);
    }

    public Task<bool> IsOpenCorrelationAsync(Guid messageId, CancellationToken ct) =>
        OpenCorrelations().AsNoTracking().AnyAsync(m => m.Id == messageId, ct);

    public Task SettleCorrelationsAsync(Guid[] ids, DateTime settledAt, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => ids.Contains(m.Id)
            && m.ChannelReplySettledAt == null && m.ChannelOutboundDeliveryId == null
            && m.ChannelReplyDiscoveryClosedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.ChannelReplySettledAt, settledAt), ct);

    public Task<string?> FindNewestConversationKeyAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId
                && m.Origin == QueuedMessageOrigin.Channel
                && m.ConversationKey != null)
            .OrderByDescending(m => m.Sequence)
            .Select(m => m.ConversationKey)
            .FirstOrDefaultAsync(ct);

    public Task<List<SessionQueuedMessage>> ListChannelMatchCandidatesAsync(Guid sessionId, long promptSequence,
        DateTime? latestStart, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && m.Origin == QueuedMessageOrigin.Channel
                && m.Status == QueuedMessageStatus.Sent && m.DeliveryAttempts > 0
                && ((m.LastDeliveryBaselineSequence != null && m.LastDeliveryBaselineSequence < promptSequence)
                    || (m.LastDeliveryBaselineSequence == null && latestStart != null
                        && (m.LastDeliveryStartedAt ?? m.SentAt) <= latestStart)))
            .ToListAsync(ct);

    public Task<List<SessionQueuedMessage>> ListMachineMatchCandidatesAsync(Guid sessionId, long promptSequence,
        DateTime? latestStart, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId
                && (m.Origin == QueuedMessageOrigin.Delegation || m.Origin == QueuedMessageOrigin.Check
                    || m.Origin == QueuedMessageOrigin.System || m.Origin == QueuedMessageOrigin.Scheduled)
                && m.Status == QueuedMessageStatus.Sent && m.DeliveryAttempts > 0
                && ((m.LastDeliveryBaselineSequence != null && m.LastDeliveryBaselineSequence < promptSequence)
                    || (m.LastDeliveryBaselineSequence == null && latestStart != null
                        && m.LastDeliveryStartedAt <= latestStart)))
            .ToListAsync(ct);

    public Task<List<SessionQueuedMessage>> ListUnsettledMachineRowsTrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId
                && (m.Origin == QueuedMessageOrigin.Delegation
                    || m.Origin == QueuedMessageOrigin.Check
                    || m.Origin == QueuedMessageOrigin.System
                    || m.Origin == QueuedMessageOrigin.Scheduled)
                && m.Status == QueuedMessageStatus.Sent
                && m.ChannelReplySettledAt == null
                && m.ChannelOutboundDeliveryId == null)
            .OrderBy(m => m.Sequence)
            .ToListAsync(ct);

    public Task<SessionQueuedMessage?> FindOriginalMachineContextAsync(Guid sessionId, long beforeSequence,
        DateTime injectionAt, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && m.Origin == QueuedMessageOrigin.Channel
                && m.Status == QueuedMessageStatus.Sent && m.ConversationKey != null
                && m.Sequence < beforeSequence
                && (m.LastDeliveryStartedAt ?? m.SentAt ?? m.CreatedAt) <= injectionAt)
            .OrderByDescending(m => m.Sequence).FirstOrDefaultAsync(ct);

    public Task<bool> HasOriginalMachineContextAsync(Guid sessionId, long beforeSequence, DateTime injectionAt,
        CancellationToken ct) =>
        db.SessionQueuedMessages.AnyAsync(m =>
            m.AgentSessionId == sessionId && m.Origin == QueuedMessageOrigin.Channel
            && m.Status == QueuedMessageStatus.Sent && m.ConversationKey != null
            && m.Sequence < beforeSequence
            && (m.LastDeliveryStartedAt ?? m.SentAt ?? m.CreatedAt) <= injectionAt, ct);

    public Task CloseDiscoveryAsync(Guid sourceId, long? next, DateTime? terminalGeneration, DateTime closedAt,
        CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => m.Id == sourceId
                && m.ChannelOutboundDeliveryId == null && m.ChannelReplySettledAt == null
                && m.ChannelReplyDiscoveryClosedAt == null
                && (next != null || db.AgentSessions.Any(s => s.Id == m.AgentSessionId
                    && s.StartedAt == terminalGeneration
                    && (s.Status == SessionStatus.Stopped || s.Status == SessionStatus.Failed))))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.ChannelReplyDiscoveryClosedAt, closedAt), ct);

    public Task<bool> IsSourceResolvedAsync(Guid sourceId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().AnyAsync(m => m.Id == sourceId
            && (m.ChannelOutboundDeliveryId != null || m.ChannelReplySettledAt != null
                || m.ChannelReplyDiscoveryClosedAt != null), ct);

    public Task<long?> FindActionBoundaryAsync(Guid sessionId, long triggerSequence, CancellationToken ct) =>
        TranscriptTurnWindow.FindActionBoundaryAsync(db, sessionId, triggerSequence, ct);

    public Task<TranscriptEntry?> FindOwningPromptAsync(Guid sessionId, long turnEndSequence, CancellationToken ct) =>
        TranscriptTurnWindow.FindOwningPromptAsync(db, sessionId, turnEndSequence, ct);

    public Task<long?> FindNextTurnOpeningPromptSeqAsync(Guid sessionId, long promptSequence, CancellationToken ct) =>
        TranscriptTurnWindow.FindNextTurnOpeningPromptSeqAsync(db, sessionId, promptSequence, ct);

    public Task<long?> FindLatestApiErrorRecoveryStubAsync(Guid sessionId, long beforeSequence, CancellationToken ct) =>
        db.ApiErrorRecoveries.AsNoTracking()
            .Where(r => r.AgentSessionId == sessionId && r.StubSequence < beforeSequence)
            .MaxAsync(r => (long?)r.StubSequence, ct);

    public Task<SessionQueuedMessage?> FindResumeContinueRowAsync(Guid sessionId, long promptSequence, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && m.ResumesPromptSequence != null
                && m.Status == QueuedMessageStatus.Sent && m.DeliveryAttempts > 0
                && m.LastDeliveryBaselineSequence < promptSequence)
            .OrderByDescending(m => m.LastDeliveryBaselineSequence).ThenByDescending(m => m.Sequence)
            .FirstOrDefaultAsync(ct);

    public Task<long?> FindLastSequenceAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence, ct);

    public Task<long?> FindLastTurnEndSequenceAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.TurnEnd)
            .MaxAsync(t => (long?)t.Sequence, ct);

    public Task<List<TranscriptEntry>> ListPromptPageAsync(Guid sessionId, long after, long through, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Sequence > after && t.Sequence <= through
                && (t.Kind == TranscriptKinds.UserPrompt || t.Kind == TranscriptKinds.QueuedUserPrompt))
            .OrderBy(t => t.Sequence).Take(IChannelReplyStore.DiscoveryPageSize).ToListAsync(ct);

    public Task<List<TranscriptEntry>> ListPromptPageAsync(Guid sessionId, long after, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Sequence > after
                && (t.Kind == TranscriptKinds.UserPrompt || t.Kind == TranscriptKinds.QueuedUserPrompt))
            .OrderBy(t => t.Sequence).Take(IChannelReplyStore.DiscoveryPageSize).ToListAsync(ct);

    public Task<long?> FindTurnEndAsync(Guid sessionId, long promptSequence, long? next, long through, CancellationToken ct) =>
        db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId
            && t.Kind == TranscriptKinds.TurnEnd && t.Sequence > promptSequence && t.Sequence <= through
            && (next == null || t.Sequence < next)).OrderBy(t => t.Sequence)
            .Select(t => (long?)t.Sequence).FirstOrDefaultAsync(ct);

    public Task<long?> FindTurnEndAsync(Guid sessionId, long promptSequence, long? next, CancellationToken ct) =>
        db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId
            && t.Kind == TranscriptKinds.TurnEnd && t.Sequence > promptSequence
            && (next == null || t.Sequence < next)).OrderBy(t => t.Sequence)
            .Select(t => (long?)t.Sequence).FirstOrDefaultAsync(ct);

    public Task<List<TranscriptEntry>> ListTurnEndsTrackedAsync(Guid sessionId, long promptSequence, long? next,
        CancellationToken ct) =>
        db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId
            && t.Kind == TranscriptKinds.TurnEnd && t.Sequence > promptSequence
            && (next == null || t.Sequence < next)).OrderBy(t => t.Sequence).ToListAsync(ct);

    public Task<List<TranscriptEntry>> ListPromptCandidatesTrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId
                && (t.Kind == TranscriptKinds.UserPrompt || t.Kind == TranscriptKinds.QueuedUserPrompt))
            .OrderBy(t => t.Sequence).ToListAsync(ct);

    public async Task<List<ChannelReplyTurnWindowRow>> ListTurnWindowAsync(Guid sessionId, long afterSequence, long? cap,
        CancellationToken ct)
    {
        var query = db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.AssistantText
                && t.Sequence > afterSequence);
        if (cap is long upper)
            query = query.Where(t => t.Sequence < upper);

        return (await query
                .OrderBy(t => t.Sequence)
                .Select(t => new { t.Sequence, t.Text, t.Kind, t.IsApiError })
                .ToListAsync(ct))
            .Select(t => new ChannelReplyTurnWindowRow(t.Sequence, t.Text, t.Kind, t.IsApiError))
            .ToList();
    }

    public Task<bool> HasApiErrorTurnEndAsync(Guid sessionId, long promptSequence, long? cap, CancellationToken ct)
    {
        var turnEndQuery = db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.TurnEnd
                && t.IsApiError == true
                && t.Sequence > promptSequence);
        if (cap is long upper)
            turnEndQuery = turnEndQuery.Where(t => t.Sequence < upper);
        return turnEndQuery.AnyAsync(ct);
    }

    public Task<TranscriptEntry?> FindLatestApiErrorTurnEndTrackedAsync(Guid sessionId, long promptSequence, long? cap,
        CancellationToken ct)
    {
        var query = db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId
                && t.IsApiError == true
                && t.Kind == TranscriptKinds.TurnEnd
                && t.Sequence > promptSequence);
        if (cap is long upper)
            query = query.Where(t => t.Sequence < upper);
        return query.OrderByDescending(t => t.Sequence).FirstOrDefaultAsync(ct);
    }

    public Task<string?> FindApiErrorAssistantTextAsync(Guid sessionId, string stubUuid, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Uuid == stubUuid
                && t.Kind == TranscriptKinds.AssistantText
                && t.IsApiError == true)
            .OrderBy(t => t.Sequence)
            .Select(t => t.Text)
            .FirstOrDefaultAsync(ct);

    public async Task<ChannelReplyCatalogRow?> FindCatalogReplyHandleAsync(string provider, string externalId,
        CancellationToken ct)
    {
        var channel = await db.ChatChannels.AsNoTracking()
            .Where(c => c.Provider == provider && c.ExternalId == externalId)
            .Select(c => new { c.ReplyHandle })
            .FirstOrDefaultAsync(ct);
        return channel is null ? null : new ChannelReplyCatalogRow(channel.ReplyHandle);
    }

    public Task<ChatChannel?> FindChatChannelAsync(string provider, string externalId, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Provider == provider && c.ExternalId == externalId, ct);

    public Task<bool> HasChatChannelAsync(string provider, string externalId, CancellationToken ct) =>
        db.ChatChannels.AnyAsync(c => c.Provider == provider && c.ExternalId == externalId, ct);

    public async Task<List<ChannelReplyEnvelopeRow>> ListInboundEnvelopesAsync(Guid[] inboundIds, CancellationToken ct) =>
        (await db.ChannelInbounds.AsNoTracking()
            .Where(i => inboundIds.Contains(i.Id) && i.EnvelopeJson != null)
            .Select(i => new { i.Id, i.EnvelopeJson }).ToListAsync(ct))
        .Select(i => new ChannelReplyEnvelopeRow(i.Id, i.EnvelopeJson))
        .ToList();

    public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<List<Guid>> ListDurableRootIdsAsync(Guid sessionId, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.AsNoTracking().Where(d => d.SourceSessionId == sessionId
            && d.CaptureJson != null && d.RootDeliveryId == null && d.ReservedThroughSequence != null
            && d.TailClosedAt == null && (d.SendKind == "main" || d.SendKind == "machine"))
            .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).Take(IChannelReplyStore.DiscoveryPageSize)
            .Select(d => d.Id).ToListAsync(ct);

    public Task<ChannelOutboundDelivery?> FindDeliveryAsync(Guid deliveryId, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.AsNoTracking().SingleOrDefaultAsync(d => d.Id == deliveryId, ct);

    public Task<ChannelOutboundDelivery> GetDeliveryAsync(Guid deliveryId, CancellationToken ct) =>
        db.ChannelOutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == deliveryId, ct);

    public Task<List<SessionQueuedMessage>> ListDeliveryMembersAsync(Guid deliveryId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.ChannelOutboundDeliveryId == deliveryId).ToListAsync(ct);

    private IQueryable<SessionQueuedMessage> OpenDirectMembers(Guid sessionId) =>
        db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == sessionId
            && m.DirectReplyPromptSequence != null && m.DirectReplyTailClosedAt == null);

    public Task<int> CountUncertainDirectMembersAsync(Guid sessionId, CancellationToken ct) =>
        OpenDirectMembers(sessionId).CountAsync(m => m.DirectReplyPendingThroughSequence != null
            || m.DirectReplyThroughSequence == null, ct);

    public async Task<List<ChannelReplyDirectRootRow>> ListDirectReplyRootsAsync(Guid sessionId, CancellationToken ct) =>
        (await OpenDirectMembers(sessionId).Where(m => m.DirectReplyPendingThroughSequence == null
                && m.DirectReplyThroughSequence != null)
            .Select(m => new { Prompt = m.DirectReplyPromptSequence, Through = m.DirectReplyThroughSequence,
                Pending = m.DirectReplyPendingThroughSequence, Provider = m.DirectReplyProvider,
                Conversation = m.DirectReplyConversationId, Handle = m.DirectReplyHandle })
            .Distinct().OrderBy(m => m.Prompt).ThenBy(m => m.Conversation)
            .Take(IChannelReplyStore.ActionPageSize).ToListAsync(ct))
        .Select(m => new ChannelReplyDirectRootRow(m.Prompt, m.Through, m.Pending, m.Provider, m.Conversation, m.Handle))
        .ToList();

    public Task<Guid[]> ListDirectReplyMemberIdsAsync(Guid sessionId, long? promptSequence, string? provider,
        string? conversationId, string? handle, long through, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == sessionId
            && m.DirectReplyPromptSequence == promptSequence && m.DirectReplyProvider == provider
            && m.DirectReplyConversationId == conversationId && m.DirectReplyHandle == handle
            && m.DirectReplyThroughSequence == through && m.DirectReplyPendingThroughSequence == null
            && m.DirectReplyTailClosedAt == null).Select(m => m.Id).ToArrayAsync(ct);

    public Task CloseDirectReplyTailAsync(Guid[] memberIds, long through, long? next, Guid sessionId,
        DateTime? terminalGeneration, DateTime closedAt, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => memberIds.Contains(m.Id)
                && m.DirectReplyThroughSequence == through && m.DirectReplyPendingThroughSequence == null
                && (next != null || db.AgentSessions.Any(s => s.Id == sessionId
                    && s.StartedAt == terminalGeneration
                    && (s.Status == SessionStatus.Stopped || s.Status == SessionStatus.Failed))))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.DirectReplyTailClosedAt, closedAt), ct);

    public Task<AgentTask?> FindTaskTrackedAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.FirstOrDefaultAsync(t => t.Id == taskId, ct);

    public Task<bool> HasAttachmentsDroppedIncidentAsync(Guid sessionId, string failureReason, CancellationToken ct) =>
        db.AgentIncidents.AnyAsync(
            i => i.SessionId == sessionId
                && i.Kind == AgentIncidentKind.ChannelAttachmentsDropped
                && i.FailureReason == failureReason,
            ct);

    public Task<Guid?> FindSessionOwnerAgentIdAsync(string sessionIdText, CancellationToken ct) =>
        db.Agents
            .Where(a => a.PersistentSessionId == sessionIdText)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);

    public Task<Guid?> FindChannelAgentIdAsync(string provider, string externalId, CancellationToken ct) =>
        db.ChatChannels
            .Where(c => c.Provider == provider && c.ExternalId == externalId && c.AgentId != null)
            .Select(c => c.AgentId)
            .FirstOrDefaultAsync(ct);
}
