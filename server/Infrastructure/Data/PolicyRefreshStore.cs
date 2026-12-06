using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class PolicyRefreshStore(AppDbContext db) : IPolicyRefreshStore
{
    public Task<List<Agent>> ListStandingAgentsAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId != null && !a.IsPoolDelegate)
            .ToListAsync(ct);

    public Task<Dictionary<Guid, AgentSession>> ListRunningSessionsAsync(List<Guid> sessionIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id) && s.Status == SessionStatus.Running)
            .ToDictionaryAsync(s => s.Id, ct);

    public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == agentId, ct);

    public Task<AgentSession?> FindRunningSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == sessionId && s.Status == SessionStatus.Running, ct);

    public Task<List<AgentBundleKey>> ReadBundleAttachmentsAsync(Guid agentId, CancellationToken ct) =>
        AgentBundleAttachmentQuery.ReadAsync(db, [agentId], ct);

    public Task<AgentSession> ReadSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.FirstAsync(s => s.Id == sessionId, ct);

    public Task<AgentSupervisionState?> FindSupervisionStateAsync(Guid agentId, CancellationToken ct) =>
        db.AgentSupervisionStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.AgentId == agentId, ct);

    public async Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct) =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, caller))[sessionId];

    public Task<bool> HasBlockingQueueRowAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .AnyAsync(m => m.AgentSessionId == sessionId
                && m.Status != QueuedMessageStatus.Canceled
                && (m.Status == QueuedMessageStatus.Pending
                    || (m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null)
                    || (m.Origin == QueuedMessageOrigin.Channel && m.ChannelReplySettledAt == null)),
                ct);

    // CARD-1888 S4: the aggregate runs in SQL instead of reading every row of the session.
    public Task<DateTime?> ReadNewestTranscriptAtAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (DateTime?)(t.Timestamp ?? t.CreatedAt), ct);

    public Task<bool> HasPolicyActionSinceAsync(Guid agentId, DateTime since, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .AnyAsync(i => i.AgentId == agentId
                && (i.Kind == AgentIncidentKind.PolicyRefreshed
                    || i.Kind == AgentIncidentKind.PolicyRefreshFailed
                    || i.Kind == AgentIncidentKind.PolicyDriftNotified)
                && i.CreatedAt >= since, ct);

    public Task<SessionStatus?> ReadSessionStatusAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => (SessionStatus?)s.Status)
            .FirstOrDefaultAsync(ct);
}
