using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CeilingHoldFactsStore(AppDbContext db) : ICeilingHoldFactsStore
{
    public ITaskDeadlineStore Deadlines { get; } = new TaskDeadlineStore(db);

    public Task<bool> SessionGenerationMatchesAsync(Guid sessionId, DateTime? startedAt, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(s => s.Id == sessionId && s.StartedAt == startedAt, ct);
}
