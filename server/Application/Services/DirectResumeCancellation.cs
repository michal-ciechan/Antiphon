using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Application.Services;

/// <summary>Keeps the session, card and workspace owned while a remote resume can still reach admission.</summary>
internal static class DirectResumeCancellation
{
    internal const string PendingReason = "Waiting for the session runner to fence the canceled resume generation.";

    internal static bool IsPending(AgentSession session) =>
        session.Status == SessionStatus.Stopping && session.FailureReason == PendingReason;

    internal static Task<int> RecordAsync(
        AppDbContext db, Guid sessionId, Guid cardId, DateTime generation, DateTime now, CancellationToken ct) =>
        GenerationRow(db, sessionId, cardId, generation).Where(s => s.Status == SessionStatus.Starting)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, SessionStatus.Stopping)
                .SetProperty(s => s.LastSeenAt, now)
                .SetProperty(s => s.FailureReason, PendingReason)
                .SetProperty(s => s.TerminationSource, s => s.TerminationSource == SessionTerminationSource.Unknown
                    ? SessionTerminationSource.SystemRequest : s.TerminationSource), ct);

    internal static async Task<bool> CompleteAsync(
        AppDbContext db, Guid sessionId, Guid cardId, DateTime generation, DateTime now, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var changed = await GenerationRow(db, sessionId, cardId, generation)
            .Where(s => s.Status == SessionStatus.Stopping && s.FailureReason == PendingReason)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, SessionStatus.Stopped)
                .SetProperty(s => s.EndedAt, now)
                .SetProperty(s => s.LastSeenAt, now)
                .SetProperty(s => s.FailureReason, (string?)null), ct);
        if (changed != 1)
            return false;

        await db.Cards.Where(c => c.Id == cardId && c.OwnerSessionId == sessionId)
            .ExecuteUpdateAsync(u => u
                .SetProperty(c => c.OwnerSessionId, (Guid?)null)
                .SetProperty(c => c.ConcurrencyToken, Guid.NewGuid())
                .SetProperty(c => c.UpdatedAt, now), ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private static IQueryable<AgentSession> GenerationRow(
        AppDbContext db, Guid sessionId, Guid cardId, DateTime generation) =>
        db.AgentSessions.Where(s => s.Id == sessionId && s.CardId == cardId && s.StartedAt == generation);
}
