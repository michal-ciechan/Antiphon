using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class RunAttemptStallStore(AppDbContext db) : IRunAttemptStallStore
{
    public Task<List<RunAttempt>> LoadStalledAsync(DateTime cutoff, CancellationToken ct) =>
        db.RunAttempts
            .Include(a => a.AgentSession)
            .Where(a => (a.Phase == RunPhase.StreamingTurn
                    || a.Phase == RunPhase.AwaitingInput && db.SessionQueuedMessages.Any(m =>
                        m.DeferredFromRunAttemptId == a.Id && m.Status == QueuedMessageStatus.Pending
                        && m.DeliveryAttempts == 0 && m.DeliveryVerdict == null))
                && a.CompletedAt == null
                && a.LastEventAt < cutoff)
            .OrderBy(a => a.LastEventAt)
            .ToListAsync(ct);

    public Task<List<Guid>> ListSessionsAwaitingOwnPromptAsync(DateTime typedSince, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.DeferredFromRunAttemptId != null && m.DeliveryVerdict == null
                && (m.Status == QueuedMessageStatus.Pending
                    || m.Status == QueuedMessageStatus.Sent && m.LastDeliveryStartedAt >= typedSince)
                && db.RunAttempts.Any(a => a.Id == m.DeferredFromRunAttemptId && a.AgentSessionId == m.AgentSessionId
                    && a.Phase == RunPhase.AwaitingInput && a.CompletedAt == null
                    && a.AgentSession!.Status == SessionStatus.Running))
            .Select(m => m.AgentSessionId)
            .Distinct()
            .ToListAsync(ct);
}
