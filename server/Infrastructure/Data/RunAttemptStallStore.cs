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
            .Where(a => a.Phase == RunPhase.StreamingTurn
                && a.CompletedAt == null
                && a.LastEventAt < cutoff)
            .OrderBy(a => a.LastEventAt)
            .ToListAsync(ct);
}
