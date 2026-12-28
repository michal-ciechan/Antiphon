using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class RunAttemptStallStore(AppDbContext db) : IRunAttemptStallStore
{
    public Task<List<RunAttempt>> LoadStalledAsync(DateTime cutoff, CancellationToken ct) =>
        db.RunAttempts
            .Include(a => a.AgentSession)
            .Where(a => (a.Phase == RunPhase.StreamingTurn
                    || a.Phase == RunPhase.AwaitingInput && db.SessionQueuedMessages.Any(m =>
                        m.DeferredFromRunAttemptId == a.Id && m.Status == QueuedMessageStatus.Pending)
                    && !db.TranscriptEntries.Any(e => e.AgentSessionId == a.AgentSessionId && e.CreatedAt >= cutoff
                        && (e.Kind == TranscriptKinds.UserPrompt || e.Kind == TranscriptKinds.QueuedUserPrompt)))
                && a.CompletedAt == null
                // A direct resume keeps the id. Silence that predates it belongs to the old process.
                && (a.AgentSession == null || a.LastEventAt >= a.AgentSession.StartedAt)
                && a.LastEventAt < cutoff)
            .OrderBy(a => a.LastEventAt)
            .ToListAsync(ct);

    public Task<Dictionary<Guid, DateTime>> LockGenerationsAsync(Guid[] ids, CancellationToken ct) =>
        db.AgentSessions.FromSqlInterpolated(
                $"""SELECT * FROM "AgentSessions" WHERE "Id" = ANY({ids}) ORDER BY "Id" FOR UPDATE""")
            .AsNoTracking()
            .Select(s => new { s.Id, s.StartedAt })
            .ToDictionaryAsync(s => s.Id, s => s.StartedAt, ct);

    public Task<List<Guid>> ListSessionsAwaitingOwnPromptAsync(CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.DeferredFromRunAttemptId != null && m.DeliveryVerdict == null
                && m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts == 0
                && db.RunAttempts.Any(a => a.Id == m.DeferredFromRunAttemptId && a.AgentSessionId == m.AgentSessionId
                    && a.Phase == RunPhase.AwaitingInput && a.CompletedAt == null
                    && a.AgentSession!.Status == SessionStatus.Running))
            .Select(m => m.AgentSessionId)
            .Distinct()
            .ToListAsync(ct);
}
