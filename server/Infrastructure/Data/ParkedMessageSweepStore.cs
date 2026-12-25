using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ParkedMessageSweepStore(AppDbContext db) : IParkedMessageSweepStore
{
    public Task<List<ParkedMessageCandidate>> ListCandidatesAsync(int maxAttempts, DateTime floor, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.Status == QueuedMessageStatus.Pending
                && m.RulesRefreshKey == null
                && m.AgentSession.GrokRulesState != GrokRulesState.Pending
                && m.AgentSession.GrokRulesState != GrokRulesState.Failed
                && m.DeliveryAttempts >= maxAttempts
                && m.SourceTaskId == null
                && (m.ConversationKey == null || m.ConversationKey.StartsWith("task-input:"))
                && (m.Origin == QueuedMessageOrigin.Delegation
                    || m.Origin == QueuedMessageOrigin.System
                    || m.Origin == QueuedMessageOrigin.Check
                    || m.Origin == QueuedMessageOrigin.Supervision)
                && (m.LastDeliveryStartedAt ?? m.CreatedAt) <= floor
                && !db.AgentTasks.Any(t => t.AgentSessionId == m.AgentSessionId
                    && (t.Status == AgentTaskStatus.Dispatched
                        || t.Status == AgentTaskStatus.Working
                        || t.Status == AgentTaskStatus.Blocked)))
            .Select(m => new ParkedMessageCandidate(
                m.Id,
                m.AgentSessionId,
                m.Origin,
                m.DeliveryAttempts,
                m.CreatedAt,
                m.LastDeliveryStartedAt,
                m.ConversationKey,
                m.Body.Substring(0, 80)))
            .ToListAsync(ct);

    public Task<ParkedMessageOwner?> ReadOwnerAsync(Guid sessionId, DateTime messageCreatedAt, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.DispatchedAt != null
                && t.DispatchedAt <= messageCreatedAt.AddSeconds(5))
            .OrderByDescending(t => t.DispatchedAt)
            .Select(t => new ParkedMessageOwner(t.Id, t.Status))
            .FirstOrDefaultAsync(ct);
}
