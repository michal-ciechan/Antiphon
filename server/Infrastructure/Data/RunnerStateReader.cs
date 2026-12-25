using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="IRunnerStateReader"/> over the scoped <see cref="AppDbContext"/>.</summary>
public sealed class RunnerStateReader(AppDbContext db) : IRunnerStateReader
{
    public async Task<IReadOnlyList<SessionRunnerState>> ListAsync(CancellationToken ct) =>
        await db.SessionRunnerStates.AsNoTracking().ToListAsync(ct);
}
