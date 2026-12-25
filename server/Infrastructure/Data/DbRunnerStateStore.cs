using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-0727 D-6 over the scoped context (CARD-1729 Phase 9: moved here from RunnerStateService.cs unchanged).</summary>
public sealed class DbRunnerStateStore(AppDbContext db) : IRunnerStateStore
{
    public Task<SessionRunnerState?> FindAsync(string runnerId, CancellationToken ct) =>
        db.SessionRunnerStates.FirstOrDefaultAsync(s => s.RunnerId == runnerId, ct);

    public async Task SaveAsync(SessionRunnerState row, CancellationToken ct)
    {
        if (db.Entry(row).State == EntityState.Detached)
            db.SessionRunnerStates.Add(row);
        await db.SaveChangesAsync(ct);
    }
}
